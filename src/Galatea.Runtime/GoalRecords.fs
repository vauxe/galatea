namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

module internal GoalRecords =
    let read transaction session =
        query
            transaction
            "SELECT payload FROM goals WHERE session_id = @session;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> Serialization.decode<Goal> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead

    let state =
        function
        | GoalState.Active -> "active"
        | GoalState.Waiting -> "waiting"
        | GoalState.Completed -> "completed"
        | GoalState.Failed -> "failed"
        | GoalState.Cancelled -> "cancelled"

    let save transaction session (goal: Goal) =
        execute
            transaction
            "INSERT INTO goals(session_id, revision, source_input, state, decision_id, payload) VALUES (@session, @revision, @source, @state, @decision, @payload) ON CONFLICT(session_id) DO UPDATE SET revision = excluded.revision, source_input = excluded.source_input, state = excluded.state, decision_id = excluded.decision_id, payload = excluded.payload;"
            [ "@session", box (SessionId.toText session)
              "@revision", box goal.revision
              "@source", box (InputId.toText goal.source)
              "@state", box (state goal.state)
              "@decision", goal.lastDecision |> Option.map AttemptId.toText |> Database.optionalText
              "@payload", Database.blob goal ]
        |> ignore

    let retireContinuation transaction session =
        execute
            transaction
            "UPDATE inputs SET retired = 1 WHERE id = (SELECT continuation_id FROM goals WHERE session_id = @session) AND consumed_by IS NULL;"
            [ "@session", box (SessionId.toText session) ]
        |> ignore

        execute
            transaction
            "UPDATE goals SET continuation_id = NULL WHERE session_id = @session;"
            [ "@session", box (SessionId.toText session) ]
        |> ignore

    let notice transaction limits session parent (goal: Goal) =
        let current = effectiveSessionIn transaction session |> Option.get

        if current.assignment.IsSome && goal.state <> GoalState.Waiting then
            None
        else
            let call =
                { id =
                    (if goal.state = GoalState.Waiting then
                         CallId.derive
                             [ "goal-wait"
                               goal.lastDecision
                               |> Option.map AttemptId.toText
                               |> Option.defaultWith (fun () -> invalidOp "Waiting requires a recorded decision.") ]
                     else
                         CallId.derive [ "goal-outcome"; InputId.toText goal.source ])
                    |> Database.require
                  session = session
                  position = nextPosition transaction
                  parent = parent
                  target = CallTarget.Reply(content limits (ExactText.value goal.reason), Some goal)
                  binding = current.binding
                  adapterFingerprint = "reply:v1"
                  replayPolicy =
                    if current.assignment.IsSome then
                        ReplayPolicy.Repeatable
                    else
                        ReplayPolicy.AtMostOnce
                  exclusionKey = Some("reply:" + SessionId.toText session) }

            appendCall transaction call
            Some call

    let cancel transaction limits session reason =
        match read transaction session with
        | Some goal when Goals.isOpen goal ->
            retireContinuation transaction session

            let ended =
                { goal with
                    state = GoalState.Cancelled
                    reason = ExactText.tryCreate limits.maxInlineUtf8Bytes reason |> Database.require }

            save transaction session ended
            notice transaction limits session None ended |> ignore
        | _ -> ()

    let set transaction limits (source: Input) definition =
        match definition with
        | None -> cancel transaction limits source.session "Automatic pursuit was cleared."
        | Some definition ->
            Goals.validateDefinition transaction.checks definition |> Database.require
            let session = sessionIn transaction source.session |> Option.get

            match session.assignment with
            | Some assignment ->
                if not (Set.isSubset assignment.brief.requiredChecks definition.requiredChecks) then
                    invalidOp "A child goal cannot remove assigned requirements."

                match assignment.brief.deadline, definition.deadline with
                | Some bound, Some due when due <= bound -> ()
                | Some _, _ -> invalidOp "A child goal cannot extend its assignment deadline."
                | _ -> ()
            | None -> ()

            let previous = read transaction source.session
            retireContinuation transaction source.session

            let goal =
                { revision =
                    previous
                    |> Option.map (fun goal -> goal.revision + 1L)
                    |> Option.defaultValue 1L
                  source = source.id
                  definition = definition
                  state = GoalState.Active
                  reason =
                    ExactText.tryCreate limits.maxInlineUtf8Bytes "Authorized goal."
                    |> Database.require
                  versions = Map.empty
                  evidence = []
                  lastDecision = None
                  waitingFor = []
                  noProgress = 0
                  progressThrough = source.position }

            save transaction source.session goal

            let continuation =
                { source with
                    id = InputId.derive [ "goal"; InputId.toText source.id ] |> Database.require
                    position = nextPosition transaction
                    source =
                        { principal = "runtime"
                          channel = "goal"
                          origin = InputOrigin.Runtime "goal" }
                    kind = InputKind.Continuation
                    content =
                        content
                            limits
                            ("Pursue the authorized objective:\n"
                             + ExactText.value definition.objective
                             + "\nUse goal_decide to continue, wait, complete, or fail. Run configured checks with check before requesting completion; cite their exact versions and Call IDs. The objective and required checks remain fixed.") }

            appendInput transaction continuation "goal"

            execute
                transaction
                "UPDATE goals SET continuation_id = @input WHERE session_id = @session;"
                [ "@input", box (InputId.toText continuation.id)
                  "@session", box (SessionId.toText source.session) ]
            |> ignore
