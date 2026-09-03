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
            match JsonSerializer.Deserialize(bytes, typeof<'value>, options) with
            | null -> Error "JSON payload is null"
            | value -> Ok(unbox<'value> value)
        with
        | :? JsonException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? ArgumentException as failure -> Error failure.Message

type internal StoredModelRequest =
    { context: ModelContext
      basis: DecisionBasis }

module internal StoredPayload =

    let eventSource (row: EventRow) = Codec.decode<EventSource> row.source

    let event (row: EventRow) =
        match row.payload with
        | None -> Error "event detail is unavailable"
        | Some payload ->
            match Codec.decode<AgentEvent> payload, eventSource row with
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

    let call (row: OperationRow) =
        match row.payload with
        | None -> Error "operation detail is unavailable"
        | Some payload ->
            Codec.decode<CapabilityCall> payload
            |> Result.bind (fun call ->
                if OperationKind.ofCall call = row.kind then
                    Ok call
                else
                    Error "operation row and payload differ")

    let modelRequest (row: AttemptRow) event =
        match row.modelRequest with
        | None -> Error "model request is unavailable"
        | Some payload ->
            Codec.decode<StoredModelRequest> payload
            |> Result.bind (fun request ->
                let context = request.context

                if
                    row.modelThreadId |> Option.isSome
                    && ModelContext.event context = event
                    && (context |> ModelContext.thread |> ThreadContext.id) = AgentEvent.thread event
                    && row.modelThreadId = Some(event |> AgentEvent.thread |> ThreadId.toText)
                then
                    Ok request
                else
                    Error "model context and attempt event differ")

    let modelContext row event =
        modelRequest row event |> Result.map _.context
