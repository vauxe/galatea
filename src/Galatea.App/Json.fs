namespace Galatea.App

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core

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
            | :? InvalidOperationException -> Error(kind + " must be valid JSON")

module ToolJson =

    let singleText inputName input =
        match AgentContent.content input with
        | [ ContentPart.Text text ] -> Ok(ExactText.value text)
        | _ -> Error(sprintf "%s input must be one JSON text value" inputName)

module Json =

    let private options =
        let value = JsonSerializerOptions()
        value.Converters.Add(JsonFSharpConverter())
        value

    let serialize value =
        JsonSerializer.Serialize(value, options)
