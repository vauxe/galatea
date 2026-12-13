module Galatea.Server.Client

open System
open System.Collections.Generic
open System.IO
open System.IO.Pipelines
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Net.Sockets
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Engine
open Galatea.Server
open Galatea.Server.ServerSocket

let private handler () =
    new SocketsHttpHandler(
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds 10.,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds 30.
    )

let private httpClient (handler: SocketsHttpHandler) baseUrl =
    new HttpClient(
        handler,
        BaseAddress = baseUrl,
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestVersion = HttpVersion.Version11,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        MaxResponseContentBufferSize = int64 Api.responseLimit
    )

let private openUnix home pinned =
    let path = socketPath home
    verify path |> ignore
    let transport = handler ()

    transport.ConnectCallback <-
        fun _ ct ->
            ValueTask<Stream>(
                task {
                    let before = verify path

                    if
                        pinned
                        |> Option.exists (fun original -> not (UnixFileStatus.sameEntry before original))
                    then
                        raise (IOException "Server changed during shutdown.")

                    let socket =
                        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                    try
                        do! socket.ConnectAsync(UnixDomainSocketEndPoint path, ct)

                        if not (UnixFileStatus.sameEntry before (verify path)) then
                            raise (IOException "Server socket changed.")

                        return new NetworkStream(socket, true) :> Stream
                    with ex ->
                        socket.Dispose()
                        ExceptionDispatchInfo.Throw ex
                        return Stream.Null
                }
            )

    httpClient transport (Uri "http://localhost/v1/")

let private unix home = openUnix home None

let private request meth (path: string) (content: HttpContent option) =
    let message =
        new HttpRequestMessage(
            meth,
            path,
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        )

    content |> Option.iter (fun c -> message.Content <- c)
    message

let private json write value =
    let content = new ByteArrayContent(Api.encode write value)
    content.Headers.ContentType <- MediaTypeHeaderValue "application/json"
    Some(content :> HttpContent)

let private ensure (response: HttpResponseMessage) (ct: CancellationToken) =
    task {
        if not response.IsSuccessStatusCode then
            do! response.Content.LoadIntoBufferAsync(int64 Api.jsonLimit, ct)
            let! bytes = response.Content.ReadAsByteArrayAsync ct

            let message =
                try
                    Api.decode Api.error bytes
                with :? JsonException ->
                    $"HTTP {int response.StatusCode}"

            raise (HttpRequestException(message, null, Nullable response.StatusCode))
    }

let private send (http: HttpClient) meth path content read (ct: CancellationToken) =
    task {
        use message = request meth path content
        use! response = http.SendAsync(message, ct)
        do! ensure response ct
        let! bytes = response.Content.ReadAsByteArrayAsync ct
        return read bytes
    }

let private get http path read ct =
    send http HttpMethod.Get path None (Api.decode read) ct

let private segment (id: string) =
    if
        id = "."
        || id = ".."
        || String.IsNullOrWhiteSpace id
        || id.Contains '/'
        || id.Contains '\\'
    then
        invalidArg "id" "Invalid path segment."

    Uri.EscapeDataString id

let private session id = "sessions/" + segment id

let private cursor id route (after: int64) =
    $"{session id}/{route}?afterSeq={after}"

let private subscribe (http: HttpClient) id after (ct: CancellationToken) =
    { new IAsyncEnumerable<ServerEvent> with
        member _.GetAsyncEnumerator token =
            let linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token)
            let ct = linked.Token
            let mutable active: (HttpResponseMessage * PipeReader) option = None
            let mutable current = ServerEvent.Error "No current event."

            let openStream () =
                task {
                    use message = request HttpMethod.Get (cursor id "events" after) None
                    message.Headers.Accept.Add(MediaTypeWithQualityHeaderValue "text/event-stream")
                    let! response = http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct)

                    try
                        do! ensure response ct

                        match response.Content.Headers.ContentType with
                        | NonNull mime when
                            String.Equals(mime.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
                            ->
                            ()
                        | _ -> raise (InvalidDataException "Expected an SSE response.")

                        let! stream = response.Content.ReadAsStreamAsync ct
                        let pipe = PipeReader.Create stream
                        active <- Some(response, pipe)
                        return pipe
                    with ex ->
                        response.Dispose()
                        ExceptionDispatchInfo.Throw ex
                        return Unchecked.defaultof<PipeReader>
                }

            let dispose =
                lazy
                    (task {
                        use _source = linked
                        linked.Cancel()

                        match active with
                        | None -> ()
                        | Some(response, pipe) ->
                            use _response = response
                            do! pipe.CompleteAsync()
                    })

            { new IAsyncEnumerator<ServerEvent> with
                member _.Current = current

                member _.MoveNextAsync() =
                    ValueTask<bool>(
                        task {
                            let! pipe =
                                match active with
                                | Some(_, pipe) -> Task.FromResult pipe
                                | None -> openStream ()

                            let! next = Api.nextEvent Api.responseLimit pipe ct

                            match next with
                            | Some value ->
                                current <- value
                                return true
                            | None -> return false
                        }
                    )

                member _.DisposeAsync() = ValueTask(dispose.Value)
            }
    }

