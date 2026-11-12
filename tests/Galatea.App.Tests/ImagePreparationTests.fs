module Galatea.App.ImagePreparationTests

open System
open Expecto
open SkiaSharp
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private blocks configuration =
    ProviderMedia.blocks configuration (ModelCapabilities.imageDetailPolicy configuration configuration.model)

let private encoded format (width: int) (height: int) =
    use bitmap = new SKBitmap(width, height)
    bitmap.Erase(SKColors.Coral)
    use bytes = bitmap.Encode(format, 100)
    bytes.ToArray()

let private imageSize bytes =
    use data = SKData.CreateCopy(bytes: byte[])
    use codec = SKCodec.Create data
    codec.Info.Width, codec.Info.Height

let private jpegSegment marker (bytes: byte[]) =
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

let private gif =
    Convert.FromBase64String "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 8_388_608L
      maxPreviewUtf8Bytes = 1024L }

let private configuration =
    Config.parse
        """{"model":{"kind":"openai-responses","model":"fixture","key_env":"IMAGE_TEST_KEY","capabilities":{"image_input":true,"image_detail_original":true,"unified_image_budget":false}}}"""
    |> ok
    |> _.model

let private content detail bytes =
    let reference =
        ExactContentRef.tryCreate (ContentDigest.compute bytes) "image/png" (int64 bytes.Length) None
        |> ok

    AgentContent.tryCreate limits [ ContentPart.Image(reference, detail) ] |> ok

let private imageNode (nodes: System.Text.Json.Nodes.JsonObject list) =
    nodes
    |> List.find (fun node -> (node["type"] |> nonNull).GetValue<string>() = "input_image")

