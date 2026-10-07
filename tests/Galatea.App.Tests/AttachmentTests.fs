module Galatea.App.AttachmentTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 65536L
      maxPreviewUtf8Bytes = 1024L }

let tests =
    testList
        "attachments"
        [ testList
              "integration"
              [ testCase "capture deduplicates before rereading and survives file removal and restart"
                <| fun _ ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-attachment-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory root |> ignore

                    try
                        let path = Path.Combine(root, "input.txt")
                        File.WriteAllText(path, "original bytes")

                        let admission =
                            { requestId = "attachment"
                              selector = "main"
                              requestedWorkdir = None
                              source =
                                { principal = "operator"
                                  channel = "local"
                                  origin = InputOrigin.Principal }
                              binding =
                                { model = "stub"
                                  dialect = "test"
                                  reasoningEffort = None
                                  workingDirectory = root
                                  tools = Set.empty
                                  readScope = []
                                  writeScope = [] }
                              content = Content.text limits "read the attached file" |> ok }

                        let mutable captures = 0

                        let receipt, reference =
                            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok

                            let capture () =
                                captures <- captures + 1
                                Attachments.capture limits store root admission.content [ path ]

                            let first =
                                store.AdmitMessage(limits, admission, attachments = [ path ], capture = capture)
                                |> ok

                            File.WriteAllText(path, "changed bytes")

                            let duplicate =
                                store.AdmitMessage(limits, admission, attachments = [ path ], capture = capture)
                                |> ok

                            Expect.isTrue duplicate.duplicate "same request is not recaptured"
                            Expect.equal captures 1 "only first admission reads the attachment"

                            Expect.isError
                                (store.AdmitMessage(
                                    limits,
                                    admission,
                                    attachments = [ path + ".different" ],
                                    capture = capture
                                ))
                                "different attachment identity rejected before read"

                            Expect.equal captures 1 "conflict does not read files"
                            let input = store.PendingInputs first.session |> ok |> List.exactlyOne
                            let reference = AgentContent.references input.content |> List.exactlyOne

                            Expect.isTrue
                                (store.CanReadContent(first.session, ExactContentRef.digest reference) |> ok)
                                "input grants content access"

                            let bytes = store.ReadContent(reference, 0L, 100, 100) |> ok
                            Expect.equal (Utf8.decode bytes) "original bytes" "captured immutable snapshot"
                            first, reference

                        File.Delete path
                        use reopened = Store.openDirectory (Path.Combine(root, "store")) |> ok

                        let duplicate =
                            reopened.AdmitMessage(
                                limits,
                                admission,
                                attachments = [ path ],
                                capture = (fun () -> failtest "duplicate read a removed file")
                            )
                            |> ok

                        Expect.equal duplicate.input receipt.input "restart preserves receipt"

                        Expect.equal
                            (reopened.ReadContent(reference, 0L, 100, 100) |> ok |> Utf8.decode)
                            "original bytes"
                            "original retained content survives"
                    finally
                        Directory.Delete(root, true)
                testCase "attachment signatures distinguish images and reject incomplete captures"
                <| fun _ ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-image-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory root |> ignore

                    try
                        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                        let path = Path.Combine(root, "image.dat")

                        let bytes =
                            Convert.FromBase64String
                                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

                        File.WriteAllBytes(path, bytes)
                        let body = Content.text limits "describe" |> ok
                        let content = Attachments.capture limits store root body [ path ] |> ok

                        Expect.isTrue
                            (AgentContent.parts content
                             |> List.exists (function
                                 | ContentPart.Media reference -> ExactContentRef.mediaType reference = "image/png"
                                 | _ -> false))
                            "type follows bytes, not extension"

                        Expect.isError
                            (Attachments.capture { limits with maxReferencedBytes = 4L } store root body [ path ])
                            "partial file is not admitted as whole attachment"
                    finally
                        Directory.Delete(root, true)
                testCase "oversized attachments are refused before allocating their contents"
                <| fun _ ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-attachment-bound-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory root |> ignore

                    try
                        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                        let path = Path.Combine(root, "oversized")

                        let bounded =
                            { limits with
                                maxReferencedBytes = 16L * 1024L * 1024L }

                        do
                            use file = new FileStream(path, FileMode.CreateNew)
                            file.SetLength(bounded.maxReferencedBytes + 1L)

                        let body = Content.text limits "read" |> ok
                        let before = GC.GetAllocatedBytesForCurrentThread()
                        let result = Attachments.capture bounded store root body [ path ]
                        let allocated = GC.GetAllocatedBytesForCurrentThread() - before
                        Expect.isError result "complete attachment exceeds the bound"
                        Expect.isLessThan allocated (1024L * 1024L) "rejection does not allocate the rejected payload"
                    finally
                        Directory.Delete(root, true)
                testCase "attachment previews preserve text and shared byte limits"
                <| fun _ ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-attachment-text-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory root |> ignore

                    try
                        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                        let textPath = Path.Combine(root, "text.bin")
                        let binaryPath = Path.Combine(root, "binary.txt")
                        let bytes = Utf8.encode "猫和树"
                        File.WriteAllBytes(textPath, bytes)
                        File.WriteAllBytes(binaryPath, [| 255uy; 0uy |])
                        let body = Content.text limits "read" |> ok

                        let captured =
                            Attachments.capture limits store root body [ textPath; binaryPath ] |> ok

                        let references = AgentContent.references captured

                        Expect.equal
                            (references |> List.map ExactContentRef.mediaType)
                            [ "text/plain; charset=utf-8"; "application/octet-stream" ]
                            "types follow content"

                        Expect.equal
                            (store.ReadContent(references[0], 0L, 100, 100) |> ok)
                            bytes
                            "exact text is retained"

                        let previews =
                            references |> List.map (ExactContentRef.preview >> Option.map ExactText.value)

                        Expect.equal
                            previews
                            [ Some "text.bin\n猫和树"; Some "binary.txt" ]
                            "text is decoded once and binary uses its filename"

                        Expect.isError
                            (Attachments.capture
                                { limits with
                                    maxReferencedBytes = bytes.LongLength + 1L }
                                store
                                root
                                body
                                [ textPath; binaryPath ])
                            "attachments share one byte budget"
                    finally
                        Directory.Delete(root, true) ] ]
