namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol
open Galatea.Terminal

module internal ClientDrafts =
    open ClientConversations
    open ClientRequests
    open ClientDispatch

    let recoverMessage target (message: Message) admission (state: ClientSnapshot) =
        if message.context_only then
            state
        elif state.drafts.recovered.ContainsKey message.id then
            { state with
                drafts =
                    { state.drafts with
                        recovered =
                            state.drafts.recovered
                            |> Map.change message.id (Option.map (fun draft -> { draft with admission = admission })) } }
        elif isRestored message.id state then
            state
        else
            let submitted = state.drafts.submitted.TryFind message.id

            let editor, clearedVersion =
                submitted
                |> Option.bind _.editor
                |> Option.defaultValue (TextEditor(message.text), -1L)

            let references = submitted |> Option.map _.references |> Option.defaultValue []

            let markRecovered state =
                { state with
                    drafts =
                        { state.drafts with
                            submitted =
                                state.drafts.submitted
                                |> Map.change
                                    message.id
                                    (Option.map (fun draft -> { draft with recoveryPresented = true })) } }

            let key = (EditorKey.composer target false)
            let current = state.interaction.editors.TryFind key

            let canRestore =
                (state.conversations.TryFind target
                 |> Option.exists (fun view -> view.references.IsEmpty))
                && (current
                    |> Option.exists (fun value ->
                        value.Version = clearedVersion && value.Text = "" && clearedVersion >= 0L))

            if canRestore then
                let interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Add(key, editor) }

                let state =
                    change
                        target
                        (fun view ->
                            { view with
                                references = references @ view.references })
                        state

                { state with interaction = interaction } |> markRecovered
            else
                { state with
                    drafts =
                        { state.drafts with
                            recovered =
                                state.drafts.recovered.Add(
                                    message.id,
                                    { target = target
                                      text = message.text
                                      references = references
                                      editor = editor
                                      admission = admission }
                                ) } }
                |> markRecovered

    let markRetainedAdmission id admission (drafts: Map<string, RetainedNewerDraft>) =
        drafts
        |> Map.change
            id
            (Option.map (fun retained ->
                { retained with
                    recovered =
                        { retained.recovered with
                            admission = admission } }))

    let messageReason target (state: ClientSnapshot) =
        if not state.connected then
            Some "Disconnected; reconnect before sending."
        elif
            selectedSession { state with selected = target }
            |> Option.exists (fun session -> session.state = SessionRunState.Ended)
        then
            Some "This Session has ended. Start a new conversation to send a message."
        else
            None

    let beginMessage
        (target: string)
        (references: CapturedContent list)
        (id: string)
        (text: string)
        (origin: MessageOrigin)
        (capture: ShellCapture option)
        (state: ClientSnapshot)
        =
        let contextOnly = origin.shellDisplayId.IsSome

        match state.conversations.TryFind target, messageReason target state with
        | None, _ ->
            { state with
                feedback = localFeedback ClientOperation.Message "The originating conversation is unavailable." state },
            []
        | Some _, Some reason ->
            { state with
                feedback = localFeedback ClientOperation.Message reason state },
            []
        | Some _, None when not contextOnly && hasPendingCapture target state ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        ("Reference capture is still in progress. The draft has been kept; send after capture finishes.")
                        state },
            []
        | Some _, None when String.IsNullOrWhiteSpace text && (contextOnly || references.IsEmpty) -> state, []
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
                                 "Message exceeds the %d-byte UTF-8 limit. Shorten it or add a file reference; the draft and references were kept."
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
            + (state.queued |> Map.toSeq |> Seq.sumBy (snd >> List.length))
            >= messageAdmissionLimit
            ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        (if contextOnly then
                             "Too many messages are awaiting admission. Shell output remains local."
                         else
                             "Too many messages are awaiting admission. The draft has been kept; wait for receipts or resolve unconfirmed messages.")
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
                            Some view.workdir,
                            view.modelChoice.explicitValue,
                            view.effortChoice.explicitValue
                        )
                  text = text
                  attachments = []
                  captures = if contextOnly then [] else references |> List.map _.token
                  context_only = contextOnly
                  capture = capture }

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
                    let waiting = next.queued.TryFind target |> Option.defaultValue []

                    { next with
                        queued = next.queued.Add(target, waiting @ [ { message = message; origin = origin } ]) },
                    []
                elif contextOnly then
                    sendBackground target None (RequestContext.Message origin) (Request.Message message) next
                else
                    sendAs target None (RequestContext.Message origin) (Request.Message message) next

            if contextOnly then
                next, effects
            else
                let captured = references |> List.map _.token |> Set.ofList

                let next =
                    if references.IsEmpty then
                        next
                    else
                        change
                            target
                            (fun view ->
                                { view with
                                    references =
                                        view.references |> List.filter (fun r -> not (captured.Contains r.token)) })
                            next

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
                    drafts =
                        { next.drafts with
                            submitted =
                                next.drafts.submitted.Add(
                                    id,
                                    { references = references
                                      editor = None
                                      recoveryPresented = false }
                                ) } },
                effects

    let confirmAdmission id (pending: PendingRequest) (state: ClientSnapshot) =
        let wasRestored = isRestored id state

        let state =
            ClientPanels.reply pending id (fun panel -> { panel with request = None }) state

        let next =
            { state with
                pending = state.pending.Remove id
                messageOrder = state.messageOrder |> List.filter ((<>) id)
                drafts =
                    { state.drafts with
                        submitted = state.drafts.submitted.Remove id
                        recovered =
                            state.drafts.recovered
                            |> Map.change
                                id
                                (Option.map (fun draft ->
                                    { draft with
                                        admission = AdmissionState.Accepted }))
                        retainedNewer = markRetainedAdmission id AdmissionState.Accepted state.drafts.retainedNewer }
                feedback =
                    if wasRestored then
                        ClientFeedback.progress
                            "Admission confirmed. The restored draft remains in the composer; review it before sending again."
                            state.feedback
                    else
                        state.feedback }

        next

    let submitDraft id target editorKey text editorVersion references (state: ClientSnapshot) =
        let next, effects =
            beginMessage target references id text MessageOrigin.Composer None state

        let accepted =
            next.pending.ContainsKey id
            || (next.queued.TryFind target
                |> Option.exists (List.exists (fun queued -> queued.message.id = id)))

        if accepted then
            let editor =
                state.interaction.editors.TryFind editorKey
                |> Option.defaultWith (fun () -> TextEditor())

            let next, submittedEditor =
                if editor.Version = editorVersion && editor.Text = text then
                    let cleared = updateEditor editorKey (fun current -> current.Replace "") next
                    cleared, (editor, cleared.interaction.editors[editorKey].Version)
                else
                    next, (TextEditor(text), -1L)

            { next with
                drafts =
                    { next.drafts with
                        submitted =
                            next.drafts.submitted
                            |> Map.change
                                id
                                (Option.map (fun draft ->
                                    { draft with
                                        editor = Some submittedEditor })) } },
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
                        if pending.target = state.selected then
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
                        localFeedback ClientOperation.Retry "No unconfirmed request is available to retry." state
                    else
                        ClientFeedback.report
                            FeedbackOwner.Connection
                            (string<int64> (state.feedback.sequence + 1L))
                            None
                            "Reconnect before retrying admission. The request has not been resent."
                            state.feedback },
            []

    let restoreRecovered id (state: ClientSnapshot) =
        match state.drafts.recovered.TryFind id with
        | None ->
            { state with
                feedback = localFeedback ClientOperation.Recovery "Recovered message is unavailable." state },
            []
        | Some recovered when recovered.admission = AdmissionState.Accepted ->
            { state with
                feedback =
                    ClientFeedback.progress
                        ("Admission was confirmed. The message is already in the Session history.")
                        state.feedback },
            []
        | Some recovered ->
            let key = (EditorKey.composer recovered.target false)

            match state.conversations.TryFind recovered.target with
            | None ->
                { state with
                    feedback =
                        localFeedback ClientOperation.Recovery "The originating conversation is unavailable." state },
                []
            | Some _ when
                state.drafts.retainedNewer
                |> Map.exists (fun _ retained -> retained.recovered.target = recovered.target)
                ->
                { state with
                    feedback =
                        localFeedback
                            ClientOperation.Recovery
                            ("Return the retained newer draft before restoring another message.")
                            state },
                []
            | Some view ->
                let newer =
                    { recovered = recovered
                      editor = state.interaction.editors.TryFind key |> Option.defaultValue (TextEditor())
                      references = view.references }

                let state =
                    change
                        recovered.target
                        (fun view ->
                            { view with
                                references = recovered.references })
                        state

                { state with
                    interaction =
                        { state.interaction with
                            editors = state.interaction.editors.Add(key, recovered.editor) }
                    drafts =
                        { state.drafts with
                            recovered = state.drafts.recovered.Remove id
                            retainedNewer = state.drafts.retainedNewer.Add(id, newer) }
                    feedback =
                        ClientFeedback.progress
                            ("Recovered message restored. The newer draft can be returned.")
                            state.feedback },
                []

    let returnNewerDraft id (state: ClientSnapshot) =
        match state.drafts.retainedNewer.TryFind id with
        | None ->
            { state with
                feedback = localFeedback ClientOperation.Recovery "The newer draft is unavailable." state },
            []
        | Some retained ->
            let key = (EditorKey.composer retained.recovered.target false)

            match state.conversations.TryFind retained.recovered.target with
            | None ->
                { state with
                    feedback =
                        localFeedback ClientOperation.Recovery "The originating conversation is unavailable." state },
                []
            | Some view ->
                let current =
                    state.interaction.editors.TryFind key |> Option.defaultValue (TextEditor())

                let recovered =
                    { retained.recovered with
                        text = current.Text
                        editor = current
                        references = view.references }

                let next =
                    change
                        retained.recovered.target
                        (fun value ->
                            { value with
                                references = retained.references })
                        state

                { next with
                    interaction =
                        { next.interaction with
                            editors = next.interaction.editors.Add(key, retained.editor) }
                    drafts =
                        { next.drafts with
                            recovered = next.drafts.recovered.Add(id, recovered)
                            retainedNewer = next.drafts.retainedNewer.Remove id }
                    feedback =
                        ClientFeedback.progress
                            ("Newer draft returned. The recovered message remains available.")
                            next.feedback },
                []

    let copyRecovered id (state: ClientSnapshot) =
        match state.drafts.recovered.TryFind id with
        | Some recovered -> state, [ ClientEffect.Copy recovered.text ]
        | None ->
            { state with
                feedback = localFeedback ClientOperation.Recovery "Recovered message is unavailable." state },
            []
