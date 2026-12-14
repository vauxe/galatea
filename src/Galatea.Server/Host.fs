namespace Galatea.Server

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Engine
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Connections
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

module Protocol =
    let version = 2

    let canUpgrade binaryHash (info: HealthInfo) =
        not info.hasTcpListener
        && (info.protocolVersion < version
            || (info.protocolVersion = version && info.binaryHash <> binaryHash))

    let requireCompatible (info: HealthInfo) =
        if info.protocolVersion <> version then
            raise (
                InvalidDataException
                    $"Incompatible server protocol {info.protocolVersion}. Expected {version}. Please restart with a compatible server."
            )

module private Http =
    let json (ctx: HttpContext) write value =
        let data = Api.encode write value
        ctx.Response.ContentType <- "application/json"
        ctx.Response.ContentLength <- Nullable(int64 data.Length)
        ctx.Response.Body.WriteAsync(ReadOnlyMemory data, ctx.RequestAborted).AsTask()

    let error (ctx: HttpContext) code message =
        if ctx.Response.HasStarted then
            ctx.Abort()
            Task.CompletedTask
        else
            ctx.Response.StatusCode <- code
            json ctx Api.writeError message

    let body (ctx: HttpContext) limit =
        task {
            let feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() |> nonNull
            feature.MaxRequestBodySize <- Nullable(int64 limit)

            if ctx.Request.ContentLength.GetValueOrDefault() > int64 limit then
                raise (Microsoft.AspNetCore.Http.BadHttpRequestException("Request too large.", 413))

            use buffer = new MemoryStream()
            do! ctx.Request.Body.CopyToAsync(buffer, ctx.RequestAborted)
            return buffer.ToArray()
        }

    let input ctx read =
        task {
            let! bytes = body ctx Api.jsonLimit
            return Api.decode read bytes
        }

    let id (ctx: HttpContext) = string ctx.Request.RouteValues["id"]

    let after (ctx: HttpContext) =
        match ctx.Request.Query["afterSeq"].ToString() with
        | "" -> 0L
        | s ->
            match Int64.TryParse s with
            | true, n when n >= 0L -> n
            | _ -> raise (Microsoft.AspNetCore.Http.BadHttpRequestException "Invalid afterSeq.")

    let tcp (ctx: HttpContext) =
        not (isNull ctx.Connection.LocalIpAddress)

    let middleware (secret: byte[]) (ctx: HttpContext) (next: RequestDelegate) : Task =
        task {
            let sessionRoute () =
                ctx.Request.Path.StartsWithSegments(PathString "/v1/sessions")
                && ctx.Request.RouteValues.ContainsKey "id"

            try
                if tcp ctx then
                    let bound =
                        IPEndPoint(nonNull ctx.Connection.LocalIpAddress, ctx.Connection.LocalPort)

                    let headers = ctx.Request.Headers

                    if headers.Host.ToString() <> bound.ToString() then
                        do! error ctx 421 "Host mismatch."
                    elif
                        secret.Length = 0
                        || not (
                            CryptographicOperations.FixedTimeEquals(
                                secret,
                                Encoding.UTF8.GetBytes(headers.Authorization.ToString())
                            )
                        )
                    then
                        ctx.Response.Headers.WWWAuthenticate <- "Bearer"
                        do! error ctx 401 "Bearer token required."
                    else
                        do! next.Invoke ctx
                else
                    do! next.Invoke ctx
            with
            | :? OperationCanceledException when ctx.RequestAborted.IsCancellationRequested -> ()
            | :? Microsoft.AspNetCore.Http.BadHttpRequestException as e -> do! error ctx e.StatusCode e.Message
            | :? UnauthorizedAccessException -> do! error ctx 403 "Access denied."
            | :? JsonException
            | :? InvalidDataException
            | :? ArgumentException as e -> do! error ctx 400 e.Message
            | :? InvalidOperationException as e -> do! error ctx 409 e.Message
            | :? IOException when ctx.RequestAborted.IsCancellationRequested -> ()
            | :? FileNotFoundException
            | :? DirectoryNotFoundException as e -> do! error ctx 404 e.Message
            // Session reads report a concurrent deletion as a conflict. After deletion,
            // the journal carries ENOENT through a string Result.
            | :? IOException as e when e.Message = "Session is being deleted." && sessionRoute () ->
                do! error ctx 409 e.Message
            | :? IOException as e when e.Message = "File not found." && sessionRoute () ->
                do! error ctx 404 "Session not found."
            // boundary: never expose internal exception details or write JSON into an open SSE stream.
            | ex ->
                Console.Error.WriteLine(ex.Message)
                do! error ctx 500 "Server error."
        }

    let events (engine: SessionEngine) (stopping: CancellationToken) (ctx: HttpContext) =
        task {
            use linked =
                CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stopping)

            let ct = linked.Token
            use stream = engine.Subscribe(id ctx, after ctx, ct).GetAsyncEnumerator ct
            let response = ctx.Response
            response.ContentType <- "text/event-stream"
            response.Headers.CacheControl <- "no-cache"
            response.Headers["X-Accel-Buffering"] <- "no"

            let send data =
                task {
                    linked.CancelAfter(TimeSpan.FromSeconds 30.)
                    do! response.Body.WriteAsync(ReadOnlyMemory<byte>(data), ct)
                    do! response.Body.FlushAsync ct
                    linked.CancelAfter Timeout.InfiniteTimeSpan
                }

            try
                let mutable more = true

                while more do
                    let pending = stream.MoveNextAsync().AsTask()

                    while not pending.IsCompleted do
                        try
                            let! _ = pending.WaitAsync(TimeSpan.FromSeconds 15., ct)
                            ()
                        with :? TimeoutException ->
                            do! send ": keepalive\n\n"B

                    let! ready = pending
                    more <- ready

                    if ready then
                        do! send (Api.frame stream.Current)
            with
            | :? OperationCanceledException when ct.IsCancellationRequested ->
                if not (stopping.IsCancellationRequested || ctx.RequestAborted.IsCancellationRequested) then
                    ctx.Abort()
            | :? IOException when response.HasStarted -> ctx.Abort()
        }

    let routes (app: WebApplication) (engine: SessionEngine) (scheduler: Scheduler) hash hasTcpListener =
        let get path f =
            app.MapGet("/v1/" + path, RequestDelegate f) |> ignore

        let post path f =
            app.MapPost("/v1/" + path, RequestDelegate f) |> ignore

        let delete path f =
            app.MapDelete("/v1/" + path, RequestDelegate f) |> ignore

        let respond ctx write (work: Task<'a>) : Task =
            task {
                let! result = work
                do! json ctx write result
            }

        get "health" (fun ctx ->
            json
                ctx
                Api.writeHealth
                {
                    protocolVersion = Protocol.version
                    binaryHash = hash
                    activeSessions = engine.ActiveSessionCount()
                    draining = engine.IsDraining
                    hasTcpListener = hasTcpListener
                })

        get "models" (fun ctx -> respond ctx Api.writeModels (engine.ListModels ctx.RequestAborted))

        post "shutdown" (fun ctx ->
            let query = ctx.Request.Query

            let mode =
                if query.ContainsKey "ifIdle" then
                    query["ifIdle"].ToString()
                else
                    "false"

            match mode with
            | "true" when not (scheduler.TryBeginIdleDrain()) -> error ctx 409 "Sessions active."
            | "false"
            | "true" ->
                ctx.Response.OnCompleted(fun () ->
                    app.Lifetime.StopApplication()
                    Task.CompletedTask)

                json ctx Api.writeReply CommandReply.Accepted
            | _ -> error ctx 400 "Invalid ifIdle.")

        get "sessions" (fun ctx -> respond ctx Api.writeSessions (engine.ListSessions ctx.RequestAborted))

        let local (ctx: HttpContext) (s: SessionCreate) =
            if tcp ctx then { s with env = Map.empty } else s

        post "sessions" (fun ctx ->
            task {
                let! request = input ctx SessionCreate.read
                do! respond ctx Api.writeSummary (engine.CreateSession(local ctx request, ctx.RequestAborted))
            })

        delete "sessions/{id}" (fun ctx ->
            task {
                do! engine.DeleteSession(id ctx, ctx.RequestAborted)
                ctx.Response.StatusCode <- 204
            })

        get "sessions/{id}/board" (fun ctx ->
            respond ctx Api.writeBoard (engine.GetBoard(id ctx, after ctx, ctx.RequestAborted)))

        get "sessions/{id}/history" (fun ctx ->
            respond ctx Api.writeHistory (engine.GetHistory(id ctx, after ctx, ctx.RequestAborted)))

        get "sessions/{id}/runs/{runId}" (fun ctx ->
            let runId = string ctx.Request.RouteValues["runId"]
            respond ctx Api.writeRunState (engine.GetRun(id ctx, runId, ctx.RequestAborted)))

        post "sessions/{id}/command" (fun ctx ->
            task {
                let! command = input ctx (Api.command (id ctx))
                do! respond ctx Api.writeReply (engine.SendCommand(id ctx, command, ctx.RequestAborted))
            })

        post "sessions/{id}/media" (fun ctx ->
            task {
                let! bytes = body ctx Api.mediaLimit
                do! respond ctx MediaRef.write (engine.UploadMedia(id ctx, { bytes = bytes }, ctx.RequestAborted))
            })

        get "sessions/{id}/media/{fileId}" (fun ctx ->
            task {
                use! stream =
                    engine.GetMedia(id ctx, string ctx.Request.RouteValues["fileId"], ctx.RequestAborted)

                ctx.Response.ContentType <- "application/octet-stream"
                ctx.Response.ContentLength <- Nullable stream.Length
                do! stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted)
            })

        get "sessions/{id}/events" (fun ctx -> events engine app.Lifetime.ApplicationStopping ctx)

        let manage (ctx: HttpContext) op =
            respond ctx Api.writeSchedules (scheduler.Manage(op, ctx.RequestAborted))

        get "schedules" (fun ctx -> manage ctx ScheduleOp.List)

        post "schedules" (fun ctx ->
            task {
                let! entry = input ctx ScheduleJson.entry

                do!
                    manage
                        ctx
                        (ScheduleOp.Add
                            { entry with
                                session = local ctx entry.session
                            })
            })

        delete "schedules/{id}" (fun ctx -> manage ctx (ScheduleOp.Remove(id ctx)))
        post "schedules/{id}/run" (fun ctx -> manage ctx (ScheduleOp.Run(id ctx)))

