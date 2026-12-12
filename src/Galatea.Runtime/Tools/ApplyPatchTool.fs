namespace Galatea.App.Tools

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles
open Galatea
open Galatea.Core
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module internal ApplyPatchTool =
    type private Change =
        | Update of string
        | Delete

    type private Action =
        | Create of string
        | Edit of Change

    let private noNewline = @"\ No newline at end of file"
    let private pathLocks = Array.init 64 (fun _ -> Lock())

    let private validate (text: string) =
        if text.Contains '\000' then
            Error "Binary input is not supported (NUL character)."
        elif Utf8.byteCount text > FileTools.maximumTextBytes then
            Error "Text exceeds the 20 MiB file limit."
        else
            Ok()

    let private parse arguments =
        result {
            let! root = ToolJson.parseObject [ "path"; "action"; "patch"; "content" ] arguments
            let! path = ToolJson.requiredString root "path"
            let name = Path.GetFileName path

            do!
                check
                    (not (String.IsNullOrWhiteSpace path || Path.EndsInDirectorySeparator path)
                     && name <> "."
                     && name <> "..")
                    "Expected a file path."

            let has key =
                StrictJson.tryProperty key root |> Option.isSome

            let! action =
                if has "action" then
                    ToolJson.requiredString root "action"
                else
                    Ok "update"

            match action, has "patch", has "content" with
            | "update", true, false ->
                let! patch = ToolJson.requiredString root "patch"
                do! validate patch
                return path, Edit(Update patch)
            | "create", false, true ->
                let! content = ToolJson.requiredString root "content"
                do! validate content
                return path, Create content
            | "delete", false, false -> return path, Edit Delete
            | _ -> return! Error "Use update with patch, create with content, or delete with neither field."
        }

    let private header path =
        StringBuilder($"--- a/{path}\n+++ b/{path}\n")

    let private range (diff: StringBuilder) oldStart oldCount newStart newCount =
        diff.Append($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@\n") |> ignore

    let private lineCount (text: string) =
        text.AsSpan().Count('\n') + (if text = "" || text.EndsWith '\n' then 0 else 1)

    let private wholeFile path prefix (text: string) =
        let diff =
            if prefix = '+' then
                StringBuilder($"--- /dev/null\n+++ b/{path}\n")
            else
                StringBuilder($"--- a/{path}\n+++ /dev/null\n")

        let count = lineCount text

        if count > 0 then
            if prefix = '+' then
                range diff 0 0 1 count
            else
                range diff 1 count 0 0

        let mutable start = 0

        while start < text.Length do
            let lf = text.IndexOf('\n', start)

            let stop =
                if lf < 0 then text.Length
                elif lf > start && text[lf - 1] = '\r' then lf - 1
                else lf

            diff.Append(prefix).Append(text, start, stop - start).Append('\n') |> ignore
            start <- if lf < 0 then text.Length else lf + 1

        if count > 0 && not (text.EndsWith '\n') then
            diff.Append(noNewline).Append('\n') |> ignore

        diff.ToString()

    // A single terminal LF belongs to the patch format. A blank body line still needs a prefix.
    let private parseHunks (patch: string) =
        result {
            do! check (not (String.IsNullOrWhiteSpace patch)) "The patch is empty."
            do! check (patch.StartsWith("@@", StringComparison.Ordinal)) "The patch must start with an @@ header."
            use reader = new StringReader(patch)
            reader.ReadLine() |> ignore
            let hunks = ResizeArray<string array>()
            let body = ResizeArray<string>()
            let mutable delta = 0
            let mutable line = reader.ReadLine()
            let mutable canMark = false

            while not (isNull line) do
                let current = nonNull line

                if current.StartsWith("@@", StringComparison.Ordinal) then
                    do! check (body.Count > 0) "Empty patch hunk."
                    hunks.Add(body.ToArray())
                    body.Clear()
                    canMark <- false
                elif current = noNewline then
                    do! check canMark "The no-newline marker must immediately follow a hunk body line."
                    canMark <- false
                elif current.Length > 0 && (current[0] = ' ' || current[0] = '-' || current[0] = '+') then
                    if current[0] = '+' then
                        delta <- delta + 1
                    elif current[0] = '-' then
                        delta <- delta - 1

                    body.Add current
                    canMark <- true
                else
                    return! Error "Invalid hunk line prefix. Use a space, '-' or '+'."

                line <- reader.ReadLine()

            do! check (body.Count > 0) "Empty patch hunk."
            hunks.Add(body.ToArray())
            return hunks, delta
        }

    // Include both line boundaries in the search. Advance only through the original file,
    // so later hunks cannot accidentally match text added by earlier ones.
    let private locate (file: string) cursor number (lines: string array) =
        let anchor = StringBuilder("\n")
        let mutable oldCount = 0
        let mutable newCount = 0

        for line in lines do
            if line[0] <> '+' then
                anchor.Append(line.AsSpan(1)).Append('\n') |> ignore
                oldCount <- oldCount + 1

            if line[0] <> '-' then
                newCount <- newCount + 1

        let pattern = anchor.ToString()
        let index = file.IndexOf(pattern, cursor, StringComparison.Ordinal)

        if oldCount = 0 && (file.Length > 1 || number > 1) then
            Error $"Hunk {number} needs context or removals in a non-empty file."
        elif oldCount = lines.Length && newCount = lines.Length then
            Error $"Hunk {number} has no changes."
        elif index < 0 then
            Error $"Hunk {number} did not match the remaining file."
        elif file.IndexOf(pattern, index + 1, StringComparison.Ordinal) >= 0 then
            Error $"Hunk {number} is ambiguous. Include more context."
        else
            Ok(file.AsSpan(cursor, index - cursor).Count('\n'), index + pattern.Length - 1, oldCount, newCount)

    let private updateWith (ct: CancellationToken) (path: string) (source: string) (patch: string) =
        result {
            do! validate source
            let! hunks, delta = parseHunks patch
            let bom = if source.StartsWith '\uFEFF' then 1 else 0
            let bare = source.Length > bom && not (source.EndsWith '\n')

            let file =
                "\n"
                + source.Substring(bom).Replace("\r\n", "\n", StringComparison.Ordinal)
                + (if bare then "\n" else "")

            let bareLine = if bare then lineCount file - 1 + delta else -1
            let lf = source.IndexOf '\n'
            let eol = if lf > 0 && source[lf - 1] = '\r' then "\r\n" else "\n"
            let output = StringBuilder(source.Length)
            let diff = header path

            let emit (prefix: char) (line: string) unterminated =
                diff.Append(prefix).Append(line.AsSpan(1)).Append('\n') |> ignore

                if unterminated then
                    diff.Append(noNewline).Append('\n') |> ignore

            // Copy unchanged spans from the original, including the BOM and mixed line endings.
            let mutable offset = bom

            let afterLine (start: int) =
                let lf = source.IndexOf('\n', start)
                if lf < 0 then source.Length else lf + 1

            let ending start stop fallback =
                if stop = start || source[stop - 1] <> '\n' then
                    fallback
                elif stop - start >= 2 && source[stop - 2] = '\r' then
                    "\r\n"
                else
                    "\n"

            output.Append(source, 0, bom) |> ignore
            let mutable cursor = 0
            let mutable oldLine = 0
            let mutable newLine = 0

            for number in 1 .. hunks.Count do
                ct.ThrowIfCancellationRequested()
                let lines = hunks[number - 1]
                let! skipped, next, oldCount, newCount = locate file cursor number lines
                let start = offset

                // Deleting the entire tail can make the previous, unmatched line the new bare EOF.
                let includeLast = skipped > 0 && newLine + skipped = bareLine
                let skipped = if includeLast then skipped - 1 else skipped

                for _ = 1 to skipped do
                    offset <- afterLine offset

                let lines, oldCount, newCount =
                    if includeLast then
                        let lf = source.IndexOf('\n', offset)
                        let stop = if lf > offset && source[lf - 1] = '\r' then lf - 1 else lf
                        let context = " " + source.Substring(offset, stop - offset)
                        Array.append [| context |] lines, oldCount + 1, newCount + 1
                    else
                        lines, oldCount, newCount

                output.Append(source, start, offset - start) |> ignore
                oldLine <- oldLine + skipped
                newLine <- newLine + skipped
                range diff (oldLine + min 1 oldCount) oldCount (newLine + min 1 newCount) newCount

                // The span from removed to offset holds unpaired removals in this change block.
                let mutable removed = offset
                let mutable contextEol = eol
                let mutable lineEol = eol

                for line in lines do
                    let prefix = line[0]
                    let start = offset

                    if prefix <> '+' then
                        offset <- afterLine offset

                        if prefix = ' ' then
                            removed <- offset
                            contextEol <- ending start offset contextEol
                            lineEol <- contextEol
                    elif removed < offset then
                        let stop = afterLine removed
                        lineEol <- ending removed stop lineEol
                        removed <- stop

                    if prefix <> '-' then
                        newLine <- newLine + 1

                    let oldBare = bare && offset = source.Length && prefix <> '+'
                    let newBare = newLine = bareLine && prefix <> '-' && line.Length > 1

                    if prefix = ' ' && oldBare = newBare then
                        emit ' ' line oldBare
                        output.Append(source, start, offset - start) |> ignore
                    else
                        if prefix <> '+' then
                            emit '-' line oldBare

                        if prefix <> '-' then
                            emit '+' line newBare
                            output.Append(line.AsSpan(1)) |> ignore

                            if not newBare then
                                output.Append(lineEol) |> ignore

                oldLine <- oldLine + oldCount
                cursor <- next

            output.Append(source, offset, source.Length - offset) |> ignore
            let text = output.ToString()
            do! validate text
            return text, diff.ToString()
        }

    let update path source patch : Result<string * string, string> =
        updateWith CancellationToken.None path source patch

    // SafeFs.replaceFile reopens an absolute directory. Keep the no-follow parent pinned through publication.
    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private renameat(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        int targetParent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target
    )

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private mkdirat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, uint32 mode)

    [<DllImport("libc", ExactSpelling = true)>]
    extern int private close(int fd)

    let private writeNew parent name mode (bytes: byte array) prepare publish =
        let flags = UnixFileStatus.openFlags ()

        let create =
            flags.writeOnly
            ||| flags.create
            ||| flags.exclusive
            ||| flags.noFollow
            ||| flags.closeOnExec

        let fd =
            UnixFileStatus.openAtCreate parent name create mode
            |> UnixFileStatus.checkOpenDescriptor

        use handle = new SafeFileHandle(nativeint fd, true)
        let prepared = UnixFileStatus.statusHandle handle
        let mutable committed = false

        try
            use stream = new FileStream(handle, FileAccess.Write)
            stream.Write bytes
            stream.Flush true
            prepare handle

            if not (prepared |> Option.exists (UnixFileStatus.matchesAt parent name)) then
                raise (IOException "The prepared file changed before publication.")

            publish ()
            committed <- true
        finally
            if
                not committed
                && prepared |> Option.exists (UnixFileStatus.matchesAt parent name)
            then
                UnixFileStatus.unlinkat (parent, name, 0) |> ignore

    let private parts (context: ToolContext) summary (diff: string) =
        let limit = ContentLimits.inlineChars

        let saved =
            if diff.Length > limit then
                Some(context.save "changes.diff" (Utf8.encode diff))
            else
                None

        [ Part.Text summary; Part.Diff(TextBoundary.prefix limit diff, saved) ]

    let private checkParent path parent (ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()

        SafeFs.withFileParent path (fun current _ ->
            if UnixFileStatus.statusAt current "" <> UnixFileStatus.statusAt parent "" then
                raise (IOException "The parent directory changed during editing."))

    let private read stream =
        BoundedIO.readOpenFile FileTools.maximumTextBytes "text file" stream

    let private digest (bytes: byte array) =
        Security.Cryptography.SHA256.HashData bytes
        |> Convert.ToHexStringLower
        |> EditRevision.Sha256

    let revision (path: string) : Result<EditRevision, string> =
        match
            BoundedIO.tryFile (fun () ->
                SafeFs.withFileParent path (fun parent name ->
                    use file = SafeFs.openAt parent name
                    digest (read file)))
        with
        | Ok version -> Ok version
        | Error failure when BoundedIO.isMissing failure -> Ok EditRevision.Missing
        | Error failure -> Error failure.Message

    let private edit (context: ToolContext) path display change ct parent name =
        result {
            do! check (SafeFs.regularFileAt parent name) $"File not found: {display}"
            use input = SafeFs.openAt parent name
            let status = UnixFileStatus.statusHandle input.SafeFileHandle
            let original = read input

            do!
                check
                    (context.reviewedRevision
                     |> Option.forall (fun expected -> digest original = expected))
                    "The file changed after review. Read it again."

            let source = Utf8.decode original

            let verify () =
                input.Position <- 0L
                let unchanged = original.AsSpan().SequenceEqual(read input)
                checkParent path parent ct

                if not unchanged || status.IsNone || status <> UnixFileStatus.statusAt parent name then
                    raise (IOException "The file changed during editing. Read it again.")

            match change with
            | Delete ->
                do! validate source
                let reply = parts context $"Deleted {display}" (wholeFile display '-' source)
                verify ()

                if UnixFileStatus.unlinkat (parent, name, 0) <> 0 then
                    match Marshal.GetLastPInvokeError() with
                    | 2 -> return! Error $"File missing: {display}"
                    | code -> UnixFileStatus.failIo "remove file" code

                return reply
            | Update patch ->
                let! text, diff = updateWith ct display source patch
                let reply = parts context $"Updated {display}" diff
                let temporary = Guid.NewGuid().ToString("N") + ".galatea.tmp"

                let prepare (handle: SafeFileHandle) =
                    File.SetUnixFileMode(handle, File.GetUnixFileMode input.SafeFileHandle)
                    verify ()

                writeNew parent temporary 0o600 (Utf8.encode text) prepare (fun () ->
                    if renameat (parent, temporary, parent, name) <> 0 then
                        UnixFileStatus.failIo "replace file" (Marshal.GetLastPInvokeError()))

                return reply
        }

    // Only create directories below an existing writable root. Individual approvals
    // elsewhere let the caller create the reviewed file in an existing directory.
    let private creationDepth (context: ToolContext) (directory: string) path =
        let roots =
            [
                yield directory
                if not context.isChild then
                    for extra in context.settings.effectiveExtraDirs do
                        if extra.access = WorkspaceAccess.ReadWrite then
                            yield extra.path
            ]

        roots
        |> List.filter (fun root -> ExtraDir.containsPath root path)
        |> List.map (fun root -> (Path.GetRelativePath(root, path)).AsSpan().Count('/'))
        |> function
            | [] -> 0
            | levels -> List.min levels

    let private withCreateParent (path: string) depth create =
        if depth = 0 then
            SafeFs.withFileParent path create
        else
            let parts = path.Substring(1).Split('/')
            let first = parts.Length - depth - 1
            let flags = UnixFileStatus.openFlags ()
            let directoryFlags = flags.search ||| flags.openDirectory ||| flags.noFollow

            let openDirectory parent segment =
                let mutable fd = UnixFileStatus.openat (parent, segment, directoryFlags)

                if fd < 0 && Marshal.GetLastPInvokeError() = 2 then
                    if mkdirat (parent, segment, 0o755u) <> 0 then
                        let code = Marshal.GetLastPInvokeError()

                        if code <> 17 then
                            UnixFileStatus.failIo "create directory" code

                    fd <- UnixFileStatus.openat (parent, segment, directoryFlags)

                if fd < 0 then
                    let code = Marshal.GetLastPInvokeError()
                    // Linux reports ENOTDIR for O_DIRECTORY | O_NOFOLLOW on a symlink.
                    if
                        code = 20
                        && UnixFileStatus.statusAt parent segment
                           |> Option.exists (fun entry -> entry.mode &&& 0xf000us = 0xa000us)
                    then
                        UnixFileStatus.failIo "open symbolic link" UnixFileStatus.symlinkLoopError

                    UnixFileStatus.failIo "open directory" code

                fd

            // SafeFs pins the existing writable root. Only its descendants may be created.
            SafeFs.withParent "/" parts[..first] (fun root segment ->
                let mutable parent = openDirectory root segment

                try
                    for index in first + 1 .. parts.Length - 2 do
                        let next = openDirectory parent parts[index]
                        close parent |> ignore
                        parent <- next

                    create parent (Array.last parts)
                finally
                    close parent |> ignore)

    let private run (context: ToolContext) arguments (ct: CancellationToken) =
        result {
            let! requested, action = parse arguments

            let! path =
                ToolPaths.resolve context.directory requested
                |> Result.bind (ToolPaths.confirm context)

            let directory = Option.get context.directory
            let! literal = HostFilePath.fullPathFrom directory requested

            do!
                check
                    (literal = path && not (Path.EndsInDirectorySeparator path))
                    "Expected a file path without symbolic links."

            let display = Path.GetRelativePath(directory, path).ReplaceLineEndings(" ")
            let gate = pathLocks[StringComparer.Ordinal.GetHashCode(path) &&& 63]

            let create content parent name =
                result {
                    do!
                        check
                            (context.reviewedRevision |> Option.forall ((=) EditRevision.Missing))
                            "The file changed after review. Read it again."

                    do! check (not (SafeFs.regularFileAt parent name)) $"File already exists: {display}"
                    let reply = parts context $"Created {display}" (wholeFile display '+' content)
                    checkParent path parent ct
                    writeNew parent name 0o644 (Utf8.encode content) ignore ignore
                    return reply
                }

            return!
                Galatea.Sync.withLock gate (fun () ->
                    ct.ThrowIfCancellationRequested()

                    match action with
                    | Edit change -> SafeFs.withFileParent path (edit context path display change ct)
                    | Create content -> withCreateParent path (creationDepth context directory path) (create content))
        }

    let adapter: ToolAdapter =
        {
            spec =
                {
                    name = BuiltInTool.ApplyPatch
                    description =
                        "Change one UTF-8 file. Update with exact, unique context hunks in file order, create with content, or delete without patch or content."
                    schema =
                        """{"type":"object","properties":{"path":{"type":"string","description":"Absolute or workspace-relative file path."},"action":{"type":"string","enum":["update","create","delete"],"default":"update"},"patch":{"type":"string","description":"Required only for update. Start hunks with @@ and prefix each line with space (context), - (remove) or + (add). Header text is ignored."},"content":{"type":"string","description":"Full UTF-8 file text, required only for create."}},"required":["path"],"additionalProperties":false}"""
                }
            source = ToolSource.Local "Galatea"
            effect = ToolEffect.IsolatedWrite
            requiresWorkspace = true
            inlineWait = fun _ -> ToolInlineWait.Infinite
            target =
                fun scope arguments ->
                    parse arguments
                    |> Result.bind (fun (path, _) -> ToolPaths.resolve scope.directory path)
                    |> Result.map Target.Path
            run =
                fun context arguments ct ->
                    ct.ThrowIfCancellationRequested()

                    let outcome =
                        if
                            context.settings.mode = PermissionMode.Plan
                            || not (Workspace.isWritable context.settings.workspace)
                        then
                            Outcome.Denied "A writable workspace outside Plan mode is required."
                        else
                            match BoundedIO.tryFile (fun () -> run context arguments ct) with
                            | Error failure -> Outcome.Failed failure.Message
                            | Ok(Error reason) -> Outcome.Failed reason
                            | Ok(Ok reply) -> Outcome.Returned reply

                    Task.FromResult(ToolResult.ofOutcome outcome)
        }
