namespace Galatea.Runtime

open System.Text.Json
open System.Text.Json.Serialization

// JSON payloads for semantic events, snapshots, attempts, delivery, genesis, and authority records use the generic
// F# converter. Curated-memory files remain an App projection. This development schema supports only the current vocabulary;
// payloads written under another vocabulary are unsupported and fail loud.
module Json =

    let private options =
        let o = JsonSerializerOptions()
        o.Converters.Add(JsonFSharpConverter())
        o

    let serialize (x: 'T) : string = JsonSerializer.Serialize(x, options)

    let deserialize<'T> (s: string) : 'T =
        JsonSerializer.Deserialize<'T>(s, options)
