namespace Galatea.Runtime

open Galatea.Core

[<RequireQualifiedAccess>]
type AgentInboxFailure =
    | InvalidEvent of ContentValidationError
    | InvalidPayload of string
    | Store of AgentStoreError

module AgentInbox =

    let internal encodedEventRow source createdAt event =
        let payload = Codec.encode event

        { id = event |> AgentEvent.id |> EventId.toText
          position = 0L
          threadId = event |> AgentEvent.thread |> ThreadId.toText
          kind = AgentEvent.kind event
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute payload
          payload = Some payload
          createdAt = createdAt },
        payload

    let private references content =
        content
        |> List.choose (function
            | ContentPart.Media reference
            | ContentPart.Reference reference -> Some reference
            | ContentPart.Text _ -> None)
        |> List.distinct

    let private admitUsing admit limits id thread source kind content createdAt =
        AgentEvent.tryAdmit limits id thread source kind content
        |> Result.mapError AgentInboxFailure.InvalidEvent
        |> Result.bind (fun event ->
            let row, payload = encodedEventRow source createdAt event

            admit row.id row.threadId row.kind row.source payload (references content) row.createdAt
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
            let row, payload = encodedEventRow source createdAt event

            AgentStore.admitExternalEvent
                workLimits
                directory
                row.id
                row.threadId
                row.kind
                row.source
                payload
                (references content)
                row.createdAt
            |> Result.mapError AgentInboxFailure.Store
            |> Result.map (fun admitted -> event, admitted.created))

    let inspectExternalState directory =
        AgentStore.readExternalState directory
        |> Result.mapError AgentInboxFailure.Store
        |> Result.bind (fun row ->
            Codec.decode<AgentState> row.payload
            |> Result.mapError AgentInboxFailure.InvalidPayload)
