namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

/// A committed dispatch snapshot. Starting an operation still rechecks admission atomically.
type internal SessionDispatch =
    { controls: ControlState
      tools: Call list
      modelInFlight: bool
      unobservedResults: bool
      usefulInput: bool
      contextRejected: bool }

module internal Scheduling =
    let read transaction session =
        let controls = dispatchControlsIn transaction session

        let tools = readyToolsIn transaction session controls

        let useful, rejected =
            query transaction """
                SELECT EXISTS(SELECT 1 FROM entries WHERE session_id = @session
                              AND consumed_by IS NULL AND retired = 0 AND useful = 1),
                       EXISTS(SELECT 1 FROM calls WHERE session_id = @session
                              AND context_wait = 1 AND state = 'settled');
                """ [ "@session", box (SessionId.toText session) ] (fun reader ->
                reader.GetInt64 0 <> 0L, reader.GetInt64 1 <> 0L)
            |> List.exactlyOne

        { controls = controls
          tools = tools
          modelInFlight = modelInFlightIn transaction session
          unobservedResults = hasUnobservedToolResults transaction session
          usefulInput = useful
          contextRejected = rejected }

[<AutoOpen>]
module SchedulingStore =
    type Store with
        member internal this.DispatchSnapshot(session) =
            this.Transact(fun transaction -> Scheduling.read transaction session)

        member internal this.HasDispatchWork(includeSuspendedReports) =
            this.Transact(fun transaction ->
                (scalar transaction "SELECT EXISTS(SELECT 1 FROM calls WHERE state = 'running');" []
                 |> unbox<int64>
                 <> 0L)
                || (SessionStore.schedulingSessionsIn transaction
                    |> List.exists (fun session ->
                        let snapshot = Scheduling.read transaction session

                        not snapshot.tools.IsEmpty
                        || (ControlState.permitsDispatch snapshot.controls
                            && not snapshot.unobservedResults
                            && (snapshot.usefulInput
                                || snapshot.controls.compactRequested
                                || GoalQueries.hasPendingContinuation transaction session))))
                || Delegation.hasPendingReport transaction includeSuspendedReports)
