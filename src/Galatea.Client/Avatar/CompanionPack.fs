namespace Galatea.Avatar

open System
open System.IO
open System.IO.Compression
open System.Net.Http
open System.Security.Cryptography
open System.Runtime.InteropServices
open System.Text.Json
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common

[<RequireQualifiedAccess>]
type CompanionMode =
    | Auto
    | Character of string
    | Off

type CompanionOptions =
    {
        Mode: CompanionMode
        Display: CellDisplay
        Color: StageColor
        Emotes: bool
    }

module internal CompanionValidation =
    let sha256Length = 64

    let isSha256 (value: string) =
        value.Length = sha256Length && Seq.forall Uri.IsHexDigit value

    let matching modelMatch packs value =
        value
        |> Option.bind (fun (value: string) ->
            packs
            |> List.tryFind (fun pack ->
                modelMatch pack
                |> List.exists (fun (pattern: string) ->
                    pattern.Length > 0
                    && value.Contains(pattern, StringComparison.OrdinalIgnoreCase))))

    let validId (value: string) =
        let alnum c =
            (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')

        value.Length >= 1
        && value.Length <= 32
        && alnum value[0]
        && (value |> Seq.forall (fun c -> alnum c || c = '_' || c = '-'))
        && not (String.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
        && not (String.Equals(value, "off", StringComparison.OrdinalIgnoreCase))

    let plainPath (path: string) =
        try
            if not (Path.IsPathFullyQualified path) then
                Error "Use an absolute directory."
            else
                let full = Path.GetFullPath path

                let rec check (part: string) =
                    let info = DirectoryInfo part

                    if
                        info.LinkTarget <> null
                        || (info.Exists && info.Attributes.HasFlag FileAttributes.ReparsePoint)
                    then
                        Error "Symbolic links and reparse points are not allowed."
                    else
                        match info.Parent with
                        | null -> Ok full
                        | parent -> check parent.FullName

                check full
        with :? ArgumentException as error ->
            Error error.Message

    let relativePath (root: string) (value: string) =
        if
            String.IsNullOrWhiteSpace value
            || Path.IsPathRooted value
            || value.Contains('\\')
            || value.Contains(':')
            || (value.Split('/')
                |> Array.exists (fun segment -> segment = ".." || segment = "." || segment = ""))
        then
            Error "Unsafe relative pack path."
        else
            let full = Path.GetFullPath(Path.Combine(root, value))

            if
                not (
                    full.StartsWith(
                        root.TrimEnd(Path.DirectorySeparatorChar)
                        + Path.DirectorySeparatorChar.ToString(),
                        StringComparison.Ordinal
                    )
                )
            then
                Error "Pack path escapes its directory."
            else
                Ok full

    let regularFile limit (path: string) =
        let info = FileInfo path

        if
            info.LinkTarget <> null
            || (info.Exists && info.Attributes.HasFlag FileAttributes.ReparsePoint)
        then
            Error "Symbolic links and reparse points are not allowed."
        elif
            not info.Exists
            || info.Attributes.HasFlag FileAttributes.Directory
            || info.Attributes.HasFlag FileAttributes.Device
        then
            Error("Missing regular file: " + path)
        elif info.Length <= 0L || info.Length > limit then
            Error("Invalid file size: " + path)
        else
            plainPath ((Path.GetDirectoryName path |> nonNull))
            |> Result.map (fun _ -> path)

    let private pngOptions =
        Galatea.Imaging.ImageInput.options
            [ OneImage.PngFormat.Instance ]
            (OneImage.ImageLimits(MaxDimension = 4096, MaxPixelsPerFrame = 16_777_216L, MaxFrames = 1))

    let decodePngWithin maximumPixels (bytes: byte array) =
        try
            let info = OneImage.Image.Identify(ReadOnlyMemory bytes, pngOptions)
            let area = int64 info.Width * int64 info.Height

            if area > maximumPixels then
                raise (InvalidDataException "Companion assets exceed the total PNG pixel budget.")

            let image =
                Galatea.Imaging.ImageInput.load bytes info pngOptions
                |> Galatea.Imaging.ImageInput.srgb info

            let bitmap = RgbaBitmap(image.Width, image.Height)
            let pixels = MemoryMarshal.Cast<byte, OneImage.Rgba32>(bitmap.Pixels.AsSpan())
            image.CopyPixelsTo(pixels, OneImage.ImageRect(0, 0, image.Width, image.Height))

            for i = 0 to pixels.Length - 1 do
                let p = pixels[i]
                let premul c = byte ((int c * int p.A + 127) / 255)
                pixels[i] <- OneImage.Rgba32(premul p.R, premul p.G, premul p.B, p.A)

            Ok(bitmap, area)
        // boundary: refuse invalid or incomplete external pack assets.
        with ex ->
            Error("Cannot decode companion PNG: " + ex.Message)

    let decodePng bytes =
        decodePngWithin Int64.MaxValue bytes |> Result.map fst

module CompanionOptions =
    open ResultWorkflow

    type OptionsJson =
        {
            mode: string option
            display: string option
            color: string option
            emotes: bool option
        }

    let private optionsFile: JsonCodec.Codec<OptionsJson> =
        JsonCodec.record (fun mode display color emotes ->
            {
                mode = mode
                display = display
                color = color
                emotes = emotes
            })
        |> JsonCodec.opt "mode" JsonCodec.string _.mode
        |> JsonCodec.opt "display" JsonCodec.string _.display
        |> JsonCodec.opt "color" JsonCodec.string _.color
        |> JsonCodec.opt "emotes" JsonCodec.bool _.emotes
        |> JsonCodec.objectCodec

    let defaults =
        {
            Mode = CompanionMode.Auto
            Display = CellDisplay.Chars
            Color = StageColor.Color
            Emotes = true
        }

    let private parseMode =
        function
        | "auto" -> Ok CompanionMode.Auto
        | "off" -> Ok CompanionMode.Off
        | id when CompanionValidation.validId id -> Ok(CompanionMode.Character id)
        | _ -> Error "Invalid companion character ID."

    let internal tryValidate options =
        match options.Mode with
        | CompanionMode.Character id -> parseMode id |> Result.map (fun mode -> { options with Mode = mode })
        | _ -> Ok options

    let tryParse (element: JsonElement) =
        result {
            let! dto = JsonCodec.decode optionsFile element |> Result.mapError string
            let! mode = parseMode (defaultArg dto.mode "auto")

            let! display =
                match (defaultArg dto.display defaults.Display.Key).ToLowerInvariant() with
                | "auto"
                | "kitty"
                | "sixel" -> Ok CellDisplay.Chars
                | key ->
                    CellDisplay.Ordered
                    |> List.tryFind (fun display -> display.Key = key)
                    |> ofOption ("Unknown companion display: " + key)

            let! color = StageColor.Parse(defaultArg dto.color defaults.Color.Key)

            return
                {
                    Mode = mode
                    Display = display
                    Color = color
                    Emotes = defaultArg dto.emotes true
                }
        }

    let toJson options =
        let mode =
            match options.Mode with
            | CompanionMode.Auto -> "auto"
            | CompanionMode.Off -> "off"
            | CompanionMode.Character id -> id

        let dto: OptionsJson =
            {
                mode = Some mode
                display = Some options.Display.Key
                color =
                    if options.Color = defaults.Color then
                        None
                    else
                        Some options.Color.Key
                emotes = Some options.Emotes
            }

        JsonCodec.writeElement (fun w -> JsonCodec.encode optionsFile w dto)

type FaceRect =
    {
        X: int
        Y: int
        Width: int
        Height: int
        RotationDeg: float32
    }

type CanvasSize = { Width: int; Height: int }

type CompanionAssets =
    private
        {
            LicensePath: string
            RootDirectory: string
            Revision: string
            Canvas: CanvasSize
            FaceRect: FaceRect
            NaturalBounds: RectF
            HeadBounds: RectF
            Poses: Map<PoseSlot, string>
            Faces: Map<PoseSlot, Map<string, string>>
            Overlays: Map<EmoteOverlay, string>
        }

type CompanionPack =
    {
        Id: string
        DisplayName: string
        Author: string
        License: string
        ModelMatch: string list
        Assets: CompanionAssets
    }

    member this.LicensePath = this.Assets.LicensePath
    member this.RootDirectory = this.Assets.RootDirectory
    member this.AssetRevision = this.Assets.Revision
    member this.Canvas = this.Assets.Canvas
    member this.FaceRect = this.Assets.FaceRect
    member this.NaturalBounds = this.Assets.NaturalBounds
    member this.HeadBounds = this.Assets.HeadBounds
    member this.Poses = this.Assets.Poses
    member this.Faces = this.Assets.Faces
    member this.Overlays = this.Assets.Overlays

    member this.Identity =
        struct (this.Id, this.Assets.Revision, this.Assets.RootDirectory)

module CompanionPack =
    open ResultWorkflow
    type CanvasJson = { width: int; height: int }

    type FaceJson =
        {
            x: int
            y: int
            width: int
            height: int
            rotation_deg: float32
        }

    type PackJson =
        {
            schema_version: int
            id: string
            display_name: string
            author: string
            license: string
            license_file: string
            model_match: string list
            canvas: CanvasJson
            face_rect: FaceJson
            poses: Map<string, string>
            faces: Map<string, Map<string, string>> option
            overlays: Map<string, string> option
        }

    let private canvasFile: JsonCodec.Codec<CanvasJson> =
        JsonCodec.record (fun width height -> { width = width; height = height })
        |> JsonCodec.req "width" JsonCodec.int (fun (value: CanvasJson) -> value.width)
        |> JsonCodec.req "height" JsonCodec.int _.height
        |> JsonCodec.objectCodec

    let private faceFile: JsonCodec.Codec<FaceJson> =
        JsonCodec.record (fun x y width height rotation_deg ->
            {
                x = x
                y = y
                width = width
                height = height
                rotation_deg = rotation_deg
            })
        |> JsonCodec.req "x" JsonCodec.int _.x
        |> JsonCodec.req "y" JsonCodec.int _.y
        |> JsonCodec.req "width" JsonCodec.int _.width
        |> JsonCodec.req "height" JsonCodec.int _.height
        |> JsonCodec.req "rotation_deg" JsonCodec.single _.rotation_deg
        |> JsonCodec.objectCodec

    let private packFile: JsonCodec.Codec<PackJson> =
        JsonCodec.record
            (fun
                schema_version
                id
                display_name
                author
                license
                license_file
                model_match
                canvas
                face_rect
                poses
                faces
                overlays ->
                {
                    schema_version = schema_version
                    id = id
                    display_name = display_name
                    author = author
                    license = license
                    license_file = license_file
                    model_match = model_match
                    canvas = canvas
                    face_rect = face_rect
                    poses = poses
                    faces = faces
                    overlays = overlays
                })
        |> JsonCodec.req "schema_version" JsonCodec.int _.schema_version
        |> JsonCodec.req "id" JsonCodec.string _.id
        |> JsonCodec.req "display_name" JsonCodec.string _.display_name
        |> JsonCodec.req "author" JsonCodec.string _.author
        |> JsonCodec.req "license" JsonCodec.string _.license
        |> JsonCodec.req "license_file" JsonCodec.string _.license_file
        |> JsonCodec.req "model_match" (JsonCodec.list JsonCodec.string) _.model_match
        |> JsonCodec.req "canvas" canvasFile _.canvas
        |> JsonCodec.req "face_rect" faceFile _.face_rect
        |> JsonCodec.req "poses" (JsonCodec.map JsonCodec.string) _.poses
        |> JsonCodec.opt "faces" (JsonCodec.map (JsonCodec.map JsonCodec.string)) _.faces
        |> JsonCodec.opt "overlays" (JsonCodec.map JsonCodec.string) _.overlays
        |> JsonCodec.objectCodec

    let private poseBounds (canvas: CanvasJson) (head: RectF) (bitmap: RgbaBitmap) =
        let pixels = bitmap.Pixels.AsSpan()
        let sx = float32 canvas.width / float32 bitmap.Width
        let sy = float32 canvas.height / float32 bitmap.Height
        let mutable body = RectF.Empty
        let headLeft = float head.Left * float bitmap.Width
        let headRight = float head.Right * float bitmap.Width
        let headBottom = float head.Bottom * float bitmap.Height
        let mutable headTop = float head.Top

        for y = 0 to bitmap.Height - 1 do
            let mutable left, right = bitmap.Width, -1
            let row = y * bitmap.RowBytes
            let top = float32 y * sy
            let headY = float y * float canvas.height
            let canRaiseHead = headY < headBottom && headY < headTop * float bitmap.Height

            for x = 0 to bitmap.Width - 1 do
                if pixels[row + x * 4 + 3] >= 26uy then
                    left <- min left x
                    right <- x

                    if
                        canRaiseHead
                        && float x * float canvas.width < headRight
                        && float (x + 1) * float canvas.width > headLeft
                    then
                        headTop <- headY / float bitmap.Height

            if right >= left then
                let band =
                    RectF(float32 left * sx, top, float32 (right + 1) * sx, float32 (y + 1) * sy)

                body <- if body.IsEmpty then band else RectF.Union(body, band)

        body, float32 headTop

    let internal currentMarker directory = Path.Combine(directory, ".current")

    let internal versionDirectory directory version =
        Path.Combine(directory, ".pack-" + version)

    let private assetRoot directory =
        let marker = currentMarker directory

        if File.Exists marker then
            let version =
                BoundedIO.readDirectFile CompanionValidation.sha256Length "companion revision" marker
                |> Utf8.decode

            if CompanionValidation.isSha256 version then
                CompanionValidation.plainPath (versionDirectory (Path.GetDirectoryName directory |> nonNull) version)
            else
                Error "Invalid companion revision pointer."
        else
            Ok directory

    let load (cancellation: CancellationToken) packDirectory : Result<CompanionPack, string> =
        try
            result {
                cancellation.ThrowIfCancellationRequested()
                let! root = CompanionValidation.plainPath packDirectory |> Result.bind assetRoot
                do! check (Directory.Exists root) "Pack directory does not exist."

                let! manifest =
                    CompanionValidation.regularFile 65536L (Path.Combine(root, "pack.json"))

                use stream = File.OpenRead manifest
                let bytes = Array.zeroCreate<byte> 65537
                let mutable count = 0
                let mutable reading = true

                while reading && count < bytes.Length do
                    let n = stream.Read(bytes, count, bytes.Length - count)
                    count <- count + n
                    reading <- n > 0

                do! check (count <= 65536) "pack.json exceeds 64 KiB."
                use revision = IncrementalHash.CreateHash HashAlgorithmName.SHA256
                revision.AppendData(SHA256.HashData(ReadOnlySpan<byte>(bytes, 0, count)))

                let! dto =
                    JsonCodec.decodeBytes 65536 packFile (ReadOnlyMemory(bytes, 0, count))
                    |> Result.mapError string

                do! check (dto.schema_version = 1) "Unsupported companion schema_version."
                do! check (CompanionValidation.validId dto.id) "Invalid companion ID."

                do!
                    check
                        (not (String.IsNullOrWhiteSpace dto.display_name)
                         && not (String.IsNullOrWhiteSpace dto.author)
                         && not (String.IsNullOrWhiteSpace dto.license))
                        "Pack attribution must be non-empty."

                let c, f = dto.canvas, dto.face_rect

                do!
                    check
                        (c.width > 0 && c.height > 0 && c.width <= 2048 && c.height <= 2048)
                        "Invalid canvas dimensions (maximum 2048)."

                do!
                    check
                        (f.x >= 0
                         && f.y >= 0
                         && f.width > 0
                         && f.height > 0
                         && f.width <= c.width - f.x
                         && f.height <= c.height - f.y
                         && Single.IsFinite f.rotation_deg)
                        "face_rect must fit inside canvas."

                let file limit relative =
                    CompanionValidation.relativePath root relative
                    |> Result.bind (CompanionValidation.regularFile limit)

                let! license = file (8L * 1024L * 1024L) dto.license_file

                let poseKey value =
                    PoseSlot.tryParse value |> ofOption ("Unknown pose: " + value)

                let canvas = RectF.Create(float32 c.width, float32 c.height)

                let face = RectF.Create(float32 f.x, float32 f.y, float32 f.width, float32 f.height)

                let rotated = face.RotatedBounds f.rotation_deg
                let margin = rotated.Width * 0.1f

                let head =
                    RectF.Intersect(
                        canvas,
                        RectF(rotated.Left - margin, rotated.Top, rotated.Right + margin, rotated.Bottom)
                    )

                let mutable remainingPixels = 128L * 1024L * 1024L

                let images =
                    System.Collections.Generic.Dictionary<string, (RectF * float32) option>(StringComparer.Ordinal)

                let png isPose (relative: string) =
                    result {
                        cancellation.ThrowIfCancellationRequested()

                        do!
                            check
                                (String.Equals(Path.GetExtension relative, ".png", StringComparison.OrdinalIgnoreCase))
                                "Pack images must be PNG files."

                        let! candidate = CompanionValidation.relativePath root relative

                        match images.TryGetValue candidate with
                        | true, bounds -> return candidate, bounds
                        | false, _ ->
                            let! path = CompanionValidation.regularFile (8L * 1024L * 1024L) candidate
                            let imageBytes = File.ReadAllBytes path
                            let! bitmap, area = CompanionValidation.decodePngWithin remainingPixels imageBytes
                            remainingPixels <- remainingPixels - area
                            let bounds = if isPose then Some(poseBounds c head bitmap) else None
                            images.Add(path, bounds)
                            revision.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes relative))
                            revision.AppendData(SHA256.HashData imageBytes)
                            return path, bounds
                    }

                let mutable headTop = head.Top
                let mutable natural = canvas

                let! poses =
                    dto.poses
                    |> Map.toList
                    |> traverse (fun (key, value) ->
                        result {
                            let! slot = poseKey key
                            let! path, bounds = png true value

                            match bounds with
                            | Some(body, top) ->
                                headTop <- min headTop top

                                if slot = PoseSlot.Natural && not body.IsEmpty then
                                    natural <- body
                            | None -> invalidOp "Pose bounds must be computed before overlays."

                            return slot, path
                        })

                let poses = Map.ofList poses
                do! check (poses.ContainsKey PoseSlot.Natural) "Pack requires a natural pose."

                let! faces =
                    defaultArg dto.faces Map.empty
                    |> Map.toList
                    |> traverse (fun (key, variants) ->
                        result {
                            let! slot = poseKey key

                            let! paths =
                                variants
                                |> Map.toList
                                |> traverse (fun (face, value) ->
                                    result {
                                        do!
                                            check
                                                (face.Length > 0
                                                 && face.Length <= 64
                                                 && face
                                                    |> Seq.forall (fun c ->
                                                        (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '_'))
                                                "Invalid face key."

                                        let! path, _ = png false value
                                        return face, path
                                    })

                            return slot, Map.ofList paths
                        })

                let! overlays =
                    defaultArg dto.overlays Map.empty
                    |> Map.toList
                    |> traverse (fun (key, value) ->
                        result {
                            let! overlay = EmoteOverlay.tryParse key |> ofOption ("Unknown overlay: " + key)
                            let! path, _ = png false value
                            return overlay, path
                        })

                return
                    {
                        Id = dto.id
                        DisplayName = dto.display_name
                        Author = dto.author
                        License = dto.license
                        ModelMatch = dto.model_match
                        Assets =
                            {
                                LicensePath = license
                                RootDirectory = root
                                Revision = Convert.ToHexString(revision.GetHashAndReset())
                                Canvas = { Width = c.width; Height = c.height }
                                FaceRect =
                                    {
                                        X = f.x
                                        Y = f.y
                                        Width = f.width
                                        Height = f.height
                                        RotationDeg = f.rotation_deg
                                    }
                                NaturalBounds = natural
                                HeadBounds = RectF(head.Left, headTop, head.Right, head.Bottom)
                                Poses = poses
                                Faces = Map.ofList faces
                                Overlays = Map.ofList overlays
                            }
                    }
            }
        with
        | :? InvalidDataException as error -> Error error.Message
        | :? IOException as error -> Error error.Message
        | :? UnauthorizedAccessException as error -> Error error.Message
        | :? ArgumentException as error -> Error error.Message
        | :? JsonException as error -> Error error.Message

module CompanionCatalog =
    let discover (cancellation: CancellationToken) companionsRoot =
        cancellation.ThrowIfCancellationRequested()

        if not (Directory.Exists companionsRoot) then
            [], []
        else
            try
                match CompanionValidation.plainPath companionsRoot with
                | Error message -> [], [ message ]
                | Ok root ->
                    let packs, errors =
                        Directory.EnumerateDirectories root
                        |> Seq.filter (fun path ->
                            cancellation.ThrowIfCancellationRequested()
                            not (Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal)))
                        |> Seq.fold
                            (fun (packs, errors) path ->
                                match CompanionPack.load cancellation path with
                                | Ok pack -> pack :: packs, errors
                                | Error error -> packs, (Path.GetFileName path + ": " + error) :: errors)
                            ([], [])

                    List.sortBy _.Id packs, List.sort errors
            with
            | :? IOException as error -> [], [ error.Message ]
            | :? UnauthorizedAccessException as error -> [], [ error.Message ]

    let internal resolveWith idOf patternsOf mode activeModel activeProvider defaultCharacterId packs =
        let byId id =
            packs
            |> List.tryFind (fun pack -> String.Equals(idOf pack, id, StringComparison.OrdinalIgnoreCase))

        let matching = CompanionValidation.matching patternsOf packs

        match mode with
        | CompanionMode.Off -> None
        | CompanionMode.Character id -> byId id
        | CompanionMode.Auto ->
            matching activeModel
            |> Option.orElseWith (fun () -> matching activeProvider)
            |> Option.orElseWith (fun () -> defaultCharacterId |> Option.bind byId)
            |> Option.orElseWith (fun () -> byId "deepseek")
            |> Option.orElseWith (fun () -> List.tryHead packs)

    let resolve mode activeModel activeProvider defaultCharacterId (packs: CompanionPack list) =
        resolveWith _.Id _.ModelMatch mode activeModel activeProvider defaultCharacterId packs

