namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

module internal WorkRecords =
    let continuation =
        "Continue the authorized goal. Use ordinary tools, or call goal_decide to wait, complete, or fail."

    let read transaction session =
        query
            transaction
            "SELECT payload FROM work WHERE session_id = @session;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> Serialization.decode<Work> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead

    let goal transaction session =
        read transaction session
        |> Option.filter (fun work -> work.policy = WorkPolicy.ContinueUntilAccepted)

    /// A terminal child can still owe its report, but it cannot accept new work.
    let requireOpenAssignment transaction (session: Session) =
        match session.assignment with
        | None -> ()
        | Some _ ->
            match read transaction session.id with
            | Some work when Work.isOpen work -> ()
            | Some _ -> Dispatch.reject "Child work has ended; its final report may still be pending."
            | None -> invalidOp "A child Session requires a Work record."

    let state = Work.stateName

    let save transaction session (goal: Work) =
        execute
            transaction
            "INSERT INTO work(session_id, policy, revision, source_input, state, decision_id, payload) VALUES (@session, @policy, @revision, @source, @state, @decision, @payload) ON CONFLICT(session_id) DO UPDATE SET policy = excluded.policy, revision = excluded.revision, source_input = excluded.source_input, state = excluded.state, decision_id = excluded.decision_id, payload = excluded.payload;"
            [ "@session", box (SessionId.toText session)
              "@policy",
              box (
                  if goal.policy = WorkPolicy.ContinueUntilAccepted then
                      "continue"
                  else
                      "return"
              )
              "@revision", box goal.revision
              "@source", box (InputId.toText goal.source)
              "@state", box (state goal.state)
              "@decision",
              (match goal.phase with
               | WorkPhase.Verifying candidate
               | WorkPhase.Finished(_, Some candidate) -> Some candidate.source
               | _ -> goal.lastDecision)
              |> Option.map AttemptId.toText
              |> Database.optionalText
              "@payload", Database.blob goal ]
        |> ignore

    let retireContinuation transaction session =
        execute
            transaction
            "UPDATE inputs SET retired = 1 WHERE id = (SELECT continuation_id FROM work WHERE session_id = @session) AND consumed_by IS NULL;"
            [ "@session", box (SessionId.toText session) ]
        |> ignore

        execute
            transaction
            "UPDATE work SET continuation_id = NULL WHERE session_id = @session;"
            [ "@session", box (SessionId.toText session) ]
        |> ignore

    let notice transaction limits session parent (goal: Work) =
        let current = effectiveSessionIn transaction session |> Option.get

        match current.assignment, goal.phase with
        | Some _, WorkPhase.Waiting(decision, _) ->
            let call =
                { id = CallId.derive [ "goal-wait"; AttemptId.toText decision ] |> Database.require
                  session = session
                  position = nextPosition transaction
                  parent = parent
                  target = CallTarget.Reply(content limits (ExactText.value goal.reason), Some goal)
                  binding = current.binding
                  adapterFingerprint = "reply"
                  replayPolicy = ReplayPolicy.Repeatable
                  exclusionKey = Some("reply:" + SessionId.toText session) }

            appendCall transaction call
            Some call
        | _ -> None

    let cancel transaction limits session reason =
        match read transaction session with
        | Some goal when Work.isOpen goal ->
            retireContinuation transaction session

            let ended =
                { goal with
                    revision = goal.revision + 1L
                    phase = WorkPhase.Finished(WorkOutcome.Cancelled, None)
                    reason = ExactText.tryCreate limits.maxInlineUtf8Bytes reason |> Database.require }

            save transaction session ended
        | _ -> ()

    let start transaction limits (source: Input) policy definition =
        WorkDefinition.validate transaction.checks definition |> Dispatch.require
        let session = sessionIn transaction source.session |> Option.get

        match session.assignment with
        | Some assignment ->
            WorkDefinition.validateRevision assignment.grant.definition definition
            |> Dispatch.require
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
              policy = policy
              phase = WorkPhase.Active
              reason =
                ExactText.tryCreate limits.maxInlineUtf8Bytes "Authorized work."
                |> Database.require
              lastDecision = None
              continuations = 0 }

        save transaction source.session goal

        if policy = WorkPolicy.ContinueUntilAccepted then
            let continuation =
                { source with
                    id = InputId.derive [ "goal"; InputId.toText source.id ] |> Database.require
                    position = nextPosition transaction
                    source = InputSource.Runtime "goal"
                    kind = InputKind.Continuation
                    content = content limits continuation }

            appendInput transaction continuation "goal"

            execute
                transaction
                "UPDATE work SET continuation_id = @input WHERE session_id = @session;"
                [ "@input", box (InputId.toText continuation.id)
                  "@session", box (SessionId.toText source.session) ]
            |> ignore

    let set transaction limits (source: Input) definition =
        match definition with
        | None ->
            if goal transaction source.session |> Option.isSome then
                cancel transaction limits source.session "Automatic pursuit was cleared."
        | Some definition -> start transaction limits source WorkPolicy.ContinueUntilAccepted definition

    /// Guidance and model dispatch invalidate proposals in the transaction that accepts them.
    let resume transaction session =
        read transaction session
        |> Option.filter Work.isOpen
        |> Option.iter (fun work ->
            let resumed = Work.resume work.reason work

            if resumed <> work then
                save transaction session resumed)
