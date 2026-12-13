namespace Galatea.Engine

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles
open Galatea
open Galatea.Core
open Galatea.Engine.JsonPrimitives

type BoardEntry =
    {
        seq: int64
        ts: DateTimeOffset
        rootSeq: int64
        author: string
        mentions: string list
        text: string
    }

module BoardEntry =
    let mentionSuffix (entry: BoardEntry) =
        match entry.mentions with
        | [] -> ""
        | names -> " -> @" + String.concat " @" names

    let write (w: System.Text.Json.Utf8JsonWriter) (entry: BoardEntry) =
        number w "seq" entry.seq
        w.WriteString("ts", entry.ts)
        number w "rootSeq" entry.rootSeq
        str w "author" entry.author
        strings w "mentions" entry.mentions
        str w "text" entry.text

    let read item : BoardEntry =
        {
            seq = getInt64 "seq" item
            ts = (property "ts" item).GetDateTimeOffset()
            rootSeq = getInt64 "rootSeq" item
            author = getString "author" item
            mentions = getList "mentions" asString item
            text = getString "text" item
        }

[<RequireQualifiedAccess>]
type SessionRole =
    | Root
    | Child

type WorktreeInfo =
    {
        path: string
        branch: string
        baseRepo: string
        baseCommit: string
    }

type SessionMeta =
    {
        id: string
        role: SessionRole
        parentId: string option
        childName: string option
        template: string option
        readOnly: bool
        title: string
        cwd: string
        addDirs: (string * bool) list
        model: string
        autonomy: Autonomy
        worktree: WorktreeInfo option
        createdAt: DateTimeOffset
        updatedAt: DateTimeOffset
    }


module internal Spill =
    let inlineLimit = 32768
    let pointer (id: string) = $"\n[read output id={id}]"

