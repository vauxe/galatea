namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Avatar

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
        typingComposer: bool
        browsing: bool
    }

module internal DirectorInput =
    let private standalone =
        {
            surface = ActiveSurface.Session "setup"
            transitionMs = 0L
            session = None
            sessionRefreshed = false
            signals = DirectorSignals.empty
            transportConnected = true
            calls = []
            items = DirectorItems.empty
            historyRequest = None
            shellRunning = false
            sending = false
            compactRequest = None
            cancelled = false
            conditionError = false
            hasQuestion = false
            hasDestructiveConfirm = false
            hasSetupPrompt = true
            setupReaction = None
            typingComposer = false
            browsing = false
        }

    let setup wizard =
        { standalone with
            setupReaction = Some(SetupWizard.reaction wizard)
        }

    let private activeSession (snapshot: ClientSnapshot) =
        match snapshot.activeGroup with
        | Some group ->
            group.snapshot.members
            |> List.sortBy (fun member_ ->
                if member_.state = Some SessionRunState.Running then
                    0
                elif member_.question.IsSome || member_.state = Some SessionRunState.Waiting then
                    1
                else
                    2)
            |> List.tryPick (fun member_ ->
                if
                    member_.state = Some SessionRunState.Running
                    || member_.state = Some SessionRunState.Waiting
                    || member_.question.IsSome
                then
                    snapshot.sessions.detail member_.session_id
                else
                    None)
        | None -> ClientState.selectedSession snapshot

    let activeCharacterHint snapshot =
        let provider, model, _ =
            ClientState.conversationBinding snapshot (ClientState.conversation snapshot)

        match snapshot.activeGroup, activeSession snapshot with
        | Some _, Some session -> Some session.binding.model, session.binding.provider |> Option.orElse provider
        | _ -> model, provider

    let resolveCompanion (snapshot: ClientSnapshot) =
        let model, provider = activeCharacterHint snapshot

        let provider =
            provider
            |> Option.map (fun name ->
                name,
                snapshot.conversationDefaults
                |> Option.bind _.config.providers
                |> Option.bind (Map.tryFind name)
                |> Option.map (fun dto -> dto.kind, dto.base_url))

        CompanionCatalog.resolveForProvider snapshot.preferences.companion.Mode model provider snapshot.companionPacks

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
        |> Option.bind (fun key -> snapshot.conversations.TryFind key |> Option.map (fun view -> Some key, view))
        |> Option.defaultWith (fun () ->
            if snapshot.activeGroup.IsSome then
                None, ClientConversations.fresh snapshot.workdir
            else
                Some snapshot.selected, ClientState.conversation snapshot)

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
        let conversationKey, conversation = conversationFor sessionId snapshot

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
            historyRequest =
                conversationKey
                |> Option.bind (fun key -> ClientRequests.historyRead key snapshot)
                |> Option.map fst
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
            typingComposer =
                (ClientState.composerEditor snapshot).Length > 0
                || (snapshot.activeGroup.IsNone && not conversation.attachments.IsEmpty)
                || snapshot.interaction.reference.IsSome
            browsing =
                (snapshot.panel |> Option.exists (fun panel -> panel.state.meta.browsing))
                || ClientState.omniPaletteVisible snapshot
                || snapshot.interaction.shortcutsOpen
                || snapshot.interaction.reference.IsSome
        }
