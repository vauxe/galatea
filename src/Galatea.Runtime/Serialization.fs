namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization

/// JSON for the durable ledger / snapshot / outbox / timers. F# DUs and records via FSharp.SystemTextJson.
/// (Memory items are human-legible markdown handled by the Memory adapter; this is the audit/recovery substance.)
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        // The durable write must never throw on a value the core can carry. A model-proposed Affect
        // could be non-finite; allow NaN/Infinity literals so journaling is total (value-sanity/clamping
        // is the Mind adapter's strict-schema job, a later component).
        o.NumberHandling <- JsonNumberHandling.AllowNamedFloatingPointLiterals
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)

    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
