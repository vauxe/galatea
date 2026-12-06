namespace Galatea.Avatar

open System
open System.IO
open System.Text.Json
open Galatea.App.Common

[<RequireQualifiedAccess>]
type AvatarDisplay =
    | Auto
    | Cell of CellDisplay
    | Kitty
    | Sixel

type AvatarOptions =
    {
        Model: string
        Display: AvatarDisplay
        Color: StageColor
    }

module AvatarOptions =
    open ResultWorkflow

    let private hasExtension extension (path: string) =
        String.Equals(Path.GetExtension path, extension, StringComparison.OrdinalIgnoreCase)

    let tryValidate options =
        result {
            do!
                check
                    (not (String.IsNullOrWhiteSpace options.Model)
                     && Path.IsPathFullyQualified options.Model
                     && hasExtension ".pmx" options.Model)
                    "model: Use an absolute .pmx path."

            return options
        }

    let displays =
        [
            AvatarDisplay.Auto
            yield! CellDisplay.Ordered |> List.map AvatarDisplay.Cell
            AvatarDisplay.Kitty
            AvatarDisplay.Sixel
        ]

    let displayKey =
        function
        | AvatarDisplay.Auto -> "auto"
        | AvatarDisplay.Cell display -> display.Key
        | AvatarDisplay.Kitty -> "kitty"
        | AvatarDisplay.Sixel -> "sixel"

    let parseDisplay (value: string) =
        let key = value.ToLowerInvariant()

        displays
        |> List.tryFind (fun display -> displayKey display = key)
        |> ofOption "display: Use auto, chars, pixel, braille, kitty, or sixel."

    let private avatarFile =
        let display = JsonCodec.string |> JsonCodec.tryMap parseDisplay displayKey
        let color = JsonCodec.string |> JsonCodec.tryMap StageColor.Parse _.Key

        JsonCodec.record (fun model display color ->
            {
                Model = model
                Display = display
                Color = color
            })
        |> JsonCodec.req "model" JsonCodec.string _.Model
        |> JsonCodec.optDefault "display" AvatarDisplay.Auto display _.Display
        |> JsonCodec.optDefault "color" StageColor.Color color _.Color
        |> JsonCodec.objectCodec

    /// Parses the `avatar` preference. Null means no avatar.
    let tryParse (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.Object ->
            JsonCodec.decode avatarFile value
            |> Result.mapError string
            |> Result.bind tryValidate
            |> Result.map Some
        | _ -> Error "Avatar preferences must be an object or null."

    let parse (value: JsonElement) =
        tryParse value |> Result.defaultWith invalidOp

    let toJson options =
        match options with
        | None -> JsonElement.Parse "null"
        | Some options -> JsonCodec.writeElement (fun w -> JsonCodec.encode avatarFile w options)
