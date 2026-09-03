namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module ChatGptTransport =

    // WebSocket state is controlled by provider frames; reject malformed sequences as provider data.
    let private invalidOp message = ProviderFailure.invalidResponse message

    open ProviderHttp
    open OpenAiResponsesCodec
    open OpenAiResponsesStream

    [<Literal>]
    let internal responsesWebSocketBeta = "responses_websockets=2026-02-06"

    let internal chatGptWebSocketReuseMilliseconds (maxCallDuration: TimeSpan) =
        if maxCallDuration <= TimeSpan.Zero then
            invalidArg (nameof maxCallDuration) "model call duration must be positive"

        let available =
            TimeSpan.FromMinutes 60.0 - maxCallDuration - TimeSpan.FromMinutes 1.0

        if available > TimeSpan.Zero then
            Some(int64 available.TotalMilliseconds)
        else
            None

    let internal webSocketUtf8 = UTF8Encoding(false, true)

    type internal WebSocketInbound =
        | WebSocketText of payload: string * byteCount: int
        | WebSocketClosed

    type internal ChatGptWebSocketConnection =
        { socket: ClientWebSocket
          incoming: ChannelReader<WebSocketInbound>
          lifetime: CancellationTokenSource
          abortOnCancellation: CancellationTokenRegistration
          pump: Task
          openedAt: int64
          recordCredentialRejection: (unit -> Task<unit>) option }

    type internal ChatGptSessionState =
        { gate: SemaphoreSlim
          lifetime: CancellationTokenSource
          webSocketReuseMilliseconds: int64 option
          mutable connection: ChatGptWebSocketConnection option
          mutable previous: (string * string * string list) option
          mutable turn: ModelTurnId option
          mutable turnState: string option
          mutable webSocketUnsupported: bool }

    let internal createChatGptSessionState webSocketReuseMilliseconds =
        { gate = new SemaphoreSlim(1, 1)
          lifetime = new CancellationTokenSource()
          webSocketReuseMilliseconds = webSocketReuseMilliseconds
          connection = None
          previous = None
          turn = None
          turnState = None
          webSocketUnsupported = false }

    let internal withChatGptSession (state: ChatGptSessionState) (ct: CancellationToken) work =
        task {
            use cancellation =
                CancellationTokenSource.CreateLinkedTokenSource(ct, state.lifetime.Token)

            let sessionToken = cancellation.Token
            do! state.gate.WaitAsync sessionToken

            try
                return! work sessionToken
            finally
                state.gate.Release() |> ignore
        }

    let internal resetWebSocket (state: ChatGptSessionState) =
        state.connection
        |> Option.iter (fun connection ->
            connection.lifetime.Cancel()
            connection.abortOnCancellation.Dispose()
            connection.socket.Dispose()
            connection.pump.GetAwaiter().GetResult()
            connection.lifetime.Dispose())

        state.connection <- None
        state.previous <- None

    let internal closeChatGptSessionState (state: ChatGptSessionState) =
        state.lifetime.Cancel()

        // Runtime may already have stopped awaiting an uncooperative provider task. Transfer cleanup to the final lease
        // owner instead of making process or Spawn teardown inherit that task's lifetime. These coordination objects use
        // no OS wait handles here and remain reachable until the active call and this continuation both finish, so
        // disposing them concurrently would add a race without releasing a live external resource.
        task {
            do! Task.Yield()
            do! state.gate.WaitAsync()

            try
                resetWebSocket state
            finally
                state.gate.Release() |> ignore
        }
        |> ignore

    let internal webSocketUri (url: string) =
        let uri = Uri url
        let builder = UriBuilder uri

        builder.Scheme <-
            match uri.Scheme with
            | "https" -> "wss"
            | "http" -> "ws"
            | "wss"
            | "ws" -> uri.Scheme
            | scheme -> invalidOp ("unsupported Responses WebSocket URL scheme: " + scheme)

        if uri.IsDefaultPort then
            builder.Port <- -1

        builder.Uri

    let internal receiveWebSocketMessage
        (maxResponseBytes: int)
        (buffer: byte[])
        (socket: ClientWebSocket)
        (ct: CancellationToken)
        : Task<WebSocketInbound> =
        task {
            use message = new MemoryStream()
            let mutable complete = false
            let mutable closed = false

            while not complete && not closed do
                let! part = socket.ReceiveAsync(buffer.AsMemory(), ct)

                match part.MessageType with
                | WebSocketMessageType.Text ->
                    if part.Count > maxResponseBytes - int message.Length then
                        raise (
                            InvalidDataException(
                                sprintf "WebSocket message exceeds the configured limit of %d bytes" maxResponseBytes
                            )
                        )

                    message.Write(buffer, 0, part.Count)
                    complete <- part.EndOfMessage
                | WebSocketMessageType.Close -> closed <- true
                | WebSocketMessageType.Binary -> invalidOp "unexpected binary WebSocket response"
                | kind -> invalidOp (sprintf "unexpected WebSocket message type: %O" kind)

            if closed then
                return WebSocketClosed
            else
                try
                    return
                        WebSocketText(
                            webSocketUtf8.GetString(message.GetBuffer(), 0, int message.Length),
                            int message.Length
                        )
                with :? DecoderFallbackException as error ->
                    return raise (InvalidDataException("WebSocket response is not valid UTF-8", error))
        }

    // ClientWebSocket processes ping/pong frames only while ReceiveAsync is active. Keep one reader alive for the
    // connection, as Codex does, so an idle connection is known closed before the next inference frame is sent.
    let internal startWebSocketConnection
        (maxResponseBytes: int)
        (socket: ClientWebSocket)
        (sessionLifetime: CancellationToken)
        (recordCredentialRejection: (unit -> Task<unit>) option)
        =
        let lifetime = CancellationTokenSource.CreateLinkedTokenSource sessionLifetime
        let abortOnCancellation = lifetime.Token.Register(fun () -> socket.Abort())

        let messages =
            Channel.CreateBounded<WebSocketInbound>(
                BoundedChannelOptions(
                    1,
                    SingleReader = true,
                    SingleWriter = true,
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false
                )
            )

        let pump: Task =
            task {
                let buffer = Array.zeroCreate<byte> (min maxResponseBytes 8192)
                let mutable failure: exn option = None

                try
                    let mutable receiving = true

                    while receiving do
                        let! message = receiveWebSocketMessage maxResponseBytes buffer socket lifetime.Token
                        do! messages.Writer.WriteAsync(message, lifetime.Token).AsTask()
                        receiving <- message <> WebSocketClosed
                with
                | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                | error -> failure <- Some error

                messages.Writer.TryComplete(failure |> Option.toObj) |> ignore
            }

        { socket = socket
          incoming = messages.Reader
          lifetime = lifetime
          abortOnCancellation = abortOnCancellation
          pump = pump
          openedAt = Environment.TickCount64
          recordCredentialRejection = recordCredentialRejection }

    let internal canReuseWebSocket (state: ChatGptSessionState) (connection: ChatGptWebSocketConnection) =
        let mutable pending = WebSocketClosed

        connection.socket.State = WebSocketState.Open
        && not connection.pump.IsCompleted
        && not (connection.incoming.TryPeek(&pending))
        // ChatGPT caps Responses WebSocket connections at 60 minutes. Reconnect between requests with margin because
        // Galatea must not retry an inference after response.create has made delivery ambiguous.
        && (state.webSocketReuseMilliseconds
            |> Option.exists (fun maxReuseMilliseconds ->
                Environment.TickCount64 - connection.openedAt < maxReuseMilliseconds))

    let internal tryOpenWebSocket
        (maxResponseBytes: int)
        (url: string)
        (authorization: RequestAuthorization)
        (sessionLifetime: CancellationToken)
        (ct: CancellationToken)
        : Task<Result<ChatGptWebSocketConnection, HttpStatusCode option>> =
        task {
            let socket = new ClientWebSocket()

            let reject () =
                let status =
                    if int socket.HttpStatusCode = 0 then
                        None
                    else
                        Some socket.HttpStatusCode

                socket.Dispose()
                Error status

            try
                socket.Options.UseDefaultCredentials <- false
                socket.Options.CollectHttpResponseDetails <- true

                for name, value in authorization.headers do
                    if
                        String.IsNullOrWhiteSpace name
                        || value |> Seq.exists (fun c -> c < '\u0020' || c > '\u007e')
                    then
                        invalidOp (sprintf "provider authorization produced an invalid WebSocket header '%s'" name)

                    socket.Options.SetRequestHeader(name, value)

                socket.Options.SetRequestHeader("OpenAI-Beta", responsesWebSocketBeta)

                use connectDeadline = CancellationTokenSource.CreateLinkedTokenSource ct
                connectDeadline.CancelAfter(TimeSpan.FromSeconds 15.0)
                do! socket.ConnectAsync(webSocketUri url, http, connectDeadline.Token)
                // Codex's normal ModelClientSession does not seed turn state from the 101 response; response.metadata
                // owns that per-turn value. Response details remain enabled here to classify rejected upgrades.
                let recordCredentialRejection =
                    authorization.onUnauthorized
                    |> Option.map (fun record ->
                        fun () ->
                            task {
                                let! _ = record RecordRejection
                                return ()
                            })

                return Ok(startWebSocketConnection maxResponseBytes socket sessionLifetime recordCredentialRejection)
            with
            | :? OperationCanceledException when ct.IsCancellationRequested ->
                socket.Dispose()
                return raise (OperationCanceledException ct)
            | :? OperationCanceledException ->
                socket.Dispose()
                return Error None
            | :? WebSocketException -> return reject ()
            | :? System.Net.Http.HttpRequestException -> return reject ()
            | error ->
                socket.Dispose()
                return raise error
        }

    let internal openWebSocket
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (sessionLifetime: CancellationToken)
        (ct: CancellationToken)
        =
        let rec connect recovered authorization =
            task {
                let! result = tryOpenWebSocket maxResponseBytes url authorization sessionLifetime ct

                match result with
                | Ok socket -> return Ok socket
                | Error(Some HttpStatusCode.Unauthorized) when not recovered ->
                    match authorization.onUnauthorized with
                    | Some recover ->
                        match! recover RecoverRejection with
                        | Some replacement -> return! connect true replacement
                        | None -> return raise (ProviderUnauthorized "provider WebSocket HTTP 401")
                    | None -> return raise (ProviderUnauthorized "provider WebSocket HTTP 401")
                | Error(Some HttpStatusCode.Unauthorized) ->
                    match authorization.onUnauthorized with
                    | Some record ->
                        let! _ = record RecordRejection
                        ()
                    | None -> ()

                    return raise (ProviderUnauthorized "provider WebSocket HTTP 401")
                // Galatea has no transport retry loop. Before response.create, choosing HTTP for this call is unambiguous;
                // only an explicit 426 proves WebSocket is unsupported for later calls.
                | Error status -> return Error status
            }

        task {
            let! authorization = authorize ct
            return! connect false authorization
        }

    let internal selectChatGptTurn (state: ChatGptSessionState) (turn: ModelTurnId option) =
        match turn with
        | Some current when state.turn = Some current -> ()
        | next ->
            state.turn <- next
            state.turnState <- None
            state.previous <- None

    let internal captureChatGptTurnState (state: ChatGptSessionState) value =
        if state.turnState.IsNone then
            state.turnState <- Some value

    let internal chatGptWebSocketReplyUnderLease
        (state: ChatGptSessionState)
        (turn: ModelTurnId option)
        (lite: bool)
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (ct: CancellationToken)
        : Task<ModelResponse option> =
        task {
            if maxResponseBytes <= 0 then
                invalidArg (nameof maxResponseBytes) "WebSocket response limit must be positive"

            selectChatGptTurn state turn

            if state.webSocketReuseMilliseconds.IsNone then
                return None
            elif state.webSocketUnsupported then
                return None
            else
                let! connectionResult =
                    task {
                        match state.connection with
                        | Some connection when canReuseWebSocket state connection -> return Ok connection
                        | Some _ ->
                            resetWebSocket state
                            return! openWebSocket maxResponseBytes url authorize state.lifetime.Token ct
                        | None -> return! openWebSocket maxResponseBytes url authorize state.lifetime.Token ct
                    }

                match connectionResult with
                | Error status ->
                    state.webSocketUnsupported <- status = Some HttpStatusCode.UpgradeRequired
                    return None
                | Ok connection ->
                    state.connection <- Some connection

                    try
                        let request = prepareWebSocketRequest lite state.turnState body state.previous

                        let bytes = webSocketUtf8.GetBytes request
                        do! connection.socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct)

                        let reply = CodexReplyAccumulator(captureChatGptTurnState state)

                        let mutable total = 0

                        while not reply.IsComplete do
                            let! incoming = connection.incoming.ReadAsync(ct).AsTask()

                            match incoming with
                            | WebSocketText(payload, byteCount) ->
                                if byteCount > maxResponseBytes - total then
                                    raise (
                                        InvalidDataException(
                                            sprintf
                                                "WebSocket response exceeds the configured limit of %d bytes"
                                                maxResponseBytes
                                        )
                                    )

                                total <- total + byteCount
                                reply.Accept payload
                            | WebSocketClosed -> invalidOp "WebSocket closed before response.completed"

                        let completed = reply.Finish()
                        state.previous <- Some(body, completed.responseId, completed.outputItems)

                        return Some completed.response
                    with
                    | :? CodexStreamError as error ->
                        resetWebSocket state

                        match error.Status with
                        | Some HttpStatusCode.Unauthorized ->
                            match connection.recordCredentialRejection with
                            | Some record -> do! record ()
                            | None -> ()

                            return raise (ProviderUnauthorized("provider WebSocket HTTP 401: " + error.Message))
                        | _ -> return raise error
                    | error ->
                        // After SendAsync starts, delivery is ambiguous. Never fall back or redispatch this attempt.
                        resetWebSocket state
                        return raise error
        }

    // The first-party Codex client accepts only semantic output_item.done events plus a terminal response id. Galatea does
    // the same and stores those exact items as its continuation artifact; delta events are transport progress, not a second
    // source of accepted semantics.
    let internal codexStreamReplyDetailed
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (onTurnState: string -> unit)
        (ct: CancellationToken)
        : Task<CodexReply> =
        task {
            let reply = CodexReplyAccumulator(onTurnState)

            do!
                readSseWithHeaders
                    maxResponseBytes
                    url
                    authorize
                    body
                    compress
                    (fun headers ->
                        let mutable values: System.Collections.Generic.IEnumerable<string> = Seq.empty

                        if headers.TryGetValues(codexTurnStateHeader, &values) then
                            values |> Seq.tryHead |> Option.iter onTurnState)
                    (fun payload ->
                        reply.Accept payload
                        not reply.IsComplete)
                    ct

            return reply.Finish()
        }

    let internal chatGptHttpReplyUnderLease
        (state: ChatGptSessionState)
        (turn: ModelTurnId option)
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (ct: CancellationToken)
        : Task<ModelResponse> =
        task {
            selectChatGptTurn state turn

            let authorizeWithTurnState token =
                task {
                    let! authorization = authorize token

                    return
                        match state.turnState with
                        | Some value ->
                            { authorization with
                                headers = (codexTurnStateHeader, value) :: authorization.headers }
                        | None -> authorization
                }

            let! reply =
                codexStreamReplyDetailed
                    maxResponseBytes
                    url
                    authorizeWithTurnState
                    body
                    compress
                    (captureChatGptTurnState state)
                    ct

            return reply.response
        }