type PackReleaseSpec =
    {
        Id: string
        Version: string
        DisplayName: string
        Author: string
        Bytes: int64
        ModelMatch: string list
        ArchiveUri: Uri
        Sha256: string
        License: string
    }

module CompanionReleaseCatalog =
    let private pinned id displayName author license bytes sha256 modelMatch =
        {
            Id = id
            Version = "v1"
            DisplayName = displayName
            Author = author
            Bytes = bytes
            ModelMatch = modelMatch
            ArchiveUri =
                Uri(
                    "https://github.com/vauxe/galatea/releases/download/companions-v1/"
                    + id
                    + "-v1.zip"
                )
            Sha256 = sha256
            License = license
        }

    let private shared id displayName =
        pinned id displayName "ZipZipPipe" "ZipZipPipe author sharing statement (BV1bARXBYEZz)"

    let private deepSeek =
        pinned
            "deepseek"
            "DeepSeek Whale-girl"
            "ZipZipPipe (original prototype: 上善无形)"
            "CC-BY-NC-SA-4.0"
            3291191L
            "ddec674b4d57ad29eab39c4d7621b454009a47e754cb6c5a8a387f6c7595ad26"
            [ "deepseek" ]

    let all =
        [
            shared
                "claude"
                "Claude"
                3381333L
                "45e8ae253f6b8c076d06277287cfda72c74e406121308e978886cfc7d85ec0eb"
                [ "claude"; "anthropic" ]
            deepSeek
            shared
                "gemini"
                "Gemini Cat-girl"
                3666824L
                "328415420ac341d594bf44dbe6c004baad7b6b07a73bfc84472e57c54925d46f"
                [ "gemini"; "google" ]
            shared
                "glm"
                "GLM Wolf-girl"
                3143375L
                "234d9507369ed8f0174342e3e391825870bde50c05bbcdfccf53fa35f73a44b6"
                [ "glm"; "zhipu"; "chatglm"; "bigmodel" ]
            shared
                "gpt"
                "GPT Dragon-girl"
                3241445L
                "05d22ff3e2408746aefc907e3919c5eb07d942d6b014dca17e72c8908925e5cc"
                [ "gpt"; "openai"; "chatgpt"; "o1-"; "o3-"; "o4-" ]
            shared
                "grok"
                "Grok"
                3510993L
                "2041f841a6c58b6c922fa6f13e89a5ba4ae8e95a97eb3db587a46d04aefe7273"
                [ "grok"; "xai"; "x-ai" ]
            shared
                "kimi"
                "Kimi"
                3798993L
                "8c55ed201cb133dad6afc645febe9d29fc5131cdd6f8b3718b48de08b9cd166b"
                [ "kimi"; "moonshot" ]
            shared
                "qwen"
                "Qwen"
                3694052L
                "195ad3df1157d58cf03204c758cde1f8a1d69cad9b6ff24e1a46c0bc14737bc6"
                [ "qwen"; "tongyi"; "dashscope" ]
        ]

    let resolveRecommended activeModel activeProvider =
        let matching = CompanionValidation.matching _.ModelMatch all

        matching activeModel
        |> Option.orElseWith (fun () -> matching activeProvider)
        |> Option.defaultValue deepSeek

