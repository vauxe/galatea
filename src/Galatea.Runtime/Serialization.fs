namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization

// JSON for the durable ledger / snapshot / outbox — F# DUs and records via FSharp.SystemTextJson. Memory items
// are the Memory adapter's concern (legible markdown), never serialized here.
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)

    let deserialize<'T> (s: string) : 'T = JsonSerializer.Deserialize<'T>(s, options)
