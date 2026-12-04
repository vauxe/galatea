namespace Galatea.App.Backend

open System
open System.IO
open System.Text
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Media
open Galatea.App.Common.ResultWorkflow

/// Bytes a client selected or attached, before they belong to a Session.
type internal SelectedContent =
    {
        name: string
        media: string
        bytes: byte array
    }

/// How one attachment enters a message.
[<RequireQualifiedAccess>]
type internal AttachmentPlan =
    | Image of SelectedContent
    | Text of SelectedContent * text: string

module internal BackendContent =
    let maximumAttachments = 32
    let maximumImageBytes = 20 * 1024 * 1024
    let private inlineChars = 30_000
    let private strict = UTF8Encoding(false, true)

    let decode (bytes: byte array) =
        try
            Some(strict.GetString bytes)
        with :? DecoderFallbackException ->
            None

    /// Images stay images and text becomes text; other binary content is refused.
    let plan (contents: SelectedContent list) =
        result {
            do! check (contents.Length <= maximumAttachments) "Too many attachments."

            return!
                contents
                |> traverse (fun content ->
                    if content.media.StartsWith("image/", StringComparison.Ordinal) then
                        if content.bytes.Length > maximumImageBytes then
                            Error $"Attachment %s{content.name} exceeds the %d{maximumImageBytes}-byte image limit."
                        else
                            (try
                                ImagePreparation.tryPrepareHigh content.bytes
                             with :? NotSupportedException as failure ->
                                 Error failure.Message)
                            |> Result.mapError (fun reason -> $"Attachment %s{content.name}: %s{reason}")
                            |> Result.map (fun image ->
                                AttachmentPlan.Image
                                    { content with
                                        bytes = image.bytes
                                        media = image.mediaType
                                    })
                    else
                        match decode content.bytes with
                        | Some text -> Ok(AttachmentPlan.Text(content, text))
                        | None -> Error("Attachment " + content.name + " is neither text nor an image."))
        }

    /// The part for a planned attachment saved as `file`.
    let part (file: FileRef) =
        function
        | AttachmentPlan.Image content -> Part.Image(file, content.media)
        | AttachmentPlan.Text(content, text) when text.Length <= inlineChars ->
            Part.Text("Attachment " + content.name + ":\n" + text)
        | AttachmentPlan.Text(content, text) ->
            let length = if Char.IsHighSurrogate text[1_999] then 1_999 else 2_000
            Part.Saved(file, "Attachment " + content.name + " (saved in full):\n" + text.Substring(0, length))

    let content =
        function
        | AttachmentPlan.Image content
        | AttachmentPlan.Text(content, _) -> content

    /// A stored file name that keeps the attachment's name readable.
    let fileName (unique: string) (name: string) =
        let cleaned =
            name
            |> String.map (fun c ->
                if Array.contains c (Path.GetInvalidFileNameChars()) then
                    '_'
                else
                    c)
            |> _.TrimStart('.')

        Path.Combine(
            "files",
            unique
            + "-"
            + (if cleaned = "" then
                   "attachment"
               else
                   UnicodeText.prefixUtf8Bytes 96L cleaned)
        )

    /// The message parts for client text and attachments.
    let messageParts (text: string) (attachments: Part list) =
        let parts =
            (if String.IsNullOrEmpty text then [] else [ Part.Text text ]) @ attachments

        check (not parts.IsEmpty) "A message needs text or an attachment."
        |> Result.map (fun () -> parts)

