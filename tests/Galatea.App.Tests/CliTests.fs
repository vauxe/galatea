module Galatea.App.CliTests

open System.IO
open Expecto
open Galatea.App

let tests =
    testList
        "Galatea.App.CliTests"
        [ testList
              "unit"
              [ testCase "bare launch and options need no mode or data path"
                <| fun () ->
                    Expect.equal
                        (Cli.parse [||])
                        (Ok
                            { mode = CliMode.Open
                              thread = ThreadSelection.New
                              workingDirectory = None })
                        "bare launch opens a new conversation"

                    Expect.equal
                        (Cli.parse [| "--cwd"; "/workspace" |])
                        (Ok
                            { mode = CliMode.Open
                              thread = ThreadSelection.New
                              workingDirectory = Some "/workspace" })
                        "options can follow the executable directly"

                    for arguments in
                        [ [| "create" |]
                          [| "--agent"; "/path" |]
                          [| "--cwd" |]
                          [| "--thread"; "bad" |]
                          [| "--new-thread"; "--new-thread" |] ] do
                        Expect.isError (Cli.parse arguments) "obsolete or malformed arguments fail"
                testCase "platform data roots do not depend on workspace"
                <| fun () ->
                    let home = Path.GetTempPath()
                    let xdg = Path.Combine(home, "xdg")

                    Expect.equal
                        (AgentDirectory.resolveDefaultPath false false home home (Some xdg))
                        (Path.Combine(xdg, "galatea"))
                        "absolute XDG path"

                    for value in [ None; Some "relative"; Some "" ] do
                        Expect.equal
                            (AgentDirectory.resolveDefaultPath false false home home value)
                            (Path.Combine(home, ".local", "share", "galatea"))
                            "XDG fallback"

                    Expect.equal
                        (AgentDirectory.resolveDefaultPath false true home home None)
                        (Path.Combine(home, "Library", "Application Support", "Galatea"))
                        "macOS"

                    Expect.equal
                        (AgentDirectory.resolveDefaultPath true false home home None)
                        (Path.Combine(home, "Galatea"))
                        "Windows" ] ]
