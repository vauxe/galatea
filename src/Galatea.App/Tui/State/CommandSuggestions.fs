namespace Galatea.Tui

open System
open Galatea.Protocol

module internal CommandSuggestions =
    let safe = DisplayText.sanitize true None

    let private choicesForQuery query (snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let reader = snapshot.interaction.reader (snapshot.readerKey)

        let suggestion disabledReason (name, description, action) =
            { name = ClientChrome.singleLine name
              description = ClientChrome.singleLine description
              disabledReason = Option.map ClientChrome.singleLine disabledReason
              action = action }

        let retries =
            snapshot.pending
            |> Map.toList
            |> List.choose (fun (id, request) ->
                match request.request with
                | Request.Message message when
                    snapshot.activeChannel.IsNone
                    && request.target = snapshot.selected
                    && ClientState.admissionUnknown id snapshot
                    ->
                    Some(
                        "Retry message · " + ClientChrome.abbreviate 60 message.text,
                        "Retry the previous submission",
                        ClientAction.RetryPending id
                    )
                | _ -> None)
            |> List.map (
                suggestion (
                    if snapshot.connected then
                        None
                    else
                        Some "Reconnect to retry"
                )
            )

        let recoveries =
            snapshot.recoveredDrafts
            |> List.collect (fun (id, recovered) ->
                if not (ClientDrafts.visibleRecovery recovered snapshot) then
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
              | Some id when snapshot.activeChannel.IsNone ->
                  let label =
                      reader.Entries
                      |> List.tryFind (fun entry -> entry.id = id)
                      |> Option.map _.label
                      |> Option.filter ((<>) "")
                      |> Option.defaultValue "Selection"

                  yield "Message actions", label, ClientAction.InspectConversationItem id
              | _ -> () ]

        let avatarPrimaryActions, avatarSearchActions =
            match snapshot.interaction.avatar with
            | Some avatar ->
                let overlay = if avatar.uiHidden then "Show UI" else "Hide UI"

                [ overlay,
                  (ClientKeys.keysFor KeyActionId.ToggleUiOverlay |> List.head)
                  + " · Toggle the avatar overlay",
                  ClientAction.Avatar AvatarAction.ToggleUiOverlay ],
                [ "Avatar: Display",
                  "Choose how the avatar looks",
                  ClientAction.OpenAvatarSettings AvatarSettingField.Display
                  "Avatar: Reset camera", "Restore default framing", ClientAction.Avatar AvatarAction.ResetCamera
                  "Avatar: Diagnostics", "Show frame rate & details", ClientAction.Avatar AvatarAction.ToggleDiagnostics ]
            | None -> [], []

        let extraActions =
            [ if not snapshot.connected then
                  "Reconnect", "Restore the connection", ClientAction.Reconnect ]
            @ avatarPrimaryActions
            @ recoveries
            @ (if
                   FocusReturns.search snapshot.interaction.focusReturns
                   |> Option.exists (fun returning -> returning.target = snapshot.selected)
               then
                   [ "Back to search", "Return to search results", ClientAction.ReturnToSearch ]
               else
                   [])

        let sessionJumpActions () =
            let currentSessionId =
                if snapshot.activeChannel.IsNone then
                    ClientState.selectedSession snapshot |> Option.map _.session
                else
                    None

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
            let provider =
                conversation.provider
                |> Option.orElseWith (fun () ->
                    snapshot.conversationDefaults |> Option.bind _.saved |> Option.map _.provider)

            SettingFields.modelChoicesFor provider snapshot.conversationDefaults
            |> List.truncate 12
            |> List.map (fun modelId ->
                let active = conversation.model = Some modelId

                "Model: " + modelId,
                (if active then "Current model" else "Switch to this model"),
                ClientAction.SetBinding(None, Some modelId, None))
            |> List.map (fun ((_, _, action) as choice) ->
                let reason =
                    CommandAvailability.surfaceReason snapshot action
                    |> Option.orElseWith (fun () ->
                        if not snapshot.connected && conversation.session.IsSome then
                            Some "Reconnect to change the model"
                        else
                            None)

                suggestion reason choice)

        let registry (commands: ClientCommand list) =
            commands
            |> List.map (fun command ->
                suggestion
                    (CommandAvailability.reason snapshot command.action)
                    (command.name, command.purpose, command.action))

        let contextual = (contextualActions |> List.map (suggestion None)) @ retries
        let extra = extraActions |> List.map (suggestion None)

        if String.IsNullOrWhiteSpace query then
            registry ClientCommands.root @ contextual @ extra
        else
            registry (ClientCommands.root @ ClientCommands.secondary)
            @ contextual
            @ extra
            @ (avatarSearchActions |> List.map (suggestion None))
            @ sessionJumpActions ()
            @ modelBindActions ()

    let omni (palette: OmniPaletteState) state =
        let query = palette.editor.Text

        let completion =
            CommandCompletion.updateQuery query (choicesForQuery query state) CommandCompletion.empty
            |> CommandCompletion.prioritize (fun choice ->
                choice.disabledReason.IsNone
                && (match choice.action with
                    | ClientAction.Reconnect
                    | ClientAction.RetryPending _ -> true
                    | _ -> false))

        palette.selectedAction
        |> Option.bind (fun action ->
            CommandCompletion.matches completion
            |> List.tryFindIndex (fun item -> item.action = action))
        |> Option.map (fun index -> CommandCompletion.select index completion)
        |> Option.defaultValue completion

    let slash (state: ClientSnapshot) =
        let ed = ClientState.composerEditor state

        if
            ClientState.shellMode state
            || ClientState.omniPaletteVisible state
            || not (ed.Text.StartsWith("/", StringComparison.Ordinal))
            || state.interaction.slashDismissed = Some ed.Text
            || (state.panel |> Option.exists (fun p -> p.name = PanelKind.Reference))
            || state.focusOrigin.region <> FocusRegion.Composer
        then
            None
        else
            let after = ed.Text.Substring 1

            let parsed = CommandCompletion.slashArgument ed.Text

            if parsed.IsNone && (after.Contains '\n' || after.Contains '/') then
                None
            else
                let query, choices =
                    let registry =
                        ClientCommands.registry
                        |> List.map (fun command ->
                            { name = command.name
                              description = command.purpose
                              disabledReason = CommandAvailability.reason state command.action
                              action = command.action })

                    match parsed with
                    | None ->
                        after,
                        (if String.IsNullOrWhiteSpace after then
                             registry |> List.filter (fun choice -> choice.disabledReason.IsNone)
                         else
                             registry)
                    | Some(name, argument) ->
                        let choices =
                            registry
                            |> List.filter (fun choice -> choice.name = name)
                            |> List.map (fun choice ->
                                let action =
                                    match choice.action with
                                    | ClientAction.AskSideQuestion _ -> ClientAction.AskSideQuestion argument
                                    | ClientAction.CompactContext _ when argument <> "" ->
                                        ClientAction.CompactContext(Some argument)
                                    | action -> action

                                { choice with
                                    action = action
                                    disabledReason = CommandAvailability.reason state action })

                        name, choices

                let completion =
                    CommandCompletion.empty |> CommandCompletion.updateQuery query choices

                let count = CommandCompletion.matches completion |> List.length

                if count > 0 then
                    let index = ((state.interaction.slashIndex % count) + count) % count
                    Some(CommandCompletion.select index completion)
                elif after |> Seq.exists Char.IsWhiteSpace then
                    None
                else
                    Some completion

    let setupEnterEligible state =
        let conversation = ClientState.conversation state

        ClientState.modelUnconfigured state
        && state.activeChannel.IsNone
        && conversation.session.IsNone
        && (ClientState.composerEditor state).Length = 0
        && conversation.attachments.IsEmpty
        && (state.interaction.attachmentRead
            |> Option.forall (fun read -> read.target <> state.selected || read.discard))
        && not (ClientState.shellMode state)
        && state.panel.IsNone
        && not (ClientState.omniPaletteVisible state)
        && (slash state).IsNone
