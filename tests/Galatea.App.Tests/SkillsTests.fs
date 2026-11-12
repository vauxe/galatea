module Galatea.App.SkillsTests

open System
open System.IO
open System.Text.Json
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

let private executePrepared (adapter: ToolAdapter) (context: OperationContext) request cancellation =
    match adapter.prepare context.callId request with
    | Ok prepared -> prepared.run context cancellation
    | Error reason ->
        System.Threading.Tasks.Task.FromResult(CallOutcome.Refused(Problem.create (Content.text limits reason |> ok)))

let private invoke root (tool: ToolAdapter) raw =
    task {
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

        return!
            (executePrepared
                tool
                context
                { name = "skill"
                  arguments = exact raw }
                CancellationToken.None)

    }

let private withCatalog contentLimits (descriptions: (string * string) list) test =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-skills-boundary-" + Guid.NewGuid().ToString("N"))

        let directory = Path.Combine(root, "installed", "skills")

        try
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
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let private page raw =
    function
    | CallOutcome.Returned(Some content) ->
        let text = Content.preview content
        use document = JsonDocument.Parse text
        let json = document.RootElement

        let names =
            json.GetProperty("skills").EnumerateArray()
            |> Seq.map (fun item -> item.GetProperty("name").GetString() |> Option.ofObj |> Option.get)
            |> Seq.toList

        let next =
            match json.TryGetProperty "next_offset" with
            | true, value -> Some(value.GetInt32())
            | _ -> None

        text, names, next
    | other -> failtestf "catalog %s returned %A" raw other

let private parameters () =
    task {
        return!
            withCatalog limits [ "example", "Example." ] (fun _ _ _ _ invoke ->
                task {
                    for field in [ "offset"; "page_size" ] do
                        for value in [ "null"; "true"; "\"0\""; "{}"; "[]"; "1.5"; "1e100"; "2147483648"; "-1" ] do
                            let raw = sprintf "{\"operation\":\"catalog\",\"%s\":%s}" field value
                            let! awaited2 = invoke raw

                            match awaited2 with
                            | CallOutcome.Refused _ -> ()
                            | other -> failtestf "invalid parameter %s returned %A" raw other

                    for raw in
                        [ """{"operation":"catalog","page_size":0}"""
                          """{"operation":"catalog","page_size":33}""" ] do
                        let! awaited3 = invoke raw

                        match awaited3 with
                        | CallOutcome.Refused _ -> ()
                        | other -> failtestf "invalid page size returned %A" other

                    let raw = """{"operation":"catalog","offset":2147483647}"""
                    let! awaited4 = invoke raw
                    let _, entries, next = awaited4 |> page raw
                    Expect.isEmpty entries "offset after the catalog returns an empty page"
                    return Expect.isNone next "empty terminal page has no continuation"
                })

    }

let private byteBoundedPages () =
    task {
        let bounded =
            { limits with
                maxInlineUtf8Bytes = 65_536L }

        let descriptions =
            [ for index in 1..16 -> sprintf "example%02d" index, String.replicate 1024 "界" ]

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
                                sprintf "{\"operation\":\"catalog\",\"offset\":%d}" offset

                        let! awaited5 = invoke raw
                        let text, entries, continuation = awaited5 |> page raw
                        use document = JsonDocument.Parse text

                        match continuation with
                        | Some nextOffset ->
                            let arguments = document.RootElement.GetProperty "next_read"

                            Expect.equal
                                (arguments.GetProperty("operation").GetString())
                                "catalog"
                                "continuation selects the same operation"

                            let! result = invoke (arguments.GetRawText())
                            let _, continued, _ = result |> page "next_read"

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
                        |> Option.iter (fun value ->
                            Expect.equal value (offset + entries.Length) "cursor follows actual entries")

                        names.AddRange entries
                        next <- continuation
                        pages <- pages + 1

                    Expect.isNone next "pagination terminates"
                    Expect.equal (List.ofSeq names) (List.map fst descriptions) "all names appear once in order"
                    let raw = """{"operation":"catalog","page_size":2}"""
                    let! awaited7 = invoke raw
                    let _, entries, next = awaited7 |> page raw
                    Expect.hasLength entries 2 "requested count also bounds the page"
                    return Expect.equal next (Some 2) "count-limited page has the right cursor"
                })


        return!
            withCatalog
                { limits with
                    maxInlineUtf8Bytes = 1024L }
                [ "example", String.replicate 300 "<" ]
                (fun _ _ _ _ invoke ->
                    task {
                        let! awaited8 = invoke """{"operation":"catalog"}"""

                        match awaited8 with
                        | CallOutcome.Refused _ -> return ()
                        | other ->
                            return
                                failtestf
                                    "an individually oversized entry must refuse, not return an empty continuing page: %A"
                                    other
                    })

    }

