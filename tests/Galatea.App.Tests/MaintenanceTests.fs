module Galatea.App.MaintenanceTests

open Galatea.Core
open System
open System.IO
open Expecto
open Microsoft.Data.Sqlite
open Galatea.App.Fixtures
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Transport
open Galatea.Agent.StoreFixture

[<Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)>]
extern int private mkfifo(string path, uint32 mode)

let private settings: Galatea.Agent.Settings =
    {
        providerProfile = None
        instructions = None
        model = "fixture"
        effort = None
        workspace = Galatea.Agent.Workspace.Dir("/work", WorkspaceAccess.ReadWrite)
        extraDirs = []
        profile = None
        rawPrompt = false
        tools = Set.empty
        mode = PermissionMode.Default
        escalation = EscalationPolicy.Ask
    }

/// A store with one Session, one message, and one Session file.
let private seed (source: string) =
    use store = Galatea.Agent.Store.Open(Path.Combine(source, "agent"))

    let session =
        store.CreateSession(settings, Galatea.Agent.SessionLineage.Root None, Some "kept", DateTimeOffset.UtcNow)
        |> Result.defaultWith failtest

    store.Append(
        session.id,
        Galatea.Agent.MessageBody.Input(Galatea.Agent.Source.User, [ Galatea.Agent.Part.Text "hello" ]),
        DateTimeOffset.UtcNow
    )
    |> ignore

    let files = Path.Combine(store.SessionDirectory session.id, "files")
    Directory.CreateDirectory files |> ignore
    File.WriteAllText(Path.Combine(files, "note.txt"), "bytes")
    session.id

let private seedWorkspaces home paths =
    use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

    for path in paths do
        let workspace = Galatea.Agent.Workspace.Dir(path, WorkspaceAccess.ReadWrite)

        store.CreateSession(
            { settings with workspace = workspace },
            Galatea.Agent.SessionLineage.Root None,
            None,
            DateTimeOffset.UtcNow
        )
        |> ok
        |> ignore

let private writeMemory home workspace (text: string) =
    let path = ProjectMemory.path home workspace
    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
    File.WriteAllText(path, text)
    path

let private snapshotTree root =
    Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
    |> Seq.append [ root ]
    |> Seq.sort
    |> Seq.map (fun path ->
        let content =
            if File.Exists path then
                Some(File.ReadAllBytes path)
            else
                None

        Path.GetRelativePath(root, path), File.GetUnixFileMode path, File.GetLastWriteTimeUtc path, content)
    |> Seq.toArray

