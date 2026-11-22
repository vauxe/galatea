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

[<RequireQualifiedAccess>]
type AvatarStageMode =
    | Split
    | Cinema
    | Full

type AvatarOptions =
    { Model: string
      Motion: string option
      Layout: AvatarStageMode
      Display: AvatarDisplay }

type AvatarDto =
    { model: string
      motion: string option
      layout: string option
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

    let private normalizeMotion =
        function
        | None -> Ok None
        | Some value when String.IsNullOrWhiteSpace value -> Ok None
        | Some value when String.Equals(value.Trim(), "off", StringComparison.OrdinalIgnoreCase) -> Ok None
        | Some value when String.Equals(value.Trim(), "authored", StringComparison.OrdinalIgnoreCase) ->
            Ok(Some "authored")
        | Some value when
            Path.IsPathFullyQualified value
            && (hasExtension ".json" value || hasExtension ".vmd" value)
            ->
            Ok(Some value)
        | Some _ -> Error "motion: Use off, authored, or an absolute .vmd or .json path."

    let tryValidate options =
        result {
            do!
                check
                    (not (String.IsNullOrWhiteSpace options.Model)
                     && Path.IsPathFullyQualified options.Model
                     && hasExtension ".pmx" options.Model)
                    "model: Use an absolute .pmx path."

            let! motion = normalizeMotion options.Motion
            return { options with Motion = motion }
        }

    let parseLayout (value: string) =
        match value.ToLowerInvariant() with
        | "split" -> Ok AvatarStageMode.Split
        | "cinema" -> Ok AvatarStageMode.Cinema
        | "full" -> Ok AvatarStageMode.Full
        | _ -> Error "layout: Use split, cinema, or full."

    let layoutKey =
        function
        | AvatarStageMode.Split -> "split"
        | AvatarStageMode.Cinema -> "cinema"
        | AvatarStageMode.Full -> "full"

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
                let! layout = parseLayout (defaultArg dto.layout "split")
                let! display = parseDisplay (defaultArg dto.display "auto")

                let! valid =
                    tryValidate
                        { Model = dto.model
                          Motion = dto.motion
                          Layout = layout
                          Display = display }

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
                  motion = options.Motion
                  layout =
                    match options.Layout with
                    | AvatarStageMode.Split -> None
                    | layout -> Some(layoutKey layout)
                  display =
                    match options.Display with
                    | AvatarDisplay.Auto -> None
                    | display -> Some(displayKey display) }

            JsonSerializer.SerializeToElement(dto, jsonOptions)
