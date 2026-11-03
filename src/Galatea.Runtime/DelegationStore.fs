namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

module internal Delegation =
    let childId call =
        SessionId.derive [ "child"; CallId.toText call ]
        |> Result.mapError _.Message
        |> Database.require

    let presentation limits (assignment: ChildAssignment) =
        let heading =
            content
                limits
                ("Assignment from Session "
                 + SessionId.toText assignment.parent
                 + ". Objective:\n"
                 + ExactText.value assignment.grant.definition.objective)

        AgentContent.tryCreate limits (AgentContent.parts heading @ AgentContent.parts assignment.grant.inputs)
        |> Result.mapError _.Message
        |> Database.require

    let meaning value =
        Serialization.encode value |> ContentDigest.compute |> ContentDigest.toText

    let validateBrief (brief: DelegationBrief) =
        TaskDefinition.validate brief.definition |> Dispatch.require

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
                Dispatch.reject "The parent cannot grant content it cannot read."

    let sessionTarget transaction source target allowParent =
        let caller = requireDelegationCall transaction source

        let recipient =
            sessionIn transaction target
            |> Option.defaultWith (fun () -> Dispatch.reject "Target Session is unavailable.")

        let child =
            recipient.assignment
            |> Option.exists (fun assignment -> assignment.parent = caller.session)

        let parent =
            allowParent
            && (sessionIn transaction caller.session
                |> Option.bind _.assignment
                |> Option.exists (fun assignment -> assignment.parent = target))

        if not (child || parent) then
            Dispatch.reject "The target must be a direct child or permitted parent."

        caller, recipient

    type ReportState =
        { assignment: ChildAssignment
          execution: CallId
          executionPosition: int64
          own: ControlState
          controls: ControlState
          sourceCancelled: bool
          cancelled: bool
          activeSample: (string * string * string) list
          pending: int64
          owed: int64
          latest: CallObservation option
          goal: Goal option
          final: bool }

    let reportState transaction (child: Session) =
        let assignment = child.assignment.Value
        let own = controlsIn transaction child.id
        let controls = dispatchControlsIn transaction child.id

        let execution =
            scalar
                transaction
                "SELECT execution_call FROM sessions WHERE id = @session;"
                [ "@session", box (SessionId.toText child.id) ]
            |> unbox<string>
            |> CallId.tryParse
            |> Result.mapError _.Message
            |> Database.require

        let executionPosition =
            scalar
                transaction
                "SELECT execution_position FROM sessions WHERE id = @session;"
                [ "@session", box (SessionId.toText child.id) ]
            |> unbox<int64>

        let sourceCancelled =
            callIn transaction execution |> fst |> callAuthorityCancelled transaction

        let cancelled = controls.ended || own.stopped || sourceCancelled

        let activeSample =
            query
                transaction
                "SELECT id, kind, state FROM calls WHERE session_id = @session AND state <> 'settled' ORDER BY CASE WHEN kind = 'tool' AND state IN ('running', 'blocked') THEN 0 ELSE 1 END, position LIMIT 33;"
                [ "@session", box (SessionId.toText child.id) ]
                (fun reader -> reader.GetString 0, reader.GetString 1, reader.GetString 2)

        let pending =
            scalar
                transaction
                "SELECT COUNT(*) FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1;"
                [ "@session", box (SessionId.toText child.id) ]
            |> unbox<int64>

        let owed =
            scalar
                transaction
                "SELECT COUNT(*) FROM sessions s JOIN calls c ON c.id = s.execution_call WHERE c.session_id = @session AND c.cancelled <> @revoked AND s.report_input IS NULL;"
                [ "@session", box (SessionId.toText child.id)
                  "@revoked", box CallCancellation.AuthorityRevoked ]
            |> unbox<int64>

        let latest =
            query
                transaction
                "SELECT a.payload FROM observations a JOIN calls c ON c.id = a.id WHERE c.session_id = @session AND c.position > @execution_position AND a.purpose = 'respond' AND a.context_committed = 1 ORDER BY a.position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText child.id)
                  "@execution_position", box executionPosition ]
                (fun reader -> Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 0))
            |> List.tryHead

        let goal =
            GoalRecords.read transaction child.id
            |> Option.filter (fun goal ->
                Goal.isOpen goal
                || (scalar
                        transaction
                        "SELECT position FROM entries WHERE id = @id;"
                        [ "@id", box (EntryId.toText goal.source) ]
                    |> unbox<int64>)
                   >= executionPosition)

        let final =
            match latest with
            | Some { request = Some { purpose = ModelPurpose.Respond }
                     completion = Some { outcome = CallOutcome.Returned(InvocationOutput.Model response) } } ->
                response.stopReason = StopReason.Natural
                && (response.items
                    |> List.exists (function
                        | ModelItem.ToolCall _ -> true
                        | _ -> false)
                    |> not)
            | _ -> false

        { assignment = assignment
          execution = execution
          executionPosition = executionPosition
          own = own
          controls = controls
          sourceCancelled = sourceCancelled
          cancelled = cancelled
          activeSample = activeSample
          pending = pending
          owed = owed
          latest = latest
          goal = goal
          final = final }

    let ordinaryFinished state =
        state.goal.IsNone
        && state.activeSample.IsEmpty
        && state.final
        && state.pending = 0L
        && state.owed = 0L

    let reportOutcome includeSuspended state =
        if state.cancelled then
            Some("cancelled", None)
        elif
            state.goal.IsNone
            && state.activeSample.IsEmpty
            && state.pending = 0L
            && state.latest.IsNone
        then
            Some("cancelled", Some "No pending task input remains before dispatch.")
        elif
            not includeSuspended
            && (state.own.paused || state.own.stopped || state.own.budgetPaused)
        then
            None
        else
            match state.goal with
            | Some goal when
                not (Goal.isOpen goal)
                && state.pending = 0L
                && state.activeSample.IsEmpty
                && state.owed = 0L
                ->
                let status =
                    match goal.state with
                    | GoalState.Completed -> "returned"
                    | GoalState.Cancelled -> "cancelled"
                    | _ -> "failed"

                Some(status, Some(ExactText.value goal.reason))
            | None when ordinaryFinished state -> Some("returned", None)
            | _ -> None

