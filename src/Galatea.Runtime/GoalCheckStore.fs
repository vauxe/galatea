namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

module internal GoalChecks =
    let admit transaction session (parent: Call) identity (requiredChecks: Set<string>) allowNew bind =
        let binding = effectiveSessionIn transaction session |> Option.get |> _.binding

        requiredChecks
        |> Set.toList
        |> List.choose (fun name ->
            let id = CallId.derive (identity @ [ name ]) |> Database.require

            match
                query
                    transaction
                    "SELECT payload, state FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText id) ]
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1)
                |> List.tryHead
            with
            | Some existing -> Some existing
            | None when not allowNew -> None
            | None ->
                if not (Set.contains "check" binding.tools) then
                    invalidOp "This Session does not grant the check tool."

                let request =
                    { name = "check"
                      arguments =
                        ExactText.tryCreate 4096L (System.Text.Json.JsonSerializer.Serialize {| name = name |})
                        |> Database.require }

                let fingerprint, policy, key = bind id request |> Database.require

                let call =
                    { id = id
                      session = session
                      position = nextPosition transaction
                      parent = Some parent.id
                      target = CallTarget.Tool(request, None)
                      binding = binding
                      adapterFingerprint = fingerprint
                      replayPolicy = policy
                      exclusionKey = key }

                appendCall transaction call
                Some(call, "admitted"))

    let pending transaction (call: Call, state) =
        state = "admitted"
        || state = "running"
        || (scalar
                transaction
                "SELECT COUNT(*) FROM deferred_results WHERE call_id = @call AND state = 'pending';"
                [ "@call", box (CallId.toText call.id) ]
            |> unbox<int64> > 0L)

    let request transaction session (stop: AttemptId) bind =
        let goal =
            GoalRecords.read transaction session
            |> Option.filter Goals.isOpen
            |> Option.defaultWith (fun () -> invalidOp "No active goal.")

        let controls = dispatchControlsIn transaction session

        if controls.ended || controls.paused || controls.budgetPaused then
            invalidOp "The Session cannot start goal checks."

        let attempt = attemptIn transaction stop
        let parent, _ = callIn transaction attempt.call

        let revision =
            scalar
                transaction
                "SELECT goal_revision FROM calls WHERE id = @call;"
                [ "@call", box (CallId.toText parent.id) ]

        let natural =
            match attempt.request, attempt.outcome with
            | Some { purpose = ModelPurpose.Respond }, Some(CallOutcome.Returned(AttemptOutput.Model response)) ->
                response.stopReason = StopReason.Natural
            | _ -> false

        if
            parent.session <> session
            || isNull revision
            || revision = box System.DBNull.Value
            || unbox<int64> revision <> goal.revision
            || not natural
            || callCancelled transaction parent
        then
            invalidOp "The stopping point does not belong to this goal revision."

        admit
            transaction
            session
            parent
            [ "goal-check"; InputId.toText goal.source; AttemptId.toText stop ]
            goal.definition.requiredChecks
            true
            bind

[<AutoOpen>]
module GoalCheckStore =
    type Store with
        member this.RequestGoalChecks(session, stop, bind) =
            this.Transact(fun transaction -> GoalChecks.request transaction session stop bind)
