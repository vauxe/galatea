namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

module internal AgentHost =
    let private limits =
        { maxParts = 32
          maxInlineUtf8Bytes = 65_536L
          maxReferencedBytes = 64L * 1024L * 1024L
          maxPreviewUtf8Bytes = 4096L }

    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp error

    let run directory workdir (input: Stream) (output: TextWriter) (cancellation: CancellationToken) =
        task {
            let outputGate = obj ()

            let send message =
                lock outputGate (fun () ->
                    output.WriteLine(Protocol.encode message)
                    output.Flush())

            try
                AgentDirectory.initialize directory
                let config = Config.load directory |> require
                use store = Store.openDirectory (Path.Combine(directory, "store")) |> require

                store.AbandonRunning(limits, Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                |> require

                let model = ProviderFactory.family limits config.model

                let notify =
                    function
                    | RuntimeEvent.Problem(_, detail) -> send (Notification.Problem { id = None; text = detail })
                    | RuntimeEvent.GoalChanged(session, position, goal) ->
                        send (Notification.Goal(SessionId.toText session, position, GoalPresentation.snapshot goal))
                    | RuntimeEvent.Delta delta ->
                        send (
                            Notification.Delta(
                                SessionId.toText delta.session,
                                CallId.toText delta.turn,
                                AttemptId.toText delta.attempt,
                                delta.reasoning,
                                delta.text
                            )
                        )
                    | RuntimeEvent.CallChanged(call, attempt, state) ->
                        let target =
                            match call.target with
                            | CallTarget.Model ->
                                match attempt |> Option.bind _.request |> Option.map _.purpose with
                                | Some(ModelPurpose.Compact _) -> "compact"
                                | Some(ModelPurpose.Assess _) -> "assessment"
                                | _ -> "model"
                            | CallTarget.Reply _ -> "reply"
                            | CallTarget.Tool(tool, _) -> tool.name

                        let state =
                            match state with
                            | CallState.Admitted -> "admitted"
                            | CallState.Running -> "running"
                            | CallState.Settled -> "settled"
                            | CallState.Blocked -> "blocked"

                        let sequence = attempt |> Option.map _.position |> Option.defaultValue call.position

                        send (
                            Notification.Call(
                                SessionId.toText call.session,
                                CallId.toText call.id,
                                target,
                                state,
                                sequence,
                                attempt |> Option.map (fun value -> AttemptId.toText value.id)
                            )
                        )

                let reply (call: Call) (attempt: Attempt) body _ =
                    task {
                        let origin =
                            store.OriginAttempt(call.parent) |> require |> Option.map AttemptId.toText

                        match call.target with
                        | CallTarget.Reply(_, Some goal) ->
                            send (
                                Notification.Goal(
                                    SessionId.toText call.session,
                                    attempt.position,
                                    GoalPresentation.snapshot goal
                                )
                            )
                        | _ ->
                            send (
                                Notification.Reply(
                                    SessionId.toText call.session,
                                    CallId.toText call.id,
                                    attempt.position,
                                    Content.preview body,
                                    call.parent |> Option.map CallId.toText,
                                    origin
                                )
                            )

                        return CallOutcome.Returned None
                    }

                let localAuthority =
                    if config.localEnabled then
                        Some(
                            LocalAuthority.tryCreate
                                (config.localRoot |> Option.defaultValue workdir)
                                (directory :: config.localExcluded)
                            |> Result.mapError (sprintf "%A")
                            |> require
                        )
                    else
                        None

                let notes = AgentContext.activateNotes directory config.notesRoot
                let fileAuthorities = Option.toList localAuthority @ [ notes ]
                let scope = fileAuthorities |> List.map LocalAuthority.root

                let prefix =
                    AgentContext.prefix limits directory localAuthority (LocalAuthority.root notes)

                let plugins =
                    AgentPlugins.activate (Path.Combine(directory, "plugins")) config.plugins
                    |> Result.mapError (sprintf "%A")
                    |> require

                for notice in plugins.notices do
                    send (
                        Notification.Problem
                            { id = None
                              text = notice.selection + "/" + notice.subject + ": " + notice.reason }
                    )

                let skills =
                    Skills.activate (Path.Combine(directory, "skills") :: plugins.skillDirectories) limits store
                    |> Result.mapError (sprintf "%A")
                    |> require

                for notice in skills.notices do
                    send (
                        Notification.Problem
                            { id = None
                              text = notice.source + ": " + notice.reason }
                    )

                let mounted = ResizeArray<MountedTools>()

                use _mounts =
                    { new IDisposable with
                        member _.Dispose() =
                            for mount in mounted do
                                mount.close () }

                for options in config.mcp do
                    let! result = McpTools.mount limits store options
                    mounted.Add(require result)

                let shell =
                    config.sandbox
                    |> Option.map (fun configuration ->
                        let local =
                            localAuthority
                            |> Option.defaultWith (fun () -> invalidOp "The sandbox requires local file authority.")

                        let binding =
                            DockerSandbox.activate directory configuration
                            |> Result.mapError (sprintf "%A")
                            |> require

                        let authority =
                            ShellAuthority.tryCreateDocker binding local
                            |> Result.mapError (sprintf "%A")
                            |> require

                        let bounds =
                            ShellWorkerLimits.tryCreate 65_536L 65_536L limits.maxReferencedBytes 65_536 60_000 64
                            |> Result.mapError (sprintf "%A")
                            |> require

                        Shell.create bounds FileTools.limits limits authority store
                        |> Result.mapError (sprintf "%A")
                        |> require)

                let tools =
                    BuiltinTools.create limits store
                    @ [ RecallTool.create limits store; TimerTool.create limits store ]
                    @ FileTools.create limits store fileAuthorities
                    @ (shell |> Option.map fst |> Option.toList)
                    @ Option.toList skills.registration
                    @ (mounted |> Seq.collect _.registrations |> Seq.toList)

                let checks =
                    if config.checks.IsEmpty then
                        []
                    else
                        [ CheckTool.create
                              (shell |> Option.map snd)
                              (if fileAuthorities.IsEmpty then
                                   None
                               else
                                   Some(ReviewCheck.create limits store fileAuthorities config.presets))
                              limits
                              store
                              (mounted |> Seq.collect _.registrations |> Seq.toList)
                              config.checks ]

                store.ConfigureChecks(config.checks |> Map.keys |> Set.ofSeq)
                let tools = tools @ checks
                let tools = tools @ [ DelegateTool.create limits store tools config.presets ]
                let tools = tools @ [ ToolDiscovery.create limits store tools ]

                let validateBinding =
                    ClientBinding.validate config.model localAuthority fileAuthorities tools

                let execution =
                    Execution(
                        store,
                        { context = config.context
                          contentLimits = limits
                          model = model
                          compactionModel =
                            config.compactionModel
                            |> Option.map (fun selected ->
                                { model = selected.model
                                  reasoningEffort = selected.reasoningEffort
                                  windowTokens = selected.contextWindow
                                  adapter = ProviderFactory.create limits selected })
                          tools = tools
                          prefix = prefix
                          presentation = AgentContext.presentation limits store notes
                          reply = reply
                          notify = notify
                          clock = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                          attemptTimeout = config.attemptTimeout
                          inlineResultBytes = 16_384L
                          resultWindow = config.resultWindow
                          limits = config.limits }
                    )

                let cleanHistory () =
                    config.historyBytes
                    |> Option.iter (fun maximum ->
                        match store.CleanHistory(maximum, 128) with
                        | Ok _ -> ()
                        | Error detail ->
                            send (
                                Notification.Problem
                                    { id = None
                                      text = "History cleanup: " + detail }
                            ))

                execution.Recover()
                cleanHistory ()
                use schedulerStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation)
                let scheduler = execution.Run schedulerStop.Token

                let processInput () =
                    task {
                        for session in store.Sessions() |> require do
                            send (
                                Notification.Session(
                                    SessionId.toText session.id,
                                    session.selector,
                                    store.SessionState session.id |> require
                                )
                            )

                        let reader = LineReader(input, 1_048_576)
                        let selector = Guid.NewGuid().ToString("N")
                        let mutable reading = true

                        while reading do
                            let! line = reader.Read cancellation

                            match line with
                            | None -> reading <- false
                            | Some(Error detail) -> send (Notification.Problem { id = None; text = detail })
                            | Some(Ok line) ->
                                let request =
                                    if line.TrimStart().StartsWith("{", StringComparison.Ordinal) then
                                        Protocol.decode 1_048_576 line
                                    else
                                        Ok(
                                            Request.Message
                                                { id = Guid.NewGuid().ToString("N")
                                                  session = selector
                                                  text = line
                                                  workdir = None
                                                  attachments = [] }
                                        )

                                match request with
                                | Error problem -> send (Notification.Problem problem)
                                | Ok(Request.Message message) ->
                                    let admitted =
                                        try
                                            if not message.attachments.IsEmpty then
                                                invalidOp "Attachments have not been ported yet."

                                            let workingDirectory = message.workdir |> Option.defaultValue workdir

                                            if
                                                not (Path.IsPathFullyQualified workingDirectory)
                                                || not (Directory.Exists workingDirectory)
                                            then
                                                invalidOp "workdir must be an existing absolute directory."

                                            let target =
                                                SessionId.derive [ "operator"; "local"; message.session ]
                                                |> Result.mapError (sprintf "%A")
                                                |> require

                                            if (store.Session target |> require).IsNone then
                                                match localAuthority with
                                                | Some authority when
                                                    not (
                                                        LocalFilePath.within
                                                            (LocalAuthority.root authority)
                                                            (Path.GetFullPath workingDirectory)
                                                    )
                                                    ->
                                                    invalidOp "workdir must be within the configured workspace root."
                                                | _ -> ()

                                            let body = Content.text limits message.text |> require

                                            store.AdmitMessage(
                                                limits,
                                                { requestId = message.id
                                                  selector = message.session
                                                  requestedWorkdir = message.workdir
                                                  source =
                                                    { principal = "operator"
                                                      channel = "local"
                                                      origin = InputOrigin.Principal }
                                                  binding =
                                                    { model = config.model.model
                                                      dialect = ProviderJson.dialect config.model
                                                      reasoningEffort = config.model.reasoningEffort
                                                      workingDirectory = Path.GetFullPath workingDirectory
                                                      tools =
                                                        tools
                                                        |> List.map (fun tool -> tool.declaration.name)
                                                        |> Set.ofList
                                                      readScope = scope
                                                      writeScope = scope }
                                                  content = body }
                                            )
                                        with failure ->
                                            Error failure.Message

                                    match admitted with
                                    | Error detail ->
                                        send (Notification.Problem { id = Some message.id; text = detail })
                                    | Ok receipt ->
                                        send (
                                            Notification.Accepted(
                                                message.id,
                                                SessionId.toText receipt.session,
                                                InputId.toText receipt.input,
                                                receipt.position
                                            )
                                        )

                                        let session = store.Session receipt.session |> require |> Option.get

                                        send (
                                            Notification.Session(
                                                SessionId.toText session.id,
                                                session.selector,
                                                store.SessionState session.id |> require
                                            )
                                        )

                                        execution.Wake()

                                        send (
                                            Notification.Session(
                                                SessionId.toText session.id,
                                                session.selector,
                                                store.SessionState session.id |> require
                                            )
                                        )
                                | Ok(Request.Control(id, request)) ->
                                    let source =
                                        { principal = "operator"
                                          channel = "local"
                                          origin = InputOrigin.Principal }

                                    match ClientControl.admit limits store source true validateBinding id request with
                                    | Error detail -> send (Notification.Problem { id = Some id; text = detail })
                                    | Ok receipt ->
                                        send (
                                            Notification.Accepted(
                                                id,
                                                SessionId.toText receipt.session,
                                                InputId.toText receipt.input,
                                                receipt.position
                                            )
                                        )

                                        let session = store.Session receipt.session |> require |> Option.get

                                        send (
                                            Notification.Session(
                                                SessionId.toText session.id,
                                                session.selector,
                                                store.SessionState session.id |> require
                                            )
                                        )

                                        match store.Goal session.id |> require with
                                        | Some goal when Goals.isOpen goal && not receipt.duplicate ->
                                            send (
                                                Notification.Goal(
                                                    SessionId.toText session.id,
                                                    receipt.position,
                                                    GoalPresentation.snapshot goal
                                                )
                                            )
                                        | _ -> ()

                                        execution.Wake()
                                | Ok(Request.Sessions id) ->
                                    let sessions =
                                        store.Sessions()
                                        |> require
                                        |> List.map (fun session ->
                                            {| session = SessionId.toText session.id
                                               selector = session.selector
                                               state = store.SessionState session.id |> require
                                               goal =
                                                store.Goal session.id
                                                |> require
                                                |> Option.map GoalPresentation.snapshot |})

                                    send (
                                        Notification.Query("sessions", id, JsonSerializer.SerializeToElement sessions)
                                    )
                                | Ok(Request.Recall(id, request)) ->
                                    let result =
                                        try
                                            let selected = ProviderJson.stringField request "session"

                                            let session =
                                                ClientControl.resolveSession
                                                    store
                                                    { principal = "operator"
                                                      channel = "local"
                                                      origin = InputOrigin.Principal }
                                                    selected

                                            RecallTool.query store session.id request
                                        with failure ->
                                            Error failure.Message

                                    match result with
                                    | Ok result -> send (Notification.Query("recall", id, result))
                                    | Error reason -> send (Notification.Problem { id = Some id; text = reason })


                        while execution.IsBusy
                              && not cancellation.IsCancellationRequested
                              && not scheduler.IsCompleted do
                            do! Task.Delay(20, cancellation)
                    }

                let! outcome =
                    task {
                        try
                            do! processInput ()
                            return Ok()
                        with failure ->
                            return Error failure.Message
                    }

                schedulerStop.Cancel()

                try
                    do! scheduler
                with :? OperationCanceledException ->
                    ()

                do! execution.Drain()
                cleanHistory ()
                return outcome
            with failure ->
                return Error failure.Message
        }
