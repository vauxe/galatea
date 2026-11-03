module Galatea.App.FileAdapterTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-files-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
        let work = Path.Combine(root, "work")
        Directory.CreateDirectory work |> ignore
        let authority = LocalAuthority.tryCreate work [] |> ok
        // The workspace doubles as the notes root in these fixtures.
        let tools =
            FileTools.create
                limits
                store
                { workspace = WorkspaceAccess.Root authority
                  excluded = []
                  notes = authority }

        let binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = work
              readScope = [ work ]
              writeScope = [ work ]
              tools = tools |> List.map _.declaration.name |> Set.ofList }

        let source = InputSource.User

        let receipt =
            store.AdmitMessage(
                limits,
                { requestId = "first"
                  selector = "main"
                  requestedWorkdir = None
                  binding = binding
                  content = Content.text limits "edit" |> ok }
            )
            |> ok

        let context =
            { session = receipt.session
              binding = binding
              callId = CallId.derive [ "test" ] |> ok


              deadline = Instant Int64.MaxValue
              stream = ignore
              observeUsage = ignore }

        let invoke name value =
            let tool = tools |> List.find (fun tool -> tool.declaration.name = name)

            tool.execute
                context
                { name = name
                  arguments = ExactText.tryCreate 65_536L (JsonSerializer.Serialize value) |> ok }
                CancellationToken.None

        action work store source context invoke
    finally
        Directory.Delete(root, true)

