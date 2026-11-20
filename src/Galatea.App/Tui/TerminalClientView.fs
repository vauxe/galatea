namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal
open TerminalClientRuntime

module internal TerminalClientView =

    let private safe (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c) || c = '\n' || c = '\t')
        |> Seq.toArray
        |> String

    let private configureEditing = TerminalKeys.configureEditing

    let private shortDigest (digest: string) =
        let cleaned =
            if digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) then
                digest.Substring 7
            else
                digest

        if cleaned.Length > 8 then
            cleaned.Substring(0, 8)
        else
            cleaned

    let private categoryTag (choice: CommandSuggestion) =
        if choice.disabledReason.IsSome then
            "locked"
        elif
            choice.name.StartsWith("Model: ", StringComparison.Ordinal)
            || choice.name = "Model"
            || choice.name = "Settings"
        then
            "Config"
        elif
            choice.name.StartsWith("Session: ", StringComparison.Ordinal)
            || choice.name = "New session"
            || choice.name = "Sessions"
            || choice.name = "Rename session"
            || choice.name = "Close session"
            || choice.name = "Fork conversation"
        then
            "Session"
        elif
            choice.name = "Workspace"
            || choice.name = "Files"
            || choice.name = "Changes"
            || choice.name = "Search"
        then
            "Workspace"
        elif
            choice.name = "Goal"
            || choice.name = "Budget"
            || choice.name = "Tools"
            || choice.name = "Compact context"
            || choice.name = "Pause"
            || choice.name = "Resume"
            || choice.name = "Stop"
            || choice.name = "Answer question"
        then
            "Agent"
        else
            "System"

    let private omniPreviewLines
        (palette: TerminalPalette)
        (snapshot: ClientSnapshot)
        (conversation: Conversation)
        (activeGoal: GoalSnapshot option)
        (childSessions: SessionSnapshot list)
        (selectedChoice: CommandSuggestion option)
        (previewWidth: int)
        =
        let sessionOpt = ClientState.selectedSession snapshot

        let sessionName =
            sessionOpt
            |> Option.map SessionDisplay.snapshot
            |> Option.defaultValue "New session"

        let modelLabel = conversation.model |> Option.defaultValue "default"
        let effortLabel = conversation.effort |> Option.defaultValue "default"

        let contextSummary =
            match
                sessionOpt |> Option.bind (fun s -> s.context.estimated_tokens),
                sessionOpt |> Option.map _.context.window_tokens
            with
            | Some est, Some win when win > 0L ->
                let pct = int (min 999L ((est * 100L + win / 2L) / win))
                Some(sprintf "%d%% of %s" pct (ClientChrome.formatTokens win))
            | _, Some win when win > 0L -> Some(ClientChrome.formatTokens win)
            | _ -> None

        let trimLine (value: string) =
            ClientChrome.abbreviateWithSymbols false (max 8 previewWidth) (safe value)

        let wrapLine color (value: string) =
            let maxCols = max 8 previewWidth
            let words = (safe value).Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)

            if words.Length = 0 then
                []
            else
                let linesAcc = ResizeArray<string * Color>()
                let mutable current = ""

                for word in words do
                    let candidate = if current = "" then word else current + " " + word

                    if TextWidth.measure candidate <= maxCols then
                        current <- candidate
                    else
                        if current <> "" then
                            linesAcc.Add(current, color)

                        current <-
                            if TextWidth.measure word <= maxCols then
                                word
                            else
                                ClientChrome.abbreviateWithSymbols false maxCols word

                if current <> "" then
                    linesAcc.Add(current, color)

                List.ofSeq linesAcc

        match selectedChoice with
        | None -> [ trimLine "No matching command", palette.Muted ]
        | Some choice ->
            let unavailableLines =
                match choice.disabledReason with
                | Some reason -> wrapLine palette.Attention ("Unavailable: " + reason)
                | None -> []

            let kvPreview (k: string) (v: string) =
                let w = max 14 (previewWidth - 1)
                let maxV = max 6 (w - TextWidth.measure k - 3)
                let clippedV = ClientChrome.abbreviateWithSymbols false maxV (safe v)
                let gap = max 2 (w - TextWidth.measure k - TextWidth.measure clippedV)
                k + String.replicate gap " " + clippedV

            let contextual =
                if choice.name.StartsWith("Session: ", StringComparison.Ordinal) then
                    let targetTitle = choice.name.Substring 9

                    let matched =
                        snapshot.sessions
                        |> Map.toSeq
                        |> Seq.map snd
                        |> Seq.tryFind (fun s -> SessionDisplay.snapshot s = targetTitle)

                    match matched with
                    | Some target ->
                        [ kvPreview "State" target.state.key, palette.Accent
                          kvPreview "Model" target.binding.model, palette.Muted
                          kvPreview "Workdir" target.binding.workdir, palette.Muted ]
                    | None -> [ choice.description, palette.Muted ]
                elif choice.name.StartsWith("Model: ", StringComparison.Ordinal) then
                    [ kvPreview "Current" modelLabel, palette.Accent
                      kvPreview "Effort" effortLabel, palette.Muted ]
                elif choice.name = "Goal" || choice.name = "Stop work" then
                    [ "Status · Config · Tools · Goal", palette.Muted
                      match activeGoal with
                      | Some goal -> kvPreview "Goal" (goal.state.key + " · " + goal.objective), palette.Accent
                      | None -> kvPreview "Goal" "none", palette.Muted ]
                elif choice.name = "Workspace" then
                    [ "Files · Changes", palette.Muted
                      kvPreview "Workdir" conversation.workdir, palette.Foreground ]
                elif choice.name = "Status" then
                    [ "Status · Config · Tools · Goal", palette.Muted
                      kvPreview "Session" sessionName, palette.Accent
                      match contextSummary with
                      | Some ctx -> kvPreview "Context" ctx, palette.Muted
                      | None -> () ]
                elif choice.name = "Settings" then
                    [ "Session · Global", palette.Muted
                      kvPreview "Model" (modelLabel + " · " + effortLabel), palette.Accent ]
                else
                    [ kvPreview "Session" sessionName, palette.Accent
                      kvPreview "Model" (modelLabel + " · " + effortLabel), palette.Muted
                      match contextSummary with
                      | Some ctx -> kvPreview "Context" ctx, palette.Muted
                      | None -> ()
                      if not childSessions.IsEmpty then
                          kvPreview "Subagents" (string<int> childSessions.Length), palette.SecondaryAccent ]

            [ yield trimLine choice.name, palette.Accent
              yield! unavailableLines
              if choice.description <> "" then
                  yield! wrapLine palette.Muted choice.description
              yield String.replicate (max 4 (min previewWidth 24)) "─", palette.Hairline
              for text, color in contextual do
                  yield trimLine text, color ]

    let private buildLiveRack
        (palette: TerminalPalette)
        (act: ClientAction -> unit)
        (effectiveWorkRows: int)
        (activeGoal: GoalSnapshot option)
        (references: CapturedContent list)
        (parentSessionId: string option)
        (childSessions: SessionSnapshot list)
        (rackWidth: int)
        =
        let innerW = max 8 (rackWidth - 2)
        let items = ResizeArray<Element>()

        let sectionTitle label action =
            Ui.spans
                Ellipsis
                [ [ Ui.span
                        ("◇ " + label)
                        (TerminalTheme.foreground palette.Accent
                         |> Style.withAttributes TextAttributes.Bold) ] ]
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> action ()))

        match activeGoal with
        | Some goal ->
            items.Add(sectionTitle ("Goal · " + goal.state.key) (fun () -> act (ClientAction.OpenPanel PanelKind.Goal)))

            items.Add(
                Ui.spans
                    Ellipsis
                    [ [ Ui.span
                            ("  "
                             + ClientChrome.abbreviateWithSymbols false (max 6 (innerW - 2)) (safe goal.objective))
                            (TerminalTheme.foreground palette.Foreground) ] ]
                |> Ui.fixedHeight 1
            )

            items.Add(Ui.empty |> Ui.fixedHeight 1)
        | None -> ()

        if not references.IsEmpty then
            items.Add(
                sectionTitle (sprintf "References · %d" references.Length) (fun () ->
                    act (ClientAction.OpenPanel PanelKind.References))
            )

            for reference in references |> List.truncate 4 do
                let fileName =
                    match System.IO.Path.GetFileName reference.label with
                    | null
                    | "" -> reference.label
                    | name -> name

                let seal = shortDigest reference.digest

                items.Add(
                    Ui.spans
                        Ellipsis
                        [ [ Ui.span ("  @" + safe fileName) (TerminalTheme.foreground palette.Foreground)
                            Ui.span (" · " + seal) (TerminalTheme.foreground palette.Muted) ] ]
                    |> Ui.fixedHeight 1
                    |> Ui.bind (fun bindings ->
                        bindings.Click <- Some(fun _ -> act (ClientAction.InspectReference reference.token)))
                )

            items.Add(Ui.empty |> Ui.fixedHeight 1)

        if parentSessionId.IsSome || not childSessions.IsEmpty then
            items.Add(sectionTitle "Subagents" (fun () -> act (ClientAction.OpenPanel PanelKind.Sessions)))

            match parentSessionId with
            | Some parentId ->
                items.Add(
                    Ui.spans
                        Ellipsis
                        [ [ Ui.span "  ↑ Parent Session" (TerminalTheme.foreground palette.SecondaryAccent) ] ]
                    |> Ui.fixedHeight 1
                    |> Ui.bind (fun bindings ->
                        bindings.Click <- Some(fun _ -> act (ClientAction.SelectSession parentId)))
                )
            | None -> ()

            for index = 0 to min 4 (childSessions.Length - 1) do
                let child = childSessions[index]

                let stateColor =
                    match child.state with
                    | SessionRunState.Running
                    | SessionRunState.Runnable -> palette.Accent
                    | SessionRunState.Waiting
                    | SessionRunState.Blocked -> palette.Attention
                    | _ -> palette.Muted

                let title = safe (SessionDisplay.snapshot child)

                items.Add(
                    Ui.spans
                        Ellipsis
                        [ [ Ui.span "  ● " (TerminalTheme.foreground stateColor)
                            Ui.span title (TerminalTheme.foreground palette.Foreground) ] ]
                    |> Ui.fixedHeight 1
                    |> Ui.bind (fun bindings ->
                        bindings.Click <- Some(fun _ -> act (ClientAction.SelectSession child.session)))
                )

        let topPad = if effectiveWorkRows >= 8 then 1 else 0

        Ui.vertical (List.ofSeq items)
        |> Ui.pad 1 1 topPad 0
        |> Ui.key "live.rack"
        |> Ui.fixedWidth rackWidth
        |> Ui.fillHeight

    let private buildSubagentStrip
        (palette: TerminalPalette)
        (parentSessionId: string option)
        (childSessions: SessionSnapshot list)
        =
        let spans =
            [ yield Ui.span "◇ Subagents  " (TerminalTheme.foreground palette.SecondaryAccent)
              if parentSessionId.IsSome then
                  yield Ui.span "↑Parent  " (TerminalTheme.foreground palette.Accent)
              for index = 0 to min 3 (childSessions.Length - 1) do
                  let child = childSessions[index]

                  let title =
                      ClientChrome.abbreviateWithSymbols false 16 (safe (SessionDisplay.snapshot child))

                  yield Ui.span (sprintf "%s (%s)  " title child.state.key) (TerminalTheme.foreground palette.Muted) ]

        Ui.spans Ellipsis [ spans ]
        |> Ui.pad 1 1 0 0
        |> Ui.key "subagents.strip"
        |> Ui.fixedHeight 1


    /// A prepared frame keeps its snapshot while input callbacks read the current run.
    type PreparedFrame(host: ClientRun, snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let editor = ClientComposer.editor snapshot
        let framePulse = host.PulseTick

        let fullColumns, fullLines =
            (let struct (w, h) = host.Device.Size in max 1 w, max 1 h)

        let avatarStage = host.AvatarStage(fullColumns, fullLines)

        let columns, lines =
            match avatarStage with
            | AvatarLayout.LeftStage stageCols when fullColumns > stageCols ->
                max 1 (fullColumns - stageCols), fullLines
            | AvatarLayout.TopCameo stageRows when fullLines > stageRows -> fullColumns, max 1 (fullLines - stageRows)
            | _ -> fullColumns, fullLines

        let editorKey = ClientComposer.key snapshot
        let setEditor = host.SetEditor editorKey

        let readerKey = ReaderKey.Conversation snapshot.selected

        let reader =
            snapshot.interaction.readers.TryFind readerKey
            |> Option.defaultWith (fun () -> TranscriptState())

        let setReader = host.SetReader readerKey

        let layout = ClientComposer.layout columns lines snapshot

        let bindAction bindings name callback =
            TerminalKeys.bindAction bindings name callback

        let context id =
            host.Act(ClientAction.InspectConversationItem id)

        let escape () = host.Act ClientAction.Escape

        let emptySigil =
            if
                avatarStage = AvatarLayout.Hidden
                && snapshot.panel.IsNone
                && conversation.session.IsNone
                && (host.ReaderFor readerKey).Entries.IsEmpty
            then
                Some conversation.workdir
            else
                None

        let choreo = OscilloscopeView.choreography snapshot
        let rewindScrub = RewindPanel.rewindScrub snapshot

        let spineTip =
            match ClientChrome.activity snapshot with
            | Some(_, desc) when reader.Follow ->
                let glyph = ClientChrome.pulseGlyph false framePulse

                let waveTail =
                    if host.Avatar.IsNone && columns >= 64 then
                        [ Ui.span
                              ("  " + OscilloscopeView.compactStrip false choreo framePulse)
                              (TerminalTheme.foreground host.Palette.Accent
                               |> Style.withAttributes TextAttributes.Dim) ]
                    else
                        []

                Some(
                    [ Ui.span ("  " + glyph + " ") (TerminalTheme.foreground host.Palette.Accent)
                      Ui.span desc (TerminalTheme.foreground host.Palette.Muted) ]
                    @ waveTail
                )
            | _ -> None

        let conversationWidget =
            ConversationView.elementWithChrome
                "conversation"
                host.Palette
                (fun () -> host.ReaderFor readerKey)
                setReader
                host.Copy
                (fun () -> host.Act(ClientAction.CopySelection readerKey))
                (ClientAction.ToggleDetails >> host.Act)
                (fun () ->
                    if conversation.cursor.IsSome then
                        host.Act(ClientAction.LoadHistory(conversation.cursor, None)))
                (fun target ->
                    if host.State.selected = snapshot.selected then
                        host.OpenLink target)
                (fun () -> host.Act(ClientAction.FocusRegion FocusRegion.Composer))
                (fun bindings ->
                    TerminalKeys.configureNavigation bindings
                    bindings.Remove(KeyPress.Of Key.Space)
                    bindings.Remove(KeyPress.Of Key.Escape)

                    bindAction bindings KeyActionId.ConversationSelect (fun () ->
                        setReader (
                            ((host.ReaderFor readerKey).Layout(bindings.Bounds.Width, bindings.Bounds.Height))
                                .ToggleKeyboardSelection()
                        ))

                    bindAction bindings KeyActionId.PanelDismiss escape

                    if reader.Selection.IsSome then
                        bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                            setReader ((host.ReaderFor readerKey).ClearSelection())))
                emptySigil
                spineTip
                (choreo, framePulse)
                rewindScrub
            |> Ui.inRegion FocusRegion.Conversation
            |> Ui.fill

        let interrupt () = host.Act ClientAction.HandleInterrupt

        let referenceCandidates () =
            ClientComposer.referenceCandidates host.State

        let referenceSelected () =
            ClientComposer.referenceSelected host.State

        let actReference create =
            snapshot.activePanel
            |> Option.iter (fun page -> host.Act(ClientAction.FromPage(page, [ create page ])))

        let acceptReference () =
            snapshot.activePanel
            |> Option.bind (fun page -> ClientComposer.acceptReference page host.State)
            |> Option.iter host.Act

        let submitMessage () =
            match host.State.panel with
            | Some panel when panel.name = PanelKind.Reference ->
                actReference (fun _ -> ClientAction.SearchReferences snapshot.selected)
            | panelOpt when TerminalLayout.coversConversation layout (panelOpt |> Option.map _.name) -> ()
            | _ -> host.Act ClientAction.SubmitComposer

        let suggestion disabledReason (name: string, description, run) =
            { name = name
              description = description
              disabledReason = disabledReason
              run = run }

        let retries =
            snapshot.pending
            |> Map.toList
            |> List.choose (fun (id, request) ->
                match request.request with
                | Request.Message message when request.target = snapshot.selected && ClientState.isRestored id snapshot ->
                    Some(
                        "Retry admission · "
                        + safe (
                            if message.text.Length > 60 then
                                ClientChrome.abbreviateWithSymbols false 60 message.text
                            else
                                message.text
                        ),
                        "",
                        fun () -> host.Act(ClientAction.RetryPending id)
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
                        + sprintf " · %d references" recovered.references.Length

                    [ "Restore recovered message", description, (fun () -> host.Act(ClientAction.RestoreRecovered id))
                      "Copy recovered message", description, (fun () -> host.Act(ClientAction.CopyRecovered id)) ])

        let retainedDrafts =
            snapshot.retainedNewerDrafts
            |> Map.toList
            |> List.choose (fun (id, retained) ->
                if retained.recovered.target <> snapshot.selected then
                    None
                else
                    Some(
                        "Return to newer draft",
                        safe (ClientChrome.abbreviate 40 retained.editor.Text),
                        fun () -> host.Act(ClientAction.ReturnNewerDraft id)
                    ))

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
              | _ -> () ]

        let avatarPrimaryActions, avatarSearchActions =
            match host.Avatar with
            | Some value when not value.Failed ->
                [ "Stage layout",
                  "Split · Cinema · Full",
                  (fun () ->
                      host.Act ClientAction.CloseOmniPalette
                      value.CycleStage())
                  "Render mode",
                  "Characters · Braille · Graphics",
                  (fun () ->
                      host.Act ClientAction.CloseOmniPalette
                      value.CycleMode()) ],
                [ "Avatar: Reset camera",
                  "restore default framing",
                  (fun () ->
                      host.Act ClientAction.CloseOmniPalette
                      value.ResetView())
                  "Avatar: Diagnostics",
                  "toggle FPS & renderer info",
                  (fun () ->
                      host.Act ClientAction.CloseOmniPalette
                      value.ToggleHelp()) ]
            | _ -> [], []

        let extraActions =
            [ if not snapshot.connected then
                  yield
                      "Reconnect",
                      "refresh backend state",
                      (fun () ->
                          if host.Reconnect.CurrentCount = 0 then
                              host.Reconnect.Release() |> ignore) ]
            @ avatarPrimaryActions
            @ recoveries
            @ retainedDrafts
            @ (if
                   snapshot.interaction.searchReturn
                   |> Option.exists (fun returning -> returning.target = snapshot.selected)
               then
                   [ (snapshot.interaction.searchReturn
                      |> Option.bind (fun returning ->
                          snapshot.panels.TryFind returning.pageId
                          |> Option.map (fun panel -> "Back to " + panel.name.key))
                      |> Option.defaultValue "Back"),
                     "",
                     fun () -> host.Act ClientAction.ReturnToSearch ]
               else
                   [])

        let childSessions = ClientChrome.childSessions snapshot
        let parentSessionId = ClientState.selectedSession snapshot |> Option.bind _.parent

        let sessionJumpActions =
            let currentSessionId = ClientState.selectedSession snapshot |> Option.map _.session

            snapshot.sessions
            |> Map.toList
            |> List.map snd
            |> List.filter (fun item -> Some item.session <> currentSessionId)
            |> List.sortBy (fun item ->
                let isChild = currentSessionId.IsSome && item.parent = currentSessionId
                (if isChild then 0 else 1), SessionDisplay.snapshot item)
            |> List.truncate 12
            |> List.map (fun item ->
                let shortId =
                    if item.session.Length > 8 then
                        item.session.Substring(0, 8)
                    else
                        item.session

                "Session: " + safe (SessionDisplay.snapshot item),
                item.state.key + " · #" + shortId,
                fun () -> host.Act(ClientAction.SelectSession item.session))
            |> List.map (suggestion None)

        let modelBindActions =
            snapshot.conversationDefaults
            |> Option.map _.model_choices
            |> Option.defaultValue []
            |> List.truncate 12
            |> List.map (fun modelId ->
                let active = conversation.model = Some modelId

                "Model: " + safe modelId,
                (if active then "Active" else ""),
                fun () ->
                    let latest = host.State
                    let latestConv = ClientState.conversation latest

                    if latestConv.session.IsNone then
                        host.Act(ClientAction.SetBinding(None, Some modelId, None))
                    else
                        host.Act(
                            ClientState.control
                                (fun session ->
                                    ControlRequest.Bind(
                                        session,
                                        { BindingRequest.empty with
                                            model = Some modelId }
                                    ))
                                latest
                        ))
            |> List.map (
                suggestion (
                    if not snapshot.connected && conversation.session.IsSome then
                        Some "Reconnect before changing Session binding"
                    else
                        None
                )
            )

        let allRegistryChoices =
            ClientCommands.forState snapshot
            |> List.filter (fun command ->
                match command.action with
                | ClientAction.SetShellMode shell -> shell <> conversation.shellMode
                | _ -> true)
            |> List.map (fun command ->
                { name = command.name
                  description = command.purpose
                  disabledReason = CommandAvailability.reason snapshot command.action
                  run =
                    fun () ->
                        match command.action with
                        | ClientAction.NewSession _ -> host.Act(ClientAction.NewSession(Guid.NewGuid().ToString("N")))
                        | action -> host.Act action })

        let rootTopLevelNames =
            Set.ofList
                [ "New session"
                  "Sessions"
                  "Settings"
                  "Workspace"
                  "Goal"
                  "Status"
                  "Search"
                  "Shell"
                  "Message"
                  "Quit" ]

        let rootCommandChoices =
            (contextualActions |> List.map (suggestion None))
            @ retries
            @ (allRegistryChoices
               |> List.filter (fun choice -> rootTopLevelNames.Contains choice.name))
            @ (extraActions |> List.map (suggestion None))

        let allCommandChoices =
            (contextualActions |> List.map (suggestion None))
            @ retries
            @ allRegistryChoices
            @ (extraActions |> List.map (suggestion None))
            @ (avatarSearchActions |> List.map (suggestion None))
            @ sessionJumpActions
            @ modelBindActions

        let choicesForQuery (query: string) =
            if String.IsNullOrWhiteSpace query then
                rootCommandChoices
            else
                allCommandChoices

        let slashCompletionFor (state: ClientSnapshot) =
            let conv = ClientState.conversation state
            let ed = ClientComposer.editor state

            if
                conv.shellMode
                || ClientComposer.omniPaletteVisible state
                || not (ed.Text.StartsWith("/", StringComparison.Ordinal))
                || state.interaction.slashDismissed = Some ed.Text
                || (state.panel |> Option.exists (fun p -> p.name = PanelKind.Reference))
                || state.focusOrigin.region <> FocusRegion.Composer
            then
                None
            else
                let after = ed.Text.Substring 1

                if after.Contains '\n' || after.Contains '/' then
                    None
                else
                    let choices =
                        choicesForQuery after
                        |> List.filter (fun choice -> choice.disabledReason.IsNone)

                    if
                        after = ""
                        || not (after |> Seq.exists Char.IsWhiteSpace)
                        || not (CommandCompletion.FilterChoices(after, choices) |> Array.isEmpty)
                    then
                        let comp = CommandCompletion().UpdateQuery(after, choices)
                        let len = comp.Matches.Length

                        let adjusted =
                            if len > 0 then
                                comp.Select(((state.interaction.slashIndex % len) + len) % len)
                            else
                                comp

                        Some adjusted
                    else
                        None

        let acceptSlash (choiceOpt: CommandSuggestion option) =
            match choiceOpt with
            | Some({ disabledReason = Some reason }) ->
                setEditor (TextEditor())
                host.Act(ClientAction.Notice reason)
            | Some selectedChoice ->
                setEditor (TextEditor())
                selectedChoice.run ()
            | None -> host.Act(ClientAction.Notice "No matching command. Press Esc to send literal text.")

        let submit () =
            match slashCompletionFor host.State with
            | Some slashComp -> acceptSlash slashComp.Selected
            | None ->
                if
                    host.State.panel
                    |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                then
                    if ClientState.hasPendingCapture host.State.selected host.State then
                        actReference (fun _ -> ClientAction.Progress "Attaching reference…")
                    elif (referenceCandidates ()).IsEmpty then
                        actReference (fun _ -> ClientAction.SearchReferences snapshot.selected)
                    else
                        acceptReference ()
                else
                    submitMessage ()

        let copyEditorSelection () =
            let current = host.CurrentEditor()

            if current.HasSelection then
                host.Copy current.SelectedText

        let configureComposer (bindings: Bindings) =
            let composerDismiss () =
                if (slashCompletionFor host.State).IsSome then
                    let text = (host.CurrentEditor()).Text

                    if text = "/" then
                        setEditor (TextEditor "")
                    else
                        host.Act(ClientAction.DismissSlash text)
                else
                    escape ()

            configureEditing
                editor
                setEditor
                interrupt
                (fun () ->
                    if editor.Length = 0 && host.State.panel.IsNone then
                        host.Act ClientAction.ExitEmptyComposer
                    else
                        setEditor (editor.DeleteForward()))
                composerDismiss
                bindings

            let backspace = bindings.TryFind(KeyPress.Of Key.Backspace)

            bindings.Bind(
                KeyPress.Of Key.Backspace,
                fun () ->
                    if
                        (ClientState.conversation host.State).shellMode
                        && (host.CurrentEditor()).Length = 0
                    then
                        host.Act(ClientAction.SetShellMode false)
                    else
                        backspace |> Option.iter (fun action -> action ())
            )

            for key, direction in [ Key.Up, 1; Key.Down, -1 ] do
                let original = bindings.TryFind(KeyPress.Of key)

                bindings.Bind(
                    KeyPress.Of key,
                    fun () ->
                        if (slashCompletionFor host.State).IsSome then
                            host.Act(ClientAction.MoveSlash(if key = Key.Up then -1 else 1))
                        elif
                            host.State.panel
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

                                actReference (fun page ->
                                    ClientAction.UpdatePanel(
                                        PanelOwner.Page(page),
                                        PanelAction.SelectList(
                                            { panel = PanelKind.Reference
                                              slot = PanelListSlot.Completion },
                                            candidates[next].path
                                        )
                                    ))
                        elif not (host.BrowseInput direction) then
                            original |> Option.iter (fun action -> action ())
                )

            let tab = bindings.TryFind(KeyPress.Of Key.Tab)

            bindings.Bind(
                KeyPress.Of Key.Tab,
                fun () ->
                    match slashCompletionFor host.State with
                    | Some slashComp ->
                        match slashComp.Selected with
                        | Some choice ->
                            let completed = "/" + choice.name

                            if (host.CurrentEditor()).Text <> completed then
                                setEditor ((TextEditor completed).MoveDocumentEnd())
                            else
                                acceptSlash (Some choice)
                        | None -> ()
                    | None ->
                        if
                            host.State.panel
                            |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                        then
                            acceptReference ()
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
                    match host.State.panel with
                    | Some panel when panel.name = PanelKind.Reference ->
                        host.SetCurrentEditor((host.CurrentEditor()).Insert part)
                    | panelOpt when TerminalLayout.coversConversation layout (panelOpt |> Option.map _.name) -> ()
                    | _ -> host.Act(ClientAction.InsertComposerText part)

                    true)

            bindings.TextBatchBoundary <-
                Some(fun part ->
                    part = "/"
                    || part = "!"
                    || part = "@"
                    || (host.State.panel
                        |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                        && (part |> Seq.exists Char.IsWhiteSpace)))

            bindings.TextBatch <-
                Some(fun text ->
                    match host.State.panel with
                    | Some panel when panel.name = PanelKind.Reference ->
                        host.SetCurrentEditor((host.CurrentEditor()).Insert text)
                    | panelOpt when TerminalLayout.coversConversation layout (panelOpt |> Option.map _.name) -> ()
                    | _ -> host.SetCurrentEditor((host.CurrentEditor()).Insert text))

            let pasteIntoComposer (pasted: string) =
                if pasted.Length > 262144 then
                    host.Act(
                        ClientAction.Notice
                            "Paste exceeds 262,144 characters. Nothing was inserted; add a file reference or paste a smaller excerpt."
                    )
                else
                    if
                        host.State.panel
                        |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                    then
                        host.Act ClientAction.ClosePanel

                    let inserted =
                        (host.CurrentEditor()).Insert(pasted.Replace("\r\n", "\n").Replace("\r", "\n"))

                    if inserted.Text.StartsWith("/", StringComparison.Ordinal) then
                        host.Act(ClientAction.DismissSlash inserted.Text)

                    host.SetCurrentEditor inserted

            bindings.Paste <-
                Some(fun pasted ->
                    pasteIntoComposer pasted
                    true)

            bindAction bindings KeyActionId.ComposerSend submit

        let editorWidget =
            Ui.editor
                { Editor = editor
                  OnChange = setEditor
                  Prompt =
                    if conversation.shellMode then "┃! "
                    elif ClientComposer.executionActive snapshot then "┃· "
                    else "┃ "
                  PromptStyle =
                    TerminalTheme.foreground (
                        if conversation.shellMode then
                            host.Palette.Attention
                        elif ClientComposer.focused snapshot then
                            host.Palette.Accent
                        else
                            host.Palette.Foreground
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
            |> Ui.composerKey ComposerControl.Editor
            |> Ui.bind configureComposer

        let currentOmni () =
            match host.State.interaction.omniPalette with
            | Some state -> state
            | None ->
                { editor = TextEditor()
                  completion = CommandCompletion() }

        let omniActive = ClientComposer.omniPaletteVisible snapshot

        let frameOmniCompletion =
            snapshot.interaction.omniPalette
            |> Option.map (fun palette ->
                palette.completion.UpdateQuery(palette.editor.Text, choicesForQuery palette.editor.Text))

        let frameSlashCompletion = slashCompletionFor snapshot

        let effectiveWorkRows = max 1 layout.workRows

        let dockedGateRows =
            match snapshot.panel with
            | Some panel when panel.name = PanelKind.Rename || panel.name = PanelKind.Close -> min 7 effectiveWorkRows
            | _ when effectiveWorkRows >= 12 -> min 12 (max 7 (effectiveWorkRows * 45 / 100))
            | _ -> effectiveWorkRows

        let drawerPanel =
            layout.drawerColumns
            |> Option.bind (fun _ ->
                match snapshot.panel, snapshot.activePanel with
                | Some panel, Some pageId when TerminalLayout.isRightDrawer panel.name -> Some(pageId, panel)
                | _ -> None)

        let narrowDrawerSheet =
            match snapshot.panel, snapshot.activePanel with
            | Some panel, Some pageId when TerminalLayout.isRightDrawer panel.name && drawerPanel.IsNone ->
                Some(pageId, panel)
            | _ -> None

        let bottomSheetPanel =
            match snapshot.panel, snapshot.activePanel with
            | Some panel, Some pageId when TerminalLayout.isBottomSheet panel.name -> Some(pageId, panel)
            | _ -> None

        let sheetRows = max 1 (lines - layout.headerRows)
        let bottomSheetInnerWidth = min (max 1 (columns - 2)) 74
        let bottomSheetTopPad = if sheetRows >= 18 then 1 else 0

        let panelWidget (pageId: int64) (panel: ClientPanel) =
            let width =
                match drawerPanel, layout.drawerColumns with
                | Some(_, active), Some drawerWidth when active.name = panel.name -> max 1 (drawerWidth - 2)
                | _ ->
                    match TerminalLayout.panelSurface panel.name with
                    | PanelSurface.DockedGate -> columns
                    | PanelSurface.BottomSheet -> bottomSheetInnerWidth
                    | PanelSurface.ReferencePopup -> max 1 (columns - 6)
                    | PanelSurface.RightDrawer -> max 1 (columns - 2)

            let height =
                match drawerPanel, layout.drawerColumns with
                | Some(_, active), Some _ when active.name = panel.name -> effectiveWorkRows
                | _ ->
                    match TerminalLayout.panelSurface panel.name with
                    | PanelSurface.DockedGate -> dockedGateRows
                    | PanelSurface.BottomSheet -> max 1 (sheetRows - bottomSheetTopPad)
                    | PanelSurface.ReferencePopup -> max 1 (min 18 effectiveWorkRows - 2)
                    | PanelSurface.RightDrawer -> sheetRows

            (host.Panels())
                .Render(
                    snapshot,
                    panel = panel,
                    pageId = pageId,
                    prepareReader = host.PrepareReader,
                    width = width,
                    height = height,
                    unread = snapshot.interaction.unreadConversations.Contains snapshot.selected
                )

        let activeGoal = ClientState.selectedSession snapshot |> Option.bind _.goal

        let hasRackSignals =
            activeGoal.IsSome
            || not conversation.references.IsEmpty
            || not childSessions.IsEmpty
            || parentSessionId.IsSome

        let liveRackVisible =
            snapshot.panel.IsNone
            && columns >= 116
            && effectiveWorkRows >= 8
            && hasRackSignals

        let subagentStripVisible =
            not liveRackVisible
            && (not childSessions.IsEmpty || parentSessionId.IsSome)
            && effectiveWorkRows >= 8
            && not (TerminalLayout.coversConversation layout (snapshot.panel |> Option.map _.name))

        let conversationView =
            let padding = if effectiveWorkRows >= 8 then 1 else 0
            let padded = Ui.pad 1 1 padding padding conversationWidget |> Ui.fill

            let withRack =
                if liveRackVisible then
                    let rack =
                        buildLiveRack
                            host.Palette
                            host.Act
                            effectiveWorkRows
                            activeGoal
                            conversation.references
                            parentSessionId
                            childSessions
                            28

                    Ui.horizontal [ padded |> Ui.fillWidth; rack ] |> Ui.fill
                else
                    padded

            if subagentStripVisible then
                Ui.vertical
                    [ buildSubagentStrip host.Palette parentSessionId childSessions
                      withRack |> Ui.fill ]
                |> Ui.fill
            else
                withRack

        let renderPanel (region: FocusRegion) scrolling (pageId: int64) (panel: ClientPanel) =
            let content = panelWidget pageId panel

            let content =
                if scrolling && not (TerminalPanels.IsSelfScrolling panel.name) then
                    Ui.scroll content
                    |> Ui.key (region.key + ":scroll")
                    |> Ui.fill
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureNavigation bindings
                        bindAction bindings KeyActionId.PanelDismiss escape)
                else
                    content.Fill()

            Ui.vertical [ content ]
            |> Ui.inRegion region
            |> Ui.fill
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindAction bindings KeyActionId.PanelDismiss escape)

        let content =
            match snapshot.panel, snapshot.activePanel with
            | Some gatePanel, Some activePageId when TerminalLayout.isDockedGate gatePanel.name ->
                if effectiveWorkRows >= 10 then
                    let dividerColor =
                        if gatePanel.name = PanelKind.Question then
                            let isApproval =
                                match gatePanel.data with
                                | Some(ClientPanelData.Question q) ->
                                    (ClientState.userApprovalCall q.id snapshot).IsSome
                                | _ -> false

                            if isApproval then
                                host.Palette.SecondaryAccent
                            else
                                host.Palette.Attention
                        else
                            host.Palette.Hairline

                    let divider =
                        Ui.spans
                            Clip
                            [ [ Ui.span (String.replicate (max 1 columns) "─") (TerminalTheme.foreground dividerColor) ] ]
                        |> Ui.fixedHeight 1

                    Ui.vertical
                        [ conversationView |> Ui.fill
                          divider
                          Ui.pad 1 1 0 0 (renderPanel FocusRegion.Panel true activePageId gatePanel)
                          |> Ui.fixedHeight dockedGateRows ]
                    |> Ui.fill
                else
                    renderPanel FocusRegion.Panel true activePageId gatePanel
            | _ ->
                match drawerPanel, layout.drawerColumns with
                | Some(activePageId, active), Some drawerWidth ->
                    let separator = TerminalTheme.foreground host.Palette.Hairline

                    let divider =
                        Ui.styled separator (String.replicate (max 1 effectiveWorkRows) "│\n")
                        |> Ui.fixedWidth 1
                        |> Ui.fillHeight

                    let scrolling =
                        not (TerminalLayout.isBrowser active.name) && active.name <> PanelKind.Reader

                    let drawerBody =
                        Ui.vertical [ renderPanel FocusRegion.Panel scrolling activePageId active |> Ui.fill ]
                        |> Ui.pad 1 1 0 0
                        |> Ui.fixedWidth drawerWidth

                    Ui.horizontal [ conversationView |> Ui.fillWidth; divider; drawerBody ]
                    |> Ui.fill
                | _ ->
                    match bottomSheetPanel with
                    | Some(activePageId, active) ->
                        let scrolling =
                            active.name = PanelKind.Sessions
                            || (not (TerminalLayout.isBrowser active.name) && active.name <> PanelKind.Reader)

                        let sidePad = max 1 ((columns - bottomSheetInnerWidth) / 2)

                        renderPanel FocusRegion.Panel scrolling activePageId active
                        |> Ui.pad sidePad sidePad bottomSheetTopPad 0
                        |> Ui.key "inspector.sheet"
                        |> Ui.fill
                    | None ->
                        match narrowDrawerSheet with
                        | Some(activePageId, active) ->
                            let scrolling =
                                not (TerminalLayout.isBrowser active.name) && active.name <> PanelKind.Reader

                            Ui.vertical [ renderPanel FocusRegion.Panel scrolling activePageId active |> Ui.fill ]
                            |> Ui.pad 1 1 0 0
                            |> Ui.key "inspector.sheet"
                            |> Ui.fill
                        | None -> conversationView

        let screen =
            ClientBottomPane.render
                host.Palette
                columns
                layout
                snapshot
                reader
                framePulse
                content
                editorWidget
                { dispatch = host.Act
                  reconnect =
                    (fun () ->
                        if host.Reconnect.CurrentCount = 0 then
                            host.Reconnect.Release() |> ignore)
                  exitShell = (fun () -> host.Act(ClientAction.SetShellMode false))
                  jumpToLatest = (fun () -> host.Act ClientAction.JumpToLatest) }

        let tooSmall =
            columns < (if conversation.shellMode then 28 else 20)
            || lines < layout.minimumRows

        let acceptOmni (choice: CommandSuggestion option) =
            match choice with
            | Some({ disabledReason = Some reason }) ->
                host.Act ClientAction.CloseOmniPalette
                host.Act(ClientAction.Notice reason)
            | Some selectedChoice ->
                host.Act ClientAction.CloseOmniPalette
                selectedChoice.run ()
            | None -> ()

        let moveOmni delta =
            let active = currentOmni ()

            let updated =
                active.completion.UpdateQuery(active.editor.Text, choicesForQuery active.editor.Text).Move delta

            host.Act(ClientAction.SetOmniPalette { active with completion = updated })

        let renderCommandCard
            (paletteEditorOpt: TextEditor option)
            (activeCompletion: CommandCompletion)
            (onAccept: CommandSuggestion option -> unit)
            (onMove: int -> unit)
            =
            let isRootModal = paletteEditorOpt.IsSome
            let boundCols = if isRootModal then fullColumns else columns
            let boundLines = if isRootModal then fullLines else lines
            let count = activeCompletion.Matches.Length
            let cardWidth = max 28 (min (boundCols - 4) 88)
            let innerWidth = max 12 (cardWidth - 4)
            let dualPane = boundCols >= 76 && innerWidth >= 68
            let chromeRows = if isRootModal then 5 else 4

            let visibleRows =
                max 1 (min (max 5 (boundLines - 8)) (min 10 (max (if dualPane then 7 else 1) count)))

            let height = min (max (chromeRows + 1) (boundLines - 2)) (visibleRows + chromeRows)
            let listRows = max 1 (height - chromeRows)
            let first = max 0 (activeCompletion.Index - listRows + 1)

            let left = max 0 ((boundCols - cardWidth) / 2)

            let top =
                if isRootModal then
                    max 0 ((boundLines - height) / 2)
                else
                    max layout.headerRows (layout.headerRows + layout.workRows - height)

            let drawResults (painter: Painter) =
                for y = 0 to painter.Height - 1 do
                    let index = first + y
                    let selected = index = activeCompletion.Index && count > 0

                    let fg =
                        if selected then
                            if host.Palette.Accent <> Color.Default then
                                host.Palette.Accent
                            else
                                host.Palette.SelectedText
                        else
                            host.Palette.Foreground

                    let style =
                        { Style.Default with
                            Foreground = fg
                            Background = Color.Default
                            Attributes =
                                if selected then
                                    TextAttributes.Bold ||| TextAttributes.Reverse
                                else
                                    TextAttributes.None }

                    painter.Fill(0, y, painter.Width, 1, style)

                    if count = 0 && y = 0 then
                        painter.Write(0, y, "  No matching commands", style) |> ignore
                    elif index < count then
                        let choice = activeCompletion.Matches[index]
                        let marker = if selected then "▍ " else "  "

                        if dualPane then
                            let badge = categoryTag choice
                            let badgeWidth = TextWidth.measure badge
                            let fullTitle = marker + safe choice.name

                            let showBadge =
                                painter.Width >= badgeWidth + 10
                                && TextWidth.measure fullTitle <= painter.Width - badgeWidth - 2

                            let nameBudget =
                                if showBadge then
                                    max 8 (painter.Width - badgeWidth - 2)
                                else
                                    max 8 painter.Width

                            let nameText = ClientChrome.abbreviateWithSymbols false nameBudget fullTitle

                            let nameStyle =
                                if not selected && choice.disabledReason.IsSome then
                                    { style with
                                        Foreground = host.Palette.Muted }
                                else
                                    style

                            painter.Write(0, y, nameText, nameStyle) |> ignore

                            if showBadge then
                                let badgeColor =
                                    if selected then
                                        if host.Palette.SecondaryAccent <> Color.Default then
                                            host.Palette.SecondaryAccent
                                        else
                                            host.Palette.SelectedText
                                    elif choice.disabledReason.IsSome then
                                        host.Palette.Attention
                                    else
                                        match badge with
                                        | "Config"
                                        | "Agent" -> host.Palette.Accent
                                        | "Session" when host.Palette.Function <> Color.Default -> host.Palette.Function
                                        | _ -> host.Palette.Muted

                                let badgeStyle =
                                    { style with
                                        Foreground = badgeColor
                                        Attributes =
                                            if selected then
                                                TextAttributes.Bold
                                            else
                                                style.Attributes &&& ~~~TextAttributes.Bold }

                                painter.Write(painter.Width - badgeWidth - 1, y, badge, badgeStyle) |> ignore
                        else
                            let description =
                                match choice.disabledReason with
                                | Some reason -> "Unavailable: " + reason
                                | None -> choice.description

                            let leftText = marker + safe choice.name

                            if description = "" || painter.Width < TextWidth.measure leftText + 12 then
                                let lineText =
                                    ClientChrome.abbreviateWithSymbols false (max 8 painter.Width) leftText

                                painter.Write(0, y, lineText, style) |> ignore
                            else
                                let descBudget = max 8 (painter.Width - TextWidth.measure leftText - 3)

                                let rightText =
                                    ClientChrome.abbreviateWithSymbols false descBudget (safe description)

                                let gap =
                                    max 2 (painter.Width - TextWidth.measure leftText - TextWidth.measure rightText)

                                let descColor =
                                    if choice.disabledReason.IsSome then
                                        host.Palette.Attention
                                    else
                                        host.Palette.Muted

                                let x1 = painter.Write(0, y, leftText, style)
                                let x2 = painter.Write(x1, y, String.replicate gap " ", style)

                                painter.Write(
                                    x2,
                                    y,
                                    rightText,
                                    { style with
                                        Foreground = descColor
                                        Attributes = style.Attributes &&& ~~~TextAttributes.Bold }
                                )
                                |> ignore

            let headerBarOpt =
                paletteEditorOpt
                |> Option.map (fun paletteEditor ->
                    let setPaletteEditor nextEditor =
                        let active = currentOmni ()

                        host.Act(
                            ClientAction.SetOmniPalette
                                { editor = nextEditor
                                  completion =
                                    active.completion.UpdateQuery(nextEditor.Text, choicesForQuery nextEditor.Text) }
                        )

                    Ui.editor
                        { Editor = paletteEditor
                          OnChange = setPaletteEditor
                          Prompt = "◇ "
                          PromptStyle =
                            TerminalTheme.foreground host.Palette.Accent
                            |> Style.withAttributes TextAttributes.Bold
                          Placeholder = "Search…"
                          Wrap = false
                          Multiline = false
                          MaximumRows = 1 }
                    |> Ui.key OmniControl.Editor.key
                    |> Ui.inRegion FocusRegion.Omni
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureEditing
                            paletteEditor
                            setPaletteEditor
                            (fun () -> host.Act ClientAction.CloseOmniPalette)
                            ignore
                            (fun () -> host.Act ClientAction.CloseOmniPalette)
                            bindings

                        TerminalKeys.configureEditorAccept
                            (fun () ->
                                let active = currentOmni ()

                                let chosen =
                                    active.completion
                                        .UpdateQuery(active.editor.Text, choicesForQuery active.editor.Text)
                                        .Selected

                                onAccept chosen)
                            bindings

                        bindings.Bind(KeyPress.Of Key.Up, fun () -> onMove -1)
                        bindings.Bind(KeyPress.Of Key.Down, fun () -> onMove 1)
                        bindAction bindings KeyActionId.OmniPalette (fun () -> host.Act ClientAction.CloseOmniPalette))
                    |> Ui.fixedHeight 1)

            let divider =
                Ui.spans
                    Clip
                    [ [ Ui.span (String.replicate innerWidth "─") (TerminalTheme.foreground host.Palette.Hairline) ] ]
                |> Ui.fixedHeight 1

            let resultsCanvas =
                Ui.canvas
                    { Draw = drawResults
                      Measure = fun _ -> listRows
                      Focusable = false }
                |> Ui.fixedHeight listRows
                |> Ui.bind (fun bindings ->
                    bindings.Click <-
                        Some(fun args ->
                            let row = args.LocalRow

                            if row >= 0 && row < listRows && first + row < count then
                                let selectedChoice = (activeCompletion.Select(first + row)).Selected
                                onAccept selectedChoice)

                    bindings.Wheel <- Some(fun delta _ -> onMove (if delta < 0 then -1 else 1)))

            let bodyArea =
                if dualPane then
                    let leftWidth = max 36 (innerWidth * 58 / 100)
                    let rightWidth = max 18 (innerWidth - leftWidth - 3)

                    let previewRows =
                        omniPreviewLines
                            host.Palette
                            snapshot
                            conversation
                            activeGoal
                            childSessions
                            activeCompletion.Selected
                            rightWidth

                    let vSep =
                        Ui.styled (TerminalTheme.foreground host.Palette.Hairline) (String.replicate listRows " │ \n")
                        |> Ui.fixedWidth 3
                        |> Ui.fixedHeight listRows

                    let previewCanvas =
                        Ui.canvas
                            { Draw =
                                fun painter ->
                                    painter.Fill(
                                        0,
                                        0,
                                        painter.Width,
                                        painter.Height,
                                        { Style.Default with
                                            Background = Color.Default }
                                    )

                                    for idx = 0 to min (painter.Height - 1) (previewRows.Length - 1) do
                                        let lineText, fg = previewRows[idx]
                                        let attrs = if idx = 0 then TextAttributes.Bold else TextAttributes.None

                                        painter.Write(
                                            0,
                                            idx,
                                            lineText,
                                            { Style.Default with
                                                Foreground = fg
                                                Background = Color.Default
                                                Attributes = attrs }
                                        )
                                        |> ignore
                              Measure = fun _ -> listRows
                              Focusable = false }
                        |> Ui.key OmniControl.Preview.key
                        |> Ui.fixedWidth rightWidth
                        |> Ui.fixedHeight listRows

                    Ui.horizontal [ resultsCanvas |> Ui.fixedWidth leftWidth; vSep; previewCanvas ]
                    |> Ui.fixedHeight listRows
                else
                    resultsCanvas

            let footerHint =
                let hintText, hintColor =
                    match activeCompletion.Selected with
                    | Some({ disabledReason = Some reason } as choice) ->
                        ClientChrome.abbreviateWithSymbols
                            false
                            (max 12 innerWidth)
                            (safe (choice.name + " — Unavailable: " + reason)),
                        host.Palette.Attention
                    | _ -> "Enter run · Esc close", host.Palette.Muted

                Ui.spans Clip [ [ Ui.span hintText (TerminalTheme.foreground hintColor) ] ]
                |> Ui.fixedHeight 1

            let cardRows =
                match headerBarOpt with
                | Some headerBar -> [ headerBar; divider; bodyArea; footerHint ]
                | None -> [ bodyArea; divider; footerHint ]

            let card =
                Ui.vertical cardRows
                |> Ui.pad 1 1 0 0
                |> Ui.border
                    { Style = TerminalTheme.foreground host.Palette.Hairline
                      FocusedStyle = None
                      Title = "" }
                |> Ui.paint
                    { Style.Default with
                        Background = Color.Default }
                |> Ui.key OmniControl.Card.key
                |> Ui.fixedWidth cardWidth
                |> Ui.fixedHeight height

            Ui.placed left top card

        let conversationLayers =
            if tooSmall then
                [ Ui.layer (Ui.wrapped "Resize terminal to continue." |> Ui.fill) ]
            elif omniActive then
                [ Ui.layer screen ]
            else
                match (if lines >= 6 then frameSlashCompletion else None) with
                | Some slashComp ->
                    [ Ui.layer screen
                      Ui.layer (
                          renderCommandCard None slashComp acceptSlash (fun delta ->
                              host.Act(ClientAction.MoveSlash delta))
                      ) ]
                | None ->
                    match snapshot.panel, snapshot.activePanel with
                    | Some panel, Some activePageId when
                        TerminalLayout.panelSurface panel.name = PanelSurface.ReferencePopup
                        ->
                        let popup = panelWidget activePageId panel

                        let height = min (max 1 layout.workRows) (UiMeasure.height popup (columns - 2) + 2)
                        let top = max layout.headerRows (layout.headerRows + layout.workRows - height)

                        [ Ui.layer screen
                          Ui.layer (
                              Ui.placed
                                  1
                                  top
                                  (Ui.paint
                                      { Style.Default with
                                          Background = Color.Default }
                                      popup
                                   |> Ui.fixedWidth (max 1 (columns - 2))
                                   |> Ui.fixedHeight height)
                          ) ]
                    | _ -> [ Ui.layer screen ]


        member _.Render() =
            let focusComposer () =
                host.Act(ClientAction.FocusRegion FocusRegion.Composer)

            let typeToChat (text: string) =
                host.Avatar
                |> Option.iter (fun v ->
                    if v.StageMode = Galatea.Avatar.AvatarStageMode.Full then
                        v.OpenFullComposer())

                focusComposer ()

                for struct (start, len) in TextWidth.clusters text do
                    let part = text.Substring(start, len)

                    match host.State.panel with
                    | Some panel when panel.name = PanelKind.Reference ->
                        host.SetCurrentEditor((host.CurrentEditor()).Insert part)
                    | _ -> host.Act(ClientAction.InsertComposerText part)

            let pasteToChat (pasted: string) =
                host.Avatar
                |> Option.iter (fun v ->
                    if v.StageMode = Galatea.Avatar.AvatarStageMode.Full then
                        v.OpenFullComposer())

                focusComposer ()

                if pasted.Length > 262144 then
                    host.Act(
                        ClientAction.Notice
                            "Paste exceeds 262,144 characters. Nothing was inserted; add a file reference or paste a smaller excerpt."
                    )
                else
                    if
                        host.State.panel
                        |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                    then
                        host.Act ClientAction.ClosePanel

                    let inserted =
                        (host.CurrentEditor()).Insert(pasted.Replace("\r\n", "\n").Replace("\r", "\n"))

                    if inserted.Text.StartsWith("/", StringComparison.Ordinal) then
                        host.Act(ClientAction.DismissSlash inserted.Text)

                    host.SetCurrentEditor inserted

            let fullStageSubtitle () =
                let latestAssistantLine () =
                    (host.ReaderFor readerKey).Entries
                    |> List.tryFindBack (fun entry ->
                        entry.kind = TranscriptKind.AssistantMessage
                        && not (String.IsNullOrWhiteSpace entry.text))
                    |> Option.bind (fun entry ->
                        entry.text.Split('\n')
                        |> Array.map _.Trim()
                        |> Array.tryFindBack (fun line -> line <> ""))

                match ClientChrome.activity snapshot with
                | Some(_, desc) ->
                    match latestAssistantLine () with
                    | Some line when
                        (host.ReaderFor readerKey).Entries
                        |> List.tryLast
                        |> Option.exists (fun e ->
                            e.kind = TranscriptKind.AssistantMessage && e.state = ItemState.Streaming)
                        ->
                        Some(safe line, true)
                    | _ -> Some(safe desc, false)
                | None -> latestAssistantLine () |> Option.map (fun line -> safe line, true)

            let baseViewport =
                Ui.layers conversationLayers
                |> fun content ->
                    match host.Avatar, avatarStage with
                    | Some value, AvatarLayout.FullStage ->
                        value.RenderStage(
                            fullColumns,
                            fullLines,
                            host.Palette,
                            isFullStage = true,
                            ?fullStageSubtitle = fullStageSubtitle (),
                            onFocusComposer = focusComposer,
                            onTypeToChat = typeToChat,
                            onPasteToChat = pasteToChat
                        )
                    | Some value, AvatarLayout.LeftStage stageCols when fullColumns > stageCols ->
                        Ui.horizontal
                            [ value.RenderStage(
                                  stageCols,
                                  fullLines,
                                  host.Palette,
                                  onFocusComposer = focusComposer,
                                  onTypeToChat = typeToChat,
                                  onPasteToChat = pasteToChat
                              )
                              content |> Ui.fill ]
                    | Some value, AvatarLayout.TopCameo stageRows when stageRows > 0 && fullLines > stageRows ->
                        Ui.vertical
                            [ value.RenderStage(
                                  fullColumns,
                                  stageRows,
                                  host.Palette,
                                  onFocusComposer = focusComposer,
                                  onTypeToChat = typeToChat,
                                  onPasteToChat = pasteToChat
                              )
                              content |> Ui.fill ]
                    | _ -> content

            let rootLayers =
                match
                    (if not tooSmall && omniActive && fullLines >= 6 then
                         frameOmniCompletion
                     else
                         None)
                with
                | Some omniComp ->
                    let paletteEditor = currentOmni().editor

                    [ Ui.layer baseViewport
                      Ui.scrimModal
                          (Some(fun () -> host.Act ClientAction.CloseOmniPalette))
                          (renderCommandCard (Some paletteEditor) omniComp acceptOmni moveOmni) ]
                | None -> [ Ui.layer baseViewport ]

            Ui.layers rootLayers
            |> Ui.paint
                { Style.Default with
                    Background = host.Palette.Background }
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings

                bindAction bindings KeyActionId.OmniPalette (fun () ->
                    if ClientComposer.omniPaletteVisible host.State then
                        host.Act ClientAction.CloseOmniPalette
                    else
                        host.Act ClientAction.OpenOmniPalette)

                bindAction bindings KeyActionId.PanelDismiss escape

                bindAction bindings KeyActionId.ComposerInterrupt (fun () -> host.Act ClientAction.DismissOrInterrupt))
