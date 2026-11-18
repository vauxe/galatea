namespace Galatea.Runtime

open System
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Json
open StoreRecords

/// The stored form of a user's answer to an approval question.
type ApprovalAnswer = { question_id: string; answer: string }

[<AutoOpen>]
module ToolApprovalStore =
    // Original guidance is retained separately from the working transcript. Missing evidence fails closed.
    let private evidence transaction session approval =
        let rec ancestry seen id =
            if Set.contains id seen || Set.count seen >= 32 then
                Dispatch.reject "Review ancestry exceeds its bound."

            let current =
                effectiveSessionIn transaction id
                |> Option.defaultWith (fun () -> Dispatch.reject "Review Session is unavailable.")

            current
            :: (current.assignment
                |> Option.map (fun assignment -> ancestry (Set.add id seen) assignment.parent)
                |> Option.defaultValue [])

        let sessions = ancestry Set.empty session

        // Definition sources change on explicit replacement, not on waiting or completion.
        let goals =
            sessions
            |> List.choose (fun current ->
                GoalRecords.read transaction current.id
                |> Option.map (fun goal ->
                    let source =
                        scalar
                            transaction
                            $"SELECT json_extract(metadata, '%s{StorePath.Entry.source}') FROM entries WHERE id = @id;"
                            [ "@id", box (EntryId.toText goal.source) ]
                        |> function
                            | :? string as source -> source
                            | _ -> Dispatch.reject "Goal authorization source is unavailable."

                    {| session = current.id
                       source_entry = goal.source
                       source = source
                       state = GoalState.key goal.state
                       definition = goal.definition |}))

        let guidance =
            query
                transaction
                $"SELECT payload FROM entries WHERE session_id IN (SELECT value FROM json_each(@sessions)) AND retired = 0 AND (json_extract(metadata, '%s{StorePath.Entry.source}') = 'user' OR json_extract(metadata, '%s{StorePath.Entry.source}') LIKE 'session:%%') AND id NOT IN (SELECT json_extract(metadata, '%s{StorePath.Call.answerEntry}') FROM calls WHERE id = @approval AND json_extract(metadata, '%s{StorePath.Call.answerEntry}') IS NOT NULL) ORDER BY position;"
                [ "@approval", box (CallId.toText approval)
                  "@sessions",
                  box (
                      sessions
                      |> List.map (fun item -> SessionId.toText item.id)
                      |> JsonSerializer.Serialize
                  ) ]
                (fun reader ->
                    if reader.IsDBNull 0 then
                        Dispatch.reject "Original review guidance is no longer retained."

                    Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))

        let revision =
            Serialization.encode (
                sessions |> List.map (fun value -> value.id, value.binding, value.assignment),
                guidance,
                goals
                |> List.map (fun goal -> goal.session, goal.source_entry, goal.source, goal.definition)
            )
            |> ContentDigest.compute
            |> ContentDigest.toText

        revision, (guidance, goals)

    let private executionBlocked transaction session =
        let controls = dispatchControlsIn transaction session
        not (ControlState.permitsDispatch controls)

    let private awaitReady (store: Store) (cancellation: CancellationToken) sample =
        store.WaitUntil(
            (fun () ->
                match sample () with
                | Error reason -> Some(Error reason)
                | Ok(Some ready) -> Some(Ok ready)
                | Ok None -> None),
            cancellation
        )

    let private registerApproval transaction session request hostInstance mode needsReview =
        requireAdmission transaction
        let call, state = callIn transaction request
        validateBinding transaction session call.binding

        if
            call.session <> session
            || state <> CallState.Running
            || callCancelled transaction call
        then
            Dispatch.reject "Approval requires a running, uncancelled request in this Session."

        if toolApprovalIn transaction request |> Option.isSome then
            Dispatch.reject "This action has already entered authorization."

        if
            mode = ApprovalMode.User
            && needsReview
            && (pendingQuestionDataIn transaction session UserQuestions.maximumPending).Length
               >= UserQuestions.maximumPending
        then
            Dispatch.reject "There are already 32 unanswered questions."

        execute
            transaction
            $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.approvalHost}', json(@host)) AS BLOB) WHERE id = @id;"
            [ "@id", box (CallId.toText request); "@host", Database.json hostInstance ]
        |> ignore

        setToolApprovalIn
            transaction
            request
            { reviewer = mode
              status =
                if mode = ApprovalMode.Model then
                    ApprovalStatus.Reviewing
                else
                    ApprovalStatus.AwaitingUser
              rationale = ""
              position = nextPosition transaction }

        call

    let private taskGrant transaction session hostInstance (authority: ToolAuthority) =
        let root = rootSessionIn transaction session

        match ControlState.boundary (dispatchControlsIn transaction root) with
        | CancelBoundary.Everything -> None
        | CancelBoundary.Through cancelled ->
            query
                transaction
                $"SELECT id FROM calls WHERE session_id = @root AND position > @cancel AND payload IS NOT NULL AND cancelled = 0 AND json_extract(metadata, '%s{StorePath.Call.toolAuthorityTaskScope}') = 1 AND json_extract(metadata, '%s{StorePath.Call.toolAuthorityIdentity}') = @identity AND json_extract(metadata, '%s{StorePath.Call.toolAuthorityToolName}') = @tool AND json_extract(metadata, '%s{StorePath.Call.authorizationSource}') IS NULL AND json_extract(metadata, '%s{StorePath.Call.executionCall}') = id AND json_extract(metadata, '%s{StorePath.Call.approvalHost}') = @host AND json_extract(metadata, '%s{StorePath.Call.approvalStatus}') = 'approved' ORDER BY position DESC LIMIT 1;"
                [ "@root", box (SessionId.toText root)
                  "@cancel", box cancelled
                  "@identity", box authority.identity
                  "@tool", box authority.declaration.name
                  "@host", box hostInstance ]
                (fun reader ->
                    CallId.tryParse (reader.GetString 0)
                    |> Result.mapError _.Message
                    |> Dispatch.rejectOnError)
            |> List.tryHead
            |> Option.filter (fun id ->
                let source, _ = callIn transaction id

                match authorizationActionIn transaction id with
                | AuthorizationAction.Tool(scope, _) ->
                    scope.authority = authority
                    && not (callCancelled transaction source)
                    && source.binding = (effectiveSessionIn transaction root |> Option.get).binding
                | _ -> false)

    let private fitReviewRequest
        maximumBytes
        maxOutputTokens
        windowTokens
        remainingTokens
        (payload: TranscriptItem list -> string)
        (makeRequest: TranscriptItem list -> TurnRequest)
        transcript
        =
        let fits items =
            int64 (Utf8.byteCount (payload items)) <= maximumBytes
            && Context.fits windowTokens (Context.estimate (makeRequest items)) maxOutputTokens

        if not (fits []) then
            Error "Original authorization exceeds the configured review context capacity. Use user approval."
        else
            let rec recent selected remaining =
                match remaining with
                | item :: rest when fits (item :: selected) -> recent (item :: selected) rest
                | _ -> selected

            let request = makeRequest (recent [] (List.rev transcript))
            let estimated = Context.estimate request

            if Context.fits remainingTokens estimated maxOutputTokens then
                Ok(request, estimated + maxOutputTokens)
            else
                Error "Review incomplete: token reservation budget exhausted."

    let private beginReviewIn transaction approval round (parent: Call) (request: TurnRequest) now =
        let call =
            { id =
                if round = 0 then
                    ToolApprovalReview.callId approval
                else
                    CallId.derive [ "host-review"; CallId.toText approval; string<int> round ]
                    |> Result.mapError _.Message
                    |> Dispatch.rejectOnError
              session = parent.session
              position = nextPosition transaction
              parent = Some approval
              target = CallTarget.Model
              binding = request.binding
              resources = CallResources.subscription }

        beginModelIn transaction None call request now |> ignore

        execute
            transaction
            $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.purpose}', json(@purpose)) AS BLOB) WHERE id = @id;"
            [ "@id", box (CallId.toText call.id)
              "@purpose", Database.json (CallPurpose.key CallPurpose.HostReview) ]
        |> ignore

        execute
            transaction
            $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.reviewCall}', json(@review)) AS BLOB) WHERE id = @id;"
            [ "@id", box (CallId.toText approval); "@review", Database.json call.id ]
        |> ignore

        call

    type Store with
        member this.RegisterHostExecution(session, request, hostInstance: string, mode: ApprovalMode, ?launch: CallId) =
            this.Transact(fun transaction ->
                let call = registerApproval transaction session request hostInstance mode true

                let action =
                    match call.target, launch with
                    | CallTarget.Tool(tool, _), None when tool.name = "shell" ->
                        let command = HostExecutionRequest.decode tool.arguments |> Dispatch.rejectOnError

                        let root =
                            rootSessionIn transaction session
                            |> effectiveSessionIn transaction
                            |> Option.get

                        if Utf8.byteCount root.binding.workingDirectory > 4096 then
                            Dispatch.reject "Host workspace path exceeds 4096 UTF-8 bytes."

                        HostExecutionAction.Run(command, root.binding.workingDirectory)
                    | CallTarget.Tool(tool, _), Some launch when tool.name = "shell" ->
                        let owner, _ = callIn transaction launch

                        if owner.session <> session || callCancelled transaction owner then
                            Dispatch.reject "Host process is unavailable or belongs to another Session."

                        let issued =
                            scalar
                                transaction
                                $"SELECT json_extract(metadata, '%s{StorePath.Call.approvalHost}') FROM calls WHERE id = @id AND json_extract(metadata, '%s{StorePath.Call.executionCall}') = @id;"
                                [ "@id", box (CallId.toText launch) ]

                        if issued <> box hostInstance then
                            Dispatch.reject "Host process approval belongs to a different backend."

                        let origin = hostActionIn transaction launch

                        if origin.input.IsSome then
                            Dispatch.reject "Expected a process launch."

                        let input, reason =
                            HostExecutionRequest.decodeInput tool.arguments |> Dispatch.rejectOnError

                        HostExecutionAction.Input(
                            launch,
                            { origin.request with reason = reason },
                            origin.workspace,
                            input
                        )
                    | _ -> Dispatch.reject "Expected a host execution request."

                // Model authorization is independent of question rendering.
                if mode = ApprovalMode.User then
                    HostExecutionAction.question request action |> ignore

                match action with
                | HostExecutionAction.Run(_, workspace) ->
                    execute
                        transaction
                        $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.hostWorkspace}', json(@value)) AS BLOB) WHERE id = @id;"
                        [ "@id", box (CallId.toText request); "@value", Database.json workspace ]
                    |> ignore
                | HostExecutionAction.Input(launch, _, _, _) ->
                    execute
                        transaction
                        $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.hostLaunch}', json(@value)) AS BLOB) WHERE id = @id;"
                        [ "@id", box (CallId.toText request); "@value", Database.json launch ]
                    |> ignore

                ())

        member this.RegisterToolAuthorization
            (session, request, hostInstance: string, mode, authority: ToolAuthority, taskScope)
            =
            this.Transact(fun transaction ->
                let source =
                    if taskScope then
                        taskGrant transaction session hostInstance authority
                    else
                        None

                let call =
                    registerApproval transaction session request hostInstance mode source.IsNone

                let tool =
                    match call.target with
                    | CallTarget.Tool(tool, _) when tool.name = authority.declaration.name -> tool
                    | _ -> Dispatch.reject "Tool authority does not match the retained invocation."

                if
                    String.IsNullOrWhiteSpace authority.identity
                    || String.IsNullOrWhiteSpace authority.boundary
                    || Utf8.byteCount authority.boundary > 8192
                    || (Serialization.encode authority.declaration).Length > 16384
                    || Utf8.byteCount (ExactText.value tool.arguments) > 16384
                then
                    Dispatch.reject "Tool authority or arguments exceed the review contract."

                let root = rootSessionIn transaction session

                let scope =
                    { authority = authority
                      taskScope = taskScope
                      workspace = (effectiveSessionIn transaction root |> Option.get).binding.workingDirectory }

                if mode = ApprovalMode.User && source.IsNone then
                    AuthorizationAction.question request (AuthorizationAction.Tool(scope, tool))
                    |> ignore

                if taskScope && root <> session && source.IsNone then
                    Dispatch.reject
                        "A child cannot expand task authority. Ask the root Session to authorize this scope first."

                execute
                    transaction
                    $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.toolAuthority}', json(@scope)) AS BLOB) WHERE id = @id;"
                    [ "@id", box (CallId.toText request); "@scope", Database.json scope ]
                |> ignore

                match source with
                | None -> true
                | Some source ->
                    let original = toolApprovalIn transaction source |> Option.get

                    execute
                        transaction
                        $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.authorizationSource}', json(@source)) AS BLOB) WHERE id = @id;"
                        [ "@id", box (CallId.toText request); "@source", Database.json source ]
                    |> ignore

                    setToolApprovalIn
                        transaction
                        request
                        { original with
                            rationale = "Using existing task authorization for " + authority.declaration.name + "."
                            position = nextPosition transaction }

                    false)

        member private this.TryBeginToolReview
            (
                approval,
                hostInstance: string,
                limits: ContentLimits,
                policy: string,
                windowTokens: int64,
                tools: ToolDeclaration list,
                history: TranscriptItem list,
                round: int,
                remainingAttempts: int,
                remainingTokens: int64,
                now
            ) =
            this.Transact(fun transaction ->
                requireAdmission transaction
                let parent, state = callIn transaction approval

                if state <> CallState.Running || callCancelled transaction parent then
                    Dispatch.reject "Host request is no longer active."

                if
                    executionBlocked transaction parent.session
                    || modelInFlightIn transaction parent.session
                    || not (providerCapacityIn transaction)
                then
                    None
                else
                    let command = authorizationActionIn transaction approval

                    let issued =
                        scalar
                            transaction
                            $"SELECT json_extract(metadata, '%s{StorePath.Call.approvalHost}') FROM calls WHERE id = @id AND json_extract(metadata, '%s{StorePath.Call.approvalReviewer}') = 'model';"
                            [ "@id", box (CallId.toText approval) ]

                    if issued <> box hostInstance then
                        Dispatch.reject "Tool review belongs to a different backend."

                    validateBinding transaction parent.session parent.binding
                    let revision, (guidance, goals) = evidence transaction parent.session approval

                    let registered =
                        scalar
                            transaction
                            $"SELECT json_extract(metadata, '%s{StorePath.Call.reviewRevision}') FROM calls WHERE id = @id;"
                            [ "@id", box (CallId.toText approval) ]

                    let refreshed = registered <> box revision

                    if refreshed && remainingAttempts <= 0 then
                        Dispatch.reject "Review incomplete: attempt limit reached after evidence changed."

                    let history = if refreshed then [] else history

                    execute
                        transaction
                        $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.reviewRevision}', json(@revision)) AS BLOB) WHERE id = @id;"
                        [ "@id", box (CallId.toText approval); "@revision", Database.json revision ]
                    |> ignore

                    let transcript, _ = SessionContext.read transaction parent.session

                    let operating =
                        parent.parent
                        |> Option.bind (fun id -> (observationIn transaction id).request)
                        |> Option.map _.prefix

                    // Preserve original authorization. Use remaining capacity for recent working evidence.
                    let payload items =
                        Serialization.encode
                            {| original_guidance = guidance
                               goal_guidance = goals
                               operating_context = operating
                               working_transcript = items
                               omitted_transcript_items = transcript.Length - List.length items
                               planned_command = AuthorizationAction.evidence command |}
                        |> Utf8.decode

                    let binding =
                        { parent.binding with
                            tools = tools |> List.map _.name |> Set.ofList }

                    let makeRequest items =
                        { facts =
                            { session = parent.session
                              purpose = ModelPurpose.Respond
                              binding = binding
                              imageDetailPolicy = ImageDetailPolicy.PerImage
                              prefix = content limits policy
                              prefixDigest = ContentDigest.compute (Utf8.encode policy) |> ContentDigest.toText
                              tools = tools
                              inputs = [] }
                          conversation =
                            [ TranscriptItem.Input(
                                  InputSource.Runtime "host-review-evidence",
                                  content limits (payload items)
                              ) ]
                            @ history
                          envelopes = [] }

                    let request, tokenReservation =
                        fitReviewRequest
                            limits.maxInlineUtf8Bytes
                            transaction.limits.maxOutputTokens
                            windowTokens
                            remainingTokens
                            payload
                            makeRequest
                            transcript
                        |> Dispatch.rejectOnError

                    let call = beginReviewIn transaction approval round parent request now

                    Some
                        { call = call
                          request = request
                          tokenReservation = tokenReservation
                          refreshed = refreshed })


        member this.BeginToolReview
            (
                approval,
                hostInstance,
                limits,
                policy,
                windowTokens,
                tools,
                history,
                round,
                remainingAttempts,
                remainingTokens,
                now,
                cancellation
            ) =
            awaitReady this cancellation (fun () ->
                this.TryBeginToolReview(
                    approval,
                    hostInstance,
                    limits,
                    policy,
                    windowTokens,
                    tools,
                    history,
                    round,
                    remainingAttempts,
                    remainingTokens,
                    now ()
                ))

        member this.CompleteToolReview
            (review, outcome: CallOutcome<TurnResponse>, now, cancelled: bool, ?continueReview: bool)
            =
            this.Transact(fun transaction ->
                let call, _ = callIn transaction review

                let parent =
                    call.parent
                    |> Option.defaultWith (fun () -> Dispatch.reject "Review has no parent request.")

                let request, requestState = callIn transaction parent

                let expected =
                    scalar
                        transaction
                        $"SELECT json_extract(metadata, '%s{StorePath.Call.reviewCall}') FROM calls WHERE id = @id;"
                        [ "@id", box (CallId.toText parent) ]

                if expected <> box (CallId.toText review) then
                    Dispatch.reject "Review does not match the request."

                let decision =
                    match outcome with
                    | CallOutcome.Returned response when
                        defaultArg continueReview false && response.stopReason = StopReason.ToolUse
                        ->
                        { status = ApprovalStatus.Reviewing
                          rationale = "" }
                    | CallOutcome.Returned response -> ApprovalDecision.parse response
                    | CallOutcome.Failed problem ->
                        match AgentContent.parts problem.detail with
                        | [ ContentPart.Text text ] ->
                            ApprovalDecision.failed (ExactText.value text |> ContentPreview.text 4096L)
                        | _ -> ApprovalDecision.failed "Tool review failed without a text diagnostic."
                    | _ ->
                        ApprovalDecision.failed
                            "The review provider failed or was cancelled; no execution was authorized."

                let decision =
                    if
                        cancelled
                        || requestState <> CallState.Running
                        || callCancelled transaction request
                    then
                        ApprovalDecision.cancelled "Tool action was cancelled during review."
                    else
                        decision

                let progress =
                    if
                        decision.status = ApprovalStatus.Cancelled
                        || decision.status = ApprovalStatus.Failed
                    then
                        ApprovalProgress.Finished decision
                    else
                        let unchanged =
                            try
                                let revision, _ = evidence transaction request.session parent

                                let recorded =
                                    scalar
                                        transaction
                                        $"SELECT json_extract(metadata, '%s{StorePath.Call.reviewRevision}') FROM calls WHERE id = @id;"
                                        [ "@id", box (CallId.toText parent) ]

                                Some(recorded = box revision)
                            with :? DispatchException ->
                                None

                        match unchanged with
                        | None -> ApprovalProgress.Finished(ApprovalDecision.failed "Review evidence is unavailable.")
                        | Some false -> ApprovalProgress.Refresh
                        | Some true when decision.status = ApprovalStatus.Reviewing -> ApprovalProgress.Continue
                        | Some true -> ApprovalProgress.Finished decision

                completeIn transaction review (CallOutcome.map InvocationOutput.Model outcome) CallState.Settled now
                |> ignore

                let decision =
                    match progress with
                    | ApprovalProgress.Finished decision -> decision
                    | ApprovalProgress.Continue
                    | ApprovalProgress.Refresh ->
                        { status = ApprovalStatus.Reviewing
                          rationale = "" }

                setToolApprovalIn
                    transaction
                    parent
                    { reviewer = ApprovalMode.Model
                      status = decision.status
                      rationale = decision.rationale
                      position = nextPosition transaction }

                progress)

        member this.BeginReviewInspection(review, tool: NativeToolCall, index, now) =
            this.Transact(fun tx ->
                requireAdmission tx
                let reviewer, state = callIn tx review

                let parent =
                    reviewer.parent
                    |> Option.defaultWith (fun () -> Dispatch.reject "Inspection needs a reviewer.")

                let action, actionState = callIn tx parent

                if
                    state <> CallState.Settled
                    || actionState <> CallState.Running
                    || callCancelled tx action
                then
                    Dispatch.reject "Review is no longer active."

                let revision, _ = evidence tx action.session parent

                let expected =
                    scalar
                        tx
                        $"SELECT json_extract(metadata, '%s{StorePath.Call.reviewRevision}') FROM calls WHERE id = @id;"
                        [ "@id", box (CallId.toText parent) ]

                if expected <> box revision then
                    Dispatch.reject "Review guidance changed."

                let recorded = observationIn tx review

                match recorded.outcome with
                | Some(CallOutcome.Returned(InvocationOutput.Model response)) when
                    tool.name = "review_files"
                    && response.items |> List.exists (fun item -> item = ModelItem.ToolCall tool)
                    ->
                    ()
                | _ -> Dispatch.reject "Inspection was not requested by this reviewer."

                let call =
                    { id =
                        CallId.derive [ "host-review-inspect"; CallId.toText review; string<int> index ]
                        |> Result.mapError _.Message
                        |> Dispatch.rejectOnError
                      session = action.session
                      parent = Some review
                      position = nextPosition tx
                      target = CallTarget.Tool(ToolRequest.ofNative tool, None)
                      binding = reviewer.binding
                      resources = CallResources.subscription }

                enqueueTool tx call
                let observation = startToolIn tx call now

                execute
                    tx
                    $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.purpose}', json(@purpose)) AS BLOB) WHERE id = @id;"
                    [ "@id", box (CallId.toText call.id)
                      "@purpose", Database.json (CallPurpose.key CallPurpose.HostReview) ]
                |> ignore

                call, observation)

        member this.CompleteReviewInspection(call, outcome, now) =
            this.Transact(fun tx ->
                completeIn tx call (CallOutcome.map InvocationOutput.Tool outcome) CallState.Settled now
                |> ignore)

        member this.AuthorizationAction(call) =
            this.Transact(fun tx -> authorizationActionIn tx call)

        member this.HostAction(call) =
            this.Transact(fun tx -> hostActionIn tx call)

        member this.ToolApproval(call) =
            this.Transact(fun tx -> toolApprovalIn tx call)

        member this.ToolExecutionStatus(id) =
            this.Transact(fun tx ->
                let call, state = callIn tx id
                call, observationIn tx id, state, toolApprovalIn tx id)

        member this.FinishToolApproval(call, decision: ApprovalDecision) =
            this.Transact(fun tx ->
                let unconsumed =
                    scalar
                        tx
                        $"SELECT json_extract(metadata, '%s{StorePath.Call.executionCall}') IS NULL FROM calls WHERE id = @id;"
                        [ "@id", box (CallId.toText call) ]
                    |> fun value -> value = box 1L

                match toolApprovalIn tx call with
                | Some approval when
                    ApprovalStatus.isOpen approval.status
                    || (approval.status = ApprovalStatus.Approved && not decision.allowed && unconsumed)
                    ->
                    setToolApprovalIn
                        tx
                        call
                        { approval with
                            status = decision.status
                            rationale = decision.rationale
                            position = nextPosition tx }
                | _ -> ())

        /// Subscribe before sampling so an answer cannot be lost between the query and the wait.
        member this.WaitForApprovalAnswer(call, cancellation: CancellationToken) =
            task {
                let! result =
                    awaitReady this cancellation (fun () ->
                        this.Transact(fun tx ->
                            let request, state = callIn tx call

                            if state <> CallState.Running || callCancelled tx request then
                                Dispatch.reject "Tool action is no longer active."

                            let answer =
                                scalar
                                    tx
                                    $"SELECT json_extract(metadata, '%s{StorePath.Call.answerEntry}') FROM calls WHERE id = @id;"
                                    [ "@id", box (CallId.toText call) ]

                            if answer <> null && answer <> box DBNull.Value then
                                Some()
                            else
                                None))

                return result
            }

        /// Consume action-specific authorization before any tool effect can start. Failures never restore the grant.
        member private this.TryClaimToolExecution(session, action, hostInstance: string) =
            this.Transact(fun transaction ->
                requireAdmission transaction
                let request, state = callIn transaction action
                validateBinding transaction session request.binding
                let controls = dispatchControlsIn transaction session

                if
                    request.session <> session
                    || state <> CallState.Running
                    || ControlState.cancels request.position controls
                    || callCancelled transaction request
                then
                    Dispatch.reject "Tool action is unavailable or cancelled."

                let command = authorizationActionIn transaction action

                command.launch
                |> Option.iter (fun id ->
                    let launch, _ = callIn transaction id

                    if launch.session <> session || callCancelled transaction launch then
                        Dispatch.reject "Host process was cancelled.")

                let used, answer, issuedBy, revision =
                    query
                        transaction
                        $"SELECT json_extract(metadata, '%s{StorePath.Call.executionCall}'), json_extract(metadata, '%s{StorePath.Call.answerEntry}'), json_extract(metadata, '%s{StorePath.Call.approvalHost}'), json_extract(metadata, '%s{StorePath.Call.reviewRevision}') FROM calls WHERE id = @id;"
                        [ "@id", box (CallId.toText action) ]
                        (fun reader ->
                            not (reader.IsDBNull 0),
                            (if reader.IsDBNull 1 then None else Some(reader.GetString 1)),
                            (if reader.IsDBNull 2 then "" else reader.GetString 2),
                            (if reader.IsDBNull 3 then "" else reader.GetString 3))
                    |> List.exactlyOne

                if issuedBy <> hostInstance then
                    Dispatch.reject "Tool action belongs to a different backend."

                if used then
                    Dispatch.reject "Tool authorization has already been consumed."

                let approval =
                    toolApprovalIn transaction action
                    |> Option.defaultWith (fun () -> Dispatch.reject "Tool action has not been reviewed.")

                let inherited =
                    scalar
                        transaction
                        $"SELECT json_extract(metadata, '%s{StorePath.Call.authorizationSource}') FROM calls WHERE id = @id;"
                        [ "@id", box (CallId.toText action) ]

                match inherited, command with
                | (:? string as source), AuthorizationAction.Tool(scope, _) ->
                    if
                        approval.status <> ApprovalStatus.Approved
                        || (taskGrant transaction session hostInstance scope.authority
                            |> Option.map CallId.toText)
                           <> Some source
                    then
                        Dispatch.reject "Task authorization was revoked or its boundary changed."
                | (:? string), _ -> Dispatch.reject "Task authorization cannot authorize host execution."
                | _ ->
                    match approval.reviewer, approval.status with
                    | ApprovalMode.Model, ApprovalStatus.Approved ->
                        let current, _ = evidence transaction session action

                        if current <> revision then
                            Dispatch.reject "User guidance or Session authority changed after review."
                    | ApprovalMode.User, ApprovalStatus.AwaitingUser ->
                        let answer =
                            answer
                            |> Option.defaultWith (fun () -> Dispatch.reject "An explicit user answer is required.")

                        let input =
                            query
                                transaction
                                "SELECT payload FROM entries WHERE id = @id AND session_id = @session AND retired = 0 AND payload IS NOT NULL;"
                                [ "@id", box answer; "@session", box (SessionId.toText session) ]
                                (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                            |> List.tryHead
                            |> Option.defaultWith (fun () -> Dispatch.reject "Approval answer is unavailable.")

                        let approved =
                            match input.source, input.kind, AgentContent.parts input.content with
                            | InputSource.User, InputKind.Message, [ ContentPart.Text text ] ->
                                // Any other user message is not an answer and approves nothing.
                                match StrictJson.decode<ApprovalAnswer> (ExactText.value text) with
                                | Ok answer ->
                                    answer.question_id = CallId.toText action
                                    && answer.answer = AuthorizationAction.answer command
                                | Error _ -> false
                            | _ -> false

                        if not approved then
                            Dispatch.reject "The user did not approve this action."

                    | _ -> Dispatch.reject "Tool action was not approved."

                if executionBlocked transaction session then
                    None
                else
                    if
                        approval.reviewer = ApprovalMode.User
                        && (inherited = null || inherited = box DBNull.Value)
                    then
                        setToolApprovalIn
                            transaction
                            action
                            { approval with
                                status = ApprovalStatus.Approved
                                rationale = "The user approved this action and its stated scope."
                                position = nextPosition transaction }

                    execute
                        transaction
                        $"UPDATE calls SET metadata = CAST(json_set(metadata, '%s{StorePath.Call.executionCall}', json(@execution)) AS BLOB) WHERE id = @id;"
                        [ "@id", box (CallId.toText action); "@execution", Database.json action ]
                    |> ignore

                    Some command)

        member this.ClaimToolExecution(session, action, hostInstance) =
            this.TryClaimToolExecution(session, action, hostInstance)
            |> Result.bind (function
                | Some command -> Ok command
                | None -> Error "Session does not permit execution until resumed.")

        member this.WaitForToolExecution(session, action, hostInstance, cancellation) =
            awaitReady this cancellation (fun () -> this.TryClaimToolExecution(session, action, hostInstance))
