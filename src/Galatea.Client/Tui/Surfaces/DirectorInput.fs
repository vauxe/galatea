namespace Galatea.Tui

open Galatea.Protocol
open Galatea.App.Common

[<NoComparison>]
type internal DirectorInput =
    {
        surface: ActiveSurface
        transitionMs: int64
        session: SessionDetail option
        sessionRefreshed: bool
        signals: DirectorSignals
        transportConnected: bool
        calls: CallSnapshot list
        items: DirectorItems
        groupStreams: Map<string, int>
        historyRequest: string option
        shellRunning: bool
        sending: bool
        compactRequest: string option
        cancelled: bool
        conditionError: bool
        hasQuestion: bool
        hasDestructiveConfirm: bool
        hasSetupPrompt: bool
        setupReaction: SetupWizard.Reaction option
        setupCompletedAt: int64 option
        typingComposer: bool
        browsing: bool
    }

module internal DirectorInput =
    let private activeSession (snapshot: ClientSnapshot) =
        match snapshot.activeGroup with
        | Some group ->
            group.snapshot.members
            |> List.sortBy (fun member_ ->
                if group.streams.ContainsKey member_.session_id then
                    0
                elif member_.state = Some SessionRunState.Running then
                    1
                elif member_.question.IsSome || member_.state = Some SessionRunState.Waiting then
                    2
                else
                    3)
            |> List.tryPick (fun member_ ->
                if
                    group.streams.ContainsKey member_.session_id
                    || member_.state = Some SessionRunState.Running
                    || member_.state = Some SessionRunState.Waiting
                    || member_.question.IsSome
                then
                    snapshot.sessions.detail member_.session_id
                else
                    None)
        | None -> ClientState.selectedSession snapshot

    let activeCharacterHint snapshot =
        let conversation = ClientState.conversation snapshot

        match snapshot.activeGroup, activeSession snapshot with
        | Some _, Some session ->
            Some session.binding.model,
            session.binding.provider
            |> Option.orElse (conversation.Provider(snapshot.sessions))
        | _ -> (conversation.Model(snapshot.sessions)), (conversation.Provider(snapshot.sessions))

    let resolveCompanion (snapshot: ClientSnapshot) =
        let model, provider = activeCharacterHint snapshot

        let hint =
            provider
            |> Option.bind (fun name ->
                snapshot.conversationDefaults
                |> Option.bind _.config.providers
                |> Option.bind (Map.tryFind name)
                |> Option.bind (fun dto -> ProviderPresets.characterForKindAndEndpoint dto.kind name dto.base_url))

        Galatea.Avatar.CompanionCatalog.resolve
            snapshot.preferences.companion.Mode
            model
            provider
            hint
            snapshot.companionPacks

    let private sessionFor (snapshot: ClientSnapshot) =
        activeSession snapshot
        |> Option.orElseWith (fun () ->
            snapshot.activeGroup
            |> Option.bind (fun group ->
                snapshot.director.session
                |> Option.filter (fun id ->
                    group.snapshot.members |> List.exists (fun member_ -> member_.session_id = id))
                |> Option.bind snapshot.sessions.detail))

    let private conversationFor session (snapshot: ClientSnapshot) =
        session
        |> Option.map (fun id -> ClientConversations.keyFor id snapshot)
        |> Option.bind snapshot.conversations.TryFind
        |> Option.defaultWith (fun () ->
            if snapshot.activeGroup.IsSome then
                ClientConversations.fresh snapshot.workdir
            else
                ClientState.conversation snapshot)

    let private sending (session: SessionDetail option) (snapshot: ClientSnapshot) =
        snapshot.pending
        |> Map.exists (fun _ pending ->
            match pending.request with
            | Request.Message message ->
                not message.context_only
                && (session
                    |> Option.exists (fun current ->
                        match message.target with
                        | MessageTarget.Session id -> id = current.session || pending.target = current.session
                        | MessageTarget.Selector(selector, _) -> current.parent.IsNone && selector = current.selector))
            | Request.Group(_, GroupRequest.Post(cid, _, _)) ->
                snapshot.activeGroup
                |> Option.exists (fun group -> group.snapshot.group_id = cid)
            | _ -> false)

    let private compactRequest session (snapshot: ClientSnapshot) =
        snapshot.pending
        |> Map.toList
        |> List.tryPick (fun (id, pending) ->
            match pending.request with
            | Request.Control(_, ControlRequest.Compact(target, _)) when Some target = session -> Some id
            | _ -> None)

    let project (snapshot: ClientSnapshot) =
        let session = sessionFor snapshot
        let sessionId = session |> Option.map _.session
        let conversation = conversationFor sessionId snapshot

        let panel =
            ComposerTray.visiblePanel snapshot
            |> Option.map (fun panel -> panel.state.meta)
            |> Option.defaultValue
                { PanelMeta.standard with
                    browsing = false
                }

        {
            surface = snapshot.active
            transitionMs = snapshot.nowMs
            session = session
            sessionRefreshed = sessionId |> Option.exists snapshot.sessions.live
            signals = snapshot.director
            transportConnected = snapshot.connected
            calls =
                sessionId
                |> Option.map (fun id -> ClientState.activeCalls id snapshot)
                |> Option.defaultValue []
            items = DirectorItems.observe conversation.items conversation.timeline.PreviousEdit snapshot.director.items
            groupStreams =
                snapshot.activeGroup
                |> Option.map (fun group ->
                    group.streams
                    |> Map.toSeq
                    |> Seq.map (fun (id, stream) -> "channel:" + id, ClientText.length stream.text)
                    |> Map.ofSeq)
                |> Option.defaultValue Map.empty
            historyRequest = conversation.historyRequest |> Option.map fst
            shellRunning = conversation.shellRunning.IsSome
            sending = sending session snapshot
            compactRequest = compactRequest sessionId snapshot
            cancelled = sessionId |> Option.exists (fun id -> ClientState.hasPendingCancel id snapshot)
            conditionError =
                snapshot.feedback.conditions
                |> Map.exists (fun _ condition ->
                    not condition.dismissed
                    && (condition.target.IsNone || condition.target = Some snapshot.active.target))
            hasQuestion = ClientState.hasQuestions snapshot
            hasDestructiveConfirm =
                panel.destructive
                || (session |> Option.bind _.question |> Option.exists QuestionSnapshot.isApproval)
                || (ClientState.groupQuestions snapshot
                    |> List.exists (fun (_, _, question) -> QuestionSnapshot.isApproval question))
            hasSetupPrompt = snapshot.setup.IsSome || ClientState.modelUnconfigured snapshot
            setupReaction = snapshot.setup |> Option.map SetupWizard.reaction
            setupCompletedAt = snapshot.setupCompletedAt
            typingComposer =
                (ClientState.composerEditor snapshot).Length > 0
                || (snapshot.activeGroup.IsNone && not conversation.attachments.IsEmpty)
                || snapshot.interaction.reference.IsSome
            browsing =
                (snapshot.panel |> Option.exists (fun panel -> panel.state.meta.browsing))
                || ClientState.omniPaletteVisible snapshot
                || snapshot.interaction.shortcuts.IsSome
                || snapshot.interaction.reference.IsSome
        }
