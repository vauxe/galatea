namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

module internal GoalRecords =
    let continuation =
        "Continue the authorized goal. Use ordinary tools, or call goal_decide to wait, complete, or fail."

    let read transaction session =
        query
            transaction
            "SELECT payload FROM goals WHERE session_id = @session AND payload IS NOT NULL;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> Serialization.decode<Goal> (reader.GetFieldValue<byte[]> 0))
        |> List.tryHead

    /// A terminal child can still owe its report, but it cannot accept new work.
    let requireOpenAssignment transaction (session: Session) =
        match session.assignment with
        | None -> ()
        | Some _ ->
            if
                (dispatchControlsIn transaction session.id).ended
                || (dispatchControlsIn transaction session.id).cancelPosition = System.Int64.MaxValue
            then
                Dispatch.reject "This child Session has closed."

    let revision transaction session =
        query
            transaction
            "SELECT revision FROM goals WHERE session_id = @session;"
            [ "@session", box (SessionId.toText session) ]
            (fun reader -> reader.GetInt64 0)
        |> List.tryHead
        |> Option.defaultValue 0L

    let state = Goal.stateName

    let save transaction session (goal: Goal) =
        execute
            transaction
            "INSERT INTO goals(session_id, revision, source_entry, state, decision_id, payload) VALUES (@session, @revision, @source, @state, @decision, @payload) ON CONFLICT(session_id) DO UPDATE SET revision = excluded.revision, source_entry = excluded.source_entry, state = excluded.state, decision_id = excluded.decision_id, payload = excluded.payload;"
            [ "@session", box (SessionId.toText session)
              "@revision", box goal.revision
              "@source", box (EntryId.toText goal.source)
              "@state", box (state goal.state)
              "@decision", goal.lastDecision |> Option.map CallId.toText |> Database.optionalText
              "@payload", Database.blob goal ]
        |> ignore

    let retireContinuation transaction session =
        execute
            transaction
            "UPDATE entries SET retired = 1 WHERE id = (SELECT continuation_id FROM goals WHERE session_id = @session) AND consumed_by IS NULL;"
            [ "@session", box (SessionId.toText session) ]
        |> ignore

        execute
            transaction
            "UPDATE goals SET continuation_id = NULL WHERE session_id = @session;"
            [ "@session", box (SessionId.toText session) ]
        |> ignore

    let cancel transaction limits session reason =
        match read transaction session with
        | Some goal when Goal.isOpen goal ->
            retireContinuation transaction session

            let ended =
                { goal with
                    revision = goal.revision + 1L
                    state = GoalState.Cancelled
                    reason =
                        ExactText.tryCreate limits.maxInlineUtf8Bytes reason
                        |> Result.mapError _.Message
                        |> Stored.corruptOnError }

            save transaction session ended
        | _ -> ()

    /// The heading that precedes an open goal's objective in the Session presentation.
    let presentationHeader revision source =
        "Authorized goal revision "
        + string revision
        + " from entry "
        + EntryId.toText source
        + "\nObjective:\n"

    /// Presentation of an open goal. Admission refuses an objective for which this cannot fit.
    let presentation limits revision source definition =
        tryContent limits (presentationHeader revision source + ExactText.value definition)

    let start transaction limits session source definition =
        Goal.validateObjective definition |> Dispatch.rejectOnError

        let previousRevision =
            query
                transaction
                "SELECT revision FROM goals WHERE session_id = @session;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetInt64 0)
            |> List.tryHead
            |> Option.defaultValue 0L

        presentation limits (previousRevision + 1L) source definition
        |> Result.mapError (fun reason -> "Goal objective is too large to present: " + reason)
        |> Dispatch.rejectOnError
        |> ignore

        retireContinuation transaction session

        let goal =
            { revision = previousRevision + 1L
              source = source
              definition = definition
              state = GoalState.Active
              observations = []
              reason =
                ExactText.tryCreate limits.maxInlineUtf8Bytes "Authorized goal."
                |> Result.mapError _.Message
                |> Stored.corruptOnError
              lastDecision = None
              continuations = 0 }

        save transaction session goal

        let continuation =
            { session = session
              id =
                EntryId.derive [ "goal"; EntryId.toText source ]
                |> Result.mapError _.Message
                |> Stored.corruptOnError
              position = nextPosition transaction
              source = InputSource.Runtime "goal"
              kind = InputKind.Continuation
              content = content limits continuation }

        appendInput transaction continuation "goal"

        execute
            transaction
            "UPDATE goals SET continuation_id = @input WHERE session_id = @session;"
            [ "@input", box (EntryId.toText continuation.id)
              "@session", box (SessionId.toText session) ]
        |> ignore

    let set transaction limits session source definition =
        match definition with
        | None ->
            if read transaction session |> Option.isSome then
                cancel transaction limits session "Automatic pursuit was cleared."
        | Some definition -> start transaction limits session source definition

    /// Guidance and model dispatch invalidate proposals in the transaction that accepts them.
    let resume transaction session =
        read transaction session
        |> Option.filter Goal.isOpen
        |> Option.iter (fun work ->
            let resumed = Goal.resume work.reason work

            if resumed <> work then
                save transaction session resumed)

    let notice transaction limits session source (goal: Goal) =
        let current = sessionIn transaction session |> Option.get

        match current.assignment with
        | Some assignment when goal.state = GoalState.Waiting ->
            ChildMessages.sendNotice
                transaction
                session
                source
                "goal-wait"
                (content limits (ExactText.value goal.reason))

            resume transaction assignment.parent
        | _ -> ()