let tests =
    testList
        "maintenance"
        [
            testList
                "integration"
                [
                    testCase "restore validates the staged version before touching the target" (fun () ->
                        withDirectorySync "galatea-incompatible-" (fun root ->
                            let source = Path.Combine(root, "backup")
                            Directory.CreateDirectory source |> ignore
                            let database = Path.Combine(source, "galatea.sqlite")

                            use connection =
                                new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False")

                            connection.Open()
                            use command = connection.CreateCommand()
                            command.CommandText <- "PRAGMA user_version=1"
                            command.ExecuteNonQuery() |> ignore
                            connection.Close()
                            Galatea.Agent.BackupFiles.writeManifest source
                            let target = Path.Combine(root, "target")

                            match Maintenance.restore target source with
                            | Error reason -> Expect.stringContains reason "version 1" "compatibility diagnosis"
                            | Ok() -> failtest "incompatible store published"

                            Expect.isFalse
                                (Directory.Exists target)
                                "no defaults, supervisor lock or database installed"

                            Expect.isEmpty (Directory.GetDirectories(root, ".galatea-copy-*")) "staging cleaned"))

                    testCase "restore refuses a damaged v2 schema before installing configuration" (fun () ->
                        withDirectorySync "galatea-incomplete-v2-" (fun root ->
                            let source = Path.Combine(root, "backup")

                            do
                                use _store = Galatea.Agent.Store.Open source
                                ()

                            let database = Path.Combine(source, "galatea.sqlite")

                            use db =
                                new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False")

                            db.Open()
                            use command = db.CreateCommand()
                            command.CommandText <- "DROP TABLE tasks"
                            command.ExecuteNonQuery() |> ignore
                            let target = Path.Combine(root, "target")
                            Expect.isError (Maintenance.restore target source) "v2 with missing table refused"
                            Expect.isFalse (Directory.Exists target) "defaults and store absent"))

                    testCase
                        "backup and restore refuse linked files, directories and dangling entries before publication"
                        (fun () ->
                            withDirectorySync "galatea-linked-archive-" (fun root ->
                                let home = Path.Combine(root, "home")
                                AgentDirectory.initialize home
                                seed home |> ignore
                                let store = Config.storeDirectory home
                                let outside = Path.Combine(root, "outside")
                                Directory.CreateDirectory outside |> ignore
                                let note = Path.Combine(outside, "note")
                                File.WriteAllText(note, "private")
                                let entry = Path.Combine(store, "sessions", "untrusted")

                                for link, unlink in
                                    [
                                        (fun () -> File.CreateSymbolicLink(entry, note) |> ignore),
                                        (fun () -> File.Delete entry)
                                        (fun () -> Directory.CreateSymbolicLink(entry, outside) |> ignore),
                                        (fun () -> Directory.Delete entry)
                                        (fun () -> Expect.equal (mkfifo (entry, 0o600u)) 0 "FIFO created"),
                                        (fun () -> File.Delete entry)
                                        (fun () -> File.CreateSymbolicLink(entry, note + "-absent") |> ignore),
                                        (fun () -> File.Delete entry)
                                    ] do
                                    link ()

                                    try
                                        let dest = Path.Combine(root, "target")

                                        for copy in
                                            [
                                                (fun () -> Maintenance.backup home dest)
                                                (fun () -> Maintenance.restore dest store)
                                            ] do
                                            match copy () with
                                            | Error reason ->
                                                Expect.stringContains
                                                    reason
                                                    "sessions/untrusted"
                                                    "relative entry in error"
                                            | Ok() -> failtest "link copied"

                                            Expect.isFalse (Directory.Exists dest) "copy never published"

                                            Expect.isEmpty
                                                (Directory.GetDirectories(root, ".galatea-copy-*"))
                                                "stage removed"
                                    finally
                                        unlink ()))

                    testCase
                        "maintenance stages the published store under a private parent on the destination volume"
                        (fun () ->
                            withDirectorySync "galatea-stage-" (fun directory ->
                                let privateMode =
                                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

                                let inspect () staged =
                                    let parent = Directory.GetParent staged |> nonNull

                                    Expect.equal
                                        (parent.Parent |> nonNull).FullName
                                        directory
                                        "stage container is a sibling of the destination"

                                    Expect.equal (File.GetUnixFileMode parent.FullName) privateMode "private parent"

                                    Expect.equal
                                        (File.GetUnixFileMode staged)
                                        privateMode
                                        "published directory stays private"

                                    Ok()

                                let result =
                                    Maintenance.copyStore inspect () directory (fun _ ->
                                        (Error "publication refused": Result<unit, string>))

                                Expect.equal result (Error "publication refused") "publication failure propagates"

                                Expect.isEmpty
                                    (Directory.EnumerateFileSystemEntries directory)
                                    "the private parent and stage were cleaned"))

                    testCase "backup and restore preserve Sessions and files and never overwrite data" (fun () ->
                        withDirectorySync "galatea-maintenance-" (fun root ->
                            let source = Path.Combine(root, "source")
                            AgentDirectory.initialize source
                            let session = seed source
                            let archive = Path.Combine(root, "archive")
                            Maintenance.backup source archive |> ok
                            let target = Path.Combine(root, "target")

                            do
                                use _claim = BackendDiscovery.claimSupervisor target |> ok
                                Expect.isError (Maintenance.restore target archive) "the target Host owns publication"

                                Expect.isFalse
                                    (File.Exists(Config.configurationPath target))
                                    "defaults were not installed"

                                Expect.isFalse
                                    (Directory.Exists(Config.storeDirectory target))
                                    "no store was published"

                            Maintenance.restore target archive |> ok

                            do
                                use restored = Galatea.Agent.Store.Open(Path.Combine(target, "agent"))

                                let saved =
                                    restored.Session session
                                    |> Option.defaultWith (fun () -> failtest "Session lost")

                                Expect.equal saved.title (Some "kept") "Session settings survive"
                                Expect.hasLength (restored.Path session) 1 "messages survive"

                                Expect.equal
                                    (File.ReadAllText(
                                        Path.Combine(restored.SessionDirectory session, "files", "note.txt")
                                    ))
                                    "bytes"
                                    "Session files survive"

                            Expect.isNone
                                (Config.load target |> ok).model
                                "restored data cannot call a paid provider by default"

                            Expect.isFalse
                                (File.Exists(Path.Combine(target, "AGENTS.md")))
                                "restore does not create user instructions"

                            Expect.isError
                                (Maintenance.restore target archive)
                                "restore never overwrites existing data"

                            Expect.isError
                                (Maintenance.backup source archive)
                                "backup refuses a non-empty destination"))
                    testCase "restore invalidates the original scope and holds work before publication" (fun () ->
                        withDirectorySync "restored-runs-" (fun root ->
                            let home = Path.Combine(root, "home")
                            AgentDirectory.initialize home
                            let session = seed home
                            let archive = Path.Combine(root, "archive")
                            let target = Path.Combine(root, "target")

                            let original =
                                use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                let queue id =
                                    let request: Galatea.Agent.ClientRequest =
                                        {
                                            id = id
                                            digest = id
                                            nonInteractive = false
                                        }

                                    let body =
                                        Galatea.Agent.MessageBody.Input(
                                            Galatea.Agent.Source.User,
                                            [ Galatea.Agent.Part.Text id ]
                                        )

                                    store.Queue(session, body, DateTimeOffset.UtcNow, request) |> ok |> ignore

                                store.Bind(
                                    session,
                                    fun s ->
                                        { s with
                                            providerProfile = Some "old snapshot"
                                            mode = PermissionMode.Bypass
                                            escalation = EscalationPolicy.Auto
                                            extraDirs =
                                                [
                                                    {
                                                        path = "/prior"
                                                        access = WorkspaceAccess.ReadWrite
                                                    }
                                                ]
                                        }
                                )
                                |> ok

                                queue "active"
                                store.ActivateNext session |> ignore
                                queue "later"
                                store.StoreId

                            Maintenance.backup home archive |> ok
                            Maintenance.restore target archive |> ok
                            use copy = Galatea.Agent.Store.Open(Config.storeDirectory target)

                            let state id =
                                (copy.LookupRun(RunKey.Command id)).Value.status

                            Expect.notEqual copy.StoreId original "new retry scope"
                            Expect.equal (state "active") RunStatus.Interrupted "old provider call cannot continue"

                            Expect.equal
                                (state "later")
                                RunStatus.Held
                                "no background dispatch from the restored queue"

                            Expect.isFalse (copy.HasQueued(session, requiringStep = true)) "nothing ready"
                            let restored = (copy.RequireSession session).settings
                            Expect.isNone restored.providerProfile "no old endpoint binding"
                            Expect.equal restored.workspace Galatea.Agent.Workspace.None "no old workspace"
                            Expect.isEmpty restored.extraDirs "no old directory grants"
                            Expect.equal restored.mode PermissionMode.Default "no permission bypass"
                            Expect.equal restored.escalation EscalationPolicy.Ask "no automatic approval"

                            let input =
                                Galatea.Agent.MessageId (copy.LookupRun(RunKey.Command "later")).Value.inputId

                            Expect.isError (copy.ResumeRun input) "an unbound Session cannot resume"
                            Expect.equal (state "later") RunStatus.Held "a refused resume leaves the hold in place"

                            copy.Bind(
                                session,
                                fun s ->
                                    { s with
                                        providerProfile = Some "new snapshot"
                                    }
                            )
                            |> ok

                            Expect.equal (state "later") RunStatus.Held "binding alone never starts work"
                            Expect.equal (copy.ResumeRun input) (Ok session) "explicit resume"
                            use source = Galatea.Agent.Store.Open(Config.storeDirectory home)
                            let prior = (source.RequireSession session).settings

                            Expect.equal
                                prior.providerProfile
                                (Some "old snapshot")
                                "archive preparation leaves the source intact"

                            Expect.equal prior.workspace settings.workspace "source keeps its workspace"))
                    testCase "restore verifies the database and every Session file before publishing" (fun () ->
                        withDirectorySync "manifest-" (fun root ->
                            let home = Path.Combine(root, "home")
                            AgentDirectory.initialize home
                            let (Galatea.Agent.SessionId id) = seed home
                            let archive = Path.Combine(root, "archive")
                            let target = Path.Combine(root, "target")
                            Maintenance.backup home archive |> ok
                            let file = Path.Combine(archive, "sessions", id, "files", "note.txt")
                            let extra = Path.Combine(archive, "sessions", "unlisted")
                            let manifest = Path.Combine(archive, "manifest.sha256")
                            let contents = File.ReadAllBytes manifest

                            let refuse () =
                                Expect.isError (Maintenance.restore target archive) "damaged or incomplete backup"
                                Expect.isFalse (Directory.Exists target) "verification precedes installing defaults"

                            File.WriteAllText(file, "bytEs")
                            refuse ()
                            File.Delete file
                            refuse ()
                            File.WriteAllText(file, "bytes")
                            File.WriteAllText(extra, "unexpected")
                            refuse ()
                            File.Delete extra
                            File.AppendAllText(manifest, "trailing")
                            refuse ()
                            File.Delete manifest
                            refuse ()
                            File.WriteAllBytes(manifest, contents)
                            Maintenance.restore target archive |> ok))
                    testCase "maintenance refuses a source while a Store holds its shared lock" (fun () ->
                        withDirectorySync "galatea-maintenance-busy-" (fun root ->
                            let source = Path.Combine(root, "source")
                            AgentDirectory.initialize source
                            seed source |> ignore
                            use _running = Galatea.Agent.Store.Open(Path.Combine(source, "agent"))

                            Expect.isError
                                (Maintenance.backup source (Path.Combine(root, "archive")))
                                "an open store cannot be copied consistently"

                            let target = Path.Combine(root, "target")

                            Expect.isError
                                (Maintenance.restore target (Config.storeDirectory source))
                                "restore takes the source Store lock"

                            Expect.isFalse (Directory.Exists target) "the blocked restore leaves the target untouched"))
                    testCase "invalid restore sources leave the target untouched" (fun () ->
                        withDirectorySync "galatea-restore-path-" (fun root ->
                            let archive = Path.Combine(root, "archive")
                            let target = Path.Combine(archive, "nested")
                            Expect.isError (Maintenance.restore target archive) "missing source"
                            Expect.isFalse (Directory.Exists archive) "no directory or lock was created"
                            use _store = Galatea.Agent.Store.Open archive

                            let alias = Path.Combine(root, "alias")
                            Directory.CreateSymbolicLink(alias, archive) |> ignore
                            let linkedTarget = Path.Combine(alias, "nested")

                            Expect.isError
                                (Maintenance.restore linkedTarget archive)
                                "source and target overlap through a link"

                            Expect.isFalse
                                (Directory.Exists target)
                                "overlap was refused before claiming the supervisor"))
                    testCase "a failed database copy leaves no store published and supports retry" (fun () ->
                        withDirectorySync "galatea-maintenance-rollback-" (fun root ->
                            let source = Path.Combine(root, "source")
                            AgentDirectory.initialize source
                            seed source |> ignore
                            let database = Path.Combine(Config.storeDirectory source, "galatea.sqlite")
                            let original = File.ReadAllBytes database
                            File.WriteAllText(database, "not a SQLite database")
                            let archive = Path.Combine(root, "archive")
                            Directory.CreateDirectory archive |> ignore
                            Expect.isError (Maintenance.backup source archive) "Group backup fails"

                            Expect.isEmpty
                                (Directory.GetFileSystemEntries archive)
                                "existing empty archive stays empty"

                            Expect.isEmpty
                                (Directory.GetDirectories(root, ".galatea-copy-*"))
                                "no backup staging remains"

                            File.WriteAllBytes(database, original)

                            Maintenance.backup source archive |> ok
                            let archiveDatabase = Path.Combine(archive, "galatea.sqlite")
                            let good = File.ReadAllBytes archiveDatabase
                            File.WriteAllText(archiveDatabase, "not a SQLite database")
                            let target = Path.Combine(root, "target")
                            let targetStore = Config.storeDirectory target
                            Expect.isError (Maintenance.restore target archive) "Group restore fails"
                            Expect.isFalse (Directory.Exists targetStore) "no half-restored store is visible"

                            Expect.isFalse
                                (File.Exists(Path.Combine(target, "config.json")))
                                "no configuration was installed"

                            Expect.isFalse
                                (Directory.Exists target)
                                "no target directory or supervisor lock was created"

                            Expect.isEmpty
                                (Directory.GetDirectories(root, ".galatea-copy-*"))
                                "no restore staging remains"

                            File.WriteAllBytes(archiveDatabase, good)

                            let invalidTarget = Path.Combine(root, "invalid-target")
                            Directory.CreateDirectory(Path.Combine(invalidTarget, "config.json")) |> ignore

                            Expect.isError
                                (Maintenance.restore invalidTarget archive)
                                "default settings cannot be installed"

                            Expect.isFalse
                                (Directory.Exists(Config.storeDirectory invalidTarget))
                                "no store was published"

                            Maintenance.restore target archive |> ok

                            Expect.isTrue
                                (File.Exists(Path.Combine(targetStore, "galatea.sqlite")))
                                "retry publishes the database"))
                    testCase "backup cannot silently initialize a missing store" (fun () ->
                        let root = TestPaths.temporaryPath "galatea-missing-"
                        Expect.isError (Maintenance.backup root (root + "-backup")) "missing source refuses"
                        Expect.isFalse (Directory.Exists root) "source was not created")
                    testCase
                        "migrate relocates extra directory bindings when the primary workspace stays in place"
                        (fun () ->
                            withDirectorySync "galatea-migrate-extra-" (fun root ->
                                let root = HostFilePath.resolveRealPath root |> ok
                                let home = Path.Combine(root, "home")
                                let primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName
                                let source = Path.Combine(root, "old")
                                let destination = Directory.CreateDirectory(Path.Combine(root, "new")).FullName
                                let oldDocs = Path.Combine(source, "docs")
                                let newDocs = Path.Combine(destination, "docs")

                                let workspace = Galatea.Agent.Workspace.Dir(primary, WorkspaceAccess.ReadWrite)

                                let extra: ExtraDir =
                                    {
                                        path = oldDocs
                                        access = WorkspaceAccess.ReadOnly
                                    }

                                let id =
                                    use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                    (store.CreateSession(
                                        { settings with
                                            workspace = workspace
                                            extraDirs = [ extra ]
                                        },
                                        Galatea.Agent.SessionLineage.Root None,
                                        None,
                                        DateTimeOffset.UtcNow
                                     )
                                     |> ok)
                                        .id

                                Directory.CreateSymbolicLink(newDocs, primary) |> ignore

                                Expect.isError
                                    (Maintenance.migrate home source destination false)
                                    "destination aliases the primary workspace"

                                Directory.Delete newDocs

                                let dryPlan = Maintenance.migrate home source destination true |> ok
                                let dry = dryPlan.sessions |> List.exactlyOne
                                Expect.isNone dry.workspace "the main workspace did not move"

                                Expect.equal
                                    dry.remappedExtraDirs
                                    [ oldDocs, newDocs ]
                                    "dry run reports directory grants"

                                do
                                    use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                    Expect.equal
                                        (store.RequireSession id).settings.extraDirs
                                        [ extra ]
                                        "dry run preserved the grant"

                                let live = Maintenance.migrate home source destination false |> ok
                                Expect.equal live.sessions dryPlan.sessions "dry-run and committed plan agree"

                                use store = Galatea.Agent.Store.Open(Config.storeDirectory home)
                                let updated = (store.RequireSession id).settings
                                Expect.equal updated.workspace workspace "the main workspace remains bound"

                                Expect.equal
                                    updated.extraDirs
                                    [ { extra with path = newDocs } ]
                                    "the extra path and its access persisted"))
                    testCase
                        "migrate refuses extra directory destinations inside Galatea data, worktree or temporary roots"
                        (fun () ->
                            withDirectorySync "galatea-protected-extra-" (fun root ->
                                let root = HostFilePath.resolveRealPath root |> ok
                                let home = Path.Combine(root, "home")
                                let source = Path.Combine(root, "old")
                                let managed = WorktreeHost.root home |> ok

                                let extra: ExtraDir =
                                    {
                                        path = Path.Combine(source, "docs")
                                        access = WorkspaceAccess.ReadOnly
                                    }

                                let id =
                                    use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                    (store.CreateSession(
                                        { settings with extraDirs = [ extra ] },
                                        Galatea.Agent.SessionLineage.Root None,
                                        None,
                                        DateTimeOffset.UtcNow
                                     )
                                     |> ok)
                                        .id

                                let destinations =
                                    [ home; managed; Galatea.App.Tools.SessionTemp.root home |> ok ]
                                    |> List.map (fun root ->
                                        Directory.CreateDirectory(Path.Combine(root, "moved")).FullName)

                                for destination in destinations @ Galatea.App.Tools.PathPolicy.reservedMountPaths do
                                    match Maintenance.migrate home source destination false with
                                    | Ok _ -> failtest "migration exposed a protected directory"
                                    | Error reason ->
                                        Expect.stringContains reason "protected directory" "grant is denied"

                                use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                Expect.equal
                                    (store.RequireSession id).settings.extraDirs
                                    [ extra ]
                                    "no grant was changed"))
                    testCase "migrate checks each remapped workdir before copying memory or committing" (fun () ->
                        withDirectorySync "galatea-private-workspace-" (fun root ->
                            let home = Path.Combine(root, "data")
                            let source = Path.Combine(root, "old")
                            let oldWork = Path.Combine(source, "project")
                            let destination = Directory.CreateDirectory(Path.Combine(root, "new")).FullName
                            let alias = Path.Combine(destination, "project")
                            seedWorkspaces home [ oldWork ]
                            writeMemory home source "source memory" |> ignore

                            for target in [ home; Galatea.App.Tools.SessionTemp.root home |> ok ] do
                                Directory.CreateDirectory target |> ignore
                                Directory.CreateSymbolicLink(alias, target) |> ignore

                                for dryRun in [ true; false ] do
                                    match Maintenance.migrate home source destination dryRun with
                                    | Ok _ -> failtest "a nested protected workdir was accepted"
                                    | Error reason -> Expect.stringContains reason "protected" "invalid workspace"

                                    Expect.isFalse
                                        (File.Exists(ProjectMemory.path home destination))
                                        "no memory copied"

                                Directory.Delete alias

                            use store = Galatea.Agent.Store.Open(Config.storeDirectory home)
                            let session = store.Sessions() |> List.exactlyOne
                            Expect.equal session.settings.directory (Some oldWork) "no binding changed"))

                    testCase
                        "migrate updates sessions, copies MEMORY.md while keeping source, skips existing targets, and reports permission reminders without mutating config.json"
                        (fun () ->
                            withDirectorySync "galatea-migrate-e2e-" (fun root ->
                                let home = Path.Combine(root, "home")
                                AgentDirectory.initialize home
                                let realRoot = HostFilePath.resolveRealPath root |> ok
                                let oldDir = Path.Combine(realRoot, "app")
                                let oldSub = Path.Combine(oldDir, "sub")
                                let oldSub2 = Path.Combine(oldDir, "sub2")
                                let siblingDir = Path.Combine(realRoot, "app-2")
                                let newDir = Path.Combine(realRoot, "moved")
                                let alias = Path.Combine(realRoot, "app-link")
                                Directory.CreateDirectory oldDir |> ignore
                                Directory.CreateSymbolicLink(alias, oldDir) |> ignore
                                Directory.CreateDirectory newDir |> ignore

                                let rootSession, subSession, sub2Session, closedSession, childSession, siblingSession =
                                    use store = Galatea.Agent.Store.Open(Config.storeDirectory home)
                                    let now = DateTimeOffset.UtcNow

                                    let mk workspace selector =
                                        store.CreateSession(
                                            { settings with workspace = workspace },
                                            Galatea.Agent.SessionLineage.Root(Some selector),
                                            Some selector,
                                            now
                                        )
                                        |> ok

                                    let r =
                                        mk (Galatea.Agent.Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)) "root-s"

                                    let s1 =
                                        mk (Galatea.Agent.Workspace.Dir(oldSub, WorkspaceAccess.ReadWrite)) "sub-s"

                                    let s2 =
                                        mk (Galatea.Agent.Workspace.Dir(oldSub2, WorkspaceAccess.ReadWrite)) "sub2-s"

                                    let c =
                                        mk (Galatea.Agent.Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)) "closed-s"

                                    store.CloseSessions([ c.id ], now.AddSeconds 1.)

                                    let origin =
                                        store.Append(r.id, Galatea.Agent.MessageBody.Notice "child", now).message.id

                                    let ch =
                                        store.CreateSession(
                                            { settings with
                                                workspace =
                                                    Galatea.Agent.Workspace.Dir(oldDir, WorkspaceAccess.ReadOnly)
                                            },
                                            Galatea.Agent.SessionLineage.Child(r.id, origin),
                                            None,
                                            now
                                        )
                                        |> ok

                                    let sib =
                                        mk
                                            (Galatea.Agent.Workspace.Dir(siblingDir, WorkspaceAccess.ReadWrite))
                                            "sibling-s"

                                    r.id, s1.id, s2.id, c.id, ch.id, sib.id

                                // Seed MEMORY.md for root oldDir, oldSub (fresh target), and oldSub2 (target already exists).
                                let oldRootMem = ProjectMemory.path home oldDir
                                let oldSubMem = ProjectMemory.path home oldSub
                                let oldSub2Mem = ProjectMemory.path home oldSub2
                                let newRootMem = ProjectMemory.path home newDir
                                let newSubMem = ProjectMemory.path home (Path.Combine(newDir, "sub"))
                                let newSub2Mem = ProjectMemory.path home (Path.Combine(newDir, "sub2"))

                                for path, content in
                                    [
                                        oldRootMem, "root memory notes"
                                        oldSubMem, "sub memory notes"
                                        oldSub2Mem, "old sub2 notes"
                                        newSub2Mem, "existing new sub2 notes"
                                    ] do
                                    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                                    File.WriteAllText(path, content)

                                // Seed config.json with allow/ask/deny permission rules referencing oldDir (and sibling app-2).
                                let configPath = Config.configurationPath home

                                let configText =
                                    sprintf
                                        """{"permissions":{"allow":["read(/%s/**)","read(/%s/**)","memory(/%s/**)","shell"],"ask":["edit(/%s/README.md)","read(/%s)"],"deny":["read(/%s)"]}}"""
                                        oldDir
                                        siblingDir
                                        oldDir
                                        oldDir
                                        alias
                                        oldDir

                                File.WriteAllText(configPath, configText)
                                let configBytesBefore = File.ReadAllBytes configPath

                                let originalMode = File.GetUnixFileMode home
                                File.SetUnixFileMode(home, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
                                let supervisor = Path.Combine(home, "supervisor.lock")
                                Expect.isFalse (File.Exists supervisor) "fixture starts without supervisor.lock"
                                let beforeDry = snapshotTree home

                                let dryReport =
                                    try
                                        let report =
                                            Maintenance.migrateWithCwd home realRoot "app-link" "./moved" true |> ok

                                        Expect.equal
                                            (snapshotTree home)
                                            beforeDry
                                            "dry-run left the entire GALATEA_HOME untouched"

                                        Expect.isFalse
                                            (File.Exists supervisor)
                                            "dry-run did not create supervisor.lock"

                                        report
                                    finally
                                        File.SetUnixFileMode(home, originalMode)

                                Expect.isTrue dryReport.dryRun "dry run flag"
                                Expect.equal dryReport.oldDirectory oldDir "resolved the source symlink"
                                Expect.hasLength dryReport.sessions 5 "5 matching sessions planned"
                                Expect.hasLength dryReport.memory 3 "3 memory entries planned"

                                Expect.equal
                                    (dryReport.memory
                                     |> List.filter (fun m -> m.status = MemoryMigrationStatus.Copied)
                                     |> List.length)
                                    2
                                    "2 memory copies planned"

                                Expect.equal
                                    (dryReport.memory
                                     |> List.filter (fun m -> m.status = MemoryMigrationStatus.SkippedExisting)
                                     |> List.length)
                                    1
                                    "1 existing target planned as skipped"

                                Expect.equal
                                    dryReport.permissionReminders
                                    [
                                        {
                                            section = "allow"
                                            rule = $"read(/{oldDir}/**)"
                                        }
                                        {
                                            section = "allow"
                                            rule = $"memory(/{oldDir}/**)"
                                        }
                                        {
                                            section = "ask"
                                            rule = $"edit(/{oldDir}/README.md)"
                                        }
                                        {
                                            section = "ask"
                                            rule = $"read(/{alias})"
                                        }
                                        {
                                            section = "deny"
                                            rule = $"read(/{oldDir})"
                                        }
                                    ]
                                    "exact permission rule reminders (excluding app-2 and bare shell)"

                                // Live migration.
                                let report =
                                    Maintenance.migrateWithCwd home realRoot "app-link" "./moved" false |> ok

                                Expect.isFalse report.dryRun "live run flag"
                                Expect.hasLength report.sessions 5 "5 sessions migrated"

                                Expect.equal (File.ReadAllText newRootMem) "root memory notes" "root MEMORY.md copied"

                                Expect.equal
                                    (File.ReadAllText oldRootMem)
                                    "root memory notes"
                                    "old root MEMORY.md preserved"

                                Expect.equal (File.ReadAllText newSubMem) "sub memory notes" "sub MEMORY.md copied"

                                Expect.equal
                                    (File.ReadAllText oldSubMem)
                                    "sub memory notes"
                                    "old sub MEMORY.md preserved"

                                Expect.equal
                                    (File.ReadAllText newSub2Mem)
                                    "existing new sub2 notes"
                                    "existing target MEMORY.md was not overwritten"

                                Expect.equal
                                    (File.ReadAllText oldSub2Mem)
                                    "old sub2 notes"
                                    "old sub2 MEMORY.md preserved"

                                Expect.equal
                                    (File.ReadAllBytes configPath)
                                    configBytesBefore
                                    "live run never mutates config.json"

                                use reopened = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                Expect.equal
                                    (reopened.Session rootSession).Value.settings.workspace
                                    (Galatea.Agent.Workspace.Dir(newDir, WorkspaceAccess.ReadWrite))
                                    "root session migrated"

                                Expect.equal
                                    (reopened.Session subSession).Value.settings.workspace
                                    (Galatea.Agent.Workspace.Dir(
                                        Path.Combine(newDir, "sub"),
                                        WorkspaceAccess.ReadWrite
                                    ))
                                    "sub session migrated"

                                Expect.equal
                                    (reopened.Session sub2Session).Value.settings.workspace
                                    (Galatea.Agent.Workspace.Dir(
                                        Path.Combine(newDir, "sub2"),
                                        WorkspaceAccess.ReadWrite
                                    ))
                                    "sub2 session migrated"

                                Expect.equal
                                    (reopened.Session closedSession).Value.settings.workspace
                                    (Galatea.Agent.Workspace.Dir(newDir, WorkspaceAccess.ReadWrite))
                                    "closed session migrated"

                                Expect.equal
                                    (reopened.Session childSession).Value.settings.workspace
                                    (Galatea.Agent.Workspace.Dir(newDir, WorkspaceAccess.ReadOnly))
                                    "child session migrated with ReadOnly preserved"

                                Expect.equal
                                    (reopened.Session siblingSession).Value.settings.workspace
                                    (Galatea.Agent.Workspace.Dir(siblingDir, WorkspaceAccess.ReadWrite))
                                    "sibling /app-2 session untouched"))
                    testCase
                        "migrate reports tilde permission rules and handles corrupt config.json gracefully"
                        (fun () ->
                            withDirectorySync "galatea-migrate-tilde-" (fun root ->
                                let home = Path.Combine(root, "home")
                                AgentDirectory.initialize home
                                let userHome = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
                                let absentName = "galatea-absent-old-" + Guid.NewGuid().ToString("N")
                                let absentOld = Path.Combine(userHome, absentName)
                                let newDir = Path.Combine(root, "new")
                                Directory.CreateDirectory newDir |> ignore

                                do
                                    use _store = Galatea.Agent.Store.Open(Config.storeDirectory home)
                                    ()

                                let configPath = Config.configurationPath home

                                let tildeConfig =
                                    sprintf
                                        """{"permissions":{"allow":["read(~/%s/**)","read(~/%s-2/**)","memory(~/%s/**)","read(~/%s/a.txt)","read(~/%s/b.txt)"]}}"""
                                        absentName
                                        absentName
                                        absentName
                                        absentName
                                        absentName

                                File.WriteAllText(configPath, tildeConfig)

                                let report = Maintenance.migrate home absentOld newDir true |> ok

                                Expect.equal
                                    report.permissionReminders
                                    [
                                        {
                                            section = "allow"
                                            rule = $"read(~/{absentName}/**)"
                                        }
                                        {
                                            section = "allow"
                                            rule = $"memory(~/{absentName}/**)"
                                        }
                                        {
                                            section = "allow"
                                            rule = $"read(~/{absentName}/a.txt)"
                                        }
                                        {
                                            section = "allow"
                                            rule = $"read(~/{absentName}/b.txt)"
                                        }
                                    ]
                                    "tilde path rules matched while -2 sibling ignored"

                                Expect.equal (File.ReadAllText configPath) tildeConfig "config.json not modified"

                                // Corrupt config.json must not fail migration.
                                File.WriteAllText(configPath, "{ invalid json")
                                let corruptReport = Maintenance.migrate home absentOld newDir false |> ok
                                Expect.isEmpty corruptReport.sessions "no-op sessions"
                                Expect.isEmpty corruptReport.memory "no-op memory"
                                Expect.isEmpty corruptReport.permissionReminders "corrupt config ignored safely"

                                Expect.equal
                                    (File.ReadAllText configPath)
                                    "{ invalid json"
                                    "corrupt config.json untouched"))
                    testCase "migrate refuses running host supervisor lock, missing store, and legacy store" (fun () ->
                        withDirectorySync "galatea-migrate-locks-" (fun root ->
                            let realRoot = HostFilePath.resolveRealPath root |> ok
                            let oldDir = Path.Combine(realRoot, "old")
                            let newDir = Path.Combine(realRoot, "new")
                            Directory.CreateDirectory newDir |> ignore

                            // Missing store must not create GALATEA_HOME or supervisor.lock.
                            let missingHome = Path.Combine(root, "missing-home")

                            Expect.isError
                                (Maintenance.migrate missingHome oldDir newDir false)
                                "missing store refused"

                            Expect.isFalse (Directory.Exists missingHome) "missing home not created"

                            // Legacy store must be refused without creating supervisor.lock.
                            let legacyHome = Path.Combine(root, "legacy-home")
                            Directory.CreateDirectory(Config.storeDirectory legacyHome) |> ignore

                            File.WriteAllText(
                                Path.Combine(Config.storeDirectory legacyHome, "channels.sqlite"),
                                "legacy"
                            )

                            match Maintenance.migrate legacyHome oldDir newDir false with
                            | Ok _ -> failtest "legacy store should be refused"
                            | Error reason -> Expect.stringContains reason "legacy" "legacy store refused"

                            Expect.isFalse
                                (File.Exists(Path.Combine(legacyHome, "supervisor.lock")))
                                "supervisor.lock not created for legacy store"

                            // Active supervisor.lock must refuse both live and dry-run migration.
                            let home = Path.Combine(root, "running-home")
                            AgentDirectory.initialize home

                            let sid =
                                use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                (store.CreateSession(
                                    { settings with
                                        workspace = Galatea.Agent.Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)
                                    },
                                    Galatea.Agent.SessionLineage.Root(Some "s1"),
                                    None,
                                    DateTimeOffset.UtcNow
                                 )
                                 |> ok)
                                    .id

                            do
                                use _claim = BackendDiscovery.claimSupervisor home |> ok

                                match Maintenance.migrate home oldDir newDir false with
                                | Ok _ -> failtest "live migrate should fail while host runs"
                                | Error reason ->
                                    Expect.stringContains reason "already running" "running host reported"

                                match Maintenance.migrate home oldDir newDir true with
                                | Ok _ -> failtest "dry-run migrate should fail while host runs"
                                | Error reason ->
                                    Expect.stringContains reason "already running" "running host reported"

                            BackendDiscovery.inspectWithoutSupervisor home (fun () ->
                                match BackendDiscovery.claimSupervisor home with
                                | Ok claim ->
                                    claim.Dispose()
                                    failtest "live supervisor acquired the lock during inspection"
                                | Error reason -> Expect.equal reason BackendDiscovery.supervisorBusy "same lock"

                                Ok())
                            |> ok

                            let mode = File.GetUnixFileMode home

                            try
                                File.SetUnixFileMode(home, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
                                let beforeDry = snapshotTree home
                                let report = Maintenance.migrate home oldDir newDir true |> ok

                                Expect.hasLength
                                    report.sessions
                                    1
                                    "dry-run locks an existing lock in a read-only home"

                                Expect.equal
                                    (snapshotTree home)
                                    beforeDry
                                    "existing supervisor and home left untouched"
                            finally
                                File.SetUnixFileMode(home, mode)

                            use reopened = Galatea.Agent.Store.Open(Config.storeDirectory home)

                            Expect.equal
                                (reopened.Session sid).Value.settings.workspace
                                (Galatea.Agent.Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite))
                                "session untouched after lock refusal"))
                    testCase "dry-run detects a supervisor lock created during inspection" (fun () ->
                        withDirectorySync "galatea-migrate-supervisor-" (fun home ->
                            let inspected =
                                BackendDiscovery.inspectWithoutSupervisor home (fun () ->
                                    use _claim = BackendDiscovery.claimSupervisor home |> ok
                                    Ok())

                            match inspected with
                            | Ok() -> failtest "the supervisor lock appeared during inspection"
                            | Error reason ->
                                Expect.stringContains reason "during inspection" "reported the concurrent start"))
                    testCase "migrate rolls back a partial memory copy and can retry the entire migration" (fun () ->
                        withDirectorySync "galatea-migrate-copy-failure-" (fun root ->
                            let root = HostFilePath.resolveRealPath root |> ok
                            let home = Path.Combine(root, "home")
                            let oldDir = Path.Combine(root, "old")
                            let newDir = Path.Combine(root, "new")
                            let oldSub = Path.Combine(oldDir, "sub")
                            let newSub = Path.Combine(newDir, "sub")
                            Directory.CreateDirectory newDir |> ignore
                            seedWorkspaces home [ oldDir; oldSub ]
                            writeMemory home oldDir "root memory" |> ignore
                            writeMemory home oldSub "subdirectory memory" |> ignore
                            let rootTarget = ProjectMemory.path home newDir
                            let subTarget = ProjectMemory.path home newSub
                            let blocked = Path.GetDirectoryName subTarget |> nonNull
                            Directory.CreateDirectory blocked |> ignore
                            let kept = Path.Combine(blocked, "kept")
                            File.WriteAllText(kept, "existing contents")
                            let memory = Path.Combine(home, "memory")
                            Directory.SetLastWriteTimeUtc(memory, DateTime.UnixEpoch)
                            let store = Config.storeDirectory home
                            let before = snapshotTree store
                            let mode = File.GetUnixFileMode blocked

                            try
                                File.SetUnixFileMode(blocked, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                                match Maintenance.migrate home oldDir newDir false with
                                | Ok _ -> failtest "copy unexpectedly succeeded in a read-only directory"
                                | Error reason ->
                                    Expect.stringContains reason "Permission denied" "copy denied by the filesystem"

                                Expect.equal (snapshotTree store) before "SQLite and its sidecars are unchanged"

                                Expect.notEqual
                                    (Directory.GetLastWriteTimeUtc memory)
                                    DateTime.UnixEpoch
                                    "root memory was staged"

                                Expect.isFalse
                                    (Directory.Exists(Path.GetDirectoryName rootTarget |> nonNull))
                                    "new root memory directory rolled back"

                                Expect.sequenceEqual
                                    (Directory.GetFileSystemEntries blocked)
                                    [ kept ]
                                    "pre-existing directory preserved"

                                Expect.equal (File.ReadAllText kept) "existing contents" "pre-existing file preserved"
                            finally
                                File.SetUnixFileMode(blocked, mode)

                            let report = Maintenance.migrate home oldDir newDir false |> ok
                            Expect.hasLength report.sessions 2 "both sessions were still eligible for migration"
                            Expect.equal (File.ReadAllText rootTarget) "root memory" "root memory copied on retry"

                            Expect.equal
                                (File.ReadAllText subTarget)
                                "subdirectory memory"
                                "subdirectory memory copied on retry"))
                    testCase
                        "migrate rolls back copied memory and preserves pre-existing entries when SQLite rejects a write"
                        (fun () ->
                            withDirectorySync "galatea-migrate-sql-failure-" (fun root ->
                                let root = HostFilePath.resolveRealPath root |> ok
                                let home = Path.Combine(root, "home")
                                let oldDir = Path.Combine(root, "old")
                                let newDir = Path.Combine(root, "new")
                                let oldSub = Path.Combine(oldDir, "sub")
                                let oldKept = Path.Combine(oldDir, "kept")
                                Directory.CreateDirectory newDir |> ignore
                                seedWorkspaces home [ oldDir; oldSub; oldKept ]

                                for path in [ oldDir; oldSub; oldKept ] do
                                    writeMemory home path "old memory" |> ignore

                                let rootTarget = ProjectMemory.path home newDir
                                let subTarget = ProjectMemory.path home (Path.Combine(newDir, "sub"))
                                let subDirectory = Path.GetDirectoryName subTarget |> nonNull
                                Directory.CreateDirectory subDirectory |> ignore
                                let existing = writeMemory home (Path.Combine(newDir, "kept")) "existing memory"
                                let database = Path.Combine(Config.storeDirectory home, "galatea.sqlite")

                                let execute sql =
                                    use connection = new SqliteConnection($"Data Source={database};Pooling=False")
                                    connection.Open()
                                    use command = connection.CreateCommand()
                                    command.CommandText <- sql
                                    command.ExecuteNonQuery() |> ignore

                                execute
                                    """CREATE TRIGGER refuse_migration BEFORE UPDATE OF workspace_path ON sessions
                                   WHEN EXISTS (
                                       SELECT 1 FROM sessions
                                       WHERE workspace_path LIKE '%/new' OR workspace_path LIKE '%/new/%'
                                   )
                                   BEGIN SELECT RAISE(FAIL, 'injected workspace update failure'); END;"""

                                let memory = Path.Combine(home, "memory")
                                Directory.SetLastWriteTimeUtc(memory, DateTime.UnixEpoch)
                                Directory.SetLastWriteTimeUtc(subDirectory, DateTime.UnixEpoch)

                                let storeContents () =
                                    snapshotTree (Config.storeDirectory home)
                                    |> Array.map (fun (path, mode, _, data) -> path, mode, data)

                                let before = storeContents ()

                                match Maintenance.migrate home oldDir newDir false with
                                | Ok _ -> failtest "SQLite accepted the injected failure"
                                | Error reason ->
                                    Expect.stringContains
                                        reason
                                        "injected workspace update failure"
                                        "write failed in SQLite"

                                Expect.equal (storeContents ()) before "SQLite rolled back the earlier update"

                                Expect.notEqual
                                    (Directory.GetLastWriteTimeUtc memory)
                                    DateTime.UnixEpoch
                                    "root memory was staged first"

                                Expect.notEqual
                                    (Directory.GetLastWriteTimeUtc subDirectory)
                                    DateTime.UnixEpoch
                                    "subdirectory memory was staged first"

                                Expect.isFalse
                                    (Directory.Exists(Path.GetDirectoryName rootTarget |> nonNull))
                                    "new empty directory removed"

                                Expect.isTrue (Directory.Exists subDirectory) "pre-existing directory preserved"

                                Expect.isEmpty
                                    (Directory.GetFileSystemEntries subDirectory)
                                    "new file removed from pre-existing directory"

                                Expect.equal
                                    (File.ReadAllText existing)
                                    "existing memory"
                                    "pre-existing memory preserved"

                                execute "DROP TRIGGER refuse_migration"

                                Expect.hasLength
                                    (Maintenance.migrate home oldDir newDir false |> ok).sessions
                                    3
                                    "all sessions migrate on retry"

                                Expect.equal
                                    (File.ReadAllText rootTarget)
                                    "old memory"
                                    "root memory migrates on retry"

                                Expect.equal
                                    (File.ReadAllText subTarget)
                                    "old memory"
                                    "subdirectory memory migrates on retry"))
                    for moveIntoChild in [ true; false ] do
                        let direction =
                            if moveIntoChild then
                                "parent to child"
                            else
                                "child to parent"

                        testCase $"migrate preserves existing memory during a nested move from {direction}" (fun () ->
                            withDirectorySync "galatea-migrate-nested-" (fun root ->
                                let root = HostFilePath.resolveRealPath root |> ok
                                let home = Path.Combine(root, "home")
                                let parent = Path.Combine(root, "old")
                                let child = Path.Combine(parent, "sub")
                                Directory.CreateDirectory child |> ignore
                                let source, destination = if moveIntoChild then parent, child else child, parent
                                let sourceSub = Path.Combine(source, "sub")
                                let destinationSub = Path.Combine(destination, "sub")
                                seedWorkspaces home [ source; sourceSub ]
                                let rootMemory = writeMemory home source "root memory"
                                let subMemory = writeMemory home sourceSub "subdirectory memory"
                                let report = Maintenance.migrate home source destination false |> ok

                                Expect.equal
                                    (report.sessions |> List.choose _.workspace |> List.sort)
                                    [ source, destination; sourceSub, destinationSub ]
                                    "each original session moved once"

                                Expect.equal (File.ReadAllText rootMemory) "root memory" "root source kept"

                                Expect.equal
                                    (File.ReadAllText subMemory)
                                    "subdirectory memory"
                                    "subdirectory source kept"

                                let target, expected =
                                    if moveIntoChild then
                                        destinationSub, "subdirectory memory"
                                    else
                                        destination, "root memory"

                                Expect.equal
                                    (File.ReadAllText(ProjectMemory.path home target))
                                    expected
                                    "new memory copied"

                                Expect.equal
                                    (report.memory |> List.map _.status |> List.sort)
                                    [ MemoryMigrationStatus.Copied; MemoryMigrationStatus.SkippedExisting ]
                                    "one overlapping destination kept"))
                    testCase "migrate uses stored memory identities for subdirectories replaced by symlinks" (fun () ->
                        withDirectorySync "galatea-migrate-bound-memory-" (fun root ->
                            let root = HostFilePath.resolveRealPath root |> ok
                            let home = Path.Combine(root, "home")
                            let oldDir = Path.Combine(root, "old")
                            let newDir = Directory.CreateDirectory(Path.Combine(root, "new")).FullName
                            let oldSub = Directory.CreateDirectory(Path.Combine(oldDir, "sub")).FullName
                            let newSub = Path.Combine(newDir, "sub")
                            let alias = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName
                            seedWorkspaces home [ oldSub ]
                            let original = writeMemory home oldSub "bound memory"
                            let unrelated = writeMemory home alias "unrelated memory"

                            Directory.Move(oldSub, Path.Combine(root, "moved"))
                            Directory.CreateSymbolicLink(oldSub, alias) |> ignore
                            Directory.CreateSymbolicLink(newSub, alias) |> ignore

                            let target = ProjectMemory.forBoundWorkspace home newSub
                            let report = Maintenance.migrate home oldDir newDir false |> ok
                            let session = report.sessions |> List.exactlyOne
                            let copied = report.memory |> List.exactlyOne

                            Expect.equal session.workspace (Some(oldSub, newSub)) "stored Session paths"
                            Expect.equal copied.status MemoryMigrationStatus.Copied "copy to the new bound identity"
                            Expect.equal (copied.sourcePath, copied.targetPath) (original, target.Path) "memory paths"
                            Expect.equal (target.Read()) (Ok(Some "bound memory")) "migrated Session's memory"

                            Expect.equal
                                (File.ReadAllText unrelated)
                                "unrelated memory"
                                "symlink target memory preserved"))
                    testCase
                        "migrate rejects symlink, directory, and FIFO memory entries before mutating SQLite"
                        (fun () ->
                            withDirectorySync "galatea-migrate-memory-links-" (fun root ->
                                let home = Path.Combine(root, "home")
                                AgentDirectory.initialize home
                                let realRoot = HostFilePath.resolveRealPath root |> ok
                                let oldDir = Path.Combine(realRoot, "old")
                                let newDir = Path.Combine(realRoot, "new")
                                let outside = Path.Combine(realRoot, "outside")
                                Directory.CreateDirectory newDir |> ignore
                                Directory.CreateDirectory outside |> ignore
                                let outsideFile = Path.Combine(outside, "secret.md")
                                File.WriteAllText(outsideFile, "secret")

                                let sid =
                                    use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                    (store.CreateSession(
                                        { settings with
                                            workspace = Galatea.Agent.Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)
                                        },
                                        Galatea.Agent.SessionLineage.Root(Some "s1"),
                                        None,
                                        DateTimeOffset.UtcNow
                                     )
                                     |> ok)
                                        .id

                                let memoryRoot = Path.Combine(home, "memory")
                                let oldMemDir = ProjectMemory.directory home oldDir
                                let oldMemFile = Path.Combine(oldMemDir, "MEMORY.md")
                                let newMemDir = ProjectMemory.directory home newDir
                                let newMemFile = Path.Combine(newMemDir, "MEMORY.md")

                                let resetMemory () =
                                    if
                                        File.Exists memoryRoot
                                        || Directory.Exists memoryRoot
                                        || not (isNull (FileInfo(memoryRoot).LinkTarget))
                                    then
                                        if
                                            isNull (FileInfo(memoryRoot).LinkTarget) && Directory.Exists memoryRoot
                                        then
                                            Directory.Delete(memoryRoot, true)
                                        else
                                            File.Delete memoryRoot

                                let assertRefusedAndUnchanged label =
                                    Expect.isError (Maintenance.migrate home oldDir newDir false) label
                                    use reopened = Galatea.Agent.Store.Open(Config.storeDirectory home)

                                    Expect.equal
                                        (reopened.Session sid).Value.settings.workspace
                                        (Galatea.Agent.Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite))
                                        ("SQLite unchanged when " + label)

                                // 1. memory/ itself is a symlink
                                Directory.CreateSymbolicLink(memoryRoot, outside) |> ignore
                                assertRefusedAndUnchanged "memory root is a symlink"
                                resetMemory ()

                                // 2. memory/<old-slug> is a symlink
                                Directory.CreateDirectory memoryRoot |> ignore
                                Directory.CreateSymbolicLink(oldMemDir, outside) |> ignore
                                assertRefusedAndUnchanged "source memory dir is a symlink"
                                resetMemory ()

                                // 3. source MEMORY.md is a symlink
                                Directory.CreateDirectory oldMemDir |> ignore
                                File.CreateSymbolicLink(oldMemFile, outsideFile) |> ignore
                                assertRefusedAndUnchanged "source MEMORY.md is a symlink"
                                resetMemory ()

                                // 4. source MEMORY.md is a directory
                                Directory.CreateDirectory oldMemFile |> ignore
                                assertRefusedAndUnchanged "source MEMORY.md is a directory"
                                resetMemory ()

                                // 5. source MEMORY.md is a FIFO
                                Directory.CreateDirectory oldMemDir |> ignore
                                Expect.equal (mkfifo (oldMemFile, 0o600u)) 0 "FIFO created"
                                assertRefusedAndUnchanged "source MEMORY.md is a FIFO"
                                resetMemory ()

                                // 6. destination memory/<new-slug> is a symlink
                                Directory.CreateDirectory oldMemDir |> ignore
                                File.WriteAllText(oldMemFile, "valid memory")
                                Directory.CreateSymbolicLink(newMemDir, outside) |> ignore
                                assertRefusedAndUnchanged "destination memory dir is a symlink"
                                resetMemory ()

                                // 7. destination MEMORY.md is a symlink
                                Directory.CreateDirectory oldMemDir |> ignore
                                File.WriteAllText(oldMemFile, "valid memory")
                                Directory.CreateDirectory newMemDir |> ignore
                                File.CreateSymbolicLink(newMemFile, outsideFile) |> ignore
                                assertRefusedAndUnchanged "destination MEMORY.md is a symlink"
                                resetMemory ()))
                    testCase
                        "migrate copies root MEMORY.md even with zero matching sessions and CLI handles help, dry-run, live, and errors"
                        (fun () ->
                            withDirectorySync "galatea-migrate-cli-" (fun root ->
                                let home = Path.Combine(root, "home")
                                AgentDirectory.initialize home
                                let realRoot = HostFilePath.resolveRealPath root |> ok
                                let oldDir = Path.Combine(realRoot, "only-mem-old")
                                let newDir = Path.Combine(realRoot, "only-mem-new")
                                Directory.CreateDirectory newDir |> ignore

                                do
                                    use _store = Galatea.Agent.Store.Open(Config.storeDirectory home)
                                    ()

                                let oldMem = ProjectMemory.path home oldDir
                                let newMem = ProjectMemory.path home newDir
                                Directory.CreateDirectory(Path.GetDirectoryName oldMem |> nonNull) |> ignore
                                File.WriteAllText(oldMem, "standalone memory")

                                let runCli args =
                                    use proc = startApp home realRoot args
                                    proc.StandardInput.Close()
                                    let stdout = proc.StandardOutput.ReadToEnd()
                                    let stderr = proc.StandardError.ReadToEnd()
                                    Expect.isTrue (proc.WaitForExit 15_000) "CLI exited"
                                    proc.ExitCode, stdout, stderr

                                let helpCode, helpOut, _ = runCli [ "migrate"; "--help" ]
                                Expect.equal helpCode 0 "migrate --help exits 0"

                                Expect.stringContains
                                    helpOut
                                    "galatea migrate <old-dir> <new-dir> [--dry-run]"
                                    "usage lists migrate"

                                let dryCode, dryOut, _ =
                                    runCli [ "migrate"; "only-mem-old"; "only-mem-new"; "--dry-run" ]

                                Expect.equal dryCode 0 "dry-run exits 0"
                                Expect.stringContains dryOut "Dry run:" "dry-run output"
                                Expect.isFalse (File.Exists newMem) "dry-run did not copy memory"

                                let liveCode, liveOut, _ = runCli [ "migrate"; "only-mem-old"; "only-mem-new" ]
                                Expect.equal liveCode 0 "live migrate exits 0"
                                Expect.stringContains liveOut "Copied workspace memory" "reports copied memory"

                                Expect.equal
                                    (File.ReadAllText newMem)
                                    "standalone memory"
                                    "memory copied even with 0 sessions"

                                Expect.equal (File.ReadAllText oldMem) "standalone memory" "source memory preserved"

                                // No-op migration for an unrelated absent dir exits 0 cleanly.
                                let noopCode, noopOut, _ =
                                    runCli [ "migrate"; Path.Combine(realRoot, "never-used"); newDir ]

                                Expect.equal noopCode 0 "no-op exits 0"
                                Expect.stringContains noopOut "Nothing changed" "no-op message"

                                // Bad arguments exit 2 with error on stderr.
                                let badCode, _, badErr = runCli [ "migrate"; "only-one-arg" ]
                                Expect.equal badCode 2 "bad CLI args exit 2"
                                Expect.stringContains badErr "Usage: galatea migrate" "usage printed on stderr"))
                ]
        ]
