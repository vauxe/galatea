namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text.Json
open System.Collections.Generic
open Galatea.App.Common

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

    let roleCode =
        function
        | Role.Generic -> 0
        | Role.Face -> 1
        | Role.Skin -> 2
        | Role.Eye -> 3
        | Role.Hair -> 4
        | Role.Cloth -> 5
        | Role.Metal -> 6

    type RoughnessMap =
        { Width: int
          Height: int
          Samples: byte array }

    type MaterialSettings =
        { Index: int
          Role: Role
          SeeThrough: float32
          Surface: float32 array
          Layers: float32 array
          Toon: float32 array
          Anime: float32 array
          Roughness: RoughnessMap option
          Normal: TextureImage option
          Sdf: RoughnessMap option }

    type Settings =
        { Lighting: float32 array
          Post: float32 array
          Materials: MaterialSettings array }

    let private shadowVolume (model: Model) =
        // A fixed world-space baseline volume; portrait framing refines and texel-snaps on the GPU.
        let mutable minimum = Vector3(Single.PositiveInfinity)
        let mutable maximum = Vector3(Single.NegativeInfinity)

        for i = 0 to model.Vertices.Length - 1 do
            let p = model.Vertices[i].Position
            minimum <- Vector3.Min(minimum, p)
            maximum <- Vector3.Max(maximum, p)

        let center = (minimum + maximum) * 0.5f
        let radius = max 0.01f ((maximum - minimum).Length() * 0.65f)

        [| center.X; center.Y; center.Z; radius |]

    let private scalar name (value: JsonElement) =
        StrictJson.trySingle value
        |> Option.defaultWith (fun () -> invalidArg "materialProfile" ("Expected a number for " + name + "."))

    let private srgbTriple fieldName (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Array || element.GetArrayLength() <> 3 then
            invalidArg "materialProfile" (fieldName + " requires three sRGB components.")

        let values = element.EnumerateArray() |> Seq.map (scalar fieldName) |> Seq.toArray

        if values |> Array.exists (fun x -> not (Single.IsFinite x) || x < 0.f || x > 1.f) then
            invalidArg "materialProfile" (fieldName + " components must be between zero and one.")

        values

    let private text fieldName (element: JsonElement) =
        StrictJson.text element
        |> Option.defaultWith (fun () -> invalidArg "materialProfile" (fieldName + " requires a string."))

    let private resolveProfileImage
        (cache: Dictionary<string, _>)
        (budget: TextureBudget)
        (profilePath: string)
        fieldName
        (element: JsonElement)
        =
        let file = text fieldName element

        if String.IsNullOrWhiteSpace file then
            invalidArg "materialProfile" (fieldName + " requires a nonempty image path.")

        let mapPath =
            Path.GetFullPath(
                file,
                Path.GetDirectoryName(Path.GetFullPath profilePath)
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidArg "materialProfile" "Profile requires a parent directory.")
            )

        match cache.TryGetValue mapPath with
        | true, existing -> existing
        | _ ->
            let loaded = TextureImage.load budget 4096 mapPath
            cache[mapPath] <- loaded
            loaded

    let private loadProfile (budget: TextureBudget) (model: Model) (path: string) =
        let imageCache = Dictionary(StringComparer.Ordinal)

        let settings =
            BoundedIO.readUtf8File (1024 * 1024) "Material profile" path
            |> StrictJson.parseObject "Material profile"
            |> Result.defaultWith (invalidArg "materialProfile")

        let fields allowed (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                invalidArg "materialProfile" "Expected a material profile object."

            for field in element.EnumerateObject() do
                if not (List.contains field.Name allowed) then
                    invalidArg "materialProfile" ("Unknown material profile field: " + field.Name)

        fields [ "model"; "modelSha256"; "lighting"; "materials" ] settings

        let required name (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                invalidArg "materialProfile" "Profile entries must be objects."

            match element.TryGetProperty(name: string) with
            | true, value -> value
            | false, _ -> invalidArg "materialProfile" ("Missing material profile field: " + name)

        let fingerprint = required "modelSha256" settings |> text "modelSha256"

        if fingerprint.Length <> 64 || not (fingerprint |> Seq.forall Uri.IsHexDigit) then
            invalidArg "materialProfile" "modelSha256 requires a SHA-256 hexadecimal digest."

        if model.SourceSha256 <> Some(fingerprint.ToUpperInvariant()) then
            invalidArg "materialProfile" "The material profile targets different PMX bytes."

        let applies = text "model" (required "model" settings) = model.Name

        if not applies then
            invalidArg "materialProfile" "The studio material profile names a different model."

        let volume = shadowVolume model
        let radius = volume[3]

        let light = required "lighting" settings

        fields
            [ "direction"
              "key"
              "fill"
              "rim"
              "shadow"
              "exposure"
              "reflection"
              "sourceRadius"
              "ao"
              "bloom"
              "hairShadow" ]
            light

        let direction =
            let value = required "direction" light

            if value.ValueKind <> JsonValueKind.Array || value.GetArrayLength() <> 3 then
                invalidArg "materialProfile" "Lighting direction requires three components."

            value.EnumerateArray() |> Seq.map (scalar "direction") |> Seq.toArray

        let lighting =
            [| yield! direction
               for name in [ "key"; "fill"; "rim"; "shadow"; "exposure" ] do
                   yield required name light |> scalar name
               yield! volume
               for name in [ "reflection"; "sourceRadius" ] do
                   match light.TryGetProperty name with
                   | true, value -> yield scalar name value
                   | _ -> yield 0.f
               yield 0.f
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
        then
            invalidArg "materialProfile" "Invalid studio direction, intensity, shadow amount, exposure, or volume."

        let postNumber name minimum maximum fallback =
            match light.TryGetProperty(name: string) with
            | true, value ->
                let v = scalar name value

                if not (Single.IsFinite v) || v < minimum || v > maximum then
                    invalidArg "materialProfile" ("Invalid studio post-processing range for " + name + ".")

                v
            | _ -> fallback

        let post =
            [| postNumber "ao" 0.f 2.f 0.f
               postNumber "bloom" 0.f 3.f 0.f
               postNumber "hairShadow" 0.f 2.f 0.f
               0.f |]

        let entries = ResizeArray<MaterialSettings>()

        let materials = required "materials" settings

        let indexed = Dictionary<int, JsonElement>()

        if materials.ValueKind <> JsonValueKind.Array then
            invalidArg "materialProfile" "Materials must be an indexed array."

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
                  "normalMap"
                  "normalStrength"
                  "sdfMap"
                  "normalSmooth"
                  "selfShadow"
                  "subsurface"
                  "subsurfaceColor"
                  "sheen"
                  "sheenColor"
                  "hairSpecular"
                  "hairShift"
                  "irisDepth"
                  "outlineTint"
                  "seeThrough"
                  "anisotropy"
                  "anisotropyRotation"
                  "clearCoat"
                  "clearCoatRoughness"
                  "paintColor"
                  "paintWeight"
                  "toon" ]
                entry

            let index =
                required "index" entry
                |> StrictJson.tryInt32
                |> Option.defaultWith (fun () -> invalidArg "materialProfile" "Material index requires an integer.")

            if
                index < 0
                || index >= model.Materials.Length
                || not (indexed.TryAdd(index, entry))
            then
                invalidArg "materialProfile" "Material indices must be unique and within the model."

            if text "name" (required "name" entry) <> model.Materials[index].Name then
                invalidArg "materialProfile" "The indexed material name does not match the model."

        if indexed.Count <> model.Materials.Length then
            invalidArg "materialProfile" "The profile must describe every model material."

        for i in 0 .. model.Materials.Length - 1 do
            let entry = indexed[i]

            let role =
                match text "role" (required "role" entry) with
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
                | true, value -> scalar name value
                | _ -> fallback

            let boundedOptional name minimum maximum fallback =
                let v = optional name fallback

                if not (Single.IsFinite v) || v < minimum || v > maximum then
                    invalidArg "materialProfile" ("Invalid range for material field: " + name)

                v

            let values =
                [| optional "roughness" roughness
                   optional "metalness" metalness
                   optional "reflectance" reflectance
                   optional "wrap" wrap
                   0.f
                   optional "authoredBlend" authored
                   1.f
                   0.f |]

            if values |> Array.exists (fun x -> not (Single.IsFinite x) || x < 0.f || x > 1.f) then
                invalidArg "materialProfile" "Studio material values are outside their supported range."

            if values[0] < 0.08f then
                invalidArg "materialProfile" "Studio material requires roughness >= 0.08."

            let mutable roughness = None

            match entry.TryGetProperty "roughnessMap" with
            | true, map ->
                let image = resolveProfileImage imageCache budget path "roughnessMap" map

                let samples =
                    Array.init (image.Width * image.Height) (fun j -> image[j % image.Width, j / image.Width].R)

                roughness <-
                    Some
                        { Width = image.Width
                          Height = image.Height
                          Samples = samples }
            | _ -> ()

            let normalMap =
                match entry.TryGetProperty "normalMap" with
                | true, map -> Some(resolveProfileImage imageCache budget path "normalMap" map)
                | _ -> None

            let mutable sdfMap = None

            match entry.TryGetProperty "sdfMap" with
            | true, map ->
                let image = resolveProfileImage imageCache budget path "sdfMap" map

                let samples =
                    Array.init (image.Width * image.Height) (fun j -> image[j % image.Width, j / image.Width].R)

                sdfMap <-
                    Some
                        { Width = image.Width
                          Height = image.Height
                          Samples = samples }
            | _ -> ()

            let paint =
                match entry.TryGetProperty "paintColor" with
                | true, color ->
                    let values = srgbTriple "paintColor" color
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
                    fields [ "shadeColor"; "shift"; "softness"; "weight" ] band
                    let color = srgbTriple "Toon shadeColor" (required "shadeColor" band)

                    let parameter name fallback =
                        match band.TryGetProperty(name: string) with
                        | true, value -> scalar name value
                        | _ -> fallback

                    let values =
                        [| yield! color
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

            let defaultNormalSmooth, defaultSubsurface, defaultSheen, defaultHairSpec, defaultIris, defaultOutlineTint =
                match role with
                | Role.Face -> 0.88f, 0.32f, 0.f, 0.f, 0.f, 0.65f
                | Role.Skin -> 0.f, 0.28f, 0.f, 0.f, 0.f, 0.60f
                | Role.Hair -> 0.f, 0.f, 0.f, 0.78f, 0.f, 0.55f
                | Role.Eye -> 0.f, 0.f, 0.f, 0.f, 0.24f, 0.35f
                | Role.Cloth -> 0.f, 0.f, 0.22f, 0.f, 0.f, 0.50f
                | Role.Metal
                | Role.Generic -> 0.f, 0.f, 0.f, 0.f, 0.f, 0.f

            let sssColor =
                match entry.TryGetProperty "subsurfaceColor" with
                | true, c -> srgbTriple "subsurfaceColor" c
                | _ -> [| 0.94f; 0.30f; 0.24f |]

            let sheenColor =
                match entry.TryGetProperty "sheenColor" with
                | true, c -> srgbTriple "sheenColor" c
                | _ -> [| 0.92f; 0.94f; 1.0f |]

            let normalStrength =
                if normalMap.IsSome then
                    boundedOptional "normalStrength" 0.f 2.f 1.f
                else
                    match entry.TryGetProperty "normalStrength" with
                    | true, _ -> invalidArg "materialProfile" "normalStrength requires normalMap."
                    | _ -> 0.f

            let seeThrough =
                match entry.TryGetProperty "seeThrough" with
                | true, value ->
                    match value.ValueKind with
                    | JsonValueKind.True -> 0.28f
                    | JsonValueKind.False -> 0.f
                    | JsonValueKind.Number ->
                        let v = scalar "seeThrough" value

                        if not (Single.IsFinite v) || v < 0.f || v > 1.f then
                            invalidArg "materialProfile" "Invalid range for material field: seeThrough"

                        v
                    | _ -> invalidArg "materialProfile" "seeThrough requires a boolean or number between zero and one."
                | _ -> 0.f

            let anime =
                [| boundedOptional "normalSmooth" 0.f 1.f defaultNormalSmooth
                   boundedOptional "selfShadow" 0.f 1.f 1.f
                   boundedOptional "outlineTint" 0.f 1.f defaultOutlineTint
                   boundedOptional "irisDepth" 0.f 0.5f defaultIris
                   boundedOptional "subsurface" 0.f 1.f defaultSubsurface
                   sssColor[0]
                   sssColor[1]
                   sssColor[2]
                   boundedOptional "sheen" 0.f 1.f defaultSheen
                   sheenColor[0]
                   sheenColor[1]
                   sheenColor[2]
                   boundedOptional "hairSpecular" 0.f 2.f defaultHairSpec
                   boundedOptional "hairShift" -1.f 1.f 0.12f
                   normalStrength
                   float32 (roleCode role) |]

            entries.Add
                { Index = i
                  Role = role
                  SeeThrough = seeThrough
                  Surface = values
                  Layers = layers
                  Toon = toon
                  Anime = anime
                  Roughness = roughness
                  Normal = normalMap
                  Sdf = sdfMap }

        { Lighting = lighting
          Post = post
          Materials = entries.ToArray() }

    /// Deterministic rig, morph, rigid-body, 3D head-space geometry, and sampled chromaticity optical inference
    /// for unprofiled humanoid PMX assets in Studio mode (no material-name string heuristics).
    let private inferTopologicalStudio (model: Model) headIdx =
        let boneCount = model.Bones.Length
        let headPos = model.Bones[headIdx].Position

        let findBone name =
            model.Bones
            |> Array.tryFindIndex (fun b -> b.Name = name)
            |> Option.defaultValue -1

        let leftEye = findBone "左目"
        let rightEye = findBone "右目"
        let bothEyes = findBone "両目"

        let eyeCenter =
            if leftEye >= 0 && rightEye >= 0 then
                (model.Bones[leftEye].Position + model.Bones[rightEye].Position) * 0.5f
            elif bothEyes >= 0 then
                model.Bones[bothEyes].Position
            else
                headPos + Vector3(0.f, model.Height * 0.052f, -model.Height * 0.035f)

        let headSize = max (model.Height * 0.10f) ((eyeCenter.Y - headPos.Y) * 2.4f)

        let isAncestor anc candidate =
            if anc < 0 || candidate < 0 || candidate >= boneCount then
                false
            else
                let mutable p = model.Bones[candidate].Parent
                let mutable steps = 0
                let mutable hit = false

                while p >= 0 && p < boneCount && steps <= boneCount && not hit do
                    if p = anc then
                        hit <- true
                    else
                        p <- model.Bones[p].Parent
                        steps <- steps + 1

                hit

        let coreSkeletonNames =
            set
                [ "全ての親"
                  "センター"
                  "グルーブ"
                  "腰"
                  "下半身"
                  "上半身"
                  "上半身2"
                  "首"
                  "頭"
                  "左肩"
                  "右肩"
                  "左腕"
                  "右腕"
                  "左ひじ"
                  "右ひじ"
                  "左手首"
                  "右手首"
                  "左足"
                  "右足"
                  "左ひざ"
                  "右ひざ"
                  "左足首"
                  "右足首" ]

        let hasDirectDynamicBody = Array.zeroCreate<bool> boneCount

        for rb in model.RigidBodies do
            if
                (rb.Mode = 1uy || rb.Mode = 2uy)
                && rb.Bone >= 0
                && rb.Bone < boneCount
                && not (coreSkeletonNames.Contains model.Bones[rb.Bone].Name)
            then
                hasDirectDynamicBody[rb.Bone] <- true

        let isEyeBone =
            Array.init boneCount (fun b ->
                b = leftEye
                || b = rightEye
                || b = bothEyes
                || isAncestor leftEye b
                || isAncestor rightEye b
                || isAncestor bothEyes b)

        let isHeadBone = Array.init boneCount (fun b -> b = headIdx || isAncestor headIdx b)

        let isDynamicSubtree =
            Array.init boneCount (fun b ->
                let mutable cur = b
                let mutable steps = 0
                let mutable dyn = false

                while cur >= 0 && cur < boneCount && cur <> headIdx && steps <= boneCount && not dyn do
                    if hasDirectDynamicBody[cur] then
                        dyn <- true
                    else
                        cur <- model.Bones[cur].Parent
                        steps <- steps + 1

                dyn)

        let isHeadSpringBone =
            Array.init boneCount (fun b -> isHeadBone[b] && b <> headIdx && not isEyeBone[b] && isDynamicSubtree[b])

        let isBodySpringBone =
            Array.init boneCount (fun b -> not isHeadBone[b] && isDynamicSubtree[b])

        let isUpperFaceMorphVertex = Array.zeroCreate<bool> model.Vertices.Length

        for m in model.Morphs do
            if m.Offsets.Length > 0 then
                let mutable minY = Single.PositiveInfinity
                let mutable maxY = Single.NegativeInfinity
                let mutable sumZ = 0.f
                let mutable moved = 0

                for vIdx, delta in m.Offsets do
                    if vIdx >= 0 && vIdx < model.Vertices.Length && delta.LengthSquared() > 1e-7f then
                        let p = model.Vertices[vIdx].Position
                        minY <- min minY p.Y
                        maxY <- max maxY p.Y
                        sumZ <- sumZ + p.Z
                        moved <- moved + 1

                if
                    moved > 0
                    && (maxY - minY) < headSize * 0.45f
                    && minY >= headPos.Y - headSize * 0.12f
                    && maxY <= eyeCenter.Y + headSize * 0.38f
                    && (sumZ / float32 moved) <= headPos.Z + headSize * 0.08f
                then
                    for vIdx, delta in m.Offsets do
                        if vIdx >= 0 && vIdx < model.Vertices.Length && delta.LengthSquared() > 1e-7f then
                            let y = model.Vertices[vIdx].Position.Y

                            if y >= eyeCenter.Y - headSize * 0.14f && y <= eyeCenter.Y + headSize * 0.35f then
                                isUpperFaceMorphVertex[vIdx] <- true

        let wrapUv (u: float32) =
            if not (Single.IsFinite u) then
                0.5f
            else
                let f = u - MathF.Floor u
                if f < 0.f then f + 1.f else f

        let makeEntry
            index
            role
            seeThrough
            roughness
            metalness
            reflectance
            wrap
            authoredBlend
            anisotropy
            coat
            normalSmooth
            selfShadow
            outlineTint
            irisDepth
            subsurface
            sheen
            hairSpec
            hairShift
            (toon: float32 array)
            =
            { Index = index
              Role = role
              SeeThrough = seeThrough
              Surface = [| roughness; metalness; reflectance; wrap; 0.f; authoredBlend; 1.f; 0.f |]
              Layers = [| anisotropy; 0.f; coat; 0.2f; 0.f; 0.f; 0.f; 0.f |]
              // An authored PMX Toon texture owns the diffuse ramp; inferred bands only cover untextured materials.
              Toon =
                if model.Materials[index].ToonTexture >= 0 then
                    Array.zeroCreate 8
                else
                    toon
              Anime =
                [| normalSmooth
                   selfShadow
                   outlineTint
                   irisDepth
                   subsurface
                   0.94f
                   0.30f
                   0.24f
                   sheen
                   0.92f
                   0.94f
                   1.0f
                   hairSpec
                   hairShift
                   0.f
                   float32 (roleCode role) |]
              Roughness = None
              Normal = None
              Sdf = None }

        let materials =
            Array.init model.Materials.Length (fun i ->
                let mat = model.Materials[i]

                if mat.Count <= 0 then
                    makeEntry
                        i
                        Role.Generic
                        0.f
                        0.5f
                        0.f
                        0.04f
                        0.f
                        0.25f
                        0.f
                        0.f
                        0.f
                        1.f
                        0.5f
                        0.f
                        0.f
                        0.f
                        0.f
                        0.12f
                        (Array.zeroCreate 8)
                else
                    let stride = max 1 (mat.Count / 768)
                    let mutable minP = Vector3(Single.PositiveInfinity)
                    let mutable maxP = Vector3(Single.NegativeInfinity)
                    let mutable sumP = Vector3.Zero
                    let mutable eyeW = 0.f
                    let mutable headSprW = 0.f
                    let mutable headRigW = 0.f
                    let mutable bodySprW = 0.f
                    let mutable upperMorphHits = 0
                    let mutable sumR = 0.f
                    let mutable sumG = 0.f
                    let mutable sumB = 0.f
                    let mutable sumA = 0.f
                    let mutable n = 0

                    let texOpt =
                        if mat.Texture >= 0 && mat.Texture < model.Textures.Length then
                            Some model.Textures[mat.Texture]
                        else
                            None

                    let mutable k = mat.First
                    let limit = min model.Indices.Length (mat.First + mat.Count)

                    while k < limit do
                        let vIdx = model.Indices[k]

                        if vIdx >= 0 && vIdx < model.Vertices.Length then
                            let v = model.Vertices[vIdx]
                            minP <- Vector3.Min(minP, v.Position)
                            maxP <- Vector3.Max(maxP, v.Position)
                            sumP <- sumP + v.Position

                            if isUpperFaceMorphVertex[vIdx] then
                                upperMorphHits <- upperMorphHits + 1

                            for bSlot in 0 .. v.Bones.Length - 1 do
                                let b = v.Bones[bSlot]
                                let w = v.Weights[bSlot]

                                if b >= 0 && b < boneCount && w > 0.f then
                                    if isEyeBone[b] then
                                        eyeW <- eyeW + w
                                    elif isHeadSpringBone[b] then
                                        headSprW <- headSprW + w
                                    elif isHeadBone[b] then
                                        headRigW <- headRigW + w
                                    elif isBodySpringBone[b] then
                                        bodySprW <- bodySprW + w

                            let tr, tg, tb, ta =
                                match texOpt with
                                | Some tex when tex.Width > 0 && tex.Height > 0 ->
                                    let tx = min (tex.Width - 1) (int (wrapUv v.UV.X * float32 tex.Width))
                                    let ty = min (tex.Height - 1) (int (wrapUv v.UV.Y * float32 tex.Height))
                                    let px = tex.Pixels[ty * tex.Width + tx]

                                    float32 px.R / 255.f,
                                    float32 px.G / 255.f,
                                    float32 px.B / 255.f,
                                    float32 px.A / 255.f
                                | _ -> 1.f, 1.f, 1.f, 1.f

                            let effA = Math.Clamp(ta * mat.Diffuse.W, 0.f, 1.f)
                            sumR <- sumR + Math.Clamp(tr * mat.Diffuse.X, 0.f, 1.f)
                            sumG <- sumG + Math.Clamp(tg * mat.Diffuse.Y, 0.f, 1.f)
                            sumB <- sumB + Math.Clamp(tb * mat.Diffuse.Z, 0.f, 1.f)
                            sumA <- sumA + effA
                            n <- n + 1

                        k <- k + stride

                    let invN = 1.f / float32 (max 1 n)
                    let span = maxP - minP
                    let center = sumP * invN
                    let eyeShare = eyeW * invN
                    let headSprShare = headSprW * invN
                    let headRigShare = headRigW * invN
                    let bodySprShare = bodySprW * invN
                    let headTotal = eyeShare + headSprShare + headRigShare
                    let avgR = sumR * invN
                    let avgG = sumG * invN
                    let avgB = sumB * invN
                    let avgA = sumA * invN
                    let avgLuma = 0.2126f * avgR + 0.7152f * avgG + 0.0722f * avgB
                    let maxC = max avgR (max avgG avgB)
                    let minC = min avgR (min avgG avgB)
                    let avgSat = (maxC - minC) / max 0.01f maxC

                    let bodyRigShare = max 0.f (1.f - headTotal - bodySprShare)

                    let isWarmSkinTone =
                        avgR >= avgG * 0.99f
                        && avgG >= avgB * 0.85f
                        && (avgR - avgB) > 0.012f
                        && avgLuma > 0.42f
                        && avgSat < 0.45f

                    let isMergedFaceBodySkin =
                        headRigShare >= 0.04f
                        && bodyRigShare >= 0.10f
                        && bodySprShare < 0.08f
                        && headSprShare < 0.08f
                        && maxP.Y > eyeCenter.Y - headSize * 0.15f
                        && minP.Y < headPos.Y - headSize * 0.65f
                        && avgLuma > 0.45f
                        && avgR >= avgB * 0.98f
                        && avgSat < 0.45f

                    let isTranslucentDecal = avgA < 0.90f

                    let isEyeMesh =
                        eyeShare >= 0.22f
                        || (headRigShare >= 0.50f
                            && not mat.EdgeEnabled
                            && span.Y < headSize * 0.26f
                            && span.X < headSize * 0.65f
                            && abs (center.Y - eyeCenter.Y) < headSize * 0.13f
                            && center.Z < headPos.Z - headSize * 0.03f
                            && avgLuma >= 0.24f
                            && upperMorphHits * 3 <= n)

                    let isHairMesh =
                        not isEyeMesh
                        && (headSprShare >= 0.18f
                            || (headTotal >= 0.45f
                                && (maxP.Y > eyeCenter.Y + headSize * 0.26f
                                    || span.Z > headSize * 0.52f
                                    || center.Z > headPos.Z + headSize * 0.08f)
                                && not (
                                    isWarmSkinTone
                                    && span.Z <= headSize * 0.62f
                                    && maxP.Y <= eyeCenter.Y + headSize * 0.36f
                                )))

                    let isBrowOrLash =
                        not isEyeMesh
                        && not isHairMesh
                        && headRigShare >= 0.50f
                        && span.Y < headSize * 0.32f
                        && span.Z < headSize * 0.38f
                        && minP.Y >= eyeCenter.Y - headSize * 0.13f
                        && maxP.Y <= eyeCenter.Y + headSize * 0.34f
                        && center.Z <= headPos.Z
                        && not isWarmSkinTone
                        && not (isTranslucentDecal && avgR > avgB * 1.35f && avgLuma > 0.35f)
                        && (upperMorphHits * 12 >= n || avgLuma < 0.34f)

                    let isFaceRegion =
                        not isEyeMesh
                        && not isHairMesh
                        && not isBrowOrLash
                        && headRigShare >= 0.50f
                        && center.Z <= headPos.Z + headSize * 0.12f
                        && (isWarmSkinTone
                            || span.Y >= headSize * 0.32f
                            || center.Y < eyeCenter.Y - headSize * 0.06f)

                    let isMetalMesh =
                        not isEyeMesh
                        && not isHairMesh
                        && not isBrowOrLash
                        && not isFaceRegion
                        && not isWarmSkinTone
                        && bodySprShare < 0.15f
                        && headSprShare < 0.15f
                        && ((mat.Shininess >= 38.f && mat.Specular.LengthSquared() >= 0.06f)
                            || (mat.SphereMode = 2 && avgSat < 0.24f && avgLuma < 0.42f))

                    let isBodySkin =
                        not isEyeMesh
                        && not isHairMesh
                        && not isBrowOrLash
                        && not isFaceRegion
                        && not isMetalMesh
                        && not isTranslucentDecal
                        && (isMergedFaceBodySkin
                            || (bodySprShare < 0.08f && headSprShare < 0.08f && isWarmSkinTone))

                    if isEyeMesh then
                        let isIris =
                            eyeShare >= 0.22f
                            && mat.Count >= 36
                            && not isTranslucentDecal
                            && (avgSat > 0.12f || avgLuma < 0.72f)

                        let blend = if isTranslucentDecal then 0.82f else 0.58f
                        let iris = if isIris then 0.26f else 0.f

                        makeEntry
                            i
                            Role.Eye
                            0.f
                            0.14f
                            0.f
                            0.04f
                            0.f
                            blend
                            0.f
                            0.55f
                            0.f
                            0.05f
                            0.35f
                            iris
                            0.f
                            0.f
                            0.f
                            0.12f
                            (Array.zeroCreate 8)
                    elif isHairMesh then
                        let hairToon = [| 0.72f; 0.70f; 0.82f; 0.52f; 0.04f; 0.22f; 0.f; 0.f |]

                        makeEntry
                            i
                            Role.Hair
                            0.f
                            0.38f
                            0.f
                            0.04f
                            0.f
                            0.14f
                            0.65f
                            0.22f
                            0.f
                            0.72f
                            0.62f
                            0.f
                            0.f
                            0.f
                            0.88f
                            0.13f
                            hairToon
                    elif isBrowOrLash then
                        makeEntry
                            i
                            Role.Generic
                            0.28f
                            0.48f
                            0.f
                            0.03f
                            0.f
                            0.45f
                            0.f
                            0.f
                            0.f
                            0.10f
                            0.55f
                            0.f
                            0.f
                            0.f
                            0.f
                            0.12f
                            (Array.zeroCreate 8)
                    elif isFaceRegion then
                        if isTranslucentDecal then
                            makeEntry
                                i
                                Role.Generic
                                0.f
                                0.65f
                                0.f
                                0.02f
                                0.15f
                                0.78f
                                0.f
                                0.f
                                0.f
                                0.f
                                0.50f
                                0.f
                                0.f
                                0.f
                                0.f
                                0.12f
                                (Array.zeroCreate 8)
                        elif not isWarmSkinTone && span.Y < headSize * 0.28f && center.Y < eyeCenter.Y then
                            makeEntry
                                i
                                Role.Generic
                                0.f
                                0.48f
                                0.f
                                0.03f
                                0.15f
                                0.55f
                                0.f
                                0.f
                                0.f
                                0.f
                                0.50f
                                0.f
                                0.f
                                0.f
                                0.f
                                0.12f
                                (Array.zeroCreate 8)
                        else
                            let faceToon = [| 0.88f; 0.70f; 0.72f; 0.88f; 0.02f; 0.15f; 0.f; 0.f |]

                            makeEntry
                                i
                                Role.Face
                                0.f
                                0.54f
                                0.f
                                0.03f
                                0.22f
                                0.14f
                                0.f
                                0.f
                                0.90f
                                0.08f
                                0.74f
                                0.f
                                0.36f
                                0.f
                                0.f
                                0.12f
                                faceToon
                    elif isMetalMesh then
                        makeEntry
                            i
                            Role.Metal
                            0.f
                            0.24f
                            0.88f
                            0.06f
                            0.f
                            0.18f
                            0.f
                            0.35f
                            0.f
                            0.80f
                            0.45f
                            0.f
                            0.f
                            0.f
                            0.f
                            0.12f
                            (Array.zeroCreate 8)
                    elif isBodySkin then
                        let skinToon = [| 0.87f; 0.69f; 0.71f; 0.76f; 0.02f; 0.18f; 0.f; 0.f |]

                        makeEntry
                            i
                            Role.Skin
                            0.f
                            0.54f
                            0.f
                            0.03f
                            0.22f
                            0.14f
                            0.f
                            0.f
                            0.f
                            0.65f
                            0.70f
                            0.f
                            0.32f
                            0.f
                            0.f
                            0.12f
                            skinToon
                    else
                        let clothRough =
                            if mat.SphereMode > 0 || mat.Shininess >= 20.f then
                                0.48f
                            else
                                0.68f

                        let clothBlend = if isTranslucentDecal then 0.55f else 0.16f
                        let clothCoat = if mat.SphereMode > 0 then 0.24f else 0.08f
                        let clothShadow = if isTranslucentDecal then 0.25f else 0.78f

                        let clothToon =
                            if isTranslucentDecal then
                                Array.zeroCreate 8
                            else
                                [| 0.74f; 0.74f; 0.85f; 0.56f; 0.02f; 0.20f; 0.f; 0.f |]

                        makeEntry
                            i
                            Role.Cloth
                            0.f
                            clothRough
                            0.f
                            0.035f
                            0.08f
                            clothBlend
                            0.f
                            clothCoat
                            0.f
                            clothShadow
                            0.62f
                            0.f
                            0.f
                            0.34f
                            0.f
                            0.12f
                            clothToon)

        { Lighting =
            Array.concat
                [ [| -0.34f; 0.44f; -0.83f; 1.16f; 0.36f; 0.20f; 0.62f; 1.02f |]
                  shadowVolume model
                  [| 0.72f; 0.12f; 0.f; 0.f |] ]
          Post = [| 0.42f; 0.20f; 0.52f; 0.f |]
          Materials = materials }

    let private readProfile (model: Model) (materialProfile: string option) : Settings =
        let budget = Model.textureBudget model

        match materialProfile with
        | Some path -> loadProfile budget model path
        | None ->
            let headIdx =
                model.Bones
                |> Array.tryFindIndex (fun b -> b.Name = "頭")
                |> Option.defaultValue -1

            let hasTorso =
                model.Bones
                |> Array.exists (fun b -> b.Name = "上半身" || b.Name = "首" || b.Name = "下半身")

            if headIdx >= 0 && hasTorso && model.Materials.Length >= 3 then
                inferTopologicalStudio model headIdx
            else
                // Synthetic and non-humanoid fixtures use baseline studio lighting without per-part role overrides.
                { Lighting =
                    Array.concat
                        [ [| -0.35f; 0.45f; -0.82f; 1.2f; 0.34f; 0.14f; 0.6f; 1.f |]
                          shadowVolume model
                          [| 0.32f; 0.055f; 0.f; 0.f |] ]
                  Post = [| 0.32f; 0.14f; 0.35f; 0.f |]
                  Materials = [||] }


    let tryLoad model materialProfile =
        try
            Ok(readProfile model materialProfile)
        with :? ArgumentException as failure ->
            Error failure.Message

    let load model materialProfile =
        tryLoad model materialProfile
        |> Result.defaultWith (invalidArg "materialProfile")
