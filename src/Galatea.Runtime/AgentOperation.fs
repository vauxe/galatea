namespace Galatea.Runtime

open Galatea.Core

[<RequireQualifiedAccess>]
type AgentOperationFailure =
    | Store of AgentStoreError
    | InvalidOperation of string

[<RequireQualifiedAccess>]
type BlockedOperationResolution =
    | Retry of Problem
    | Returned of AgentContent option
    | Failed of Problem

module AgentOperation =

    let private invalid message =
        Error(AgentOperationFailure.InvalidOperation message)

    let private context store operationId =
        AgentStore.readOperation store operationId
        |> Result.mapError AgentOperationFailure.Store
        |> Result.bind (fun operation ->
            match operation.parentAttemptId with
            | None -> invalid "the operation was not authorized by a model context"
            | Some attemptId ->
                match
                    AgentStore.readAttempt store attemptId
                    |> Result.mapError AgentOperationFailure.Store,
                    AgentStore.readEvent store operation.eventId
                    |> Result.mapError AgentOperationFailure.Store
                with
                | Error failure, _
                | _, Error failure -> Error failure
                | Ok attempt, Ok eventRow ->
                    match StoredPayload.event eventRow with
                    | Error failure -> invalid failure
                    | Ok event ->
                        StoredPayload.modelContext attempt event
                        |> Result.mapError AgentOperationFailure.InvalidOperation
                        |> Result.bind (fun context ->
                            let thread = ModelContext.thread context

                            if ThreadId.toText (ThreadContext.id thread) <> operation.threadId then
                                invalid "the operation and its model context use different threads"
                            else
                                Ok context))

    let thread store operationId =
        context store operationId |> Result.map ModelContext.thread

    let workingDirectory store operationId =
        thread store operationId |> Result.map ThreadContext.workingDirectory

    let call store operationId =
        AgentStore.readOperation store operationId
        |> Result.mapError AgentOperationFailure.Store
        |> Result.bind (fun operation ->
            StoredPayload.call operation
            |> Result.mapError AgentOperationFailure.InvalidOperation)

    let private resultEvent limits source (operation: OperationRow) content createdAt =
        EventId.derive [ operation.id; "result" ]
        |> Result.mapError (sprintf "%A" >> AgentOperationFailure.InvalidOperation)
        |> Result.bind (fun id ->
            ThreadId.tryParse operation.threadId
            |> Result.mapError (sprintf "%A" >> AgentOperationFailure.InvalidOperation)
            |> Result.bind (fun thread ->
                AgentEvent.tryAdmit
                    limits
                    id
                    thread
                    source
                    EventKind.CapabilityResult
                    (content |> Option.map AgentContent.content |> Option.defaultValue [])
                |> Result.mapError (sprintf "%A" >> AgentOperationFailure.InvalidOperation)
                |> Result.map (fun event -> event, event |> AgentInbox.encodedEventRow source createdAt |> fst)))

    let resolve contentLimits store operationId source resolvedAt resolution =
        AgentStore.readOperation store operationId
        |> Result.mapError AgentOperationFailure.Store
        |> Result.bind (fun operation ->
            if operation.state <> OperationState.Blocked then
                invalid "only a blocked operation can be resolved"
            else
                let prepared =
                    match resolution with
                    | BlockedOperationResolution.Retry reason ->
                        Ok(
                            CallOutcome.RetryAt(Instant resolvedAt, reason),
                            OperationCompletion.RetryAt resolvedAt,
                            None,
                            Some(Problem.detail reason)
                        )
                    | BlockedOperationResolution.Returned _ when operation.kind = OperationKind.Model ->
                        invalid "a model operation requires a Decision and cannot be confirmed as returned"
                    | BlockedOperationResolution.Returned content ->
                        Ok(
                            CallOutcome.Returned(AgentContentStore.record contentLimits resolvedAt store content),
                            OperationCompletion.Settle,
                            content,
                            content
                        )
                    | BlockedOperationResolution.Failed reason ->
                        let content = Problem.detail reason
                        Ok(CallOutcome.Failed reason, OperationCompletion.Settle, Some content, Some content)

                prepared
                |> Result.bind (fun ((outcome: CallOutcome<RecordedOutput>), completion, resultContent, evidence) ->
                    let result =
                        if
                            operation.kind = OperationKind.Capability
                            && operation.createsResultEvent
                            && completion = OperationCompletion.Settle
                        then
                            resultEvent contentLimits source operation resultContent resolvedAt
                            |> Result.map Some
                        else
                            Ok None

                    result
                    |> Result.bind (fun resultEvent ->
                        let references =
                            evidence
                            |> Option.toList
                            |> List.collect AgentContent.references
                            |> List.distinct

                        AgentStore.resolveBlockedOperation
                            store
                            operationId
                            (EventSource.adapter source)
                            resolvedAt
                            (Codec.encode outcome)
                            completion
                            references
                            (resultEvent |> Option.map snd)
                        |> Result.mapError AgentOperationFailure.Store
                        |> Result.map (fun _ -> resultEvent |> Option.map fst))))
