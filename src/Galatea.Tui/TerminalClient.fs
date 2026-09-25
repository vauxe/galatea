namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol
open Hex1b
open Hex1b.Documents
open Hex1b.Events
open Hex1b.Input
open Hex1b.Nodes
open Hex1b.Surfaces
open Hex1b.Theming
open Hex1b.Widgets

module TerminalClient =
    type private FocusOrigin =
        { node: Hex1bNode option
          name: string option
          region: string }

    let private safe (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c) || c = '\n' || c = '\t')
        |> Seq.toArray
        |> String

    let private bind = TerminalKeys.bind

    let private region (node: Hex1bNode) =
        let rec find (node: Hex1bNode option) =
            match node with
            | None -> ""
            | Some value ->
                match value.MetricName |> Option.ofObj with
                | Some("conversation" | "reader" | "settings" | "panel" | "composer" as name) -> name
                | _ -> find (value.Parent |> Option.ofObj)

        find (Some node)

    let private regionStart name (node: Hex1bNode) =
        region node = name && (name <> "composer" || node :? EditorNode)

    let private configureEditing = TerminalKeys.configureEditing

    let private runClient
        (builder: unit -> Hex1bTerminalBuilder)
        (copyText: string -> Result<unit, string>)
        preferencesPath
        interactive
        workdir
        selector
        (initialConnection: Connection)
        (cancellation: CancellationToken)
        =
        task {
            let events =
                Channel.CreateUnbounded<ClientEvent>(UnboundedChannelOptions(SingleReader = true))

            use lifetime = CancellationTokenSource.CreateLinkedTokenSource cancellation
            use reconnect = new SemaphoreSlim(0, 1)
            let post event = events.Writer.TryWrite event |> ignore
            let act action = post (ClientEvent.Act action)
            let mutable state = ClientState.create workdir selector
            let gate = obj ()
            let mutable connection = initialConnection
            let mutable preferences = ClientPreferences.defaults
            let mutable preferencesNotice = None

            match preferencesPath with
            | Some path ->
                match ClientPreferences.load path with
                | Ok loaded -> preferences <- loaded
                | Error problem -> preferencesNotice <- Some problem
            | _ -> ()

            let editors = Dictionary<string, EditorState>()
            let composers = Dictionary<EditorState, ComposerRenderer>()
            let completions = Dictionary<EditorState, CommandCompletion>()
            let readers = Dictionary<string, TranscriptState>()
            // Reuse text selection without adding startup guidance to a Session's transcript.
            let welcome = TranscriptState()

            let historyPositions = Dictionary<string, string array * int>()
            let shellHistory = Dictionary<string, string list>()
            let shells = Dictionary<string, UserShell>()
            let shellTasks = ResizeArray<Task>()
            let mutable app: Hex1bApp option = None
            let mutable completeInput: unit -> unit = ignore
            let mutable inputAdapter: Hex1bAppWorkloadAdapter option = None
            let mutable terminalSize = fun () -> 80, 24
            let lastReadingRegion = Dictionary<string, string>()
            let unreadConversations = HashSet<string>()
            let mutable stopped = false
            let mutable handoff: (unit -> Task) option = None
            let mutable preferenceAction = ""
            let mutable pendingFocus = "composer"
            let mutable focusRequest: (Hex1bApp -> unit) option = None
            let mutable panelOrigin: FocusOrigin option = None
            let mutable searchReturn: (string * ClientPanel * TranscriptBookmark) option = None
            let mutable referenceOrigin: (string * int) option = None
            let mutable dismissReference: (unit -> unit) = ignore
            let invalidate () = app |> Option.iter _.Invalidate()

            let focus name =
                pendingFocus <- name

                focusRequest <- Some(fun value -> value.RequestFocus(Func<Hex1bNode, bool>(regionStart name)))

            let origin () =
                let node = app |> Option.bind (fun value -> value.FocusedNode |> Option.ofObj)

                { node = node
                  name = node |> Option.bind (fun value -> value.MetricName |> Option.ofObj)
                  region =
                    node
                    |> Option.map region
                    |> Option.filter ((<>) "")
                    |> Option.defaultValue "composer" }

            let restoreFocus origin =
                pendingFocus <- origin.region

                focusRequest <-
                    Some(fun value ->
                        value.RequestFocus(
                            Func<Hex1bNode, bool>(fun node ->
                                // Resolve against the rebuilt focus ring, not the old widget tree.
                                let target =
                                    value.Focusables
                                    |> Seq.tryFind (fun candidate ->
                                        region candidate = origin.region
                                        && (origin.node
                                            |> Option.exists (fun old -> obj.ReferenceEquals(old, candidate))))
                                    |> Option.orElseWith (fun () ->
                                        origin.name
                                        |> Option.bind (fun name ->
                                            value.Focusables
                                            |> Seq.tryFind (fun candidate ->
                                                region candidate = origin.region && candidate.MetricName = name)))

                                match target with
                                | Some target -> obj.ReferenceEquals(target, node)
                                | None ->
                                    let fallback =
                                        if
                                            value.Focusables
                                            |> Seq.exists (fun candidate -> region candidate = origin.region)
                                        then
                                            origin.region
                                        else
                                            "composer"

                                    regionStart fallback node)
                        ))

            let focusPanel name =
                focus "panel"

                if List.contains name [ "search"; "reference"; "files"; "setup"; "goal"; "budget"; "terminal" ] then
                    focusRequest <-
                        Some(fun value ->
                            value.RequestFocus(
                                Func<Hex1bNode, bool>(fun node -> region node = "panel" && node :? EditorNode)
                            ))

            let apply event =
                let before = state
                let next, effects = ClientState.update event before
                state <- next
                let oldPanel = before.panel |> Option.map _.name
                let newPanel = next.panel |> Option.map _.name
                let oldReader = ClientState.conversation before
                let newReader = ClientState.conversation next

                let revealWorkspace =
                    match event with
                    | ClientEvent.Act ClientAction.OpenWorkspace
                    | ClientEvent.Act(ClientAction.InspectReference _) -> true
                    | _ -> false

                if
                    before.selected <> next.selected
                    || (ClientState.conversation before).shellMode
                       <> (ClientState.conversation next).shellMode
                then
                    panelOrigin <- None

                    match newPanel with
                    | Some name -> focusPanel name
                    | None -> focus "composer"
                elif before.workView <> next.workView then
                    panelOrigin <- None

                    focus (
                        if next.workView = ClientWorkView.Settings then
                            "settings"
                        else
                            "conversation"
                    )
                elif
                    newReader.readerVisible
                    && (revealWorkspace
                        || not oldReader.readerVisible
                        || oldReader.reader <> newReader.reader
                           && newReader.reader |> Option.exists (fun value -> value.request.IsSome))
                then
                    lastReadingRegion[next.selected] <- "reader"
                    panelOrigin <- None
                    focus "reader"
                elif oldReader.readerVisible && not newReader.readerVisible then
                    panelOrigin <- None
                    lastReadingRegion[next.selected] <- "conversation"
                    focus "conversation"
                else if oldPanel <> newPanel then
                    match newPanel with
                    | Some name ->
                        // Keep the original control when an action menu opens another panel.
                        if oldPanel.IsNone then
                            panelOrigin <- Some(origin ())

                        focusPanel name
                    | None ->
                        match panelOrigin with
                        | Some saved -> restoreFocus saved
                        | None -> focus "composer"

                        panelOrigin <- None

                effects

            // Prefix keys change the target of the next key in the same terminal input chunk.
            let actPrefix action =
                let effects = lock gate (fun () -> apply (ClientEvent.Act action))

                if not effects.IsEmpty then
                    invalidOp "Prefix transitions must not emit protocol effects."

            let editorFor key =
                match editors.TryGetValue key with
                | true, value -> value
                | _ ->
                    let value = EditorState(Hex1bDocument "") in
                    editors[key] <- value
                    value.Document.Changed.Add(fun _ -> lock gate (fun () -> historyPositions.Remove key |> ignore))
                    value

            let composerKey target shell =
                target + (if shell then ":shell" else ":message")

            let currentEditor () =
                editorFor (composerKey state.selected (ClientState.conversation state).shellMode)

            let replace (editor: EditorState) text =
                editor.SelectAll()
                editor.InsertText text
                editor.Cursor.ClearSelection()

            let inputHistory shell =
                let retained =
                    (ClientState.conversation state).items
                    |> Map.toSeq
                    |> Seq.map snd
                    |> Seq.filter (fun item -> item.sequence <> Int64.MaxValue)
                    |> Seq.sortByDescending _.sequence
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
                    match shellHistory.TryGetValue state.selected with
                    | true, commands when shell -> commands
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
                        match historyPositions.TryGetValue key with
                        | true, position -> Some position
                        | _ when direction > 0 && editor.Document.Length = 0 -> Some(inputHistory shell, -1)
                        | _ -> None

                    match navigation with
                    | Some(entries, index) when entries.Length > 0 ->
                        let next = min (entries.Length - 1) (index + direction)
                        replace editor (if next < 0 then "" else entries[next])

                        if next >= 0 then
                            historyPositions[key] <- entries, next

                        true
                    | _ -> false)

            let readerFor target =
                match readers.TryGetValue target with
                | true, value -> value
                | _ ->
                    let value = TranscriptState() in
                    readers[target] <- value
                    value

            let append target text =
                let key =
                    state.conversations
                    |> Map.toSeq
                    |> Seq.tryFind (fun (key, value) -> key = target || value.session = Some target)
                    |> Option.map fst
                    |> Option.defaultValue target

                let editor = editorFor (composerKey key false)
                editor.SetCursorPosition(DocumentOffset editor.Document.Length)
                editor.InsertText text
                actPrefix ClientAction.ClosePanel
                focus "composer"

            let savePreferences value =
                match ClientPreferences.validate value with
                | Error problem -> preferencesNotice <- Some problem
                | Ok value ->
                    match preferencesPath with
                    | None ->
                        preferences <- value
                        preferencesNotice <- Some "Applied for this client."
                    | Some path ->
                        match ClientPreferences.save path value with
                        | Ok() ->
                            preferences <- value
                            preferencesNotice <- Some "Saved interface preferences."
                        | Error problem -> preferencesNotice <- Some problem

                invalidate ()

            let terminalCommand target id directory command share record =
                if not interactive || Console.IsInputRedirected || Console.IsOutputRedirected then
                    act (ClientAction.Notice "Run in terminal requires an interactive local terminal.")

                    if record then
                        post (
                            ClientEvent.ShellFinished(
                                target,
                                id,
                                false,
                                { command = command
                                  directory = directory
                                  output = ""
                                  exitCode = None
                                  interrupted = false
                                  truncated = false
                                  captured = false
                                  problem = Some "No interactive terminal is available." }
                            )
                        )
                else
                    handoff <-
                        Some(fun () ->
                            (task {
                                let mutable exitCode = None
                                let mutable problem = None
                                let mutable interrupted = false

                                let cancelHandler =
                                    ConsoleCancelEventHandler(fun _ event ->
                                        event.Cancel <- true
                                        interrupted <- true)

                                Console.CancelKeyPress.AddHandler cancelHandler

                                try
                                    try
                                        if not (Path.IsPathFullyQualified directory && Directory.Exists directory) then
                                            invalidOp "The local directory is unavailable."

                                        let shell =
                                            if OperatingSystem.IsWindows() then
                                                Environment.GetEnvironmentVariable("COMSPEC")
                                                |> Option.ofObj
                                                |> Option.defaultValue "cmd.exe"
                                            else
                                                Environment.GetEnvironmentVariable("SHELL")
                                                |> Option.ofObj
                                                |> Option.filter File.Exists
                                                |> Option.defaultValue "/bin/sh"

                                        let info =
                                            ProcessStartInfo(
                                                shell,
                                                WorkingDirectory = directory,
                                                UseShellExecute = false
                                            )

                                        info.ArgumentList.Add(if OperatingSystem.IsWindows() then "/c" else "-c")
                                        info.ArgumentList.Add command
                                        use child = new Process(StartInfo = info)

                                        if not (child.Start()) then
                                            invalidOp "Cannot start the interactive program."

                                        use _cancel =
                                            lifetime.Token.Register(fun () ->
                                                if not child.HasExited then
                                                    child.Kill true)

                                        do! child.WaitForExitAsync()
                                        exitCode <- Some child.ExitCode
                                    with error ->
                                        problem <- Some error.Message
                                finally
                                    Console.CancelKeyPress.RemoveHandler cancelHandler

                                if record then
                                    post (
                                        ClientEvent.ShellFinished(
                                            target,
                                            id,
                                            share,
                                            { command = command
                                              directory = directory
                                              output = ""
                                              exitCode = exitCode
                                              interrupted = interrupted
                                              truncated = false
                                              captured = false
                                              problem = problem }
                                        )
                                    )
                                else
                                    match problem, exitCode with
                                    | Some detail, _ -> act (ClientAction.Notice detail)
                                    | None, Some code when code <> 0 ->
                                        act (ClientAction.Notice(sprintf "External editor exited with code %d." code))
                                    | _ -> ()

                                act (ClientAction.LoadHistory(None, None))

                                match state.panel with
                                | Some panel when panel.name = "files" || panel.name = "changes" ->
                                    act (ClientAction.OpenPanel panel.name)
                                | _ ->
                                    match (ClientState.conversation state).reader with
                                    | Some reader when
                                        (ClientState.conversation state).readerVisible
                                        && (reader.kind = "files" || reader.kind = "changes")
                                        ->
                                        let data = reader.data |> Option.defaultValue ClientJson.empty

                                        act (
                                            ClientState.query
                                                "workspace"
                                                (if reader.kind = "changes" then "git_diff" else "preview")
                                                [ "path", ClientJson.value reader.path
                                                  "staged",
                                                  ClientJson.boolean (
                                                      ClientJson.text "comparison" data = "HEAD to index"
                                                  ) ]
                                                state
                                        )
                                    | _ -> ()
                            }
                            :> Task))

                    app |> Option.iter _.RequestStop()

            let edit (file: string) =
                if not (Path.IsPathFullyQualified file && File.Exists file) then
                    act (ClientAction.Notice "This file is not available on the client host.")
                else
                    let editor =
                        Environment.GetEnvironmentVariable "VISUAL"
                        |> Option.ofObj
                        |> Option.orElseWith (fun () -> Environment.GetEnvironmentVariable "EDITOR" |> Option.ofObj)

                    match editor with
                    | None -> act (ClientAction.Notice "Set VISUAL or EDITOR to open files in an external editor.")
                    | Some command ->
                        let quoted =
                            if OperatingSystem.IsWindows() then
                                "\"" + file.Replace("\"", "\"\"") + "\""
                            else
                                "'" + file.Replace("'", "'\\''") + "'"

                        terminalCommand
                            state.selected
                            "editor"
                            (ClientState.conversation state).workdir
                            (command + " " + quoted)
                            false
                            false

            let executionActive () =
                let conversation = ClientState.conversation state

                if conversation.shellMode then
                    conversation.shellRunning.IsSome || conversation.shellPending
                else
                    conversation.cancelPending
                    || ClientState.selectedSession state
                       |> Option.exists (fun s -> s.running_calls > 0)

            let dismissPanel () =
                match state.panel with
                | Some panel ->
                    if panel.name = "reference" then
                        dismissReference ()

                    actPrefix ClientAction.ClosePanel
                    invalidate ()
                    true
                | None when state.workView = ClientWorkView.Settings ->
                    actPrefix ClientAction.ShowConversation
                    invalidate ()
                    true
                | None -> false

            let panelEditing editor bindings =
                let dismiss () = dismissPanel () |> ignore

                configureEditing preferences editor dismiss editor.DeleteForward dismiss bindings

            let openLink value =
                let parsed =
                    match Uri.TryCreate(value, UriKind.Absolute) with
                    | true, uri -> Option.ofObj uri
                    | _ -> None

                match parsed with
                | Some uri when uri.Scheme = Uri.UriSchemeHttps || uri.Scheme = Uri.UriSchemeHttp ->
                    try
                        Process.Start(ProcessStartInfo(uri.AbsoluteUri, UseShellExecute = true))
                        |> Option.ofObj
                        |> Option.iter _.Dispose()
                    with error ->
                        act (ClientAction.Notice("Cannot open link: " + error.Message))
                | _ -> act (ClientAction.Notice "Only HTTP and HTTPS links can open from the conversation.")

            let revealResult id =
                state.panel
                |> Option.iter (fun panel ->
                    searchReturn <- Some(state.selected, panel, (readerFor state.selected).Bookmark()))

                actPrefix ClientAction.ClosePanel
                focus "conversation"
                act (ClientAction.LoadHistory(None, Some id))

            let returnToSearch () =
                match searchReturn with
                | Some(target, panel, bookmark) when target = state.selected ->
                    (readerFor target).RestoreBookmark bookmark
                    act (ClientAction.RestorePanel panel)
                    searchReturn <- None
                | _ -> ()

            let panelInstances = Dictionary<string, TerminalPanels>()

            let panels () =
                let key = state.selected

                match panelInstances.TryGetValue key with
                | true, value -> value
                | _ ->
                    let value =
                        TerminalPanels
                            { dispatch =
                                (fun action ->
                                    match action with
                                    | ClientAction.ClosePanel when
                                        state.panel |> Option.exists (fun panel -> panel.name = "reference")
                                        ->
                                        dismissReference ()
                                        act action
                                    | _ -> act action)
                              append = append
                              edit = edit
                              configureEditor = panelEditing
                              preferences = (fun () -> preferences)
                              openLink = openLink
                              revealResult = revealResult }

                    panelInstances[key] <- value
                    value

            dismissReference <-
                fun () ->
                    match referenceOrigin with
                    | Some(target, offset) ->
                        let editor = editorFor (composerKey target false)
                        editor.SetCursorPosition(DocumentOffset(min offset editor.Document.Length))
                        editor.InsertText("@" + (panels ()).ReferenceQuery)
                        referenceOrigin <- None
                    | None -> ()

            let loadConfiguration () = act (ClientState.queryConfiguration ())
            loadConfiguration ()

            let copy text =
                task {
                    let! result = Task.Run(fun () -> copyText text)

                    match result with
                    | Ok() -> act (ClientAction.Notice "Copied.")
                    | Error problem -> act (ClientAction.Notice problem)
                }

            let copySelection text =
                if preferences.mouseAutoCopy then
                    copy text |> ignore

            let receive =
                task {
                    while not lifetime.IsCancellationRequested do
                        try
                            let mutable reading = true

                            while reading && not lifetime.IsCancellationRequested do
                                let! packet = connection.Read lifetime.Token

                                match packet with
                                | Some(Ok notification) -> post (ClientEvent.Received notification)
                                | Some(Error detail) ->
                                    post (ClientEvent.Disconnected detail)
                                    reading <- false
                                | None ->
                                    post (ClientEvent.Disconnected "Backend connection closed.")
                                    reading <- false
                        with
                        | :? OperationCanceledException -> ()
                        | error -> post (ClientEvent.Disconnected error.Message)

                        if not lifetime.IsCancellationRequested then
                            let mutable connected = false

                            while not connected && not lifetime.IsCancellationRequested do
                                do! reconnect.WaitAsync lifetime.Token

                                try
                                    let! next = connection.Reconnect lifetime.Token
                                    do! connection.Close()
                                    connection <- next
                                    connected <- true
                                    post ClientEvent.Reconnected
                                    loadConfiguration ()
                                with error ->
                                    act (ClientAction.Notice("Reconnect failed: " + error.Message))
                }

            let dispatch =
                task {
                    while not stopped && not lifetime.IsCancellationRequested do
                        let! event = events.Reader.ReadAsync lifetime.Token

                        let closeCompletion, effects =
                            lock gate (fun () ->
                                let completeReference =
                                    match event with
                                    | ClientEvent.Received(Notification.Query(_, id, data)) ->
                                        match state.pending.TryFind id, referenceOrigin with
                                        | Some pending, Some(target, _) ->
                                            pending.operation = "capture"
                                            && pending.target = target
                                            && (state.panel
                                                |> Option.exists (fun panel ->
                                                    panel.name = "reference" && panel.request = Some id))
                                            && ClientJson.text "token" data <> ""
                                        | _ -> false
                                    | _ -> false

                                let effects = apply event

                                if completeReference then
                                    referenceOrigin <- None

                                completeReference, effects)

                        if closeCompletion then
                            act ClientAction.ClosePanel

                        for effect in effects do
                            match effect with
                            | ClientEffect.Send request ->
                                try
                                    let! result =
                                        connection
                                            .Send(request, lifetime.Token)
                                            .WaitAsync(TimeSpan.FromSeconds 10., lifetime.Token)

                                    match result with
                                    | Ok() -> ()
                                    | Error problem -> post (ClientEvent.Received(Notification.Problem problem))
                                with error ->
                                    post (ClientEvent.Disconnected error.Message)
                            | ClientEffect.RestoreDraft(target, text) ->
                                lock gate (fun () ->
                                    let editor = editorFor (composerKey target false)
                                    let current = editor.Document.GetText()
                                    replace editor (text + (if current = "" then "" else "\n" + current)))
                            | ClientEffect.ClearRenameDraft(target, title) ->
                                lock gate (fun () ->
                                    let editor = editorFor (composerKey target false)

                                    if
                                        ClientCommands.parse (editor.Document.GetText()) = Some(
                                            ClientAction.RenameSession title
                                        )
                                    then
                                        replace editor "")
                            | ClientEffect.Copy text -> copy text |> ignore
                            | ClientEffect.RunShell(target, id, directory, command, share, terminal) ->
                                lock gate (fun () ->
                                    let previous =
                                        match shellHistory.TryGetValue target with
                                        | true, values -> values
                                        | _ -> []

                                    shellHistory[target] <- command :: (previous |> List.filter ((<>) command)))

                                if terminal then
                                    terminalCommand target id directory command share true
                                else
                                    let shell =
                                        new UserShell(
                                            command,
                                            directory,
                                            fun text -> post (ClientEvent.ShellOutput(target, id, text))
                                        )

                                    lock gate (fun () -> shells[id] <- shell)

                                    let running =
                                        task {
                                            try
                                                try
                                                    let! result = shell.Run lifetime.Token
                                                    post (ClientEvent.ShellFinished(target, id, share, result))
                                                with error ->
                                                    post (
                                                        ClientEvent.ShellFinished(
                                                            target,
                                                            id,
                                                            share,
                                                            { command = command
                                                              directory = directory
                                                              output = ""
                                                              exitCode = None
                                                              interrupted = lifetime.IsCancellationRequested
                                                              truncated = false
                                                              captured = true
                                                              problem = Some error.Message }
                                                        )
                                                    )
                                            finally
                                                lock gate (fun () -> shells.Remove id |> ignore)
                                                (shell :> IDisposable).Dispose()
                                        }

                                    shellTasks.RemoveAll(fun work -> work.IsCompleted) |> ignore
                                    shellTasks.Add running
                            | ClientEffect.InterruptShell id ->
                                lock gate (fun () ->
                                    match shells.TryGetValue id with
                                    | true, shell -> shell.Interrupt()
                                    | _ -> ())
                            | ClientEffect.Quit ->
                                stopped <- true
                                app |> Option.iter _.RequestStop()

                        invalidate ()
                }

            let view (ctx: RootContext) =
                lock gate (fun () ->
                    completeInput ()
                    let snapshot = state
                    let conversation = ClientState.conversation snapshot
                    let editor = currentEditor ()

                    let completion =
                        match completions.TryGetValue editor with
                        | true, value -> value
                        | _ ->
                            let value = CommandCompletion()
                            editor.Document.Changed.Add(fun _ -> lock gate (fun () -> value.TextChanged()))
                            completions[editor] <- value
                            value

                    let mutable commandChoices: CommandSuggestion list = []

                    let syncCompletion () =
                        completion.Update(editor.Document.GetText(), editor.Cursor.Position.Value, commandChoices)

                    let completionVisible () =
                        syncCompletion ()

                        state.panel.IsNone
                        && not (ClientState.conversation state).shellMode
                        && completion.Visible
                        && (app
                            |> Option.exists (fun current ->
                                match current.FocusedNode with
                                | :? EditorNode as focused -> obj.ReferenceEquals(focused.State, editor)
                                | _ -> false))

                    let openCommands () =
                        editor.SetCursorPosition(DocumentOffset 0)
                        editor.InsertText "/"
                        syncCompletion ()
                        focus "composer"
                        invalidate ()

                    let composerRenderer =
                        match composers.TryGetValue editor with
                        | true, value -> value
                        | _ ->
                            let value = ComposerRenderer(editor, gate, invalidate, copySelection)
                            composers[editor] <- value
                            value

                    composerRenderer.Prompt <- if conversation.shellMode then "! " else "> "

                    composerRenderer.Placeholder <-
                        if conversation.shellMode then
                            "Enter a shell command"
                        else
                            "Message Galatea · / for commands"

                    let transcript = readerFor snapshot.selected

                    let welcoming =
                        conversation.session.IsNone
                        && conversation.items.IsEmpty
                        && not conversation.shellMode

                    let reader = if welcoming then welcome else transcript
                    let selected = ClientState.selectedSession snapshot
                    let columns, lines = terminalSize ()
                    let jump = not welcoming && (reader.HasNewContent || not reader.Follow)

                    let sendHint =
                        ClientPreferences.bindingsFor preferences "composer.send"
                        |> List.tryHead
                        |> Option.map (fun key -> key + " to send.")
                        |> Option.defaultValue ""

                    welcome.SetEntries
                        [ { id = "welcome"
                            kind = TranscriptKind.Notice
                            label = ""
                            text = "# Galatea\n\nDescribe what you want to do.\n" + sendHint
                            state = "complete"
                            target = None
                            complete = true
                            expanded = true } ]

                    let layout =
                        TerminalLayout.calculate
                            columns
                            lines
                            composerRenderer.Height
                            snapshot.notice.IsSome
                            (not conversation.references.IsEmpty)
                            conversation.shellMode
                            jump

                    let composerTop =
                        layout.workRows
                        + layout.noticeRows
                        + (if conversation.references.IsEmpty then 0 else 1)
                        + (if conversation.shellMode then 1 else 0)
                        + (if jump then 1 else 0)

                    let activeRegion = (origin ()).region

                    if activeRegion = "reader" || activeRegion = "conversation" then
                        lastReadingRegion[snapshot.selected] <- activeRegion

                    let bindAction bindings name callback =
                        for chord in ClientPreferences.bindingsFor preferences name do
                            bind bindings chord callback

                    // Responsive branches can replace nodes without a user navigation action.
                    if
                        focusRequest.IsNone
                        && (app |> Option.exists (fun current -> not (isNull current.FocusedNode)))
                    then
                        restoreFocus (origin ())

                    match app, focusRequest with
                    | Some current, Some request ->
                        request current
                        focusRequest <- None
                    | _ -> ()

                    let entries =
                        conversation.items
                        |> Map.toList
                        |> List.map snd
                        |> List.sortBy (fun item -> item.sequence, item.id)
                        |> List.map (fun item ->
                            let kind =
                                match item.kind with
                                | "tool" -> TranscriptKind.Tool
                                | "reasoning" -> TranscriptKind.Reasoning
                                | "notice" -> TranscriptKind.Notice
                                | _ -> TranscriptKind.Message

                            let outcome = TranscriptPresentation.statePolicy item.state

                            let target =
                                if kind <> TranscriptKind.Tool then
                                    None
                                else
                                    item.call
                                    |> Option.bind (fun call ->
                                        snapshot.calls.TryFind call |> Option.map (fun call -> call.target))
                                    |> Option.orElse (Some item.label)

                            { id = item.id
                              kind = kind
                              label = safe (TranscriptPresentation.label item.label item.state)
                              text = item.text
                              state = item.state
                              target = target
                              complete = not outcome.active
                              expanded =
                                conversation.expanded.Contains item.id
                                || kind = TranscriptKind.Reasoning && not preferences.reasoningCollapsed })

                    let entries =
                        TranscriptPresentation.groupReadTools conversation.expanded conversation.reveal entries

                    let conversationHidden =
                        (snapshot.panel
                         |> Option.exists (fun panel -> TerminalLayout.isFileBrowser panel.name))
                        || snapshot.workView = ClientWorkView.Settings
                        || (conversation.readerVisible
                            && layout.reader = ReaderLayout.Single
                            && (match lastReadingRegion.TryGetValue snapshot.selected with
                                | true, "conversation" -> false
                                | _ -> true))

                    if conversationHidden then
                        if transcript.Entries <> entries then
                            unreadConversations.Add snapshot.selected |> ignore
                    else
                        unreadConversations.Remove snapshot.selected |> ignore

                    transcript.SetEntries entries

                    match conversation.reveal with
                    | Some id when not conversation.loadingHistory && reader.Reveal id ->
                        act (ClientAction.ClearReveal id)
                    | _ -> ()

                    let context id =
                        if welcoming && reader.SelectedText = "" then
                            openCommands ()
                        else
                            let item = conversation.items.TryFind id

                            let text =
                                if reader.SelectedText <> "" then
                                    reader.SelectedText
                                else
                                    item |> Option.map _.text |> Option.defaultValue ""

                            let markdown =
                                if reader.SelectedMarkdown <> "" then
                                    reader.SelectedMarkdown
                                else
                                    text

                            (panels ()).SetContext(id, text, markdown, reader.SelectedText <> "")
                            act (ClientAction.OpenPanel "item")

                    let button label action =
                        ctx
                            .Button(label)
                            .OnClick(Action<ButtonClickedEventArgs>(fun _ -> action ()))
                            .InputBindings(fun bindings ->
                                TerminalKeys.configureControl preferences ButtonWidget.Activate bindings)
                        :> Hex1bWidget

                    let dismissInteraction () =
                        if completionVisible () then
                            completion.Dismiss()
                            invalidate ()
                            true
                        else
                            dismissPanel ()

                    let escape () =
                        if dismissInteraction () then
                            ()
                        elif
                            reader.Selection.IsSome
                            && (not conversation.readerVisible || activeRegion = "conversation")
                        then
                            reader.ClearSelection()
                            invalidate ()
                        elif conversation.readerVisible then
                            if not ((panels ()).ClearReaderSelection(state.selected)) then
                                actPrefix ClientAction.CloseReader

                            invalidate ()
                        elif searchReturn |> Option.exists (fun (target, _, _) -> target = state.selected) then
                            returnToSearch ()
                        elif (ClientState.conversation state).shellMode then
                            actPrefix (ClientAction.SetShellMode false)
                            invalidate ()

                    let conversationWidget =
                        ConversationView.widget
                            reader
                            copySelection
                            (ClientAction.ToggleDetails >> act)
                            (fun () ->
                                if conversation.cursor.IsSome then
                                    act (ClientAction.LoadHistory(conversation.cursor, None)))
                            context
                            (fun () ->
                                app
                                |> Option.iter (fun current ->
                                    current.FocusWhere(Func<Hex1bNode, bool>(regionStart "composer")) |> ignore))
                            (fun bindings ->
                                TerminalKeys.configureNavigation preferences bindings
                                bindings.Remove Hex1bKey.Spacebar
                                bindings.Remove Hex1bKey.Escape
                                bindAction bindings "conversation.select" (fun () -> reader.ToggleKeyboardSelection())
                                bindAction bindings "panel.dismiss" escape

                                if reader.Selection.IsSome then
                                    bindAction bindings "conversation.clear-selection" (fun () ->
                                        reader.ClearSelection()))
                        |> fun widget -> widget.MetricName("conversation").Fill()

                    let exitEmptyComposer () =
                        if
                            state.workView = ClientWorkView.Conversation
                            && not (ClientState.conversation state).readerVisible
                            && (ClientState.conversation state).references.IsEmpty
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
                        elif active.Document.Length > 0 then replace active ""
                        else exitEmptyComposer ()

                    let acceptCompletion choice =
                        match choice with
                        | Some choice ->
                            let ending = editor.Cursor.Position.Value
                            editor.SetCursorPosition(DocumentOffset 0)
                            editor.SetCursorPosition(DocumentOffset ending, true)
                            editor.DeleteBackward()
                            completion.Dismiss()
                            focus "composer"
                            choice.run ()
                        | None ->
                            act (
                                ClientAction.Notice
                                    "No matching command. Edit the command or remove / to send a message."
                            )

                    let submit () =
                        let current = ClientState.conversation state
                        let active = currentEditor ()
                        let body = active.Document.GetText()

                        match state.panel with
                        | Some panel when panel.name = "reference" -> (panels ()).SearchReference state
                        | Some _ -> ()
                        | None when not current.shellMode && body.StartsWith("/rename ", StringComparison.Ordinal) ->
                            ClientCommands.parse body |> Option.iter act
                            syncCompletion ()
                            completion.Dismiss()
                        | None when completionVisible () -> acceptCompletion completion.Selected
                        | None when not current.shellMode && completion.Exact.IsSome ->
                            acceptCompletion completion.Exact
                        | None when body.EndsWith('\\') ->
                            active.DeleteBackward()
                            active.InsertText "\n"
                        | None when not (String.IsNullOrWhiteSpace body) || not current.references.IsEmpty ->
                            if current.shellMode then
                                if current.shellRunning.IsNone then
                                    act (ClientAction.RunShell(Guid.NewGuid().ToString("N"), body, false))
                                    replace active ""
                            else
                                match ClientCommands.parse body with
                                | Some action ->
                                    act action

                                    match action with
                                    | ClientAction.RenameSession _ -> ()
                                    | _ -> replace active ""
                                | None when body.StartsWith('/') ->
                                    act (
                                        ClientAction.Notice
                                            "Unknown command. Edit the command or remove / to send a message."
                                    )
                                | None when state.connected ->
                                    act (ClientAction.SendMessage(Guid.NewGuid().ToString("N"), body))
                                    replace active ""
                                | _ -> act (ClientAction.Notice "Disconnected; reconnect before sending.")
                        | None -> ()

                    let editorWidget =
                        ctx
                            .Editor(editor)
                            .ViewRenderer(composerRenderer)
                            .Gutter(composerRenderer)
                            .WordWrap()
                            .MetricName("composer")
                            .InputBindings(fun bindings ->
                                configureEditing
                                    preferences
                                    editor
                                    interrupt
                                    (fun () ->
                                        if editor.Document.Length = 0 && state.panel.IsNone then
                                            exitEmptyComposer ()
                                        else
                                            editor.DeleteForward())
                                    escape
                                    bindings

                                bindings.Remove EditorWidget.ScrollUp
                                bindings.Remove EditorWidget.ScrollDown

                                for button, amount in [ MouseButton.ScrollUp, -3; MouseButton.ScrollDown, 3 ] do
                                    bindings.Mouse(button).Action(Action(fun () -> composerRenderer.Scroll amount))
                                    |> ignore

                                for chord, key, direction in
                                    [ "Up", Hex1bKey.UpArrow, 1; "Down", Hex1bKey.DownArrow, -1 ] do
                                    let assigned = ClientPreferences.usesChord preferences chord

                                    let original =
                                        bindings.Bindings
                                        |> Seq.tryFind (fun binding ->
                                            binding.FirstStep.Key = key
                                            && binding.FirstStep.Modifiers = Hex1bModifiers.None)

                                    if not assigned then
                                        (TerminalKeys.step bindings chord)
                                            .Action(
                                                Func<InputBindingActionContext, Task>(fun context ->
                                                    if completionVisible () then
                                                        completion.Move(-direction)
                                                        invalidate ()
                                                        Task.CompletedTask
                                                    elif browseInput direction then
                                                        Task.CompletedTask
                                                    else
                                                        original
                                                        |> Option.map (fun binding -> binding.ExecuteAsync context)
                                                        |> Option.defaultValue Task.CompletedTask)
                                            )

                                let tab =
                                    bindings.Bindings
                                    |> Seq.tryFind (fun binding ->
                                        binding.FirstStep.Key = Hex1bKey.Tab
                                        && binding.FirstStep.Modifiers = Hex1bModifiers.None)

                                (TerminalKeys.step bindings "Tab")
                                    .Action(
                                        Func<InputBindingActionContext, Task>(fun input ->
                                            if completionVisible () then
                                                completion.Selected
                                                |> Option.iter (fun choice ->
                                                    let ending = editor.Cursor.Position.Value
                                                    editor.SetCursorPosition(DocumentOffset 0)
                                                    editor.SetCursorPosition(DocumentOffset ending, true)
                                                    editor.InsertText("/" + choice.command))

                                                syncCompletion ()
                                                invalidate ()
                                                Task.CompletedTask
                                            else
                                                tab
                                                |> Option.map (fun binding -> binding.ExecuteAsync input)
                                                |> Option.defaultValue Task.CompletedTask)
                                    )
                                // Character bindings use first-match order; keep Hex1b's editing
                                // behavior after the contextual completion triggers.
                                let keys = bindings.Bindings |> Seq.toArray
                                let characters = bindings.CharacterBindings |> Seq.toArray
                                let mouse = bindings.MouseBindings |> Seq.toArray
                                let drags = bindings.DragBindings |> Seq.toArray
                                bindings.RemoveAll()

                                for binding in keys do
                                    bindings.Add(
                                        InputBinding(
                                            binding.Steps,
                                            Func<InputBindingActionContext, Task>(fun context ->
                                                composerRenderer.RevealCursor()
                                                binding.ExecuteAsync context),
                                            binding.Description,
                                            binding.IsGlobal,
                                            binding.ActionId,
                                            binding.OverridesCapture
                                        )
                                    )

                                for binding in mouse do
                                    if binding.Button = MouseButton.Left && binding.ClickCount >= 2 then
                                        bindings.Add(
                                            MouseBinding(
                                                binding.Button,
                                                binding.Action,
                                                binding.Modifiers,
                                                binding.ClickCount,
                                                Func<InputBindingActionContext, Task>(fun context ->
                                                    task {
                                                        do! binding.ExecuteAsync context
                                                        composerRenderer.CopySelection()
                                                    }),
                                                binding.Description,
                                                binding.ActionId,
                                                binding.OverridesCapture
                                            )
                                        )
                                    else
                                        bindings.Add binding

                                for binding in drags do
                                    if binding.Button <> MouseButton.Left then
                                        bindings.Add binding

                                bindings
                                    .Drag(MouseButton.Left)
                                    .Action(Func<int, int, DragHandler>(fun x y -> composerRenderer.Drag(x, y)))
                                |> ignore

                                bindings
                                    .Character(
                                        Func<string, bool>(fun value ->
                                            value.Length > 1 || (value.Length = 1 && not (Char.IsControl value[0])))
                                    )
                                    .Action(
                                        Action<string>(fun text ->
                                            // Hex1b may deliver a whole printable run in one event.
                                            // Route each grapheme after a prefix against its new mode.
                                            let elements = StringInfo.GetTextElementEnumerator text

                                            while elements.MoveNext() do
                                                let part = elements.GetTextElement()

                                                match state.panel with
                                                | Some panel when panel.name = "reference" ->
                                                    (panels ()).ReferenceQuery <- (panels ()).ReferenceQuery + part
                                                    invalidate ()
                                                | Some _ -> ()
                                                | None ->
                                                    let active = currentEditor ()
                                                    let current = ClientState.conversation state
                                                    let position = active.Cursor.Position.Value
                                                    let before = active.Document.GetText().Substring(0, position)

                                                    let canComplete =
                                                        not current.shellMode
                                                        && (position = 0
                                                            || Char.IsWhiteSpace before[before.Length - 1])
                                                        && (before.Split("```").Length % 2 = 1)
                                                        && (before.Split('`').Length % 2 = 1)

                                                    if part = "!" && position = 0 && not current.shellMode then
                                                        actPrefix (ClientAction.SetShellMode true)
                                                        invalidate ()
                                                    elif part = "@" && canComplete then
                                                        referenceOrigin <- Some(state.selected, position)
                                                        (panels ()).ReferenceQuery <- ""
                                                        actPrefix (ClientAction.OpenPanel "reference")
                                                        invalidate ()
                                                    else
                                                        active.InsertText part)
                                    )

                                for binding in characters do
                                    bindings.Add binding

                                bindAction bindings "composer.send" submit)

                    let rows = ResizeArray<Hex1bWidget>()

                    let retries =
                        snapshot.pending
                        |> Map.toList
                        |> List.choose (fun (id, request) ->
                            match request.request with
                            | Request.Message message when
                                request.target = snapshot.selected && snapshot.restored.Contains id
                                ->
                                Some(
                                    "Retry admission · "
                                    + safe (
                                        if message.text.Length > 60 then
                                            message.text.Substring(0, 60) + "…"
                                        else
                                            message.text
                                    ),
                                    "",
                                    fun () -> act (ClientAction.RetryPending id)
                                )
                            | _ -> None)

                    let contextualActions =
                        [ match reader.FocusedEntryId with
                          | Some id when not welcoming || reader.SelectedText <> "" ->
                              let label =
                                  entries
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
                        [ "Reconnect",
                          "refresh backend state",
                          (fun () ->
                              if not snapshot.connected && reconnect.CurrentCount = 0 then
                                  reconnect.Release() |> ignore)
                          "Attach file", "find workspace context", (fun () -> act (ClientAction.OpenPanel "reference"))
                          "Insert literal !", "", (fun () -> append snapshot.selected "!") ]
                        @ retries
                        @ (if searchReturn |> Option.exists (fun (target, _, _) -> target = snapshot.selected) then
                               [ "Back to search", "", returnToSearch ]
                           else
                               [])

                    let suggestion (name: string, description, run) =
                        { command = name.ToLowerInvariant()
                          name = name
                          description = description
                          run = run }

                    commandChoices <-
                        (contextualActions |> List.map suggestion)
                        @ (ClientCommands.registry
                           |> List.map (fun command ->
                               { command =
                                   command.slash
                                   |> Option.map (fun value -> value.TrimStart('/'))
                                   |> Option.defaultValue (command.name.ToLowerInvariant())
                                 name = command.name
                                 description = command.purpose
                                 run =
                                   fun () ->
                                       match command.action with
                                       | ClientAction.NewSession _ ->
                                           act (ClientAction.NewSession(Guid.NewGuid().ToString("N")))
                                       | action -> act action }))
                        @ (extraActions |> List.map suggestion)

                    syncCompletion ()

                    let panelWidget (panel: ClientPanel) =
                        if panel.name = "preferences" then
                            let keyEditor = editorFor "$preferences.keys"
                            let controls = ResizeArray<Hex1bWidget>()
                            controls.Add(button "Back" (fun () -> act ClientAction.ClosePanel))

                            controls.Add(ctx.Text(preferencesNotice |> Option.map safe |> Option.defaultValue ""))

                            controls.Add(
                                button ("Automatic copy: " + string preferences.mouseAutoCopy) (fun () ->
                                    savePreferences
                                        { preferences with
                                            mouseAutoCopy = not preferences.mouseAutoCopy })
                            )

                            controls.Add(
                                button ("Reasoning collapsed: " + string preferences.reasoningCollapsed) (fun () ->
                                    savePreferences
                                        { preferences with
                                            reasoningCollapsed = not preferences.reasoningCollapsed })
                            )

                            for name in ClientPreferences.statusOptions do
                                controls.Add(
                                    ctx.HStack(fun _ ->
                                        [| button
                                               (name
                                                + (if List.contains name preferences.statusFields then
                                                       " · shown"
                                                   else
                                                       " · hidden"))
                                               (fun () ->
                                                   savePreferences
                                                       { preferences with
                                                           statusFields =
                                                               if List.contains name preferences.statusFields then
                                                                   preferences.statusFields
                                                                   |> List.filter ((<>) name)
                                                               else
                                                                   preferences.statusFields @ [ name ] })
                                           button "Move first" (fun () ->
                                               savePreferences
                                                   { preferences with
                                                       statusFields =
                                                           name
                                                           :: (preferences.statusFields |> List.filter ((<>) name)) }) |])
                                )

                            controls.Add(ctx.Text "Key bindings (comma-separated keys)")

                            controls.Add(
                                ctx
                                    .List(ClientPreferences.actions |> List.map _.label |> List.toArray)
                                    .InputBindings(fun bindings ->
                                        TerminalKeys.configureControl preferences ListWidget<string>.Activate bindings)
                                    .OnItemActivated(
                                        Action<ListItemActivatedEventArgs<string>>(fun e ->
                                            preferenceAction <- ClientPreferences.actions[e.ActivatedIndex].id

                                            replace
                                                keyEditor
                                                (String.concat
                                                    ", "
                                                    (ClientPreferences.bindingsFor preferences preferenceAction)))
                                    )
                                    .FixedHeight(5)
                            )

                            controls.Add(ctx.Text(preferenceAction))

                            controls.Add(
                                ctx
                                    .Editor(keyEditor)
                                    .InputBindings(fun bindings -> panelEditing keyEditor bindings)
                                    .FixedHeight(1)
                            )

                            controls.Add(
                                button "Apply keys" (fun () ->
                                    if preferenceAction <> "" then
                                        savePreferences
                                            { preferences with
                                                bindings =
                                                    preferences.bindings.Add(
                                                        preferenceAction,
                                                        keyEditor.Document
                                                            .GetText()
                                                            .Split(
                                                                ',',
                                                                StringSplitOptions.TrimEntries
                                                                ||| StringSplitOptions.RemoveEmptyEntries
                                                            )
                                                        |> Array.toList
                                                    ) })
                            )

                            controls.Add(
                                button "Restore defaults" (fun () -> savePreferences ClientPreferences.defaults)
                            )

                            ctx
                                .VStack(fun _ ->
                                    controls
                                    |> Seq.map (fun widget ->
                                        if widget.HeightHint.HasValue && widget.HeightHint.Value.IsFixed then
                                            AlignWidget(widget, Alignment.TopLeft)
                                                .FixedHeight(widget.HeightHint.Value.FixedValue)
                                            :> Hex1bWidget
                                        else
                                            widget)
                                    |> Seq.toArray)
                                .FillWidth()
                            :> Hex1bWidget
                        else
                            (panels ())
                                .Render(
                                    ctx,
                                    { snapshot with panel = Some panel },
                                    width =
                                        (if TerminalLayout.isFileBrowser panel.name then
                                             columns - 2
                                         elif panel.name = "settings" then
                                             columns
                                         elif panel.name = "reader" then
                                             match layout.reader with
                                             | ReaderLayout.Beside width -> columns - width - 1
                                             | _ -> columns
                                         else
                                             layout.pickerWidth - 5),
                                    height =
                                        (if panel.name = "settings" then
                                             layout.workRows
                                         elif panel.name = "reader" then
                                             match layout.reader with
                                             | ReaderLayout.Below rows -> layout.workRows - rows - 1
                                             | _ -> layout.workRows
                                         else
                                             layout.pickerRows - 2),
                                    unread = unreadConversations.Contains snapshot.selected
                                )

                    let conversationView =
                        let padding = if layout.workRows >= 8 then 1 else 0
                        let horizontal = if conversation.readerVisible then 0 else 1

                        PaddingWidget(horizontal, horizontal, padding, padding, conversationWidget).Fill()
                        :> Hex1bWidget

                    let renderPanel regionName scrolling panel =
                        let content = panelWidget panel

                        let content =
                            if scrolling then
                                let scroll =
                                    ScrollPanelWidget(content)
                                        .Fill()
                                        .InputBindings(fun bindings ->
                                            bindings.Remove ScrollPanelWidget.FocusFirstAction
                                            TerminalKeys.configureNavigation preferences bindings
                                            bindAction bindings "panel.dismiss" escape)
                                // Align measures the scroll viewport during arrangement;
                                // a Fill child of VStack otherwise bypasses that measure.
                                ctx.Align(Alignment.TopLeft, scroll).Fill() :> Hex1bWidget
                            else
                                content.Fill()

                        ctx
                            .VStack(fun _ -> [| content |])
                            .MetricName(regionName)
                            .Fill()
                            .InputBindings(fun bindings ->
                                TerminalKeys.configureNavigation preferences bindings
                                bindAction bindings "panel.dismiss" escape)
                        :> Hex1bWidget

                    let content =
                        if snapshot.workView = ClientWorkView.Settings then
                            renderPanel "settings" true snapshot.settings
                        else
                            match ClientState.readerPanel snapshot with
                            | Some saved when conversation.readerVisible ->
                                let readerPanel = { saved with name = "reader" }
                                let readerView = renderPanel "reader" false readerPanel

                                match layout.reader with
                                | ReaderLayout.Beside width ->
                                    ctx
                                        .HStack(fun _ ->
                                            [| conversationView.FixedWidth(width)
                                               ctx.Text("│").FixedWidth(1) :> Hex1bWidget
                                               readerView.FillWidth() |])
                                        .Fill()
                                    :> Hex1bWidget
                                | ReaderLayout.Below height ->
                                    ctx
                                        .VStack(fun _ ->
                                            [| conversationView.FixedHeight(height)
                                               ctx.Text(String('─', max 1 columns)).FixedHeight(1) :> Hex1bWidget
                                               readerView.FillHeight() |])
                                        .Fill()
                                    :> Hex1bWidget
                                | ReaderLayout.Single ->
                                    match lastReadingRegion.TryGetValue snapshot.selected with
                                    | true, "conversation" -> conversationView
                                    | _ -> readerView
                            | _ -> conversationView

                    // Keep the surrounding node positions stable when notices, references,
                    // or Shell controls appear; Hex1b reconciles children by position.
                    rows.Add(ctx.VStack(fun _ -> [| content |]).FillHeight())

                    rows.Add(
                        ctx
                            .VStack(fun _ ->
                                if jump then
                                    [| (button "Jump to latest" (fun () ->
                                           reader.JumpToLatest()
                                           actPrefix ClientAction.ShowConversation
                                           focus "conversation"))
                                           .MetricName("conversation.latest") |]
                                else
                                    [||])
                            .FixedHeight(if jump then 1 else 0)
                            .MetricName("conversation")
                    )

                    rows.Add(
                        PaddingWidget(
                            1,
                            1,
                            0,
                            0,
                            ctx.Text(snapshot.notice |> Option.map safe |> Option.defaultValue "").Ellipsis()
                        )
                            .FixedHeight(layout.noticeRows)
                    )

                    rows.Add(
                        ctx
                            .VStack(fun _ ->
                                if conversation.references.IsEmpty then
                                    [||]
                                else
                                    [| (button (sprintf "References (%d)" conversation.references.Length) (fun () ->
                                           act (ClientAction.OpenPanel "references")))
                                           .MetricName("composer.references") |])
                            .FixedHeight(if conversation.references.IsEmpty then 0 else 1)
                            .MetricName("composer")
                    )

                    rows.Add(
                        ctx
                            .VStack(fun _ ->
                                if conversation.shellMode then
                                    [| ctx.HStack(fun _ ->
                                           [| ctx.Text("Shell · local · " + safe conversation.workdir) :> Hex1bWidget
                                              (button
                                                  (if conversation.shareShell then
                                                       "Share with agent"
                                                   else
                                                       "Local only")
                                                  (fun () ->
                                                      act (
                                                          ClientAction.SetShellSharing(not conversation.shareShell)
                                                      )))
                                                  .MetricName("composer.sharing") |])
                                       :> Hex1bWidget |]
                                else
                                    [||])
                            .FixedHeight(if conversation.shellMode then 1 else 0)
                            .MetricName("composer")
                    )

                    let composer =
                        ctx
                            .Pastable(
                                (if layout.composerBorder then
                                     TerminalTheme.composer
                                         (activeRegion = "composer" && snapshot.panel.IsNone)
                                         (ctx.Border(editorWidget.FillWidth()))
                                     :> Hex1bWidget
                                 else
                                     editorWidget.FillWidth())
                            )
                            .FixedHeight(layout.composerRows + (if layout.composerBorder then 2 else 0))
                            .OnPaste(
                                Func<PasteEventArgs, Task>(fun event ->
                                    task {
                                        try
                                            let! pasted = event.Paste.ReadToEndAsync(maxCharacters = 262144)

                                            lock gate (fun () ->
                                                editor.InsertText(pasted.Replace("\r\n", "\n").Replace("\r", "\n"))
                                                syncCompletion ()
                                                completion.Dismiss())
                                        with :? InvalidOperationException ->
                                            act (
                                                ClientAction.Notice
                                                    "Paste exceeds 262,144 characters. Nothing was inserted; add a file reference or paste a smaller excerpt."
                                            )

                                        invalidate ()
                                    })
                            )

                    rows.Add composer

                    let statusLabel =
                        if not snapshot.connected then
                            "Disconnected"
                        else
                            selected |> Option.map _.state |> Option.defaultValue "Idle"

                    let statusFields =
                        preferences.statusFields
                        |> List.choose (function
                            | "model" -> conversation.model
                            | "reasoning" -> conversation.effort
                            | "context" ->
                                selected
                                |> Option.bind (fun s ->
                                    s.context.estimated_tokens
                                    |> Option.map (fun n -> sprintf "%d/%d context" n s.context.window_tokens))
                            | "tokens" -> selected |> Option.map (fun s -> sprintf "%d tokens" s.tokens_charged)
                            | "budget" ->
                                selected |> Option.bind (fun s -> s.balance |> Option.map (sprintf "%d left"))
                            | _ -> None)

                    let status =
                        if not snapshot.connected then
                            safe statusLabel, TerminalTheme.attention, CellAttributes.Bold
                        elif executionActive () then
                            TerminalTheme.strong (safe statusLabel)
                        else
                            TerminalTheme.secondary (safe statusLabel)

                    let directory = safe conversation.workdir
                    let statusWidth = DisplayWidth.GetStringWidth(safe statusLabel) + 3
                    let remaining = max 1 (columns - 2 - statusWidth)
                    let directoryMinimum = min 24 (remaining / 2)

                    let details =
                        [ yield! selected |> Option.bind _.title |> Option.toList; yield! statusFields ]
                        |> List.map safe
                        |> List.fold
                            (fun text value ->
                                let candidate = text + " · " + value

                                if DisplayWidth.GetStringWidth candidate <= remaining - directoryMinimum then
                                    candidate
                                else
                                    text)
                            ""

                    let directoryWidth =
                        min (DisplayWidth.GetStringWidth directory) (remaining - DisplayWidth.GetStringWidth details)

                    rows.Add(
                        PaddingWidget(
                            1,
                            1,
                            0,
                            0,
                            ctx
                                .HStack(fun _ ->
                                    [| (TerminalTheme.text [ status; TerminalTheme.secondary " · " ]) :> Hex1bWidget
                                       ctx.Text(directory).Ellipsis().FixedWidth(max 1 directoryWidth) :> Hex1bWidget
                                       (TerminalTheme.text [ TerminalTheme.secondary details ]) :> Hex1bWidget |])
                                .MetricName("status")
                                .FillWidth()
                        )
                            .FixedHeight(1)
                    )

                    let screen = ctx.VStack(fun _ -> rows.ToArray()).Fill()
                    let tooSmall = columns < 20 || lines < 6

                    let commandOverlay () =
                        let count = completion.Matches.Length
                        let height = min (max 1 (composerTop - 1)) (min 8 (max 1 count) + 1)
                        let visibleRows = max 1 (height - 1)
                        let first = max 0 (completion.Index - visibleRows + 1)
                        let top = composerTop - height

                        let suggestions =
                            SurfaceWidget(
                                Func<SurfaceLayerContext, IEnumerable<SurfaceLayer>>(fun layer ->
                                    [| layer.Layer(
                                           Action<Surface>(fun surface ->
                                               let foreground = layer.Theme.Get(GlobalTheme.ForegroundColor)
                                               let background = layer.Theme.Get TerminalTheme.surface
                                               let highlight = layer.Theme.Get(ListTheme.SelectedBackgroundColor)

                                               let selectedForeground =
                                                   layer.Theme.Get(ListTheme.SelectedForegroundColor)

                                               for y = 0 to surface.Height - 1 do
                                                   let index = first + y

                                                   let selected =
                                                       y < visibleRows && index = completion.Index && count > 0

                                                   let color = if selected then highlight else background

                                                   let textColor =
                                                       if selected then
                                                           selectedForeground
                                                       elif y = surface.Height - 1 && height > 1 then
                                                           layer.Theme.Get TerminalTheme.muted
                                                       else
                                                           foreground

                                                   let attributes =
                                                       if selected then
                                                           CellAttributes.Bold
                                                       else
                                                           CellAttributes.None

                                                   surface.WriteText(
                                                       0,
                                                       y,
                                                       String(' ', surface.Width),
                                                       Nullable textColor,
                                                       Nullable color,
                                                       attributes
                                                   )
                                                   |> ignore

                                                   let text =
                                                       if y = surface.Height - 1 && height > 1 then
                                                           let send =
                                                               ClientPreferences.bindingsFor
                                                                   preferences
                                                                   "composer.send"
                                                               |> String.concat "/"

                                                           let dismiss =
                                                               ClientPreferences.bindingsFor
                                                                   preferences
                                                                   "panel.dismiss"
                                                               |> String.concat "/"

                                                           sprintf
                                                               "↑↓ select · Tab complete · %s run · %s dismiss"
                                                               send
                                                               dismiss
                                                       elif count = 0 then
                                                           "No matching commands"
                                                       elif index < count then
                                                           let choice = completion.Matches[index]

                                                           let description =
                                                               if choice.description = "" then
                                                                   ""
                                                               else
                                                                   " — " + choice.description

                                                           (if selected then "› " else "  ")
                                                           + "/"
                                                           + choice.command
                                                           + description
                                                       else
                                                           ""

                                                   surface.WriteText(
                                                       0,
                                                       y,
                                                       safe text,
                                                       Nullable textColor,
                                                       Nullable color,
                                                       attributes
                                                   )
                                                   |> ignore)
                                       ) |])
                            )
                                .MetricName("command-completion")
                                .FillWidth()
                                .FixedHeight(height)

                        let clickable =
                            ctx
                                .Interactable(fun _ -> suggestions :> Hex1bWidget)
                                .FixedWidth(columns)
                                .FixedHeight(height)
                                .InputBindings(fun bindings ->
                                    bindings
                                        .Mouse(MouseButton.Left)
                                        .Action(
                                            Action<InputBindingActionContext>(fun input ->
                                                let row = input.MouseY - top

                                                if row >= 0 && row < visibleRows && first + row < count then
                                                    completion.Select(first + row)
                                                    acceptCompletion completion.Selected
                                                else
                                                    focus "composer"
                                                    invalidate ())
                                        )
                                    |> ignore

                                    for mouse, direction in [ MouseButton.ScrollUp, -1; MouseButton.ScrollDown, 1 ] do
                                        bindings
                                            .Mouse(mouse)
                                            .Action(
                                                Action(fun () ->
                                                    completion.Move direction
                                                    invalidate ())
                                            )
                                        |> ignore)

                        // A float accepts pointer input without making the editor
                        // inaccessible through ZStack's modal focus handling.
                        // Float measures its child loosely. Align applies the fixed
                        // bounds before measuring the custom surface.
                        FloatWidget(AlignWidget(clickable, Alignment.TopLeft)).Absolute(0, top) :> Hex1bWidget

                    let layers =
                        match snapshot.panel with
                        | _ when tooSmall ->
                            [| ctx.Text("Resize terminal to continue.").Wrap().Fill() :> Hex1bWidget |]
                        | None when completionVisible () && layout.workRows > 0 ->
                            [| screen :> Hex1bWidget; commandOverlay () |]
                        | None -> [| screen :> Hex1bWidget |]
                        | Some panel when TerminalLayout.isFileBrowser panel.name ->
                            let backKeys =
                                [ "panel.dismiss"; "composer.interrupt" ]
                                |> List.collect (ClientPreferences.bindingsFor preferences)
                                |> List.distinct
                                |> String.concat " / "

                            [| ctx
                                   .Border(
                                       ctx.VStack(fun _ ->
                                           [| renderPanel "panel" false panel
                                              (TerminalTheme.text [ TerminalTheme.secondary (backKeys + " back") ])
                                                  .FillWidth()
                                              :> Hex1bWidget |])
                                   )
                                   .MetricName("file-browser")
                                   .Fill()
                               :> Hex1bWidget |]
                        | Some panel ->
                            let picker =
                                TerminalTheme.raised (
                                    ctx
                                        .Border(PaddingWidget(1, 1, 0, 0, renderPanel "panel" true panel))
                                        .MetricName("picker")
                                        .FixedWidth(layout.pickerWidth)
                                )
                            // Center inside the work area while the backdrop also
                            // shields the composer and status from clicks.
                            let framed = PaddingWidget(0, 0, 0, max 0 (lines - layout.workRows), picker)

                            let overlay =
                                BackdropWidget(framed)
                                    .InputBindings(fun bindings ->
                                        bindings
                                            .Mouse(MouseButton.Left)
                                            .Action(
                                                Action<InputBindingActionContext>(fun input ->
                                                    let rec inside node =
                                                        match node with
                                                        | None -> false
                                                        | Some(node: Hex1bNode) when node.MetricName = "picker" ->
                                                            node.Bounds.Contains(input.MouseX, input.MouseY)
                                                        | Some node -> inside (Option.ofObj node.Parent)

                                                    if not (inside (Option.ofObj input.FocusedNode)) then
                                                        escape ())
                                            )
                                        |> ignore)

                            [| screen :> Hex1bWidget; overlay :> Hex1bWidget |]

                    ctx
                        .ZStack(fun _ -> layers)
                        .InputBindings(fun bindings ->
                            TerminalKeys.configureNavigation preferences bindings
                            bindAction bindings "panel.dismiss" escape

                            bindAction bindings "composer.interrupt" (fun () ->
                                if not (dismissInteraction ()) && executionActive () then
                                    act ClientAction.Interrupt)

                            let move direction () =
                                let visible =
                                    app
                                    |> Option.map (fun value -> value.Focusables |> Seq.map region |> Set.ofSeq)
                                    |> Option.defaultValue (set [ "composer" ])

                                let regions =
                                    if snapshot.panel.IsSome then
                                        [ "panel" ]
                                    else
                                        [ "conversation"; "reader"; "settings"; "composer" ]
                                        |> List.filter visible.Contains

                                let focused =
                                    app
                                    |> Option.bind (fun a -> a.FocusedNode |> Option.ofObj)
                                    |> Option.map region
                                    |> Option.defaultValue pendingFocus

                                if not regions.IsEmpty then
                                    let index = regions |> List.tryFindIndex ((=) focused) |> Option.defaultValue 0
                                    focus regions[(index + direction + regions.Length) % regions.Length]

                            bindAction bindings "application.next-region" (move 1)
                            bindAction bindings "application.previous-region" (move -1)

                            bindAction bindings "application.actions" (fun () ->
                                let focused =
                                    app
                                    |> Option.bind (fun a -> a.FocusedNode |> Option.ofObj)
                                    |> Option.map region
                                    |> Option.defaultValue ""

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
                                | None -> ())
                    :> Hex1bWidget)

            let mutable failure: exn option = None

            try
                while not stopped && not cancellation.IsCancellationRequested do
                    let runScreen () =
                        task {
                            use terminal =
                                (builder ())
                                    .WithHex1bApp(
                                        Action<Hex1bAppOptions>(fun options ->
                                            options.EnableDefaultCtrlCExit <- false
                                            let adapter = options.WorkloadAdapter |> Option.ofObj |> Option.get
                                            let native = adapter :?> Hex1bAppWorkloadAdapter
                                            native.EnableMouse <- options.EnableMouse
                                            inputAdapter <- Some native

                                            let input, complete =
                                                TerminalInput.preserveWheelFocus adapter (fun () -> app)

                                            options.WorkloadAdapter <- input
                                            completeInput <- complete
                                            terminalSize <- fun () -> adapter.Width, adapter.Height

                                            // Raw-mode initialization probes the host after the
                                            // builder options run. Read the result at first render.
                                            let theme =
                                                lazy (TerminalTheme.create adapter.Capabilities.DefaultBackground)

                                            options.ThemeProvider <- Func<Hex1bTheme>(fun () -> theme.Value)),
                                        Func<Hex1bApp, Func<RootContext, Hex1bWidget>>(fun current ->
                                            app <- Some current

                                            inputAdapter
                                            |> Option.iter (fun adapter ->
                                                // Hex1b registers diagnostics only on its concrete
                                                // adapter. Preserve that link through the decorator.
                                                let property =
                                                    typeof<Hex1bAppWorkloadAdapter>
                                                        .GetProperty(
                                                            "DiagnosticTreeProvider",
                                                            Reflection.BindingFlags.Instance
                                                            ||| Reflection.BindingFlags.NonPublic
                                                        )
                                                    |> Option.ofObj
                                                    |> Option.get

                                                property.SetValue(adapter, current))

                                            focus pendingFocus
                                            Func<RootContext, Hex1bWidget>(view))
                                    )
                                    .Build()

                            let! _ = terminal.RunAsync lifetime.Token
                            app <- None
                        }

                    do! runScreen ()

                    match handoff with
                    | Some action ->
                        handoff <- None
                        do! action ()
                    | None -> stopped <- true
            with error ->
                failure <- Some error

            stopped <- true
            lifetime.Cancel()

            lock gate (fun () ->
                for shell in shells.Values do
                    shell.Stop())

            for running in [ receive :> Task; dispatch :> Task ] do
                try
                    do! running
                with
                | :? OperationCanceledException -> ()
                | error ->
                    if failure.IsNone then
                        failure <- Some error
            // The dispatcher has stopped adding commands before this snapshot.
            for running in List.ofSeq shellTasks do
                try
                    do! running
                with error ->
                    if failure.IsNone then
                        failure <- Some error

            if not (obj.ReferenceEquals(connection, initialConnection)) then
                do! connection.Close()

            match failure with
            | Some error -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
            | None -> ()
        }

    /// Uses the same view and event loop with a test terminal and no external handoff.
    let runWith builder copyText workdir selector connection cancellation =
        runClient (fun () -> builder) copyText None false workdir selector connection cancellation

    let run preferencesPath workdir selector connection cancellation =
        runClient
            (fun () ->
                Hex1bTerminal
                    .CreateBuilder()
                    .WithMouse()
                    .WithPresentation(
                        TerminalInput.wrapPresentation (new ConsolePresentationAdapter(enableMouse = true))
                    ))
            ClientPreferences.copyText
            (Some preferencesPath)
            true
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
