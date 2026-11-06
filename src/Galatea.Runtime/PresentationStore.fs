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
                "SELECT id, kind, state FROM calls WHERE session_id = @session AND position > (SELECT path_position FROM sessions WHERE id = @session) AND kind <> 'model' AND state <> 'settled' AND COALESCE(json_extract(metadata, '$.purpose'), '') <> 'host_review' ORDER BY position LIMIT 33;"
                (fun reader ->
                    {| call = reader.GetString 0
                       kind = reader.GetString 1
                       state = reader.GetString 2 |})

        let children =
            query
                transaction
                "SELECT s.execution_call, s.id FROM sessions s JOIN calls c ON c.id = s.execution_call WHERE c.session_id = @session AND c.cancelled <> @revoked AND s.report_input IS NULL ORDER BY c.position LIMIT 33;"
                [ "@session", box (SessionId.toText session)
                  "@revoked", box CallCancellation.AuthorityRevoked ]
                (fun reader ->
                    {| handle = reader.GetString 0
                       child = reader.GetString 1 |})

        let inputs =
            rows
                "SELECT id, kind FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND kind <> 'presentation' ORDER BY position LIMIT 33;"
                (fun reader ->
                    {| input = reader.GetString 0
                       kind = reader.GetString 1 |})

        let questions = pendingQuestionsIn transaction session

        // Preserve an explicit empty question list after resolution or cancellation, including after compaction.
        let hadQuestions =
            scalar
                transaction
                "SELECT EXISTS(SELECT 1 FROM calls WHERE session_id = @session AND (json_extract(metadata, '$.name') = @questionTool OR json_extract(metadata, '$.approval.reviewer') = 'user'));"
                [ "@session", box (SessionId.toText session)
                  "@questionTool", box UserQuestions.toolName ]
            |> unbox<int64>
            |> ((<>) 0L)

        if calls.IsEmpty && children.IsEmpty && not hadQuestions then
            None
        else
            Some(
                "Unfinished work recorded by Runtime. Listed questions await an explicit answer. Inspect progress through each operation's own tool.\n"
                + (Serialization.encode
                    {| calls = List.truncate 32 calls
                       children = List.truncate 32 children
                       inputs = List.truncate 32 inputs
                       unanswered_questions = questions
                       more = calls.Length > 32 || children.Length > 32 || inputs.Length > 32 |}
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
            (limits, session, epoch, ?expectedBinding: SessionBinding, ?expectedCancelPosition: int64)
            =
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
                    let goal = GoalRecords.read transaction session

                    let presentations =
                        [ match sessionIn transaction session |> Option.bind _.assignment with
                          | Some assignment when
                              goal
                              |> Option.exists (fun goal ->
                                  Goal.isOpen goal && goal.definition = assignment.definition)
                              ->
                              // The goal presents the same definition with its authorization.
                              yield "brief", assignment.inputs
                          | Some assignment -> yield "brief", Delegation.presentation limits assignment
                          | None -> ()
                          match goal with
                          | Some goal when not (Goal.isOpen goal) ->
                              yield
                                  "goal",
                                  content
                                      limits
                                      ("Goal revision "
                                       + string goal.revision
                                       + " is "
                                       + Goal.stateName goal.state
                                       + ". It does not authorize automatic continuation.")
                          | Some goal ->
                              let header =
                                  "Authorized goal revision "
                                  + string goal.revision
                                  + " from entry "
                                  + EntryId.toText goal.source
                                  + "\nObjective:\n"

                              yield "goal", content limits (header + ExactText.value goal.definition)
                          | None -> ()
                          let stoppedAt = (dispatchControlsIn transaction session).cancelPosition

                          if stoppedAt > 0L then
                              yield
                                  "stop",
                                  content
                                      limits
                                      ("Execution stopped at history position "
                                       + string stoppedAt
                                       + ". Earlier pending guidance remains available. Old operations are cancelled; external effects can remain unknown.")

                          match Presentation.work transaction session with
                          | Some work ->
                              yield "work", this.TextContentIn(transaction, limits, "text/plain; charset=utf-8", work)
                          | None -> () ]

                    let controls = dispatchControlsIn transaction session

                    if controls.ended then
                        Dispatch.reject "Session has ended."

                    execute
                        transaction
                        "UPDATE entries SET retired = 1 WHERE session_id = @session AND kind = 'presentation' AND consumed_by IS NULL;"
                        [ "@session", box (SessionId.toText session) ]
                    |> ignore

                    presentations
                    |> List.iter (fun (name, body) ->
                        ContentPart.validateAll limits (AgentContent.parts body)
                        |> Result.mapError _.Message
                        |> Database.require

                        let position = nextPosition transaction

                        let input =
                            { id =
                                EntryId.derive [ "presentation"; SessionId.toText session; string position; name ]
                                |> Result.mapError _.Message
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

        member this.RecordPresentation(limits, session, epoch, ?expectedBinding: SessionBinding) =
            this.RecordPresentationForDispatch(limits, session, epoch, ?expectedBinding = expectedBinding)
            |> Result.mapError DispatchError.message
