module Galatea.Program

open System
open System.IO
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Cli
open Galatea.Engine
open Galatea.Server

let private engine home =
    let config =
        Config.loadConfig home |> Result.defaultWith (InvalidDataException >> raise)

    new SessionEngine(home, config)

let private serve home (options: Listener) ct =
    task {
        let owner = engine home

        use! host =
            task {
                try
                    return!
                        Host.StartAsync(
                            home,
                            owner,
                            ?listenTcp = options.endpoint,
                            ?tokenFile = options.tokenFile,
                            binaryHash = LocalServer.binaryHash.Value,
                            ct = ct
                        )
                with ex ->
                    do! owner.DisposeAsync()
                    ExceptionDispatchInfo.Throw ex
                    return Unchecked.defaultof<Host>
            }

        host.TcpEndpoint
        |> Option.iter (fun ep -> Console.Error.WriteLine($"Listening on {ep}"))

        do! host.Completion.WaitAsync ct
        return 0
    }

let private manageServer home action ct =
    let start options restart =
        task {
            match! LocalServer.health home ct with
            | Some _ when restart -> do! Client.stop home true ct
            | Some _ -> raise (IOException "Server already running.")
            | None -> ()

            do! LocalServer.start home options ct
            return 0
        }

    task {
        match action with
        | Start(true, options) -> return! serve home options ct
        | Start(false, options) -> return! start options false
        | Restart options -> return! start options true
        | Stop idle ->
            do! Client.stop home idle ct
            return 0
        | Status ->
            match! LocalServer.health home ct with
            | None -> return fail "Server is not running."
            | Some h ->
                Console.WriteLine(
                    $"protocolVersion={h.protocolVersion} binaryHash={h.binaryHash} activeSessions={h.activeSessions} draining={h.draining} hasTcpListener={h.hasTcpListener}"
                )

                return 0
    }

let private run home command ct =
    let connect connection startIfMissing action =
        task {
            let! server =
                match connection with
                | Remote(url, token) -> Task.FromResult(Some(Client.connectRemote url (Maintenance.bearer home token)))
                | Standalone -> Task.FromResult None
                | Local ->
                    task {
                        let! active = LocalServer.ensure home startIfMissing ct
                        return if active then Some(Client.connectUnix home) else None
                    }

            match server with
            | Some connection ->
                use _owner = connection
                return! action connection.engine (Some connection.manageSchedules)
            | None ->
                use owner = engine home
                return! action (InProcessEngineClient.create owner) None
        }

    match command with
    | Help ->
        Console.WriteLine usage
        Task.FromResult 0
    | Print(connection, options) ->
        let route =
            match connection, options.session with
            | Local, Create _ -> Standalone
            | Local, Resume _
            | Standalone, _
            | Remote _, _ -> connection

        task {
            try
                return! connect route false (fun client _ -> Cli.print options client ct)
            // boundary: Emit a terminal result even if configuration or connection setup fails.
            with ex ->
                return Cli.startupFailure options ex ct
        }
    | Interactive(connection, selection, noAlt) ->
        connect connection true (fun client manageSchedules ->
            task {
                let! id = selectSession client selection ct

                return!
                    Tui.Interactive.run
                        { sessionId = id; noAltScreen = noAlt }
                        connection.IsRemote
                        client
                        manageSchedules
                        ct
            })
    | Background(connection, spec, prompt) ->
        connect connection true (fun client _ ->
            task {
                let! s = client.createSession spec ct
                let! reply = client.sendCommand s.meta.id (SessionCommand.UserInput(prompt, [])) ct
                requireAccepted reply
                Console.WriteLine s.meta.id
                return 0
            })
    | Agents connection -> connect connection true (fun client _ -> agents client ct)
    | Logs(connection, id, follow) -> connect connection true (fun client _ -> logs client id follow ct)
    | StopSession(connection, id, delete) ->
        connect connection true (fun client _ ->
            task {
                if delete then
                    do! client.deleteSession id ct
                else
                    let! reply = client.sendCommand id SessionCommand.Cancel ct
                    requireAccepted reply

                return 0
            })
    | Schedules(connection, op) -> connect connection true (fun _ manageSchedules -> schedules manageSchedules op ct)
    | Server action -> manageServer home action ct
    | Auth(action, file) -> Maintenance.auth home action file ct
    | Doctor -> Maintenance.doctor home ct
    | Setup -> Maintenance.setup home ct
    | Clean(Delete id) ->
        connect Local false (fun client _ ->
            task {
                do! client.deleteSession id ct
                return 0
            })
    | Clean(Prune | All as target) -> Maintenance.prune home (target = All) ct

[<EntryPoint>]
let main argv =
    use cancellation = new CancellationTokenSource()

    try
        UnixFileStatus.raiseOpenFileLimit ()

        match Avatar.WorkerProcess.tryRun argv with
        | Some result -> result
        | None ->
            match Cli.parse argv with
            | Error why -> fail why
            | Ok command ->
                use _signals =
                    Console.CancelKeyPress.Subscribe(fun e ->
                        e.Cancel <- true
                        cancellation.Cancel())

                (run (Config.galateaHome ()) command cancellation.Token).GetAwaiter().GetResult()
    with
    | :? OperationCanceledException when cancellation.IsCancellationRequested -> 4
    | :? OperationCanceledException as ex -> fail $"galatea: Request timed out. {ex.Message}"
    // boundary: Translate startup, transport and file failures at the process boundary.
    | ex -> fail $"galatea: {ex.Message}"
