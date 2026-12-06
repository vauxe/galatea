namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text.Json
open System.Collections.Generic
open Galatea.App.Common

/// Loaded CPU assets; no GPU calls or terminal types.
module MaterialProfile =
    open ResultWorkflow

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

    type private RoleDefaults =
        {
            Role: Role
            SeeThrough: float32
            Roughness: float32
            Metalness: float32
            Reflectance: float32
            Wrap: float32
            AuthoredBlend: float32
            Anisotropy: float32
            Coat: float32
            NormalSmooth: float32
            SelfShadow: float32
            OutlineTint: float32
            IrisDepth: float32
            Subsurface: float32
            Sheen: float32
            HairSpec: float32
            HairShift: float32
            Toon: float32 array
        }

    let private roleDefaults role =
        let baseline =
            {
                Role = role
                SeeThrough = 0.f
                Roughness = 0.5f
                Metalness = 0.f
                Reflectance = 0.04f
                Wrap = 0.f
                AuthoredBlend = 0.25f
                Anisotropy = 0.f
                Coat = 0.f
                NormalSmooth = 0.f
                SelfShadow = 1.f
                OutlineTint = 0.f
                IrisDepth = 0.f
                Subsurface = 0.f
                Sheen = 0.f
                HairSpec = 0.f
                HairShift = 0.12f
                Toon = Array.zeroCreate 8
            }

        match role with
        | Role.Face ->
            { baseline with
                Roughness = 0.55f
                Reflectance = 0.03f
                Wrap = 0.2f
                AuthoredBlend = 0.15f
                NormalSmooth = 0.88f
                Subsurface = 0.32f
                OutlineTint = 0.65f
            }
        | Role.Skin ->
            { baseline with
                Roughness = 0.55f
                Reflectance = 0.03f
                Wrap = 0.2f
                AuthoredBlend = 0.15f
                Subsurface = 0.28f
                OutlineTint = 0.60f
            }
        | Role.Eye ->
            { baseline with
                Roughness = 0.2f
                AuthoredBlend = 0.65f
                Coat = 0.5f
                IrisDepth = 0.24f
                OutlineTint = 0.35f
            }
        | Role.Hair ->
            { baseline with
                Roughness = 0.4f
                AuthoredBlend = 0.1f
                Anisotropy = 0.6f
                Coat = 0.2f
                HairSpec = 0.78f
                OutlineTint = 0.55f
            }
        | Role.Cloth ->
            { baseline with
                Roughness = 0.72f
                Reflectance = 0.035f
                AuthoredBlend = 0.1f
                Sheen = 0.22f
                OutlineTint = 0.50f
            }
        | Role.Metal ->
            { baseline with
                Roughness = 0.3f
                Metalness = 1.f
                AuthoredBlend = 0.f
            }
        | Role.Generic -> baseline

    type RoughnessMap =
        {
            Width: int
            Height: int
            Samples: byte array
        }

    type MaterialSettings =
        {
            Index: int
            Role: Role
            SeeThrough: float32
            Surface: float32 array
            Layers: float32 array
            Toon: float32 array
            Anime: float32 array
            Roughness: RoughnessMap option
            Normal: TextureImage option
            Sdf: RoughnessMap option
        }

    type Settings =
        {
            Lighting: float32 array
            Post: float32 array
            Materials: MaterialSettings array
        }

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

    let private scalar name value =
        StrictJson.trySingle value |> ofOption ("Expected a number for " + name + ".")

    let private triple name detail (element: JsonElement) =
        result {
            do! check (element.ValueKind = JsonValueKind.Array && element.GetArrayLength() = 3) detail
            let! x = scalar name element[0]
            let! y = scalar name element[1]
            let! z = scalar name element[2]
            return [| x; y; z |]
        }

    let private between minimum maximum value =
        Single.IsFinite value && value >= minimum && value <= maximum

    let private srgbTriple name element =
        result {
            let! values = triple name (name + " requires three sRGB components.") element
            do! check (Array.forall (between 0.f 1.f) values) (name + " components must be between zero and one.")
            return values
        }

    let private text name element =
        StrictJson.text element |> ofOption (name + " requires a string.")

    let private property (name: string) (element: JsonElement) =
        match element.TryGetProperty name with
        | true, value -> Some value
        | false, _ -> None

    let private required name element =
        property name element |> ofOption ("Missing material profile field: " + name)

    let private fields allowed (element: JsonElement) =
        result {
            do! check (element.ValueKind = JsonValueKind.Object) "Expected a material profile object."

            for field in element.EnumerateObject() do
                do! check (List.contains field.Name allowed) ("Unknown material profile field: " + field.Name)
        }

    let private optionalScalar element name fallback =
        match property name element with
        | Some value -> scalar name value
        | None -> Ok fallback

    let private resolveProfileImage
        (cache: Dictionary<string, TextureImage>)
        (budget: TextureBudget)
        (directory: string)
        fieldName
        element
        =
        result {
            let! file = text fieldName element
            do! check (not (String.IsNullOrWhiteSpace file)) (fieldName + " requires a nonempty image path.")
            let mapPath = Path.GetFullPath(file, directory)

            match cache.TryGetValue mapPath with
            | true, existing -> return existing
            | false, _ ->
                let! loaded =
                    TextureImage.tryLoad budget 4096 mapPath
                    |> Result.mapError (fun error -> fieldName + ": " + error)

                cache.Add(mapPath, loaded)
                return loaded
        }

    let private loadLighting model settings =
        result {
            let! light = required "lighting" settings

            do!
                fields
                    [
                        "direction"
                        "key"
                        "fill"
                        "rim"
                        "shadow"
                        "exposure"
                        "reflection"
                        "sourceRadius"
                        "ao"
                        "bloom"
                        "hairShadow"
                    ]
                    light

            let! directionValue = required "direction" light

            let! direction =
                triple "direction" "Lighting direction requires three components." directionValue

            let volume = shadowVolume model
            let radius = volume[3]

            let! intensities =
                [ "key"; "fill"; "rim"; "shadow"; "exposure" ]
                |> traverse (fun name -> required name light |> Result.bind (scalar name))

            let! reflection = optionalScalar light "reflection" 0.f
            let! sourceRadius = optionalScalar light "sourceRadius" 0.f

            let lighting =
                [|
                    yield! direction
                    yield! intensities
                    yield! volume
                    reflection
                    sourceRadius
                    0.f
                    0.f
                |]

            do!
                check
                    (Array.forall (between -100000.f 100000.f) lighting)
                    "Studio lighting requires finite bounded values."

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
                return! Error "Invalid studio direction, intensity, shadow amount, exposure, or volume."

            let postNumber name minimum maximum =
                result {
                    let! value = optionalScalar light name 0.f
                    do! check (between minimum maximum value) ("Invalid studio post-processing range for " + name + ".")
                    return value
                }

            let! ao = postNumber "ao" 0.f 2.f
            let! bloom = postNumber "bloom" 0.f 3.f
            let! hairShadow = postNumber "hairShadow" 0.f 2.f
            return lighting, [| ao; bloom; hairShadow; 0.f |]
        }

    let private materialEntries (model: Model) settings =
        result {
            let! materials = required "materials" settings
            do! check (materials.ValueKind = JsonValueKind.Array) "Materials must be an indexed array."
            let indexed = Dictionary<int, JsonElement>()

            for entry in materials.EnumerateArray() do
                do!
                    fields
                        [
                            "index"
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
                            "toon"
                        ]
                        entry

                let! index = required "index" entry

                let! index =
                    StrictJson.tryInt32 index |> ofOption "Material index requires an integer."

                do!
                    check
                        (index >= 0 && index < model.Materials.Length && indexed.TryAdd(index, entry))
                        "Material indices must be unique and within the model."

                let! name = required "name" entry |> Result.bind (text "name")
                do! check (name = model.Materials[index].Name) "The indexed material name does not match the model."

            do! check (indexed.Count = model.Materials.Length) "The profile must describe every model material."
            return indexed
        }

    let private loadMaterial image i entry =
        result {
            let! roleName = required "role" entry |> Result.bind (text "role")

            let! role =
                match roleName with
                | "generic" -> Ok Role.Generic
                | "face" -> Ok Role.Face
                | "skin" -> Ok Role.Skin
                | "eye" -> Ok Role.Eye
                | "hair" -> Ok Role.Hair
                | "cloth" -> Ok Role.Cloth
                | "metal" -> Ok Role.Metal
                | _ -> Error "Unknown material role."

            let defaults = roleDefaults role
            let optional name fallback = optionalScalar entry name fallback

            let bounded name minimum maximum fallback =
                result {
                    let! value = optional name fallback
                    do! check (between minimum maximum value) ("Invalid range for material field: " + name)
                    return value
                }

            let! roughness = optional "roughness" defaults.Roughness
            let! metalness = optional "metalness" defaults.Metalness
            let! reflectance = optional "reflectance" defaults.Reflectance
            let! wrap = optional "wrap" defaults.Wrap
            let! authoredBlend = optional "authoredBlend" defaults.AuthoredBlend

            let surface =
                [| roughness; metalness; reflectance; wrap; 0.f; authoredBlend; 1.f; 0.f |]

            do!
                check
                    (Array.forall (between 0.f 1.f) surface)
                    "Studio material values are outside their supported range."

            do! check (roughness >= 0.08f) "Studio material requires roughness >= 0.08."

            let optionalImage name =
                property name entry |> traverseOption (image name)

            let grayscale (image: TextureImage) =
                {
                    Width = image.Width
                    Height = image.Height
                    Samples = Array.init image.PixelCount (fun j -> image.Pixels[j].R)
                }

            let! roughnessMap = optionalImage "roughnessMap"
            let roughnessMap = Option.map grayscale roughnessMap
            let! normalMap = optionalImage "normalMap"
            let! sdfMap = optionalImage "sdfMap"
            let sdfMap = Option.map grayscale sdfMap

            let paint =
                result {
                    match property "paintColor" entry with
                    | Some color ->
                        let! values = srgbTriple "paintColor" color
                        let! weight = optional "paintWeight" 1.f
                        do! check (between 0.f 1.f weight) "Paint components and weight must be between zero and one."
                        return Array.append values [| weight |]
                    | None ->
                        do! check (property "paintWeight" entry |> Option.isNone) "paintWeight requires paintColor."
                        return Array.zeroCreate 4
                }

            let toon =
                result {
                    match property "toon" entry with
                    | Some band ->
                        do! fields [ "shadeColor"; "shift"; "softness"; "weight" ] band
                        let! color = required "shadeColor" band |> Result.bind (srgbTriple "Toon shadeColor")
                        let! weight = optionalScalar band "weight" 1.f
                        let! shift = optionalScalar band "shift" 0.f
                        let! softness = optionalScalar band "softness" 0.2f

                        do!
                            check
                                (between 0.f 1.f weight && between -1.f 1.f shift && between 0.f 1.f softness)
                                "Invalid Toon shade color, weight, shift, or softness."

                        return [| yield! color; weight; shift; softness; 0.f; 0.f |]
                    | None -> return Array.zeroCreate 8
                }

            let! paint = paint
            let! toon = toon
            let! anisotropy = optional "anisotropy" defaults.Anisotropy
            let! rotation = optional "anisotropyRotation" 0.f
            let! coat = optional "clearCoat" defaults.Coat
            let! coatRoughness = optional "clearCoatRoughness" 0.2f
            let layers = [| anisotropy; rotation; coat; coatRoughness; yield! paint |]
            do! check (Array.forall Single.IsFinite layers) "Optical-layer values must be finite."

            if
                layers[0] < 0.f
                || layers[0] > 0.9f
                || abs layers[1] > 6.283186f
                || layers[2] < 0.f
                || layers[2] > 1.f
                || layers[3] < 0.08f
                || layers[3] > 1.f
            then
                return! Error "Invalid anisotropy or coat settings."

            let optionalColor name fallback =
                match property name entry with
                | Some color -> srgbTriple name color
                | None -> Ok fallback

            let! sssColor = optionalColor "subsurfaceColor" [| 0.94f; 0.30f; 0.24f |]
            let! sheenColor = optionalColor "sheenColor" [| 0.92f; 0.94f; 1.0f |]

            let! normalStrength =
                match normalMap, property "normalStrength" entry with
                | Some _, _ -> bounded "normalStrength" 0.f 2.f 1.f
                | None, Some _ -> Error "normalStrength requires normalMap."
                | None, None -> Ok 0.f

            let! seeThrough =
                match property "seeThrough" entry with
                | Some value ->
                    match value.ValueKind with
                    | JsonValueKind.True -> Ok 0.28f
                    | JsonValueKind.False -> Ok 0.f
                    | JsonValueKind.Number -> bounded "seeThrough" 0.f 1.f 0.f
                    | _ -> Error "seeThrough requires a boolean or number between zero and one."
                | None -> Ok 0.f

            let! normalSmooth = bounded "normalSmooth" 0.f 1.f defaults.NormalSmooth
            let! selfShadow = bounded "selfShadow" 0.f 1.f defaults.SelfShadow
            let! outlineTint = bounded "outlineTint" 0.f 1.f defaults.OutlineTint
            let! irisDepth = bounded "irisDepth" 0.f 0.5f defaults.IrisDepth
            let! subsurface = bounded "subsurface" 0.f 1.f defaults.Subsurface
            let! sheen = bounded "sheen" 0.f 1.f defaults.Sheen
            let! hairSpecular = bounded "hairSpecular" 0.f 2.f defaults.HairSpec
            let! hairShift = bounded "hairShift" -1.f 1.f defaults.HairShift

            return
                {
                    Index = i
                    Role = role
                    SeeThrough = seeThrough
                    Surface = surface
                    Layers = layers
                    Toon = toon
                    Anime =
                        [|
                            normalSmooth
                            selfShadow
                            outlineTint
                            irisDepth
                            subsurface
                            yield! sssColor
                            sheen
                            yield! sheenColor
                            hairSpecular
                            hairShift
                            normalStrength
                            float32 (roleCode role)
                        |]
                    Roughness = roughnessMap
                    Normal = normalMap
                    Sdf = sdfMap
                }
        }

    let private loadProfile (model: Model) path =
        result {
            let! json =
                BoundedIO.tryReadUtf8File (1024 * 1024) "Material profile" path
                |> Result.mapError _.Message

            let! settings = StrictJson.parseObject "Material profile" json
            do! fields [ "model"; "modelSha256"; "lighting"; "materials" ] settings

            let! fingerprint =
                required "modelSha256" settings |> Result.bind (text "modelSha256")

            do!
                check
                    (fingerprint.Length = 64 && Seq.forall Uri.IsHexDigit fingerprint)
                    "modelSha256 requires a SHA-256 hexadecimal digest."

            do!
                check
                    (model.SourceSha256 = Some(fingerprint.ToUpperInvariant()))
                    "The material profile targets different PMX bytes."

            let! name = required "model" settings |> Result.bind (text "model")
            do! check (name = model.Name) "The studio material profile names a different model."

            let! lighting, post = loadLighting model settings
            let! indexed = materialEntries model settings

            let! directory =
                Path.GetFullPath path
                |> Path.GetDirectoryName
                |> Option.ofObj
                |> ofOption "Profile requires a parent directory."

            let! budget = Model.tryTextureBudget model

            let image =
                resolveProfileImage (Dictionary(StringComparer.Ordinal)) budget directory

            let materials = Array.zeroCreate<MaterialSettings> indexed.Count

            for i in 0 .. materials.Length - 1 do
                let! material = loadMaterial image i indexed[i]
                materials[i] <- material

            return
                {
                    Lighting = lighting
                    Post = post
                    Materials = materials
                }
        }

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
                [
                    "全ての親"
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
                    "右足首"
                ]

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
            if (Morph.vertices m).Length > 0 then
                let mutable minY = Single.PositiveInfinity
                let mutable maxY = Single.NegativeInfinity
                let mutable sumZ = 0.f
                let mutable moved = 0

                for vIdx, delta in (Morph.vertices m) do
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
                    for vIdx, delta in (Morph.vertices m) do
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

        let makeEntry index (defaults: RoleDefaults) =
            {
                Index = index
                Role = defaults.Role
                SeeThrough = defaults.SeeThrough
                Surface =
                    [|
                        defaults.Roughness
                        defaults.Metalness
                        defaults.Reflectance
                        defaults.Wrap
                        0.f
                        defaults.AuthoredBlend
                        1.f
                        0.f
                    |]
                Layers = [| defaults.Anisotropy; 0.f; defaults.Coat; 0.2f; 0.f; 0.f; 0.f; 0.f |]
                // An authored PMX Toon texture owns the diffuse ramp; inferred bands only cover untextured materials.
                Toon =
                    if model.Materials[index].ToonTexture >= 0 then
                        Array.zeroCreate 8
                    else
                        defaults.Toon
                Anime =
                    [|
                        defaults.NormalSmooth
                        defaults.SelfShadow
                        defaults.OutlineTint
                        defaults.IrisDepth
                        defaults.Subsurface
                        0.94f
                        0.30f
                        0.24f
                        defaults.Sheen
                        0.92f
                        0.94f
                        1.0f
                        defaults.HairSpec
                        defaults.HairShift
                        0.f
                        float32 (roleCode defaults.Role)
                    |]
                Roughness = None
                Normal = None
                Sdf = None
            }

        let materials =
            Array.init model.Materials.Length (fun i ->
                let mat = model.Materials[i]

                if mat.Count <= 0 then
                    makeEntry
                        i
                        { roleDefaults Role.Generic with
                            OutlineTint = 0.5f
                        }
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
                                    let px = tex[tx, ty]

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
                            { roleDefaults Role.Eye with
                                Roughness = 0.14f
                                AuthoredBlend = blend
                                Coat = 0.55f
                                SelfShadow = 0.05f
                                IrisDepth = iris
                            }
                    elif isHairMesh then
                        let hairToon = [| 0.72f; 0.70f; 0.82f; 0.52f; 0.04f; 0.22f; 0.f; 0.f |]

                        makeEntry
                            i
                            { roleDefaults Role.Hair with
                                Roughness = 0.38f
                                AuthoredBlend = 0.14f
                                Anisotropy = 0.65f
                                Coat = 0.22f
                                SelfShadow = 0.72f
                                OutlineTint = 0.62f
                                HairSpec = 0.88f
                                HairShift = 0.13f
                                Toon = hairToon
                            }
                    elif isBrowOrLash then
                        makeEntry
                            i
                            { roleDefaults Role.Generic with
                                SeeThrough = 0.28f
                                Roughness = 0.48f
                                Reflectance = 0.03f
                                AuthoredBlend = 0.45f
                                SelfShadow = 0.10f
                                OutlineTint = 0.55f
                            }
                    elif isFaceRegion then
                        if isTranslucentDecal then
                            makeEntry
                                i
                                { roleDefaults Role.Generic with
                                    Roughness = 0.65f
                                    Reflectance = 0.02f
                                    Wrap = 0.15f
                                    AuthoredBlend = 0.78f
                                    SelfShadow = 0.f
                                    OutlineTint = 0.50f
                                }
                        elif not isWarmSkinTone && span.Y < headSize * 0.28f && center.Y < eyeCenter.Y then
                            makeEntry
                                i
                                { roleDefaults Role.Generic with
                                    Roughness = 0.48f
                                    Reflectance = 0.03f
                                    Wrap = 0.15f
                                    AuthoredBlend = 0.55f
                                    SelfShadow = 0.f
                                    OutlineTint = 0.50f
                                }
                        else
                            let faceToon = [| 0.88f; 0.70f; 0.72f; 0.88f; 0.02f; 0.15f; 0.f; 0.f |]

                            makeEntry
                                i
                                { roleDefaults Role.Face with
                                    Roughness = 0.54f
                                    Wrap = 0.22f
                                    AuthoredBlend = 0.14f
                                    NormalSmooth = 0.90f
                                    SelfShadow = 0.08f
                                    OutlineTint = 0.74f
                                    Subsurface = 0.36f
                                    Toon = faceToon
                                }
                    elif isMetalMesh then
                        makeEntry
                            i
                            { roleDefaults Role.Metal with
                                Roughness = 0.24f
                                Metalness = 0.88f
                                Reflectance = 0.06f
                                AuthoredBlend = 0.18f
                                Coat = 0.35f
                                SelfShadow = 0.80f
                                OutlineTint = 0.45f
                            }
                    elif isBodySkin then
                        let skinToon = [| 0.87f; 0.69f; 0.71f; 0.76f; 0.02f; 0.18f; 0.f; 0.f |]

                        makeEntry
                            i
                            { roleDefaults Role.Skin with
                                Roughness = 0.54f
                                Wrap = 0.22f
                                AuthoredBlend = 0.14f
                                SelfShadow = 0.65f
                                OutlineTint = 0.70f
                                Subsurface = 0.32f
                                Toon = skinToon
                            }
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
                            { roleDefaults Role.Cloth with
                                Roughness = clothRough
                                Wrap = 0.08f
                                AuthoredBlend = clothBlend
                                Coat = clothCoat
                                SelfShadow = clothShadow
                                OutlineTint = 0.62f
                                Sheen = 0.34f
                                Toon = clothToon
                            })

        {
            Lighting =
                Array.concat
                    [
                        [| -0.34f; 0.44f; -0.83f; 1.16f; 0.36f; 0.20f; 0.62f; 1.02f |]
                        shadowVolume model
                        [| 0.72f; 0.12f; 0.f; 0.f |]
                    ]
            Post = [| 0.42f; 0.20f; 0.52f; 0.f |]
            Materials = materials
        }

    let private inferProfile (model: Model) =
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
            {
                Lighting =
                    Array.concat
                        [
                            [| -0.35f; 0.45f; -0.82f; 1.2f; 0.34f; 0.14f; 0.6f; 1.f |]
                            shadowVolume model
                            [| 0.32f; 0.055f; 0.f; 0.f |]
                        ]
                Post = [| 0.32f; 0.14f; 0.35f; 0.f |]
                Materials = [||]
            }

    let tryLoad model materialProfile =
        match materialProfile with
        | None -> Ok(inferProfile model)
        | Some path ->
            try
                loadProfile model path
            with :? ArgumentException as failure ->
                Error failure.Message

    let load model materialProfile =
        tryLoad model materialProfile
        |> Result.defaultWith (invalidArg "materialProfile")
