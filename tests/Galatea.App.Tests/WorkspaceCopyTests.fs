module Galatea.App.WorkspaceCopyTests

open System
open System.IO
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private fixture action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-workspace-copy-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        let authority =
            LocalAuthority.tryCreate root [ Path.Combine(root, "private") ] |> ok

        let binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              readScope = [ root ]
              writeScope = [ root ]
              tools = set [ "open"; "apply_patch"; "shell" ] }

        let context =
            { session = SessionId.derive [ "copy" ] |> ok
              binding = binding
              callId = CallId.derive [ "copy" ] |> ok
              attemptId = AttemptId.derive [ "copy" ] |> ok
              kind = AttemptKind.Execute
              deadline = Instant Int64.MaxValue
              stream = ignore
              observeUsage = ignore }

        File.WriteAllText(Path.Combine(root, "input.txt"), "original")
        Directory.CreateDirectory(Path.Combine(root, "private")) |> ignore
        File.WriteAllText(Path.Combine(root, "private", "secret.txt"), "excluded")
        Directory.CreateDirectory(Path.Combine(root, ".git")) |> ignore
        File.WriteAllText(Path.Combine(root, ".git", "config"), "metadata")
        action root authority context binding
    finally
        Directory.Delete(root, true)

let tests =
    testList
        "workspace copies"
        [ testList
              "integration"
              [ testCase "copies preserve task identity and confine edits to inherited resources"
                <| fun () ->
                    fixture (fun root authority context binding ->
                        let copied =
                            WorkspaceCopy.create authority context binding binding CancellationToken.None

                        Expect.equal
                            (File.ReadAllText(Path.Combine(copied.workingDirectory, "input.txt")))
                            "original"
                            "snapshot captured"

                        Expect.equal copied.readScope [ copied.workingDirectory ] "reads mapped"
                        Expect.equal copied.writeScope [ copied.workingDirectory ] "writes mapped"

                        Expect.isFalse
                            (copied.tools.Contains "shell")
                            "whole-workspace shell cannot enforce a narrower copy"

                        Expect.isFalse
                            (Directory.Exists(Path.Combine(copied.workingDirectory, "private")))
                            "excluded source never copied"

                        Expect.isFalse
                            (Directory.Exists(Path.Combine(copied.workingDirectory, ".git")))
                            "repository metadata not copied"

                        File.WriteAllText(Path.Combine(root, "input.txt"), "new source")
                        File.WriteAllText(Path.Combine(copied.workingDirectory, "input.txt"), "child edit")

                        let repeated =
                            WorkspaceCopy.create authority context binding binding CancellationToken.None

                        Expect.equal repeated copied "same Call reuses its completed copy"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(repeated.workingDirectory, "input.txt")))
                            "child edit"
                            "retry preserves child edits"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(root, "input.txt")))
                            "new source"
                            "copy edits do not touch parent"

                        let secondContext =
                            { context with
                                callId = CallId.derive [ "other-copy" ] |> ok }

                        let second =
                            WorkspaceCopy.create authority secondContext binding binding CancellationToken.None

                        Expect.notEqual
                            second.workingDirectory
                            copied.workingDirectory
                            "different Calls get separate copies"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(second.workingDirectory, "input.txt")))
                            "new source"
                            "new task captures current source"

                        Expect.throws
                            (fun () ->
                                WorkspaceCopy.create
                                    authority
                                    secondContext
                                    { binding with writeScope = [] }
                                    binding
                                    CancellationToken.None
                                |> ignore)
                            "current authority still enforced on retry"

                        Expect.throws
                            (fun () ->
                                WorkspaceCopy.create
                                    authority
                                    secondContext
                                    binding
                                    { binding with
                                        readScope = [ Path.GetTempPath() ] }
                                    CancellationToken.None
                                |> ignore)
                            "copy cannot widen requested source authority")
                testCase "cancelled and linked captures never publish a completed workspace"
                <| fun () ->
                    fixture (fun root authority context binding ->
                        let copies = Path.Combine(root, "artifacts", "galatea", "delegates")
                        let destination = Path.Combine(copies, CallId.toText context.callId)
                        use stop = new CancellationTokenSource()
                        stop.Cancel()

                        Expect.throws
                            (fun () -> WorkspaceCopy.create authority context binding binding stop.Token |> ignore)
                            "cancelled capture stops"

                        Expect.isFalse (Directory.Exists destination) "no completed directory on cancellation"
                        Expect.isEmpty (Directory.EnumerateDirectories copies |> Seq.toList) "owned staging removed"

                        if not (OperatingSystem.IsWindows()) then
                            File.CreateSymbolicLink(Path.Combine(root, "link"), Path.Combine(root, "input.txt"))
                            |> ignore

                            Expect.throws
                                (fun () ->
                                    WorkspaceCopy.create authority context binding binding CancellationToken.None
                                    |> ignore)
                                "links refused"

                            Expect.isFalse (Directory.Exists destination) "linked capture has no completed directory"

                            Expect.isEmpty
                                (Directory.EnumerateDirectories copies |> Seq.toList)
                                "failed staging removed") ] ]