type CompanionDownloadProgress =
    {
        DownloadedBytes: int64
        TotalBytes: int64 option
    }

module CompanionPackInstaller =
    open ResultWorkflow

    let private archiveLimit = 16L * 1024L * 1024L
    let private oversized = "Companion archive exceeds 16 MiB."

    let verifySha256 (expectedHex: string) (bytes: byte array) =
        if not (CompanionValidation.isSha256 expectedHex) then
            Error "SHA-256 must contain 64 hexadecimal characters."
        elif
            CryptographicOperations.FixedTimeEquals(
                ReadOnlySpan<byte>(Convert.FromHexString expectedHex),
                ReadOnlySpan<byte>(SHA256.HashData bytes)
            )
        then
            Ok()
        else
            Error "Companion archive SHA-256 mismatch."

    let private attempt operation =
        try
            operation ()
        with
        | :? InvalidDataException as error -> Error error.Message
        | :? IOException as error -> Error error.Message
        | :? UnauthorizedAccessException as error -> Error error.Message
        | :? ArgumentException as error -> Error error.Message

    let private cleanup staging =
        try
            if Directory.Exists staging then
                Directory.Delete(staging, true)
        with
        | :? IOException -> ()
        | :? UnauthorizedAccessException -> ()

    let private verifyInstalled (cancellation: CancellationToken) source target =
        result {
            for path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories) do
                cancellation.ThrowIfCancellationRequested()
                let expected = File.ReadAllBytes path
                let installed = Path.Combine(target, Path.GetRelativePath(source, path))

                let actual =
                    SafeFs.withFileParent installed false (fun parent name ->
                        use input = SafeFs.openAt parent name
                        BoundedIO.readOpenFile (max 1 expected.Length) "installed Companion asset" input)

                do!
                    check
                        (actual.AsSpan().SequenceEqual expected)
                        "The installed Companion version no longer matches its verified archive."
        }

    let internal publishValidated (cancellation: CancellationToken) version destination (pack: CompanionPack) =
        let source = pack.RootDirectory
        cancellation.ThrowIfCancellationRequested()
        Directory.CreateDirectory destination |> ignore
        let parent = Path.GetDirectoryName destination |> nonNull
        let target = CompanionPack.versionDirectory parent version

        let atPublishedRoot path =
            Path.Combine(target, Path.GetRelativePath(source, path))

        let installed =
            { pack with
                Assets =
                    { pack.Assets with
                        RootDirectory = target
                        LicensePath = atPublishedRoot pack.LicensePath
                        Poses = pack.Poses |> Map.map (fun _ -> atPublishedRoot)
                        Faces = pack.Faces |> Map.map (fun _ -> Map.map (fun _ -> atPublishedRoot))
                        Overlays = pack.Overlays |> Map.map (fun _ -> atPublishedRoot)
                    }
            }

        let rec syncTree path =
            for directory in Directory.EnumerateDirectories path do
                syncTree directory

            SafeFs.syncDirectory path

        syncTree source

        let ready =
            try
                Directory.Move(source, target)
                Ok()
            with :? IOException when Directory.Exists target ->
                verifyInstalled cancellation source target

        ready
        |> Result.map (fun () ->
            SafeFs.syncDirectory parent
            cancellation.ThrowIfCancellationRequested()

            SafeFs.replaceFile
                (CompanionPack.currentMarker destination)
                (Utf8.encode version)
                (enum 0o600)
                (fun publish -> publish ())

            installed)

    let private installZip
        (cancellation: CancellationToken)
        companionsRoot
        (spec: PackReleaseSpec)
        (archiveBytes: byte array)
        =
        result {
            do! check (archiveBytes.LongLength <= archiveLimit) oversized
            do! verifySha256 spec.Sha256 archiveBytes
            do! check (CompanionValidation.validId spec.Id) "Invalid release character ID."
            let! root = CompanionValidation.plainPath companionsRoot
            let staging = Path.Combine(root, ".stage-" + Guid.NewGuid().ToString("N"))
            let destination = Path.Combine(root, spec.Id)

            let prepare () =
                result {
                    Directory.CreateDirectory root |> ignore
                    Directory.CreateDirectory staging |> ignore
                    use memory = new MemoryStream(archiveBytes, false)
                    use archive = new ZipArchive(memory, ZipArchiveMode.Read)
                    do! check (archive.Entries.Count <= 128) "Companion archive exceeds 128 entries."
                    let mutable total = 0L
                    let buffer = Array.zeroCreate<byte> 81920

                    for entry in archive.Entries do
                        cancellation.ThrowIfCancellationRequested()

                        do!
                            check
                                ((entry.ExternalAttributes >>> 16 &&& 0xF000) <> 0xA000
                                 && (entry.ExternalAttributes &&& int FileAttributes.ReparsePoint) = 0)
                                "Archive links are forbidden."

                        let directory = entry.FullName.EndsWith("/", StringComparison.Ordinal)

                        let name =
                            if directory then
                                entry.FullName.TrimEnd('/')
                            else
                                entry.FullName

                        let! path = CompanionValidation.relativePath staging name

                        if directory then
                            Directory.CreateDirectory path |> ignore
                        else
                            Directory.CreateDirectory((Path.GetDirectoryName path |> nonNull)) |> ignore
                            use source = entry.Open()

                            use target =
                                new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                            let mutable reading = true

                            while reading do
                                cancellation.ThrowIfCancellationRequested()
                                let count = source.Read(buffer, 0, buffer.Length)
                                total <- total + int64 count

                                do! check (total <= 32L * 1024L * 1024L) "Companion archive expands beyond 32 MiB."

                                target.Write(buffer, 0, count)
                                reading <- count > 0

                            target.Flush true

                    let sourceRoot =
                        if File.Exists(Path.Combine(staging, "pack.json")) then
                            Ok staging
                        else
                            match Directory.GetFileSystemEntries staging with
                            | [| single |] when Path.GetFileName single = spec.Id && Directory.Exists single ->
                                Ok single
                            | _ -> Error "Archive must contain pack.json at its root or in its character folder."

                    let! sourceRoot = sourceRoot

                    do!
                        check
                            (not (Path.Exists(CompanionPack.currentMarker sourceRoot)))
                            "Companion archives cannot contain an installed revision pointer."

                    let! loaded = CompanionPack.load cancellation sourceRoot
                    do! check (loaded.Id = spec.Id) "Archive character ID does not match its release."
                    let! _ = CompanionValidation.plainPath destination
                    do! check (not (File.Exists destination)) "Companion destination is a file."
                    return loaded
                }

            try
                return!
                    attempt (fun () ->
                        prepare ()
                        |> Result.bind (publishValidated cancellation (spec.Sha256.ToLowerInvariant()) destination))
            finally
                cleanup staging
        }

    let installZipBytes companionsRoot spec archiveBytes =
        installZip CancellationToken.None companionsRoot spec archiveBytes

    let private isHttps (uri: Uri) =
        uri.IsAbsoluteUri && uri.Scheme = Uri.UriSchemeHttps

    let private readResponse (response: HttpResponseMessage) onProgress (cancellation: CancellationToken) =
        task {
            let length = response.Content.Headers.ContentLength
            let total = if length.HasValue then Some length.Value else None

            if total |> Option.exists (fun size -> size > archiveLimit) then
                return Error oversized
            else
                use! source = response.Content.ReadAsStreamAsync cancellation
                let mutable downloaded = 0L

                let read (buffer: Memory<byte>) =
                    ValueTask<int>(
                        task {
                            cancellation.ThrowIfCancellationRequested()
                            let count = min buffer.Length (int (archiveLimit - downloaded + 1L))
                            let! count = source.ReadAsync(buffer.Slice(0, count), cancellation)
                            downloaded <- downloaded + int64 count

                            if count > 0 && downloaded <= archiveLimit then
                                onProgress
                                    {
                                        DownloadedBytes = downloaded
                                        TotalBytes = total
                                    }

                            return count
                        }
                    )

                let! bytes =
                    BoundedIO.readStreamUsing archiveLimit (fun () -> InvalidDataException oversized) read _.ToArray()

                cancellation.ThrowIfCancellationRequested()
                return Ok bytes
        }

    let internal downloadArchiveUsing (client: HttpClient) uri onProgress (cancellation: CancellationToken) =
        let rec download redirects uri =
            task {
                cancellation.ThrowIfCancellationRequested()

                if not (isHttps uri) then
                    return Error "Companion releases and redirects require HTTPS."
                else
                    let! step =
                        task {
                            use request = new HttpRequestMessage(HttpMethod.Get, uri)

                            use! response =
                                client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

                            match int response.StatusCode with
                            | 301
                            | 302
                            | 303
                            | 307
                            | 308 ->
                                if redirects = 5 then
                                    return Error "Companion download exceeded five redirects."
                                else
                                    match response.Headers.Location with
                                    | NonNull location ->
                                        match Uri.TryCreate(uri, location) with
                                        | true, NonNull next -> return Ok(Choice1Of2 next)
                                        | _ -> return Error "Invalid companion download redirect."
                                    | _ -> return Error "Invalid companion download redirect."
                            | _ when response.IsSuccessStatusCode ->
                                let! archive = readResponse response onProgress cancellation
                                return archive |> Result.map Choice2Of2
                            | status -> return Error $"Companion download failed with HTTP %d{status}."
                        }

                    match step with
                    | Error reason -> return Error reason
                    | Ok(Choice1Of2 next) -> return! download (redirects + 1) next
                    | Ok(Choice2Of2 archive) -> return Ok archive
            }

        task {
            try
                return! download 0 uri
            with
            | :? InvalidDataException as error -> return Error error.Message
            | :? HttpRequestException
            | :? IOException -> return Error "Could not download the companion archive."
        }

    let downloadArchive uri onProgress (cancellation: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromMinutes 2.)

            // Disposing an over-limit response aborts its body instead of draining it.
            use client =
                new HttpClient(
                    new SocketsHttpHandler(AllowAutoRedirect = false, UseCookies = false, MaxResponseDrainSize = 0),
                    Timeout = Timeout.InfiniteTimeSpan
                )

            try
                return! downloadArchiveUsing client uri onProgress deadline.Token
            with :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error "Companion download timed out."
        }

    let installFromRelease
        (fetch: Uri -> CancellationToken -> Task<Result<byte array, string>>)
        companionsRoot
        (spec: PackReleaseSpec)
        (cancellation: CancellationToken)
        =
        task {
            cancellation.ThrowIfCancellationRequested()

            if not (isHttps spec.ArchiveUri) then
                return Error "Companion releases require HTTPS."
            else
                let! downloaded = fetch spec.ArchiveUri cancellation
                cancellation.ThrowIfCancellationRequested()
                return downloaded |> Result.bind (installZip cancellation companionsRoot spec)
        }

    let installFromReleaseWithProgress companionsRoot spec onProgress cancellation =
        installFromRelease (fun uri -> downloadArchive uri onProgress) companionsRoot spec cancellation
