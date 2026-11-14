namespace Galatea.Avatar

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Json

[<RequireQualifiedAccess>]
type AvatarLighting =
    | Studio
    | Authored

/// Client-local startup options. No model or native library is loaded when absent.
type AvatarOptions =
    { Model: string
      Toons: string option
      Materials: string option
      Motion: string option
      Gpu: string option
      Lighting: AvatarLighting
      RenderFps: float
      OutputFps: float }

type AvatarDto =
    { model: string
      toons: string option
      materials: string option
      motion: string option
      gpu: string option
      lighting: string option
      render_fps: float option
      output_fps: float option }

module AvatarOptions =
    open Galatea.App.ResultWorkflow

    let private jsonOptions =
        let value = JsonSerializerOptions()
        value.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingNull
        value.MakeReadOnly true
        value

    let private assetNames options =
        [ "model", Some options.Model
          "toons", options.Toons
          "materials", options.Materials
          "motion", options.Motion ]

    let private checkAssetPath (name: string, path: string option) =
        match path with
        | Some value when String.IsNullOrWhiteSpace value || not (Path.IsPathFullyQualified value) ->
            Error(name + ": Avatar asset paths must be absolute.")
        | _ -> Ok()

    let private checkRate rate =
        check
            (Double.IsFinite rate && rate >= 0. && not (rate > 0. && rate < 1.))
            "fps: Avatar rates must be zero or at least one FPS."

    /// Checks cross-field and path rules. The error text begins with the offending option name.
    let tryValidate options =
        result {
            do!
                check
                    (not (options.Lighting = AvatarLighting.Authored && options.Materials.IsSome))
                    "materials: Material profiles require studio lighting."

            do! traverse checkAssetPath (assetNames options) |> Result.map ignore
            do! traverse checkRate [ options.RenderFps; options.OutputFps ] |> Result.map ignore

            do!
                check
                    (options.Gpu |> Option.forall (String.IsNullOrWhiteSpace >> not))
                    "gpu: GPU selection cannot be empty."

            return options
        }

    let validate options =
        tryValidate options
        |> Result.defaultWith (fun reason -> invalidArg "options" reason)

    let private parseLighting =
        function
        | None
        | Some "studio" -> Ok AvatarLighting.Studio
        | Some "authored" -> Ok AvatarLighting.Authored
        | Some _ -> Error "lighting: Use studio or authored."

    /// Parses the `avatar` preference. Null means no avatar.
    let tryParse (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.Object ->
            result {
                let! dto = StrictJson.decodeElement<AvatarDto> value
                let! lighting = parseLighting dto.lighting

                let! valid =
                    tryValidate
                        { Model = dto.model
                          Toons = dto.toons
                          Materials = dto.materials
                          Motion = dto.motion
                          Gpu = dto.gpu
                          Lighting = lighting
                          RenderFps = defaultArg dto.render_fps 60.
                          OutputFps = defaultArg dto.output_fps 60. }

                return Some valid
            }
        | _ -> Error "Avatar preferences must be an object or null."

    let parse (value: JsonElement) =
        tryParse value |> Result.defaultWith invalidOp

    let toJson options =
        match options with
        | None -> JsonSerializer.SerializeToElement(null: obj | null)
        | Some options ->
            validate options |> ignore

            let dto: AvatarDto =
                { model = options.Model
                  toons = options.Toons
                  materials = options.Materials
                  motion = options.Motion
                  gpu = options.Gpu
                  lighting =
                    Some(
                        if options.Lighting = AvatarLighting.Studio then
                            "studio"
                        else
                            "authored"
                    )
                  render_fps = Some options.RenderFps
                  output_fps = Some options.OutputFps }

            JsonSerializer.SerializeToElement(dto, jsonOptions)
