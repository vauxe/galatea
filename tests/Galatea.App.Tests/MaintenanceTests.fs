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

                        let archive = Path.Combine(root, "archive")
                        Maintenance.backup source archive |> ok
                        let target = Path.Combine(root, "target")
                        Maintenance.restore target archive |> ok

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
