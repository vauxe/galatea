namespace Galatea.Avatar

open System
open System.IO
open System.Text.Json
open System.Collections.Generic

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

module AvatarOptions =
    open Galatea.App.ResultWorkflow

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

    let private knownFields =
        [ "model"
          "toons"
          "materials"
          "motion"
          "gpu"
          "lighting"
          "render_fps"
          "output_fps" ]

    let private checkFields (value: JsonElement) =
        let seen = HashSet<string>(StringComparer.Ordinal)

        value.EnumerateObject()
        |> Seq.tryPick (fun field ->
            if not (seen.Add field.Name) then
                Some("Duplicate avatar preference: " + field.Name)
            elif not (List.contains field.Name knownFields) then
                Some("Unknown avatar preference: " + field.Name)
            else
                None)
        |> function
            | Some problem -> Error problem
            | None -> Ok()

    let private text (value: JsonElement) (name: string) =
        match value.TryGetProperty(name: string) with
        | false, _ -> Ok None
        | true, field when field.ValueKind = JsonValueKind.Null -> Ok None
        | true, field when field.ValueKind = JsonValueKind.String ->
            Galatea.Protocol.RequestChecks.tryText field
            |> ofOption ("Avatar " + name + " must be text.")
            |> Result.map Some
        | _ -> Error("Avatar " + name + " must be text.")

    let private rate (value: JsonElement) (name: string) =
        match value.TryGetProperty(name: string) with
        | false, _ -> Ok 60.
        | true, field ->
            match field.ValueKind with
            | JsonValueKind.Number ->
                match field.TryGetDouble() with
                | true, number -> Ok number
                | _ -> Error("Avatar " + name + " must be a finite number.")
            | _ -> Error("Avatar " + name + " must be a number.")

    let private lighting (value: JsonElement) =
        match text value "lighting" with
        | Ok None
        | Ok(Some "studio") -> Ok AvatarLighting.Studio
        | Ok(Some "authored") -> Ok AvatarLighting.Authored
        | Ok _ -> Error "lighting: Use studio or authored."
        | Error problem -> Error problem

    let private build (value: JsonElement) =
        result {
            let! model = text value "model"
            let! model = model |> ofOption "Avatar model is required."
            let! toons = text value "toons"
            let! materials = text value "materials"
            let! motion = text value "motion"
            let! gpu = text value "gpu"
            let! lighting = lighting value
            let! renderFps = rate value "render_fps"
            let! outputFps = rate value "output_fps"

            return
                { Model = model
                  Toons = toons
                  Materials = materials
                  Motion = motion
                  Gpu = gpu
                  Lighting = lighting
                  RenderFps = renderFps
                  OutputFps = outputFps }
        }

    /// Parses the `avatar` preference. Null means no avatar.
    let tryParse (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.Object ->
            result {
                do! checkFields value
                let! options = build value
                let! valid = tryValidate options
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

            JsonSerializer.SerializeToElement
                {| model = options.Model
                   toons = Option.toObj options.Toons
                   materials = Option.toObj options.Materials
                   motion = Option.toObj options.Motion
                   gpu = Option.toObj options.Gpu
                   lighting =
                    if options.Lighting = AvatarLighting.Studio then
                        "studio"
                    else
                        "authored"
                   render_fps = options.RenderFps
                   output_fps = options.OutputFps |}
