module Galatea.App.SkillsTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.App.Fixtures
open Galatea.Core
open Galatea.Runtime

let private skillLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 1024L }

let private skillExact value =
    ExactText.tryCreate skillLimits.maxInlineUtf8Bytes value |> ok

let private invoke root (tool: ToolAdapter) raw =
    let context =
        { session = SessionId.derive [ "skill" ] |> ok
          binding =
            { model = "fixture"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = set [ "skill" ] }
          callId = CallId.derive [ "skill" ] |> ok
          deadline = Instant Int64.MaxValue
          stream = ignore
          observeUsage = ignore }

    executePrepared
        skillLimits
        tool
        context
        { name = "skill"
          arguments = skillExact raw }
        CancellationToken.None

let private withCatalog contentLimits (descriptions: (string * string) list) test =
    withDirectory "galatea-skills-boundary-" (fun root ->
        task {
            let directory = Path.Combine(root, "installed", "skills")

            for name, description in descriptions do
                let package = Path.Combine(directory, name)
                Directory.CreateDirectory package |> ignore

                File.WriteAllText(
                    Path.Combine(package, "SKILL.md"),
                    $"---\nname: {name}\ndescription: {description}\n---\nInstructions.\n"
                )

            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
            let activation = Skills.activate [ directory ] contentLimits store |> ok
            Expect.equal activation.catalog.Length descriptions.Length "all fixture packages activate"
            return! test root directory store activation (invoke root (Option.get activation.registration))
        })

let private page raw =
    function
    | CallOutcome.Returned(Some content) ->
        let text = Content.preview content
        use document = JsonDocument.Parse text
        let root = document.RootElement

        let names =
            root.GetProperty("skills").EnumerateArray()
            |> Seq.map (fun item -> item.GetProperty("name").GetString() |> Option.ofObj |> Option.get)
            |> Seq.toList

        let next =
            match root.TryGetProperty "next_offset" with
            | true, value -> Some(value.GetInt32())
            | _ -> None

        text, names, next
    | other -> failtestf "catalog %s returned %A" raw other

let private expectRefused label call =
    task {
        match! call with
        | CallOutcome.Refused _ -> ()
        | other -> failtestf "%s: %A" label other
    }

let private expectReturned label call =
    task {
        match! call with
        | CallOutcome.Returned(Some content) -> return content
        | other -> return failtestf "%s %A" label other
    }

