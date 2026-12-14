namespace Galatea.Engine

open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.RegularExpressions
open System.Threading
open Microsoft.Win32.SafeHandles
open Galatea
open Galatea.Core
open Galatea.UnixFileStatus

type EditSpan = { oldText: string; newText: string }

[<RequireQualifiedAccess>]
type EditRequest =
    | Create of path: string * content: string
    | Replace of path: string * edits: EditSpan list
    | Delete of path: string

type TextSlice = { text: string; truncated: bool }

type DirListing =
    {
        entries: string list
        truncated: bool
    }

type SearchMatch =
    {
        path: string
        line: int
        text: string
    }


[<Sealed; NoEquality; NoComparison>]
type ModifiedTracker() =
    let paths = ConcurrentDictionary<string, byte>()
    let mutable revision = 0L

    member internal _.Record path =
        paths[path] <- 0uy
        Interlocked.Increment(&revision) |> ignore

    member _.Revision = Interlocked.Read(&revision)
    member _.Snapshot() = paths.Keys |> Seq.sort |> Seq.toList

module Workspace =
    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private mkdirat(int fd, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, uint32 mode)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private fchmod(int fd, uint32 mode)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private renameat(
        int fd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string source,
        int destFd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target
    )

    let private flags = openFlags ()
    let private dirFlags = flags.openDirectory ||| flags.noFollow
    let private utf8 = UTF8Encoding(false, true)
    let private refuse reason = raise (InvalidDataException reason)

    let private check op code =
        if code < 0 then
            failIo op (Marshal.GetLastPInvokeError())

    let private own fd =
        new SafeFileHandle(nativeint (checkOpenDescriptor fd), true)

    let private relative (path: string) =
        if Path.IsPathRooted path || path.Contains '\000' then
            refuse "Expected a relative path."

        let parts =
            path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter ((<>) ".")

        if Array.contains ".." parts then
            refuse "Parent traversal is not allowed."

        if parts.Length = 0 then "." else String.Join("/", parts)

    let private absolute root path =
        Path.GetFullPath(relative path, Path.GetFullPath root)

    // Resolve OS aliases above the root, but never follow the root itself or any relative component.
    let private withParent root path create action =
        let rel = relative path
        let leaf = Path.GetFileName rel
        let parent = Path.GetDirectoryName rel |> nonNull
        let anchor = Storage.directoryPath root
        let mutable current = own (openat (Storage.atFdcwd, anchor, dirFlags))

        try
            for name in parent.Split('/', StringSplitOptions.RemoveEmptyEntries) do
                let child =
                    withDescriptor current (fun fd ->
                        let next = openat (fd, name, dirFlags)

                        if next < 0 && Marshal.GetLastPInvokeError() = 2 && create then
                            if mkdirat (fd, name, 0o777u) <> 0 && Marshal.GetLastPInvokeError() <> 17 then
                                failIo "create directory" (Marshal.GetLastPInvokeError())

                            own (openat (fd, name, dirFlags))
                        else
                            own next)

                current.Dispose()
                current <- child

            withDescriptor current (fun fd -> action fd leaf)
        finally
            current.Dispose()

    let private openEntry parent leaf =
        let handle = own (openat (parent, leaf, flags.readOnly true))

        try
            match handleType handle with
            | 0x4000
            | 0x8000 -> handle
            | _ -> refuse "Expected regular file or directory."
        with _ ->
            handle.Dispose()
            reraise ()

    let private openPath root path = withParent root path false openEntry

    let openNoFollowUnderRoot root relPath =
        Storage.protect (fun () -> openPath root relPath)

    let resolveNoFollowUnderRoot root relPath =
        Storage.protect (fun () ->
            use _handle = openPath root relPath
            absolute root relPath)

    let private kind (status: FileStatus) = int status.mode &&& 0xf000

    let listDir root relPath maxEntries =
        Storage.protect (fun () ->
            if maxEntries <= 0 then
                refuse "Expected a positive entry limit."

            use dir = openPath root relPath
            let result = ResizeArray<string>()
            let mutable inspected = 0

            let truncated =
                withDescriptor dir (fun fd ->
                    existsName fd relPath (fun name ->
                        if inspected = maxEntries then
                            true
                        else
                            inspected <- inspected + 1

                            match statusAt fd name |> Option.map kind with
                            | Some 0x4000 -> result.Add(name + "/")
                            | Some 0x8000 -> result.Add name
                            | _ -> ()

                            false))

            result.Sort(StringComparer.Ordinal)

            {
                entries = List.ofSeq result
                truncated = truncated
            })

    let private readFile (file: SafeFileHandle) limit =
        if handleType file <> 0x8000 then
            refuse "Expected a regular file."

        use stream = new FileStream(file, FileAccess.Read)
        UnixFileStatus.readBounded stream limit

    let private decode (bytes: byte[]) =
        if Array.IndexOf(bytes, 0uy) >= 0 then
            refuse "Binary file."

        let bom = bytes.AsSpan().StartsWith(ReadOnlySpan [| 0xefuy; 0xbbuy; 0xbfuy |])
        let offset = if bom then 3 else 0
        bom, utf8.GetString(bytes, offset, bytes.Length - offset)

    let private eachLine (text: string) visit =
        let mutable index = 0
        let mutable number = 1
        let mutable more = true

        while more && index < text.Length do
            let lf = text.IndexOf('\n', index)
            let finish = if lf < 0 then text.Length else lf

            let endText =
                if finish > index && text[finish - 1] = '\r' then
                    finish - 1
                else
                    finish

            more <- visit number index (endText - index)
            number <- number + 1
            index <- finish + 1

    let private slice root path startLine endLine maxBytes =
        let first, last = defaultArg startLine 1, defaultArg endLine Int32.MaxValue

        if first < 1 || last < first || maxBytes < 1 then
            refuse "Invalid line range or byte limit."

        use handle = openPath root path

        if handleType handle <> 0x8000 then
            refuse "Expected a regular file."

        use stream = new FileStream(handle, FileAccess.Read)
        use reader = new StreamReader(stream, utf8, false, 8192)
        // Bound the scan even for a single huge line. Skip complete lines without materializing them.
        let chunk = Array.zeroCreate<char> 8192
        let mutable budget = 32 * 1024 * 1024
        let mutable line = 1
        let mutable eof = false
        let window = StringBuilder()

        while not eof
              && budget > 0
              && line <= last
              && int64 window.Length <= int64 maxBytes * 2L do
            let count = reader.Read(chunk, 0, min chunk.Length budget)

            if Array.IndexOf(chunk, '\000', 0, count) >= 0 then
                refuse "Binary file."

            eof <- count = 0

            let mutable start =
                if budget = 32 * 1024 * 1024 && count > 0 && chunk[0] = '\uFEFF' then
                    1
                else
                    0

            budget <- budget - count

            while start < count && line <= last do
                let lf = Array.IndexOf(chunk, '\n', start, count - start)
                let finish = if lf < 0 then count else lf + 1

                if line >= first then
                    window.Append(chunk, start, finish - start) |> ignore

                if lf >= 0 then
                    line <- line + 1

                start <- finish

        if window.Length > 0 && Char.IsHighSurrogate window[window.Length - 1] then
            window.Length <- window.Length - 1

        let text = window.ToString()
        let output = StringBuilder()
        let mutable remaining = maxBytes
        let mutable truncated = false

        eachLine text (fun n start count ->
            let prefix = $"{n + first - 1}: "
            let size = prefix.Length + utf8.GetByteCount(text.AsSpan(start, count)) + 1

            if size <= remaining then
                output.Append(prefix).Append(text, start, count).Append('\n') |> ignore
                remaining <- remaining - size
            else
                truncated <- true

                if prefix.Length < remaining then
                    output.Append prefix |> ignore
                    remaining <- remaining - prefix.Length
                    let mutable pos = start

                    while remaining > 0 && pos < start + count do
                        let rune = Rune.GetRuneAt(text, pos)
                        remaining <- remaining - rune.Utf8SequenceLength

                        if remaining >= 0 then
                            output.Append(text, pos, rune.Utf16SequenceLength) |> ignore

                        pos <- pos + rune.Utf16SequenceLength

            not truncated)

        {
            text = output.ToString()
            truncated = truncated || (not eof && line <= last && not reader.EndOfStream)
        }

    let readText root relPath startLine endLine maxInlineBytes =
        Storage.protect (fun () -> slice root relPath startLine endLine maxInlineBytes)

    let readSpillOutput filesDir fileId startLine endLine maxBytes =
        Storage.protect (fun () -> slice filesDir (Storage.safeName fileId) startLine endLine maxBytes)

    let searchText root relScope pattern maxMatches allowPath =
        try
            Storage.protect (fun () ->
                if maxMatches < 1 || String.length pattern > 4096 then
                    refuse "Invalid search limit or pattern."

                let regex =
                    Regex(
                        pattern,
                        RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant,
                        TimeSpan.FromSeconds 1.
                    )

                let anchor = Path.GetFullPath root

                let allowed path =
                    match allowPath with
                    | None -> true
                    | Some check -> check (Path.GetFullPath(path, anchor) |> Path.TrimEndingDirectorySeparator)

                let scope = relative relScope

                if not (allowed scope) then
                    refuse "Cannot search protected path."

                if Array.contains ".git" (scope.Split '/') then
                    refuse "Cannot search .git."

                let hits = ResizeArray<SearchMatch>()
                let mutable visits = 10000
                let mutable budget = 64L * 1024L * 1024L

                let more () =
                    visits > 0 && budget > 0L && hits.Count < maxMatches

                let rec visit depth path handle =
                    if handleType handle = 0x4000 then
                        if depth < 64 then
                            withDescriptor handle (fun fd ->
                                existsName fd path (fun name ->
                                    visits <- visits - 1

                                    if name <> ".git" then
                                        try
                                            let childPath = if path = "." then name else Path.Combine(path, name)

                                            if allowed childPath then
                                                use child = openEntry fd name
                                                visit (depth + 1) childPath child
                                        with
                                        | :? UnauthorizedAccessException
                                        | :? IOException
                                        | :? InvalidDataException -> ()

                                    not (more ()))
                                |> ignore)
                    else
                        try
                            let bytes = readFile handle (int (min budget 2097152L))
                            budget <- budget - int64 bytes.Length
                            let _, text = decode bytes

                            eachLine text (fun n offset count ->
                                let line = text.AsSpan(offset, count)

                                if regex.IsMatch line then
                                    let mutable len = min count 512

                                    if len > 0 && Char.IsHighSurrogate line[len - 1] then
                                        len <- len - 1

                                    hits.Add
                                        {
                                            path = path
                                            line = n
                                            text = text.Substring(offset, len)
                                        }

                                more ())
                        with
                        | :? InvalidDataException
                        | :? DecoderFallbackException -> ()

                use handle = openPath root scope
                visit 0 scope handle
                List.ofSeq hits)
        with
        | :? NotSupportedException
        | :? RegexMatchTimeoutException as ex -> Error ex.Message

    let private editLimit = 8 * 1024 * 1024

    let private commit fd name (status: FileStatus) (original: byte[]) preserveMode change =
        // Borrow withParent's descriptor. LockLease issues LOCK_UN in its finally without closing the owner.
        use lease = new LockLease(new SafeFileHandle(nativeint fd, false))
        let deadline = Environment.TickCount64 + 2000L

        while not (tryExclusiveLock lease) do
            if Environment.TickCount64 >= deadline then
                refuse "Edit conflict: parent directory is busy."

            Thread.Sleep 10

        let matches current =
            sameEntry status current && (not preserveMode || current.mode = status.mode)

        let unchanged =
            Storage.protect (fun () ->
                use file = openEntry fd name

                if not (Option.exists matches (statusHandle file)) then
                    false
                else
                    use stream = new FileStream(file, FileAccess.Read)
                    let current = UnixFileStatus.readBounded stream editLimit

                    int64 original.Length = stream.Length
                    && original.AsSpan().SequenceEqual(ReadOnlySpan current)
                    && Option.exists matches (statusAt fd name))

        if unchanged <> Ok true then
            refuse "File changed during edit."

        change ()

    let private publish fd name expected createMode (bytes: byte[]) =
        let temp = Path.GetRandomFileName()

        let createFlags =
            flags.writeOnly
            ||| flags.create
            ||| flags.exclusive
            ||| flags.noFollow
            ||| flags.closeOnExec

        use file = own (openAtCreate fd temp createFlags createMode)
        let mutable published = false

        try
            use stream = new FileStream(file, FileAccess.Write)
            stream.Write bytes
            stream.Flush()

            match expected with
            | Some(status, original) ->
                let mode = uint32 status.mode &&& 0o7777u
                withDescriptor file (fun raw -> check "set permissions" (fchmod (raw, mode)))

                commit fd name status original true (fun () -> check "replace file" (renameat (fd, temp, fd, name)))
            | None -> Storage.publishNew fd temp name

            published <- true
        finally
            if not published then
                unlinkat (fd, temp, 0) |> ignore

    let internal saveImage filesDir (bytes: byte[]) =
        let starts (header: byte[]) =
            bytes.AsSpan().StartsWith(ReadOnlySpan header)

        let mime =
            if starts [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |] then
                "image/png"
            elif starts [| 255uy; 216uy; 255uy |] then
                "image/jpeg"
            elif starts "GIF87a"B || starts "GIF89a"B then
                "image/gif"
            elif
                starts "RIFF"B
                && bytes.Length >= 12
                && bytes.AsSpan(8, 4).SequenceEqual(ReadOnlySpan "WEBP"B)
            then
                "image/webp"
            else
                refuse "Unknown image signature."

        let id = Guid.NewGuid().ToString("N")
        Config.ensurePrivateDir filesDir
        withParent filesDir id false (fun fd name -> publish fd name None 0o600 bytes)

        {
            fileId = id
            mimeType = mime
            bytes = int64 bytes.Length
        }

    let readImage root relPath filesDir maxBytes =
        Storage.protect (fun () ->
            use handle = openPath root relPath
            readFile handle maxBytes |> saveImage filesDir)

    let private replace (text: string) edits =
        if List.isEmpty edits then
            refuse "Missing replacements."

        let eol =
            if text.Contains("\r\n", StringComparison.Ordinal) then
                "\r\n"
            else
                "\n"

        let locate edit =
            if String.IsNullOrEmpty edit.oldText then
                refuse "Empty oldText."

            let verbatim = text.IndexOf(edit.oldText, StringComparison.Ordinal)

            let index, edit =
                if verbatim < 0 && eol = "\r\n" then
                    let oldText = edit.oldText.ReplaceLineEndings eol
                    text.IndexOf(oldText, StringComparison.Ordinal), { edit with oldText = oldText }
                else
                    verbatim, edit

            if
                index < 0
                || text.IndexOf(edit.oldText, index + 1, StringComparison.Ordinal) >= 0
            then
                refuse "oldText must occur exactly once."

            index, edit

        let output = StringBuilder()
        let mutable offset = 0
        // Touched whole lines in the original, plus the cumulative shift at their end.
        let hunks = ResizeArray<struct (int * int * int)>()

        for index, edit in List.map locate edits |> List.sortBy fst do
            if index < offset then
                refuse "Overlapping replacements."

            output.Append(text, offset, index - offset).Append(edit.newText.ReplaceLineEndings eol)
            |> ignore

            if output.Length > editLimit then
                refuse "Edit is too large."

            offset <- index + edit.oldText.Length

            let first =
                if index = 0 then
                    0
                else
                    text.LastIndexOf('\n', index - 1) + 1

            let finish =
                if offset > index && text[offset - 1] = '\n' then
                    offset
                else
                    let lf = text.IndexOf('\n', offset)
                    if lf < 0 then text.Length else lf + 1

            let delta = output.Length - offset
            let prev = hunks.Count - 1

            if prev < 0 then
                hunks.Add(struct (first, finish, delta))
            else
                let struct (start, stop, _) = hunks[prev]

                if first <= stop then
                    hunks[prev] <- struct (start, finish, delta)
                else
                    hunks.Add(struct (first, finish, delta))

        output.Append(text, offset, text.Length - offset).ToString(), hunks

    let private diff
        path
        (before: string option)
        (after: string option)
        (hunks: ResizeArray<struct (int * int * int)>)
        =
        let output = StringBuilder()

        let header label value =
            if Option.isSome value then
                label + "/" + path
            else
                "/dev/null"

        output.Append("--- ").AppendLine(header "a" before).Append("+++ ").AppendLine(header "b" after)
        |> ignore

        let oldText, newText = defaultArg before "", defaultArg after ""

        let range line (s: string) =
            let count =
                s.AsSpan().Count('\n')
                + (if s.Length = 0 || s[s.Length - 1] = '\n' then 0 else 1)

            let start = if count = 0 then line else line + 1
            $"{start},{count}"

        let emit (sign: char) (text: string) =
            eachLine text (fun _ i n ->
                let length = min n 1024

                let length =
                    if length > 0 && Char.IsHighSurrogate text[i + length - 1] then
                        length - 1
                    else
                        length

                output.Append(sign).Append(text, i, length) |> ignore

                if n > length then
                    output.Append("…") |> ignore

                output.AppendLine() |> ignore

                if i + n = text.Length then
                    output.AppendLine("\\ No newline at end of file") |> ignore

                output.Length < 8192)

        let mutable prev, shift = 0, 0
        let mutable oldLine, newLine = 0, 0

        for struct (first, finish, delta) in hunks do
            if output.Length < 8192 then
                oldLine <- oldLine + oldText.AsSpan(prev, first - prev).Count('\n')
                newLine <- newLine + newText.AsSpan(prev + shift, first - prev).Count('\n')
                let removed = oldText.Substring(first, finish - first)
                let added = newText.Substring(first + shift, finish - first + delta - shift)

                output.AppendLine($"@@ -{range oldLine removed} +{range newLine added} @@")
                |> ignore

                emit '-' removed
                emit '+' added
                oldLine <- oldLine + removed.AsSpan().Count('\n')
                newLine <- newLine + added.AsSpan().Count('\n')
                prev <- finish
                shift <- delta

        if output.Length >= 8192 then
            output.AppendLine("… diff truncated") |> ignore

        output.ToString()

    let private locks =
        ConcurrentDictionary<string, Lock>(
            if OperatingSystem.IsMacOS() then
                StringComparer.OrdinalIgnoreCase
            else
                StringComparer.Ordinal
        )

    // A waiter on a retired gate must retry before touching the path.
    let rec private withPathLock path action =
        let gate = locks.GetOrAdd(path, fun _ -> Lock())

        let result =
            Sync.withLock gate (fun () ->
                match locks.TryGetValue path with
                | true, current when obj.ReferenceEquals(current, gate) ->
                    try
                        ValueSome(action ())
                    finally
                        locks.TryRemove path |> ignore
                | _ -> ValueNone)

        match result with
        | ValueSome value -> value
        | ValueNone -> withPathLock path action

    let private encode bom (text: string) =
        if text.Contains '\000' then
            refuse "Binary content."

        let content = if bom then "\uFEFF" + text else text

        if utf8.GetByteCount content > editLimit then
            refuse "Edit is too large."

        utf8.GetBytes content

    let edit root (tracker: ModifiedTracker) request =
        Storage.protect (fun () ->
            let apply path create change =
                let canonical = absolute root path

                withPathLock canonical (fun () ->
                    let before, after, hunks = withParent root path create change
                    tracker.Record canonical
                    diff (relative path) before after hunks)

            let snapshot fd name =
                use file = openEntry fd name
                let status = statusHandle file |> Option.get
                let bytes = readFile file editLimit
                let bom, text = decode bytes
                status, bytes, bom, text

            match request with
            | EditRequest.Create(path, content) ->
                let bytes = encode false content

                apply path true (fun fd name ->
                    if Option.isSome (statusAt fd name) then
                        refuse "File already exists."

                    publish fd name None 0o666 bytes
                    None, Some content, ResizeArray [ struct (0, 0, content.Length) ])
            | EditRequest.Delete path ->
                apply path false (fun fd name ->
                    let status, original, _, text = snapshot fd name
                    commit fd name status original false (fun () -> check "delete file" (unlinkat (fd, name, 0)))
                    Some text, None, ResizeArray [ struct (0, text.Length, -text.Length) ])
            | EditRequest.Replace(path, edits) ->
                apply path false (fun fd name ->
                    let status, original, bom, text = snapshot fd name
                    let result, hunks = replace text edits
                    publish fd name (Some(status, original)) 0o600 (encode bom result)
                    Some text, Some result, hunks))
