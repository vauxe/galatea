module Galatea.App.AgentDirectoryTests

open System.IO
open Expecto
open Galatea.App

let tests =
    testList
        "agent directory"
        [ testList
              "unit"
              [ testCase "defaults to .galatea under the user profile"
                <| fun () ->
                    let home = Path.Combine(Path.GetTempPath(), "galatea-directory-home")
                    let expected = Path.Combine(home, ".galatea")

                    Expect.equal (AgentDirectory.resolvePath home None) expected "unset GALATEA_HOME"
                    Expect.equal (AgentDirectory.resolvePath home (Some "")) expected "empty GALATEA_HOME"

                testCase "uses an absolute GALATEA_HOME override"
                <| fun () ->
                    let home = Path.Combine(Path.GetTempPath(), "galatea-directory-home")
                    let overridePath = Path.Combine(Path.GetTempPath(), "galatea-directory-override")

                    Expect.equal
                        (AgentDirectory.resolvePath home (Some overridePath))
                        overridePath
                        "absolute GALATEA_HOME"

                testCase "rejects a relative GALATEA_HOME override"
                <| fun () ->
                    let home = Path.Combine(Path.GetTempPath(), "galatea-directory-home")

                    Expect.throws
                        (fun () -> AgentDirectory.resolvePath home (Some "relative-path") |> ignore)
                        "GALATEA_HOME must be absolute" ] ]
