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
    | Confirmation
    | Attention

type ComposerFooter =
    { context: string
      hints: string
      noticeTone: FooterTone
      action: FooterAction option }

type BottomPaneActions =
    { dispatch: ClientAction -> unit
      reconnect: unit -> unit
      jumpToLatest: unit -> unit }

/// Pure bottom-pane policy and composition. The host supplies actions, never resources.
module ClientBottomPane =
    let private singleLine = ClientChrome.singleLine

    let private fitText columns parts =
        parts
        |> List.fold
            (fun text part ->
                let candidate = if text = "" then part else text + " · " + part

                if TextWidth.measure candidate <= max 0 columns then
                    candidate
                else
                    text)
            ""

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

        let context, tone, action =
            match notice with
            | Some notice ->
                singleLine notice,
                (if state.interaction.exiting then
                     FooterTone.Quiet
                 elif
                     problem
                     || notice = ClientFeedback.unconfiguredModelHint
                     || notice.StartsWith("! ", StringComparison.Ordinal)
                 then
                     FooterTone.Attention
                 else
                     FooterTone.Confirmation),
                (if state.interaction.exiting then
                     None
                 elif
                     problem
                     || notice = ClientFeedback.unconfiguredModelHint
                     || notice.StartsWith("! ", StringComparison.Ordinal)
                     || (state.feedback.progress |> Option.exists _.details)
                 then
                     Some FooterAction.Details
                 elif question then
                     Some FooterAction.Question
                 else
                     None)
            | None when not shell && not state.connected -> "Offline", FooterTone.Attention, Some FooterAction.Reconnect
            | None when state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) ->
                "shortcuts", FooterTone.Quiet, None
            | None ->
                match
                    (if typing && not shell then
                         CommandAvailability.messageReason state
                     else
                         None)
                with
                | Some reason -> "Cannot send: " + singleLine reason, FooterTone.Attention, Some FooterAction.Status
                | None ->
                    let context =
                        [ ClientChrome.permissionLabel state
                          ClientChrome.workspaceLabel columns state ]
                        |> List.filter ((<>) "")
                        |> String.concat " · "

                    context, FooterTone.Quiet, (if question then Some FooterAction.Question else None)

        let hints =
            if state.interaction.exiting then
                []
            elif not state.connected && not shell then
                [ "Ctrl+P reconnect" ]
            elif state.interaction.backtrackPrimed then
                [ "Esc Esc rewind" ]
            elif state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) then
                [ "Esc close" ]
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
            elif ClientState.executionActive state then
                if columns < 35 then
                    [ "Esc interrupt"; "Enter queue" ]
                else
                    [ "Enter queue"; "Esc interrupt" ]
            elif typing then
                [ "Enter send"; "Shift+Enter newline" ]
            elif columns < 60 then
                [ "/ commands"; "? keys" ]
            else
                [ "Shift+Tab mode"
                  "? keys"
                  if state.interaction.avatar.IsSome then
                      "Alt+V Hide UI" ]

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
          hints = fitText hintWidth hints
          noticeTone = tone
          action = action }

    let datumSpans (palette: TerminalPalette) columns (snapshot: ClientSnapshot) =
        let footer = supporting columns snapshot

        let left, color =
            match footer.noticeTone with
            | FooterTone.Quiet -> footer.context, palette.Muted
            | FooterTone.Confirmation ->
                (if footer.context.StartsWith("✓ ", StringComparison.Ordinal) then
                     footer.context
                 else
                     "✓ " + footer.context),
                palette.Accent
            | FooterTone.Attention ->
                (if footer.context.StartsWith("! ", StringComparison.Ordinal) then
                     footer.context
                 else
                     "! " + footer.context),
                palette.Attention

        let right =
            if
                footer.noticeTone <> FooterTone.Quiet
                && TextWidth.measure (left + footer.hints) + 10 > columns
            then
                ""
            else
                footer.hints

        let rightWidth = if right = "" then 0 else TextWidth.measure right + 4
        let left = ClientChrome.abbreviate (max 0 (columns - rightWidth - 5)) left
        let used = 3 + TextWidth.measure left + (if left = "" then 0 else 1) + rightWidth

        [ Ui.span "── " (TerminalTheme.foreground palette.Hairline)
          Ui.span left (TerminalTheme.foreground color)
          if left <> "" then
              Ui.span " " Style.Default
          Ui.span (String.replicate (max 0 (columns - used)) "─") (TerminalTheme.foreground palette.Hairline)
          if right <> "" then
              Ui.span (" " + right + " ──") (TerminalTheme.foreground palette.Muted) ]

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
        (actions: BottomPaneActions)
        =
        let conversation = ClientState.conversation snapshot
        let chrome = defaultArg avatarChrome id
        let composerSurface = defaultArg avatarChrome TerminalTheme.composer

        let button key label action =
            Ui.button label action |> Ui.key key |> Ui.bind TerminalKeys.configureControl

        let supporting = supporting columns snapshot

        let datumAction =
            match supporting.action with
            | Some FooterAction.Details -> Some(fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Notice))
            | Some FooterAction.Reconnect -> Some actions.reconnect
            | Some FooterAction.Status -> Some(fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Status))
            | Some FooterAction.Question -> Some(fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Question))
            | None -> None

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
                    "Back to #"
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

            let ruleColumns = columns - alertWidth - backWidth - sharingWidth

            let spans =
                if ClientState.shellMode snapshot then
                    let left =
                        "! Shell · "
                        + ClientChrome.directory (max 1 (min 28 (ruleColumns - 10))) conversation.workdir

                    let left = ClientChrome.abbreviate (max 0 (ruleColumns - 2)) left

                    [ Ui.span (left + " ") (TerminalTheme.foreground palette.Attention)
                      Ui.span
                          (String.replicate (max 0 (ruleColumns - TextWidth.measure left - 1)) "─")
                          (TerminalTheme.foreground palette.Attention) ]
                elif snapshot.activeChannel.IsSome then
                    let view = snapshot.activeChannel.Value

                    let label =
                        "#"
                        + singleLine view.snapshot.title
                        + " · "
                        + ClientChannelDetails.modeText view.snapshot

                    let label = ClientChrome.abbreviate (max 0 (ruleColumns - 2)) label

                    [ TerminalTheme.strong palette (label + " ")
                      Ui.span
                          (String.replicate (max 0 (ruleColumns - TextWidth.measure label - 1)) "─")
                          (TerminalTheme.foreground palette.Hairline) ]
                else
                    ClientChrome.horizonSpans palette ruleColumns pulseFrame true snapshot

            Ui.horizontal
                [ Ui.spans Clip [ spans ]
                  |> Ui.fillWidth
                  |> Ui.bind (fun bindings ->
                      if not reader.Follow then
                          bindings.Click <- Some(fun _ -> actions.jumpToLatest ()))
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
                              actions.dispatch (ClientAction.SetShellSharing(not conversation.shareShell))

                          TerminalKeys.configureControl bindings
                          bindings.Bind(KeyPress.Of Key.Enter, toggle)
                          bindings.Bind(KeyPress.Of Key.Space, toggle)
                          bindings.Click <- Some(fun _ -> toggle ()))
                  for label in Option.toList back do
                      button "channel:back" label (fun () -> actions.dispatch ClientAction.ReturnToChannel)
                      |> Ui.fixedWidth backWidth
                  if alertWidth > 0 then
                      Ui.styledButton (TerminalTheme.foreground palette.Attention) alert (fun () ->
                          actions.dispatch ClientAction.OpenAttention)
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
                      [ if layout.composerGapRows > 0 then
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
                                        actions.dispatch (ClientAction.RemoveAttachment image.id)))
                                |> Ui.horizontal)
                            |> Ui.vertical
                            |> Ui.scroll
                            |> Ui.key "composer:attachments"
                            |> Ui.fixedHeight layout.attachmentRows
                            |> Ui.inRegion FocusRegion.Composer
                        editorWidget
                        |> Ui.fixedHeight layout.composerRows
                        |> Ui.inRegion FocusRegion.Composer
                        if layout.supportingRows > 0 then
                            let action =
                                match supporting.action with
                                | Some FooterAction.Details -> Some("footer.details", "Details")
                                | Some FooterAction.Reconnect -> Some("footer.reconnect", "Reconnect")
                                | Some FooterAction.Status -> Some("footer.status", "Status")
                                | Some FooterAction.Question -> Some("question.answer", "Answer question")
                                | None -> None

                            let sender =
                                snapshot.activeChannel
                                |> Option.bind (fun view ->
                                    let handles = ClientChannels.humans view

                                    ClientChannels.sender view
                                    |> Option.bind (fun handle ->
                                        if handles.Length <= 1 then
                                            None
                                        else
                                            let index = handles |> List.findIndex ((=) handle)
                                            Some(handle, handles[(index + 1) % handles.Length])))

                            let controlsWidth =
                                (action
                                 |> Option.map (snd >> TextWidth.measure >> (+) 2)
                                 |> Option.defaultValue 0)
                                + (sender
                                   |> Option.map (fun (handle, _) -> TextWidth.measure ("As @" + handle) + 2)
                                   |> Option.defaultValue 0)

                            let controlsWidth = controlsWidth + (if controlsWidth > 0 then 4 else 0)

                            Ui.horizontal
                                [ Ui.spans Clip [ datumSpans palette (max 0 (columns - controlsWidth)) snapshot ]
                                  |> Ui.fillWidth
                                  if controlsWidth > 0 then
                                      Ui.text " " |> Ui.fixedWidth 1
                                  for key, label in Option.toList action do
                                      button key label (fun () -> datumAction |> Option.iter (fun action -> action ()))
                                  for handle, next in Option.toList sender do
                                      button "channel:sender" ("As @" + handle) (fun () ->
                                          actions.dispatch (ClientAction.ChannelSender next))
                                  if controlsWidth > 0 then
                                      Ui.spans Clip [ [ Ui.span " ──" (TerminalTheme.foreground palette.Hairline) ] ]
                                      |> Ui.fixedWidth 3 ]
                            |> Ui.key "footer.supporting"
                            |> Ui.fixedHeight 1
                            |> Ui.bind (fun bindings ->
                                bindings.Click <- datumAction |> Option.map (fun action _ -> action ())) ]
                  |> Ui.fixedHeight (
                      layout.composerRows
                      + layout.composerGapRows
                      + layout.attachmentRows
                      + layout.supportingRows
                  )
                  |> composerSurface
                  yield! shortcutWidget |> Option.map chrome |> Option.toList ]
