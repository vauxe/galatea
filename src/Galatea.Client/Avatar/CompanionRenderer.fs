namespace Galatea.Avatar

open System
open System.Collections.Generic
open System.IO
open SkiaSharp

[<Struct; NoComparison>]
type private CompanionRequestKey =
    {
        Assets: struct (string * string * string)
        Grid: struct (int * int * int * int)
        Pose: PoseSlot
        Face: string
        PreviousFace: string option
        Dissolve: float32
        Emote: EmoteOverlay
        Mode: CellDisplay
        FitCanvas: bool
        Silhouette: bool
        Color: StageColor
        Backdrop: struct (byte * byte * byte)
        Foreground: struct (byte * byte * byte)
    }

[<CustomEquality; NoComparison>]
type CompanionRenderRequest =
    {
        Pack: CompanionPack
        Pose: PoseSlot
        FaceKey: string
        PreviousFaceKey: string option
        DissolveProgress: float32
        Emote: EmoteOverlay
        EmotesEnabled: bool
        Columns: int
        Rows: int
        CellPixelWidth: int
        CellPixelHeight: int
        Mode: CellDisplay
        FitCanvas: bool
        Silhouette: bool
        Color: StageColor
        BackdropColor: struct (byte * byte * byte)
        ForegroundColor: struct (byte * byte * byte)
    }

    member internal this.DissolveStep =
        float32 (Math.Round(float this.DissolveProgress * 3.)) / 3.f

    member private this.Key =
        let progress = this.DissolveStep
        let previous = if progress = 1.f then None else this.PreviousFaceKey

        {
            Assets = this.Pack.Identity
            Grid = struct (this.Columns, this.Rows, this.CellPixelWidth, this.CellPixelHeight)
            Pose = this.Pose
            Face = this.FaceKey
            PreviousFace = previous
            Dissolve = if previous.IsNone then 1.f else progress
            Emote =
                if this.EmotesEnabled then
                    this.Emote
                else
                    EmoteOverlay.NoEmote
            Mode = this.Mode
            FitCanvas = this.FitCanvas
            Silhouette = this.Silhouette
            Color = this.Color
            Backdrop = this.BackdropColor
            Foreground = this.ForegroundColor
        }

    override this.GetHashCode() = this.Key.GetHashCode()

    override this.Equals(other: obj) =
        match other with
        | :? CompanionRenderRequest as request -> this.Key = request.Key
        | _ -> false

    interface IEquatable<CompanionRenderRequest> with
        member this.Equals(other) =
            match other with
            | null -> false
            | request -> this.Key = request.Key

[<Struct>]
type private CompanionFrameKey =
    {
        PackIdentity: struct (string * string * string)
        Pose: PoseSlot
        PosePath: string
        FacePath: string option
        PreviousFacePath: string option
        OverlayPath: string option
        CanvasWidth: int
        CanvasHeight: int
        FaceBounds: struct (int * int * int * int * float32)
        NaturalBounds: SKRect
        HeadBounds: SKRect
        Face: string
        PreviousFace: string option
        Dissolve: float32
        Emote: EmoteOverlay
        Columns: int
        Rows: int
        CellWidth: int
        CellHeight: int
        Mode: CellDisplay
        FitCanvas: bool
        Silhouette: bool
        Color: StageColor
        Backdrop: struct (byte * byte * byte)
        Foreground: struct (byte * byte * byte)
    }

module CompanionRenderer =
    let shouldRender columns rows =
        columns >= 20 && rows >= 8 && WorkerProtocol.validDimensions columns rows

    let internal placement (pack: CompanionPack) w h =
        let body, head = pack.NaturalBounds, pack.HeadBounds
        let fitHeight = h / body.Height

        let scale =
            min (max (w / body.Width) fitHeight) (min (1.35f * fitHeight) (min (w / head.Width) (h / head.Height)))

        let faceCenter = float32 pack.FaceRect.X + 0.5f * float32 pack.FaceRect.Width
        let centerX = (faceCenter + body.MidX) * 0.5f

        let left =
            max (-head.Left * scale) (min (w - head.Right * scale) (w * 0.5f - centerX * scale))

        let topEdge = min body.Top head.Top
        let breathingRoom = min (h * 0.015f) (max 0.f (h - (body.Bottom - topEdge) * scale))

        let targetTop =
            if scale < fitHeight then
                h - body.Bottom * scale
            else
                breathingRoom - topEdge * scale

        let top = max (-head.Top * scale) (min (h - head.Bottom * scale) targetTop)

        SKRect.Create(left, top, float32 pack.Canvas.Width * scale, float32 pack.Canvas.Height * scale)

