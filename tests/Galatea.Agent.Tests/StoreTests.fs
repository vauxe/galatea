module Galatea.Agent.StoreTests

open Galatea.Core
open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.TestSupport

let private recoverHost (store: Store, config: HostConfig) =
    StartupRecovery.run store (config.clock ()) ignore
    Host.Start(store, config)

let private now = DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero)

let private settings =
    ModelFixture.settings "m" [ "read"; "shell" ] PermissionMode.Default

let private temporaryDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-agent-" + Guid.NewGuid().ToString("N"))

let private cleanDirectory directory =
    SqliteConnection.ClearAllPools()

    if Directory.Exists directory then
        Directory.Delete(directory, true)

let private withDirectory (body: string -> unit) =
    let directory = temporaryDirectory ()

    try
        body directory
    finally
        cleanDirectory directory

let private withStore (body: string -> Store -> unit) () =
    withDirectory (fun directory ->
        use store = Store.Open directory
        body directory store)

let private withDirectoryTask (body: string -> Task<unit>) () =
    task {
        let directory = temporaryDirectory ()

        try
            return! body directory
        finally
            cleanDirectory directory
    }

let private withStoreTask (body: string -> Store -> Task<unit>) =
    withDirectoryTask (fun directory ->
        task {
            use store = Store.Open directory
            return! body directory store
        })

let private withSqlite directory (body: SqliteConnection -> unit) =
    let database = Path.Combine(directory, "galatea.sqlite")
    use connection = new SqliteConnection($"Data Source=%s{database};Pooling=False")
    connection.Open()
    body connection

let private execSqlite (connection: SqliteConnection) sql =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteNonQuery() |> ignore

let private withSchema schema body =
    withDirectory (fun directory ->
        Directory.CreateDirectory directory |> ignore

        withSqlite directory (fun connection ->
            use tx = connection.BeginTransaction()

            StoreSql.execute tx (schema + $"PRAGMA user_version={StoreSchema.schemaVersion}") []
            |> ignore

            tx.Commit()
            body directory))

let private expectInvalidStore directory =
    Expect.throwsT<InvalidDataException> (fun () -> Store.Validate directory) "restore validation"

    Expect.throwsT<InvalidDataException> (fun () -> use _store = Store.Open directory in ()) "open validation"

let private worktreeRef id repoRoot path baseCommit : WorktreeRef =
    {
        id = id
        repoRoot = repoRoot
        path = path
        baseCommit = baseCommit
    }

let private invalidateBody directory (MessageId id) =
    withSqlite directory (fun connection ->
        use command = connection.CreateCommand()
        command.CommandText <- "UPDATE messages SET body = 'invalid JSON' WHERE id = @id;"
        command.Parameters.AddWithValue("@id", id) |> ignore
        command.ExecuteNonQuery() |> ignore)

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private call id =
    {
        id = id
        name = "shell"
        arguments = "{\"command\":\"make\"}"
    }

let private assistantTurn calls =
    let usage =
        { Usage.zero with
            input = 10L
            output = 2L
        }

    { ModelFixture.turn "m" "working" calls usage with
        reasoning = Some "thinking"
        native = Some "opaque"
    }

let private assistant calls =
    MessageBody.Assistant(assistantTurn calls)

let private appendGroupReply (store: Store) (wake: GroupWake) text =
    let turn =
        { assistantTurn [] with
            parts = if text = "" then [] else [ Part.Text text ]
        }

    store.AppendGroupReply(wake.sessionId, wake.inputId, false, turn, now)

let private bodies (path: Message list) = path |> List.map _.body

let private issueTask (store: Store) session toolCall state =
    let turn = store.Append(session, assistant [ toolCall ], now).message.id
    store.CreateTask(session, toolCall, state, turn)

let private created (store: Store) (settings, parent, title, now, id) =
    let origin =
        parent
        |> Option.map (fun parent -> store.Append(parent, MessageBody.Notice "delegate", now).message.id)

    match
        store.CreateSession(
            settings,
            (match parent, origin with
             | Some parent, Some origin -> SessionLineage.Child(parent, origin)
             | _ -> SessionLineage.Root None),
            title,
            now,
            ?id = id
        )
    with
    | Ok session -> session
    | Error message -> failtest message

let private withSession (body: string -> Store -> Session -> unit) =
    withStore (fun directory store ->
        let session = created store (settings, None, None, now, None)
        body directory store session)

let private forkRoot (store: Store) (session: Session) =
    let id = Guid.NewGuid().ToString("N")

    let messages = store.ActiveBranch session.id
    use stage = store.StageSession()
    stage.CopyForkFiles(store.SessionDirectory session.id, messages)

    store.CreateRootFork(
        session.settings,
        SessionId id,
        id,
        session.title,
        session.activatedTools,
        now,
        stage,
        session.id,
        messages
    )
    |> Result.defaultWith failtest

let runHotWalWriter directory =
    use store = Store.Open directory
    let session = SessionId "hot-wal"
    store.Append(session, user "only in WAL", now) |> ignore
    Environment.Exit 0
    0

let private historyScan =
    "WITH RECURSIVE r(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM r) SELECT max(x) FROM r"

let private startHistory (store: Store) session sql cancellation =
    Task.Factory.StartNew(
        (fun () -> store.QueryHistory(session, sql, 30000, cancellation)),
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default
    )

let private waitForHistoryReaders (store: Store) queued =
    task {
        let! ready =
            TestWait.Until((fun () -> store.ActiveHistoryQueries = 2 && store.QueuedHistoryReaders = queued), 1000)

        Expect.isTrue ready $"two SQLite history scans are active with %d{queued} readers queued"
    }

let private claimWake (store: Store) sid =
    store.GroupWakeCandidate sid
    |> Option.bind (fun candidate -> store.ClaimGroupWake(candidate, candidate.trees |> Seq.map _.id |> Set.ofSeq, now))

