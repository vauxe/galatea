namespace Galatea.Runtime

open Galatea.Core

[<RequireQualifiedAccess>]
type AgentOperationFailure =
    | Store of AgentStoreError
    | InvalidOperation of string

module AgentOperation =

    let private invalid message =
        Error(AgentOperationFailure.InvalidOperation message)

    let private context store operationId =
        AgentStore.readOperation store operationId
        |> Result.mapError AgentOperationFailure.Store
        |> Result.bind (fun operation ->
            match operation.parentId with
            | None -> invalid "the operation was not authorized by a model context"
            | Some modelId ->
                match
                    AgentStore.readOperation store modelId
                    |> Result.mapError AgentOperationFailure.Store,
                    AgentStore.readEvent store operation.eventId
                    |> Result.mapError AgentOperationFailure.Store
                with
                | Error failure, _
                | _, Error failure -> Error failure
                | Ok model, Ok eventRow ->
                    match StoredPayload.event eventRow with
                    | Error failure -> invalid failure
                    | Ok event ->
                        StoredPayload.modelContext model event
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

    let effect store operationId =
        AgentStore.readOperation store operationId
        |> Result.mapError AgentOperationFailure.Store
        |> Result.bind (fun operation ->
            StoredPayload.effect operation
            |> Result.mapError AgentOperationFailure.InvalidOperation)
