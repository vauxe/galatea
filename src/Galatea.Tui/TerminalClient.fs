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

    let private safe (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c) || c = '\n' || c = '\t')
        |> Seq.toArray
        |> String

    let private bind = TerminalKeys.bind

    let private regionStart name (target: FocusTarget) =
        target.Region = name && (name <> "composer" || target.IsEditor)

    let private configureEditing = TerminalKeys.configureEditing


    let private runClient
        (device: ITerminalDevice)
        (attach: UiApp -> unit)
        (copyText: string -> Result<unit, string>)
        preferencesPath
        workdir
        selector
        (initialConnection: Connection)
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
            let mutable app: UiApp option = None
            let mutable palette = TerminalTheme.create None
            let mutable stopped = false
            let mutable dismissReference: (unit -> unit) = ignore
            let mutable updateReference: (unit -> unit) = ignore
            let mutable referenceSearchGeneration = 0L
            let invalidate () = app |> Option.iter _.Invalidate()

            let updateInteraction change =
                act (ClientAction.UpdateInteraction(change state.interaction))

            let reconcile () = updateInteraction id

            let focusOrigin (state: ClientState) =
                { key =
                    if state.interaction.terminal.FocusedKey = "" then
                        None
                    else
                        Some state.interaction.terminal.FocusedKey
                  region =
                    if state.interaction.terminal.FocusedRegion = "" then
                        "composer"
                    else
                        state.interaction.terminal.FocusedRegion }

            let restoreFocus (origin: ClientFocus) =
                app
                |> Option.iter (fun value ->
                    value.FocusBy(fun targets ->
                        targets
                        |> List.tryFind (fun target -> target.Region = origin.region && Some target.Key = origin.key)
                        |> Option.orElseWith (fun () ->
                            let region =
                                if targets |> List.exists (fun target -> target.Region = origin.region) then
                                    origin.region
                                else
                                    "composer"

                            targets |> List.tryFind (regionStart region))))

            let focus name =
                restoreFocus { key = None; region = name }

            let apply event =
                let before = state
                let next, effects = ClientState.update event before
                let next = ClientNavigation.afterUpdate before event next
                let struct (columns, lines) = device.Size
                state <- ClientPresentation.reconcileChanged before (max 1 columns) (max 1 lines) next

                if before.interaction.preferences <> state.interaction.preferences then
                    app |> Option.iter _.RefreshTheme()

                effects

            let editorFor key =
                state.interaction.editors.TryFind key
                |> Option.defaultWith (fun () -> TextEditor())

            let setEditor key (value: TextEditor) =
                updateInteraction (fun current ->
                    let previous = current.editors.TryFind key
                    let edited = previous |> Option.forall (fun editor -> editor.Text <> value.Text)

                    let completion =
                        current.completions.TryFind key
                        |> Option.defaultWith (fun () -> CommandCompletion())

                    { current with
                        editors = current.editors.Add(key, value)
                        historyPositions =
                            if edited then
                                current.historyPositions.Remove key
                            else
                                current.historyPositions
                        completions =
                            if edited then
                                current.completions.Add(key, completion.TextChanged(value.Text))
                            else
                                current.completions })

                updateReference ()

            let composerKey target shell =
                target + (if shell then ":shell" else ":message")

            let currentEditorKey () =
                composerKey state.selected (ClientState.conversation state).shellMode

            let currentEditor () = editorFor (currentEditorKey ())
            let setCurrentEditor value = setEditor (currentEditorKey ()) value

            let replace key text =
                setEditor key ((editorFor key).Replace text)

            let inputHistory shell =
                let retained =
                    (ClientState.conversation state).items
                    |> Map.toSeq
                    |> Seq.map snd
                    |> Seq.choose (fun item -> item.recordPosition |> Option.map (fun position -> position, item))
                    |> Seq.sortByDescending fst
                    |> Seq.map snd
                    |> Seq.choose (fun item ->
                        if shell then
                            item.metadata
                            |> Option.map (ClientJson.text "command")
                            |> Option.filter (String.IsNullOrWhiteSpace >> not)
                        elif item.kind = "user" then
                            item.fullText.TryFind "text"
                            |> Option.orElseWith (fun () ->
                                if
                                    item.availability = Some "chunked"
                                    || item.availability = Some "unavailable"
                                    || (item.parts |> List.exists (fun part -> ClientJson.text "kind" part <> "text"))
                                then
                                    None
                                else
                                    Some item.text)
                        else
                            None)
                    |> Seq.toList

                let local =
                    match state.interaction.shellHistory.TryFind state.selected with
                    | Some commands when shell -> commands
                    | _ -> []

                local @ retained
                |> List.filter (String.IsNullOrEmpty >> not)
                |> List.distinct
                |> List.toArray

            let browseInput direction =
                lock gate (fun () ->
                    let shell = (ClientState.conversation state).shellMode
                    let key = composerKey state.selected shell
                    let editor = currentEditor ()

                    let navigation =
                        match state.interaction.historyPositions.TryFind key with
                        | Some(entries, index) when
                            not editor.HasSelection
                            && (if direction > 0 then
                                    editor.Cursor = 0
                                else
                                    editor.Cursor = editor.Length)
                            && index >= 0
                            && index < entries.Length
                            && editor.Text = entries[index]
                            ->
                            Some(entries, index)
                        | _ when direction > 0 && editor.Length = 0 && not editor.HasSelection ->
                            Some(inputHistory shell, -1)
                        | _ -> None

                    match navigation with
                    | Some(entries, index) when entries.Length > 0 ->
                        let next = min (entries.Length - 1) (index + direction)
                        replace key (if next < 0 then "" else entries[next])

                        if next >= 0 then
                            updateInteraction (fun current ->
                                { current with
                                    historyPositions = current.historyPositions.Add(key, (entries, next)) })

                        true
                    | _ -> false)

            let readerFor target =
                state.interaction.readers.TryFind target
                |> Option.defaultWith (fun () -> TranscriptState())

            let setReader target value =
                updateInteraction (fun current ->
                    { current with
                        readers = current.readers.Add(target, value) })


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
                focus "composer"

            let executionActive () =
                let conversation = ClientState.conversation state

                if conversation.shellMode then
                    conversation.shellRunning.IsSome || conversation.shellPending
                else
                    ClientState.hasPendingCancel state.selected state
                    || ClientState.selectedSession state
                       |> Option.exists (fun s -> s.running_calls > 0)

            let dismissPanel () =
                match state.panel with
                | Some panel ->
                    if panel.name = "reference" then
                        dismissReference ()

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
                    act (
                        ClientState.query
                            "workspace"
                            "preview"
                            [ "path", ClientJson.value path; "line", ClientJson.integer line ]
                            state
                    )
                | None -> act (ClientAction.Notice "This link is not a web address or a workspace file location.")

            let revealResult id =
                state.panel
                |> Option.iter (fun panel ->
                    updateInteraction (fun current ->
                        { current with
                            searchReturn =
                                Some(
                                    state.selected,
                                    panel,
                                    (readerFor state.selected).Bookmark(),
                                    (ClientState.conversation state).expanded
                                ) }))

                act ClientAction.ClosePanel
                focus "conversation"
                act (ClientAction.LoadHistory(None, Some id))

            let returnToSearch () =
                match state.interaction.searchReturn with
                | Some(target, panel, bookmark, _) when target = state.selected ->
                    act (ClientAction.RestorePanel panel)
                    setReader target ((readerFor target).RestoreBookmark bookmark)
                    updateInteraction (fun current -> { current with searchReturn = None })
                | _ -> ()

            let panels () =
                let key = state.selected

                match panelInstance with
                | Some(owner, panels) when owner = key -> panels
                | _ ->
                    let created =
                        TerminalPanels
                            { target = key
                              current = (fun () -> state)
                              dispatch =
                                (fun action ->
                                    match action with
                                    | ClientAction.UpdatePanel _
                                    | ClientAction.UpdateInteraction _ -> act action
                                    | ClientAction.ClosePanel when
                                        state.panel |> Option.exists (fun panel -> panel.name = "reference")
                                        ->
                                        dismissReference ()
                                        act action
                                    | _ -> act action)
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

            dismissReference <- fun () -> updateInteraction (fun current -> { current with referenceOrigin = None })

            updateReference <-
                fun () ->
                    match state.interaction.referenceOrigin, state.panel with
                    | Some(target, start), Some panel when panel.name = "reference" && target = state.selected ->
                        let editor = currentEditor ()

                        if
                            editor.Cursor <= start
                            || start >= editor.Length
                            || editor.Text[start] <> '@'
                            || editor.Text.Substring(start, editor.Cursor - start)
                               |> Seq.exists Char.IsWhiteSpace
                        then
                            dismissReference ()
                            act ClientAction.ClosePanel
                        else
                            let query = editor.Text.Substring(start + 1, editor.Cursor - start - 1)

                            if (panels ()).ReferenceQuery <> query then
                                (panels ()).ReferenceQuery <- query
                                referenceSearchGeneration <- referenceSearchGeneration + 1L
                                let generation = referenceSearchGeneration

                                task {
                                    try
                                        do! Task.Delay(120, lifetime.Token)

                                        lock gate (fun () ->
                                            if
                                                generation = referenceSearchGeneration
                                                && state.selected = target
                                                && state.panel |> Option.exists (fun panel -> panel.name = "reference")
                                            then
                                                (panels ()).SearchReference())
                                    with :? OperationCanceledException ->
                                        ()
                                }
                                |> ignore
                    | _ -> ()

            let mutable sender: OrderedConnectionSender<Connection> option = None
            let mutable copySequence = 0L
            let mutable pendingCopy: (string * string * ClientEvent option) option = None

            use clipboard =
                new SingleFlightClipboard(
                    copyText,
                    (fun id owner result ->
                        lock gate (fun () ->
                            match pendingCopy with
                            | Some(operation, target, confirmed) when
                                not stopped
                                && not lifetime.IsCancellationRequested
                                && operation = id
                                && target = owner
                                ->
                                pendingCopy <- None

                                if owner = state.selected then
                                    match result with
                                    | Ok() -> confirmed |> Option.iter post
                                    | Error _ -> ()

                                    act (
                                        match result with
                                        | Ok() -> ClientAction.Progress "Copied."
                                        | Error text -> ClientAction.Notice text
                                    )
                            | _ -> ()))
                )

            use preferenceSaver =
                new SingleFlightPreferenceSaver<ClientPreferences>(
                    (fun value ->
                        match preferencesPath with
                        | Some path -> ClientPreferences.save path value
                        | None -> Ok()),
                    (fun operation result -> post (ClientEvent.PreferencesSaved(operation, result)))
                )

            let copyWithConfirmation confirmed text =
                copySequence <- copySequence + 1L
                let id = string copySequence
                let owner = state.selected

                if clipboard.TryCopy(id, owner, text) then
                    pendingCopy <- Some(id, owner, confirmed)

                    act (
                        ClientAction.Progress(
                            if state.interaction.preferences.simpleSymbols then
                                "Copying..."
                            else
                                "Copying…"
                        )
                    )
                else
                    act (ClientAction.Notice "Clipboard busy; try again after the current copy finishes.")

            let copy text = copyWithConfirmation None text

            let copySelection text =
                if state.interaction.preferences.mouseAutoCopy then
                    copy text

            let disconnected (source: Connection) detail =
                lock gate (fun () ->
                    if not stopped && obj.ReferenceEquals(source, connection) && state.connected then
                        sender |> Option.iter _.Close()
                        post (ClientEvent.Disconnected detail)
                        // Wake the reader and retire this transport. Its work is admission-unknown.
                        source.Close() |> ignore)

            let createSender source =
                let writer =
                    new OrderedConnectionSender<Connection>(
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
                | ClientEffect.Send request ->
                    match sender with
                    | Some writer when writer.TrySend request -> ()
                    | _ ->
                        post (
                            ClientEvent.Received(
                                Notification.Problem
                                    { id = Some(Request.id request)
                                      text = "Client send queue is full or closed; request was not sent." }
                            )
                        )
                | ClientEffect.SavePreferences(operation, value) ->
                    if not (preferenceSaver.TrySave(operation, value)) then
                        post (ClientEvent.PreferencesSaved(operation, Error "Preference saving is closed."))
                | ClientEffect.Copy text -> copy text
                | ClientEffect.CopySelection(key, snapshot) ->
                    copyWithConfirmation (Some(ClientEvent.SelectionCopied(key, snapshot))) snapshot.SelectedText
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
                    lock gate (fun () ->
                        let previous =
                            match state.interaction.shellHistory.TryFind target with
                            | Some values -> values
                            | _ -> []

                        updateInteraction (fun current ->
                            { current with
                                shellHistory =
                                    current.shellHistory.Add(
                                        target,
                                        command :: (previous |> List.filter ((<>) command))
                                    ) }))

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
                | ClientEffect.Quit -> requestExit ()

            // Network reads apply one event before reading another, providing backpressure.
            // UI input uses this same short commit and never waits for a connection write.
            submit <-
                fun event ->
                    lock gate (fun () ->
                        if not stopped && not lifetime.IsCancellationRequested then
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
                                | ClientEvent.Act(ClientAction.SubmitDraft _) when quitting ->
                                    ClientEvent.Act(
                                        ClientAction.Notice "Exit is in progress; the draft has been kept."
                                    )
                                | _ -> event

                            let gitTarget () =
                                let view = ClientState.conversation state
                                state.selected, view.session, view.workdir

                            let previousTarget = gitTarget ()
                            let effects = apply event

                            for effect in effects do
                                execute effect

                            if previousTarget <> gitTarget () then
                                for effect in apply (ClientEvent.Act ClientAction.RefreshGitBranch) do
                                    execute effect

                            if pendingChanged.CurrentCount = 0 then
                                pendingChanged.Release() |> ignore

                            invalidate ())

            sender <- Some(createSender connection)

            match preferencesPath with
            | Some path ->
                match ClientPreferences.load path with
                | Ok loaded -> updateInteraction (fun current -> { current with preferences = loaded })
                | Error problem ->
                    updateInteraction (fun current ->
                        { current with
                            preferencesNotice = Some problem })
            | None -> ()

            let loadConfiguration () = act (ClientState.queryConfiguration ())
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

            let view () =
                lock gate (fun () ->
                    let snapshot = state

                    match panelInstance with
                    | Some(owner, _) when owner <> snapshot.selected -> panelInstance <- None
                    | Some(_, panels) when
                        not (snapshot.panel |> Option.exists (fun panel -> panel.name = "diagnostics"))
                        ->
                        panels.ClearToolDetailsCache()
                    | _ -> ()

                    let conversation = ClientState.conversation snapshot
                    let editor = currentEditor ()
                    let columns, lines = (let struct (w, h) = device.Size in max 1 w, max 1 h)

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
                        updateInteraction (fun current ->
                            { current with
                                completions = current.completions.Add(editorKey, change (completion ())) })


                    let completionVisible () =
                        (state.panel
                         |> Option.forall (fun panel ->
                             TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name))
                        && not (ClientState.conversation state).shellMode
                        && (completion ()).Visible
                        && (focusOrigin state).region = "composer"

                    let openCommands () =
                        setEditor ((editor.SetCursor 0).Insert "/")
                        focus "composer"

                    let canOpenSessionsFromComposer () =
                        let current = currentEditor ()
                        let view = ClientState.conversation state

                        current.Length = 0
                        && not current.HasSelection
                        && view.references.IsEmpty
                        && not view.shellMode
                        && not (completionVisible ())
                        && state.panel.IsNone


                    let welcoming =
                        conversation.session.IsNone
                        && conversation.items.IsEmpty
                        && not conversation.shellMode

                    let readerKey = if welcoming then "welcome" else snapshot.selected
                    let reader = readerFor readerKey
                    let activeRegion = (focusOrigin snapshot).region
                    let setReader = setReader readerKey
                    let jump = not welcoming && (reader.HasNewContent || not reader.Follow)

                    // Measure text separately from the stable composer/footer spacing.
                    let draftRows =
                        (EditorLayout.rows editor.Text (max 1 (columns - 2)) true).Length |> min 6

                    let contextualHints =
                        snapshot.notice.IsSome
                        || not snapshot.connected
                        || completionVisible ()
                        || snapshot.panel.IsSome
                        || snapshot.workView = ClientWorkView.Settings
                        || conversation.shellMode
                        || executionActive ()

                    let layout =
                        TerminalLayout.calculate
                            columns
                            lines
                            draftRows
                            contextualHints
                            (not conversation.references.IsEmpty)
                            conversation.shellMode
                            jump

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

                        if welcoming && reader.SelectedText = "" then
                            openCommands ()
                        else
                            let item = conversation.items.TryFind id

                            let text =
                                if reader.SelectedText <> "" then
                                    reader.SelectedText
                                elif item |> Option.exists (fun entry -> entry.kind = "tool") then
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

                            act (ClientAction.OpenPanel "item")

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
                        focus "composer"

                    let escape () =
                        if dismissInteraction () then
                            ()
                        elif
                            reader.Selection.IsSome
                            && (not conversation.readerVisible || activeRegion = "conversation")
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
                            (fun () -> app |> Option.iter (fun current -> current.FocusWhere(regionStart "composer")))
                            (fun bindings ->
                                TerminalKeys.configureNavigation state.interaction.preferences bindings
                                bindings.Remove(KeyPress.Of Key.Space)
                                bindings.Remove(KeyPress.Of Key.Escape)

                                bindAction bindings "conversation.select" (fun () ->
                                    setReader (
                                        ((readerFor readerKey).Layout(bindings.Bounds.Width, bindings.Bounds.Height))
                                            .ToggleKeyboardSelection()
                                    ))

                                bindAction bindings "panel.dismiss" escape

                                if reader.Selection.IsSome then
                                    bindAction bindings "conversation.clear-selection" (fun () ->
                                        setReader ((readerFor readerKey).ClearSelection())))
                        |> Ui.region "conversation"
                        |> Ui.fill

                    let exitEmptyComposer () =
                        let recoveredWork =
                            state.recoveredDrafts
                            |> Map.exists (fun _ draft -> draft.admission <> "accepted")

                        let retainedWork =
                            state.retainedNewerDrafts
                            |> Map.exists (fun _ draft -> draft.editor.Length > 0 || not draft.references.IsEmpty)

                        if recoveredWork || retainedWork then
                            act (
                                ClientAction.Notice
                                    "Recovered drafts remain. Review them before exiting, or use /quit."
                            )

                            act (ClientAction.OpenPanel "notice")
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
                        let model = ClientState.panelModel state

                        state.panel
                        |> Option.filter (fun panel ->
                            panel.name = "reference"
                            && panel.request.IsNone
                            && (model.fileSearchResult
                                |> Option.exists (fun (query, _) -> query = model.referenceQuery)))
                        |> Option.bind _.data
                        |> Option.map (ClientJson.array "hits")
                        |> Option.defaultValue []
                        |> List.distinctBy (ClientJson.text "path")

                    let referenceSelected () =
                        let candidates = referenceCandidates ()

                        let selected =
                            (ClientState.panelModel state).listSelections.TryFind "reference:completion"

                        candidates
                        |> List.tryFind (fun item -> Some(ClientJson.text "path" item) = selected)
                        |> Option.orElse (List.tryHead candidates)

                    let acceptReference () =
                        referenceSearchGeneration <- referenceSearchGeneration + 1L

                        referenceSelected ()
                        |> Option.iter (fun item ->
                            act (
                                ClientState.query
                                    "workspace"
                                    "capture"
                                    [ "path", ClientJson.value (ClientJson.text "path" item) ]
                                    state
                            ))

                    let submitMessage () =
                        let current = ClientState.conversation state
                        let active = currentEditor ()
                        let body = active.Text

                        let blockingPanel =
                            state.panel
                            |> Option.filter (fun panel ->
                                not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name))

                        match blockingPanel with
                        | Some panel when panel.name = "reference" -> (panels ()).SearchReference()
                        | Some _ -> ()
                        | None when not current.shellMode && body.StartsWith("/rename ", StringComparison.Ordinal) ->
                            ClientCommands.parse body |> Option.iter act

                            changeCompletion (fun value -> value.Dismiss())
                        | None when completionVisible () -> acceptCompletion (completion ()).Selected
                        | None when not current.shellMode && (completion ()).Exact.IsSome ->
                            acceptCompletion (completion ()).Exact
                        | None when body.EndsWith('\\') -> setCurrentEditor ((active.DeleteBackward()).Insert "\n")
                        | None when
                            not (String.IsNullOrWhiteSpace body)
                            || not current.references.IsEmpty
                            || ClientState.hasPendingCapture state.selected state
                            ->
                            if current.shellMode then
                                if current.shellRunning.IsNone then
                                    let target, key, id =
                                        state.selected, currentEditorKey (), Guid.NewGuid().ToString("N")

                                    act (ClientAction.RunShell(id, body))

                                    if state.conversations[target].shellRunning = Some id then
                                        replace key ""
                            else
                                match ClientCommands.parse body with
                                | Some action ->
                                    act action

                                    match action with
                                    | ClientAction.RenameSession _ -> ()
                                    | _ -> replace (currentEditorKey ()) ""
                                | None when body.StartsWith('/') ->
                                    act (
                                        ClientAction.Notice
                                            "Unknown command. Edit the command or remove / to send a message."
                                    )
                                | None when (CommandAvailability.messageReason state).IsNone ->
                                    act (
                                        ClientAction.SubmitDraft(
                                            Guid.NewGuid().ToString("N"),
                                            state.selected,
                                            currentEditorKey (),
                                            body,
                                            active.Version,
                                            current.references
                                        )
                                    )
                                | _ ->
                                    CommandAvailability.messageReason state
                                    |> Option.iter (ClientAction.Notice >> act)
                        | None -> ()

                    let submit () =
                        if state.panel |> Option.exists (fun panel -> panel.name = "reference") then
                            if ClientState.hasPendingCapture state.selected state then
                                act (ClientAction.Progress "Attaching reference…")
                            elif (referenceCandidates ()).IsEmpty then
                                referenceSearchGeneration <- referenceSearchGeneration + 1L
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
                                        if state.panel |> Option.exists (fun panel -> panel.name = "reference") then
                                            let candidates = referenceCandidates ()

                                            if not candidates.IsEmpty then
                                                let selected =
                                                    referenceSelected () |> Option.map (ClientJson.text "path")

                                                let index =
                                                    candidates
                                                    |> List.tryFindIndex (fun item ->
                                                        Some(ClientJson.text "path" item) = selected)
                                                    |> Option.defaultValue 0

                                                let next = (index - direction + candidates.Length) % candidates.Length

                                                act (
                                                    ClientAction.UpdatePanel(
                                                        state.selected,
                                                        TerminalPanelAction.SelectList(
                                                            "reference:completion",
                                                            ClientJson.text "path" candidates[next]
                                                        )
                                                    )
                                                )
                                        elif completionVisible () then
                                            changeCompletion (fun value -> value.Move(-direction))
                                        elif not (browseInput direction) then
                                            original |> Option.iter (fun action -> action ())
                                )

                        let left = bindings.TryFind(KeyPress.Of Key.Left)

                        bindings.Bind(
                            KeyPress.Of Key.Left,
                            fun () ->
                                if canOpenSessionsFromComposer () then
                                    act (ClientAction.OpenPanel "sessions")
                                else
                                    left |> Option.iter (fun action -> action ())
                        )

                        let tab = bindings.TryFind(KeyPress.Of Key.Tab)

                        bindings.Bind(
                            KeyPress.Of Key.Tab,
                            fun () ->
                                if state.panel |> Option.exists (fun panel -> panel.name = "reference") then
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
                                | Some panel when panel.name = "reference" ->
                                    setCurrentEditor ((currentEditor ()).Insert part)
                                | Some panel when
                                    not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name)
                                    ->
                                    ()
                                | _ ->
                                    let active = currentEditor ()
                                    let current = ClientState.conversation state
                                    let position = active.Cursor
                                    let before = active.Text.Substring(0, position)

                                    let canComplete =
                                        not active.HasSelection
                                        && not current.shellMode
                                        && (position = 0 || Char.IsWhiteSpace before[before.Length - 1])
                                        && (before.Split("```").Length % 2 = 1)
                                        && (before.Split('`').Length % 2 = 1)

                                    if part = "!" && position = 0 && not current.shellMode then
                                        act (ClientAction.SetShellMode true)
                                    elif part = "@" && canComplete then
                                        setCurrentEditor (active.Insert part)

                                        updateInteraction (fun current ->
                                            { current with
                                                referenceOrigin = Some(state.selected, position) })

                                        (panels ()).ReferenceQuery <- ""
                                        act (ClientAction.OpenPanel "reference")
                                        focus "composer"
                                    else
                                        setCurrentEditor (active.Insert part)

                                true)

                        bindings.TextBatchBoundary <-
                            Some(fun part ->
                                part = "!"
                                || part = "@"
                                || (state.panel |> Option.exists (fun panel -> panel.name = "reference")
                                    && (part |> Seq.exists Char.IsWhiteSpace)))

                        bindings.TextBatch <-
                            Some(fun text ->
                                match state.panel with
                                | Some panel when panel.name = "reference" ->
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
                                    if state.panel |> Option.exists (fun panel -> panel.name = "reference") then
                                        dismissReference ()
                                        act ClientAction.ClosePanel

                                    setEditor (editor.Insert(pasted.Replace("\r\n", "\n").Replace("\r", "\n")))

                                    changeCompletion (fun value -> value.Dismiss())

                                true)

                        bindAction bindings "composer.send" submit

                    let editorWidget =
                        Ui.editor
                            { Editor = editor
                              OnChange = setEditor
                              Prompt = if conversation.shellMode then "! " else "> "
                              PromptStyle =
                                TerminalTheme.foreground (
                                    if activeRegion = "composer" && snapshot.panel.IsNone then
                                        palette.Accent
                                    else
                                        palette.Foreground
                                )
                                |> Style.withAttributes (
                                    if activeRegion = "composer" && snapshot.panel.IsNone then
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
                        |> Ui.key "composer"
                        |> Ui.bind configureComposer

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
                                    + recovered.admission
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

                    let openNotice () = act (ClientAction.OpenPanel "notice")

                    let openStatus () = act (ClientAction.OpenPanel "status")

                    let contextualActions =
                        [ match reader.FocusedEntryId with
                          | Some id when not welcoming || reader.SelectedText <> "" ->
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
                                  (fun () -> act (ClientAction.OpenPanel "reader-actions"))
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
                              "Attach file", "find workspace context", (fun () -> act (ClientAction.OpenPanel "files"))
                          yield "Insert literal !", "", (fun () -> append snapshot.selected "!") ]
                        @ retries
                        @ recoveries
                        @ retainedDrafts
                        @ (if
                               state.interaction.searchReturn
                               |> Option.exists (fun (target, _, _, _) -> target = snapshot.selected)
                           then
                               [ (state.interaction.searchReturn
                                  |> Option.map (fun (_, panel, _, _) -> "Back to " + panel.name)
                                  |> Option.defaultValue "Back"),
                                 "",
                                 returnToSearch ]
                           else
                               [])

                    let suggestion (name: string, description, run) =
                        { command = name.ToLowerInvariant()
                          name = name
                          description = description
                          disabledReason =
                            if
                                not snapshot.connected
                                && name.StartsWith("Retry admission", StringComparison.Ordinal)
                            then
                                Some "Reconnect before retrying admission"
                            else
                                None
                          run = run }

                    commandChoices <-
                        (contextualActions |> List.map suggestion)
                        @ (ClientCommands.registry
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
                        @ (extraActions |> List.map suggestion)


                    let panelWidget (panel: ClientPanel) =
                        if panel.name = "reference" then
                            let candidates = referenceCandidates ()
                            let selected = referenceSelected () |> Option.map (ClientJson.text "path")

                            Ui.vertical
                                [ Ui.text (
                                      if panel.request.IsSome then
                                          "Searching references…"
                                      else
                                          "References · Enter / Tab to attach · Esc to close"
                                  )
                                  if candidates.IsEmpty && panel.request.IsNone then
                                      Ui.text "No matching references"
                                  Ui.listBox
                                      { Items = candidates |> List.map (ClientJson.text "path")
                                        Selected =
                                          candidates
                                          |> List.tryFindIndex (fun item ->
                                              Some(ClientJson.text "path" item) = selected)
                                          |> Option.defaultValue 0
                                        OnFocus =
                                          fun index ->
                                              if index >= 0 && index < candidates.Length then
                                                  act (
                                                      ClientAction.UpdatePanel(
                                                          state.selected,
                                                          TerminalPanelAction.SelectList(
                                                              "reference:completion",
                                                              ClientJson.text "path" candidates[index]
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
                                    { snapshot with panel = Some panel },
                                    width =
                                        (if TerminalLayout.isBrowser panel.name then
                                             columns - 2
                                         elif panel.name = "settings" || TerminalLayout.isWorkArea panel.name then
                                             columns
                                         elif panel.name = "reader" then
                                             match layout.reader with
                                             | ReaderLayout.Beside width -> columns - width - 1
                                             | _ -> columns
                                         else
                                             layout.pickerWidth - 5),
                                    height =
                                        (if TerminalLayout.isBrowser panel.name then
                                             max 1 (lines - 4)
                                         elif panel.name = "settings" || TerminalLayout.isWorkArea panel.name then
                                             layout.workRows
                                         elif panel.name = "reader" then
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
                                    bindAction bindings "panel.dismiss" escape)
                            else
                                content.Fill()

                        Ui.vertical [ content ]
                        |> Ui.region regionName
                        |> Ui.fill
                        |> Ui.bind (fun bindings ->
                            TerminalKeys.configureNavigation state.interaction.preferences bindings
                            bindAction bindings "panel.dismiss" escape)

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
                                let readerPanel = { saved with name = "reader" }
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
                                    | Some "conversation" -> conversationView
                                    | _ -> readerView
                            | _ -> conversationView

                    let mainActivityVisible =
                        snapshot.workView = ClientWorkView.Conversation
                        && snapshot.panel.IsNone
                        && reader.Follow
                        && (not conversation.readerVisible
                            || layout.reader <> ReaderLayout.Single
                            || snapshot.interaction.lastReadingRegion.TryFind snapshot.selected = Some "conversation")

                    let attentionLabel = "!" + string snapshot.attention.Count

                    let contextSpans =
                        if snapshot.attention.IsEmpty then
                            ClientChrome.statusSpansWithActivity
                                palette
                                (max 1 (columns - 2))
                                mainActivityVisible
                                snapshot
                        else
                            ClientChrome.statusSpansWithActivity
                                palette
                                (max 1 (columns - 2 - attentionLabel.Length - 2))
                                mainActivityVisible
                                { snapshot with attention = Set.empty }

                    let binding action =
                        ClientPreferences.bindingsFor snapshot.interaction.preferences action
                        |> List.tryHead

                    let hint action label =
                        binding action |> Option.map (fun key -> key + " " + label)

                    let supportingText, supportingAction =
                        let sessionsHint () =
                            if canOpenSessionsFromComposer () then
                                Some(
                                    if snapshot.interaction.preferences.simpleSymbols then
                                        "Left Sessions"
                                    else
                                        "← Sessions"
                                )
                            else
                                None

                        let discoveryHints () =
                            [ sessionsHint ()
                              if
                                  editor.Length = 0
                                  && (inputHistory false).Length > 0
                                  && not (ClientPreferences.usesChord snapshot.interaction.preferences "Up")
                              then
                                  Some(
                                      if snapshot.interaction.preferences.simpleSymbols then
                                          "Up History"
                                      else
                                          "↑ History"
                                  )
                              Some "/ commands" ]

                        match snapshot.notice with
                        | Some notice -> safe notice, Some("Details", openNotice)
                        | None ->
                            let parts =
                                if completionVisible () then
                                    [ if
                                          (completion ()).Selected
                                          |> Option.exists (fun choice -> choice.disabledReason.IsNone)
                                      then
                                          Some "Tab complete"
                                          hint "composer.send" "run"
                                      else
                                          hint "panel.dismiss" "back" ]
                                elif snapshot.panel.IsSome then
                                    [ hint "panel.accept" "choose"; hint "panel.dismiss" "back" ]
                                elif activeRegion = "composer" then
                                    [ if conversation.shellMode then
                                          if executionActive () then
                                              hint "composer.interrupt" "Interrupt shell"
                                          else
                                              hint "composer.send" "Run"
                                              hint "panel.dismiss" "Message"
                                      elif not snapshot.connected then
                                          Some "Draft kept locally"
                                      elif executionActive () then
                                          hint "composer.interrupt" "Interrupt"

                                          if
                                              (editor.Length > 0 || not conversation.references.IsEmpty)
                                              && (CommandAvailability.messageReason snapshot).IsNone
                                          then
                                              hint
                                                  "composer.send"
                                                  (if columns < 60 then
                                                       "Send later"
                                                   else
                                                       "Send to next request")
                                          else
                                              sessionsHint ()
                                      else
                                          yield! discoveryHints () ]
                                else
                                    [ hint "panel.dismiss" "Back" ]

                            let reconnectAction =
                                if
                                    not snapshot.connected
                                    && activeRegion = "composer"
                                    && not conversation.shellMode
                                    && snapshot.panel.IsNone
                                then
                                    Some(
                                        "Reconnect",
                                        fun () ->
                                            if reconnect.CurrentCount = 0 then
                                                reconnect.Release() |> ignore
                                    )
                                else
                                    None

                            let hintColumns =
                                columns - 2 - (if reconnectAction.IsSome then "Reconnect".Length + 3 else 0)

                            let fitted =
                                parts
                                |> List.choose id
                                |> List.fold
                                    (fun current part ->
                                        let next = if current = "" then part else current + " · " + part

                                        if TextWidth.measure next <= max 1 hintColumns then
                                            next
                                        else
                                            current)
                                    ""

                            fitted, reconnectAction

                    let composerContent =
                        if layout.composerGapRows > 0 && palette.Surface = Color.Default then
                            let rule () =
                                let symbol =
                                    if snapshot.interaction.preferences.simpleSymbols then
                                        "-"
                                    else
                                        "─"

                                Ui.spans
                                    Clip
                                    [ [ Ui.span
                                            (String.replicate columns symbol)
                                            (TerminalTheme.foreground palette.Outline
                                             |> Style.withAttributes TextAttributes.Dim) ] ]
                                |> Ui.fixedHeight 1

                            Ui.vertical [ rule (); editorWidget |> Ui.fixedHeight layout.composerRows; rule () ]
                        else
                            Ui.pad 0 0 layout.composerGapRows layout.composerGapRows editorWidget

                    let rows =
                        [ Ui.vertical [ content ] |> Ui.fillHeight
                          if jump then
                              Ui.horizontal
                                  [ Ui.empty |> Ui.fillWidth
                                    Ui.styledButton
                                        (TerminalTheme.foreground palette.Accent
                                         |> Style.withAttributes TextAttributes.Bold)
                                        "Jump to latest"
                                        (fun () ->
                                            setReader (reader.JumpToLatest())
                                            act ClientAction.ShowConversation
                                            focus "conversation")
                                    |> Ui.key "conversation.latest"
                                    |> Ui.bind (TerminalKeys.configureControl snapshot.interaction.preferences)
                                    Ui.empty |> Ui.fillWidth ]
                              |> Ui.region "conversation"
                              |> Ui.fixedHeight 1
                          if not conversation.references.IsEmpty then
                              button
                                  "composer.references"
                                  (sprintf "References (%d)" conversation.references.Length)
                                  (fun () -> act (ClientAction.OpenPanel "references"))
                              |> Ui.region "composer"
                              |> Ui.fixedHeight 1
                          if conversation.shellMode then
                              let compactShell = columns < 60

                              let sharingLabel =
                                  if compactShell then
                                      if conversation.shareShell then "Shared" else "Local"
                                  elif conversation.shareShell then
                                      "Share with agent"
                                  else
                                      "Local only"

                              let messageLabel =
                                  if compactShell then
                                      "Message"
                                  else
                                      "Message"
                                      + (ClientPreferences.bindingsFor snapshot.interaction.preferences "panel.dismiss"
                                         |> List.tryHead
                                         |> Option.map (sprintf " (%s)")
                                         |> Option.defaultValue "")

                              let shellContextWidth =
                                  max 1 (columns - sharingLabel.Length - messageLabel.Length - 4)

                              Ui.horizontal
                                  [ Ui.text (
                                        ClientChrome.abbreviateWithSymbols
                                            snapshot.interaction.preferences.simpleSymbols
                                            shellContextWidth
                                            ((if compactShell then "Shell " else "Shell · local · ")
                                             + safe conversation.workdir)
                                    )
                                    |> Ui.fillWidth
                                    button "composer.sharing" sharingLabel (fun () ->
                                        act (ClientAction.SetShellSharing(not conversation.shareShell)))
                                    button "composer.message-mode" messageLabel exitShell ]
                              |> Ui.region "composer"
                              |> Ui.fixedHeight 1
                          composerContent
                          |> TerminalTheme.composer palette
                          |> Ui.region "composer"
                          |> Ui.fixedHeight (layout.composerRows + 2 * layout.composerGapRows)
                          Ui.pad
                              1
                              1
                              0
                              0
                              (Ui.horizontal
                                  [ Ui.spans Clip [ contextSpans ] |> Ui.fillWidth
                                    if not snapshot.attention.IsEmpty then
                                        Ui.styledButton
                                            (TerminalTheme.foreground palette.Attention)
                                            attentionLabel
                                            (fun () -> act ClientAction.OpenAttention)
                                        |> Ui.key "status.attention"
                                        |> Ui.bind (TerminalKeys.configureControl snapshot.interaction.preferences) ])
                          |> Ui.key "status"
                          |> Ui.fixedHeight 1
                          if layout.supportingRows > 0 then
                              (match supportingAction with
                               | Some(label, action) ->
                                   Ui.horizontal
                                       [ button ("footer." + label.ToLowerInvariant()) label action
                                         Ui.text " " |> Ui.fixedWidth 1
                                         Ui.spans
                                             Ellipsis
                                             [ [ Ui.span supportingText (TerminalTheme.foreground palette.Muted) ] ]
                                         |> Ui.fillWidth ]
                               | None ->
                                   Ui.spans
                                       Ellipsis
                                       [ [ Ui.span supportingText (TerminalTheme.foreground palette.Muted) ] ])
                              |> Ui.pad 1 1 0 0
                              |> Ui.key "footer.supporting"
                              |> Ui.fixedHeight 1
                          if layout.bottomPaddingRows > 0 then
                              Ui.text "" |> Ui.key "footer.padding" |> Ui.fixedHeight layout.bottomPaddingRows ]

                    let screen = Ui.vertical rows |> Ui.fill
                    let tooSmall = columns < (if conversation.shellMode then 28 else 20) || lines < 6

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
                                        let send =
                                            ClientPreferences.bindingsFor state.interaction.preferences "composer.send"
                                            |> String.concat "/"

                                        let dismiss =
                                            ClientPreferences.bindingsFor state.interaction.preferences "panel.dismiss"
                                            |> String.concat "/"

                                        if snapshot.interaction.preferences.simpleSymbols then
                                            sprintf "Up/Down select; Tab complete; %s run; %s dismiss" send dismiss
                                        else
                                            sprintf "↑↓ select · Tab complete · %s run · %s dismiss" send dismiss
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
                                             focus "composer"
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
                        | Some panel when panel.name = "reference" ->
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
                                [ "panel.dismiss"; "composer.interrupt" ]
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
                                            |> Ui.region "panel" ])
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
                    |> Ui.paint
                        { Style.Default with
                            Background = palette.Background }
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureNavigation state.interaction.preferences bindings
                        bindAction bindings "panel.dismiss" escape

                        bindAction bindings "composer.interrupt" (fun () ->
                            if not (dismissInteraction ()) && executionActive () then
                                act ClientAction.Interrupt)

                        let move direction () =
                            let visible =
                                app
                                |> Option.map (fun value -> value.Targets |> List.map _.Region |> Set.ofList)
                                |> Option.defaultValue (set [ "composer" ])

                            let regions =
                                if
                                    snapshot.panel
                                    |> Option.exists (fun panel ->
                                        not (
                                            TerminalLayout.isWorkArea panel.name
                                            || TerminalLayout.isInline panel.name
                                        ))
                                then
                                    [ "panel" ]
                                else
                                    [ "conversation"; "reader"; "settings"; "panel"; "composer" ]
                                    |> List.filter visible.Contains

                            let focused =
                                app
                                |> Option.bind _.FocusedRegion
                                |> Option.defaultValue (focusOrigin state).region

                            if not regions.IsEmpty then
                                let index = regions |> List.tryFindIndex ((=) focused) |> Option.defaultValue 0
                                focus regions[(index + direction + regions.Length) % regions.Length]

                        bindAction bindings "application.next-region" (move 1)
                        bindAction bindings "application.previous-region" (move -1)

                        bindAction bindings "application.actions" (fun () ->
                            let focused = app |> Option.bind _.FocusedRegion |> Option.defaultValue ""

                            if focused = "conversation" && reader.FocusedEntryId.IsSome then
                                context reader.FocusedEntryId.Value
                            elif focused = "reader" then
                                act (ClientAction.OpenPanel "reader-actions")
                            else
                                openCommands ())

                        for command in ClientCommands.registry do
                            match command.slash with
                            | Some slash ->
                                let name = slash.TrimStart('/')
                                let action = command.action
                                bindAction bindings ("application." + name) (fun () -> act action)
                            | None -> ()))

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
                    interaction = (fun () -> state.interaction.terminal),
                    onInteractionChange =
                        (fun value -> updateInteraction (fun current -> { current with terminal = value }))
                )

            // A control that disappears hands focus to its region, then to the composer.
            ui.Fallback <- fun region targets -> ClientNavigation.fallback state region targets

            ui.LayoutPrepared <-
                fun bounds ->
                    let prepared = ClientPresentation.prepareReaderLayouts bounds state

                    if not (obj.ReferenceEquals(prepared, state)) then
                        act (ClientAction.UpdateInteraction prepared.interaction)

            ui.FocusChanged <-
                fun target ->
                    lock gate (fun () ->
                        target
                        |> Option.iter (fun target ->
                            updateInteraction (fun current ->
                                { current with
                                    lastReadingRegion =
                                        if target.Region = "reader" || target.Region = "conversation" then
                                            current.lastReadingRegion.Add(state.selected, target.Region)
                                        else
                                            current.lastReadingRegion })))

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
                do! ui.RunAsync lifetime.Token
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

    /// Uses the same view and event loop with an injected terminal device.
    let runWith (device: ITerminalDevice) attach copyText workdir selector connection cancellation =
        runClient device attach copyText None workdir selector connection cancellation

    let run preferencesPath workdir selector connection cancellation =
        match TerminalDevice.console () with
        | Error problem -> Task.FromException(InvalidOperationException problem)
        | Ok device ->
            runClient
                device
                ignore
                ClientPreferences.copyText
                (Some preferencesPath)
                workdir
                selector
                connection
                cancellation

    let request (connection: Connection) maximumBytes json cancellation =
        task {
            match Protocol.decode maximumBytes json with
            | Error problem -> return Error problem.text
            | Ok request ->
                let id = Request.id request

                let! sent = connection.Send(request, cancellation)

                let mutable answer =
                    match sent with
                    | Ok() -> None
                    | Error problem -> Some(Ok(Protocol.encode (Notification.Problem problem)))

                while answer.IsNone do
                    let! packet = connection.Read cancellation

                    match packet with
                    | None -> answer <- Some(Error "Agent disconnected before acknowledging the request.")
                    | Some(Error detail) -> answer <- Some(Error detail)
                    | Some(Ok notification) ->
                        let matches =
                            match notification with
                            | Notification.Accepted(received, _, _, _)
                            | Notification.Query(_, received, _) -> received = id
                            | Notification.Problem problem -> problem.id = Some id
                            | _ -> false

                        if matches then
                            answer <- Some(Ok(Protocol.encode notification))

                return answer.Value
        }