module Journal =
    let private writeMedia w (media: MediaRef) =
        str w "fileId" media.fileId
        str w "mimeType" media.mimeType
        number w "bytes" media.bytes

    let private media item =
        {
            fileId = getString "fileId" item
            mimeType = getString "mimeType" item
            bytes = getInt64 "bytes" item
        }

    let private writeContent w =
        function
        | ContentBlock.Text text -> str w "text" text
        | ContentBlock.Opaque(scope, payload) ->
            str w "opaque" payload
            str w "provider" scope.provider
            str w "model" scope.model
            str w "accountDigest" scope.accountDigest
            optStr w "prefixDigest" scope.prefixDigest

    let private content item =
        match tryGetString "text" item with
        | Some text -> ContentBlock.Text text
        | None ->
            ContentBlock.Opaque(
                {
                    provider = getString "provider" item
                    model = getString "model" item
                    accountDigest = getString "accountDigest" item
                    prefixDigest = tryGetString "prefixDigest" item
                },
                getString "opaque" item
            )

    let private writeBlock w =
        function
        | TurnBlock.Content block -> writeContent w block
        | TurnBlock.Call call ->
            str w "id" call.id
            str w "name" call.name
            str w "args" call.args

    let private block item =
        match tryGetString "id" item with
        | Some id ->
            TurnBlock.Call
                {
                    id = id
                    name = getString "name" item
                    args = getString "args" item
                }
        | None -> TurnBlock.Content(content item)

    let private writeUsage w (usage: Usage option) =
        usage
        |> Option.iter (fun u ->
            fields w "usage" (fun w ->
                number w "input" u.input
                number w "cachedInput" u.cachedInput
                number w "output" u.output))

    let private usage item =
        tryGetProperty "usage" item
        |> Option.map (fun u ->
            {
                input = getInt64 "input" u
                cachedInput = getInt64 "cachedInput" u
                output = getInt64 "output" u
            })

    let private maxLine = 16 * 1024 * 1024

    let internal line (entry: Entry) =
        let encode w =
            number w "seq" entry.seq
            let tag = str w "event"

            match entry.event with
            | Event.Input(source, text, images) ->
                tag "input"

                match source with
                | User -> str w "source" "user"
                | Notice -> str w "source" "notice"

                str w "text" text
                objects w "images" images writeMedia
            | Event.ModelTurn(turn, cost) ->
                tag "modelTurn"
                writeUsage w cost

                match turn with
                | TurnContent.FinalText blocks -> objects w "finalText" blocks writeContent
                | TurnContent.Truncated blocks -> objects w "truncated" blocks writeContent
                | TurnContent.ToolCalls blocks -> objects w "toolCalls" blocks writeBlock
                | TurnContent.Refused reason -> str w "refused" reason
            | Event.ToolResult result ->
                tag "toolResult"
                str w "callId" result.callId
                str w "content" result.output.content
                flag w "isError" result.output.isError
                optStr w "spillId" result.output.spillId
                objects w "images" result.output.images writeMedia
            | Event.Compaction(upto, summary, cost) ->
                tag "compaction"
                number w "uptoSeq" upto
                str w "summary" summary
                writeUsage w cost
            | Event.Rewind target ->
                tag "rewind"
                number w "toSeq" target

        let bytes = writeBytes encode

        if bytes.Length > maxLine then
            raise (InvalidDataException "Journal record exceeds 16 MiB.")

        validateLine bytes
        Array.append bytes [| 10uy |]

    let private decode item =
        let text name = getString name item
        let images () = getList "images" media item

        let event =
            match text "event" with
            | "input" ->
                let source =
                    match text "source" with
                    | "user" -> User
                    | "notice" -> Notice
                    | _ -> invalid "Unknown source."

                Event.Input(source, text "text", images ())
            | "modelTurn" ->
                let turn =
                    match
                        tryGetProperty "finalText" item,
                        tryGetProperty "truncated" item,
                        tryGetProperty "toolCalls" item,
                        tryGetString "refused" item
                    with
                    | Some v, None, None, None -> TurnContent.FinalText(items content v)
                    | None, Some v, None, None -> TurnContent.Truncated(items content v)
                    | None, None, Some v, None -> TurnContent.ToolCalls(items block v)
                    | None, None, None, Some reason -> TurnContent.Refused reason
                    | _ -> invalid "Invalid model turn."

                Event.ModelTurn(turn, usage item)
            | "toolResult" ->
                Event.ToolResult
                    {
                        callId = text "callId"
                        output =
                            {
                                content = text "content"
                                images = images ()
                                isError = getBool "isError" item
                                spillId = tryGetString "spillId" item
                            }
                    }
            | "compaction" -> Event.Compaction(getInt64 "uptoSeq" item, text "summary", usage item)
            | "rewind" -> Event.Rewind(getInt64 "toSeq" item)
            | _ -> invalid "Unknown event."

        {
            seq = getInt64 "seq" item
            event = event
        }

    let internal writeMeta dir strict (meta: SessionMeta) =
        let bytes =
            writeBytes (fun w ->
                str w "id" meta.id

                match meta.role with
                | SessionRole.Root -> str w "role" "root"
                | SessionRole.Child -> str w "role" "child"

                optStr w "parentId" meta.parentId
                optStr w "childName" meta.childName
                optStr w "template" meta.template
                flag w "readOnly" meta.readOnly
                str w "title" meta.title
                str w "cwd" meta.cwd

                objects w "addDirs" meta.addDirs (fun w (path, ro) ->
                    str w "path" path
                    flag w "readOnly" ro)

                str w "model" meta.model
                str w "autonomy" (Config.autonomyName meta.autonomy)

                meta.worktree
                |> Option.iter (fun tree ->
                    fields w "worktree" (fun w ->
                        str w "path" tree.path
                        str w "branch" tree.branch
                        str w "baseRepo" tree.baseRepo
                        str w "baseCommit" tree.baseCommit))

                w.WriteString("createdAt", meta.createdAt)
                w.WriteString("updatedAt", meta.updatedAt))

        if bytes.Length > 1048576 then
            invalidArg "meta" "Metadata exceeds 1 MiB."

        Storage.atomicWrite (Path.Combine(dir, "meta.json")) (fun stream ->
            stream.Write bytes

            if strict then
                stream.Flush true)

        if strict then
            UnixFileStatus.syncDirectory dir

    let private loadMeta sessionDir =
        use stream =
            Storage.openRegular (Path.Combine(sessionDir, "meta.json")) FileAccess.Read

        let bytes = Storage.readBounded stream 1048576

        parseObject (ReadOnlyMemory bytes) (fun root ->
            let text name = getString name root

            let role =
                match text "role" with
                | "root" -> SessionRole.Root
                | "child" -> SessionRole.Child
                | _ -> invalid "Unknown session role."

            {
                id = text "id"
                role = role
                parentId = tryGetString "parentId" root
                childName = tryGetString "childName" root
                template = tryGetString "template" root
                readOnly = tryGetBool "readOnly" root |> Option.defaultValue false
                title = text "title"
                cwd = text "cwd"
                addDirs = getList "addDirs" (fun v -> getString "path" v, getBool "readOnly" v) root
                model = text "model"
                autonomy = Config.parseAutonomy (text "autonomy")
                worktree =
                    tryGetProperty "worktree" root
                    |> Option.map (fun v ->
                        {
                            path = getString "path" v
                            branch = getString "branch" v
                            baseRepo = getString "baseRepo" v
                            baseCommit = tryGetString "baseCommit" v |> Option.defaultValue ""
                        })
                createdAt = (property "createdAt" root).GetDateTimeOffset()
                updatedAt = (property "updatedAt" root).GetDateTimeOffset()
            })
        |> Result.defaultWith (InvalidDataException >> raise)

    let readMeta sessionDir =
        Storage.protect (fun () -> loadMeta sessionDir)

    let private stagingPrefix = ".staging-"

    let listSessions home rootsOnly =
        Storage.protect (fun () ->
            let root = Path.Combine(home, "sessions")

            [
                if Directory.Exists root then
                    for dir in Directory.EnumerateDirectories root do
                        let id = Path.GetFileName dir

                        if not (id.StartsWith(stagingPrefix, StringComparison.Ordinal)) then
                            try
                                let meta = loadMeta dir

                                if meta.id = id && (not rootsOnly || meta.role = SessionRole.Root) then
                                    yield meta
                            with
                            | :? FileNotFoundException
                            | :? DirectoryNotFoundException -> ()
            ]
            |> List.sortByDescending (fun meta -> meta.updatedAt, meta.id))

    // Freeze the upper byte bound. A concurrent append may finish after this read.
    // Only LF commits a record, even when an incomplete suffix contains NULs.
    let private scanLines (stream: FileStream) label consecutive decode accept =
        let limit = stream.Length
        let chunk = Array.zeroCreate<byte> 65536
        use pending = new MemoryStream()
        let mutable committed = 0L
        let mutable seq = 0L

        while stream.Position < limit do
            let offset = stream.Position
            let count = int (min (int64 chunk.Length) (limit - offset))
            stream.ReadExactly(chunk, 0, count)
            let mutable start = 0

            while start < count do
                let lf = Array.IndexOf(chunk, 10uy, start, count - start)
                let finish = if lf < 0 then count else lf

                if pending.Length <= int64 maxLine then
                    pending.Write(chunk, start, finish - start)

                if lf >= 0 then
                    let corrupt why =
                        raise (InvalidDataException $"Corrupt {label} at byte {committed}: {why}")

                    if pending.Length > int64 maxLine then
                        corrupt "record too large"

                    let bytes = ReadOnlyMemory(pending.GetBuffer(), 0, int pending.Length)
                    let record = parseObject bytes decode |> Result.defaultWith corrupt
                    let next = accept record

                    if next <= seq || (consecutive && next <> seq + 1L) then
                        corrupt "invalid sequence"

                    seq <- next

                    pending.SetLength 0L
                    committed <- offset + int64 lf + 1L

                start <- finish + 1

        committed, seq

    let internal scan stream afterSeq =
        let entries = ResizeArray<Entry>()

        let committed, seq =
            scanLines stream "history" true decode (fun entry ->
                if entry.seq > afterSeq then
                    entries.Add entry

                entry.seq)

        List.ofSeq entries, committed, seq

    let internal maxBoardPosts = 256
    let internal boardFileName = "board.jsonl"
    let internal boardPath dir = Path.Combine(dir, boardFileName)

    type internal BoardRecord =
        | Post of BoardEntry
        | Rewind of seq: int64 * ts: DateTimeOffset * target: int64

    let internal boardLine record =
        let bytes =
            writeBytes (fun w ->
                match record with
                | Post entry ->
                    str w "kind" "post"
                    BoardEntry.write w entry
                | Rewind(seq, ts, target) ->
                    number w "seq" seq
                    str w "kind" "rewind"
                    w.WriteString("ts", ts)
                    number w "toRootSeq" target)

        validateLine bytes
        Array.append bytes [| 10uy |]

    let internal rootPath entries =
        [| yield 0L; for e in History.activePath entries -> e.seq |]

    let internal scanBoard stream (path: int64 array) =
        let decode item =
            match getString "kind" item with
            | "post" -> Post(BoardEntry.read item)
            | "rewind" ->
                Rewind(getInt64 "seq" item, (property "ts" item).GetDateTimeOffset(), getInt64 "toRootSeq" item)
            | _ -> invalid "Unknown board record."

        let posts = ResizeArray<BoardEntry>()
        let onPath root = Array.BinarySearch(path, root) >= 0
        // Track the earliest missing root until a marker accounts for the discarded posts.
        let mutable orphan = None

        // A fork preserves post numbers, including gaps left by discarded posts and rewind markers.
        let committed, seq =
            scanLines stream "board" false decode (fun record ->
                match record with
                | Post entry ->
                    if not (onPath entry.rootSeq) then
                        orphan <- Some(min entry.rootSeq (defaultArg orphan entry.rootSeq))
                    elif posts.Count >= maxBoardPosts then
                        raise (InvalidDataException "Too many active board posts.")
                    else
                        posts.Add entry

                    entry.seq
                | Rewind(seq, _, target) ->
                    // A marker on the surviving branch also settles gaps before its tip.
                    if orphan |> Option.exists (fun first -> target < first || onPath target) then
                        orphan <- None

                    posts.RemoveAll(fun e -> e.rootSeq > target) |> ignore
                    seq)

        List.ofSeq posts, committed, seq, orphan.IsSome

    let private readBoardAt sessionDir path =
        Storage.protect (fun () ->
            try
                use file = Storage.openRegular (boardPath sessionDir) FileAccess.Read
                let posts, _, _, _ = scanBoard file path
                posts
            with :? FileNotFoundException ->
                [])

    let readAfterSeq sessionDir afterSeq =
        Storage.protect (fun () ->
            use stream =
                Storage.openRegular (Path.Combine(sessionDir, "history.jsonl")) FileAccess.Read

            let entries, _, _ = scan stream afterSeq
            entries)

    let readEntries sessionDir = readAfterSeq sessionDir 0L

    let readBoard sessionDir =
        readEntries sessionDir |> Result.bind (rootPath >> readBoardAt sessionDir)

    let latestNote entries =
        // Walk backwards so call order wins over completion order. IDs may recur in a later turn.
        let successes = HashSet<string>()
        let mutable cutoff = None
        let mutable result = None

        let note =
            function
            | TurnBlock.Call call when call.name = "note" && successes.Contains call.id ->
                let json = Text.Encoding.UTF8.GetBytes call.args
                parseObject (ReadOnlyMemory json) (getString "content") |> Result.toOption
            | TurnBlock.Call _
            | TurnBlock.Content _ -> None

        for entry in History.activePath entries |> List.rev do
            if result.IsNone && entry.seq > defaultArg cutoff 0L then
                match entry.event with
                | Event.Compaction(upto, _, _) ->
                    if cutoff.IsNone then
                        cutoff <- Some upto
                | Event.ToolResult r ->
                    if not r.output.isError then
                        successes.Add r.callId |> ignore
                | Event.ModelTurn(TurnContent.ToolCalls blocks, _) ->
                    result <- List.rev blocks |> List.tryPick note
                    successes.Clear()
                | Event.ModelTurn((TurnContent.FinalText _ | TurnContent.Truncated _ | TurnContent.Refused _), _)
                | Event.Input _
                | Event.Rewind _ -> successes.Clear()

        result

    let internal references event =
        match event with
        | Event.Input(_, _, images) -> images |> List.map _.fileId
        | Event.ToolResult result ->
            [
                yield! Option.toList result.output.spillId
                for image in result.output.images do
                    yield image.fileId
            ]
        | Event.ModelTurn _
        | Event.Compaction _
        | Event.Rewind _ -> []

    let internal sessionDir home id =
        Path.Combine(home, "sessions", Storage.safeName id)

    let private copyFork source target newMeta prefix board =
        // Keep a partial fork invisible to readers and free the target ID on failed copies.
        let staging =
            Path.Combine(Path.GetDirectoryName(target: string) |> nonNull, stagingPrefix + Path.GetRandomFileName())

        UnixFileStatus.createPrivateDirectory staging
        let mutable published = false

        try
            let lease =
                UnixFileStatus.openLock (Path.Combine(staging, "lock")) UnixFileStatus.StoreLockMode.Exclusive true

            use _lease =
                { new IDisposable with
                    member _.Dispose() = UnixFileStatus.releaseLock lease
                }

            let files = Path.Combine(staging, "files")
            Config.ensurePrivateDir files
            let copied = HashSet<string>()

            for entry in prefix do
                for id in references entry.event do
                    if copied.Add id then
                        use input =
                            Storage.openRegular (Path.Combine(source, "files", Storage.safeName id)) FileAccess.Read

                        Storage.atomicWrite (Path.Combine(files, id)) input.CopyTo

            Storage.atomicWrite (Path.Combine(staging, "history.jsonl")) (fun stream ->
                for entry in prefix do
                    stream.Write(line entry))

            if not (List.isEmpty board) then
                Storage.atomicWrite (boardPath staging) (fun stream ->
                    for entry in board do
                        stream.Write(boardLine (Post entry)))

            writeMeta staging false newMeta
            Storage.publishDirectory staging target
            published <- true
            target
        finally
            if not published then
                Directory.Delete(staging, true)

    let private forkBoard source role entries cutSeq =
        match role with
        | SessionRole.Child -> Ok [] // Delegated forks use the live root board.
        | SessionRole.Root ->
            // History.forkEntries closes rewind gaps. Use the same positions for board cutpoints.
            let path = rootPath entries

            readBoardAt source path
            |> Result.map (fun posts ->
                [
                    for post in posts do
                        if post.rootSeq <= cutSeq then
                            yield
                                { post with
                                    rootSeq = int64 (Array.BinarySearch(path, post.rootSeq))
                                }
                ])

    let internal forkWith (transform: Entry list -> Entry list) home sourceSessionId cutSeq newMeta =
        Storage.protect (fun () -> sessionDir home sourceSessionId, sessionDir home newMeta.id)
        |> Result.bind (fun (source, target) ->
            readEntries source
            |> Result.bind (fun entries ->
                History.forkEntries entries cutSeq
                |> Result.bind (fun prefix ->
                    forkBoard source newMeta.role entries cutSeq
                    |> Result.map (fun board -> prefix, board)))
            |> Result.bind (fun (prefix, board) ->
                Storage.protect (fun () -> copyFork source target newMeta (transform prefix) board)))

    let forkSession home sourceSessionId cutSeq newMeta =
        forkWith id home sourceSessionId cutSeq newMeta

