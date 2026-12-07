module Galatea.App.MaintenanceTests

open System
open System.IO
open Expecto
open Galatea.App.Fixtures
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Transport

[<Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)>]
extern int private mkfifo(string path, uint32 mode)

let private settings: Galatea.Agent.Settings =
    {
        providerProfile = None
        instructions = None
        model = "fixture"
        effort = None
        workspace = Galatea.Agent.Workspace.Dir("/work", Galatea.Agent.WorkspaceAccess.ReadWrite)
        profile = None
        rawPrompt = false
        tools = Set.empty
        mode = Galatea.Agent.PermissionMode.Ask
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

                    testCaseTask "offline setup rejects a legacy store even with a valid configuration" (fun () ->
                        withDirectory "galatea-setup-legacy-" (fun home ->
                            task {
                                AgentDirectory.initialize home
                                let store = Directory.CreateDirectory(Config.storeDirectory home)
                                File.WriteAllText(Path.Combine(store.FullName, "channels.sqlite"), "legacy")

                                match!
                                    (SetupCommand.services home false).settings Threading.CancellationToken.None
                                with
                                | Error reason -> Expect.stringContains reason "legacy store" "same refusal as save"
                                | Ok _ -> failtest "incompatible store entered setup"
                            }))

                    testCaseTask "offline setup recognizes the unified store without configuration" (fun () ->
                        task {
                            withDirectorySync "galatea-offline-setup-" (fun directory ->
                                use _store = Galatea.Agent.Store.Open(Config.storeDirectory directory)
                                let services = SetupCommand.services directory false
                                let settings = services.settings Threading.CancellationToken.None

                                Expect.isError
                                    (settings.GetAwaiter().GetResult())
                                    "existing store requires configuration")
                        })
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

                            File.Copy(database, archiveDatabase, overwrite = true)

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
                ]
        ]
