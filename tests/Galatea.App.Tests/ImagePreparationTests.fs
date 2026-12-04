module Galatea.App.ImagePreparationTests

open System
open Galatea.App.Common
open Galatea.App.Media
open Expecto
open SkiaSharp

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%O" error

let private encoded format (width: int) (height: int) =
    use bitmap = new SKBitmap(width, height)
    bitmap.Erase(SKColors.Coral)
    use bytes = bitmap.Encode(format, 100)
    bytes.ToArray()

let private imageSize bytes =
    use data = SKData.CreateCopy(bytes: byte[])
    use codec = SKCodec.Create data
    codec.Info.Width, codec.Info.Height

let internal jpegSegment marker (bytes: byte[]) =
    let mutable offset = 2

    while offset + 4 <= bytes.Length && bytes[offset + 1] <> marker do
        if
            bytes[offset] <> 0xffuy
            || bytes[offset + 1] = 0xdauy
            || bytes[offset + 1] = 0xd9uy
        then
            failtest "JPEG segment is missing before the scan."

        let length = int bytes[offset + 2] * 256 + int bytes[offset + 3]

        if length < 2 then
            failtest "Invalid JPEG segment length."

        offset <- offset + 2 + length

    if offset + 4 > bytes.Length then
        failtest "Truncated JPEG segment."

    let length = int bytes[offset + 2] * 256 + int bytes[offset + 3]

    if length < 2 || offset + 2 + length > bytes.Length then
        failtest "Truncated JPEG payload."

    bytes[offset + 4 .. offset + 1 + length]

let internal webpChunks (bytes: byte[]) =
    let chunks = ResizeArray<string>()
    let mutable offset = 12

    while offset + 8 <= bytes.Length do
        chunks.Add(System.Text.Encoding.ASCII.GetString(bytes, offset, 4))

        let length =
            int (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4)))

        offset <- offset + 8 + length + length % 2

    chunks

let private gif =
    Convert.FromBase64String "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"

