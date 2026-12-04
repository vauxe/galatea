module Galatea.App.AgentDirectoryTests

open System.IO
open Expecto
open Galatea.App.Common

let private home = Path.Combine(Path.GetTempPath(), "galatea-directory-home")

let tests =
    testList
        "agent directory"
        [
            testList
                "unit"
                [
                    testCase "defaults to .galatea under the user profile" (fun () ->
                        let expected = Path.Combine(home, ".galatea")
                        Expect.equal (AgentDirectory.resolvePath home None) expected "unset GALATEA_HOME"
                        Expect.equal (AgentDirectory.resolvePath home (Some "")) expected "empty GALATEA_HOME")
                    testCase "legacy stores stop initialization before installing a default configuration" (fun () ->
                        Fixtures.withDirectorySync "legacy-init-" (fun data ->
                            let agent = Directory.CreateDirectory(Path.Combine(data, "agent"))
                            File.WriteAllText(Path.Combine(agent.FullName, "channels.sqlite"), "legacy")
                            Expect.throwsT<InvalidDataException> (fun () -> AgentDirectory.initialize data) "refused"

                            Expect.isFalse
                                (File.Exists(Path.Combine(data, "config.json")))
                                "defaults were not installed"))
                    testCase "uses an absolute GALATEA_HOME override" (fun () ->
                        let overridePath = Path.Combine(Path.GetTempPath(), "galatea-directory-override")

                        Expect.equal
                            (AgentDirectory.resolvePath home (Some overridePath))
                            overridePath
                            "absolute GALATEA_HOME")
                    testCase "rejects a relative GALATEA_HOME override" (fun () ->
                        Expect.throws
                            (fun () -> AgentDirectory.resolvePath home (Some "relative-path") |> ignore)
                            "GALATEA_HOME must be absolute")
                ]
        ]
