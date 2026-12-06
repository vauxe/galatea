namespace Galatea.App.Common

open System

module internal ContentMedia =
    let maximumAttachmentBytes = 64L * 1024L * 1024L

    let private png = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
    let private jpeg = [| 255uy; 216uy; 255uy |]
    let private gif87 = "GIF87a"B
    let private gif89 = "GIF89a"B
    let private riff = "RIFF"B
    let private webp = "WEBP"B

    let private startsWith (bytes: ReadOnlySpan<byte>) (signature: byte[]) =
        bytes.Length >= signature.Length
        && bytes.Slice(0, signature.Length).SequenceEqual signature

    let image (bytes: byte[]) =
        let header = ReadOnlySpan bytes

        if startsWith header png then
            Some "image/png"
        elif startsWith header jpeg then
            Some "image/jpeg"
        elif startsWith header gif87 || startsWith header gif89 then
            Some "image/gif"
        elif
            header.Length >= 12
            && startsWith header riff
            && header.Slice(8, 4).SequenceEqual webp
        then
            Some "image/webp"
        else
            None

    let detect bytes =
        image bytes |> Option.defaultValue "application/octet-stream"
