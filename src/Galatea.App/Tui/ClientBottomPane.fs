namespace Galatea.Tui

open System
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
      exitShell: unit -> unit
      jumpToLatest: unit -> unit }

/// Pure bottom-pane policy and composition. The host supplies actions, never resources.
module ClientBottomPane =
    let private singleLine (text: string) =
        text
        |> Seq.map (fun c -> if Char.IsControl c then ' ' else c)
        |> Seq.toArray
        |> String

    let private hint action label =
        ClientKeys.keysFor action
        |> List.tryHead
        |> Option.map (fun key -> key + " " + label)

    let private separator (_: ClientSnapshot) = " · "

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
        let editor = ClientComposer.editor state
        let origin = ClientNavigation.origin state
        let region = origin.region
        let dismissesView = state.panel.IsSome

        let gateDocked =
            state.panel
            |> Option.exists (fun panel -> TerminalLayout.isDockedGate panel.name)

        let questionPending = ClientState.hasQuestions state && not gateDocked
        let defaultAction = if questionPending then Some FooterAction.Question else None
        let hasDraft = editor.Length > 0 || not conversation.references.IsEmpty

        let sendRestriction =
            if hasDraft && not conversation.shellMode then
                CommandAvailability.messageReason state
            else
                None


        let separator = separator state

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

        match state.notice, activeProblem, sendRestriction with
        | _ when state.interaction.backtrackPrimed && ClientState.canBacktrack state ->
            fit None [ hint KeyActionId.PanelDismiss "again to edit a previous prompt" ]
        | Some _, Some problemText, _ ->
            { text = singleLine problemText
              action = Some FooterAction.Details }
        | _ when
            ClientComposer.focused state
            && state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
            ->
            if ClientState.hasPendingCapture state.selected state then
                fit None [ Some "Attaching reference"; hint KeyActionId.PanelDismiss "back" ]
            elif state.panel |> Option.exists (fun panel -> panel.request.IsSome) then
                fit None [ Some "Searching references"; hint KeyActionId.PanelDismiss "back" ]
            elif (ClientComposer.referenceCandidates state).IsEmpty then
                fit None [ hint KeyActionId.ComposerSend "Search"; hint KeyActionId.PanelDismiss "back" ]
            else
                fit
                    None
                    [ hint KeyActionId.ComposerSend "attach"
                      Some "Tab attach"
                      hint KeyActionId.PanelDismiss "back" ]
        | _ when not conversation.shellMode && not state.connected ->
            fit (Some FooterAction.Reconnect) [ Some "Draft kept locally" ]
        | _, _, Some restriction ->
            { text = "Cannot send: " + singleLine restriction
              action = Some FooterAction.Status }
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
        | None, _, _ when not (ClientComposer.focused state) ->
            let label =
                match origin.composerControl with
                | Some ComposerControl.References -> "References"
                | Some ComposerControl.Sharing ->
                    if conversation.shareShell then
                        "Keep local"
                    else
                        "Share with agent"
                | Some ComposerControl.MessageMode -> "Message"
                | _ -> "Activate"

            fit defaultAction [ hint KeyActionId.PanelAccept label; hint KeyActionId.PanelDismiss "Back" ]
        | None, _, _ when conversation.shellMode ->
            fit
                defaultAction
                [ if ClientComposer.executionActive state then
                      hint KeyActionId.PanelDismiss (if dismissesView then "Back" else "Interrupt shell")
                  elif editor.Length > 0 then
                      hint KeyActionId.ComposerSend "Run"
                  if not (ClientComposer.executionActive state) then
                      hint KeyActionId.PanelDismiss (if dismissesView then "Back" else "Message") ]
        | None, _, _ ->
            fit
                defaultAction
                [ if ClientComposer.executionActive state then
                      hint KeyActionId.PanelDismiss (if dismissesView then "Back" else "Interrupt")
                  if hasDraft then
                      hint
                          KeyActionId.ComposerSend
                          (if ClientComposer.executionActive state then
                               if columns < 60 then
                                   "Send later"
                               else
                                   "Send to next request"
                           else
                               "Send")
                  else
                      Some "/ commands"

                      if not (ClientComposer.executionActive state) then
                          if ClientState.canBrowseInput 1 state then
                              Some "↑ History"

                          if ClientState.canBacktrack state then
                              hint KeyActionId.PanelDismiss "twice: edit previous" ]

    let render
        (palette: TerminalPalette)
        columns
        (layout: TerminalLayout)
        (snapshot: ClientSnapshot)
        (reader: TranscriptState)
        (pulseFrame: int)
        content
        editorWidget
        (actions: BottomPaneActions)
        =
        let conversation = ClientState.conversation snapshot
        let jump = ClientComposer.jumpVisible snapshot

        let button key label action =
            Ui.button label action |> Ui.key key |> Ui.bind (TerminalKeys.configureControl)

        let safe = singleLine
        let headerShown = layout.headerRows > 0

        let conversationCovered =
            TerminalLayout.coversConversation layout (snapshot.panel |> Option.map _.name)

        let mainActivityVisible = reader.Follow && not conversationCovered

        let attentionLabel = "!" + string<int> snapshot.attention.Count

        let attentionRoom =
            if snapshot.attention.IsEmpty then
                0
            else
                attentionLabel.Length + 3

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

        let composerContent =
            if layout.composerGapRows > 0 then
                let horizonBar =
                    let spans =
                        ClientChrome.horizonSpans palette columns pulseFrame (not mainActivityVisible) snapshot

                    Ui.spans Clip [ spans ] |> Ui.key "composer.horizon" |> Ui.fixedHeight 1

                if palette.Surface = Color.Default then
                    let rule () =
                        Ui.spans
                            Clip
                            [ [ Ui.span
                                    (String.replicate columns "─")
                                    (TerminalTheme.foreground palette.Hairline
                                     |> Style.withAttributes TextAttributes.Dim) ] ]
                        |> Ui.fixedHeight 1

                    Ui.vertical [ horizonBar; editorWidget |> Ui.fixedHeight layout.composerRows; rule () ]
                else
                    Ui.vertical
                        [ horizonBar
                          editorWidget |> Ui.fixedHeight layout.composerRows
                          Ui.empty |> Ui.fixedHeight layout.composerGapRows ]
            else
                editorWidget

        let attentionButton =
            Ui.styledButton (TerminalTheme.foreground palette.Attention) attentionLabel (fun () ->
                actions.dispatch ClientAction.OpenAttention)
            |> Ui.key "status.attention"
            |> Ui.bind (TerminalKeys.configureControl)

        let ribbon =
            let ribbonWidth = max 1 (columns - 2 - attentionRoom)
            let spans = ClientChrome.topRibbonSpans palette ribbonWidth snapshot

            Ui.pad
                1
                1
                0
                0
                (Ui.horizontal
                    [ Ui.spans Clip [ spans ] |> Ui.fillWidth
                      if not snapshot.attention.IsEmpty then
                          attentionButton ])
            |> Ui.key "header.ribbon"
            |> Ui.fixedHeight 1

        let referenceChips =
            if conversation.references.IsEmpty then
                []
            else
                let sep = "  "

                let chips =
                    conversation.references
                    |> List.truncate 4
                    |> List.map (fun reference ->
                        let name =
                            match System.IO.Path.GetFileName reference.label with
                            | null
                            | "" -> reference.label
                            | value -> value

                        "@" + singleLine name)
                    |> String.concat sep

                let extra =
                    if conversation.references.Length > 4 then
                        sprintf " +%d" (conversation.references.Length - 4)
                    else
                        ""

                [ Ui.span ("  " + chips + extra) (TerminalTheme.foreground palette.Accent) ]

        let rows =
            if conversationCovered then
                [ if headerShown then
                      ribbon
                  Ui.vertical [ content ] |> Ui.fillHeight ]
            else
                [ if headerShown then
                      ribbon
                  Ui.vertical [ content ] |> Ui.fillHeight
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
                  if not conversation.references.IsEmpty then
                      Ui.horizontal
                          [ button
                                ComposerControl.References.key
                                (sprintf "References (%d)" conversation.references.Length)
                                (fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.References))
                            Ui.spans Ellipsis [ referenceChips ] |> Ui.fillWidth ]
                      |> Ui.inRegion FocusRegion.Composer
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
                          if compactShell || ClientComposer.executionActive snapshot then
                              "Message"
                          else
                              "Message"
                              + (ClientKeys.keysFor KeyActionId.PanelDismiss
                                 |> List.tryHead
                                 |> Option.map (sprintf " (%s)")
                                 |> Option.defaultValue "")

                      let shellContextWidth =
                          max 1 (columns - sharingLabel.Length - messageLabel.Length - 4)

                      Ui.horizontal
                          [ Ui.text (
                                ClientChrome.abbreviateWithSymbols
                                    false
                                    shellContextWidth
                                    ((if compactShell then "Shell " else "Shell · local · ")
                                     + safe conversation.workdir)
                            )
                            |> Ui.fillWidth
                            button ComposerControl.Sharing.key sharingLabel (fun () ->
                                actions.dispatch (ClientAction.SetShellSharing(not conversation.shareShell)))
                            button ComposerControl.MessageMode.key messageLabel actions.exitShell ]
                      |> Ui.inRegion FocusRegion.Composer
                      |> Ui.fixedHeight 1
                  composerContent
                  |> TerminalTheme.composer palette
                  |> Ui.inRegion FocusRegion.Composer
                  |> Ui.fixedHeight (layout.composerRows + 2 * layout.composerGapRows)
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

                      (match supportingAction with
                       | Some(key, label, action) ->
                           Ui.horizontal
                               [ button key label action
                                 Ui.text " " |> Ui.fixedWidth 1
                                 Ui.spans
                                     Ellipsis
                                     [ [ Ui.span supportingText (TerminalTheme.foreground supportingColor) ] ]
                                 |> Ui.fillWidth ]
                       | None ->
                           Ui.spans Ellipsis [ [ Ui.span supportingText (TerminalTheme.foreground supportingColor) ] ])
                      |> Ui.pad 1 1 0 0
                      |> Ui.key "footer.supporting"
                      |> Ui.fixedHeight 1
                  if layout.bottomPaddingRows > 0 then
                      Ui.text "" |> Ui.key "footer.padding" |> Ui.fixedHeight layout.bottomPaddingRows ]

        Ui.vertical rows |> Ui.fill
