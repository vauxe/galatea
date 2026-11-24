namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol
open Galatea.Terminal

module internal ClientDrafts =
    open ClientConversations
    open ClientRequests
    open ClientState

    let recoverMessage target (message: Message) admission (state: ClientSnapshot) =
        let id = message.id

        match state.drafts.TryFind id with
        | Some(PromptDraft.Submitted(original, clearedVersion)) ->
            let editor = original |> Option.defaultWith (fun () -> TextEditor message.text)
            let key = EditorKey.Message target
            let current = state.interaction.editor key

            if current.Length = 0 && (clearedVersion |> Option.forall ((=) current.Version)) then
                { ClientEditors.set key editor state with
                    drafts = state.drafts.Remove id }
            else
                let draft =
                    { target = target
                      editor = editor
                      admission = admission }

                { state with
                    drafts = state.drafts.Add(id, PromptDraft.Recovered draft) }
        | Some(PromptDraft.Recovered draft) ->
            { state with
                drafts = state.drafts.Add(id, PromptDraft.Recovered { draft with admission = admission }) }
        | None -> state

    let messageReason target (state: ClientSnapshot) =
        if not state.connected then
            Some "Reconnect to send."
        elif
            selectedSession
                { state with
                    active = ActiveSurface.Session target }
            |> Option.exists (fun session -> session.state = SessionRunState.Closed)
        then
            Some "This chat has ended. Start a new chat."
        else
            None

    let beginMessage (target: string) (id: string) (text: string) (origin: MessageOrigin) (state: ClientSnapshot) =
        let contextOnly = origin.shellDisplayId.IsSome

        match state.conversations.TryFind target, messageReason target state with
        | None, _ ->
            { state with
                feedback = localFeedback ClientOperation.Message "This chat is no longer available." state },
            []
        | Some _, Some reason ->
            { state with
                feedback = localFeedback ClientOperation.Message reason state },
            []
        | Some _, None when String.IsNullOrWhiteSpace text -> state, []
        | Some _, None when
            int64 text.Length > ClientLimits.maxMessageUtf8Bytes
            || int64 (Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes
            ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        (if contextOnly then
                             sprintf
                                 "Shell output exceeds the %d-byte message limit and remains local."
                                 ClientLimits.maxMessageUtf8Bytes
                         else
                             sprintf
                                 "Message exceeds the %d-byte UTF-8 limit. Shorten it or reference a file with @path; the draft was kept."
                                 ClientLimits.maxMessageUtf8Bytes)
                        state },
            []
        | Some _, None when
            (state.pending
             |> Map.toSeq
             |> Seq.sumBy (fun (_, pending) ->
                 match pending.request with
                 | Request.Message _ -> 1
                 | _ -> 0))
            + (state.conversations |> Map.values |> Seq.sumBy (fun view -> view.queued.Length))
            >= messageAdmissionLimit
            ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        (if contextOnly then
                             "Too many messages are waiting for confirmation. Shell output was kept here."
                         else
                             "Too many messages are waiting for confirmation. Your draft was kept.")
                        state },
            []
        | Some view, None ->
            let creating =
                state.pending
                |> Map.exists (fun _ pending ->
                    pending.target = target
                    && match pending.request with
                       | Request.Message { target = MessageTarget.Selector _ } -> true
                       | _ -> false)

            let message =
                { id = id
                  target =
                    match view.session with
                    | Some session -> MessageTarget.Session session
                    | None ->
                        MessageTarget.Selector(
                            target,
                            { view.setup with
                                workdir = Some view.workdir
                                provider = view.providerChoice.explicitValue
                                model = view.modelChoice.explicitValue
                                reasoning_effort = view.effortChoice.explicitValue }
                        )
                  text = text
                  attachments = []
                  context_only = contextOnly }

            let label =
                if contextOnly then
                    "User shell · sharing"
                else
                    "You · sending"

            let next =
                match origin.shellDisplayId with
                | Some _ -> shellDelivery target origin ItemState.Sharing state
                | None ->
                    add
                        target
                        (item ("pending:" + id) ItemKind.User label text ClientItemSource.Local ItemState.Sending)
                        state

            let next, effects =
                if creating then
                    change
                        target
                        (fun view ->
                            { view with
                                queued = view.queued @ [ { message = message; origin = origin } ] })
                        next,
                    []
                elif contextOnly then
                    sendBackground target None (RequestContext.Message origin) (Request.Message message) next
                else
                    sendAs target None (RequestContext.Message origin) (Request.Message message) next

            if contextOnly then
                next, effects
            else
                // A new submission deliberately supersedes recovered delivery failures in
                // that draft. Unresolved operations in other drafts remain owned there.
                let feedback =
                    if effects.IsEmpty then
                        next.feedback
                    else
                        { next.feedback with
                            conditions =
                                next.feedback.conditions
                                |> Map.filter (fun owner condition ->
                                    not (
                                        (match owner with
                                         | FeedbackOwner.Message _ -> true
                                         | _ -> false)
                                        && condition.target = Some target
                                    )) }

                { next with
                    feedback = feedback
                    drafts = next.drafts.Add(id, PromptDraft.Submitted(None, None)) },
                effects

    let confirmAdmission id (pending: PendingRequest) (state: ClientSnapshot) =
        let restored = admissionUnknown id state && not (state.drafts.ContainsKey id)

        let next = ClientPanels.complete pending id state

        { next with
            pending = next.pending.Remove id
            messageOrder = next.messageOrder |> List.filter ((<>) id)
            drafts = next.drafts.Remove id
            feedback =
                if restored then
                    ClientFeedback.progress
                        "Your message went through. Check the restored draft before sending it again."
                        next.feedback
                else
                    next.feedback }

    let submitDraft id target editorKey text editorVersion (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Message state
        let next, effects = beginMessage target id text MessageOrigin.Composer state

        let accepted =
            next.pending.ContainsKey id
            || (next.conversations[target].queued
                |> List.exists (fun queued -> queued.message.id = id))

        if accepted then
            let editor = state.interaction.editor editorKey

            let next, submittedEditor, clearedVersion =
                if editor.Version = editorVersion && editor.Text = text then
                    let cleared = editor.Replace ""
                    updateEditor editorKey (fun _ -> cleared) next, editor, Some cleared.Version
                else
                    next, TextEditor text, None

            { next with
                drafts = next.drafts.Add(id, PromptDraft.Submitted(Some submittedEditor, clearedVersion)) },
            effects
        else
            next, effects

    let retryPending id (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some pending when state.connected ->
            match pending.request with
            | Request.Message _
            | Request.Answer _ ->
                { state with
                    feedback =
                        if pending.target = state.active.target then
                            { state.feedback with
                                actionOwner = Some(requestOwner pending) }
                        else
                            state.feedback },
                [ ClientEffect.Send pending.request ]
            | _ -> state, []
        | _ ->
            { state with
                feedback =
                    if state.connected then
                        localFeedback ClientOperation.Retry "No unconfirmed message to retry." state
                    else
                        ClientFeedback.report
                            FeedbackOwner.Connection
                            (string<int64> (state.feedback.sequence + 1L))
                            None
                            "Reconnect to retry your message."
                            state.feedback },
            []

    let restoreRecovered id (state: ClientSnapshot) =
        match state.drafts.TryFind id with
        | Some(PromptDraft.Recovered draft) ->
            let key = EditorKey.Message draft.target

            if (state.interaction.editor key).Length = 0 then
                { ClientEditors.set key draft.editor state with
                    drafts = state.drafts.Remove id
                    feedback = ClientFeedback.progress "Recovered message restored." state.feedback },
                []
            else
                validationFailed
                    ClientOperation.Recovery
                    "The composer has a draft. Copy the recovered message or clear the composer first."
                    state
        | _ -> validationFailed ClientOperation.Recovery "Recovered message is unavailable." state

    let copyRecovered id (state: ClientSnapshot) =
        match state.drafts.TryFind id with
        | Some(PromptDraft.Recovered draft) -> state, [ ClientEffect.Copy(draft.target, draft.editor.Text) ]
        | _ ->
            { state with
                feedback = localFeedback ClientOperation.Recovery "Recovered message is unavailable." state },
            []
