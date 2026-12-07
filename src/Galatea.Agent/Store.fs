namespace Galatea.Agent

open System
open System.IO
open System.Threading
open System.Collections.Generic
open Microsoft.Data.Sqlite
open Galatea.UnixFileStatus
open StoreSchema
open StoreSql
open StoreSessions
open StoreMessages
open StoreTasks
open StoreRecovery

type internal ReviewMount =
    {
        reader: SessionId
        workspace: Workspace
        tree: WorktreeRecord
        readerGroup: GroupId option
        ownerGroup: GroupId option
        ownerParent: SessionId option
    }

type internal AttachedObservation =
    {
        head: MessageId option
        todos: TodoItem list option
    }

type internal SessionObservationMetadata =
    {
        session: Session
        lastActivityAt: DateTimeOffset
        unfinishedTasks: ActiveTaskRecord list
        todos: TodoItem list option
        previewId: MessageId option
        queuedIds: MessageId list
    }

type internal SessionObservationMessages =
    {
        preview: (MessageId * Part list option) option
        extendsCachedHead: bool
        suffix: Message list
        queued: Message list
    }

type internal SessionStaging(sessions: string) =
    static let marker = ".galatea-root-transaction"
    static let stagingParent sessions = Path.Combine(sessions, ".staging")
    let parent = stagingParent sessions
    let path = Path.Combine(parent, newId ())
    let mutable owned = Some path

    do
        Directory.CreateDirectory(parent, enum<UnixFileMode> 0o700) |> ignore

        if not (isNull (DirectoryInfo(parent).LinkTarget)) then
            raise (IOException "Root staging directory is a symbolic link.")

        createPrivateDirectory path
        use ownership = File.Create(Path.Combine(path, marker))
        ownership.Flush true

    member _.Path = path

    member this.CopyForkFiles(source, messages, ?cancellation: CancellationToken) =
        let cancellation = defaultArg cancellation CancellationToken.None

        let copy (origin, target) =
            cancellation.ThrowIfCancellationRequested()
            File.Copy(origin, target)
            use copied = File.OpenHandle(target)
            RandomAccess.FlushToDisk copied

        copyForkFiles copy source path (forkFiles messages)
        this.Flush()

    member _.Flush() =
        let rec syncTree folder =
            for child in Directory.EnumerateDirectories folder do
                syncTree child

            syncDirectory folder

        syncTree path

    member _.Move(target) =
        Directory.Move(path, target)
        owned <- Some target
        syncDirectory sessions

    member _.Committed() =
        let target = owned.Value
        owned <- None
        // The row and receipt are durable. Startup can retry marker removal without delaying the wake.
        try
            File.Delete(Path.Combine(target, marker))
        with
        | :? IOException
        | :? UnauthorizedAccessException as failure ->
            System.Diagnostics.Trace.TraceWarning(
                $"Could not clear root ownership marker in '{target}': {failure.Message}"
            )

    static member Recover(sessions, exists) =
        let parent = stagingParent sessions

        if Directory.Exists parent && isNull (DirectoryInfo(parent).LinkTarget) then
            for abandoned in Directory.EnumerateDirectories parent do
                Directory.Delete(abandoned, true)

        for folder in Directory.EnumerateDirectories sessions do
            let name = Path.GetFileName folder
            let ownership = Path.Combine(folder, marker)

            if
                folder <> parent
                && isNull (DirectoryInfo(folder).LinkTarget)
                && File.Exists ownership
                && isNull (FileInfo(ownership).LinkTarget)
            then
                if exists (SessionId name) then
                    File.Delete ownership
                else
                    Directory.Delete(folder, true)

    interface IDisposable with
        member _.Dispose() =
            owned |> Option.iter (fun folder -> Directory.Delete(folder, true))

