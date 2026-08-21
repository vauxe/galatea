namespace Galatea.Runtime

open Galatea.Core

[<RequireQualifiedAccess>]
type AgentInboxFailure =
    | InvalidEvent of ContentValidationError
    | InvalidPayload of string
    | Store of AgentStoreError

module AgentInbox =

    let private references content =
        content
        |> List.choose (function
            | AgentContent.Media reference
            | AgentContent.Reference reference -> Some reference
            | AgentContent.Text _ -> None)
        |> List.distinct

    let private admitUsing admit limits id thread source kind content createdAt =
        AgentEvent.tryAdmit limits id thread source kind content
        |> Result.mapError AgentInboxFailure.InvalidEvent
        |> Result.bind (fun event ->
            admit
                (EventId.toText id)
                (ThreadId.toText thread)
                kind
                (Codec.encode source)
                (Codec.encode event)
                (references content)
                createdAt
            |> Result.mapError AgentInboxFailure.Store
            |> Result.map (fun admitted -> event, admitted.created))

    let admitWithDisposition limits workLimits store id thread source kind content createdAt =
        admitUsing (AgentStore.admitEvent workLimits store) limits id thread source kind content createdAt

    let admit limits workLimits store id thread source kind content createdAt =
        admitWithDisposition limits workLimits store id thread source kind content createdAt
        |> Result.map fst

    let admitDerivedWithDisposition limits store id thread source kind content createdAt =
        admitUsing (AgentStore.admitDerivedEvent store) limits id thread source kind content createdAt

    let admitExternal limits workLimits directory id thread source kind content createdAt =
        AgentEvent.tryAdmit limits id thread source kind content
        |> Result.mapError AgentInboxFailure.InvalidEvent
        |> Result.bind (fun event ->
            AgentStore.admitExternalEvent
                workLimits
                directory
                (EventId.toText id)
                (ThreadId.toText thread)
                kind
                (Codec.encode source)
                (Codec.encode event)
                (references content)
                createdAt
            |> Result.mapError AgentInboxFailure.Store
            |> Result.map (fun admitted -> event, admitted.created))

    let inspectExternalState directory =
        AgentStore.readExternalState directory
        |> Result.mapError AgentInboxFailure.Store
        |> Result.bind (fun row ->
            Codec.decode<AgentState> row.payload
            |> Result.mapError AgentInboxFailure.InvalidPayload)
