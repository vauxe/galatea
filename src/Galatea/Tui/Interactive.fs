namespace Galatea.Tui

open System
open System.IO
open System.Diagnostics
open Galatea.Terminal
open Galatea.Avatar
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Core
open Galatea.Engine

type InteractiveOptions =
    {
        sessionId: SessionId
        noAltScreen: bool
    }

module Interactive =
    let private read (prompt: string) (ct: CancellationToken) =
        task {
            if not Console.IsInputRedirected then
                Console.Error.Write prompt

            let! input = Console.In.ReadLineAsync ct
            return Option.ofObj input
        }

    // A gap in the surviving path can hide a rewind through the cursor.
    let private hasGap cursor (snapshot: HistorySnapshot) =
        cursor > 0L && snapshot.snapshotSeq - cursor <> int64 snapshot.entries.Length

    // This line-oriented client leaves the terminal in its original screen mode.
    let internal runLines (options: InteractiveOptions) (client: EngineClient) (ct: CancellationToken) : Task<int> =
        task {
            let id = options.sessionId
            let mutable cursor = 0L
            let mutable attached = true
            let mutable streaming = false
            let mutable delay = 200
            Console.Error.WriteLine($"Session {id}  (/exit to detach)")

            let interact stream (state: HistorySnapshot) =
                task {
                    let mutable running = state.status <> SessionStatus.Idle
                    let mutable pending = state.pendingApprovals
                    let mutable questions = state.pendingQuestions

                    while attached do
                        if not pending.IsEmpty then
                            let key, request = Map.minKeyValue pending

                            Console.Error.WriteLine(
                                Cli.display
                                    $"{request.agentName}  {request.toolName}  {request.action}\n{request.reason}"
                            )

                            match! read "Approve? [y/N] " ct with
                            | None
                            | Some "/exit" -> attached <- false
                            | Some line ->
                                let decision =
                                    if line = "y" || line = "yes" || line = "/approve" then
                                        Approve
                                    else
                                        Deny None

                                let! reply = client.sendCommand id (SessionCommand.Approve(key, decision)) ct

                                match reply with
                                | CommandReply.Refused reason -> Console.Error.WriteLine(Cli.display reason)
                                | CommandReply.Started _
                                | CommandReply.Accepted -> ()
                                | CommandReply.Answer _
                                | CommandReply.Forked _ -> Cli.requireAccepted reply

                                pending <- pending.Remove key
                        elif not questions.IsEmpty then
                            let key, q = Map.minKeyValue questions
                            Console.Error.WriteLine(Cli.display (String.concat "\n" (q.prompt :: q.options)))

                            match! read $"/answer {key} " ct with
                            | None
                            | Some "/exit" -> attached <- false
                            | Some line when String.IsNullOrWhiteSpace line -> ()
                            | Some line ->
                                let! reply = client.sendCommand id (SessionCommand.AnswerQuestion(key, line)) ct

                                match reply with
                                | CommandReply.Refused reason -> Console.Error.WriteLine(Cli.display reason)
                                | CommandReply.Started _
                                | CommandReply.Accepted
                                | CommandReply.Answer _
                                | CommandReply.Forked _ -> Cli.requireAccepted reply

                                questions <- questions.Remove key
                        elif running then
                            match! Cli.nextEvent stream with
                            | ServerEvent.Delta(_, agentId, _, text) when agentId = id ->
                                Console.Write(Cli.display text)
                                streaming <- true
                            | ServerEvent.Completed { outcome = outcome } ->
                                if streaming then
                                    Console.WriteLine()

                                match outcome with
                                | Outcome.Finished text ->
                                    if not streaming then
                                        Console.WriteLine(Cli.display text)
                                | Outcome.Failed e
                                | Outcome.NeedsUser e -> Console.Error.WriteLine(Cli.display e)
                                | Outcome.Cancelled -> Console.Error.WriteLine "Cancelled"
                                | Outcome.Exhausted -> Console.Error.WriteLine "Exhausted"

                                streaming <- false
                            | ServerEvent.StatusChanged SessionStatus.Idle when pending.IsEmpty -> running <- false
                            | ServerEvent.QuestionRequired q -> questions <- questions.Add(q.questionId, q)
                            | ServerEvent.QuestionResolved key -> questions <- questions.Remove key
                            | ServerEvent.ApprovalRequired a -> pending <- pending.Add(a.approvalId, a)
                            | ServerEvent.ApprovalResolved key -> pending <- pending.Remove key
                            | ServerEvent.ToolEvent(_, agentId, _, ToolEvent.Started call) when agentId = id ->
                                Console.Error.WriteLine($"[{Cli.display call.name}]")
                            | ServerEvent.EntryCommitted e -> cursor <- max cursor e.seq
                            | ServerEvent.Delta _
                            | ServerEvent.Error _
                            | ServerEvent.MetadataChanged _
                            | ServerEvent.ChildStarted _
                            | ServerEvent.ChildStopped _
                            | ServerEvent.ProcStarted _
                            | ServerEvent.ProcStopped _
                            | ServerEvent.Snapshot _
                            | ServerEvent.ToolEvent _
                            | ServerEvent.StatusChanged _ -> ()
                        else
                            match! read "> " ct with
                            | None
                            | Some "/exit"
                            | Some "/quit" -> attached <- false
                            | Some line when String.IsNullOrWhiteSpace line -> ()
                            | Some line ->
                                let! reply = client.sendCommand id (SessionCommand.UserInput(line, [])) ct
                                Cli.requireAccepted reply
                                running <- true
                }

            let disconnected (ex: exn) =
                match ex with
                | :? Net.Http.HttpRequestException as http -> not http.StatusCode.HasValue
                | :? IOException -> true
                | _ -> false

            while attached && not ct.IsCancellationRequested do
                try
                    use stream = Cli.subscribe client id cursor ct
                    let! state = Cli.snapshot stream

                    if hasGap cursor state then
                        Console.Error.WriteLine "History changed. Reloading the surviving conversation."
                        cursor <- 0L
                    else
                        cursor <- state.snapshotSeq
                        delay <- 200
                        List.iter Cli.showEntry state.entries
                        do! interact stream state
                with ex when disconnected ex ->
                    if streaming then
                        Console.WriteLine()
                        streaming <- false

                    Console.Error.WriteLine(Cli.display $"Reconnecting · {ex.Message}")
                    do! Task.Delay(delay, ct)
                    delay <- min 5000 (delay * 2)

            return 0
        }

    let private ask (label: string) (fallback: string) (ct: CancellationToken) =
        task {
            Console.Error.Write($"{label} [{fallback}] ")
            let! text = Console.In.ReadLineAsync ct

            if isNull text then
                raise (EndOfStreamException "Setup cancelled.")

            return
                if String.IsNullOrWhiteSpace text then
                    fallback
                else
                    (nonNull text).Trim()
        }

    // SSE snapshots contain just the surviving path after the requested cursor.
    // A gap can hide a rewind through the cursor. Resubscribe from zero in that case.
    let internal pump
        (client: EngineClient)
        id
        initial
        (post: (TuiState -> TuiState) -> Task<bool>)
        (ct: CancellationToken)
        =
        task {
            let mutable cursor = initial
            let mutable delay = 200
            let mutable connected = true

            while not ct.IsCancellationRequested do
                try
                    use stream = Cli.subscribe client id cursor ct
                    let! snapshot = Cli.snapshot stream

                    if hasGap cursor snapshot then
                        cursor <- 0L
                    else
                        let after = cursor

                        let! _ =
                            post (fun s ->
                                let history =
                                    if after = 0L then
                                        snapshot
                                    else
                                        let entries =
                                            if snapshot.entries.IsEmpty then
                                                s.history.entries
                                            else
                                                List.append s.history.entries snapshot.entries

                                        { snapshot with entries = entries }

                                TuiState.advance (ServerEvent.Snapshot history) s)

                        connected <- true
                        delay <- 200
                        cursor <- snapshot.snapshotSeq

                        while not ct.IsCancellationRequested do
                            let! event = Cli.nextEvent stream
                            let! _ = post (TuiState.advance event)

                            match event with
                            | ServerEvent.EntryCommitted e -> cursor <- max cursor e.seq
                            | ServerEvent.MetadataChanged _
                            | ServerEvent.ChildStarted _
                            | ServerEvent.ChildStopped _
                            | ServerEvent.ProcStarted _
                            | ServerEvent.ProcStopped _
                            | ServerEvent.StatusChanged _
                            | ServerEvent.ToolEvent _
                            | ServerEvent.Delta _
                            | ServerEvent.Completed _
                            | ServerEvent.Error _
                            | ServerEvent.QuestionRequired _
                            | ServerEvent.QuestionResolved _
                            | ServerEvent.ApprovalRequired _
                            | ServerEvent.ApprovalResolved _
                            | ServerEvent.Snapshot _ -> ()
                with
                | :? OperationCanceledException when ct.IsCancellationRequested -> ()
                // boundary: Recover a closed or interrupted subscription without replaying commands.
                | ex ->
                    if connected then
                        let! _ =
                            post (fun s ->
                                { s with director.Connected = false }
                                |> TuiState.info $"Reconnecting · {ex.Message}")

                        connected <- false

                    do! Task.Delay(delay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)
                    delay <- min 5000 (delay * 2)
        }

    // The loop owns the draft until it has admitted the command, including a terminal handoff.
    let internal beginCommand
        (line: string)
        shortcut
        (submitted: TuiState)
        (suspend: unit -> bool)
        (background: unit -> unit)
        : bool * TuiState =
        let started =
            if SlashCommands.needsTerminal line then
                suspend ()
            else
                background ()
                true

        if not started then
            false, TuiState.info "Could not suspend the terminal." submitted
        elif shortcut then
            true, submitted
        else
            let cleared = TuiState.edit (TextEditor()) submitted
            let text = line.TrimStart()

            if
                text.StartsWith("/", StringComparison.Ordinal)
                || text.StartsWith("!", StringComparison.Ordinal)
            then
                true, cleared
            else
                true, { cleared with images = [] }

    let private sendControl (client: EngineClient) id command token =
        task {
            try
                match! client.sendCommand id command token with
                | CommandReply.Refused e -> return Some e
                | CommandReply.Started _
                | CommandReply.Accepted -> return None
                | CommandReply.Answer _
                | CommandReply.Forked _ -> return Some "Unexpected reply."
            // boundary: Return transport failures to the terminal owner.
            with ex ->
                return Some ex.Message
        }

    let private sendBatch client id decision (keys: string list) (token: CancellationToken) =
        task {
            // One dispatcher starts requests in FIFO order and collects failures as slots free up.
            let active = ResizeArray<Task<string * string option>>()
            let failures = ResizeArray<string * string>()

            let send key =
                task {
                    let! problem = sendControl client id (SessionCommand.Approve(key, decision)) token
                    return key, problem
                }

            let collect () =
                task {
                    let! finished = Task.WhenAny active
                    active.Remove finished |> ignore
                    let! key, problem = finished
                    problem |> Option.iter (fun error -> failures.Add(key, error))
                }

            for key in keys do
                if active.Count = 8 then
                    do! collect ()

                if not token.IsCancellationRequested then
                    active.Add(send key)

            while active.Count > 0 do
                do! collect ()

            return failures
        }

    let internal runTerminal
        home
        remote
        (options: InteractiveOptions)
        (client: EngineClient)
        manageSchedules
        (device: ITerminalDevice)
        (ct: CancellationToken)
        =
        task {
            let! initial = client.getHistory options.sessionId 0L ct
            let loaded = TuiPreferences.load home

            let mutable state =
                TuiState.create initial (Result.defaultValue TuiPreferences.defaults loaded)

            let tell message = state <- TuiState.info message state

            match loaded with
            | Error e -> tell e
            | Ok _ -> ()

            use lifetime = CancellationTokenSource.CreateLinkedTokenSource ct
            let token = lifetime.Token
            let tasks = ResizeArray<Task>()

            let start (work: unit -> Task<unit>) =
                Task.Run(Func<Task>(fun () -> work () :> Task)) |> tasks.Add

            let runner = AvatarDirectorRunner 120.
            let mutable stage = Backdrop.Off
            let mutable caps = TerminalCapabilities.Unknown
            let mutable themes = Map.empty
            let mutable palette = TerminalTheme.resolve state.prefs.theme caps

            let configure capabilities =
                caps <- capabilities
                palette <- TerminalTheme.resolveWith themes state.prefs.theme caps
                stage.Configure caps

            let mutable handle: UiAction -> unit = ignore

            // Input can prepare newer layouts while the terminal is still writing an older one.
            let approvals =
                Runtime.CompilerServices.ConditionalWeakTable<Element, ApprovalFrame * int * int * bool>()

            let mutable committed = None
            // Draft frames hide shortcuts. Keep the target presented when typing began.
            let mutable draftApproval = None

            let invalidateApprovals () =
                committed <- None
                draftApproval <- None

            let mutable size = device.Size

            let view () =
                let current = device.Size

                if current <> size then
                    invalidateApprovals ()
                    size <- current

                let shortcuts = TuiState.actionable state committed

                let (reading, shown), frame =
                    TuiView.frame stage runner caps palette size state shortcuts handle

                state <- { state with transcript = reading }
                shown |> Option.iter (fun info -> approvals.Add(frame.Element, info))
                frame

            let frameCommitted (_, layout: PresentedLayout) =
                committed <-
                    match approvals.TryGetValue layout.Root.Element with
                    | true, info when device.Size = struct (layout.Root.Bounds.Width, layout.Root.Bounds.Height) ->
                        TuiView.visibleApproval layout.Root info
                    | _ -> None

            let beforeFrame () =
                // Sweep once per frame, even when one keystroke sends many decisions.
                tasks.RemoveAll(fun t ->
                    let completed = t.IsCompleted

                    if completed && t.IsFaulted then
                        ignore t.Exception

                    completed)
                |> ignore

                match stage.BeforeFrame() with
                | Some problem ->
                    tell problem
                    tasks.Add(stage.Close())
                    stage <- Backdrop.Off
                    true
                | None -> false

            let app =
                UiApp(
                    device,
                    view,
                    noAltScreen = options.noAltScreen,
                    userActivity = runner.NotifyUserActivity,
                    capabilitiesChanged =
                        (fun caps ->
                            invalidateApprovals ()
                            configure caps),
                    beforeFrame = beforeFrame,
                    frameCommitted = frameCommitted,
                    frameDrawn = (fun cells -> stage.Drawn cells)
                )

            let env =
                {
                    home = home
                    remote = remote
                    manageSchedules = manageSchedules
                    ask = ask
                    edit = ClientExternalEditor.run
                    copy =
                        fun text ct ->
                            ClientClipboard.copyText
                                (TerminalCapabilities.environment device None)
                                app.ClipboardWriter
                                text
                                ct
                }

            let mutable current: CancellationTokenSource option = None

            let post apply =
                task {
                    let! _ = app.PostAsync(apply, token)
                    ()
                }

            let mutable appearance = 0

            let reload () =
                appearance <- appearance + 1
                let revision = appearance
                let prefs, model = state.prefs, state.meta.model

                start (fun () ->
                    task {
                        let catalog, _ = TuiPreferences.themes home

                        let prepared =
                            match prefs.avatarMode with
                            | AvatarMode.Off -> Ok(fun () -> Backdrop.Off)
                            | AvatarMode.Companion ->
                                TuiPreferences.companion home model prefs token
                                |> Result.map (fun pack ->
                                    fun () -> Backdrop.Companion(new CompanionView(app.Invalidate), pack))
                            | AvatarMode.Model3D ->
                                TuiPreferences.model3D prefs
                                |> Result.map (fun opts ->
                                    fun () ->
                                        let model3D = AvatarView.create opts app.Invalidate
                                        model3D.Start()
                                        Backdrop.Model3D model3D)

                        do!
                            post (fun () ->
                                if revision = appearance then
                                    tasks.Add(stage.Close())
                                    stage <- Backdrop.Off
                                    themes <- catalog

                                    try
                                        match prepared with
                                        | Error e -> tell e
                                        | Ok make -> stage <- make ()
                                    // boundary: A missing renderer must leave the text interface usable.
                                    with ex ->
                                        tell ex.Message

                                    configure caps)
                    })

            let subscribe () =
                current |> Option.iter _.Cancel()
                let source = CancellationTokenSource.CreateLinkedTokenSource token
                current <- Some source
                let session = source.Token

                let post update =
                    app.PostAsync(
                        (fun () ->
                            if not session.IsCancellationRequested then
                                let model = state.meta.model
                                state <- update state

                                if state.meta.model <> model && state.prefs.avatarMode = AvatarMode.Companion then
                                    reload ()),
                        session
                    )

                let id, cursor = state.meta.id, state.history.snapshotSeq

                start (fun () ->
                    task {
                        use _source = source

                        try
                            do! pump client id cursor post session
                        with :? OperationCanceledException when session.IsCancellationRequested ->
                            ()
                    })

            let mutable busy = false
            let mutable interruptAt = 0L

            let control command key =
                let id = state.meta.id

                state <-
                    { state with
                        deciding = state.deciding.Add(id, key)
                    }

                start (fun () ->
                    task {
                        let! problem = sendControl client id command token

                        // Accepted approvals clear via ApprovalResolved on the SSE stream.
                        if key = "" || problem.IsSome then
                            do!
                                post (fun () ->
                                    state <-
                                        { state with
                                            deciding = state.deciding.Remove(id, key)
                                        }

                                    if state.meta.id = id then
                                        problem |> Option.iter tell)
                    })

            let decide key decision =
                control (SessionCommand.Approve(key, decision)) key
                state <- TuiState.stream state

            let reportBatchFailures id (failures: ResizeArray<string * string>) () =
                if state.meta.id = id then
                    let mutable deciding = state.deciding

                    for key, _ in failures do
                        deciding <- deciding.Remove(id, key)

                    state <- { state with deciding = deciding }
                    let first = snd failures[0]

                    let message =
                        if failures.Count = 1 then
                            first
                        else
                            $"{failures.Count} approvals failed: {first}"

                    tell message

            let execute (line: string) shortcut =
                if busy then
                    tell "Still processing the previous command."
                else
                    let submitted = state
                    let target = TuiState.presentedApproval submitted draftApproval

                    let apply result =
                        busy <- false

                        match result with
                        | Error message ->
                            if not shortcut && state.editor.Length = 0 then
                                state <- TuiState.edit submitted.editor state
                                draftApproval <- target

                            if not shortcut && state.images.IsEmpty then
                                state <- { state with images = submitted.images }

                            tell message
                        | Ok effect ->
                            let old = state

                            match effect with
                            | CommandEffect.Sent -> ()
                            | CommandEffect.Decide decision ->
                                match TuiState.presentedApproval state target with
                                | Some shown -> decide shown.approvalId decision
                                | None when state.approvalOrder.IsEmpty -> tell "No pending approval."
                                | None -> tell "Review the current approval and enter the command again."
                            | CommandEffect.Switch snapshot ->
                                invalidateApprovals ()
                                state <- TuiState.create snapshot state.prefs |> TuiState.edit state.editor

                                state <-
                                    { state with
                                        deciding = old.deciding |> Set.filter (fun (_, key) -> key = "")
                                    }

                                subscribe ()
                            | CommandEffect.Exit -> app.Stop()
                            | CommandEffect.Info message -> tell message
                            | CommandEffect.Panel(kind, title, text) -> state <- TuiState.panel kind title text state
                            | CommandEffect.Search query -> state <- TuiState.search query state
                            | CommandEffect.FocusAgent target ->
                                state <- TuiState.focusAgent target state

                                match target with
                                | Some agent ->
                                    tell $"Following root and {TuiState.agentLabel state.history.activeChildren agent}."
                                | None -> tell "Following root only."
                            | CommandEffect.Draft text ->
                                if draftApproval.IsNone then
                                    draftApproval <- TuiState.presentedApproval state committed

                                state <- TuiState.edit (TextEditor text) state
                            | CommandEffect.Paste text ->
                                if draftApproval.IsNone then
                                    draftApproval <- TuiState.presentedApproval state committed

                                state <- TuiState.edit (state.editor.Insert text) state
                            | CommandEffect.Attach image ->
                                state <-
                                    { state with
                                        images = image :: state.images
                                    }
                            | CommandEffect.Preferences prefs ->
                                state <- { state with prefs = prefs }
                                tell "Preferences saved."

                            if
                                (state.meta.model <> old.meta.model
                                 && state.prefs.avatarMode = AvatarMode.Companion)
                                || (effect.IsPreferences
                                    && state.prefs.shareShellOutput = old.prefs.shareShellOutput)
                            then
                                reload ()

                            state <-
                                { state with
                                    transcript = state.transcript.JumpToLatest()
                                }

                    let work ct =
                        task {
                            try
                                let! outcome = SlashCommands.dispatch env client submitted line ct
                                return fun () -> apply outcome
                            // boundary: Preserve unsent input and report failed local I/O or client operations.
                            with ex ->
                                return fun () -> apply (Error ex.Message)
                        }

                    let background () =
                        start (fun () ->
                            task {
                                let! apply = work token
                                do! post apply
                            })

                    let suspend () =
                        invalidateApprovals ()
                        app.Suspend work

                    let started, next = beginCommand line shortcut submitted suspend background

                    busy <- started
                    state <- next

                    if started && not shortcut then
                        draftApproval <- None

            let mutable completing = false

            let interrupt () =
                let now = Stopwatch.GetTimestamp()

                if state.history.status <> SessionStatus.Idle then
                    if not (state.deciding.Contains(state.meta.id, "")) then
                        control SessionCommand.Cancel ""
                elif
                    interruptAt <> 0L
                    && Stopwatch.GetElapsedTime(interruptAt, now) < TimeSpan.FromSeconds 1.5
                then
                    app.Stop()
                else
                    state <- TuiState.edit (TextEditor()) { state with images = [] }
                    tell "Press Ctrl+C again to exit."
                    interruptAt <- now

            handle <-
                fun action ->
                    match action with
                    | UiAction.Edit editor ->
                        interruptAt <- 0L

                        if editor.Length = 0 then
                            draftApproval <- None
                        elif state.editor.Length = 0 || draftApproval.IsNone then
                            draftApproval <- TuiState.presentedApproval state committed

                        state <- TuiState.edit editor state
                    | UiAction.Submit ->
                        let text = state.editor.Text

                        if text.Trim() = "/exit" || text.Trim() = "/quit" then
                            app.Stop()
                        elif not (String.IsNullOrWhiteSpace text && state.images.IsEmpty) then
                            execute text false
                    | UiAction.Shortcut command -> execute command true
                    | UiAction.Interrupt -> interrupt ()
                    | UiAction.Scroll n ->
                        state <-
                            { state with
                                transcript = state.transcript.Scroll n
                            }
                    | UiAction.Decide decision ->
                        match TuiState.actionable state committed with
                        | Some shown -> decide shown.approvalId decision
                        | None -> ()
                    | UiAction.DecideBatch decision ->
                        let id = state.meta.id

                        let keys =
                            match TuiState.actionable state committed with
                            | Some shown -> TuiState.batchIds state shown decision
                            | None -> []

                        if not keys.IsEmpty then
                            let deciding = List.fold (fun acc key -> Set.add (id, key) acc) state.deciding keys
                            state <- TuiState.stream { state with deciding = deciding }

                            start (fun () ->
                                task {
                                    let! failures = sendBatch client id decision keys token

                                    if failures.Count > 0 then
                                        do! post (reportBatchFailures id failures)
                                })
                    | UiAction.Choose popup -> state <- { state with completion = popup }
                    | UiAction.Complete ->
                        match state.completion with
                        | Some popup -> state <- TuiState.complete popup state
                        | None when completing -> ()
                        | None ->
                            completing <- true
                            let cwd, editor = state.meta.cwd, state.editor

                            start (fun () ->
                                task {
                                    let choices = SlashCommands.completions env cwd editor

                                    do!
                                        post (fun () ->
                                            completing <- false

                                            if obj.ReferenceEquals(editor, state.editor) then
                                                match choices with
                                                | Some popup when popup.choices.Length = 1 ->
                                                    state <- TuiState.complete popup state
                                                | popup -> state <- { state with completion = popup })
                                })
                    | UiAction.Stage action ->
                        let update action =
                            state <-
                                { state with
                                    avatar = AvatarInteraction.update action state.avatar
                                }

                        match action with
                        | StageAction.Avatar a -> update a
                        | StageAction.FocusComposer -> app.Focus "composer"
                        | StageAction.PanAvatar(w, h, x, y) ->
                            match stage with
                            | Backdrop.Model3D model3D ->
                                let scene = AvatarInteraction.applyToScene state.avatar Scene.initial
                                update (AvatarAction.SetPan(model3D.Pan(w, h, x, y, scene)))
                            | Backdrop.Off
                            | Backdrop.Companion _ -> ()

            use _join =
                Sync.onDisposeAsync (fun () ->
                    task {
                        lifetime.Cancel()

                        try
                            do! Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)
                        finally
                            current <- None

                        do! stage.Close()
                    })

            let running = app.RunAsync ct

            app.TryPost(fun () ->
                subscribe ()
                reload ())
            |> ignore

            do! running
            return 0
        }

    let run
        (options: InteractiveOptions)
        remote
        (client: EngineClient)
        manageSchedules
        (ct: CancellationToken)
        : Task<int> =
        task {
            if Console.IsInputRedirected || Console.IsOutputRedirected then
                return! runLines options client ct
            else
                use terminal = new UnixTerminalDevice()
                return! runTerminal (Config.galateaHome ()) remote options client manageSchedules terminal ct
        }
