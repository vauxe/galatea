namespace Galatea.Avatar

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.Text
open SkiaSharp
open Galatea.Terminal

type CompanionRenderRequest =
    { Pack: CompanionPack
      Pose: PoseSlot
      FaceKey: string
      PreviousFaceKey: string option
      DissolveProgress: float32
      Emote: EmoteOverlay
      EmotesEnabled: bool
      OffsetX: int
      OffsetY: int
      Columns: int
      Rows: int
      CellPixelWidth: int
      CellPixelHeight: int
      Mode: AvatarRenderMode
      BackdropColor: struct (byte * byte * byte)
      Scrims: GraphicsScrim list }

module CompanionRenderer =
    let shouldRender columns rows = columns >= 64 && rows >= 12

/// A single render owner holds decoded bitmaps and immutable encoded frames.
type CompanionRenderer(?maxCachedFrames: int) =
    let capacity = defaultArg maxCachedFrames 64

    do
        if capacity < 1 then
            invalidArg "maxCachedFrames" "Cache capacity must be at least one."

    let frames =
        Dictionary<CompanionRenderRequest, LinkedListNode<CompanionRenderRequest * TerminalFrame.Image>>()

    let recent = LinkedList<CompanionRenderRequest * TerminalFrame.Image>()
    let bitmaps = Dictionary<struct (string * string), SKBitmap>()
    let bitmapOrder = Queue<struct (string * string)>()
    let mutable bitmapBytes = 0L
    let mutable disposed = false
    let mutable hits, misses = 0L, 0L
    let sixel = SixelCodec.Encoder()
    let sampling = SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)

    let bitmap revision path =
        let key = struct (revision, path)

        match bitmaps.TryGetValue key with
        | true, value -> value
        | _ ->
            match CompanionValidation.regularFile (8L * 1024L * 1024L) path with
            | Error reason -> raise (InvalidDataException reason)
            | Ok _ -> ()

            let value =
                CompanionValidation.decodePng (File.ReadAllBytes path)
                |> Result.defaultWith (fun reason -> raise (InvalidDataException reason))

            let size = int64 value.ByteCount

            while bitmaps.Count >= 16 || bitmapBytes + size > 64L * 1024L * 1024L do
                let oldPath = bitmapOrder.Dequeue()
                let old = bitmaps[oldPath]
                bitmapBytes <- bitmapBytes - int64 old.ByteCount
                bitmaps.Remove oldPath |> ignore
                old.Dispose()

            bitmaps.Add(key, value)
            bitmapOrder.Enqueue key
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

    let compose (req: CompanionRenderRequest) width height =
        let pack = req.Pack
        let drawBitmap = drawBitmap pack.AssetRevision

        use working =
            new SKBitmap(pack.Canvas.Width, pack.Canvas.Height, SKColorType.Rgba8888, SKAlphaType.Premul)

        use canvas = new SKCanvas(working)
        canvas.Clear SKColors.Transparent
        use paint = new SKPaint(IsAntialias = true)
        drawBitmap canvas pack.Poses[req.Pose] (SKRect(0.f, 0.f, float32 working.Width, float32 working.Height)) paint
        let face = pack.FaceRect

        let rect =
            SKRect(float32 face.X, float32 face.Y, float32 (face.X + face.Width), float32 (face.Y + face.Height))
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
            | Some path ->
                drawBitmap
                    canvas
                    path
                    (SKRect(
                        rect.Right,
                        max 0.f (rect.Top - rect.Height * 0.25f),
                        min (float32 working.Width) (rect.Right + rect.Width * 0.3f),
                        rect.Top + rect.Height * 0.25f
                    ))
                    paint
            | None ->
                let x = min (float32 working.Width - 8.f) (rect.Right + 5.f)
                let y = max 8.f rect.Top
                paint.Color <- SKColor(150uy, 202uy, 224uy, 225uy)
                paint.StrokeWidth <- 1.5f

                match req.Emote with
                | EmoteOverlay.Sweatdrop ->
                    use path = new SKPath()
                    path.MoveTo(x, y)
                    path.CubicTo(x - 8.f, y + 12.f, x + 8.f, y + 12.f, x, y)
                    canvas.DrawPath(path, paint)
                | EmoteOverlay.Sparkle ->
                    paint.Color <- SKColor(245uy, 217uy, 143uy, 230uy)
                    canvas.DrawLine(x - 5.f, y + 5.f, x + 5.f, y + 5.f, paint)
                    canvas.DrawLine(x, y, x, y + 10.f, paint)
                | EmoteOverlay.SleepZzz ->
                    for i in 0..1 do
                        let left, top = x - float32 i * 5.f, y - float32 i * 7.f
                        canvas.DrawLine(left, top, left + 5.f, top, paint)
                        canvas.DrawLine(left + 5.f, top, left, top + 5.f, paint)
                        canvas.DrawLine(left, top + 5.f, left + 5.f, top + 5.f, paint)
                | EmoteOverlay.NoEmote -> ()

        let target = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)

        try
            use stage = new SKCanvas(target)
            stage.Clear SKColors.Transparent

            let scale =
                min (float32 width / float32 working.Width) (float32 height / float32 working.Height)

            let w, h = float32 working.Width * scale, float32 working.Height * scale

            let offsetScale =
                if req.Mode = AvatarRenderMode.Graphics then
                    min
                        (float32 width / float32 (req.Columns * req.CellPixelWidth))
                        (float32 height / float32 (req.Rows * req.CellPixelHeight))
                else
                    1.f

            let left, top =
                (float32 width - w) * 0.5f + float32 req.OffsetX * offsetScale,
                float32 height - h + float32 req.OffsetY * offsetScale

            use image = SKImage.FromBitmap working
            paint.Color <- SKColors.White
            stage.DrawImage(image, SKRect(left, top, left + w, top + h), sampling, paint)

            let hitAlpha =
                Array.init (width * height) (fun index -> target.GetPixel(index % width, index / width).Alpha)

            for scrim in req.Scrims do
                let struct (r, g, b) = scrim.Tint
                paint.Color <- SKColor(r, g, b, byte (scrim.Amount * 255.))

                let cellWidth, cellHeight =
                    if req.Mode = AvatarRenderMode.Sixel then
                        float32 req.CellPixelWidth, float32 req.CellPixelHeight
                    else
                        float32 width / float32 req.Columns, float32 height / float32 req.Rows

                stage.DrawRect(
                    SKRect(
                        float32 scrim.Column * cellWidth,
                        float32 scrim.Row * cellHeight,
                        float32 (scrim.Column + scrim.Columns) * cellWidth,
                        float32 (scrim.Row + scrim.Rows) * cellHeight
                    ),
                    paint
                )

            target, hitAlpha
        with _ ->
            target.Dispose()
            reraise ()

    let encode (req: CompanionRenderRequest) (pixels: SKBitmap) (hitAlpha: byte array) =
        let struct (br, bg, bb) = req.BackdropColor

        let packed r g b =
            (uint32 r <<< 16) ||| (uint32 g <<< 8) ||| uint32 b

        let backdrop = packed br bg bb

        let sample x0 y0 x1 y1 =
            let n = float (max 1 (x1 - x0) * max 1 (y1 - y0))
            let mutable r, g, b, a = float br * n, float bg * n, float bb * n, 0.

            for y = y0 to min (pixels.Height - 1) (max y0 (y1 - 1)) do
                for x = x0 to min (pixels.Width - 1) (max x0 (x1 - 1)) do
                    let color = pixels.GetPixel(x, y)
                    let alpha = float color.Alpha / 255.
                    r <- r + (float color.Red - float br) * alpha
                    g <- g + (float color.Green - float bg) * alpha
                    b <- b + (float color.Blue - float bb) * alpha
                    a <- a + alpha

            struct (r / n, g / n, b / n, a / n)

        let graphics, format =
            match req.Mode with
            | AvatarRenderMode.Graphics ->
                use image = SKImage.FromBitmap pixels
                use data = image.Encode(SKEncodedImageFormat.Png, 100)
                Some(Convert.ToBase64String(data.ToArray())), GraphicsFormat.KittyPng
            | AvatarRenderMode.Sixel ->
                let samples = Array.zeroCreate<uint32> (pixels.Width * pixels.Height * 2)

                for y = 0 to pixels.Height - 1 do
                    for x = 0 to pixels.Width - 1 do
                        let struct (r, g, b, _) = sample x y (x + 1) (y + 1)
                        samples[(y * pixels.Width + x) * 2] <- uint32 r ||| (uint32 g <<< 8) ||| (uint32 b <<< 16)

                let struct (bytes, count) = sixel.EncodeUtf8 pixels.Width pixels.Height samples

                try
                    Some(Encoding.ASCII.GetString(bytes, 0, count)), GraphicsFormat.SixelDcs
                finally
                    ArrayPool<byte>.Shared.Return bytes
            | AvatarRenderMode.Full
            | AvatarRenderMode.Braille -> None, GraphicsFormat.KittyPng

        use cells =
            new CellFrame(req.Columns, req.Rows, ?graphicsPngBase64 = graphics, graphicsFormat = format)

        let dots = [| 0; 3; 1; 4; 2; 5; 6; 7 |]

        let viewportWidth, viewportHeight =
            if req.Mode = AvatarRenderMode.Sixel then
                req.Columns * req.CellPixelWidth, req.Rows * req.CellPixelHeight
            else
                pixels.Width, pixels.Height

        for row = 0 to req.Rows - 1 do
            for col = 0 to req.Columns - 1 do
                let x0, x1 =
                    col * viewportWidth / req.Columns, (col + 1) * viewportWidth / req.Columns

                let y0, y1 = row * viewportHeight / req.Rows, (row + 1) * viewportHeight / req.Rows
                let mutable coverage = 0.

                for y = y0 to min (pixels.Height - 1) (max y0 (y1 - 1)) do
                    for x = x0 to min (pixels.Width - 1) (max x0 (x1 - 1)) do
                        coverage <- coverage + float hitAlpha[y * pixels.Width + x] / 255.

                let alpha = coverage / float (max 1 (x1 - x0) * max 1 (y1 - y0))

                let glyph, foreground, background =
                    if req.Mode = AvatarRenderMode.Braille then
                        let mutable bits, red, green, blue, lit = 0, 0., 0., 0., 0

                        for dy = 0 to 3 do
                            for dx = 0 to 1 do
                                let struct (r, g, b, a) =
                                    sample
                                        (x0 + (x1 - x0) * dx / 2)
                                        (y0 + (y1 - y0) * dy / 4)
                                        (x0 + (x1 - x0) * (dx + 1) / 2)
                                        (y0 + (y1 - y0) * (dy + 1) / 4)

                                let dr, dg, db = r - float br, g - float bg, b - float bb

                                let contrast =
                                    max
                                        (abs (0.2126 * dr + 0.7152 * dg + 0.0722 * db))
                                        (max (abs dr) (max (abs dg) (abs db)))
                                    / 255.

                                if a > 0.1 && contrast > 0.12 then
                                    bits <- bits ||| (1 <<< dots[dy * 2 + dx])
                                    red <- red + r
                                    green <- green + g
                                    blue <- blue + b
                                    lit <- lit + 1

                        let fg =
                            if lit = 0 then
                                backdrop
                            else
                                packed (byte (red / float lit)) (byte (green / float lit)) (byte (blue / float lit))

                        0x2800u + uint32 bits, fg, backdrop
                    else
                        let middle = (y0 + y1) / 2
                        let struct (r, g, b, upperAlpha) = sample x0 y0 x1 middle
                        let struct (r2, g2, b2, lowerAlpha) = sample x0 middle x1 y1

                        if upperAlpha = 0. && lowerAlpha = 0. then
                            0x20u, backdrop, backdrop
                        else
                            0x2580u, packed (byte r) (byte g) (byte b), packed (byte r2) (byte g2) (byte b2)

                let offset = (row * req.Columns + col) * 5
                cells.Buffer[offset] <- glyph
                cells.Buffer[offset + 1] <- foreground
                cells.Buffer[offset + 2] <- background
                cells.Buffer[offset + 3] <- if alpha > 0.1 then 1u else 0u

                cells.Buffer[offset + 4] <-
                    BitConverter.SingleToUInt32Bits(
                        max 0.f (1.f - (float32 y0 + float32 y1) * 0.5f / float32 pixels.Height)
                    )

        TerminalFrame.Image cells

    member _.CacheHits = hits
    member _.CacheMisses = misses
    member _.CachedCount = frames.Count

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

        if request.Scrims.Length > 16 then
            invalidArg "request" "Too many companion scrims."

        for scrim in request.Scrims do
            if
                scrim.Column < 0
                || scrim.Row < 0
                || scrim.Columns < 1
                || scrim.Rows < 1
                || scrim.Columns > request.Columns - scrim.Column
                || scrim.Rows > request.Rows - scrim.Row
                || not (Double.IsFinite scrim.Amount)
                || scrim.Amount <= 0.
                || scrim.Amount > 1.
            then
                invalidArg "request" "Invalid companion scrim."

        let pixels =
            request.Mode = AvatarRenderMode.Graphics
            || request.Mode = AvatarRenderMode.Sixel

        let pose =
            if request.Pack.Poses.ContainsKey request.Pose then
                request.Pose
            else
                PoseSlot.Natural

        let progress = float32 (Math.Round(float request.DissolveProgress * 3.)) / 3.f

        let req =
            { request with
                Pose = pose
                DissolveProgress = progress
                PreviousFaceKey = if progress >= 0.99f then None else request.PreviousFaceKey
                OffsetX =
                    if pixels then
                        Math.Clamp(request.OffsetX, -2048, 2048)
                    else
                        0
                OffsetY =
                    if pixels then
                        Math.Clamp(request.OffsetY, -2048, 2048)
                    else
                        0
                Emote =
                    if request.EmotesEnabled then
                        request.Emote
                    else
                        EmoteOverlay.NoEmote }

        match frames.TryGetValue req with
        | true, node ->
            hits <- hits + 1L
            recent.Remove node
            recent.AddFirst node
            snd node.Value
        | _ ->
            misses <- misses + 1L

            let rawWidth, rawHeight =
                req.Columns * req.CellPixelWidth, req.Rows * req.CellPixelHeight

            let scale =
                if req.Mode = AvatarRenderMode.Sixel then
                    min 1. (sqrt (8_388_608. / (float rawWidth * float rawHeight)))
                else
                    min 1. (min (2048. / float rawWidth) (2048. / float rawHeight))

            let width, height =
                max 1 (int (float rawWidth * scale)), max 1 (int (float rawHeight * scale))

            let pixels, hitAlpha = compose req width height
            use pixels = pixels
            let image = encode req pixels hitAlpha
            let node = recent.AddFirst((req, image))
            frames.Add(req, node)

            if frames.Count > capacity then
                let last = recent.Last |> nonNull
                frames.Remove(fst last.Value) |> ignore
                recent.RemoveLast()

            image

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true

                for value in bitmaps.Values do
                    value.Dispose()

                bitmaps.Clear()
                bitmapOrder.Clear()
                bitmapBytes <- 0L
                frames.Clear()
                recent.Clear()
