namespace Galatea.App

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Agent
open ResultWorkflow

/// Bytes a client selected or attached, before they belong to a Session.
type internal SelectedContent =
    { name: string
      media: string
      bytes: byte array }

type internal PendingCapture =
    { content: SelectedContent
      session: SessionId option
      workdir: string }

/// Captured workspace selections waiting for a message. Captures are drafts, so the set is bounded
/// by count and bytes and the oldest are evicted; a redeemed capture leaves the set.
type internal CaptureDrafts =
    {
        pending: Map<string, PendingCapture>
        /// Tokens oldest first.
        order: string list
        total: int64
    }

module internal CaptureDrafts =
    let maximumCount = 128
    let maximumBytes = 64L * 1024L * 1024L

    let empty =
        { pending = Map.empty
          order = []
          total = 0L }

    let rec private evict drafts =
        match drafts.order with
        | oldest :: rest when drafts.pending.Count > maximumCount || drafts.total > maximumBytes ->
            let size =
                drafts.pending
                |> Map.tryFind oldest
                |> Option.map _.content.bytes.LongLength
                |> Option.defaultValue 0L

            evict
                { pending = drafts.pending.Remove oldest
                  order = rest
                  total = drafts.total - size }
        | _ -> drafts

    let issue token (capture: PendingCapture) drafts =
        evict
            { pending = drafts.pending.Add(token, capture)
              order = drafts.order @ [ token ]
              total = drafts.total + capture.content.bytes.LongLength }

    /// Takes the captures a message to `session` in `workdir` names, or the reason one cannot be used.
    let redeem (tokens: string list) (session: SessionId option) (workdir: string) drafts =
        result {
            let! captures =
                tokens
                |> traverse (fun token ->
                    match drafts.pending.TryFind token with
                    | Some capture when
                        HostFilePath.samePath capture.workdir workdir
                        && (capture.session.IsNone || capture.session = session)
                        ->
                        Ok(token, capture)
                    | Some _ -> Error "A captured reference belongs to another Session or workspace."
                    | None -> Error "A captured reference expired; capture it again.")

            let taken = captures |> List.map fst |> Set.ofList

            return
                captures |> List.map (snd >> _.content),
                { pending = drafts.pending |> Map.filter (fun token _ -> not (taken.Contains token))
                  order = drafts.order |> List.filter (fun token -> not (taken.Contains token))
                  total =
                    drafts.total
                    - (captures |> List.sumBy (fun (_, capture) -> capture.content.bytes.LongLength)) }
        }

/// How one attachment enters a message.
[<RequireQualifiedAccess>]
type internal AttachmentPlan =
    | Image of SelectedContent
    | Text of SelectedContent * text: string

module internal BackendContent =
    let maximumAttachments = 32
    let private inlineChars = 30_000
    let private strict = UTF8Encoding(false, true)

    let decode (bytes: byte array) =
        try
            Some(strict.GetString bytes)
        with :? DecoderFallbackException ->
            None

    let digest (bytes: byte array) =
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData bytes)

    /// Images stay images and text becomes text; other binary content is refused.
    let plan (contents: SelectedContent list) =
        result {
            do! check (contents.Length <= maximumAttachments) "Too many attachments."

            return!
                contents
                |> traverse (fun content ->
                    if content.media.StartsWith("image/", StringComparison.Ordinal) then
                        Ok(AttachmentPlan.Image content)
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
            Part.Saved(file, "Attachment " + content.name + " (saved in full):\n" + text.Substring(0, 2_000))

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
    /// The client selector that named a root Session, stored with the Session so it survives restarts.
    let private selectorFile sessionDirectory =
        Path.Combine(sessionDirectory, "selector")

    let writeSelector sessionDirectory (selector: string) =
        Directory.CreateDirectory(sessionDirectory: string) |> ignore
        File.WriteAllText(selectorFile sessionDirectory, selector)

    let readSelector sessionDirectory =
        let path = selectorFile sessionDirectory

        if File.Exists path then
            Some(File.ReadAllText path)
        else
            None

    let private maximumAttachmentBytes = 64L * 1024L * 1024L

    /// Reads explicit local attachment paths. They come only from local clients and never widen file authority.
    let read workdir (paths: string list) =
        result {
            do! check (paths.Length <= BackendContent.maximumAttachments) "Too many attachments."

            let readOne (remaining: int64) supplied =
                result {
                    do! check (not (String.IsNullOrWhiteSpace supplied)) "Attachment path is empty."
                    let! path = HostFilePath.fullPathFrom workdir supplied
                    let maximum = int (min (int64 Int32.MaxValue) remaining)
                    do! check (maximum >= 1) "Attachments exceed the content byte limit."

                    let! bytes =
                        try
                            Ok(BoundedIO.readDirectFile maximum "attachment" path)
                        with
                        | :? IOException as failure -> Error failure.Message
                        | :? InvalidDataException as failure -> Error failure.Message
                        | :? UnauthorizedAccessException as failure -> Error failure.Message

                    return
                        { name = Path.GetFileName path |> Option.ofObj |> Option.defaultValue supplied
                          media = ContentMedia.detect bytes (BackendContent.decode bytes)
                          bytes = bytes }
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
    let save (sessionDirectory: string) (plans: AttachmentPlan list) =
        plans
        |> List.map (fun plan ->
            let content = BackendContent.content plan
            let relative = BackendContent.fileName (Guid.NewGuid().ToString("N")) content.name
            let path = Path.Combine(sessionDirectory, relative)
            Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
            File.WriteAllBytes(path, content.bytes)
            BackendContent.part (FileRef relative) plan)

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

    let length (path: string) =
        if File.Exists path then
            Some (FileInfo path).Length
        else
            None

    /// Up to `maximum` bytes of a file from `offset`, with the file length.
    let range (path: string) (offset: int64) (maximum: int) =
        let length = (FileInfo path).Length

        if offset < 0L || offset > length || maximum < 1 then
            Error "Content read bounds are invalid."
        else
            use stream = File.OpenRead path
            stream.Position <- offset
            let buffer = Array.zeroCreate<byte> (int (min (int64 maximum) (length - offset)))
            stream.ReadExactly(buffer, 0, buffer.Length)
            Ok(buffer, length)

    let copyFolders (source: string) (target: string) (folders: string list) =
        for folder in folders do
            let from = Path.Combine(source, folder)

            if Directory.Exists from then
                let into = Path.Combine(target, folder)
                Directory.CreateDirectory into |> ignore

                for file in Directory.EnumerateFiles from do
                    File.Copy(file, Path.Combine(into, Path.GetFileName file |> nonNull), true)
