namespace Galatea.Avatar

open System
open System.IO
open System.Text.Json
open Galatea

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

    let isModelPath path =
        hasExtension ".pmx" path || hasExtension ".vrm" path

    let tryValidate options =
        result {
            do!
                check
                    (not (String.IsNullOrWhiteSpace options.Model)
                     && Path.IsPathFullyQualified options.Model
                     && isModelPath options.Model)
                    "model: Use an absolute .pmx or .vrm path."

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

    let internal stringSetting name fallback parse element =
        match ProfileJson.property name element with
        | None -> Ok fallback
        | Some value ->
            StrictJson.text value
            |> ofOption $"{name} must be a string."
            |> Result.bind parse

    /// Parses the `avatar` preference. Null means no avatar.
    let tryParse (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.Object ->
            result {
                do! StrictJson.fields [ "model"; "display"; "color" ] value
                let! model = stringSetting "model" "" Ok value
                let! display = stringSetting "display" AvatarDisplay.Auto parseDisplay value
                let! color = stringSetting "color" StageColor.Color StageColor.Parse value

                let! options =
                    tryValidate
                        {
                            Model = model
                            Display = display
                            Color = color
                        }

                return Some options
            }
        | _ -> Error "Avatar preferences must be an object or null."

    let parse (value: JsonElement) =
        tryParse value |> Result.defaultWith invalidOp

    let toJson options =
        match options with
        | None -> JsonElement.Parse "null"
        | Some options ->
            StrictJson.write (fun w ->
                w.WriteString("model", options.Model)

                if options.Display <> AvatarDisplay.Auto then
                    w.WriteString("display", displayKey options.Display)

                if options.Color <> StageColor.Color then
                    w.WriteString("color", options.Color.Key))
            |> JsonElement.Parse