[<AutoOpen>]
module DelegationStore =
    type Store with
        member this.HasPendingChildReport(?includeSuspended: bool) =
            let includeSuspended = defaultArg includeSuspended true

            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT s.payload, c.state, c.initial_result FROM sessions s JOIN calls c ON c.id = s.execution_call WHERE s.report_input IS NULL;"
                    []
                    (fun reader ->
                        Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0),
                        reader.GetString 1,
                        reader.GetInt64 2)
                |> List.exists (fun (child, sourceState, initial) ->
                    let state = Delegation.reportState transaction child

                    let ready = Delegation.reportOutcome includeSuspended state |> Option.isSome

                    (state.cancelled
                     || ((sourceState = "settled" || sourceState = "blocked") && initial = 1L && ready))))

        member internal this.ChildClosures() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT s.payload FROM sessions s JOIN calls c ON c.id = s.execution_call WHERE s.report_input IS NULL AND c.state IN ('settled', 'blocked') AND c.initial_result = 1;"
                    []
                    (fun reader -> Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0))
                |> List.choose (fun child ->
                    let state = Delegation.reportState transaction child

                    if not state.cancelled && (Delegation.reportOutcome false state).IsSome then
                        Some(child.id, state.latest |> Option.map _.id)
                    else
                        None))

        member internal this.SuspendChildCleanup(limits, session, response, detail) =
            this.Transact(fun transaction ->
                match sessionIn transaction session with
                | Some child when child.assignment.IsSome ->
                    let state = Delegation.reportState transaction child

                    if
                        state.cancelled
                        || (state.latest |> Option.map _.id) <> response
                        || (Delegation.reportOutcome true state).IsNone
                    then
                        None
                    else
                        saveControls
                            transaction
                            session
                            { state.own with
                                paused = true
                                compactRequested = false }

                        let position = nextPosition transaction

                        let input =
                            { id =
                                EntryId.derive [ "child-cleanup"; SessionId.toText session; string position ]
                                |> Result.mapError _.Message
                                |> Database.require
                              session = session
                              position = position
                              source = InputSource.Runtime "child-cleanup"
                              kind = InputKind.Notice
                              content =
                                content
                                    limits
                                    (ContentPreview.text
                                        limits.maxInlineUtf8Bytes
                                        ("Child cleanup could not be confirmed: " + detail)) }

                        appendInput transaction input "runtime"
                        Some input
                | _ -> None)

        member this.AdvanceChildren(limits, _instant, ?canClose: SessionId -> CallId option -> bool) =
            let canClose = defaultArg canClose (fun _ _ -> true)

            this.TransactWithContent(fun transaction ->
                let upperPosition () =
                    scalar
                        transaction
                        "SELECT COALESCE(MAX(c.position), 0) FROM calls c JOIN sessions s ON s.execution_call = c.id WHERE s.report_input IS NULL;"
                        []
                    |> unbox<int64>

                let batch after through =
                    query
                        transaction
                        "SELECT s.payload, c.state, c.initial_result, c.position FROM sessions s JOIN calls c ON c.id = s.execution_call WHERE s.report_input IS NULL AND c.position > @after AND c.position <= @through ORDER BY c.position LIMIT 128;"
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
                    let state = Delegation.reportState transaction child
                    let assignment = state.assignment
                    let sourceCancelled = state.sourceCancelled
                    let cancelled = state.cancelled
                    let active = state.activeSample
                    let latest = state.latest

                    if cancelled then
                        GoalRecords.cancel transaction limits child.id "Assignment was cancelled."

                    let outcome = Delegation.reportOutcome true state

                    match outcome with
                    | Some(status, reason) when
                        (cancelled
                         || ((sourceState = "settled" || sourceState = "blocked") && initial = 1L))
                        && (cancelled || canClose child.id (latest |> Option.map _.id))
                        ->
                        let goal = GoalRecords.read transaction child.id

                        let unresolved =
                            active
                            |> List.choose (fun (id, kind, state) ->
                                if kind = "tool" && (state = "running" || state = "blocked") then
                                    Some id
                                else
                                    None)

                        let finalSources =
                            latest
                            |> Option.map (fun observation ->
                                match observation.outcome with
                                | Some(CallOutcome.Returned(InvocationOutput.Model response)) ->
                                    response.items
                                    |> List.choose (function
                                        | ModelItem.Text body -> Some body
                                        | _ -> None)
                                | _ -> [])
                            |> Option.defaultValue []

                        let finalOutput =
                            if finalSources.IsEmpty then
                                None
                            else
                                let exact =
                                    finalSources
                                    |> List.collect AgentContent.parts
                                    |> Serialization.encode
                                    |> Utf8.decode

                                let body =
                                    this.TextContentIn(
                                        transaction,
                                        { limits with maxInlineUtf8Bytes = 0L },
                                        "application/json",
                                        exact
                                    )

                                grantContent transaction assignment.parent (nextPosition transaction) body

                                for source in finalSources do
                                    grantContent transaction assignment.parent (nextPosition transaction) source

                                Some body

                        let report =
                            System.Text.Json.JsonSerializer.Serialize
                                {| status = status
                                   execution = string state.executionPosition
                                   source_invocation = CallId.toText state.execution
                                   source_response = latest |> Option.map (fun value -> CallId.toText value.id)
                                   child = SessionId.toText child.id
                                   output =
                                    finalOutput
                                    |> Option.map (fun body ->
                                        AgentContent.references body
                                        |> List.map (fun reference ->
                                            ContentDigest.toText (ExactContentRef.digest reference)))
                                   goal =
                                    goal
                                    |> Option.map (fun goal ->
                                        {| revision = goal.revision
                                           state = GoalRecords.state goal.state
                                           reason = ExactText.value goal.reason
                                           evidence = goal.observations |> List.map CallId.toText |})
                                   reason = reason
                                   unresolved = List.truncate 32 unresolved
                                   unresolved_more = unresolved.Length > 32 |}
                            |> fun value -> this.TextContentIn(transaction, limits, "application/json", value)

                        let boundary = nextPosition transaction

                        saveControls
                            transaction
                            child.id
                            { state.own with
                                cancelPosition = boundary
                                compactRequested = false }

                        if cancelled then
                            cancelSessionWork transaction limits child.id _instant

                        let input =
                            { id =
                                EntryId.derive
                                    [ SessionId.toText child.id; string state.executionPosition; "child-report" ]
                                |> Result.mapError _.Message
                                |> Database.require
                              session = assignment.parent
                              position = nextPosition transaction
                              source = InputSource.Session child.id
                              kind = InputKind.Observation
                              content = report }

                        ChildMessages.insert
                            transaction
                            (latest |> Option.map _.id |> Option.defaultValue state.execution)
                            "child-report"
                            input

                        rememberContent
                            transaction
                            "input"
                            (EntryId.toText input.id)
                            (report :: (Option.toList finalOutput @ finalSources))

                        ChildMessages.applyWake transaction input


                        if not sourceCancelled then
                            GoalRecords.resume transaction assignment.parent

                        if sourceCancelled then
                            execute
                                transaction
                                "UPDATE entries SET retired = 1 WHERE id = @id;"
                                [ "@id", box (EntryId.toText input.id) ]
                            |> ignore

                        execute
                            transaction
                            "UPDATE sessions SET report_input = @input WHERE execution_call = @call AND report_input IS NULL;"
                            [ "@input", box (EntryId.toText input.id)
                              "@call", box (CallId.toText state.execution) ]
                        |> ignore

                        count <- count + 1
                    | _ -> ()

                count)

        member this.StartChild(limits, sourceCall, brief: DelegationBrief) =
            this.Transact(fun transaction ->
                requireAdmission transaction

                let source = requireDelegationCall transaction sourceCall

                let id = Delegation.childId sourceCall

                match sessionIn transaction id with
                | Some _ ->
                    let saved =
                        scalar
                            transaction
                            "SELECT assignment_digest FROM sessions WHERE assignment_call = @call;"
                            [ "@call", box (CallId.toText sourceCall) ]

                    if saved <> box (Delegation.meaning brief) then
                        Dispatch.reject "This Call already created a different assignment."

                    id
                | None ->
                    let parent = effectiveSessionIn transaction source.session |> Option.get
                    Authority.validateChild source.binding brief.binding
                    Authority.validateChild parent.binding brief.binding

                    Delegation.validateBrief brief

                    ChildMessages.requireExecutionCapacity transaction

                    if not (ChildMessages.capacity transaction parent.id) then
                        Dispatch.reject "Parent inbox cannot reserve a final notification."

                    Delegation.validateReferences transaction parent.id brief.inputs

                    let assignment =
                        { call = sourceCall
                          parent = parent.id
                          grant =
                            { definition = brief.definition
                              inputs = brief.inputs
                              binding = brief.binding } }

                    let presentation = Delegation.presentation limits assignment

                    let child =
                        { id = id
                          selector = "child:" + CallId.toText sourceCall
                          title = None
                          preview = None
                          binding = brief.binding
                          assignment = Some assignment }

                    execute
                        transaction
                        "INSERT INTO sessions(id, root_id, assignment_call, execution_call, assignment_digest, selector, controls, payload) VALUES (@id, @root, @call, @call, @meaning, @selector, @controls, @payload);"
                        [ "@id", box (SessionId.toText id)
                          "@root", box (SessionId.toText (rootSessionIn transaction parent.id))
                          "@call", box (CallId.toText sourceCall)
                          "@meaning", box (Delegation.meaning brief)
                          "@selector", box child.selector
                          "@controls", Database.blob ControlState.initial
                          "@payload", Database.blob child ]
                    |> ignore

                    let input =
                        { id =
                            EntryId.derive [ CallId.toText sourceCall; "assignment" ]
                            |> Result.mapError _.Message
                            |> Database.require
                          session = id
                          position = nextPosition transaction
                          source = InputSource.Session parent.id
                          kind = InputKind.Message
                          content = content limits "Begin the recorded assignment." }

                    appendInput transaction input "assignment"

                    execute
                        transaction
                        "UPDATE sessions SET execution_position = @position WHERE id = @session;"
                        [ "@session", box (SessionId.toText id); "@position", box input.position ]
                    |> ignore

                    if brief.goal then
                        GoalRecords.start transaction limits input.session input.id brief.definition

                    rememberContent transaction "assignment" (SessionId.toText id) [ presentation ]

                    id)

        member this.StartedChild(sourceCall) =
            this.Transact(fun transaction ->
                requireDelegationCall transaction sourceCall |> ignore

                sessionIn transaction (Delegation.childId sourceCall) |> Option.map _.id)

        member this.SendDelegateMessage
            (limits, sourceCall, target, body: AgentContent, followup, goalChange: ChildGoalChange option)
            =
            this.Transact(fun transaction ->
                requireAdmission transaction

                let caller, _recipient =
                    Delegation.sessionTarget transaction sourceCall target (not followup)

                ContentPart.validateAll limits (AgentContent.parts body)
                |> Result.mapError _.Message
                |> Dispatch.require

                Delegation.validateReferences transaction caller.session body

                let id =
                    EntryId.derive [ CallId.toText sourceCall; "delegate-message" ]
                    |> Result.mapError _.Message
                    |> Database.require

                let meaning = Delegation.meaning (target, body, followup, goalChange)

                match
                    EntryReceipt.duplicateIn
                        transaction
                        id
                        meaning
                        (Some target)
                        "This invocation already sent a different message."
                with
                | Some receipt -> receipt
                | None ->
                    if (controlsIn transaction target).ended then
                        Dispatch.reject "Target Session has closed."

                    if not followup && goalChange.IsSome then
                        Dispatch.reject "Only a follow-up can change the Goal."

                    if not (ChildMessages.capacity transaction target) then
                        Dispatch.reject "Recipient inbox capacity is full."

                    goalChange
                    |> Option.iter (fun change ->
                        let revision = GoalRecords.revision transaction target

                        if change.expectedRevision <> revision then
                            Dispatch.reject (sprintf "Goal revision conflict. Current revision: %d." revision))

                    let executionComplete =
                        scalar
                            transaction
                            "SELECT report_input IS NOT NULL FROM sessions WHERE id = @session;"
                            [ "@session", box (SessionId.toText target) ]
                        |> unbox<int64>
                        <> 0L

                    if
                        followup
                        && not executionComplete
                        && (Delegation.reportState transaction _recipient).cancelled
                    then
                        Dispatch.reject
                            "The cancelled execution still owes its final notification. Wait before a new follow-up."

                    if followup && executionComplete then
                        ChildMessages.requireExecutionCapacity transaction

                        if not (ChildMessages.capacity transaction caller.session) then
                            Dispatch.reject "Parent inbox cannot reserve a final notification."

                        execute
                            transaction
                            "UPDATE sessions SET execution_call = @call, report_input = NULL WHERE id = @session;"
                            [ "@call", box (CallId.toText sourceCall)
                              "@session", box (SessionId.toText target) ]
                        |> ignore

                    let input =
                        { id = id
                          session = target
                          position = nextPosition transaction
                          source = InputSource.Session caller.session
                          kind = InputKind.Message
                          content = body }

                    appendInput transaction input meaning

                    if followup && executionComplete then
                        execute
                            transaction
                            "UPDATE sessions SET execution_position = @position WHERE id = @session;"
                            [ "@session", box (SessionId.toText target); "@position", box input.position ]
                        |> ignore

                    if followup then
                        let own = controlsIn transaction target

                        saveControls
                            transaction
                            target
                            { own with
                                stopped = false
                                outputRepairs = 0 }

                        goalChange
                        |> Option.iter (fun change ->
                            match change.action with
                            | ChildGoalAction.Set definition ->
                                GoalRecords.start transaction limits target id definition
                            | ChildGoalAction.Reactivate ->
                                let goal =
                                    GoalRecords.read transaction target
                                    |> Option.defaultWith (fun () -> Dispatch.reject "No Goal exists to reactivate.")

                                GoalRecords.start transaction limits target id goal.definition
                            | ChildGoalAction.Clear ->
                                GoalRecords.retireContinuation transaction target
                                // Keep a revision tombstone so stale edits cannot recreate a cleared Goal.
                                let previous = GoalRecords.read transaction target

                                match previous with
                                | Some goal ->
                                    GoalRecords.save
                                        transaction
                                        target
                                        { goal with
                                            revision = change.expectedRevision + 1L
                                            state = GoalState.Cancelled }
                                | None ->
                                    GoalRecords.start
                                        transaction
                                        limits
                                        target
                                        id
                                        { objective =
                                            ExactText.tryCreate limits.maxInlineUtf8Bytes "Cleared goal."
                                            |> Result.mapError _.Message
                                            |> Database.require }

                                    GoalRecords.retireContinuation transaction target

                                execute
                                    transaction
                                    "UPDATE goals SET payload = NULL, state = 'cancelled' WHERE session_id = @session;"
                                    [ "@session", box (SessionId.toText target) ]
                                |> ignore)
                    else
                        ChildMessages.applyWake transaction input

                    GoalRecords.resume transaction target

                    { entry = id
                      session = target
                      position = input.position
                      duplicate = false })

        member this.DelegateStatus(sourceCall, target) =
            this.Transact(fun transaction ->
                let _, child = Delegation.sessionTarget transaction sourceCall target false
                let controls = dispatchControlsIn transaction child.id

                let source, execution, report =
                    query
                        transaction
                        "SELECT execution_call, execution_position, report_input FROM sessions WHERE id = @session;"
                        [ "@session", box (SessionId.toText target) ]
                        (fun reader ->
                            reader.GetString 0,
                            string (reader.GetInt64 1),
                            if reader.IsDBNull 2 then None else Some(reader.GetString 2))
                    |> List.exactlyOne

                let active =
                    query
                        transaction
                        "SELECT id, state FROM calls WHERE session_id = @session AND state <> 'settled' ORDER BY position LIMIT 33;"
                        [ "@session", box (SessionId.toText target) ]
                        (fun reader ->
                            {| invocation = reader.GetString 0
                               state = reader.GetString 1 |})

                {| session = SessionId.toText target
                   execution = execution
                   source_invocation = source
                   report = report
                   paused = controls.paused
                   stopped = controls.stopped
                   closed = controls.ended
                   goal_revision = GoalRecords.revision transaction target
                   goal =
                    GoalRecords.read transaction target
                    |> Option.map (fun goal -> GoalRecords.state goal.state)
                   active = List.truncate 32 active
                   active_more = active.Length > 32 |})

        member this.WaitDelegate
            (sourceCall, target: SessionId option, timeoutMs: int, cancellation: System.Threading.CancellationToken)
            =
            task {
                if timeoutMs < 1 || timeoutMs > 60000 then
                    return Error "Wait timeout must be between 1 and 60000 milliseconds."
                else
                    let snapshot () =
                        this.Transact(fun transaction ->
                            let caller = requireDelegationCall transaction sourceCall

                            target
                            |> Option.iter (fun child ->
                                Delegation.sessionTarget transaction sourceCall child false |> ignore)

                            let unread =
                                scalar
                                    transaction
                                    "SELECT COUNT(*) FROM entries WHERE session_id = @session AND kind IN ('message', 'observation') AND consumed_by IS NULL AND retired = 0;"
                                    [ "@session", box (SessionId.toText caller.session) ]
                                |> unbox<int64>

                            let children =
                                query
                                    transaction
                                    "SELECT s.id, s.controls, s.execution_call, s.report_input, (SELECT COALESCE(MAX(position),0) FROM calls WHERE session_id=s.id), (SELECT COALESCE(MAX(position),0) FROM observations WHERE id IN (SELECT id FROM calls WHERE session_id=s.id)), (SELECT COUNT(*) FROM calls WHERE session_id=s.id AND state='running') FROM sessions s JOIN calls c ON c.id=s.assignment_call WHERE c.session_id=@session AND (@target IS NULL OR s.id=@target) ORDER BY s.id;"
                                    [ "@session", box (SessionId.toText caller.session)
                                      "@target", target |> Option.map SessionId.toText |> Database.optionalText ]
                                    (fun reader ->
                                        reader.GetString 0,
                                        reader.GetFieldValue<byte[]> 1 |> Convert.ToBase64String,
                                        reader.GetString 2,
                                        (if reader.IsDBNull 3 then "" else reader.GetString 3),
                                        reader.GetInt64 4,
                                        reader.GetInt64 5,
                                        reader.GetInt64 6)

                            unread, children)

                    match snapshot () with
                    | Error error -> return Error error
                    | Ok(initialUnread, baseline) ->
                        let clock = System.Diagnostics.Stopwatch.StartNew()
                        let mutable result = if initialUnread > 0L then Some(Ok "messages") else None

                        while result.IsNone do
                            let signal =
                                System.Threading.Tasks.TaskCompletionSource<unit>(
                                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            use _subscription =
                                this.Changed.Subscribe(fun () -> signal.TrySetResult() |> ignore)

                            match snapshot () with
                            | Error error -> result <- Some(Error error)
                            | Ok(unread, _) when unread > 0L -> result <- Some(Ok "messages")
                            | Ok(_, current) when current <> baseline -> result <- Some(Ok "changed")
                            | _ ->
                                let remaining = timeoutMs - int clock.ElapsedMilliseconds

                                if remaining <= 0 then
                                    result <- Some(Ok "timeout")
                                else
                                    try
                                        do!
                                            signal.Task.WaitAsync(
                                                TimeSpan.FromMilliseconds(float remaining),
                                                cancellation
                                            )
                                    with :? TimeoutException ->
                                        result <- Some(Ok "timeout")

                        return result.Value
            }

        member this.PendingChildren(session) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT s.execution_call, s.id FROM sessions s JOIN calls c ON c.id = s.execution_call WHERE c.session_id = @session AND s.report_input IS NULL ORDER BY c.position LIMIT 128;"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader ->
                        {| handle = reader.GetString 0
                           child = reader.GetString 1 |}))