let private storageRegressions =
    [
        testCase "creating a Session with a missing writable worktree returns a refusal"
        <| withStore (fun _ store ->
            let wt = worktreeRef "missing" "/repo" "/managed/missing" "base"

            let mounted =
                { settings with
                    workspace = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                }

            let created = store.CreateSession(mounted, SessionLineage.Root None, None, now)
            Expect.equal created (Error "An unclaimed active worktree is required.") "missing worktree")

        testCase "creating a Session with changed writable worktree identity leaves it unclaimed"
        <| withStore (fun _ store ->
            let wt = worktreeRef "checkout" "/repo" "/managed/checkout" "base"

            store.RegisterWorktree(wt, None, now) |> Result.defaultWith failtest
            store.ActivateWorktree(wt.id, now) |> Result.defaultWith failtest

            for changed in
                [
                    { wt with repoRoot = "/other-repo" }
                    { wt with
                        path = "/managed/other-checkout"
                    }
                    { wt with baseCommit = "other-base" }
                ] do
                let mounted =
                    { settings with
                        workspace = Workspace.Worktree(changed, WorkspaceAccess.ReadWrite)
                    }

                let created = store.CreateSession(mounted, SessionLineage.Root None, None, now)
                Expect.equal created (Error "An unclaimed active worktree is required.") "changed worktree"
                let row = store.ListWorktrees() |> List.exactlyOne
                Expect.isNone row.ownerSession "worktree remains unclaimed"
                Expect.equal row.state WorktreeState.Active "worktree remains active")

        testCase "an unversioned foreign database is refused without touching its files"
        <| fun () ->
            for journal in [ "DELETE"; "WAL" ] do
                withDirectory (fun directory ->
                    Directory.CreateDirectory directory |> ignore
                    let path = Path.Combine(directory, "galatea.sqlite")

                    withSqlite directory (fun connection ->
                        execSqlite
                            connection
                            $"PRAGMA journal_mode={journal}; CREATE TABLE original(v); INSERT INTO original VALUES(42)")

                    let bytes = File.ReadAllBytes path
                    let modified = File.GetLastWriteTimeUtc path

                    Expect.throwsT<InvalidDataException>
                        (fun () -> use _store = Store.Open directory in ())
                        "foreign database rejected"

                    Expect.equal
                        (Directory.GetFileSystemEntries directory)
                        [| path |]
                        "no sidecars, lock or Session directories created"

                    Expect.equal (File.GetLastWriteTimeUtc path) modified "modification time preserved"
                    Expect.equal (File.ReadAllBytes path) bytes "schema and data unchanged")

        testCase "refusing a foreign WAL archive never creates or rewrites its shared memory"
        <| fun () ->
            withDirectory (fun directory ->
                let live = Directory.CreateDirectory(Path.Combine(directory, "live"))
                let db = Path.Combine(live.FullName, "galatea.sqlite")
                use conn = new SqliteConnection($"Data Source={db};Pooling=False")
                conn.Open()
                use cmd = conn.CreateCommand()

                cmd.CommandText <-
                    "PRAGMA journal_mode=WAL; CREATE TABLE original(id); INSERT INTO original VALUES(42)"

                cmd.ExecuteNonQuery() |> ignore

                for sharedMemory in [ false; true ] do
                    let archive =
                        Directory.CreateDirectory(Path.Combine(directory, string sharedMemory))

                    for suffix in
                        [
                            ""
                            "-wal"
                            if sharedMemory then
                                "-shm"
                        ] do
                        File.Copy(db + suffix, Path.Combine(archive.FullName, "galatea.sqlite" + suffix))

                    let snapshot () =
                        Directory.GetFiles archive.FullName
                        |> Array.sort
                        |> Array.map (fun file -> file, File.ReadAllBytes file, File.GetLastWriteTimeUtc file)

                    let before = snapshot ()

                    Expect.throwsT<InvalidDataException>
                        (fun () -> use _store = Store.Open archive.FullName in ())
                        "foreign WAL rejected"

                    Expect.equal (snapshot ()) before "all original entries preserved")

        for name, corrupt in
            [
                "missing mandatory index", "DROP INDEX sessions_open_roots"
                "wrong partial index",
                "DROP INDEX sessions_open_roots; CREATE INDEX sessions_open_roots ON sessions(created_at) WHERE closed=0"
                "conflicting table", "DROP INDEX tasks_turn; CREATE TABLE TASKS_TURN(id)"
                "conflicting view", "DROP INDEX worktrees_owner; CREATE VIEW worktrees_owner AS SELECT 1"
                "conflicting trigger", "CREATE TRIGGER tasks_turn AFTER INSERT ON tasks BEGIN SELECT 1; END"
                "wrong optional index", "DROP INDEX tasks_turn; CREATE INDEX tasks_turn ON tasks(id)"
            ] do
            testCase $"v2 validation rejects {name} before initialization"
            <| withStore (fun directory store ->
                store.WriteTransaction(fun tx ->
                    StoreSql.execute tx corrupt [] |> ignore
                    Ok())
                |> Result.defaultWith failtest

                expectInvalidStore directory)

        for name, original, replacement in
            [
                "inherited explicit index collation", "path TEXT NOT NULL", "path TEXT COLLATE NOCASE NOT NULL"
                "foreign key delete action", "ON DELETE SET NULL", "ON DELETE CASCADE"
                "an extra cascading foreign key",
                "ON DELETE SET NULL",
                "ON DELETE SET NULL REFERENCES sessions(id) ON DELETE CASCADE"
            ] do
            testCase $"v2 validation rejects {name}"
            <| fun () -> withSchema (StoreSchema.schema.Replace(original, replacement)) expectInvalidStore

        testCase "v2 validation rejects a Root with an origin turn"
        <| fun () ->
            withDirectory (fun directory ->
                do
                    use store = Store.Open directory
                    created store (settings, None, None, now, None) |> ignore

                    store.WriteTransaction(fun tx ->
                        StoreSql.execute tx "UPDATE sessions SET origin_turn_id='unexpected'" []
                        |> ignore

                        Ok())
                    |> Result.defaultWith failtest

                expectInvalidStore directory)

        testCase "v2 validation rejects a missing implicit unique index required for Group handles"
        <| fun () ->
            withSchema (StoreSchema.schema.Replace("UNIQUE (group_id, handle),", "")) (fun directory ->
                Expect.throwsT<InvalidDataException>
                    (fun () -> Store.Validate directory)
                    "Group handle conflict target missing")

        testCase "opening v2 rolls back optional indexes with inherited NOCASE collation"
        <| fun () ->
            withDirectory (fun directory ->
                Directory.CreateDirectory directory |> ignore
                let db = Path.Combine(directory, "galatea.sqlite")
                use connection = new SqliteConnection($"Data Source={db};Pooling=False")
                connection.Open()
                use cmd = connection.CreateCommand()

                cmd.CommandText <-
                    StoreSchema.schema.Replace("turn_id TEXT NOT NULL", "turn_id TEXT COLLATE NOCASE NOT NULL")
                    + $"PRAGMA user_version={StoreSchema.schemaVersion}"

                cmd.ExecuteNonQuery() |> ignore

                Store.Validate directory

                Expect.throwsT<InvalidDataException>
                    (fun () -> use _store = Store.Open directory in ())
                    "the first open rejects the inherited index collation"

                cmd.CommandText <- "SELECT count(*) FROM sqlite_schema WHERE name IN ('tasks_turn','worktrees_owner')"
                Expect.equal (cmd.ExecuteScalar()) (box 0L) "neither index was committed")

        testCase "existing v2 accepts and reinstalls both absent foreign key indexes"
        <| withStore (fun directory store ->
            store.WriteTransaction(fun tx ->
                StoreSql.execute tx "DROP INDEX tasks_turn; DROP INDEX worktrees_owner" []
                |> ignore

                Ok())
            |> Result.defaultWith failtest

            Store.Validate directory
            (store :> IDisposable).Dispose()
            use reopened = Store.Open directory

            let names =
                reopened.WriteTransaction(fun tx ->
                    Ok(
                        StoreSql.query
                            tx
                            "SELECT name FROM sqlite_schema WHERE type='index' AND name IN ('tasks_turn','worktrees_owner') ORDER BY name"
                            []
                            (fun row -> row.GetString 0)
                    ))
                |> Result.defaultWith failtest

            Expect.equal names [ "tasks_turn"; "worktrees_owner" ] "both optional indexes installed")

        testCaseTask "opening v2 rechecks the schema after preflight in its write transaction"
        <| withDirectoryTask (fun directory ->
            task {
                do
                    use _store = Store.Open directory
                    ()

                let lockPath = Path.Combine(directory, "store.lock")
                File.Delete lockPath
                let db = Path.Combine(directory, "galatea.sqlite")
                use writer = new SqliteConnection($"Data Source={db};Pooling=False")
                writer.Open()
                use tx = writer.BeginTransaction(deferred = false)
                StoreSql.execute tx "DROP INDEX sessions_open_roots" [] |> ignore

                let opening =
                    Task.Run(fun () ->
                        Expect.throwsT<InvalidDataException>
                            (fun () -> use _store = Store.Open directory in ())
                            "the write transaction sees the committed change")

                let! preflightPassed = TestWait.Until((fun () -> File.Exists lockPath), 5000)
                tx.Commit()
                do! opening.WaitAsync(TimeSpan.FromSeconds 10.)

                Expect.isTrue
                    preflightPassed
                    "the opener acquired its shared lock after successful read-only preflight"
            })

        testCase "a refused multi-step write rolls back and internal constraints propagate"
        <| withStore (fun directory store ->
            let group = GroupId "rollback"

            let result =
                store.WriteTransaction(fun tx ->
                    StoreSql.execute
                        tx
                        "INSERT INTO groups(id,title,created_at,updated_at) VALUES('rollback','one',0,0)"
                        []
                    |> ignore

                    Error "refused")

            Expect.equal (result: Result<unit, string>) (Error "refused") "original refusal"
            Expect.isNone (store.GetGroup group) "first write rolled back"

            let write sql =
                store.WriteTransaction(fun tx ->
                    StoreSql.execute tx sql [] |> ignore
                    Ok())
                |> ignore

            Expect.throwsT<SqliteException>
                (fun () ->
                    write "INSERT INTO groups(id,title,archived,created_at,updated_at) VALUES('bad','bad',2,0,0)")
                "CHECK failures propagate"

            Expect.throwsT<SqliteException>
                (fun () -> write "INSERT INTO group_positions(group_id,last_position) VALUES('missing',0)")
                "foreign-key failures propagate"

            store.CreateGroup(group, "first", [], now)
            |> Result.defaultWith failtest
            |> ignore

            Expect.isError (store.CreateGroup(group, "duplicate", [], now)) "caller-chosen id collision is a refusal"

            let tree = worktreeRef "mounted" directory (Path.Combine(directory, "tree")) "abc"

            store.RegisterWorktree(tree, None, now) |> Result.defaultWith failtest

            let mounted =
                { settings with
                    workspace = Workspace.Worktree(tree, WorkspaceAccess.ReadOnly)
                }

            Expect.isError
                (store.SeedAgentChild(
                    mounted,
                    SessionId "missing",
                    MessageId "origin",
                    "",
                    now,
                    SpawnContext.Fork,
                    id = SessionId "child"
                ))
                "mount with missing parent refused")

        testCase "store and maintenance reject linked lock files including dangling links"
        <| fun () ->
            withDirectory (fun directory ->
                let source = Path.Combine(directory, "source")

                do
                    use _store = Store.Open source
                    ()

                let lockPath = Path.Combine(source, "store.lock")
                File.Delete lockPath
                let victim = Path.Combine(directory, "victim")
                let target = Directory.CreateDirectory(Path.Combine(directory, "stage")).FullName

                for exists in [ false; true ] do
                    if exists then
                        File.WriteAllText(victim, "unchanged")

                    File.CreateSymbolicLink(lockPath, victim) |> ignore
                    Expect.throwsT<IOException> (fun () -> use _store = Store.Open source in ()) "shared lock"
                    Expect.isError (Backup.stage StoreCopy.Snapshot source target) "backup source lock"
                    Expect.isError (Backup.stage StoreCopy.Restore source target) "restore source lock"
                    Expect.isEmpty (Directory.GetFileSystemEntries target) "no staged files on lock refusal"
                    File.Delete lockPath
                    Expect.equal (File.Exists victim) exists "dangling target was never created"

                    if exists then
                        Expect.equal (File.ReadAllText victim) "unchanged" "external file preserved")

        testCase "source copy holds an existing lock and detects a Host opening a lockless archive"
        <| fun () ->
            withDirectory (fun directory ->
                let source = Path.Combine(directory, "source")

                do
                    use _store = Store.Open source
                    ()

                BackupFiles.withLockedSource source (fun _ ->
                    Expect.throwsT<IOException>
                        (fun () -> use _store = Store.Open source in ())
                        "source lock held throughout copy"

                    let target = Directory.CreateDirectory(Path.Combine(directory, "stage")).FullName

                    Expect.equal
                        (Backup.stage StoreCopy.Snapshot source target)
                        (Error "Cannot acquire store.lock.")
                        "competing backup"

                    Expect.equal
                        (Backup.stage StoreCopy.Restore source target)
                        (Error "Cannot acquire store.lock.")
                        "competing restore")

                File.Delete(Path.Combine(source, "store.lock"))
                let snapshot = Directory.CreateDirectory(Path.Combine(directory, "snapshot"))

                BackupFiles.withLockedSource source (fun copyTo ->
                    use _store = Store.Open source

                    Expect.throwsT<IOException>
                        (fun () -> copyTo StoreCopy.Snapshot snapshot.FullName)
                        "concurrent first opener invalidates snapshot"))

        testCase "new and existing store lock files allow shared stores and exclude maintenance until the last close"
        <| fun () ->
            withDirectory (fun directory ->
                let source = Path.Combine(directory, "source")
                let target = Directory.CreateDirectory(Path.Combine(directory, "stage")).FullName

                let expectMaintenanceBlocked () =
                    let busy = Error "Cannot acquire store.lock."
                    Expect.equal (Backup.stage StoreCopy.Snapshot source target) busy "backup while the store is open"
                    Expect.equal (Backup.stage StoreCopy.Restore source target) busy "restore while the store is open"

                do
                    use second =
                        use first = Store.Open source
                        expectMaintenanceBlocked ()
                        Store.Open source

                    expectMaintenanceBlocked ()

                Expect.isOk (Backup.stage StoreCopy.Snapshot source target) "closing the last holder releases the lock")

        testCase "snapshot copy refuses to merge an existing destination directory"
        <| fun () ->
            withDirectory (fun directory ->
                let source = Path.Combine(directory, "source")

                do
                    use _store = Store.Open source
                    File.WriteAllText(Path.Combine(source, "sessions", "note"), "from source")

                let snapshot = Path.Combine(directory, "snapshot")
                let occupied = Directory.CreateDirectory(Path.Combine(snapshot, "sessions"))

                Expect.throwsT<IOException>
                    (fun () -> BackupFiles.withLockedSource source (fun copyTo -> copyTo StoreCopy.Snapshot snapshot))
                    "exclusive mkdir detects collision"

                Expect.isEmpty (occupied.GetFileSystemInfos()) "colliding destination received no source entries")

        testCaseTask "backup includes a committed hot WAL after the writer exits"
        <| withDirectoryTask (fun root ->
            task {
                let directory = Path.Combine(root, "source")
                let backup = Path.Combine(root, "backup")
                let session = SessionId "hot-wal"

                do
                    use store = Store.Open directory
                    created store (settings, None, None, now, Some session) |> ignore

                let start = ProcessStartInfo("dotnet", UseShellExecute = false)
                start.ArgumentList.Add(Environment.GetCommandLineArgs().[0])
                start.ArgumentList.Add "--write-hot-wal"
                start.ArgumentList.Add directory
                use writer = new Process(StartInfo = start)
                Expect.isTrue (writer.Start()) "the crash fixture starts"

                try
                    do! writer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 10.)
                finally
                    if not writer.HasExited then
                        writer.Kill(entireProcessTree = true)

                Expect.equal writer.ExitCode 0 "the subprocess committed before exiting without closing SQLite"
                let db = Path.Combine(directory, "galatea.sqlite")
                Expect.isTrue (File.Exists(db + "-wal")) "the crashed writer left a WAL"

                do
                    use immutable =
                        new SqliteConnection($"Data Source=file:%s{db}?immutable=1;Mode=ReadOnly;Pooling=False")

                    immutable.Open()
                    use command = immutable.CreateCommand()
                    command.CommandText <- "SELECT count(*) FROM messages;"
                    Expect.equal (command.ExecuteScalar() :?> int64) 0L "the base file lacks the WAL row"

                File.Delete(db + "-shm")
                Directory.CreateDirectory backup |> ignore
                Backup.stage StoreCopy.Snapshot directory backup |> Result.defaultWith failtest
                use saved = Store.Open backup
                Expect.equal (bodies (saved.Path session)) [ user "only in WAL" ] "backup includes the WAL commit"
            })

        testCaseTask "rewind accepts only attached messages owned by the target Session"
        <| withStoreTask (fun _ store ->
            task {
                let root = created store (settings, None, None, now, None)
                let other = created store (settings, None, None, now, None)
                let attached = store.Append(root.id, user "kept", now).message.id
                let foreign = store.Append(other.id, user "foreign", now).message.id

                let pending =
                    (store.Queue(root.id, user "queued", now) |> Result.defaultWith failtest).message.id

                let before = store.Log root.id

                let model _ =
                    failtest "invalid rewind cannot call the model"

                use host = Host.Start(store, HostConfig.defaults store model [])

                for id in [ foreign; pending; MessageId "missing" ] do
                    let! rewound = host.Rewind(root.id, Some id)
                    Expect.isError rewound "Host rejects the invalid target"

                    Expect.throwsT<ArgumentException>
                        (fun () -> store.MoveHead(root.id, Some id, detachQueued = [ pending ]))
                        "Store independently rejects the invalid target"

                Expect.equal (store.Log root.id) before "invalid rewind did not detach queued input"

                Expect.equal
                    (store.Session root.id |> Option.bind _.head)
                    (Some attached)
                    "the original head is intact"
            })

        testCase "an active writer with an unknown target blocks a later patch until settlement"
        <| withSession (fun _ store root ->
            let other = created store (settings, None, None, now, None)
            let pending = TaskState.Active ActiveTaskState.Pending
            let writer = issueTask store root.id (call "shell") pending

            let edit =
                issueTask
                    store
                    other.id
                    { call "edit" with
                        name = BuiltInTool.ApplyPatch
                    }
                    pending

            let patch () =
                store.GrantTask(edit.id, WriteTarget.Edit "/work/file", now)

            Expect.isOk (store.GrantTask(writer.id, WriteTarget.Opaque, now)) "the writer started first"
            Expect.isError (patch ()) "the writer could change the reviewed file"
            Expect.isNone (store.Task edit.id).Value.startedAt "no execution grant"
            Expect.isEmpty (store.PendingEdits()) "no partial claim"

            store.SetTaskState(writer.id, TaskState.Done(Outcome.Returned []), now)
            |> ignore

            Expect.isOk (patch ()) "a settled writer no longer conflicts")

        testCase "an unknown edit excludes conflicting grants across sessions until reconciliation"
        <| withSession (fun _ store root ->
            let other = created store (settings, None, None, now, None)

            let pending session id =
                issueTask
                    store
                    session
                    { call id with name = "apply_patch" }
                    (TaskState.Active ActiveTaskState.Pending)

            let a = pending root.id "a"
            let b = pending other.id "b"
            let target = WriteTarget.Edit "/work/file"
            let grant row path = store.GrantTask(row, path, now)
            Expect.isOk (grant a.id target) "first grant"
            Expect.isError (grant a.id target) "cannot dispatch twice"
            Expect.isError (grant b.id target) "one writer at a time"
            let unknown = TaskState.Done(Outcome.Unknown "lost")
            store.SetTaskState(a.id, unknown, now) |> ignore
            store.SetTaskState(a.id, TaskState.Done(Outcome.Returned []), now) |> ignore
            Expect.equal (store.Task a.id).Value.state unknown "late completion cannot rewrite the result"

            for conflict in
                [
                    target
                    WriteTarget.Edit "/work"
                    WriteTarget.Edit "/work/file/child"
                    WriteTarget.Opaque
                ] do
                Expect.isError (grant b.id conflict) "retained claim"

            Expect.isNone (store.Task b.id).Value.startedAt "refusal cannot consume a grant"
            let c = pending other.id "c"
            Expect.isOk (grant c.id (WriteTarget.Edit "/work/file2")) "independent path"
            store.SetTaskState(c.id, TaskState.Done(Outcome.Returned []), now) |> ignore
            let (TaskId id) = a.id
            Expect.equal (store.PendingEdits()) [ id, "/work/file" ] "only uncertain effects remain"
            Expect.isTrue (store.ReconcileEdit(id, "/work/file")) "operator checked the target"
            Expect.isOk (grant b.id target) "fresh work can start"
            Expect.equal (store.Task a.id).Value.state unknown "historical answer unchanged"
            store.SetTaskState(b.id, unknown, now) |> ignore
            store.DeleteRows other.id |> ignore
            let (TaskId removed) = b.id

            Expect.equal
                (store.PendingEdits())
                [ removed, "/work/file" ]
                "deleting a session cannot release an unknown write")

        testCase "rewinding an open private child settles its restored answer and clears an empty head"
        <| withSession (fun _ store root ->
            let child = created store (settings, Some root.id, None, now, None)
            let first = store.Append(child.id, assistant [], now).message.id
            store.Append(child.id, MessageBody.Notice "later", now) |> ignore
            Expect.equal (store.DeliverChildReport(child.id, now)) (Some root.id) "later head reported"

            store.CloseSessions([], now, rewind = (child.id, Some first, [], [])) |> ignore
            let before = store.Log root.id
            store.RecoverPrivateChildren now
            Expect.equal (store.Log root.id) before "restoring the old answer produces no report"

            store.MoveHead(child.id, None)

            let reported =
                store.ReadTransaction(fun tx ->
                    StoreSql.query
                        tx
                        "SELECT parent_reported_id FROM sessions WHERE id=@session"
                        [ GroupRows.session child.id ]
                        (fun reader -> StoreSql.text reader 0)
                    |> List.exactlyOne)

            Expect.isNone reported "empty head clears the settled message ID")

        testCase "a rolled back row deletion keeps the Session directories intact"
        <| withStore (fun directory store ->
            let root = created store (settings, None, None, now, Some(SessionId "root"))
            let child = created store (settings, Some root.id, None, now, None)
            let leaf = created store (settings, Some root.id, None, now, None)

            for session in [ root; child; leaf ] do
                let folder = store.SessionDirectory session.id
                Directory.CreateDirectory folder |> ignore
                File.WriteAllText(Path.Combine(folder, "keep.txt"), "keep")
                store.Append(session.id, user "keep", now) |> ignore

            withSqlite directory (fun connection ->
                execSqlite
                    connection
                    """CREATE TRIGGER refuse_delete BEFORE DELETE ON sessions
                     WHEN OLD.id = 'root' BEGIN SELECT RAISE(ABORT, 'refuse'); END;"""

                Expect.throwsT<SqliteException>
                    (fun () -> store.DeleteSeededSession root.id |> ignore)
                    "the final delete failed"

                for session in [ root; child; leaf ] do
                    Expect.isSome (store.Session session.id) "every row survived the rollback"

                    Expect.equal
                        (bodies (store.Path session.id))
                        (if session.id = root.id then
                             [ MessageBody.Notice "delegate"; MessageBody.Notice "delegate"; user "keep" ]
                         else
                             [ user "keep" ])
                        "each transcript is intact"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(store.SessionDirectory session.id, "keep.txt")))
                        "keep"
                        "the failed commit never scheduled file cleanup"

                execSqlite connection "DROP TRIGGER refuse_delete;"

                let deleted = store.DeleteSeededSession root.id

                Expect.equal
                    (Set.ofList deleted)
                    (set [ root.id; child.id; leaf.id ])
                    "descendant rows can be removed with foreign keys on"

                Expect.isNone (store.Session leaf.id) "the row deletion has committed"

                Expect.isFalse
                    (Directory.Exists(store.SessionDirectory leaf.id))
                    "a successful commit reclaims the directories"))

        testCase "committed Session deletions survive interruption and stay out of backups"
        <| fun () ->
            withDirectory (fun directory ->
                let root = Path.Combine(directory, "store")
                let archive = Path.Combine(directory, "archive")
                let id = SessionId "deleted"
                let folder = Path.Combine(root, "sessions", "deleted")

                do
                    use store = Store.Open root
                    created store (settings, None, None, now, Some id) |> ignore
                    // A file in place of the directory forces the reclaimer's recoverable I/O failure.
                    File.WriteAllText(folder, "deleted payload")
                    Expect.equal (store.DeleteRows id) [ id ] "logical delete commits"
                    store.ReclaimDeletedDirectories()
                    Expect.isNone (store.Session id) "deletion stays committed after cleanup fails"
                    Expect.isTrue (File.Exists folder) "the failed cleanup can be retried"

                Directory.CreateDirectory archive |> ignore
                Expect.isOk (Backup.stage StoreCopy.Snapshot root archive) "a pending cleanup does not prevent backup"
                Expect.isFalse (File.Exists(Path.Combine(archive, "sessions", "deleted"))) "deleted data is excluded"

                use reopened = Store.Open root

                Expect.isError
                    (reopened.CreateSession(settings, SessionLineage.Root None, None, now, id = id))
                    "pending cleanup reserves the old ID"

                File.Delete folder
                Directory.CreateDirectory folder |> ignore
                File.WriteAllText(Path.Combine(folder, "payload"), "left by an interrupted deletion")
                StartupRecovery.run reopened now ignore
                Expect.isFalse (Directory.Exists folder) "the durable intent reclaims the old files"
                created reopened (settings, None, None, now, Some id) |> ignore
                Directory.CreateDirectory folder |> ignore
                reopened.ReclaimDeletedDirectories()
                Expect.isTrue (Directory.Exists folder) "a retry leaves the recreated Session intact")

        testCase "a failed root or child spend update rolls back both charges"
        <| withSession (fun directory store root ->
            let child = created store (settings, Some root.id, None, now, None)

            withSqlite directory (fun connection ->
                execSqlite
                    connection
                    """CREATE TRIGGER refuse_second_charge BEFORE UPDATE OF spent ON sessions
                     WHEN EXISTS(SELECT 1 FROM sessions WHERE json_extract(spent, '$.input') <> 0)
                     BEGIN SELECT RAISE(ABORT, 'refuse'); END;"""

                let usage =
                    { Usage.zero with
                        input = 123L
                        output = 45L
                    }

                let spent id = store.Session id |> Option.map _.spent
                Expect.throwsT<SqliteException> (fun () -> store.AddSpend(child.id, usage)) "the second update fails"

                Expect.equal
                    (spent child.id, spent root.id)
                    (Some Usage.zero, Some Usage.zero)
                    "neither charge leaked"

                execSqlite connection "DROP TRIGGER refuse_second_charge;"

                store.AddSpend(child.id, usage)
                Expect.equal (spent child.id, spent root.id) (Some usage, Some usage) "both charges commit"
                store.AddSpend(root.id, usage)

                Expect.equal
                    (spent root.id)
                    (Some(Usage.add usage usage))
                    "the root is charged once for its own usage"))

        testCase "concurrent MCP activations persist a sorted union and closed Sessions refuse updates"
        <| withSession (fun _ store s ->
            let names = [| for i in 12..-1..1 -> $"remote_%02d{i}" |]

            names
            |> Array.Parallel.iter (fun name ->
                store.ActivateTools(s.id, [ name; name ])
                |> Result.defaultWith failtest
                |> ignore)

            let expected = Set.ofArray names
            Expect.equal (store.ActivateTools(s.id, [])) (Ok expected) "empty search preserves the union"

            let stored =
                store.QueryHistory(
                    s,
                    "SELECT activated_tools FROM sessions WHERE id=$session_id",
                    30000,
                    CancellationToken.None
                )
                |> Result.defaultWith failtest
                |> JsonElement.Parse

            Expect.equal
                (stored.GetProperty("rows").[0].[0].GetString() |> nonNull)
                (StoreJson.strings (Set.toList expected))
                "sorted persisted JSON"

            store.CloseSessions([ s.id ], now) |> ignore
            Expect.isError (store.ActivateTools(s.id, [ "later" ])) "closed Session refuses activation"
            Expect.equal (store.Session s.id).Value.activatedTools expected "refusal leaves activation unchanged")

        testCase "version 1 stores refuse previously permitted Group children and grandchildren before recovery"
        <| fun () ->
            for groupChild in [ true; false ] do
                withStore
                    (fun directory store ->
                        let root = created store (settings, None, None, now, Some(SessionId "root"))

                        let child =
                            created store (settings, Some root.id, None, now, Some(SessionId "child"))

                        let group = GroupId "team"

                        store.CreateGroup(group, "Team", [], now)
                        |> Result.defaultWith failtest
                        |> ignore

                        Expect.isError
                            (store.WriteTransaction(fun tx -> GroupRows.add tx group child.id "helper" false now))
                            "row insertion itself rejects a private child"

                        Expect.isNone (store.GroupOf child.id) "no membership committed"
                        let peer = created store (settings, Some root.id, None, now, Some(SessionId "peer"))

                        store.WriteTransaction(fun tx ->
                            let sql =
                                if groupChild then
                                    "INSERT INTO group_members(group_id,session_id,handle,position,joined_at) VALUES('team','child','worker',0,0)"
                                else
                                    "UPDATE sessions SET parent_id='child' WHERE id='peer'"

                            StoreSql.execute tx sql [] |> ignore
                            Ok())
                        |> Result.defaultWith failtest

                        if not groupChild then
                            Expect.throwsT<InvalidDataException>
                                (fun () -> store.Session peer.id |> ignore)
                                "invalid root_id"

                        Expect.throwsT<InvalidDataException>
                            (fun () -> use reopened = Store.Open directory in ())
                            "incompatible lineage is refused before recovery")
                    ()

        for reference, corrupt in
            [
                "Group member",
                "INSERT INTO group_members(group_id,session_id,handle,position,joined_at) VALUES('team','missing','worker',0,0)"
                "root", "UPDATE sessions SET root_id='missing' WHERE id='root'"
                "parent", "UPDATE sessions SET parent_id='missing',root_id='missing' WHERE id='child'"
            ] do
            testCase $"version 1 stores refuse a dangling {reference} Session reference"
            <| withStore (fun directory store ->
                let root = created store (settings, None, None, now, Some(SessionId "root"))

                created store (settings, Some root.id, None, now, Some(SessionId "child"))
                |> ignore

                store.CreateGroup(GroupId "team", "Team", [], now)
                |> Result.defaultWith failtest
                |> ignore

                let db = Path.Combine(directory, "galatea.sqlite")

                use connection =
                    new SqliteConnection($"Data Source=%s{db};Pooling=False;Foreign Keys=False")

                connection.Open()
                use command = connection.CreateCommand()
                command.CommandText <- corrupt
                Expect.equal (command.ExecuteNonQuery()) 1 "orphan persisted"

                Expect.throwsT<InvalidDataException> (fun () -> Store.Validate directory) "backup validation must fail"

                if reference = "root" || reference = "parent" then
                    let charging = if reference = "root" then root.id else SessionId "child"

                    Expect.throwsT<InvalidDataException>
                        (fun () -> store.ChargingSessions charging |> ignore)
                        "corrupt charging lineage has a storage diagnosis"

                Expect.throwsT<InvalidDataException>
                    (fun () -> use reopened = Store.Open directory in ())
                    "opening the dirty store must fail")

        testCase "a fresh Session store has the schema v10 columns and indexes"
        <| withStore (fun directory _ ->
            withSqlite directory (fun connection ->
                use command = connection.CreateCommand()

                command.CommandText <- "PRAGMA user_version;"

                Expect.equal
                    (command.ExecuteScalar() :?> int64)
                    StoreSchema.schemaVersion
                    "a fresh database has the current schema"

                let names sql =
                    command.CommandText <- sql
                    use reader = command.ExecuteReader()

                    [
                        while reader.Read() do
                            reader.GetString 0
                    ]

                Expect.equal
                    (names "SELECT name FROM pragma_table_info('sessions') ORDER BY cid;")
                    [
                        "id"
                        "parent_id"
                        "root_id"
                        "origin_turn_id"
                        "title"
                        "selector"
                        "head_id"
                        "settings"
                        "worktree_id"
                        "workspace_path"
                        "workspace_access"
                        "extra_dirs"
                        "spent"
                        "budget"
                        "closed"
                        "auto_close"
                        "created_at"
                        "parent_reported_id"
                        "needs_recovery"
                        "last_activity_at"
                        "first_user_id"
                        "activated_tools"
                        "needs_binding"
                    ]
                    "Session columns"

                Expect.equal
                    (names "SELECT name FROM pragma_table_info('messages') ORDER BY cid;")
                    [
                        "seq"
                        "id"
                        "session_id"
                        "parent_id"
                        "client_id"
                        "client_digest"
                        "non_interactive"
                        "origin_id"
                        "queued"
                        "kind"
                        "has_error"
                        "body"
                        "created_at"
                        "first_user_id"
                        "last_background_id"
                        "background_task_id"
                        "last_todo_id"
                        "run_state"
                        "answer_id"
                        "attempts"
                        "report_to"
                    ]
                    "message columns"

                Expect.equal
                    (names "SELECT name FROM pragma_table_info('tasks') ORDER BY cid;")
                    [
                        "id"
                        "session_id"
                        "turn_id"
                        "call_id"
                        "name"
                        "arguments"
                        "state"
                        "done"
                        "output"
                        "facts"
                        "started_at"
                        "finished_at"
                        "opaque_write"
                        "report_reserved"
                    ]
                    "task columns"

                command.CommandText <- """SELECT "notnull" FROM pragma_table_info('tasks') WHERE name = 'turn_id';"""
                Expect.equal (command.ExecuteScalar() :?> int64) 1L "a task requires an issuing turn"

                Expect.equal
                    (names "SELECT name FROM sqlite_schema WHERE type = 'index' AND sql IS NOT NULL ORDER BY name;")
                    [
                        "group_timeline"
                        "group_wakes_by_group"
                        "group_wakes_session"
                        "messages_active_run"
                        "messages_answer"
                        "messages_command"
                        "messages_fork_answer"
                        "messages_queued_run"
                        "messages_queued_user"
                        "messages_reports"
                        "messages_session"
                        "messages_session_queued"
                        "messages_session_time"
                        "one_coordinator_per_group"
                        "sessions_activity"
                        "sessions_listing"
                        "sessions_open_roots"
                        "sessions_parent"
                        "sessions_recovery"
                        "sessions_status"
                        "sessions_supplementary"
                        "sessions_worktree"
                        "tasks_session"
                        "tasks_status"
                        "tasks_turn"
                        "tasks_unfinished"
                        "worktrees_live_path"
                        "worktrees_owner"
                        "worktrees_updated"
                    ]
                    "explicit indexes"

                Expect.equal
                    (names "SELECT name FROM pragma_table_info('messages_fts') ORDER BY cid;")
                    [ "body_text" ]
                    "full-text index columns"))
    ]

