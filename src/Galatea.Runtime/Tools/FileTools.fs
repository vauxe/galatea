namespace Galatea.App.Tools

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// What the first bytes of a file say about how to show it.
[<RequireQualifiedAccess>]
type FileKind =
    | Image of mediaType: string
    | Binary
    | Text

[<RequireQualifiedAccess>]
type Occurrences =
    | Unique
    | All

[<RequireQualifiedAccess>]
type EditRefusal =
    | NotFound
    | Ambiguous of count: int
    | TooLarge

/// File text with its byte-order mark recorded, so an edit writes the mark back.
type Utf8Text = { bom: bool; text: string }

[<RequireQualifiedAccess>]
type internal WorkspacePublication =
    | Published
    | SyncFailed of reason: string

/// Pure decisions for the file tools.
module FileText =
    [<Literal>]
    let defaultLineLimit = 2000

    [<Literal>]
    let maximumLineCharacters = 2000

    let classify (detectMedia: byte array -> string) (sample: byte array) =
        match detectMedia sample with
        | media when media.StartsWith("image/", StringComparison.Ordinal) -> FileKind.Image media
        | _ when sample.AsSpan().Contains 0uy -> FileKind.Binary
        | _ -> FileKind.Text

    [<Literal>]
    let maximumPageBytes = 24 * 1024

    let private preamble = Encoding.UTF8.GetPreamble()

    let private textBytes (bytes: byte array) =
        let span = ReadOnlySpan bytes

        if span.StartsWith(preamble.AsSpan()) then
            span.Slice preamble.Length
        else
            span

    let renderPage path offset limit (bytes: byte array) (cancellation: CancellationToken) =
        let continuation number =
            $"(More lines follow. Continue with offset %d{number}.)\n"

        let budget = maximumPageBytes - Utf8.byteCount (continuation Int32.MaxValue)
        let data = textBytes bytes
        let decoder = Utf8.decoder ()

        try
            // Validate the whole observed version even when the caller asks for only one line.
            decoder.GetCharCount(data, true) |> ignore
            cancellation.ThrowIfCancellationRequested()
            let output = StringBuilder()
            let prefix = Array.zeroCreate<char> maximumLineCharacters
            let mutable position = 0
            let mutable number = 1
            let mutable shown = 0
            let mutable used = 0
            let mutable full = false

            while position < data.Length && shown < limit && not full do
                cancellation.ThrowIfCancellationRequested()
                let remaining = data.Slice position
                let newline = remaining.IndexOfAny(byte '\r', byte '\n')
                let length = if newline < 0 then remaining.Length else newline

                let separator =
                    if newline < 0 then
                        0
                    elif
                        length + 1 < remaining.Length
                        && remaining[length] = byte '\r'
                        && remaining[length + 1] = byte '\n'
                    then
                        2
                    else
                        1

                if number < offset then
                    number <- number + 1
                    position <- position + length + separator
                else
                    decoder.Reset()
                    let mutable consumed = 0
                    let mutable characters = 0
                    let mutable complete = false

                    decoder.Convert(
                        remaining.Slice(0, length),
                        prefix.AsSpan(),
                        true,
                        &consumed,
                        &characters,
                        &complete
                    )

                    let body = String(prefix, 0, characters)
                    let marker = if complete then "" else " [line truncated]"
                    let line = $"{number, 6}\t%s{body}%s{marker}\n"
                    let size = Utf8.byteCount line

                    if used + size > budget then
                        full <- true
                    else
                        output.Append line |> ignore
                        used <- used + size
                        shown <- shown + 1
                        number <- number + 1
                        position <- position + length + separator

            if data.IsEmpty then
                Ok "(The file is empty.)"
            elif number <= offset then
                Error $"The file has %d{number - 1} lines; offset %d{offset} is past the end."
            else
                if position < data.Length then
                    output.Append(continuation number) |> ignore

                Ok(output.ToString())
        with :? DecoderFallbackException ->
            Error $"%s{path} is not UTF-8 text."

    let occurrences (text: string) (value: string) =
        let rec count from total =
            match text.IndexOf(value, from, StringComparison.Ordinal) with
            | -1 -> total
            | index -> count (index + value.Length) (total + 1)

        if value = "" then 0 else count 0 0

    /// The edited text and replacement count, or why the edit is refused.
    let replace maximumBytes (text: string) (oldText: string) (newText: string) occurrence =
        let count = occurrences text oldText

        let projected =
            int64 (Encoding.UTF8.GetByteCount text)
            + int64 count
              * (int64 (Encoding.UTF8.GetByteCount newText)
                 - int64 (Encoding.UTF8.GetByteCount oldText))

        match count, occurrence with
        | 0, _ -> Error EditRefusal.NotFound
        | count, Occurrences.Unique when count > 1 -> Error(EditRefusal.Ambiguous count)
        | _, _ when projected > int64 maximumBytes -> Error EditRefusal.TooLarge
        | count, Occurrences.All -> Ok(text.Replace(oldText, newText, StringComparison.Ordinal), count)
        | 1, Occurrences.Unique ->
            let index = text.IndexOf(oldText, StringComparison.Ordinal)
            Ok(text.Substring(0, index) + newText + text.Substring(index + oldText.Length), 1)
        | count, Occurrences.Unique -> Error(EditRefusal.Ambiguous count)

    let refusalMessage refusal =
        match refusal with
        | EditRefusal.TooLarge -> "The edited file would exceed the 20 MiB text file limit."
        | EditRefusal.NotFound -> "'old_string' was not found in the file."
        | EditRefusal.Ambiguous count ->
            $"'old_string' occurs %d{count} times. Include more surrounding text to make it unique, or set replace_all."

    let private utf8 = UTF8Encoding(false)

    /// Strict UTF-8 decoding; `None` for bytes that are not UTF-8 text.
    let decode (bytes: byte array) =
        let span = textBytes bytes
        let bom = span.Length <> bytes.Length

        try
            Some
                {
                    bom = bom
                    text = Utf8.decodeSpan span
                }
        with :? DecoderFallbackException ->
            None

    let encode (value: Utf8Text) =
        let body = utf8.GetBytes value.text
        if value.bom then Array.append preamble body else body

