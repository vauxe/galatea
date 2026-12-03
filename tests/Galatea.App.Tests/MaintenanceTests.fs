module Galatea.App.MaintenanceTests

open System
open System.IO
open Expecto
open Galatea.App.Fixtures
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Providers

let private settings: Galatea.Agent.Settings =
    { providerProfile = None
      instructions = None
      model = "fixture"
      effort = None
      workspace = Galatea.Agent.Workspace.Dir("/work", Galatea.Agent.WorkspaceAccess.ReadWrite)
      profile = None
      rawPrompt = false
      tools = Set.empty
      mode = Galatea.Agent.PermissionMode.Ask }

/// A store with one Session, one message, and one Session file.
let private seed (source: string) =
    use store = Galatea.Agent.Store.Open(Path.Combine(source, "agent"))

    let session =
        store.CreateSession(settings, None, Some "kept", DateTimeOffset.UtcNow)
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
        [ testList
              "integration"
              [ testCase "backup and restore preserve Sessions and files and never overwrite data" (fun () ->
                    withDirectorySync "galatea-maintenance-" (fun root ->
                        let source = Path.Combine(root, "source")
                        AgentDirectory.initialize source
                        let session = seed source
                        let archive = Path.Combine(root, "archive")
                        Maintenance.backup source archive |> ok
                        let target = Path.Combine(root, "target")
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

                        Expect.isError (Maintenance.restore target archive) "restore never overwrites existing data"
                        Expect.isError (Maintenance.backup source archive) "backup refuses a non-empty destination"))
                testCase "backup refuses while a host has the store open" (fun () ->
                    withDirectorySync "galatea-maintenance-busy-" (fun root ->
                        let source = Path.Combine(root, "source")
                        AgentDirectory.initialize source
                        seed source |> ignore
                        use _running = Galatea.Agent.Store.Open(Path.Combine(source, "agent"))

                        Expect.isError
                            (Maintenance.backup source (Path.Combine(root, "archive")))
                            "an open store cannot be copied consistently"))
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

                        Expect.isFalse (Directory.Exists target) "overlap was refused before claiming the supervisor"))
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
                        Expect.isEmpty (Directory.GetFileSystemEntries archive) "existing empty archive stays empty"
                        Expect.isEmpty (Directory.GetDirectories(root, ".galatea-copy-*")) "no backup staging remains"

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

                        Expect.isFalse (Directory.Exists target) "no target directory or supervisor lock was created"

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
                    Expect.isFalse (Directory.Exists root) "source was not created") ] ]
