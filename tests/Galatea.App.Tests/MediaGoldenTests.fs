module Galatea.App.MediaGoldenTests

open System
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open Expecto
open Galatea.App.Media
open Galatea.Avatar

let private root = Path.Combine(__SOURCE_DIRECTORY__, "Golden")

let private bytes name =
    File.ReadAllBytes(Path.Combine(root, name))

let private prepare input =
    ImagePreparation.tryPrepareHigh input |> Result.defaultWith failtest

module private Inspect =
    open SkiaSharp

    type Image =
        {
            width: int
            height: int
            format: string
            origin: int
            rgbaBytes: byte[]
        }

    let image (bytes: byte[]) =
        use data = SKData.CreateCopy bytes
        use codec = SKCodec.Create data

        let info =
            SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul)

        use bitmap = SKBitmap.Decode(data, info)

        let mime =
            match codec.EncodedFormat with
            | SKEncodedImageFormat.Png -> "image/png"
            | SKEncodedImageFormat.Jpeg -> "image/jpeg"
            | SKEncodedImageFormat.Webp -> "image/webp"
            | other -> failtestf "Unexpected encoded image format %O" other

        {
            width = bitmap.Width
            height = bitmap.Height
            format = mime
            origin = int codec.EncodedOrigin
            rgbaBytes = bitmap.GetPixelSpan().ToArray()
        }

    let companionRgbaBytes bytes =
        use bitmap = CompanionValidation.decodePng bytes |> Result.defaultWith failtest
        Expect.isTrue bitmap.ColorSpace.IsSrgb "output profile"
        Expect.equal (bitmap.ColorType, bitmap.AlphaType) (SKColorType.Rgba8888, SKAlphaType.Premul) "output layout"
        bitmap.GetPixelSpan().ToArray()

let private samples (image: Inspect.Image) =
    let w, h = image.width, image.height

    [
        for x, y in
            [
                w / 4, h / 4
                3 * w / 4, h / 4
                w / 4, 3 * h / 4
                3 * w / 4, 3 * h / 4
                w / 2 - 1, h / 2 - 1
                w / 2, h / 2
            ] -> Convert.ToHexString(image.rgbaBytes, (y * w + x) * 4, 4)
    ]
    |> String.concat " "

let private frameWords (frame: TerminalFrame.Image) =
    let words = Array.zeroCreate<uint32>(frame.Width * frame.Height * 5)
    frame.CopyWordsTo(words.AsSpan())
    words