let private client (http: HttpClient) local : EngineClient =
    let outgoing (s: SessionCreate) =
        if local then s else { s with env = Map.empty }

    let post path content read ct =
        send http HttpMethod.Post path content (Api.decode read) ct

    let schedules op ct =
        let path id = "schedules/" + segment id

        match op with
        | ScheduleOp.List -> get http "schedules" Api.schedules ct
        | ScheduleOp.Add e ->
            let entry = { e with session = outgoing e.session }
            post "schedules" (json ScheduleJson.writeEntry entry) Api.schedules ct
        | ScheduleOp.Remove id -> send http HttpMethod.Delete (path id) None (Api.decode Api.schedules) ct
        | ScheduleOp.Run id -> post (path id + "/run") None Api.schedules ct

    {
        listModels = get http "models" Api.models
        listSessions = get http "sessions" Api.sessions
        createSession = fun s ct -> post "sessions" (json ScheduleJson.writeSession (outgoing s)) Api.summary ct
        deleteSession = fun id ct -> send http HttpMethod.Delete (session id) None ignore ct
        sendCommand = fun id cmd ct -> post (session id + "/command") (json Api.writeCommand cmd) Api.reply ct
        getBoard = fun id after ct -> get http (cursor id "board" after) Api.board ct
        getHistory = fun id after ct -> get http (cursor id "history" after) Api.history ct
        uploadMedia =
            fun id upload ct ->
                let content = new ByteArrayContent(upload.bytes)
                content.Headers.ContentType <- MediaTypeHeaderValue "application/octet-stream"
                post (session id + "/media") (Some content) Api.media ct
        getMedia =
            fun id fileId ct ->
                let stream (bytes: byte[]) =
                    if bytes.Length > Api.mediaLimit then
                        raise (InvalidDataException "Media too large.")

                    new MemoryStream(bytes, false) :> Stream

                send http HttpMethod.Get (session id + "/media/" + segment fileId) None stream ct
        subscribe = subscribe http
        manageSchedules = schedules
    }

let connectUnix (home: string) : EngineClient = client (unix home) true

let connectRemote (baseUrl: Uri) (bearerToken: string) : EngineClient =
    if
        not baseUrl.IsAbsoluteUri
        || baseUrl.UserInfo <> ""
        || baseUrl.Query <> ""
        || baseUrl.Fragment <> ""
    then
        invalidArg "baseUrl" "Expected an absolute server URL without credentials, query or fragment."

    let local =
        match IPAddress.TryParse baseUrl.IdnHost with
        | true, NonNull ip -> IPAddress.IsLoopback ip
        | _ -> baseUrl.IdnHost = "localhost"

    if baseUrl.Scheme <> "https" && not (local && baseUrl.Scheme = "http") then
        invalidArg "baseUrl" "Non-loopback servers require HTTPS."

    if String.IsNullOrWhiteSpace bearerToken then
        invalidArg "bearerToken" "Bearer token required."

    let header = AuthenticationHeaderValue("Bearer", bearerToken)
    let http = httpClient (handler ()) (Uri(baseUrl.AbsoluteUri.TrimEnd('/') + "/v1/"))
    http.DefaultRequestHeaders.Authorization <- header

    if local then
        http.DefaultRequestHeaders.Host <- $"{baseUrl.Host}:{baseUrl.Port}"

    client http false

let getHealth (home: string) (ct: CancellationToken) : Task<HealthInfo> =
    task {
        use http = unix home
        return! get http "health" Api.health ct
    }

let private shutdown (home: string) ifIdle expectedHash (ct: CancellationToken) =
    task {
        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
        deadline.CancelAfter(TimeSpan.FromSeconds 30.)
        let token = deadline.Token
        let path = socketPath home
        let original = verify path
        use http = openUnix home (Some original)
        let! health = get http "health" Api.health token

        if
            expectedHash
            |> Option.exists (fun hash -> health.hasTcpListener || health.binaryHash = hash)
        then
            return false
        else
            let route = if ifIdle then "shutdown?ifIdle=true" else "shutdown"
            use message = request HttpMethod.Post route None
            use! response = http.SendAsync(message, token)

            if response.StatusCode = HttpStatusCode.Conflict then
                return false
            else
                do! ensure response token

                while UnixFileStatus.pathStatus path
                      |> Option.exists (UnixFileStatus.sameEntry original) do
                    do! Task.Delay(10, token)

                let! acquired =
                    UnixFileStatus.acquireLockAsync
                        (Path.Combine(home, "server.lock"))
                        (TimeSpan.FromMilliseconds 10.)
                        token

                use _probe = acquired |> Result.defaultWith (UnixFileStatus.lockException >> raise)
                return true
    }

let stop (home: string) (ifIdle: bool) (ct: CancellationToken) : Task<unit> =
    task {
        let! stopped = shutdown home ifIdle None ct

        if not stopped then
            raise (IOException "Sessions active. Server left running.")
    }

/// True only after an outdated, idle Unix-only server released its socket and server lock.
let tryIdleUpgradeRestart (home: string) (expectedBinaryHash: string) (ct: CancellationToken) : Task<bool> =
    shutdown home true (Some expectedBinaryHash) ct
