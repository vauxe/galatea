namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

module internal Delegation =
    let childId call =
        SessionId.derive [ "child"; CallId.toText call ] |> Database.require

    let presentation limits (assignment: ChildAssignment) =
        let heading =
            content
                limits
                ("Assignment from Session "
                 + SessionId.toText assignment.parent
                 + ". Objective:\n"
                 + ExactText.value assignment.brief.objective)

        AgentContent.tryCreate limits (AgentContent.parts heading @ AgentContent.parts assignment.brief.inputs)
        |> Database.require

    let meaning value =
        Serialization.encode value |> ContentDigest.compute |> ContentDigest.toText

    let validateDeadline parent child =
        match parent, child with
        | Some(Instant bound), Some(Instant due) when due <= bound -> ()
        | Some _, _ -> invalidOp "A child must retain or shorten its inherited deadline."
        | _ -> ()

    let deadline transaction (session: Session) =
        [ session.assignment |> Option.bind (fun assignment -> assignment.brief.deadline)
          GoalRecords.read transaction session.id
          |> Option.filter Goals.isOpen
          |> Option.bind (fun goal -> goal.definition.deadline) ]
        |> List.choose id
        |> List.sort
        |> List.tryHead

    let goalDefinition (brief: DelegationBrief) : GoalDefinition =
        { objective = brief.objective
          requiredChecks = brief.requiredChecks
          deadline = brief.deadline }

    let validateBrief transaction (brief: DelegationBrief) =
        Goals.validateDefinition transaction.checks (goalDefinition brief)
        |> Database.require

        if
            not brief.requiredChecks.IsEmpty
            && not (Set.contains "check" brief.binding.tools)
        then
            invalidOp "Required checks need the check tool in the child's scope."

    let validateReferences transaction parent body =
        for reference in AgentContent.references body do
            let granted =
                scalar
                    transaction
                    "SELECT COUNT(*) FROM content_access WHERE session_id = @session AND digest = @digest;"
                    [ "@session", box (SessionId.toText parent)
                      "@digest", box (ContentDigest.toText (ExactContentRef.digest reference)) ]
                |> unbox<int64>

            if granted = 0L then
                invalidOp "The parent cannot grant content it cannot read."

    let admittedSource transaction names callId =
        let call, state = callIn transaction callId

        if state <> "running" || callCancelled transaction call then
            invalidOp "This delegation Call can no longer change work."

        match call.target with
        | CallTarget.Tool(tool, _) when Set.contains tool.name names -> call
        | _ -> invalidOp "Delegation requires an admitted delegate Call."

    let target transaction source handle =
        let caller = admittedSource transaction (set [ "delegate" ]) source

        let child =
            sessionIn transaction (childId handle)
            |> Option.defaultWith (fun () -> invalidOp "Child is unavailable.")

        if
            child.assignment
            |> Option.exists (fun assignment -> assignment.parent = caller.session && assignment.call = handle)
            |> not
        then
            invalidOp "Only this child's parent can steer or cancel it."

        child

    let steerTarget transaction source handle =
        let child = target transaction source handle

        if child.assignment.Value.review.IsSome then
            invalidOp "Configured reviews do not accept producer guidance or assignment revisions."

        child

    type ReportState =
        { assignment: ChildAssignment
          own: ControlState
          controls: ControlState
          sourceCancelled: bool
          cancelled: bool
          expired: bool
          active: (string * string * string) list
          pending: int64
          owed: int64
          latest: Attempt option
          failure: (CallId * Problem) option
          goal: Goal option
          final: bool
          canCheck: bool }

    let reportState transaction (child: Session) (Instant now) =
        let assignment = child.assignment.Value
        let own = controlsIn transaction child.id
        let controls = dispatchControlsIn transaction child.id

        let sourceCancelled =
            callIn transaction assignment.call |> fst |> callCancelled transaction

        let cancelled = controls.ended || sourceCancelled

        let expired =
            assignment.brief.deadline |> Option.exists (fun (Instant due) -> now >= due)

        let active =
            query
                transaction
                "SELECT id, kind, state FROM calls WHERE session_id = @session AND state <> 'settled';"
                [ "@session", box (SessionId.toText child.id) ]
                (fun reader -> reader.GetString 0, reader.GetString 1, reader.GetString 2)

        let pending =
            scalar
                transaction
                "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1;"
                [ "@session", box (SessionId.toText child.id) ]
            |> unbox<int64>

        let owed =
            scalar
                transaction
                "SELECT COUNT(*) FROM deferred_results WHERE session_id = @session AND state = 'pending';"
                [ "@session", box (SessionId.toText child.id) ]
            |> unbox<int64>

        let latest =
            query
                transaction
                "SELECT a.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND a.purpose = 'respond' AND a.context_committed = 1 ORDER BY a.position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText child.id) ]
                (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead

        let goal = GoalRecords.read transaction child.id

        let failure =
            query
                transaction
                "SELECT a.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND c.kind = 'model' AND c.state = 'blocked' AND a.number = (SELECT MAX(number) FROM attempts WHERE call_id = c.id) ORDER BY a.position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText child.id) ]
                (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead
            |> Option.bind (fun attempt ->
                match attempt.outcome with
                | Some(CallOutcome.Failed problem) -> Some(attempt.call, problem)
                | Some(CallOutcome.Refused problem) when problem.kind = ProblemKind.General ->
                    Some(attempt.call, problem)
                | _ -> None)

        let final =
            match latest with
            | Some { request = Some { purpose = ModelPurpose.Respond }
                     outcome = Some(CallOutcome.Returned(AttemptOutput.Model response)) } ->
                response.stopReason = StopReason.Natural
                && (response.items
                    |> List.exists (function
                        | ModelItem.ToolCall _ -> true
                        | _ -> false)
                    |> not)
            | _ -> false

        let canCheck =
            effectiveSessionIn transaction child.id
            |> Option.exists (fun session -> Set.contains "check" session.binding.tools)

        { assignment = assignment
          own = own
          controls = controls
          sourceCancelled = sourceCancelled
          cancelled = cancelled
          expired = expired
          active = active
          pending = pending
          owed = owed
          latest = latest
          failure = failure
          goal = goal
          final = final
          canCheck = canCheck }

    let ordinaryFinished state =
        state.goal.IsNone
        && state.failure.IsNone
        && state.final
        && state.pending = 0L
        && state.owed = 0L

    let checkIdentity state attempt =
        [ "child-check"
          CallId.toText state.assignment.call
          string (state.assignment.revision: int64)
          AttemptId.toText attempt.id ]

    let workSettled state checkIds =
        state.active
        |> List.forall (fun (id, _, callState) -> callState = "blocked" && Set.contains id checkIds)

    let reportOutcome state ordinaryReady =
        if
            state.cancelled
            || (state.goal |> Option.exists (fun goal -> goal.state = GoalState.Cancelled))
        then
            Some(
                "cancelled",
                if state.expired && not state.cancelled then
                    Some "Assignment deadline expired."
                else
                    None
            )
        elif state.expired then
            Some("failed", Some "Assignment deadline expired.")
        else
            match state.goal, state.failure with
            | Some goal, _ when not (Goals.isOpen goal) ->
                Some(
                    (if goal.state = GoalState.Failed then
                         "failed"
                     else
                         "returned"),
                    None
                )
            | None, Some(call, problem) ->
                let details =
                    AgentContent.parts problem.detail
                    |> List.choose (function
                        | ContentPart.Text text -> Some(ExactText.value text)
                        | _ -> None)
                    |> String.concat "\n"
                    |> ContentPreview.text 4096L

                Some("failed", Some($"Model Call %s{CallId.toText call} failed.\n%s{details}"))
            | None, None when ordinaryFinished state && ordinaryReady -> Some("returned", None)
            | _ -> None

[<AutoOpen>]
module DelegationStore =
    type Store with
        member this.CanDeliverReply(sessionId) =
            this.Transact(fun transaction ->
                match sessionIn transaction sessionId |> Option.bind _.assignment with
                | None -> true
                | Some assignment when assignment.review.IsSome -> true
                | Some assignment ->
                    let pending =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM inputs WHERE session_id = @parent AND kind = 'message' AND consumed_by IS NULL AND retired = 0;"
                            [ "@parent", box (SessionId.toText assignment.parent) ]
                        |> unbox<int64>

                    pending < int64 transaction.limits.maxPendingInputs)

        member this.HasPendingChildReport(now) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT s.payload, c.state, c.initial_result FROM sessions s JOIN deferred_results d ON d.call_id = s.assignment_call JOIN calls c ON c.id = d.call_id WHERE d.kind = 'child' AND d.completion_id IS NULL;"
                    []
                    (fun reader ->
                        Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0),
                        reader.GetString 1,
                        reader.GetInt64 2)
                |> List.exists (fun (child, sourceState, initial) ->
                    let state = Delegation.reportState transaction child now

                    let checkIds =
                        state.latest
                        |> Option.map (fun attempt ->
                            state.assignment.brief.requiredChecks
                            |> Set.map (fun name ->
                                CallId.derive (Delegation.checkIdentity state attempt @ [ name ])
                                |> Database.require
                                |> CallId.toText))
                        |> Option.defaultValue Set.empty

                    let canPrepareChecks =
                        not state.canCheck
                        || (not state.controls.paused && not state.controls.budgetPaused)
                        || (checkIds
                            |> Set.forall (fun id ->
                                scalar
                                    transaction
                                    "SELECT EXISTS(SELECT 1 FROM calls WHERE id = @call);"
                                    [ "@call", box id ]
                                |> unbox<int64>
                                <> 0L))

                    let ready =
                        Delegation.reportOutcome state (canPrepareChecks && Delegation.workSettled state checkIds)
                        |> Option.isSome

                    state.cancelled
                    || (sourceState = "settled"
                        && initial = 1L
                        && (state.assignment.brief.deadline.IsSome || ready))))

        member this.CompleteChildReply(limits, attemptId, body: AgentContent, now) =
            this.Transact(fun transaction ->
                let attempt = attemptIn transaction attemptId
                let sourceCall = attempt.call
                let call, _ = callIn transaction sourceCall

                if
                    (match call.target with
                     | CallTarget.Reply(content, _) -> content <> body
                     | _ -> true)
                then
                    invalidOp "Reply content must match its recorded Call."

                let child = sessionIn transaction call.session |> Option.get

                match child.assignment with
                | None -> invalidOp "This reply belongs to a root Session."
                | Some assignment ->
                    let _, completed =
                        completeIn
                            transaction
                            attemptId
                            (CallOutcome.Returned(AttemptOutput.Content None))
                            "settled"
                            now

                    let id = InputId.derive [ CallId.toText sourceCall; "progress" ] |> Database.require

                    let exists =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM inputs WHERE id = @id;"
                            [ "@id", box (InputId.toText id) ]
                        |> unbox<int64>

                    if exists = 0L then
                        ContentPart.validateAll limits (AgentContent.parts body) |> Database.require

                        let pending =
                            scalar
                                transaction
                                "SELECT COUNT(*) FROM inputs WHERE session_id = @parent AND kind = 'message' AND consumed_by IS NULL AND retired = 0;"
                                [ "@parent", box (SessionId.toText assignment.parent) ]
                            |> unbox<int64>

                        if assignment.review.IsNone && pending >= int64 transaction.limits.maxPendingInputs then
                            invalidOp "Parent input capacity is full."

                        let input =
                            { id = id
                              session = assignment.parent
                              position = nextPosition transaction
                              source =
                                { principal = SessionId.toText child.id
                                  channel = child.channel
                                  origin = InputOrigin.Session child.id }
                              kind = InputKind.Message
                              content = body }

                        appendInput transaction input "child-progress"

                        if assignment.review.IsSome then
                            execute
                                transaction
                                "UPDATE inputs SET useful = 0, retired = 1 WHERE id = @input;"
                                [ "@input", box (InputId.toText input.id) ]
                            |> ignore

                        let parent = dispatchControlsIn transaction assignment.parent
                        let childControls = dispatchControlsIn transaction child.id

                        let admitted =
                            scalar
                                transaction
                                "SELECT position FROM calls WHERE id = @call;"
                                [ "@call", box (CallId.toText assignment.call) ]
                            |> unbox<int64>

                        if
                            childControls.ended
                            || call.position < childControls.cancelPosition
                            || parent.ended
                            || admitted < parent.cancelPosition
                        then
                            execute
                                transaction
                                "UPDATE inputs SET retired = 1 WHERE id = @id;"
                                [ "@id", box (InputId.toText id) ]
                            |> ignore

                    completed)

        member this.AdvanceChildren(limits, instant, bind) =
            this.TransactWithContent(fun transaction ->
                let upperPosition () =
                    scalar
                        transaction
                        "SELECT COALESCE(MAX(c.position), 0) FROM calls c JOIN deferred_results d ON d.call_id = c.id WHERE d.kind = 'child' AND d.completion_id IS NULL;"
                        []
                    |> unbox<int64>

                let batch after through =
                    query
                        transaction
                        "SELECT s.payload, c.state, c.initial_result, c.position FROM sessions s JOIN deferred_results d ON d.call_id = s.assignment_call JOIN calls c ON c.id = d.call_id WHERE d.kind = 'child' AND d.completion_id IS NULL AND c.position > @after AND c.position <= @through ORDER BY c.position LIMIT 128;"
                        [ "@after", box after; "@through", box through ]
                        (fun reader ->
                            Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0),
                            reader.GetString 1,
                            reader.GetInt64 2,
                            reader.GetInt64 3)

                let after, through = this.ChildReportCursor
                let through = if through = 0L then upperPosition () else through

                let children, through =
                    match batch after through with
                    | [] ->
                        let through = upperPosition ()
                        batch 0L through, through
                    | children -> children, through

                let after =
                    children
                    |> List.tryLast
                    |> Option.map (fun (_, _, _, position) -> position)
                    |> Option.defaultValue 0L

                this.ChildReportCursor <- after, through

                let mutable count = 0

                for child, sourceState, initial, _ in children do
                    let state = Delegation.reportState transaction child instant
                    let assignment = state.assignment
                    let own = state.own
                    let controls = state.controls
                    let sourceCancelled = state.sourceCancelled
                    let cancelled = state.cancelled
                    let expired = state.expired
                    let active = state.active
                    let latest = state.latest
                    let goal = state.goal
                    let canCheck = state.canCheck

                    let checks =
                        if Delegation.ordinaryFinished state && not cancelled && not expired then
                            let stopped = latest.Value
                            let parent, _ = callIn transaction stopped.call

                            CheckWork.admit
                                transaction
                                child.id
                                parent
                                (Delegation.checkIdentity state stopped)
                                assignment.brief.requiredChecks
                                (canCheck && not controls.paused && not controls.budgetPaused)
                                bind
                        else
                            []

                    let checkerIds = checks |> List.map (fst >> _.id >> CallId.toText) |> Set.ofList

                    let checksSettled =
                        not canCheck
                        || (checks.Length = assignment.brief.requiredChecks.Count
                            // ordinaryFinished already excludes owed results; admission only adds Calls in this transaction.
                            && (checks
                                |> List.forall (fun (_, state) -> state <> "admitted" && state <> "running")))

                    let outcome =
                        Delegation.reportOutcome state (checksSettled && Delegation.workSettled state checkerIds)

                    match outcome with
                    | Some(status, reason) when cancelled || (sourceState = "settled" && initial = 1L) ->
                        if cancelled then
                            GoalRecords.cancel transaction limits child.id "Assignment was cancelled."
                        elif expired then
                            match goal |> Option.filter Goals.isOpen with
                            | Some active ->
                                GoalRecords.retireContinuation transaction child.id

                                GoalRecords.save
                                    transaction
                                    child.id
                                    { active with
                                        state = GoalState.Failed
                                        reason =
                                            ExactText.tryCreate
                                                limits.maxInlineUtf8Bytes
                                                "Assignment deadline expired."
                                            |> Database.require }
                            | _ -> ()

                        let goal = GoalRecords.read transaction child.id

                        let replies =
                            match latest with
                            | None -> []
                            | Some attempt ->
                                query
                                    transaction
                                    "SELECT id FROM calls WHERE parent_id = @call AND kind = 'reply' ORDER BY position;"
                                    [ "@call", box (CallId.toText attempt.call) ]
                                    (fun reader -> reader.GetString 0)

                        let evidence = GoalSnapshots.evidence transaction child.id bind

                        let checks =
                            assignment.brief.requiredChecks
                            |> Set.toList
                            |> List.map (fun name ->
                                let latest =
                                    evidence
                                    |> List.filter (fun item -> item.requirement = name)
                                    |> List.sortByDescending _.position
                                    |> List.tryHead

                                {| requirement = name
                                   call = latest |> Option.map (fun item -> CallId.toText item.call)
                                   verdict =
                                    latest
                                    |> Option.map (fun item -> CheckResults.verdict item.verdict)
                                    |> Option.defaultValue "unknown"
                                   version = latest |> Option.bind _.version |> Option.map ContentDigest.toText |})

                        let reviewResult =
                            assignment.review
                            |> Option.map (fun _ ->
                                if cancelled || expired || state.failure.IsSome then
                                    CheckVerdict.Unknown, "The review did not complete."
                                else
                                    let response =
                                        latest
                                        |> Option.bind (fun attempt ->
                                            match attempt.outcome with
                                            | Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
                                                Some response
                                            | _ -> None)

                                    CheckResults.reviewVerdict limits response)

                        let report =
                            System.Text.Json.JsonSerializer.Serialize
                                {| status = status
                                   handle = CallId.toText assignment.call
                                   child = SessionId.toText child.id
                                   replies = replies
                                   checks = checks
                                   review_reason = reviewResult |> Option.map (snd >> ContentPreview.text 4096L)
                                   goal =
                                    goal
                                    |> Option.map (fun goal ->
                                        {| revision = goal.revision
                                           state = GoalRecords.state goal.state
                                           reason = ExactText.value goal.reason
                                           versions =
                                            goal.versions |> Map.map (fun _ digest -> ContentDigest.toText digest)
                                           evidence = goal.evidence |> List.map CallId.toText |})
                                   reason = reason
                                   unresolved =
                                    active
                                    |> List.choose (fun (id, kind, state) ->
                                        if kind = "tool" && (state = "running" || state = "blocked") then
                                            Some id
                                        else
                                            None) |}
                            |> fun value -> this.TextContentIn(transaction, limits, "application/json", value)

                        let report =
                            match assignment.review, reviewResult with
                            | Some subject, Some(verdict, _) ->
                                CheckResults.content
                                    limits
                                    { requirement = subject.requirement
                                      version = Some subject.version
                                      verdict = verdict
                                      details =
                                        AgentContent.tryCreate
                                            limits
                                            (AgentContent.parts report
                                             @ (AgentContent.references assignment.brief.inputs
                                                |> List.map ContentPart.Reference))
                                        |> Database.require }
                            | _ -> report

                        let position = nextPosition transaction

                        saveControls
                            transaction
                            child.id
                            { own with
                                ended = true
                                cancelPosition = position
                                compactRequested = false }

                        cancelSessionWork transaction limits child.id instant

                        let input =
                            { id = InputId.derive [ CallId.toText assignment.call; "deferred" ] |> Database.require
                              session = assignment.parent
                              position = nextPosition transaction
                              source =
                                { principal = SessionId.toText child.id
                                  channel = child.channel
                                  origin = InputOrigin.Session child.id }
                              kind = InputKind.Completion
                              content =
                                match assignment.review with
                                | Some _ -> CheckResults.identifyCall limits assignment.call report
                                | None -> report }

                        appendInput transaction input "child-report"

                        let checkContent =
                            evidence
                            |> List.filter (fun item -> Set.contains item.requirement assignment.brief.requiredChecks)
                            |> List.collect (fun item -> GoalSnapshots.resultContent transaction item.position)

                        for body in checkContent do
                            grantContent transaction assignment.parent input.position body

                        rememberContent transaction "input" (InputId.toText input.id) (report :: checkContent)

                        if sourceCancelled then
                            execute
                                transaction
                                "UPDATE inputs SET retired = 1 WHERE id = @id;"
                                [ "@id", box (InputId.toText input.id) ]
                            |> ignore

                        execute
                            transaction
                            "UPDATE deferred_results SET state = CASE WHEN state = 'cancelled' THEN state ELSE 'delivered' END, completion_id = @input, payload = NULL WHERE call_id = @call;"
                            [ "@input", box (InputId.toText input.id)
                              "@call", box (CallId.toText assignment.call) ]
                        |> ignore

                        match assignment.review, reviewResult with
                        | Some subject, Some(verdict, _) ->
                            let source, _ = callIn transaction assignment.call

                            execute
                                transaction
                                "INSERT INTO check_results(input_id, requirement, version, verdict, adapter) VALUES (@input, @requirement, @version, @verdict, @adapter);"
                                [ "@input", box (InputId.toText input.id)
                                  "@requirement", box subject.requirement
                                  "@version", box (ContentDigest.toText subject.version)
                                  "@verdict", box (CheckResults.verdict verdict)
                                  "@adapter", box source.adapterFingerprint ]
                            |> ignore

                            match source.target with
                            | CallTarget.Tool(_, None) ->
                                execute
                                    transaction
                                    "UPDATE inputs SET useful = 0, retired = 1 WHERE id = @input;"
                                    [ "@input", box (InputId.toText input.id) ]
                                |> ignore
                            | _ -> ()
                        | _ -> ()

                        execute
                            transaction
                            "DELETE FROM record_content WHERE record_kind = 'assignment' AND record_id = @session;"
                            [ "@session", box (SessionId.toText child.id) ]
                        |> ignore

                        count <- count + 1
                    | _ -> ()

                count)

        member this.StartChild(limits, sourceCall, brief: DelegationBrief, ?review: ReviewSubject) =
            this.Transact(fun transaction ->
                let source =
                    Delegation.admittedSource
                        transaction
                        (set [ if review.IsSome then "check" else "delegate" ])
                        sourceCall

                match review, source.target with
                | Some subject, CallTarget.Tool(tool, _) ->
                    use arguments = System.Text.Json.JsonDocument.Parse(ExactText.value tool.arguments)

                    if
                        arguments.RootElement.GetProperty("name").GetString() <> subject.requirement
                        || not (Set.contains subject.requirement transaction.checks)
                    then
                        invalidOp "The review subject must match its configured check."

                    if brief.goal || not brief.requiredChecks.IsEmpty then
                        invalidOp "A configured review cannot recursively require further checks."
                | _ -> ()

                let id = Delegation.childId sourceCall

                match sessionIn transaction id with
                | Some _ ->
                    let saved =
                        scalar
                            transaction
                            "SELECT meaning_digest FROM deferred_results WHERE call_id = @call;"
                            [ "@call", box (CallId.toText sourceCall) ]

                    if saved <> box (Delegation.meaning (brief, review)) then
                        invalidOp "This Call already created a different assignment."

                    id
                | None ->
                    let parent = effectiveSessionIn transaction source.session |> Option.get
                    Authority.validateChild source.binding brief.binding
                    Authority.validateChild parent.binding brief.binding

                    if String.IsNullOrWhiteSpace(ExactText.value brief.objective) then
                        invalidOp "A child requires an objective."

                    Delegation.validateBrief transaction brief
                    Delegation.validateDeadline (Delegation.deadline transaction parent) brief.deadline

                    let count =
                        scalar transaction "SELECT COUNT(*) FROM sessions WHERE root_id <> id AND ended = 0;" []
                        |> unbox<int64>

                    if count >= int64 transaction.limits.maxSubagents then
                        invalidOp "Child Session capacity is full."

                    if review.IsSome then
                        grantContent transaction parent.id source.position brief.inputs

                    Delegation.validateReferences transaction parent.id brief.inputs

                    let assignment =
                        { call = sourceCall
                          parent = parent.id
                          revision = 1L
                          brief = brief
                          review = review }

                    let presentation = Delegation.presentation limits assignment

                    let child =
                        { id = id
                          principal = parent.principal
                          channel = parent.channel
                          selector = "child:" + CallId.toText sourceCall
                          title = None
                          preview = None
                          binding = brief.binding
                          assignment = Some assignment }

                    execute
                        transaction
                        "INSERT INTO sessions(id, root_id, assignment_call, principal, channel, selector, controls, payload) VALUES (@id, @root, @call, @principal, @channel, @selector, @controls, @payload);"
                        [ "@id", box (SessionId.toText id)
                          "@root", box (SessionId.toText (rootSessionIn transaction parent.id))
                          "@call", box (CallId.toText sourceCall)
                          "@principal", box child.principal
                          "@channel", box child.channel
                          "@selector", box child.selector
                          "@controls", Database.blob ControlState.initial
                          "@payload", Database.blob child ]
                    |> ignore

                    let input =
                        { id = InputId.derive [ CallId.toText sourceCall; "assignment" ] |> Database.require
                          session = id
                          position = nextPosition transaction
                          source =
                            { principal = SessionId.toText parent.id
                              channel = parent.channel
                              origin = InputOrigin.Session parent.id }
                          kind = InputKind.Message
                          content = content limits "Begin the recorded assignment." }

                    appendInput transaction input "assignment"

                    if brief.goal then
                        GoalRecords.set transaction limits input (Some(Delegation.goalDefinition brief))

                    rememberContent transaction "assignment" (SessionId.toText id) [ presentation ]

                    let meaning = Delegation.meaning (brief, review)

                    execute
                        transaction
                        "INSERT INTO deferred_results(call_id, session_id, kind, meaning_digest, due_at, state) VALUES (@call, @parent, 'child', @meaning, @deadline, 'pending');"
                        [ "@call", box (CallId.toText sourceCall)
                          "@parent", box (SessionId.toText parent.id)
                          "@meaning", box meaning
                          "@deadline",
                          (brief.deadline
                           |> Option.map (fun (Instant value) -> box value)
                           |> Option.defaultValue (box DBNull.Value)) ]
                    |> ignore

                    id)

        member this.StartedChild(sourceCall) =
            this.Transact(fun transaction ->
                Delegation.admittedSource transaction (set [ "delegate"; "check" ]) sourceCall
                |> ignore

                sessionIn transaction (Delegation.childId sourceCall) |> Option.map _.id)

        member this.HasSteeredChild(sourceCall, handle) =
            this.Transact(fun transaction ->
                let child = Delegation.steerTarget transaction sourceCall handle
                let id = InputId.derive [ CallId.toText sourceCall; "steer" ] |> Database.require

                scalar
                    transaction
                    "SELECT COUNT(*) FROM inputs WHERE id = @id AND session_id = @session;"
                    [ "@id", box (InputId.toText id); "@session", box (SessionId.toText child.id) ]
                |> unbox<int64>
                |> fun count -> count > 0L)

        member this.ChildForCall(sourceCall, handle) =
            this.Transact(fun transaction -> Delegation.target transaction sourceCall handle)

        member this.SteerChild(limits, sourceCall, handle, body: AgentContent, revision: DelegationRevision option) =
            this.Transact(fun transaction ->
                let child = Delegation.steerTarget transaction sourceCall handle

                ContentPart.validateAll limits (AgentContent.parts body) |> Database.require
                let parent = child.assignment.Value.parent
                let id = InputId.derive [ CallId.toText sourceCall; "steer" ] |> Database.require

                let meaning = Delegation.meaning (child.id, body, revision)

                let existing =
                    query
                        transaction
                        "SELECT meaning_digest FROM inputs WHERE id = @id;"
                        [ "@id", box (InputId.toText id) ]
                        (fun reader -> reader.GetString 0)
                    |> List.tryHead

                match existing with
                | Some saved when saved <> meaning -> invalidOp "This Call already sent different guidance."
                | Some _ -> ()
                | None ->
                    if (dispatchControlsIn transaction child.id).ended then
                        invalidOp "The child has ended."

                    Delegation.validateReferences transaction parent body

                    revision
                    |> Option.iter (fun revision ->
                        let assignment = child.assignment.Value
                        let previous = assignment.brief
                        let inherited = (effectiveSessionIn transaction child.id |> Option.get).binding

                        let binding =
                            { inherited with
                                tools = revision.tools |> Option.defaultValue inherited.tools
                                workingDirectory =
                                    revision.workingDirectory |> Option.defaultValue inherited.workingDirectory
                                readScope = revision.readScope |> Option.defaultValue inherited.readScope
                                writeScope = revision.writeScope |> Option.defaultValue inherited.writeScope }

                        let brief =
                            { previous with
                                objective = revision.objective |> Option.defaultValue previous.objective
                                inputs = revision.inputs |> Option.defaultValue previous.inputs
                                binding = binding
                                requiredChecks =
                                    revision.requiredChecks |> Option.defaultValue previous.requiredChecks
                                goal = revision.goal |> Option.defaultValue previous.goal
                                deadline = revision.deadline |> Option.orElse previous.deadline }

                        if String.IsNullOrWhiteSpace(ExactText.value brief.objective) then
                            invalidOp "A child requires an objective."

                        Delegation.validateBrief transaction brief

                        if not (Set.isSubset previous.requiredChecks brief.requiredChecks) then
                            invalidOp "A revision cannot remove assigned requirements."

                        let caller = Delegation.admittedSource transaction (set [ "delegate" ]) sourceCall
                        Authority.validateChild previous.binding binding
                        Authority.validateChild caller.binding binding
                        Authority.validateChild (effectiveSessionIn transaction parent |> Option.get).binding binding
                        Delegation.validateDeadline previous.deadline brief.deadline
                        Delegation.validateReferences transaction parent brief.inputs

                        let assignment =
                            { assignment with
                                brief = brief
                                revision = assignment.revision + 1L }

                        let presentation = Delegation.presentation limits assignment

                        let updated =
                            { child with
                                binding = binding
                                assignment = Some assignment }

                        execute
                            transaction
                            "UPDATE sessions SET payload = @payload WHERE id = @session;"
                            [ "@payload", Database.blob updated
                              "@session", box (SessionId.toText child.id) ]
                        |> ignore

                        execute
                            transaction
                            "UPDATE deferred_results SET due_at = @due WHERE call_id = @call;"
                            [ "@call", box (CallId.toText handle)
                              "@due",
                              brief.deadline
                              |> Option.map (fun (Instant due) -> box due)
                              |> Option.defaultValue (box DBNull.Value) ]
                        |> ignore

                        execute
                            transaction
                            "DELETE FROM record_content WHERE record_kind = 'assignment' AND record_id = @session;"
                            [ "@session", box (SessionId.toText child.id) ]
                        |> ignore

                        rememberContent transaction "assignment" (SessionId.toText child.id) [ presentation ])

                    let pending =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND kind = 'message' AND consumed_by IS NULL AND retired = 0;"
                            [ "@session", box (SessionId.toText child.id) ]
                        |> unbox<int64>

                    if pending >= int64 transaction.limits.maxPendingInputs then
                        invalidOp "Child input capacity is full."

                    let input =
                        { id = id
                          session = child.id
                          position = nextPosition transaction
                          source =
                            { principal = SessionId.toText parent
                              channel = child.channel
                              origin = InputOrigin.Session parent }
                          kind = InputKind.Message
                          content = body }

                    appendInput transaction input meaning

                    if revision.IsSome then
                        let brief = (sessionIn transaction child.id |> Option.get).assignment.Value.brief

                        if brief.goal then
                            GoalRecords.set transaction limits input (Some(Delegation.goalDefinition brief))
                        elif GoalRecords.read transaction child.id |> Option.exists Goals.isOpen then
                            GoalRecords.set transaction limits input None)
