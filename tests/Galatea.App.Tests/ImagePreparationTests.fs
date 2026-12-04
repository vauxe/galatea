module Galatea.App.ImagePreparationTests

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Text
open Galatea.Avatar
open Galatea.App.Common
open Galatea.App.Media
open Expecto
open OneImage
open Galatea.App.ImageFixture

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%O" error

let private fixture width height pixel =
    let pixels = Array.init (width * height) pixel
    Image.FromPixels<Rgba32>(ReadOnlySpan pixels, width, height)

let private jpegOptions =
    SaveOptions(EncoderOptions = JpegEncoderOptions(Quality = 100, Subsampling = JpegSubsampling.Yuv444))

let private encoded format width height =
    fixture width height (fun _ -> Colors.coral) |> encode format (SaveOptions())

let private info bytes =
    Image.Identify(ReadOnlyMemory<byte> bytes)

let private load bytes = Image.Load(ReadOnlyMemory<byte> bytes)

let private imageSize bytes =
    let image = info bytes
    image.Width, image.Height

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

let private uint32be (value: int) =
    let bytes = Array.zeroCreate 4
    BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(), value)
    bytes

let private chunk (kind: string) (payload: byte[]) =
    let body = Array.append (Encoding.ASCII.GetBytes kind) payload
    let mutable crc = UInt32.MaxValue

    for b in body do
        crc <- crc ^^^ uint32 b

        for _ = 1 to 8 do
            crc <- (crc >>> 1) ^^^ (if crc &&& 1u = 0u then 0u else 0xedb88320u)

    Array.concat [ uint32be payload.Length; body; uint32be (int (~~~crc)) ]

let private deflate (data: byte[]) =
    use output = new MemoryStream()

    do
        use compressor = new ZLibStream(output, CompressionLevel.Optimal, true)
        compressor.Write data

    output.ToArray()

// A 2x1 RGBA row with the same straight samples as Golden/linear.png.
let private row = [| 0uy; 64uy; 0uy; 0uy; 255uy; 64uy; 0uy; 255uy; 128uy |]

let private pngWith metadata idats =
    Array.concat
        [
            yield Convert.FromHexString "89504E470D0A1A0A"
            yield chunk "IHDR" (Convert.FromHexString "00000002000000010806000000")
            yield! metadata
            for payload in idats -> chunk "IDAT" payload
            yield chunk "IEND" [||]
        ]

let private exif direction =
    let entry =
        Convert.FromHexString "49492A0008000000010012010300010000000000000000000000"

    BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(18), uint16 direction)
    entry

