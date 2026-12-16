namespace Galatea.Engine

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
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

type SearchResult =
    {
        matches: SearchMatch list
        truncated: bool
        scannedFiles: int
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

module internal DirectoryWrites =
    // Only membership and reference counts share this lock. No waits or I/O under it.
    let private registry = Lock()

    let private queues =
        Dictionary<string, SemaphoreSlim * int>(
            if OperatingSystem.IsMacOS() then
                StringComparer.OrdinalIgnoreCase
            else
                StringComparer.Ordinal
        )

    let run (dir: string) (ct: CancellationToken) (action: unit -> Task<'a>) =
        task {
            let queue =
                Sync.withLock registry (fun () ->
                    let gate, count =
                        match queues.TryGetValue dir with
                        | true, entry -> entry
                        | false, _ -> new SemaphoreSlim(1, 1), 0

                    if count >= 4096 then
                        raise (IOException "Directory write queue full.")

                    queues[dir] <- gate, count + 1
                    gate)

            try
                do! queue.WaitAsync ct

                try
                    return! action ()
                finally
                    queue.Release() |> ignore
            finally
                Sync.withLock registry (fun () ->
                    let _, count = queues[dir]

                    if count = 1 then
                        queues.Remove dir |> ignore
                        queue.Dispose()
                    else
                        queues[dir] <- queue, count - 1)
        }

    let acquire lease busy (ct: CancellationToken) =
        task {
            let deadline = Environment.TickCount64 + 2000L

            while not (tryExclusiveLock lease) do
                if Environment.TickCount64 >= deadline then
                    raise (IOException busy)

                do! Task.Delay(10, ct)

            ct.ThrowIfCancellationRequested()
        }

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

    let private relativeParent (rel: string) =
        Path.GetDirectoryName rel |> Option.ofObj |> Option.defaultValue ""

    // Resolve OS aliases above the root, but never follow the root itself or any relative component.
    let private openParent root path create =
        let rel = relative path
        let leaf = Path.GetFileName rel
        let parent = relativeParent rel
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

            current, leaf
        with _ ->
            // boundary: the caller takes ownership only after successful traversal.
            current.Dispose()
            reraise ()

    let private withParent root path create action =
        let folder, leaf = openParent root path create
        use parent = folder
        withDescriptor parent (fun fd -> action fd leaf)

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

    let internal isDirectory path =
        Storage.protect (fun () ->
            use handle = openPath "/" (Path.GetRelativePath("/", path))
            handleType handle = 0x4000)
        |> Result.defaultValue false

    // Inspect the marker relative to a verified directory, including worktree .git files.
    let internal gitAncestors cwd =
        let marker dir =
            use handle = openPath "/" (Path.GetRelativePath("/", dir))
            withDescriptor handle (fun fd -> statusAt fd ".git" |> Option.map kind)

        let rec walk dir descendants =
            match marker dir, Path.GetDirectoryName dir with
            | (Some 0x4000 | Some 0x8000), _ -> dir :: descendants
            | _, null -> []
            | _, parent -> walk parent (dir :: descendants)

        Storage.protect (fun () -> walk (Path.TrimEndingDirectorySeparator(Path.GetFullPath cwd)) [])
        |> Result.defaultValue []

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

    let searchFiles
        root
        relScope
        pattern
        maxMatches
        allowPath
        (candidates: string list option)
        : Result<SearchResult, string> =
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
                let mutable scanned = 0
                let mutable budget = 64 * 1024 * 1024
                let mutable truncated = false
                let mutable stopped = false

                let exhausted () =
                    stopped || scanned >= 10000 || budget <= 0

                let scan path (file: SafeFileHandle) =
                    if hits.Count >= maxMatches then
                        stopped <- true
                    else
                        scanned <- scanned + 1
                        use stream = new FileStream(file, FileAccess.Read)
                        let length = stream.Length

                        if length > int64 (min budget 2097152) then
                            truncated <- true
                        else
                            budget <- budget - int length

                            try
                                let data = Array.zeroCreate<byte>(int length)
                                stream.ReadExactly data
                                let _, text = decode data

                                eachLine text (fun n offset count ->
                                    if hits.Count >= maxMatches then
                                        stopped <- true
                                    elif regex.IsMatch(text.AsSpan(offset, count)) then
                                        let mutable len = min count 512

                                        if len < count then
                                            truncated <- true

                                        if len > 0 && Char.IsHighSurrogate text[offset + len - 1] then
                                            len <- len - 1

                                        hits.Add
                                            {
                                                path = path
                                                line = n
                                                text = text.Substring(offset, len)
                                            }

                                    not stopped)
                            with
                            | :? InvalidDataException
                            | :? DecoderFallbackException -> ()

                // Bound non-file work separately so directories never consume the file allowance.
                let mutable entries = 0

                let attempt action =
                    entries <- entries + 1

                    if entries > 100000 then
                        stopped <- true
                    else
                        Storage.protect action |> ignore

                let rec walk depth path handle =
                    withDescriptor handle (fun fd ->
                        existsName fd path (fun name ->
                            if name <> ".git" then
                                attempt (fun () ->
                                    let childPath = if path = "." then name else Path.Combine(path, name)

                                    if allowed childPath then
                                        use child = openEntry fd name

                                        if handleType child = 0x8000 then scan childPath child
                                        elif depth >= 64 then truncated <- true
                                        else walk (depth + 1) childPath child)

                            exhausted ())
                        |> ignore)

                use handle = openPath root scope

                match candidates with
                | _ when handleType handle = 0x8000 -> scan scope handle
                | None -> walk 0 scope handle
                | Some paths ->
                    // Candidates are relative to root, just like the returned matches. An index can
                    // retain vanished files and symlinks. Never trust it to establish scope or type.
                    let prefix = if scope = "." then "" else scope + "/"
                    let permitted = Dictionary<string, bool>()

                    let rec allowedParents path =
                        let parent = relativeParent path

                        if parent = "" || parent = scope then
                            true
                        else
                            match permitted.TryGetValue parent with
                            | true, ok -> ok
                            | false, _ ->
                                let ok = allowedParents parent && allowed parent
                                permitted[parent] <- ok
                                ok

                    let mutable remaining = paths

                    while not (exhausted ()) && not remaining.IsEmpty do
                        let candidate = remaining.Head
                        remaining <- remaining.Tail

                        if hits.Count >= maxMatches then
                            stopped <- true
                        else
                            attempt (fun () ->
                                let path = relative candidate

                                if
                                    path.StartsWith(prefix, StringComparison.Ordinal)
                                    && not (Array.contains ".git" (path.Split '/'))
                                then
                                    let parts = path[prefix.Length ..].Split '/'

                                    if parts.Length > 65 then
                                        truncated <- true
                                    elif allowedParents path && allowed path then
                                        use file = openPath root path

                                        if handleType file = 0x8000 then
                                            scan path file)

                {
                    matches = List.ofSeq hits
                    truncated = truncated || exhausted ()
                    scannedFiles = scanned
                })
        with
        | :? NotSupportedException
        | :? RegexMatchTimeoutException as ex -> Error ex.Message

    let private editLimit = 8 * 1024 * 1024

    let private commit fd name (status: FileStatus) (original: byte[]) preserveMode change =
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

    let private stage fd createMode permissions (bytes: byte[]) =
        let temp = Path.GetRandomFileName()

        let createFlags =
            flags.writeOnly
            ||| flags.create
            ||| flags.exclusive
            ||| flags.noFollow
            ||| flags.closeOnExec

        use file = own (openAtCreate fd temp createFlags createMode)

        try
            use stream = new FileStream(file, FileAccess.Write)
            stream.Write bytes
            stream.Flush()

            permissions
            |> Option.iter (fun mode -> withDescriptor file (fun raw -> check "set permissions" (fchmod (raw, mode))))

            temp
        with _ ->
            // boundary: the caller only owns a fully written temporary file.
            unlinkat (fd, temp, 0) |> ignore
            reraise ()

    let private createNew fd name mode bytes =
        let temp = stage fd mode None bytes

        try
            Storage.publishNew fd temp name
        with _ ->
            // boundary: publication failed, remove only our unpublished file.
            unlinkat (fd, temp, 0) |> ignore
            reraise ()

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
        withParent filesDir id false (fun fd name -> createNew fd name 0o600 bytes)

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

    let private encode bom (text: string) =
        if text.Contains '\000' then
            refuse "Binary content."

        let content = if bom then "\uFEFF" + text else text

        if utf8.GetByteCount content > editLimit then
            refuse "Edit is too large."

        utf8.GetBytes content

    let private modify root path edits ct =
        task {
            let folder, name = openParent root path false
            use lease = new LockLease(folder)

            let status, original, bom, text =
                withDescriptor folder (fun fd ->
                    use file = openEntry fd name
                    let status = statusHandle file |> Option.get
                    let bytes = readFile file editLimit
                    let bom, text = decode bytes
                    status, bytes, bom, text)

            let acquire () =
                DirectoryWrites.acquire lease "Edit conflict: parent directory is busy." ct

            match edits with
            | None ->
                do! acquire ()

                withDescriptor folder (fun fd ->
                    commit fd name status original false (fun () -> check "delete file" (unlinkat (fd, name, 0))))

                return Some text, None, ResizeArray [ struct (0, text.Length, -text.Length) ]
            | Some changes ->
                let result, hunks = replace text changes
                let mode = uint32 status.mode &&& 0o7777u

                let temp =
                    withDescriptor folder (fun fd -> stage fd 0o600 (Some mode) (encode bom result))

                let mutable published = false

                try
                    do! acquire ()

                    withDescriptor folder (fun fd ->
                        commit fd name status original true (fun () ->
                            check "replace file" (renameat (fd, temp, fd, name))))

                    published <- true
                    return Some text, Some result, hunks
                finally
                    if not published then
                        withDescriptor folder (fun fd -> unlinkat (fd, temp, 0) |> ignore)
        }

    let editAsync root (tracker: ModifiedTracker) request ct =
        backgroundTask {
            try
                let path =
                    match request with
                    | EditRequest.Create(path, _)
                    | EditRequest.Replace(path, _)
                    | EditRequest.Delete path -> path

                let rel = relative path
                let anchor = Storage.directoryPath root
                let canonical = Path.GetFullPath(rel, anchor)
                let directory = Path.Combine(anchor, relativeParent rel)

                let apply () =
                    match request with
                    | EditRequest.Create(_, content) ->
                        let bytes = encode false content

                        withParent root path true (fun fd name ->
                            if Option.isSome (statusAt fd name) then
                                refuse "File already exists."

                            createNew fd name 0o666 bytes)

                        Task.FromResult(None, Some content, ResizeArray [ struct (0, 0, content.Length) ])
                    | EditRequest.Delete _ -> modify root path None ct
                    | EditRequest.Replace(_, edits) -> modify root path (Some edits) ct

                let! before, after, hunks = DirectoryWrites.run directory ct apply

                tracker.Record canonical
                return Ok(diff rel before after hunks)
            with
            | :? IOException
            | :? InvalidDataException
            | :? ArgumentException
            | :? UnauthorizedAccessException as ex -> return Error ex.Message
        }
