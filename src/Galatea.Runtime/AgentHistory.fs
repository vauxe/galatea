namespace Galatea.Runtime

open System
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
        position positionValue
        |> Result.map (fun validPosition ->
            HistoryCandidate.create id validPosition (Instant recordedAt) source kind detail)

    let private eventCandidate limits (row: EventRow) =
        match StoredPayload.event row with
        | Error _ when row.payload.IsNone ->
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
        | Error error -> corrupt error
        | Ok event ->
            let detail =
                match AgentEvent.content event with
                | [] -> Ok HistoryDetail.Empty
                | content ->
                    AgentContent.tryCreate limits content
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
        | CapabilityCall.Reply content -> HistoryCandidateKind.Reply, HistoryDetail.Available content
        | CapabilityCall.Tool request ->
            HistoryCandidateKind.Operation, HistoryDetail.Available(ToolRequest.input request)
        | CapabilityCall.ScheduleReminder(_, _, content) ->
            HistoryCandidateKind.Operation, HistoryDetail.Available content
        | CapabilityCall.CancelReminder _ -> HistoryCandidateKind.Operation, HistoryDetail.Empty

    let private operationCandidate agent (row: OperationRow) =
        OperationId.tryParse row.id
        |> Result.mapError (sprintf "%A" >> AgentHistoryFailure.Corrupt)
        |> Result.bind (fun operationId ->
            if row.payload.IsNone then
                let kind =
                    match row.kind with
                    | OperationKind.Capability -> HistoryCandidateKind.Operation
                    | OperationKind.Model -> invalidOp "model operations are not selected as operation history"

                candidate
                    (HistoryId.ofOperation operationId)
                    row.position
                    row.createdAt
                    (HistorySource.Agent agent)
                    kind
                    HistoryDetail.Unavailable
            else
                StoredPayload.call row
                |> Result.mapError AgentHistoryFailure.Corrupt
                |> Result.bind (fun call ->
                    let kind, detail = operationMeaning call

                    candidate
                        (HistoryId.ofOperation operationId)
                        row.position
                        row.createdAt
                        (HistorySource.Agent agent)
                        kind
                        detail))

    let private maximumContentBytes (limits: ContentLimits) =
        let inlineBytes = int64 limits.maxParts * limits.maxInlineUtf8Bytes
        min (int64 Array.MaxLength) (max 4096L (inlineBytes + 1_048_576L))

    let private resolveContent limits store digest =
        AgentStore.readContentObject store (ContentDigest.toText digest)
        |> Result.mapError AgentHistoryFailure.Store
        |> Result.bind (function
            | None -> Ok HistoryDetail.Unavailable
            | Some row ->
                match ExactContentRef.tryCreate digest row.mediaType row.byteLength None with
                | Error error -> corrupt (sprintf "%A" error)
                | Ok reference ->
                    match AgentContentStore.read (maximumContentBytes limits) store reference with
                    | Error _ -> Ok HistoryDetail.Unavailable
                    | Ok bytes ->
                        Codec.decode<AgentContent> bytes
                        |> Result.map HistoryDetail.Available
                        |> Result.mapError AgentHistoryFailure.Corrupt)

    let private attemptDetail limits store outcome =
        match outcome with
        | CallOutcome.Returned RecordedOutput.NoContent -> Ok(HistoryCandidateKind.Result, HistoryDetail.Empty)
        | CallOutcome.Returned(RecordedOutput.Content digest) ->
            resolveContent limits store digest
            |> Result.map (fun detail -> HistoryCandidateKind.Result, detail)
        | CallOutcome.Returned(RecordedOutput.NotStored(_, problem)) ->
            Ok(HistoryCandidateKind.Result, HistoryDetail.Available(Problem.detail problem))
        | CallOutcome.Refused problem
        | CallOutcome.Failed problem
        | CallOutcome.Indeterminate problem
        | CallOutcome.RetryAt(_, problem) ->
            Ok(HistoryCandidateKind.Failure, HistoryDetail.Available(Problem.detail problem))

    let private attemptCandidate limits store (row: AttemptRow) (operation: OperationRow) =
        match AttemptId.tryParse row.id, OperationId.tryParse operation.id, row.completedAt, row.outcome with
        | Ok attemptId, Ok operationId, Some completedAt, Some encoded ->
            Codec.decode<CallOutcome<RecordedOutput>> encoded
            |> Result.mapError AgentHistoryFailure.Corrupt
            |> Result.bind (attemptDetail limits store)
            |> Result.bind (fun (kind, detail) ->
                candidate
                    (HistoryId.ofAttempt attemptId)
                    row.position
                    completedAt
                    (HistorySource.Operation operationId)
                    kind
                    detail)
        | Error error, _, _, _
        | _, Error error, _, _ -> corrupt (sprintf "%A" error)
        | _ -> corrupt "terminal history contains an incomplete attempt"

    let private convert limits store agent =
        function
        | HistoryFact.Event row -> eventCandidate limits row
        | HistoryFact.Operation row -> operationCandidate agent row
        | HistoryFact.Attempt(row, operation) -> attemptCandidate limits store row operation

    let private collect limits store agent facts omitted nextPosition hasMore =
        facts
        |> List.fold
            (fun result fact ->
                result
                |> Result.bind (fun converted ->
                    convert limits store agent fact |> Result.map (fun item -> item :: converted)))
            (Ok [])
        |> Result.map (fun reversed -> List.rev reversed, omitted, nextPosition, hasMore)

    let read limits maximumFacts agent threadId store =
        if maximumFacts < 0 then
            Error AgentHistoryFailure.InvalidLimit
        else
            AgentStore.historyWindow maximumFacts (ThreadId.toText threadId) store
            |> Result.mapError AgentHistoryFailure.Store
            |> Result.bind (fun window ->
                collect limits store agent window.facts window.omittedCount 0L false
                |> Result.map (fun (items, omitted, _, _) -> { items = items; omitted = omitted }))

    let internal readRange limits maximumFacts agent threadId afterPosition through store =
        if maximumFacts < 1 || afterPosition < 0L then
            Error AgentHistoryFailure.InvalidLimit
        else
            AgentStore.historyRange maximumFacts (ThreadId.toText threadId) afterPosition through store
            |> Result.mapError AgentHistoryFailure.Store
            |> Result.bind (fun window ->
                collect limits store agent window.facts 0L window.nextPosition window.hasMore
                |> Result.map (fun (items, _, nextPosition, hasMore) ->
                    { items = items
                      nextPosition = nextPosition
                      hasMore = hasMore }))
