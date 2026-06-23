namespace Galatea.Runtime

open System
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

// JSON for the durable ledger / snapshot / outbox — F# DUs and records via FSharp.SystemTextJson. Memory items
// are the Memory adapter's concern (legible markdown), never serialized here.
module Json =

    // Tolerant reader for the kernel's Cadence DU across the schema change that merged `wake` into it. A pre-P2 store
    // serialized `Cadence = Continue | Rest` as {"Case":"Rest"} (no Fields); the current `Rest of Instant option`
    // needs {"Case":"Rest","Fields":[…]}. This accepts BOTH (a pre-P2 bare Rest → Rest None), so a being that lived
    // under the old kernel still recovers — the event-schema-versioning Honest limit, now load-bearing. Write emits
    // the current shape (identical to what FSharp.SystemTextJson would), so round-trips are unchanged.
    type private CadenceConverter() =
        inherit JsonConverter<Cadence>()

        override _.Read(reader, _typ, options) =
            use doc = JsonDocument.ParseValue(&reader)
            let root = doc.RootElement
            let case =
                match root.TryGetProperty "Case" with
                | true, c when c.ValueKind = JsonValueKind.String -> c.GetString()
                | _ -> ""
            match case with
            | "Continue" -> Continue
            | "Rest" ->
                match root.TryGetProperty "Fields" with
                | true, f when f.ValueKind = JsonValueKind.Array && f.GetArrayLength() > 0 ->
                    Rest(JsonSerializer.Deserialize<Instant option>(f.[0].GetRawText(), options))
                | _ -> Rest None // a pre-P2 bare Rest
            | other -> failwithf "unknown Cadence case %s" other

        override _.Write(writer, value, options) =
            writer.WriteStartObject()
            match value with
            | Continue -> writer.WriteString("Case", "Continue")
            | Rest inst ->
                writer.WriteString("Case", "Rest")
                writer.WritePropertyName "Fields"
                writer.WriteStartArray()
                JsonSerializer.Serialize(writer, inst, options)
                writer.WriteEndArray()
            writer.WriteEndObject()

    // Tolerant reader for Resolution across the schema change that gave `Invoked` its ToolRef (so a tool result
    // self-attributes in the ledger — no out-of-band map). A pre-change store serialized `Invoked of Outcome` as
    // {"Case":"Invoked","Fields":[<outcome>]}; the current `Invoked of ToolRef * Outcome` is {…,"Fields":[<toolref>,
    // <outcome>]}. This accepts BOTH (a pre-change 1-field Invoked → Invoked(ToolRef "tool", outcome), the generic
    // attribution the old view used), so a being that lived under the old kernel still recovers. Nested ToolRef /
    // Intent / Outcome go through the same options (the generic FSharp converter), so encodings never drift.
    type private ResolutionConverter() =
        inherit JsonConverter<Resolution>()

        override _.Read(reader, _typ, options) =
            use doc = JsonDocument.ParseValue(&reader)
            let root = doc.RootElement
            let case =
                match root.TryGetProperty "Case" with
                | true, c when c.ValueKind = JsonValueKind.String -> c.GetString()
                | _ -> ""
            let fields = root.GetProperty "Fields"
            let intent (e: JsonElement) = JsonSerializer.Deserialize<Intent>(e.GetRawText(), options)
            let toolRef (e: JsonElement) = JsonSerializer.Deserialize<ToolRef>(e.GetRawText(), options)
            let outcome (e: JsonElement) = JsonSerializer.Deserialize<Outcome>(e.GetRawText(), options)
            match case with
            | "Thought" -> Thought(intent fields.[0])
            | "Invoked" ->
                if fields.GetArrayLength() >= 2 then Invoked(toolRef fields.[0], outcome fields.[1])
                else Invoked(ToolRef "tool", outcome fields.[0]) // a pre-change 1-field Invoked
            | "Faulted" -> Faulted(fields.[0].GetString())
            | other -> failwithf "unknown Resolution case %s" other

        override _.Write(writer, value, options) =
            let writeCase (name: string) (writeFields: unit -> unit) =
                writer.WriteStartObject()
                writer.WriteString("Case", name)
                writer.WritePropertyName "Fields"
                writer.WriteStartArray()
                writeFields ()
                writer.WriteEndArray()
                writer.WriteEndObject()
            match value with
            | Thought i -> writeCase "Thought" (fun () -> JsonSerializer.Serialize(writer, i, options))
            | Invoked(t, o) -> writeCase "Invoked" (fun () -> JsonSerializer.Serialize(writer, t, options); JsonSerializer.Serialize(writer, o, options))
            | Faulted d -> writeCase "Faulted" (fun () -> writer.WriteStringValue d)

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(CadenceConverter()) // tolerant Cadence first, so it wins over the generic FSharp DU converter
        o.Converters.Add(ResolutionConverter()) // tolerant Invoked (old 1-field → ToolRef "tool"), likewise ahead of the generic
        o.Converters.Add(JsonFSharpConverter())
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)
    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
