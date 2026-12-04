namespace Galatea.Avatar

open System
open System.Collections.Generic
open System.IO
open System.Numerics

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
        NaturalBounds: RectF
        HeadBounds: RectF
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

        RectF.Create(left, top, float32 pack.Canvas.Width * scale, float32 pack.Canvas.Height * scale)

/// Pixel coordinates refer to centers. Filter footprints widen to cover source pixels when reducing.
module internal Raster =
    let private read (image: RgbaBitmap) x y =
        let i = y * image.RowBytes + x * 4
        let p = image.Pixels
        Vector4(float32 p[i], float32 p[i + 1], float32 p[i + 2], float32 p[i + 3])

    let private footprint center scale limit =
        if scale <= 1.f then
            let p = center - 0.5f
            let left = floor p
            struct (max 0 (int left), min (limit - 1) (int left + 1), p - left)
        else
            let left = max 0.f (center - scale * 0.5f)
            let right = min (float32 limit) (center + scale * 0.5f)
            struct (int left, min (limit - 1) (int (ceil right) - 1), left)

    let private weight first last fraction center scale index =
        if first = last then
            1.f
        elif scale <= 1.f then
            if index = first then 1.f - fraction else fraction
        else
            let right = center + scale * 0.5f
            (min right (float32 index + 1.f) - max fraction (float32 index)) / scale

    let private sample (image: RgbaBitmap) (rect: RectF) x y =
        let sx, sy = float32 image.Width / rect.Width, float32 image.Height / rect.Height
        let cx, cy = (x - rect.Left) * sx, (y - rect.Top) * sy
        let struct (x0, x1, fx) = footprint cx sx image.Width
        let struct (y0, y1, fy) = footprint cy sy image.Height
        let mutable red, green, blue, alpha, total = 0., 0., 0., 0., 0.
        let pixels = image.Pixels

        for row = y0 to y1 do
            let wy = float (weight y0 y1 fy cy sy row)

            for col = x0 to x1 do
                let w = wy * float (weight x0 x1 fx cx sx col)
                let i = row * image.RowBytes + col * 4
                red <- red + float pixels[i] * w
                green <- green + float pixels[i + 1] * w
                blue <- blue + float pixels[i + 2] * w
                alpha <- alpha + float pixels[i + 3] * w
                total <- total + w

        Vector4(float32 (red / total), float32 (green / total), float32 (blue / total), float32 (alpha / total))

    let private floorChannels (v: Vector4) =
        Vector4(floor v.X, floor v.Y, floor v.Z, floor v.W)

    // Premultiplied RGBA8888 rounds at each layer store. The integer blend
    // multiply preserves both endpoints for every byte channel.
    let private scaleByte (color: Vector4) alpha =
        floorChannels ((color * alpha + Vector4(255.f)) / 256.f)

    let private rounded (color: Vector4) = floorChannels (color + Vector4(0.5f))

    let private over (target: RgbaBitmap) x y (source: Vector4) =
        let src = rounded source
        let pixel = src + scaleByte (read target x y) (255.f - src.W)
        let i = y * target.RowBytes + x * 4

        let channel v =
            byte (Math.Clamp(int (v + 0.5f), 0, 255))

        target.Pixels[i] <- channel pixel.X
        target.Pixels[i + 1] <- channel pixel.Y
        target.Pixels[i + 2] <- channel pixel.Z
        target.Pixels[i + 3] <- channel pixel.W

    let private visit (target: RgbaBitmap) (bounds: RectF) draw =
        for y = max 0 (int (floor bounds.Top)) to min target.Height (int (ceil bounds.Bottom)) - 1 do
            for x = max 0 (int (floor bounds.Left)) to min target.Width (int (ceil bounds.Right)) - 1 do
                draw x y (float32 x + 0.5f) (float32 y + 0.5f)

    let sprite target (rect: RectF) source =
        visit target rect (fun x y px py ->
            if px >= rect.Left && px < rect.Right && py >= rect.Top && py < rect.Bottom then
                over target x y (sample source rect px py))

    let face target (rect: RectF) degrees previous current progress =
        let radians = MathF.PI * (degrees % 360.f / 180.f)
        let c, s = cos radians, sin radians
        let feather = min 3.f (min rect.Width rect.Height * 0.05f)
        let opacity a = float32 (int (a * 255.f))

        let layer img alpha x y =
            match img with
            | Some source -> scaleByte (rounded (sample source rect x y)) (opacity alpha)
            | None -> Vector4.Zero

        visit target (rect.RotatedBounds degrees) (fun x y px py ->
            let dx, dy = px - rect.MidX, py - rect.MidY
            let u, v = rect.MidX + c * dx + s * dy, rect.MidY - s * dx + c * dy

            if u >= rect.Left && u < rect.Right && v >= rect.Top && v < rect.Bottom then
                let color = layer previous (1.f - progress) u v + layer current progress u v
                let horizontal = min 1.f (min (u - rect.Left) (rect.Right - u) / feather)
                let vertical = min 1.f (min (v - rect.Top) (rect.Bottom - v) / feather)

                let mask (layer: Vector4) (coverage: float32) =
                    rounded (layer * (floor (coverage * 255.f + 0.5f) / 255.f))

                over target x y (mask (mask color horizontal) vertical))

    let emote target kind x y =
        let z dx dy =
            dx >= 0.f
            && dx <= 5.f
            && (abs dy <= 0.75f
                || abs (dy - 5.f) <= 0.75f
                || (dy >= 0.f && dy <= 5.f && abs (dx + dy - 5.f) <= 1.06f))

        let inside dx dy =
            match kind with
            | EmoteOverlay.Sweatdrop -> dy >= 0.f && dy <= 9.f && abs dx <= 2.f / 3.f * dy * sqrt (1.f - dy / 9.f)
            | EmoteOverlay.Sparkle ->
                (abs dx <= 5.f && abs (dy - 5.f) <= 0.75f)
                || (abs dx <= 0.75f && dy >= 0.f && dy <= 10.f)
            | EmoteOverlay.SleepZzz -> z dx dy || z (dx + 5.f) (dy + 7.f)
            | EmoteOverlay.NoEmote -> false

        let straight =
            if kind = EmoteOverlay.Sparkle then
                Vector4(245.f, 217.f, 143.f, 230.f)
            else
                Vector4(150.f, 202.f, 224.f, 225.f)

        let color =
            Vector4(straight.X, straight.Y, straight.Z, 255.f) * (straight.W / 255.f)

        visit target (RectF(x - 6.f, y - 8.f, x + 6.f, y + 11.f)) (fun ix iy px py ->
            let mutable count = 0

            for sy = 0 to 3 do
                for sx = 0 to 3 do
                    if inside (px - x + (float32 sx - 1.5f) * 0.25f) (py - y + (float32 sy - 1.5f) * 0.25f) then
                        count <- count + 1

            if count > 0 then
                over target ix iy (color * (float32 count / 16.f)))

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
    let mutable scratch: RgbaBitmap option = None
    let mutable frameBytes = 0L

    let bitmaps =
        Dictionary<struct (string * string), struct (RgbaBitmap * LinkedListNode<struct (string * string)>)>()

    let bitmapOrder = LinkedList<struct (string * string)>()
    let mutable bitmapBytes = 0L
    let mutable disposed = false
    let mutable hits, misses = 0L, 0L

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

            let size = int64 value.Pixels.Length

            while bitmaps.Count > 0
                  && (bitmaps.Count >= 16 || bitmapBytes + size > 64L * 1024L * 1024L) do
                let oldPath = (bitmapOrder.Last |> nonNull).Value
                bitmapOrder.RemoveLast()
                let struct (old, _) = bitmaps[oldPath]
                bitmapBytes <- bitmapBytes - int64 old.Pixels.Length
                bitmaps.Remove oldPath |> ignore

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

    let faceRectangle (face: FaceRect) =
        RectF(float32 face.X, float32 face.Y, float32 (face.X + face.Width), float32 (face.Y + face.Height))

    let overlayRectangle width (face: RectF) =
        RectF(
            face.Right,
            max 0.f (face.Top - face.Height * 0.25f),
            min (float32 width) (face.Right + face.Width * 0.3f),
            face.Top + face.Height * 0.25f
        )

    let emoteAnchor width (face: RectF) =
        struct (min (float32 width - 8.f) (face.Right + 5.f), max 8.f face.Top)

    let sparkleBounds x y = RectF(x - 5.f, y, x + 5.f, y + 10.f)

    let zBounds x y i =
        let left, top = x - float32 i * 5.f, y - float32 i * 7.f
        RectF(left, top, left + 5.f, top + 5.f)

    let canvasChanges (old: CompanionRenderRequest) (req: CompanionRenderRequest) =
        let pack = req.Pack
        let face = faceRectangle pack.FaceRect
        let mutable dirty = RectI.Empty

        let add (bounds: RectF) =
            if bounds.Width > 0.f && bounds.Height > 0.f then
                // Two canvas pixels cover the antialias fringe and the 1.5 px emote stroke.
                let rect =
                    RectI(
                        max 0 (int (floor bounds.Left) - 2),
                        max 0 (int (floor bounds.Top) - 2),
                        min pack.Canvas.Width (int (ceil bounds.Right) + 2),
                        min pack.Canvas.Height (int (ceil bounds.Bottom) + 2)
                    )

                if rect.Width > 0 && rect.Height > 0 then
                    dirty <- if dirty.IsEmpty then rect else RectI.Union(dirty, rect)

        if
            old.FaceKey <> req.FaceKey
            || old.PreviousFaceKey <> req.PreviousFaceKey
            || old.DissolveProgress <> req.DissolveProgress
        then
            add (face.RotatedBounds pack.FaceRect.RotationDeg)

        let addEmote emote =
            if emote <> EmoteOverlay.NoEmote then
                if pack.Overlays.ContainsKey emote then
                    add (overlayRectangle pack.Canvas.Width face)
                else
                    let struct (x, y) = emoteAnchor pack.Canvas.Width face

                    match emote with
                    | EmoteOverlay.Sweatdrop -> add (RectF(x - 3.f, y, x + 3.f, y + 9.f))
                    | EmoteOverlay.Sparkle -> add (sparkleBounds x y)
                    | EmoteOverlay.SleepZzz ->
                        add (zBounds x y 0)
                        add (zBounds x y 1)
                    | EmoteOverlay.NoEmote -> ()

        if old.Emote <> req.Emote then
            addEmote old.Emote
            addEmote req.Emote

        dirty

    let compose (req: CompanionRenderRequest) (working: RgbaBitmap) =
        let pack = req.Pack
        let asset = bitmap pack.AssetRevision
        let pose = asset pack.Poses[req.Pose]

        if pose.Width = working.Width && pose.Height = working.Height then
            Array.Copy(pose.Pixels, working.Pixels, working.Pixels.Length)
        else
            Array.Clear working.Pixels
            Raster.sprite working (RectF.Create(float32 working.Width, float32 working.Height)) pose

        let rect = faceRectangle pack.FaceRect
        let face key = facePath req key |> Option.map asset
        let previous = req.PreviousFaceKey |> Option.bind face
        let current = face req.FaceKey

        if current.IsSome || previous.IsSome then
            let progress =
                if req.PreviousFaceKey.IsSome then
                    req.DissolveProgress
                else
                    1.f

            Raster.face working rect pack.FaceRect.RotationDeg previous current progress

        if req.EmotesEnabled && req.Emote <> EmoteOverlay.NoEmote then
            match pack.Overlays.TryFind req.Emote with
            | Some path -> Raster.sprite working (overlayRectangle working.Width rect) (asset path)
            | None ->
                let struct (x, y) = emoteAnchor working.Width rect
                Raster.emote working req.Emote x y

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
        | _ ->

            let bitmap = RgbaBitmap(req.Pack.Canvas.Width, req.Pack.Canvas.Height)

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
                RectF.Create((w - width) * 0.5f, (h - height) * 0.5f, width, height)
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
                        RectI.Empty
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
                | ValueNone -> RectI(0, 0, req.Columns, req.Rows)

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

                scratch <- None
                bitmaps.Clear()
                bitmapOrder.Clear()
                bitmapBytes <- 0L
                frames.Clear()
                recent.Clear()
                frameBytes <- 0L
