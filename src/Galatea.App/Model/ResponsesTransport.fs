namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core

module internal ResponsesTransport =
    type Continuation = string * JsonNode list

    let rec private headerValue (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.String -> Some(value.GetString() |> nonNull)
        | JsonValueKind.Array -> value.EnumerateArray() |> Seq.tryHead |> Option.bind headerValue
        | _ -> None

    let private turnHeader (headers: JsonElement) =
        if headers.ValueKind = JsonValueKind.Object then
            headers.EnumerateObject()
            |> Seq.tryFind (fun entry -> entry.Name.Equals("x-codex-turn-state", StringComparison.OrdinalIgnoreCase))
            |> Option.bind (fun entry -> headerValue entry.Value)
        else
            None

    let private metadata session =
        let value = JsonObject()
        let id = SessionId.toText session
        value["session_id"] <- ProviderJson.text id
        value["thread_id"] <- ProviderJson.text id
        value

    let private properties (request: JsonObject) =
        let value = JsonObject()

        for pair in request do
            if pair.Key <> "input" && pair.Key <> "client_metadata" then
                value[pair.Key] <- pair.Value |> Option.ofObj |> Option.map _.DeepClone() |> Option.toObj

        value

    let private incremental (previous: JsonObject) (responseId, output: JsonNode list) (request: JsonObject) =
        let baseline =
            Seq.append ((previous["input"] |> nonNull).AsArray() |> Seq.map nonNull) output
            |> Seq.toArray

        let current = (request["input"] |> nonNull).AsArray()

        if
            JsonNode.DeepEquals(properties previous, properties request)
            && current.Count >= baseline.Length
            && (baseline
                |> Array.mapi (fun index item -> JsonNode.DeepEquals(item, current[index]))
                |> Array.forall id)
        then
            Some(
                responseId,
                current
                |> Seq.skip baseline.Length
                |> Seq.map (fun item -> (nonNull item).DeepClone())
                |> Seq.toArray
            )
        else
            None

    // Routing belongs to an execution, not to the socket that first received it.
    type private TurnState() =
        let gate = obj ()
        let mutable value: string option = None
        member _.Value = lock gate (fun () -> value)

        member _.Remember token =
            lock gate (fun () ->
                if value.IsNone then
                    value <- Some token)

    type private SessionState =
        { headers: (string * string) list
          mutable httpOnly: bool
          mutable turn: (string * TurnState) option }

    /// A leased connection has one reader and one writer. A completed response is its only continuation baseline.
    type private Session() =
        let gate = obj ()
        let mutable socket: ClientWebSocket option = None
        let mutable disposed = false
        let mutable headers: (string * string) list = []
        let mutable previous: (JsonObject * Continuation) option = None

        let reset () =
            previous <- None

            socket
            |> Option.iter (fun value ->
                value.Abort()
                value.Dispose())

            socket <- None

        member _.Read
            (
                configuration: ProviderConfiguration,
                session,
                authorization: ProviderHttp.RequestAuthorization,
                state: SessionState,
                turnState: TurnState,
                body: string,
                onData: string -> bool,
                completed: unit -> Continuation option,
                cancellation: CancellationToken
            ) =
            task {
                cancellation.ThrowIfCancellationRequested()
                let subscription = ProviderKind.isCodex configuration.kind

                lock gate (fun () ->
                    ObjectDisposedException.ThrowIf(disposed, typeof<Session>)

                    if headers <> authorization.headers then
                        reset ()
                        headers <- authorization.headers

                    if not configuration.capabilities.websockets then
                        reset ())

                let receiveHeaders (values: seq<KeyValuePair<string, IEnumerable<string>>>) =
                    if subscription then
                        values
                        |> Seq.tryFind (fun pair ->
                            pair.Key.Equals("x-codex-turn-state", StringComparison.OrdinalIgnoreCase))
                        |> Option.bind (fun pair -> pair.Value |> Seq.tryHead)
                        |> Option.iter turnState.Remember

                let routedAuthorization () =
                    match turnState.Value with
                    | Some value ->
                        { authorization with
                            headers = ("x-codex-turn-state", value) :: authorization.headers }
                    | None -> authorization

                let full = (JsonNode.Parse(body) |> nonNull).AsObject()

                if subscription then
                    full["client_metadata"] <- metadata session

                let attempt canRecover =
                    task {
                        if not state.httpOnly && configuration.capabilities.websockets then
                            let current =
                                lock gate (fun () ->
                                    ObjectDisposedException.ThrowIf(disposed, typeof<Session>)

                                    match socket with
                                    | Some value when value.State = WebSocketState.Open -> value
                                    | _ ->
                                        reset ()
                                        let value = new ClientWebSocket()
                                        value.Options.CollectHttpResponseDetails <- true

                                        for name, valueText in (routedAuthorization ()).headers do
                                            value.Options.SetRequestHeader(name, valueText)

                                        if subscription then
                                            value.Options.SetRequestHeader(
                                                "OpenAI-Beta",
                                                "responses_websockets=2026-02-06"
                                            )

                                        socket <- Some value
                                        value)

                            if current.State <> WebSocketState.Open then
                                let builder = UriBuilder(configuration.baseUrl.TrimEnd('/') + "/responses")
                                builder.Scheme <- if builder.Scheme = "https" then "wss" else "ws"

                                try
                                    do! current.ConnectAsync(builder.Uri, ProviderHttp.http, cancellation)
                                    current.HttpResponseHeaders |> Option.ofObj |> Option.iter receiveHeaders
                                with :? WebSocketException as failure ->
                                    if
                                        current.HttpStatusCode = HttpStatusCode.UpgradeRequired
                                        || (not subscription
                                            && (current.HttpStatusCode = HttpStatusCode.NotFound
                                                || current.HttpStatusCode = HttpStatusCode.MethodNotAllowed))
                                    then
                                        lock gate reset
                                        state.httpOnly <- true
                                    elif int current.HttpStatusCode >= 300 then
                                        use response = new HttpResponseMessage(current.HttpStatusCode)

                                        for values in current.HttpResponseHeaders |> Option.ofObj |> Option.toList do
                                            for header in values do
                                                response.Headers.TryAddWithoutValidation(header.Key, header.Value)
                                                |> ignore

                                        raise (ProviderHttp.statusFailure response "")
                                    else
                                        raise failure

                        if state.httpOnly || not configuration.capabilities.websockets then
                            do!
                                ProviderHttp.readSseWithHeaders
                                    configuration.maxResponseBytes
                                    (configuration.baseUrl.TrimEnd('/') + "/responses")
                                    (routedAuthorization ())
                                    (full.ToJsonString())
                                    subscription
                                    (fun response -> receiveHeaders response.Headers)
                                    onData
                                    cancellation

                            return false
                        else
                            let current = socket.Value
                            let request = properties full
                            request["type"] <- ProviderJson.text "response.create"

                            if subscription then
                                let clientMetadata = metadata session
                                request["client_metadata"] <- clientMetadata

                                clientMetadata["ws_request_header_x_openai_internal_codex_responses_lite"] <-
                                    ProviderJson.text "true"

                                turnState.Value
                                |> Option.iter (fun value ->
                                    clientMetadata["x-codex-turn-state"] <- ProviderJson.text value)
                            else
                                request.Remove "stream" |> ignore

                            match
                                previous
                                |> Option.bind (fun (request, response) -> incremental request response full)
                            with
                            | Some(id, input) ->
                                request["previous_response_id"] <- ProviderJson.text id
                                request["input"] <- JsonArray input
                            | None -> request["input"] <- (full["input"] |> nonNull).DeepClone()

                            // Consume the baseline before sending. A failed or cancelled request cannot retain it.
                            previous <- None
                            let bytes = Utf8.encode (request.ToJsonString())
                            do! current.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellation)
                            let buffer = Array.zeroCreate<byte> 8192
                            use message = new MemoryStream()
                            let mutable total = 0
                            let mutable reading = true
                            let mutable outputObserved = false
                            let mutable retry = false
                            let utf8 = UTF8Encoding(false, true)

                            while reading do
                                let! frame = current.ReceiveAsync(buffer.AsMemory(), cancellation)

                                if frame.MessageType = WebSocketMessageType.Close then
                                    raise (IOException "Responses socket closed before the response finished.")

                                if frame.MessageType <> WebSocketMessageType.Text then
                                    raise (JsonValue.InvalidJson "Unexpected binary provider frame.")

                                if frame.Count > configuration.maxResponseBytes - total then
                                    raise (InvalidDataException "Responses payload exceeds its byte limit.")

                                total <- total + frame.Count
                                message.Write(buffer, 0, frame.Count)

                                if frame.EndOfMessage then
                                    let payload =
                                        try
                                            utf8.GetString(message.GetBuffer(), 0, int message.Length)
                                        with :? DecoderFallbackException ->
                                            raise (InvalidDataException "Responses returned invalid UTF-8.")

                                    message.SetLength 0L
                                    let value = ProviderJson.parse payload
                                    let kind = JsonValue.optionalString value "type" |> Option.defaultValue ""

                                    if subscription && kind = "response.metadata" then
                                        JsonValue.field value "headers"
                                        |> Option.bind turnHeader
                                        |> Option.iter turnState.Remember

                                    let code =
                                        JsonValue.field value "error"
                                        |> Option.bind (fun error -> JsonValue.optionalString error "code")

                                    if
                                        canRecover
                                        && not outputObserved
                                        && kind = "error"
                                        && (code = Some "previous_response_not_found"
                                            || code = Some "websocket_connection_limit_reached")
                                    then
                                        retry <- true
                                        reading <- false
                                    elif
                                        not outputObserved
                                        && kind = "error"
                                        && ProviderHttp.responseStatus value = Some 401L
                                    then
                                        raise (
                                            ProviderHttp.ProviderUnauthorized
                                                "Responses rejected the request credential."
                                        )
                                    else
                                        outputObserved <-
                                            outputObserved
                                            || kind.StartsWith("response.output", StringComparison.Ordinal)
                                            || kind.StartsWith("response.reasoning", StringComparison.Ordinal)
                                            || kind.StartsWith("response.refusal", StringComparison.Ordinal)
                                            || kind.StartsWith("response.function_call", StringComparison.Ordinal)

                                        reading <- onData payload

                            if retry then
                                lock gate reset
                            else
                                previous <- completed () |> Option.map (fun response -> full, response)

                            return retry
                    }

                try
                    let! retry = attempt true

                    if retry then
                        let! _ = attempt false
                        ()
                with failure ->
                    match failure with
                    | :? WebSocketException
                    | :? IOException -> state.httpOnly <- true
                    | _ -> ()

                    lock gate reset
                    return raise failure
            }

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    disposed <- true
                    reset ())

    /// The host bounds idle sockets using its existing model concurrency limit.
    /// Concurrent leases never share a socket, including overlapping requests for the same Session.
    type Pool(maximumIdle: int) =
        let gate = obj ()

        let idle =
            LinkedList<(ProviderKind * string * string option * string option * SessionId) * Session>()

        let states =
            Dictionary<ProviderKind * string * string option * string option * SessionId, SessionState>()

        let active = HashSet<Session>()
        let mutable disposed = false

        do
            if maximumIdle < 0 then
                invalidArg (nameof maximumIdle) "Idle connection capacity must not be negative."

        member _.ForgetSession session =
            lock gate (fun () ->
                for key in
                    states.Keys
                    |> Seq.filter (fun (_, _, _, _, owner) -> owner = session)
                    |> Seq.toArray do
                    states.Remove key |> ignore

                for pair in
                    idle
                    |> Seq.filter (fun ((_, _, _, _, owner), _) -> owner = session)
                    |> Seq.toArray do
                    idle.Remove pair |> ignore
                    (snd pair :> IDisposable).Dispose())

        member _.Read
            (
                configuration: ProviderConfiguration,
                session,
                execution,
                authorization: ProviderHttp.RequestAuthorization,
                body,
                onData,
                completed,
                cancellation: CancellationToken
            ) =
            task {
                cancellation.ThrowIfCancellationRequested()

                let key =
                    configuration.kind,
                    configuration.baseUrl,
                    configuration.authFile,
                    configuration.keyEnvironment,
                    session

                let connection, state, turnState =
                    lock gate (fun () ->
                        ObjectDisposedException.ThrowIf(disposed, typeof<Pool>)

                        let state =
                            match states.TryGetValue key with
                            | true, state when state.headers = authorization.headers -> state
                            | _ ->
                                let state =
                                    { headers = authorization.headers
                                      httpOnly = false
                                      turn = None }

                                if maximumIdle > 0 then
                                    states[key] <- state

                                state

                        let turnState =
                            match state.turn with
                            | Some(owner, route) when owner = execution -> route
                            | _ ->
                                let route = TurnState()
                                state.turn <- Some(execution, route)
                                route

                        let selected = idle |> Seq.tryFind (fun (owner, _) -> owner = key)

                        let value =
                            match selected with
                            | Some pair ->
                                idle.Remove pair |> ignore
                                snd pair
                            | None -> new Session()

                        active.Add value |> ignore
                        value, state, turnState)

                try
                    do!
                        connection.Read(
                            configuration,
                            session,
                            authorization,
                            state,
                            turnState,
                            body,
                            onData,
                            completed,
                            cancellation
                        )
                finally
                    lock gate (fun () ->
                        active.Remove connection |> ignore

                        let retained =
                            match states.TryGetValue key with
                            | true, current -> Object.ReferenceEquals(current, state)
                            | _ -> false

                        if disposed || not retained then
                            (connection :> IDisposable).Dispose()
                        else
                            match idle |> Seq.tryFind (fun (owner, _) -> owner = key) with
                            | Some pair ->
                                idle.Remove pair |> ignore
                                (snd pair :> IDisposable).Dispose()
                            | None -> ()

                            idle.AddLast((key, connection)) |> ignore

                            while idle.Count > maximumIdle do
                                let _, oldest = (nonNull idle.First).Value
                                idle.RemoveFirst()
                                (oldest :> IDisposable).Dispose())
            }

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    disposed <- true

                    for _, connection in idle do
                        (connection :> IDisposable).Dispose()

                    for connection in active do
                        (connection :> IDisposable).Dispose()

                    idle.Clear()
                    states.Clear())

    // One-shot callers explicitly scope their connection; hosted adapters use the shared pool.
    let read configuration session authorization body onData cancellation =
        task {
            use pool = new Pool(0)
            do! pool.Read(configuration, session, "", authorization, body, onData, (fun () -> None), cancellation)
        }
