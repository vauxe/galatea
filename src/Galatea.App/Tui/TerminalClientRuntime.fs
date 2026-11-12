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
    let internal eventHandler gate running handle changed =
        let events = Queue<ClientEvent>()
        let mutable processing = false

        fun event ->
            lock gate (fun () ->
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
                            processing <- false)


    /// Owns one terminal client's mutable state and running effects.
    type ClientRun
        (
            device: ITerminalDevice,
            preferencesPath: string option,
            workdir: string,
            selector: string,
            initialConnection: IClientConnection,
            lifetime: CancellationTokenSource,
            reconnect: SemaphoreSlim,
            pendingChanged: SemaphoreSlim
        ) =
        let mutable quitting = false
        let mutable exitRejected = false
        let mutable shutdownTask: Task option = None

        let mutable submit: ClientEvent -> unit =
            fun _ -> invalidOp "Client has not started."

        let post event = submit event
        let act action = post (ClientEvent.Act action)
        let mutable state = ClientState.create workdir selector
        let mutable panelInstance: (string * TerminalPanels) option = None
        let gate = obj ()
        let mutable connection = initialConnection

        let shells = Dictionary<string, UserShell>()
        let shellTasks = ResizeArray<Task>()
        let gitTasks = ResizeArray<Task>()
        let mutable publishAvatar: unit -> unit = ignore
        let mutable app: UiApp option = None
        let mutable palette = TerminalTheme.create None
        let mutable stopped = false
        let invalidate () = app |> Option.iter _.Invalidate()

        let reconcile () = act ClientAction.RefreshLayout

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

        let replace key text =
            setEditor key ((editorFor key).Replace text)

        let browseInput direction =
            lock gate (fun () ->
                if ClientState.canBrowseInput direction state then
                    act (ClientAction.BrowseInput direction)
                    true
                else
                    false)

        let readerFor target =
            state.interaction.readers.TryFind target
            |> Option.defaultWith (fun () -> TranscriptState())

        let setReader target value =
            act (ClientAction.SetReader(target, value))


        let append target text =
            let key =
                state.conversations
                |> Map.toSeq
                |> Seq.tryFind (fun (key, value) -> key = target || value.session = Some target)
                |> Option.map fst
                |> Option.defaultValue target

            let editor = editorFor (composerKey key false)
            setEditor (composerKey key false) ((editor.SetCursor editor.Length).Insert text)
            act ClientAction.ClosePanel
            focus FocusRegion.Composer

        let executionActive () = ClientComposer.executionActive state

        let dismissPanel () =
            match state.panel with
            | Some _ ->
                act ClientAction.ClosePanel
                true
            | None when state.workView = ClientWorkView.Settings ->
                act ClientAction.CloseSettings
                true
            | None -> false

        let openLink target =
            match ConversationLinks.parse target with
            | Some(ConversationLink.Web uri) ->
                try
                    Process.Start(ProcessStartInfo(uri.AbsoluteUri, UseShellExecute = true))
                    |> Option.ofObj
                    |> Option.iter _.Dispose()
                with error ->
                    act (ClientAction.Notice("Cannot open link: " + error.Message))
            | Some(ConversationLink.File(path, line)) ->
                act (ClientState.workspace (WorkspaceAction.Preview(path, PreviewPosition.Line line, 8192)) state)
            | None -> act (ClientAction.Notice "This link is not a web address or a workspace file location.")

        let revealResult id =
            act (ClientAction.RevealSearchResult id)

        let returnToSearch () = act ClientAction.ReturnToSearch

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
                          append = append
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

        let mutable clipboard: SingleFlightClipboard option = None

        let mutable preferenceSaver: SingleFlightPreferenceSaver<ClientPreferences> option =
            None

        let mutable avatar: AvatarView option = None
        let mutable preparedReaders: Map<ReaderKey, TranscriptState> = Map.empty
        let mutable failure: exn option = None

        let copyWithConfirmation selection text =
            lock gate (fun () ->
                copySequence <- copySequence + 1L
                let id = string copySequence
                let owner = state.selected

                if clipboard.Value.TryCopy(id, owner, text) then
                    post (ClientEvent.ClipboardStarted(id, owner, selection))
                else
                    act (
                        ClientAction.ValidationFailed(
                            ClientOperation.Copy,
                            "Clipboard busy; try again after the current copy finishes."
                        )
                    ))

        let copy text = copyWithConfirmation None text

        let disconnected (source: IClientConnection) detail =
            lock gate (fun () ->
                if not stopped && obj.ReferenceEquals(source, connection) && state.connected then
                    sender |> Option.iter _.Close()
                    post (ClientEvent.Disconnected detail)
                    // Wake the reader and retire this transport. Its work is admission-unknown.
                    source.Close() |> ignore)

        let createSender source =
            let writer =
                new OrderedConnectionSender<IClientConnection>(
                    source,
                    (fun source request cancellation -> source.Send(request, cancellation)),
                    (fun source _request result ->
                        lock gate (fun () ->
                            if not stopped && obj.ReferenceEquals(source, connection) then
                                match result with
                                | SendOutcome.Sent -> ()
                                | SendOutcome.Problem problem ->
                                    post (ClientEvent.Received(Notification.Problem problem))
                                | SendOutcome.TimedOut ->
                                    disconnected source "Backend write timed out; admission is unknown."
                                | SendOutcome.Failed error -> disconnected source error.Message)),
                    128,
                    TimeSpan.FromSeconds 10.,
                    lifetime.Token
                )

            writer.Completion.ContinueWith(fun (completed: Task) ->
                completed.Exception
                |> Option.ofObj
                |> Option.iter (fun error ->
                    disconnected source ("Client sender failed: " + error.GetBaseException().Message)))
            |> ignore

            writer

        let requestQuitAgent () =
            if not quitting then
                quitting <- true
                let source = connection
                act (ClientAction.Progress "Requesting agent shutdown.")

                let finish () =
                    task {
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource lifetime.Token
                        deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                        try
                            let! result = source.Send(Request.QuitAgent(Guid.NewGuid().ToString("N")), deadline.Token)

                            match result with
                            | Ok() -> ()
                            | Error problem -> act (ClientAction.Notice problem.text)
                        with
                        | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                        | error ->
                            act (ClientAction.Notice("Agent shutdown confirmation is unavailable: " + error.Message))

                        lock gate (fun () -> quitting <- false)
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
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource lifetime.Token
                            deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                            try
                                let awaitingAdmission () =
                                    lock gate (fun () ->
                                        if
                                            not exitRejected
                                            && (not state.connected || not (obj.ReferenceEquals(source, connection)))
                                        then
                                            raise (
                                                IOException
                                                    "Connection changed before pending admission was confirmed."
                                            )

                                        not exitRejected
                                        && (not state.queued.IsEmpty
                                            || (state.pending
                                                |> Map.exists (fun id pending ->
                                                    match pending.request with
                                                    | Request.Message _ -> not (ClientState.isRestored id state)
                                                    | _ -> false))))

                                while awaitingAdmission () do
                                    do! pendingChanged.WaitAsync deadline.Token

                                if lock gate (fun () -> exitRejected) then
                                    act (
                                        ClientAction.Notice
                                            "Exit postponed: a message was rejected. Inspect the recovered draft before leaving."
                                    )
                                else
                                    let writer = lock gate (fun () -> sender)

                                    match writer with
                                    | Some value -> do! value.Finish().WaitAsync deadline.Token
                                    | None -> ()

                                    lock gate (fun () ->
                                        if
                                            not stopped && state.connected && obj.ReferenceEquals(source, connection)
                                        then
                                            stopped <- true
                                            app |> Option.iter _.Stop())
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            | error ->
                                lock gate (fun () ->
                                    if not stopped && not lifetime.IsCancellationRequested then
                                        disconnected source error.Message

                                        act (
                                            ClientAction.Notice
                                                "Exit postponed: pending admission could not be confirmed. Recovered drafts remain available; inspect or retry before leaving."
                                        ))

                            lock gate (fun () -> quitting <- false)
                        }

                    shutdownTask <- Some(Task.Run(Func<Task>(fun () -> finish () :> Task)))

        let execute effect =
            match effect with
            | ClientEffect.DelayReferenceSearch(target, key, version, query) ->
                task {
                    try
                        do! Task.Delay(120, lifetime.Token)
                        post (ClientEvent.ReferenceSearchDue(target, key, version, query))
                    with :? OperationCanceledException ->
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
            | ClientEffect.SavePreferences(operation, value) ->
                if not (preferenceSaver.Value.TrySave(operation, value)) then
                    post (ClientEvent.PreferencesSaved(operation, Error "Preference saving is closed."))
            | ClientEffect.Copy text -> copy text
            | ClientEffect.CopySelection(key, snapshot) ->
                copyWithConfirmation (Some(key, snapshot)) snapshot.SelectedText
            | ClientEffect.ReadGitBranch(target, id, directory) ->
                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            task {
                                let! branch = ClientGit.readBranch directory lifetime.Token
                                post (ClientEvent.GitBranchRead(target, id, directory, branch))
                            })
                    )

                gitTasks.RemoveAll(fun work -> work.IsCompleted) |> ignore
                gitTasks.Add running
            | ClientEffect.RunShell(target, id, directory, command, share) ->
                let shell =
                    new UserShell(command, directory, fun text -> post (ClientEvent.ShellOutput(target, id, text)))

                shells[id] <- shell

                let running =
                    Task.Run<unit>(
                        Func<Task<unit>>(fun () ->
                            task {
                                try
                                    let! result = shell.Run lifetime.Token
                                    post (ClientEvent.ShellFinished(target, id, share, result))
                                finally
                                    lock gate (fun () -> shells.Remove id |> ignore)
                                    (shell :> IDisposable).Dispose()
                            })
                    )

                shellTasks.RemoveAll(fun work -> work.IsCompleted) |> ignore
                shellTasks.Add running
            | ClientEffect.InterruptShell id ->
                lock gate (fun () ->
                    match shells.TryGetValue id with
                    | true, shell -> shell.Interrupt()
                    | _ -> ())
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

            let effects = apply event

            for effect in effects do
                execute effect


        let avatarHeight columns lines =
            match avatar with
            | Some value when
                not value.Failed
                && state.panel.IsNone
                && state.workView = ClientWorkView.Conversation
                ->
                let layout = ClientComposer.layout columns lines state
                let conversationRows = TerminalLayout.minimumConversationRows lines layout
                AvatarView.Height(columns, lines, conversationRows)
            | _ -> 0

        let loadConfiguration () = act (ClientAction.QueryConfiguration)


        member _.CreateClipboard(copyText) =
            let created =
                new SingleFlightClipboard(
                    copyText,
                    (fun id owner result ->
                        lock gate (fun () ->
                            if not stopped && not lifetime.IsCancellationRequested then
                                post (ClientEvent.ClipboardFinished(id, owner, result))))
                )

            clipboard <- Some created
            created

        member _.CreatePreferenceSaver() =
            let created =
                new SingleFlightPreferenceSaver<ClientPreferences>(
                    (fun value ->
                        match preferencesPath with
                        | Some path -> ClientPreferences.save path value
                        | None -> Ok()),
                    (fun operation result -> post (ClientEvent.PreferencesSaved(operation, result)))
                )

            preferenceSaver <- Some created
            created

        member _.Start() =
            submit <-
                eventHandler gate (fun () -> not stopped && not lifetime.IsCancellationRequested) handle (fun () ->
                    if pendingChanged.CurrentCount = 0 then
                        pendingChanged.Release() |> ignore

                    publishAvatar ()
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
                    with error ->
                        act (ClientAction.Notice("Avatar disabled: " + error.Message))
                        None)

            avatar <- created
            created

        member _.EnableAvatar() =
            publishAvatar <-
                fun () ->
                    lock gate (fun () ->
                        let struct (columns, lines) = device.Size

                        avatar
                        |> Option.iter (fun value -> value.Publish(columns, avatarHeight columns lines, state)))


        member _.LoadConfiguration() = loadConfiguration ()

        member _.Receive() =
            task {
                while not lifetime.IsCancellationRequested do
                    let source = lock gate (fun () -> connection)

                    try
                        let mutable reading = true

                        while reading && not lifetime.IsCancellationRequested do
                            let! packet = source.Read lifetime.Token

                            match packet with
                            | Some(Ok notification) ->
                                lock gate (fun () ->
                                    if obj.ReferenceEquals(source, connection) then
                                        post (ClientEvent.Received notification))
                            | Some(Error detail) ->
                                disconnected source detail
                                reading <- false
                            | None ->
                                disconnected source "Backend connection closed."
                                reading <- false
                    with
                    | :? OperationCanceledException -> ()
                    | error -> disconnected source error.Message

                    if not lifetime.IsCancellationRequested then
                        let mutable connected = false

                        while not connected && not lifetime.IsCancellationRequested do
                            do! reconnect.WaitAsync lifetime.Token

                            try
                                let! next = source.Reconnect lifetime.Token

                                lock gate (fun () ->
                                    sender |> Option.iter _.Close()
                                    connection <- next
                                    sender <- Some(createSender next)
                                    connected <- true
                                    post ClientEvent.Reconnected
                                    loadConfiguration ())
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            | error -> act (ClientAction.Notice("Reconnect failed: " + error.Message))
            }

        member _.PrepareFrame(render) =
            lock gate (fun () ->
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

                render snapshot)

        member _.CreateUi(view) =
            let ui =
                UiApp(
                    device,
                    view,
                    themeFor =
                        (fun capabilities ->
                            palette <-
                                TerminalTheme.createForPreferences
                                    state.interaction.preferences
                                    capabilities.Output.ColorDepth
                                    capabilities.Background

                            { TerminalTheme.theme palette with
                                SimpleSymbols = state.interaction.preferences.simpleSymbols }),
                    gate = gate,
                    frameInterval =
                        (match avatar with
                         | Some value when value.Options.OutputFps = 0. -> TimeSpan.Zero
                         | Some value -> TimeSpan.FromSeconds(1. / value.Options.OutputFps)
                         | None -> TimeSpan.FromMilliseconds 16.),
                    interaction = (fun () -> state.interaction.terminal),
                    // Frame preparation and input resolve focus and scroll positions.
                    // That view state is committed directly: it runs no transition,
                    // executes no effect, and requests no further frame.
                    onInteractionChange =
                        (fun value ->
                            state <-
                                { state with
                                    interaction =
                                        { state.interaction with
                                            terminal = value } })
                )

            ui.AfterUpdate <- publishAvatar

            ui.FrameCompleted <- fun timing -> avatar |> Option.iter (fun value -> value.FrameCompleted timing)

            ui.BeforeFrame <-
                fun () ->
                    publishAvatar ()

                    lock gate (fun () ->
                        avatar
                        |> Option.iter (fun value -> value.BeforeFrame() |> Option.iter (ClientAction.Notice >> act)))

            // A control that disappears hands focus to its region, then to the composer.
            ui.Fallback <- fun region targets -> ClientNavigation.fallback state region targets

            // Reader geometry derives from the arranged canvas bounds of this frame.
            ui.LayoutPrepared <-
                fun bounds ->
                    state <-
                        state
                        |> TerminalPanelState.commitPrepared preparedReaders
                        |> ClientPresentation.prepareReaderLayouts bounds

                    preparedReaders <- Map.empty

            // A focus move is a client event; it runs after the frame, not during preparation.
            ui.FocusChanged <-
                fun target ->
                    target
                    |> Option.iter (fun target ->
                        // Cancellation can close admission while the current frame resolves focus.
                        let admitted =
                            ui.TryPost(fun () ->
                                act (ClientAction.ReadingRegionChanged(FocusRegion.ofKey target.Region)))

                        if not admitted && not stopped && not lifetime.IsCancellationRequested then
                            invalidOp "The terminal could not queue a focus change.")

            ui

        member _.SubscribeResize() =
            device.Resized.Subscribe(fun _ -> lock gate reconcile)

        member _.Attach(ui, attach) =
            reconcile ()
            app <- Some ui
            attach ui
            act ClientAction.RefreshGitBranch


        member _.CreateGitClock() =
            new Timer(TimerCallback(fun _ -> act ClientAction.RefreshGitBranch), null, 10_000, 10_000)

        member _.Run(ui: UiApp, receive: Task<unit>) =
            task {
                try
                    focus (focusOrigin state).region
                    let uiRun = ui.RunAsync lifetime.Token
                    avatar |> Option.iter (fun value -> value.Start())
                    do! uiRun
                with error ->
                    failure <- Some error

                lock gate (fun () ->
                    stopped <- true
                    clipboard.Value.Close()
                    preferenceSaver.Value.Close()
                    sender |> Option.iter _.Close())

                lifetime.Cancel()

                lock gate (fun () ->
                    for shell in shells.Values do
                        shell.Stop())

                for running in
                    (receive :> Task)
                    :: (Option.toList shutdownTask @ List.ofSeq shellTasks @ List.ofSeq gitTasks) do
                    try
                        do! running
                    with
                    | :? OperationCanceledException -> ()
                    | error ->
                        if failure.IsNone then
                            failure <- Some error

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
        member _.PreferencesPath = preferencesPath
        member _.Reconnect = reconnect
        member _.Act action = act action
        member _.Panels() = panels ()
        member _.CurrentEditor() = currentEditor ()
        member _.CurrentEditorKey() = currentEditorKey ()
        member _.SetCurrentEditor value = setCurrentEditor value
        member _.EditorFor key = editorFor key
        member _.SetEditor key value = setEditor key value
        member _.ReaderFor key = readerFor key
        member _.SetReader key value = setReader key value
        member _.Focus region = focus region
        member _.BrowseInput direction = browseInput direction
        member _.Replace key text = replace key text
        member _.DismissPanel() = dismissPanel ()
        member _.ExecutionActive() = executionActive ()
        member _.OpenLink target = openLink target
        member _.ReturnToSearch() = returnToSearch ()
        member _.Append target text = append target text
        member _.Copy text = copy text
        member _.AvatarHeight columns lines = avatarHeight columns lines
        member _.Invalidate() = invalidate ()

        member _.PrepareReader key reader =
            preparedReaders <- preparedReaders.Add(key, reader)