let tests =
    testList
        "skills"
        [ testList
              "integration"
              [ testCaseTask "malformed catalog parameters are refused" (fun () ->
                    withCatalog skillLimits [ "example", "Example." ] (fun _ _ _ _ invoke ->
                        task {
                            for field in [ "offset"; "page_size" ] do
                                for value in
                                    [ "null"; "true"; "\"0\""; "{}"; "[]"; "1.5"; "1e100"; "2147483648"; "-1" ] do
                                    let raw = $"{{\"operation\":\"catalog\",\"{field}\":{value}}}"
                                    do! expectRefused $"invalid parameter {raw} returned" (invoke raw)

                            for raw in
                                [ """{"operation":"catalog","page_size":0}"""
                                  """{"operation":"catalog","page_size":33}""" ] do
                                do! expectRefused "invalid page size returned" (invoke raw)

                            let raw = """{"operation":"catalog","offset":2147483647}"""
                            let! outcome = invoke raw
                            let _, entries, next = page raw outcome
                            Expect.isEmpty entries "offset after the catalog returns an empty page"
                            Expect.isNone next "empty terminal page has no continuation"
                        }))
                testCaseTask "catalog pages respect serialized bytes and requested counts" (fun () ->
                    task {
                        let bounded =
                            { skillLimits with
                                maxInlineUtf8Bytes = 65_536L }

                        let descriptions =
                            [ for i in 1..16 -> sprintf "example%02d" i, String.replicate 1024 "界" ]

                        do!
                            withCatalog bounded descriptions (fun _ _ _ _ invoke ->
                                task {
                                    let names = ResizeArray<string>()
                                    let mutable next = Some 0
                                    let mutable pages = 0

                                    while next.IsSome && pages < 16 do
                                        let offset = next.Value

                                        let raw =
                                            if pages = 0 then
                                                """{"operation":"catalog"}"""
                                            else
                                                $"{{\"operation\":\"catalog\",\"offset\":{offset}}}"

                                        let! outcome = invoke raw
                                        let text, entries, continuation = page raw outcome
                                        use document = JsonDocument.Parse text

                                        match continuation with
                                        | Some nextOffset ->
                                            let arguments = document.RootElement.GetProperty "next_read"

                                            Expect.equal
                                                (arguments.GetProperty("operation").GetString())
                                                "catalog"
                                                "continuation selects the same operation"

                                            let! result = invoke (arguments.GetRawText())
                                            let _, continued, _ = page "next_read" result

                                            Expect.equal
                                                continued.Head
                                                (fst descriptions[nextOffset])
                                                "continuation starts with the next actual entry"
                                        | None -> ()

                                        Expect.isLessThanOrEqual
                                            (int64 (Utf8.byteCount text))
                                            bounded.maxInlineUtf8Bytes
                                            "serialized JSON fits"

                                        Expect.isNonEmpty entries "every continuing page advances"

                                        if pages = 0 then
                                            Expect.isLessThan entries.Length 16 "byte limit shortens the default page"

                                        continuation
                                        |> Option.iter (fun v ->
                                            Expect.equal v (offset + entries.Length) "cursor follows actual entries")

                                        names.AddRange entries
                                        next <- continuation
                                        pages <- pages + 1

                                    Expect.isNone next "pagination terminates"

                                    Expect.equal
                                        (List.ofSeq names)
                                        (List.map fst descriptions)
                                        "all names appear once in order"

                                    let raw = """{"operation":"catalog","page_size":2}"""
                                    let! counted = invoke raw
                                    let _, entries, next = page raw counted
                                    Expect.hasLength entries 2 "requested count also bounds the page"
                                    Expect.equal next (Some 2) "count-limited page has the right cursor"
                                })

                        do!
                            withCatalog
                                { skillLimits with
                                    maxInlineUtf8Bytes = 1024L }
                                [ "example", String.replicate 300 "<" ]
                                (fun _ _ _ _ invoke ->
                                    expectRefused
                                        "an individually oversized entry must refuse, not return an empty continuing page"
                                        (invoke """{"operation":"catalog"}"""))
                    })
                testCaseTask "loads reject replaced package directories and ancestors" (fun () ->
                    task {
                        if not (OperatingSystem.IsWindows()) then
                            for scope in [ "package"; "skills"; "ancestor" ] do
                                do!
                                    withCatalog
                                        skillLimits
                                        [ "example", "Example." ]
                                        (fun root directory store _ invoke ->
                                            task {
                                                let package = Path.Combine(directory, "example")

                                                let replaced =
                                                    match scope with
                                                    | "package" -> package
                                                    | "skills" -> directory
                                                    | _ ->
                                                        Path.GetDirectoryName directory |> Option.ofObj |> Option.get

                                                let outside = Path.Combine(root, "outside")

                                                let target =
                                                    Path.Combine(outside, Path.GetRelativePath(replaced, package))

                                                Directory.CreateDirectory target |> ignore

                                                File.Copy(
                                                    Path.Combine(package, "SKILL.md"),
                                                    Path.Combine(target, "SKILL.md")
                                                )

                                                File.WriteAllText(Path.Combine(target, "fact.txt"), "outside package")
                                                let saved = replaced + ".saved"
                                                Directory.Move(replaced, saved)
                                                Directory.CreateSymbolicLink(replaced, outside) |> ignore

                                                try
                                                    for raw in
                                                        [ """{"operation":"load","name":"example"}"""
                                                          """{"operation":"resource","name":"example","path":"fact.txt"}""" ] do
                                                        do!
                                                            expectRefused
                                                                $"{scope} replacement escaped the package boundary"
                                                                (invoke raw)

                                                    match Skills.activate [ directory ] skillLimits store with
                                                    | Error _ -> ()
                                                    | Ok activation ->
                                                        Expect.isEmpty
                                                            activation.catalog
                                                            "activation also rejects linked package ancestors"
                                                finally
                                                    Directory.Delete replaced
                                                    Directory.Move(saved, replaced)
                                            })
                    })
                testCaseTask "activation fixes instructions and confines resources" (fun () ->
                    withDirectory "galatea-skills-new-" (fun root ->
                        task {
                            let directory = Path.Combine(root, "skills")
                            let skill = Path.Combine(directory, "example")
                            Directory.CreateDirectory skill |> ignore
                            let instructions = Path.Combine(skill, "SKILL.md")

                            File.WriteAllText(
                                instructions,
                                "---\nname: example\ndescription: An example skill.\n---\nRead the resource before answering.\n"
                            )

                            File.WriteAllText(Path.Combine(skill, "reference.txt"), "resource fact")
                            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                            let activation = Skills.activate [ directory ] skillLimits store |> ok

                            Expect.equal
                                (activation.catalog |> List.map _.name)
                                [ "example" ]
                                "manifest is discovered"

                            Expect.equal
                                activation.catalog.Head.source
                                instructions
                                "source remains the installed file"

                            let invoke = invoke root (Option.get activation.registration)

                            let! loaded =
                                expectReturned
                                    "unexpected instruction result"
                                    (invoke """{"operation":"load","name":"example"}""")

                            Expect.stringContains (Content.preview loaded) "Read the resource" "instructions load"

                            let! res1 =
                                expectReturned
                                    "unexpected resource result"
                                    (invoke """{"operation":"resource","name":"example","path":"reference.txt"}""")

                            Expect.stringContains
                                (Content.preview res1)
                                "resource fact"
                                "confined resource is readable without workspace authority"

                            File.WriteAllText(Path.Combine(skill, "reference.txt"), "updated resource fact")

                            let! res2 =
                                expectReturned
                                    "unexpected updated resource result"
                                    (invoke """{"operation":"resource","name":"example","path":"reference.txt"}""")

                            Expect.stringContains
                                (Content.preview res2)
                                "updated resource fact"
                                "resource reads use the installed file"

                            let large = String.replicate 20_000 "x"
                            File.WriteAllText(Path.Combine(skill, "large.txt"), large)

                            let! largeContent =
                                expectReturned
                                    "unexpected large resource result"
                                    (invoke """{"operation":"resource","name":"example","path":"large.txt"}""")

                            let reference =
                                AgentContent.parts largeContent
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

                            do!
                                expectRefused
                                    "traversal was accepted"
                                    (invoke """{"operation":"resource","name":"example","path":"../outside.txt"}""")

                            File.WriteAllBytes(Path.Combine(skill, "oversized.bin"), Array.zeroCreate<byte> 1_048_577)

                            do!
                                expectRefused
                                    "oversized resource was accepted"
                                    (invoke """{"operation":"resource","name":"example","path":"oversized.bin"}""")

                            if not (OperatingSystem.IsWindows()) then
                                File.CreateSymbolicLink(
                                    Path.Combine(skill, "linked.txt"),
                                    Path.Combine(skill, "reference.txt")
                                )
                                |> ignore

                                do!
                                    expectRefused
                                        "linked resource was accepted"
                                        (invoke """{"operation":"resource","name":"example","path":"linked.txt"}""")

                            File.AppendAllText(instructions, "changed")

                            do!
                                expectRefused
                                    "changed instructions were silently reactivated"
                                    (invoke """{"operation":"load","name":"example"}""")
                        })) ] ]
