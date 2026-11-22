namespace Galatea.Tui

open System
open Galatea.Protocol

module internal CommandSuggestions =
    let safe = DisplayText.sanitize true None

    let private choicesForQuery query (snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let reader = snapshot.interaction.reader (ReaderKey.Conversation snapshot.selected)

        let suggestion disabledReason (name, description, action) =
            { name = safe name
              description = safe description
              disabledReason = Option.map safe disabledReason
              action = action }

        let retries =
            snapshot.pending
            |> Map.toList
            |> List.choose (fun (id, request) ->
                match request.request with
                | Request.Message message when
                    request.target = snapshot.selected && ClientState.admissionUnknown id snapshot
                    ->
                    Some(
                        "Retry admission · " + ClientChrome.abbreviate 60 message.text,
                        "",
                        ClientAction.RetryPending id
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
            |> List.collect (fun (id, recovered) ->
                if recovered.target <> snapshot.selected then
                    []
                else
                    let description =
                        ClientChrome.abbreviate 40 recovered.editor.Text
                        + " · "
                        + recovered.admission.label

                    [ "Restore recovered message", description, ClientAction.RestoreRecovered id
                      "Copy recovered message", description, ClientAction.CopyRecovered id ])

        let contextualActions =
            [ match reader.FocusedEntryId with
              | Some id ->
                  let label =
                      reader.Entries
                      |> List.tryFind (fun entry -> entry.id = id)
                      |> Option.map _.label
                      |> Option.filter ((<>) "")
                      |> Option.defaultValue "Selection"

                  yield "Message actions", label, ClientAction.InspectConversationItem id
              | _ -> () ]

        let avatarPrimaryActions, avatarSearchActions =
            if snapshot.interaction.avatar.IsSome then
                [ "Stage layout", "Split · Cinema · Full", ClientAction.Avatar(AvatarAction.CycleStage false)
                  "Render mode", "Characters · Braille · Graphics", ClientAction.Avatar AvatarAction.CycleRenderMode ],
                [ "Avatar: Reset camera", "restore default framing", ClientAction.Avatar AvatarAction.ResetCamera
                  "Avatar: Diagnostics",
                  "toggle FPS & renderer info",
                  ClientAction.Avatar AvatarAction.ToggleDiagnostics ]
            else
                [], []

        let extraActions =
            [ if not snapshot.connected then
                  "Reconnect", "refresh backend state", ClientAction.Reconnect ]
            @ avatarPrimaryActions
            @ recoveries
            @ (if
                   FocusReturns.search snapshot.interaction.focusReturns
                   |> Option.exists (fun returning -> returning.target = snapshot.selected)
               then
                   [ "Back to search", "", ClientAction.ReturnToSearch ]
               else
                   [])

        let sessionJumpActions () =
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

                "Session: " + SessionDisplay.snapshot item,
                item.state.key + " · #" + shortId,
                ClientAction.SelectSession item.session)
            |> List.map (suggestion None)

        let modelBindActions () =
            snapshot.conversationDefaults
            |> Option.map _.model_choices
            |> Option.defaultValue []
            |> List.truncate 12
            |> List.map (fun modelId ->
                let active = conversation.model = Some modelId

                "Model: " + modelId,
                (if active then "Active" else ""),
                ClientAction.SetBinding(None, Some modelId, None))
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
                suggestion
                    (CommandAvailability.reason snapshot command.action)
                    (command.name, command.purpose, command.action))

        let isRoot (choice: CommandSuggestion<ClientAction>) =
            match choice.action with
            | ClientAction.NewSession _
            | ClientAction.OpenPanel(PanelKind.Sessions | PanelKind.Settings | PanelKind.Status | PanelKind.Search)
            | ClientAction.OpenModelSettings
            | ClientAction.SetShellMode _
            | ClientAction.Quit -> true
            | _ -> false

        let root = (contextualActions |> List.map (suggestion None)) @ retries
        let extra = extraActions |> List.map (suggestion None)

        if String.IsNullOrWhiteSpace query then
            root @ (allRegistryChoices |> List.filter isRoot) @ extra
        else
            root
            @ allRegistryChoices
            @ extra
            @ (avatarSearchActions |> List.map (suggestion None))
            @ sessionJumpActions ()
            @ modelBindActions ()

    let omni (palette: OmniPaletteState) state =
        let query = palette.editor.Text

        let completion =
            CommandCompletion.updateQuery query (choicesForQuery query state) CommandCompletion.empty

        palette.selectedAction
        |> Option.bind (fun action ->
            CommandCompletion.matches completion
            |> List.tryFindIndex (fun item -> item.action = action))
        |> Option.map (fun index -> CommandCompletion.select index completion)
        |> Option.defaultValue completion

    let slash (state: ClientSnapshot) =
        let conv = ClientState.conversation state
        let ed = ClientState.composerEditor state

        if
            conv.shellMode
            || ClientState.omniPaletteVisible state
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
                    choicesForQuery after state
                    |> List.filter (fun choice -> choice.disabledReason.IsNone)

                let completion =
                    CommandCompletion.empty |> CommandCompletion.updateQuery after choices

                let count = CommandCompletion.matches completion |> List.length

                if count > 0 then
                    let index = ((state.interaction.slashIndex % count) + count) % count
                    Some(CommandCompletion.select index completion)
                elif after |> Seq.exists Char.IsWhiteSpace then
                    None
                else
                    Some completion
