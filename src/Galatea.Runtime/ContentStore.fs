namespace Galatea.Runtime

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module ContentStore =
    let private regular (path: string) =
        if File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint then
            raise (IOException "Content paths cannot be links.")

    let private verify path expected length =
        regular path
        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if stream.Length <> length then
            raise (InvalidDataException "Content length does not match the reference.")

        let digest = SHA256.HashData stream |> Convert.ToHexStringLower

        if digest <> ContentDigest.toText expected then
            raise (InvalidDataException "Content digest does not match the reference.")

    let private prepare root maximumBytes mediaType preview (bytes: byte[]) =
        if maximumBytes < 0L then
            Error "Content byte limit must be nonnegative."
        elif bytes.LongLength > maximumBytes then
            Error "Content exceeds its byte limit."
        else
            let digest = ContentDigest.compute bytes

            let reference =
                ExactContentRef.tryCreate digest mediaType bytes.LongLength preview
                |> Result.mapError _.Message
                |> Stored.corruptOnError

            let directory = Path.Combine(root, "content")
            Directory.CreateDirectory directory |> ignore
            regular directory
            let target = Path.Combine(directory, ContentDigest.toText digest)

            if not (File.Exists target) then
                let staging = Path.Combine(directory, "." + Guid.NewGuid().ToString("N"))

                try
                    do
                        use output =
                            new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                        output.Write bytes
                        output.Flush true

                    verify staging digest bytes.LongLength

                    try
                        File.Move(staging, target)
                    with :? IOException when File.Exists target ->
                        ()
                finally
                    if File.Exists staging then
                        File.Delete staging

            verify target digest bytes.LongLength
            Ok reference

    let private register transaction reference =
        execute
            transaction
            "INSERT INTO content_objects(digest, byte_length, media_type, position) VALUES (@digest, @length, @media, @position) ON CONFLICT(digest) DO UPDATE SET available = 1 WHERE content_objects.byte_length = excluded.byte_length;"
            [ "@digest", box (ExactContentRef.digest reference |> ContentDigest.toText)
              "@length", box (ExactContentRef.byteLength reference)
              "@media", box (ExactContentRef.mediaType reference)
              "@position", box (nextPosition transaction) ]
        |> fun changed ->
            if changed <> 1 then
                invalidOp "Content metadata conflicts with the retained object."

        reference

    let private checkCapacity transaction maximum digest length =
        maximum
        |> Option.iter (fun maximum ->
            let digest = ContentDigest.toText digest

            let existing =
                scalar
                    transaction
                    "SELECT COUNT(*) FROM content_objects WHERE digest = @digest AND available = 1;"
                    [ "@digest", box digest ]
                |> unbox<int64>

            if existing = 0L then
                let used =
                    scalar
                        transaction
                        "SELECT COALESCE(SUM(byte_length), 0) FROM content_objects WHERE available = 1;"
                        []
                    |> unbox<int64>

                if length > maximum - used then
                    Dispatch.reject
                        "Retained content byte limit reached. Free retained content or increase limits.max_content_bytes.")

    type Store with
        member this.TextContent(limits, mediaType, value) =
            this.TransactWithContent(fun transaction -> this.TextContentIn(transaction, limits, mediaType, value))

        member this.RetainContent(maximumBytes, mediaType, preview, bytes: byte[]) =
            this.WithContentLock(fun () ->
                try
                    this.Transact(fun transaction ->
                        checkCapacity
                            transaction
                            this.MaximumContentBytes
                            (ContentDigest.compute bytes)
                            bytes.LongLength)
                    |> Result.bind (fun () ->
                        prepare this.Directory maximumBytes mediaType preview bytes
                        |> Result.bind (fun reference ->
                            this.Transact(fun transaction -> register transaction reference)))
                with
                | :? StoreFailure -> reraise ()
                // boundary: Content retention reports filesystem failures as Result while preserving StoreFailure.
                | failure -> Error failure.Message)

        /// Caller holds the content lock before opening this transaction. Managed
        /// content bytes commit before their reference; a rollback leaves only an
        /// unreferenced file that ordinary retention can collect.
        member internal this.TextContentIn(transaction, limits: ContentLimits, mediaType, value: string) =
            match ExactText.tryCreate limits.maxInlineUtf8Bytes value with
            | Ok text ->
                AgentContent.tryCreate limits [ ContentPart.Text text ]
                |> Result.mapError _.Message
                |> Stored.corruptOnError
            | Error _ ->
                let preview =
                    ContentPreview.text limits.maxPreviewUtf8Bytes value
                    |> ExactText.tryCreate limits.maxPreviewUtf8Bytes
                    |> Result.mapError _.Message
                    |> Stored.corruptOnError
                    |> Some

                let bytes = Utf8.encode value
                checkCapacity transaction this.MaximumContentBytes (ContentDigest.compute bytes) bytes.LongLength

                let reference =
                    prepare this.Directory limits.maxReferencedBytes mediaType preview bytes
                    |> Result.defaultWith Dispatch.reject
                    |> register transaction

                AgentContent.tryCreate limits [ ContentPart.Reference reference ]
                |> Result.mapError _.Message
                |> Stored.corruptOnError

        member this.ReadContent(reference, offset: int64, count: int, maximumReadBytes: int) =
            if offset < 0L || count < 1 || count > maximumReadBytes then
                Error "Invalid content range or read limit."
            else
                this.WithContentLock(fun () ->
                    try
                        let digest = ExactContentRef.digest reference

                        let metadata =
                            this.Transact(fun transaction ->
                                query
                                    transaction
                                    "SELECT byte_length FROM content_objects WHERE digest = @digest AND available = 1;"
                                    [ "@digest", box (ContentDigest.toText digest) ]
                                    (fun reader -> reader.GetInt64 0)
                                |> List.tryHead)
                            |> Stored.corruptOnError

                        match metadata with
                        | None -> Error "Content is unavailable."
                        | Some length when length <> ExactContentRef.byteLength reference || offset > length ->
                            Error "Reference metadata or offset does not match retained content."
                        | Some length ->
                            let directory = Path.Combine(this.Directory, "content")
                            regular directory
                            let path = Path.Combine(directory, ContentDigest.toText digest)
                            regular path
                            use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

                            if input.Length <> length then
                                raise (InvalidDataException "Content length does not match its metadata.")

                            let stamp () =
                                digest, length, File.GetLastWriteTimeUtc path, File.GetCreationTimeUtc path

                            let key = stamp ()
                            let rangeLength = int (min (int64 count) (length - offset))

                            let range (bytes: byte[]) =
                                Array.sub bytes (int offset) rangeLength

                            match this.ContentReadCache with
                            | Some(cachedKey, bytes) when cachedKey = key -> Ok(range bytes)
                            | _ ->
                                this.ContentReadCache <- None
                                let cacheable = length <= 64L * 1024L * 1024L
                                let copyOffset = if cacheable then 0L else offset
                                let bytes = Array.zeroCreate<byte> (if cacheable then int length else rangeLength)
                                use hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                                let buffer = Array.zeroCreate<byte> 8192
                                let mutable position = 0L
                                let mutable reading = true

                                while reading do
                                    let received = input.Read(buffer, 0, buffer.Length)

                                    if received = 0 then
                                        reading <- false
                                    else
                                        hash.AppendData(buffer, 0, received)
                                        let start = max position copyOffset
                                        let finish = min (position + int64 received) (copyOffset + int64 bytes.Length)

                                        if finish > start then
                                            Buffer.BlockCopy(
                                                buffer,
                                                int (start - position),
                                                bytes,
                                                int (start - copyOffset),
                                                int (finish - start)
                                            )

                                        position <- position + int64 received

                                        if position > length then
                                            raise (IOException "Content changed during the read.")

                                if
                                    position <> length
                                    || Convert.ToHexStringLower(hash.GetHashAndReset()) <> ContentDigest.toText digest
                                then
                                    raise (InvalidDataException "Content digest does not match the reference.")

                                if stamp () <> key then
                                    raise (IOException "Content changed during the read.")

                                if cacheable then
                                    this.ContentReadCache <- Some(key, bytes)
                                    Ok(range bytes)
                                else
                                    Ok bytes
                    with
                    | :? StoreFailure -> reraise ()
                    // boundary: Content reads report corrupt or unreadable external files as Result while preserving StoreFailure.
                    | failure -> Error failure.Message)

        member this.CaptureContent(limits: ContentLimits, mediaType, bytes: byte[]) =
            let preview =
                try
                    Some(
                        ContentPreview.text limits.maxPreviewUtf8Bytes (Utf8.decode bytes)
                        |> ExactText.tryCreate limits.maxPreviewUtf8Bytes
                        |> Result.mapError _.Message
                        |> Stored.corruptOnError
                    )
                with :? DecoderFallbackException ->
                    None

            let retained =
                this.RetainContent(limits.maxReferencedBytes, mediaType, preview, bytes)

            match retained with
            | Ok reference -> reference
            | Error _ ->
                let digest = ContentDigest.compute bytes

                let problem =
                    ContentPreview.text
                        limits.maxPreviewUtf8Bytes
                        "Content unavailable: the action returned, but its result could not be saved."

                let preview =
                    ExactText.tryCreate limits.maxPreviewUtf8Bytes problem
                    |> Result.mapError _.Message
                    |> Stored.corruptOnError
                    |> Some

                ExactContentRef.tryCreate digest mediaType bytes.LongLength preview
                |> Result.mapError _.Message
                |> Stored.corruptOnError

        member this.ContentReference(digest: ContentDigest) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT byte_length, media_type FROM content_objects WHERE digest = @digest AND available = 1;"
                    [ "@digest", box (ContentDigest.toText digest) ]
                    (fun reader ->
                        ExactContentRef.tryCreate digest (reader.GetString 1) (reader.GetInt64 0) None
                        |> Result.mapError _.Message
                        |> Stored.corruptOnError)
                |> List.tryHead)

        member this.PresentContent(limits: ContentLimits, inlineBytes: int64, value: AgentContent) =
            let original = AgentContent.parts value

            let totalText =
                original
                |> List.sumBy (function
                    | ContentPart.Text text -> ExactText.utf8ByteLength text
                    | _ -> 0L)

            let existingPreview =
                AgentContent.references value
                |> List.sumBy (fun reference ->
                    ExactContentRef.preview reference
                    |> Option.map ExactText.utf8ByteLength
                    |> Option.defaultValue 0L)

            let previewBudget =
                max 0L (limits.maxPreviewUtf8Bytes - existingPreview)
                / int64 (max 1 original.Length)

            let parts =
                original
                |> List.map (function
                    | ContentPart.Text text when totalText > min inlineBytes limits.maxInlineUtf8Bytes ->
                        this.CaptureContent(
                            { limits with
                                maxPreviewUtf8Bytes = previewBudget },
                            "text/plain; charset=utf-8",
                            Utf8.encode (ExactText.value text)
                        )
                        |> ContentPart.Reference
                    | part -> part)

            match AgentContent.tryCreate limits parts with
            | Ok content -> Ok content
            | Error _ ->
                // A returned action must keep its result identity even if the presentation is too large.
                let bytes = Serialization.encode value

                let reference =
                    this.CaptureContent(limits, "application/vnd.galatea.content+json", bytes)

                AgentContent.tryCreate
                    { limits with
                        maxReferencedBytes = Int64.MaxValue }
                    [ ContentPart.Reference reference ]
                |> Result.mapError _.Message
