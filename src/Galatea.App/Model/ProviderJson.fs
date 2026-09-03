namespace Galatea.App

open System.Text.Json
open Galatea.App.ProviderProtocol

module ProviderJson =

    let tryProperty (element: JsonElement) (name: string) =
        if element.ValueKind <> JsonValueKind.Object then
            None
        else
            match element.TryGetProperty name with
            | true, value -> Some value
            | _ -> None

    let stringPropertyOr (element: JsonElement) name fallback =
        match tryProperty element name with
        | Some value when value.ValueKind = JsonValueKind.String ->
            value.GetString() |> Option.ofObj |> Option.defaultValue fallback
        | _ -> fallback

    let private tryNonnegativeInt64 (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Number then
            None
        else
            match value.TryGetInt64() with
            | true, count when count >= 0L -> Some count
            | _ -> None

    // Usage is optional accounting metadata. A malformed count makes the observation unavailable; it must not turn an
    // otherwise valid provider response into a semantic failure.
    let tryTokenCount element name =
        tryProperty element name |> Option.bind tryNonnegativeInt64

    let tryOptionalTokenCount element name =
        match tryProperty element name with
        | None -> Some 0L
        | Some value when value.ValueKind = JsonValueKind.Null -> Some 0L
        | Some value -> tryNonnegativeInt64 value

    let private objectJson kind json : obj =
        match MachineJson.parseObject kind json with
        | Ok root -> box root |> nonNull
        | Error reason -> invalidArg kind reason

    let toolArguments arguments = objectJson "tool arguments" arguments

    let private unconstrainedObject =
        box
            {| ``type`` = "object"
               additionalProperties = true |}
        |> nonNull

    let toolSchema (definition: ToolDefinition) =
        definition.schema
        |> Option.map (objectJson "tool schema")
        |> Option.defaultValue unconstrainedObject