module internal ServerSocket =
    [<DllImport("libc", ExactSpelling = true)>]
    extern int private access([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int mode)

    let private owned mode (s: UnixFileStatus.FileStatus) =
        int s.mode = mode && s.owner = UnixFileStatus.geteuid ()

    let private privateDir path =
        UnixFileStatus.pathStatus path |> Option.exists (owned 0o40700)

    let socketPath (home: string) =
        let home =
            HostPaths.resolveRealPath home |> Result.defaultWith (IOException >> raise)

        let direct = Path.Combine(home, "server.sock")

        if Encoding.UTF8.GetByteCount direct <= 100 then
            direct
        else
            let digest = SHA256.HashData(Encoding.UTF8.GetBytes home)

            let name =
                $"galatea-{UnixFileStatus.geteuid ()}-{Convert.ToHexString(digest, 0, 6)}"

            let under (root: string) = Path.Combine(root, name, "server.sock")

            match Environment.GetEnvironmentVariable "XDG_RUNTIME_DIR" with
            | NonNull root when
                Path.IsPathFullyQualified root
                && Encoding.UTF8.GetByteCount(under root) <= 100
                && access (root, 3) = 0 // W_OK | X_OK
                && privateDir root
                ->
                under root
            | _ -> under "/tmp"

    let verify (path: string) =
        match UnixFileStatus.pathStatus path with
        | None -> raise (FileNotFoundException("No Galatea server socket.", path))
        | Some s when owned 0o140600 s && privateDir (Path.GetDirectoryName path |> nonNull) -> s
        | Some _ -> raise (UnauthorizedAccessException "Expected a user-owned 0600 socket in a private directory.")

    let prepareDirectory (path: string) =
        let directory = Path.GetDirectoryName path |> nonNull
        let create = UnixFileStatus.pathStatus directory |> Option.isNone

        if create then
            UnixFileStatus.createPrivateDirectory directory

        if not (privateDir directory) then
            raise (UnauthorizedAccessException "Expected a user-owned 0700 socket directory.")

        { new IDisposable with
            member _.Dispose() =
                if create then
                    Directory.Delete directory
        }

    let bind (socket: Socket) (path: string) =
        let directory = Path.GetDirectoryName path |> nonNull

        let tmp =
            Path.Combine(directory, ".s" + Convert.ToHexString(RandomNumberGenerator.GetBytes 2))

        socket.Bind(UnixDomainSocketEndPoint tmp)

        try
            File.SetUnixFileMode(tmp, enum<UnixFileMode> 0o600)
            verify tmp |> ignore
            socket.Listen 128
            File.Move(tmp, path, true)
        with _ ->
            File.Delete tmp
            reraise ()

module private Listener =
    let bearer home tokenFile token =
        let path =
            Path.GetFullPath(defaultArg tokenFile (Path.Combine(home, "server.token")))

        let value =
            match
                token
                |> Option.orElseWith (fun () ->
                    Environment.GetEnvironmentVariable "GALATEA_SERVER_TOKEN" |> Option.ofObj)
            with
            | Some value -> value
            | None ->
                match UnixFileStatus.readOwned path 4096 true with
                | Some bytes -> Encoding.UTF8.GetString(bytes).TrimEnd('\n', '\r')
                | None ->
                    let generated = Convert.ToHexString(RandomNumberGenerator.GetBytes 32)

                    UnixFileStatus.atomicWrite path true (fun stream ->
                        stream.Write(Encoding.UTF8.GetBytes(generated + "\n")))

                    generated

        if
            String.IsNullOrWhiteSpace value
            || String.exists (fun c -> c < '!' || c > '~') value
        then
            invalidArg "token" "Invalid Bearer token."

        Encoding.UTF8.GetBytes("Bearer " + value)

    let build (socket: Socket) tcp =
        let builder = WebApplication.CreateSlimBuilder()
        builder.Configuration.Sources.Clear()
        builder.Logging.ClearProviders() |> ignore
        let mutable endpoint: ListenOptions option = None

        let http1 (options: ListenOptions) =
            options.Protocols <- HttpProtocols.Http1

        builder.WebHost.ConfigureKestrel(fun options ->
            options.AddServerHeader <- false
            options.Limits.MaxRequestBodySize <- Nullable(int64 Api.jsonLimit)
            options.ListenHandle(uint64 socket.Handle, Action<_> http1)

            tcp
            |> Option.iter (fun (address: IPEndPoint) ->
                options.Listen(
                    address,
                    fun o ->
                        http1 o
                        endpoint <- Some o
                )))
        |> ignore
        // Give the transport the original socket so there is exactly one SafeSocketHandle owner.
        builder.Services.Configure<SocketTransportOptions>(fun (options: SocketTransportOptions) ->
            let bind = options.CreateBoundListenSocket

            options.CreateBoundListenSocket <-
                fun ep ->
                    match ep with
                    | :? FileHandleEndPoint as fd when fd.FileHandle = uint64 socket.Handle -> socket
                    | _ -> bind.Invoke ep)
        |> ignore

        builder.Build(), fun () -> endpoint |> Option.map (fun o -> nonNull o.IPEndPoint)

    let hash () =
        use stream = File.OpenRead(nonNull Environment.ProcessPath)
        Convert.ToHexString(SHA256.HashData stream)

[<Sealed; NoEquality; NoComparison>]
type Host private (endpoint: IPEndPoint option, lifetime: IHostApplicationLifetime, completion: Task) =
    member _.TcpEndpoint = endpoint
    member _.Completion = completion

    member _.DisposeAsync() =
        if not completion.IsCompleted then
            lifetime.StopApplication()

        ValueTask completion

    interface IAsyncDisposable with
        member this.DisposeAsync() = this.DisposeAsync()

    static member StartAsync
        (
            home: string,
            engine: SessionEngine,
            ?listenTcp: IPEndPoint,
            ?binaryHash: string,
            ?tokenFile: string,
            ?token: string,
            ?ct: CancellationToken
        ) =
        let ct = defaultArg ct CancellationToken.None

        let ready =
            TaskCompletionSource<IPEndPoint option * IHostApplicationLifetime>(
                TaskCreationOptions.RunContinuationsAsynchronously
            )

        let serve () =
            task {
                ct.ThrowIfCancellationRequested()

                if
                    listenTcp
                    |> Option.exists (fun endpoint -> not (IPAddress.IsLoopback endpoint.Address))
                then
                    invalidArg "listenTcp" "Only loopback TCP addresses are supported."

                let home = Path.GetFullPath home
                Config.ensurePrivateDir home

                use _serverLease =
                    UnixFileStatus.tryAcquireLock (Path.Combine(home, "server.lock"))
                    |> Result.defaultWith (UnixFileStatus.lockException >> raise)

                let path = ServerSocket.socketPath home

                let secret =
                    match listenTcp with
                    | Some _ -> Listener.bearer home tokenFile token
                    | None -> [||]

                use socket =
                    new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                use _directory = ServerSocket.prepareDirectory path
                ServerSocket.bind socket path

                try
                    let onExit (cleanup: unit -> Task<unit>) =
                        { new IAsyncDisposable with
                            member _.DisposeAsync() = ValueTask(cleanup () :> Task)
                        }

                    // Async finally scopes unwind in reverse order. Ownership transfers at ready.
                    use _engine =
                        onExit (fun () ->
                            task {
                                if ready.Task.IsCompletedSuccessfully then
                                    do! engine.DisposeAsync()
                            })

                    use scheduler = new Scheduler(home, engine)
                    let app, endpoint = Listener.build socket listenTcp
                    use _app = onExit (fun () -> task { do! app.DisposeAsync() })

                    app.Use(Func<HttpContext, RequestDelegate, Task>(Http.middleware secret))
                    |> ignore

                    Http.routes app engine scheduler (Option.defaultWith Listener.hash binaryHash) listenTcp.IsSome
                    do! app.StartAsync ct
                    scheduler.Start()
                    ready.SetResult(endpoint (), app.Lifetime)
                    do! app.WaitForShutdownAsync()
                finally
                    File.Delete path
            }

        task {
            let completion = serve ()
            let! _ = Task.WhenAny(ready.Task :> Task, completion)

            if not ready.Task.IsCompleted then
                do! completion

            let! endpoint, lifetime = ready.Task
            return new Host(endpoint, lifetime, completion)
        }