let private admissionAndPagingTests =
    [
        testCase "a command owns one run across concurrent delivery, reopen, rewind and deletion"
        <| fun () ->
            withDirectory (fun directory ->
                let client =
                    {
                        id = "stable"
                        digest = "same"
                        nonInteractive = false
                    }

                let session, input, answer, identity =
                    use store = Store.Open directory
                    let session = created store (settings, None, None, now, None)

                    let submit () =
                        store.Queue(session.id, user "hello", now, client)
                        |> Result.defaultWith failtest

                    let tasks = Array.init 4 (fun _ -> Task.Run(fun () -> submit ()))
                    let accepted = Task.WhenAll(tasks).GetAwaiter().GetResult()
                    let input = accepted |> Array.map _.message.id |> Array.distinct |> Array.exactlyOne
                    let _, receipt = store.ActivateNext session.id
                    Expect.equal receipt (Some input) "one activation"
                    Expect.isTrue (store.BeginAttempt input) "attempt recorded"
                    let answer = store.Append(session.id, assistant [], now).message.id
                    Expect.isTrue (store.AnswerRun(input, answer)) "settled"
                    Expect.isFalse (store.AnswerRun(input, answer)) "immutable"
                    store.MoveHead(session.id, None)
                    session.id, input, answer, store.StoreId

                use reopened = Store.Open directory
                let (MessageId inputId) = input
                let (MessageId answerId) = answer
                let run = reopened.LookupRun(RunKey.Command client.id) |> Option.get
                Expect.equal run.status (RunStatus.Answered answerId) "durable answer"
                Expect.equal run.attempts 1L "one attempt"
                Expect.equal run.storeId identity "stable store"
                Expect.equal (reopened.LookupRun(RunKey.Input inputId)) (Some run) "lookup by input"
                Expect.isSome (reopened.ReadRecord(session, answer)) "retained after rewind"
                let other = created reopened (settings, None, None, now, None)
                Expect.isError (reopened.Queue(other.id, user "hello", now, client)) "no reuse on another session"
                reopened.DeleteRows session |> ignore
                Expect.isNone (reopened.LookupRun(RunKey.Command client.id)) "deleted result"
                Expect.isError (reopened.Queue(other.id, user "hello", now, client)) "deletion preserves deduplication")

        testCase "root forks retain a committed answer across summary, source deletion, another fork and rewind"
        <| fun () ->
            withDirectory (fun directory ->
                let client =
                    {
                        id = "retained"
                        digest = "intent"
                        nonInteractive = false
                    }

                let input, fork =
                    use store = Store.Open directory
                    let original = created store (settings, None, None, now, None)

                    let submitted =
                        store.Queue(original.id, user "keep", now, client)
                        |> Result.defaultWith failtest

                    let _, active = store.ActivateNext original.id
                    Expect.equal active (Some submitted.message.id) "activated"
                    let (MessageId input) = submitted.message.id
                    store.BeginAttempt submitted.message.id |> ignore
                    let answer = store.Append(original.id, assistant [], now).message.id
                    Expect.isTrue (store.AnswerRun(submitted.message.id, answer)) "completed"
                    let fork = forkRoot store original

                    Expect.equal
                        (SessionId (store.LookupRun(RunKey.Input input)).Value.sessionId)
                        original.id
                        "live receipt stays with source"

                    store.DeleteRows original.id |> ignore
                    let copy = forkRoot store fork
                    store.DeleteRows fork.id |> ignore
                    let head = (store.RequireSession copy.id).head
                    store.AppendSummary(copy.id, head, "summary", [], now) |> ignore
                    Expect.equal (store.Path copy.id |> List.map _.body) [ MessageBody.Summary "summary" ] "compacted"
                    store.MoveHead(copy.id, None)
                    input, copy

                use store = Store.Open directory
                let result = store.LookupRun(RunKey.Command client.id) |> Option.get
                Expect.equal (store.LookupRun(RunKey.Input input)) (Some result) "both keys resolve the copy"
                Expect.equal (SessionId result.sessionId) fork.id "last surviving root"
                Expect.equal result.attempts 1L "no new attempt"

                match result.status with
                | RunStatus.Answered id ->
                    let stored = store.ReadRecord(fork.id, MessageId id) |> Option.get
                    Expect.equal (fst stored).message.body (assistant []) "historical reply on the rewound fork"
                | other -> failtestf "unexpected status %O" other

                Expect.isError (store.Queue(fork.id, user "keep", now, client)) "history confers no replay rights"
                store.DeleteRows fork.id |> ignore
                Expect.isNone (store.LookupRun(RunKey.Input input)) "no remaining copy")

        testCase "rewind holds queued client submissions without copying them into another root"
        <| withSession (fun _ store root ->
            let client =
                {
                    id = "queued"
                    digest = "queued"
                    nonInteractive = false
                }

            let before = store.Append(root.id, user "old", now)

            let pending =
                store.Queue(root.id, user "pending", now, client) |> Result.defaultWith failtest

            let _, fork = store.ReadForkPath(root.id, None) |> Result.defaultWith failtest
            Expect.equal (fork |> List.map _.id) [ before.message.id ] "a pending submission belongs to its source"
            let _, detached = store.RewindInputs(root.id, None) |> Result.defaultWith failtest
            store.CloseSessions([], now, rewind = (root.id, None, detached, [])) |> ignore

            Expect.equal
                (store.LookupRun(RunKey.Command client.id)).Value.status
                RunStatus.Held
                "explicit rebase required"

            Expect.equal (store.ActivateNext root.id) ([], None) "cannot attach silently"
            Expect.equal (store.ResumeRun pending.message.id) (Ok root.id) "rebase"
            Expect.equal (store.ActivateNext root.id |> snd) (Some pending.message.id) "same receipt")

        testCase "startup interrupts the active run and holds subsequent submissions until resumed in order"
        <| withSession (fun _ store session ->
            let submit id =
                let client =
                    {
                        id = id
                        digest = id
                        nonInteractive = false
                    }

                (store.Queue(session.id, user id, now, client) |> Result.defaultWith failtest).message.id

            let first, second, third = submit "first", submit "second", submit "third"

            let status command =
                (store.LookupRun(RunKey.Command command) |> Option.get).status

            let _, active = store.ActivateNext session.id
            Expect.equal active (Some first) "first"
            store.BeginAttempt first |> ignore

            for _ in 1..2 do
                StartupRecovery.run store now ignore
                Expect.equal (status "first") RunStatus.Interrupted "active is terminal"
                Expect.equal (status "second") RunStatus.Held "no automatic execution"
                Expect.isFalse (store.HasQueued(session.id, requiringStep = true)) "no wake loop"
                Expect.isEmpty (store.AttachQueued session.id) "no attachment"

            let pending =
                {
                    id = "second"
                    digest = "second"
                    nonInteractive = false
                }

            Expect.isOk (store.Queue(session.id, user "second", now, pending)) "replay before held gate"
            let fresh = { pending with id = "fresh" }

            Expect.isError
                (store.Queue(session.id, user "new", now, fresh))
                "fresh input cannot get stuck behind held work"

            Expect.isNone (store.LookupRun(RunKey.Command fresh.id)) "no partial admission"
            Expect.isError (store.ResumeRun third) "cannot skip held predecessor"
            Expect.isOk (store.ResumeRun second) "user resume"
            Expect.equal (store.ActivateNext session.id |> snd) (Some second) "same input"
            Expect.isTrue (store.CancelQueued(session.id, third)) "cancel held"
            Expect.equal (status "third") RunStatus.Cancelled "cancel is terminal")

        testCase "the queue cap includes active work and rejects unreserved reports after replay"
        <| withSession (fun _ store session ->
            let enqueue id digest =
                store.Queue(
                    session.id,
                    user id,
                    now,
                    {
                        id = id
                        nonInteractive = false
                        digest = digest
                    }
                )

            let first = enqueue "first" "same" |> Result.defaultWith failtest

            for i in 2..64 do
                Expect.isOk (enqueue (string<int> i) "same") "each request through 64 is accepted"

            match enqueue "overflow" "same" with
            | Error reason -> Expect.stringContains reason "Too many queued inputs" "clear refusal"
            | Ok _ -> failtest "the 65th client input was accepted"

            Expect.equal (enqueue "first" "same") (Ok first) "redelivery gets the original receipt"

            Expect.equal
                (enqueue "first" "different")
                (Error "This request ID was already used for different content.")
                "digest conflict wins"

            for source in
                [
                    Source.Task(TaskId "task")
                    Source.Peer(PeerOrigin.Session(SessionId "child"))
                ] do
                Expect.isError
                    (store.Queue(session.id, MessageBody.Input(source, [ Part.Text "report" ]), now))
                    "unreserved reports also need capacity"


            Expect.hasLength (store.AttachQueued session.id) 1 "only the first submission is attached"
            Expect.isError (enqueue "overflow" "same") "activation retains capacity"
            store.FinishUnanswered(first.message.id, false)
            Expect.isOk (enqueue "overflow" "same") "completion frees capacity")

        testCase "detached settlement consumes the last reserved slot once even if no notification was published"
        <| fun () ->
            withDirectory (fun directory ->
                let session, taskId =
                    use store = Store.Open directory
                    let root = created store (settings, None, None, now, None)
                    let tool = call "detached"
                    let turn = store.Append(root.id, assistant [ tool ], now)
                    let record, reserved = store.CreateWorkerTask(root, tool, turn.message.id, true)
                    Expect.isTrue reserved "reserved before grant"

                    store.GrantTask(record.id, WriteTarget.None, now)
                    |> Result.defaultWith (fun _ -> failtest "grant")

                    for i in 1..63 do
                        store.Queue(root.id, user (string i), now)
                        |> Result.defaultWith failtest
                        |> ignore

                    Expect.isError (store.Queue(root.id, user "extra", now)) "the promised report owns the final slot"
                    let outcome = Outcome.Returned [ Part.Text "done" ]

                    let settle () =
                        store.SettleWorker(record, outcome, None, Some [ Part.Text "done" ], now)

                    Expect.equal (settle ()) (None, true) "one commit for outcome and report"
                    Expect.equal (settle ()) (Some outcome, false) "stale settlement has no second wake"
                    root.id, record.id

                for _ in 1..2 do
                    use store = Store.Open directory
                    StartupRecovery.run store now ignore
                    let rows = store.Log session

                    let matches body =
                        rows |> List.filter (fun row -> row.message.body = body)

                    Expect.hasLength
                        (matches (MessageBody.Input(Source.Task taskId, [ Part.Text "done" ])))
                        1
                        "one report across restart"

                    let record = store.Task taskId |> Option.get

                    Expect.hasLength
                        (matches (MessageBody.Result("detached", TaskReply.Started(taskId, record.output))))
                        1
                        "reconstructed handle"

                    Expect.isError (store.Queue(session, user "extra", now)) "the queued report still counts")

        testCase "each delegated request keeps its own reply and capacity through a full parent queue"
        <| withSession (fun _ store root ->
            let origin = store.Append(root.id, user "delegate", now).message.id

            let child =
                store.SeedAgentChild(settings, root.id, origin, "one", now, SpawnContext.Fresh)
                |> Result.defaultWith failtest

            let follow =
                store.QueueFromAgent(TaskId "second", child.id, origin, root.id, "two", now)
                |> Result.defaultWith failtest

            Expect.equal follow.message.id (MessageId "second") "task identity is also the receipt"

            Expect.isError
                (store.QueueFromAgent(TaskId "second", child.id, origin, root.id, "two", now))
                "no duplicate child run"

            for i in 1..62 do
                store.Queue(root.id, user (string i), now)
                |> Result.defaultWith failtest
                |> ignore

            Expect.isError
                (store.QueueFromAgent(
                    TaskId(System.Guid.NewGuid().ToString("N")),
                    child.id,
                    origin,
                    root.id,
                    "too late",
                    now
                ))
                "full parent rejects another promise"

            Expect.isError
                (store.SeedAgentChild(settings, root.id, origin, "three", now, SpawnContext.Fresh))
                "no partial spawn"

            Expect.hasLength (store.DirectChildren root.id) 1 "one child only"
            let first = store.AttachQueued child.id |> List.exactlyOne
            Expect.notEqual first.message.id follow.message.id "separate activations"
            Expect.isEmpty (store.AttachQueued child.id) "the next request cannot interrupt the first"
            store.Append(child.id, assistant [], now) |> ignore
            Expect.equal (store.DeliverChildReport(child.id, now)) (Some root.id) "first reply fits"
            Expect.isNone (store.DeliverChildReport(child.id, now)) "no duplicate"
            Expect.equal (store.AttachQueued child.id |> List.exactlyOne).message.id follow.message.id "next receipt"
            store.Append(child.id, assistant [], now) |> ignore
            Expect.equal (store.DeliverChildReport(child.id, now)) (Some root.id) "second reply fits"
            Expect.isError (store.Queue(root.id, user "overflow", now)) "converted both reservations"
            Expect.isFalse (store.HasQueued child.id) "no leaked child admission")

        testCase "an unstarted fork cannot report its copied history and closing a child returns its slot"
        <| withSession (fun _ store parent ->
            let origin = store.Append(parent.id, assistant [], now).message.id

            let spawn () =
                store.SeedAgentChild(
                    settings,
                    parent.id,
                    origin,
                    "new request",
                    now,
                    SpawnContext.Fork,
                    autoClose = true
                )
                |> Result.defaultWith failtest

            let first = spawn ()

            for _ in 1..2 do
                StartupRecovery.run store now ignore

            let reports =
                store.Path parent.id
                |> List.choose (fun row ->
                    match row.body with
                    | MessageBody.Input(Source.Peer _, parts) -> Some(Part.text parts)
                    | _ -> None)

            Expect.stringContains
                (reports |> List.exactlyOne)
                "final answer is unknown"
                "only the delegated input was interrupted"

            Expect.isFalse (store.Session first.id).Value.closed "no false auto-close"
            let second = spawn ()
            store.AttachQueued second.id |> List.exactlyOne |> ignore

            for i in 1..63 do
                store.Queue(parent.id, user (string i), now)
                |> Result.defaultWith failtest
                |> ignore

            Expect.isError (store.Queue(parent.id, user "over", now)) "active child reservation"
            store.CloseSessions([ second.id ], now)
            Expect.isOk (store.Queue(parent.id, user "fits", now)) "explicit close releases its outstanding report")

        testCase "an interrupted apply fences the checkout and writers through reopen until the exact claim is released"
        <| fun () ->
            withDirectory (fun directory ->
                let wt = worktreeRef "owned" "/repo" "/managed/owned" "base"

                let claim =
                    use store = Store.Open directory
                    store.RegisterWorktree(wt, None, now) |> Result.defaultWith failtest |> ignore
                    store.SealWorktree(wt.id, Some "dirty", now) |> Result.defaultWith failtest
                    let root = created store (settings, None, None, now, None)

                    let writer =
                        issueTask store root.id (call "writer") (TaskState.Active ActiveTaskState.Pending)

                    Expect.isOk (store.GrantTask(writer.id, WriteTarget.Opaque, now)) "active writer"
                    Expect.isError (store.BeginApply(wt.id, "/target", false)) "the earlier writer wins"
                    store.SetTaskState(writer.id, TaskState.Done Outcome.Cancelled, now) |> ignore
                    store.BeginApply(wt.id, "/target", false) |> Result.defaultWith failtest |> snd

                use store = Store.Open directory
                StartupRecovery.run store now ignore
                Expect.equal (store.PendingApply()) (Some(claim, wt.id, "/target")) "the crash retained the target"
                Expect.isError (store.BeginApply(wt.id, "/target", false)) "no automatic retry"
                Expect.isError (store.BeginWorktreeReclaim(wt.id, now)) "keep the source checkout"
                let root = created store (settings, None, None, now, None)

                let edit =
                    issueTask store root.id (call "edit") (TaskState.Active ActiveTaskState.Pending)

                Expect.isError (store.GrantTask(edit.id, WriteTarget.Edit "/target/file", now)) "edit is fenced"
                Expect.isError (store.GrantTask(edit.id, WriteTarget.Opaque, now)) "shell is fenced"
                Expect.isFalse (store.FinishApply "stale") "an old acknowledgement is harmless"
                Expect.isTrue (store.FinishApply claim) "explicit acknowledgement"
                Expect.isOk (store.GrantTask(edit.id, WriteTarget.Edit "/target/file", now)) "write allowed again"
                Expect.isError (store.BeginApply(wt.id, "/target", false)) "outstanding edit blocks apply")

        testCase "delegated child previews follow their prompt through queue, completion, rewind, and follow-up"
        <| withSession (fun _ store root ->
            let rootInput = store.Append(root.id, user "root prompt", now)

            let delegateTo (parent: Session) origin prompt =
                store.SeedAgentChild(settings, parent.id, origin, prompt, now, SpawnContext.Fresh)
                |> Result.defaultWith failtest

            let preview (session: Session) =
                (listedSession store session.id).firstUserParts

            let child = delegateTo root rootInput.message.id "delegated prompt"
            let expected = Some [ Part.Text "delegated prompt" ]
            Expect.equal (preview child) expected "queued delegation is visible"
            let prompt = store.AttachQueued child.id |> List.exactlyOne
            let reply = store.Append(child.id, assistant [], now)
            Expect.equal (preview child) expected "completion keeps the prompt"

            for result in
                [
                    store.CreateSession(settings, SessionLineage.Child(child.id, reply.message.id), None, now)
                    store.SeedAgentChild(settings, child.id, reply.message.id, "nested", now, SpawnContext.Fork)
                ] do
                Expect.equal result (Error "Only a Root Session can create a child.") "grandchild refused"

            Expect.isEmpty (store.DirectChildren child.id) "neither call created a child"
            store.MoveHead(child.id, Some prompt.message.id)
            Expect.equal (preview child) expected "rewind restores the prompt preview"

            store.QueueFromAgent(
                TaskId(System.Guid.NewGuid().ToString("N")),
                child.id,
                rootInput.message.id,
                root.id,
                "follow-up",
                now
            )
            |> ignore

            store.AttachQueued child.id |> ignore
            Expect.equal (preview child) expected "a new follow-up cannot supersede the original prompt"
            Expect.equal (preview root) (Some [ Part.Text "root prompt" ]) "root preview is unchanged")

        testCase "conversation search continues across an empty bounded page"
        <| withSession (fun _ store session ->
            let old = store.Append(session.id, user "old match", now)

            for _ in 1..4096 do
                store.Append(session.id, user "later text", now) |> ignore

            let mutable scanned = 0

            let select (stored: StoredMessage) =
                scanned <- scanned + 1
                stored.message.body = user "old match"

            let read position =
                store.ReadConversation(session.id, 0L, position, None, 16, Some select, fun window _ _ -> window)
                |> Result.defaultWith failtest

            let first = read None
            Expect.isEmpty first.newestFirst "the scanned records contain no match"
            Expect.equal scanned 4096 "scanned rows are bounded independently of reply size"

            let boundary, checkpoint =
                first.continuation
                |> Option.defaultWith (fun () -> failtest "expected continuation")

            let second =
                read (
                    Some
                        {
                            tip = first.tip
                            watermark = first.watermark
                            afterOnTip = first.afterOnTip
                            before = boundary
                            checkpoint = checkpoint
                        }
                )

            Expect.equal
                (second.newestFirst |> List.map (fun (stored, _) -> stored.message.id))
                [ old.message.id ]
                "finds the older record"

            Expect.isNone second.continuation "the complete history was searched"
            Expect.equal scanned 4097 "a normal continuation does not rescan the first page")

        testCase "conversation paging reads a bounded window and only page tasks"
        <| withSession (fun directory store session ->
            let old =
                issueTask store session.id (call "old") (TaskState.Active ActiveTaskState.Pending)

            for _ in 1..1000 do
                store.Append(session.id, user "older", now) |> ignore

            let recent =
                issueTask store session.id (call "recent") (TaskState.Active ActiveTaskState.Pending)

            let queued =
                store.Queue(session.id, user "queued", now) |> Result.defaultWith failtest


            invalidateBody directory old.turn
            let db = Path.Combine(directory, "galatea.sqlite")
            use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
            connection.Open()
            use command = connection.CreateCommand()
            command.CommandText <- "UPDATE tasks SET state = 'invalid JSON' WHERE id = @id;"
            let (TaskId oldId) = old.id
            command.Parameters.AddWithValue("@id", oldId) |> ignore
            command.ExecuteNonQuery() |> ignore

            let window, referenced =
                store.ReadConversation(
                    session.id,
                    0L,
                    None,
                    None,
                    2,
                    None,
                    fun window tasks _ -> window, tasks (window.newestFirst |> List.take 2 |> List.map fst)
                )
                |> Result.defaultWith failtest

            Expect.hasLength window.newestFirst 3 "page plus one lookahead"

            Expect.equal
                (window.newestFirst
                 |> List.take 2
                 |> List.map (fun (stored, _) -> stored.message.id))
                [ queued.message.id; recent.turn ]
                "queued input is newest"

            Expect.equal (referenced |> List.map _.id) [ recent.id ] "only the referenced task was decoded")

        testCase "conversation watermarks follow attached and queued arrivals through rewind"
        <| withSession (fun _ store session ->
            let first = store.Append(session.id, user "visible", now)

            let read after =
                store.ReadConversation(session.id, after, None, None, 1, None, fun window _ _ -> window)
                |> Result.defaultWith failtest

            let page = read 0L
            Expect.equal page.watermark first.sequence "the attached head sets the snapshot"

            Expect.equal
                (page.newestFirst |> List.map (fun (stored, _) -> stored.message.id))
                [ first.message.id ]
                "only visible input"

            let attached = store.Append(session.id, user "next visible", now)
            let incremental = read page.watermark

            Expect.equal
                (incremental.newestFirst |> List.map (fun (stored, _) -> stored.message.id))
                [ attached.message.id ]
                "attachment is delivered after the previous snapshot"

            store.MoveHead(session.id, Some first.message.id)
            Expect.equal (read 0L).watermark first.sequence "rewound arrivals do not advance the snapshot"
            store.MoveHead(session.id, None)
            Expect.equal (read 0L).watermark 0L "an empty branch has no visible arrival"

            let queued =
                store.Queue(session.id, user "ordinary queue", now)
                |> Result.defaultWith failtest

            Expect.equal (read 0L).watermark queued.sequence "ordinary queued input advances the snapshot"
            store.Append(session.id, user "abandoned", now) |> ignore
            store.MoveHead(session.id, None)
            Expect.equal (read 0L).watermark queued.sequence "fallback includes ordinary queued input")

        testCase "conversation paging crosses attached messages with out-of-order sequences"
        <| withSession (fun _ store session ->
            let baseMessage = store.Append(session.id, user "base", now)

            let queued =
                store.Queue(session.id, user "queued early", now) |> Result.defaultWith failtest

            let streamed = store.Append(session.id, assistant [], now)
            store.AttachQueued session.id |> ignore

            let current =
                store.Queue(session.id, user "queued late", now) |> Result.defaultWith failtest

            let read after position =
                store.ReadConversation(session.id, after, position, None, 3, None, fun window _ _ -> window)
                |> Result.defaultWith failtest

            let page = read 0L None

            Expect.equal
                (page.newestFirst |> List.map (fun (stored, _) -> stored.message.id))
                [
                    current.message.id
                    queued.message.id
                    streamed.message.id
                    baseMessage.message.id
                ]
                "queued and attached segments keep their own order"

            let after = read queued.sequence None

            Expect.equal
                (after.newestFirst |> List.map (fun (stored, _) -> stored.message.id))
                [ current.message.id; streamed.message.id ]
                "a nonmatching sequence does not stop attached traversal"

            let position =
                {
                    tip = page.tip
                    watermark = page.watermark
                    afterOnTip = false
                    checkpoint = None
                    before =
                        {
                            message = current.message.id
                            segment = ConversationSegment.Queued
                        }
                }

            let older = read 0L (Some position)

            Expect.equal
                (older.newestFirst |> List.map (fun (stored, _) -> stored.message.id))
                [ queued.message.id; streamed.message.id; baseMessage.message.id ]
                "queued boundary leads into the attached segment"

            store.AttachQueued session.id |> ignore

            Expect.isError
                (store.ReadConversation(session.id, 0L, Some position, None, 3, None, fun window _ _ -> window))
                "a queued boundary cannot continue after attachment")
    ]

