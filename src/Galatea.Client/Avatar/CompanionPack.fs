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
                        || (info.Exists
                            && info.Attributes &&& FileAttributes.ReparsePoint <> enum<FileAttributes> 0)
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

            let prefix = root.AsSpan().TrimEnd(Path.DirectorySeparatorChar)

            if
                full.Length <= prefix.Length
                || full[prefix.Length] <> Path.DirectorySeparatorChar
                || not (full.AsSpan().StartsWith(prefix, StringComparison.Ordinal))
            then
                Error "Pack path escapes its directory."
            else
                Ok full

    let regularFile limit (path: string) =
        let info = FileInfo path

        if
            info.LinkTarget <> null
            || (info.Exists
                && info.Attributes &&& FileAttributes.ReparsePoint <> enum<FileAttributes> 0)
        then
            Error "Symbolic links and reparse points are not allowed."
        elif
            not info.Exists
            || info.Attributes &&& FileAttributes.Directory <> enum<FileAttributes> 0
            || info.Attributes &&& FileAttributes.Device <> enum<FileAttributes> 0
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

    let private modeKey =
        function
        | CompanionMode.Auto -> "auto"
        | CompanionMode.Off -> "off"
        | CompanionMode.Character id -> id

    let private parseDisplay (value: string) =
        match value.ToLowerInvariant() with
        | "auto"
        | "kitty"
        | "sixel" -> Ok CellDisplay.Chars
        | key ->
            CellDisplay.Ordered
            |> List.tryFind (fun display -> display.Key = key)
            |> ofOption ("Unknown companion display: " + key)

    let private optionsFile =
        let modeCodec = JsonCodec.string |> JsonCodec.tryMap parseMode modeKey
        let displayCodec = JsonCodec.string |> JsonCodec.tryMap parseDisplay _.Key
        let colorCodec = JsonCodec.string |> JsonCodec.tryMap StageColor.Parse _.Key
        let colorFallback = JsonCodec.validatedFallback colorCodec defaults.Color
        let modeName = JsonEncodedText.Encode "mode"
        let displayName = JsonEncodedText.Encode "display"
        let colorName = JsonEncodedText.Encode "color"
        let emotesName = JsonEncodedText.Encode "emotes"

        let write (writer: Utf8JsonWriter) (options: CompanionOptions) =
            writer.WriteStartObject()
            JsonCodec.writeName writer "mode" modeName
            JsonCodec.encode modeCodec writer options.Mode
            JsonCodec.writeName writer "display" displayName
            JsonCodec.encode displayCodec writer options.Display

            if options.Color <> colorFallback then
                JsonCodec.writeName writer "color" colorName
                JsonCodec.encode colorCodec writer options.Color

            JsonCodec.writeName writer "emotes" emotesName
            JsonCodec.encode JsonCodec.bool writer options.Emotes
            writer.WriteEndObject()

        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                JsonCodec.error path "must be an object"
            else
                let mutable modeSlot = ValueNone
                let mutable displaySlot = ValueNone
                let mutable colorSlot = ValueNone
                let mutable emotesSlot = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- JsonCodec.invalidPropertyName path
                    elif property.NameEquals modeName.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "mode" property.Value &modeSlot
                    elif property.NameEquals displayName.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "display" property.Value &displaySlot
                    elif property.NameEquals colorName.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "color" property.Value &colorSlot
                    elif property.NameEquals emotesName.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "emotes" property.Value &emotesSlot
                    else
                        failure <- JsonCodec.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let emotes =
                            JsonCodec.readDefault path "emotes" JsonCodec.bool defaults.Emotes emotesSlot &failure

                        let color =
                            JsonCodec.readDefault path "color" colorCodec colorFallback colorSlot &failure

                        let display =
                            JsonCodec.readDefault path "display" displayCodec defaults.Display displaySlot &failure

                        let mode =
                            JsonCodec.readDefault path "mode" modeCodec defaults.Mode modeSlot &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok
                                {
                                    Mode = mode
                                    Display = display
                                    Color = color
                                    Emotes = emotes
                                }
                    | name -> JsonCodec.fieldError path name "is not a known field"

        JsonCodec.codec write read

    let tryParse (element: JsonElement) =
        JsonCodec.decode optionsFile element |> Result.mapError string

    let toJson options =
        JsonCodec.writeElement (fun w -> JsonCodec.encode optionsFile w options)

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

    let private canvasFile =
        JsonCodec.record (fun width height -> { Width = width; Height = height })
        |> JsonCodec.req "width" JsonCodec.int (fun (value: CanvasSize) -> value.Width)
        |> JsonCodec.req "height" JsonCodec.int _.Height
        |> JsonCodec.objectCodec

    let private faceFile =
        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                JsonCodec.error path "must be an object"
            else
                let mutable xSlot = ValueNone
                let mutable ySlot = ValueNone
                let mutable widthSlot = ValueNone
                let mutable heightSlot = ValueNone
                let mutable rotationSlot = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- JsonCodec.invalidPropertyName path
                    elif property.NameEquals "x" then
                        failure <- JsonCodec.storeField path "x" property.Value &xSlot
                    elif property.NameEquals "y" then
                        failure <- JsonCodec.storeField path "y" property.Value &ySlot
                    elif property.NameEquals "width" then
                        failure <- JsonCodec.storeField path "width" property.Value &widthSlot
                    elif property.NameEquals "height" then
                        failure <- JsonCodec.storeField path "height" property.Value &heightSlot
                    elif property.NameEquals "rotation_deg" then
                        failure <- JsonCodec.storeField path "rotation_deg" property.Value &rotationSlot
                    else
                        failure <- JsonCodec.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let rotation =
                            JsonCodec.readPresent path "rotation_deg" JsonCodec.single rotationSlot &failure

                        let height = JsonCodec.readPresent path "height" JsonCodec.int heightSlot &failure
                        let width = JsonCodec.readPresent path "width" JsonCodec.int widthSlot &failure
                        let y = JsonCodec.readPresent path "y" JsonCodec.int ySlot &failure
                        let x = JsonCodec.readPresent path "x" JsonCodec.int xSlot &failure
                        JsonCodec.checkRequired path "x" xSlot &failure
                        JsonCodec.checkRequired path "y" ySlot &failure
                        JsonCodec.checkRequired path "width" widthSlot &failure
                        JsonCodec.checkRequired path "height" heightSlot &failure
                        JsonCodec.checkRequired path "rotation_deg" rotationSlot &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok
                                {
                                    X = x
                                    Y = y
                                    Width = width
                                    Height = height
                                    RotationDeg = rotation
                                }
                    | name -> JsonCodec.fieldError path name "is not a known field"

        JsonCodec.codec (fun _ _ -> invalidOp "Companion manifests can only be decoded.") read

    let private poseBounds (canvas: CanvasSize) (head: RectF) (bitmap: RgbaBitmap) =
        let pixels = bitmap.Pixels.AsSpan()
        let sx = float32 canvas.Width / float32 bitmap.Width
        let sy = float32 canvas.Height / float32 bitmap.Height
        let mutable body = RectF.Empty
        let headLeft = float head.Left * float bitmap.Width
        let headRight = float head.Right * float bitmap.Width
        let headBottom = float head.Bottom * float bitmap.Height
        let mutable headTop = float head.Top

        for y = 0 to bitmap.Height - 1 do
            let mutable left, right = bitmap.Width, -1
            let row = y * bitmap.RowBytes
            let top = float32 y * sy
            let headY = float y * float canvas.Height
            let canRaiseHead = headY < headBottom && headY < headTop * float bitmap.Height

            for x = 0 to bitmap.Width - 1 do
                if pixels[row + x * 4 + 3] >= 26uy then
                    left <- min left x
                    right <- x

                    if
                        canRaiseHead
                        && float x * float canvas.Width < headRight
                        && float (x + 1) * float canvas.Width > headLeft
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

    let private buildPack
        (cancellation: CancellationToken)
        root
        (revision: IncrementalHash)
        version
        id
        displayName
        author
        licenseName
        licenseFile
        modelMatch
        (c: CanvasSize)
        (f: FaceRect)
        poseFiles
        (faceFiles: Map<string, Map<string, string>> option)
        overlayFiles
        =
        result {
            do! check (version = 1) "Unsupported companion schema_version."
            do! check (CompanionValidation.validId id) "Invalid companion ID."

            do!
                check
                    (not (String.IsNullOrWhiteSpace displayName)
                     && not (String.IsNullOrWhiteSpace author)
                     && not (String.IsNullOrWhiteSpace licenseName))
                    "Pack attribution must be non-empty."

            do!
                check
                    (c.Width > 0 && c.Height > 0 && c.Width <= 2048 && c.Height <= 2048)
                    "Invalid canvas dimensions (maximum 2048)."

            do!
                check
                    (f.X >= 0
                     && f.Y >= 0
                     && f.Width > 0
                     && f.Height > 0
                     && f.Width <= c.Width - f.X
                     && f.Height <= c.Height - f.Y
                     && Single.IsFinite f.RotationDeg)
                    "face_rect must fit inside canvas."

            let file limit relative =
                CompanionValidation.relativePath root relative
                |> Result.bind (CompanionValidation.regularFile limit)

            let! license = file (8L * 1024L * 1024L) licenseFile

            let poseKey value =
                PoseSlot.tryParse value |> ofOption ("Unknown pose: " + value)

            let canvas = RectF.Create(float32 c.Width, float32 c.Height)

            let face = RectF.Create(float32 f.X, float32 f.Y, float32 f.Width, float32 f.Height)

            let rotated = face.RotatedBounds f.RotationDeg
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
                poseFiles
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
                defaultArg faceFiles Map.empty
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
                defaultArg overlayFiles Map.empty
                |> Map.toList
                |> traverse (fun (key, value) ->
                    result {
                        let! overlay = EmoteOverlay.tryParse key |> ofOption ("Unknown overlay: " + key)
                        let! path, _ = png false value
                        return overlay, path
                    })

            return
                {
                    Id = id
                    DisplayName = displayName
                    Author = author
                    License = licenseName
                    ModelMatch = modelMatch
                    Assets =
                        {
                            LicensePath = license
                            RootDirectory = root
                            Revision = Convert.ToHexString(revision.GetHashAndReset())
                            Canvas = c
                            FaceRect = f
                            NaturalBounds = natural
                            HeadBounds = RectF(head.Left, headTop, head.Right, head.Bottom)
                            Poses = poses
                            Faces = Map.ofList faces
                            Overlays = Map.ofList overlays
                        }
                }
        }

    let private modelMatchFile = JsonCodec.list JsonCodec.string
    let private assetPathsFile = JsonCodec.map JsonCodec.string
    let private facesFile = JsonCodec.map assetPathsFile

    let private packFile cancellation root revision =
        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                JsonCodec.error path "must be an object"
            else
                let mutable versionSlot = ValueNone
                let mutable idSlot = ValueNone
                let mutable displayNameSlot = ValueNone
                let mutable authorSlot = ValueNone
                let mutable licenseSlot = ValueNone
                let mutable licenseFileSlot = ValueNone
                let mutable modelMatchSlot = ValueNone
                let mutable canvasSlot = ValueNone
                let mutable faceRectSlot = ValueNone
                let mutable posesSlot = ValueNone
                let mutable facesSlot = ValueNone
                let mutable overlaysSlot = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- JsonCodec.invalidPropertyName path
                    elif property.NameEquals "schema_version" then
                        failure <- JsonCodec.storeField path "schema_version" property.Value &versionSlot
                    elif property.NameEquals "id" then
                        failure <- JsonCodec.storeField path "id" property.Value &idSlot
                    elif property.NameEquals "display_name" then
                        failure <- JsonCodec.storeField path "display_name" property.Value &displayNameSlot
                    elif property.NameEquals "author" then
                        failure <- JsonCodec.storeField path "author" property.Value &authorSlot
                    elif property.NameEquals "license" then
                        failure <- JsonCodec.storeField path "license" property.Value &licenseSlot
                    elif property.NameEquals "license_file" then
                        failure <- JsonCodec.storeField path "license_file" property.Value &licenseFileSlot
                    elif property.NameEquals "model_match" then
                        failure <- JsonCodec.storeField path "model_match" property.Value &modelMatchSlot
                    elif property.NameEquals "canvas" then
                        failure <- JsonCodec.storeField path "canvas" property.Value &canvasSlot
                    elif property.NameEquals "face_rect" then
                        failure <- JsonCodec.storeField path "face_rect" property.Value &faceRectSlot
                    elif property.NameEquals "poses" then
                        failure <- JsonCodec.storeField path "poses" property.Value &posesSlot
                    elif property.NameEquals "faces" then
                        failure <- JsonCodec.storeField path "faces" property.Value &facesSlot
                    elif property.NameEquals "overlays" then
                        failure <- JsonCodec.storeField path "overlays" property.Value &overlaysSlot
                    else
                        failure <- JsonCodec.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let overlays =
                            JsonCodec.readOptional path "overlays" assetPathsFile overlaysSlot &failure

                        let faces = JsonCodec.readOptional path "faces" facesFile facesSlot &failure
                        let poses = JsonCodec.readPresent path "poses" assetPathsFile posesSlot &failure
                        let faceRect = JsonCodec.readPresent path "face_rect" faceFile faceRectSlot &failure
                        let canvas = JsonCodec.readPresent path "canvas" canvasFile canvasSlot &failure

                        let modelMatch =
                            JsonCodec.readPresent path "model_match" modelMatchFile modelMatchSlot &failure

                        let licenseFile =
                            JsonCodec.readPresent path "license_file" JsonCodec.string licenseFileSlot &failure

                        let license =
                            JsonCodec.readPresent path "license" JsonCodec.string licenseSlot &failure

                        let author =
                            JsonCodec.readPresent path "author" JsonCodec.string authorSlot &failure

                        let displayName =
                            JsonCodec.readPresent path "display_name" JsonCodec.string displayNameSlot &failure

                        let id = JsonCodec.readPresent path "id" JsonCodec.string idSlot &failure

                        let version =
                            JsonCodec.readPresent path "schema_version" JsonCodec.int versionSlot &failure

                        JsonCodec.checkRequired path "schema_version" versionSlot &failure
                        JsonCodec.checkRequired path "id" idSlot &failure
                        JsonCodec.checkRequired path "display_name" displayNameSlot &failure
                        JsonCodec.checkRequired path "author" authorSlot &failure
                        JsonCodec.checkRequired path "license" licenseSlot &failure
                        JsonCodec.checkRequired path "license_file" licenseFileSlot &failure
                        JsonCodec.checkRequired path "model_match" modelMatchSlot &failure
                        JsonCodec.checkRequired path "canvas" canvasSlot &failure
                        JsonCodec.checkRequired path "face_rect" faceRectSlot &failure
                        JsonCodec.checkRequired path "poses" posesSlot &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok(
                                buildPack
                                    cancellation
                                    root
                                    revision
                                    version
                                    id
                                    displayName
                                    author
                                    license
                                    licenseFile
                                    modelMatch
                                    canvas
                                    faceRect
                                    poses
                                    faces
                                    overlays
                            )
                    | name -> JsonCodec.fieldError path name "is not a known field"

        JsonCodec.codec (fun _ _ -> invalidOp "Companion manifests can only be decoded.") read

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

                return!
                    JsonCodec.decodeBytes 65536 (packFile cancellation root revision) (ReadOnlyMemory(bytes, 0, count))
                    |> Result.mapError string
                    |> Result.bind id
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

    let internal resolveForProvider mode model provider packs =
        let hint =
            provider
            |> Option.bind (fun (name, details) ->
                details
                |> Option.bind (fun (kind, endpoint) -> ProviderPresets.characterForKindAndEndpoint kind name endpoint))

        resolve mode model (provider |> Option.map fst) hint packs

[<NoComparison>]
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
                    SafeFs.withFileParent installed (fun parent name ->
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