/// Shared persistent storage for Sessions, messages, and tasks.
type Store
    private
    (
        directory: string,
        writeConnection: SqliteConnection,
        readConnection: SqliteConnection,
        observationConnection: SqliteConnection,
        held: Microsoft.Win32.SafeHandles.SafeFileHandle,
        cancellation: CancellationToken
    ) =
    let writeGate = Lock()
    let cleanupGate = Lock()
    let readGate = Lock()
    let observationGate = Lock()
    let historyGate = Lock()
    let historyShutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation
    let mutable historyClosed = false
    let historyAdmissions = new CountdownEvent(1)
    let historySlots = new SemaphoreSlim(2, 2)
    let mutable activeHistoryQueries = 0
    let mutable queuedHistoryReaders = 0

    static let connect directory mode =
        new SqliteConnection(
            SqliteConnectionStringBuilder(
                DataSource = Path.Combine(directory, "galatea.sqlite"),
                Mode = mode,
                Pooling = false,
                DefaultTimeout = 10
            )
                .ToString()
        )

    static let initializeConnection (connection: SqliteConnection) =
        connection.CreateCollation(
            "listing_ordinal",
            Comparison<string>(fun left right -> String.CompareOrdinal(left, right))
        )

        connection.CreateFunction(
            "workspace_overlaps",
            Func<string | null, string, bool>(fun directory path ->
                match directory with
                | Null -> false
                | NonNull directory -> StoreWorktrees.overlaps directory path),
            true
        )

        connection.CreateFunction(
            "listing_directory",
            Func<string, string | null, bool>(fun target path ->
                match path with
                | Null -> false
                | NonNull path -> Galatea.HostPaths.samePath target path)
        )

        let contains (needle: string) =
            function
            | Null -> false
            | NonNull(text: string) -> text.Contains(needle, StringComparison.OrdinalIgnoreCase)

        connection.CreateFunction(
            "listing_contains",
            Func<string | null, string, bool>(fun value needle -> contains needle value),
            true
        )

        connection.CreateFunction(
            "listing_search",
            Func<string, string, string | null, string | null, string | null, string, bool>
                (fun needle id title selector directory preview ->
                    id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || contains needle title
                    || contains needle selector
                    || contains needle directory
                    || (StoreJson.readParts preview |> Part.previewText)
                        .Contains(needle, StringComparison.OrdinalIgnoreCase)),
            true
        )

    static let openReader directory =
        let connection = connect directory SqliteOpenMode.ReadOnly

        try
            connection.Open()
            initializeConnection connection
            use pragmas = connection.CreateCommand()

            pragmas.CommandText <-
                "PRAGMA busy_timeout = 10000; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON; PRAGMA query_only = ON;"

            pragmas.ExecuteNonQuery() |> ignore
            connection
        with _ ->
            connection.Dispose()
            reraise ()

    static let isEmptyDatabase transaction =
        let found =
            query transaction "PRAGMA user_version" [] (fun row -> row.GetInt64 0)
            |> List.exactlyOne

        if found = 0L then
            if
                not
                    (query transaction "SELECT 1 FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' LIMIT 1" [] ignore)
                        .IsEmpty
            then
                raise (InvalidDataException "Unversioned database contains user objects. No data was changed.")

            true
        elif found = schemaVersion then
            false
        else
            raise (
                InvalidDataException
                    $"Store schema version %d{found} does not match this build (%d{schemaVersion}). No data was changed."
            )

    static let tableColumns transaction =
        query
            transaction
            """SELECT t.name, t.type, t.strict, c.name, c.type, c.pk, c."notnull"
               FROM pragma_table_list t JOIN pragma_table_xinfo(t.name) c
               WHERE t.schema='main' AND t.name NOT GLOB 'sqlite_*' AND t.type IN ('table','virtual')"""
            []
            (fun row ->
                row.GetString 0,
                row.GetString 1,
                row.GetInt32 2,
                row.GetString 3,
                row.GetString 4,
                row.GetInt32 5,
                row.GetInt32 6)
        |> Set.ofList

    static let schemaObjects transaction =
        // Automatic UNIQUE and primary-key indexes have no DDL in sqlite_schema.
        query
            transaction
            """SELECT lower(name), type, sql FROM sqlite_schema WHERE type <> 'index' AND sql IS NOT NULL
               UNION ALL
               SELECT lower(s.name), 'index',
                      json_array(s.sql, json_group_array(json_array(x.name, x.coll, x.desc) ORDER BY x.seqno))
               FROM sqlite_schema s JOIN pragma_index_xinfo(s.name) x
               WHERE s.type='index' AND x.key=1 GROUP BY s.name"""
            []
            (fun row -> row.GetString 0, (row.GetString 1, row.GetString 2))
        |> List.groupBy fst
        |> List.map (fun (name, rows) -> name, List.map snd rows)
        |> Map.ofList

    static let foreignKeys transaction =
        query
            transaction
            """SELECT t.name, f."table", f.on_delete,
                      json_group_array(json_array(f."from", f."to") ORDER BY f.seq)
               FROM pragma_table_list t JOIN pragma_foreign_key_list(t.name) f
               WHERE t.schema='main' AND t.type='table' GROUP BY t.name, f.id"""
            []
            (fun row -> row.GetString 0, row.GetString 1, row.GetString 2, row.GetString 3)
        |> Set.ofList

    static let requiredSchema =
        lazy
            (use reference = new SqliteConnection("Data Source=:memory:;Pooling=False")
             reference.Open()
             use tx = reference.BeginTransaction()
             execute tx schema [] |> ignore
             let baseline = schemaObjects tx
             execute tx auxiliaryIndexes [] |> ignore

             let indexes =
                 schemaObjects tx
                 |> Map.toList
                 |> List.choose (function
                     | name, [ ("index", sql) ] -> Some(name, sql, baseline.ContainsKey name)
                     | _ -> None)

             tableColumns tx, indexes, foreignKeys tx)

    static let deletedSessionDirectories transaction =
        query
            transaction
            "SELECT c.id, s.id IS NOT NULL FROM session_cleanup c LEFT JOIN sessions s ON s.id=c.id ORDER BY c.id;"
            []
            (fun row ->
                let id = row.GetString 0

                if not (validSessionId id) || row.GetBoolean 1 then
                    raise (InvalidDataException "Invalid queued Session directory cleanup.")

                id)

    static let validateExisting transaction =
        let requiredColumns, indexes, requiredForeignKeys = requiredSchema.Value
        let objects = schemaObjects transaction

        for name, sql, required in indexes do
            match objects.TryFind name with
            | Some [ ("index", definition) ] when definition = sql -> ()
            | None when not required -> ()
            | _ -> raise (InvalidDataException $"Missing or incompatible v{schemaVersion} index '{name}'.")

        if not (Set.isSubset requiredColumns (tableColumns transaction)) then
            raise (
                InvalidDataException $"The database is missing a required v{schemaVersion} table or column definition."
            )

        if foreignKeys transaction <> requiredForeignKeys then
            raise (InvalidDataException $"The database has incompatible v{schemaVersion} foreign key definitions.")

        if
            query transaction "PRAGMA integrity_check(1)" [] (fun r -> r.GetString 0)
            <> [ "ok" ]
        then
            raise (InvalidDataException "The store failed SQLite integrity validation.")

        if not (query transaction "SELECT 1 FROM pragma_foreign_key_check LIMIT 1" [] ignore).IsEmpty then
            raise (InvalidDataException "The store contains an invalid foreign key.")

        deletedSessionDirectories transaction |> ignore

        let scan sql decode =
            use command = new SqliteCommand(sql, transaction.Connection, transaction)
            use rows = command.ExecuteReader()

            while rows.Read() do
                decode rows

        scan $"SELECT {sessionColumns}, last_activity_at, needs_recovery FROM sessions" (fun rows ->
            let session = readSession rows
            ofUnix (rows.GetInt64 sessionColumnCount) |> ignore

            if rows.GetBoolean(sessionColumnCount + 1) then
                recoveryPlan transaction session (fun _ _ -> ())

            if session.parent.IsSome && (not session.closed || session.autoClose) then
                if not session.closed then
                    queuedIn transaction session.id |> ignore

                unreportedHead transaction session.id |> ignore)

        scan $"SELECT {taskColumns} FROM tasks WHERE done=0" (readActiveTask >> ignore)
        scan "SELECT id FROM groups" (fun row -> GroupRows.get transaction (GroupId(row.GetString 0)) |> ignore)
        GroupRows.wakes transaction "1" [] |> ignore
        scan StoreWorktrees.select (StoreWorktrees.read >> ignore)

        let incompatible =
            query
                transaction
                """SELECT 1 FROM sessions c WHERE c.parent_id IS NOT NULL
                   AND NOT EXISTS (SELECT 1 FROM sessions p WHERE p.id=c.parent_id AND p.parent_id IS NULL)
                   UNION ALL
                   SELECT 1 FROM group_members m WHERE NOT EXISTS
                       (SELECT 1 FROM sessions s WHERE s.id=m.session_id AND s.parent_id IS NULL)
                   LIMIT 1"""
                []
                ignore

        if not incompatible.IsEmpty then
            raise (InvalidDataException "This store contains invalid Root Session lineage or Group membership.")

    static let inspectDatabase source mode action =
        use connection =
            new SqliteConnection(
                SqliteConnectionStringBuilder(DataSource = source, Mode = mode, Pooling = false).ToString()
            )

        connection.Open()
        use tx = connection.BeginTransaction(deferred = true)
        action tx

    static let preflight directory allowEmpty =
        let database = Path.Combine(directory, "galatea.sqlite")
        let immutable = Uri(Path.GetFullPath database).AbsoluteUri + "?immutable=1"

        let validate tx =
            if isEmptyDatabase tx then
                if not allowEmpty then
                    raise (InvalidDataException "An empty database is not a Galatea backup.")
            else
                validateExisting tx

        let wal = File.Exists(database + "-wal")
        let journal = File.Exists(database + "-journal")

        if not (wal || journal) then
            inspectDatabase immutable SqliteOpenMode.ReadOnly validate
        elif
            not journal
            && File.Exists(database + "-shm")
            && inspectDatabase immutable SqliteOpenMode.ReadOnly (fun tx ->
                query tx "PRAGMA user_version" [] (fun row -> row.GetInt64 0) = [ schemaVersion ])
        then
            // A live writer owns the WAL. Read its committed snapshot under SQLite locks.
            inspectDatabase database SqliteOpenMode.ReadOnly validate
        else
            // Even mode=ro may create shared memory or need journal recovery. Keep those writes private.
            let temporary = Directory.CreateTempSubdirectory("galatea-preflight-")

            try
                let copy = Path.Combine(temporary.FullName, "galatea.sqlite")
                File.Copy(database, copy)

                for suffix in [ "-wal"; "-journal" ] do
                    if File.Exists(database + suffix) then
                        File.Copy(database + suffix, copy + suffix)

                inspectDatabase copy SqliteOpenMode.ReadWrite validate
            finally
                temporary.Delete true

    static let requireRegularFile path label =
        match pathStatus path with
        | Some entry when int entry.mode &&& 0xf000 = 0x8000 -> ()
        | Some _ -> raise (IOException $"Expected a regular {label} file without links.")
        | None -> raise (FileNotFoundException $"Missing {label} file.")

    static let checkMigrationSidecar database suffix =
        match pathStatus (database + suffix) with
        | None -> false
        | Some entry when int entry.mode &&& 0xf000 = 0x8000 -> true
        | Some _ -> raise (IOException $"Expected a regular galatea.sqlite{suffix} file without links.")

    static let inspectReadOnlyLocked directory action =
        let database = Path.Combine(directory, "galatea.sqlite")
        requireRegularFile database "galatea.sqlite"

        let wal = checkMigrationSidecar database "-wal"
        let journal = checkMigrationSidecar database "-journal"

        if not (wal || journal) then
            let immutable = Uri(Path.GetFullPath database).AbsoluteUri + "?immutable=1"
            inspectDatabase immutable SqliteOpenMode.ReadOnly action
        else
            // Keep WAL/journal recovery in a private temp directory so inspection never writes to the store.
            let temporary = Directory.CreateTempSubdirectory("galatea-preflight-")

            try
                let copy = Path.Combine(temporary.FullName, "galatea.sqlite")
                File.Copy(database, copy)

                if wal then
                    File.Copy(database + "-wal", copy + "-wal")

                if journal then
                    File.Copy(database + "-journal", copy + "-journal")

                inspectDatabase copy SqliteOpenMode.ReadWrite action
            finally
                temporary.Delete true

    static let withExclusiveStoreLock directory dryRun action =
        let fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath directory)

        match pathStatus fullDirectory with
        | None -> Error "There is no galatea.sqlite store to migrate."
        | Some entry when int entry.mode &&& 0xf000 <> 0x4000 ->
            Error "The store directory must be a regular directory without links."
        | Some _ ->
            if not (Galatea.HostPaths.hasDatabase fullDirectory) then
                Error "There is no galatea.sqlite store to migrate."
            else
                requireRegularFile (Path.Combine(fullDirectory, "galatea.sqlite")) "galatea.sqlite"

                if dryRun then
                    let flags = openFlags ()
                    let fd = openat (-1, fullDirectory, flags.openDirectory ||| flags.noFollow)

                    if fd < 0 then
                        failIo "open store directory" (System.Runtime.InteropServices.Marshal.GetLastPInvokeError())

                    use root = new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true)

                    withDescriptor root (fun dirFd ->
                        use held = tryLock dirFd "store.lock" StoreLockMode.Exclusive |> Option.toObj
                        let result = action fullDirectory

                        if isNull held then
                            use appeared = tryOpenAt dirFd "store.lock" "store.lock" |> Option.toObj

                            if not (isNull appeared) then
                                raise (IOException "The store opened while inspecting it.")

                        result)
                else
                    let lockPath = Path.Combine(fullDirectory, "store.lock")
                    use _held = openLock lockPath StoreLockMode.Exclusive false
                    action fullDirectory

    let transact gate (connection: SqliteConnection) deferred (body: SqliteTransaction -> 'T) =
        Galatea.Sync.withLock gate (fun () ->
            use transaction = connection.BeginTransaction(deferred = deferred)
            let result = body transaction
            transaction.Commit()
            result)

    let read body =
        transact readGate readConnection true body

    let write body =
        transact writeGate writeConnection false body

    let writeResult (body: SqliteTransaction -> Result<'T, string>) =
        Galatea.Sync.withLock writeGate (fun () ->
            use transaction = writeConnection.BeginTransaction(deferred = false)
            let result = body transaction

            if Result.isOk result then
                transaction.Commit()

            result)

    let withTransientReader admit refused action =
        let closed, admitted =
            Galatea.Sync.withLock historyGate (fun () ->
                if historyClosed then
                    true, None
                else
                    let lease = admit ()
                    lease |> Option.iter (fun _ -> historyAdmissions.AddCount())
                    false, lease)

        match admitted with
        | None -> refused closed
        | Some lease ->
            try
                action lease
            finally
                historyAdmissions.Signal() |> ignore

    let readTransient action =
        withTransientReader (fun () -> Some()) (fun _ -> raise (ObjectDisposedException(nameof Store))) (fun () ->
            use connection = openReader directory
            action connection)

    let hasQueuedIn transaction (SessionId id) requiringStep =
        query
            transaction
            """SELECT 1 FROM messages WHERE session_id = @session AND queued = 1
               AND (@requiringStep = 0 OR kind <> 'system') LIMIT 1;"""
            [ "@session", box id; "@requiringStep", box requiringStep ]
            ignore
        |> List.isEmpty
        |> not


    let deliverChildReport tx childId now allowClosedAutoClose =
        match sessionIn tx childId with
        | Some child when
            (not child.closed || (allowClosedAutoClose && child.autoClose))
            && child.parent.IsSome
            ->
            match unreportedHead tx childId with
            | Some head ->
                ChildReport.parts head.body
                |> Option.bind (fun parts ->
                    markChildReported tx childId head.id

                    parentForReport tx child
                    |> Option.map (fun parent ->
                        queueMessage tx parent.id 1L None None (childReport childId parts) now |> ignore
                        parent.id))
            | None -> None
        | _ -> None

    let validateBinding tx (current: Session) (next: Settings) =
        let next = sessionSettings current.parent next

        if
            next.workspace <> current.settings.workspace
            && (current.parent.IsSome
                || (Workspace.worktreeRef current.settings.workspace).IsSome
                || (Workspace.worktreeRef next.workspace).IsSome)
        then
            Error "Child Sessions and managed worktrees are bound to their original workspace."
        elif next.workspace <> current.settings.workspace then
            StoreWorktrees.checkDirectory tx next.workspace |> Result.map (fun () -> next)
        else
            Ok next

    let borrowerError = "Cannot reclaim a worktree while an open Session mounts it."

    let checkReclaimAccess tx excluded borrowerError (row: WorktreeRecord) =
        if
            row.ownerSession
            |> Option.bind (sessionIn tx)
            |> Option.exists (fun owner -> not owner.closed)
        then
            Error "Cannot reclaim a worktree while its owner Session is open."
        elif StoreWorktrees.hasOpenWorktreeBorrowers tx row.id excluded then
            Error borrowerError
        else
            Ok row

    let reviewMount tx (reader: Session) id =
        StoreWorktrees.get tx id
        |> Option.map (fun tree ->
            {
                reader = reader.id
                workspace = reader.settings.workspace
                tree = tree
                readerGroup = GroupRows.groupOf tx reader.id
                ownerGroup = tree.ownerSession |> Option.bind (GroupRows.groupOf tx)
                ownerParent = tree.ownerSession |> Option.bind (sessionIn tx) |> Option.bind _.parent
            })

        |> Option.filter (fun mount ->
            mount.tree.ownerSession = Some reader.id
            || (reader.settings.workspace <> Workspace.None
                && not (Workspace.isBlindReview reader.settings.workspace)
                && (mount.ownerParent = Some reader.id
                    || (mount.readerGroup.IsSome && mount.readerGroup = mount.ownerGroup))))

    let summaryColumns =
        $"%s{sessionColumns}, last_activity_at, %s{previewColumn}, "
        + todoColumn "sessions.head_id"

    let listDetails tx ids =
        let rows =
            query
                tx
                ("SELECT "
                 + summaryColumns
                 + ", (SELECT group_id FROM group_members WHERE session_id=sessions.id) FROM sessions"
                 + " WHERE id IN (SELECT value FROM json_each(@ids))")
                [ "@parts", box inputPartsPath; "@ids", box (StoreJson.strings ids) ]
                (fun r -> readSummaryRow r, text r (sessionColumnCount + 3) |> Option.map GroupId)

        let tasks =
            unfinishedTasksBySession tx (rows |> List.map (fun (row, _) -> row.session.id))

        let ids =
            rows
            |> List.choose (fun (row, _) -> Workspace.worktreeRef row.session.settings.workspace |> Option.map _.id)
            |> List.distinct

        let trees =
            if ids.IsEmpty then
                Map.empty
            else
                query
                    tx
                    (StoreWorktrees.select + " WHERE id IN (SELECT value FROM json_each(@ids))")
                    [ "@ids", box (StoreJson.strings ids) ]
                    StoreWorktrees.read
                |> List.map (fun tree -> tree.id, tree)
                |> Map.ofList

        rows
        |> List.map (fun (row, group) ->
            { row with
                unfinishedTasks = defaultArg (tasks.TryFind row.session.id) []
            },
            group,
            Workspace.worktreeRef row.session.settings.workspace
            |> Option.bind (fun wt -> trees.TryFind wt.id))

    member internal _.ReviewMount(reader, id) =
        read (fun tx -> sessionIn tx reader |> Option.bind (fun session -> reviewMount tx session id))

    member internal _.ConnectionHandles =
        [|
            writeConnection.Handle
            readConnection.Handle
            observationConnection.Handle
        |]

    member internal _.ReadTransaction action = read action

    member internal _.Write action = write action

    member internal _.WriteTransaction action = writeResult action

    member _.GetWorktree(id: string) =
        read (fun tx -> StoreWorktrees.get tx id)

    member _.ListWorktrees() =
        read (fun tx -> query tx (StoreWorktrees.select + " ORDER BY created_at,id") [] StoreWorktrees.read)

    member internal _.HasPendingChildWork(id) =
        read (fun tx ->
            hasQueuedIn tx id true
            || hasUnfinishedIn tx id
            // A background task commits its outcome before it queues the notification.
            || hasUnreportedBackgroundTask tx id)

    member _.DeliverChildReport(childId: SessionId, now: DateTimeOffset) =
        write (fun tx -> deliverChildReport tx childId now false)

    member internal _.DeliverChildReport(childId, now, allowClosedAutoClose, sealFailure) =
        write (fun tx ->
            let parent = deliverChildReport tx childId now allowClosedAutoClose

            let notice =
                sealFailure
                |> Option.bind (fun reason ->
                    sessionIn tx childId
                    |> Option.map (fun child ->
                        let body = MessageBody.Notice("Worktree seal failed: " + reason)

                        let stored =
                            appendAfter tx childId child.head [ body, None, now ] |> List.exactlyOne

                        markChildReported tx childId stored.message.id
                        stored))

            parent, notice)

    member _.WorktreePage(after: (int64 * string) option, take: int) =
        read (fun tx ->
            let where, parameters =
                match after with
                | Some(at, id) ->
                    " WHERE updated_at < @at OR (updated_at = @at AND id > @id)", [ "@at", box at; "@id", box id ]
                | None -> "", []

            query
                tx
                (StoreWorktrees.select + where + " ORDER BY updated_at DESC,id LIMIT @take")
                (("@take", box take) :: parameters)
                StoreWorktrees.read)

    member internal _.OwnedWorktrees(ids: SessionId list) =
        let owners = ids |> List.map (fun (SessionId id) -> id)

        read (fun tx ->
            query
                tx
                (StoreWorktrees.select
                 + " WHERE owner_session_id IN (SELECT value FROM json_each(@owners)) ORDER BY id")
                [ "@owners", box (StoreJson.strings owners) ]
                StoreWorktrees.read)

    member _.RegisterWorktree(wt, owner, now) =
        writeResult (fun tx -> StoreWorktrees.register tx wt owner now)

    member _.ActiveWorktreeCount() = read StoreWorktrees.activeCount

    member _.ReserveWorktree(wt: WorktreeRef, now) =
        writeResult (fun tx ->
            let overlaps =
                query
                    tx
                    """SELECT 1 FROM sessions WHERE closed=0 AND workspace_access='read_write'
                       AND workspace_overlaps(workspace_path,@path) LIMIT 1"""
                    [ "@path", box wt.path ]
                    ignore

            if overlaps.IsEmpty then
                StoreWorktrees.register tx wt None now
            else
                Error "A writable directory overlaps the managed worktree.")

    member _.ActivateWorktree(id, now) =
        writeResult (fun tx -> StoreWorktrees.change tx id WorktreeState.Creating WorktreeState.Active None now)

    member _.SealWorktree(id, diffSummary, now) =
        writeResult (fun tx ->
            match StoreWorktrees.get tx id with
            | Some row when
                row.state <> WorktreeState.ReclaimPending
                && row.state <> WorktreeState.Reclaimed
                ->
                StoreWorktrees.change tx id row.state WorktreeState.Sealed diffSummary now
            | _ -> Error "The worktree is unavailable for sealing.")

    member _.TryBeginAutoReclaimWorktree(id, now) =
        writeResult (fun tx ->
            match StoreWorktrees.get tx id with
            | Some row when
                row.state = WorktreeState.Sealed
                && (checkReclaimAccess tx Set.empty borrowerError row |> Result.isOk)
                ->
                StoreWorktrees.change tx id row.state WorktreeState.ReclaimPending None now
                |> Result.map (fun () -> true)
            | _ -> Ok false)

    member internal _.WorktreeForApply(id, reclaim) =
        read (fun tx ->
            match StoreWorktrees.get tx id with
            | Some row when row.state = WorktreeState.Sealed ->
                if reclaim then
                    checkReclaimAccess tx Set.empty borrowerError row
                else
                    Ok row
            | _ -> Error "A sealed managed worktree is required.")

    member internal _.BeginWorktreeReclaim(id, now, excludeSessions, borrowerError) =
        writeResult (fun tx ->
            match StoreWorktrees.get tx id with
            | None -> Error "The worktree is unavailable."
            | Some row when row.state = WorktreeState.Reclaimed -> Error "The worktree has already been reclaimed."
            | Some row when
                row.ownerSession.IsSome
                && (row.state = WorktreeState.Creating || row.state = WorktreeState.Active)
                ->
                Error "Cannot reclaim an active worktree. Close its Session first."
            | Some row ->
                checkReclaimAccess tx excludeSessions borrowerError row
                |> Result.bind (fun row ->
                    StoreWorktrees.change tx id row.state WorktreeState.ReclaimPending None now
                    |> Result.map (fun () -> row)))

    member this.BeginWorktreeReclaim(id, now) =
        this.BeginWorktreeReclaim(id, now, Set.empty, borrowerError)

    member _.RestoreSealedWorktree(id: string, now: DateTimeOffset) =
        writeResult (fun tx ->
            match StoreWorktrees.get tx id with
            | Some row ->
                StoreWorktrees.change tx id WorktreeState.ReclaimPending WorktreeState.Sealed row.diffSummary now
            | None -> Error "The worktree is unavailable.")

    member _.MarkWorktreeReclaimed(id, now) =
        writeResult (fun tx ->
            StoreWorktrees.change tx id WorktreeState.ReclaimPending WorktreeState.Reclaimed None now)

    member _.OpenWorktreeBorrowerCount(id) =
        read (fun tx -> StoreWorktrees.openWorktreeBorrowerCount tx id)

    member _.HasOpenWorktreeBorrowers(id, ?excludeSessions) =
        read (fun tx -> StoreWorktrees.hasOpenWorktreeBorrowers tx id (defaultArg excludeSessions Set.empty))

    member _.MarkUnclaimedWorktreeForReclaim(id, now) =
        writeResult (fun tx ->
            match StoreWorktrees.get tx id with
            | Some wt when
                wt.ownerSession.IsNone
                && wt.state <> WorktreeState.Reclaimed
                && not (StoreWorktrees.hasOpenWorktreeBorrowers tx id Set.empty)
                ->
                StoreWorktrees.change tx id wt.state WorktreeState.ReclaimPending None now
            | _ -> Error "An unclaimed worktree with no open borrowers is required.")

    member _.RemoveReclaimedWorktree(id) =
        write (fun tx -> StoreWorktrees.removeUnowned tx id)

    member internal _.ActiveHistoryQueries = Volatile.Read(&activeHistoryQueries)

    member internal _.QueuedHistoryReaders = Volatile.Read(&queuedHistoryReaders)

    member internal _.QueryHistory(current: Session, sql, maxChars, cancellation: CancellationToken) =
        let clock = Diagnostics.Stopwatch.StartNew()

        withTransientReader
            (fun () ->
                let source =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellation, historyShutdown.Token)

                source.CancelAfter HistoryQuery.deadline
                Some source)
            (fun _ -> Error "Store is closed.")
            (fun source ->
                use timeout = source

                let interrupted () =
                    timeout.IsCancellationRequested || clock.Elapsed >= HistoryQuery.deadline

                try
                    let acquired =
                        Interlocked.Increment(&queuedHistoryReaders) |> ignore

                        try
                            historySlots.Wait(max TimeSpan.Zero (HistoryQuery.deadline - clock.Elapsed), timeout.Token)
                        finally
                            Interlocked.Decrement(&queuedHistoryReaders) |> ignore

                    if acquired then
                        try
                            if interrupted () then
                                Error "History query interrupted."
                            else
                                HistoryQuery.run
                                    (Path.Combine(directory, "galatea.sqlite"))
                                    current
                                    sql
                                    maxChars
                                    timeout.Token
                                    interrupted
                                    &activeHistoryQueries
                        finally
                            historySlots.Release() |> ignore
                    else
                        Error "History query interrupted."
                with :? OperationCanceledException when timeout.IsCancellationRequested ->
                    Error "History query interrupted.")

    member _.Directory = directory

    member _.SessionDirectory(SessionId id) = Path.Combine(directory, "sessions", id)

    /// Reads deletion intents from a private backup snapshot. SQLite may replay its journal here.
    static member internal DeletedSessionDirectories(directory: string) =
        inspectDatabase (Path.Combine(directory, "galatea.sqlite")) SqliteOpenMode.ReadWrite (fun tx ->
            if query tx "PRAGMA user_version" [] (fun row -> row.GetInt64 0) = [ schemaVersion ] then
                deletedSessionDirectories tx |> Set.ofList
            else
                Set.empty)

    /// Checks a copied database without initializing or upgrading it.
    static member Validate(directory: string) = preflight directory false

    /// Offline workspace path migration under the exclusive store lock.
    /// Lets the caller prepare workspace files and roll them back if committing the plan fails.
    static member internal MigrateWorkspace
        (
            directory: string,
            oldDirectory: string,
            newDirectory: string,
            dryRun: bool,
            migrateFiles: StoreMigrationPlan -> (unit -> Result<unit, string>) -> Result<'T, string>,
            ?cwd: string
        ) : Result<StoreMigrationPlan * 'T, string> =
        try
            let baseDir = defaultArg cwd (Directory.GetCurrentDirectory())

            match StoreMigration.resolveDirectories baseDir oldDirectory newDirectory with
            | Error reason -> Error reason
            | Ok(resolvedOld, resolvedNew) ->
                withExclusiveStoreLock directory dryRun (fun storeDir ->
                    let planned =
                        inspectReadOnlyLocked storeDir (fun tx ->
                            if isEmptyDatabase tx then
                                raise (InvalidDataException "An empty database cannot be migrated.")
                            else
                                validateExisting tx
                                StoreMigration.plan tx resolvedOld resolvedNew)

                    match planned with
                    | Error reason -> Error reason
                    | Ok plan ->
                        if not dryRun && not plan.sessions.IsEmpty then
                            checkMigrationSidecar (Path.Combine(storeDir, "galatea.sqlite")) "-shm"
                            |> ignore

                        let commit () =
                            if dryRun || plan.sessions.IsEmpty then
                                Ok()
                            else
                                checkMigrationSidecar (Path.Combine(storeDir, "galatea.sqlite")) "-shm"
                                |> ignore

                                use connection = connect storeDir SqliteOpenMode.ReadWrite
                                connection.Open()
                                use pragmas = connection.CreateCommand()

                                pragmas.CommandText <-
                                    "PRAGMA busy_timeout = 10000; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;"

                                pragmas.ExecuteNonQuery() |> ignore
                                use tx = connection.BeginTransaction(deferred = false)

                                if isEmptyDatabase tx then
                                    raise (InvalidDataException "An empty database cannot be migrated.")

                                match StoreMigration.apply tx plan with
                                | Error reason -> Error reason
                                | Ok() ->
                                    tx.Commit()
                                    Ok()

                        migrateFiles plan commit |> Result.map (fun files -> plan, files))
        with
        | :? InvalidDataException
        | :? System.Text.Json.JsonException
        | :? SqliteException
        | :? UnauthorizedAccessException
        | :? IOException
        | :? ArgumentException
        | :? NotSupportedException as failure -> Error failure.Message

    static member internal MigrateWorkspace
        (directory: string, oldDirectory: string, newDirectory: string, dryRun: bool, ?cwd: string)
        : Result<StoreMigrationPlan, string> =
        Store.MigrateWorkspace(directory, oldDirectory, newDirectory, dryRun, (fun _ commit -> commit ()), ?cwd = cwd)
        |> Result.map fst

    /// Opens a store directory, creating it and its schema when absent.
    /// The store holds its directory lock until disposal.
    static member Open(directory: string, ?cancellation: CancellationToken) =
        let cancellation = defaultArg cancellation CancellationToken.None
        cancellation.ThrowIfCancellationRequested()

        if Galatea.HostPaths.hasDatabase directory then
            preflight directory true

        Directory.CreateDirectory directory |> ignore

        let lockPath = Path.Combine(Path.GetFullPath directory, "store.lock")

        let held = openLock lockPath StoreLockMode.Shared false

        let writeConnection = connect directory SqliteOpenMode.ReadWriteCreate

        try
            writeConnection.Open()
            initializeConnection writeConnection

            do
                use transaction = writeConnection.BeginTransaction(deferred = false)

                let empty = isEmptyDatabase transaction

                if empty then
                    execute transaction (schema + $"PRAGMA user_version = %d{schemaVersion};") []
                    |> ignore

                execute transaction auxiliaryIndexes [] |> ignore

                if not empty then
                    validateExisting transaction

                transaction.Commit()

            use pragmas = writeConnection.CreateCommand()

            pragmas.CommandText <-
                "PRAGMA busy_timeout = 10000; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;"

            pragmas.ExecuteNonQuery() |> ignore
            Directory.CreateDirectory(Path.Combine(directory, "sessions")) |> ignore

            let readConnection = openReader directory

            try
                let observationConnection = openReader directory

                try
                    new Store(directory, writeConnection, readConnection, observationConnection, held, cancellation)
                with _ ->
                    observationConnection.Dispose()
                    reraise ()
            with _ ->
                readConnection.Dispose()
                reraise ()
        with _ ->
            try
                writeConnection.Dispose()
            finally
                held.Dispose()

            reraise ()

    /// Creates a Session. A child shares its parent's root; a missing parent is refused. A caller-chosen `id`
    /// names files, so it must be a plain, unused file name.
    member this.CreateSession
        (
            settings: Settings,
            lineage: SessionLineage,
            title: string option,
            now: DateTimeOffset,
            ?id: SessionId,
            ?budget: int64,
            ?activatedTools: Set<string>
        ) =
        this.WriteTransaction(fun transaction ->
            let inherited =
                match lineage with
                | SessionLineage.Child _ -> Set.empty
                | SessionLineage.Root _ -> Set.intersect settings.tools (defaultArg activatedTools Set.empty)

            createSession transaction settings lineage title now id budget false inherited)

    member internal _.StageSession() =
        new SessionStaging(Path.Combine(directory, "sessions"))

    member internal this.RecoverSessionDirectories() =
        SessionStaging.Recover(Path.Combine(directory, "sessions"), fun id -> read (fun tx -> (sessionIn tx id).IsSome))

    member internal this.CreateRootInput
        (settings, id, selector, title, budget, now, stage: SessionStaging, body, client, attached)
        =
        writeResult (fun tx ->
            createSession tx settings (SessionLineage.Root(Some selector)) title now (Some id) budget false Set.empty
            |> Result.map (fun session ->
                let stored =
                    if attached then
                        let stored = insertMessage tx id None 0L (Some client) None body now
                        setHead tx id stored.message (needsRecovery body)
                        stored
                    else
                        queueMessage tx id 1L (Some client) None body now

                stage.Move(this.SessionDirectory id)
                session, stored))
        |> Result.map (fun result ->
            stage.Committed()
            result)

    member internal this.CreateRootFork
        (settings: Settings, id, selector, title, activated, now, stage: SessionStaging, messages)
        =

        writeResult (fun tx ->
            createSession
                tx
                settings
                (SessionLineage.Root(Some selector))
                title
                now
                (Some id)
                None
                false
                (Set.intersect settings.tools activated)
            |> Result.map (fun session ->
                appendAfter tx id None (forkBodies messages) |> ignore
                stage.Move(this.SessionDirectory id)
                session))
        |> Result.map (fun session ->
            stage.Committed()
            session)

    member this.ActivateTools(id: SessionId, names: string list) =
        this.WriteTransaction(fun tx ->
            match sessionIn tx id with
            | Some current when not current.closed && current.parent.IsNone ->
                let activated = Set.union current.activatedTools (Set.ofList names)

                if activated <> current.activatedTools then
                    let (SessionId sid) = id

                    execute
                        tx
                        "UPDATE sessions SET activated_tools=@tools WHERE id=@id;"
                        [ "@id", box sid; "@tools", box (StoreJson.strings (Set.toList activated)) ]
                    |> ignore

                Ok activated
            | _ -> Error "Tool activation requires an open root Session.")

    member internal this.WithChildFork(parent, origin, context, cancellation, commit) =
        match context with
        | SpawnContext.Fresh -> commit None
        | SpawnContext.Fork ->
            let branch =
                read (fun tx ->
                    match sessionIn tx parent with
                    | None -> Error "The parent Session does not exist."
                    | Some _ when not (isOnBranch tx parent None true origin) ->
                        Error "The calling turn is no longer active."
                    | Some _ -> Ok(pathIn tx parent (Some origin) true false))

            branch
            |> Result.bind (fun messages ->
                use stage = this.StageSession()
                stage.CopyForkFiles(this.SessionDirectory parent, messages, cancellation)
                commit (Some(stage, messages)))

    member internal this.CommitChildSession
        (
            settings: Settings,
            parent,
            origin,
            prompt,
            autoClose,
            now,
            fork: (SessionStaging * Message list) option,
            childId,
            ?reviewedMount
        ) =

        writeResult (fun tx ->
            let mountAllowed owner =
                match reviewedMount, settings.workspace with
                | Some reviewed, Workspace.Worktree(wt, WorkspaceAccess.ReadOnly) ->
                    wt = reviewed.tree.reference && reviewMount tx owner wt.id = Some reviewed
                | Some _, _ -> false
                | None, _ -> true

            match sessionIn tx parent with
            | None -> Error "The parent Session does not exist."
            | Some owner when not (mountAllowed owner) -> Error "The requested worktree is unavailable."
            | Some _ when not (isOnBranch tx parent None true origin) -> Error "The calling turn is no longer active."
            | Some _ ->
                createSession
                    tx
                    settings
                    (SessionLineage.Child(parent, origin))
                    None
                    now
                    (Some childId)
                    None
                    autoClose
                    Set.empty
                |> Result.map (fun child ->
                    fork
                    |> Option.iter (fun (stage, messages) ->
                        appendChildFork tx childId messages
                        stage.Move(this.SessionDirectory childId))

                    queueFromAgent tx child.id origin parent prompt now |> ignore
                    (sessionIn tx child.id).Value))
        |> Result.map (fun child ->
            fork |> Option.iter (fun (stage, _) -> stage.Committed())
            child)

    member _.Session(id) =
        read (fun transaction -> sessionIn transaction id)

    member internal _.ChargingSessions(id) =
        read (fun transaction ->
            sessionIn transaction id
            |> Option.map (fun current ->
                let root =
                    if current.root = current.id then
                        current
                    else
                        sessionIn transaction current.root
                        |> Option.defaultWith (fun () ->
                            raise (InvalidDataException "Missing charging Root Session."))

                current, root))

    member _.Sessions() = read sessionsIn

    member _.OpenRootSessions() =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns} FROM sessions INDEXED BY sessions_open_roots WHERE closed = 0 AND parent_id IS NULL ORDER BY created_at;"
                []
                readSession)

    member _.RecoveryCandidates() =
        read (fun transaction ->
            query transaction $"SELECT %s{sessionColumns} FROM sessions WHERE needs_recovery = 1;" [] readSession)

    member _.DirectChildren(SessionId parent) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns} FROM sessions WHERE parent_id = @parent ORDER BY created_at;"
                [ "@parent", box parent ]
                readSession)

    member this.Descendants(id) = this.DirectChildren id

    member internal _.SetTitle(SessionId id, title: string option) =
        write (fun transaction ->
            execute
                transaction
                "UPDATE sessions SET title=@title WHERE id=@id"
                [ "@title", optional title; "@id", box id ]
                =
                1)

    member internal _.SetBudget(SessionId id, budget: int64 option) =
        write (fun transaction ->
            query
                transaction
                "UPDATE sessions SET budget=@budget WHERE id=@id RETURNING root_id"
                [ "@budget", optional budget; "@id", box id ]
                (fun row -> SessionId(row.GetString 0))
            |> List.tryHead)

    member internal _.AddSpend(SessionId id, usage) =
        write (fun transaction ->
            let targets =
                query
                    transaction
                    """SELECT id, spent FROM sessions
                       WHERE id = @id OR id = (SELECT root_id FROM sessions WHERE id = @id);"""
                    [ "@id", box id ]
                    (fun reader -> reader.GetString 0, StoreJson.decodeUsage (reader.GetString 1))

            for target, spent in targets do
                execute
                    transaction
                    "UPDATE sessions SET spent = @spent WHERE id = @id;"
                    [
                        "@id", box target
                        "@spent", box (StoreJson.encodeUsage (Usage.add spent usage))
                    ]
                |> ignore)

    member internal _.Bind(SessionId id as session, change: Settings -> Settings) =
        writeResult (fun transaction ->
            match sessionIn transaction session with
            | None -> Error "The Session does not exist."
            | Some current when current.closed -> Error "The Session is closed."
            | Some current ->
                change current.settings
                |> validateBinding transaction current
                |> Result.bind (fun next ->
                    if
                        next.workspace <> current.settings.workspace
                        && (unfinishedTasksIn transaction session
                            |> List.exists (fun task ->
                                match task.state with
                                | ActiveTaskState.WaitingForPermission _
                                | ActiveTaskState.Approved -> true
                                | _ -> false))
                    then
                        Error "Resolve the open permission prompts before changing the working directory."
                    else
                        execute
                            transaction
                            "UPDATE sessions SET settings=@settings, worktree_id=@worktree, workspace_path=@directory, workspace_access=@access WHERE id=@id;"
                            (workspaceParameters next.workspace
                             @ [ "@settings", box (StoreJson.encodeSettings next); "@id", box id ])
                        |> ignore

                        Ok()))

    member internal _.CloseSessions(sessions, now, ?rewind) =
        write (fun transaction ->
            for session in sessions do
                closeSession transaction session now

            let owners =
                match rewind with
                | Some(session, head, detached, abandonedChildren) ->
                    for SessionId child in abandonedChildren do
                        execute
                            transaction
                            "UPDATE sessions SET parent_reported_id=head_id WHERE id=@id"
                            [ "@id", box child ]
                        |> ignore

                    moveHead transaction session head detached
                    session :: sessions
                | None -> sessions

            for sid in owners do
                GroupRows.cancelWhere transaction "session_id=@session" [ GroupRows.session sid ])

    /// Points the Session at an earlier message and can detach queued reports without deleting them.
    member internal _.MoveHead(session, head: MessageId option, ?detachQueued: MessageId list) =
        write (fun transaction -> moveHead transaction session head (defaultArg detachQueued []))

    /// Appends a message after the current head and moves the head to it.
    member _.Append(session, body: MessageBody, now: DateTimeOffset) =
        write (fun transaction ->
            let current =
                sessionIn transaction session
                |> Option.defaultWith (fun () -> invalidArg (nameof session) "The Session does not exist.")

            appendAfter transaction session current.head [ body, None, now ]
            |> List.exactlyOne)

    member internal _.AppendTurnResults(session, replies, now, ?cancelled, ?notice, ?completed, ?groupYield) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get

            for id in defaultArg cancelled [] do
                setTaskState transaction id (TaskState.Done Outcome.Cancelled) now

            for id, outcome in defaultArg completed [] do
                let taskOutcome =
                    match outcome with
                    | Outcome.Returned [ Part.TodoList items ] ->
                        Outcome.Returned [ Part.Text(TodoItem.confirmation items) ]
                    | _ -> outcome

                setTaskState transaction id (TaskState.Done taskOutcome) now

            let bodies =
                [
                    for call, reply in replies do
                        MessageBody.Result(call, reply), None, now
                    for reason in Option.toList notice do
                        MessageBody.Notice reason, None, now
                ]

            groupYield |> Option.iter (GroupRows.completeWake transaction)

            appendAfter transaction session current.head bodies)

    member internal _.AppendSummary(session, parent, summary, trailing: Message list, now) =
        write (fun transaction ->
            let copies =
                trailing
                |> List.map (fun message ->
                    let origin =
                        match message.body with
                        | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _) ->
                            let (MessageId messageId) = message.id

                            query
                                transaction
                                "SELECT origin_id FROM messages WHERE id = @id;"
                                [ "@id", box messageId ]
                                (fun reader -> text reader 0)
                            |> List.tryPick id
                            |> Option.map MessageId
                        | _ -> None

                    message.body, origin, now)

            appendAfter transaction session parent ((MessageBody.Summary summary, None, now) :: copies))

    member internal _.QueueFromAgent(child, origin, parent, prompt, now) =
        write (fun transaction -> queueFromAgent transaction child origin parent prompt now)

    member internal _.AgentInputs(SessionId id) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{storedMessageColumns}, origin_id FROM messages WHERE session_id = @session AND client_id IS NULL AND kind = 'peer' ORDER BY seq;"
                [ "@session", box id ]
                (fun reader -> readStoredMessage reader, text reader 7 |> Option.map MessageId))

    /// Stores input for the next step boundary and returns its receipt.
    member _.Queue(session, body: MessageBody, now: DateTimeOffset, ?client: ClientRequest) =
        writeResult (fun transaction ->
            match client with
            | None -> Ok(queueMessage transaction session 1L None None body now)
            | Some request ->
                match replayReceipt transaction session request with
                | Ok(Some existing) -> Ok existing
                | Error reason -> Error reason
                | Ok None ->
                    let (SessionId id) = session

                    let full =
                        query
                            transaction
                            """SELECT count(*) FROM
                               (SELECT 1 FROM messages WHERE session_id = @session AND queued = 1
                                AND client_id IS NOT NULL LIMIT 64);"""
                            [ "@session", box id ]
                            (fun reader -> reader.GetInt64 0 = 64L)
                        |> List.exactlyOne

                    if full then
                        Error "Too many queued inputs for this Session; wait for the current turn or interrupt it."
                    else
                        Ok(queueMessage transaction session 1L client None body now))

    member internal _.QueueWhenIdle(SessionId id as session, body, now, client: ClientRequest, binding, budget, busy) =
        writeResult (fun transaction ->
            match replayReceipt transaction session client with
            | Ok(Some existing) -> Ok(existing, None)
            | Error reason -> Error reason
            | Ok None ->
                match sessionIn transaction session with
                | None -> Error "The Session does not exist."
                | Some current when current.closed -> Error "The Session is closed."
                | Some _ when
                    busy
                    || hasQueuedIn transaction session false
                    || hasUnfinishedIn transaction session
                    ->
                    Error "The Session is busy."
                | Some current ->
                    let settings =
                        match binding with
                        | None -> Ok current.settings
                        | Some change -> change current.settings |> Result.bind (validateBinding transaction current)

                    settings
                    |> Result.map (fun next ->
                        if next <> current.settings || budget <> None then
                            execute
                                transaction
                                "UPDATE sessions SET settings=@settings, worktree_id=@worktree, workspace_path=@directory, workspace_access=@access, budget=coalesce(@budget,budget) WHERE id=@id;"
                                (workspaceParameters next.workspace
                                 @ [
                                     "@settings", box (StoreJson.encodeSettings next)
                                     "@budget", optional budget
                                     "@id", box id
                                 ])
                            |> ignore

                        let stored =
                            match body with
                            | MessageBody.Input(Source.User, _) ->
                                let stored =
                                    insertMessage transaction session current.head 0L (Some client) None body now

                                setHead transaction session stored.message (needsRecovery body)
                                stored
                            | _ -> queueMessage transaction session 1L (Some client) None body now

                        stored, Some(current, next)))

    /// The message a client request identity produced, with its sequence and content digest.
    member _.Received(session, clientId: string) =
        read (fun transaction -> byClientId transaction session clientId)

    member internal _.ReplayReceipt(session, request) =
        read (fun transaction -> replayReceipt transaction session request)

    /// Attaches queued input after the head in arrival order and returns it.
    member _.AttachQueued(session) =
        write (fun tx -> attachQueued tx session)

    member internal _.HasQueued(id, ?requiringStep: bool) =
        read (fun transaction -> hasQueuedIn transaction id (defaultArg requiringStep false))

    /// Reads at most limit original attached rows, newest first, including ancestors behind a Summary.
    member internal _.RecentBranch(SessionId session, MessageId head, limit: int) =
        read (fun transaction ->
            query
                transaction
                """WITH RECURSIVE recent(id, parent_id, depth) AS (
                       SELECT id, parent_id, 0 FROM messages WHERE id = @head AND session_id = @session AND queued = 0
                       UNION ALL
                       SELECT m.id, m.parent_id, r.depth + 1 FROM recent r JOIN messages m ON m.id = r.parent_id
                       WHERE r.depth + 1 < @limit AND m.session_id = @session AND m.queued = 0
                   )
                   SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                   FROM recent r JOIN messages m ON m.id = r.id ORDER BY r.depth;"""
                [ "@head", box head; "@session", box session; "@limit", box limit ]
                readMessage)

    member internal _.ActiveBranch(id: SessionId) =
        read (fun transaction -> activeBranchIn transaction id)

    /// Whether an attached message is on the Session's active head-to-root path.
    member _.IsOnBranch(SessionId session, MessageId message) : bool =
        read (fun transaction -> isOnBranch transaction (SessionId session) None true (MessageId message))

    /// Reads one visible record and, when requested, the results of its specific call.
    member _.ReadRecord(SessionId sid as session, MessageId id, ?callId: string) =
        read (fun transaction ->
            let parameters = ("@message", box id) :: branchParameters session None true true

            query
                transaction
                (branch
                 + $" SELECT %s{storedMessageColumns} FROM messages WHERE id = @message AND session_id = @session
                      AND (queued = 1 OR EXISTS (SELECT 1 FROM branch WHERE id = @message));")
                parameters
                readStoredMessage
            |> List.tryHead
            |> Option.map (fun stored ->
                let outcome =
                    match callId, stored.message.body with
                    | Some call, MessageBody.Assistant _ ->
                        query
                            transaction
                            (branch
                             + """ SELECT m.body FROM branch b JOIN messages m ON m.id = b.id
                                   WHERE b.depth < (SELECT depth FROM branch WHERE id = @message)
                                     AND b.depth > COALESCE((SELECT MAX(depth) FROM branch
                                         WHERE kind = 'assistant' AND depth < (SELECT depth FROM branch WHERE id = @message)), -1)
                                     AND b.kind = 'result' AND json_extract(m.body, @resultCall) = @call
                                   ORDER BY b.depth DESC LIMIT 1;""")
                            ([ "@call", box call; "@resultCall", box StorePath.resultCallId ] @ parameters)
                            (fun reader -> StoreJson.decodeBody (reader.GetString 0))
                        |> List.tryPick (function
                            | MessageBody.Result(_, TaskReply.Finished outcome) -> Some outcome
                            | MessageBody.Result(_, TaskReply.Started(TaskId task, _)) ->
                                query
                                    transaction
                                    "SELECT state FROM tasks WHERE id = @task AND session_id = @session AND done = 1;"
                                    [ "@task", box task; "@session", box sid ]
                                    (fun reader -> StoreJson.decodeTaskState (reader.GetString 0))
                                |> List.tryPick (function
                                    | TaskState.Done outcome -> Some outcome
                                    | _ -> None)
                            | _ -> None)
                    | _ -> None

                stored, outcome))

    /// The latest arrival sequence, or zero before the first message.
    member _.LatestSequence(id) =
        read (fun transaction -> latestSequenceIn transaction id)

    /// Unfinished tasks and the current arrival sequence from one snapshot.
    member _.ObserveUnfinishedTasks(id) =
        read (fun transaction -> unfinishedTasksIn transaction id, latestSequenceIn transaction id)

    /// Every message of a Session with its sequence, attached or queued, in arrival order.
    member _.Log(id) =
        read (fun transaction -> logIn transaction id)

    /// The Session, its message log, and its tasks from one committed snapshot.
    member _.Observe(id: SessionId) : (Session * StoredMessage list * TaskRecord list) option =
        read (fun transaction ->
            sessionIn transaction id
            |> Option.map (fun session -> session, logIn transaction id, tasksIn transaction id))

    member internal _.ReadConversation(id, after, position, around, pageSize, select, project, ?issuedCursor) =
        let page transaction =
            let issued = defaultArg issuedCursor false

            let changed =
                Error "Conversation path changed; refresh the Session before reading history."

            match sessionIn transaction id with
            | None -> Error "Session is unavailable."
            | Some session when
                position
                |> Option.exists (validPosition transaction session after issued >> not)
                ->
                changed
            | Some session ->
                let afterOnTip =
                    if after = 0L then
                        Some false
                    elif issued && position |> Option.exists _.afterOnTip then
                        Some true
                    else
                        let tip = position |> Option.map _.tip |> Option.defaultValue session.head
                        visibleAfter transaction id after tip session.head

                match afterOnTip with
                | None -> changed
                | Some attached ->
                    conversationWindow transaction session after position attached around pageSize select
                    |> Result.map (fun window ->
                        project window (pageTasks transaction id) (inlineToolFacts transaction))

        match select with
        | None -> read page
        | Some _ ->
            withTransientReader
                (fun () -> if historySlots.Wait 0 then Some() else None)
                (fun closed ->
                    if closed then
                        Error "Store is closed."
                    else
                        Error "Conversation search is busy. Retry when an active history read completes.")
                (fun () ->
                    try
                        use connection = openReader directory
                        use transaction = connection.BeginTransaction(deferred = true)
                        let result = page transaction
                        transaction.Commit()
                        result
                    finally
                        historySlots.Release() |> ignore)

    member internal _.RewindInputs(SessionId id as session, head) =
        read (fun transaction ->
            if not (validHead transaction session head) then
                Error invalidHead
            else
                let kept =
                    query
                        transaction
                        (branch + " SELECT id FROM branch;")
                        (branchParameters session head true false)
                        (fun reader -> MessageId(reader.GetString 0))

                let detached =
                    query
                        transaction
                        "SELECT id FROM messages WHERE session_id = @id AND queued = 1 ORDER BY seq;"
                        [ "@id", box id ]
                        (fun reader -> MessageId(reader.GetString 0))

                Ok(kept, detached))

    member internal _.TodosAt(head: MessageId option) =
        if head.IsNone then
            None
        else
            read (fun transaction -> todosAtIn transaction head)

    member internal _.ReadSessionObservation(SessionId id as sessionId, cached: AttachedObservation option) =
        read (fun transaction ->
            query
                transaction
                $"SELECT %s{sessionColumns}, last_activity_at, %s{previewIdColumn} FROM sessions WHERE id = @id;"
                [ "@id", box id ]
                (fun reader ->
                    readSession reader,
                    ofUnix (reader.GetInt64 sessionColumnCount),
                    text reader (sessionColumnCount + 1) |> Option.map MessageId)
            |> List.tryHead
            |> Option.map (fun (session, lastActivity, previewId) ->
                let sameHead = cached |> Option.filter (fun entry -> entry.head = session.head)

                {
                    session = session
                    lastActivityAt = lastActivity
                    unfinishedTasks = unfinishedTasksIn transaction sessionId
                    todos =
                        match sameHead with
                        | Some entry -> entry.todos
                        | None -> todosAtIn transaction session.head
                    previewId = previewId
                    queuedIds = queuedIdsIn transaction sessionId
                }))

    /// Follow the captured head and message IDs on a reader independent of scheduling reads.
    member internal _.ReadObservationMessages
        (snapshot: SessionObservationMetadata, cached: AttachedObservation option, cachedPreview, missingQueued)
        =
        transact observationGate observationConnection true (fun transaction ->
            let current = snapshot.session
            let cachedHead = cached |> Option.bind _.head
            let suffix = attachedSuffixIn transaction current.id current.head cachedHead

            let extendsCachedHead =
                cached.IsSome
                && (current.head = cachedHead
                    || (match suffix with
                        | { body = MessageBody.Summary _ } :: _
                        | [] -> false
                        | first :: _ -> first.parent = cachedHead))

            let queued =
                match missingQueued with
                | [] -> []
                | ids ->
                    let (SessionId sid) = current.id
                    let keys = ids |> List.map (fun (MessageId key) -> key)

                    query
                        transaction
                        """SELECT m.id,m.session_id,m.parent_id,m.created_at,m.body
                           FROM json_each(@ids) AS keys JOIN messages m ON m.id=keys.value
                           WHERE m.session_id=@session ORDER BY keys.key"""
                        [ "@ids", box (StoreJson.strings keys); "@session", box sid ]
                        readMessage

            if
                (current.head <> cachedHead && current.head.IsSome && suffix.IsEmpty)
                || queued.Length <> List.length missingQueued
            then
                None
            else
                let preview =
                    match snapshot.previewId, cachedPreview with
                    | None, _ -> Some None
                    | Some id, Some(cachedId, _) when id = cachedId -> Some cachedPreview
                    | Some id, _ ->
                        let readParts =
                            List.tryPick (fun (message: Message) ->
                                match message.body with
                                | MessageBody.Input(_, parts) when message.id = id -> Some parts
                                | _ -> None)

                        match readParts queued |> Option.orElseWith (fun () -> readParts suffix) with
                        | Some parts -> Some(Some(id, Some parts))
                        | None -> previewPartsIn transaction id |> Option.map (fun parts -> Some(id, parts))

                preview
                |> Option.map (fun parts ->
                    {
                        preview = parts
                        extendsCachedHead = extendsCachedHead
                        suffix = suffix
                        queued = queued
                    }))

    /// A root precedes its children. The inclusive cursor names the first row still to emit.
    member internal _.StatusSessions(root: string, firstSession: string, firstTask: string option, size: int) =
        read (fun tx ->
            let sessions =
                query
                    tx
                    ($"SELECT {sessionColumns},last_activity_at,"
                     + """EXISTS(SELECT 1 FROM tasks WHERE session_id=sessions.id AND done=0),
                          (SELECT id FROM tasks WHERE session_id=sessions.id AND done=0
                              AND (state=@answer OR json_type(state,'$.WaitingForPermission') IS NOT NULL) LIMIT 1)
                          FROM sessions WHERE closed=0 AND (root_id, CASE WHEN parent_id IS NULL THEN '' ELSE id END) >= (@root,@child)
                          ORDER BY root_id, CASE WHEN parent_id IS NULL THEN '' ELSE id END LIMIT @limit""")
                    [
                        "@root", box root
                        "@child", box (if root = firstSession then "" else firstSession)
                        // One lookahead plus room for a resumed Session whose remaining tasks have settled.
                        "@limit", box (size + 2)
                        "@answer", box (StoreJson.encodeTaskState (TaskState.Active ActiveTaskState.WaitingForAnswer))
                    ]
                    (fun r ->
                        readSession r,
                        r.GetInt64 sessionColumnCount,
                        r.GetBoolean(sessionColumnCount + 1),
                        text r (sessionColumnCount + 2) |> Option.map TaskId)

            let rec collect remaining kept rows =
                match rows with
                | ((session: Session, _, active, _) as row) :: rest when remaining > 0 ->
                    let (SessionId id) = session.id
                    let resume = if id = firstSession then firstTask else None

                    let tasks =
                        if active then
                            query
                                tx
                                """SELECT id,name,state,started_at FROM tasks
                                   WHERE session_id=@id AND done=0 AND id>=@task ORDER BY id LIMIT @limit"""
                                [ "@id", box id; "@task", box (defaultArg resume ""); "@limit", box remaining ]
                                (fun r ->
                                    r.GetString 0,
                                    r.GetString 1,
                                    StoreJson.decodeActiveTaskState (r.GetString 2),
                                    integer r 3 |> Option.map ofUnix)
                        else
                            []

                    if tasks.IsEmpty && resume.IsSome then
                        collect remaining kept rest
                    else
                        collect (remaining - max 1 tasks.Length) ((row, tasks) :: kept) rest
                | _ -> List.rev kept

            collect (size + 1) [] sessions)

    member internal _.LatestStandaloneRoot(matchesDirectory, cancellation: CancellationToken) =
        // The directory comparison can touch the filesystem. Its reader never holds the Store's shared read gate.
        cancellation.ThrowIfCancellationRequested()

        readTransient (fun connection ->
            use command = connection.CreateCommand()

            command.CommandText <-
                $"""SELECT id, {workspaceDirectory} FROM sessions
                   WHERE closed=0 AND parent_id IS NULL
                       AND NOT EXISTS(SELECT 1 FROM group_members WHERE session_id=sessions.id)
                   ORDER BY last_activity_at DESC, id"""

            use rows = command.ExecuteReader()
            let mutable selected = None

            while selected.IsNone && rows.Read() do
                cancellation.ThrowIfCancellationRequested()

                if text rows 1 |> Option.exists matchesDirectory then
                    selected <- Some(SessionId(rows.GetString 0))

            selected)

    member internal _.ListingPage
        (
            stepping: Set<SessionId>,
            includeClosed,
            accepts,
            sessionId: string option,
            directoryFilter: string option,
            search: string option,
            cursor: (int64 * int64 * string) option,
            size
        ) =
        read (fun tx ->
            let tasks =
                query
                    tx
                    ("SELECT session_id,id,state FROM tasks WHERE done=0"
                     + (if sessionId.IsSome then " AND session_id=@id" else ""))
                    [
                        match sessionId with
                        | Some id -> "@id", box id
                        | None -> ()
                    ]
                    (fun r ->
                        SessionId(r.GetString 0),
                        (TaskId(r.GetString 1), StoreJson.decodeActiveTaskState (r.GetString 2)))
                |> List.groupBy fst
                |> List.map (fun (id, rows) -> id, List.map snd rows)
                |> Map.ofList

            let active =
                Set.union stepping (Set.ofSeq tasks.Keys)
                |> Seq.choose (fun (SessionId key as id) ->
                    if sessionId |> Option.exists ((<>) key) then
                        None
                    else
                        match
                            SessionState.fromTasks false (stepping.Contains id) (defaultArg (tasks.TryFind id) [])
                        with
                        | SessionState.WaitingForUser _ -> Some(0L, key)
                        | SessionState.Running -> Some(1L, key)
                        | _ -> None)
                |> Seq.toList

            // SQLite orders supplementary characters after the BMP. Only stores containing such IDs need the ordinal collation.
            let ordinal =
                (cursor
                 |> Option.exists (fun (_, _, key: string) -> key |> Seq.exists Char.IsSurrogate))
                || not (query tx "SELECT 1 FROM sessions WHERE id GLOB '*[𐀀-􏿿]*' LIMIT 1" [] ignore).IsEmpty

            let order = if ordinal then "id COLLATE listing_ordinal" else "id"

            let selected = ResizeArray<string>()

            for priority, state in
                [
                    0L, SessionState.WaitingForUser []
                    1L, SessionState.Running
                    2L, SessionState.Idle
                ] do
                let closedValues =
                    [
                        if accepts state then
                            0
                        if priority = 2L && includeClosed && accepts SessionState.Closed then
                            1
                    ]

                let ids =
                    active
                    |> List.choose (fun (p, id) -> if p = priority || priority = 2L then Some id else None)

                if
                    selected.Count <= size
                    && not closedValues.IsEmpty
                    && (priority = 2L || not ids.IsEmpty)
                    && (cursor |> Option.forall (fun (p, _, _) -> priority >= p))
                then
                    let boundary = cursor |> Option.filter (fun (p, _, _) -> p = priority)

                    let seek =
                        match boundary with
                        | None -> [ "" ]
                        | Some _ ->
                            [
                                " AND last_activity_at=@at AND sessions." + order + ">@last"
                                " AND last_activity_at<@at"
                            ]

                    let streams =
                        [
                            for closed in closedValues do
                                for suffix in seek do
                                    let conditions =
                                        [
                                            $"closed={closed}"
                                            if sessionId.IsSome then
                                                "sessions.id=@id"
                                            if closed = 0 && not ids.IsEmpty then
                                                if priority = 2L then
                                                    "id NOT IN (SELECT value FROM json_each(@active))"
                                                else
                                                    "sessions.id=candidate.value"
                                            if directoryFilter.IsSome then
                                                $"listing_directory(@directory,{workspaceDirectory})"
                                            if search.IsSome then
                                                $"listing_search(@search,sessions.id,title,selector,{workspaceDirectory},coalesce({previewColumn},'[]'))"
                                        ]

                                    let source =
                                        if priority = 2L then
                                            "sessions"
                                        else
                                            "json_each(@active) candidate CROSS JOIN sessions"

                                    yield
                                        "SELECT sessions.id AS id,last_activity_at FROM "
                                        + source
                                        + " WHERE "
                                        + String.concat " AND " conditions
                                        + suffix
                        ]

                    let sql =
                        String.concat " UNION ALL " streams
                        + " ORDER BY last_activity_at DESC,"
                        + order
                        + " LIMIT @limit"

                    let parameters =
                        [
                            "@limit", box (size + 1 - selected.Count)
                            if closedValues |> List.contains 0 && not ids.IsEmpty then
                                "@active", box (StoreJson.strings ids)
                            match boundary with
                            | Some(_, at, key) ->
                                "@at", box at
                                "@last", box key
                            | None -> ()
                            match sessionId with
                            | Some id -> "@id", box id
                            | None -> ()
                            match directoryFilter with
                            | Some path -> "@directory", box path
                            | None -> ()
                            match search with
                            | Some text ->
                                "@search", box text
                                "@parts", box inputPartsPath
                            | None -> ()
                        ]

                    selected.AddRange(query tx sql parameters (fun r -> r.GetString 0))

            let keys = List.ofSeq selected |> List.truncate size

            let details =
                if keys.IsEmpty then
                    Map.empty
                else
                    listDetails tx keys
                    |> List.map (fun ((row, _, _) as detail) -> row.session.id, detail)
                    |> Map.ofList

            keys |> List.map (fun id -> details[SessionId id]), selected.Count)

    member _.HasUnfinishedTasks() : bool =
        read (fun transaction ->
            query
                transaction
                """SELECT 1 FROM tasks t CROSS JOIN sessions s ON s.id = t.session_id
                   WHERE s.closed = 0 AND t.done = 0
                   LIMIT 1;"""
                []
                ignore
            |> List.isEmpty
            |> not)

    member internal _.UnfinishedTasks(session) =
        read (fun transaction -> unfinishedTasksIn transaction session)

    member internal _.Head(SessionId id) =
        read (fun transaction ->
            query
                transaction
                """SELECT m.id, m.session_id, m.parent_id, m.created_at, m.body
                   FROM sessions s JOIN messages m ON m.id = s.head_id
                   WHERE s.id = @id AND m.session_id = s.id AND m.queued = 0;"""
                [ "@id", box id ]
                readMessage
            |> List.tryHead)

    member internal _.PreviewInputs(SessionId id as session) =
        read (fun transaction ->
            sessionIn transaction session
            |> Option.map (fun current ->
                let queued =
                    query
                        transaction
                        $"SELECT %s{messageColumns} FROM messages WHERE session_id = @session AND queued > 0 ORDER BY seq;"
                        [ "@session", box id ]
                        readMessage

                current, queued))

    member internal _.PreviewHistory(current: Session) =
        // Archive scans should not make a caller holding the host gate wait for the store's shared reader.
        readTransient (fun reader ->
            use transaction = reader.BeginTransaction(deferred = true)

            let path = pathIn transaction current.id current.head false false

            let audit =
                query
                    transaction
                    (branch
                     + """ SELECT b.kind, b.id,
                                CASE WHEN b.kind = 'assistant' THEN json_extract(m.body, @assistantModel) END,
                                CASE WHEN b.kind = 'assistant' THEN json_extract(m.body, @assistantUsage) END
                           FROM branch b CROSS JOIN messages m ON m.id = b.id
                           WHERE b.kind IN ('summary', 'assistant') ORDER BY b.depth DESC;""")
                    ([
                        "@assistantModel", box StorePath.assistantModel
                        "@assistantUsage", box StorePath.assistantUsage
                     ]
                     @ branchParameters current.id current.head true false)
                    (fun row ->
                        if row.GetString 0 = "summary" then
                            CacheAuditEntry.Summary
                        else
                            CacheAuditEntry.Assistant(
                                MessageId(row.GetString 1),
                                row.GetString 2,
                                StoreJson.decodeUsage (row.GetString 3)
                            ))

            transaction.Commit()
            path, audit)

    member internal _.ActivePath(session) =
        read (fun transaction ->
            sessionIn transaction session
            |> Option.map (fun current -> current, pathIn transaction session current.head false false))

    /// The active path of a Session from its latest Summary to its head.
    member this.Path(session) =
        this.ActivePath(session) |> Option.map snd |> Option.defaultValue []

    member internal _.CreateTask(session, call, state, turn: MessageId) =
        write (fun transaction -> createTask transaction session turn call state)

    /// Moves a task to a new state, stamping start and finish times. Returns the previous state.
    member internal _.SetTaskState(id, state, now, ?facts) =
        write (fun transaction ->
            let previous = taskStateIn transaction id

            match previous with
            | Some(TaskState.Done _)
            | None -> ()
            | Some _ -> setTaskStateWithFacts transaction id state now facts

            previous)

    member internal _.Recover(session, plan, now) =
        write (fun transaction ->
            let current = sessionIn transaction session |> Option.get
            let recovery = recoveryPlan transaction current plan

            let messages = applyRecovery transaction current recovery now
            markClean transaction session
            List.map fst recovery.settle, messages)

    member internal _.TryMarkClean(SessionId id as session, plan: TaskRecord list -> Message list -> RecoveryPlan) =
        write (fun transaction ->
            let dirty =
                query
                    transaction
                    "SELECT 1 FROM sessions WHERE id = @id AND needs_recovery = 1;"
                    [ "@id", box id ]
                    ignore
                |> List.isEmpty
                |> not

            if dirty && not (hasUnfinishedIn transaction session) then
                if
                    activeRecoveryMessages transaction session |> plan [] |> isEmpty
                    && not (hasUnreportedBackgroundTask transaction session)
                then
                    markClean transaction session)

    member _.Task(TaskId id) =
        read (fun transaction ->
            query transaction $"SELECT %s{taskColumns} FROM tasks WHERE id = @id;" [ "@id", box id ] readTask
            |> List.tryHead)

    member _.Tasks(session) =
        read (fun transaction -> tasksIn transaction session)

    member internal _.InlineToolFacts(message, call) =
        read (fun transaction -> inlineToolFacts transaction message call)

    member internal _.DeleteRows(SessionId id, ?reclaimed: string list) =
        write (fun transaction ->
            let removed =
                query
                    transaction
                    "SELECT id FROM sessions WHERE parent_id = @id OR id = @id ORDER BY id = @id;"
                    [ "@id", box id ]
                    (fun reader -> reader.GetString 0)

            let json = StoreJson.strings removed

            execute
                transaction
                """DELETE FROM messages_fts WHERE rowid IN
                   (SELECT seq FROM messages WHERE session_id IN (SELECT value FROM json_each(@ids)));"""
                [ "@ids", box json ]
            |> ignore

            for table in [ "tasks"; "messages" ] do
                execute
                    transaction
                    $"DELETE FROM %s{table} WHERE session_id IN (SELECT value FROM json_each(@ids));"
                    [ "@ids", box json ]
                |> ignore

            for child in removed do
                execute transaction "DELETE FROM sessions WHERE id = @id;" [ "@id", box child ]
                |> ignore

            execute
                transaction
                "INSERT INTO session_cleanup(id) SELECT value FROM json_each(@ids);"
                [ "@ids", box json ]
            |> ignore

            for tree in defaultArg reclaimed [] do
                StoreWorktrees.removeUnowned transaction tree |> ignore

            List.rev removed |> List.map SessionId)

    member internal this.ReclaimDeletedDirectories() =
        // The Host owns directory reclamation. Serialize attempts while allowing other SQLite writes.
        Galatea.Sync.withLock cleanupGate (fun () ->
            for id in read deletedSessionDirectories do
                let path = this.SessionDirectory(SessionId id)

                let removed =
                    try
                        Directory.Delete(path, true)
                        true
                    with
                    | :? DirectoryNotFoundException when not (Directory.Exists path || File.Exists path) -> true
                    | :? IOException
                    | :? UnauthorizedAccessException as failure ->
                        System.Diagnostics.Trace.TraceWarning(
                            $"Could not reclaim Session directory '{path}': {failure.Message}"
                        )

                        false

                if removed then
                    write (fun tx -> execute tx "DELETE FROM session_cleanup WHERE id=@id;" [ "@id", box id ])
                    |> ignore)

    interface IDisposable with
        member _.Dispose() =
            let close =
                Galatea.Sync.withLock historyGate (fun () ->
                    if historyClosed then
                        false
                    else
                        historyClosed <- true
                        true)

            if close then
                historyShutdown.Cancel()
                // Readers close their connections and release their permits before leaving the drain.
                historyAdmissions.Signal() |> ignore
                historyAdmissions.Wait()
                historyAdmissions.Dispose()
                historySlots.Dispose()
                historyShutdown.Dispose()

                try
                    Galatea.Sync.withLock readGate readConnection.Dispose
                finally
                    try
                        try
                            Galatea.Sync.withLock observationGate observationConnection.Dispose
                        finally
                            Galatea.Sync.withLock writeGate writeConnection.Dispose
                    finally
                        held.Dispose()