let private todoTests =
    [
        testCase "SQLite v10 reopens existing messages, settings and branch state"
        <| fun () ->
            withDirectory (fun directory ->
                Directory.CreateDirectory directory |> ignore
                let db = Path.Combine(directory, "galatea.sqlite")
                let session = SessionId "legacy"

                do
                    use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
                    connection.Open()
                    use command = connection.CreateCommand()

                    let schema = StoreSchema.schema

                    command.CommandText <-
                        schema
                        + $"PRAGMA user_version = {StoreSchema.schemaVersion};"
                        + """
                           INSERT INTO sessions(id, root_id, head_id, settings, spent, created_at, last_activity_at, first_user_id, workspace_path, workspace_access)
                           VALUES ('legacy', 'legacy', 'first', @settings, @spent, 0, 0, 'first', @directory, @access);
                           INSERT INTO messages(id, session_id, kind, body, created_at, first_user_id)
                           VALUES ('first', 'legacy', 'user', @body, 0, 'first');
                           INSERT INTO messages_fts(rowid, body_text) VALUES (1, 'old input');"""

                    for name, value in StoreSessions.workspaceParameters settings.workspace do
                        if name <> "@worktree" then
                            command.Parameters.AddWithValue(name, value) |> ignore

                    command.Parameters.AddWithValue("@settings", StoreJson.encodeSettings settings)
                    |> ignore

                    command.Parameters.AddWithValue("@spent", StoreJson.encodeUsage Usage.zero)
                    |> ignore

                    command.Parameters.AddWithValue("@body", StoreJson.encodeBody (user "old input"))
                    |> ignore

                    command.ExecuteNonQuery() |> ignore

                let items =
                    [
                        {
                            title = "New checklist"
                            status = TodoStatus.Pending
                        }
                    ]

                do
                    use store = Store.Open directory
                    let summary = listedSession store session
                    Expect.equal (store.Path session |> bodies) [ user "old input" ] "v2 message survives"
                    Expect.equal summary.session.settings settings "v2 tool selection survives"
                    Expect.isNone summary.todos "v2 rows have no checklist"

                    store.Append(
                        session,
                        MessageBody.Result("new", TaskReply.Finished(Outcome.Returned [ Part.TodoList items ])),
                        now
                    )
                    |> ignore

                use reopened = Store.Open directory

                Expect.equal (listedSession reopened session).todos (Some items) "v2 writes survive reopen")

        testCase "todo state follows rewind, fork, queued attachment and Summary copies"
        <| withSession (fun directory store session ->
            let first = store.Append(session.id, user "start", now).message.id

            let a =
                [
                    {
                        title = "A"
                        status = TodoStatus.Done
                    }
                ]

            let b =
                [
                    {
                        title = "B"
                        status = TodoStatus.InProgress
                    }
                ]

            let write call items =
                store
                    .Append(
                        session.id,
                        MessageBody.Result(call, TaskReply.Finished(Outcome.Returned [ Part.TodoList items ])),
                        now
                    )
                    .message.id

            let updateA = write "a" a
            let updateB = write "b" b
            let clear = write "clear" []

            for point, expected in [ first, None; updateA, Some a; updateB, Some b; clear, Some [] ] do
                store.MoveHead(session.id, Some point)

                Expect.equal (listedSession store session.id).todos expected "rewind follows the selected branch"

                let copy = forkRoot store session

                let copyRow = listedSession store copy.id

                Expect.equal copyRow.todos expected "fork rebuilds the checklist pointer in its own history"

            store.MoveHead(session.id, Some updateB)

            store.Queue(session.id, user "queued", now)
            |> Result.defaultWith failtest
            |> ignore

            let trailing = store.AttachQueued session.id |> List.map _.message

            Expect.equal (listedSession store session.id).todos (Some b) "attaching queued input inherits B"

            let summary =
                store.AppendSummary(session.id, Some updateB, "summary", trailing, now)

            Expect.hasLength summary 2 "Summary and copied input commit together"

            for copy in summary do
                Expect.equal (store.TodosAt(Some copy.message.id)) (Some b) "both messages inherit the same state"

            let sql =
                "SELECT COUNT(*) FROM messages tip JOIN messages result ON result.id = tip.last_todo_id WHERE tip.session_id <> result.session_id"

            let database = Path.Combine(directory, "galatea.sqlite")
            use connection = new SqliteConnection($"Data Source=%s{database};Pooling=False")
            connection.Open()
            use query = connection.CreateCommand()
            query.CommandText <- sql
            Expect.equal (query.ExecuteScalar() :?> int64) 0L "fork pointers stay inside their own Sessions")

        testCase "restart cancels an unpaired todo and does not restore an abandoned result"
        <| fun () ->
            withDirectory (fun directory ->
                let previous =
                    [
                        {
                            title = "A"
                            status = TodoStatus.Pending
                        }
                    ]

                let abandoned =
                    [
                        {
                            title = "B"
                            status = TodoStatus.Done
                        }
                    ]

                let request =
                    {
                        id = "todo-b"
                        name = "todo"
                        arguments = """{"items":[{"title":"B","status":"done"}]}"""
                    }

                let session, pending =
                    use store = Store.Open directory
                    let session = created store (settings, None, None, now, None)
                    store.Append(session.id, user "start", now) |> ignore

                    store.Append(
                        session.id,
                        MessageBody.Result("todo-a", TaskReply.Finished(Outcome.Returned [ Part.TodoList previous ])),
                        now
                    )
                    |> ignore

                    let turn = store.Append(session.id, assistant [ request ], now).message.id

                    let pending =
                        store.CreateTask(session.id, request, (TaskState.Active ActiveTaskState.Pending), turn)

                    let outcome = Outcome.Returned [ Part.TodoList abandoned ]

                    store.CommitToolBatch(
                        session.id,
                        [ request.id, BatchReply.Inline(pending.id, outcome) ],
                        now,
                        None,
                        false,
                        None,
                        24
                    )
                    |> ignore

                    store.MoveHead(session.id, Some turn)
                    session.id, pending.id

                use reopened = Store.Open directory

                let config =
                    HostConfig.defaults reopened (fun _ -> failtest "recovery must not call the model") []

                use _host = recoverHost (reopened, config)

                Expect.equal
                    (reopened.Task pending).Value.state
                    (TaskState.Done Outcome.Cancelled)
                    "the unpaired task is cancelled"

                Expect.equal
                    (listedSession reopened session).todos
                    (Some previous)
                    "the abandoned result stays off branch"

                Expect.equal
                    (List.last (reopened.Path session)).body
                    (MessageBody.Result(request.id, TaskReply.Finished Outcome.Cancelled))
                    "the interrupted call is paired with cancellation")
    ]

