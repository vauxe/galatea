namespace Galatea.Tui

open System
open Galatea.Terminal

[<RequireQualifiedAccess>]
type FooterAction =
    | Details
    | Reconnect
    | Status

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

    let private hint (state: ClientSnapshot) action label =
        ClientPreferences.bindingsFor state.interaction.preferences action
        |> List.tryHead
        |> Option.map (fun key -> key + " " + label)

    let private separator (state: ClientSnapshot) =
        if state.interaction.preferences.simpleSymbols then
            "; "
        else
            " · "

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

    let private completionActions (completion: CommandCompletion) state =
        [ if
              completion.Selected
              |> Option.exists (fun choice -> choice.disabledReason.IsNone)
          then
              hint state KeyActionId.ComposerSend "run"
          hint state KeyActionId.PanelDismiss "back"
          if completion.Selected.IsSome && ClientComposer.tabCompletes state then
              Some "Tab complete" ]

    let completionHint columns completion (state: ClientSnapshot) =
        let preferences = state.interaction.preferences
        let up = not (ClientPreferences.usesChord preferences "Up")
        let down = not (ClientPreferences.usesChord preferences "Down")

        let navigation =
            match up, down with
            | true, true ->
                Some(
                    if preferences.simpleSymbols then
                        "Up/Down select"
                    else
                        "↑↓ select"
                )
            | true, false ->
                Some(
                    if preferences.simpleSymbols then
                        "Up select"
                    else
                        "↑ select"
                )
            | false, true ->
                Some(
                    if preferences.simpleSymbols then
                        "Down select"
                    else
                        "↓ select"
                )
            | false, false -> None

        fitText columns (separator state) (completionActions completion state @ [ navigation ])

    let supporting columns (completion: CommandCompletion) (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let editor = ClientComposer.editor state
        let preferences = state.interaction.preferences
        let origin = ClientNavigation.origin state
        let region = origin.region
        let dismissesView = state.panel.IsSome || state.workView = ClientWorkView.Settings
        let hasDraft = editor.Length > 0 || not conversation.references.IsEmpty

        let sendRestriction =
            if hasDraft && not conversation.shellMode then
                CommandAvailability.messageReason state
            else
                None

        let hint = hint state

        let sessions () =
            if ClientComposer.canOpenSessions state then
                Some(
                    if preferences.simpleSymbols then
                        "Left Sessions"
                    else
                        "← Sessions"
                )
            else
                None

        let separator = separator state

        let fit action parts =
            let label =
                match action with
                | Some FooterAction.Details -> "Details"
                | Some FooterAction.Reconnect -> "Reconnect"
                | Some FooterAction.Status -> "Status"
                | None -> ""

            let width =
                max 0 (columns - 2 - (if label = "" then 0 else TextWidth.measure label + 3))

            let text = fitText width separator parts

            { text = text; action = action }

        match state.notice with
        | _ when state.interaction.backtrackPrimed && ClientState.canBacktrack state ->
            fit None [ hint KeyActionId.PanelDismiss "again to edit a previous prompt" ]
        | Some notice ->
            { text = singleLine notice
              action = Some FooterAction.Details }
        | None when ClientComposer.completionVisible state -> fit None (completionActions completion state)
        | None when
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
                      if ClientComposer.tabCompletes state then
                          Some "Tab attach"
                      hint KeyActionId.PanelDismiss "back" ]
        | None when not conversation.shellMode && not state.connected ->
            fit (Some FooterAction.Reconnect) [ Some "Draft kept locally" ]
        | None when sendRestriction.IsSome ->
            { text = "Cannot send: " + singleLine sendRestriction.Value
              action = Some FooterAction.Status }
        | None when region <> FocusRegion.Composer ->
            fit
                None
                [ hint KeyActionId.PanelDismiss "Back"
                  hint KeyActionId.ApplicationNextRegion "Next region" ]
        | None when not (ClientComposer.focused state) ->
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

            fit None [ hint KeyActionId.PanelAccept label; hint KeyActionId.PanelDismiss "Back" ]
        | None when conversation.shellMode ->
            fit
                None
                [ if ClientComposer.executionActive state then
                      hint KeyActionId.PanelDismiss (if dismissesView then "Back" else "Interrupt shell")
                  elif editor.Length > 0 then
                      hint KeyActionId.ComposerSend "Run"
                  if not (ClientComposer.executionActive state) then
                      hint KeyActionId.PanelDismiss (if dismissesView then "Back" else "Message") ]
        | None ->
            fit
                None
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
                      sessions ()

                      if not (ClientComposer.executionActive state) then
                          if
                              ClientState.canBrowseInput 1 state
                              && not (ClientPreferences.usesChord preferences "Up")
                          then
                              Some(
                                  if preferences.simpleSymbols then
                                      "Up History"
                                  else
                                      "↑ History"
                              )

                          if ClientState.canBacktrack state then
                              hint KeyActionId.PanelDismiss "twice: edit previous"

                          Some "/ commands" ]

    let render
        (palette: TerminalPalette)
        columns
        (layout: TerminalLayout)
        (snapshot: ClientSnapshot)
        (reader: TranscriptState)
        completion
        content
        editorWidget
        (actions: BottomPaneActions)
        =
        let conversation = ClientState.conversation snapshot
        let jump = ClientComposer.jumpVisible snapshot

        let button key label action =
            Ui.button label action
            |> Ui.key key
            |> Ui.bind (TerminalKeys.configureControl snapshot.interaction.preferences)

        let safe = singleLine

        let mainActivityVisible =
            snapshot.workView = ClientWorkView.Conversation
            && snapshot.panel.IsNone
            && reader.Follow
            && (not conversation.readerVisible
                || layout.reader <> ReaderLayout.Single
                || snapshot.interaction.lastReadingRegion.TryFind snapshot.selected = Some FocusRegion.Conversation)

        let attentionLabel = "!" + string snapshot.attention.Count

        let contextSpans =
            if snapshot.attention.IsEmpty then
                ClientChrome.statusSpansWithActivity palette (max 1 (columns - 2)) mainActivityVisible snapshot
            else
                ClientChrome.statusSpansWithActivity
                    palette
                    (max 1 (columns - 2 - attentionLabel.Length - 2))
                    mainActivityVisible
                    { snapshot with attention = Set.empty }

        let supporting = supporting columns completion snapshot
        let supportingText = supporting.text

        let supportingAction =
            supporting.action
            |> Option.map (function
                | FooterAction.Details ->
                    "Details", (fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Notice))
                | FooterAction.Reconnect -> "Reconnect", actions.reconnect
                | FooterAction.Status ->
                    "Status", (fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.Status)))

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
                            (fun () -> actions.jumpToLatest ())
                        |> Ui.key "conversation.latest"
                        |> Ui.bind (TerminalKeys.configureControl snapshot.interaction.preferences)
                        Ui.empty |> Ui.fillWidth ]
                  |> Ui.region FocusRegion.Conversation.key
                  |> Ui.fixedHeight 1
              if not conversation.references.IsEmpty then
                  button
                      ComposerControl.References.key
                      (sprintf "References (%d)" conversation.references.Length)
                      (fun () -> actions.dispatch (ClientAction.OpenPanel PanelKind.References))
                  |> Ui.region FocusRegion.Composer.key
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
                          + (ClientPreferences.bindingsFor snapshot.interaction.preferences KeyActionId.PanelDismiss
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
                        button ComposerControl.Sharing.key sharingLabel (fun () ->
                            actions.dispatch (ClientAction.SetShellSharing(not conversation.shareShell)))
                        button ComposerControl.MessageMode.key messageLabel actions.exitShell ]
                  |> Ui.region FocusRegion.Composer.key
                  |> Ui.fixedHeight 1
              composerContent
              |> TerminalTheme.composer palette
              |> Ui.region FocusRegion.Composer.key
              |> Ui.fixedHeight (layout.composerRows + 2 * layout.composerGapRows)
              Ui.pad
                  1
                  1
                  0
                  0
                  (Ui.horizontal
                      [ Ui.spans Clip [ contextSpans ] |> Ui.fillWidth
                        if ClientState.hasQuestions snapshot then
                            button "question.answer" "Answer question" (fun () ->
                                actions.dispatch (ClientAction.OpenPanel PanelKind.Question))
                        if not snapshot.attention.IsEmpty then
                            Ui.styledButton (TerminalTheme.foreground palette.Attention) attentionLabel (fun () ->
                                actions.dispatch ClientAction.OpenAttention)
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
                             Ui.spans Ellipsis [ [ Ui.span supportingText (TerminalTheme.foreground palette.Muted) ] ]
                             |> Ui.fillWidth ]
                   | None -> Ui.spans Ellipsis [ [ Ui.span supportingText (TerminalTheme.foreground palette.Muted) ] ])
                  |> Ui.pad 1 1 0 0
                  |> Ui.key "footer.supporting"
                  |> Ui.fixedHeight 1
              if layout.bottomPaddingRows > 0 then
                  Ui.text "" |> Ui.key "footer.padding" |> Ui.fixedHeight layout.bottomPaddingRows ]

        Ui.vertical rows |> Ui.fill