/// `read`, `edit`, and `write` on host files. Each `run` is a thin I/O shell around `FileText`.
/// Expected input refusals become `Outcome.Failed`; the core records failures while writing.
module FileTools =
    let private inlineWait = ToolInlineWait.milliseconds 30000u

    let private readInput (path: string) openInput read =
        BoundedIO.tryFile (fun () ->
            use input = openInput ()
            read input)
        |> Result.mapError (fun failure -> $"%s{path}: %s{failure.Message}")
        |> Result.bind id

    let private decodeText path bytes =
        FileText.decode bytes
        |> ofOption $"%s{path} is not UTF-8 text."
        |> Result.map (fun text -> text, bytes)


    let private readText path prefix input =
        BoundedIO.readOpenFileWithPrefix FileTracker.maximumTextBytes "text file" prefix input
        |> decodeText path

    let private outcome result =
        match result with
        | Ok parts -> Outcome.Returned parts
        | Error reason -> Outcome.Failed reason

    let private diff (context: ToolContext) failureNote path before after =
        let displayPath =
            match context.directory with
            | Some directory -> Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/')
            | None -> path

        let patch = UnifiedDiff.create displayPath before after
        let bytes = Encoding.UTF8.GetBytes patch

        if bytes.Length <= 4_096 then
            [ Part.Diff(patch, None) ]
        else
            let prefix = UnicodeText.prefixUtf8Bytes 4_096L patch
            let last = prefix.LastIndexOf '\n'
            let preview = if last < 0 then prefix else prefix.Substring(0, last + 1)

            let saved =
                try
                    Some(context.save "diff.patch" bytes)
                with
                | :? IOException
                | :? UnauthorizedAccessException -> None

            [
                Part.Diff(preview, saved)
                if saved.IsNone then
                    Part.Text failureNote
            ]

    let private adapter name description schema kind target run : ToolAdapter =
        {
            spec =
                {
                    name = name
                    description = description
                    schema = schema
                }
            source = ToolSource.Local "Galatea"
            kind = kind
            inlineWait = fun _ -> inlineWait
            target = target
            run =
                fun context arguments cancellation ->
                    task {
                        cancellation.ThrowIfCancellationRequested()

                        match context.settings.workspace, kind with
                        | Workspace.None, _ ->
                            return ToolResult.ofOutcome (Outcome.Denied "This Session has no workspace.")
                        | (Workspace.Dir(_, WorkspaceAccess.ReadOnly) | Workspace.Worktree(_, WorkspaceAccess.ReadOnly)),
                          ToolKind.Edit -> return ToolResult.ofOutcome (Outcome.Denied "The workspace is read-only.")
                        | _ ->
                            let! result = run context arguments cancellation
                            return ToolResult.ofOutcome (outcome result)
                    }
        }

    // ---- read ----

    type internal ReadRequest =
        {
            path: string
            offset: int
            limit: int
        }

    let internal parseRead arguments =
        result {
            let! root = ToolJson.parseObject [ "path"; "offset"; "limit" ] arguments
            let! path = ToolJson.requiredString root "path"
            let! offset = ToolJson.optionalInt root "offset" 1 Int32.MaxValue
            let! limit = ToolJson.optionalInt root "limit" 1 Int32.MaxValue

            return
                {
                    path = path
                    offset = Option.defaultValue 1 offset
                    limit = Option.defaultValue FileText.defaultLineLimit limit
                }
        }

    let private sample (stream: FileStream) =
        let buffer = Array.zeroCreate<byte> 8192
        let count = stream.ReadAtLeast(buffer.AsSpan(), buffer.Length, false)
        Array.truncate count buffer

    let private runRead
        (tracker: FileTracker)
        maximumImageBytes
        detectMedia
        readImage
        (context: ToolContext)
        arguments
        cancellation
        =
        let writable = Workspace.isWritable context.settings.workspace

        if not writable then
            context.commitObservation (fun () -> tracker.ClearSession context.session)

        let command =
            result {
                let! request = parseRead arguments

                let! path =
                    ToolPaths.resolveReadable File.Exists (ToolPaths.scopeOf context) request.path
                    |> Result.bind (ToolPaths.confirm context)

                let read () =
                    result {
                        do! check (not (Directory.Exists path)) $"%s{path} is a directory, not a file."
                        do! check (File.Exists path) $"File not found: %s{path}"

                        return!
                            readInput path (fun () -> BoundedIO.openBoundedFile path) (fun stream ->
                                let prefix = sample stream

                                match FileText.classify detectMedia prefix with
                                | FileKind.Image _ ->
                                    let bytes =
                                        BoundedIO.readOpenFileWithPrefix maximumImageBytes "image file" prefix stream

                                    readImage context path bytes
                                | FileKind.Binary -> Error $"%s{path} is a binary file and cannot be shown as text."
                                | FileKind.Text ->
                                    result {
                                        let bytes =
                                            BoundedIO.readOpenFileWithPrefix
                                                FileTracker.maximumTextBytes
                                                "text file"
                                                prefix
                                                stream

                                        let! shown =
                                            FileText.renderPage path request.offset request.limit bytes cancellation

                                        if writable then
                                            tracker.PrepareRecord(context.session, path, bytes)
                                            |> context.commitObservation

                                        return [ Part.Text shown ]
                                    })
                    }

                return path, read
            }

        match command with
        | Error reason -> Task.FromResult(Error reason)
        | Ok(path, execute) -> tracker.WithPathLock(context.session, path, execute, cancellation)

    let internal read tracker maximumImageBytes detectMedia readImage : ToolAdapter =
        adapter
            "read"
            ("Read a file. `path` is absolute, relative to the working directory, or a Session file such as "
             + "tasks/<id>.out (a task's output), results/<id>.txt (a saved result), or files/<name>. "
             + $"Returns up to %d{FileText.defaultLineLimit} lines numbered from 1; use `offset` (first line) and `limit` "
             + "(line count) for more. Image files (PNG, JPEG, GIF, WebP) return the image.")
            """{"type":"object","properties":{"path":{"type":"string","description":"Absolute path, path relative to the working directory, or Session file."},"offset":{"type":"integer","minimum":1,"description":"First line to read, from 1."},"limit":{"type":"integer","minimum":1,"description":"Number of lines to read."}},"required":["path"],"additionalProperties":false}"""
            ToolKind.Read
            (fun scope arguments ->
                parseRead arguments
                |> Result.bind (fun request -> ToolPaths.resolveReadable File.Exists scope request.path)
                |> Result.map Target.Path)
            (runRead tracker maximumImageBytes detectMedia readImage)

    // ---- edit ----

    type internal EditRequest =
        {
            path: string
            oldText: string
            newText: string
            occurrences: Occurrences
        }

    let internal parseEdit arguments =
        result {
            let! root =
                ToolJson.parseObject [ "path"; "old_string"; "new_string"; "replace_all" ] arguments

            let! path = ToolJson.requiredString root "path"
            let! oldText = ToolJson.requiredString root "old_string"
            let! newText = ToolJson.requiredString root "new_string"
            let! all = ToolJson.optionalBool root "replace_all"
            do! check (oldText <> "") "'old_string' must not be empty."
            do! check (oldText <> newText) "'old_string' and 'new_string' are identical."

            return
                {
                    path = path
                    oldText = oldText
                    newText = newText
                    occurrences =
                        if all = Some true then
                            Occurrences.All
                        else
                            Occurrences.Unique
                }
        }

    let internal writeAtomic
        syncParent
        (context: ToolContext)
        (tracker: FileTracker)
        path
        parent
        name
        (entry: Galatea.UnixFileStatus.FileStatus option)
        (expected: byte array option)
        bytes
        (cancellation: CancellationToken)
        =
        let mode =
            entry |> Option.map (fun value -> enum<UnixFileMode>(int value.mode &&& 0o7777))

        let record = tracker.PrepareRecord(context.session, path, bytes)

        let revision () =
            match Galatea.UnixFileStatus.revisionAt parent name with
            | Some destination when destination.mode &&& 0xf000us = 0xa000us ->
                raise (IOException("Write path contains a symbolic link: " + name))
            | current -> current

        let compareContent (original: byte[]) =
            readInput path (fun () -> SafeFs.openAt parent name) (fun input ->
                let buffer = Array.zeroCreate<byte>(min original.Length 8192)
                let mutable offset = 0
                let mutable equal = input.Length = int64 original.Length

                while equal && offset < original.Length do
                    cancellation.ThrowIfCancellationRequested()
                    let count = input.Read(buffer, 0, min buffer.Length (original.Length - offset))

                    equal <-
                        count > 0
                        && buffer.AsSpan(0, count).SequenceEqual(original.AsSpan(offset, count))

                    offset <- offset + count

                Ok equal)

        let stale = "The file changed before publication. Read it again before modifying."

        SafeFs.replaceAt parent name bytes mode (fun publish ->
            result {
                cancellation.ThrowIfCancellationRequested()
                do! check (revision () = entry) stale

                match expected with
                | Some original ->
                    let! same = compareContent original
                    do! check same stale
                | None -> ()

                return!
                    context.CommitIfActive(fun () ->
                        result {
                            cancellation.ThrowIfCancellationRequested()
                            do! check (revision () = entry) stale
                            publish ()
                            return record ()
                        })
                    |> Result.bind id
            })
        |> Result.map (fun () ->
            try
                syncParent parent
                WorkspacePublication.Published
            with
            | :? IOException
            | :? UnauthorizedAccessException as failure -> WorkspacePublication.SyncFailed failure.Message)

    let private durabilityNote =
        function
        | WorkspacePublication.Published -> []
        | WorkspacePublication.SyncFailed reason ->
            [
                Part.Text $"The write was applied, but its durability is unknown: %s{reason}"
            ]

    let private runEdit (tracker: FileTracker) (context: ToolContext) arguments (cancellation: CancellationToken) =
        let command =
            result {
                let! request = parseEdit arguments

                let! path =
                    ToolPaths.resolve context.directory request.path
                    |> Result.bind (ToolPaths.writable context)

                let edit parent name openInput verified =
                    result {
                        let entry = Galatea.UnixFileStatus.revisionAt parent name
                        do! check entry.IsSome $"File not found: %s{path}"

                        let! current, original =
                            match verified with
                            | Some bytes -> decodeText path bytes
                            | None -> readInput path openInput (readText path Array.empty)

                        let! edited, count =
                            FileText.replace
                                (FileTracker.maximumTextBytes - (if current.bom then 3 else 0))
                                current.text
                                request.oldText
                                request.newText
                                request.occurrences
                            |> Result.mapError FileText.refusalMessage

                        let bytes = FileText.encode { current with text = edited }

                        cancellation.ThrowIfCancellationRequested()

                        let! publication =
                            writeAtomic
                                SafeFs.syncWorkspaceParent
                                context
                                tracker
                                path
                                parent
                                name
                                entry
                                (Some original)
                                bytes
                                cancellation

                        let patch =
                            diff context "Edit applied. Full diff could not be saved." path current.text edited

                        let noun = if count = 1 then "occurrence" else "occurrences"

                        return
                            Part.Text $"Edited %s{path}: replaced %d{count} %s{noun}."
                            :: (durabilityNote publication @ patch)
                    }

                return path, fun () -> tracker.WithWriteFile(context.session, path, false, edit)
            }

        match command with
        | Error reason -> Task.FromResult(Error reason)
        | Ok(path, execute) -> tracker.WithPathLock(context.session, path, execute, cancellation)

    let internal edit tracker : ToolAdapter =
        adapter
            "edit"
            ("Replace exact text in a file. `old_string` must occur exactly once unless `replace_all` is true; "
             + "include enough surrounding text to make it unique. Read the file first so the text matches exactly.")
            """{"type":"object","properties":{"path":{"type":"string","description":"Absolute path or path relative to the working directory."},"old_string":{"type":"string","description":"Exact text to replace."},"new_string":{"type":"string","description":"Replacement text."},"replace_all":{"type":"boolean","description":"Replace every occurrence."}},"required":["path","old_string","new_string"],"additionalProperties":false}"""
            ToolKind.Edit
            (fun scope arguments ->
                parseEdit arguments
                |> Result.bind (fun request -> ToolPaths.resolve scope.directory request.path)
                |> Result.map Target.Path)
            (runEdit tracker)

    // ---- write ----

    type internal WriteRequest = { path: string; content: string }

    let internal parseWrite arguments =
        result {
            let! root = ToolJson.parseObject [ "path"; "content" ] arguments
            let! path = ToolJson.requiredString root "path"
            let! content = ToolJson.requiredString root "content"
            return { path = path; content = content }
        }

    let private previousText (bytes: byte array option) =
        bytes
        |> Option.filter (fun value -> not (value.AsSpan().Contains 0uy))
        |> Option.bind FileText.decode
        |> Option.map _.text

    let private runWrite (tracker: FileTracker) (context: ToolContext) arguments (cancellation: CancellationToken) =
        let command =
            result {
                let! request = parseWrite arguments

                let! path =
                    ToolPaths.resolve context.directory request.path
                    |> Result.bind (ToolPaths.writable context)

                let write parent name openInput verified =
                    result {
                        let entry = Galatea.UnixFileStatus.revisionAt parent name

                        do!
                            check
                                (not (entry |> Option.exists (fun value -> value.mode &&& 0xf000us = 0x4000us)))
                                $"%s{path} is a directory."

                        let existed = entry.IsSome

                        let original =
                            if existed then
                                verified
                                |> Option.orElseWith (fun () ->
                                    readInput path openInput (fun input ->
                                        Ok(BoundedIO.readOpenFile FileTracker.maximumTextBytes "text file" input))
                                    |> Result.toOption)
                            else
                                None

                        let before = if existed then previousText original else Some ""

                        let bytes = FileText.encode { bom = false; text = request.content }

                        cancellation.ThrowIfCancellationRequested()

                        let! publication =
                            writeAtomic
                                SafeFs.syncWorkspaceParent
                                context
                                tracker
                                path
                                parent
                                name
                                entry
                                original
                                bytes
                                cancellation

                        let patch =
                            before
                            |> Option.map (fun text ->
                                diff context "File written. Full diff could not be saved." path text request.content)
                            |> Option.defaultValue []

                        let verb = if existed then "Overwrote" else "Created"

                        return
                            Part.Text $"%s{verb} %s{path} (%d{bytes.Length} bytes)."
                            :: (durabilityNote publication @ patch)
                    }

                return path, fun () -> tracker.WithWriteFile(context.session, path, true, write)
            }

        match command with
        | Error reason -> Task.FromResult(Error reason)
        | Ok(path, execute) -> tracker.WithPathLock(context.session, path, execute, cancellation)

    let internal write tracker : ToolAdapter =
        adapter
            "write"
            "Create or overwrite a file with `content`, creating parent directories. Prefer `edit` for changes to existing files."
            """{"type":"object","properties":{"path":{"type":"string","description":"Absolute path or path relative to the working directory."},"content":{"type":"string","description":"The complete file content."}},"required":["path","content"],"additionalProperties":false}"""
            ToolKind.Edit
            (fun scope arguments ->
                parseWrite arguments
                |> Result.bind (fun request -> ToolPaths.resolve scope.directory request.path)
                |> Result.map Target.Path)
            (runWrite tracker)
