module internal TestJson

open System.Collections
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.App.Common
open Galatea.Tui

let decode codec value =
    JsonCodec.decode codec value |> Result.mapError string

let rec private write (w: Utf8JsonWriter) (value: obj | null) =
    match value with
    | null -> w.WriteNullValue()
    | :? string as s -> w.WriteStringValue s
    | :? bool as b -> w.WriteBooleanValue b
    | :? int as n -> w.WriteNumberValue n
    | :? int64 as n -> w.WriteNumberValue n
    | :? float as n -> w.WriteNumberValue n
    | :? float32 as n -> w.WriteNumberValue n
    | :? JsonElement as e -> e.WriteTo w
    | :? JsonNode as n -> n.WriteTo w
    | :? RecordId as id -> JsonCodec.encode ProtocolCodecs.recordId w id
    | :? SessionSummary as v -> JsonCodec.encode ProtocolCodecs.sessionSummary w v
    | :? SessionDetail as v -> JsonCodec.encode ProtocolCodecs.sessionDetail w v
    | :? SessionPage as v -> JsonCodec.encode ProtocolCodecs.sessionPage w v
    | :? CapabilityPage as v -> JsonCodec.encode ProtocolCodecs.capabilityPage w v
    | :? ConfigDto as v -> JsonCodec.encode ProtocolCodecs.configDto w v
    | :? SettingsSnapshot as v -> JsonCodec.encode ProtocolCodecs.settingsSnapshot w v
    | :? GroupMember as v -> JsonCodec.encode ProtocolCodecs.groupMember w v
    | :? ServerFrame as v -> JsonCodec.encode FrameCodec.server w v
    | :? (string option) as item -> write w (Option.toObj item)
    | :? (Map<string, JsonElement>) as items ->
        w.WriteStartObject()

        for KeyValue(key, v) in items do
            w.WritePropertyName key
            v.WriteTo w

        w.WriteEndObject()
    | :? WorkspaceSnapshot as v -> JsonCodec.encode ProtocolCodecs.workspaceSnapshot w v
    | :? SessionListEntry as v -> JsonCodec.encode ProtocolCodecs.sessionListEntry w v
    | :? ProviderReadiness as v -> JsonCodec.encode ProtocolCodecs.providerReadiness w v
    | :? IEnumerable as items ->
        w.WriteStartArray()

        for item in items do
            write w item

        w.WriteEndArray()
    | _ -> invalidArg "value" "Use an explicit codec for this test fixture."

let text value =
    JsonCodec.writeString JsonCodec.compact (fun w -> write w (box value))

/// Supply the current envelope version while preserving the raw fixture fields.
let currentFrame (json: string) =
    json.Insert(1, $"\"v\":{FrameCodec.version},")

let bytes value =
    JsonCodec.writeBytes JsonCodec.compact (fun w -> write w (box value))

let element value = JsonElement.Parse(text value)
let node value = JsonNode.Parse(text value)

let objectValue (fields: (string * (obj | null)) list) =
    JsonCodec.writeString JsonCodec.compact (fun w ->
        w.WriteStartObject()

        for name, value in fields do
            w.WritePropertyName(name: string)
            write w value

        w.WriteEndObject())
    |> JsonElement.Parse

let emptyObject = objectValue []

let overlay (prior: JsonElement) (fields: (string * (obj | null)) list) =
    let root = (JsonNode.Parse(prior.GetRawText()) |> nonNull).AsObject()

    for name, value in fields do
        root[name] <- node value

    element root

let payload (frame: JsonElement) =
    match frame.GetProperty("type").GetString() with
    | "request" -> frame.GetProperty "args"
    | "event" -> frame.GetProperty "data"
    | "reply" ->
        match frame.TryGetProperty "error" with
        | true, error -> error
        | _ -> frame.GetProperty "result"
    | _ -> invalidArg "frame" "Unknown protocol frame family."

let operation (frame: JsonElement) =
    match frame.GetProperty("type").GetString() with
    | "event" -> frame.GetProperty("event").GetString() |> nonNull
    | "request" -> frame.GetProperty("op").GetString() |> nonNull
    | "reply" when fst (frame.TryGetProperty "error") -> "error"
    | "reply" -> (payload frame).GetProperty("op").GetString() |> nonNull
    | _ -> invalidArg "frame" "Unknown protocol frame family."

let tryField (name: string) (element: JsonElement) =
    if element.ValueKind = JsonValueKind.Object then
        match element.TryGetProperty name with
        | true, value -> Some value
        | _ -> None
    else
        None

let fieldText name element =
    match tryField name element with
    | Some value when value.ValueKind = JsonValueKind.String -> value.GetString() |> nonNull
    | _ -> ""

let fieldInt64 name element =
    let mutable value = 0L

    match tryField name element with
    | Some field when field.ValueKind = JsonValueKind.Number && field.TryGetInt64(&value) -> value
    | _ -> 0L

let fieldArray name element =
    match tryField name element with
    | Some value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray() |> Seq.toList
    | _ -> []

let notificationId item =
    if fieldText "type" item = "reply" then
        Some(fieldText "id" item)
    else
        None

/// The Session and text of a raw notification that stores a model turn.
let assistantReply item =
    if operation item <> "session.message" then
        None
    else
        match decode FrameCodec.server item with
        | Ok(ServerFrame.Event(HostEvent.Message {
                                                     session = session
                                                     body = MessageContent.Assistant(content, _, _)
                                                 })) -> Some(session, RecordProjection.textOf content.parts)
        | _ -> None
