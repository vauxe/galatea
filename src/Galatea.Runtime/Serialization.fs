namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

// JSON payloads for the durable event records / snapshot / outbox — F# DUs and records via FSharp.SystemTextJson.
// Memory items are the Memory adapter's concern (legible markdown), never serialized here. The kernel's types
// (Block / Event / Effect / State, with the Block↔Outcome recursion) round-trip through the generic converter; no
// per-type custom reader is needed for the current schema. Cross-version note: an event record written under the OLD
// kernel (Intent / Moment / Cadence / Resolution) does NOT load here — a tolerant old→new reader is the event-schema-versioning migration named in
// ARCHITECTURE § Honest limits, built when a long-lived store must cross the boundary (no in-production store does yet).
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)
    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
