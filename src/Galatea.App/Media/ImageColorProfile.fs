namespace Galatea.App.Media

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Text

/// Copy original RGB ICC data around pixel-only encoding; do not synthesize a replacement profile.
module internal ImageColorProfile =
    let private invalid () =
        raise (InvalidDataException "Invalid image color-profile container.")

    // Source metadata is optional. Failures while writing the encoded image still propagate.
    let private readProfile read =
        try
            read ()
        with
        | :? InvalidDataException
        | :? EndOfStreamException -> None

    let private rgb (profile: ReadOnlySpan<byte>) =
        profile.Length >= 20 && profile.Slice(16, 4).SequenceEqual("RGB "B)

    let private pngChunks (bytes: byte[]) =
        seq {
            let mutable offset = 8
            let mutable ended = false

            while not ended && offset < bytes.Length do
                if bytes.Length - offset < 12 then
                    invalid ()

                let length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4))

                if uint64 length > uint64 (bytes.Length - offset - 12) then
                    invalid ()

                let name = Encoding.ASCII.GetString(bytes, offset + 4, 4)
                yield name, offset, int length + 12
                ended <- name = "IEND"
                offset <- offset + int length + 12
        }

    let private png source (encoded: byte[]) =
        let profile =
            readProfile (fun () ->
                pngChunks source
                |> Seq.tryFind (fun (name, _, _) -> name = "iCCP")
                |> Option.bind (fun (_, offset, count) ->
                    let payload = source.AsSpan(offset + 8, count - 12)
                    let terminator = payload.IndexOf(0uy)

                    if
                        terminator < 1
                        || terminator > 79
                        || terminator + 2 >= payload.Length
                        || payload[terminator + 1] <> 0uy
                    then
                        invalid ()

                    use input =
                        new MemoryStream(source, offset + 10 + terminator, payload.Length - terminator - 2, false)

                    use compressed = new ZLibStream(input, CompressionMode.Decompress)
                    // Only the ICC header is needed. Keep the original compressed chunk and CRC unchanged.
                    let header = Array.zeroCreate<byte> 20
                    compressed.ReadExactly header

                    if rgb (ReadOnlySpan header) then
                        Some(offset, count)
                    else
                        None))

        match profile with
        | None -> encoded
        | Some(offset, count) ->
            Array.concat
                [ yield encoded[..7]
                  for name, start, length in pngChunks encoded do
                      if not (List.contains name [ "iCCP"; "sRGB"; "gAMA"; "cHRM" ]) then
                          yield encoded[start .. start + length - 1]

                      if name = "IHDR" then
                          yield source[offset .. offset + count - 1] ]

    let private jpegSegments (bytes: byte[]) =
        seq {
            let mutable offset = 2
            let mutable ended = false

            while not ended && offset < bytes.Length do
                let start = offset

                if bytes[offset] <> 0xffuy then
                    invalid ()

                while offset < bytes.Length && bytes[offset] = 0xffuy do
                    offset <- offset + 1

                if offset >= bytes.Length then
                    invalid ()

                let marker = bytes[offset]
                offset <- offset + 1

                if marker = 0xdauy || marker = 0xd9uy then
                    ended <- true
                elif marker = 1uy || (marker >= 0xd0uy && marker <= 0xd8uy) then
                    ()
                else
                    if bytes.Length - offset < 2 then
                        invalid ()

                    let length = int (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2)))

                    if length < 2 || length > bytes.Length - offset then
                        invalid ()

                    yield marker, start, offset + length - start, offset + 2, length - 2
                    offset <- offset + length
        }

    let private jpeg source (encoded: byte[]) =
        let profile =
            readProfile (fun () ->
                let segments =
                    jpegSegments source
                    |> Seq.choose (fun (marker, start, count, payload, length) ->
                        if
                            marker = 0xe2uy
                            && length >= 14
                            && source.AsSpan(payload, 12).SequenceEqual("ICC_PROFILE\000"B)
                        then
                            Some(
                                int source[payload + 12],
                                int source[payload + 13],
                                start,
                                count,
                                payload + 14,
                                length - 14
                            )
                        else
                            None)
                    |> Seq.sortBy (fun (index, _, _, _, _, _) -> index)
                    |> Seq.toArray

                segments
                |> Array.iteri (fun index (sequence, total, _, _, _, _) ->
                    if sequence <> index + 1 || total <> segments.Length then
                        invalid ())

                // Read only the header, even when its bytes span several ICC segments.
                let header =
                    segments
                    |> Seq.collect (fun (_, _, _, _, start, length) ->
                        seq { for i in start .. start + length - 1 -> source[i] })
                    |> Seq.truncate 20
                    |> Seq.toArray

                if rgb (ReadOnlySpan header) then Some segments else None)

        match profile with
        | None -> encoded
        | Some segments ->
            // Keep the encoder's JFIF header first and place ICC segments before the scan.
            let position =
                jpegSegments encoded
                |> Seq.fold (fun _ (_, start, count, _, _) -> start + count) 2

            Array.concat
                [ yield encoded[.. position - 1]
                  for _, _, start, length, _, _ in segments do
                      yield source[start .. start + length - 1]
                  yield encoded[position..] ]

    let private webpChunks (bytes: byte[]) =
        seq {
            let mutable offset = 12

            while offset < bytes.Length do
                if bytes.Length - offset < 8 then
                    invalid ()

                let length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4))
                let count = 8UL + uint64 length + uint64 (length % 2u)

                if count > uint64 (bytes.Length - offset) then
                    invalid ()

                yield Encoding.ASCII.GetString(bytes, offset, 4), offset, int count, int length
                offset <- offset + int count
        }

    let private webp source (encoded: byte[]) =
        let profile =
            readProfile (fun () ->
                webpChunks source
                |> Seq.tryFind (fun (name, _, _, _) -> name = "ICCP")
                |> Option.bind (fun (_, start, count, length) ->
                    if rgb (ReadOnlySpan(source, start + 8, length)) then
                        Some(start, count)
                    else
                        None))

        match profile with
        | None -> encoded
        | Some(start, count) ->
            let chunks = webpChunks encoded |> Seq.toList

            let extended =
                match chunks |> List.tryFind (fun (name, _, _, _) -> name = "VP8X") with
                | Some(_, offset, count, length) ->
                    if length <> 10 then
                        invalid ()

                    encoded[offset .. offset + count - 1]
                | None ->
                    // This pipeline encodes WebP losslessly. Extract dimensions and alpha from VP8L.
                    let _, offset, _, length =
                        chunks
                        |> List.tryFind (fun (name, _, _, _) -> name = "VP8L")
                        |> Option.defaultWith invalid

                    if length < 5 || encoded[offset + 8] <> 0x2fuy then
                        invalid ()

                    let bits = BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(offset + 9, 4))
                    let header = Array.zeroCreate<byte> 18
                    Array.Copy("VP8X"B, header, 4)
                    header[4] <- 10uy
                    header[8] <- if bits &&& 0x10000000u <> 0u then 0x10uy else 0uy
                    let width, height = bits &&& 0x3fffu, (bits >>> 14) &&& 0x3fffu

                    for i in 0..2 do
                        header[12 + i] <- byte ((width >>> (8 * i)) &&& 255u)
                        header[15 + i] <- byte ((height >>> (8 * i)) &&& 255u)

                    header

            extended[8] <- extended[8] ||| 0x20uy

            let result =
                Array.concat
                    [ yield encoded[..11]
                      yield extended
                      yield source[start .. start + count - 1]
                      for name, offset, count, _ in chunks do
                          if name <> "VP8X" && name <> "ICCP" then
                              yield encoded[offset .. offset + count - 1] ]

            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), uint32 (result.Length - 8))
            result

    let preserve media source encoded =
        match media with
        | "image/png" -> png source encoded
        | "image/jpeg" -> jpeg source encoded
        | "image/webp" -> webp source encoded
        | _ -> encoded
