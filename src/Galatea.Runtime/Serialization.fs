namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

// JSON payloads for the durable ledger events / snapshot / outbox — F# DUs and records via FSharp.SystemTextJson.
// Memory items are the Memory adapter's concern (legible markdown), never serialized here. The core types
// (Part / Event / Command / State, with the Part↔ToolOutcome recursion) round-trip through the generic converter; no
// per-type custom reader is needed for the current schema. This module supports the current event vocabulary only:
// a durable payload written under a different vocabulary is unsupported and fails loud.
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)

    let deserialize<'T> (s: string) : 'T =
        JsonSerializer.Deserialize<'T>(s, options)
