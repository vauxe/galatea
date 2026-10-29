namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text.Json
open System.Collections.Generic

/// Loaded CPU assets; no GPU calls or terminal types.
module MaterialProfile =
    [<RequireQualifiedAccess>]
    type Role =
        | Generic
        | Face
        | Skin
        | Eye
        | Hair
        | Cloth
        | Metal

    type RoughnessMap =
        { Width: int
          Height: int
          Samples: byte array }

    type MaterialSettings =
        { Index: int
          Role: Role
          Surface: float32 array
          Layers: float32 array
          Toon: float32 array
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
        use input = File.OpenRead path

        if input.Length > 1024L * 1024L then
            invalidArg "materialProfile" "Material profiles cannot exceed one MiB."

        use profile = JsonDocument.Parse input
        let settings = profile.RootElement

        let strict =
            match settings.TryGetProperty "version" with
            | false, _ -> false
            | true, value when value.ValueKind = JsonValueKind.Number && value.GetInt32() = 2 -> true
            | _ -> invalidArg "materialProfile" "Unsupported material profile version."

        let fields allowed (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                invalidArg "materialProfile" "Expected a material profile object."

            let seen = HashSet<string>(StringComparer.Ordinal)

            for field in element.EnumerateObject() do
                if not (seen.Add field.Name) then
                    invalidArg "materialProfile" ("Duplicate material profile field: " + field.Name)

                if not (List.contains field.Name allowed) then
                    invalidArg "materialProfile" ("Unknown material profile field: " + field.Name)

        if strict then
            fields [ "version"; "model"; "modelSha256"; "lighting"; "materials" ] settings

            let fingerprint =
                settings.GetProperty("modelSha256").GetString()
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidArg "materialProfile" "modelSha256 is required.")

            if fingerprint.Length <> 64 || not (fingerprint |> Seq.forall Uri.IsHexDigit) then
                invalidArg "materialProfile" "modelSha256 requires a SHA-256 hexadecimal digest."

            if model.SourceSha256 <> Some(fingerprint.ToUpperInvariant()) then
                invalidArg "materialProfile" "The material profile targets different PMX bytes."

        let applies = settings.GetProperty("model").GetString() = model.Name

        if not applies then
            invalidArg "materialProfile" "The studio material profile names a different model."

        let volume = shadowVolume model
        let radius = volume[3]

        let number (element: JsonElement) (name: string) = element.GetProperty(name).GetSingle()
        let light = settings.GetProperty("lighting")

        if strict then
            fields
                [ "direction"
                  "key"
                  "fill"
                  "rim"
                  "shadow"
                  "exposure"
                  "reflection"
                  "sourceRadius"
                  "shadowSamples" ]
                light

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
               yield! volume
               for name in [ "reflection"; "sourceRadius"; "shadowSamples" ] do
                   match strict, light.TryGetProperty name with
                   | true, (true, value) -> yield value.GetSingle()
                   | _ -> yield 0.f
               yield 0.f |]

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
            || lighting[12] < 0.f
            || lighting[12] > 4.f
            || lighting[13] < 0.f
            || lighting[13] > 0.35f
            || not (List.contains lighting[14] [ 0.f; 8.f; 16.f ])
        then
            invalidArg "materialProfile" "Invalid studio direction, intensity, shadow amount, exposure, or volume."

        let entries = ResizeArray<MaterialSettings>()

        for key in [ "occlusionStrength"; "occlusionRadius" ] do
            if light.TryGetProperty(key) |> fst then
                invalidArg "materialProfile" (key + " was removed from the simplified renderer.")

        let materials = settings.GetProperty("materials")

        let indexed = Dictionary<int, JsonElement>()

        if strict then
            if materials.ValueKind <> JsonValueKind.Array then
                invalidArg "materialProfile" "Version 2 materials must be an indexed array."

            for entry in materials.EnumerateArray() do
                fields
                    [ "index"
                      "name"
                      "role"
                      "roughness"
                      "metalness"
                      "reflectance"
                      "wrap"
                      "authoredBlend"
                      "roughnessMap"
                      "anisotropy"
                      "anisotropyRotation"
                      "clearCoat"
                      "clearCoatRoughness"
                      "paintColor"
                      "paintWeight"
                      "toon" ]
                    entry

                let index = entry.GetProperty("index").GetInt32()

                if
                    index < 0
                    || index >= model.Materials.Length
                    || not (indexed.TryAdd(index, entry))
                then
                    invalidArg "materialProfile" "Material indices must be unique and within the model."

                if entry.GetProperty("name").GetString() <> model.Materials[index].Name then
                    invalidArg "materialProfile" "The indexed material name does not match the model."

            if indexed.Count <> model.Materials.Length then
                invalidArg "materialProfile" "The profile must describe every model material."

        for i in 0 .. model.Materials.Length - 1 do
            let name = model.Materials[i].Name

            let entry =
                if strict then
                    indexed[i]
                else
                    match materials.TryGetProperty name with
                    | true, entry -> entry
                    | _ -> invalidArg "materialProfile" ("Missing studio material: " + name)

            let role =
                if not strict then
                    Role.Generic
                else
                    match entry.GetProperty("role").GetString() with
                    | "generic" -> Role.Generic
                    | "face" -> Role.Face
                    | "skin" -> Role.Skin
                    | "eye" -> Role.Eye
                    | "hair" -> Role.Hair
                    | "cloth" -> Role.Cloth
                    | "metal" -> Role.Metal
                    | _ -> invalidArg "materialProfile" "Unknown material role."

            // Author-selected roles supply explicit starting values, not name heuristics.
            let roughness, metalness, reflectance, wrap, authored, anisotropy, coat =
                match role with
                | Role.Face
                | Role.Skin -> 0.55f, 0.f, 0.03f, 0.2f, 0.15f, 0.f, 0.f
                | Role.Eye -> 0.2f, 0.f, 0.04f, 0.f, 0.65f, 0.f, 0.5f
                | Role.Hair -> 0.4f, 0.f, 0.04f, 0.f, 0.1f, 0.6f, 0.2f
                | Role.Cloth -> 0.72f, 0.f, 0.035f, 0.f, 0.1f, 0.f, 0.f
                | Role.Metal -> 0.3f, 1.f, 0.04f, 0.f, 0.f, 0.f, 0.f
                | Role.Generic -> 0.5f, 0.f, 0.04f, 0.f, 0.25f, 0.f, 0.f

            let optional name fallback =
                match entry.TryGetProperty(name: string) with
                | true, value -> value.GetSingle()
                | _ -> fallback

            let surfaceValue name fallback =
                if strict then optional name fallback else number entry name

            match entry.TryGetProperty "environment" with
            | true, value when value.GetSingle() <> 0.f ->
                invalidArg
                    "materialProfile"
                    "Environment reflection assets were removed; omit environment or set it to zero."
            | _ -> ()

            let values =
                [| surfaceValue "roughness" roughness
                   surfaceValue "metalness" metalness
                   surfaceValue "reflectance" reflectance
                   surfaceValue "wrap" wrap
                   0.f
                   surfaceValue "authoredBlend" authored
                   1.f
                   0.f |]

            if values |> Array.exists (fun x -> not (Single.IsFinite x) || x < 0.f || x > 1.f) then
                invalidArg "materialProfile" "Studio material values are outside their supported range."

            if values[0] < 0.08f then
                invalidArg "materialProfile" "Studio material requires roughness >= 0.08."

            let mutable roughness = None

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

            let paint =
                match entry.TryGetProperty "paintColor" with
                | true, color ->
                    if color.ValueKind <> JsonValueKind.Array || color.GetArrayLength() <> 3 then
                        invalidArg "materialProfile" "paintColor requires three sRGB components."

                    let values = color.EnumerateArray() |> Seq.map _.GetSingle() |> Seq.toArray
                    let weight = optional "paintWeight" 1.f
                    let paint = Array.append values [| weight |]

                    if paint |> Array.exists (fun x -> not (Single.IsFinite x) || x < 0.f || x > 1.f) then
                        invalidArg "materialProfile" "Paint components and weight must be between zero and one."

                    paint
                | _ ->
                    if entry.TryGetProperty "paintWeight" |> fst then
                        invalidArg "materialProfile" "paintWeight requires paintColor."

                    Array.zeroCreate 4

            let toon =
                match entry.TryGetProperty "toon" with
                | true, band ->
                    if not strict then
                        invalidArg "materialProfile" "Toon controls require a version 2 profile."

                    fields [ "shadeColor"; "shift"; "softness"; "weight" ] band
                    let color = band.GetProperty "shadeColor"

                    if color.ValueKind <> JsonValueKind.Array || color.GetArrayLength() <> 3 then
                        invalidArg "materialProfile" "Toon shadeColor requires three sRGB components."

                    let parameter name fallback =
                        match band.TryGetProperty(name: string) with
                        | true, value -> value.GetSingle()
                        | _ -> fallback

                    let values =
                        [| yield! color.EnumerateArray() |> Seq.map _.GetSingle()
                           parameter "weight" 1.f
                           parameter "shift" 0.f
                           parameter "softness" 0.2f
                           0.f
                           0.f |]

                    if
                        values
                        |> Array.mapi (fun index value ->
                            not (Single.IsFinite value)
                            || value > 1.f
                            || value < (if index = 4 then -1.f else 0.f))
                        |> Array.exists id
                    then
                        invalidArg "materialProfile" "Invalid Toon shade color, weight, shift, or softness."

                    values
                | _ -> Array.zeroCreate 8

            let layers =
                [| optional "anisotropy" anisotropy
                   optional "anisotropyRotation" 0.f
                   optional "clearCoat" coat
                   optional "clearCoatRoughness" 0.2f
                   yield! paint |]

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
                invalidArg "materialProfile" "Invalid anisotropy or coat settings."

            entries.Add
                { Index = i
                  Role = role
                  Surface = values
                  Layers = layers
                  Toon = toon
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
            // A frontal key and stronger fill retain facial detail in small character grids.
            Some
                { Lighting =
                    Array.concat
                        [ [| -0.35f; 0.45f; -0.82f; 1.2f; 0.32f; 0.1f; 0.6f; 1.f |]
                          shadowVolume model
                          Array.zeroCreate 4 ]
                  Materials = [||] }
