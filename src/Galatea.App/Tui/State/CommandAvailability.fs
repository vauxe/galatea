namespace Galatea.Tui

open Galatea.Protocol

/// Explain local prerequisites without hiding commands or predicting backend admission.
module CommandAvailability =
    let messageReason (state: ClientSnapshot) =
        match state.activeChannel with
        | Some view -> ClientChannels.postReason state view
        | None -> ClientDrafts.messageReason state.selected state

    let private privatePanel =
        function
        | PanelKind.Tools
        | PanelKind.Close
        | PanelKind.Rename
        | PanelKind.Rewind
        | PanelKind.PromptHistory
        | PanelKind.Search
        | PanelKind.ModelPicker -> true
        | _ -> false

    let surfaceReason (state: ClientSnapshot) action =
        match state.active, action with
        | _, ClientAction.PasteImage -> ClientDrafts.attachmentReason state
        | ActiveSurface.Channel _,
          (ClientAction.AskSideQuestion _ | ClientAction.CompactContext _ | ClientAction.CyclePermissionMode | ClientAction.TogglePlanMode | ClientAction.ForkConversation | ClientAction.ForkBeforePrompt _ | ClientAction.RewindPrompt _ | ClientAction.ConfirmCloseSession | ClientAction.SubmitSessionTitle | ClientAction.SetBinding _ | ClientAction.SetShellMode _ | ClientAction.SetShellSharing _ | ClientAction.OpenModelSettings | ClientAction.BrowseSetting _ | ClientAction.BrowseTools | ClientAction.SearchHistory _ | ClientAction.OpenCall _ | ClientAction.InspectConversationItem _ | ClientAction.ToggleDetails _ | ClientAction.LoadHistory _ | ClientAction.LoadRecordText _ | ClientAction.CopyItem _) ->
            Some "Available in a private Session."
        | ActiveSurface.Channel _, (ClientAction.OpenPanel panel | ClientAction.SwitchPanel panel) when
            privatePanel panel
            ->
            Some "Available in a private Session."
        | ActiveSurface.Channel _, (ClientAction.RestoreRecovered id | ClientAction.CopyRecovered id) when
            match state.drafts.TryFind id with
            | Some(PromptDraft.Recovered { surface = ActiveSurface.Session _ }) -> true
            | _ -> false
            ->
            Some "Available in a private Session."
        | ActiveSurface.Channel _, ClientAction.RetryPending id when
            state.pending.TryFind id
            |> Option.exists (fun pending ->
                match pending.request with
                | Request.Message _ -> true
                | _ -> false)
            ->
            Some "Available in a private Session."
        | _ -> None

    let private otherReason (state: ClientSnapshot) action =
        let view = ClientState.conversation state

        let controlsSession =
            match action with
            | ClientAction.StopAgent
            | ClientAction.AskSideQuestion _
            | ClientAction.CompactContext _
            | ClientAction.CyclePermissionMode
            | ClientAction.TogglePlanMode
            | ClientAction.OpenPanel PanelKind.Close -> true
            | _ -> false

        let needsSession =
            controlsSession || action = ClientAction.OpenPanel PanelKind.Rewind

        match action with
        | ClientAction.AskSideQuestion "" -> Some "Type /btw followed by your question."
        | ClientAction.AskSideQuestion question when
            System.Text.Encoding.UTF8.GetByteCount question > ClientLimits.maxQuestionUtf8Bytes
            ->
            Some $"The side question exceeds %d{ClientLimits.maxQuestionUtf8Bytes} UTF-8 bytes."
        | ClientAction.CompactContext(Some focus) when
            System.Text.Encoding.UTF8.GetByteCount focus > ClientLimits.maxFocusUtf8Bytes
            ->
            Some $"The compaction focus exceeds %d{ClientLimits.maxFocusUtf8Bytes} UTF-8 bytes."
        | ClientAction.OpenExternalEditor -> ClientState.externalEditorReason state
        | ClientAction.Quit
        | ClientAction.PasteImage
        | ClientAction.NewSession _
        | ClientAction.OpenPanel PanelKind.Settings
        | ClientAction.OpenAvatarSettings _
        | ClientAction.SetShellMode _
        | ClientAction.OpenPanel PanelKind.Help
        | ClientAction.OpenPanel PanelKind.Status
        | ClientAction.OpenPanel PanelKind.Context
        | ClientAction.OpenPanel PanelKind.Notice -> None
        | ClientAction.ReturnToChannel ->
            if state.channelReturn.IsSome then
                None
            else
                Some "Open a member's Session from a channel first."
        | ClientAction.StopAgent when state.activeChannel.IsSome ->
            if (ClientState.runningChannelMembers state).IsEmpty then
                Some "No channel members are running."
            else
                None
        | ClientAction.CopyLatest when state.activeChannel.IsSome ->
            if
                (state.interaction.reader state.readerKey).Entries
                |> List.exists (fun entry -> entry.kind = TranscriptKind.AssistantMessage && entry.complete)
            then
                None
            else
                Some "There is no completed reply to copy."
        | ClientAction.CyclePermissionMode
        | ClientAction.TogglePlanMode when view.session.IsNone -> None
        | ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir) when view.session.IsNone -> None
        | ClientAction.ForkConversation when view.session.IsNone -> Some "Send a message before creating a fork."
        | ClientAction.CopyLatest ->
            if
                view.items
                |> Map.exists (fun _ item -> item.kind = ItemKind.Assistant && item.state = ItemState.Complete)
            then
                None
            else
                Some "There is no completed reply to copy."
        | ClientAction.OpenPanel PanelKind.Question ->
            if ClientState.hasQuestions state then
                None
            else
                Some "No question needs your attention."
        | _ when needsSession && view.session.IsNone -> Some "Send a message to start this chat."
        | _ when
            controlsSession
            && (ClientState.selectedSession state
                |> Option.exists (fun session -> session.state = SessionRunState.Closed))
            ->
            Some "This Session has ended."
        | _ when not state.connected -> Some "Reconnect first."
        | _ -> None

    let reason state action =
        surfaceReason state action
        |> Option.orElseWith (fun () -> otherReason state action)
