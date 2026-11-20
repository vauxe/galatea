namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Terminal

module internal TerminalClientRuntime =

    /// Serialize input and replies; synchronous effect results run after their triggering event.
    let internal eventHandler running handle changed =
        let events = Queue<ClientEvent>()
        let mutable processing = false

        fun event ->
            if running () then
                events.Enqueue event

                if not processing then
                    processing <- true

                    try
                        while events.Count > 0 && running () do
                            handle (events.Dequeue())

                        changed ()
                    finally
                        events.Clear()
                        processing <- false


    /// Owns one terminal client's mutable state and running effects.
    type ClientRun
        (
            device: ITerminalDevice,
            copyText: string -> Result<unit, string>,
            writePreferences: ClientPreferences -> Result<unit, string>,
            preferencesPath: string option,
            workdir: string,
            selector: string,
            initialConnection: IClientConnection,
            lifetime: CancellationTokenSource,
            reconnect: SemaphoreSlim,
            pendingChanged: SemaphoreSlim
        ) =
        // Workers may finish after the caller disposes the cancellation source.
        let cancellation = lifetime.Token

        let mutable quitting = false
        let mutable exitRejected = false
        let mutable shutdownTask: Task option = None

        let mutable submit: ClientEvent -> unit =
            fun _ -> invalidOp "Client has not started."

        let mutable stopped = false

        let ready =
            TaskCompletionSource<UiApp>(TaskCreationOptions.RunContinuationsAsynchronously)

        let enqueue (cancellation: CancellationToken) action =
            task {
                try
                    let! ui = ready.Task.WaitAsync cancellation

                    let! _ =
                        ui.PostAsync(
                            (fun () ->
                                if not stopped then
                                    action ()),
                            cancellation
                        )

                    return ()
                with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                    ()
            }

        let onLoop (cancellation: CancellationToken) action =
            task {
                let reply =
                    TaskCompletionSource<_>(TaskCreationOptions.RunContinuationsAsynchronously)

                do!
                    enqueue cancellation (fun () ->
                        try
                            reply.TrySetResult(action ()) |> ignore
                        // boundary: UI-loop callback forwards thrown exceptions to the awaiting TaskCompletionSource.
                        with failure ->
                            reply.TrySetException failure |> ignore)

                return! reply.Task.WaitAsync cancellation
            }

        let post event = submit event
        let act action = post (ClientEvent.Act action)

        let postAsync event =
            enqueue cancellation (fun () -> post event)

        let mutable state = ClientState.create workdir selector
        let mutable panelInstance: (string * TerminalPanels) option = None
        let mutable connection = initialConnection

        let shells = Dictionary<string, UserShell>()
        let shellTasks = ResizeArray<Task>()
        let gitTasks = ResizeArray<Task>()
        let referenceSearches = Dictionary<string * EditorKey, CancellationTokenSource>()
        let mutable publishAvatar: unit -> unit = ignore
        let mutable app: UiApp option = None

        let mutable palette =
            TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

        let pulseWake = new SemaphoreSlim(0, 1)
        let mutable pulseTick = 0
        let mutable pulsePending = 0
        let mutable pulseActive = 0
        let invalidate () = app |> Option.iter _.Invalidate()

        let mutable reconciledSize = device.Size

        let reconcile () =
            reconciledSize <- device.Size
            act ClientAction.RefreshLayout

        let reconcileSize () =
            if reconciledSize <> device.Size then
                reconcile ()

        let focusOrigin = ClientNavigation.origin

        let restoreFocus origin =
            app
            |> Option.iter (fun value -> value.FocusBy(ClientNavigation.resolveFocus origin))

        let focus name =
            restoreFocus { key = None; region = name }

        let apply event =
            let before = state
            let struct (columns, lines) = device.Size
            let next, effects = ClientTransition.update columns lines event before
            state <- next

            if before.interaction.preferences <> state.interaction.preferences then
                app |> Option.iter _.RefreshTheme()

            effects

        let editorFor key =
            state.interaction.editors.TryFind key
            |> Option.defaultWith (fun () -> TextEditor())

        let setEditor key value =
            act (ClientAction.SetEditor(key, value))

        let composerKey target shell = (EditorKey.composer target shell)

        let currentEditorKey () =
            composerKey state.selected (ClientState.conversation state).shellMode

        let currentEditor () = editorFor (currentEditorKey ())
        let setCurrentEditor value = setEditor (currentEditorKey ()) value

        let browseInput direction =
            if ClientState.canBrowseInput direction state then
                act (ClientAction.BrowseInput direction)
                true
            else
                false

        let readerFor target =
            state.interaction.readers.TryFind target
            |> Option.defaultWith (fun () -> TranscriptState())

        let setReader target value =
            act (ClientAction.SetReader(target, value))

        let openLink target =
            match ConversationLinks.parse target with
            | Some(ConversationLink.Web uri) ->
                try
                    Process.Start(ProcessStartInfo(uri.AbsoluteUri, UseShellExecute = true))
                    |> Option.ofObj
                    |> Option.iter _.Dispose()
                // boundary: External browser launch failure reports a client notice instead of crashing the UI.
                with error ->
                    act (ClientAction.Notice("Cannot open link: " + error.Message))
            | Some(ConversationLink.File(path, line)) ->
                act (ClientState.workspace (WorkspaceAction.Preview(path, PreviewPosition.Line line, 8192)) state)
            | None -> act (ClientAction.Notice "This link is not a web address or a workspace file location.")

        let revealResult id =
            act (ClientAction.RevealSearchResult id)

        let panels () =
            let key = state.selected

            match panelInstance with
            | Some(owner, panels) when owner = key -> panels
            | _ ->
                let created =
                    TerminalPanels
                        { target = key
                          current = (fun () -> state)
                          dispatch = act
                          palette = (fun () -> palette)
                          openLink = openLink
                          reconnect =
                            (fun () ->
                                if reconnect.CurrentCount = 0 then
                                    reconnect.Release() |> ignore)
                          revealResult = revealResult }

                panelInstance <- Some(key, created)
                created

        let mutable sender: OrderedConnectionSender<IClientConnection> option = None
        let mutable copySequence = 0L

        let mutable avatar: AvatarView option = None
        let mutable preparedReaders: Map<ReaderKey, TranscriptState> = Map.empty
        let mutable failure: exn option = None
        let mutable clipboardBusy = false
        let mutable savingPreferences = false
        let mutable waitingPreferences: (string * ClientPreferences) option = None

        let copyWithConfirmation selection text =
            if clipboardBusy || stopped then
                act (
                    ClientAction.ValidationFailed(
                        ClientOperation.Copy,
                        "Clipboard busy; try again after the current copy finishes."
                    )
                )
            else
                clipboardBusy <- true
                copySequence <- copySequence + 1L
                let id = string<int64> copySequence
                let owner = state.selected
                post (ClientEvent.ClipboardStarted(id, owner, selection))

                task {
                    let! result =
                        Task.Run(fun () ->
                            try
                                copyText text
                            // boundary: Background clipboard worker converts unexpected exceptions into ClipboardFinished Error.
                            with failure ->
                                Error failure.Message)

                    do!
                        enqueue cancellation (fun () ->
                            clipboardBusy <- false
                            post (ClientEvent.ClipboardFinished(id, owner, result)))
                }
                |> ignore

        let rec savePreferences operation value =
            if savingPreferences then
                waitingPreferences <- Some(operation, value)
            elif not stopped then
                savingPreferences <- true

                task {
                    let! result =
                        Task.Run(fun () ->
                            try
                                writePreferences value
                            // boundary: Background preferences writer converts unexpected I/O exceptions into PreferencesSaved Error.
                            with failure ->
                                Error failure.Message)

                    do!
                        enqueue cancellation (fun () ->
                            savingPreferences <- false
                            post (ClientEvent.PreferencesSaved(operation, result))
                            let waiting = waitingPreferences
                            waitingPreferences <- None
                            waiting |> Option.iter (fun (id, next) -> savePreferences id next))
                }
                |> ignore

        let copy text = copyWithConfirmation None text

        let disconnected (source: IClientConnection) detail =
            if not stopped && obj.ReferenceEquals(source, connection) && state.connected then
                sender |> Option.iter _.Close()
                post (ClientEvent.Disconnected detail)
                // Wake the reader and retire this transport. Its work is admission-unknown.
                source.Close() |> ignore

        let createSender source =
            let writer =
                new OrderedConnectionSender<IClientConnection>(
                    source,
                    (fun source request cancellation -> source.Send(request, cancellation)),
                    (fun source _request result ->
                        enqueue cancellation (fun () ->
                            if obj.ReferenceEquals(source, connection) then
                                match result with
                                | SendOutcome.Sent -> ()
                                | SendOutcome.Problem problem ->
                                    post (ClientEvent.Received(Notification.Problem problem))
                                | SendOutcome.TimedOut ->
                                    disconnected source "Backend write timed out; admission is unknown."
                                | SendOutcome.Failed error -> disconnected source error.Message)),
                    128,
                    TimeSpan.FromSeconds 10.,
                    cancellation
                )

            task {
                try
                    do! writer.Completion
                // boundary: Background sender monitor reports unexpected loop termination as client disconnection.
                with error ->
                    do!
                        enqueue cancellation (fun () ->
                            disconnected source ("Client sender failed: " + error.GetBaseException().Message))
            }
            |> ignore

            writer

        let requestQuitAgent () =
            if not quitting then
                quitting <- true
                let source = connection
                act (ClientAction.Progress "Requesting agent shutdown.")

                let finish () =
                    task {
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                        deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                        try
                            let! result = source.Send(Request.QuitAgent(Guid.NewGuid().ToString("N")), deadline.Token)

                            match result with
                            | Ok() -> ()
                            | Error problem -> do! postAsync (ClientEvent.Act(ClientAction.Notice problem.text))
                        with
                        | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                        // boundary: Quit-agent request reports transport or timeout failure as a UI notice.
                        | error ->
                            do!
                                postAsync (
                                    ClientEvent.Act(
                                        ClientAction.Notice(
                                            "Agent shutdown confirmation is unavailable: " + error.Message
                                        )
                                    )
                                )

                        do! enqueue cancellation (fun () -> quitting <- false)
                    }

                shutdownTask <- Some(Task.Run(Func<Task>(fun () -> finish () :> Task)))

        let requestExit () =
            if not quitting then
                if not state.connected then
                    stopped <- true
                    app |> Option.iter _.Stop()
                else
                    quitting <- true
                    exitRejected <- false
                    let source = connection
                    act (ClientAction.Progress "Waiting for pending message admission before exit.")

                    let finish () =
                        task {
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                            try
                                let awaitingAdmission () =
                                    if
                                        not exitRejected
                                        && (not state.connected || not (obj.ReferenceEquals(source, connection)))
                                    then
                                        raise (IOException "Connection changed before pending admission was confirmed.")

                                    not exitRejected
                                    && (not state.queued.IsEmpty
                                        || (state.pending
                                            |> Map.exists (fun id pending ->
                                                match pending.request with
                                                | Request.Message _ -> not (ClientState.isRestored id state)
                                                | _ -> false)))

                                let mutable pending = true

                                while pending do
                                    let! remaining = onLoop deadline.Token awaitingAdmission
                                    pending <- remaining

                                    if pending then
                                        do! pendingChanged.WaitAsync deadline.Token

                                let! rejected = onLoop deadline.Token (fun () -> exitRejected)

                                if rejected then
                                    do!
                                        postAsync (
                                            ClientEvent.Act(
                                                ClientAction.Notice
                                                    "Exit postponed: a message was rejected. Inspect the recovered draft before leaving."
                                            )
                                        )
                                else
                                    let! writer = onLoop deadline.Token (fun () -> sender)

                                    match writer with
                                    | Some value -> do! value.Finish().WaitAsync deadline.Token
                                    | None -> ()

                                    do!
                                        onLoop deadline.Token (fun () ->
                                            if
                                                not stopped
                                                && state.connected
                                                && obj.ReferenceEquals(source, connection)
                                            then
                                                stopped <- true
                                                app |> Option.iter _.Stop())
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            // boundary: Exit-drain failure disconnects the transport and preserves drafts with a notice.
                            | error ->
                                do!
                                    enqueue cancellation (fun () ->
                                        disconnected source error.Message

                                        act (
                                            ClientAction.Notice
                                                "Exit postponed: pending admission could not be confirmed. Recovered drafts remain available; inspect or retry before leaving."
                                        ))

                            do! enqueue cancellation (fun () -> quitting <- false)
                        }

                    shutdownTask <- Some(Task.Run(Func<Task>(fun () -> finish () :> Task)))

        let execute effect =
            match effect with
            | ClientEffect.DelayReferenceSearch(target, key, version, query) ->
                let identity = target, key

                match referenceSearches.TryGetValue identity with
                | true, previous ->
                    previous.Cancel()
                    previous.Dispose()
                | _ -> ()

                let pending = CancellationTokenSource.CreateLinkedTokenSource cancellation
                let token = pending.Token
                referenceSearches[identity] <- pending

                task {
                    try
                        do! Task.Delay(120, token)

                        do!
                            enqueue token (fun () ->
                                match referenceSearches.TryGetValue identity with
                                | true, current when obj.ReferenceEquals(current, pending) ->
                                    referenceSearches.Remove identity |> ignore
                                    pending.Dispose()
                                    post (ClientEvent.ReferenceSearchDue(target, key, version, query))
                                | _ -> ())
                    with :? OperationCanceledException when token.IsCancellationRequested ->
                        ()
                }
                |> ignore
            | ClientEffect.Send request ->
                match sender with
                | Some writer when writer.TrySend request -> ()
                | _ ->
                    post (
                        ClientEvent.Received(
                            Notification.Problem
                                { id = Some(Request.id request)
                                  session = None
                                  text = "Client send queue is full or closed; request was not sent." }
                        )
                    )
            | ClientEffect.SavePreferences(operation, value) -> savePreferences operation value
            | ClientEffect.Copy text -> copy text
            | ClientEffect.CopySelection(key, snapshot) ->
                copyWithConfirmation (Some(key, snapshot)) snapshot.SelectedText
            | ClientEffect.ReadGitBranch(target, id, directory) ->
                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            task {
                                let! branch = ClientGit.readBranch directory cancellation
                                do! postAsync (ClientEvent.GitBranchRead(target, id, directory, branch))
                            })
                    )

                gitTasks.RemoveAll(fun work -> work.IsCompleted) |> ignore
                gitTasks.Add running
            | ClientEffect.RunShell(target, id, directory, command, share) ->
                let shell =
                    new UserShell(command, directory, fun text -> postAsync (ClientEvent.ShellOutput(target, id, text)))

                shells[id] <- shell

                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            task {
                                try
                                    let! result = shell.Run cancellation

                                    do!
                                        enqueue cancellation (fun () ->
                                            shells.Remove id |> ignore
                                            post (ClientEvent.ShellFinished(target, id, share, result)))
                                finally
                                    (shell :> IDisposable).Dispose()
                            })
                    )

                shellTasks.RemoveAll(fun work -> work.IsCompleted) |> ignore
                shellTasks.Add running
            | ClientEffect.InterruptShell id ->
                match shells.TryGetValue id with
                | true, shell -> shell.Interrupt()
                | _ -> ()
            | ClientEffect.QuitAgent -> requestQuitAgent ()
            | ClientEffect.Quit ->
                match state.host |> Option.map _.mode with
                | Some HostMode.Standalone -> requestQuitAgent ()
                | _ -> requestExit ()

        let handle event =
            match event with
            | ClientEvent.Received(Notification.Problem problem) when quitting ->
                match problem.id |> Option.bind state.pending.TryFind with
                | Some pending ->
                    match pending.request with
                    | Request.Message _ -> exitRejected <- true
                    | _ -> ()
                | None -> ()
            | _ -> ()

            let event =
                match event with
                | ClientEvent.Act(ClientAction.SubmitDraft _ | ClientAction.SubmitComposer) when quitting ->
                    ClientEvent.Act(ClientAction.Notice "Exit is in progress; the draft has been kept.")
                | _ -> event

            let interceptFullComposerDismissal =
                match event, avatar with
                | ClientEvent.Act(ClientAction.Escape | ClientAction.DismissOrInterrupt | ClientAction.HandleInterrupt),
                  Some value when
                    value.StageMode = Galatea.Avatar.AvatarStageMode.Full
                    && value.FullComposerOpen
                    && state.panel.IsNone
                    && not (ClientComposer.omniPaletteVisible state)
                    && (ClientComposer.editor state).Length = 0
                    && (ClientState.conversation state).references.IsEmpty
                    && not (ClientState.conversation state).shellMode
                    ->
                    value.CloseFullComposer()
                    true
                | _ -> false

            if not interceptFullComposerDismissal then
                let effects = apply event

                match event, avatar with
                | ClientEvent.Act(ClientAction.SubmitComposer | ClientAction.SubmitDraft _), Some value when
                    (ClientComposer.editor state).Length = 0
                    ->
                    value.CloseFullComposer()
                | _, Some value when
                    value.StageMode = Galatea.Avatar.AvatarStageMode.Full
                    && not value.FullComposerOpen
                    && (ClientComposer.editor state).Length > 0
                    ->
                    value.OpenFullComposer()
                | _ -> ()

                for effect in effects do
                    execute effect


        let avatarStage columns lines =
            match avatar with
            | Some value when not value.Failed ->
                let layout = ClientComposer.layout columns lines state
                let conversationRows = TerminalLayout.minimumConversationRows lines layout
                let conv = ClientState.conversation state
                let editor = ClientComposer.editor state

                if
                    value.StageMode = Galatea.Avatar.AvatarStageMode.Full
                    && editor.Length > 0
                    && not value.FullComposerOpen
                then
                    value.OpenFullComposer()

                let fullDialogOpen =
                    value.FullComposerOpen
                    || editor.Length > 0
                    || not conv.references.IsEmpty
                    || conv.shellMode
                    || ClientState.hasQuestions state

                TerminalLayout.avatarStageLayoutForModeWithDialog
                    value.StageMode
                    columns
                    lines
                    conversationRows
                    true
                    (ClientComposer.omniPaletteVisible state)
                    (state.panel |> Option.map _.name)
                    fullDialogOpen
            | _ -> AvatarLayout.Hidden

        let loadConfiguration () = act (ClientAction.QueryConfiguration)

        let syncPulseActivity () =
            let active = (ClientChrome.activity state).IsSome
            Volatile.Write(&pulseActive, if active then 1 else 0)

            if active && pulseWake.CurrentCount = 0 then
                pulseWake.Release() |> ignore


        member _.Start() =
            submit <-
                eventHandler (fun () -> not stopped && not lifetime.IsCancellationRequested) handle (fun () ->
                    if pendingChanged.CurrentCount = 0 then
                        pendingChanged.Release() |> ignore

                    publishAvatar ()
                    syncPulseActivity ()
                    invalidate ())

            sender <- Some(createSender connection)

            match preferencesPath with
            | Some path -> act (ClientAction.LoadPreferences(ClientPreferences.load path))
            | None -> ()


        member _.CreateAvatar(createAvatar) =
            let created =
                state.interaction.preferences.avatar
                |> Option.bind (fun options ->
                    try
                        Some(createAvatar options invalidate)
                    // boundary: Optional avatar initialization failure disables presentation without ending the client.
                    with error ->
                        act (ClientAction.Notice("Avatar disabled: " + error.Message))
                        None)

            avatar <- created
            created

        member _.EnableAvatar() =
            publishAvatar <-
                fun () ->
                    let struct (columns, lines) = device.Size

                    avatar
                    |> Option.iter (fun value ->
                        let coReading =
                            state.panel
                            |> Option.exists (fun panel -> TerminalLayout.isRightDrawer panel.name)

                        match avatarStage columns lines with
                        | AvatarLayout.FullStage ->
                            value.Publish(columns, AvatarView.CanvasHeight(columns, lines), state, coReading = false)
                        | AvatarLayout.LeftStage stageCols ->
                            value.Publish(
                                stageCols,
                                AvatarView.CanvasHeight(stageCols, lines),
                                state,
                                coReading = coReading
                            )
                        | AvatarLayout.TopCameo stageRows ->
                            value.Publish(
                                columns,
                                AvatarView.CanvasHeight(columns, stageRows),
                                state,
                                coReading = false
                            )
                        | AvatarLayout.Hidden -> value.Publish(columns, 0, state, coReading = false))


        member _.LoadConfiguration() = loadConfiguration ()

        member _.Receive() =
            task {
                let mutable source = initialConnection

                while not lifetime.IsCancellationRequested do
                    let current = source

                    try
                        let mutable reading = true

                        while reading && not lifetime.IsCancellationRequested do
                            let! packet = current.Read cancellation

                            match packet with
                            | Some(Ok notification) ->
                                do!
                                    enqueue cancellation (fun () ->
                                        if obj.ReferenceEquals(current, connection) then
                                            post (ClientEvent.Received notification))
                            | Some(Error detail) ->
                                do! enqueue cancellation (fun () -> disconnected current detail)
                                reading <- false
                            | None ->
                                do! enqueue cancellation (fun () -> disconnected current "Backend connection closed.")
                                reading <- false
                    with
                    | :? OperationCanceledException -> ()
                    // boundary: Notification reader reports transport read failures through client disconnection state.
                    | error -> do! enqueue cancellation (fun () -> disconnected current error.Message)

                    if not lifetime.IsCancellationRequested then
                        let mutable connected = false

                        while not connected && not lifetime.IsCancellationRequested do
                            do! reconnect.WaitAsync cancellation

                            try
                                let! next = source.Reconnect cancellation

                                match next with
                                | Error detail ->
                                    do! postAsync (ClientEvent.Act(ClientAction.Notice("Reconnect failed: " + detail)))
                                | Ok next ->
                                    do!
                                        onLoop cancellation (fun () ->
                                            sender |> Option.iter _.Close()
                                            connection <- next
                                            sender <- Some(createSender next)
                                            post ClientEvent.Reconnected
                                            loadConfiguration ())

                                    source <- next
                                    connected <- true
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            // boundary: Reconnect loop reports unexpected connection setup faults as a UI notice.
                            | error ->
                                do!
                                    postAsync (
                                        ClientEvent.Act(ClientAction.Notice("Reconnect failed: " + error.Message))
                                    )
            }

        member _.PrepareFrame(render) =
            preparedReaders <- Map.empty
            let snapshot = state

            match panelInstance with
            | Some(owner, _) when owner <> snapshot.selected -> panelInstance <- None
            | Some(_, panels) when
                not (
                    snapshot.panel
                    |> Option.exists (fun panel -> panel.name = PanelKind.Diagnostics)
                )
                ->
                panels.ClearToolDetailsCache()
            | _ -> ()

            render snapshot

        member _.CreateUi(view) =
            let ui =
                UiApp(
                    device,
                    view,
                    themeFor =
                        (fun capabilities ->
                            avatar |> Option.iter (fun value -> value.ConfigureTerminal capabilities)
                            palette <- TerminalTheme.createForCapabilities state.interaction.preferences capabilities

                            TerminalTheme.theme false palette),
                    frameInterval =
                        (match avatar with
                         | Some value when value.Options.OutputFps = 0. -> TimeSpan.Zero
                         | Some value -> TimeSpan.FromSeconds(1. / value.Options.OutputFps)
                         | None -> TimeSpan.FromMilliseconds 16.),
                    interaction = (fun () -> state.interaction.terminal),
                    // Frame preparation and input resolve focus and scroll positions.
                    // These owner-loop messages use the same pure transition without
                    // requesting another frame during preparation.
                    onInteractionChange = (fun value -> apply (ClientEvent.ViewChanged value) |> ignore)
                )

            ui.AfterUpdate <-
                fun () ->
                    reconcileSize ()
                    publishAvatar ()

            ui.FrameCompleted <- fun timing -> avatar |> Option.iter (fun value -> value.FrameCompleted timing)

            ui.BeforeFrame <-
                fun () ->
                    if Interlocked.Exchange(&pulsePending, 0) = 1 then
                        pulseTick <- pulseTick + 1

                    publishAvatar ()

                    avatar
                    |> Option.iter (fun value -> value.BeforeFrame() |> Option.iter (ClientAction.Notice >> act))

            // A control that disappears hands focus to its region, then to the composer.
            ui.Fallback <- fun region targets -> ClientNavigation.fallback state region targets

            // Reader geometry derives from the arranged canvas bounds of this frame.
            ui.LayoutPrepared <-
                fun bounds ->
                    let targets =
                        Set.add (ReaderKey.Conversation state.selected) (preparedReaders |> Map.keys |> Set.ofSeq)

                    let prepared =
                        state
                        |> TerminalPanelState.commitPrepared preparedReaders
                        |> ClientPresentation.prepareReaderLayouts targets bounds

                    preparedReaders <- Map.empty

                    if not (obj.ReferenceEquals(state.interaction.readers, prepared.interaction.readers)) then
                        apply (ClientEvent.ReadersPrepared prepared.interaction.readers) |> ignore

            ui

        member _.Attach(ui, attach) =
            reconcile ()
            app <- Some ui
            attach ui
            syncPulseActivity ()
            act ClientAction.RefreshGitBranch


        member _.CreateGitClock() =
            let timer = new PeriodicTimer(TimeSpan.FromSeconds 10.)

            let clock =
                task {
                    try
                        let mutable active = true

                        while active do
                            let! tick = timer.WaitForNextTickAsync cancellation
                            active <- tick

                            if tick then
                                do! postAsync (ClientEvent.Act ClientAction.RefreshGitBranch)
                    with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                        ()
                }

            gitTasks.Add clock
            timer

        member _.CreatePulseClock() =
            let clock =
                task {
                    try
                        while not lifetime.IsCancellationRequested do
                            if Volatile.Read(&pulseActive) = 1 then
                                do! Task.Delay(100, cancellation)
                                Interlocked.Exchange(&pulsePending, 1) |> ignore
                                invalidate ()
                            else
                                do! pulseWake.WaitAsync cancellation
                    with :? OperationCanceledException when lifetime.IsCancellationRequested ->
                        ()
                }

            gitTasks.Add clock

        member _.Run(ui: UiApp, receive: Task<unit>) =
            task {
                try
                    focus (focusOrigin state).region
                    let uiRun = ui.RunAsync cancellation
                    ready.TrySetResult ui |> ignore
                    avatar |> Option.iter (fun value -> value.Start())
                    do! uiRun
                // boundary: Client runtime captures UI failure so owned background tasks cancel and join before rethrowing.
                with error ->
                    failure <- Some error

                stopped <- true
                waitingPreferences <- None
                sender |> Option.iter _.Close()

                lifetime.Cancel()

                for pending in referenceSearches.Values do
                    pending.Dispose()

                referenceSearches.Clear()

                for shell in shells.Values do
                    shell.Stop()

                for running in
                    (receive :> Task)
                    :: (Option.toList shutdownTask @ List.ofSeq shellTasks @ List.ofSeq gitTasks) do
                    try
                        do! running
                    with
                    | :? OperationCanceledException -> ()
                    // boundary: Shutdown joins every owned client task and retains the first non-cancellation fault.
                    | error ->
                        if failure.IsNone then
                            failure <- Some error

                pulseWake.Dispose()

                if not (obj.ReferenceEquals(connection, initialConnection)) then
                    do! connection.Close()

                match failure with
                | Some error -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
                | None -> ()
            }

        member _.State = state
        member _.Device = device
        member _.Palette = palette
        member _.App = app
        member _.Avatar = avatar
        member _.Reconnect = reconnect
        member _.Act action = act action
        member _.Panels() = panels ()
        member _.CurrentEditor() = currentEditor ()
        member _.SetCurrentEditor value = setCurrentEditor value
        member _.SetEditor key value = setEditor key value
        member _.ReaderFor key = readerFor key
        member _.SetReader key value = setReader key value
        member _.BrowseInput direction = browseInput direction
        member _.OpenLink target = openLink target
        member _.Copy text = copy text
        member _.AvatarStage(columns, lines) = avatarStage columns lines
        member _.PulseTick = pulseTick

        member _.PrepareReader key reader =
            preparedReaders <- preparedReaders.Add(key, reader)
