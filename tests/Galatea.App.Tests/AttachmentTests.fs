module Galatea.App.AttachmentTests

open System
open System.IO
open Expecto
open Galatea.App.Fixtures
open Galatea.Core
open Galatea.Runtime

let private attachLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 65536L
      maxPreviewUtf8Bytes = 1024L }

let private attachText value = Content.text attachLimits value |> ok

let private attachCase name action =
    testCase name (fun () -> withDirectorySync "galatea-attachment-" action)

let tests =
    testList
        "attachments"
        [ testList
              "integration"
              [ attachCase "capture deduplicates before rereading and survives file removal and restart" (fun root ->
                    let path = Path.Combine(root, "input.txt")
                    File.WriteAllText(path, "original bytes")

                    let admission =
                        { requestId = "attachment"
                          selector = "main"
                          requestedWorkdir = None
                          binding =
                            { model = "stub"
                              dialect = "test"
                              reasoningEffort = None
                              workingDirectory = root
                              tools = Set.empty }
                          content = attachText "read the attached file" }

                    let mutable captures = 0
                    let storeDir = Path.Combine(root, "store")

                    let receipt, reference =
                        use store = Store.openDirectory storeDir |> ok

                        let capture () =
                            captures <- captures + 1
                            Attachments.capture attachLimits store root admission.content [ path ]

                        let first =
                            store.AdmitMessage(attachLimits, admission, attachments = [ path ], capture = capture)
                            |> ok

                        File.WriteAllText(path, "changed bytes")

                        let duplicate =
                            store.AdmitMessage(attachLimits, admission, attachments = [ path ], capture = capture)
                            |> ok

                        Expect.isTrue duplicate.duplicate "same request is not recaptured"
                        Expect.equal captures 1 "only first admission reads the attachment"

                        Expect.isError
                            (store.AdmitMessage(
                                attachLimits,
                                admission,
                                attachments = [ path + ".different" ],
                                capture = capture
                            ))
                            "different attachment identity rejected before read"

                        Expect.equal captures 1 "conflict does not read files"
                        let input = store.PendingInputs first.session |> ok |> List.exactlyOne
                        let reference = AgentContent.references input.content |> List.exactlyOne
                        let bytes = store.ReadContent(reference, 0L, 100, 100) |> ok
                        Expect.equal (Utf8.decode bytes) "original bytes" "captured immutable snapshot"
                        first, reference

                    File.Delete path
                    use reopened = Store.openDirectory storeDir |> ok

                    let duplicate =
                        reopened.AdmitMessage(
                            attachLimits,
                            admission,
                            attachments = [ path ],
                            capture = fun () -> failtest "duplicate read a removed file"
                        )
                        |> ok

                    Expect.equal duplicate.entry receipt.entry "restart preserves receipt"

                    Expect.equal
                        (reopened.ReadContent(reference, 0L, 100, 100) |> ok |> Utf8.decode)
                        "original bytes"
                        "original retained content survives")
                attachCase "attachment signatures distinguish images and reject incomplete captures" (fun root ->
                    use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                    let path = Path.Combine(root, "image.dat")

                    let bytes =
                        Convert.FromBase64String
                            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"

                    File.WriteAllBytes(path, bytes)
                    let prompt = attachText "describe"
                    let content = Attachments.capture attachLimits store root prompt [ path ] |> ok

                    Expect.isTrue
                        (AgentContent.parts content
                         |> List.exists (function
                             | ContentPart.Media reference -> ExactContentRef.mediaType reference = "image/png"
                             | _ -> false))
                        "type follows bytes, not extension"

                    Expect.isError
                        (Attachments.capture
                            { attachLimits with
                                maxReferencedBytes = 4L }
                            store
                            root
                            prompt
                            [ path ])
                        "partial file is not admitted as whole attachment")
                attachCase "oversized attachments are refused before allocating their contents" (fun root ->
                    use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                    let path = Path.Combine(root, "oversized")

                    let bounded =
                        { attachLimits with
                            maxReferencedBytes = 16L * 1024L * 1024L }

                    do
                        use file = new FileStream(path, FileMode.CreateNew)
                        file.SetLength(bounded.maxReferencedBytes + 1L)

                    let prompt = attachText "read"
                    let before = GC.GetAllocatedBytesForCurrentThread()
                    let result = Attachments.capture bounded store root prompt [ path ]
                    let allocated = GC.GetAllocatedBytesForCurrentThread() - before
                    Expect.isError result "complete attachment exceeds the bound"
                    Expect.isLessThan allocated (1024L * 1024L) "rejection does not allocate the rejected payload")
                attachCase "attachment previews preserve text and shared byte limits" (fun root ->
                    use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                    let textPath = Path.Combine(root, "text.bin")
                    let binaryPath = Path.Combine(root, "binary.txt")
                    let bytes = Utf8.encode "猫和树"
                    File.WriteAllBytes(textPath, bytes)
                    File.WriteAllBytes(binaryPath, [| 255uy; 0uy |])
                    let prompt = attachText "read"

                    let captured =
                        Attachments.capture attachLimits store root prompt [ textPath; binaryPath ]
                        |> ok

                    let references = AgentContent.references captured

                    Expect.equal
                        (references |> List.map ExactContentRef.mediaType)
                        [ "text/plain; charset=utf-8"; "application/octet-stream" ]
                        "types follow content"

                    Expect.equal (store.ReadContent(references[0], 0L, 100, 100) |> ok) bytes "exact text is retained"

                    Expect.equal
                        (references |> List.map (ExactContentRef.preview >> Option.map ExactText.value))
                        [ Some "text.bin\n猫和树"; Some "binary.txt" ]
                        "text is decoded once and binary uses its filename"

                    Expect.isError
                        (Attachments.capture
                            { attachLimits with
                                maxReferencedBytes = bytes.LongLength + 1L }
                            store
                            root
                            prompt
                            [ textPath; binaryPath ])
                        "attachments share one byte budget") ] ]
