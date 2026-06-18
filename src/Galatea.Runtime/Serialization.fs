namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization

/// JSON for the durable ledger / snapshot / outbox / timers. F# DUs and records via FSharp.SystemTextJson.
/// (Memory items are human-legible markdown handled by the Memory adapter; this is the audit/recovery substance.)
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        // The durable write must never throw on a value the core can carry: allow NaN/Infinity literals so a
        // float `State` field (salience / idleBudget, D15) can never make journaling fail — defensive, since
        // value sanity is the producing slice's job.
        o.NumberHandling <- JsonNumberHandling.AllowNamedFloatingPointLiterals
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)

    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
