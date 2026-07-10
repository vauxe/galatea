namespace Galatea.App

open System
open Galatea.Core

// Rendering parts to plain text (the expressed output; an image becomes a short marker). The one place the App flattens
// multimodal content to a string, for logs and inward reads.
module Format =
    // Lowercase-hex of a SHA-256 digest — the one content-address encoding, shared by the blob store + memory ids.
    let hex (bytes: byte[]) : string =
        System.Security.Cryptography.SHA256.HashData bytes
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""

    let isBlobHash (hash: string) =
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
        parts
        |> List.map (function
            | Text t -> t
            | Image b -> sprintf "[image %s %s %d]" b.hash b.mediaType b.byteLength)
        |> String.concat ""

    // Extract a tool's single string argument: either a bare keyword, or the named string field of a {field: "..."}
    // JSON object. "" on absence / wrong shape / parse failure (the call site messages that into an honest-empty result).
    // The one definition of this arg convention, shared by find_tool ("query") and skill ("name") so they can't drift.
    let jsonFieldOrBare (field: string) (raw: string) : string =
        let r = if isNull raw then "" else raw.Trim()

        if r.StartsWith("{", StringComparison.Ordinal) then
            try
                use d = System.Text.Json.JsonDocument.Parse r

                match d.RootElement.TryGetProperty field with
                | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> v.GetString()
                | _ -> ""
            with _ ->
                ""
        else
            r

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

    // Parse a remember call's optional "images" field: a JSON array of the self-describing handles the adapter showed
    // the model ("[image <hash> <mediaType> <byteLength>]" — brackets/prefix tolerated). Each rebuilds a BlobRef directly (the bytes
    // are already in the store). The ONE definition is consumed by FileMemory.parseEditOf, shared by the live remember
    // handler and the ledger-replay rebuild, so multimodal memory authoring reconstructs identically on replay.
    let imagesField (raw: string) : ContentPart list =
        if String.IsNullOrWhiteSpace raw then
            []
        else
            try
                use d = System.Text.Json.JsonDocument.Parse raw

                match d.RootElement.TryGetProperty "images" with
                | true, arr when arr.ValueKind = Text.Json.JsonValueKind.Array ->
                    [ for e in arr.EnumerateArray() do
                          if e.ValueKind = Text.Json.JsonValueKind.String then
                              let s = e.GetString().Trim().TrimStart('[').Trim()

                              let s =
                                  (if s.StartsWith("image ", StringComparison.Ordinal) then
                                       s.Substring 6
                                   else
                                       s)
                                      .TrimEnd(']')
                                      .Trim()

                              match s.Split ' ' with
                              | [| h; mt; length |] when isBlobHash h && isImageMediaType mt ->
                                  match Int64.TryParse length with
                                  | true, byteLength when byteLength > 0L ->
                                      yield
                                          Image
                                              { hash = h
                                                mediaType = mt
                                                byteLength = byteLength }
                                  | _ -> ()
                              | _ -> () ]
                | _ -> []
            with _ ->
                []