let tests =
    testList
        "image preparation/unit"
        [
            testCase "prompt dimensions match the high-detail patch budget"
            <| fun () ->
                for (w, h), expected in [ (800, 600), (800, 600); (2304, 864), (2048, 768); (2048, 2048), (1600, 1600) ] do
                    let bytes = encoded SKEncodedImageFormat.Png w h
                    let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                    Expect.equal (prepared.sourceWidth, prepared.sourceHeight) (w, h) "source dimensions"
                    Expect.equal (prepared.width, prepared.height) expected "high-detail dimensions"
                    Expect.equal (imageSize prepared.bytes) expected "encoded dimensions"

            testCase "a small EXIF-rotated JPEG is normalized to TopLeft pixels"
            <| fun () ->
                use bitmap = new SKBitmap(64, 32)
                bitmap.Pixels <- Array.init (64 * 32) (fun i -> if i % 64 < 32 then SKColors.Red else SKColors.Blue)
                use jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 100)
                let source = jpeg.ToArray()

                let exif =
                    Convert.FromHexString "FFE1002245786966000049492A0008000000010012010300010000000600000000000000"

                let bytes = Array.concat [ source[..1]; exif; source[2..] ]
                use data = SKData.CreateCopy bytes
                use codec = SKCodec.Create data
                Expect.equal codec.EncodedOrigin SKEncodedOrigin.RightTop "fixture has EXIF orientation 6"

                let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                Expect.equal (prepared.sourceWidth, prepared.sourceHeight) (32, 64) "oriented source dimensions"
                Expect.equal (prepared.width, prepared.height) (32, 64) "no resize is needed"
                use output = SKData.CreateCopy prepared.bytes
                use outputCodec = SKCodec.Create output
                Expect.equal outputCodec.EncodedOrigin SKEncodedOrigin.TopLeft "orientation has been applied"
                use decoded = SKBitmap.Decode output
                Expect.equal (decoded.Width, decoded.Height) (32, 64) "encoded dimensions"
                let top, bottom = decoded.GetPixel(16, 8), decoded.GetPixel(16, 56)
                Expect.isTrue (top.Red > 200uy && bottom.Blue > 200uy) "left and right rotate to top and bottom"

            testCase "valid PNG JPEG and WebP remain byte exact when no resizing is needed"
            <| fun () ->
                for format, media in
                    [
                        SKEncodedImageFormat.Png, "image/png"
                        SKEncodedImageFormat.Jpeg, "image/jpeg"
                        SKEncodedImageFormat.Webp, "image/webp"
                    ] do
                    let bytes = encoded format 32 24
                    let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                    Expect.equal prepared.bytes bytes "unchanged image preserves metadata and encoding"
                    Expect.equal prepared.mediaType media "native MIME type"

            testCase "GIF input is decoded and normalized to one PNG image"
            <| fun () ->
                let prepared = ImagePreparation.tryPrepareHigh gif |> ok
                Expect.equal prepared.mediaType "image/png" "GIF is not sent as an animation"
                Expect.equal (imageSize prepared.bytes) (1, 1) "first frame survives normalization"

            testCase "resizing preserves PNG JPEG and WebP formats"
            <| fun () ->
                for format, media in
                    [
                        SKEncodedImageFormat.Png, "image/png"
                        SKEncodedImageFormat.Jpeg, "image/jpeg"
                        SKEncodedImageFormat.Webp, "image/webp"
                    ] do
                    let prepared = ImagePreparation.tryPrepareHigh (encoded format 2304 864) |> ok
                    Expect.equal prepared.mediaType media "MIME matches the source format"
                    use data = SKData.CreateCopy prepared.bytes
                    use codec = SKCodec.Create data
                    Expect.equal codec.EncodedFormat format "encoded bytes match MIME"
                    Expect.equal (codec.Info.Width, codec.Info.Height) (2048, 768) "format does not change the budget"

                    if format = SKEncodedImageFormat.Jpeg then
                        // JPEG quality 85 uses a luminance DC quantizer of 5, rather than quality 100's 1.
                        let quantization = jpegSegment 0xdbuy prepared.bytes
                        Expect.equal quantization[0] 0uy "first quantization table is 8-bit luminance"
                        Expect.equal quantization[1] 5uy "JPEG quality is 85"

            testCase "JPEG resizing keeps full chroma resolution"
            <| fun () ->
                let width = 2304
                use bitmap = new SKBitmap(width, 64)
                bitmap.Pixels <- Array.init (width * 64) (fun i -> if i % 2 = 0 then SKColors.Red else SKColors.Cyan)
                use pixels = bitmap.PeekPixels()

                use source =
                    pixels.Encode(
                        SKJpegEncoderOptions(
                            100,
                            SKJpegEncoderDownsample.Downsample444,
                            SKJpegEncoderAlphaOption.Ignore
                        )
                    )
                    |> nonNull

                let prepared = ImagePreparation.tryPrepareHigh (source.ToArray()) |> ok
                Expect.equal prepared.width 2048 "fixture forces resizing"
                let frame = jpegSegment 0xc0uy prepared.bytes
                Expect.equal frame[5] 3uy "JPEG contains Y, Cb, and Cr"
                let sampling = [ for index in 0..2 -> frame[7 + index * 3] ]

                Expect.equal
                    sampling
                    [ 0x11uy; 0x11uy; 0x11uy ]
                    "all components retain full horizontal and vertical resolution"

            testCase "resized WebP is lossless and retains transparency"
            <| fun () ->
                use bitmap = new SKBitmap(2304, 864)
                bitmap.Erase(SKColors.Transparent)
                use canvas = new SKCanvas(bitmap)
                // Primary red stays exact through premultiplied-alpha conversions.
                use paint = new SKPaint(Color = SKColor(255uy, 0uy, 0uy, 128uy))
                canvas.DrawRect(SKRect(100.f, 100.f, 1900.f, 700.f), paint)
                use pixels = bitmap.PeekPixels()

                use input =
                    pixels.Encode(SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100.f))
                    |> nonNull

                let prepared = ImagePreparation.tryPrepareHigh (input.ToArray()) |> ok
                // VP8L identifies lossless WebP; VP8 identifies lossy WebP.
                let chunks = webpChunks prepared.bytes
                Expect.contains chunks "VP8L" "output uses the lossless bitstream"
                Expect.isFalse (chunks.Contains "VP8 ") "output does not use lossy encoding"
                use decoded = SKBitmap.Decode prepared.bytes
                Expect.equal (decoded.GetPixel(10, 10).Alpha) 0uy "transparent background survives"
                let foreground = decoded.GetPixel(500, 500)
                Expect.equal foreground.Alpha 128uy "partial alpha survives"
                Expect.equal foreground (SKColor(255uy, 0uy, 0uy, 128uy)) "foreground color survives"

            testCase "reencoding preserves all EXIF display orientations at the pixel level"
            <| fun () ->
                // Source quadrants in reading order: red, green, blue, yellow.
                let colors = [| SKColors.Red; SKColors.Lime; SKColors.Blue; SKColors.Yellow |]
                use bitmap = new SKBitmap(2304, 864)
                use canvas = new SKCanvas(bitmap)

                for index in 0..3 do
                    use paint = new SKPaint(Color = colors[index])
                    let x, y = float32 (index % 2 * 1152), float32 (index / 2 * 432)
                    canvas.DrawRect(SKRect(x, y, x + 1152.f, y + 432.f), paint)

                use jpegData = bitmap.Encode(SKEncodedImageFormat.Jpeg, 100)
                let jpeg = jpegData.ToArray()

                for orientation, order in
                    [
                        1, [ 0; 1; 2; 3 ]
                        2, [ 1; 0; 3; 2 ]
                        3, [ 3; 2; 1; 0 ]
                        4, [ 2; 3; 0; 1 ]
                        5, [ 0; 2; 1; 3 ]
                        6, [ 2; 0; 3; 1 ]
                        7, [ 3; 1; 2; 0 ]
                        8, [ 1; 3; 0; 2 ]
                    ] do
                    // APP1 segment containing a minimal little-endian TIFF orientation entry.
                    let exif =
                        [|
                            0xffuy
                            0xe1uy
                            0uy
                            34uy
                            69uy
                            120uy
                            105uy
                            102uy
                            0uy
                            0uy
                            73uy
                            73uy
                            42uy
                            0uy
                            8uy
                            0uy
                            0uy
                            0uy
                            1uy
                            0uy
                            18uy
                            1uy
                            3uy
                            0uy
                            1uy
                            0uy
                            0uy
                            0uy
                            byte orientation
                            0uy
                            0uy
                            0uy
                            0uy
                            0uy
                            0uy
                            0uy
                        |]

                    let bytes = Array.concat [ jpeg[..1]; exif; jpeg[2..] ]
                    let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                    let expectedSize = if orientation >= 5 then (768, 2048) else (2048, 768)
                    Expect.equal (imageSize prepared.bytes) expectedSize "pixels carry the display orientation"
                    use outputData = SKData.CreateCopy prepared.bytes
                    use output = SKCodec.Create outputData
                    Expect.equal output.EncodedOrigin SKEncodedOrigin.TopLeft "orientation is applied once"
                    use decoded = SKBitmap.Decode prepared.bytes

                    for index, colorIndex in List.indexed order do
                        let x = if index % 2 = 0 then 32 else decoded.Width - 33
                        let y = if index / 2 = 0 then 32 else decoded.Height - 33
                        let actual = decoded.GetPixel(x, y)
                        let expected = colors[colorIndex]

                        for channel, target in
                            [
                                actual.Red, expected.Red
                                actual.Green, expected.Green
                                actual.Blue, expected.Blue
                            ] do
                            Expect.isLessThanOrEqual
                                (abs (int channel - int target))
                                5
                                "corner colors survive rotation and JPEG encoding"

            testCase "invalid bytes are refused as image data"
            <| fun () -> Expect.isError (ImagePreparation.tryPrepareHigh "not an image"B) "invalid images are rejected"

            testCase "oversized image dimensions are rejected before allocating pixels"
            <| fun () ->
                let bytes = encoded SKEncodedImageFormat.Jpeg 16 16
                let sof = bytes.AsSpan().IndexOf([| 255uy; 192uy |].AsSpan())
                Expect.isGreaterThan sof 0 "JPEG has a baseline start-of-frame segment"
                bytes[sof + 5] <- 0x20uy
                bytes[sof + 7] <- 0x20uy
                bytes[sof + 8] <- 1uy

                match ImagePreparation.tryPrepareHigh bytes with
                | Error detail -> Expect.stringContains detail "64 Mi-pixel" "the decoded-size limit is enforced"
                | Ok _ -> failtest "oversized JPEG was accepted"
        ]
