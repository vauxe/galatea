namespace Galatea.App

open System
open System.Text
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

    // The provider-wire tool-name contract. Anthropic and OpenAI both require `^[a-zA-Z0-9_-]{1,64}$` for a
    // published tool/function name; a name outside it fails every model attempt while the catalog is mounted.
    // Validated where catalog names are formed (config prefixes, MCP discovery), not inside provider adapters.
    let isValidToolName (name: string) =
        name.Length >= 1
        && name.Length <= 64
        && name
           |> Seq.forall (fun c ->
               'a' <= c && c <= 'z'
               || 'A' <= c && c <= 'Z'
               || '0' <= c && c <= '9'
               || c = '_'
               || c = '-')

    let isImageMediaType (mediaType: string) =
        match mediaType with
        | "image/png"
        | "image/jpeg"
        | "image/gif"
        | "image/webp" -> true
        | _ -> false

    let partsText (parts: ContentPart list) : string =
        parts |> List.map ContentPart.render |> String.concat ""

    let scalarCount (text: string) =
        let mutable offset = 0
        let mutable count = 0

        while offset < text.Length do
            let scalar = Rune.GetRuneAt(text, offset)
            offset <- offset + scalar.Utf16SequenceLength
            count <- count + 1

        count

    let prefixScalars count (text: string) =
        let target = max 0 count
        let mutable offset = 0
        let mutable seen = 0

        while offset < text.Length && seen < target do
            let scalar = Rune.GetRuneAt(text, offset)
            offset <- offset + scalar.Utf16SequenceLength
            seen <- seen + 1

        text.Substring(0, offset)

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
