namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization

/// JSON for the durable ledger / snapshot / outbox (F# DUs and records via FSharp.SystemTextJson). Memory items
/// are human-legible markdown handled by the Memory adapter.
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        // Allow NaN/Infinity literals so a non-finite float State field (e.g. idleBudget) can never make a
        // durable write throw.
        o.NumberHandling <- JsonNumberHandling.AllowNamedFloatingPointLiterals
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)

    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