/// File I/O for attachments and stored Session content.
module internal BackendFiles =
    let private maximumAttachmentBytes = 64L * 1024L * 1024L

    /// Reads explicit local attachment paths. They come only from local clients and never widen file authority.
    let read workdir (paths: string list) =
        result {
            do! check (paths.Length <= BackendContent.maximumAttachments) "Too many attachments."

            let readOne (remaining: int64) supplied =
                result {
                    do! check (not (String.IsNullOrWhiteSpace supplied)) "Attachment path is empty."

                    let! path =
                        match workdir with
                        | Some directory -> HostFilePath.fullPathFrom directory supplied
                        | None when Path.IsPathFullyQualified supplied -> HostFilePath.fullPath supplied
                        | None -> Error "A relative attachment path requires a workspace."

                    let maximum = int (min (int64 Int32.MaxValue) remaining)
                    do! check (maximum >= 1) "Attachments exceed the content byte limit."

                    let! bytes =
                        BoundedIO.tryReadDirectFile maximum "attachment" path
                        |> Result.mapError _.Message

                    return
                        {
                            name = Path.GetFileName path
                            media = ContentMedia.detect bytes (BackendContent.decode bytes)
                            bytes = bytes
                        }
                }

            let! contents, _ =
                paths
                |> List.fold
                    (fun state supplied ->
                        state
                        |> Result.bind (fun (read, remaining) ->
                            readOne remaining supplied
                            |> Result.map (fun content -> read @ [ content ], remaining - content.bytes.LongLength)))
                    (Ok([], maximumAttachmentBytes))

            return contents
        }

    /// Saves planned attachments under the Session directory and returns their parts.
    let save (sessionDirectory: string) (owned: ResizeArray<string>) (plans: AttachmentPlan list) =
        plans
        |> List.map (fun plan ->
            let content = BackendContent.content plan
            let relative = BackendContent.fileName (Guid.NewGuid().ToString("N")) content.name
            let path = Path.Combine(sessionDirectory, relative)
            Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
            use stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)
            owned.Add path
            stream.Write(content.bytes.AsSpan())
            BackendContent.part (FileRef relative) plan)

    let discard (owned: ResizeArray<string>) =
        let mutable failure = None

        for path in owned do
            try
                File.Delete path
            with
            | :? IOException
            | :? UnauthorizedAccessException as error -> failure <- Some error

        failure

    /// The full path of a stored Session file, refusing references that leave the Session directory.
    let resolve (sessionDirectory: string) (reference: string) =
        result {
            let! path = HostFilePath.fullPathFrom sessionDirectory reference
            let root = Path.GetFullPath sessionDirectory

            do!
                check
                    (HostFilePath.within root path
                     && not (HostFilePath.samePath root path)
                     && File.Exists path)
                    "Content is unavailable."

            return path
        }

    let readWindow offset count path =
        result {
            try
                use input = BoundedIO.openBoundedFile path
                let total = input.Length
                do! check (offset <= total) "Record text offset exceeds its length."
                input.Position <- offset
                // On .NET 11, exposing the handle synchronizes the O_NONBLOCK descriptor with Position.
                input.SafeFileHandle |> ignore

                let bytes = Array.zeroCreate<byte>(int (min (total - offset) (int64 count)))
                input.ReadExactly(bytes.AsSpan())
                return total, bytes
            with
            | :? IOException
            | :? UnauthorizedAccessException
            | :? NotSupportedException as failure -> return! Error failure.Message
        }

    let length (path: string) =
        try
            let file = FileInfo path
            if file.Exists then Some file.Length else None
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? NotSupportedException -> None

    let observedLength (path: string) =
        try
            FileInfo(path).Length
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> 0L

    let treeLength (root: string) (cancellation: System.Threading.CancellationToken) =
        let mutable bytes = 0L
        let mutable remaining = 1_000_000
        let mutable complete = true

        let rec walk path depth =
            try
                let attributes = File.GetAttributes(path: string)

                if not (attributes.HasFlag FileAttributes.ReparsePoint) then
                    if attributes.HasFlag FileAttributes.Directory then
                        if depth = 64 then
                            complete <- false
                        else
                            use entries = (Directory.EnumerateFileSystemEntries path).GetEnumerator()

                            while complete && entries.MoveNext() do
                                cancellation.ThrowIfCancellationRequested()
                                remaining <- remaining - 1

                                if remaining < 0 then
                                    complete <- false
                                else
                                    walk entries.Current (depth + 1)
                    else
                        bytes <- bytes + observedLength path
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> ()

        walk root 0

        if complete then
            Ok bytes
        else
            Error "The sessions directory exceeds the status scan limit."

    let copyFolders (source: string) (target: string) (folders: string list) =
        for folder in folders do
            let from = Path.Combine(source, folder)

            if Directory.Exists from then
                let into = Path.Combine(target, folder)
                Directory.CreateDirectory into |> ignore

                for file in Directory.EnumerateFiles from do
                    File.Copy(file, Path.Combine(into, Path.GetFileName file), true)