let tests =
    testList
        "image preparation/unit"
        [
            testCase "PNG gAMA and cHRM match the linear ICC on both pixel paths"
            <| fun () ->
                let gamma = chunk "gAMA" (uint32be 100000)

                let chrm coordinates =
                    chunk "cHRM" (Array.collect uint32be coordinates)

                let srgb = [| 31270; 32900; 64000; 33000; 30000; 60000; 15000; 6000 |]
                let make tags = pngWith tags [ deflate row ]

                let companion input =
                    (CompanionValidation.decodePng input |> ok).Pixels

                let reference =
                    File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, "Golden", "linear.png"))
                    |> companion

                for tags in [ [ gamma ]; [ gamma; chrm srgb ] ] do
                    Expect.sequenceEqual
                        (make tags |> companion)
                        reference
                        "premultiplied sRGB matches the embedded ICC"

                    let input = make (tags @ [ chunk "eXIf" (exif 2) ])
                    let prepared = ImagePreparation.tryPrepareHigh input |> ok

                    Expect.sequenceEqual
                        ((load prepared.bytes).ToArray<Rgba32>())
                        [| Rgba32(137uy, 0uy, 255uy, 128uy); Rgba32(137uy, 0uy, 0uy, 255uy) |]
                        "flipped, re-encoded straight sRGB"

                let swapped = [| 31270; 32900; 15000; 6000; 30000; 60000; 64000; 33000 |]

                Expect.sequenceEqual
                    (make [ gamma; chrm swapped ] |> companion |> Array.take 4)
                    [| 0uy; 0uy; 137uy; 255uy |]
                    "cHRM locates the red primary at sRGB blue"

                Expect.sequenceEqual
                    (make [ gamma; chunk "sRGB" [| 0uy |] ] |> companion |> Array.take 4)
                    [| 64uy; 0uy; 0uy; 255uy |]
                    "sRGB takes precedence over gamma"

            testCase "PNG validates the concatenated IDAT stream through its zlib checksum"
            <| fun () ->
                let stream = deflate row
                let complete = pngWith [] [ stream[..2]; [||]; stream[3..] ]
                Expect.equal (ImagePreparation.tryPrepareHigh complete |> ok).bytes complete "split IDAT passthrough"
                let wrongChecksum = Array.copy stream
                wrongChecksum[wrongChecksum.Length - 1] <- wrongChecksum[wrongChecksum.Length - 1] ^^^ 1uy

                for reason, input in
                    [
                        "truncated outer chunk", complete[.. complete.Length - 2]
                        "missing Adler-32 byte", pngWith [] [ stream[..2]; stream[3 .. stream.Length - 2] ]
                        "missing deflate end and trailer", pngWith [] [ stream[.. stream.Length - 6] ]
                        "short row with valid Adler-32", pngWith [] [ deflate row[.. row.Length - 2] ]
                        "wrong Adler-32", pngWith [] [ wrongChecksum ]
                        "inflates beyond the pixel budget", pngWith [] [ deflate (Array.zeroCreate 65536) ]
                    ] do
                    Expect.isError (ImagePreparation.tryPrepareHigh input) reason
                    Expect.isError (CompanionValidation.decodePng input) reason

            testCase "declared ICC profiles must parse and match the input color model"
            <| fun () ->
                let iccp compressed =
                    chunk "iCCP" (Array.append "profile\000\000"B compressed)

                for reason, compressed in
                    [
                        "unreadable compressed payload", [| 0uy |]
                        "empty ICC", deflate [||]
                        "invalid ICC", deflate "broken"B
                        "gray profile on RGBA", deflate (ColorProfile.Gray.IccBytes.ToArray())
                    ] do
                    let input = pngWith [ iccp compressed ] [ deflate row ]
                    Expect.isError (ImagePreparation.tryPrepareHigh input) reason
                    Expect.isError (CompanionValidation.decodePng input) reason

                let jpeg = encoded JpegFormat.Instance 2 1

                let app2 =
                    Array.concat [ [| 255uy; 226uy; 0uy; 19uy |]; "ICC_PROFILE\000\001\001bad"B ]

                Expect.isError
                    (ImagePreparation.tryPrepareHigh (Array.concat [ jpeg[..1]; app2; jpeg[2..] ]))
                    "JPEG with a nonempty invalid ICC"

            testCase "EXIF accepts a missing orientation and refuses out-of-range SHORT values"
            <| fun () ->
                let prepareExif tiff =
                    pngWith [ chunk "eXIf" tiff ] [ deflate row ] |> ImagePreparation.tryPrepareHigh

                let emptyIfd = Convert.FromHexString "49492A0008000000000000000000"
                let unchanged = pngWith [ chunk "eXIf" emptyIfd ] [ deflate row ]
                Expect.equal (ImagePreparation.tryPrepareHigh unchanged |> ok).bytes unchanged "no orientation entry"
                let jpeg = encoded JpegFormat.Instance 2 1

                let bigEndian =
                    Convert.FromHexString "4D4D002A00000008000101120003000000010009000000000000"

                Expect.isError (prepareExif bigEndian) "big-endian orientation 9"

                for direction in [ 0; 9; 65535 ] do
                    let tiff = exif direction
                    Expect.isError (prepareExif tiff) $"illegal PNG orientation {direction}"
                    let app1 = Array.append (Convert.FromHexString "FFE10022457869660000") tiff

                    Expect.isError
                        (ImagePreparation.tryPrepareHigh (Array.concat [ jpeg[..1]; app1; jpeg[2..] ]))
                        $"illegal JPEG orientation {direction}"

            testCase "prompt dimensions match the high-detail patch budget"
            <| fun () ->
                for (w, h), expected in [ (800, 600), (800, 600); (2304, 864), (2048, 768); (2048, 2048), (1600, 1600) ] do
                    let bytes = encoded (PngFormat.Instance :> IImageFormat) w h
                    let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                    Expect.equal (prepared.sourceWidth, prepared.sourceHeight) (w, h) "source dimensions"
                    Expect.equal (prepared.width, prepared.height) expected "high-detail dimensions"
                    Expect.equal (imageSize prepared.bytes) expected "encoded dimensions"

            testCase "a small EXIF-rotated JPEG is normalized to TopLeft pixels"
            <| fun () ->
                let source =
                    fixture 64 32 (fun i -> if i % 64 < 32 then Colors.red else Colors.blue)
                    |> encode JpegFormat.Instance jpegOptions

                let exif =
                    Convert.FromHexString "FFE1002245786966000049492A0008000000010012010300010000000600000000000000"

                let bytes = Array.concat [ source[..1]; exif; source[2..] ]
                Expect.equal (info bytes).Metadata.Orientation 6 "fixture has EXIF orientation 6"

                let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                Expect.equal (prepared.sourceWidth, prepared.sourceHeight) (32, 64) "oriented source dimensions"
                Expect.equal (prepared.width, prepared.height) (32, 64) "no resize is needed"
                Expect.equal (info prepared.bytes).Metadata.Orientation 1 "orientation has been applied"
                let decoded = load prepared.bytes
                Expect.equal (decoded.Width, decoded.Height) (32, 64) "encoded dimensions"
                let pixels = decoded.ToArray<Rgba32>()
                let top, bottom = pixels[8 * 32 + 16], pixels[56 * 32 + 16]
                Expect.isTrue (top.R > 200uy && bottom.B > 200uy) "left and right rotate to top and bottom"

            testCase "a same-size PNG with a raw EXIF flip is normalized"
            <| fun () ->
                // Two pixels (red then blue), eXIf orientation 2, no size change.
                let bytes =
                    Convert.FromBase64String
                        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAIAAAB7QOjdAAAAGmVYSWZJSSoACAAAAAEAEgEDAAEAAAACAAAAAAAAADMCH9MAAAANSURBVHicY/jPAAT/AQcAAf/iI55ZAAAAAElFTkSuQmCC"

                let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                let decoded = load prepared.bytes
                Expect.equal (prepared.width, prepared.height) (2, 1) "size is unchanged"
                Expect.isTrue decoded.Metadata.Exif.IsEmpty "raw EXIF was normalized"
                Expect.sequenceEqual (decoded.ToArray<Rgba32>()) [| Colors.blue; Colors.red |] "flipped pixels"

            // Independently encoded full-canvas red and blue frames.
            for format, width, base64 in
                [
                    "PNG",
                    8,
                    "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAFCAIAAAD38zoCAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAAIAAAABQAAAAAAAAAAAAEACgAADkDIbgAAABJJREFUeJxj/M+AHTDhEKemBAB+cgEJb8vAWgAAABpmY1RMAAAAAQAAAAgAAAAFAAAAAAAAAAAAAQAKAACVMyK6AAAAGGZkQVQAAAACeJxjZGD4z4ANMGEVpa4EAHx0AQnQTrO7AAAAAElFTkSuQmCC"
                    "PNG",
                    2049,
                    "iVBORw0KGgoAAAANSUhEUgAACAEAAAABCAIAAAAqtLKbAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAgBAAAAAQAAAAAAAAAAAAEACgAAx6TmYgAAAB5JREFUeJztwQENAAAMAqDbP/Tt4YD8AQAAAAAAgwocbQEBpnjQ2QAAABpmY1RMAAAAAQAACAEAAAABAAAAAAAAAAAAAQAKAABc1wy2AAAAImZkQVQAAAACeJztwQENAAAIwKDbP7T2cMDUBgAAAAAAvHMabwEBQNL2cAAAAABJRU5ErkJggg=="
                    "WEBP",
                    8,
                    "UklGRoQAAABXRUJQVlA4WAoAAAACAAAABwAABAAAQU5JTQYAAAAAAAAAAABBTk1GKAAAAAAAAAAAAAcAAAQAAGQAAAJWUDhMDwAAAC8HAAEABxD9j/4HIqL/AQBBTk1GKAAAAAAAAAAAAAcAAAQAAGQAAABWUDhMDwAAAC8HAAEABxDR//4HIqL/AQA="
                    "WEBP",
                    2049,
                    "UklGRoQAAABXRUJQVlA4WAoAAAACAAAAAAgAAAAAQU5JTQYAAAAAAAAAAABBTk1GKAAAAAAAAAAAAAAIAAAAAGQAAAJWUDhMDwAAAC8ACAAABxD9j/4HIqL/AQBBTk1GKAAAAAAAAAAAAAAIAAAAAGQAAABWUDhMDwAAAC8ACAAABxDR//4HIqL/AQA="
                ] do
                testCase $"two-frame {format} at width {width}"
                <| fun () ->
                    let input = Convert.FromBase64String base64
                    Expect.equal (info input).Frames.Count 2 "animated source"
                    let prepared = ImagePreparation.tryPrepareHigh input |> ok

                    if width = 8 then
                        Expect.equal (prepared.width, prepared.height) (8, 5) "original canvas"
                        Expect.sequenceEqual prepared.bytes input "both frames pass through byte exact"
                    else
                        let decoded = load prepared.bytes

                        Expect.equal
                            (decoded.Width, decoded.Height, decoded.FrameCount)
                            (2048, 1, 1)
                            "one resized frame"

                        Expect.allEqual (decoded.ToArray<Rgba32>()) Colors.red "first frame pixels"

            testCase "valid PNG JPEG and WebP remain byte exact when no resizing is needed"
            <| fun () ->
                for format, media in
                    [
                        (PngFormat.Instance :> IImageFormat), "image/png"
                        (JpegFormat.Instance :> IImageFormat), "image/jpeg"
                        (WebPFormat.Instance :> IImageFormat), "image/webp"
                    ] do
                    let bytes = encoded format 32 24
                    let prepared = ImagePreparation.tryPrepareHigh bytes |> ok
                    Expect.equal prepared.bytes bytes "unchanged image preserves metadata and encoding"
                    Expect.equal prepared.mediaType media "native MIME type"

            testCase "GIF input is decoded and normalized to one PNG image"
            <| fun () ->
                let prepared = ImagePreparation.tryPrepareHigh (singlePixelGif ()) |> ok
                Expect.equal prepared.mediaType "image/png" "GIF is not sent as an animation"
                Expect.equal (imageSize prepared.bytes) (1, 1) "first frame survives normalization"

            testCase "GIF refuses a full pixel count without LZW EOI"
            <| fun () ->
                let missingEoi =
                    Convert.FromBase64String "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"

                Expect.isError (ImagePreparation.tryPrepareHigh missingEoi) "one complete pixel but no EOI"

            testCase "too many small animation frames report the frame limit"
            <| fun () ->
                let gif = singlePixelGif ()
                let descriptor = Array.IndexOf(gif, 0x2cuy)
                let frame = gif[descriptor .. gif.Length - 2]

                let input =
                    Array.concat [ gif[.. descriptor - 1]; Array.concat (Array.create 1001 frame); [| 0x3buy |] ]

                match ImagePreparation.tryPrepareHigh input with
                | Error detail -> Expect.stringContains detail "1000" "reports the frame-count budget"
                | Ok _ -> failtest "oversized frame count was accepted"

            testCase "GIF refuses a short pixel stream even with an intact trailer"
            <| fun () ->
                let short = singlePixelGif ()
                short[6] <- 2uy
                short[32] <- 2uy
                Expect.isError (ImagePreparation.tryPrepareHigh short) "two pixels declared but only one encoded"

            testCase "resizing preserves PNG JPEG and WebP formats"
            <| fun () ->
                for format, media in
                    [
                        (PngFormat.Instance :> IImageFormat), "image/png"
                        (JpegFormat.Instance :> IImageFormat), "image/jpeg"
                        (WebPFormat.Instance :> IImageFormat), "image/webp"
                    ] do
                    let prepared = ImagePreparation.tryPrepareHigh (encoded format 2304 864) |> ok
                    Expect.equal prepared.mediaType media "MIME matches the source format"
                    let header = info prepared.bytes
                    Expect.equal header.Format format "encoded bytes match MIME"
                    Expect.equal (header.Width, header.Height) (2048, 768) "format does not change the budget"

                    if format = (JpegFormat.Instance :> IImageFormat) then
                        // JPEG quality 85 uses a luminance DC quantizer of 5, rather than quality 100's 1.
                        let quantization = jpegSegment 0xdbuy prepared.bytes
                        Expect.equal quantization[0] 0uy "first quantization table is 8-bit luminance"
                        Expect.equal quantization[1] 5uy "JPEG quality is 85"

            testCase "JPEG resizing keeps full chroma resolution"
            <| fun () ->
                let width = 2304

                let source =
                    fixture width 64 (fun i -> if i % 2 = 0 then Colors.red else Colors.cyan)
                    |> encode JpegFormat.Instance jpegOptions

                let prepared = ImagePreparation.tryPrepareHigh source |> ok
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
                let foreground = Rgba32(255uy, 0uy, 0uy, 128uy)

                let input =
                    fixture 2304 864 (fun i ->
                        let x, y = i % 2304, i / 2304

                        if x >= 100 && x < 1900 && y >= 100 && y < 700 then
                            foreground
                        else
                            Colors.transparent)
                    |> encode
                        WebPFormat.Instance
                        (SaveOptions(EncoderOptions = WebPEncoderOptions(Lossless = true, Quality = 100)))

                let prepared = ImagePreparation.tryPrepareHigh input |> ok
                // VP8L identifies lossless WebP; VP8 identifies lossy WebP.
                let chunks = webpChunks prepared.bytes
                Expect.contains chunks "VP8L" "output uses the lossless bitstream"
                Expect.isFalse (chunks.Contains "VP8 ") "output does not use lossy encoding"
                let decoded = load prepared.bytes
                let pixels = decoded.ToArray<Rgba32>()
                Expect.equal pixels[10 * decoded.Width + 10].A 0uy "transparent background survives"
                let actual = pixels[500 * decoded.Width + 500]
                Expect.equal actual.A 128uy "partial alpha survives"
                Expect.equal actual foreground "foreground color survives"

            testCase "reencoding preserves all EXIF display orientations at the pixel level"
            <| fun () ->
                // Source quadrants in reading order: red, green, blue, yellow.
                let colors = [| Colors.red; Colors.lime; Colors.blue; Colors.yellow |]

                let jpeg =
                    fixture 2304 864 (fun i -> colors[(i % 2304) / 1152 + 2 * (i / 2304 / 432)])
                    |> encode JpegFormat.Instance jpegOptions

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
                    Expect.equal (info prepared.bytes).Metadata.Orientation 1 "orientation is applied once"
                    let decoded = load prepared.bytes
                    let pixels = decoded.ToArray<Rgba32>()

                    for index, colorIndex in List.indexed order do
                        let x = if index % 2 = 0 then 32 else decoded.Width - 33
                        let y = if index / 2 = 0 then 32 else decoded.Height - 33
                        let actual = pixels[y * decoded.Width + x]
                        let expected = colors[colorIndex]

                        for channel, target in [ actual.R, expected.R; actual.G, expected.G; actual.B, expected.B ] do
                            Expect.isLessThanOrEqual
                                (abs (int channel - int target))
                                5
                                "corner colors survive rotation and JPEG encoding"

            testCase "invalid bytes are refused as image data"
            <| fun () -> Expect.isError (ImagePreparation.tryPrepareHigh "not an image"B) "invalid images are rejected"

            testCase "oversized image dimensions are rejected before allocating pixels"
            <| fun () ->
                let bytes = encoded (JpegFormat.Instance :> IImageFormat) 16 16
                let sof = bytes.AsSpan().IndexOf([| 255uy; 192uy |].AsSpan())
                Expect.isGreaterThan sof 0 "JPEG has a baseline start-of-frame segment"
                bytes[sof + 5] <- 0x20uy
                bytes[sof + 7] <- 0x20uy
                bytes[sof + 8] <- 1uy

                match ImagePreparation.tryPrepareHigh bytes with
                | Error detail ->
                    Expect.stringContains detail "67108864 pixels per frame" "the decoded-size limit is enforced"
                | Ok _ -> failtest "oversized JPEG was accepted"
        ]
