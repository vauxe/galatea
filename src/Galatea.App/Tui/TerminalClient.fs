namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Terminal

module TerminalClient =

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


    let private safe (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c) || c = '\n' || c = '\t')
        |> Seq.toArray
        |> String

    let private bind = TerminalKeys.bind

    let private regionStart (name: FocusRegion) (target: FocusTarget) =
        target.Region = name.key && (name <> FocusRegion.Composer || target.IsEditor)

    let private configureEditing = TerminalKeys.configureEditing


    let internal runWithAvatar
        (createAvatar: Galatea.Avatar.AvatarOptions -> (unit -> unit) -> AvatarView)
        (device: ITerminalDevice)
        (attach: UiApp -> unit)
        (copyText: string -> Result<unit, string>)
        preferencesPath
        workdir
        selector
        (initialConnection: IClientConnection)
        (cancellation: CancellationToken)
        =
        task {
            use lifetime = CancellationTokenSource.CreateLinkedTokenSource cancellation
            use reconnect = new SemaphoreSlim(0, 1)
            use pendingChanged = new SemaphoreSlim(0, 1)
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

            use clipboard =
                new SingleFlightClipboard(
                    copyText,
                    (fun id owner result ->
                        lock gate (fun () ->
                            if not stopped && not lifetime.IsCancellationRequested then
                                post (ClientEvent.ClipboardFinished(id, owner, result))))
                )

            use preferenceSaver =
                new SingleFlightPreferenceSaver<ClientPreferences>(
                    (fun value ->
                        match preferencesPath with
                        | Some path -> ClientPreferences.save path value
                        | None -> Ok()),
                    (fun operation result -> post (ClientEvent.PreferencesSaved(operation, result)))
                )

            let copyWithConfirmation selection text =
                lock gate (fun () ->
                    copySequence <- copySequence + 1L
                    let id = string copySequence
                    let owner = state.selected

                    if clipboard.TryCopy(id, owner, text) then
                        post (ClientEvent.ClipboardStarted(id, owner, selection))
                    else
                        act (
                            ClientAction.ValidationFailed(
                                ClientOperation.Copy,
                                "Clipboard busy; try again after the current copy finishes."
                            )
                        ))

            let copy text = copyWithConfirmation None text

            let copySelection text =
                if state.interaction.preferences.mouseAutoCopy then
                    copy text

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
                                let! result =
                                    source.Send(Request.QuitAgent(Guid.NewGuid().ToString("N")), deadline.Token)

                                match result with
                                | Ok() -> ()
                                | Error problem -> act (ClientAction.Notice problem.text)
                            with
                            | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
                            | error ->
                                act (
                                    ClientAction.Notice("Agent shutdown confirmation is unavailable: " + error.Message)
                                )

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
                                            if exitRejected then
                                                invalidOp
                                                    "A pending message was rejected; its draft has been recovered."

                                            if
                                                not state.connected || not (obj.ReferenceEquals(source, connection))
                                            then
                                                raise (
                                                    IOException
                                                        "Connection changed before pending admission was confirmed."
                                                )

                                            not state.queued.IsEmpty
                                            || (state.pending
                                                |> Map.exists (fun id pending ->
                                                    match pending.request with
                                                    | Request.Message _ -> not (ClientState.isRestored id state)
                                                    | _ -> false)))

                                    while awaitingAdmission () do
                                        do! pendingChanged.WaitAsync deadline.Token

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
                                | :? InvalidOperationException when exitRejected ->
                                    act (
                                        ClientAction.Notice
                                            "Exit postponed: a message was rejected. Inspect the recovered draft before leaving."
                                    )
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
                    if not (preferenceSaver.TrySave(operation, value)) then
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

            let avatar =
                state.interaction.preferences.avatar
                |> Option.bind (fun options ->
                    try
                        Some(createAvatar options invalidate)
                    with error ->
                        act (ClientAction.Notice("Avatar disabled: " + error.Message))
                        None)

            use _avatarLifetime =
                { new IDisposable with
                    member _.Dispose() =
                        avatar |> Option.iter (fun value -> (value :> IDisposable).Dispose()) }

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

            publishAvatar <-
                fun () ->
                    lock gate (fun () ->
                        let struct (columns, lines) = device.Size

                        avatar
                        |> Option.iter (fun value -> value.Publish(columns, avatarHeight columns lines, state)))

            let loadConfiguration () = act (ClientAction.QueryConfiguration)
            loadConfiguration ()

            let receive =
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

            let mutable preparedReaders = Map.empty

            let view () =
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

                    let conversation = ClientState.conversation snapshot
                    let editor = currentEditor ()
                    let columns, lines = (let struct (w, h) = device.Size in max 1 w, max 1 h)
                    let avatarRows = avatarHeight columns lines
                    let lines = lines - avatarRows

                    let editorKey = currentEditorKey ()
                    let setEditor = setEditor editorKey

                    let mutable commandChoices: CommandSuggestion list = []

                    let completion () =
                        let current = editorFor editorKey

                        let saved =
                            state.interaction.completions.TryFind editorKey
                            |> Option.defaultWith (fun () -> CommandCompletion())

                        saved.Update(current.Text, current.Cursor, commandChoices)

                    let changeCompletion change =
                        act (ClientAction.SetCompletion(editorKey, change (completion ())))


                    let completionVisible () = ClientComposer.completionVisible state

                    let openCommands () =
                        setEditor ((editor.SetCursor 0).Insert "/")
                        focus FocusRegion.Composer

                    let canOpenSessionsFromComposer () = ClientComposer.canOpenSessions state
                    let readerKey = ReaderKey.Conversation snapshot.selected

                    let reader = readerFor readerKey
                    let activeRegion = (focusOrigin snapshot).region
                    let setReader = setReader readerKey
                    let jump = ClientComposer.jumpVisible snapshot

                    let layout = ClientComposer.layout columns lines snapshot

                    let composerTop =
                        layout.workRows
                        + layout.composerGapRows
                        + (if conversation.references.IsEmpty then 0 else 1)
                        + (if conversation.shellMode then 1 else 0)
                        + (if jump then 1 else 0)

                    let bindAction bindings name callback =
                        for chord in ClientPreferences.bindingsFor state.interaction.preferences name do
                            bind bindings chord callback

                    let context id =
                        let reader = readerFor readerKey

                        let item = conversation.items.TryFind id

                        let text =
                            if reader.SelectedText <> "" then
                                reader.SelectedText
                            elif item |> Option.exists (fun entry -> entry.kind = ItemKind.Tool) then
                                match reader.Entries |> List.tryFind (fun entry -> entry.id = id) with
                                | Some entry ->
                                    let displayed =
                                        TranscriptState()
                                            .SetEntries([ { entry with expanded = true } ])
                                            .BeginSelection({ entryId = id; offset = 0 })
                                            .ExtendSelection(
                                                { entryId = id
                                                  offset = entry.text.Length }
                                            )

                                    displayed.SelectedText
                                | None -> ""
                            else
                                item |> Option.map _.text |> Option.defaultValue ""

                        (panels ()).SetContext(id, text, reader.SelectedText <> "")

                        act (
                            ClientAction.UpdatePanel(
                                state.selected,
                                TerminalPanelAction.SetCodeBlock reader.CodeBlockAtCursor
                            )
                        )

                        act (ClientAction.OpenPanel PanelKind.Item)

                    let button key label action =
                        Ui.button label action
                        |> Ui.key key
                        |> Ui.bind (TerminalKeys.configureControl state.interaction.preferences)

                    let dismissInteraction () =
                        if completionVisible () then
                            changeCompletion (fun value -> value.Dismiss())
                            true
                        else
                            dismissPanel ()

                    let exitShell () =
                        act (ClientAction.SetShellMode false)
                        focus FocusRegion.Composer

                    let escape () =
                        if dismissInteraction () then
                            ()
                        elif
                            reader.Selection.IsSome
                            && (not conversation.readerVisible || activeRegion = FocusRegion.Conversation)
                        then
                            setReader (reader.ClearSelection())
                        elif conversation.readerVisible then
                            if not ((panels ()).ClearReaderSelection(state.selected)) then
                                act ClientAction.CloseReader

                        elif
                            state.interaction.searchReturn
                            |> Option.exists (fun (target, _, _, _) -> target = state.selected)
                        then
                            returnToSearch ()
                        elif (ClientState.conversation state).shellMode then
                            exitShell ()
                        else
                            focus FocusRegion.Composer

                    let conversationWidget =
                        ConversationView.element
                            "conversation"
                            palette
                            (fun () -> readerFor readerKey)
                            setReader
                            state.interaction.preferences.mouseAutoCopy
                            copy
                            (fun () -> act (ClientAction.CopySelection readerKey))
                            (ClientAction.ToggleDetails >> act)
                            (fun () ->
                                if conversation.cursor.IsSome then
                                    act (ClientAction.LoadHistory(conversation.cursor, None)))
                            context
                            (fun target ->
                                if state.selected = snapshot.selected then
                                    openLink target)
                            (fun () ->
                                app
                                |> Option.iter (fun current -> current.FocusWhere(regionStart FocusRegion.Composer)))
                            (fun bindings ->
                                TerminalKeys.configureNavigation state.interaction.preferences bindings
                                bindings.Remove(KeyPress.Of Key.Space)
                                bindings.Remove(KeyPress.Of Key.Escape)

                                bindAction bindings KeyActionId.ConversationSelect (fun () ->
                                    setReader (
                                        ((readerFor readerKey).Layout(bindings.Bounds.Width, bindings.Bounds.Height))
                                            .ToggleKeyboardSelection()
                                    ))

                                bindAction bindings KeyActionId.PanelDismiss escape

                                if reader.Selection.IsSome then
                                    bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                                        setReader ((readerFor readerKey).ClearSelection())))
                        |> Ui.region FocusRegion.Conversation.key
                        |> Ui.fill

                    let exitEmptyComposer () =
                        let recoveredWork =
                            state.recoveredDrafts
                            |> Map.exists (fun _ draft -> draft.admission <> AdmissionState.Accepted)

                        let retainedWork =
                            state.retainedNewerDrafts
                            |> Map.exists (fun _ draft -> draft.editor.Length > 0 || not draft.references.IsEmpty)

                        if recoveredWork || retainedWork then
                            act (
                                ClientAction.Notice
                                    "Recovered drafts remain. Review them before exiting, or use /quit."
                            )

                            act (ClientAction.OpenPanel PanelKind.Notice)
                        elif
                            state.workView = ClientWorkView.Conversation
                            && not (ClientState.conversation state).readerVisible
                            && (ClientState.conversation state).references.IsEmpty
                            && not (ClientState.hasPendingCapture state.selected state)
                        then
                            act ClientAction.Quit
                        else
                            act (
                                ClientAction.Notice
                                    "Unsent references remain. Send or remove them before exiting, or use /quit."
                            )

                    let interrupt () =
                        let active = currentEditor ()

                        if dismissInteraction () then ()
                        elif executionActive () then act ClientAction.Interrupt
                        elif active.Length > 0 then replace (currentEditorKey ()) ""
                        else exitEmptyComposer ()

                    let acceptCompletion choice =
                        match choice with
                        | Some choice when choice.disabledReason.IsSome ->
                            act (ClientAction.Notice choice.disabledReason.Value)
                        | Some choice ->
                            let ending = editor.Cursor
                            setEditor (((editor.SetCursor 0).SetCursor(ending, true)).DeleteBackward())
                            changeCompletion (fun value -> value.Dismiss())
                            choice.run ()
                        | None ->
                            act (
                                ClientAction.Notice
                                    "No matching command. Edit the command or remove / to send a message."
                            )

                    let referenceCandidates () =
                        ClientComposer.referenceCandidates state

                    let referenceSelected () =
                        let candidates = referenceCandidates ()

                        let selected =
                            (ClientState.panelModel state).listSelections.TryFind
                                { panel = PanelKind.Reference
                                  slot = PanelListSlot.Completion }

                        candidates
                        |> List.tryFind (fun item -> Some(item.path) = selected)
                        |> Option.orElse (List.tryHead candidates)

                    let acceptReference () =
                        referenceSelected ()
                        |> Option.iter (fun item ->
                            act (ClientState.workspace (WorkspaceAction.CaptureFile(item.path, 0L, None, None)) state))

                    let submitMessage () =
                        let current = ClientState.conversation state
                        let active = currentEditor ()

                        let blockingPanel =
                            state.panel
                            |> Option.filter (fun panel ->
                                not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name))

                        match blockingPanel with
                        | Some panel when panel.name = PanelKind.Reference -> (panels ()).SearchReference()
                        | Some _ -> ()
                        | None when
                            not current.shellMode
                            && active.Text.StartsWith("/rename ", StringComparison.Ordinal)
                            ->
                            act ClientAction.SubmitComposer
                            changeCompletion (fun value -> value.Dismiss())
                        | None when completionVisible () -> acceptCompletion (completion ()).Selected
                        | None when not current.shellMode && (completion ()).Exact.IsSome ->
                            acceptCompletion (completion ()).Exact
                        | None -> act ClientAction.SubmitComposer

                    let submit () =
                        if state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference) then
                            if ClientState.hasPendingCapture state.selected state then
                                act (ClientAction.Progress "Attaching reference…")
                            elif (referenceCandidates ()).IsEmpty then
                                (panels ()).SearchReference()
                            else
                                acceptReference ()
                        else
                            submitMessage ()

                    let copyEditorSelection () =
                        let current = currentEditor ()

                        if current.HasSelection then
                            copySelection current.SelectedText

                    let configureComposer (bindings: Bindings) =
                        configureEditing
                            state.interaction.preferences
                            editor
                            setEditor
                            interrupt
                            (fun () ->
                                if editor.Length = 0 && state.panel.IsNone then
                                    exitEmptyComposer ()
                                else
                                    setEditor (editor.DeleteForward()))
                            escape
                            bindings

                        if not (ClientPreferences.usesChord state.interaction.preferences "Backspace") then
                            let backspace = bindings.TryFind(KeyPress.Of Key.Backspace)

                            bindings.Bind(
                                KeyPress.Of Key.Backspace,
                                fun () ->
                                    if (ClientState.conversation state).shellMode && (currentEditor ()).Length = 0 then
                                        exitShell ()
                                    else
                                        backspace |> Option.iter (fun action -> action ())
                            )

                        for chord, key, direction in [ "Up", Key.Up, 1; "Down", Key.Down, -1 ] do
                            let assigned = ClientPreferences.usesChord state.interaction.preferences chord
                            let original = bindings.TryFind(KeyPress.Of key)

                            if not assigned then
                                bindings.Bind(
                                    KeyPress.Of key,
                                    fun () ->
                                        if
                                            state.panel
                                            |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                                        then
                                            let candidates = referenceCandidates ()

                                            if not candidates.IsEmpty then
                                                let selected = referenceSelected () |> Option.map _.path

                                                let index =
                                                    candidates
                                                    |> List.tryFindIndex (fun item -> Some(item.path) = selected)
                                                    |> Option.defaultValue 0

                                                let next = (index - direction + candidates.Length) % candidates.Length

                                                act (
                                                    ClientAction.UpdatePanel(
                                                        state.selected,
                                                        TerminalPanelAction.SelectList(
                                                            { panel = PanelKind.Reference
                                                              slot = PanelListSlot.Completion },
                                                            candidates[next].path
                                                        )
                                                    )
                                                )
                                        elif completionVisible () then
                                            changeCompletion (fun value -> value.Move(-direction))
                                        elif not (browseInput direction) then
                                            original |> Option.iter (fun action -> action ())
                                )

                        if not (ClientPreferences.usesChord state.interaction.preferences "Left") then
                            let left = bindings.TryFind(KeyPress.Of Key.Left)

                            bindings.Bind(
                                KeyPress.Of Key.Left,
                                fun () ->
                                    if canOpenSessionsFromComposer () then
                                        act (ClientAction.OpenPanel PanelKind.Sessions)
                                    else
                                        left |> Option.iter (fun action -> action ())
                            )

                        if ClientComposer.tabCompletes state then
                            let tab = bindings.TryFind(KeyPress.Of Key.Tab)

                            bindings.Bind(
                                KeyPress.Of Key.Tab,
                                fun () ->
                                    if
                                        state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                                    then
                                        acceptReference ()
                                    elif completionVisible () then
                                        (completion ()).Selected
                                        |> Option.iter (fun choice ->
                                            let ending = editor.Cursor

                                            setEditor (
                                                ((editor.SetCursor 0).SetCursor(ending, true))
                                                    .Insert("/" + choice.command)
                                            ))

                                    else
                                        tab |> Option.iter (fun action -> action ())
                            )

                        // Selecting draft text with the pointer copies it on release or double-click.
                        let drag = bindings.Drag

                        bindings.Drag <-
                            drag
                            |> Option.map (fun start ->
                                fun args ->
                                    start args
                                    |> Option.map (fun session ->
                                        { session with
                                            Finish =
                                                fun finished ->
                                                    session.Finish finished
                                                    copyEditorSelection () }))

                        let doubleClick = bindings.DoubleClick

                        bindings.DoubleClick <-
                            Some(fun args ->
                                doubleClick |> Option.iter (fun handler -> handler args)
                                copyEditorSelection ())

                        bindings.Text <-
                            Some(fun part ->
                                // Prefix characters change the target of the characters after them.
                                match state.panel with
                                | Some panel when panel.name = PanelKind.Reference ->
                                    setCurrentEditor ((currentEditor ()).Insert part)
                                | Some panel when
                                    not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name)
                                    ->
                                    ()
                                | _ -> act (ClientAction.InsertComposerText part)

                                true)

                        bindings.TextBatchBoundary <-
                            Some(fun part ->
                                part = "!"
                                || part = "@"
                                || (state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                                    && (part |> Seq.exists Char.IsWhiteSpace)))

                        bindings.TextBatch <-
                            Some(fun text ->
                                match state.panel with
                                | Some panel when panel.name = PanelKind.Reference ->
                                    setCurrentEditor ((currentEditor ()).Insert text)
                                | Some panel when
                                    not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name)
                                    ->
                                    ()
                                | _ -> setCurrentEditor ((currentEditor ()).Insert text))

                        bindings.Paste <-
                            Some(fun pasted ->
                                if pasted.Length > 262144 then
                                    act (
                                        ClientAction.Notice
                                            "Paste exceeds 262,144 characters. Nothing was inserted; add a file reference or paste a smaller excerpt."
                                    )
                                else
                                    if
                                        state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                                    then
                                        act ClientAction.ClosePanel

                                    setEditor (editor.Insert(pasted.Replace("\r\n", "\n").Replace("\r", "\n")))

                                    changeCompletion (fun value -> value.Dismiss())

                                true)

                        bindAction bindings KeyActionId.ComposerSend submit

                    let editorWidget =
                        Ui.editor
                            { Editor = editor
                              OnChange = setEditor
                              Prompt = if conversation.shellMode then "! " else "> "
                              PromptStyle =
                                TerminalTheme.foreground (
                                    if ClientComposer.focused snapshot then
                                        palette.Accent
                                    else
                                        palette.Foreground
                                )
                                |> Style.withAttributes (
                                    if ClientComposer.focused snapshot then
                                        TextAttributes.Bold
                                    else
                                        TextAttributes.None
                                )
                              Placeholder =
                                if conversation.shellMode then
                                    "Enter a shell command"
                                else if not snapshot.connected then
                                    "Draft kept locally · reconnect to send"
                                else
                                    "Message Galatea"
                              Wrap = true
                              Multiline = true
                              MaximumRows = 6 }
                        |> Ui.key ComposerControl.Editor.key
                        |> Ui.bind configureComposer

                    let suggestion disabledReason (name: string, description, run) =
                        { command = name.ToLowerInvariant()
                          name = name
                          description = description
                          disabledReason = disabledReason
                          run = run }

                    let retries =
                        snapshot.pending
                        |> Map.toList
                        |> List.choose (fun (id, request) ->
                            match request.request with
                            | Request.Message message when
                                request.target = snapshot.selected && ClientState.isRestored id snapshot
                                ->
                                Some(
                                    "Retry admission · "
                                    + safe (
                                        if message.text.Length > 60 then
                                            ClientChrome.abbreviateWithSymbols
                                                snapshot.interaction.preferences.simpleSymbols
                                                60
                                                message.text
                                        else
                                            message.text
                                    ),
                                    "",
                                    fun () -> act (ClientAction.RetryPending id)
                                )
                            | _ -> None)

                        |> List.map (
                            suggestion (
                                if snapshot.connected then
                                    None
                                else
                                    Some "Reconnect before retrying admission"
                            )
                        )

                    let recoveries =
                        snapshot.recoveredDrafts
                        |> Map.toList
                        |> List.collect (fun (id, recovered) ->
                            if recovered.target <> snapshot.selected then
                                []
                            else
                                let description =
                                    safe (ClientChrome.abbreviate 40 recovered.text)
                                    + " · "
                                    + recovered.admission.label
                                    + sprintf " · %d references · %s" recovered.references.Length id

                                [ "Restore recovered message",
                                  description,
                                  (fun () -> act (ClientAction.RestoreRecovered id))
                                  "Copy recovered message",
                                  description,
                                  (fun () -> act (ClientAction.CopyRecovered id)) ])

                    let retainedDrafts =
                        snapshot.retainedNewerDrafts
                        |> Map.toList
                        |> List.choose (fun (id, retained) ->
                            if retained.recovered.target <> snapshot.selected then
                                None
                            else
                                Some(
                                    "Return to newer draft",
                                    safe (ClientChrome.abbreviate 40 retained.editor.Text) + " · " + id,
                                    fun () -> act (ClientAction.ReturnNewerDraft id)
                                ))

                    let openNotice () =
                        act (ClientAction.OpenPanel PanelKind.Notice)

                    let openStatus () =
                        act (ClientAction.OpenPanel PanelKind.Status)

                    let contextualActions =
                        [ match reader.FocusedEntryId with
                          | Some id ->
                              let label =
                                  reader.Entries
                                  |> List.tryFind (fun entry -> entry.id = id)
                                  |> Option.map _.label
                                  |> Option.filter ((<>) "")
                                  |> Option.defaultValue "Selection"

                              yield "Message actions", label, (fun () -> context id)
                          | _ -> ()
                          match conversation.reader with
                          | Some inspected when conversation.readerVisible ->
                              yield
                                  "File actions",
                                  inspected.path,
                                  (fun () -> act (ClientAction.OpenPanel PanelKind.ReaderActions))
                          | _ -> () ]

                    let extraActions =
                        [ if not snapshot.connected then
                              yield
                                  "Reconnect",
                                  "refresh backend state",
                                  (fun () ->
                                      if reconnect.CurrentCount = 0 then
                                          reconnect.Release() |> ignore)
                          yield
                              "Attach file",
                              "find workspace context",
                              (fun () -> act (ClientAction.OpenPanel PanelKind.Files))
                          yield "Insert literal !", "", (fun () -> append snapshot.selected "!") ]
                        @ recoveries
                        @ retainedDrafts
                        @ (if
                               state.interaction.searchReturn
                               |> Option.exists (fun (target, _, _, _) -> target = snapshot.selected)
                           then
                               [ (state.interaction.searchReturn
                                  |> Option.bind (fun (_, panel, _, _) ->
                                      state.panels.TryFind panel
                                      |> Option.map (fun panel -> "Back to " + panel.name.key))
                                  |> Option.defaultValue "Back"),
                                 "",
                                 returnToSearch ]
                           else
                               [])

                    commandChoices <-
                        (contextualActions |> List.map (suggestion None))
                        @ retries
                        @ (ClientCommands.forState snapshot
                           |> List.filter (fun command ->
                               match command.action with
                               | ClientAction.SetShellMode shell -> shell <> conversation.shellMode
                               | _ -> true)
                           |> List.map (fun command ->
                               { command =
                                   command.slash
                                   |> Option.map (fun value -> value.TrimStart('/'))
                                   |> Option.defaultValue (command.name.ToLowerInvariant())
                                 name = command.name
                                 description = command.purpose
                                 disabledReason = CommandAvailability.reason snapshot command.action
                                 run =
                                   fun () ->
                                       match command.action with
                                       | ClientAction.NewSession _ ->
                                           act (ClientAction.NewSession(Guid.NewGuid().ToString("N")))
                                       | action -> act action }))
                        @ (extraActions |> List.map (suggestion None))


                    let panelWidget (panel: ClientPanel) =
                        if panel.name = PanelKind.Reference then
                            let candidates = referenceCandidates ()
                            let selected = referenceSelected () |> Option.map _.path

                            Ui.vertical
                                [ Ui.text (
                                      if panel.request.IsSome then
                                          "Searching references…"
                                      else
                                          let action = if candidates.IsEmpty then " search" else " attach"

                                          let accept =
                                              ClientPreferences.bindingsFor
                                                  snapshot.interaction.preferences
                                                  KeyActionId.ComposerSend
                                              |> String.concat "/"

                                          let back =
                                              ClientPreferences.bindingsFor
                                                  snapshot.interaction.preferences
                                                  KeyActionId.PanelDismiss
                                              |> String.concat "/"

                                          "References · " + accept + action + " · " + back + " close"
                                  )
                                  if candidates.IsEmpty && panel.request.IsNone then
                                      Ui.text "No matching references"
                                  Ui.listBox
                                      { Items = candidates |> List.map _.path
                                        ViewKey = None
                                        Selected =
                                          candidates
                                          |> List.tryFindIndex (fun item -> Some(item.path) = selected)
                                          |> Option.defaultValue 0
                                        OnFocus =
                                          fun index ->
                                              if index >= 0 && index < candidates.Length then
                                                  act (
                                                      ClientAction.UpdatePanel(
                                                          state.selected,
                                                          TerminalPanelAction.SelectList(
                                                              { panel = PanelKind.Reference
                                                                slot = PanelListSlot.Completion },
                                                              candidates[index].path
                                                          )
                                                      )
                                                  )
                                        OnActivate = fun _ -> acceptReference () }
                                  |> Ui.key "reference:completion"
                                  |> Ui.fixedHeight (max 1 (min 6 candidates.Length))
                                  match panel.notice with
                                  | Some message -> Ui.wrapped message
                                  | None -> Ui.text "" ]
                        else
                            (panels ())
                                .Render(
                                    snapshot,
                                    panel = panel,
                                    prepareReader =
                                        (fun key reader -> preparedReaders <- preparedReaders.Add(key, reader)),
                                    width =
                                        (if TerminalLayout.isBrowser panel.name then
                                             columns - 2
                                         elif
                                             panel.name = PanelKind.Settings || TerminalLayout.isWorkArea panel.name
                                         then
                                             columns
                                         elif panel.name = PanelKind.Reader then
                                             match layout.reader with
                                             | ReaderLayout.Beside width -> columns - width - 1
                                             | _ -> columns
                                         else
                                             layout.pickerWidth - 5),
                                    height =
                                        (if TerminalLayout.isBrowser panel.name then
                                             max 1 (lines - 4)
                                         elif
                                             panel.name = PanelKind.Settings || TerminalLayout.isWorkArea panel.name
                                         then
                                             layout.workRows
                                         elif panel.name = PanelKind.Reader then
                                             match layout.reader with
                                             | ReaderLayout.Below rows -> layout.workRows - rows - 1
                                             | _ -> layout.workRows
                                         else
                                             layout.pickerRows - 2),
                                    unread = snapshot.interaction.unreadConversations.Contains snapshot.selected,
                                    capabilities =
                                        (app
                                         |> Option.map _.Capabilities
                                         |> Option.defaultValue TerminalCapabilities.Unknown),
                                    persistPreferences = preferencesPath.IsSome
                                )

                    let conversationView =
                        let padding = if layout.workRows >= 8 then 1 else 0
                        let horizontal = if conversation.readerVisible then 0 else 1

                        Ui.pad horizontal horizontal padding padding conversationWidget |> Ui.fill

                    let renderPanel regionName scrolling panel =
                        let content = panelWidget panel

                        let content =
                            if scrolling then
                                Ui.scroll content
                                |> Ui.key (regionName + ":scroll")
                                |> Ui.fill
                                |> Ui.bind (fun bindings ->
                                    TerminalKeys.configureNavigation state.interaction.preferences bindings
                                    bindAction bindings KeyActionId.PanelDismiss escape)
                            else
                                content.Fill()

                        Ui.vertical [ content ]
                        |> Ui.region regionName
                        |> Ui.fill
                        |> Ui.bind (fun bindings ->
                            TerminalKeys.configureNavigation state.interaction.preferences bindings
                            bindAction bindings KeyActionId.PanelDismiss escape)

                    let content =
                        if
                            snapshot.panel
                            |> Option.exists (fun panel -> TerminalLayout.isWorkArea panel.name)
                        then
                            renderPanel "panel" true snapshot.panel.Value
                        elif snapshot.workView = ClientWorkView.Settings then
                            renderPanel "settings" true snapshot.settings
                        elif
                            snapshot.panel
                            |> Option.exists (fun panel -> TerminalLayout.isInline panel.name)
                        then
                            Ui.vertical
                                [ conversationView
                                  renderPanel "panel" false snapshot.panel.Value |> Ui.fixedHeight 5 ]
                            |> Ui.fill
                        else
                            match ClientState.readerPanel snapshot with
                            | Some saved when conversation.readerVisible ->
                                let readerPanel = { saved with name = PanelKind.Reader }
                                let readerView = renderPanel "reader" false readerPanel
                                let separator = TerminalTheme.foreground palette.Outline

                                match layout.reader with
                                | ReaderLayout.Beside width ->
                                    Ui.horizontal
                                        [ conversationView.FixedWidth(width)
                                          (Ui.styled
                                              separator
                                              (String.replicate
                                                  (max 1 layout.workRows)
                                                  (if snapshot.interaction.preferences.simpleSymbols then
                                                       "|\n"
                                                   else
                                                       "│\n")))
                                              .FixedWidth(1)
                                              .FillHeight()
                                          readerView.FillWidth() ]
                                    |> Ui.fill
                                | ReaderLayout.Below height ->
                                    Ui.vertical
                                        [ conversationView.FixedHeight(height)
                                          (Ui.styled
                                              separator
                                              (String(
                                                  (if snapshot.interaction.preferences.simpleSymbols then
                                                       '-'
                                                   else
                                                       '─'),
                                                  max 1 columns
                                              )))
                                              .FixedHeight(1)
                                          readerView.FillHeight() ]
                                    |> Ui.fill
                                | ReaderLayout.Single ->
                                    match snapshot.interaction.lastReadingRegion.TryFind snapshot.selected with
                                    | Some FocusRegion.Conversation -> conversationView
                                    | _ -> readerView
                            | _ -> conversationView

                    let screen =
                        ClientBottomPane.render
                            palette
                            columns
                            layout
                            snapshot
                            reader
                            (completion ())
                            content
                            editorWidget
                            { dispatch = act
                              reconnect =
                                (fun () ->
                                    if reconnect.CurrentCount = 0 then
                                        reconnect.Release() |> ignore)
                              exitShell = exitShell
                              jumpToLatest =
                                (fun () ->
                                    setReader (reader.JumpToLatest())
                                    act ClientAction.ShowConversation
                                    focus FocusRegion.Conversation) }

                    let tooSmall =
                        columns < (if conversation.shellMode then 28 else 20)
                        || lines < layout.minimumRows

                    let commandOverlay () =
                        let count = (completion ()).Matches.Length
                        let height = min (max 1 (composerTop - 1)) (min 8 (max 1 count) + 1)
                        let visibleRows = max 1 (height - 1)
                        let first = max 0 ((completion ()).Index - visibleRows + 1)
                        let top = composerTop - height

                        let draw (painter: Painter) =
                            for y = 0 to painter.Height - 1 do
                                let index = first + y
                                let selected = y < visibleRows && index = (completion ()).Index && count > 0
                                let hint = y = painter.Height - 1 && height > 1

                                let style =
                                    { Style.Default with
                                        Foreground =
                                            if selected then palette.SelectedText
                                            elif hint then palette.Muted
                                            else palette.Foreground
                                        Background = if selected then palette.Selection else palette.Surface
                                        Attributes =
                                            if selected then
                                                TextAttributes.Bold
                                                ||| (if
                                                         palette.Selection = Color.Default
                                                         && palette.SelectedText = Color.Default
                                                     then
                                                         TextAttributes.Reverse
                                                     else
                                                         TextAttributes.None)
                                            else
                                                TextAttributes.None }

                                painter.Fill(0, y, painter.Width, 1, style)

                                let text =
                                    if hint then
                                        ClientBottomPane.completionHint painter.Width (completion ()) snapshot
                                    elif count = 0 then
                                        "No matching commands"
                                    elif index < count then
                                        let choice = (completion ()).Matches[index]

                                        let description =
                                            match choice.disabledReason with
                                            | Some reason -> " — Unavailable: " + reason
                                            | None when choice.description = "" -> ""
                                            | None -> " — " + choice.description

                                        (if selected then
                                             (if snapshot.interaction.preferences.simpleSymbols then
                                                  "> "
                                              else
                                                  "› ")
                                         else
                                             "  ")
                                        + "/"
                                        + choice.command
                                        + description
                                    else
                                        ""

                                painter.Write(0, y, safe text, style) |> ignore

                        Ui.placed
                            0
                            (max 0 top)
                            (Ui.canvas
                                { Draw = draw
                                  Measure = fun _ -> height
                                  Focusable = false }
                             |> Ui.key "command-completion"
                             |> Ui.fixedHeight height
                             |> Ui.bind (fun bindings ->
                                 bindings.Click <-
                                     Some(fun args ->
                                         let row = args.LocalRow

                                         if row >= 0 && row < visibleRows && first + row < count then
                                             acceptCompletion ((completion ()).Select(first + row)).Selected
                                         else
                                             focus FocusRegion.Composer
                                             invalidate ())

                                 bindings.Wheel <-
                                     Some(fun delta _ ->
                                         changeCompletion (fun value -> value.Move(if delta < 0 then -1 else 1)))))

                    let layers =
                        match snapshot.panel with
                        | _ when tooSmall -> [ Ui.layer (Ui.wrapped "Resize terminal to continue." |> Ui.fill) ]
                        | _ when completionVisible () && layout.workRows > 0 ->
                            [ Ui.layer screen; Ui.layer (commandOverlay ()) ]
                        | None -> [ Ui.layer screen ]
                        | Some panel when TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name ->
                            [ Ui.layer screen ]
                        | Some panel when panel.name = PanelKind.Reference ->
                            let height =
                                min (max 1 layout.workRows) (UiMeasure.height (panelWidget panel) (columns - 2) + 2)

                            [ Ui.layer screen
                              Ui.layer (
                                  Ui.placed
                                      1
                                      (max 0 (layout.workRows - height))
                                      (TerminalTheme.raised palette (panelWidget panel)
                                       |> Ui.fixedWidth (max 1 (columns - 2))
                                       |> Ui.fixedHeight height)
                              ) ]
                        | Some panel when TerminalLayout.isBrowser panel.name ->
                            let backKeys =
                                [ KeyActionId.PanelDismiss; KeyActionId.ComposerInterrupt ]
                                |> List.collect (ClientPreferences.bindingsFor state.interaction.preferences)
                                |> List.distinct
                                |> String.concat " / "

                            [ Ui.modal
                                  None
                                  (Ui.border
                                      { Style = TerminalTheme.foreground palette.Outline
                                        FocusedStyle = None
                                        Title = "" }
                                      (Ui.vertical
                                          [ Ui.spans
                                                Clip
                                                [ ClientChrome.statusSpans palette (max 1 (columns - 2)) snapshot ]
                                            |> Ui.fixedHeight 1
                                            renderPanel "panel" false panel
                                            Ui.flow
                                                [ button "browser.status" "Status" openStatus
                                                  if
                                                      snapshot.notice.IsSome
                                                      || not snapshot.feedback.conditions.IsEmpty
                                                  then
                                                      button "browser.notice" "Notice" openNotice
                                                  if not snapshot.attention.IsEmpty then
                                                      button
                                                          "browser.attention"
                                                          (sprintf "Sessions (%d)" snapshot.attention.Count)
                                                          (fun () -> act ClientAction.OpenAttention)
                                                  TerminalTheme.line
                                                      [ TerminalTheme.secondary palette (backKeys + " back") ] ]
                                            |> Ui.region FocusRegion.Panel.key ])
                                   |> Ui.key "file-browser"
                                   |> Ui.fill) ]
                        | Some panel ->
                            let pickerContent =
                                TerminalTheme.raised
                                    palette
                                    (Ui.border
                                        { Style = TerminalTheme.foreground palette.Outline
                                          FocusedStyle = None
                                          Title = "" }
                                        (Ui.pad 1 1 0 0 (renderPanel "panel" true panel)))

                            let height =
                                min
                                    (max 3 (lines - (lines - layout.workRows)))
                                    (UiMeasure.height (panelWidget panel) (layout.pickerWidth - 4) + 2)
                                |> max 3

                            // Short choices are anchored immediately above their input surface.
                            let left = min 1 (max 0 (columns - layout.pickerWidth))
                            let top = max 0 (layout.workRows - height)

                            [ Ui.layer screen
                              Ui.modal
                                  (Some escape)
                                  (Ui.placed
                                      left
                                      top
                                      (pickerContent
                                       |> Ui.key "picker"
                                       |> Ui.fixedWidth layout.pickerWidth
                                       |> Ui.fixedHeight height)) ]

                    Ui.layers layers
                    |> fun content ->
                        match avatar with
                        | Some value when avatarRows > 0 ->
                            let stage =
                                value.Element avatarRows
                                |> Ui.bind (fun bindings ->
                                    for definition in ClientPreferences.actions do
                                        if definition.scope = KeyScope.Application then
                                            for chord in
                                                ClientPreferences.bindingsFor
                                                    state.interaction.preferences
                                                    definition.id do
                                                bindings.Remove(TerminalInput.mapChord chord: string)
                                                bindings.Remove(chord: string))

                            Ui.vertical [ stage; content |> Ui.fill ]
                        | _ -> content
                    |> Ui.paint
                        { Style.Default with
                            Background = palette.Background }
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureNavigation state.interaction.preferences bindings

                        if avatarRows > 0 then
                            let reserved =
                                ClientPreferences.actions
                                |> List.collect (fun action ->
                                    ClientPreferences.bindingsFor state.interaction.preferences action.id)
                                |> List.choose KeyChord.tryParse
                                |> Set.ofList

                            avatar |> Option.iter (fun value -> value.BindShortcuts(bindings, reserved))

                        bindAction bindings KeyActionId.PanelDismiss escape

                        bindAction bindings KeyActionId.ComposerInterrupt (fun () ->
                            if not (dismissInteraction ()) && executionActive () then
                                act ClientAction.Interrupt)

                        let move direction () =
                            let visible =
                                app
                                |> Option.map (fun value -> value.Targets |> List.map _.Region |> Set.ofList)
                                |> Option.defaultValue (set [ FocusRegion.Composer.key ])

                            let regions =
                                if
                                    snapshot.panel
                                    |> Option.exists (fun panel ->
                                        not (
                                            TerminalLayout.isWorkArea panel.name
                                            || TerminalLayout.isInline panel.name
                                        ))
                                then
                                    [ FocusRegion.Panel ]
                                else
                                    [ FocusRegion.Conversation
                                      FocusRegion.Reader
                                      FocusRegion.Settings
                                      FocusRegion.Panel
                                      FocusRegion.Composer ]
                                    |> List.filter (fun region -> visible.Contains region.key)

                            let focused =
                                app
                                |> Option.bind _.FocusedRegion
                                |> Option.map FocusRegion.ofKey
                                |> Option.defaultValue (focusOrigin state).region

                            if not regions.IsEmpty then
                                let index = regions |> List.tryFindIndex ((=) focused) |> Option.defaultValue 0
                                focus regions[(index + direction + regions.Length) % regions.Length]

                        bindAction bindings KeyActionId.ApplicationNextRegion (move 1)
                        bindAction bindings KeyActionId.ApplicationPreviousRegion (move -1)

                        bindAction bindings KeyActionId.ApplicationActions (fun () ->
                            let focused = app |> Option.bind _.FocusedRegion |> Option.map FocusRegion.ofKey

                            if focused = Some FocusRegion.Conversation && reader.FocusedEntryId.IsSome then
                                context reader.FocusedEntryId.Value
                            elif focused = Some FocusRegion.Reader then
                                act (ClientAction.OpenPanel PanelKind.ReaderActions)
                            else
                                openCommands ())

                        for command in ClientCommands.forState snapshot do
                            command.binding
                            |> Option.iter (fun key -> bindAction bindings key (fun () -> act command.action))))

            let mutable failure: exn option = None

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

            use _resizeSubscription = device.Resized.Subscribe(fun _ -> lock gate reconcile)
            reconcile ()
            app <- Some ui
            attach ui
            act ClientAction.RefreshGitBranch

            // Git metadata is local, optional and refreshed outside the render path.
            use _gitClock =
                new Timer(TimerCallback(fun _ -> act ClientAction.RefreshGitBranch), null, 10_000, 10_000)

            try
                focus (focusOrigin state).region
                let uiRun = ui.RunAsync lifetime.Token
                avatar |> Option.iter (fun value -> value.Start())
                do! uiRun
            with error ->
                failure <- Some error

            lock gate (fun () ->
                stopped <- true
                clipboard.Close()
                preferenceSaver.Close()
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

    let internal runWithPreferences device attach copyText preferencesPath workdir selector connection cancellation =
        runWithAvatar AvatarView.create device attach copyText preferencesPath workdir selector connection cancellation

    /// Uses the same view and event loop with an injected terminal device.
    let runWith (device: ITerminalDevice) attach copyText workdir selector connection cancellation =
        runWithPreferences device attach copyText None workdir selector connection cancellation

    let run preferencesPath workdir selector connection cancellation =
        match TerminalDevice.console () with
        | Error problem -> Task.FromException(InvalidOperationException problem)
        | Ok device ->
            runWithPreferences
                device
                ignore
                ClientPreferences.copyText
                (Some preferencesPath)
                workdir
                selector
                connection
                cancellation
