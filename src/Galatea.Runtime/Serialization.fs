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

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(CadenceConverter()) // tolerant Cadence first, so it wins over the generic FSharp DU converter
        o.Converters.Add(JsonFSharpConverter())
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)
    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
