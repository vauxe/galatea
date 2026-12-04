namespace Galatea.App.Common

open System
open System.Text

module internal ContentMedia =
    let image (bytes: byte[]) =
        let starts (prefix: byte[]) =
            bytes.AsSpan().StartsWith(prefix.AsSpan())

        if starts [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |] then
            Some "image/png"
        elif starts [| 255uy; 216uy; 255uy |] then
            Some "image/jpeg"
        elif
            starts (Encoding.ASCII.GetBytes "GIF87a")
            || starts (Encoding.ASCII.GetBytes "GIF89a")
        then
            Some "image/gif"
        elif
            bytes.Length >= 12
            && starts (Encoding.ASCII.GetBytes "RIFF")
            && Encoding.ASCII.GetString(bytes, 8, 4) = "WEBP"
        then
            Some "image/webp"
        else
            None

    /// Image bytes are identified by signature; other bytes are text when the caller decoded text from them.
    let detect bytes (text: string option) =
        match image bytes, text with
        | Some media, _ -> media
        | None, Some _ -> "text/plain; charset=utf-8"
        | None, None -> "application/octet-stream"
