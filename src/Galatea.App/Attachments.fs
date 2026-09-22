namespace Galatea.App

open System
open System.IO
open System.Text
open Galatea.Core
open Galatea.Runtime

module internal Attachments =
    /// Explicit local input supplies files as immutable content. These paths are
    /// never accepted from the remote HTTP adapter or turned into filesystem scope.
    let capture limits (store: Store) workdir (body: AgentContent) (paths: string list) =
        try
            let initial = AgentContent.content body

            if initial.Length + paths.Length > limits.maxParts then
                invalidOp "Too many attachments."

            let mutable remaining = limits.maxReferencedBytes
            let previewBytes = limits.maxPreviewUtf8Bytes / int64 (max 1 paths.Length)

            let parts =
                paths
                |> List.map (fun (supplied: string) ->
                    if String.IsNullOrWhiteSpace supplied then
                        invalidOp "Attachment path is empty."

                    let path = Path.GetFullPath(supplied, workdir)

                    let filename =
                        Path.GetFileName(path) |> Option.ofObj |> Option.defaultValue supplied

                    let maximum = int (min (int64 Int32.MaxValue) remaining)

                    if maximum < 1 then
                        invalidOp "Attachments exceed the content byte limit."

                    let length, bytes =
                        BoundedIO.readDirectFileRange maximum "attachment" path 0L maximum

                    if length <> bytes.LongLength then
                        invalidOp "The complete attachment exceeds the content byte limit."

                    remaining <- remaining - length
                    let media = ContentMedia.detect bytes

                    let summary =
                        try
                            filename + "\n" + Utf8.decode bytes
                        with :? DecoderFallbackException ->
                            filename

                    let preview =
                        ContentPreview.text previewBytes summary
                        |> ExactText.tryCreate previewBytes
                        |> Result.toOption

                    let reference =
                        store.RetainContent(limits.maxReferencedBytes, media, preview, bytes)
                        |> Result.defaultWith invalidOp

                    if media.StartsWith("image/", StringComparison.Ordinal) then
                        ContentPart.Media reference
                    else
                        ContentPart.Reference reference)

            AgentContent.tryCreate limits (initial @ parts)
            |> Result.mapError (sprintf "%A")
        with error ->
            Error error.Message
