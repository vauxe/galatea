module Galatea.App.SkillsTests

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

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 1024L }

let private exact value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value |> ok

let tests =
    testList
        "skills"
        [ testList
              "integration"
              [ testCase "materialized skills retain executable resources and reject changed copies"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-skill-copy-" + Guid.NewGuid().ToString("N"))

                    let source = Path.Combine(root, "source", "example")
                    let copies = Path.Combine(root, "workspace", ".galatea", "skills")
                    Directory.CreateDirectory source |> ignore

                    try
                        File.WriteAllText(
                            Path.Combine(source, "SKILL.md"),
                            "---\nname: example\ndescription: A script.\n---\nRun script.sh.\n"
                        )

                        let script = Path.Combine(source, "script.sh")
                        File.WriteAllText(script, "#!/bin/sh\nprintf original > artifact.txt\n")

                        if not (OperatingSystem.IsWindows()) then
                            File.SetUnixFileMode(
                                script,
                                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                            )

                        let directory, version, _ = SkillMaterialization.create copies "example" source

                        let repeated, repeatedVersion, _ =
                            SkillMaterialization.create copies "example" source

                        Expect.equal (repeated, repeatedVersion) (directory, version) "restart reuses exact package"
                        let copiedScript = Path.Combine(directory, "script.sh")

                        if not (OperatingSystem.IsWindows()) then
                            let mode = File.GetUnixFileMode copiedScript
                            Expect.isTrue (mode.HasFlag UnixFileMode.UserExecute) "script is executable"
                            Expect.isFalse (mode.HasFlag UnixFileMode.UserWrite) "copy has no write bit"

                            let start =
                                Diagnostics.ProcessStartInfo(
                                    copiedScript,
                                    WorkingDirectory = root,
                                    UseShellExecute = false
                                )

                            use child = Diagnostics.Process.Start start |> Option.ofObj |> Option.get
                            child.WaitForExit()
                            Expect.equal child.ExitCode 0 "copied script can run"

                            Expect.equal
                                (File.ReadAllText(Path.Combine(root, "artifact.txt")))
                                "original"
                                "script produces its artifact"

                        File.WriteAllText(script, "#!/bin/sh\nprintf changed > artifact.txt\n")
                        let changed, changedVersion, _ = SkillMaterialization.create copies "example" source
                        Expect.notEqual changedVersion version "resource-only change changes fingerprint"
                        Expect.notEqual changed directory "old running work keeps its path"
                        Expect.stringContains (File.ReadAllText copiedScript) "original" "old version stays intact"
                        File.SetAttributes(copiedScript, FileAttributes.Normal)
                        File.WriteAllText(copiedScript, "tampered")
                        File.WriteAllText(script, "#!/bin/sh\nprintf original > artifact.txt\n")

                        Expect.throws
                            (fun () -> SkillMaterialization.create copies "example" source |> ignore)
                            "changed saved copy refused"

                        if not (OperatingSystem.IsWindows()) then
                            File.CreateSymbolicLink(Path.Combine(source, "linked"), script) |> ignore
                            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok

                            let activation =
                                Skills.activate
                                    [ Path.GetDirectoryName source |> Option.ofObj |> Option.get ]
                                    (Some copies)
                                    limits
                                    store
                                |> ok

                            Expect.isEmpty activation.catalog "unsafe package is not activated with fallback resources"
                            Expect.hasLength activation.notices 1 "materialization failure is visible"
                    finally
                        for path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) do
                            if not ((File.GetAttributes path).HasFlag FileAttributes.ReparsePoint) then
                                File.SetAttributes(path, FileAttributes.Normal)

                        Directory.Delete(root, true)
                testCase "activation fixes instructions and confines resources"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-skills-new-" + Guid.NewGuid().ToString("N"))

                    let directory = Path.Combine(root, "skills")
                    let skill = Path.Combine(directory, "example")
                    Directory.CreateDirectory skill |> ignore

                    try
                        let instructions = Path.Combine(skill, "SKILL.md")

                        File.WriteAllText(
                            instructions,
                            "---\nname: example\ndescription: An example skill.\n---\nRead the resource before answering.\n"
                        )

                        File.WriteAllText(Path.Combine(skill, "reference.txt"), "resource fact")
                        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                        let activation = Skills.activate [ directory ] None limits store |> ok
                        Expect.equal (activation.catalog |> List.map _.name) [ "example" ] "manifest is discovered"
                        let tool = activation.registration |> Option.get

                        let context =
                            { session = SessionId.derive [ "skill" ] |> ok
                              binding =
                                { model = "fixture"
                                  dialect = "test"
                                  reasoningEffort = None
                                  workingDirectory = root
                                  tools = set [ "skill" ]
                                  readScope = []
                                  writeScope = [] }
                              callId = CallId.derive [ "skill" ] |> ok
                              attemptId = AttemptId.derive [ "skill" ] |> ok
                              kind = AttemptKind.Execute
                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let invoke raw =
                            tool.execute
                                context
                                { name = "skill"
                                  arguments = exact raw }
                                CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        match invoke """{"operation":"resource","name":"example","path":"reference.txt"}""" with
                        | CallOutcome.Returned(Some content) ->
                            Expect.stringContains
                                (Content.preview content)
                                "resource fact"
                                "confined resource is readable without workspace authority"
                        | value -> failtestf "unexpected resource result %A" value

                        let large = String.replicate 20_000 "x"
                        File.WriteAllText(Path.Combine(skill, "large.txt"), large)

                        match invoke """{"operation":"resource","name":"example","path":"large.txt"}""" with
                        | CallOutcome.Returned(Some content) ->
                            let reference =
                                AgentContent.parts content
                                |> List.choose (function
                                    | ContentPart.Reference value -> Some value
                                    | _ -> None)
                                |> List.exactlyOne

                            Expect.equal
                                (ExactContentRef.mediaType reference)
                                "text/plain; charset=utf-8"
                                "large text keeps its media type"

                            Expect.equal
                                (store.ReadContent(reference, 0L, large.Length, large.Length) |> ok)
                                (Utf8.encode large)
                                "large text is retained exactly"
                        | value -> failtestf "unexpected large resource result %A" value

                        match invoke """{"operation":"resource","name":"example","path":"../outside.txt"}""" with
                        | CallOutcome.Refused _ -> ()
                        | value -> failtestf "traversal was accepted %A" value

                        File.AppendAllText(instructions, "changed")

                        match invoke """{"operation":"load","name":"example"}""" with
                        | CallOutcome.Refused _ -> ()
                        | value -> failtestf "changed instructions were silently reactivated %A" value
                    finally
                        Directory.Delete(root, true) ] ]
