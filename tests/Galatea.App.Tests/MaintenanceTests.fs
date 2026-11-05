module Galatea.App.MaintenanceTests

open System
open System.IO
open Expecto
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let tests =
    testList
        "maintenance"
        [ testList
              "integration"
              [ testCase "portable restore installs a safe profile and never overwrites data"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-maintenance-" + Guid.NewGuid().ToString("N"))

                    try
                        let source = Path.Combine(root, "source")
                        AgentDirectory.initialize source

                        do
                            use store = Store.openDirectory (Path.Combine(source, "store")) |> ok
                            ()

                        let evidence = Path.Combine(source, "store", "shell-sessions", "lost-command")
                        Directory.CreateDirectory evidence |> ignore

                        ShellWorkerStore.writeState
                            evidence
                            { ShellWorkerStore.initialState () with
                                status = "lost"
                                ownershipComplete = false
                                capturedBytes = 5L }

                        File.WriteAllText(Path.Combine(evidence, "unread-output.txt"), "bytes")
                        let archive = Path.Combine(root, "archive")

                        do
                            use writer =
                                new FileStream(
                                    Path.Combine(evidence, "worker.lock"),
                                    FileMode.OpenOrCreate,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )

                            Expect.isError
                                (Maintenance.backup source archive)
                                "live evidence writer prevents inconsistent snapshot"

                            writer.Flush()

                        let hostEvidence =
                            Path.Combine(source, "store", "host-shell-sessions", "host-command")

                        Directory.CreateDirectory hostEvidence |> ignore
                        File.WriteAllText(Path.Combine(hostEvidence, "output.txt"), "host bytes")

                        do
                            use writer =
                                new FileStream(
                                    Path.Combine(hostEvidence, "worker.lock"),
                                    FileMode.OpenOrCreate,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )

                            Expect.isError
                                (Maintenance.backup source archive)
                                "host worker also prevents inconsistent backup"

                            writer.Flush()

                        Maintenance.backup source archive |> ok
                        let target = Path.Combine(root, "target")
                        Maintenance.restore target archive |> ok

                        Expect.equal
                            (File.ReadAllText(
                                Path.Combine(
                                    target,
                                    "store",
                                    "evidence",
                                    "host-shell-sessions",
                                    "host-command",
                                    "output.txt"
                                )
                            ))
                            "host bytes"
                            "host evidence survives restore"

                        Expect.isFalse
                            (Directory.Exists(Path.Combine(target, "store", "host-shell-sessions")))
                            "restored evidence cannot resume host commands"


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
                            "unread evidence survives restore"

                        Expect.isFalse
                            (Directory.Exists(Path.Combine(target, "store", "shell-sessions")))
                            "restored evidence cannot become a live shell handle"

                        Expect.equal
                            (Config.load target |> ok).model.kind
                            ProviderKind.Stub
                            "restored data cannot call a paid provider by default"

                        Expect.isFalse
                            (File.Exists(Path.Combine(target, "AGENTS.md")))
                            "restore does not create user instructions"

                        Expect.isError (Maintenance.restore target archive) "restore never overwrites existing data"
                        use restored = Store.openDirectory (Path.Combine(target, "store")) |> ok
                        Expect.isEmpty (restored.Sessions() |> ok) "restored database opens"
                    finally
                        if Directory.Exists root then
                            Directory.Delete(root, true)
                testCase "backup cannot silently initialize a missing store"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-missing-" + Guid.NewGuid().ToString("N"))

                    Expect.isError (Maintenance.backup root (root + "-backup")) "missing source refuses"
                    Expect.isFalse (Directory.Exists root) "source was not created" ] ]
