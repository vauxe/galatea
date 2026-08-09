namespace Galatea.App

open System
open System.Collections.Generic
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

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

    let parseObject (kind: string) (raw: string) =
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

module ToolJson =

    let singleText inputName input =
        match StateContent.content input with
        | [ AgentContent.Text text ] -> Ok(ExactText.value text)
        | _ -> Error(sprintf "%s input must be one JSON text value" inputName)

    let unknownField (allowed: Set<string>) (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name allowed))
        |> Option.map _.Name

    let required inputName (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> Ok value
        | false, _ -> Error(sprintf "%s input requires field '%s'" inputName name)

    let stringValue fieldPrefix (name: string) (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String || isNull (value.GetString()) then
            Error(sprintf "%sfield '%s' must be a string" fieldPrefix name)
        else
            Ok(value.GetString())

    let nonBlankString fieldPrefix name value =
        stringValue fieldPrefix name value
        |> Result.bind (fun text ->
            if String.IsNullOrWhiteSpace text then
                Error(sprintf "%sfield '%s' must not be blank" fieldPrefix name)
            else
                Ok text)

    let integer64 fieldPrefix name (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Number then
            Error(sprintf "%sfield '%s' must be an integer" fieldPrefix name)
        else
            let styles =
                NumberStyles.AllowLeadingSign
                ||| NumberStyles.AllowDecimalPoint
                ||| NumberStyles.AllowExponent

            match Int64.TryParse(value.GetRawText(), styles, CultureInfo.InvariantCulture) with
            | true, parsed -> Ok parsed
            | _ -> Error(sprintf "%sfield '%s' must fit a signed 64-bit integer" fieldPrefix name)

    let integer32 fieldPrefix name value =
        integer64 fieldPrefix name value
        |> Result.bind (fun parsed ->
            if parsed < int64 Int32.MinValue || parsed > int64 Int32.MaxValue then
                Error(sprintf "%sfield '%s' must fit a signed 32-bit integer" fieldPrefix name)
            else
                Ok(int parsed))

    let strictInteger32 fieldPrefix name (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Number then
            Error(sprintf "%sfield '%s' must be an integer" fieldPrefix name)
        else
            match Int32.TryParse(value.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) with
            | true, parsed -> Ok parsed
            | _ -> Error(sprintf "%sfield '%s' must fit a signed 32-bit integer" fieldPrefix name)

    let boolean fieldPrefix (name: string) (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.True -> Ok true
        | JsonValueKind.False -> Ok false
        | _ -> Error(sprintf "%sfield '%s' must be a boolean" fieldPrefix name)

    let optional (name: string) parser (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> parser name value |> Result.map Some
        | false, _ -> Ok None

module Json =

    let private options =
        let value = JsonSerializerOptions()
        value.Converters.Add(JsonFSharpConverter())
        value

    let serialize value =
        JsonSerializer.Serialize(value, options)
