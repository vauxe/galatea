namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

module private Presentation =
    let work transaction session =
        let rows sql read =
            query transaction sql [ "@session", box (SessionId.toText session) ] read

        let calls =
            rows
                "SELECT id, kind, state FROM calls WHERE session_id = @session AND kind <> 'model' AND state <> 'settled' ORDER BY position LIMIT 33;"
                (fun reader ->
                    {| call = reader.GetString 0
                       kind = reader.GetString 1
                       state = reader.GetString 2 |})

        let deferred =
            rows
                "SELECT call_id, kind, due_at FROM deferred_results WHERE session_id = @session AND state = 'pending' ORDER BY due_at, call_id LIMIT 33;"
                (fun reader ->
                    {| call = reader.GetString 0
                       kind = reader.GetString 1
                       due = if reader.IsDBNull 2 then None else Some(reader.GetInt64 2) |})

        let inputs =
            rows
                "SELECT id, kind FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND kind <> 'presentation' ORDER BY position LIMIT 33;"
                (fun reader ->
                    {| input = reader.GetString 0
                       kind = reader.GetString 1 |})

        if calls.IsEmpty && deferred.IsEmpty then
            None
        else
            Some(
                "Work still recorded by Runtime; use status and recall for current details.\n"
                + (Serialization.encode
                    {| calls = List.truncate 32 calls
                       deferred = List.truncate 32 deferred
                       inputs = List.truncate 32 inputs
                       more = calls.Length > 32 || deferred.Length > 32 || inputs.Length > 32 |}
                   |> Utf8.decode)
            )

[<AutoOpen>]
module PresentationStore =
    type Store with
        member this.PresentationEpoch(session) =
            this.Transact(fun transaction ->
                let epoch = presentationEpochIn transaction session

                let presented =
                    scalar
                        transaction
                        "SELECT presentation_epoch FROM sessions WHERE id = @session;"
                        [ "@session", box (SessionId.toText session) ]

                if presented = box epoch then None else Some epoch)

        member internal this.RecordPresentationForDispatch
            (
                limits,
                session,
                epoch,
                presentation: AgentContent option,
                ?expectedBinding: SessionBinding,
                ?expectedCancelPosition: int64
            ) =
            this.TransactDispatchWithContent(fun transaction ->
                validateCancellation transaction session expectedCancelPosition
                expectedBinding |> Option.iter (validateBinding transaction session)

                if presentationEpochIn transaction session <> epoch then
                    raise (DispatchException DispatchError.StaleRequest)

                let presented =
                    scalar
                        transaction
                        "SELECT presentation_epoch FROM sessions WHERE id = @session;"
                        [ "@session", box (SessionId.toText session) ]

                if presented <> box epoch then
                    let goal = WorkRecords.read transaction session |> Option.filter Work.isOpen

                    let presentations =
                        [ match sessionIn transaction session |> Option.bind _.assignment with
                          | Some assignment when
                              goal
                              |> Option.exists (fun goal -> goal.definition = assignment.grant.definition)
                              ->
                              // The goal presents the same definition with its authorization and checks.
                              yield "brief", assignment.grant.inputs
                          | Some assignment -> yield "brief", Delegation.presentation limits assignment
                          | None -> ()
                          match goal with
                          | Some goal ->
                              let deadline =
                                  goal.definition.deadline
                                  |> Option.map (fun (Instant value) ->
                                      DateTimeOffset.FromUnixTimeMilliseconds(value).ToString("O"))
                                  |> Option.defaultValue "none"

                              let header =
                                  (if goal.policy = WorkPolicy.ContinueUntilAccepted then
                                       "Authorized goal revision "
                                   else
                                       "Assigned work revision ")
                                  + string goal.revision
                                  + " from Input "
                                  + InputId.toText goal.source
                                  + "\nRequired checks: "
                                  + String.concat ", " (Set.toList goal.definition.requiredChecks)
                                  + "\nDeadline: "
                                  + deadline
                                  + "\nObjective:\n"

                              yield "goal", content limits (header + ExactText.value goal.definition.objective)
                          | None -> ()
                          match presentation with
                          | Some notes -> yield "notes", notes
                          | None -> ()
                          match Presentation.work transaction session with
                          | Some work ->
                              yield "work", this.TextContentIn(transaction, limits, "text/plain; charset=utf-8", work)
                          | None -> () ]

                    let controls = dispatchControlsIn transaction session

                    if controls.ended then
                        Dispatch.reject "Session has ended."

                    execute
                        transaction
                        "UPDATE inputs SET retired = 1 WHERE session_id = @session AND kind = 'presentation' AND consumed_by IS NULL;"
                        [ "@session", box (SessionId.toText session) ]
                    |> ignore

                    presentations
                    |> List.iter (fun (name, body) ->
                        ContentPart.validateAll limits (AgentContent.parts body) |> Database.require
                        let position = nextPosition transaction

                        let input =
                            { id =
                                InputId.derive [ "presentation"; SessionId.toText session; string position; name ]
                                |> Database.require
                              session = session
                              position = position
                              source = InputSource.Runtime "context"
                              kind = InputKind.Presentation
                              content = body }

                        appendInput transaction input "runtime")

                    execute
                        transaction
                        "UPDATE sessions SET presentation_epoch = @epoch WHERE id = @session;"
                        [ "@session", box (SessionId.toText session); "@epoch", box epoch ]
                    |> ignore)

        member this.RecordPresentation
            (limits, session, epoch, presentation: AgentContent option, ?expectedBinding: SessionBinding)
            =
            this.RecordPresentationForDispatch(limits, session, epoch, presentation, ?expectedBinding = expectedBinding)
            |> Result.mapError DispatchError.message
