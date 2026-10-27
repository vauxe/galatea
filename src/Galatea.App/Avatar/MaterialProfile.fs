namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text.Json

/// Loaded CPU assets; no GPU calls or terminal types.
module MaterialProfile =
    type RoughnessMap =
        { Width: int
          Height: int
          Samples: byte array }

    type MaterialSettings =
        { Index: int
          Surface: float32 array
          Layers: float32 array
          Roughness: RoughnessMap option }

    type Settings =
        { Lighting: float32 array
          Materials: MaterialSettings array }

    let private shadowVolume (model: Model) =
        // A fixed world-space volume avoids camera-dependent shadow swimming.
        let minimum =
            model.Vertices
            |> Array.map _.Position
            |> Array.reduce (fun a b -> Vector3.Min(a, b))

        let maximum =
            model.Vertices
            |> Array.map _.Position
            |> Array.reduce (fun a b -> Vector3.Max(a, b))

        let center = (minimum + maximum) * 0.5f
        let radius = max 0.01f ((maximum - minimum).Length() * 0.65f)

        [| center.X; center.Y; center.Z; radius |]

    let private loadProfile (budget: TextureBudget) (model: Model) (path: string) =
        use profile = JsonDocument.Parse(File.ReadAllText path)
        let settings = profile.RootElement
        let applies = settings.GetProperty("model").GetString() = model.Name

        if not applies then
            invalidArg "materialProfile" "The studio material profile names a different model."

        let volume = shadowVolume model
        let radius = volume[3]

        let number (element: JsonElement) (name: string) = element.GetProperty(name).GetSingle()
        let light = settings.GetProperty("lighting")

        let direction =
            light.GetProperty("direction").EnumerateArray()
            |> Seq.map _.GetSingle()
            |> Seq.toArray

        if direction.Length <> 3 then
            invalidArg "materialProfile" "Lighting direction requires three components."

        let lighting =
            [| yield! direction
               for name in [ "key"; "fill"; "rim"; "shadow"; "exposure" ] do
                   yield number light name
               yield! volume |]

        if lighting |> Array.exists (fun x -> not (Single.IsFinite x) || abs x > 100000.f) then
            invalidArg "materialProfile" "Studio lighting requires finite bounded values."

        if
            Vector3(direction[0], direction[1], direction[2]).Length() < 0.0001f
            || radius < 0.01f
            || lighting[3] < 0.f
            || lighting[3] > 8.f
            || lighting[4] < 0.f
            || lighting[4] > 4.f
            || lighting[5] < 0.f
            || lighting[5] > 2.f
            || lighting[6] < 0.f
            || lighting[6] > 1.f
            || lighting[7] <= 0.f
            || lighting[7] > 8.f
        then
            invalidArg "materialProfile" "Invalid studio direction, intensity, shadow amount, exposure, or volume."

        let entries = ResizeArray<MaterialSettings>()

        for key in [ "occlusionStrength"; "occlusionRadius" ] do
            if light.TryGetProperty(key) |> fst then
                invalidArg "materialProfile" (key + " was removed from the simplified renderer.")

        let materials = settings.GetProperty("materials")

        for i in 0 .. model.Materials.Length - 1 do
            let name = model.Materials[i].Name

            let entry =
                match materials.TryGetProperty name with
                | true, entry -> entry
                | _ -> invalidArg "materialProfile" ("Missing studio material: " + name)

            match entry.TryGetProperty "environment" with
            | true, value when value.GetSingle() <> 0.f ->
                invalidArg
                    "materialProfile"
                    "Environment reflection assets were removed; omit environment or set it to zero."
            | _ -> ()

            let values =
                [| number entry "roughness"
                   number entry "metalness"
                   number entry "reflectance"
                   number entry "wrap"
                   0.f
                   number entry "authoredBlend"
                   1.f
                   0.f |]

            if values |> Array.exists (fun x -> not (Single.IsFinite x) || x < 0.f || x > 1.f) then
                invalidArg "materialProfile" "Studio material values are outside their supported range."

            if values[0] < 0.08f then
                invalidArg "materialProfile" "Studio material requires roughness >= 0.08."

            let mutable roughness = None

            let optional name fallback =
                match entry.TryGetProperty(name: string) with
                | true, value -> value.GetSingle()
                | _ -> fallback

            match entry.TryGetProperty "roughnessMap" with
            | true, map ->
                if
                    map.ValueKind <> JsonValueKind.String
                    || String.IsNullOrWhiteSpace(map.GetString())
                then
                    invalidArg "materialProfile" "roughnessMap requires a nonempty image path."

                let mapPath =
                    Path.GetFullPath(
                        map.GetString() |> Option.ofObj |> Option.defaultValue "",
                        Path.GetDirectoryName(Path.GetFullPath path)
                        |> Option.ofObj
                        |> Option.defaultWith (fun () ->
                            invalidArg "materialProfile" "Profile requires a parent directory.")
                    )

                let image = TextureImage.load budget 4096 mapPath

                let samples =
                    Array.init (image.Width * image.Height) (fun j -> image[j % image.Width, j / image.Width].R)

                roughness <-
                    Some
                        { Width = image.Width
                          Height = image.Height
                          Samples = samples }
            | _ -> ()

            for key in [ "scatterStrength"; "scatterRadius" ] do
                if entry.TryGetProperty(key) |> fst then
                    invalidArg "materialProfile" (key + " was removed from the simplified renderer.")

            let layers =
                [| optional "anisotropy" 0.f
                   optional "anisotropyRotation" 0.f
                   optional "clearCoat" 0.f
                   optional "clearCoatRoughness" 0.2f
                   0.f
                   0.f
                   0.f
                   0.f |]

            if layers |> Array.exists (fun x -> not (Single.IsFinite x)) then
                invalidArg "materialProfile" "Optical-layer values must be finite."

            if
                layers[0] < 0.f
                || layers[0] > 0.9f
                || abs layers[1] > 6.283186f
                || layers[2] < 0.f
                || layers[2] > 1.f
                || layers[3] < 0.08f
                || layers[3] > 1.f
            then
                invalidArg "materialProfile" "Invalid anisotropy, coat, or reserved settings."

            entries.Add
                { Index = i
                  Surface = values
                  Layers = layers
                  Roughness = roughness }

        Some
            { Lighting = lighting
              Materials = entries.ToArray() }

    let load (model: Model) (studio: bool option) (materialProfile: string option) =
        let budget = Model.textureBudget model

        match studio, materialProfile with
        | Some false, Some _ -> invalidArg "materialProfile" "A studio material profile requires studio lighting."
        | Some false, None -> None
        | _, Some path -> loadProfile budget model path
        | _, None ->
            Some
                { Lighting = Array.append [| -0.6f; 0.55f; -0.7f; 1.4f; 0.24f; 0.1f; 0.7f; 1.f |] (shadowVolume model)
                  Materials = [||] }