let tests =
    testList
        "media golden/unit"
        [
            for ext, mime, digest in
                [
                    "png", "image/png", "71d81f81b2d20c0a16bbb5ae16ac0f7c5a911abf87ef327dc9cdd178359f3ff6"
                    "jpg", "image/jpeg", "8ced34db008f8baba98e2a4a891af94324181dee3b6631a14352b9553d374926"
                    "webp", "image/webp", "19d54a1ed17c02490d76fdee1e757d424a88270692ecb407e1ecc8d09244c50a"
                ] do
                testCase ("passthrough " + ext)
                <| fun () ->
                    let input = bytes ("four." + ext)
                    let original = Array.copy input
                    let output = prepare input
                    Expect.equal (output.width, output.height, output.mediaType) (48, 32, mime) "format and dimensions"
                    Expect.equal (Convert.ToHexStringLower(SHA256.HashData output.bytes)) digest "frozen file SHA-256"
                    Expect.sequenceEqual output.bytes original "original file bytes"

            for orientation, expected in
                [
                    1, "FE0000FF 00FF01FF 0000FEFF FFFF00FF FE0000FF FFFF00FF"
                    2, "00FF04FF FE0000FF FFFF00FF 0000FEFF 14F400FF 1A0EEAFF"
                    3, "FFFD01FF 0000FEFF 00FF01FF FE0000FF E6F208FF EA090DFF"
                    4, "0000FEFF FFFD01FF FE0000FF 00FF01FF 1A0EEAFF 14F400FF"
                    5, "FE0000FF 0000FEFF 00FF02FF FFFF00FF EA090DFF E6F208FF"
                    6, "0000FDFF FE0000FF FFFC00FF 00FF01FF 180CE8FF 16F602FF"
                    7, "FFFC00FF 00FF01FF 0000FDFF FE0000FF E6F208FF EA090DFF"
                    8, "00FF02FF FFFF00FF FE0000FF 0000FEFF 16F602FF 180CE8FF"
                ] do
                testCase $"EXIF {orientation}"
                <| fun () ->
                    let jpeg = bytes "four.jpg"

                    let exif =
                        Convert.FromHexString "FFE1002245786966000049492A0008000000010012010300010000000100000000000000"

                    exif[28] <- byte orientation
                    let output = prepare (Array.concat [ jpeg[..1]; exif; jpeg[2..] ])
                    let image = Inspect.image output.bytes
                    let size = if orientation >= 5 then 32, 48 else 48, 32
                    Expect.equal (output.sourceWidth, output.sourceHeight) size "oriented source"
                    Expect.equal (output.width, output.height) size "prepared size"
                    Expect.equal (image.width, image.height) size "encoded dimensions"
                    Expect.equal image.origin 1 "normalized orientation"
                    Expect.equal (samples image) expected "quadrants and both sides of the center seam"

            for ext, mime, expected in
                [
                    "png", "image/png", "FF0000FF 00FF00FF 0000FFFF FFFF00FF F20706FF F2F807FF"
                    "jpg", "image/jpeg", "FE0000FF 00FF01FF 0000FEFF FFFF00FF F20801FF F8FF01FF"
                    "gif", "image/png", "FF0000FF 00FF00FF 0000FFFF FFFF00FF F20706FF F2F807FF"
                    "webp", "image/webp", "FF0000FF 00FF00FF 0000FFFF FFFF00FF F20706FF F2F807FF"
                ] do
                testCase ("resize " + ext)
                <| fun () ->
                    let output = prepare (bytes ("wide." + ext))
                    Expect.equal (output.sourceWidth, output.sourceHeight) (2304, 32) "source"
                    Expect.equal (output.width, output.height, output.mediaType) (2048, 28, mime) "resized"
                    let image = Inspect.image output.bytes

                    Expect.equal (image.width, image.height, image.format) (2048, 28, mime) "encoded size and format"

                    Expect.equal (samples image) expected "resampled quadrants and center seam"

                    if mime = "image/jpeg" then
                        let table = ImagePreparationTests.jpegSegment 0xdbuy output.bytes
                        Expect.equal (table[0], table[1]) (0uy, 5uy) "quality 85 luminance table"
                        let frame = ImagePreparationTests.jpegSegment 0xc0uy output.bytes

                        Expect.equal
                            (frame[5], frame[7], frame[10], frame[13])
                            (3uy, 0x11uy, 0x11uy, 0x11uy)
                            "4:4:4 sampling"

                    if mime = "image/webp" then
                        Expect.equal (Encoding.ASCII.GetString(output.bytes, 0, 4)) "RIFF" "RIFF signature"
                        Expect.equal (Encoding.ASCII.GetString(output.bytes, 8, 4)) "WEBP" "WebP signature"
                        Expect.contains (ImagePreparationTests.webpChunks output.bytes) "VP8L" "lossless bitstream"

            testCase "linear ICC and premultiplied RGBA"
            <| fun () ->
                Expect.equal
                    (Convert.ToHexString(Inspect.companionRgbaBytes (bytes "linear.png")))
                    "890000FF45008080"
                    "opaque red 64 and translucent red/blue"

            testCase "additive face dissolve with horizontal and vertical feather"
            <| fun () ->
                let pack =
                    CompanionPack.load (Path.Combine(root, "companion"))
                    |> Result.defaultWith failtest

                let request =
                    {
                        Pack = pack
                        Pose = PoseSlot.Natural
                        FaceKey = "calm_open"
                        PreviousFaceKey = None
                        DissolveProgress = 1.f
                        Emote = EmoteOverlay.NoEmote
                        EmotesEnabled = false
                        FitCanvas = true
                        Silhouette = false
                        Columns = 24
                        Rows = 24
                        CellPixelWidth = 4
                        CellPixelHeight = 4
                        Mode = CellDisplay.Pixel
                        Color = StageColor.Color
                        BackdropColor = struct (18uy, 22uy, 31uy)
                        ForegroundColor = struct (232uy, 246uy, 245uy)
                    }

                let blend =
                    { request with
                        FaceKey = "weary_open"
                        PreviousFaceKey = Some "calm_open"
                        DissolveProgress = 1.f / 3.f
                    }

                use cold = new CompanionRenderer()
                use warm = new CompanionRenderer()
                warm.Render request |> ignore
                let complete = cold.Render blend |> frameWords
                let incremental = warm.Render blend |> frameWords
                Expect.equal warm.IncrementalFrames 1L "dirty encode executed"
                Expect.sequenceEqual incremental complete "all five words of every cell"
                use file = File.OpenRead(Path.Combine(root, "blend.words.gz"))
                use gzip = new GZipStream(file, CompressionMode.Decompress)
                use reader = new BinaryReader(gzip)
                let expected = Array.init (24 * 24 * 5) (fun _ -> reader.ReadUInt32())
                Expect.equal (gzip.ReadByte()) -1 "one complete little-endian cell frame"
                Expect.sequenceEqual complete expected "frozen additive blend and feathered edges"
        ]
