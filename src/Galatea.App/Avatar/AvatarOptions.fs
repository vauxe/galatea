namespace Galatea.Avatar

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.App.Common

[<RequireQualifiedAccess>]
type AvatarDisplay =
    | Auto
    | Chars
    | Braille
    | Kitty
    | Sixel

type AvatarOptions =
    { Model: string
      Display: AvatarDisplay }

type AvatarDto =
    { model: string
      display: string option }

module AvatarOptions =
    open ResultWorkflow

    let private jsonOptions =
        let value = JsonSerializerOptions()
        value.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingNull
        value.MakeReadOnly true
        value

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

    let parseDisplay (value: string) =
        match value.ToLowerInvariant() with
        | "auto" -> Ok AvatarDisplay.Auto
        | "chars" -> Ok AvatarDisplay.Chars
        | "braille" -> Ok AvatarDisplay.Braille
        | "kitty" -> Ok AvatarDisplay.Kitty
        | "sixel" -> Ok AvatarDisplay.Sixel
        | _ -> Error "display: Use auto, chars, braille, kitty, or sixel."

    let displayKey =
        function
        | AvatarDisplay.Auto -> "auto"
        | AvatarDisplay.Chars -> "chars"
        | AvatarDisplay.Braille -> "braille"
        | AvatarDisplay.Kitty -> "kitty"
        | AvatarDisplay.Sixel -> "sixel"

    /// Parses the `avatar` preference. Null means no avatar.
    let tryParse (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.Object ->
            result {
                let! dto = StrictJson.decodeElement<AvatarDto> value
                let! display = parseDisplay (defaultArg dto.display "auto")

                let! valid = tryValidate { Model = dto.model; Display = display }

                return Some valid
            }
        | _ -> Error "Avatar preferences must be an object or null."

    let parse (value: JsonElement) =
        tryParse value |> Result.defaultWith invalidOp

    let toJson options =
        match options with
        | None -> JsonSerializer.SerializeToElement(null: obj | null)
        | Some options ->
            let dto: AvatarDto =
                { model = options.Model
                  display =
                    match options.Display with
                    | AvatarDisplay.Auto -> None
                    | display -> Some(displayKey display) }

            JsonSerializer.SerializeToElement(dto, jsonOptions)