let tests =
    testList
        "file adapters"
        [ testList
              "integration"
              [ testCase "invalid file arguments are refused before filesystem effects"
                <| fun () ->
                    temporary (fun work _ _ _ invoke ->
                        let path = Path.Combine(work, "existing.txt")
                        File.WriteAllText(path, "original")

                        for name, arguments in
                            [ "open", """{"path":"existing.txt","extra":true}"""
                              "search", """{"path":".","query":"original"}"""
                              "search", """{"path":".","mode":"text","query":"original","extra":true}"""
                              "apply_patch", """{}"""
                              "apply_patch",
                              """{"changes":[{"kind":"create","path":"new.txt","content":"new"}],"extra":true}""" ] do
                            use document = JsonDocument.Parse arguments

                            match
                                invoke name (box document.RootElement)
                                |> fun pending -> pending.GetAwaiter().GetResult()
                            with
                            | CallOutcome.Refused _ -> ()
                            | other -> failtestf "Invalid %s arguments were accepted: %A" name other

                        Expect.equal (File.ReadAllText path) "original" "existing file survives"
                        Expect.isFalse (File.Exists(Path.Combine(work, "new.txt"))) "invalid patch creates no file")
                testCase "open continuation preserves path entry and digest sources across ranges"
                <| fun () ->
                    temporary (fun work store _ context invoke ->
                        let path = Path.Combine(work, "source.txt")
                        File.WriteAllText(path, "abcdef")
                        let reference = store.CaptureContent(limits, "text/plain", Utf8.encode "abcdef")

                        let content =
                            AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok

                        let admitted =
                            store.AdmitMessage(
                                limits,
                                { requestId = "reference"
                                  selector = "main"
                                  requestedWorkdir = None
                                  binding = context.binding
                                  content = content },
                                target = context.session
                            )
                            |> ok

                        let sources =
                            [ JsonSerializer.SerializeToElement {| path = path; max_bytes = 2 |}
                              JsonSerializer.SerializeToElement
                                  {| digest = ExactContentRef.digest reference |> ContentDigest.toText
                                     max_bytes = 2 |}
                              JsonSerializer.SerializeToElement
                                  {| entry_id = EntryId.toText admitted.entry
                                     part = 0
                                     max_bytes = 2 |} ]

                        for source in sources do
                            let mutable arguments = source
                            let mutable result = ""
                            let mutable pages = 0
                            let mutable more = true

                            while more && pages < 4 do
                                match invoke "open" (box arguments) |> fun task -> task.GetAwaiter().GetResult() with
                                | CallOutcome.Returned(ToolOutput.Content(Some content)) ->
                                    let metadata =
                                        AgentContent.parts content
                                        |> List.pick (function
                                            | ContentPart.Text text ->
                                                use doc = JsonDocument.Parse(ExactText.value text)

                                                if fst (doc.RootElement.TryGetProperty "next_read") then
                                                    Some(doc.RootElement.Clone())
                                                else
                                                    None
                                            | _ -> None)

                                    result <- result + (metadata.GetProperty("text").GetString() |> nonNull)
                                    arguments <- metadata.GetProperty "next_read"
                                    more <- arguments.ValueKind <> JsonValueKind.Null
                                    pages <- pages + 1
                                | other -> failtestf "Continuation refused: %A" other

                            Expect.equal pages 3 "bounded reads terminate"
                            Expect.equal result "abcdef" "following returned arguments reads each byte exactly once"
                            Expect.isFalse more "last range has no next read")
                testCase "open reads only visible retained entries in the current Session"
                <| fun () ->
                    temporary (fun work store _ context invoke ->
                        let input = store.PendingInputs context.session |> ok |> List.head

                        let read identity =
                            invoke
                                "open"
                                (box
                                    {| entry_id = identity
                                       part = 0
                                       max_bytes = 2 |})
                            |> fun pending -> pending.GetAwaiter().GetResult()

                        match read (EntryId.toText input.id) with
                        | CallOutcome.Returned(ToolOutput.Content(Some body)) ->
                            Expect.stringContains (Content.preview body) "ed" "exact retained text range"

                            Expect.stringContains
                                (Content.preview body)
                                (EntryId.toText input.id)
                                "source identity remains visible"
                        | other -> failtestf "Expected entry content: %A" other

                        let other =
                            store.AdmitMessage(
                                limits,
                                { requestId = "other-input"
                                  selector = "other"
                                  requestedWorkdir = None
                                  binding =
                                    { context.binding with
                                        workingDirectory = work }
                                  content = Content.text limits "private other conversation" |> ok }
                            )
                            |> ok

                        match read (EntryId.toText other.entry) with
                        | CallOutcome.Refused _ -> ()
                        | other -> failtestf "Cross-Session source must be refused: %A" other)
                testCase "opening a complete image exposes media while byte ranges remain references"
                <| fun () ->
                    temporary (fun work store _ _ invoke ->
                        let bytes =
                            Convert.FromBase64String
                                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

                        File.WriteAllBytes(Path.Combine(work, "image.dat"), bytes)

                        let read count =
                            match
                                invoke
                                    "open"
                                    (box
                                        {| path = "image.dat"
                                           max_bytes = count |})
                                |> fun pending -> pending.GetAwaiter().GetResult()
                            with
                            | CallOutcome.Returned(ToolOutput.Content(Some content)) -> AgentContent.parts content
                            | value -> failtestf "Expected retained image: %A" value

                        let complete = read 256

                        let reference =
                            complete
                            |> List.choose (function
                                | ContentPart.Media reference -> Some reference
                                | _ -> None)
                            |> List.exactlyOne

                        Expect.equal
                            (ExactContentRef.mediaType reference)
                            "image/png"
                            "signature is independent of extension"

                        Expect.equal
                            (store.ReadContent(reference, 0L, 256, 256) |> ok)
                            bytes
                            "exact image bytes retained"

                        let partial = read 8

                        Expect.isFalse
                            (partial
                             |> List.exists (function
                                 | ContentPart.Media _ -> true
                                 | _ -> false))
                            "partial image cannot enter native image input"

                        Expect.equal
                            (partial
                             |> List.choose (function
                                 | ContentPart.Reference reference -> Some reference
                                 | _ -> None)
                             |> List.exactlyOne
                             |> ExactContentRef.byteLength)
                            8L
                            "requested range retained")
                testCase "concurrent patches do not overwrite a newly changed version"
                <| fun () ->
                    temporary (fun work _ _ _ invoke ->
                        let path = Path.Combine(work, "file.txt")
                        File.WriteAllText(path, "old tail")

                        let digest = File.ReadAllBytes path |> ContentDigest.compute |> ContentDigest.toText

                        let patch oldText newText =
                            {| changes =
                                [ {| kind = "update"
                                     path = "file.txt"
                                     expected_digest = digest
                                     old_text = oldText
                                     new_text = newText |} ] |}

                        use start = new ManualResetEventSlim(false)

                        let launch oldText newText =
                            Task.Run<CallOutcome<ToolOutput>>(fun () ->
                                task {
                                    start.Wait()
                                    return! invoke "apply_patch" (box (patch oldText newText))
                                })

                        let first = launch "old" "first"
                        let second = launch "tail" "second"
                        start.Set()
                        let outcomes = Task.WhenAll(first, second).GetAwaiter().GetResult()

                        Expect.equal
                            (outcomes
                             |> Array.filter (function
                                 | CallOutcome.Returned _ -> true
                                 | _ -> false)
                             |> Array.length)
                            1
                            "one version wins"

                        Expect.equal
                            (outcomes
                             |> Array.filter (function
                                 | CallOutcome.Refused _ -> true
                                 | _ -> false)
                             |> Array.length)
                            1
                            "stale precondition refuses the other"

                        Expect.isTrue
                            ([ "first tail"; "old second" ] |> List.contains (File.ReadAllText path))
                            "no mixed overwrite")
                testCase "dispatch intersects current and admitted scopes"
                <| fun () ->
                    temporary (fun work store source context invoke ->
                        File.WriteAllText(Path.Combine(work, "file.txt"), "before")

                        store.ApplyControl(
                            limits,
                            context.session,
                            "narrow",
                            source,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    writeScope = Some [] },
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        let outcome =
                            invoke
                                "apply_patch"
                                (box
                                    {| changes =
                                        [ {| kind = "create"
                                             path = "new.txt"
                                             content = "after" |} ] |})
                            |> fun task -> task.GetAwaiter().GetResult()

                        match outcome with
                        | CallOutcome.Refused _ -> ()
                        | value -> failtestf "Expected narrowed-scope refusal: %A" value

                        Expect.isFalse (File.Exists(Path.Combine(work, "new.txt"))) "narrowing prevents writes")
                testCase "apply_patch protects project configuration through the model tool entry"
                <| fun () ->
                    temporary (fun work _ _ _ invoke ->
                        let directory = Path.Combine(work, ".galatea")
                        Directory.CreateDirectory directory |> ignore
                        let path = Path.Combine(directory, "config.json")
                        File.WriteAllText(path, "{}")

                        let result =
                            invoke
                                "apply_patch"
                                (box
                                    {| changes =
                                        [ {| kind = "delete"
                                             path = ".galatea/config.json"
                                             expected_digest =
                                              ContentDigest.compute (Utf8.encode "{}") |> ContentDigest.toText |} ] |})
                            |> fun task -> task.GetAwaiter().GetResult()

                        match result with
                        | CallOutcome.Refused _ ->
                            Expect.equal (File.ReadAllText path) "{}" "project configuration is unchanged"
                        | value -> failtestf "Expected project configuration refusal: %A" value)
                testCase "apply_patch cannot write Git metadata"
                <| fun () ->
                    temporary (fun work _ _ _ invoke ->
                        for name in [ ".git"; ".GIT"; ".Git" ] do
                            let hooks = Path.Combine(work, name, "hooks")
                            Directory.CreateDirectory hooks |> ignore

                            let result =
                                invoke
                                    "apply_patch"
                                    (box
                                        {| changes =
                                            [ {| kind = "create"
                                                 path = name + "/hooks/pre-commit"
                                                 content = "#!/bin/sh\n" |} ] |})
                                |> fun task -> task.GetAwaiter().GetResult()

                            match result with
                            | CallOutcome.Refused _ ->
                                Expect.isFalse (File.Exists(Path.Combine(hooks, "pre-commit"))) "no hook is planted"
                            | value -> failtestf "Expected Git metadata refusal for %s: %A" name value)
                testCase "root directory scope includes its descendants"
                <| fun () ->
                    Expect.isTrue
                        (LocalFilePath.within
                            (Path.GetPathRoot(Environment.CurrentDirectory) |> Option.ofObj |> Option.get)
                            Environment.CurrentDirectory)
                        "filesystem root is a valid scope" ] ]