let private replacedDirectories () =
    task {
        if not (OperatingSystem.IsWindows()) then
            for scope in [ "package"; "skills"; "ancestor" ] do
                do!
                    withCatalog limits [ "example", "Example." ] (fun root directory store _ invoke ->
                        task {
                            let package = Path.Combine(directory, "example")

                            let replaced =
                                match scope with
                                | "package" -> package
                                | "skills" -> directory
                                | _ -> Path.GetDirectoryName directory |> Option.ofObj |> Option.get

                            let outside = Path.Combine(root, "outside")
                            let target = Path.Combine(outside, Path.GetRelativePath(replaced, package))
                            Directory.CreateDirectory target |> ignore
                            File.Copy(Path.Combine(package, "SKILL.md"), Path.Combine(target, "SKILL.md"))
                            File.WriteAllText(Path.Combine(target, "fact.txt"), "outside package")
                            let saved = replaced + ".saved"
                            Directory.Move(replaced, saved)
                            Directory.CreateSymbolicLink(replaced, outside) |> ignore

                            try
                                for raw in
                                    [ """{"operation":"load","name":"example"}"""
                                      """{"operation":"resource","name":"example","path":"fact.txt"}""" ] do
                                    let! awaited9 = invoke raw

                                    match awaited9 with
                                    | CallOutcome.Refused _ -> ()
                                    | other -> failtestf "%s replacement escaped the package boundary: %A" scope other

                                match Skills.activate [ directory ] limits store with
                                | Error _ -> return ()
                                | Ok activation ->
                                    return
                                        Expect.isEmpty
                                            activation.catalog
                                            "activation also rejects linked package ancestors"
                            finally
                                Directory.Delete replaced
                                Directory.Move(saved, replaced)
                        })


            return ()
    }

let tests =
    testList
        "skills"
        [ testList
              "integration"
              [ testCaseTask "malformed catalog parameters are refused" parameters
                testCaseTask "catalog pages respect serialized bytes and requested counts" byteBoundedPages
                testCaseTask "loads reject replaced package directories and ancestors" replacedDirectories
                testCaseTask "activation fixes instructions and confines resources"
                <| fun () ->
                    task {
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
                            let invoke = invoke root tool
                            let! awaited11 = invoke """{"operation":"load","name":"example"}"""

                            match awaited11 with
                            | CallOutcome.Returned(Some content) ->
                                Expect.stringContains (Content.preview content) "Read the resource" "instructions load"
                            | value -> failtestf "unexpected instruction result %A" value

                            let! awaited12 =
                                invoke """{"operation":"resource","name":"example","path":"reference.txt"}"""

                            match awaited12 with
                            | CallOutcome.Returned(Some content) ->
                                Expect.stringContains
                                    (Content.preview content)
                                    "resource fact"
                                    "confined resource is readable without workspace authority"
                            | value -> failtestf "unexpected resource result %A" value

                            File.WriteAllText(Path.Combine(skill, "reference.txt"), "updated resource fact")

                            let! awaited13 =
                                invoke """{"operation":"resource","name":"example","path":"reference.txt"}"""

                            match awaited13 with
                            | CallOutcome.Returned(Some content) ->
                                Expect.stringContains
                                    (Content.preview content)
                                    "updated resource fact"
                                    "resource reads use the installed file"
                            | value -> failtestf "unexpected updated resource result %A" value

                            let large = String.replicate 20_000 "x"
                            File.WriteAllText(Path.Combine(skill, "large.txt"), large)
                            let! awaited14 = invoke """{"operation":"resource","name":"example","path":"large.txt"}"""

                            match awaited14 with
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

                            let! awaited15 =
                                invoke """{"operation":"resource","name":"example","path":"../outside.txt"}"""

                            match awaited15 with
                            | CallOutcome.Refused _ -> ()
                            | value -> failtestf "traversal was accepted %A" value

                            File.WriteAllBytes(Path.Combine(skill, "oversized.bin"), Array.zeroCreate<byte> 1_048_577)

                            let! awaited16 =
                                invoke """{"operation":"resource","name":"example","path":"oversized.bin"}"""

                            match awaited16 with
                            | CallOutcome.Refused _ -> ()
                            | value -> failtestf "oversized resource was accepted %A" value

                            if not (OperatingSystem.IsWindows()) then
                                File.CreateSymbolicLink(
                                    Path.Combine(skill, "linked.txt"),
                                    Path.Combine(skill, "reference.txt")
                                )
                                |> ignore

                                let! awaited17 =
                                    invoke """{"operation":"resource","name":"example","path":"linked.txt"}"""

                                match awaited17 with
                                | CallOutcome.Refused _ -> ()
                                | value -> failtestf "linked resource was accepted %A" value

                            File.AppendAllText(instructions, "changed")
                            let! awaited18 = invoke """{"operation":"load","name":"example"}"""

                            match awaited18 with
                            | CallOutcome.Refused _ -> ()
                            | value -> failtestf "changed instructions were silently reactivated %A" value
                        finally
                            Directory.Delete(root, true)
                    } ] ]
