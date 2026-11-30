namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type FooterAction =
    | Details
    | Reconnect
    | Status
    | Question

[<RequireQualifiedAccess>]
type FooterTone =
    | Quiet
    | Progress
    | Confirmation
    | Attention

type ComposerFooter =
    { context: string
      hintParts: string list
      workspace: bool
      noticeTone: FooterTone
      action: FooterAction option }

    member this.hints = String.concat " · " this.hintParts

/// Pure bottom-pane policy and composition. The host supplies actions, never resources.
module ClientBottomPane =
    let private singleLine = ClientChrome.singleLine

    let private permissionLabel (state: ClientSnapshot) =
        if state.activeChannel.IsNone && not (ClientState.shellMode state) then
            ClientChrome.permissionLabel state
        else
            match ClientState.permissionMode None state with
            | SessionPermissionMode.Bypass -> "bypass permissions"
            | mode -> mode.key

    let private fitHints columns parts =
        (([], 0), parts)
        ||> List.fold (fun (fitted, used) part ->
            let width = TextWidth.measure part + (if used = 0 then 0 else 3)

            if used + width <= max 0 columns then
                part :: fitted, used + width
            else
                fitted, used)
        |> fst
        |> List.rev

    let supporting columns (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let editor = ClientState.composerEditor state
        let shell = ClientState.shellMode state

        let typing =
            editor.Length > 0 || (not shell && not conversation.attachments.IsEmpty)

        let problem =
            state.feedback.current
            |> Option.bind state.feedback.conditions.TryFind
            |> Option.exists (fun condition -> not condition.dismissed)

        let question =
            ClientState.hasQuestions state
            && not (
                state.panel
                |> Option.exists (fun panel -> TerminalLayout.isDockedGate panel.name)
            )

        let notice =
            if state.interaction.backtrackPrimed && ClientState.canBacktrack state then
                None
            elif state.interaction.exiting then
                state.feedback.transient |> Option.orElse state.notice
            else
                state.notice

        let context, tone, action, workspace =
            match notice with
            | Some notice ->
                singleLine notice,
                (if state.interaction.exiting then
                     FooterTone.Quiet
                 elif
                     problem
                     || (state.feedback.progress
                         |> Option.exists (fun progress -> progress.severity = NoticeSeverity.Attention))
                 then
                     FooterTone.Attention
                 elif
                     state.feedback.progress
                     |> Option.exists (fun progress -> progress.severity = NoticeSeverity.InProgress)
                 then
                     FooterTone.Progress
                 else
                     FooterTone.Confirmation),
                (if state.interaction.exiting then
                     None
                 elif
                     problem
                     || (state.feedback.progress
                         |> Option.exists (fun progress -> progress.severity = NoticeSeverity.Attention))
                     || (state.feedback.progress |> Option.exists _.details)
                 then
                     Some FooterAction.Details
                 elif question then
                     Some FooterAction.Question
                 else
                     None),
                false
            | None when not shell && not state.connected ->
                "Offline", FooterTone.Attention, Some FooterAction.Reconnect, false
            | None when state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) ->
                "shortcuts", FooterTone.Quiet, None, false
            | None ->
                match
                    (if typing && not shell then
                         CommandAvailability.messageReason state
                     else
                         None)
                with
                | Some reason ->
                    "Cannot send: " + singleLine reason, FooterTone.Attention, Some FooterAction.Status, false
                | None ->
                    let context =
                        [ permissionLabel state; ClientChrome.workspaceLabel columns state ]
                        |> List.filter ((<>) "")
                        |> String.concat " · "

                    context, FooterTone.Quiet, (if question then Some FooterAction.Question else None), true

        let hints =
            if state.interaction.exiting then
                []
            elif not state.connected && not shell then
                [ "Ctrl+P reconnect" ]
            elif state.interaction.backtrackPrimed then
                [ "Esc Esc rewind" ]
            elif state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) then
                []
            elif state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference) then
                [ "Enter insert"; "Tab insert"; "Esc back" ]
            elif
                state.panel
                |> Option.exists (fun panel ->
                    TerminalLayout.isBottomSheet panel.name
                    || TerminalLayout.isDockedGate panel.name)
            then
                []
            elif state.focusOrigin.key = Some ComposerControl.Sharing.key then
                [ if conversation.shareShell then
                      "Enter keep output local"
                  else
                      "Enter share output" ]
            elif state.panel.IsSome || state.focusOrigin.region <> FocusRegion.Composer then
                [ "Esc Back" ]
            elif not (ClientState.composerFocused state) then
                [ "Enter Activate"; "Esc Back" ]
            elif shell then
                if ClientState.executionActive state then
                    [ "Esc interrupt" ]
                elif typing then
                    [ "Enter run"; "Esc exit" ]
                else
                    [ "Esc exit" ]
            elif state.activeChannel.IsSome && typing then
                [ "Enter send"; "Shift+Enter newline" ]
            elif state.activeChannel.IsNone && ClientState.executionActive state then
                if columns < 35 then
                    [ "Esc interrupt"; "Enter queue" ]
                else
                    [ "Enter queue"; "Esc interrupt" ]
            elif typing then
                [ "Enter send"; "Shift+Enter newline" ]
            elif columns < 60 then
                [ "/ commands"; "? keys" ]
            else
                [ "Shift+Tab mode"; "? keys" ]

        let hints =
            if
                state.interaction.avatar.IsSome
                && not state.interaction.exiting
                && ClientState.panelFree state
            then
                hints @ [ "Alt+V Hide UI" ]
            else
                hints

        let hints =
            if
                ClientState.panelFree state
                && state.channelReturn.IsNone
                && (ClientState.selectedSession state
                    |> Option.forall (fun session -> session.parent.IsNone))
            then
                hints @ [ "Alt+← Workspace" ]
            else
                hints

        let hintWidth =
            if
                state.focusOrigin.key = Some ComposerControl.Sharing.key
                || ClientState.executionActive state
            then
                max 0 (columns - 6)
            elif columns < 35 then
                max 0 (columns - 6)
            elif columns < 60 then
                columns / 2
            else
                max 0 (columns - 10)

        { context = context
          hintParts = fitHints hintWidth hints
          workspace = workspace
          noticeTone = tone
          action = action }

    let private datumSegments (palette: TerminalPalette) columns stageAvailable (snapshot: ClientSnapshot) =
        let footer = supporting columns snapshot

        let privateChat =
            snapshot.activeChannel.IsNone && not (ClientState.shellMode snapshot)

        let modeLabel, modeColor =
            ClientChrome.permissionStyle palette (ClientState.permissionMode None snapshot)

        let modeReserve = if privateChat then TextWidth.measure modeLabel + 3 else 0

        let left, color =
            match footer.noticeTone with
            | FooterTone.Quiet
            | FooterTone.Progress -> footer.context, palette.Muted
            | FooterTone.Confirmation -> ("✓ " + footer.context), palette.Accent
            | FooterTone.Attention -> ("! " + footer.context), palette.Attention

        let hints =
            if
                footer.noticeTone <> FooterTone.Quiet
                && TextWidth.measure (left + footer.hints) + 10 + modeReserve > columns
            then
                []
            else
                footer.hintParts
                |> List.filter (fun hint -> stageAvailable || hint <> "Alt+V Hide UI")
                |> fitHints (columns - 7 - modeReserve)

        let rightWidth =
            if hints.IsEmpty then
                0
            else
                TextWidth.measure (String.concat " · " hints) + 4

        let leftWidth = max 0 (columns - rightWidth - 5)

        let segment color text action =
            [ Ui.span text (TerminalTheme.foreground color) ], action

        let hairline text =
            [ Ui.decoration text (TerminalTheme.foreground palette.ComposerBorder) ], None

        let muted text = segment palette.Muted text None

        let context =
            if footer.workspace then
                let mode =
                    ClientChrome.abbreviate leftWidth (if privateChat then modeLabel else permissionLabel snapshot)

                let folder, branch = ClientChrome.workspaceParts columns snapshot

                let folder =
                    ClientChrome.abbreviate (max 0 (leftWidth - TextWidth.measure mode - 3)) folder

                [ if mode <> "" then
                      let action =
                          if
                              ClientState.panelFree snapshot
                              && snapshot.activeChannel.IsNone
                              && not (ClientState.shellMode snapshot)
                          then
                              Some("footer.permission", ClientAction.CyclePermissionMode)
                          else
                              None

                      yield segment (if privateChat then modeColor else color) mode action
                  if folder <> "" then
                      yield muted " · "
                      let browse = ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir)

                      let action =
                          if
                              ClientState.panelFree snapshot
                              && (CommandAvailability.reason snapshot browse).IsNone
                          then
                              Some("footer.workdir", browse)
                          else
                              None

                      yield segment color folder action

                      for branch in Option.toList branch do
                          let width = leftWidth - TextWidth.measure (mode + " · " + folder) - 3

                          if width > 0 then
                              yield muted (" · " + ClientChrome.abbreviate width branch) ]
            else if privateChat then
                let mode = ClientChrome.abbreviate leftWidth modeLabel

                let notice =
                    ClientChrome.abbreviate (max 0 (leftWidth - TextWidth.measure mode - 3)) left

                [ if mode <> "" then
                      yield segment modeColor mode None
                  if notice <> "" then
                      yield muted " · "
                      yield segment color notice None ]
            else
                let left = ClientChrome.abbreviate leftWidth left
                if left = "" then [] else [ segment color left None ]

        let contextWidth =
            context
            |> List.sumBy (fst >> List.sumBy (fun span -> TextWidth.measure span.Text))

        let used = 3 + contextWidth + (if context.IsEmpty then 0 else 1) + rightWidth

        [ yield hairline "── "
          yield! context
          if not context.IsEmpty then
              yield muted " "
          yield hairline (String.replicate (max 0 (columns - used)) "─")
          if not hints.IsEmpty then
              yield muted " "

              for index, hint in List.indexed hints do
                  if index > 0 then
                      yield muted " · "

                  let action =
                      match hint with
                      | "? keys" -> Some("footer.keys", ClientAction.OpenPanel PanelKind.Help)
                      | "Alt+← Workspace" -> Some("footer.workspace", ClientAction.Navigate SpatialNavigation.Back)
                      | "Alt+V Hide UI" -> Some("footer.hide", ClientAction.Avatar AvatarAction.ToggleUiOverlay)
                      | _ -> None

                  yield segment palette.Muted hint action

              yield hairline " ──" ]

    let datumSpans palette columns state =
        datumSegments palette columns state.interaction.avatar.IsSome state
        |> List.collect fst

    let private ruleSegments dispatch (segments: (Span list * (string * ClientAction) option) list) =
        Ui.horizontal
            [ for spans, control in segments do
                  let width = spans |> List.sumBy (fun span -> TextWidth.measure span.Text)

                  if width > 0 then
                      let label = Ui.spans Clip [ spans ] |> Ui.fixedWidth width

                      yield
                          match control with
                          | Some(key, action) when key = "horizon.model" || key = "horizon.context" ->
                              let style = spans.Head.Style
                              let text = spans |> List.map _.Text |> String.concat ""

                              Ui.inlineButton style text (fun () -> dispatch action)
                              |> Ui.key key
                              |> Ui.fixedWidth width
                              |> Ui.bind TerminalKeys.configureNavigation
                          | Some(key, action) ->
                              label
                              |> Ui.key key
                              |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> dispatch action))
                          | None -> label ]

    let private todoStrip (palette: TerminalPalette) columns rows session items dispatch =
        let glyph, counts, title = TodoItemSnapshot.summary items

        let label prefix title =
            match title with
            | Some title when TextWidth.measure prefix + 3 < columns ->
                prefix
                + " · "
                + ClientChrome.abbreviate (columns - TextWidth.measure prefix - 3) title
            | _ -> ClientChrome.abbreviate columns prefix

        let color =
            match glyph with
            | "▸" -> palette.Accent
            | "✗" -> palette.Error
            | _ -> palette.Muted

        let scrollKey = "composer:todo-items:" + session

        Ui.vertical
            [ Ui.inlineButton (TerminalTheme.foreground color) (label (glyph + " " + counts) title) (fun () ->
                  dispatch (ClientAction.ToggleTodo session))
              |> Ui.key ComposerControl.Todo.key
              |> Ui.fillWidth
              |> Ui.fixedHeight 1
              |> Ui.bind TerminalKeys.configureControl
              if rows > 1 then
                  let list =
                      [ for item in items do
                            let mark, color =
                                match item.status with
                                | "in_progress" -> "▸", palette.Accent
                                | "done" -> "✓", palette.Muted
                                | "skipped" -> "–", palette.Muted
                                | "failed" -> "✗", palette.Error
                                | _ -> "○", palette.Foreground

                            let prefix = "  " + mark + " "

                            let title =
                                ClientChrome.abbreviate (max 0 (columns - TextWidth.measure prefix)) item.title

                            Ui.spans Clip [ [ Ui.span (prefix + title) (TerminalTheme.foreground color) ] ]
                            |> Ui.fixedHeight 1 ]
                      |> Ui.vertical

                  if items.Length >= rows then
                      list
                      |> Ui.scroll
                      |> Ui.key scrollKey
                      |> Ui.focusable
                      |> Ui.fixedHeight (rows - 1)
                  else
                      list ]
        |> Ui.fixedHeight rows
        |> Ui.inRegion FocusRegion.Composer

    let render
        (palette: TerminalPalette)
        columns
        (layout: TerminalLayout)
        (snapshot: ClientSnapshot)
        (reader: TranscriptState)
        (pulseFrame: int)
        content
        editorWidget
        shortcutWidget
        (avatarChrome: (Element -> Element) option)
        (dispatch: ClientAction -> unit)
        =
        let conversation = ClientState.conversation snapshot
        let chrome = defaultArg avatarChrome id
        let composerSurface = defaultArg avatarChrome TerminalTheme.composer

        let button key label action =
            Ui.button label action |> Ui.key key |> Ui.bind TerminalKeys.configureControl

        let copyControls =
            let composerSelected = (ClientState.composerEditor snapshot).HasSelection
            let readerSelected = reader.Selection.IsSome && reader.SelectedText <> ""

            [ if composerSelected && (ClientState.composerFocused snapshot || not readerSelected) then
                  ClientChrome.hintControl palette "composer:copy-selection" "Copy selection" (fun () ->
                      dispatch ClientAction.CopyComposerSelection)
              elif readerSelected then
                  ClientChrome.hintControl palette "conversation:copy-selection" "Copy selection" (fun () ->
                      dispatch (ClientAction.CopySelection snapshot.readerKey))
              yield! ClientChrome.frameCopyRetry palette snapshot dispatch |> Option.toList ]
            |> List.scan
                (fun (remaining, _) control -> remaining - UiMeasure.width control, Some control)
                (columns, None)
            |> List.takeWhile (fun (remaining, _) -> remaining >= 0)
            |> List.choose snd

        let supporting = supporting columns snapshot

        let horizon =
            let alert = "!" + string<int> snapshot.attention.Count

            let alertWidth =
                if snapshot.attention.IsEmpty then
                    0
                else
                    TextWidth.measure alert + 2

            let back =
                snapshot.channelReturn
                |> Option.bind (fun returning -> snapshot.channels.TryFind returning.channelId)
                |> Option.map (fun channel ->
                    "Return to room #"
                    + ClientChrome.abbreviate (max 1 (columns / 4)) (singleLine channel.snapshot.title))

            let backWidth =
                back |> Option.map (TextWidth.measure >> (+) 2) |> Option.defaultValue 0

            let sharing =
                if conversation.shareShell then
                    "Share output: on"
                else
                    "Share output: off"

            let sharingWidth =
                if ClientState.shellMode snapshot then
                    TextWidth.measure sharing + 1
                else
                    0

            let copies = if layout.supportingRows = 0 then copyControls else []

            let continueRoom =
                snapshot.activeChannel
                |> Option.filter (ClientChannels.canContinue snapshot)
                |> Option.map (fun _ ->
                    button "room:continue" "Continue" (fun () -> dispatch ClientAction.ChannelContinue))
                |> Option.toList

            let ruleColumns =
                columns
                - List.sumBy UiMeasure.width continueRoom
                - alertWidth
                - backWidth
                - sharingWidth
                - List.sumBy UiMeasure.width copies

            let segments =
                match snapshot.activeChannel with
                | Some view ->
                    let hint =
                        if view.snapshot.archived then "Archived"
                        elif view.snapshot.mode = RoomMode.Banter then "Banter"
                        else "Mention · @handle or @all"

                    let hint = ClientChrome.abbreviate (max 1 (ruleColumns - 2)) hint
                    let remaining = max 0 (ruleColumns - TextWidth.measure hint - 3)
                    let title = ClientChrome.abbreviate remaining ("#" + singleLine view.snapshot.title)

                    [ [ Ui.span hint (TerminalTheme.foreground palette.SecondaryAccent)
                        if title <> "" then
                            Ui.span (" · " + title) (TerminalTheme.foreground palette.Muted) ],
                      None ]
                | None when ClientState.shellMode snapshot ->
                    let landmark =
                        if reader.Follow then
                            []
                        else
                            let label =
                                ClientChrome.abbreviate
                                    (max 0 (ruleColumns - 6))
                                    (ClientChrome.latestLabel pulseFrame reader snapshot)

                            [ [ Ui.span (label + " ") (TerminalTheme.foreground palette.Accent) ],
                              Some("horizon.latest", ClientAction.JumpToLatest) ]

                    let remaining =
                        ruleColumns
                        - (landmark
                           |> List.sumBy (fst >> List.sumBy (fun span -> TextWidth.measure span.Text)))

                    let label =
                        "! Shell · "
                        + ClientChrome.directory (max 1 (min 28 (remaining - 10))) conversation.workdir

                    let style = TerminalTheme.foreground palette.Attention

                    let label = ClientChrome.abbreviate (max 0 (remaining - 2)) label

                    [ yield! landmark
                      [ Ui.span (label + " ") style
                        Ui.decoration
                            (String.replicate (max 0 (remaining - TextWidth.measure label - 1)) "─")
                            (TerminalTheme.foreground palette.ComposerBorder) ],
                      None ]
                | None -> ClientChrome.horizonSegments palette ruleColumns pulseFrame snapshot

            Ui.horizontal
                [ ruleSegments dispatch segments |> Ui.fillWidth
                  yield! copies
                  yield! continueRoom
                  if sharingWidth > 0 then
                      Ui.canvas
                          { Focusable = true
                            Measure = fun _ -> 1
                            Draw =
                              fun painter ->
                                  painter.Write(1, 0, sharing, TerminalTheme.foreground palette.Attention)
                                  |> ignore }
                      |> Ui.key ComposerControl.Sharing.key
                      |> Ui.fixedWidth sharingWidth
                      |> Ui.bind (fun bindings ->
                          let toggle () =
                              dispatch (ClientAction.SetShellSharing(not conversation.shareShell))

                          TerminalKeys.configureControl bindings
                          bindings.Bind(KeyPress.Of Key.Enter, toggle)
                          bindings.Bind(KeyPress.Of Key.Space, toggle)
                          bindings.Click <- Some(fun _ -> toggle ()))
                  for label in Option.toList back do
                      button "room:back" label (fun () -> dispatch ClientAction.ReturnToRoomOrParent)
                      |> Ui.fixedWidth backWidth
                  if alertWidth > 0 then
                      Ui.styledButton (TerminalTheme.foreground palette.Attention) alert (fun () ->
                          dispatch ClientAction.OpenAttention)
                      |> Ui.key "status.attention"
                      |> Ui.fixedWidth alertWidth
                      |> Ui.bind TerminalKeys.configureControl ]
            |> Ui.key "composer:horizon"
            |> Ui.fixedHeight layout.composerGapRows

        if TerminalLayout.hasDrawer (snapshot.panel |> Option.map _.name) then
            Ui.vertical [ content |> Ui.fillHeight ]
        else
            Ui.vertical
                [ content |> Ui.fillHeight
                  Ui.vertical
                      [ if layout.todoRows > 0 then
                            for session in ClientState.selectedSession snapshot |> Option.toList do
                                todoStrip
                                    palette
                                    columns
                                    layout.todoRows
                                    session.session
                                    (ClientComposer.todos snapshot)
                                    dispatch
                        if layout.composerGapRows > 0 then
                            horizon |> Ui.inRegion FocusRegion.Composer
                        if layout.attachmentRows > 0 then
                            ClientComposer.attachments columns snapshot
                            |> List.map (fun images ->
                                images
                                |> List.map (fun image ->
                                    let label =
                                        ClientChrome.abbreviate
                                            (max 1 (columns / images.Length - 11))
                                            (singleLine image.label)

                                    button ("composer:attachment:" + image.id) ("Image: " + label + " ×") (fun () ->
                                        dispatch (ClientAction.RemoveAttachment image.id)))
                                |> Ui.horizontal)
                            |> Ui.vertical
                            |> Ui.scroll
                            |> Ui.key "composer:attachments"
                            |> Ui.fixedHeight layout.attachmentRows
                            |> Ui.inRegion FocusRegion.Composer
                        Ui.horizontal
                            [ editorWidget |> Ui.fillWidth
                              if layout.supportingRows = 0 && layout.composerGapRows = 0 then
                                  yield! copyControls
                              for label, action in ClientComposer.controls columns snapshot do
                                  let key = "composer:" + label.ToLowerInvariant()
                                  let caption = "[" + label + "]"

                                  ruleSegments
                                      dispatch
                                      [ [ Ui.span caption (TerminalTheme.foreground palette.Accent) ], Some(key, action) ]
                                  |> Ui.fixedWidth (TextWidth.measure caption) ]
                        |> Ui.fixedHeight layout.composerRows
                        |> Ui.inRegion FocusRegion.Composer
                        if layout.supportingRows > 0 then
                            let pending = ClientChannels.questions snapshot |> List.length

                            let footerControls =
                                [ match supporting.action with
                                  | Some FooterAction.Details ->
                                      yield "footer.details", "Details", ClientAction.OpenPanel PanelKind.Notice
                                  | Some FooterAction.Reconnect ->
                                      yield "footer.reconnect", "Reconnect", ClientAction.Reconnect
                                  | Some FooterAction.Status ->
                                      yield "footer.status", "Status", ClientAction.OpenPanel PanelKind.Status
                                  | Some FooterAction.Question when pending = 0 ->
                                      yield
                                          "question.answer",
                                          "Answer question",
                                          ClientAction.OpenPanel PanelKind.Question
                                  | _ -> ()
                                  if pending > 0 then
                                      yield
                                          "room:answer",
                                          sprintf "Answer (%d)" pending,
                                          ClientAction.OpenPanel PanelKind.Question ]

                            let controlsWidth =
                                (footerControls |> List.sumBy (fun (_, label, _) -> TextWidth.measure label + 2))
                                + List.sumBy UiMeasure.width copyControls

                            let controlsWidth = if controlsWidth > 0 then controlsWidth + 4 else 0

                            Ui.horizontal
                                [ datumSegments palette (max 0 (columns - controlsWidth)) avatarChrome.IsSome snapshot
                                  |> ruleSegments dispatch
                                  |> Ui.fillWidth
                                  if controlsWidth > 0 then
                                      Ui.text " " |> Ui.fixedWidth 1
                                  yield! copyControls
                                  for key, label, action in footerControls do
                                      button key label (fun () -> dispatch action)
                                  if controlsWidth > 0 then
                                      Ui.spans
                                          Clip
                                          [ [ Ui.decoration " ──" (TerminalTheme.foreground palette.ComposerBorder) ] ]
                                      |> Ui.fixedWidth 3 ]
                            |> Ui.key "footer.supporting"
                            |> Ui.fixedHeight 1 ]
                  |> Ui.fixedHeight (
                      layout.composerRows
                      + layout.composerGapRows
                      + layout.attachmentRows
                      + layout.todoRows
                      + layout.supportingRows
                  )
                  |> composerSurface
                  yield! shortcutWidget |> Option.map chrome |> Option.toList ]
