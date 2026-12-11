namespace Galatea.App.Media

open System
open System.Buffers.Binary
open System.IO
open OneImage
open Galatea.Imaging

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
    let private exifHeader = "Exif\000\000"B
    let private littleEndian = "II"B
    let private gifHeader = "GIF8"B

    let extension fallback =
        function
        | "image/jpeg" -> ".jpg"
        | "image/png" -> ".png"
        | "image/webp" -> ".webp"
        | _ -> fallback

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

    let private limits =
        ImageLimits(MaxPixelsPerFrame = 67_108_864L, MaxTotalPixels = 67_108_864L)

    let private options =
        ImageInput.options [ PngFormat.Instance; JpegFormat.Instance; WebPFormat.Instance ] limits

    // Animated GIFs normalize to frame zero. Keep the decoder lazy so later
    // frames are counted against the header budget but never materialized.
    let private gifOptions =
        LoadOptions(
            Configuration = ImageConfiguration().Add(GifFormat.Instance),
            Limits = limits,
            Validate = false,
            AutoOrient = false
        )

    let private encode media (image: Image) =
        use output = new MemoryStream()
        let image = image.StripMetadata()

        match media with
        | "image/jpeg" ->
            image.Save(
                output,
                JpegFormat.Instance,
                SaveOptions(EncoderOptions = JpegEncoderOptions(Quality = 85, Subsampling = JpegSubsampling.Yuv444))
            )
        | "image/webp" ->
            image.Save(
                output,
                WebPFormat.Instance,
                SaveOptions(EncoderOptions = WebPEncoderOptions(Lossless = true, Quality = 100))
            )
        | _ -> image.Save(output, PngFormat.Instance)

        output.ToArray()

    let private orientation (metadata: ImageMetadata) =
        if metadata.Exif.IsEmpty then
            metadata.Orientation
        else
            let exif = metadata.Exif
            let parsed = (ExifData.Parse exif.Span).Orientation

            if parsed.HasValue then
                parsed.Value
            else
                // The parser validated the TIFF directory, but reports null for both a
                // missing tag and an invalid value. Only a missing tag may default to 1.
                let tiff =
                    if exif.Span.StartsWith(exifHeader) then
                        exif.Slice 6
                    else
                        exif

                let little = tiff.Span.StartsWith(littleEndian)

                let short offset =
                    let bytes = tiff.Span.Slice(offset, 2)

                    if little then
                        BinaryPrimitives.ReadUInt16LittleEndian bytes
                    else
                        BinaryPrimitives.ReadUInt16BigEndian bytes

                let offset = tiff.Span.Slice(4, 4)

                let ifd =
                    int (
                        if little then
                            BinaryPrimitives.ReadUInt32LittleEndian offset
                        else
                            BinaryPrimitives.ReadUInt32BigEndian offset
                    )

                for i = 0 to int (short ifd) - 1 do
                    if short (ifd + 2 + 12 * i) = 0x112us then
                        raise (InvalidDataException "Invalid EXIF orientation.")

                metadata.Orientation

    let tryPrepareHigh (bytes: byte[]) =
        try
            let options =
                if bytes.AsSpan().StartsWith(gifHeader) then
                    gifOptions
                else
                    options

            let info = Image.Identify(ReadOnlyMemory bytes, options)

            if info.Format = GifFormat.Instance then
                GifValidation.check bytes

            let loaded = ImageInput.load bytes info options

            let direction = orientation loaded.Metadata

            let image =
                if loaded.FrameCount > 1 || info.Format = GifFormat.Instance then
                    loaded.Frames[0].ToImage().AssignProfile(loaded.ColorProfile)
                else
                    loaded

            let oriented = image.Orient direction

            let width, height = dimensions oriented.Width oriented.Height
            let unchanged = width = oriented.Width && height = oriented.Height
            let media = info.Format.MimeType

            let output =
                if unchanged && media <> "image/gif" && direction = 1 then
                    bytes
                else
                    let source = ImageInput.srgb info oriented

                    let resized =
                        if unchanged then
                            source
                        else
                            source.Resize(
                                Nullable width,
                                Nullable height,
                                fit = Fit.Stretch,
                                linear = false,
                                filter = ResamplingFilter.Mitchell
                            )

                    encode media resized

            Ok
                {
                    bytes = output
                    mediaType = if media = "image/gif" then "image/png" else media
                    sourceWidth = oriented.Width
                    sourceHeight = oriented.Height
                    width = width
                    height = height
                }
        // boundary: translate decoder, metadata and encoder failures on untrusted attachments.
        with
        | :? ImageLimitException as ex -> Error("Image exceeds decode limits: " + ex.Message)
        | ex -> Error("Unable to process image: " + ex.Message)
