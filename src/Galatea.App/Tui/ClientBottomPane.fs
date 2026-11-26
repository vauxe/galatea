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

type ComposerFooter =
    { text: string
      action: FooterAction option }

type BottomPaneActions =
    { dispatch: ClientAction -> unit
      reconnect: unit -> unit
      jumpToLatest: unit -> unit }

/// Pure bottom-pane policy and composition. The host supplies actions, never resources.
module ClientBottomPane =
    let private singleLine = ClientChrome.singleLine

    let private hint action label =
        ClientKeys.keysFor action
        |> List.tryHead
        |> Option.map (fun key -> key + " " + label)

    let private fitText columns separator parts =
        parts
        |> List.choose id
        |> List.fold
            (fun text part ->
                let candidate = if text = "" then part else text + separator + part

                if TextWidth.measure candidate <= max 0 columns then
                    candidate
                else
                    text)
            ""

    let supporting columns (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let editor = ClientState.composerEditor state
        let origin = ClientNavigation.origin state
        let region = origin.region
        let dismissesView = state.panel.IsSome

        let gateDocked =
            state.panel
            |> Option.exists (fun panel -> TerminalLayout.isDockedGate panel.name)

        let questionPending = ClientState.hasQuestions state && not gateDocked
        let defaultAction = if questionPending then Some FooterAction.Question else None

        let hasDraft =
            editor.Length > 0
            || (state.activeChannel.IsNone
                && not conversation.shellMode
                && not conversation.attachments.IsEmpty)

        let modeHint =
            if
                ClientState.panelFree state
                && (CommandAvailability.reason state ClientAction.CyclePermissionMode).IsNone
            then
                hint KeyActionId.PanelPreviousControl "mode"
            else
                None

        let shell = ClientState.shellMode state

        let sendRestriction =
            if (hasDraft || state.activeChannel.IsSome) && not shell then
                CommandAvailability.messageReason state
            else
                None


        let separator = " · "

        let fit action parts =
            let label =
                match action with
                | Some FooterAction.Details -> "Details"
                | Some FooterAction.Reconnect -> "Reconnect"
                | Some FooterAction.Status -> "Status"
                | Some FooterAction.Question -> "Answer question"
                | None -> ""

            let width =
                max 0 (columns - 2 - (if label = "" then 0 else TextWidth.measure label + 3))

            let text = fitText width separator parts

            { text = text; action = action }

        let activeProblem =
            state.feedback.current
            |> Option.bind state.feedback.conditions.TryFind
            |> Option.filter (fun c -> not c.dismissed)
            |> Option.map _.text

        let idleHints () =
            [ Some(ClientChrome.permissionLabel state)
              Some(ClientChrome.workspaceLabel columns state) |> Option.filter ((<>) "")
              Some "/ commands"
              if not dismissesView && not (ClientState.omniPaletteVisible state) then
                  Some "? shortcuts"
              if state.interaction.avatar.IsSome then
                  hint KeyActionId.ToggleUiOverlay "Hide UI"
              modeHint
              if ClientState.canBrowseInput 1 state && not (ClientState.executionActive state) then
                  hint KeyActionId.PromptHistory "history" ]

        match state.notice, activeProblem, sendRestriction with
        | _ when state.interaction.exiting && state.feedback.transient.IsSome -> fit None [ state.feedback.transient ]
        | _ when state.interaction.backtrackPrimed && ClientState.canBacktrack state ->
            fit None [ Some "Esc Esc rewind" ]
        | Some _, Some problemText, _ ->
            { text = singleLine problemText
              action = Some FooterAction.Details }
        | _ when
            ClientState.composerFocused state
            && state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
            ->
            if (ClientComposer.referenceCandidates state).IsEmpty then
                fit
                    None
                    [ hint KeyActionId.ComposerSend "refresh"
                      hint KeyActionId.PanelDismiss "back" ]
            else
                fit
                    None
                    [ hint KeyActionId.ComposerSend "insert"
                      Some "Tab insert"
                      hint KeyActionId.PanelDismiss "back" ]
        | _ when not shell && not state.connected -> fit (Some FooterAction.Reconnect) [ Some "Offline" ]
        | _, _, Some restriction ->
            { text = "Cannot send: " + singleLine restriction
              action = defaultAction |> Option.orElse (Some FooterAction.Status) }
        | Some notice, _, _ when notice = ClientFeedback.unconfiguredModelHint && state.activeChannel.IsSome ->
            fit defaultAction [ hint KeyActionId.ComposerSend "Send" ]
        | Some notice, _, _ when
            notice = ClientFeedback.unconfiguredModelHint
            && not hasDraft
            && not conversation.shellMode
            && ClientState.composerFocused state
            ->
            fit (Some FooterAction.Details) (Some notice :: idleHints ())
        | Some notice, None, _ when state.feedback.progress |> Option.exists (fun progress -> not progress.details) ->
            { text = singleLine notice
              action = defaultAction }
        | Some notice, _, _ ->
            { text = singleLine notice
              action = Some FooterAction.Details }
        | None, _, _ when state.interaction.terminal.FocusedKey = AvatarControl.Stage.key ->
            fit
                defaultAction
                [ Some "Arrows orbit"
                  Some "Shift+Arrows pan"
                  Some "+/- zoom"
                  Some "Tab framing"
                  Some "Space pause"
                  hint KeyActionId.PanelDismiss "Chat" ]
        | None, _, _ when region <> FocusRegion.Composer -> fit defaultAction [ hint KeyActionId.PanelDismiss "Back" ]
        | None, _, _ when origin.composerControl = Some ComposerControl.Sharing ->
            let label =
                if conversation.shareShell then
                    "keep output local"
                else
                    "share output"

            fit defaultAction [ hint KeyActionId.PanelAccept label ]
        | None, _, _ when not (ClientState.composerFocused state) ->
            fit
                defaultAction
                [ hint KeyActionId.PanelAccept "Activate"
                  hint KeyActionId.PanelDismiss "Back" ]
        | None, _, _ when state.activeChannel.IsSome ->
            fit
                defaultAction
                [ if hasDraft then
                      hint KeyActionId.ComposerSend "Send"
                  if not hasDraft && ClientState.executionActive state then
                      hint KeyActionId.PanelDismiss "Interrupt"
                  Some "/channels" ]
        | None, _, _ when shell ->
            fit
                defaultAction
                [ if editor.Length > 0 && not (ClientState.executionActive state) then
                      hint KeyActionId.ComposerSend "Run" ]
        | None, _, _ ->
            fit
                defaultAction
                [ if hasDraft then
                      hint
                          KeyActionId.ComposerSend
                          (if ClientState.executionActive state then
                               "Send later"
                           else
                               "Send")
                  if ClientState.executionActive state then
                      hint KeyActionId.PanelDismiss (if dismissesView then "Back" else "Interrupt")
                  if hasDraft then
                      modeHint
                  if not hasDraft then
                      yield! idleHints () ]

    let render
        (palette: TerminalPalette)
        columns
        (layout: TerminalLayout)
        (snapshot: ClientSnapshot)
        (reader: TranscriptState)
        (pulseFrame: int)
        content
        editorWidget
        (avatarChrome: (Element -> Element) option)
        (actions: BottomPaneActions)
        =
        let conversation = ClientState.conversation snapshot
        let jump = ClientComposer.jumpVisible snapshot

        let button key label action =
            Ui.button label action |> Ui.key key |> Ui.bind (TerminalKeys.configureControl)

        let chrome = defaultArg avatarChrome id
        let composerSurface = defaultArg avatarChrome (TerminalTheme.composer palette)

        let drawerOpen = TerminalLayout.hasDrawer (snapshot.panel |> Option.map _.name)

        let mainActivityVisible = reader.Follow

        let attentionLabel = "!" + string<int> snapshot.attention.Count

        let attentionRoom =
            if snapshot.attention.IsEmpty then
                0
            else
                TextWidth.measure attentionLabel + 2

        let supporting = supporting columns snapshot
        let supportingText = supporting.text

        let supportingAction =
            supporting.action
            |> Option.map (function
                | FooterAction.Details ->
                    "footer.details", "Details", (fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Notice))
                | FooterAction.Reconnect -> "footer.reconnect", "Reconnect", actions.reconnect
                | FooterAction.Status ->
                    "footer.status", "Status", (fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Status))
                | FooterAction.Question ->
                    "question.answer",
                    "Answer question",
                    (fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Question)))

        let abbreviateTitle = singleLine >> ClientChrome.abbreviate (max 8 (columns / 3))

        let horizon =
            let spans =
                match snapshot.activeChannel with
                | Some view ->
                    [ TerminalTheme.strong palette ("#" + singleLine view.snapshot.title)
                      TerminalTheme.secondary
                          palette
                          (" · "
                           + ClientChannelDetails.modeText view.snapshot
                           + (if view.snapshot.archived then " · archived" else "")) ]
                | None ->
                    ClientChrome.horizonSpans
                        palette
                        (columns - attentionRoom)
                        pulseFrame
                        (not mainActivityVisible)
                        snapshot
                    |> fun spans ->
                        if ClientState.permissionMode None snapshot = SessionPermissionMode.Plan then
                            let style =
                                TerminalTheme.foreground palette.Attention
                                |> Style.withAttributes TextAttributes.Bold

                            Ui.span "Plan · read-only" style
                            :: TerminalTheme.secondary palette " · "
                            :: spans
                        else
                            spans

            Ui.horizontal
                [ yield Ui.spans Clip [ spans ] |> Ui.fillWidth
                  for returning in Option.toList snapshot.channelReturn do
                      match snapshot.channels.TryFind returning.channelId with
                      | Some channel ->
                          yield
                              button "channel:back" ("Back to #" + abbreviateTitle channel.snapshot.title) (fun () ->
                                  actions.dispatch ClientAction.ReturnToChannel)
                      | None -> ()
                  if snapshot.activeChannel.IsNone && not snapshot.attention.IsEmpty then
                      yield
                          Ui.styledButton (TerminalTheme.foreground palette.Attention) attentionLabel (fun () ->
                              actions.dispatch ClientAction.OpenAttention)
                          |> Ui.key "status.attention"
                          |> Ui.bind (TerminalKeys.configureControl) ]
            |> Ui.key "composer:horizon"
            |> Ui.fixedHeight layout.composerGapRows

        let composerContent =
            Ui.vertical
                [ horizon
                  if layout.attachmentRows > 0 then
                      ClientComposer.attachments columns snapshot
                      |> List.map (fun images ->
                          let labelWidth = max 1 (columns / images.Length - 11)

                          [ for image in images do
                                let label = ClientChrome.abbreviate labelWidth (singleLine image.label)

                                yield
                                    button ("composer:attachment:" + image.id) ("Image: " + label + " ×") (fun () ->
                                        actions.dispatch (ClientAction.RemoveAttachment image.id)) ]
                          |> Ui.horizontal)
                      |> Ui.vertical
                      |> Ui.scroll
                      |> Ui.key "composer:attachments"
                      |> Ui.fixedHeight layout.attachmentRows
                  editorWidget |> Ui.fixedHeight layout.composerRows ]

        let rows =
            if drawerOpen then
                [ content |> Ui.fillHeight ]
            else
                [ content |> Ui.fillHeight
                  if jump then
                      Ui.horizontal
                          [ Ui.empty |> Ui.fillWidth
                            Ui.styledButton
                                (TerminalTheme.foreground palette.Accent
                                 |> Style.withAttributes TextAttributes.Bold)
                                "↓ Latest"
                                (fun () -> actions.jumpToLatest ())
                            |> Ui.key "conversation.latest"
                            |> Ui.bind (TerminalKeys.configureControl)
                            Ui.empty |> Ui.fillWidth ]
                      |> Ui.inRegion FocusRegion.Conversation
                      |> Ui.fixedHeight 1
                  if ClientState.shellMode snapshot then
                      let compactShell = columns < 60

                      let sharingLabel =
                          if compactShell then
                              if conversation.shareShell then "Shared" else "Local"
                          elif conversation.shareShell then
                              "Share output: on"
                          else
                              "Share output: off"

                      let shellHint =
                          if snapshot.panel.IsSome || not (ClientState.composerFocused snapshot) then
                              ""
                          elif ClientState.executionActive snapshot then
                              "  Esc stop"
                          else
                              "  Esc exit"

                      let shellLabel =
                          let label = "! Shell"

                          if compactShell || conversation.workdir = "" then
                              label
                          else
                              let prefix = label + " · "
                              let pathWidth = columns - TextWidth.measure (prefix + sharingLabel + shellHint) - 5

                              prefix + ClientChrome.directory (min 24 pathWidth) conversation.workdir

                      Ui.horizontal
                          [ Ui.text shellLabel |> Ui.fillWidth
                            button ComposerControl.Sharing.key sharingLabel (fun () ->
                                actions.dispatch (ClientAction.SetShellSharing(not conversation.shareShell)))
                            if shellHint <> "" then
                                Ui.spans Clip [ [ Ui.span shellHint (TerminalTheme.foreground palette.Muted) ] ]
                                |> Ui.fixedWidth (TextWidth.measure shellHint) ]
                      |> Ui.inRegion FocusRegion.Composer
                      |> Ui.fixedHeight 1
                      |> chrome
                  composerContent
                  |> Ui.fixedHeight (layout.composerRows + layout.composerGapRows + layout.attachmentRows)
                  |> composerSurface
                  |> Ui.inRegion FocusRegion.Composer
                  if layout.supportingRows > 0 then
                      let supportingColor =
                          if
                              snapshot.feedback.current
                              |> Option.bind snapshot.feedback.conditions.TryFind
                              |> Option.exists (fun c -> not c.dismissed)
                          then
                              palette.Attention
                          elif
                              supporting.action = Some FooterAction.Details
                              && (ClientFeedback.actionTransient snapshot.feedback).IsSome
                          then
                              palette.Accent
                          else
                              palette.Muted

                      let supportingLine =
                          Ui.spans Ellipsis [ [ Ui.span supportingText (TerminalTheme.foreground supportingColor) ] ]

                      let senderControl =
                          snapshot.activeChannel
                          |> Option.bind (fun view ->
                              let handles = ClientChannels.humans view

                              match ClientChannels.sender view with
                              | Some handle when handles.Length > 1 ->
                                  let index = handles |> List.findIndex ((=) handle)
                                  let next = handles[(index + 1) % handles.Length]

                                  Some(
                                      button "channel:sender" ("As @" + handle) (fun () ->
                                          actions.dispatch (ClientAction.ChannelSender next))
                                  )
                              | _ -> None)

                      (match supportingAction, senderControl with
                       | None, None -> supportingLine
                       | _ ->
                           Ui.horizontal
                               [ for key, label, action in Option.toList supportingAction do
                                     yield button key label action
                                     yield Ui.text " " |> Ui.fixedWidth 1
                                 for sender in Option.toList senderControl do
                                     yield sender
                                     yield Ui.text " " |> Ui.fixedWidth 1
                                 yield supportingLine |> Ui.fillWidth ])
                      |> Ui.pad 1 1 0 0
                      |> Ui.key "footer.supporting"
                      |> Ui.fixedHeight 1
                      |> chrome
                  if layout.bottomPaddingRows > 0 then
                      Ui.text ""
                      |> Ui.key "footer.padding"
                      |> Ui.fixedHeight layout.bottomPaddingRows
                      |> chrome ]

        Ui.vertical rows |> Ui.fill
