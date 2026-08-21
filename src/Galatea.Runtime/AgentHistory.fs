namespace Galatea.Runtime

open Galatea.Core

[<RequireQualifiedAccess>]
type AgentHistoryFailure =
    | InvalidLimit
    | Store of AgentStoreError
    | Corrupt of string

type AgentHistoryPage =
    { items: HistoryCandidate list
      omitted: int64 }

type AgentHistoryRange =
    { items: HistoryCandidate list
      nextPosition: int64
      hasMore: bool }

module AgentHistory =

    let private corrupt message =
        Error(AgentHistoryFailure.Corrupt message)

    let private position value =
        HistoryPosition.tryCreate value
        |> Result.mapError (fun error -> AgentHistoryFailure.Corrupt(sprintf "%A" error))

    let private candidate id positionValue recordedAt source kind detail =
        match position positionValue with
        | Ok validPosition -> Ok(HistoryCandidate.create id validPosition (Instant recordedAt) source kind detail)
        | Error error -> Error error

    let private eventCandidate limits (row: EventRow) =
        if not row.detailAvailable then
            match EventId.tryParse row.id, StoredPayload.eventSource row with
            | Ok id, Ok source ->
                candidate
                    (HistoryId.ofEvent id)
                    row.position
                    row.createdAt
                    (HistorySource.Event source)
                    (HistoryCandidateKind.Event row.kind)
                    HistoryDetail.Unavailable
            | Error error, _ -> corrupt (sprintf "%A" error)
            | _, Error error -> corrupt error
        else
            match StoredPayload.event row with
            | Error error -> corrupt error
            | Ok event ->
                let detail =
                    match AgentEvent.content event with
                    | [] -> Ok HistoryDetail.Empty
                    | content ->
                        StateContent.tryCreate limits content
                        |> Result.map HistoryDetail.Available
                        |> Result.mapError (sprintf "%A" >> AgentHistoryFailure.Corrupt)

                detail
                |> Result.bind (fun value ->
                    candidate
                        (event |> AgentEvent.id |> HistoryId.ofEvent)
                        row.position
                        row.createdAt
                        (HistorySource.Event(AgentEvent.source event))
                        (HistoryCandidateKind.Event row.kind)
                        value)

    let private operationMeaning =
        function
        | Effect.ReplaceProfile content
        | Effect.CreateGoal content
        | Effect.ReviseGoal(_, content) -> HistoryCandidateKind.StateChange, HistoryDetail.Available content
        | Effect.CreateMemory(body, _)
        | Effect.ReviseMemory(_, body) ->
            HistoryCandidateKind.StateChange, HistoryDetail.Available(MemoryBody.content body)
        | Effect.ChangeGoalStatus _
        | Effect.SetMemoryPin _
        | Effect.RetireMemory _ -> HistoryCandidateKind.StateChange, HistoryDetail.Empty
        | Effect.Reply content -> HistoryCandidateKind.Reply, HistoryDetail.Available content
        | Effect.CallTool request -> HistoryCandidateKind.Operation, HistoryDetail.Available(ToolRequest.input request)
        | Effect.ScheduleReminder(_, content)
        | Effect.Continue content -> HistoryCandidateKind.Operation, HistoryDetail.Available content
        | Effect.CancelReminder _ -> HistoryCandidateKind.Operation, HistoryDetail.Empty

    let private operationCandidate agent (row: OperationRow) =
        OperationId.tryParse row.id
        |> Result.mapError (sprintf "%A" >> AgentHistoryFailure.Corrupt)
        |> Result.bind (fun operationId ->
            if not row.detailAvailable then
                let kind =
                    match row.kind with
                    | OperationKind.ReplaceProfile
                    | OperationKind.CreateGoal
                    | OperationKind.ReviseGoal
                    | OperationKind.ChangeGoalStatus
                    | OperationKind.CreateMemory
                    | OperationKind.ReviseMemory
                    | OperationKind.SetMemoryPin
                    | OperationKind.RetireMemory -> HistoryCandidateKind.StateChange
                    | OperationKind.Reply -> HistoryCandidateKind.Reply
                    | OperationKind.CallTool
                    | OperationKind.ScheduleReminder
                    | OperationKind.CancelReminder
                    | OperationKind.Continue -> HistoryCandidateKind.Operation
                    | OperationKind.Model -> invalidOp "model operations are not history facts"

                candidate
                    (HistoryId.ofOperation operationId)
                    row.position
                    row.createdAt
                    (HistorySource.Agent agent)
                    kind
                    HistoryDetail.Unavailable
            else
                StoredPayload.effect row
                |> Result.mapError AgentHistoryFailure.Corrupt
                |> Result.bind (fun effect ->
                    let kind, detail = operationMeaning effect

                    candidate
                        (HistoryId.ofOperation operationId)
                        row.position
                        row.createdAt
                        (HistorySource.Agent agent)
                        kind
                        detail))

    let private observationCandidate (row: ObservationRow) (operation: OperationRow) =
        match OperationId.tryParse operation.id, EventId.tryParse row.id with
        | Ok operationId, Ok observationId ->
            let kind =
                match row.outcome with
                | ObservationOutcome.Returned
                | ObservationOutcome.Notification -> HistoryCandidateKind.Observation
                | ObservationOutcome.Refused
                | ObservationOutcome.Failed
                | ObservationOutcome.Unknown -> HistoryCandidateKind.Failure

            let detail =
                if not row.detailAvailable then
                    Ok HistoryDetail.Unavailable
                else
                    Codec.decode<StateContent option> row.payload
                    |> Result.mapError AgentHistoryFailure.Corrupt
                    |> Result.map (fun content ->
                        content
                        |> Option.map HistoryDetail.Available
                        |> Option.defaultValue HistoryDetail.Empty)

            detail
            |> Result.bind (fun value ->
                candidate
                    (HistoryId.ofObservation observationId)
                    row.position
                    row.recordedAt
                    (HistorySource.Operation operationId)
                    kind
                    value)
        | Error error, _
        | _, Error error -> corrupt (sprintf "%A" error)

    let private convert limits agent =
        function
        | HistoryFact.Event row -> eventCandidate limits row
        | HistoryFact.Operation row -> operationCandidate agent row
        | HistoryFact.Observation(row, operation) -> observationCandidate row operation

    let read limits maximumFacts agent threadId store =
        if maximumFacts < 0 then
            Error AgentHistoryFailure.InvalidLimit
        else
            AgentStore.historyWindow maximumFacts (ThreadId.toText threadId) store
            |> Result.mapError AgentHistoryFailure.Store
            |> Result.bind (fun window ->
                let rec collect converted =
                    function
                    | [] ->
                        Ok
                            { items = List.rev converted
                              omitted = window.omittedCount }
                    | fact :: tail ->
                        convert limits agent fact
                        |> Result.bind (fun item -> collect (item :: converted) tail)

                collect [] window.facts)

    let internal readRange limits maximumFacts agent threadId afterPosition through store =
        if maximumFacts < 1 || afterPosition < 0L then
            Error AgentHistoryFailure.InvalidLimit
        else
            AgentStore.historyRange maximumFacts (ThreadId.toText threadId) afterPosition through store
            |> Result.mapError AgentHistoryFailure.Store
            |> Result.bind (fun window ->
                let rec collect converted =
                    function
                    | [] ->
                        Ok
                            { items = List.rev converted
                              nextPosition = window.nextPosition
                              hasMore = window.hasMore }
                    | fact :: tail ->
                        convert limits agent fact
                        |> Result.bind (fun item -> collect (item :: converted) tail)

                collect [] window.facts)