/// A single render owner holds decoded bitmaps and immutable encoded frames.
type CompanionRenderer
    internal (capacity: int, templates: Lazy<GlyphFitter.Template array>, ?maxCachedFrameBytes: int64) =

    do
        if capacity < 1 then
            invalidArg "maxCachedFrames" "Cache capacity must be at least one."

    let frameBudget = defaultArg maxCachedFrameBytes (32L * 1024L * 1024L)

    let recent =
        LinkedList<struct (CompanionRenderRequest * TerminalFrame.Image * int64)>()

    let frames = Dictionary<CompanionFrameKey, LinkedListNode<_>>()
    let mutable scratch: SKBitmap option = None
    let mutable frameBytes = 0L

    let bitmaps =
        Dictionary<struct (string * string), struct (SKBitmap * LinkedListNode<struct (string * string)>)>()

    let bitmapOrder = LinkedList<struct (string * string)>()
    let mutable bitmapBytes = 0L
    let mutable disposed = false
    let mutable hits, misses = 0L, 0L
    let sampling = SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)

    let bitmap revision path =
        let key = struct (revision, path)

        match bitmaps.TryGetValue key with
        | true, struct (value, node) ->
            bitmapOrder.Remove node
            bitmapOrder.AddFirst node
            value
        | _ ->
            match CompanionValidation.regularFile (8L * 1024L * 1024L) path with
            | Error reason -> raise (InvalidDataException reason)
            | Ok _ -> ()

            let value =
                CompanionValidation.decodePng (File.ReadAllBytes path)
                |> Result.defaultWith (fun reason -> raise (InvalidDataException reason))

            let size = int64 value.ByteCount

            while bitmaps.Count > 0
                  && (bitmaps.Count >= 16 || bitmapBytes + size > 64L * 1024L * 1024L) do
                let oldPath = (bitmapOrder.Last |> nonNull).Value
                bitmapOrder.RemoveLast()
                let struct (old, _) = bitmaps[oldPath]
                bitmapBytes <- bitmapBytes - int64 old.ByteCount
                bitmaps.Remove oldPath |> ignore
                old.Dispose()

            bitmaps.Add(key, struct (value, bitmapOrder.AddFirst key))
            bitmapBytes <- bitmapBytes + size
            value

    let facePath (req: CompanionRenderRequest) (key: string) =
        req.Pack.Faces.TryFind req.Pose
        |> Option.bind (fun variants ->
            let emotion = key.Split('_')[0]

            variants.TryFind key
            |> Option.orElseWith (fun () -> variants.TryFind(emotion + "_open"))
            |> Option.orElseWith (fun () -> variants.TryFind emotion))

    let drawBitmap revision (canvas: SKCanvas) path (rect: SKRect) (paint: SKPaint) =
        use image = SKImage.FromBitmap(bitmap revision path)
        canvas.DrawImage(image, rect, sampling, paint)

    let faceRectangle (face: FaceRect) =
        SKRect(float32 face.X, float32 face.Y, float32 (face.X + face.Width), float32 (face.Y + face.Height))

    let overlayRectangle width (face: SKRect) =
        SKRect(
            face.Right,
            max 0.f (face.Top - face.Height * 0.25f),
            min (float32 width) (face.Right + face.Width * 0.3f),
            face.Top + face.Height * 0.25f
        )

    let emoteAnchor width (face: SKRect) =
        struct (min (float32 width - 8.f) (face.Right + 5.f), max 8.f face.Top)

    let traceSweatdrop (path: SKPath) x y =
        path.MoveTo(x, y)
        path.CubicTo(x - 8.f, y + 12.f, x + 8.f, y + 12.f, x, y)

    let sparkleBounds x y = SKRect(x - 5.f, y, x + 5.f, y + 10.f)

    let zBounds x y i =
        let left, top = x - float32 i * 5.f, y - float32 i * 7.f
        SKRect(left, top, left + 5.f, top + 5.f)

    let canvasChanges (old: CompanionRenderRequest) (req: CompanionRenderRequest) =
        let pack = req.Pack
        let face = faceRectangle pack.FaceRect
        let mutable dirty = SKRectI.Empty

        let add (bounds: SKRect) =
            if bounds.Width > 0.f && bounds.Height > 0.f then
                // Two canvas pixels cover the antialias fringe and the 1.5 px emote stroke.
                let rect =
                    SKRectI(
                        max 0 (int (floor bounds.Left) - 2),
                        max 0 (int (floor bounds.Top) - 2),
                        min pack.Canvas.Width (int (ceil bounds.Right) + 2),
                        min pack.Canvas.Height (int (ceil bounds.Bottom) + 2)
                    )

                if rect.Width > 0 && rect.Height > 0 then
                    dirty <- if dirty.IsEmpty then rect else SKRectI.Union(dirty, rect)

        if
            old.FaceKey <> req.FaceKey
            || old.PreviousFaceKey <> req.PreviousFaceKey
            || old.DissolveProgress <> req.DissolveProgress
        then
            let rotation =
                SKMatrix.CreateRotationDegrees(pack.FaceRect.RotationDeg, face.MidX, face.MidY)

            add (rotation.MapRect face)

        let addEmote emote =
            if emote <> EmoteOverlay.NoEmote then
                if pack.Overlays.ContainsKey emote then
                    add (overlayRectangle pack.Canvas.Width face)
                else
                    let struct (x, y) = emoteAnchor pack.Canvas.Width face

                    match emote with
                    | EmoteOverlay.Sweatdrop ->
                        use path = new SKPath()
                        traceSweatdrop path x y
                        add path.TightBounds
                    | EmoteOverlay.Sparkle -> add (sparkleBounds x y)
                    | EmoteOverlay.SleepZzz ->
                        add (zBounds x y 0)
                        add (zBounds x y 1)
                    | EmoteOverlay.NoEmote -> ()

        if old.Emote <> req.Emote then
            addEmote old.Emote
            addEmote req.Emote

        dirty

    let compose (req: CompanionRenderRequest) (working: SKBitmap) =
        let pack = req.Pack
        let drawBitmap = drawBitmap pack.AssetRevision
        use canvas = new SKCanvas(working)
        canvas.Clear SKColors.Transparent
        use paint = new SKPaint(IsAntialias = true)
        drawBitmap canvas pack.Poses[req.Pose] (SKRect(0.f, 0.f, float32 working.Width, float32 working.Height)) paint
        let face = pack.FaceRect

        let rect = faceRectangle face
        // Mask the whole face layer once so dissolve endpoints retain the same edge opacity.
        canvas.SaveLayer() |> ignore
        canvas.Save() |> ignore
        canvas.RotateDegrees(face.RotationDeg, rect.MidX, rect.MidY)

        let drawFace key alpha =
            facePath req key
            |> Option.iter (fun path ->
                paint.Color <- SKColors.White.WithAlpha(byte (Math.Clamp(alpha, 0.f, 1.f) * 255.f))
                drawBitmap canvas path rect paint)

        let blending = req.PreviousFaceKey.IsSome && req.DissolveProgress < 0.99f

        if blending then
            req.PreviousFaceKey
            |> Option.iter (fun key -> drawFace key (1.f - req.DissolveProgress))

            paint.BlendMode <- SKBlendMode.Plus
            drawFace req.FaceKey req.DissolveProgress
            paint.BlendMode <- SKBlendMode.SrcOver
        else
            drawFace req.FaceKey 1.f

        use maskPaint = new SKPaint(BlendMode = SKBlendMode.DstIn, IsAntialias = true)
        let feather = min 3.f (float32 (min face.Width face.Height) * 0.05f)

        use horizontal =
            SKShader.CreateLinearGradient(
                SKPoint(rect.Left, rect.Top),
                SKPoint(rect.Right, rect.Top),
                [| SKColors.Transparent; SKColors.White; SKColors.White; SKColors.Transparent |],
                [| 0.f; feather / rect.Width; 1.f - feather / rect.Width; 1.f |],
                SKShaderTileMode.Clamp
            )

        maskPaint.Shader <- horizontal
        canvas.DrawRect(rect, maskPaint)

        use vertical =
            SKShader.CreateLinearGradient(
                SKPoint(rect.Left, rect.Top),
                SKPoint(rect.Left, rect.Bottom),
                [| SKColors.Transparent; SKColors.White; SKColors.White; SKColors.Transparent |],
                [| 0.f; feather / rect.Height; 1.f - feather / rect.Height; 1.f |],
                SKShaderTileMode.Clamp
            )

        maskPaint.Shader <- vertical
        canvas.DrawRect(rect, maskPaint)
        canvas.Restore()
        canvas.Restore()
        paint.Color <- SKColors.White

        if req.EmotesEnabled && req.Emote <> EmoteOverlay.NoEmote then
            match pack.Overlays.TryFind req.Emote with
            | Some path -> drawBitmap canvas path (overlayRectangle working.Width rect) paint
            | None ->
                let struct (x, y) = emoteAnchor working.Width rect
                paint.Color <- SKColor(150uy, 202uy, 224uy, 225uy)
                paint.StrokeWidth <- 1.5f

                match req.Emote with
                | EmoteOverlay.Sweatdrop ->
                    use path = new SKPath()
                    traceSweatdrop path x y
                    canvas.DrawPath(path, paint)
                | EmoteOverlay.Sparkle ->
                    let bounds = sparkleBounds x y
                    paint.Color <- SKColor(245uy, 217uy, 143uy, 230uy)
                    canvas.DrawLine(bounds.Left, y + 5.f, bounds.Right, y + 5.f, paint)
                    canvas.DrawLine(x, bounds.Top, x, bounds.Bottom, paint)
                | EmoteOverlay.SleepZzz ->
                    for i in 0..1 do
                        let bounds = zBounds x y i
                        canvas.DrawLine(bounds.Left, bounds.Top, bounds.Right, bounds.Top, paint)
                        canvas.DrawLine(bounds.Right, bounds.Top, bounds.Left, bounds.Bottom, paint)
                        canvas.DrawLine(bounds.Left, bounds.Bottom, bounds.Right, bounds.Bottom, paint)
                | EmoteOverlay.NoEmote -> ()

    let frameGeometry (req: CompanionRenderRequest) =
        struct (req.Pack.AssetRevision,
                req.Pose,
                req.Columns,
                req.Rows,
                req.CellPixelWidth,
                req.CellPixelHeight,
                req.Mode,
                req.FitCanvas,
                req.Silhouette,
                req.Color,
                req.BackdropColor,
                req.ForegroundColor)

    let frameKey (req: CompanionRenderRequest) =
        {
            PackIdentity = req.Pack.Identity
            Pose = req.Pose
            PosePath = req.Pack.Poses[req.Pose]
            FacePath = facePath req req.FaceKey
            PreviousFacePath = req.PreviousFaceKey |> Option.bind (facePath req)
            OverlayPath = req.Pack.Overlays.TryFind req.Emote
            CanvasWidth = req.Pack.Canvas.Width
            CanvasHeight = req.Pack.Canvas.Height
            FaceBounds =
                struct (req.Pack.FaceRect.X,
                        req.Pack.FaceRect.Y,
                        req.Pack.FaceRect.Width,
                        req.Pack.FaceRect.Height,
                        req.Pack.FaceRect.RotationDeg)
            NaturalBounds = req.Pack.NaturalBounds
            HeadBounds = req.Pack.HeadBounds
            Face = req.FaceKey
            PreviousFace = req.PreviousFaceKey
            Dissolve = req.DissolveProgress
            Emote = req.Emote
            Columns = req.Columns
            Rows = req.Rows
            CellWidth = req.CellPixelWidth
            CellHeight = req.CellPixelHeight
            Mode = req.Mode
            FitCanvas = req.FitCanvas
            Silhouette = req.Silhouette
            Color = req.Color
            Backdrop = req.BackdropColor
            Foreground = req.ForegroundColor
        }

    let workingBitmap (req: CompanionRenderRequest) =
        match scratch with
        | Some bitmap when bitmap.Width = req.Pack.Canvas.Width && bitmap.Height = req.Pack.Canvas.Height -> bitmap
        | previous ->
            previous |> Option.iter _.Dispose()

            let bitmap =
                new SKBitmap(req.Pack.Canvas.Width, req.Pack.Canvas.Height, SKColorType.Rgba8888, SKAlphaType.Premul)

            scratch <- Some bitmap
            bitmap

    let mutable incrementalFrames = 0L

    let renderFrame (req: CompanionRenderRequest) =
        let working = workingBitmap req

        let w = float32 (req.Columns * req.CellPixelWidth)
        let h = float32 (req.Rows * req.CellPixelHeight)

        let placement =
            if req.FitCanvas then
                let scale = min (w / float32 working.Width) (h / float32 working.Height)
                let width, height = float32 working.Width * scale, float32 working.Height * scale
                SKRect.Create((w - width) * 0.5f, (h - height) * 0.5f, width, height)
            else
                CompanionRenderer.placement req.Pack w h

        let geometry = frameGeometry req
        let mutable next = recent.First
        let mutable previous = ValueNone

        while not (isNull next) do
            let node = nonNull next
            let struct (old, image, _) = node.Value

            if obj.ReferenceEquals(old.Pack, req.Pack) && frameGeometry old = geometry then
                let dirty = canvasChanges old req

                let region =
                    if dirty.IsEmpty then
                        SKRectI.Empty
                    else
                        CompanionEncoder.affectedCells
                            working
                            placement
                            req.CellPixelWidth
                            req.CellPixelHeight
                            req.Mode
                            req.Columns
                            req.Rows
                            dirty

                if max 0 region.Width * max 0 region.Height * 4 < req.Columns * req.Rows * 3 then
                    previous <- ValueSome(struct (image, region))

                next <- null
            else
                next <- node.Next

        let size = int64 req.Columns * int64 req.Rows * 5L * int64 sizeof<uint32>

        match previous with
        | ValueSome(struct (image, region)) when region.Width <= 0 || region.Height <= 0 -> image, size
        | _ ->
            compose req working
            use cells = new CellFrame(req.Columns, req.Rows)

            let region =
                match previous with
                | ValueSome(struct (image, region)) ->
                    image.CopyWordsTo(cells.Buffer.AsSpan())
                    region
                | ValueNone -> SKRectI(0, 0, req.Columns, req.Rows)

            CompanionEncoder.encodeRegion
                templates
                working
                placement
                req.CellPixelWidth
                req.CellPixelHeight
                req.Mode
                req.Color
                req.Silhouette
                req.BackdropColor
                req.ForegroundColor
                cells
                region

            if previous.IsSome then
                incrementalFrames <- incrementalFrames + 1L

            TerminalFrame.Image cells, size

    new(?maxCachedFrames: int) = new CompanionRenderer(defaultArg maxCachedFrames 64, CompanionEncoder.packagedAtlas)

    member _.CacheHits = hits
    member _.CacheMisses = misses
    member _.CachedCount = frames.Count
    member internal _.IncrementalFrames = incrementalFrames

    member _.Render(request: CompanionRenderRequest) =
        ObjectDisposedException.ThrowIf(disposed, "CompanionRenderer")
        WorkerProtocol.dimensions request.Columns request.Rows |> ignore

        if
            request.CellPixelWidth < 1
            || request.CellPixelWidth > 128
            || request.CellPixelHeight < 1
            || request.CellPixelHeight > 255
            || not (Single.IsFinite request.DissolveProgress)
            || request.DissolveProgress < 0.f
            || request.DissolveProgress > 1.f
        then
            invalidArg "request" "Invalid companion render dimensions or dissolve progress."

        let pose =
            if request.Pack.Poses.ContainsKey request.Pose then
                request.Pose
            else
                PoseSlot.Natural

        let progress = request.DissolveStep

        let req =
            { request with
                Pose = pose
                DissolveProgress = progress
                PreviousFaceKey = if progress >= 0.99f then None else request.PreviousFaceKey
                Emote =
                    if request.EmotesEnabled then
                        request.Emote
                    else
                        EmoteOverlay.NoEmote
            }

        let key = frameKey req

        match frames.TryGetValue key with
        | true, node ->
            hits <- hits + 1L
            recent.Remove node
            recent.AddFirst node
            let struct (_, image, _) = node.Value
            image
        | _ ->
            misses <- misses + 1L

            let image, size = renderFrame req
            let node = recent.AddFirst(struct (req, image, size))
            frames.Add(key, node)
            frameBytes <- frameBytes + size

            while frames.Count > 1 && (frames.Count > capacity || frameBytes > frameBudget) do
                let struct (old, _, oldSize) = (recent.Last |> nonNull).Value
                frames.Remove(frameKey old) |> ignore
                recent.RemoveLast()
                frameBytes <- frameBytes - oldSize

            image

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true

                for struct (value, _) in bitmaps.Values do
                    value.Dispose()

                scratch |> Option.iter _.Dispose()
                scratch <- None
                bitmaps.Clear()
                bitmapOrder.Clear()
                bitmapBytes <- 0L
                frames.Clear()
                recent.Clear()
                frameBytes <- 0L
