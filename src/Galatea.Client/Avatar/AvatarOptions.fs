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

type AvatarDto =
    {
        model: string
        display: string option
        color: string option
    }

module AvatarOptions =
    open ResultWorkflow

    let private avatarFile: JsonCodec.Codec<AvatarDto> =
        JsonCodec.record (fun model display color ->
            {
                model = model
                display = display
                color = color
            })
        |> JsonCodec.req "model" JsonCodec.string _.model
        |> JsonCodec.opt "display" JsonCodec.string _.display
        |> JsonCodec.opt "color" JsonCodec.string _.color
        |> JsonCodec.objectCodec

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

    /// Parses the `avatar` preference. Null means no avatar.
    let tryParse (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.Object ->
            result {
                let! dto = JsonCodec.decode avatarFile value |> Result.mapError string
                let! display = parseDisplay (defaultArg dto.display "auto")

                let! color = StageColor.Parse(defaultArg dto.color StageColor.Color.Key)

                let! valid =
                    tryValidate
                        {
                            Model = dto.model
                            Display = display
                            Color = color
                        }

                return Some valid
            }
        | _ -> Error "Avatar preferences must be an object or null."

    let parse (value: JsonElement) =
        tryParse value |> Result.defaultWith invalidOp

    let toJson options =
        match options with
        | None -> JsonElement.Parse "null"
        | Some options ->
            let dto: AvatarDto =
                {
                    model = options.Model
                    display =
                        match options.Display with
                        | AvatarDisplay.Auto -> None
                        | display -> Some(displayKey display)
                    color =
                        if options.Color = StageColor.Color then
                            None
                        else
                            Some options.Color.Key
                }

            JsonCodec.writeElement (fun w -> JsonCodec.encode avatarFile w dto)
