namespace Galatea.App

open System
open System.IO
open System.Text
open Galatea.Core
open Galatea.Runtime
open ResultWorkflow

module internal Attachments =
    /// Explicit local input supplies files as immutable content. These paths are
    /// never accepted from the remote HTTP adapter or turned into filesystem scope.
    let capture limits (store: Store) workdir (body: AgentContent) (paths: string list) =
        result {
            let initial = AgentContent.parts body
            do! check (initial.Length + paths.Length <= limits.maxParts) "Too many attachments."
            let mutable remaining = limits.maxReferencedBytes
            let previewBytes = limits.maxPreviewUtf8Bytes / int64 (max 1 paths.Length)

            let captureFile supplied =
                result {
                    do! check (not (String.IsNullOrWhiteSpace supplied)) "Attachment path is empty."

                    let! path =
                        try
                            Ok(Path.GetFullPath(supplied, workdir))
                        with
                        | :? ArgumentException as failure -> Error failure.Message
                        | :? NotSupportedException as failure -> Error failure.Message
                        | :? PathTooLongException as failure -> Error failure.Message

                    let filename =
                        Path.GetFileName(path) |> Option.ofObj |> Option.defaultValue supplied

                    let maximum = int (min (int64 Int32.MaxValue) remaining)
                    do! check (maximum >= 1) "Attachments exceed the content byte limit."

                    let! bytes =
                        try
                            Ok(BoundedIO.readDirectFile maximum "attachment" path)
                        with
                        | :? IOException as failure -> Error failure.Message
                        | :? InvalidDataException as failure -> Error failure.Message
                        | :? UnauthorizedAccessException as failure -> Error failure.Message

                    remaining <- remaining - bytes.LongLength

                    let text =
                        try
                            Some(Utf8.decode bytes)
                        with :? DecoderFallbackException ->
                            None

                    let media = ContentMedia.detectWithText bytes text

                    let summary =
                        text
                        |> Option.map (fun text -> filename + "\n" + text)
                        |> Option.defaultValue filename

                    let preview =
                        ContentPreview.text previewBytes summary
                        |> ExactText.tryCreate previewBytes
                        |> Result.toOption

                    let! reference = store.RetainContent(limits.maxReferencedBytes, media, preview, bytes)

                    return
                        if media.StartsWith("image/", StringComparison.Ordinal) then
                            ContentPart.Media reference
                        else
                            ContentPart.Reference reference
                }

            let! parts = traverse captureFile paths
            return! AgentContent.tryCreate limits (initial @ parts) |> Result.mapError _.Message
        }
