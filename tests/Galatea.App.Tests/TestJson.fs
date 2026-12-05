module internal TestJson

open System.Collections
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.App.Common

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
    | :? ChatGptReadiness as v -> JsonCodec.encode ProtocolCodecs.chatGptReadiness w v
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
