namespace Galatea.Engine

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Core
open Galatea.Engine.JsonPrimitives

type SessionId = string

[<RequireQualifiedAccess>]
type SessionErrorKind =
    | NotFound
    | Busy
    | Deleting

[<Sealed>]
type SessionErrorException(kind: SessionErrorKind, message: string) =
    inherit IOException(message)
    member _.Kind = kind

type BoardEntry =
    {
        seq: int64
        ts: DateTimeOffset
        rootSeq: int64
        author: string
        authorId: SessionId option
        mentions: string list
        mentionIds: SessionId list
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
        optStr w "authorId" entry.authorId
        strings w "mentions" entry.mentions
        strings w "mentionIds" entry.mentionIds
        str w "text" entry.text

    let read item : BoardEntry =
        {
            seq = getInt64 "seq" item
            ts = (property "ts" item).GetDateTimeOffset()
            rootSeq = getInt64 "rootSeq" item
            author = getString "author" item
            authorId = tryGetString "authorId" item
            mentions = getList "mentions" asString item
            mentionIds = listOrEmpty "mentionIds" asString item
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
        id: SessionId
        role: SessionRole
        parentId: SessionId option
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

module MediaRef =
    let internal maxWindowBytes = 16 * 1024 * 1024

    let internal supportedMime mime =
        List.contains mime [ "image/png"; "image/jpeg"; "image/gif"; "image/webp" ]

    let write w (media: MediaRef) =
        str w "fileId" media.fileId
        str w "mimeType" media.mimeType
        number w "bytes" media.bytes

    let read item : MediaRef =
        {
            fileId = getString "fileId" item
            mimeType = getString "mimeType" item
            bytes = getInt64 "bytes" item
        }

module ToolCall =
    let write w (c: ToolCall) =
        str w "id" c.id
        str w "name" c.name
        str w "args" c.args

    let read e =
        {
            id = getString "id" e
            name = getString "name" e
            args = getString "args" e
        }

module ToolResult =
    let write w (r: ToolResult) =
        str w "callId" r.callId
        str w "content" r.output.content
        flag w "isError" r.output.isError
        optStr w "spillId" r.output.spillId
        objects w "images" r.output.images MediaRef.write

    let read e =
        {
            callId = getString "callId" e
            output =
                {
                    content = getString "content" e
                    images = getList "images" MediaRef.read e
                    isError = getBool "isError" e
                    spillId = tryGetString "spillId" e
                }
        }

module Entry =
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
        | TurnBlock.Call call -> ToolCall.write w call

    let private block item =
        if (tryGetProperty "id" item).IsSome then
            TurnBlock.Call(ToolCall.read item)
        else
            TurnBlock.Content(content item)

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

    let write w (entry: Entry) =
        number w "seq" entry.seq
        let tag = str w "event"

        match entry.event with
        | Event.Input(source, text, images) ->
            tag "input"

            match source with
            | User -> str w "source" "user"
            | Notice -> str w "source" "notice"

            str w "text" text
            objects w "images" images MediaRef.write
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
            ToolResult.write w result
        | Event.Compaction(upto, summary, cost) ->
            tag "compaction"
            number w "uptoSeq" upto
            str w "summary" summary
            writeUsage w cost
        | Event.Rewind target ->
            tag "rewind"
            number w "toSeq" target

    let read item : Entry =
        let text name = getString name item

        let event =
            match text "event" with
            | "input" ->
                let source =
                    match text "source" with
                    | "user" -> User
                    | "notice" -> Notice
                    | _ -> invalid "Unknown source."

                Event.Input(source, text "text", getList "images" MediaRef.read item)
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
            | "toolResult" -> Event.ToolResult(ToolResult.read item)
            | "compaction" -> Event.Compaction(getInt64 "uptoSeq" item, text "summary", usage item)
            | "rewind" -> Event.Rewind(getInt64 "toSeq" item)
            | _ -> invalid "Unknown event."

        {
            seq = getInt64 "seq" item
            event = event
        }

module SessionMeta =
    let writeDirs w (dirs: (string * bool) list) =
        objects w "addDirs" dirs (fun w (path, ro) ->
            str w "path" path
            flag w "readOnly" ro)

    let readDirs root =
        listOrEmpty "addDirs" (fun v -> getString "path" v, getBool "readOnly" v) root

    let write w (meta: SessionMeta) =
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

        writeDirs w meta.addDirs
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
        w.WriteString("updatedAt", meta.updatedAt)

    let read root : SessionMeta =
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
            addDirs = readDirs root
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
        }

module Journal =
    let private maxLine = 16 * 1024 * 1024

    let internal line entry =
        let bytes = writeBytes (fun w -> Entry.write w entry)

        if bytes.Length > maxLine then
            raise (InvalidDataException "Journal record exceeds 16 MiB.")

        validateLine bytes
        Array.append bytes [| 10uy |]

    let internal encodeMeta meta =
        let bytes = writeBytes (fun w -> SessionMeta.write w meta)

        if bytes.Length > 1048576 then
            invalidArg "meta" "Metadata exceeds 1 MiB."

        bytes

    let internal writeMeta dir strict (bytes: byte[]) =
        UnixFileStatus.atomicWrite (Path.Combine(dir, "meta.json")) strict (fun stream -> stream.Write bytes)

        if strict then
            UnixFileStatus.syncDirectory dir

    let private loadMeta sessionDir =
        use stream =
            Storage.openRegular (Path.Combine(sessionDir, "meta.json")) FileAccess.Read false

        let bytes = UnixFileStatus.readBounded stream 1048576

        parseObject (ReadOnlyMemory bytes) SessionMeta.read
        |> Result.defaultWith (InvalidDataException >> raise)

    let readMeta sessionDir =
        Storage.protect (fun () -> loadMeta sessionDir)

    let private stagingPrefix = ".staging-"
    let private deletingPrefix = ".deleting-"

    let private hidden (id: string) =
        id.StartsWith(stagingPrefix, StringComparison.Ordinal)
        || id.StartsWith(deletingPrefix, StringComparison.Ordinal)

    let internal scanSessions home rootsOnly =
        Storage.protect (fun () ->
            let root = Path.Combine(home, "sessions")

            [
                if Directory.Exists root then
                    for dir in Directory.EnumerateDirectories root do
                        let id = Path.GetFileName dir

                        if not (hidden id) then
                            try
                                let meta = loadMeta dir

                                if meta.id = id && (not rootsOnly || meta.role = SessionRole.Root) then
                                    yield meta
                            with
                            | :? FileNotFoundException
                            | :? DirectoryNotFoundException -> ()
            ])

    let listSessions home rootsOnly =
        scanSessions home rootsOnly
        |> Result.map (List.sortByDescending (fun meta -> meta.updatedAt, meta.id))

    // Freeze the upper byte bound. A concurrent append may finish after this read.
    // Only LF commits a record, even when an incomplete suffix contains NULs.
    let private scanLines (stream: FileStream) limit label consecutive decode accept =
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

    let internal scan (stream: FileStream) afterSeq =
        let entries = ResizeArray<Entry>()

        let committed, seq =
            scanLines stream stream.Length "history" true Entry.read (fun entry ->
                if entry.seq > afterSeq then
                    entries.Add entry

                entry.seq)

        List.ofSeq entries, committed, seq

    let internal maxBoardPosts = 1024

    let internal retainPost (posts: Queue<BoardEntry>) entry =
        if posts.Count >= maxBoardPosts then
            posts.Dequeue() |> ignore

        posts.Enqueue entry

    let internal boardFileName = "board.jsonl"
    let internal writeBoard (file: FileStream) (bytes: ReadOnlyMemory<byte>) = file.WriteAsync bytes
    let internal boardPath dir = Path.Combine(dir, boardFileName)

    type private BoardRecord =
        | Post of BoardEntry
        | LegacyRewind of seq: int64 * target: int64

    let internal boardLine entry =
        let bytes =
            writeBytes (fun w ->
                str w "kind" "post"
                BoardEntry.write w entry)

        validateLine bytes
        Array.append bytes [| 10uy |]

    let internal rootPath entries =
        [| yield 0L; for e in History.activePath entries -> e.seq |]

    let internal scanBoard filePath (stream: FileStream) (path: int64 array) =
        let decode item =
            match getString "kind" item with
            | "post" -> Post(BoardEntry.read item)
            | "rewind" ->
                (property "ts" item).GetDateTimeOffset() |> ignore
                LegacyRewind(getInt64 "seq" item, getInt64 "toRootSeq" item)
            | _ -> invalid "Unknown board record."

        let posts = Queue<BoardEntry>()
        let cutoffs = lazy (Array.zeroCreate<int64> path.Length)

        // New boards need only one pass. A legacy marker applies strictly above
        // its target, including when that target is in a gap on this path.
        let committed, seq =
            scanLines stream stream.Length "board" false decode (function
                | Post entry ->
                    if Array.BinarySearch(path, entry.rootSeq) >= 0 then
                        retainPost posts entry

                    entry.seq
                | LegacyRewind(seq, target) ->
                    if target < Array.last path then
                        let index = Array.BinarySearch(path, target)
                        let first = if index < 0 then ~~~index else index + 1
                        cutoffs.Value[first] <- seq

                    seq)

        if cutoffs.IsValueCreated then
            let cutoffs = cutoffs.Value

            for i = 1 to cutoffs.Length - 1 do
                cutoffs[i] <- max cutoffs[i] cutoffs[i - 1]

            // The nonblocking descriptor can be sequential even if FileStream accepts a seek.
            use replay = Storage.openRegular filePath FileAccess.Read false

            match
                UnixFileStatus.statusHandle stream.SafeFileHandle, UnixFileStatus.statusHandle replay.SafeFileHandle
            with
            | Some original, Some current when UnixFileStatus.sameEntry original current -> ()
            | _ -> raise (IOException "Board changed during replay.")

            posts.Clear()

            scanLines replay committed "board" false decode (function
                | Post entry ->
                    let index = Array.BinarySearch(path, entry.rootSeq)

                    if index >= 0 && entry.seq > cutoffs[index] then
                        retainPost posts entry

                    entry.seq
                | LegacyRewind(seq, _) -> seq)
            |> ignore

        posts, committed, seq

    let private readBoardAtRaw sessionDir path =
        try
            let filePath = boardPath sessionDir
            use file = Storage.openRegular filePath FileAccess.Read false
            let posts, _, _ = scanBoard filePath file path
            List.ofSeq posts
        with :? FileNotFoundException ->
            []

    let private readBoardAt sessionDir path =
        Storage.protect (fun () -> readBoardAtRaw sessionDir path)

    let private readAfterSeqRaw sessionDir afterSeq =
        use stream =
            Storage.openRegular (Path.Combine(sessionDir, "history.jsonl")) FileAccess.Read false

        let entries, _, _ = scan stream afterSeq
        entries

    let readAfterSeq sessionDir afterSeq =
        Storage.protect (fun () -> readAfterSeqRaw sessionDir afterSeq)

    let internal readEntriesOrThrow sessionDir = readAfterSeqRaw sessionDir 0L

    let readEntries sessionDir = readAfterSeq sessionDir 0L

    let internal readBoardOrThrow sessionDir =
        readEntriesOrThrow sessionDir |> rootPath |> readBoardAtRaw sessionDir

    let readBoard sessionDir =
        Storage.protect (fun () -> readBoardOrThrow sessionDir)

    let internal latestNoteOnPath (path: Entry list) =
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

        for entry in List.rev path do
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

    let latestNote entries =
        History.activePath entries |> latestNoteOnPath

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
        if hidden (Storage.safeName id) then
            raise (InvalidDataException "Reserved session ID.")

        Path.Combine(home, "sessions", id)

    let private missingSession () =
        raise (SessionErrorException(SessionErrorKind.NotFound, "File not found."))

    let private existingDir home id writable =
        let home = Storage.directoryPath home
        let dir = sessionDir home id

        let repairs =
            [
                for path in [ home; Path.Combine(home, "sessions"); dir ] do
                    match UnixFileStatus.pathStatus path with
                    | Some status when int status.mode &&& 0xf000 = 0x4000 ->
                        if writable && int status.mode &&& 0o7777 <> 0o700 then
                            yield path
                    | Some _ -> raise (IOException "Expected a session directory.")
                    | None -> missingSession ()
            ]

        for path in repairs do
            File.SetUnixFileMode(path, enum<UnixFileMode> 0o700)

        dir

    let private existingMeta dir id =
        let meta =
            try
                loadMeta dir
            with :? FileNotFoundException ->
                missingSession ()

        if meta.id <> id then
            raise (InvalidDataException "Session ID mismatch.")

        meta

    let internal readRoot home id =
        let dir = existingDir home id false
        let meta = existingMeta dir id

        if meta.role <> SessionRole.Root || meta.parentId.IsSome || meta.childName.IsSome then
            raise (IOException "Expected a root session.")

        dir, meta

    let internal lockExisting home id =
        let dir = existingDir home id true

        let lease =
            match UnixFileStatus.tryAcquireLock (Path.Combine(dir, "lock")) with
            | Ok lease -> lease
            | Error(UnixFileStatus.FileLockError.Busy _) ->
                raise (SessionErrorException(SessionErrorKind.Busy, "SessionBusy"))
            | Error _ when not (Directory.Exists dir) -> missingSession ()
            | Error error -> raise (UnixFileStatus.lockException error)

        try
            let meta = existingMeta dir id

            match meta.role, meta.parentId, meta.childName with
            | SessionRole.Root, None, None
            | SessionRole.Child, Some _, Some _ -> dir, lease, meta
            | _ -> raise (InvalidDataException "Invalid session parent or child name.")
        with _ ->
            (lease :> IDisposable).Dispose()
            reraise ()

    // The root writer is drained and still holds its lease. Claim every child before
    // moving anything so a busy child leaves the whole tree discoverable.
    let internal stageDelete home dir (children: SessionMeta list) =
        let leases = ResizeArray<IDisposable>()

        let hidden =
            Path.Combine(home, "sessions", deletingPrefix + Guid.NewGuid().ToString("N"))

        try
            for child in children do
                let _, lease, current = lockExisting home child.id
                leases.Add lease

                if current <> child then
                    raise (IOException "Child metadata changed during deletion.")

            Storage.publishDirectory dir hidden

            for child in children do
                Storage.publishDirectory (sessionDir home child.id) (Path.Combine(hidden, Path.GetRandomFileName()))

            hidden
        finally
            for lease in leases do
                lease.Dispose()

    let internal createStage (target: string) =
        let staging =
            Path.Combine(Path.GetDirectoryName target |> nonNull, stagingPrefix + Path.GetRandomFileName())

        UnixFileStatus.createPrivateDirectory staging
        staging

    let private copyFork source target newMeta prefix board =
        let staging = createStage target
        let mutable published = false

        try
            use _lease =
                UnixFileStatus.openLock (Path.Combine(staging, "lock")) UnixFileStatus.StoreLockMode.Exclusive true

            let files = Path.Combine(staging, "files")
            Config.ensurePrivateDir files
            let copied = HashSet<string>()

            for entry in prefix do
                for id in references entry.event do
                    if copied.Add id then
                        use input =
                            Storage.openRegular
                                (Path.Combine(source, "files", Storage.safeName id))
                                FileAccess.Read
                                false

                        UnixFileStatus.atomicWrite (Path.Combine(files, id)) false input.CopyTo

            UnixFileStatus.atomicWrite (Path.Combine(staging, "history.jsonl")) false (fun stream ->
                for entry in prefix do
                    stream.Write(line entry))

            if not (List.isEmpty board) then
                UnixFileStatus.atomicWrite (boardPath staging) false (fun stream ->
                    for entry in board do
                        stream.Write(boardLine entry))

            writeMeta staging false (encodeMeta newMeta)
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
            let path = rootPath entries |> Array.takeWhile (fun seq -> seq <= cutSeq)

            readBoardAt source path
            |> Result.map (fun posts ->
                [
                    for post in posts do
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
    private
    (
        dir: string,
        lease: UnixFileStatus.LockLease,
        historyStream: FileStream option,
        entries: ResizeArray<Entry>,
        path: int64 array,
        strict: bool,
        recoverBoard: bool
    ) =
    let mutable lastSeq =
        if entries.Count = 0 then
            0L
        else
            entries[entries.Count - 1].seq

    let initialRootSeq = Array.last path

    [<VolatileField>]
    let mutable faulted = false

    let mutable disposed = false
    let gate = Lock()
    let serial = new SemaphoreSlim(1, 1)
    let boardSerial = new SemaphoreSlim(1, 1)

    let closed =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable draining: TaskCompletionSource option = None
    let mutable users = 0
    let historyPath = Path.Combine(dir, "history.jsonl")
    let boardPath = Journal.boardPath dir
    let mutable board = Queue<BoardEntry>()
    let mutable boardSeq = 0L

    [<VolatileField>]
    let mutable boardFaulted = false

    let writeAndFlush (file: FileStream) (bytes: byte[]) =
        task {
            do! file.WriteAsync(ReadOnlyMemory bytes)
            do! file.FlushAsync()

            if strict then
                file.Flush true
        }

    let openBoard () =
        let file = Storage.openRegular boardPath FileAccess.ReadWrite true

        try
            File.SetUnixFileMode(file.SafeFileHandle, enum<UnixFileMode> 0o600)
            file
        with _ ->
            file.Dispose()
            reraise ()

    do
        if recoverBoard && (UnixFileStatus.entry boardPath |> Option.isSome) then
            use file = openBoard ()
            let posts, committed, seq = Journal.scanBoard boardPath file path

            if committed <> file.Length then
                file.SetLength committed

            board <- posts
            boardSeq <- seq
            file.Flush strict

    let closeIfIdle () =
        if users = 0 then
            draining |> Option.iter (fun ready -> ready.TrySetResult() |> ignore)

        if disposed && users = 0 then
            serial.Dispose()
            boardSerial.Dispose()

            try
                try
                    historyStream |> Option.iter _.Dispose()
                finally
                    (lease :> IDisposable).Dispose()
            finally
                closed.SetResult()

    let check () =
        ObjectDisposedException.ThrowIf(disposed || draining.IsSome, typeof<SessionWriter>)

    let submit (lane: SemaphoreSlim) (work: unit -> Task<'a>) =
        task {
            Sync.withLock gate (fun () ->
                check ()
                users <- users + 1)

            try
                do! lane.WaitAsync()

                try
                    if lane = serial && faulted then
                        raise (IOException "Reopen session after a failed append.")

                    return! work ()
                finally
                    lane.Release() |> ignore
            finally
                Sync.withLock gate (fun () ->
                    users <- users - 1
                    closeIfIdle ())
        }

    // Only boardSerial spans persistence and publication. A reader (including
    // a registering child) sees the new row only inside the publication callback.
    let appendBoard (write: FileStream -> ReadOnlyMemory<byte> -> ValueTask) record =
        backgroundTask {
            do! Task.Yield()

            if boardFaulted then
                raise (IOException "Reopen session after a failed board append.")

            let bytes = Journal.boardLine record

            try
                use file = openBoard ()
                do! write file (ReadOnlyMemory bytes)
                do! file.FlushAsync()

                if strict then
                    file.Flush true

                    if boardSeq = 0L then
                        UnixFileStatus.syncDirectory dir
            with ex ->
                boardFaulted <- true
                Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
        }

    member internal _.LastBoardSeq = Sync.withLock gate (fun () -> boardSeq)

    member _.ReadBoard() =
        Sync.withLock gate (fun () ->
            check ()
            List.ofSeq board)

    member internal _.AppendBoardPostAsync(write, prepare, author, mentions, text, publish, ?authorId, ?mentionIds) =
        submit boardSerial (fun () ->
            task {
                let entry =
                    {
                        seq = boardSeq + 1L
                        ts = DateTimeOffset.UtcNow
                        rootSeq = prepare ()
                        author = author
                        authorId = authorId
                        mentions = mentions
                        mentionIds = defaultArg mentionIds []
                        text = text
                    }

                do! appendBoard write entry

                let commit () =
                    Sync.withLock gate (fun () ->
                        boardSeq <- entry.seq
                        Journal.retainPost board entry)

                    entry

                return publish commit
            })

    member this.AppendBoardPost(rootSeq, author, mentions, text) =
        this
            .AppendBoardPostAsync(
                Journal.writeBoard,
                (fun () -> rootSeq),
                author,
                mentions,
                text,
                (fun commit -> commit ())
            )
            .GetAwaiter()
            .GetResult()

    member _.Entries() =
        Sync.withLock gate (fun () -> List.ofSeq entries)

    member _.SessionDir = dir
    member internal _.HasPendingWrites = Sync.withLock gate (fun () -> users <> 0)
    member internal _.IsFaulted = faulted || boardFaulted
    member _.LastSeq = Volatile.Read(&lastSeq)
    member internal _.InitialRootSeq = initialRootSeq

    member internal this.Append(event: Event, publish) =
        let append () =
            task {
                for id in Journal.references event do
                    let path = Path.Combine(dir, "files", Storage.safeName id)

                    match UnixFileStatus.entry path with
                    | Some(0x8000, _, _) -> ()
                    | _ -> raise (InvalidDataException $"Missing session object '{id}'.")

                let entry = { seq = lastSeq + 1L; event = event }

                let rootSeq, projection =
                    match event with
                    | Event.Rewind target ->
                        let history = this.Entries()

                        if target <> 0L && not (History.isSettledCutpoint history target) then
                            invalidArg "event" "Unsettled cutpoint."

                        // Rebuild before committing history. A rewind can uncover posts
                        // that have already fallen out of the bounded in-memory window.
                        if boardSeq = 0L && (UnixFileStatus.entry boardPath |> Option.isNone) then
                            target, None
                        else
                            let path = Journal.rootPath history |> Array.takeWhile (fun seq -> seq <= target)
                            use file = Storage.openRegular boardPath FileAccess.Read false
                            let posts, committed, seq = Journal.scanBoard boardPath file path

                            if seq <> boardSeq || committed <> file.Length then
                                raise (IOException "Board changed during rewind.")

                            target, Some posts
                    | Event.Input _
                    | Event.Compaction _ ->
                        if not (History.repair (this.Entries())).IsEmpty then
                            raise (
                                InvalidDataException "Cannot append input or compaction before pending tool results."
                            )

                        entry.seq, None
                    | Event.ModelTurn _
                    | Event.ToolResult _ -> entry.seq, None

                let bytes = Journal.line entry

                try
                    match historyStream with
                    | Some stream -> do! writeAndFlush stream bytes
                    | None ->
                        use file = Storage.openRegular historyPath FileAccess.ReadWrite false
                        do! writeAndFlush file bytes

                with ex ->
                    faulted <- true
                    Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex

                publish entry rootSeq (fun () ->
                    Sync.withLock gate (fun () ->
                        entries.Add entry
                        projection |> Option.iter (fun posts -> board <- posts)
                        Volatile.Write(&lastSeq, entry.seq)))

                return entry
            }

        match event with
        | Event.Rewind _ ->
            submit serial (fun () ->
                task {
                    do! boardSerial.WaitAsync()

                    try
                        return! append ()
                    finally
                        boardSerial.Release() |> ignore
                })
        | Event.Input _
        | Event.ModelTurn _
        | Event.ToolResult _
        | Event.Compaction _ -> submit serial append

    member this.Append(event: Event) =
        this.Append(event, fun _ _ commit -> commit ())

    member _.WriteFileAtomic fileName (bytes: byte[]) =
        submit serial (fun () ->
            task {
                let files = Path.Combine(dir, "files")
                let path = Path.Combine(files, Storage.safeName fileName)
                let temp = Path.Combine(files, Path.GetRandomFileName())

                use file = UnixFileStatus.createPrivateFile temp

                let mutable published = false

                try
                    do! writeAndFlush file bytes
                    Storage.publishNew Storage.atFdcwd temp path
                    published <- true

                    if strict then
                        UnixFileStatus.syncDirectory files

                    return path
                finally
                    if not published then
                        UnixFileStatus.deleteTemp temp
            })

    member _.WriteMeta meta =
        Sync.withLock gate (fun () ->
            check ()

            if meta.id <> Path.GetFileName dir then
                invalidArg "meta" "Session ID mismatch."

            Journal.writeMeta dir strict (Journal.encodeMeta meta))

    member internal _.Drain() =
        Sync.withLock gate (fun () ->
            check ()
            let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            draining <- Some ready
            closeIfIdle ()
            ready.Task)

    member internal _.StageDelete(home, children) =
        Sync.withLock gate (fun () ->
            if disposed || draining.IsNone || users <> 0 then
                invalidOp "Deletion requires a drained writer."

            if not (UnixFileStatus.matchesEntry lease.Handle (Path.Combine(dir, "lock"))) then
                raise (IOException "Session lock changed during deletion.")

            Journal.stageDelete home dir children)

    interface IDisposable with
        member _.Dispose() =
            Sync.withLock gate (fun () ->
                if not disposed then
                    disposed <- true
                    closeIfIdle ())

    interface IAsyncDisposable with
        member this.DisposeAsync() =
            (this :> IDisposable).Dispose()
            ValueTask(closed.Task)

    static member private Initialize(dir, lease, role, strict, ?staging) =
        let source = defaultArg staging dir
        Config.ensurePrivateDir (Path.Combine(source, "files"))

        let stream =
            Storage.openRegular (Path.Combine(source, "history.jsonl")) FileAccess.ReadWrite staging.IsSome

        try
            let entries, committed, last = Journal.scan stream 0L

            if committed <> stream.Length then
                stream.SetLength committed

            stream.Position <- committed
            let history = ResizeArray<Entry>(entries)
            let mutable seq = last

            for event in History.repair entries do
                seq <- seq + 1L
                let entry = { seq = seq; event = event }
                stream.Write(Journal.line entry)
                history.Add entry

            stream.Flush strict

            if strict then
                UnixFileStatus.syncDirectory source

            let path = Journal.rootPath entries

            let path =
                if seq = last then
                    path
                else
                    Array.append path [| last + 1L .. seq |]

            let retained =
                if role = SessionRole.Root then
                    Some stream
                else
                    stream.Dispose()
                    None

            // A fresh stage has no board. The final path may still belong to a different writer.
            new SessionWriter(dir, lease, retained, history, path, strict, recoverBoard = staging.IsNone)
        with _ ->
            stream.Dispose()
            reraise ()

    static member Create(home, meta: SessionMeta, ?strictFsync) =
        let bytes = Journal.encodeMeta meta
        let strict = defaultArg strictFsync false

        Storage.protect (fun () ->
            let dir = Journal.sessionDir home meta.id
            Config.ensurePrivateDir home
            Config.ensurePrivateDir (Path.Combine(home, "sessions"))
            let staging = Journal.createStage dir

            try
                let lease =
                    UnixFileStatus.openLock (Path.Combine(staging, "lock")) UnixFileStatus.StoreLockMode.Exclusive true

                let writer =
                    try
                        Journal.writeMeta staging strict bytes
                        SessionWriter.Initialize(dir, lease, meta.role, strict, staging = staging)
                    with _ ->
                        (lease :> IDisposable).Dispose()
                        reraise ()

                try
                    Storage.publishDirectory staging dir
                    writer
                with _ ->
                    (writer :> IDisposable).Dispose()
                    reraise ()
            with _ ->
                if Directory.Exists staging then
                    Directory.Delete(staging, true)

                reraise ())

    static member internal OpenExistingOrThrow(home, sessionId, ?strictFsync, ?expectedRole) =
        let dir, lease, meta = Journal.lockExisting home sessionId

        try
            match expectedRole with
            | Some role when role <> meta.role ->
                match role with
                | SessionRole.Root -> raise (InvalidDataException "Expected a root session.")
                | SessionRole.Child -> raise (InvalidDataException "Expected a child session.")
            | Some _
            | None -> ()

            SessionWriter.Initialize(dir, lease, meta.role, defaultArg strictFsync false), meta
        with _ ->
            (lease :> IDisposable).Dispose()
            reraise ()

    static member OpenExisting(home, sessionId, ?strictFsync, ?expectedRole) =
        Storage.protect (fun () ->
            SessionWriter.OpenExistingOrThrow(
                home,
                sessionId,
                ?strictFsync = strictFsync,
                ?expectedRole = expectedRole
            ))
