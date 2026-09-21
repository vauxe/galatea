namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

module private Presentation =
    let epoch transaction session =
        let summary =
            query
                transaction
                "SELECT id FROM inputs WHERE session_id = @session AND kind = 'summary' AND retired = 0 ORDER BY position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetString 0)
            |> List.tryHead
            |> Option.defaultValue "initial"

        let restored =
            query
                transaction
                "SELECT id FROM inputs WHERE session_id = @session AND kind = 'control' AND meaning_digest = 'restore' ORDER BY position DESC LIMIT 1;"
                [ "@session", box (SessionId.toText session) ]
                (fun reader -> reader.GetString 0)
            |> List.tryHead

        let epoch =
            restored
            |> Option.map (fun id -> summary + ":restore:" + id)
            |> Option.defaultValue summary

        match sessionIn transaction session |> Option.bind _.assignment with
        | None -> epoch
        | Some assignment -> epoch + ":brief:" + string (assignment.revision: int64)

[<AutoOpen>]
module PresentationStore =
    type Store with
        member this.PresentationEpoch(session) =
            this.Transact(fun transaction ->
                let epoch = Presentation.epoch transaction session

                let presented =
                    scalar
                        transaction
                        "SELECT presentation_epoch FROM sessions WHERE id = @session;"
                        [ "@session", box (SessionId.toText session) ]

                if presented = box epoch then None else Some epoch)

        member this.RecordPresentation(limits, session, epoch, presentation: AgentContent option) =
            this.Transact(fun transaction ->
                if Presentation.epoch transaction session <> epoch then
                    invalidOp "Context changed before its presentation could be recorded."

                let presented =
                    scalar
                        transaction
                        "SELECT presentation_epoch FROM sessions WHERE id = @session;"
                        [ "@session", box (SessionId.toText session) ]

                if presented <> box epoch then
                    let assignment = sessionIn transaction session |> Option.bind _.assignment

                    let presentation =
                        match assignment, presentation with
                        | Some assignment, notes ->
                            let brief = Delegation.presentation limits assignment

                            Some(
                                AgentContent.tryCreate
                                    limits
                                    (AgentContent.content brief
                                     @ (notes |> Option.map AgentContent.content |> Option.defaultValue []))
                                |> Database.require
                            )
                        | None, _ -> presentation

                    let controls = dispatchControlsIn transaction session

                    if controls.ended then
                        invalidOp "Session has ended."

                    execute
                        transaction
                        "UPDATE inputs SET retired = 1 WHERE session_id = @session AND kind = 'presentation' AND consumed_by IS NULL;"
                        [ "@session", box (SessionId.toText session) ]
                    |> ignore

                    presentation
                    |> Option.iter (fun body ->
                        ContentPart.validate limits (AgentContent.content body) |> Database.require

                        let input =
                            { id =
                                InputId.derive [ "presentation"; SessionId.toText session; epoch ]
                                |> Database.require
                              session = session
                              position = nextPosition transaction
                              source =
                                { principal = "runtime"
                                  channel = "context"
                                  origin = InputOrigin.Runtime "context" }
                              kind = InputKind.Presentation
                              content = body }

                        appendInput transaction input "runtime")

                    execute
                        transaction
                        "UPDATE sessions SET presentation_epoch = @epoch WHERE id = @session;"
                        [ "@session", box (SessionId.toText session); "@epoch", box epoch ]
                    |> ignore)