let private unifiedStoreTests =
    let preparePost (store: Store) (wake: GroupWake) text handles wait =
        let arguments =
            JsonOutput.objectText
                [
                    "message", JsonOutput.text text
                    "wake", JsonOutput.items JsonOutput.text handles
                    "wait", JsonOutput.boolean wait
                ]

        let tool =
            { call "post" with
                name = BuiltInTool.GroupPost
                arguments = arguments
            }

        let turn = store.Append(wake.sessionId, assistant [ tool ], now).message.id

        let record =
            store.CreateTask(wake.sessionId, tool, TaskState.Active ActiveTaskState.Pending, turn)

        let reply = HostBuiltIns.batchReply (YieldSignal(Some tool.id)) record

        let commit () =
            let _, _, posts, _ =
                store.CommitToolBatch(wake.sessionId, [ tool.id, reply ], now, None, false, Some wake, 1)

            posts

        record, commit

    [
        testCase "new stores refuse either legacy database before touching Session files"
        <| fun () ->
            for name in [ "agent.sqlite"; "channels.sqlite" ] do
                withDirectory (fun directory ->
                    let files =
                        Directory.CreateDirectory(Path.Combine(directory, "sessions", "retained"))

                    let attachment = Path.Combine(files.FullName, "attachment")
                    File.WriteAllText(attachment, "keep")
                    File.WriteAllText(Path.Combine(directory, name), "legacy")

                    Expect.throwsT<InvalidDataException>
                        (fun () -> use store = Store.Open directory in ())
                        "legacy layout refused"

                    Expect.isFalse (File.Exists(Path.Combine(directory, "galatea.sqlite"))) "no new database"
                    Expect.equal (File.ReadAllText attachment) "keep" "legacy attachment retained")
        testCase "Group creation, posts, dispatch and settlement are atomic"
        <| withStore (fun _ store ->
            let id = GroupId "team"

            let add name lead =
                GroupMemberEdit.Add(GroupMemberSession.Create(SessionId name, settings), name, lead)

            Expect.isError (store.CreateGroup(id, "Team", [ add "a" true; add "b" true ], now)) "only one coordinator"

            Expect.isNone (store.Session(SessionId "a")) "atomic creation"

            store.CreateGroup(id, "Team", [ add "a" true; add "b" false ], now)
            |> Result.defaultWith failtest
            |> ignore

            let post names =
                store.PostGroupMessage(id, "review", GroupDispatch.Handles names, now)

            Expect.isError (post [ "a"; "missing" ]) "reject the whole dispatch"
            Expect.isEmpty (store.GroupHistory(id, 0L, 10)) "no partial append"
            let request = post [ "@B"; "a"; "b" ] |> Result.defaultWith failtest |> fst

            Expect.equal (set (store.ReadyGroupSessions())) (set [ SessionId "a"; SessionId "b" ]) "distinct targets"

            let first, _ = (claimWake store (SessionId "b")).Value

            let pending =
                issueTask store (SessionId "a") (call "pending") (TaskState.Active ActiveTaskState.Approved)

            let observed, facts, wakes = (store.ObserveGroup id).Value
            Expect.equal (observed.members |> List.map _.handle) [ "a"; "b" ] "membership order"
            let memberSession, tasks = facts[SessionId "a"]

            Expect.equal
                (memberSession.settings.workspace, memberSession.closed)
                (settings.workspace, false)
                "member facts"

            Expect.equal (tasks |> List.map _.id) [ pending.id ] "unfinished member task"
            Expect.equal wakes (store.GroupPendingWakes id) "both attached and pending wakes"

            let _, reply = appendGroupReply store first "answer"
            Expect.isSome reply "successful turn published a Group reply"

            let a, _ = (claimWake store (SessionId "a")).Value
            Expect.equal a.triggerSeq request.seq "parallel targets keep the original trigger"
            store.CancelGroupWake a.inputId
            Expect.isEmpty (store.GroupPendingWakes id) "settlement drained both wakes"

            let count table =
                store.QueryHistory(
                    store.Session(a.sessionId).Value,
                    "SELECT count(*) FROM " + table,
                    1000,
                    CancellationToken.None
                )

            for table in [ "sessions"; "messages"; "messages_fts"; "tasks"; "worktrees" ] do
                Expect.isOk (count table) table

            for table in
                [
                    "groups"
                    "group_members"
                    "group_messages"
                    "group_wakes"
                    "group_positions"
                ] do
                Expect.isError (count table) ("Group membership does not grant raw SQL access to " + table)

            Expect.isOk (store.DeleteGroup id) "delete"
            Expect.isEmpty (store.GroupHistory(id, 0L, 1)) "cascade removes messages")

        testCase "a restored Session and its forks require independent provider selection"
        <| withSession (fun _ store session ->
            store.PrepareRestore()
            let fork = forkRoot store (store.RequireSession session.id)
            Expect.isError (store.Queue(fork.id, user "blocked", now)) "fork inherits the hold"

            store.Bind(
                session.id,
                fun s ->
                    { s with
                        providerProfile = Some "replacement"
                    }
            )
            |> Result.defaultWith failtest

            Expect.isError (store.Queue(fork.id, user "still blocked", now)) "binding is per Session"
            Expect.isOk (store.Queue(session.id, user "allowed", now)) "explicitly bound root"

            let client =
                {
                    id = "print"
                    digest = "prompt"
                    nonInteractive = true
                }

            let submit binding =
                store.QueueWhenIdle(fork.id, user "prompt", now, client, binding, (fun () -> Ok()), None, false)

            Expect.isError (submit None) "a default provider cannot silently replace the missing profile"

            Expect.isOk
                (submit (
                    Some(fun s ->
                        Ok
                            { s with
                                providerProfile = Some "selected"
                            })
                ))
                "bind and submit together")

        testCase "a restored Group requires Continue before its pending dispatch can start"
        <| withStore (fun _ store ->
            let id, reader = GroupId "restore", SessionId "reader"

            let memberEdit =
                GroupMemberEdit.Add(GroupMemberSession.Create(reader, settings), "reader", false)

            store.CreateGroup(id, "Team", [ memberEdit ], now)
            |> Result.defaultWith failtest
            |> ignore

            for _ in 1..2 do
                store.PostGroupMessage(id, "work", GroupDispatch.All, now)
                |> Result.defaultWith failtest
                |> ignore

            store.PrepareRestore()

            for _ in 1..2 do
                StartupRecovery.run store now ignore
                Expect.isNone (claimWake store reader) "restart does not clear the hold"
                Expect.isFalse (store.HasGroupWakes()) "held work cannot keep an idle supervisor running"

            Expect.isError (store.ContinueGroup(id, now)) "Continue cannot bind a restored member"

            Expect.isError
                (store.PostGroupMessage(id, "too early", GroupDispatch.All, now))
                "no delivery to an unbound member"

            store.Bind(
                reader,
                fun settings ->
                    { settings with
                        providerProfile = Some "new binding"
                    }
            )
            |> Result.defaultWith failtest

            Expect.equal (store.ContinueGroup(id, now)) (Ok reader) "explicit release"

            for expected in [ 1L; 2L ] do
                let wake, _ = claimWake store reader |> Option.get
                Expect.equal wake.triggerSeq expected "original order preserved"
                appendGroupReply store wake "" |> ignore

            Expect.isEmpty (store.GroupPendingWakes id) "no synthetic extra wake")

        testCase "global capacity is checked in addition to every recipient and released on revocation"
        <| withSession (fun _ store root ->
            let id = GroupId "wide"

            let add index =
                let handle = $"worker%d{index}"
                GroupMemberEdit.Add(GroupMemberSession.Create(SessionId handle, settings), handle, false)

            store.CreateGroup(id, "Wide", List.init 64 add, now)
            |> Result.defaultWith failtest
            |> ignore

            for _ in 1..64 do
                store.PostGroupMessage(id, "request", GroupDispatch.All, now)
                |> Result.defaultWith failtest
                |> ignore

            Expect.isError
                (store.Queue(root.id, user "overflow", now))
                "the other Session is empty but the store is full"

            store.DeleteGroup id |> Result.defaultWith failtest
            Expect.isOk (store.Queue(root.id, user "admitted", now)) "revoked receipts no longer count")

        testCase "failure writing the post result rolls back the timeline, dispatch, task and yield"
        <| withStore (fun _ store ->
            let g, a, b = GroupId "team", SessionId "a", SessionId "b"

            let add sid handle =
                GroupMemberEdit.Add(GroupMemberSession.Create(sid, settings), handle, false)

            store.CreateGroup(g, "Team", [ add a "a"; add b "b" ], now)
            |> Result.defaultWith failtest
            |> ignore

            store.PostGroupMessage(g, "start", GroupDispatch.Handles [ "a" ], now)
            |> Result.defaultWith failtest
            |> ignore

            let wake, _ = claimWake store a |> Option.get

            let record, submit = preparePost store wake "handoff" [ "b" ] true
            let commit () = submit () |> ignore

            let sql command =
                store.Write(fun tx -> StoreSql.execute tx command [] |> ignore)

            let recipients () =
                store.GroupPendingWakes g |> List.map _.sessionId

            sql
                "CREATE TEMP TRIGGER fail_result BEFORE INSERT ON messages WHEN NEW.kind='result' BEGIN SELECT RAISE(ABORT,'injected'); END"

            Expect.throwsT<SqliteException> commit "the last write failed"
            Expect.hasLength (store.GroupHistory(g, 0L, 10)) 1 "no partial post"
            Expect.equal (recipients ()) [ a ] "sender still attached, no delivery"

            Expect.equal
                (store.Task record.id).Value.state
                (TaskState.Active ActiveTaskState.Pending)
                "task still pending"

            sql "DROP TRIGGER fail_result"
            commit ()

            for _ in 1..2 do
                StartupRecovery.run store now ignore
                Expect.equal (recipients ()) [ b ] "one delivery survives recovery"
                Expect.hasLength (store.GroupHistory(g, 0L, 10)) 2 "one post survives recovery"
                Expect.isEmpty (store.UnfinishedTasks a) "task finished")

        testCase "broadcast capacity is atomic and a rejoining member cannot post with the revoked receipt"
        <| withStore (fun _ store ->
            let g, a, b = GroupId "team", SessionId "a", SessionId "b"

            let add sid handle =
                GroupMemberEdit.Add(GroupMemberSession.Create(sid, settings), handle, false)

            store.CreateGroup(g, "Team", [ add a "a"; add b "b" ], now)
            |> Result.defaultWith failtest
            |> ignore

            let post dispatch =
                store.PostGroupMessage(g, "hello", dispatch, now)

            for _ in 1..64 do
                post (GroupDispatch.Handles [ "b" ]) |> Result.defaultWith failtest |> ignore

            Expect.isError (post GroupDispatch.All) "one full destination refuses every recipient"
            Expect.hasLength (store.GroupHistory(g, 0L, 100)) 64 "no partial timeline row"
            Expect.isNone (claimWake store a) "no partial wake"
            Expect.isOk (post GroupDispatch.NoteOnly) "notes require no slots"
            let old, _ = claimWake store b |> Option.get

            let edit =
                {
                    title = None
                    archived = None
                    clearCoordinator = false
                    members =
                        [
                            GroupMemberEdit.Remove b
                            GroupMemberEdit.Add(GroupMemberSession.Existing b, "b", false)
                        ]
                }

            store.EditGroup(g, edit, now) |> Result.defaultWith failtest |> ignore
            Expect.isOk (post (GroupDispatch.Handles [ "b" ])) "new membership"
            let current, _ = claimWake store b |> Option.get
            Expect.notEqual old.inputId current.inputId "fresh destination"

            let send wake handles =
                let _, commit = preparePost store wake "reply" handles false
                commit ()

            Expect.isEmpty (send old []) "no publication into the new membership"
            Expect.hasLength (send current []) 1 "only this activation can publish"
            Expect.hasLength (send current [ "a" ]) 1 "one relay allowed"
            Expect.isOk (post GroupDispatch.NoteOnly) "an unrelated human note"

            match send current [ "a" ] with
            | [ _, GroupPostChange.RelayPaused _ ] -> ()
            | _ -> failtest "a human note replenished the relay limit"

            Expect.isTrue (store.OwnsGroupWake current.inputId) "note did not disturb the turn")

        testCase "each Group dispatch owns one trigger and cannot see future posts"
        <| withStore (fun _ store ->
            let g, s = GroupId "team", SessionId "reader"

            store.CreateGroup(
                g,
                "Team",
                [ GroupMemberEdit.Add(GroupMemberSession.Create(s, settings), "reader", false) ],
                now
            )
            |> Result.defaultWith failtest
            |> ignore

            let post text dispatch =
                store.PostGroupMessage(g, text, dispatch, now)
                |> Result.defaultWith failtest
                |> fst

            let wake = GroupDispatch.All

            let messages =
                [
                    for i in 1..7 ->
                        post
                            (string i + String('語', 5300))
                            (if i = 1 || i = 2 || i = 7 then
                                 wake
                             else
                                 GroupDispatch.NoteOnly)
                ]

            let claim () = (claimWake store (s)).Value
            let first, firstInput = claim ()

            let text m =
                match m.message.body with
                | MessageBody.Input(Source.Peer(PeerOrigin.Group id), [ Part.Text text ]) when id = g -> text
                | _ -> failtest "Group timeline input"

            let prompt = text firstInput
            Expect.isLessThanOrEqual (System.Text.Encoding.UTF8.GetByteCount prompt) 65536 "UTF-8 cap"
            Expect.stringStarts prompt "[Group: Team | You: @reader | Members: @reader]" "neutral header"
            let through = first.attachedSeq.Value
            Expect.equal through 1L "no later post leaks into the first input"

            for m in messages do
                Expect.equal
                    (prompt.Contains(m.content, StringComparison.Ordinal))
                    (m.seq <= through)
                    "contiguous complete prefix"

            let remaining = store.GroupPendingWakes g
            Expect.hasLength remaining 3 "one attached and two pending"

            let selected = store.GroupHistory(g, 0L, 1, seqs = [ messages[6].seq ])
            Expect.equal selected [ messages[6] ] "read numbered post"
            Expect.equal (store.GetGroup g).Value.members.Head.deliveredSeq through "read did not acknowledge"
            appendGroupReply store first "" |> ignore
            let next, input = claim ()

            Expect.stringContains
                (text input)
                messages[int through].content
                "next claim resumes with first omitted message"

            appendGroupReply store next "" |> ignore
            let last, input = claim ()
            Expect.equal last.triggerSeq messages[6].seq "last trigger"
            Expect.stringContains (text input) messages[6].content "complete trigger"
            appendGroupReply store last "" |> ignore
            Expect.isNone (claimWake store s) "no redundant model turn")

        testCase "byte-limited wake delivers its complete trigger and retains trailing wakes"
        <| withStore (fun _ store ->
            let group, sid = GroupId "bytes", SessionId "reader"

            store.CreateGroup(
                group,
                "Team",
                [
                    GroupMemberEdit.Add(GroupMemberSession.Create(sid, settings), "reader", false)
                ],
                now
            )
            |> Result.defaultWith failtest
            |> ignore

            let post text dispatch =
                store.PostGroupMessage(group, text, dispatch, now)
                |> Result.defaultWith failtest
                |> fst

            for _ in 1..5 do
                post (String('語', 5300)) GroupDispatch.NoteOnly |> ignore

            let target = post ("target" + String('字', 5300)) (GroupDispatch.All)

            let later = post "later" (GroupDispatch.All)
            let wake, input = (claimWake store (sid)).Value

            match input.message.body with
            | MessageBody.Input(_, [ Part.Text text ]) ->
                Expect.stringContains text target.content "complete targeted message"
                Expect.stringContains text "omitted; use group_read(after=0)" "older notes remain accessible"
                Expect.isLessThanOrEqual (System.Text.Encoding.UTF8.GetByteCount text) 65536 "UTF-8 limit"
            | other -> failtestf "Unexpected input %O" other

            Expect.equal wake.attachedSeq (Some target.seq) "cursor stops at the included trigger"
            appendGroupReply store wake "" |> ignore

            Expect.equal
                (store.GroupPendingWakes(group) |> List.map _.triggerSeq)
                [ later.seq ]
                "unseen trailing wake is pending")
        testCase "dispatch order follows the durable post sequence even if the clock goes backwards"
        <| withStore (fun _ store ->
            let group, sid = GroupId "order", SessionId "reader"

            store.CreateGroup(
                group,
                "Team",
                [
                    GroupMemberEdit.Add(GroupMemberSession.Create(sid, settings), "reader", false)
                ],
                now
            )
            |> Result.defaultWith failtest
            |> ignore

            let wake = GroupDispatch.All

            let post time dispatch text =
                store.PostGroupMessage(group, text, dispatch, time)
                |> Result.defaultWith failtest
                |> ignore

            post (now.AddSeconds 1.) wake "earlier trigger"

            for _ in 2..64 do
                post now GroupDispatch.NoteOnly "note"

            post now wake "later trigger"
            let first, _ = (claimWake store (sid)).Value
            Expect.equal first.triggerSeq 1L "first commit first"
            appendGroupReply store first "" |> ignore
            let second, input = (claimWake store sid).Value

            match input.message.body with
            | MessageBody.Input(_, [ Part.Text text ]) ->
                Expect.stringContains text "[#65] @You: later trigger" "the second trigger reaches the model"
                Expect.isFalse (text.Contains("earlier trigger", StringComparison.Ordinal)) "already seen"
            | other -> failtestf "Unexpected input %O" other

            Expect.equal second.attachedSeq (Some 65L) "watermark")

        testCase "claims cap the prefix at 64 messages and oversized final posts point to the durable reply"
        <| withStore (fun _ store ->
            let g, s = GroupId "team", SessionId "reader"

            store.CreateGroup(
                g,
                "Team",
                [ GroupMemberEdit.Add(GroupMemberSession.Create(s, settings), "reader", false) ],
                now
            )
            |> Result.defaultWith failtest
            |> ignore

            for i in 1..70 do
                let dispatch =
                    if i = 64 || i = 70 then
                        GroupDispatch.All
                    else
                        GroupDispatch.NoteOnly

                store.PostGroupMessage(g, string i, dispatch, now)
                |> Result.defaultWith failtest
                |> ignore

            let wake, _ = (claimWake store (s)).Value
            Expect.equal wake.attachedSeq (Some 64L) "64 messages"
            Expect.hasLength (store.GroupPendingWakes g) 2 "owned row and the next trigger"
            let body = String.replicate 5000 "🌙"

            let stored, post = appendGroupReply store wake body
            let reply = post |> Option.defaultWith (fun () -> failtest "expected a Group reply")
            let (MessageId mid) = stored.message.id

            Expect.isLessThanOrEqual (System.Text.Encoding.UTF8.GetByteCount reply.content) 16384 "16 KiB post"
            Expect.stringContains reply.content $"Session reader, message {mid}" "full reply reference"
            Expect.isFalse (reply.content.Contains('�')) "UTF-8 boundary"

            let _, repeated = appendGroupReply store wake body
            Expect.isNone repeated "a settled wake cannot post twice"

            let next, _ = (claimWake store (s)).Value
            appendGroupReply store next "" |> ignore
            Expect.isEmpty (store.GroupPendingWakes g) "both independent triggers settled")

        testCase "timeline worktree visibility follows the recipient mount and roster positions survive removals"
        <| withStore (fun _ store ->
            let wt = worktreeRef "peer-worktree" "/repo" "/managed/peer" "base"

            store.RegisterWorktree(wt, None, now) |> Result.defaultWith failtest
            store.ActivateWorktree(wt.id, now) |> Result.defaultWith failtest
            let g = GroupId "team"

            let add name workspace =
                GroupMemberEdit.Add(
                    GroupMemberSession.Create(SessionId name, { settings with workspace = workspace }),
                    name,
                    name = "owner"
                )

            let group =
                store.CreateGroup(
                    g,
                    "Team",
                    [
                        add "owner" (Workspace.Worktree(wt, WorkspaceAccess.ReadWrite))
                        add "blind" (Workspace.Worktree(wt, WorkspaceAccess.ReadOnly))
                        add "none" Workspace.None
                        add "dir" (Workspace.Dir("/repo", WorkspaceAccess.ReadOnly))
                    ],
                    now
                )
                |> Result.defaultWith failtest

            store.PostGroupMessage(g, "read", GroupDispatch.All, now)
            |> Result.defaultWith failtest
            |> ignore

            for m in group.members do
                let wake, input = (claimWake store (m.sessionId)).Value

                let text =
                    match input.message.body with
                    | MessageBody.Input(_, [ Part.Text s ]) -> s
                    | _ -> failtest "expected timeline"

                Expect.stringContains text "@owner (coordinator)" "roster"

                Expect.equal
                    (text.Contains("(worktree peer-worktree)", StringComparison.Ordinal))
                    (m.handle = "owner" || m.handle = "dir")
                    "worktree visibility"

                appendGroupReply store wake "" |> ignore

            let before = group.members |> List.last

            store.EditGroup(
                g,
                {
                    title = None
                    archived = None
                    clearCoordinator = false
                    members = [ GroupMemberEdit.Remove before.sessionId; add "later" Workspace.None ]
                },
                now
            )
            |> Result.defaultWith failtest
            |> ignore

            Expect.isGreaterThan
                ((store.GetGroup g).Value.members |> List.last).position
                before.position
                "positions are never reused")

        testCase "Group queues and members have no business count ceiling"
        <| withStore (fun _ store ->
            let entries =
                [
                    for i in 1..257 do
                        let handle = string i

                        yield GroupMemberEdit.Add(GroupMemberSession.Create(SessionId handle, settings), handle, false)
                ]

            let id = GroupId "large"

            let group =
                store.CreateGroup(id, "Large", entries, now) |> Result.defaultWith failtest

            Expect.hasLength group.members 257 "uncapped roster"

            let post dispatch =
                store.PostGroupMessage(id, "wake", dispatch, now)

            Expect.isOk (post (GroupDispatch.All)) "all members can receive a wake"

            for _ in 1..33 do
                Expect.isOk (post (GroupDispatch.Handles [ "1" ])) "no per-member queue ceiling"

            Expect.hasLength (store.GroupPendingWakes id) 290 "no global wake ceiling")

        testCase "fork copies the selected branch and its files, repairs unanswered calls and copies no tasks"
        <| withSession (fun _ store parent ->
            let path = store.SessionDirectory parent.id
            Directory.CreateDirectory(Path.Combine(path, "files")) |> ignore
            File.WriteAllText(Path.Combine(path, "files", "image"), "old image")
            File.WriteAllText(Path.Combine(path, "files", "saved"), "saved content")
            File.WriteAllText(Path.Combine(path, "files", "other"), "unreferenced")

            let parts =
                [
                    Part.Image(FileRef "files/image", "image/png")
                    Part.Saved(FileRef "files/saved", "preview")
                ]

            let input = store.Append(parent.id, MessageBody.Input(Source.User, parts), now)
            let issued = call "pending"
            let turn = store.Append(parent.id, assistant [ issued ], now)

            store.CreateTask(parent.id, issued, (TaskState.Active ActiveTaskState.Running), turn.message.id)
            |> ignore

            store.Append(parent.id, MessageBody.Notice "later", now) |> ignore

            let child =
                store.SeedAgentChild(settings, parent.id, turn.message.id, "do work", now, SpawnContext.Fork)
                |> Result.defaultWith failtest

            Expect.equal child.lineage (SessionLineage.Child(parent.id, turn.message.id)) "precise origin"
            Expect.isEmpty (store.Tasks child.id) "forks never start or copy side effects"

            let preview () =
                (listedSession store child.id).firstUserParts

            Expect.equal (preview ()) (Some [ Part.Text "do work" ]) "the fork preview shows its own queued assignment"

            let branch = store.Path child.id
            Expect.equal branch.Head.body input.message.body "copied turn"
            Expect.notEqual branch.Head.id input.message.id "independent message identity"

            match (List.last branch).body with
            | MessageBody.Result(id, TaskReply.Finished(Outcome.Unknown _)) ->
                Expect.equal id issued.id "missing answer repaired"
            | body -> failtestf "Unexpected fork tail %O" body

            store.AttachQueued child.id |> ignore
            Expect.equal (preview ()) (Some [ Part.Text "do work" ]) "attachment preserves the fork assignment"
            File.WriteAllText(Path.Combine(path, "files", "image"), "changed")
            let childFiles = Path.Combine(store.SessionDirectory child.id, "files")
            Expect.equal (File.ReadAllText(Path.Combine(childFiles, "image"))) "old image" "isolated attachment"

            Expect.equal (File.ReadAllText(Path.Combine(childFiles, "saved"))) "saved content" "saved output copied"

            Expect.isFalse (File.Exists(Path.Combine(childFiles, "other"))) "only referenced files copied"
            File.Delete(Path.Combine(path, "files", "saved"))
            let failed = SessionId "partial"

            Expect.throwsT<FileNotFoundException>
                (fun () ->
                    store.SeedAgentChild(
                        settings,
                        parent.id,
                        turn.message.id,
                        "fork",
                        now,
                        SpawnContext.Fork,
                        id = failed
                    )
                    |> ignore)
                "partial copy fails"

            Expect.isNone (store.Session failed) "DB transaction rolled back"
            Expect.isFalse (Directory.Exists(store.SessionDirectory failed)) "partial files cleaned up")
    ]

let private extraDirectoryTests =
    let extra path access : ExtraDir = { path = path; access = access }
    let reference = extra "/shared/reference" WorkspaceAccess.ReadOnly
    let output = extra "/shared/output" WorkspaceAccess.ReadWrite

    testList
        "extra directories/integration"
        [
            testCase "create, rebind, fork and reopen preserve explicit directory authority"
            <| fun () ->
                withDirectory (fun directory ->
                    let source, fork =
                        use store = Store.Open directory

                        let source =
                            created
                                store
                                ({ settings with
                                    extraDirs = [ reference ]
                                 },
                                 None,
                                 None,
                                 now,
                                 None)

                        store.Bind(
                            source.id,
                            fun current ->
                                { current with
                                    extraDirs = [ reference; output ]
                                }
                        )
                        |> Result.defaultWith failtest

                        let rebound = store.RequireSession source.id
                        rebound, forkRoot store rebound

                    use reopened = Store.Open directory

                    for session in [ source; fork ] do
                        Expect.equal
                            (reopened.RequireSession session.id).settings.extraDirs
                            [ reference; output ]
                            "grants persist")

            testCase "extra directory grants reject unsupported workspaces and noncanonical paths"
            <| withSession (fun _ store root ->
                let create workspace grants lineage =
                    store.CreateSession(
                        { settings with
                            workspace = workspace
                            extraDirs = grants
                        },
                        lineage,
                        None,
                        now
                    )

                let lineage = SessionLineage.Root None

                for path in [ "/"; "relative"; "/copy/../dir"; "/dir/"; "/dir\n"; "/work" ] do
                    Expect.isError (create settings.workspace [ extra path WorkspaceAccess.ReadOnly ] lineage) path

                let many = [ for index in 0..16 -> extra $"/dir/{index}" WorkspaceAccess.ReadOnly ]
                Expect.isError (create settings.workspace many lineage) "16 directory limit"
                Expect.isError (create settings.workspace [ reference; reference ] lineage) "duplicate entries"
                Expect.isError (create Workspace.None [ reference ] lineage) "no primary workspace"

                let origin = store.Append(root.id, MessageBody.Notice "delegate", now).message.id
                let child = SessionLineage.Child(root.id, origin)
                Expect.isError (create settings.workspace [ reference ] child) "child Session"

                let tree = worktreeRef "tree" "/repo/.git" "/managed/checkout" "base"
                let review = Workspace.Worktree(tree, WorkspaceAccess.ReadOnly)
                Expect.isError (create review [ reference ] lineage) "blind review Session"

                store.Queue(root.id, user "queued", now)
                |> Result.defaultWith failtest
                |> ignore

                Expect.isError
                    (store.Bind(
                        root.id,
                        fun current ->
                            { current with
                                extraDirs = [ reference ]
                            }
                    ))
                    "queued work protects existing bindings"

                Expect.isError
                    (store.Bind(root.id, id, requiresIdle = true))
                    "explicit extra-directory change requires idle"

                Expect.isEmpty (store.RequireSession root.id).settings.extraDirs "binding was not changed")

            testCase "open extra directories exclude managed worktrees in either direction"
            <| withSession (fun directory store root ->
                let tree = worktreeRef "tree" "/repo/.git" "/shared/reference/checkout" "base"
                let overlap = extra "/shared/reference/checkout/subdir" WorkspaceAccess.ReadWrite

                store.Bind(
                    root.id,
                    fun current ->
                        { current with
                            extraDirs = [ reference ]
                        }
                )
                |> Result.defaultWith failtest

                Expect.isError (store.ReserveWorktree(tree, now)) "reservation cannot nest under an open grant"
                store.CloseSessions([ root.id ], now)
                store.ReserveWorktree(tree, now) |> Result.defaultWith failtest

                let fresh = created store (settings, None, None, now, None)

                for directory in [ reference; overlap ] do
                    Expect.isError
                        (store.Bind(
                            fresh.id,
                            fun current ->
                                { current with
                                    extraDirs = [ directory ]
                                }
                        ))
                        "additional grants cannot reach a managed checkout"

                withSqlite directory (fun connection ->
                    use command = connection.CreateCommand()
                    command.CommandText <- "UPDATE sessions SET extra_dirs=@grants WHERE closed=0;"

                    command.Parameters.AddWithValue("@grants", StoreJson.encodeExtraDirs [ overlap ])
                    |> ignore

                    command.ExecuteNonQuery() |> ignore)

                expectInvalidStore directory)

            testCase "a live path changing into a worktree alias still permits startup and grant removal"
            <| fun () ->
                withDirectory (fun directory ->
                    let root =
                        Galatea.HostPaths.resolveRealPath directory |> Result.defaultWith failtest

                    let grant = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName
                    let checkout = Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName
                    let stored = extra grant WorkspaceAccess.ReadOnly
                    let storePath = Path.Combine(root, "agent")

                    let session =
                        use store = Store.Open storePath
                        let tree = worktreeRef "tree" "/repo/.git" checkout "base"
                        store.ReserveWorktree(tree, now) |> Result.defaultWith failtest
                        created store ({ settings with extraDirs = [ stored ] }, None, None, now, None)

                    Directory.Delete grant
                    Directory.CreateSymbolicLink(grant, checkout) |> ignore

                    use reopened = Store.Open storePath

                    Expect.equal
                        (reopened.RequireSession session.id).settings.extraDirs
                        [ stored ]
                        "durable spelling remains"

                    Expect.equal (reopened.OpenWorktreeBorrowerCount "tree") 1 "live overlap blocks reclaim"
                    Expect.isError (reopened.BeginWorktreeReclaim("tree", now)) "checkout is still referred to"

                    reopened.Bind(session.id, fun current -> { current with extraDirs = [] })
                    |> Result.defaultWith failtest

                    Expect.isEmpty (reopened.RequireSession session.id).settings.extraDirs "stale grant can be removed"
                    Expect.isOk (reopened.BeginWorktreeReclaim("tree", now)) "checkout can now be reclaimed")

            testCase "v10 requires the extra directory default and workspace CHECK"
            <| fun () ->
                for malformed in
                    [
                        StoreSchema.schema.Replace(
                            "extra_dirs TEXT NOT NULL DEFAULT '[]'",
                            "extra_dirs TEXT NOT NULL DEFAULT 'null'"
                        )
                        StoreSchema.schema.Replace(
                            "CHECK(workspace_access IS NOT NULL OR extra_dirs = '[]')",
                            "CHECK(1)"
                        )
                    ] do
                    withSchema malformed expectInvalidStore
        ]

