module Galatea.App.MaintenanceTests

open System.IO
open Expecto
open Galatea.App.Fixtures
open Galatea.Runtime

let tests =
    testList
        "maintenance"
        [ testList
              "integration"
              [ testCase "portable restore installs a safe profile and never overwrites data" (fun () ->
                    withDirectorySync "galatea-maintenance-" (fun root ->
                        let source = Path.Combine(root, "source")
                        AgentDirectory.initialize source

                        do
                            use _ = Store.openDirectory (Path.Combine(source, "store")) |> ok
                            ()

                        // An earlier restore can leave an evidence archive in the store. Backup preserves it.
                        let evidence =
                            Path.Combine(source, "store", "evidence", "shell-sessions", "lost-command")

                        Directory.CreateDirectory evidence |> ignore
                        File.WriteAllText(Path.Combine(evidence, "unread-output.txt"), "bytes")
                        let archive = Path.Combine(root, "archive")
                        Maintenance.backup source archive |> ok
                        let target = Path.Combine(root, "target")
                        Maintenance.restore target archive |> ok

                        Expect.equal
                            (File.ReadAllText(
                                Path.Combine(
                                    target,
                                    "store",
                                    "evidence",
                                    "shell-sessions",
                                    "lost-command",
                                    "unread-output.txt"
                                )
                            ))
                            "bytes"
                            "archived evidence survives backup and restore"

                        Expect.isFalse
                            (Directory.Exists(Path.Combine(target, "store", "shell-sessions")))
                            "restored evidence cannot become a live shell handle"

                        Expect.isFalse
                            (File.Exists(Path.Combine(target, "store", "evidence", "availability.json")))
                            "backup no longer writes a shell availability inventory"

                        Expect.equal
                            (Config.load target |> ok).model.kind
                            ProviderKind.Stub
                            "restored data cannot call a paid provider by default"

                        Expect.isFalse
                            (File.Exists(Path.Combine(target, "AGENTS.md")))
                            "restore does not create user instructions"

                        Expect.isError (Maintenance.restore target archive) "restore never overwrites existing data"
                        use restored = Store.openDirectory (Path.Combine(target, "store")) |> ok
                        Expect.isEmpty (restored.Sessions() |> ok) "restored database opens"))
                testCase "backup cannot silently initialize a missing store" (fun () ->
                    let root = TestPaths.temporaryPath "galatea-missing-"
                    Expect.isError (Maintenance.backup root (root + "-backup")) "missing source refuses"
                    Expect.isFalse (Directory.Exists root) "source was not created") ] ]
