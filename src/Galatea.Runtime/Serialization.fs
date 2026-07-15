namespace Galatea.Runtime

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Serialization

// Tool arguments and model-visible schemas share one representation invariant: strict JSON, an object root, and
// recursively unique member names. Returning a clone lets callers keep the value after the parser document closes.
module MachineJson =

    let rec private duplicateMember (value: JsonElement) : string option =
        match value.ValueKind with
        | JsonValueKind.Object ->
            let names = HashSet<string>(StringComparer.Ordinal)
            let mutable duplicate = None
            let mutable properties = value.EnumerateObject()

            while duplicate.IsNone && properties.MoveNext() do
                let property = properties.Current

                duplicate <-
                    if names.Add property.Name then
                        duplicateMember property.Value
                    else
                        Some property.Name

            duplicate
        | JsonValueKind.Array ->
            let mutable duplicate = None
            let mutable elements = value.EnumerateArray()

            while duplicate.IsNone && elements.MoveNext() do
                duplicate <- duplicateMember elements.Current

            duplicate
        | _ -> None

    let parseObject (kind: string) (raw: string) : Result<JsonElement, string> =
        if isNull raw then
            Error(kind + " must be valid JSON")
        else
            try
                use document = JsonDocument.Parse raw
                let root = document.RootElement

                if root.ValueKind <> JsonValueKind.Object then
                    Error(kind + " must be a JSON object")
                else
                    match duplicateMember root with
                    | Some name -> Error(sprintf "%s contains duplicate member '%s'" kind name)
                    | None -> Ok(root.Clone())
            with
            | :? JsonException
            | :? ArgumentException
            | :? InvalidOperationException -> Error(kind + " must be valid JSON")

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
