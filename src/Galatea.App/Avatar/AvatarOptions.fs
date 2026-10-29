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
    let validate options =
        if options.Lighting = AvatarLighting.Authored && options.Materials.IsSome then
            invalidArg "materials" "Material profiles require studio lighting."

        for name, path in
            [ "model", Some options.Model
              "toons", options.Toons
              "materials", options.Materials
              "motion", options.Motion ] do
            path
            |> Option.iter (fun value ->
                if String.IsNullOrWhiteSpace value || not (Path.IsPathFullyQualified value) then
                    invalidArg name "Avatar asset paths must be absolute.")

        for rate in [ options.RenderFps; options.OutputFps ] do
            if not (Double.IsFinite rate) || rate < 0. || (rate > 0. && rate < 1.) then
                invalidArg "fps" "Avatar rates must be zero or at least one FPS."

        options.Gpu
        |> Option.iter (fun value ->
            if String.IsNullOrWhiteSpace value then
                invalidArg "gpu" "GPU selection cannot be empty.")

        options

    let parse (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Null then
            None
        else
            if value.ValueKind <> JsonValueKind.Object then
                invalidOp "Avatar preferences must be an object or null."

            let seen = HashSet<string>(StringComparer.Ordinal)

            for field in value.EnumerateObject() do
                if not (seen.Add field.Name) then
                    invalidOp ("Duplicate avatar preference: " + field.Name)

                if
                    not (
                        List.contains
                            field.Name
                            [ "model"
                              "toons"
                              "materials"
                              "motion"
                              "gpu"
                              "lighting"
                              "render_fps"
                              "output_fps" ]
                    )
                then
                    invalidOp ("Unknown avatar preference: " + field.Name)

            let text name =
                match value.TryGetProperty(name: string) with
                | false, _ -> None
                | true, field when field.ValueKind = JsonValueKind.Null -> None
                | true, field when field.ValueKind = JsonValueKind.String -> field.GetString() |> Option.ofObj
                | _ -> invalidOp ("Avatar " + name + " must be text.")

            let rate name =
                match value.TryGetProperty(name: string) with
                | false, _ -> 60.
                | true, field -> field.GetDouble()

            { Model =
                text "model"
                |> Option.defaultWith (fun () -> invalidOp "Avatar model is required.")
              Toons = text "toons"
              Materials = text "materials"
              Motion = text "motion"
              Gpu = text "gpu"
              Lighting =
                match text "lighting" with
                | None
                | Some "studio" -> AvatarLighting.Studio
                | Some "authored" -> AvatarLighting.Authored
                | _ -> invalidArg "lighting" "Use studio or authored."
              RenderFps = rate "render_fps"
              OutputFps = rate "output_fps" }
            |> validate
            |> Some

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
