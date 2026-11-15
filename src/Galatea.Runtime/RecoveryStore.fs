namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

[<AutoOpen>]
module RecoveryStore =
    type Store with
        /// Suspend unfinished roots without changing their Goal decisions.
        member internal this.SuspendExecution(contentLimits, now) =
            this.Transact(fun transaction ->
                let roots = unfinishedRootsIn transaction

                for root in roots do
                    let controls = controlsIn transaction root

                    if not (ControlState.ended controls) then
                        let position = nextPosition transaction

                        saveControls
                            transaction
                            root
                            { controls with
                                paused = true
                                compactRequested = false }

                        let sessions =
                            query
                                transaction
                                "SELECT id FROM sessions WHERE root_id = @root;"
                                [ "@root", box (SessionId.toText root) ]
                                (fun reader ->
                                    SessionId.tryParse (reader.GetString 0)
                                    |> Result.mapError _.Message
                                    |> Stored.corruptOnError)

                        for session in sessions do
                            execute
                                transaction
                                "UPDATE calls SET cancelled = @interrupted WHERE session_id = @session AND cancelled = @active AND state IN ('running', 'admitted');"
                                [ "@session", box (SessionId.toText session)
                                  "@interrupted", box (CallCancellation.key CallCancellation.Interrupted)
                                  "@active", box (CallCancellation.key CallCancellation.Active) ]
                            |> ignore

                            settleCancelledCalls transaction contentLimits session now

                        appendInput
                            transaction
                            { id =
                                EntryId.derive [ "shutdown"; SessionId.toText root; string<int64> position ]
                                |> Result.mapError _.Message
                                |> Stored.corruptOnError
                              session = root
                              position = position
                              source = InputSource.Runtime "shutdown"
                              kind = InputKind.Notice
                              content =
                                content
                                    contentLimits
                                    "The host is stopping. Execution is suspended and pending guidance is retained. Resume explicitly after restart. Old operations will not be replayed; external effects can remain unknown." }
                            "shutdown")

        member this.AbandonRunning(contentLimits, now) =
            this.Transact(fun transaction ->
                let unfinished =
                    query
                        transaction
                        "SELECT payload, state FROM calls WHERE state = 'running' OR (state = 'admitted' AND position < @startup) ORDER BY position;"
                        [ "@startup", box this.StartupPosition ]
                        (fun reader ->
                            Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0),
                            CallState.ofKey (reader.GetString 1) |> Stored.corruptOnError)

                let interruptedRoots =
                    unfinished |> List.map (fun (call, _) -> rootSessionIn transaction call.session)

                let roots = this.StartupRoots @ interruptedRoots |> List.distinct

                for call, state in unfinished do
                    let detail =
                        content
                            contentLimits
                            (if state = CallState.Running then
                                 "Execution was interrupted before its outcome was saved. External effects are unknown. This operation will not be replayed."
                             else
                                 "The host stopped before this operation started. Execution was refused; resume uses a fresh model request.")

                    let outcome =
                        if state = CallState.Running then
                            CallOutcome.Indeterminate(Problem.interrupted detail)
                        else
                            CallOutcome.Refused(Problem.create detail |> Problem.notStarted)

                    let recordedState =
                        match call.target with
                        | CallTarget.Tool _ when state = CallState.Running -> CallState.Blocked
                        | _ -> CallState.Settled

                    if state = CallState.Running then
                        let observation =
                            query
                                transaction
                                "SELECT payload FROM observations WHERE id = @call AND completed = 0;"
                                [ "@call", box (CallId.toText call.id) ]
                                (fun reader -> Serialization.decode<CallObservation> (reader.GetFieldValue<byte[]> 0))
                            |> List.exactlyOne

                        completeIn transaction observation.id outcome recordedState now |> ignore
                    else
                        execute
                            transaction
                            "UPDATE calls SET state = 'settled' WHERE id = @call;"
                            [ "@call", box (CallId.toText call.id) ]
                        |> ignore

                    deliverToolResult transaction call "interrupted" detail |> ignore

                for session in roots do
                    execute
                        transaction
                        "UPDATE sessions SET presentation_epoch = NULL WHERE root_id = @root;"
                        [ "@root", box (SessionId.toText session) ]
                    |> ignore

                    let controls = controlsIn transaction session

                    if not (ControlState.ended controls) then
                        saveControls
                            transaction
                            session
                            { controls with
                                paused = true
                                compactRequested = false }

                        let position = nextPosition transaction

                        let notice =
                            { id =
                                EntryId.derive [ "restart"; SessionId.toText session; string<int64> position ]
                                |> Result.mapError _.Message
                                |> Stored.corruptOnError
                              session = session
                              position = position
                              source = InputSource.Runtime "recovery"
                              kind = InputKind.Notice
                              content =
                                content
                                    contentLimits
                                    "Execution is suspended after host restart. Retained input and observations remain available. Resume explicitly to continue; interrupted external operations will not be replayed." }

                        appendInput transaction notice "restart")
            |> Result.map (fun () -> this.CompleteStartupRecovery())
