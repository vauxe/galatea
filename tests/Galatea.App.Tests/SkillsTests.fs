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
              [ testCase "activation fixes instructions and confines resources"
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
                        let activation = Skills.activate [ directory ] limits store |> ok
                        Expect.equal (activation.catalog |> List.map _.name) [ "example" ] "manifest is discovered"
                        Expect.equal activation.catalog.Head.source instructions "source remains the installed file"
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

                        match invoke """{"operation":"load","name":"example"}""" with
                        | CallOutcome.Returned(Some content) ->
                            Expect.stringContains (Content.preview content) "Read the resource" "instructions load"
                        | value -> failtestf "unexpected instruction result %A" value

                        match invoke """{"operation":"resource","name":"example","path":"reference.txt"}""" with
                        | CallOutcome.Returned(Some content) ->
                            Expect.stringContains
                                (Content.preview content)
                                "resource fact"
                                "confined resource is readable without workspace authority"
                        | value -> failtestf "unexpected resource result %A" value

                        File.WriteAllText(Path.Combine(skill, "reference.txt"), "updated resource fact")

                        match invoke """{"operation":"resource","name":"example","path":"reference.txt"}""" with
                        | CallOutcome.Returned(Some content) ->
                            Expect.stringContains
                                (Content.preview content)
                                "updated resource fact"
                                "resource reads use the installed file"
                        | value -> failtestf "unexpected updated resource result %A" value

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

                        File.WriteAllBytes(Path.Combine(skill, "oversized.bin"), Array.zeroCreate<byte> 1_048_577)

                        match invoke """{"operation":"resource","name":"example","path":"oversized.bin"}""" with
                        | CallOutcome.Refused _ -> ()
                        | value -> failtestf "oversized resource was accepted %A" value

                        if not (OperatingSystem.IsWindows()) then
                            File.CreateSymbolicLink(
                                Path.Combine(skill, "linked.txt"),
                                Path.Combine(skill, "reference.txt")
                            )
                            |> ignore

                            match invoke """{"operation":"resource","name":"example","path":"linked.txt"}""" with
                            | CallOutcome.Refused _ -> ()
                            | value -> failtestf "linked resource was accepted %A" value

                        File.AppendAllText(instructions, "changed")

                        match invoke """{"operation":"load","name":"example"}""" with
                        | CallOutcome.Refused _ -> ()
                        | value -> failtestf "changed instructions were silently reactivated %A" value
                    finally
                        Directory.Delete(root, true) ] ]
