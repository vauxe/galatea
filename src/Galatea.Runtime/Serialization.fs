namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

// JSON payloads for the durable ledger events / snapshot / outbox — F# DUs and records via FSharp.SystemTextJson.
// Memory items are the Memory adapter's concern (legible markdown), never serialized here. The core types
// (Part / Event / Command / State, with the Part↔ToolOutcome recursion) round-trip through the generic converter; no
// per-type custom reader is needed for the current schema. Cross-version note: a ledger event written under an OLDER
// vocabulary (Intent / Moment / Cadence / Resolution, or the ToolCompleted-era tags) does NOT load here — a tolerant
// old→new reader is the event-schema migration named in ARCHITECTURE § Honest limits, built when a long-lived store
// must cross such a boundary (no in-production store does yet; development stores are recreated).
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)
    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