let tests =
    testList
        "store"
        [
            extraDirectoryTests
            testList
                "SQLite v10 JSON/unit"
                [
                    testCase "agent post receipts retain escaped content and handles"
                    <| fun () ->
                        for dispatch, expected in
                            [
                                GroupDispatch.NoteOnly, "\"NoteOnly\""
                                GroupDispatch.Coordinator, "\"Coordinator\""
                                GroupDispatch.All, "\"All\""
                                GroupDispatch.Handles [ "é"; "乙" ], """{"Handles":[["\u00E9","\u4E59"]]}"""
                            ] do
                            Expect.equal
                                (StoreJson.groupPost (GroupId "g") (Some(SessionId "s")) "中😀" dispatch)
                                ("""["g","s","\u4E2D\uD83D\uDE00",""" + expected + "]")
                                "receipt input bytes"

                    testCase "store readers require complete fields and exact union arity"
                    <| fun () ->
                        for body in
                            [
                                """{"Summary":[]}"""
                                """{"Notice":["one","two"]}"""
                                """{"Input":["User",[{"Text":[null]}]]}"""
                                """{"Summary":["one"],"Notice":["two"]}"""
                                """{"Assistant":[{"model":"m"}]}"""
                            ] do
                            Expect.throwsT<JsonException> (fun () -> StoreJson.decodeBody body |> ignore) body

                    testCase "v2 records validate every occurrence of known fields"
                    <| fun () ->
                        let body model =
                            """{"Assistant":[{"""
                            + model
                            + """"parts":[],"calls":[],"reasoning":null,"native":null,"usage":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0},"stop":"Natural"}]}"""

                        Expect.throwsT<JsonException>
                            (fun () -> body """"model":null,"model":"m",""" |> StoreJson.decodeBody |> ignore)
                            "a later model cannot hide an invalid model"

                        Expect.equal
                            (body """"model":"old","extra":5,"model":"m",""" |> StoreJson.decodeBody)
                            (body """"model":"m",""" |> StoreJson.decodeBody)
                            "valid duplicates keep the last value and unknown fields are ignored"

                    testCase "v2 records reject malformed property names in any position"
                    <| fun () ->
                        let usage = """"input":0,"output":0,"cacheRead":0,"cacheWrite":0"""
                        let invalid = """"\uD800":null"""

                        for fields in [ invalid + "," + usage; usage + "," + invalid ] do
                            Expect.throwsT<JsonException>
                                (fun () -> StoreJson.decodeUsage ("{" + fields + "}") |> ignore)
                                "an unknown property name must still decode"
                ]
            testList
                "facts/unit"
                [
                    testCase "only complete shell facts round-trip"
                    <| fun () ->
                        for facts in [ TaskFacts.Shell(None, true); TaskFacts.Shell(Some 0, false) ] do
                            Expect.equal
                                (TaskFactsJson.write facts |> TaskFactsJson.read)
                                facts
                                "shell facts round-trip"

                        for invalid in
                            [
                                """{"kind":"agent","exitCode":1,"timedOut":false}"""
                                """{"kind":"shell","timedOut":false}"""
                                """{"kind":"shell","exitCode":null,"timedOut":0}"""
                                """{"kind":"shell","exitCode":0,"timedOut":false,"other":1}"""
                            ] do
                            Expect.throwsT<JsonException>
                                (fun () -> TaskFactsJson.read invalid |> ignore)
                                "invalid stored facts are refused"
                ]
            testList "unified store/integration" unifiedStoreTests
            testList "admission and pagination/integration" admissionAndPagingTests
            testList "regressions/integration" storageRegressions
            testList "todo/integration" todoTests
            testList
                "integration"
                [
                    testCase "targeted record reads preserve visibility and load only the named call's outcome"
                    <| withSession (fun directory store session ->
                        let opening = store.Append(session.id, user "unrelated", now)
                        let request = call "target"
                        let turn = store.Append(session.id, assistant [ request ], now)
                        let outcome = Outcome.Returned [ Part.Text "returned" ]

                        store.Append(session.id, MessageBody.Result(request.id, TaskReply.Finished outcome), now)
                        |> ignore

                        let queued =
                            store.Queue(session.id, user "draft", now) |> Result.defaultWith failwith

                        invalidateBody directory opening.message.id

                        Expect.equal
                            (store.ReadRecord(session.id, turn.message.id, callId = request.id))
                            (Some(turn, Some outcome))
                            "read only the requested record and its result"

                        Expect.equal
                            (store.ReadRecord(session.id, queued.message.id))
                            (Some(queued, None))
                            "queued draft"

                        store.MoveHead(session.id, Some opening.message.id) |> ignore

                        Expect.isNone (store.ReadRecord(session.id, turn.message.id)) "a rewound record is unavailable")

                    testCase "historical call results cannot leak from a reused call ID in a later turn"
                    <| withSession (fun _ store session ->
                        let request = call "reused"
                        let first = store.Append(session.id, assistant [ request ], now)

                        let pending =
                            store.CreateTask(
                                session.id,
                                request,
                                (TaskState.Active ActiveTaskState.Running),
                                first.message.id
                            )

                        store.Append(
                            session.id,
                            MessageBody.Result(request.id, TaskReply.Started(pending.id, pending.output)),
                            now
                        )
                        |> ignore

                        let second = store.Append(session.id, assistant [ request ], now)
                        let returned = Outcome.Returned [ Part.Text "later answer" ]

                        store.Append(session.id, MessageBody.Result(request.id, TaskReply.Finished returned), now)
                        |> ignore

                        Expect.equal
                            (store.ReadRecord(session.id, first.message.id, callId = request.id))
                            (Some(first, None))
                            "unfinished original remains unfinished"

                        Expect.equal
                            (store.ReadRecord(session.id, second.message.id, callId = request.id))
                            (Some(second, Some returned))
                            "later call owns its answer"

                        store.SetTaskState(
                            pending.id,
                            TaskState.Done(Outcome.Returned [ Part.Text "original answer" ]),
                            now
                        )
                        |> ignore

                        Expect.equal
                            (store.ReadRecord(session.id, first.message.id, callId = request.id)
                             |> Option.bind snd)
                            (Some(Outcome.Returned [ Part.Text "original answer" ]))
                            "background completion follows explicit task identity")

                    testCase "history SQL queries real rows, typed values and the trigram index"
                    <| withStore (fun _ store ->
                        let root = created store (settings, None, None, now, Some(SessionId "root"))
                        let child = created store (settings, Some root.id, None, now, None)

                        let append session text =
                            store.Append(session, user text, now).sequence

                        let both = append root.id "timeout retry"
                        let one = append child.id "retry only"
                        let unicode = append root.id "性能 F# é ꭰ"

                        let pending =
                            issueTask store root.id (call "work") (TaskState.Active ActiveTaskState.Pending)

                        let query sql =
                            let json =
                                store.QueryHistory(root, sql, 30000, CancellationToken.None)
                                |> Result.defaultWith failtest
                                |> JsonElement.Parse

                            json.GetProperty("rows").GetRawText()

                        Expect.equal
                            (query
                                "SELECT $session_id, $workdir, json_extract(settings,'$.model'), json_extract(spent,'$.input'), NULL, 1.25, -9223372036854775808 FROM sessions WHERE id=$session_id")
                            """[["root","/work","m",0,null,1.25,-9223372036854775808]]"""
                            "bindings and JSON types"

                        Expect.equal
                            (query
                                "SELECT seq FROM messages WHERE session_id=$session_id AND kind='user' ORDER BY seq DESC LIMIT 1")
                            $"[[%d{unicode}]]"
                            "recent messages"

                        for sql, expected in
                            [
                                "SELECT COUNT(*) FROM MESSAGES", "[[5]]"
                                "SELECT 1 FROM MAIN.SeSsIoNs", "[[1],[1]]"
                                "WITH cte AS (SELECT 1 FROM SESSIONS) SELECT * FROM cte", "[[1],[1]]"
                            ] do
                            Expect.equal (query sql) expected sql

                        Expect.isNonEmpty (query "PRAGMA MAIN.DATA_VERSION") "case-insensitive read-only pragma"

                        let fts expression =
                            query
                                $"SELECT m.seq FROM messages_fts JOIN messages m ON m.seq=messages_fts.rowid WHERE messages_fts MATCH '%s{expression}' ORDER BY m.seq"

                        Expect.equal (fts "\"timeout\" OR \"retry\"") $"[[%d{both}],[%d{one}]]" "cross-session FTS OR"

                        Expect.equal (fts "timeout AND retry") $"[[%d{both}]]" "FTS AND"

                        Expect.equal
                            (query
                                "SELECT count(bm) FROM (SELECT bm25(messages_fts) AS bm FROM messages_fts WHERE messages_fts MATCH 'retry' LIMIT 2)")
                            "[[2]]"
                            "FTS scoring"

                        let marked =
                            query
                                "SELECT highlight(messages_fts,0,'[',']'), snippet(messages_fts,0,'[',']','...',8) FROM messages_fts WHERE messages_fts MATCH 'timeout'"

                        Expect.stringContains marked "[timeout]" "FTS highlighting and snippets"

                        Expect.equal
                            (query
                                """SELECT settings ->> 'model', (spent -> 'input') + 1 FROM sessions WHERE id = $session_id""")
                            """[["m",1]]"""
                            "JSON operators"

                        for literal in [ "性"; "f#"; "É"; "Ꭰ" ] do
                            Expect.equal
                                (query $"SELECT rowid FROM messages_fts WHERE contains_ci(body_text,'%s{literal}')")
                                $"[[%d{unicode}]]"
                                literal

                        Expect.equal
                            (query
                                "SELECT 'file-12' REGEXP '^file-[0-9]+$', 'no' REGEXP '^file', contains_ci(NULL,'x'), regexp('x',NULL)")
                            "[[1,0,null,null]]"
                            "regex and SQL nulls"

                        Expect.equal
                            (query "SELECT session_id, count(*) FROM tasks WHERE done=0 GROUP BY session_id")
                            """[["root",1]]"""
                            "per-session task counts"

                        let (TaskId taskId) = pending.id
                        Expect.equal (query "SELECT id FROM tasks") $"[[\"%s{taskId}\"]]" "task ID"
                        Expect.equal (query "SELECT 42; -- SELECT 2\n /* SELECT 3 */") "[[42]]" "trailing comments"

                        Expect.equal
                            (query "SELECT 'x' || CAST(X'00' AS TEXT) || 'y'")
                            """[["x\u0000y"]]"""
                            "embedded NUL in stored text"

                        Expect.equal
                            (query
                                "WITH t(s) AS (SELECT 'x' || CAST(X'00' AS TEXT) || 'y') SELECT contains_ci(s,'Y'), s REGEXP 'y$' FROM t")
                            "[[1,1]]"
                            "both predicates search past an embedded NUL"

                        store.DeleteSeededSession root.id |> ignore

                        Expect.equal
                            (query "SELECT count(*) FROM messages_fts")
                            "[[0]]"
                            "subtree deletion removes FTS rows")

                    testCase "history SQL pages and searches a stored message larger than one MiB"
                    <| withSession (fun _ store session ->
                        let content = String('a', 1_048_576) + "Needle"
                        store.Append(session.id, user content, now) |> ignore

                        let sql =
                            """SELECT substr(body_text, 1, 50), length(body_text),
                                      substr(json_extract(body, '$.Input[1][0].Text[0]'), -6),
                                      contains_ci(body_text, 'needle'), body_text REGEXP 'Needle$'
                               FROM messages JOIN messages_fts ON messages_fts.rowid = messages.seq"""

                        let result =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)
                            |> Result.defaultWith failtest
                            |> JsonElement.Parse

                        Expect.equal
                            (result.GetProperty("rows").GetRawText())
                            ($"""[["{content.Substring(0, 50)}",{content.Length},"Needle",1,1]]""")
                            "both the stored JSON and the trigram content remain queryable"

                        Expect.isFalse (result.GetProperty("truncated").GetBoolean()) "complete page")

                    testCase "history SQL budgets readable Unicode columns and cells"
                    <| withSession (fun _ store session ->
                        let text = String.replicate 6000 "中文"
                        store.Append(session.id, user text, now) |> ignore

                        let sql =
                            """SELECT body_text AS "文字😀", '😀\uD83D\uDE00' AS sample FROM messages_fts"""

                        let result =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)
                            |> Result.defaultWith failtest

                        Expect.stringContains result "\"文字😀\"" "readable column name"
                        Expect.stringContains result text "12,000 readable Chinese characters fit inline"
                        let data = JsonElement.Parse result
                        let row = data.GetProperty("rows").[0]
                        Expect.equal (row.[1].GetString()) @"😀\uD83D\uDE00" "literal escapes survive"
                        Expect.isFalse (data.GetProperty("truncated").GetBoolean()) "complete row")

                    testCase "history SQL allows safe JSON table reads, scalar functions and windows"
                    <| withSession (fun _ store session ->
                        store.Append(session.id, user "hello", now) |> ignore

                        let rows sql =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)
                            |> Result.defaultWith failtest
                            |> JsonElement.Parse
                            |> fun value -> value.GetProperty("rows")

                        Expect.equal
                            ((rows "SELECT count(*) FROM json_each('[1,2]')").GetRawText())
                            "[[2]]"
                            "a table-only read"

                        let expanded =
                            rows
                                "SELECT j.key FROM messages m CROSS JOIN json_each(m.body) j WHERE m.session_id = $session_id AND json_valid(m.body)"

                        Expect.equal (expanded[0].[0].GetString()) "Input" "the JSON row joins the stored record"

                        let values =
                            rows
                                """SELECT avg(value), date('2024-01-02'), time('03:04:05'), julianday('2000-01-01'), json_group_array(value), json_group_object(key, value), json_array(3), json_object('x', 4), glob('h*','hello'), hex(X'AB'), char(65) FROM json_each('[1,2]')"""

                        Expect.equal
                            (values.ToString())
                            """[[1.5,"2024-01-02","03:04:05",2451544.5,"[1,2]","{\"0\":1,\"1\":2}","[3]","{\"x\":4}",1,"AB","A"]]"""
                            "scalar functions run inside the same authorizer"

                        let nested =
                            rows
                                """SELECT fullkey, octet_length(atom), format('%s:%02d', type, octet_length(atom))
                                   FROM json_tree('{"items":["é","猫"]}') WHERE type = 'text' ORDER BY fullkey"""

                        Expect.equal
                            (nested.GetRawText())
                            """[["$.items[0]",2,"text:02"],["$.items[1]",3,"text:03"]]"""
                            "JSON descendants and UTF-8 lengths are readable"

                        let windows =
                            rows
                                """WITH samples(n) AS (VALUES (1), (1), (3))
                                   SELECT row_number() OVER w, rank() OVER w, dense_rank() OVER w,
                                          lag(n) OVER w, lead(n) OVER w, first_value(n) OVER w, last_value(n) OVER w
                                   FROM samples
                                   WINDOW w AS (ORDER BY n ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING)
                                   ORDER BY 1"""

                        Expect.equal
                            (windows.GetRawText())
                            "[[1,1,1,null,1,1,3],[2,1,1,1,3,1,3],[3,3,2,1,null,1,3]]"
                            "window functions run inside the same authorizer")

                    testCase "history SQL refuses unauthorized statements, parameters, values and functions"
                    <| withSession (fun _ store session ->
                        let query sql =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)

                        for sql in
                            [
                                "UPDATE sessions SET closed=1"
                                "INSERT INTO sessions DEFAULT VALUES"
                                "DELETE FROM messages"
                                "CREATE TEMP VIEW v AS SELECT 1"
                                "DROP TABLE tasks"
                                "ATTACH ':memory:' AS other"
                                "BEGIN"
                                "COMMIT"
                                "VACUUM"
                                "PRAGMA user_version"
                                "PRAGMA query_only=OFF"
                                "PRAGMA main.data_version=1"
                                "EXPLAIN SELECT 1"
                                "EXPLAIN QUERY PLAN SELECT * FROM sessions"
                                "SELECT name FROM sqlite_master"
                                "SELECT count(*) FROM sqlite_schema"
                                "SELECT * FROM groups"
                                "SELECT * FROM group_messages"
                                "SELECT count(*) FROM group_wakes"
                                "SELECT * FROM group_members"
                                "SELECT * FROM sqlite_sequence"
                                "SELECT name FROM temp.sqlite_master"
                                "SELECT sqlite_version()"
                                "SELECT load_extension('unused')"
                                "SELECT zeroblob(8)"
                                "SELECT randomblob(1)"
                                "SELECT fts5_source_id()"
                                "SELECT 1; /* comment */ SELECT 2"
                                "SELECT 1; -- line\n SELECT 2"
                                "-- only a comment"
                                " ; "
                                "SELECT ?"
                                "SELECT ?1"
                                "SELECT $other"
                                "SELECT :session_id"
                                "SELECT @workdir"
                                "SELECT $session_id, ?"
                                "SELECT X'1234'"
                                "SELECT 1e999"
                                "SELECT 'x' REGEXP '['"
                                "SELECT 'x' REGEXP '(?=x)'"
                                "SELECT regexp(printf('%0513d',1),'x')"
                                "SELECT 'x' LIKE printf('%0257d',1)"
                                "SELECT printf('%033554433d',1)"
                                "WITH t(n) AS (VALUES(1),(2)) SELECT group_concat(printf('%016777216d', n)) FROM t"
                                "SELECT " + String.concat "," (List.replicate 65 "1")
                                String.concat " UNION ALL " (List.replicate 17 "SELECT 1")
                                "SELECT " + String.concat "+" (List.replicate 65 "1")
                            ] do
                            Expect.isError (query sql) sql

                        Expect.isFalse (store.Session(session.id).Value.closed) "the stored Session remains open"
                        Expect.isOk (query "SELECT 1") "new connection after refusals")

                    testCase "history SQL bounds complete rows, encoded cells, column names and lookahead"
                    <| withSession (fun _ store session ->
                        let query limit sql =
                            store.QueryHistory(session, sql, limit, CancellationToken.None)

                        let read limit sql =
                            let text = query limit sql |> Result.defaultWith failtest
                            Expect.isLessThanOrEqual text.Length limit "entire encoded envelope"
                            JsonElement.Parse text

                        let verify limit sql count truncated =
                            let result = read limit sql

                            Expect.equal
                                (result.GetProperty("rows").GetArrayLength(),
                                 result.GetProperty("truncated").GetBoolean())
                                (count, truncated)
                                sql

                        let series n =
                            $"WITH RECURSIVE r(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM r WHERE x<%d{n}) SELECT x FROM r"

                        verify 30000 (series 200) 200 false
                        verify 30000 (series 201) 200 true
                        let sql = "SELECT '😀' AS value UNION ALL SELECT '界'"
                        let full = (read 30000 sql).GetRawText()
                        verify full.Length sql 2 false
                        verify (full.Length - 1) sql 1 true
                        verify 100 "SELECT 1 AS value UNION ALL SELECT printf('%01000000d',1)" 1 true
                        verify 100 "SELECT printf('%01000000d',1) AS value" 0 true
                        verify 100 "SELECT 1 AS value WHERE 0" 0 false
                        Expect.isError (query 1 "SELECT 1") "empty envelope too big"
                        Expect.isError (query 60 ("SELECT 1 AS " + String('a', 100))) "columns exceed budget")

                    testCaseTask "history SQL queues readers, interrupts scans and permits WAL commits"
                    <| withStoreTask (fun _ store ->
                        task {
                            let session = created store (settings, None, None, now, None)
                            use first = new CancellationTokenSource()
                            let interrupted = Error "History query interrupted."

                            Expect.equal
                                (store.QueryHistory(session, "SELECT 1", 30000, CancellationToken(true)))
                                interrupted
                                "already cancelled before admission"

                            let cancelled = startHistory store session historyScan first.Token
                            let timed = startHistory store session historyScan CancellationToken.None
                            do! waitForHistoryReaders store 0

                            let count = "SELECT count(*) FROM messages"
                            let queued = startHistory store session count CancellationToken.None
                            do! waitForHistoryReaders store 1
                            Expect.isFalse queued.IsCompleted "a third reader waits for a permit"
                            store.Append(session.id, user "concurrent", now) |> ignore
                            Expect.isFalse timed.IsCompleted "WAL writer committed during the scan"

                            use waiting = new CancellationTokenSource()
                            let cancelledWait = startHistory store session count waiting.Token
                            do! waitForHistoryReaders store 2
                            waiting.Cancel()
                            let! result = cancelledWait.WaitAsync(TimeSpan.FromSeconds 1.)
                            Expect.equal result interrupted "caller cancellation while both permits are held"

                            first.Cancel()
                            let! result = cancelled.WaitAsync(TimeSpan.FromSeconds 1.)
                            Expect.equal result interrupted "caller cancellation while executing"
                            let! result = queued.WaitAsync(TimeSpan.FromSeconds 1.)

                            Expect.equal
                                result
                                (Ok """{"columns":["count(*)"],"rows":[[1]],"truncated":false}""")
                                "the queued query reads the new commit"

                            let! result = timed.WaitAsync(TimeSpan.FromSeconds 3.)
                            Expect.equal result interrupted "two-second deadline for an unbounded scan"
                        })

                    testCaseTask "queued history scans share one deadline for admission and execution"
                    <| withStoreTask (fun _ store ->
                        task {
                            let session = created store (settings, None, None, now, None)

                            let scans =
                                [|
                                    for _ in 1..2 -> startHistory store session historyScan CancellationToken.None
                                |]

                            do! waitForHistoryReaders store 0

                            let scans =
                                Array.append scans [| startHistory store session historyScan CancellationToken.None |]

                            do! waitForHistoryReaders store 1
                            let! results = Task.WhenAll(scans).WaitAsync(TimeSpan.FromSeconds 3.5)

                            Expect.all
                                results
                                ((=) (Error "History query interrupted."))
                                "waiting does not restart the deadline"
                        })

                    testCaseTask "store.lock remains held while a continuation reader drains"
                    <| withStoreTask (fun directory store ->
                        task {
                            let session = created store (settings, None, None, now, None)

                            let entered =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            use release = new ManualResetEventSlim()
                            let deadline = TimeSpan.FromSeconds 5.

                            let reader =
                                Task.Run(fun () ->
                                    store.LatestStandaloneRoot(
                                        (fun _ ->
                                            entered.SetResult()
                                            Expect.isTrue (release.Wait deadline) "the match was released"
                                            true),
                                        CancellationToken.None
                                    ))

                            do! entered.Task.WaitAsync deadline
                            let close = Task.Run(fun () -> (store :> IDisposable).Dispose())

                            try
                                let! closed =
                                    Task.Run(fun () ->
                                        SpinWait.SpinUntil(
                                            (fun () ->
                                                store.QueryHistory(session, "SELECT 1", 64, CancellationToken.None) =
                                                    Error "Store is closed."),
                                            deadline
                                        ))

                                Expect.isTrue closed "the disposal admission gate closed"
                                Expect.isFalse close.IsCompleted "disposal waits for the continuation reader"

                                let canGetExclusive () =
                                    use _lock =
                                        File.Open(
                                            Path.Combine(directory, "store.lock"),
                                            FileMode.Open,
                                            FileAccess.ReadWrite,
                                            FileShare.None
                                        )

                                    ()

                                Expect.throwsT<IOException>
                                    canGetExclusive
                                    "maintenance cannot take the lock during the reader"
                            finally
                                release.Set()

                            let! selected = reader.WaitAsync deadline
                            Expect.equal selected (Some session.id) "admitted reader was allowed to finish"
                            do! close.WaitAsync deadline

                            use held =
                                File.Open(
                                    Path.Combine(directory, "store.lock"),
                                    FileMode.Open,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )

                            Expect.isTrue held.CanRead "maintenance can take the lock after disposal"
                        })

                    testCaseTask "disposing the store interrupts active and queued history readers"
                    <| withStoreTask (fun directory store ->
                        task {
                            let session = created store (settings, None, None, now, None)

                            let active =
                                [|
                                    for _ in 1..2 -> startHistory store session historyScan CancellationToken.None
                                |]

                            do! waitForHistoryReaders store 0

                            let queued =
                                [|
                                    for _ in 1..2 -> startHistory store session historyScan CancellationToken.None
                                |]

                            do! waitForHistoryReaders store 2
                            let readers = Array.append active queued

                            Expect.isTrue
                                (readers |> Array.forall (fun reader -> not reader.IsCompleted))
                                "all calls in flight"

                            use release = new ManualResetEventSlim()
                            let held = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let occupying =
                                Task.Run(fun () ->
                                    store.ReadTransaction(fun _ ->
                                        held.SetResult()

                                        Expect.isTrue (release.Wait(TimeSpan.FromSeconds 10.)) "read gate released"))

                            let deadline = TimeSpan.FromSeconds 3.

                            let disposing =
                                task {
                                    do! held.Task.WaitAsync deadline
                                    do! Task.Run(fun () -> (store :> IDisposable).Dispose())
                                }

                            let! results =
                                task {
                                    try
                                        let! results = Task.WhenAll(readers).WaitAsync deadline

                                        Expect.isFalse
                                            disposing.IsCompleted
                                            "connection disposal is waiting for the read gate"

                                        let! refused =
                                            Task
                                                .Run(fun () ->
                                                    store.QueryHistory(
                                                        session,
                                                        "SELECT 1",
                                                        30000,
                                                        CancellationToken.None
                                                    ))
                                                .WaitAsync(deadline)

                                        Expect.equal
                                            refused
                                            (Error "Store is closed.")
                                            "new readers can see closure without waiting for disposal"

                                        return results
                                    finally
                                        release.Set()
                                }

                            do! occupying.WaitAsync deadline
                            do! disposing.WaitAsync deadline

                            use exclusive =
                                File.Open(
                                    Path.Combine(directory, "store.lock"),
                                    FileMode.Open,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )

                            Expect.isTrue exclusive.CanRead "exclusive maintenance can acquire store.lock"

                            Expect.all
                                results
                                ((=) (Error "History query interrupted."))
                                "shutdown drained every reader"

                            Expect.equal
                                (store.QueryHistory(session, "SELECT 1", 30000, CancellationToken.None))
                                (Error "Store is closed.")
                                "calls after disposal are refused"
                        })

                    testCase "only unfinished tasks in open Sessions keep the host busy"
                    <| withStore (fun _ store ->
                        let model _ : ModelAdapter = failtest "no model request is expected"
                        use host = Host.Start(store, HostConfig.defaults store model [])
                        let root = host.CreateSession(store, settings) |> Result.defaultWith failtest
                        let child = created store (settings, Some root.id, None, now, None)
                        let closed = created store (settings, Some root.id, None, now, None)

                        let closedTurn =
                            store.Append(closed.id, assistant [ call "closed" ], now).message.id

                        store.CloseSessions([ closed.id ], DateTimeOffset.UtcNow) |> ignore

                        store.CreateTask(
                            closed.id,
                            call "closed",
                            (TaskState.Active ActiveTaskState.Pending),
                            closedTurn
                        )
                        |> ignore

                        let doneState = TaskState.Done(Outcome.Returned [])
                        issueTask store root.id (call "done") doneState |> ignore

                        Expect.isFalse (store.HasUnfinishedTasks()) "closed and done tasks are ignored"
                        Expect.isFalse (host.Busy()) "the host ignores those tasks"

                        let task =
                            issueTask store child.id (call "child") (TaskState.Active ActiveTaskState.Pending)

                        for state in
                            [
                                (TaskState.Active ActiveTaskState.Pending)
                                (TaskState.Active ActiveTaskState.Running)
                                (TaskState.Active(ActiveTaskState.WaitingForPermission child.settings.directory))
                                (TaskState.Active ActiveTaskState.WaitingForAnswer)
                            ] do
                            store.SetTaskState(task.id, state, now) |> ignore
                            Expect.isTrue (store.HasUnfinishedTasks()) "the child has unfinished work"
                            Expect.isTrue (host.Busy()) ("the host is busy for " + string<TaskState> state)

                        store.SetTaskState(task.id, doneState, now) |> ignore
                        Expect.isFalse (store.HasUnfinishedTasks()) "settled tasks are ignored"
                        Expect.isFalse (host.Busy()) "the host is idle after settlement")

                    testCase "appended messages form the active path and round-trip every body"
                    <| withStore (fun _ store ->
                        let session = created store (settings, None, Some "title", now, None)

                        let all =
                            [
                                user "hello"
                                assistant [ call "c1" ]
                                MessageBody.Result("c1", TaskReply.Started(TaskId "t1", FileRef "tasks/t1.out"))
                                MessageBody.Input(Source.Task(TaskId "t1"), [ Part.Saved(FileRef "f", "preview") ])
                                MessageBody.Result("c2", TaskReply.Finished(Outcome.Denied "no"))
                                MessageBody.Notice "interrupted"
                            ]

                        for body in all do
                            store.Append(session.id, body, now) |> ignore

                        Expect.equal (bodies (store.Path session.id)) all "path in order"
                        Expect.equal (store.Session session.id).Value.title (Some "title") "session stored")

                    testCase "a repeated client message ID returns the original message"
                    <| withSession (fun _ store session ->
                        let client =
                            {
                                id = "client-1"
                                nonInteractive = false
                                digest = "d1"
                            }

                        let first =
                            store.Queue(session.id, user "once", now, client) |> Result.defaultWith failtest

                        let again =
                            store.Queue(session.id, user "once", now, client) |> Result.defaultWith failtest

                        Expect.equal again first "same stored message and sequence"

                        match store.Received(session.id, "client-1") with
                        | Some(stored, digest) ->
                            Expect.equal stored first "received by identity"
                            Expect.equal digest (Some "d1") "digest recorded"
                        | None -> failtest "the request identity was not recorded"

                        Expect.isNone (store.Received(session.id, "other")) "unknown identity"
                        Expect.hasLength (store.AttachQueued session.id) 1 "admitted once"
                        Expect.hasLength (store.Path session.id) 1 "stored once")

                    testCase "queued input attaches after the head in arrival order"
                    <| withSession (fun _ store session ->
                        store.Append(session.id, user "first", now) |> ignore

                        store.Queue(
                            session.id,
                            user "queued 1",
                            now,
                            {
                                id = "q1"
                                nonInteractive = false
                                digest = "a"
                            }
                        )
                        |> ignore

                        store.Queue(
                            session.id,
                            user "queued 2",
                            now,
                            {
                                id = "q2"
                                nonInteractive = false
                                digest = "b"
                            }
                        )
                        |> ignore

                        store.Append(session.id, assistant [], now) |> ignore

                        Expect.isTrue (store.HasQueued session.id) "queued input waits"
                        Expect.hasLength (store.Path session.id) 2 "queued input is not in the path"

                        let first = store.AttachQueued session.id |> List.exactlyOne
                        Expect.equal first.message.body (user "queued 1") "first activation"
                        Expect.isEmpty (store.AttachQueued session.id) "next submission waits"
                        store.FinishUnanswered(first.message.id, false)
                        let second = store.AttachQueued session.id |> List.exactlyOne
                        Expect.equal second.message.body (user "queued 2") "next activation"

                        Expect.equal
                            (bodies (store.Path session.id))
                            [ user "first"; assistant []; user "queued 1"; user "queued 2" ]
                            "attached after the head"

                        Expect.isFalse (store.HasQueued session.id) "nothing left")

                    testCase "moving the head branches the tree without losing messages"
                    <| withSession (fun _ store session ->
                        let first = store.Append(session.id, user "one", now)
                        store.Append(session.id, user "two", now) |> ignore
                        store.MoveHead(session.id, Some first.message.id)
                        store.Append(session.id, user "edited", now) |> ignore

                        Expect.equal (bodies (store.Path session.id)) [ user "one"; user "edited" ] "new branch"

                        Expect.equal
                            ((store.Log session.id
                              |> List.filter (fun stored -> not stored.queued)
                              |> List.map (fun stored -> stored.message.id, stored.message)
                              |> Map.ofList))
                                .Count
                            3
                            "old branch retained")

                    testCase "branch membership follows the head through parents"
                    <| withSession (fun _ store session ->
                        let other = created store (settings, None, None, now, None)
                        let first = store.Append(session.id, user "one", now).message.id
                        let abandoned = store.Append(session.id, user "two", now).message.id
                        store.MoveHead(session.id, Some first)
                        let head = store.Append(session.id, user "edited", now).message.id
                        let foreign = store.Append(other.id, user "elsewhere", now).message.id

                        let queued =
                            store.Queue(session.id, user "later", now) |> Result.defaultWith failtest

                        Expect.isTrue (store.IsOnBranch(session.id, head)) "the head is on the branch"
                        Expect.isTrue (store.IsOnBranch(session.id, first)) "the head's parent is on the branch"
                        Expect.isFalse (store.IsOnBranch(session.id, abandoned)) "the abandoned branch is excluded"

                        Expect.isFalse (store.IsOnBranch(session.id, foreign)) "another Session's message is excluded"

                        Expect.isFalse (store.IsOnBranch(session.id, queued.message.id)) "queued input is excluded"
                        store.MoveHead(session.id, None)
                        Expect.isFalse (store.IsOnBranch(session.id, first)) "an empty branch has no members")

                    testCase "a chosen Session ID is kept and the log carries sequences and queued flags"
                    <| withStore (fun _ store ->
                        let session = created store (settings, None, None, now, Some(SessionId "chosen"))
                        Expect.equal session.id (SessionId "chosen") "chosen ID"

                        Expect.isError
                            (store.CreateSession(settings, SessionLineage.Root None, None, now, SessionId "../x"))
                            "an ID that is not a plain file name is refused"

                        Expect.isError
                            (store.CreateSession(settings, SessionLineage.Root None, None, now, SessionId "chosen"))
                            "a used ID is refused"

                        let first = store.Append(session.id, user "one", now)

                        let queued =
                            store.Queue(session.id, user "later", now) |> Result.defaultWith failtest

                        let log = store.Log session.id

                        Expect.equal log [ first; queued ] "insertions return the same sequences and flags as the log"

                        Expect.equal (log |> List.map _.queued) [ false; true ] "queued flag"
                        Expect.isTrue (log[0].sequence < log[1].sequence) "sequences increase"
                        let attached = store.AttachQueued session.id |> List.exactlyOne
                        Expect.equal attached.sequence queued.sequence "attaching input keeps its sequence"
                        Expect.equal attached.message.parent (Some first.message.id) "input follows the prior head"
                        Expect.isFalse attached.queued "attached input clears its flag"

                        Expect.equal (store.Log session.id) [ first; attached ] "the attached record matches the log")

                    testCaseTask "observing a Session keeps the log and tasks consistent while queued input attaches"
                    <| withStoreTask (fun _ store ->
                        task {
                            let session = created store (settings, None, None, now, None)
                            let issued = store.Append(session.id, assistant [ call "pending" ], now)

                            let record =
                                store.CreateTask(
                                    session.id,
                                    call "pending",
                                    (TaskState.Active ActiveTaskState.Pending),
                                    issued.message.id
                                )

                            let current = store.Session session.id |> Option.get

                            let queued =
                                store.Queue(session.id, user "first", now) |> Result.defaultWith failtest

                            Expect.isNone (store.Observe(SessionId "missing")) "a missing Session has no snapshot"

                            Expect.equal
                                (store.Observe session.id)
                                (Some(current, [ issued; queued ], [ record ]))
                                "the first input is visible before it attaches"

                            let start =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let writing =
                                task {
                                    do! start.Task
                                    store.AttachQueued session.id |> ignore

                                    for _ in 2..64 do
                                        store.Queue(session.id, user "next", now)
                                        |> Result.defaultWith failtest
                                        |> ignore

                                        store.AttachQueued session.id |> ignore
                                }

                            let observe () =
                                let current, log, tasks = store.Observe(session.id) |> Option.get

                                let head =
                                    log
                                    |> List.tryFindBack (fun stored -> not stored.queued)
                                    |> Option.map _.message.id

                                Expect.equal current.head head "the head is the latest attached input in this snapshot"

                                Expect.equal tasks [ record ] "the Session's task is visible throughout"
                                log

                            let reading =
                                task {
                                    start.SetResult()

                                    for _ in 1..256 do
                                        observe () |> ignore
                                }

                            let! _ = Task.WhenAll [| writing; reading |]
                            let log = observe ()
                            Expect.hasLength log 65 "the final snapshot includes the issuing turn and every input"
                            Expect.isFalse (List.exists _.queued log) "all inputs are attached"
                        })

                    testCase "read methods see committed data while another connection holds the writer lock"
                    <| withStore (fun directory store ->
                        let root = created store (settings, None, Some "committed", now, None)
                        let message = store.Append(root.id, assistant [ call "pending" ], now)

                        let client =
                            {
                                id = "receipt"
                                nonInteractive = false
                                digest = "digest"
                            }

                        let queued =
                            store.Queue(root.id, user "queued", now, client) |> Result.defaultWith failtest

                        let record =
                            store.CreateTask(
                                root.id,
                                call "pending",
                                (TaskState.Active ActiveTaskState.Pending),
                                message.message.id
                            )

                        let database = Path.Combine(directory, "galatea.sqlite")
                        use writer = new SqliteConnection($"Data Source=%s{database};Pooling=False")
                        writer.Open()
                        use transaction = writer.BeginTransaction(deferred = false)
                        use change = writer.CreateCommand()
                        change.Transaction <- transaction
                        change.CommandText <- "UPDATE sessions SET title = 'uncommitted';"
                        change.ExecuteNonQuery() |> ignore

                        Expect.equal ((store.Session root.id).Value.title) root.title "session sees committed title"

                        Expect.equal
                            (store.Sessions() |> List.map _.title)
                            [ root.title ]
                            "sessions see committed title"

                        Expect.isTrue (store.HasQueued root.id) "queued message is visible"

                        Expect.equal
                            ((store.Log root.id
                              |> List.filter (fun stored -> not stored.queued)
                              |> List.map (fun stored -> stored.message.id, stored.message)
                              |> Map.ofList))
                            (Map.ofList [ message.message.id, message.message ])
                            "messages are visible"

                        Expect.equal (store.Path root.id) [ message.message ] "path is visible"
                        Expect.equal (store.LatestSequence root.id) queued.sequence "latest sequence is visible"
                        Expect.equal (store.Log root.id) [ message; queued ] "log is visible"
                        Expect.equal (store.Task record.id) (Some record) "task is visible"
                        Expect.equal (store.Tasks root.id) [ record ] "tasks are visible"

                        Expect.equal
                            (store.Received(root.id, client.id))
                            (Some(queued, Some client.digest))
                            "receipt is visible")

                    testCase "recovery settles interrupted tasks without replaying them"
                    <| withSession (fun _ store session ->
                        store.Append(session.id, user "go", now) |> ignore

                        let issued =
                            store
                                .Append(session.id, assistant [ call "bg"; call "running"; call "waiting" ], now)
                                .message.id

                        let background =
                            store.CreateTask(session.id, call "bg", (TaskState.Active ActiveTaskState.Running), issued)

                        store.SetTaskState(background.id, (TaskState.Active ActiveTaskState.Running), now)
                        |> ignore

                        store.Append(
                            session.id,
                            MessageBody.Result("bg", TaskReply.Started(background.id, background.output)),
                            now
                        )
                        |> ignore

                        let running =
                            store.CreateTask(
                                session.id,
                                call "running",
                                (TaskState.Active ActiveTaskState.Running),
                                issued
                            )

                        store.CreateTask(
                            session.id,
                            call "waiting",
                            (TaskState.Active(ActiveTaskState.WaitingForPermission settings.directory)),
                            issued
                        )
                        |> ignore

                        Recovery.recover store [ session ] now

                        let path = bodies (store.Path session.id)

                        Expect.contains
                            path
                            (MessageBody.Result(
                                "running",
                                TaskReply.Finished(Outcome.Unknown "The host stopped before this task finished.")
                            ))
                            "unpaired running call is unknown"

                        Expect.contains
                            path
                            (MessageBody.Result("waiting", TaskReply.Finished Outcome.Cancelled))
                            "unpaired waiting call is cancelled"

                        Expect.contains
                            path
                            (MessageBody.Input(
                                Source.Task background.id,
                                [ Part.Text "The host stopped before this task finished." ]
                            ))
                            "started background task notifies"

                        Expect.isTrue
                            (store.Tasks session.id
                             |> List.forall (fun task ->
                                 match task.state with
                                 | TaskState.Done _ -> true
                                 | _ -> false))
                            "every task is settled"

                        Expect.equal
                            (store.Task running.id).Value.state
                            (TaskState.Done(Outcome.Unknown "The host stopped before this task finished."))
                            "running task record")

                    testCase "recovery keeps completed outcomes and reports only missing background results"
                    <| withSession (fun _ store session ->
                        let result =
                            Outcome.Returned [ Part.Text "done"; Part.Saved(FileRef "results/file", "preview") ]

                        let issued =
                            store.Append(session.id, assistant [ call "bg"; call "queued" ], now).message.id

                        let background =
                            store.CreateTask(session.id, call "bg", TaskState.Done result, issued)

                        let queued =
                            store.CreateTask(session.id, call "queued", TaskState.Done result, issued)

                        for task in [ background; queued ] do
                            store.Append(
                                session.id,
                                MessageBody.Result(task.callId, TaskReply.Started(task.id, task.output)),
                                now
                            )
                            |> ignore

                        store.Queue(
                            session.id,
                            MessageBody.Input(Source.Task queued.id, [ Part.Text "already queued" ]),
                            now
                        )
                        |> ignore

                        store.Append(session.id, MessageBody.Summary "past background handles", now)
                        |> ignore

                        let inlineTask =
                            issueTask store session.id (call "latest") (TaskState.Active ActiveTaskState.Running)

                        store.SetTaskState(inlineTask.id, TaskState.Done result, now) |> ignore

                        Recovery.recover store [ session ] now
                        let path = bodies (store.Path session.id)
                        Recovery.recover store [ session ] now
                        Expect.equal (bodies (store.Path session.id)) path "recovery is idempotent"

                        Expect.contains
                            path
                            (MessageBody.Result("latest", TaskReply.Finished result))
                            "real inline result"

                        Expect.contains
                            path
                            (MessageBody.Input(Source.Task background.id, Loop.describeOutcome background result))
                            "real background result including saved references"

                        Expect.isFalse
                            (path
                             |> List.exists (function
                                 | MessageBody.Input(Source.Task id, _) -> id = queued.id
                                 | _ -> false))
                            "the already queued notification is not duplicated"

                        Expect.equal
                            (store.Task inlineTask.id).Value.finishedAt
                            (Some now)
                            "finished timestamp is retained")

                    testCase "compaction preserves the initiating turn of copied agent input"
                    <| withSession (fun _ store parent ->
                        let origin = store.Append(parent.id, assistant [], now).message.id

                        let child =
                            store.SeedAgentChild(settings, parent.id, origin, "child work", now, SpawnContext.Fresh)
                            |> Result.defaultWith failtest

                        let input = store.AttachQueued child.id |> List.exactlyOne
                        store.AppendSummary(child.id, None, "summary", [ input.message ], now) |> ignore
                        let copied = store.Path child.id |> List.last

                        Expect.notEqual copied.id input.message.id "compaction creates a new message"

                        Expect.equal
                            copied.body
                            input.message.body
                            "The copied input retains the agent source and prompt."

                        Expect.contains
                            (store.AgentInputs child.id
                             |> List.map (fun (input, origin) -> input.message.id, origin))
                            (copied.id, Some origin)
                            "the copied input still names the parent turn")

                    testCase "recovery preserves the right outcome when the provider reuses a call ID"
                    <| withSession (fun _ store session ->
                        let reused = call "reused"
                        let previous = Outcome.Returned [ Part.Text "old result" ]
                        let current = Outcome.Returned [ Part.Text "new result" ]

                        let first = store.Append(session.id, assistant [ reused ], now).message.id

                        store.CreateTask(session.id, reused, TaskState.Done previous, turn = first)
                        |> ignore

                        store.Append(session.id, MessageBody.Result(reused.id, TaskReply.Finished previous), now)
                        |> ignore

                        store.Append(session.id, assistant [ reused ], now) |> ignore
                        Recovery.recover store [ session ] now

                        Expect.equal
                            (store.Path session.id |> List.last |> _.body)
                            (MessageBody.Result(reused.id, TaskReply.Finished Outcome.Cancelled))
                            "the second call never started"

                        let third = store.Append(session.id, assistant [ reused ], now).message.id

                        store.CreateTask(session.id, reused, TaskState.Done current, turn = third)
                        |> ignore

                        Recovery.recover store [ session ] now

                        Expect.equal
                            (store.Path session.id |> List.last |> _.body)
                            (MessageBody.Result(reused.id, TaskReply.Finished current))
                            "the third call finished before its result was paired")

                    testCase "recovery rolls back task settlement and results when a notice fails to write"
                    <| withSession (fun directory store session ->
                        let running =
                            issueTask store session.id (call "running") (TaskState.Active ActiveTaskState.Running)

                        let before = store.Path session.id

                        use db =
                            new SqliteConnection(
                                SqliteConnectionStringBuilder(
                                    DataSource = Path.Combine(directory, "galatea.sqlite"),
                                    Pooling = false
                                )
                                    .ToString()
                            )

                        db.Open()
                        use command = db.CreateCommand()

                        command.CommandText <-
                            """CREATE TRIGGER refuse_notice BEFORE INSERT ON messages
                               WHEN instr(NEW.body, 'recovery notice') > 0
                               BEGIN SELECT RAISE(ABORT, 'recovery write refused'); END;"""

                        command.ExecuteNonQuery() |> ignore

                        let plan =
                            {
                                settle = [ running.id, Outcome.Unknown Recovery.interrupted ]
                                results = [ "running", TaskReply.Finished(Outcome.Unknown Recovery.interrupted) ]
                                notices = [ running.id, [ Part.Text "recovery notice" ] ]
                            }

                        let recover () =
                            store.Recover(session.id, (fun _ _ -> plan), now) |> ignore

                        Expect.throwsT<SqliteException> recover "notice write fails"

                        Expect.equal
                            (store.Task running.id).Value.state
                            (TaskState.Active ActiveTaskState.Running)
                            "settlement rolled back"

                        Expect.equal (store.Path session.id) before "inserted result and head update rolled back"
                        Expect.hasLength (store.Log session.id) before.Length "no detached result remains"
                        Expect.hasLength (store.RecoveryCandidates()) 1 "failed recovery left its marker"

                        command.CommandText <- "DROP TRIGGER refuse_notice;"
                        command.ExecuteNonQuery() |> ignore
                        recover ()
                        Expect.hasLength (store.Path session.id) (before.Length + 2) "retry commits both messages"
                        Expect.isEmpty (store.RecoveryCandidates()) "successful recovery cleared its marker"

                        Expect.equal
                            (store.Task running.id).Value.state
                            (TaskState.Done(Outcome.Unknown Recovery.interrupted))
                            "retry settles task")

                    testCase "recovery pairs a queued background report with its original handle"
                    <| withSession (fun _ store session ->
                        let issued =
                            store.Append(session.id, assistant [ call "work"; call "prompt" ], now).message

                        let background =
                            store.CreateTask(session.id, call "work", TaskState.Done(Outcome.Returned []), issued.id)

                        let waiting =
                            store.CreateTask(
                                session.id,
                                call "prompt",
                                (TaskState.Active ActiveTaskState.WaitingForAnswer),
                                issued.id
                            )

                        let report = MessageBody.Input(Source.Task background.id, [ Part.Text "completed" ])
                        store.Queue(session.id, report, now) |> Result.defaultWith failtest |> ignore

                        Recovery.recover store (store.RecoveryCandidates()) now
                        store.AttachQueued session.id |> ignore

                        Expect.equal
                            (store.Path session.id |> List.map _.body)
                            [
                                issued.body
                                MessageBody.Result("work", TaskReply.Started(background.id, background.output))
                                MessageBody.Result("prompt", TaskReply.Finished Outcome.Cancelled)
                                report
                            ]
                            "the handle and its single report are preserved in order"

                        Expect.equal
                            (store.Task waiting.id).Value.state
                            (TaskState.Done Outcome.Cancelled)
                            "open prompt is cancelled")

                    testCase "backup and validated restore stages reject overlapping paths"
                    <| fun () ->
                        withDirectory (fun directory ->
                            let source = Path.Combine(directory, "source")

                            let original =
                                use store = Store.Open source
                                let session = created store (settings, None, None, now, None)
                                store.Append(session.id, user "retained", now) |> ignore
                                session.id

                            let nested = Path.Combine(source, "sessions", "backup")

                            for destination in [ source; nested; directory ] do
                                Expect.isError (Backup.stage StoreCopy.Snapshot source destination) destination

                            Expect.isFalse (Directory.Exists nested) "overlap is refused before writing"

                            let alias = Path.Combine(directory, "alias")
                            Directory.CreateSymbolicLink(alias, Path.Combine(source, "sessions")) |> ignore
                            let destination = Path.Combine(alias, "backup")

                            Expect.isError
                                (Backup.stage StoreCopy.Snapshot source destination)
                                "alias enters the source tree"

                            Expect.isFalse (Directory.Exists destination) "aliased overlap is refused before writing"

                            let backup =
                                Directory.CreateDirectory(Path.Combine(directory, "backup;copy")).FullName

                            Expect.isOk (Backup.stage StoreCopy.Snapshot source backup) "a sibling backup succeeds"

                            for destination in [ backup; Path.Combine(backup, "restore"); directory ] do
                                Expect.isError (Backup.stage StoreCopy.Restore backup destination) destination

                            let stage = Directory.CreateDirectory(Path.Combine(directory, "stage")).FullName

                            Expect.isOk
                                (Backup.stage StoreCopy.Restore backup stage)
                                "validated restore stage succeeds"

                            use restored = Store.Open stage
                            Expect.equal (bodies (restored.Path original)) [ user "retained" ] "history was copied")

                    testCase "deleting a Session removes its descendants and files"
                    <| withSession (fun _ store root ->
                        let child = created store (settings, Some root.id, None, now, None)
                        let keep = created store (settings, None, None, now, None)
                        Expect.equal child.root root.id "child shares the root"
                        store.Append(child.id, user "child", now) |> ignore

                        issueTask store child.id (call "c") (TaskState.Active ActiveTaskState.Pending)
                        |> ignore

                        let files = store.SessionDirectory child.id
                        Directory.CreateDirectory files |> ignore

                        Expect.sequenceEqual
                            (store.DeleteSeededSession root.id)
                            [ root.id; child.id ]
                            "deleted subtree IDs"

                        Expect.isNone (store.Session root.id) "root removed"
                        Expect.isNone (store.Session child.id) "child removed"
                        Expect.isFalse (Directory.Exists files) "files removed"
                        Expect.isSome (store.Session keep.id) "other Sessions remain")

                    testCase "only flagged Sessions need recovery and cleanup verifies the active branch"
                    <| withStore (fun directory store ->
                        let create () =
                            created store (settings, None, None, now, None)

                        let clean, unfinished, unpaired, unreported =
                            create (), create (), create (), create ()

                        let candidates () =
                            store.RecoveryCandidates() |> List.map _.id |> Set.ofList

                        let unusedPlan _ _ : RecoveryPlan =
                            failtest "clean or unfinished Sessions must skip the planner"

                        let cleanTurn = store.Append(clean.id, assistant [], now).message.id
                        store.TryMarkClean(clean.id, unusedPlan)
                        Expect.isEmpty (candidates ()) "a plain assistant turn is clean"

                        let pending =
                            issueTask store unfinished.id (call "pending") (TaskState.Active ActiveTaskState.Pending)

                        store.TryMarkClean(unfinished.id, unusedPlan)
                        let issued = store.Append(unpaired.id, assistant [ call "call" ], now).message
                        let finished = Outcome.Returned [ Part.Text "complete" ]

                        let task =
                            issueTask store unreported.id (call "background") (TaskState.Done finished)

                        store.Append(
                            unreported.id,
                            MessageBody.Result(task.callId, TaskReply.Started(task.id, task.output)),
                            now
                        )
                        |> ignore

                        store.TryMarkClean(unpaired.id, Recovery.plan)
                        store.TryMarkClean(unreported.id, Recovery.plan)

                        Expect.equal
                            (candidates ())
                            (Set.ofList [ unfinished.id; unpaired.id; unreported.id ])
                            "each cause independently marks its Session dirty"

                        store.Queue(unreported.id, MessageBody.Input(Source.Task task.id, []), now)
                        |> Result.defaultWith failtest
                        |> ignore

                        store.TryMarkClean(unreported.id, Recovery.plan)
                        Expect.isFalse ((candidates ()).Contains unreported.id) "a queued report is sufficient"

                        let recoveredAt = now.AddSeconds 1.
                        Recovery.recover store (store.RecoveryCandidates()) recoveredAt

                        Expect.equal (store.Task pending.id).Value.state (TaskState.Done Outcome.Cancelled) "settled"

                        Expect.isEmpty (candidates ()) "a restart has no remaining candidates"

                        let metadata = listedSession store unpaired.id

                        Expect.equal metadata.lastActivityAt recoveredAt "recovery appends advance activity"
                        let abandoned = (store.Session unpaired.id).Value.head.Value
                        store.MoveHead(unpaired.id, Some issued.id)
                        invalidateBody directory abandoned
                        invalidateBody directory cleanTurn
                        Expect.equal (candidates ()) (Set.singleton unpaired.id) "rewind exposed an unpaired call"

                        store.TryMarkClean(unpaired.id, Recovery.plan)

                        Expect.equal (candidates ()) (Set.singleton unpaired.id) "the exposed call still needs pairing"

                        let model _ : ModelAdapter =
                            failtest "startup must not make a model request"

                        use _host = recoverHost (store, HostConfig.defaults store model [])
                        Expect.isEmpty (candidates ()) "startup skipped the clean Session and abandoned message"

                        Expect.equal
                            (store.Path unpaired.id |> List.last |> _.parent)
                            (Some issued.id)
                            "repaired on the active branch")

                    testCase "metadata lists preserve compaction and rewind previews and indexed activity"
                    <| withSession (fun directory store root ->
                        let child = created store (settings, Some root.id, None, now, None)
                        let closed = created store (settings, Some root.id, None, now, None)
                        let child = (store.Session child.id).Value
                        let other = created store (settings, None, None, now, None)

                        Expect.equal
                            (store.DirectChildren root.id |> Set.ofList)
                            (set [ child; closed ])
                            "only direct children"

                        Expect.isEmpty (store.DirectChildren other.id) "unrelated root has no children"

                        let append (session: Session) seconds body =
                            store.Append(session.id, body, now.AddSeconds seconds).message

                        let rows includeClosed = listedSessions store includeClosed

                        let row id = listedSession store id

                        Expect.equal (row root.id).lastActivityAt now "creation stamps empty Sessions"
                        let first = append root 1. (user "original preview")
                        let answer = append root 2. (assistant [ call "wait"; call "done" ])

                        let latest =
                            store.AppendSummary(root.id, Some answer.id, "summary", [], now.AddSeconds 3.)
                            |> List.exactlyOne

                        Expect.equal
                            (row root.id).firstUserParts
                            (Some [ Part.Text "original preview" ])
                            "compaction preview"

                        Expect.equal (row root.id).lastActivityAt latest.message.at "summary moves activity"

                        append root 4. (user "discarded") |> ignore
                        store.MoveHead(root.id, Some first.id)
                        Expect.equal (row root.id).lastActivityAt first.at "rewind restores activity to the head"

                        Expect.equal
                            (row root.id).firstUserParts
                            (Some [ Part.Text "original preview" ])
                            "rewound preview"

                        store.MoveHead(root.id, None)

                        Expect.contains
                            (store.Log root.id |> List.map _.message)
                            answer
                            "the log retains the abandoned assistant answer"

                        Expect.equal (row root.id).lastActivityAt now "empty rewind restores creation time"
                        Expect.isNone (row root.id).firstUserParts "abandoned input cannot supply a preview"

                        store.Queue(root.id, user "queued preview", now.AddSeconds 5.)
                        |> Result.defaultWith failtest
                        |> ignore

                        let pending =
                            store.CreateTask(
                                root.id,
                                call "wait",
                                (TaskState.Active ActiveTaskState.WaitingForAnswer),
                                answer.id
                            )

                        let doneState = TaskState.Done Outcome.Cancelled
                        store.CreateTask(root.id, call "done", doneState, answer.id) |> ignore

                        Expect.equal
                            ((row root.id).unfinishedTasks |> List.map TaskRecord.toTask)
                            [ pending ]
                            "only unfinished tasks"

                        Expect.equal
                            (row root.id).firstUserParts
                            (Some [ Part.Text "queued preview" ])
                            "queued preview"

                        store.SetTaskState(pending.id, doneState, now) |> ignore
                        Expect.isEmpty (row root.id).unfinishedTasks "settled tasks leave the unfinished list"

                        Expect.isError
                            (store.QueueFromAgent(
                                TaskId(System.Guid.NewGuid().ToString("N")),
                                child.id,
                                answer.id,
                                root.id,
                                "work",
                                now.AddSeconds 4.
                            ))
                            "abandoned turn"

                        let current = append root 5. (assistant [])

                        store.QueueFromAgent(
                            TaskId(System.Guid.NewGuid().ToString("N")),
                            child.id,
                            current.id,
                            root.id,
                            "work",
                            now.AddSeconds 4.
                        )
                        |> Result.defaultWith failtest
                        |> ignore

                        Expect.equal (row child.id).lastActivityAt (now.AddSeconds 4.) "agent input stamps activity"

                        append closed 6. (user "closed") |> ignore
                        let closedTurn = append closed 7. (assistant [])
                        store.CloseSessions([ closed.id ], DateTimeOffset.UtcNow) |> ignore
                        invalidateBody directory closedTurn.id

                        Expect.equal
                            (rows false |> List.map (fun item -> item.session.id))
                            [ root.id; child.id; other.id ]
                            "closed transcripts are never decoded by an open-only snapshot"

                        Expect.equal
                            (rows true |> List.map (fun item -> item.session.id))
                            [ closed.id; root.id; child.id; other.id ]
                            "all idle and closed rows follow activity")

                    testCase "the persisted user preview follows attached, rewound, forked, and compacted branches"
                    <| withSession (fun directory store root ->
                        let child = created store (settings, Some root.id, None, now, None)
                        let before = store.Append(root.id, MessageBody.Notice "before input", now)

                        let preview (session: Session) expected =
                            Expect.equal (listedSession store session.id).firstUserParts expected "summary preview"

                        let first = Some [ Part.Text "first" ]
                        let queued = store.Queue(root.id, user "first", now) |> Result.defaultWith failtest
                        preview root first
                        store.AttachQueued root.id |> ignore
                        preview root first

                        let following = store.Append(root.id, user "new branch input", now)

                        store.AppendSummary(root.id, Some queued.message.id, "summary", [ following.message ], now)
                        |> ignore

                        preview root first

                        let fork = forkRoot store root
                        preview fork first

                        store.MoveHead(root.id, Some before.message.id)
                        preview root None
                        let second = Some [ Part.Text "second" ]

                        store.Queue(root.id, user "second", now)
                        |> Result.defaultWith failtest
                        |> ignore

                        store.AttachQueued root.id |> ignore
                        preview root second

                        store.UpdateSession(root.id, fun current -> { current with closed = true })
                        |> ignore

                        Expect.equal
                            (store.OpenRootSessions() |> List.map _.id)
                            [ fork.id ]
                            "open roots exclude closed roots and children"

                        preview child None

                        (store :> IDisposable).Dispose()
                        use reopened = Store.Open directory

                        Expect.equal (listedSession reopened root.id).firstUserParts second "preview persisted")

                    testCase "clean marking agrees with full recovery across an older background handle and rewinds"
                    <| withSession (fun _ store session ->
                        let task =
                            issueTask store session.id (call "background") (TaskState.Done Outcome.Cancelled)

                        let started =
                            store.Append(
                                session.id,
                                MessageBody.Result(task.callId, TaskReply.Started(task.id, task.output)),
                                now
                            )

                        let latest = store.Append(session.id, assistant [ call "latest" ], now)

                        let paired =
                            store.Append(
                                session.id,
                                MessageBody.Result("latest", TaskReply.Finished Outcome.Cancelled),
                                now
                            )

                        let compareWithRecovery () =
                            let active = store.ActiveBranch session.id
                            let reports = store.Log session.id |> List.filter _.queued |> List.map _.message
                            let full = Recovery.plan (store.Tasks session.id) (active @ reports)

                            let dirty =
                                not (full.settle.IsEmpty && full.results.IsEmpty && full.notices.IsEmpty)

                            store.TryMarkClean(session.id, Recovery.plan)

                            Expect.equal
                                (store.RecoveryCandidates()
                                 |> List.exists (fun current -> current.id = session.id))
                                dirty
                                "recovery flag matches full plan"

                        compareWithRecovery ()

                        store.Queue(session.id, MessageBody.Input(Source.Task task.id, []), now)
                        |> Result.defaultWith failtest
                        |> ignore

                        compareWithRecovery ()
                        store.AttachQueued session.id |> ignore
                        store.MoveHead(session.id, Some paired.message.id)
                        compareWithRecovery ()
                        store.MoveHead(session.id, Some latest.message.id)
                        compareWithRecovery ()
                        store.MoveHead(session.id, Some started.message.id)
                        compareWithRecovery ()
                        store.MoveHead(session.id, None)
                        compareWithRecovery ())

                    testCase "selectors persist in SQLite across opens"
                    <| fun () ->
                        withDirectory (fun directory ->
                            let session =
                                use store = Store.Open directory

                                use host =
                                    Host.Start(
                                        store,
                                        HostConfig.defaults store (fun _ -> failtest "unexpected model call") []
                                    )

                                host.CreateSession(store, settings, selector = "my-selector")
                                |> Result.defaultWith failtest

                            use store = Store.Open directory

                            Expect.equal
                                (store.Session session.id |> Option.bind _.selector)
                                (Some "my-selector")
                                "reopened selector"

                            Expect.isFalse
                                (File.Exists(Path.Combine(store.SessionDirectory session.id, "selector")))
                                "no selector sidecar")

                    testCase "default and explicit child workspace authority persist across opens"
                    <| fun () ->
                        withDirectory (fun directory ->
                            let parent, readOnly =
                                use store = Store.Open directory

                                let parent =
                                    store.CreateSession(settings, SessionLineage.Root None, None, now)
                                    |> Result.defaultWith failtest

                                let child =
                                    store.CreateSession(
                                        { settings with
                                            workspace = Workspace.Dir("/work", WorkspaceAccess.ReadOnly)
                                        },
                                        SessionLineage.Child(
                                            parent.id,
                                            store.Append(parent.id, MessageBody.Notice "spawn", now).message.id
                                        ),
                                        None,
                                        now
                                    )
                                    |> Result.defaultWith failtest

                                parent, child

                            let writable =
                                use store = Store.Open directory

                                Expect.isFalse
                                    (Workspace.isWritable readOnly.settings.workspace)
                                    "workspace authority defaults to read-only"

                                Expect.equal
                                    (store.Session readOnly.id)
                                    (Some readOnly)
                                    "read-only mode survives reopening"

                                let origin = store.Append(parent.id, MessageBody.Notice "spawn", now).message.id

                                store.SeedAgentChild(
                                    { settings with
                                        workspace = Workspace.Dir("/work/child", WorkspaceAccess.ReadWrite)
                                    },
                                    parent.id,
                                    origin,
                                    "work",
                                    now,
                                    SpawnContext.Fresh
                                )
                                |> Result.defaultWith failtest

                            use store = Store.Open directory

                            Expect.isTrue
                                (Workspace.isWritable writable.settings.workspace)
                                "workspace authority was granted"

                            Expect.equal
                                (store.Session writable.id)
                                (Some writable)
                                "mode and binding survive reopening")

                    testCase "a future schema version is refused without changing its database"
                    <| fun () ->
                        withDirectory (fun directory ->
                            Directory.CreateDirectory directory |> ignore
                            let database = Path.Combine(directory, "galatea.sqlite")

                            withSqlite directory (fun connection ->
                                execSqlite
                                    connection
                                    ($"PRAGMA user_version = {StoreSchema.schemaVersion + 1L};"
                                     + """
                                CREATE TABLE preserved(value TEXT);
                                INSERT INTO preserved VALUES ('keep');
                                """))

                            let before = File.ReadAllBytes database

                            try
                                use _store = Store.Open directory
                                failtest "a future store version must be refused"
                            with :? InvalidDataException as error ->
                                Expect.stringContains
                                    error.Message
                                    $"version {StoreSchema.schemaVersion + 1L} does not match this build ({StoreSchema.schemaVersion})"
                                    "version refusal"

                            Expect.equal
                                (File.ReadAllBytes database)
                                before
                                "the database and its journal mode are unchanged")
                ]
        ]
