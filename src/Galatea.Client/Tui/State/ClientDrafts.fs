namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol
open Galatea.Terminal

module internal ClientDrafts =
    open ClientConversations
    open ClientRequests
    open ClientState

    let private available surface (state: ClientSnapshot) =
        match surface with
        | ActiveSurface.Session key -> state.conversations.ContainsKey key
        | ActiveSurface.Group cid -> (state.groupView cid).IsSome

    let visibleRecovery (draft: RecoveredDraft) (state: ClientSnapshot) =
        draft.surface = state.active || not (available draft.surface state)

    let private setAttachments surface attachments state =
        match surface with
        | ActiveSurface.Session target ->
            change
                target
                (fun view ->
                    if view.attachments = attachments then
                        view
                    else
                        { view with attachments = attachments })
                state
        | ActiveSurface.Group _ -> state

    let private vacant surface (state: ClientSnapshot) =
        (state.interaction.editor (EditorKey.prompt surface)).Length = 0
        && (match surface with
            | ActiveSurface.Session key ->
                state.conversations.TryFind key
                |> Option.forall (fun view -> view.attachments.IsEmpty)
            | ActiveSurface.Group _ -> true)

    let private attachmentLimit = 8

    let attachmentReason (state: ClientSnapshot) =
        if state.activeGroup.IsSome || shellMode state then
            Some "Images can be attached in private Session chat mode."
        elif state.interaction.exiting then
            Some "Exit is in progress."
        elif (conversation state).attachments.Length >= attachmentLimit then
            Some "A message can have up to eight images."
        else
            None

    let private readingClipboard = "Reading clipboard image…"

    let private attachmentError target text (state: ClientSnapshot) =
        { state with
            feedback = localFeedbackFor target ClientOperation.ClipboardImage text state
        }

    let startAttachment (state: ClientSnapshot) =
        match state.interaction.attachmentRead, attachmentReason state with
        | Some _, _ -> state, []
        | None, Some reason -> attachmentError state.active.target reason state, []
        | None, None ->
            let id, next = requestId (resolveLocal ClientOperation.ClipboardImage state)

            let read =
                {
                    id = id
                    target = state.selected
                    discard = false
                }

            { next with
                feedback = ClientFeedback.progress readingClipboard next.feedback
                interaction =
                    { next.interaction with
                        attachmentRead = Some read
                    }
            },
            [ ClientEffect.ReadAttachment id ]

    let private releaseAttachments (attachments: PendingAttachment list) =
        [
            let paths = attachments |> List.map _.path

            if not paths.IsEmpty then
                yield ClientEffect.ReleaseAttachments paths
        ]

    let finishAttachment id result (state: ClientSnapshot) =
        match state.interaction.attachmentRead with
        | Some read when read.id = id ->
            let next =
                { state with
                    feedback =
                        if state.feedback.transient = Some readingClipboard then
                            { state.feedback with progress = None }
                        else
                            state.feedback
                    interaction =
                        { state.interaction with
                            attachmentRead = None
                        }
                }

            match result, next.conversations.TryFind read.target with
            | Ok(Some image), Some view when not read.discard && view.attachments.Length < attachmentLimit ->
                change
                    read.target
                    (fun view ->
                        { view with
                            attachments = view.attachments @ [ image ]
                        })
                    next,
                []
            | Ok(Some image), _ -> next, releaseAttachments [ image ]
            | _, _ when read.discard -> next, []
            | Ok None, _ when next.active = ActiveSurface.Session read.target ->
                { next with
                    feedback = ClientFeedback.attention "No image in clipboard." next.feedback
                },
                []
            | Ok None, _ -> next, []
            | Error reason, _ -> attachmentError read.target reason next, []
        | _ ->
            state,
            (match result with
             | Ok(Some image) -> releaseAttachments [ image ]
             | _ -> [])

    let removeAttachments matches (state: ClientSnapshot) =
        if state.activeGroup.IsSome || shellMode state then
            state, []
        else
            let removed, kept = (conversation state).attachments |> List.partition matches
            setAttachments state.active kept state, releaseAttachments removed

    let clearAttachments (state: ClientSnapshot) =
        let attachmentRead =
            state.interaction.attachmentRead
            |> Option.map (fun read ->
                if
                    read.target = state.selected
                    && state.activeGroup.IsNone
                    && not (shellMode state)
                then
                    { read with discard = true }
                else
                    read)

        removeAttachments
            (fun _ -> true)
            { state with
                interaction =
                    { state.interaction with
                        attachmentRead = attachmentRead
                    }
            }

    let retain id surface editor attachments admission (state: ClientSnapshot) =
        let draft =
            {
                surface = surface
                editor = editor
                attachments = attachments
                admission = admission
            }

        { state with
            drafts = state.drafts.Add(id, PromptDraft.Recovered draft)
        }

    let recover id admission (state: ClientSnapshot) =
        match state.drafts.TryFind id with
        | Some(PromptDraft.Submitted(surface, submission)) ->
            let editor, clearedVersion =
                match submission with
                | SubmittedPrompt.Text(text, _) -> TextEditor text, None
                | SubmittedPrompt.Editor(editor, version, _) -> editor, version

            let key = EditorKey.prompt surface
            let current = state.interaction.editor key

            if
                available surface state
                && vacant surface state
                && (clearedVersion |> Option.forall ((=) current.Version))
            then
                let next =
                    state
                    |> ClientEditors.set key editor
                    |> setAttachments surface submission.attachments

                { next with
                    drafts = state.drafts.Remove id
                }
            else
                retain id surface editor submission.attachments admission state
        | Some(PromptDraft.Recovered draft) -> retain id draft.surface draft.editor draft.attachments admission state
        | None -> state

    let track id surface submission (state: ClientSnapshot) =
        { state with
            drafts = state.drafts.Add(id, PromptDraft.Submitted(surface, submission))
        }

    let messageReason target (state: ClientSnapshot) =
        if not state.connected then
            Some "Reconnect to send."
        elif
            selectedSession
                { state with
                    active = ActiveSurface.Session target
                }
            |> Option.bind _.group_id
            |> Option.isSome
        then
            Some "Post in the Group to message this Session."
        elif
            selectedSession
                { state with
                    active = ActiveSurface.Session target
                }
            |> Option.exists (fun session -> session.state = SessionRunState.Closed)
        then
            Some "This chat has ended. Start a new chat."
        else
            None

    let beginMessage (target: string) (id: string) (text: string) (origin: MessageOrigin) (state: ClientSnapshot) =
        let contextOnly = origin.shellDisplayId.IsSome

        let view = state.conversations.TryFind target

        let workdir =
            match view with
            | Some view when view.session.IsNone && (view.Workdir(state.sessions)) <> "" ->
                AbsolutePath.tryCreate (view.Workdir(state.sessions)) |> Result.map Some
            | _ -> Ok None

        match view, messageReason target state, workdir with
        | None, _, _ ->
            { state with
                feedback = localFeedback ClientOperation.Message "This chat is no longer available." state
            },
            []
        | Some _, Some reason, _ ->
            { state with
                feedback = localFeedback ClientOperation.Message reason state
            },
            []
        | Some view, None, _ when String.IsNullOrWhiteSpace text && (contextOnly || view.attachments.IsEmpty) ->
            state, []
        | Some _, None, _ when
            int64 text.Length > ClientLimits.maxMessageUtf8Bytes
            || int64 (Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes
            ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        (if contextOnly then
                             $"Shell output exceeds the {ClientLimits.maxMessageUtf8Bytes}-byte message limit and remains local."
                         else
                             $"Message exceeds the {ClientLimits.maxMessageUtf8Bytes}-byte UTF-8 limit. Shorten it or reference a file with @path; the draft was kept.")
                        state
            },
            []
        | Some _, None, _ when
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
                        state
            },
            []
        | Some _, None, Error _ ->
            { state with
                feedback =
                    localFeedback
                        ClientOperation.Message
                        "Enter an absolute working directory. Your draft was kept."
                        state
            },
            []
        | Some view, None, Ok workdir ->
            let creating =
                state.pending
                |> Map.exists (fun _ pending ->
                    pending.target = target
                    && match pending.request with
                       | Request.Message { target = MessageTarget.Selector _ } -> true
                       | _ -> false)

            let message =
                {
                    id = id
                    target =
                        match view.binding with
                        | Conversation.Bound session -> MessageTarget.Session session
                        | Conversation.Draft draft ->
                            MessageTarget.Selector(
                                target,
                                {
                                    workdir = workdir
                                    provider = draft.provider
                                    model = draft.model
                                    reasoning_effort = draft.effort
                                    profile = draft.setup.profile
                                    raw_prompt = draft.setup.rawPrompt
                                    tools = draft.setup.tools
                                    instructions = draft.setup.instructions
                                    permission_mode = draft.setup.permissionMode
                                    max_budget = None
                                }
                            )
                    text = text
                    attachments =
                        if contextOnly then
                            []
                        else
                            (view.attachments |> List.map _.path)
                    admission = MessageAdmission.Default
                    context_only = contextOnly
                }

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
                                queued = view.queued @ [ { message = message; origin = origin } ]
                            })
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
                                    ))
                        }

                let surface = ActiveSurface.Session target

                { next with feedback = feedback }
                |> setAttachments surface []
                |> track id surface (SubmittedPrompt.Text(text, view.attachments)),
                effects

    let confirmAdmission id (pending: PendingRequest) (state: ClientSnapshot) =
        let restored =
            not (state.drafts.ContainsKey id)
            && match pending.request with
               // A submitted prompt leaves this map when its contents return to an editor.
               | Request.Message message -> not message.context_only
               | _ -> false

        { state with
            pending = state.pending.Remove id
            messageOrder = state.messageOrder |> List.filter ((<>) id)
            drafts = state.drafts.Remove id
            feedback =
                if restored then
                    ClientFeedback.progress
                        "Your message went through. Check the restored draft before sending it again."
                        state.feedback
                else
                    state.feedback
        }

    let acceptedAttachments paths target (state: ClientSnapshot) =
        if List.isEmpty paths then
            state, []
        else
            let next =
                change
                    target
                    (fun view ->
                        { view with
                            attachments =
                                view.attachments
                                |> List.filter (fun image -> not (List.contains image.path paths))
                        })
                    state

            next, [ ClientEffect.ReleaseAttachments paths ]

    let holdsAttachment path (state: ClientSnapshot) =
        let contains = List.exists (fun (image: PendingAttachment) -> image.path = path)

        (state.conversations
         |> Map.exists (fun _ view ->
             contains view.attachments
             || (view.queued
                 |> List.exists (fun queued -> List.contains path queued.message.attachments))))
        || (state.drafts
            |> Map.exists (fun _ draft ->
                match draft with
                | PromptDraft.Submitted(_, submitted) -> contains submitted.attachments
                | PromptDraft.Recovered recovered -> contains recovered.attachments))
        || (state.pending
            |> Map.exists (fun _ pending ->
                match pending.request with
                | Request.Message message -> List.contains path message.attachments
                | _ -> false))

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

            let surface = ActiveSurface.Session target

            let submitted =
                SubmittedPrompt.Editor(submittedEditor, clearedVersion, state.conversations[target].attachments)

            track id surface submitted next, effects
        else
            next, effects

    let retryPending id (state: ClientSnapshot) =
        match state.pending.TryFind id with
        | Some pending when state.connected && pending.unconfirmed ->
            match pending.request with
            | Request.Message _
            | Request.Group(_, GroupRequest.Post _)
            | Request.AnswerPayload _ ->
                { state with
                    pending = state.pending.Add(id, { pending with unconfirmed = false })
                    feedback =
                        if pending.target = state.active.target then
                            { state.feedback with
                                actionOwner = Some(requestOwner pending)
                            }
                        else
                            state.feedback
                },
                [ ClientEffect.Send pending.request ]
            | _ -> state, []
        | Some _ when state.connected -> state, []
        | _ ->
            { state with
                feedback =
                    if state.connected then
                        localFeedback ClientOperation.Retry "No unconfirmed message to retry." state
                    else
                        ClientFeedback.report
                            FeedbackOwner.Connection
                            (string<int64>(state.feedback.sequence + 1L))
                            None
                            "Reconnect to retry your message."
                            state.feedback
            },
            []

    let restoreRecovered id (state: ClientSnapshot) =
        match state.drafts.TryFind id with
        | Some(PromptDraft.Recovered draft) ->
            let surface =
                if available draft.surface state then
                    draft.surface
                else
                    state.active

            let key = EditorKey.prompt surface

            if not draft.attachments.IsEmpty && surface.IsGroup then
                validationFailed ClientOperation.Recovery "Open a private Session to restore an image draft." state
            elif vacant surface state then
                let next =
                    state
                    |> ClientEditors.set key draft.editor
                    |> setAttachments surface draft.attachments

                let restored =
                    { next with
                        drafts = state.drafts.Remove id
                    }

                let feedback =
                    if
                        restored.recoveredDrafts
                        |> List.exists (fun (_, other) -> other.surface = draft.surface)
                    then
                        restored.feedback
                    else
                        ClientFeedback.resolve
                            (localOwner draft.surface.target ClientOperation.Recovery)
                            restored.feedback

                { restored with
                    feedback = ClientFeedback.confirm "Recovered message restored." feedback
                },
                []
            else
                validationFailed
                    ClientOperation.Recovery
                    "The composer has a draft. Copy the recovered message or clear the composer first."
                    state
        | _ -> validationFailed ClientOperation.Recovery "Recovered message is unavailable." state

    let copyRecovered id (state: ClientSnapshot) =
        match state.drafts.TryFind id with
        | Some(PromptDraft.Recovered draft) -> state, [ ClientEffect.Copy(state.active.target, draft.editor.Text) ]
        | _ ->
            { state with
                feedback = localFeedback ClientOperation.Recovery "Recovered message is unavailable." state
            },
            []