[<Sealed; NoEquality; NoComparison>]
type SessionWriter
    private (dir: string, lease: SafeFileHandle, stream: FileStream, initialSeq: int64, path: int64 array, strict: bool)
    =
    let mutable lastSeq = initialSeq
    let initialRootSeq = Array.last path
    let mutable faulted = false
    let mutable disposed = false
    let gate = Lock()
    let serial = new SemaphoreSlim(1, 1)
    let mutable users = 0
    let boardPath = Journal.boardPath dir
    let board = ResizeArray<BoardEntry>()
    let mutable boardSeq = 0L
    let mutable boardFaulted = false

    let openBoard () =
        let file = Storage.openRegular boardPath FileAccess.ReadWrite

        try
            File.SetUnixFileMode(file.SafeFileHandle, enum<UnixFileMode> 0o600)
            file
        with _ ->
            file.Dispose()
            reraise ()

    do
        if UnixFileStatus.entry boardPath |> Option.isSome then
            use file = openBoard ()
            let posts, committed, seq, missingRewind = Journal.scanBoard file path

            if committed <> file.Length then
                file.SetLength committed

            board.AddRange posts
            boardSeq <- seq

            if missingRewind then
                boardSeq <- seq + 1L
                file.Write(Journal.boardLine (Journal.Rewind(boardSeq, DateTimeOffset.UtcNow, initialRootSeq)))

            file.Flush strict

    let closeIfIdle () =
        if disposed && users = 0 then
            serial.Dispose()

            try
                stream.Dispose()
            finally
                UnixFileStatus.releaseLock lease

    let check () =
        ObjectDisposedException.ThrowIf(disposed, stream)

    let submit (work: unit -> Task<'a>) =
        task {
            Sync.withLock gate (fun () ->
                check ()

                if users >= 256 then
                    raise (IOException "Too many pending session writes.")

                users <- users + 1)

            try
                do! serial.WaitAsync()

                try
                    if faulted then
                        raise (IOException "Reopen session after a failed append.")

                    return! work ()
                finally
                    serial.Release() |> ignore
            finally
                Sync.withLock gate (fun () ->
                    users <- users - 1
                    closeIfIdle ())
        }

    // Board operations are synchronous under gate so publication and child registration
    // can share the session's critical section without waiting on an asynchronous append.
    let appendBoard record =
        if boardFaulted then
            raise (IOException "Reopen session after a failed board append.")

        let bytes = Journal.boardLine record
        use file = openBoard ()
        boardFaulted <- true
        file.Write bytes
        file.Flush strict

        if strict && boardSeq = 0L then
            UnixFileStatus.syncDirectory dir

        boardSeq <- boardSeq + 1L
        boardFaulted <- false

    member internal _.BoardCount = Sync.withLock gate (fun () -> board.Count)
    member internal _.LastBoardSeq = Sync.withLock gate (fun () -> boardSeq)

    member _.ReadBoard() =
        Sync.withLock gate (fun () ->
            check ()
            List.ofSeq board)

    member _.AppendBoardPost(rootSeq, author, mentions, text) =
        Sync.withLock gate (fun () ->
            check ()

            if board.Count >= Journal.maxBoardPosts then
                invalidOp "Board is full."

            let entry =
                {
                    seq = boardSeq + 1L
                    ts = DateTimeOffset.UtcNow
                    rootSeq = rootSeq
                    author = author
                    mentions = mentions
                    text = text
                }

            appendBoard (Journal.Post entry)
            board.Add entry
            entry)

    member _.AppendBoardRewind toRootSeq =
        Sync.withLock gate (fun () ->
            check ()

            // History already committed. Keep the live view correct even if the marker fails.
            if board.RemoveAll(fun entry -> entry.rootSeq > toRootSeq) > 0 then
                appendBoard (Journal.Rewind(boardSeq + 1L, DateTimeOffset.UtcNow, toRootSeq)))

    member _.SessionDir = dir
    member _.LastSeq = Volatile.Read(&lastSeq)
    member internal _.InitialRootSeq = initialRootSeq

    member _.Append(event: Event) =
        submit (fun () ->
            task {
                for id in Journal.references event do
                    let path = Path.Combine(dir, "files", Storage.safeName id)

                    match UnixFileStatus.entry path with
                    | Some(0x8000, _, _) -> ()
                    | _ -> raise (InvalidDataException $"Missing session object '{id}'.")

                match event with
                | Event.Rewind target ->
                    let entries =
                        Journal.readEntries dir |> Result.defaultWith (InvalidDataException >> raise)

                    if not (History.isSettledCutpoint entries target) then
                        invalidArg "event" "Unsettled rewind."
                | Event.ModelTurn _
                | Event.Input _
                | Event.ToolResult _
                | Event.Compaction _ -> ()

                let entry = { seq = lastSeq + 1L; event = event }
                let bytes = Journal.line entry
                faulted <- true
                do! stream.WriteAsync(ReadOnlyMemory bytes)
                do! stream.FlushAsync()

                if strict then
                    stream.Flush true

                Volatile.Write(&lastSeq, entry.seq)
                faulted <- false
                return entry
            })

    member _.WriteFileAtomic fileName (bytes: byte[]) =
        submit (fun () ->
            task {
                let files = Path.Combine(dir, "files")
                let path = Path.Combine(files, Storage.safeName fileName)
                let temp = Path.Combine(files, Path.GetRandomFileName())

                use file = Storage.createPrivateFile temp

                let mutable published = false

                try
                    do! file.WriteAsync(ReadOnlyMemory bytes)
                    do! file.FlushAsync()

                    if strict then
                        file.Flush true

                    Storage.publishNew Storage.atFdcwd temp path
                    published <- true

                    if strict then
                        UnixFileStatus.syncDirectory files

                    return path
                finally
                    if not published then
                        Storage.deleteTemp temp
            })

    member _.WriteMeta meta =
        Sync.withLock gate (fun () ->
            check ()

            if meta.id <> Path.GetFileName dir then
                invalidArg "meta" "Session ID mismatch."

            Journal.writeMeta dir strict meta)

    interface IDisposable with
        member _.Dispose() =
            Sync.withLock gate (fun () ->
                if not disposed then
                    disposed <- true
                    closeIfIdle ())

    static member Open(home, sessionId, ?strictFsync) =
        Storage.protect (fun () ->
            let dir = Journal.sessionDir home sessionId
            Config.ensurePrivateDir home
            Config.ensurePrivateDir (Path.Combine(home, "sessions"))
            Config.ensurePrivateDir dir

            let lease =
                match UnixFileStatus.tryAcquireLock (Path.Combine(dir, "lock")) with
                | Ok handle -> handle
                | Error(UnixFileStatus.FileLockError.Busy _) -> raise (IOException "SessionBusy")
                | Error error -> raise (UnixFileStatus.lockException error)

            try
                Config.ensurePrivateDir (Path.Combine(dir, "files"))

                let stream =
                    Storage.openRegular (Path.Combine(dir, "history.jsonl")) FileAccess.ReadWrite

                try
                    let entries, committed, last = Journal.scan stream 0L

                    if committed <> stream.Length then
                        stream.SetLength committed

                    stream.Position <- committed
                    let strict = defaultArg strictFsync false
                    let mutable seq = last

                    for event in History.repair entries do
                        seq <- seq + 1L
                        stream.Write(Journal.line { seq = seq; event = event })

                    stream.Flush strict

                    if strict then
                        UnixFileStatus.syncDirectory dir

                    let path = Journal.rootPath entries

                    let path =
                        if seq = last then
                            path
                        else
                            Array.append path [| last + 1L .. seq |]

                    new SessionWriter(dir, lease, stream, seq, path, strict)
                with _ ->
                    stream.Dispose()
                    reraise ()
            with _ ->
                UnixFileStatus.releaseLock lease
                reraise ())