let tests =
    testList
        "image preparation/unit"
        [ testCase "prompt dimensions match Codex high and original patch budgets"
          <| fun () ->
              for detail, input, expected in
                  [ ImageDetail.High, (800, 600), (800, 600)
                    ImageDetail.High, (2304, 864), (2048, 768)
                    ImageDetail.High, (2048, 2048), (1600, 1600)
                    ImageDetail.Original, (6401, 100), (6000, 94)
                    ImageDetail.Original, (6000, 6000), (3200, 3200) ] do
                  let w, h = input
                  Expect.equal (ImagePreparation.dimensions detail w h) expected "Codex budget vector"

          testCase "valid PNG JPEG and WebP remain byte exact when no resizing is needed"
          <| fun () ->
              for format, media in
                  [ SKEncodedImageFormat.Png, "image/png"
                    SKEncodedImageFormat.Jpeg, "image/jpeg"
                    SKEncodedImageFormat.Webp, "image/webp" ] do
                  let bytes = encoded format 32 24
                  Expect.equal (ImagePreparation.validate bytes) media "decoded format"
                  let prepared = ImagePreparation.prepare ImageDetail.High bytes
                  Expect.equal prepared.bytes bytes "unchanged image preserves metadata and encoding"
                  Expect.equal prepared.mediaType media "native MIME type"

          testCase "image validation decodes pixels and rejects signature-only or truncated files"
          <| fun () ->
              let bytes = encoded SKEncodedImageFormat.Png 128 96

              for bad in [ bytes[..7]; bytes[..32]; [| 0uy; 1uy; 2uy |] ] do
                  Expect.throws
                      (fun () -> ImagePreparation.validate bad |> ignore)
                      "header alone cannot pass as an image"

                  Expect.throws
                      (fun () -> ImagePreparation.prepare ImageDetail.High bad |> ignore)
                      "metadata fallback cannot hide invalid image pixels"

          testCase "high resizes large images while original preserves an image within its budget"
          <| fun () ->
              let bytes = encoded SKEncodedImageFormat.Png 2304 864
              let high = ImagePreparation.prepare ImageDetail.High bytes
              let original = ImagePreparation.prepare ImageDetail.Original bytes
              Expect.equal (imageSize high.bytes) (2048, 768) "prepared bytes have the promised dimensions"
              Expect.equal original.bytes bytes "original keeps source bytes when they fit"
              Expect.equal (high.sourceWidth, high.sourceHeight) (2304, 864) "source dimensions support resize notices"

          testCase "GIF input is decoded and normalized to one PNG image"
          <| fun () ->
              Expect.equal (ImagePreparation.validate gif) "image/gif" "GIF decoder accepts input"
              let prepared = ImagePreparation.prepare ImageDetail.High gif
              Expect.equal prepared.mediaType "image/png" "GIF is not sent as an animation"
              Expect.equal (imageSize prepared.bytes) (1, 1) "first frame survives normalization"

          testCase "resizing preserves PNG JPEG and WebP formats"
          <| fun () ->
              for format, media in
                  [ SKEncodedImageFormat.Png, "image/png"
                    SKEncodedImageFormat.Jpeg, "image/jpeg"
                    SKEncodedImageFormat.Webp, "image/webp" ] do
                  let prepared = ImagePreparation.prepare ImageDetail.High (encoded format 2304 864)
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

          testCase "JPEG resizing keeps full chroma resolution under both image budgets"
          <| fun () ->
              for detail, width, expectedWidth in [ ImageDetail.High, 2304, 2048; ImageDetail.Original, 6401, 6000 ] do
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

                  let prepared = ImagePreparation.prepare detail (source.ToArray())
                  Expect.equal prepared.width expectedWidth "fixture forces resizing at the selected budget"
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

              let prepared = ImagePreparation.prepare ImageDetail.High (input.ToArray())
              // VP8L identifies lossless WebP; VP8 identifies lossy WebP.
              let chunks = ResizeArray<string>()
              let mutable offset = 12

              while offset + 8 <= prepared.bytes.Length do
                  chunks.Add(System.Text.Encoding.ASCII.GetString(prepared.bytes, offset, 4))

                  let length =
                      int (
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                              prepared.bytes.AsSpan(offset + 4, 4)
                          )
                      )

                  offset <- offset + 8 + length + length % 2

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
                  [ 1, [ 0; 1; 2; 3 ]
                    2, [ 1; 0; 3; 2 ]
                    3, [ 3; 2; 1; 0 ]
                    4, [ 2; 3; 0; 1 ]
                    5, [ 0; 2; 1; 3 ]
                    6, [ 2; 0; 3; 1 ]
                    7, [ 3; 1; 2; 0 ]
                    8, [ 1; 3; 0; 2 ] ] do
                  // APP1 segment containing a minimal little-endian TIFF orientation entry.
                  let exif =
                      [| 0xffuy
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
                         0uy |]

                  let bytes = Array.concat [ jpeg[..1]; exif; jpeg[2..] ]
                  let prepared = ImagePreparation.prepare ImageDetail.High bytes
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
                          [ actual.Red, expected.Red
                            actual.Green, expected.Green
                            actual.Blue, expected.Blue ] do
                          Expect.isLessThanOrEqual
                              (abs (int channel - int target))
                              5
                              "corner colors survive rotation and JPEG encoding"

          testCase "reencoding retains RGB ICC bytes and pixel values across formats"
          <| fun () ->
              for transfer, gamut in
                  [ SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Srgb
                    SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3 ] do
                  use color = SKColorSpace.CreateRgb(transfer, gamut)

                  use bitmap =
                      new SKBitmap(SKImageInfo(2304, 864, SKColorType.Rgba8888, SKAlphaType.Premul, color))
                  // Write raw channels without the color conversion performed by SKColor setters.
                  let channels = [| 128uy; 64uy; 32uy; 255uy |]
                  let raw = Array.init (2304 * 864 * 4) (fun i -> channels[i % 4])
                  System.Runtime.InteropServices.Marshal.Copy(raw, 0, bitmap.GetPixels(), raw.Length)
                  use pixels = bitmap.PeekPixels()

                  for format, marker in
                      [ SKEncodedImageFormat.Png, "iCCP"B
                        SKEncodedImageFormat.Jpeg, "ICC_PROFILE\000"B
                        SKEncodedImageFormat.Webp, "ICCP"B ] do
                      use sourceData = pixels.Encode(format, 100) |> nonNull
                      let source = sourceData.ToArray()
                      use sourceCodec = SKCodec.Create sourceData
                      let sourceColor = sourceCodec.Info.ColorSpace |> nonNull
                      Expect.isFalse sourceColor.IsSrgb "fixture has a non-sRGB profile"
                      let prepared = ImagePreparation.prepare ImageDetail.High source
                      let unchanged = ImagePreparation.prepare ImageDetail.Original source
                      Expect.equal unchanged.bytes source "unresized profile and image remain byte exact"

                      let malformed =
                          match format with
                          | SKEncodedImageFormat.Png ->
                              Array.concat
                                  [ source[..7]
                                    [| 255uy; 255uy; 255uy; 255uy |]
                                    "IDAT"B
                                    Array.zeroCreate<byte> 4 ]
                          | SKEncodedImageFormat.Jpeg -> [| 255uy; 216uy; 255uy; 224uy; 255uy; 255uy |]
                          | _ -> Array.concat [ source[..11]; "VP8X"B; [| 255uy; 255uy; 255uy; 255uy |] ]

                      Expect.throwsT<System.IO.InvalidDataException>
                          (fun () -> ImageColorProfile.preserve prepared.mediaType source malformed |> ignore)
                          "encoded container failures must not be hidden by optional source metadata"
                      // Compare the original ICC container bytes, not a regenerated equivalent profile.
                      let offset = source.AsSpan().IndexOf(marker)
                      Expect.isGreaterThanOrEqual offset 0 "fixture contains ICC metadata"

                      let start, count =
                          match format with
                          | SKEncodedImageFormat.Png ->
                              offset - 4,
                              int (
                                  System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(
                                      source.AsSpan(offset - 4, 4)
                                  )
                              )
                              + 12
                          | SKEncodedImageFormat.Jpeg ->
                              offset - 4,
                              int (
                                  System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(
                                      source.AsSpan(offset - 2, 2)
                                  )
                              )
                              + 2
                          | _ ->
                              let length =
                                  int (
                                      System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                                          source.AsSpan(offset + 4, 4)
                                      )
                                  )

                              offset, 8 + length + length % 2

                      Expect.isGreaterThanOrEqual
                          (prepared.bytes.AsSpan().IndexOf(source.AsSpan(start, count)))
                          0
                          "original ICC bytes survive"

                      use outputData = SKData.CreateCopy prepared.bytes
                      use outputCodec = SKCodec.Create outputData

                      Expect.isTrue
                          (SKColorSpace.Equal(sourceColor, outputCodec.Info.ColorSpace))
                          "decoder recognizes the same color space"

                      let info =
                          SKImageInfo(
                              outputCodec.Info.Width,
                              outputCodec.Info.Height,
                              SKColorType.Rgba8888,
                              SKAlphaType.Unpremul
                          )

                      use decoded = new SKBitmap(info)

                      Expect.equal
                          (outputCodec.GetPixels(info, decoded.GetPixels()))
                          SKCodecResult.Success
                          "output decodes without color conversion"

                      let pixel = decoded.GetPixel(500, 300)

                      for actual, expected in [ pixel.Red, 128; pixel.Green, 64; pixel.Blue, 32 ] do
                          Expect.isLessThanOrEqual
                              (abs (int actual - expected))
                              3
                              "raw RGB values were not transformed to sRGB"

          testCase "JPEG ICC split segments survive reencoding and unreadable profiles are omitted"
          <| fun () ->
              use color =
                  SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3)

              use fixture =
                  new SKBitmap(SKImageInfo(16, 16, SKColorType.Rgba8888, SKAlphaType.Premul, color))

              fixture.Erase(SKColors.Black)
              use profileImage = fixture.Encode(SKEncodedImageFormat.Jpeg, 100)
              let profileBytes = profileImage.ToArray()
              let profileStart = profileBytes.AsSpan().IndexOf("ICC_PROFILE\000"B)
              Expect.isGreaterThanOrEqual profileStart 4 "fixture encoder emits ICC"

              let profileLength =
                  int (
                      System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(
                          profileBytes.AsSpan(profileStart - 2, 2)
                      )
                  )
                  - 16

              let icc = profileBytes[profileStart + 14 .. profileStart + 13 + profileLength]
              use profileCodec = SKCodec.Create profileImage
              // Split the profile header itself, so no single segment contains the RGB signature.
              let pieces = [ icc[..16]; icc[17..18]; icc[19..] ]

              let segments =
                  pieces
                  |> List.mapi (fun i bytes ->
                      let header = Array.zeroCreate<byte> 18
                      header[0] <- 0xffuy
                      header[1] <- 0xe2uy

                      System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(
                          header.AsSpan(2, 2),
                          uint16 (bytes.Length + 16)
                      )

                      Array.Copy("ICC_PROFILE\000"B, 0, header, 4, 12)
                      header[16] <- byte (i + 1)
                      header[17] <- 3uy
                      Array.append header bytes)

              let jpeg = encoded SKEncodedImageFormat.Jpeg 2304 864
              // ICC sequence numbers, rather than file order, determine profile assembly.
              let source = Array.concat ([ jpeg[..1] ] @ List.rev segments @ [ jpeg[2..] ])
              let prepared = ImagePreparation.prepare ImageDetail.High source

              for segment in segments do
                  Expect.isGreaterThanOrEqual (prepared.bytes.AsSpan().IndexOf(segment)) 0 "original segments survive"

              use data = SKData.CreateCopy prepared.bytes
              use codec = SKCodec.Create data

              Expect.isTrue
                  (SKColorSpace.Equal(profileCodec.Info.ColorSpace, codec.Info.ColorSpace))
                  "multipart profile is valid after resizing"

              let missing = Array.concat [ jpeg[..1]; segments[0]; segments[2]; jpeg[2..] ]

              let duplicate =
                  Array.concat [ jpeg[..1]; segments[0]; segments[0]; segments[2]; jpeg[2..] ]

              for unreadable in [ missing; duplicate ] do
                  Expect.equal
                      (ImageColorProfile.preserve "image/jpeg" unreadable jpeg)
                      jpeg
                      "unreadable metadata leaves encoded pixels unchanged"

                  let resized = ImagePreparation.prepare ImageDetail.High unreadable
                  Expect.equal (imageSize resized.bytes) (2048, 768) "valid pixels still reach the model"
                  Expect.equal (resized.bytes.AsSpan().IndexOf("ICC_PROFILE\000"B)) -1 "invalid ICC is omitted"
              // Change the RGB signature across the original split segments.
              let nonRgbSegments = segments |> List.map Array.copy
              nonRgbSegments[0][34] <- byte 'C'
              nonRgbSegments[1][18] <- byte 'M'
              nonRgbSegments[1][19] <- byte 'Y'
              nonRgbSegments[2][18] <- byte 'K'
              let nonRgbSource = Array.concat ([ jpeg[..1] ] @ nonRgbSegments @ [ jpeg[2..] ])

              Expect.equal
                  (ImageColorProfile.preserve "image/jpeg" nonRgbSource jpeg)
                  jpeg
                  "non-RGB ICC is not attached to RGB pixels"

          testCase "WebP ICC insertion preserves the alpha flag and transparent pixels"
          <| fun () ->
              use color =
                  SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3)

              use bitmap =
                  new SKBitmap(SKImageInfo(2304, 864, SKColorType.Rgba8888, SKAlphaType.Unpremul, color))

              let channels = [| 255uy; 0uy; 0uy; 128uy |]
              let raw = Array.init (2304 * 864 * 4) (fun i -> channels[i % 4])
              System.Runtime.InteropServices.Marshal.Copy(raw, 0, bitmap.GetPixels(), raw.Length)
              use pixels = bitmap.PeekPixels()

              use source =
                  pixels.Encode(SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100.f))
                  |> nonNull

              use sourceCodec = SKCodec.Create source
              let prepared = ImagePreparation.prepare ImageDetail.High (source.ToArray())
              let extended = prepared.bytes.AsSpan().IndexOf("VP8X"B)
              Expect.isGreaterThanOrEqual extended 0 "ICC requires an extended header"
              Expect.equal (prepared.bytes[extended + 8] &&& 0x30uy) 0x30uy "both ICC and alpha flags are present"
              use data = SKData.CreateCopy prepared.bytes
              use codec = SKCodec.Create data
              Expect.isTrue (SKColorSpace.Equal(sourceCodec.Info.ColorSpace, codec.Info.ColorSpace)) "ICC is recognized"
              use decoded = SKBitmap.Decode prepared.bytes
              Expect.equal (decoded.GetPixel(500, 300).Alpha) 128uy "transparent pixels survive the extended container"

          testCase "PNG metadata decompression failures do not discard decoded pixels"
          <| fun () ->
              let chunk payload =
                  let tagged = Array.append "iCCP"B payload
                  let mutable crc = 0xffffffffu

                  for value in tagged do
                      crc <- crc ^^^ uint32 value

                      for _ in 1..8 do
                          crc <- (crc >>> 1) ^^^ (if crc &&& 1u = 1u then 0xedb88320u else 0u)

                  let result = Array.zeroCreate<byte> (tagged.Length + 8)

                  System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(
                      result.AsSpan(0, 4),
                      uint32 payload.Length
                  )

                  Array.Copy(tagged, 0, result, 4, tagged.Length)

                  System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(
                      result.AsSpan(result.Length - 4, 4),
                      ~~~crc
                  )

                  result

              use compressed = new System.IO.MemoryStream()

              do
                  use zlib =
                      new System.IO.Compression.ZLibStream(
                          compressed,
                          System.IO.Compression.CompressionMode.Compress,
                          true
                      )

                  zlib.Write(Array.zeroCreate<byte> 19)

              let png = encoded SKEncodedImageFormat.Png 2304 864
              let expected = ImagePreparation.prepare ImageDetail.High png

              for profile in [ [| 0uy; 0uy |]; compressed.ToArray() ] do
                  let icc = chunk (Array.append "ICC\000\000"B profile)
                  let source = Array.concat [ png[..32]; icc; png[33..] ]
                  let prepared = ImagePreparation.prepare ImageDetail.High source

                  Expect.equal
                      prepared.bytes
                      expected.bytes
                      "unreadable ICC does not change successfully decoded pixels"

                  let original = ImagePreparation.prepare ImageDetail.Original source
                  Expect.equal original.bytes source "the byte-preserving path keeps the source intact"

          testCase "unreadable source ICC containers leave encoded images unchanged"
          <| fun () ->
              for media, source in
                  [ "image/png",
                    Array.concat
                        [ Array.zeroCreate<byte> 8
                          [| 255uy; 255uy; 255uy; 255uy |]
                          "iCCP"B
                          Array.zeroCreate<byte> 4 ]
                    "image/jpeg", [| 255uy; 216uy; 255uy; 226uy; 255uy; 255uy |]
                    "image/webp", Array.concat [ Array.zeroCreate<byte> 12; "ICCP"B; [| 255uy; 255uy; 255uy; 255uy |] ] ] do
                  let target = encoded SKEncodedImageFormat.Png 2 2

                  Expect.equal
                      (ImageColorProfile.preserve media source target)
                      target
                      "invalid source lengths are bounded and do not discard encoded pixels"

          testCase "oversized image headers report request size failure before pixel allocation"
          <| fun () ->
              let bytes = Array.copy gif
              // GIF logical screen dimensions: 8193 x 8192, over the decode limit.
              bytes[6] <- 1uy
              bytes[7] <- 32uy
              bytes[8] <- 0uy
              bytes[9] <- 32uy

              let reference =
                  ExactContentRef.tryCreate (ContentDigest.compute bytes) "image/gif" (int64 bytes.Length) None
                  |> ok

              let oversized = AgentContent.tryCreate limits [ ContentPart.Media reference ] |> ok

              try
                  blocks configuration (fun _ -> Ok bytes) None oversized |> ignore
                  failtest "oversized image was accepted"
              with ProviderErrors.Failure(error, evidence, _) ->
                  Expect.equal error.kind ProviderErrorKind.RequestTooLarge "size limits have a distinct category"
                  Expect.equal evidence ExecutionEvidence.NotStarted "no provider request started"

          testCase "image estimates and wire detail share the current model policy"
          <| fun () ->
              let bytes = encoded SKEncodedImageFormat.Png 2 2

              let reference =
                  ExactContentRef.tryCreate (ContentDigest.compute bytes) "image/png" (int64 bytes.Length) None
                  |> ok

              let configured =
                  Config.parse
                      """{"model":{"kind":"openai-responses","model":"gpt-6.1-sol","key_env":"IMAGE_TEST_KEY"}}"""
                  |> ok
                  |> _.model

              for config in
                  [ configured
                    { configured with
                        model = "unknown-model" }
                    configuration ] do
                  let adapter = ProviderFixture.create limits (fun _ -> Ok bytes) config

                  for part in
                      [ ContentPart.Media reference
                        ContentPart.Image(reference, ImageDetail.High)
                        ContentPart.Image(reference, ImageDetail.Original) ] do
                      let body = AgentContent.tryCreate limits [ part ] |> ok

                      for item in
                          [ TranscriptItem.Input(InputSource.User, body)
                            TranscriptItem.ToolResult("image-result", body) ] do
                          let request =
                              { facts =
                                  { session = SessionId.derive [ "image-policy" ] |> ok
                                    purpose = ModelPurpose.Respond
                                    binding =
                                      { model = config.model
                                        dialect = "responses"
                                        reasoningEffort = None
                                        workingDirectory = "/"
                                        tools = Set.empty }
                                    imageDetailPolicy = adapter.imageDetailPolicy
                                    prefix = Content.text limits "instructions" |> ok
                                    prefixDigest = "images"
                                    tools = []
                                    inputs = [] }
                                conversation = [ item ]
                                envelopes = [] }

                          let rendered = ResponsesCodec.render config (fun _ -> Ok bytes) request
                          let wire = rendered
                          let original = wire.Contains "\"detail\":\"original\""

                          let requested =
                              match part with
                              | ContentPart.Image(_, detail) -> detail
                              | _ -> ImageDetail.High

                          let expected =
                              config.model = "gpt-6.1-sol"
                              || (config.model = "fixture" && requested = ImageDetail.Original)

                          Expect.equal original expected "the selected model and configuration determine wire detail"

                          let high =
                              Context.estimate
                                  { request with
                                      facts =
                                          { request.facts with
                                              imageDetailPolicy = ImageDetailPolicy.HighOnly } }

                          Expect.equal
                              (Context.estimate request - high)
                              (if original then 24576L else 0L)
                              "estimation uses the same detail tier"

                          let record =
                              ModelRequestRecord.ofRequest request
                              |> Serialization.encode
                              |> Serialization.decode<ModelRequestRecord>

                          let restored =
                              ModelRequestRecord.compose record request.conversation request.envelopes

                          Expect.equal
                              restored
                              request
                              "request reconstruction retains policy without rewriting history"

          testCase "provider preparation preserves image detail and downgrades unsupported original requests"
          <| fun () ->
              let bytes = encoded SKEncodedImageFormat.Png 2304 864
              let body = content ImageDetail.Original bytes

              let original = blocks configuration (fun _ -> Ok bytes) None body |> imageNode

              Expect.equal
                  ((original["detail"] |> nonNull).GetValue<string>())
                  "original"
                  "supported model keeps original detail"

              let originalUrl = (original["image_url"] |> nonNull).GetValue<string>()

              Expect.equal
                  originalUrl
                  ("data:image/png;base64," + Convert.ToBase64String bytes)
                  "original bytes reach the model"

              let highOnly =
                  { configuration with
                      capabilities =
                          { configuration.capabilities with
                              imageDetailOriginal = Some false } }

              let nodes = blocks highOnly (fun _ -> Ok bytes) None body
              let high = imageNode nodes

              Expect.equal
                  ((high["detail"] |> nonNull).GetValue<string>())
                  "high"
                  "capabilities decide effective detail"

              let highUrl = (high["image_url"] |> nonNull).GetValue<string>()

              Expect.equal
                  (highUrl.Split(',')[1] |> Convert.FromBase64String |> imageSize)
                  (2048, 768)
                  "fallback applies the high budget"

              Expect.isTrue
                  (nodes
                   |> List.exists (fun node -> node.ToJsonString().Contains("2304x864 to 2048x768")))
                  "model receives resize dimensions"

          testCase "unified image budget uses the original budget even for high-detail input"
          <| fun () ->
              let bytes = encoded SKEncodedImageFormat.Png 2304 864

              let unified =
                  { configuration with
                      capabilities =
                          { configuration.capabilities with
                              unifiedImageBudget = true } }

              let nodes = blocks unified (fun _ -> Ok bytes) None (content ImageDetail.High bytes)

              let image = imageNode nodes

              Expect.equal
                  ((image["detail"] |> nonNull).GetValue<string>())
                  "original"
                  "unified budget follows current Codex behavior"

              Expect.equal
                  ((image["image_url"] |> nonNull).GetValue<string>())
                  ("data:image/png;base64," + Convert.ToBase64String bytes)
                  "unified budget avoids unnecessary high-detail resizing"

          testCase "text-only provider rejects images before resolving stored bytes"
          <| fun () ->
              let bytes = encoded SKEncodedImageFormat.Png 2 2
              let mutable resolved = false

              let textOnly =
                  { configuration with
                      capabilities =
                          { configuration.capabilities with
                              imageInput = Some false
                              imageDetailOriginal = Some false } }

              Expect.throws
                  (fun () ->
                      blocks
                          textOnly
                          (fun _ ->
                              resolved <- true
                              Ok bytes)
                          None
                          (content ImageDetail.High bytes)
                      |> ignore)
                  "unsupported input is local failure"

              Expect.isFalse resolved "model capability check precedes file access"

          testCase "image capabilities use model metadata without configuration"
          <| fun () ->
              let automatic =
                  Config.parse
                      """{"model":{"kind":"openai-responses","model":"gpt-6.1-sol","key_env":"IMAGE_TEST_KEY"}}"""
                  |> ok
                  |> _.model

              Expect.equal automatic.capabilities.imageInput None "omitted capability remains automatic"

              Expect.equal
                  (ModelCapabilities.image automatic automatic.model)
                  (true, true)
                  "catalog supports original images"

              Expect.equal
                  (ModelCapabilities.image automatic "unknown-model")
                  (true, false)
                  "unknown model uses high detail"

              let bytes = encoded SKEncodedImageFormat.Png 2304 864

              for model, expected in [ "gpt-6.1-sol", "original"; "unknown-model", "high" ] do
                  let image =
                      blocks { automatic with model = model } (fun _ -> Ok bytes) None (content ImageDetail.High bytes)
                      |> imageNode

                  Expect.equal
                      ((image["detail"] |> nonNull).GetValue<string>())
                      expected
                      "request uses the selected model"

              for kind in [ ProviderKind.Chat; ProviderKind.Anthropic ] do
                  Expect.equal
                      (ModelCapabilities.image { automatic with kind = kind } automatic.model)
                      (true, false)
                      "other dialects do not send Responses original detail"

              Expect.equal
                  (ModelCapabilities.image
                      { automatic with
                          baseUrl = "https://compatible.example/v1" }
                      automatic.model)
                  (true, false)
                  "custom endpoints do not inherit OpenAI metadata by name"

              let stub = Config.parse """{"model":{"kind":"stub"}}""" |> ok
              Expect.equal (ModelCapabilities.image stub.model "stub") (false, false) "stub has no vision model"

          testCase "explicit image overrides take precedence and invalid combinations fail"
          <| fun () ->
              let parse capabilities =
                  Config.parse (
                      "{\"model\":{\"kind\":\"openai-responses\",\"model\":\"gpt-6.1-sol\",\"key_env\":\"IMAGE_TEST_KEY\",\"capabilities\":"
                      + capabilities
                      + "}}"
                  )

              for json, expected in
                  [ """{"image_input":false}""", (false, false)
                    """{"image_detail_original":false}""", (true, false)
                    """{"image_detail_original":true}""", (true, true) ] do
                  let parsed = (parse json |> ok).model
                  Expect.equal (ModelCapabilities.image parsed parsed.model) expected "explicit override wins"

              Expect.isError
                  (parse """{"image_input":false,"image_detail_original":true}""")
                  "inconsistent overrides fail"

              Expect.isError (parse """{"image_input":"true"}""") "override must be boolean"

              Expect.isError
                  (Config.parse
                      """{"model":{"kind":"openai-chat","model":"fixture","key_env":"IMAGE_TEST_KEY","capabilities":{"image_detail_original":true}}}""")
                  "original detail requires Responses"

              let custom =
                  { configuration with
                      baseUrl = "https://compatible.example/v1" }

              Expect.equal
                  (ModelCapabilities.image custom "custom-model")
                  (true, true)
                  "custom model can explicitly opt into original" ]
