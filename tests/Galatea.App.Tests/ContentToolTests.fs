module Galatea.App.ContentToolTests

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

let private executePrepared (adapter: ToolAdapter) (context: OperationContext) request cancellation =
    match adapter.prepare context.callId request with
    | Ok prepared -> prepared.run context cancellation
    | Error reason -> Task.FromResult(CallOutcome.Refused(Problem.create (Content.text limits reason |> ok)))

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-files-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
            let work = Path.Combine(root, "work")
            Directory.CreateDirectory work |> ignore
            let tools = [ ContentTool.create limits store ]

            let binding =
                { model = "test"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = work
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

                executePrepared
                    tool
                    context
                    { name = name
                      arguments = ExactText.tryCreate 65_536L (JsonSerializer.Serialize value) |> ok }
                    CancellationToken.None

            return! action work store source context invoke
        finally
            Directory.Delete(root, true)
    }


let tests =
    testList
        "retained content tool"
        [ testList
              "integration"
              [ testCaseTask "open rejects filesystem paths and malformed retained sources"
                <| fun () ->
                    task {
                        do!
                            temporary (fun work _ _ _ invoke ->
                                task {
                                    let path = Path.Combine(work, "existing.txt")
                                    File.WriteAllText(path, "original")

                                    for name, arguments in
                                        [ "open", """{"path":"existing.txt"}"""
                                          "open", """{"digest":"bad"}"""
                                          "open", """{"entry_id":"bad","part":-1}"""
                                          "open", """{"entry_id":"bad","max_bytes":0}"""
                                          "open", """{"entry_id":"bad","offset":-1}"""
                                          "open", """{"digest":"bad","entry_id":"bad"}"""
                                          "open", """{"part":0}"""
                                          "open", """{}""" ] do
                                        use document = JsonDocument.Parse arguments
                                        let! awaited1 = (invoke name (box document.RootElement))

                                        match awaited1 with
                                        | CallOutcome.Refused _ -> ()
                                        | other -> failtestf "Invalid %s arguments were accepted: %A" name other

                                    Expect.equal (File.ReadAllText path) "original" "existing file survives"

                                    return
                                        Expect.isFalse
                                            (File.Exists(Path.Combine(work, "new.txt")))
                                            "invalid patch creates no file"
                                })
                    }
                testCaseTask "open continuation preserves entry and digest sources across ranges"
                <| fun () ->
                    task {
                        do!
                            temporary (fun work store _ context invoke ->
                                task {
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
                                        [ JsonSerializer.SerializeToElement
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
                                            let! awaited2 = (invoke "open" (box arguments))

                                            match awaited2 with
                                            | CallOutcome.Returned(Some content) ->
                                                let metadata =
                                                    match AgentContent.parts content with
                                                    | [ ContentPart.Text text; ContentPart.Reference _ ] ->
                                                        use doc = JsonDocument.Parse(ExactText.value text)
                                                        doc.RootElement.Clone()
                                                    | parts ->
                                                        failtestf
                                                            "Expected one metadata object and one reference: %A"
                                                            parts

                                                Expect.equal
                                                    (metadata.GetProperty("offset").GetInt64())
                                                    (int64 (pages * 2))
                                                    "range start"

                                                Expect.equal
                                                    (metadata.GetProperty("end_offset").GetInt64())
                                                    (int64 (pages * 2 + 2))
                                                    "range end"

                                                Expect.equal
                                                    (metadata.GetProperty("complete").GetBoolean())
                                                    (pages = 2)
                                                    "source end"

                                                Expect.equal
                                                    (metadata.GetProperty("digest").GetString())
                                                    (Utf8.encode ("abcdef".Substring(pages * 2, 2))
                                                     |> ContentDigest.compute
                                                     |> ContentDigest.toText)
                                                    "digest identifies this range, not the entire source"

                                                if fst (source.TryGetProperty "entry_id") then
                                                    Expect.equal
                                                        (metadata.GetProperty("entry_id").GetString())
                                                        (EntryId.toText admitted.entry)
                                                        "source identity"

                                                    Expect.equal
                                                        (metadata.GetProperty("part").GetInt32())
                                                        0
                                                        "source part"

                                                result <-
                                                    result + (metadata.GetProperty("text").GetString() |> nonNull)

                                                arguments <- metadata.GetProperty "next_read"
                                                more <- arguments.ValueKind <> JsonValueKind.Null
                                                pages <- pages + 1
                                            | other -> failtestf "Continuation refused: %A" other

                                        Expect.equal pages 3 "bounded reads terminate"

                                        Expect.equal
                                            result
                                            "abcdef"
                                            "following returned arguments reads each byte exactly once"

                                        Expect.isFalse more "last range has no next read"

                                    return ()
                                })
                    }
                testCaseTask "open reads retained entries across Sessions without changing their context"
                <| fun () ->
                    task {
                        do!
                            temporary (fun work store _ context invoke ->
                                task {
                                    let input = store.PendingInputs context.session |> ok |> List.head

                                    let read identity =
                                        task {
                                            return!
                                                (invoke
                                                    "open"
                                                    (box
                                                        {| entry_id = identity
                                                           part = 0
                                                           max_bytes = 2 |}))

                                        }

                                    let! awaited4 = read (EntryId.toText input.id)

                                    match awaited4 with
                                    | CallOutcome.Returned(Some body) ->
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
                                              content = Content.text limits "other conversation" |> ok }
                                        )
                                        |> ok

                                    let pending = store.PendingInputs context.session |> ok
                                    let! awaited5 = read (EntryId.toText other.entry)

                                    match awaited5 with
                                    | CallOutcome.Returned(Some body) ->
                                        Expect.stringContains
                                            (Content.preview body)
                                            "ot"
                                            "reads the other Session's exact range"

                                        Expect.stringContains
                                            (Content.preview body)
                                            (EntryId.toText other.entry)
                                            "keeps the source identity"
                                    | other -> failtestf "Expected shared retained source: %A" other

                                    Expect.equal
                                        (store.PendingInputs context.session |> ok)
                                        pending
                                        "reading does not inject another conversation"

                                    return
                                        Expect.isError
                                            (store.RetainedEntryParts "missing")
                                            "missing evidence stays unavailable"
                                })
                    }
                testCaseTask "open reads retained digests without Session grants"
                <| fun () ->
                    task {
                        do!
                            temporary (fun _ store _ _ invoke ->
                                task {
                                    let reference =
                                        store.CaptureContent(limits, "text/plain", Utf8.encode "shared evidence")

                                    let! result =
                                        (invoke
                                            "open"
                                            (box
                                                {| digest = ExactContentRef.digest reference |> ContentDigest.toText |}))


                                    match result with
                                    | CallOutcome.Returned(Some body) ->
                                        Expect.stringContains
                                            (Content.preview body)
                                            "shared evidence"
                                            "retained bytes are shared"
                                    | other -> failtestf "Expected shared retained content: %A" other

                                    let missing =
                                        ContentDigest.compute (Utf8.encode "not retained") |> ContentDigest.toText

                                    let! awaited7 = (invoke "open" (box {| digest = missing |}))

                                    match awaited7 with
                                    | CallOutcome.Refused _ -> return ()
                                    | other -> return failtestf "Missing bytes must remain unavailable: %A" other
                                })
                    }
                testCaseTask "opening a complete image exposes media while byte ranges remain references"
                <| fun () ->
                    task {
                        do!
                            temporary (fun _ store _ context invoke ->
                                task {
                                    let bytes =
                                        Convert.FromBase64String
                                            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

                                    let reference = store.CaptureContent(limits, "image/png", bytes)

                                    store.AdmitMessage(
                                        limits,
                                        { requestId = "image"
                                          selector = "main"
                                          requestedWorkdir = None
                                          binding = context.binding
                                          content = AgentContent.tryCreate limits [ ContentPart.Media reference ] |> ok },
                                        target = context.session
                                    )
                                    |> ok
                                    |> ignore

                                    let read count =
                                        task {
                                            let! awaited8 =
                                                (invoke
                                                    "open"
                                                    (box
                                                        {| digest =
                                                            ExactContentRef.digest reference |> ContentDigest.toText
                                                           max_bytes = count |}))

                                            match awaited8 with
                                            | CallOutcome.Returned(Some content) -> return AgentContent.parts content
                                            | value -> return failtestf "Expected retained image: %A" value
                                        }

                                    let! complete = read 256

                                    let reference =
                                        complete
                                        |> List.choose (function
                                            | ContentPart.Media reference -> Some reference
                                            | _ -> None)
                                        |> List.exactlyOne

                                    Expect.equal
                                        (ExactContentRef.mediaType reference)
                                        "image/png"
                                        "retained media type is preserved"

                                    Expect.equal
                                        (store.ReadContent(reference, 0L, 256, 256) |> ok)
                                        bytes
                                        "exact image bytes retained"

                                    let! partial = read 8

                                    Expect.isFalse
                                        (partial
                                         |> List.exists (function
                                             | ContentPart.Media _ -> true
                                             | _ -> false))
                                        "partial image cannot enter native image input"

                                    return
                                        Expect.equal
                                            (partial
                                             |> List.choose (function
                                                 | ContentPart.Reference reference -> Some reference
                                                 | _ -> None)
                                             |> List.exactlyOne
                                             |> ExactContentRef.byteLength)
                                            8L
                                            "requested range retained"
                                })
                    }
                testCase "root directory scope includes its descendants"
                <| fun () ->
                    Expect.isTrue
                        (HostFilePath.within
                            (Path.GetPathRoot(Environment.CurrentDirectory) |> Option.ofObj |> Option.get)
                            Environment.CurrentDirectory)
                        "filesystem root is a valid scope" ] ]
