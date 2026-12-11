namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol

/// Local command prerequisites are evaluated against the snapshot at selection time.
module CommandRegistry =
    type Visibility =
        | Root
        | Secondary

    [<NoEquality; NoComparison>]
    type ClientCommand =
        {
            name: string
            purpose: string
            category: string
            visibility: Visibility
            action: ClientAction
            surface: ClientSnapshot -> string option
            availability: ClientAction -> ClientSnapshot -> string option
        }

    let private available _ = None

    let private privateSession (state: ClientSnapshot) =
        if state.activeGroup.IsSome then
            Some "Available in a private session."
        else
            None

    let private openSession (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Group _ -> Some "Open a member Session first."
        | ActiveSurface.Session _ -> None

    let private connected (state: ClientSnapshot) =
        if state.connected then None else Some "Reconnect first."

    let private sessionStarted state =
        if (ClientState.conversation state).session.IsNone then
            Some "Send a message to start this chat."
        else
            None

    let private sessionControl state =
        sessionStarted state
        |> Option.orElseWith (fun () ->
            if
                ClientState.selectedSession state
                |> Option.exists (fun session -> session.state = SessionRunState.Closed)
            then
                Some "This Session has ended."
            else
                connected state)

    let private permission state =
        if (ClientState.conversation state).session.IsNone then
            None
        else
            sessionControl state

    let private rewind state =
        sessionStarted state |> Option.orElseWith (fun () -> connected state)

    let private fork state =
        if (ClientState.conversation state).session.IsNone then
            Some "Send a message before creating a fork."
        else
            connected state

    let private stop (state: ClientSnapshot) =
        if state.activeGroup.IsSome then
            Some "Open a member’s private Session to stop it."
        else
            sessionControl state

    let private back (state: ClientSnapshot) =
        if
            state.activeGroup.IsNone
            && (state.groupReturn.IsSome
                || (ClientState.selectedSession state
                    |> Option.exists (fun session -> session.parent.IsSome || session.group_id.IsSome)))
        then
            None
        else
            Some "There is no source group or parent session."

    let private answer state =
        if ClientState.hasQuestions state then
            None
        else
            Some "No question needs your attention."

    let private copyLatest (state: ClientSnapshot) =
        let complete =
            match state.activeGroup with
            | Some _ ->
                (state.interaction.reader state.readerKey).Entries
                |> List.exists (fun entry -> entry.kind = TranscriptKind.AssistantMessage && entry.complete)
            | None ->
                (ClientState.conversation state).items
                |> Map.exists (fun _ item -> item.kind = ItemKind.Assistant && item.state = ItemState.Complete)

        if complete then
            None
        else
            Some "There is no completed reply to copy."

    let private sideQuestion action state =
        match action with
        | ClientAction.AskSideQuestion question when
            Encoding.UTF8.GetByteCount question > ClientLimits.maxQuestionUtf8Bytes
            ->
            Some $"The side question exceeds %d{ClientLimits.maxQuestionUtf8Bytes} UTF-8 bytes."
        | _ -> sessionControl state

    let private theme action (state: ClientSnapshot) =
        match action with
        | ClientAction.OpenThemePicker(Some raw) ->
            match VsCodeTheme.parseArgument state.customThemes raw with
            | Ok _ -> None
            | Error reason -> Some reason
        | _ -> None

    let private compact action state =
        match action with
        | ClientAction.CompactContext(Some focus) when Encoding.UTF8.GetByteCount focus > ClientLimits.maxFocusUtf8Bytes ->
            Some $"The compaction focus exceeds %d{ClientLimits.maxFocusUtf8Bytes} UTF-8 bytes."
        | _ -> sessionControl state

    let private command visibility category name purpose action surface availability =
        {
            name = name
            purpose = purpose
            category = category
            visibility = visibility
            action = action
            surface = surface
            availability = availability
        }

    let registry =
        [
            command Root "Command" "setup" "Connect a provider and model" (ClientAction.OpenSetup) available (fun _ ->
                connected)
            command Root "Command" "clear" "Start a new chat" (ClientAction.NewSession "") available (fun _ ->
                available)
            command
                Root
                "Hub"
                "hub"
                "Browse groups and sessions"
                (ClientAction.OpenPanel PanelKind.Hub)
                available
                (fun _ -> connected)
            command Root "Hub" "resume" "Resume a previous chat" (ClientAction.OpenHubSessions) available (fun _ ->
                connected)
            command
                Root
                "Model"
                "model"
                "Switch model & effort"
                (ClientAction.OpenModelSettings)
                privateSession
                (fun _ -> connected)
            command
                Root
                "Command"
                "config"
                "Edit settings"
                (ClientAction.OpenPanel PanelKind.Settings)
                available
                (fun _ -> available)
            command Root "Command" "theme" "Switch interface theme" (ClientAction.OpenThemePicker None) available theme
            command
                Root
                "Command"
                "add-dir"
                "Add a workspace directory ([--ro] <path>)"
                (ClientAction.AddDirectory "")
                available
                (fun _ -> ClientExtraDirs.reason)
            command
                Root
                "Command"
                "reload"
                "Reload MCP servers and Skills"
                (ClientAction.ReloadSettings)
                available
                (fun _ -> connected)
            command
                Root
                "Profile"
                "profiles"
                "Manage session profiles"
                (ClientAction.OpenPanel PanelKind.Profiles)
                available
                (fun _ -> connected)
            command Root "Hub" "groups" "Browse groups in the hub" (ClientAction.OpenHubGroups) available (fun _ ->
                connected)
            command
                Root
                "Command"
                "tools"
                "Manage allowed tools"
                (ClientAction.OpenPanel PanelKind.Tools)
                privateSession
                (fun _ -> connected)
            command
                Root
                "Avatar"
                "avatar"
                "Configure 3D character"
                (ClientAction.OpenAvatarSettings AvatarSettingField.Model)
                available
                (fun _ -> available)
            command
                Root
                "Command"
                "status"
                "Show session & model info"
                (ClientAction.OpenPanel PanelKind.Status)
                available
                (fun _ -> available)
            command
                Root
                "Command"
                "context"
                "Inspect context window breakdown"
                (ClientAction.OpenPanel PanelKind.Context)
                available
                (fun _ -> available)
            command
                Root
                "Command"
                "editor"
                "Edit draft in $EDITOR"
                (ClientAction.OpenExternalEditor)
                available
                (fun _ -> ClientState.externalEditorReason)
            command
                Root
                "Command"
                "memory"
                "Edit project MEMORY.md in $EDITOR"
                ClientAction.EditProjectMemory
                available
                (fun _ state ->
                    match ClientState.projectMemoryWorkspace state with
                    | Ok _ -> None
                    | Error reason -> Some reason)
            command
                Root
                "Command"
                "paste"
                "Paste image from clipboard"
                (ClientAction.PasteImage)
                ClientDrafts.attachmentReason
                (fun _ -> available)
            command
                Root
                "Command"
                "btw"
                "Ask a private side question"
                (ClientAction.AskSideQuestion "")
                (fun state ->
                    privateSession state
                    |> Option.orElseWith (fun () ->
                        ClientState.selectedSession state
                        |> Option.bind (fun session ->
                            session.group_id
                            |> Option.map (fun _ -> "This Session belongs to a Group; post in the Group instead."))))
                sideQuestion
            command
                Root
                "Command"
                "compact"
                "Summarize chat to free context"
                (ClientAction.CompactContext None)
                privateSession
                compact
            command
                Root
                "Command"
                "plan"
                "Toggle read-only Plan mode"
                (ClientAction.TogglePlanMode)
                privateSession
                (fun _ -> permission)
            command
                Root
                "Command"
                "rewind"
                "Jump back to an earlier prompt"
                (ClientAction.OpenPanel PanelKind.Rewind)
                privateSession
                (fun _ -> rewind)
            command Root "Command" "copy" "Copy last reply" (ClientAction.CopyLatest) available (fun _ -> copyLatest)
            command
                Root
                "Command"
                "search"
                "Find text in this chat"
                (ClientAction.OpenPanel PanelKind.Search)
                privateSession
                (fun _ -> connected)
            command Root "Command" "exit" "Exit Galatea" (ClientAction.Quit) available (fun _ -> available)
            command
                Secondary
                "Command"
                "back"
                "Return to the source group or parent session"
                (ClientAction.ReturnToGroupOrParent)
                available
                (fun _ -> back)
            command
                Secondary
                "Command"
                "rename"
                "Edit the session title"
                (ClientAction.OpenPanel PanelKind.Rename)
                privateSession
                (fun _ -> connected)
            command
                Secondary
                "Command"
                "fork"
                "Branch into a new chat"
                (ClientAction.ForkConversation)
                privateSession
                (fun _ -> fork)
            command
                Secondary
                "Command"
                "warnings"
                "Review alerts"
                (ClientAction.OpenPanel PanelKind.Notice)
                available
                (fun _ -> available)
            command Secondary "Command" "stop" "Stop the current reply" (ClientAction.StopAgent) available (fun _ ->
                stop)
            command
                Secondary
                "Command"
                "close"
                "End this chat"
                (ClientAction.OpenPanel PanelKind.Close)
                openSession
                (fun _ -> sessionControl)
            command
                Secondary
                "Command"
                "help"
                "Show keyboard shortcuts"
                (ClientAction.OpenShortcuts)
                available
                (fun _ -> available)
            command
                Secondary
                "Command"
                "stop-host"
                "Stop work in all chats"
                (ClientAction.QuitAgent)
                available
                (fun _ -> connected)
            command
                Secondary
                "Command"
                "answer"
                "Answer a question or approval"
                (ClientAction.OpenPanel PanelKind.Question)
                available
                (fun _ -> answer)
            command
                Secondary
                "Command"
                "permission-mode"
                "Cycle the permission mode"
                (ClientAction.CyclePermissionMode)
                privateSession
                (fun _ -> permission)
        ]

    let root = registry |> List.filter (fun command -> command.visibility = Root)

    let private commandKey =
        function
        | ClientAction.AskSideQuestion _ -> ClientAction.AskSideQuestion ""
        | ClientAction.AddDirectory _ -> ClientAction.AddDirectory ""
        | ClientAction.CompactContext _ -> ClientAction.CompactContext None
        | ClientAction.OpenThemePicker _ -> ClientAction.OpenThemePicker None
        | ClientAction.NewSession _ -> ClientAction.NewSession ""
        | ClientAction.OpenAvatarSettings _ -> ClientAction.OpenAvatarSettings AvatarSettingField.Model
        | action -> action

    let private find action =
        let key = commandKey action
        registry |> List.tryFind (fun command -> command.action = key)

    let category action =
        match find action with
        | Some command -> command.category
        | None ->
            match action with
            | ClientAction.SelectSession _ -> "Session"
            | ClientAction.SwitchModel _
            | ClientAction.SetBinding _ -> "Model"
            | ClientAction.Avatar _
            | ClientAction.OpenAvatarSettings _ -> "Avatar"
            | ClientAction.RestoreRecovered _
            | ClientAction.CopyRecovered _
            | ClientAction.RetryPending _
            | ClientAction.Reconnect -> "Recovery"
            | _ -> "Command"

    let private contextualSurfaceReason (state: ClientSnapshot) action =
        if state.activeGroup.IsNone then
            None
        else
            match action with
            | ClientAction.ForkBeforePrompt _
            | ClientAction.RewindPrompt _
            | ClientAction.CloseSession
            | ClientAction.RenameSession
            | ClientAction.OpenCall _
            | ClientAction.SwitchModel _
            | ClientAction.SetBinding _
            | ClientAction.SetShellMode _
            | ClientAction.SetShellSharing _
            | ClientAction.BrowseSetting _
            | ClientAction.BrowseTools
            | ClientAction.SearchHistory _
            | ClientAction.OpenPanel PanelKind.ModelPicker
            | ClientAction.InspectConversationItem _
            | ClientAction.ToggleDetails _
            | ClientAction.LoadHistory _
            | ClientAction.LoadRecordText _
            | ClientAction.CopyItem _ -> privateSession state
            | ClientAction.RestoreRecovered id
            | ClientAction.CopyRecovered id ->
                match state.drafts.TryFind id with
                | Some(PromptDraft.Recovered { surface = ActiveSurface.Session _ }) -> privateSession state
                | _ -> None
            | ClientAction.RetryPending id ->
                match state.pending.TryFind id with
                | Some { request = Request.Message _ } -> privateSession state
                | _ -> None
            | _ -> None

    let surfaceReason state action =
        match find action with
        | Some command -> command.surface state
        | None -> contextualSurfaceReason state action

    let private disabledReason state action command =
        command.surface state
        |> Option.orElseWith (fun () -> command.availability action state)

    let registeredReason state command =
        disabledReason state command.action command

    let reason state action =
        match find action with
        | Some command -> disabledReason state action command
        | None ->
            contextualSurfaceReason state action
            |> Option.orElseWith (fun () ->
                match action with
                | ClientAction.SetShellMode _ -> None
                | ClientAction.BrowseSetting(FormField.Session SettingField.Workdir) when
                    (ClientState.conversation state).session.IsNone
                    ->
                    None
                | _ -> connected state)

    let messageReason (state: ClientSnapshot) =
        match state.activeGroup with
        | Some view -> ClientGroups.postReason state view
        | None -> ClientDrafts.messageReason state.selected state

    let choice target (completion: CommandCompletion<ClientAction>) =
        match target with
        | None -> CommandCompletion.selected completion
        | Some action ->
            CommandCompletion.matches completion
            |> List.tryFind (fun item -> item.action = action)

    let omniCommands query =
        if String.IsNullOrWhiteSpace query then root else registry

    let slash (state: ClientSnapshot) =
        let ed = ClientState.composerEditor state

        if
            ClientState.shellMode state
            || state.interaction.historySearch.IsSome
            || ClientState.omniPaletteVisible state
            || not (ed.Text.StartsWith("/", StringComparison.Ordinal))
            || state.interaction.slashDismissed = Some ed.Text
            || state.panel.IsSome
            || state.interaction.reference.IsSome
            || state.interaction.shortcutsOpen
            || (state.interaction.avatar |> Option.exists _.uiHidden)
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
                        registry
                        |> List.map (fun command ->
                            {
                                name = command.name
                                description = command.purpose
                                disabledReason = registeredReason state command
                                action = command.action
                            })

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
                                    | ClientAction.AddDirectory _ -> ClientAction.AddDirectory argument
                                    | ClientAction.CompactContext _ when argument <> "" ->
                                        ClientAction.CompactContext(Some argument)
                                    | ClientAction.OpenThemePicker _ when argument <> "" ->
                                        ClientAction.OpenThemePicker(Some argument)
                                    | action -> action

                                { choice with
                                    action = action
                                    disabledReason = reason state action
                                })

                        name, choices

                let completion = CommandCompletion.ofSlashQuery query choices

                let count = CommandCompletion.matches completion |> List.length

                if count > 0 then
                    let index =
                        match state.interaction.composerTray with
                        | ComposerTray.Slash index -> ((index % count) + count) % count
                        | _ -> 0

                    Some(CommandCompletion.select index completion)
                elif after |> Seq.exists Char.IsWhiteSpace then
                    None
                else
                    Some completion
