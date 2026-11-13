module Galatea.App.ContentToolTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.App.Fixtures

type private ContentFixture =
    { work: string
      store: Store
      context: OperationContext
      tool: ToolAdapter }

let private openRaw (f: ContentFixture) raw =
    executePrepared limits f.tool f.context { name = "open"; arguments = exact raw } CancellationToken.None

let private openJson (f: ContentFixture) (value: 'T) = openRaw f (json value)

let private contentTest name (action: ContentFixture -> Task<unit>) =
    testCaseTask name (fun () ->
        withDirectory "galatea-files-" (fun root ->
            task {
                use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                let work = Path.Combine(root, "work")
                Directory.CreateDirectory work |> ignore
                let tool = ContentTool.create limits store

                let binding =
                    { model = "test"
                      dialect = "test"
                      reasoningEffort = None
                      workingDirectory = work
                      tools = set [ tool.declaration.name ] }

                let receipt =
                    store.AdmitMessage(
                        limits,
                        { requestId = "first"
                          selector = "main"
                          requestedWorkdir = None
                          binding = binding
                          content = body "edit" }
                    )
                    |> ok

                let context =
                    { session = receipt.session
                      binding = binding
                      callId = CallId.derive [ "test" ] |> ok
                      deadline = Instant Int64.MaxValue
                      stream = ignore
                      observeUsage = ignore }

                do!
                    action
                        { work = work
                          store = store
                          context = context
                          tool = tool }
            }))

let private expectReturned =
    function
    | CallOutcome.Returned(Some content) -> content
    | other -> failtestf "Expected returned content: %A" other

let private expectRefused label =
    function
    | CallOutcome.Refused _ -> ()
    | other -> failtestf "%s: %A" label other

let tests =
    testList
        "retained content tool"
        [ testList
              "integration"
              [ contentTest "open rejects filesystem paths and malformed retained sources" (fun f ->
                    task {
                        let path = Path.Combine(f.work, "existing.txt")
                        File.WriteAllText(path, "original")

                        for raw in
                            [ """{"path":"existing.txt"}"""
                              """{"digest":"bad"}"""
                              """{"entry_id":"bad","part":-1}"""
                              """{"entry_id":"bad","max_bytes":0}"""
                              """{"entry_id":"bad","offset":-1}"""
                              """{"digest":"bad","entry_id":"bad"}"""
                              """{"part":0}"""
                              """{}""" ] do
                            let! outcome = openRaw f raw
                            expectRefused "Invalid open arguments were accepted" outcome

                        Expect.equal (File.ReadAllText path) "original" "existing file survives"
                        Expect.isFalse (File.Exists(Path.Combine(f.work, "new.txt"))) "invalid patch creates no file"
                    })
                contentTest "open continuation preserves entry and digest sources across ranges" (fun f ->
                    task {
                        File.WriteAllText(Path.Combine(f.work, "source.txt"), "abcdef")
                        let reference = f.store.CaptureContent(limits, "text/plain", Utf8.encode "abcdef")

                        let content =
                            AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok

                        let admitted =
                            f.store.AdmitMessage(
                                limits,
                                { requestId = "reference"
                                  selector = "main"
                                  requestedWorkdir = None
                                  binding = f.context.binding
                                  content = content },
                                target = f.context.session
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
                                let! outcome = openJson f arguments
                                let returned = expectReturned outcome

                                let metadata =
                                    match AgentContent.parts returned with
                                    | [ ContentPart.Text text; ContentPart.Reference _ ] ->
                                        parseJson (ExactText.value text)
                                    | parts -> failtestf "Expected one metadata object and one reference: %A" parts

                                Expect.equal
                                    (metadata.GetProperty("offset").GetInt64())
                                    (int64 (pages * 2))
                                    "range start"

                                Expect.equal
                                    (metadata.GetProperty("end_offset").GetInt64())
                                    (int64 (pages * 2 + 2))
                                    "range end"

                                Expect.equal (metadata.GetProperty("complete").GetBoolean()) (pages = 2) "source end"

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

                                    Expect.equal (metadata.GetProperty("part").GetInt32()) 0 "source part"

                                result <- result + nonNull (metadata.GetProperty("text").GetString())
                                arguments <- metadata.GetProperty "next_read"
                                more <- arguments.ValueKind <> JsonValueKind.Null
                                pages <- pages + 1

                            Expect.equal pages 3 "bounded reads terminate"
                            Expect.equal result "abcdef" "following returned arguments reads each byte exactly once"
                            Expect.isFalse more "last range has no next read"
                    })
                contentTest "open reads retained entries across Sessions without changing their context" (fun f ->
                    task {
                        let input = f.store.PendingInputs f.context.session |> ok |> List.head

                        let read identity =
                            openJson
                                f
                                {| entry_id = identity
                                   part = 0
                                   max_bytes = 2 |}

                        let! first = read (EntryId.toText input.id)
                        let firstPreview = Content.preview (expectReturned first)
                        Expect.stringContains firstPreview "ed" "exact retained text range"
                        Expect.stringContains firstPreview (EntryId.toText input.id) "source identity remains visible"

                        let other =
                            f.store.AdmitMessage(
                                limits,
                                { requestId = "other-input"
                                  selector = "other"
                                  requestedWorkdir = None
                                  binding =
                                    { f.context.binding with
                                        workingDirectory = f.work }
                                  content = body "other conversation" }
                            )
                            |> ok

                        let pending = f.store.PendingInputs f.context.session |> ok
                        let! second = read (EntryId.toText other.entry)
                        let secondPreview = Content.preview (expectReturned second)
                        Expect.stringContains secondPreview "ot" "reads the other Session's exact range"
                        Expect.stringContains secondPreview (EntryId.toText other.entry) "keeps the source identity"

                        Expect.equal
                            (f.store.PendingInputs f.context.session |> ok)
                            pending
                            "reading does not inject another conversation"

                        Expect.isError (f.store.RetainedEntryParts "missing") "missing evidence stays unavailable"
                    })
                contentTest "open reads retained digests without Session grants" (fun f ->
                    task {
                        let reference =
                            f.store.CaptureContent(limits, "text/plain", Utf8.encode "shared evidence")

                        let! result =
                            openJson f {| digest = ExactContentRef.digest reference |> ContentDigest.toText |}

                        Expect.stringContains
                            (Content.preview (expectReturned result))
                            "shared evidence"
                            "retained bytes are shared"

                        let missing =
                            ContentDigest.compute (Utf8.encode "not retained") |> ContentDigest.toText

                        let! missingResult = openJson f {| digest = missing |}
                        expectRefused "Missing bytes must remain unavailable" missingResult
                    })
                contentTest "opening a complete image exposes media while byte ranges remain references" (fun f ->
                    task {
                        let bytes =
                            Convert.FromBase64String
                                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

                        let reference = f.store.CaptureContent(limits, "image/png", bytes)

                        f.store.AdmitMessage(
                            limits,
                            { requestId = "image"
                              selector = "main"
                              requestedWorkdir = None
                              binding = f.context.binding
                              content = AgentContent.tryCreate limits [ ContentPart.Media reference ] |> ok },
                            target = f.context.session
                        )
                        |> ok
                        |> ignore

                        let read count =
                            task {
                                let! outcome =
                                    openJson
                                        f
                                        {| digest = ExactContentRef.digest reference |> ContentDigest.toText
                                           max_bytes = count |}

                                return AgentContent.parts (expectReturned outcome)
                            }

                        let! complete = read 256

                        let media =
                            complete
                            |> List.choose (function
                                | ContentPart.Media item -> Some item
                                | _ -> None)
                            |> List.exactlyOne

                        Expect.equal (ExactContentRef.mediaType media) "image/png" "retained media type is preserved"

                        Expect.equal
                            (f.store.ReadContent(media, 0L, 256, 256) |> ok)
                            bytes
                            "exact image bytes retained"

                        let! partial = read 8

                        Expect.isFalse
                            (partial
                             |> List.exists (function
                                 | ContentPart.Media _ -> true
                                 | _ -> false))
                            "partial image cannot enter native image input"

                        Expect.equal
                            (partial
                             |> List.choose (function
                                 | ContentPart.Reference item -> Some item
                                 | _ -> None)
                             |> List.exactlyOne
                             |> ExactContentRef.byteLength)
                            8L
                            "requested range retained"
                    })
                testCase "root directory scope includes its descendants"
                <| fun () ->
                    Expect.isTrue
                        (HostFilePath.within
                            (Path.GetPathRoot(Environment.CurrentDirectory) |> Option.ofObj |> Option.get)
                            Environment.CurrentDirectory)
                        "filesystem root is a valid scope" ] ]
