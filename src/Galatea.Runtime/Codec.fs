namespace Galatea.Runtime

open System
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

module internal Codec =

    let private options =
        let value = JsonSerializerOptions()
        value.UnmappedMemberHandling <- JsonUnmappedMemberHandling.Disallow
        value.Converters.Add(JsonFSharpConverter())
        value

    let encode (value: 'value) =
        JsonSerializer.SerializeToUtf8Bytes(value, options)

    let decode<'value> (bytes: byte[]) =
        try
            Ok(JsonSerializer.Deserialize<'value>(bytes, options))
        with
        | :? JsonException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? ArgumentException as failure -> Error failure.Message

type internal StoredModelRequest =
    { context: ModelContext
      views: CurrentViews
      threadRevision: int64
      stateRevision: int64 option }

module internal StoredPayload =

    let eventSource (row: EventRow) = Codec.decode<EventSource> row.source

    let event (row: EventRow) =
        if not row.detailAvailable then
            Error "event detail is unavailable"
        else
            match Codec.decode<AgentEvent> row.payload, eventSource row with
            | Ok event, Ok source when
                EventId.toText (AgentEvent.id event) = row.id
                && ThreadId.toText (AgentEvent.thread event) = row.threadId
                && AgentEvent.kind event = row.kind
                && AgentEvent.source event = source
                ->
                Ok event
            | Error failure, _
            | _, Error failure -> Error failure
            | _ -> Error "event row and payload differ"

    let effect (row: OperationRow) =
        if not row.detailAvailable then
            Error "operation detail is unavailable"
        else
            Codec.decode<Effect> row.payload
            |> Result.bind (fun effect ->
                if OperationKind.ofEffect effect = row.kind then
                    Ok effect
                else
                    Error "operation row and payload differ")

    let modelRequest (row: OperationRow) event =
        if not row.detailAvailable then
            Error "model context is unavailable"
        else
            Codec.decode<StoredModelRequest> row.payload
            |> Result.bind (fun request ->
                let context = request.context

                if
                    row.kind = OperationKind.Model
                    && request.threadRevision >= 0L
                    && request.stateRevision |> Option.forall (fun revision -> revision >= 0L)
                    && ModelContext.event context = event
                    && (context |> ModelContext.thread |> ThreadContext.id) = AgentEvent.thread event
                    && row.eventId = (event |> AgentEvent.id |> EventId.toText)
                    && row.threadId = (event |> AgentEvent.thread |> ThreadId.toText)
                then
                    Ok request
                else
                    Error "model context and operation event differ")

    let modelContext row event =
        modelRequest row event |> Result.map _.context
