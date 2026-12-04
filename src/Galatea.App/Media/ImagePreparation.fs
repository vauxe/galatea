namespace Galatea.App.Media

open System
open SkiaSharp

type internal PreparedImage =
    {
        bytes: byte[]
        mediaType: string
        sourceWidth: int
        sourceHeight: int
        width: int
        height: int
    }

/// Shared preparation for image tools, attachments, and retained model inputs.
module internal ImagePreparation =
    // Match the high-detail 32-pixel patch grid and prompt budget.
    let private dimensions width height =
        let maximum, patches = 2048, 2500L

        let fits w h =
            w <= maximum
            && h <= maximum
            && int64 ((w + 31) / 32) * int64 ((h + 31) / 32) <= patches

        if width < 1 || height < 1 then
            invalidArg (nameof width) "Image dimensions must be positive."

        if fits width height then
            width, height
        else
            let scale = min 1. (float maximum / float (max width height))
            let w = max 1 (int (Math.Round(float width * scale, MidpointRounding.AwayFromZero)))

            let h =
                max 1 (int (Math.Round(float height * scale, MidpointRounding.AwayFromZero)))

            if fits w h then
                w, h
            else
                let areaScale = sqrt (1024. * float patches / float w / float h)
                let columns = float w * areaScale / 32.
                let rows = float h * areaScale / 32.
                let scale = areaScale * min (floor columns / columns) (floor rows / rows)
                max 1 (int (floor (float w * scale))), max 1 (int (floor (float h * scale)))

    let private encodedMedia (format: SKEncodedImageFormat) =
        match format with
        | SKEncodedImageFormat.Png -> Ok "image/png"
        | SKEncodedImageFormat.Jpeg -> Ok "image/jpeg"
        | SKEncodedImageFormat.Gif -> Ok "image/gif"
        | SKEncodedImageFormat.Webp -> Ok "image/webp"
        | _ -> Error "Unsupported image format; use PNG, JPEG, GIF, or WebP."

    let private checkedInfo (info: SKImageInfo) =
        if info.Width < 1 || info.Height < 1 then
            Error "Image dimensions must be positive."
        elif int64 info.Width * int64 info.Height > 67_108_864L then
            Error "Image exceeds the 64 Mi-pixel decode limit."
        else
            Ok info

    let private tryDecode (bytes: byte[]) action =
        use data = SKData.CreateCopy bytes
        use codec = SKCodec.Create data

        if isNull codec then
            Error "Unable to process image: invalid or unsupported image data."
        else
            match encodedMedia codec.EncodedFormat, checkedInfo codec.Info with
            | Error failure, _
            | _, Error failure -> Error failure
            | Ok media, Ok info ->
                use colorSpace = SKColorSpace.CreateSrgb()

                let decodedInfo =
                    SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace)

                use bitmap = new SKBitmap(decodedInfo)

                if codec.GetPixels(decodedInfo, bitmap.GetPixels()) <> SKCodecResult.Success then
                    Error "Unable to process image: invalid or incomplete image data."
                else
                    Ok(action codec.EncodedOrigin media bitmap)

    // Let Skia perform resampling and EXIF orientation in one draw.
    let private render origin width height (source: SKBitmap) =
        let w, h = float32 width, float32 height
        let swapped = int origin >= int SKEncodedOrigin.LeftTop
        let outputWidth, outputHeight = if swapped then height, width else width, height
        let output = new SKBitmap(source.Info.WithSize(outputWidth, outputHeight))

        try
            use image = SKImage.FromBitmap source
            use canvas = new SKCanvas(output)

            let matrix =
                match origin with
                | SKEncodedOrigin.TopRight -> SKMatrix(-1.f, 0.f, w, 0.f, 1.f, 0.f, 0.f, 0.f, 1.f)
                | SKEncodedOrigin.BottomRight -> SKMatrix(-1.f, 0.f, w, 0.f, -1.f, h, 0.f, 0.f, 1.f)
                | SKEncodedOrigin.BottomLeft -> SKMatrix(1.f, 0.f, 0.f, 0.f, -1.f, h, 0.f, 0.f, 1.f)
                | SKEncodedOrigin.LeftTop -> SKMatrix(0.f, 1.f, 0.f, 1.f, 0.f, 0.f, 0.f, 0.f, 1.f)
                | SKEncodedOrigin.RightTop -> SKMatrix(0.f, -1.f, h, 1.f, 0.f, 0.f, 0.f, 0.f, 1.f)
                | SKEncodedOrigin.RightBottom -> SKMatrix(0.f, -1.f, h, -1.f, 0.f, w, 0.f, 0.f, 1.f)
                | SKEncodedOrigin.LeftBottom -> SKMatrix(0.f, 1.f, 0.f, -1.f, 0.f, w, 0.f, 0.f, 1.f)
                | _ -> SKMatrix.Identity

            canvas.SetMatrix(&matrix)
            canvas.DrawImage(image, SKRect(0.f, 0.f, w, h), SKSamplingOptions(SKCubicResampler.Mitchell))
            output
        with _ ->
            output.Dispose()
            reraise ()

    /// High-detail preparation, or the reason the bytes are unusable.
    let tryPrepareHigh bytes =
        tryDecode bytes (fun origin media bitmap ->
            let width, height = dimensions bitmap.Width bitmap.Height
            let unchanged = width = bitmap.Width && height = bitmap.Height

            if unchanged && media <> "image/gif" && origin = SKEncodedOrigin.TopLeft then
                {
                    bytes = bytes
                    mediaType = media
                    sourceWidth = bitmap.Width
                    sourceHeight = bitmap.Height
                    width = width
                    height = height
                }
            else
                use output = render origin width height bitmap
                use pixels = output.PeekPixels()

                use encoded =
                    match media with
                    | "image/jpeg" ->
                        // Codex's image 0.25.9 encoder uses h=v=1 for all three components (4:4:4).
                        pixels.Encode(
                            SKJpegEncoderOptions(
                                85,
                                SKJpegEncoderDownsample.Downsample444,
                                SKJpegEncoderAlphaOption.Ignore
                            )
                        )
                    | "image/webp" -> pixels.Encode(SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100.f))
                    | _ -> pixels.Encode(SKPngEncoderOptions.Default)

                if isNull encoded then
                    invalidOp "Unable to encode image."

                let swapped = int origin >= int SKEncodedOrigin.LeftTop

                {
                    bytes = (nonNull encoded).ToArray()
                    mediaType = if media = "image/gif" then "image/png" else media
                    sourceWidth = if swapped then bitmap.Height else bitmap.Width
                    sourceHeight = if swapped then bitmap.Width else bitmap.Height
                    width = output.Width
                    height = output.Height
                })
