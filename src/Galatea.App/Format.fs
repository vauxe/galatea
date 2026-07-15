namespace Galatea.App

open System
open Galatea.Core

// Rendering parts to plain text (the expressed output; an image becomes a short marker). The one place the App flattens
// multimodal content to a string, for logs and inward reads.
module Format =
    // Lowercase-hex of a SHA-256 digest — the one content-address encoding, shared by the blob store + memory ids.
    let sha256Hex (bytes: byte[]) : string =
        System.Security.Cryptography.SHA256.HashData bytes
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""

    let isSha256Hex (hash: string) =
        hash.Length = 64
        && hash |> Seq.forall (fun c -> '0' <= c && c <= '9' || 'a' <= c && c <= 'f')

    let isImageMediaType (mediaType: string) =
        match mediaType with
        | "image/png"
        | "image/jpeg"
        | "image/gif"
        | "image/webp" -> true
        | _ -> false

    let partsText (parts: ContentPart list) : string =
        parts |> List.map ContentPart.render |> String.concat ""

    // The image file types the runtime recognizes (an image is ingested as a native Image part, anything else as text).
    // The one definition used by console `@image` ingest.
    let imageMediaTypeOf (path: string) : string option =
        match (System.IO.Path.GetExtension path).ToLowerInvariant() with
        | ".png" -> Some "image/png"
        | ".jpg"
        | ".jpeg" -> Some "image/jpeg"
        | ".gif" -> Some "image/gif"
        | ".webp" -> Some "image/webp"
        | _ -> None
