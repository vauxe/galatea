module Galatea.App.MaintenanceTests

open System
open System.IO
open Expecto
open Galatea.App.Fixtures
open Galatea.App.Common
open Galatea.App.Providers

let private settings: Galatea.Agent.Settings =
    { providerProfile = None
      instructions = None
      model = "fixture"
      effort = None
      directory = "/work"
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
                testCase "backup cannot silently initialize a missing store" (fun () ->
                    let root = TestPaths.temporaryPath "galatea-missing-"
                    Expect.isError (Maintenance.backup root (root + "-backup")) "missing source refuses"
                    Expect.isFalse (Directory.Exists root) "source was not created") ] ]
