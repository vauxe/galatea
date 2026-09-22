namespace Galatea.App

open System
open System.Text
open Galatea.Core

module internal ContentMedia =
    let detect (bytes: byte[]) =
        let starts (prefix: byte[]) =
            bytes.AsSpan().StartsWith(prefix.AsSpan())

        if starts [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |] then
            "image/png"
        elif starts [| 255uy; 216uy; 255uy |] then
            "image/jpeg"
        elif
            starts (Encoding.ASCII.GetBytes "GIF87a")
            || starts (Encoding.ASCII.GetBytes "GIF89a")
        then
            "image/gif"
        elif
            bytes.Length >= 12
            && starts (Encoding.ASCII.GetBytes "RIFF")
            && Encoding.ASCII.GetString(bytes, 8, 4) = "WEBP"
        then
            "image/webp"
        else
            try
                Utf8.decode bytes |> ignore
                "text/plain; charset=utf-8"
            with :? DecoderFallbackException ->
                "application/octet-stream"
