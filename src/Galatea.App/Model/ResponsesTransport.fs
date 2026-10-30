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
open Galatea.Runtime

module internal ResponsesTransport =
    type Continuation = string * JsonNode list

    let private properties (request: JsonObject) =
        let value = JsonObject()

        for pair in request do
            if pair.Key <> "input" then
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

    type private SessionState =
        { headers: (string * string) list
          mutable httpOnly: bool }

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
                authorization: ProviderHttp.RequestAuthorization,
                state: SessionState,
                body: string,
                onData: string -> bool,
                finish: unit -> 'response,
                completed: unit -> Continuation option,
                cancellation: CancellationToken
            ) =
            task {
                cancellation.ThrowIfCancellationRequested()

                lock gate (fun () ->
                    ObjectDisposedException.ThrowIf(disposed, typeof<Session>)

                    if headers <> authorization.headers then
                        reset ()
                        headers <- authorization.headers

                    if not configuration.capabilities.websockets then
                        reset ())

                let full = (JsonNode.Parse(body) |> nonNull).AsObject()
                let mutable submitted = false

                let rec attempt canRecover =
                    task {
                        // Each attempt follows either initial admission or a confirmed rejection.
                        submitted <- false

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

                                        for name, valueText in authorization.headers do
                                            value.Options.SetRequestHeader(name, valueText)

                                        socket <- Some value
                                        value)

                            if current.State <> WebSocketState.Open then
                                let builder = UriBuilder(configuration.baseUrl.TrimEnd('/') + "/responses")
                                builder.Scheme <- if builder.Scheme = "https" then "wss" else "ws"

                                try
                                    do! current.ConnectAsync(builder.Uri, ProviderHttp.http, cancellation)
                                with :? WebSocketException as failure ->
                                    if
                                        current.HttpStatusCode = HttpStatusCode.UpgradeRequired
                                        || current.HttpStatusCode = HttpStatusCode.NotFound
                                        || current.HttpStatusCode = HttpStatusCode.MethodNotAllowed
                                    then
                                        lock gate reset
                                        state.httpOnly <- true
                                    elif int current.HttpStatusCode >= 300 then
                                        use response = new HttpResponseMessage(current.HttpStatusCode)

                                        for values in current.HttpResponseHeaders |> Option.ofObj |> Option.toList do
                                            for header in values do
                                                response.Headers.TryAddWithoutValidation(header.Key, header.Value)
                                                |> ignore

                                        raise (ProviderErrors.statusFailure response "")
                                    else
                                        raise failure

                        if state.httpOnly || not configuration.capabilities.websockets then
                            submitted <- true

                            return!
                                ProviderHttp.readSse
                                    configuration.maxResponseBytes
                                    (configuration.baseUrl.TrimEnd('/') + "/responses")
                                    authorization
                                    (full.ToJsonString())
                                    onData
                                    finish
                                    cancellation
                        else
                            let current = socket.Value
                            let request = properties full
                            request["type"] <- ProviderJson.text "response.create"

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
                            submitted <- true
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
                                        && ProviderErrors.responseStatus value = Some 401
                                    then
                                        try
                                            ProviderErrors.checkResponseError value
                                        with ProviderErrors.Failure _ as failure ->
                                            if ProviderKind.isSubscription configuration.kind then
                                                raise failure
                                            else
                                                raise (ProviderErrors.notStarted failure)
                                    else
                                        outputObserved <- outputObserved || ProviderErrors.generated value

                                        reading <- onData payload

                            if retry then
                                lock gate reset
                                return! attempt false
                            else
                                let result = finish ()
                                previous <- completed () |> Option.map (fun response -> full, response)
                                return result
                    }

                try
                    return! attempt true
                with failure ->
                    match failure with
                    | :? WebSocketException
                    | :? IOException -> state.httpOnly <- true
                    | _ -> ()

                    lock gate reset

                    match failure with
                    | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                        return raise (OperationCanceledException cancellation)
                    | _ when not submitted -> return raise (ProviderErrors.notStarted failure)
                    | _ -> return raise failure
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
                authorization: ProviderHttp.RequestAuthorization,
                body,
                onData,
                finish,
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

                let connection, state =
                    lock gate (fun () ->
                        ObjectDisposedException.ThrowIf(disposed, typeof<Pool>)

                        let state =
                            match states.TryGetValue key with
                            | true, state when state.headers = authorization.headers -> state
                            | _ ->
                                let state =
                                    { headers = authorization.headers
                                      httpOnly = false }

                                if maximumIdle > 0 then
                                    states[key] <- state

                                state

                        let selected = idle |> Seq.tryFind (fun (owner, _) -> owner = key)

                        let value =
                            match selected with
                            | Some pair ->
                                idle.Remove pair |> ignore
                                snd pair
                            | None -> new Session()

                        active.Add value |> ignore
                        value, state)

                try
                    return!
                        connection.Read(
                            configuration,
                            authorization,
                            state,
                            body,
                            onData,
                            finish,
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
