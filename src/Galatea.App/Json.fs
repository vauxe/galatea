namespace Galatea.App

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Serialization

module internal JsonValue =

    let tryString (value: JsonElement) =
        if value.ValueKind = JsonValueKind.String then
            value.GetString() |> Option.ofObj
        else
            None

    let stringOr failure value =
        tryString value |> Option.defaultWith failure

    let toResult error value =
        match tryString value with
        | Some text -> Ok text
        | None -> Error error

    /// Raised by the strict readers below. Each message names what was expected.
    exception InvalidJson of string

    let asObject (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            raise (InvalidJson "Expected a JSON object.")

        value

    let field value name =
        match (asObject value).TryGetProperty(name: string) with
        | true, found -> Some found
        | _ -> None

    let requiredField value name =
        field value name
        |> Option.defaultWith (fun () -> raise (InvalidJson("Missing " + name)))

    let optionalObject value name =
        field value name
        |> Option.bind (fun value ->
            if value.ValueKind = JsonValueKind.Null then
                None
            else
                Some(asObject value))

    let asInt32 (value: JsonElement) =
        let mutable number = 0

        if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt32(&number)) then
            raise (InvalidJson "Expected a 32-bit JSON integer.")

        number

    let asString (value: JsonElement) =
        tryString value
        |> Option.defaultWith (fun () -> raise (InvalidJson "Expected a JSON string."))

    let asBoolean (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.True -> true
        | JsonValueKind.False -> false
        | _ -> raise (InvalidJson "Expected a JSON boolean.")

    let stringField value name =
        match requiredField value name |> tryString with
        | Some text -> text
        | None -> raise (InvalidJson(name + " must be a JSON string."))

    let optionalString value name =
        field value name
        |> Option.bind (fun value ->
            if value.ValueKind = JsonValueKind.Null then
                None
            else
                Some(asString value))

    let items (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            raise (InvalidJson "Expected a JSON array.")

        value.EnumerateArray() |> Seq.toList

/// Decode only cursor syntax here; callers check snapshot identity and range.
module internal JsonCursor =
    let decode maximum (name: string) read (value: string) =
        if Text.Encoding.UTF8.GetByteCount value > maximum then
            Error(name + " cursor is too large.")
        else
            try
                use document = JsonDocument.Parse(Convert.FromBase64String value)
                Ok(read document.RootElement)
            with
            | :? FormatException
            | :? JsonException
            | JsonValue.InvalidJson _ -> Error("Invalid " + name.ToLowerInvariant() + " cursor.")

module MachineJson =

    let rec private duplicateMember (value: JsonElement) =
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

    let parseObject (kind: string) (raw: string | null) =
        match Option.ofObj raw with
        | None -> Error(kind + " must be valid JSON")
        | Some raw ->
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
            // JsonProperty.Name throws InvalidOperationException for a member name with a lone surrogate escape.
            | :? InvalidOperationException -> Error(kind + " must be valid JSON")

module Json =

    let private options =
        let value = JsonSerializerOptions()
        value.Converters.Add(JsonFSharpConverter())
        value

    let serialize value =
        JsonSerializer.Serialize(value, options)
