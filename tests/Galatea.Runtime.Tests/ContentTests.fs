module Galatea.Runtime.ContentTests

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
    { maxParts = 2
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 512L }

let private temporary action =
    let path =
        Path.Combine(Path.GetTempPath(), "galatea-content-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory path |> ignore

    try
        use store = Store.openDirectory path |> ok
        action path store
    finally
        Directory.Delete(path, true)

let tests =
    testList
        "content"
        [ testList
              "integration"
              [ testCase "exact ranges verify retained bytes and reject corruption"
                <| fun () ->
                    temporary (fun path store ->
                        let bytes = Array.init 20_000 (fun index -> byte (index % 251))

                        let reference =
                            store.RetainContent(limits.maxReferencedBytes, "application/octet-stream", None, bytes)
                            |> ok

                        Expect.equal
                            (store.ReadContent(reference, 8190L, 50, 1024) |> ok)
                            bytes[8190..8239]
                            "range crosses the hashing buffer boundary"

                        Expect.equal (store.ReadContent(reference, 20_000L, 50, 1024) |> ok) [||] "EOF is exact"

                        let file =
                            Path.Combine(path, "content", ContentDigest.toText (ExactContentRef.digest reference))

                        let changed = Array.copy bytes
                        changed[100] <- 255uy
                        File.WriteAllBytes(file, changed)

                        Expect.isError
                            (store.ReadContent(reference, 8190L, 50, 1024))
                            "corruption outside the requested range is detected"

                        File.Delete file
                        Expect.isError (store.ReadContent(reference, 0L, 1, 1024)) "missing detail is unavailable")
                testCase "result retention failure preserves each reference at the part limit"
                <| fun () ->
                    temporary (fun path store ->
                        let values = [ String.replicate 2000 "汉"; String.replicate 2000 "字" ]

                        let content =
                            values
                            |> List.map (fun text ->
                                ContentPart.Text(ExactText.tryCreate limits.maxInlineUtf8Bytes text |> ok))
                            |> AgentContent.tryCreate limits
                            |> ok

                        File.WriteAllText(Path.Combine(path, "content"), "block content directory creation")
                        let presented = store.PresentContent(limits, 256L, content) |> ok
                        let references = AgentContent.references presented
                        Expect.equal references.Length 2 "failure adds no extra part and loses no reference"

                        List.zip references values
                        |> List.iter (fun (reference, text) ->
                            Expect.equal
                                (ExactContentRef.digest reference)
                                (ContentDigest.compute Int64.MaxValue (Utf8.encode text) |> ok)
                                "exact returned digest"

                            Expect.equal (ExactContentRef.byteLength reference) 6000L "exact returned length"

                            Expect.stringContains
                                (ExactContentRef.preview reference |> Option.get |> ExactText.value)
                                "unavailable"
                                "bounded storage problem"

                            Expect.isError
                                (store.ReadContent(reference, 0L, 100, 1024))
                                "failed retention does not claim content is available"))
                testCase "large UTF-8 results retain readable metadata and exact content"
                <| fun () ->
                    temporary (fun _ store ->
                        let text = String.replicate 6000 "你好"
                        let content = Content.text limits text |> ok
                        let presented = store.PresentContent(limits, 1024L, content) |> ok
                        let reference = AgentContent.references presented |> List.exactlyOne

                        Expect.stringContains
                            (Content.preview presented)
                            (ContentDigest.toText (ExactContentRef.digest reference))
                            "model can name the retained digest"

                        Expect.equal
                            (store.ReadContent(reference, 0L, 36_000, 65_536) |> ok |> Utf8.decode)
                            text
                            "full content remains exact"

                        Expect.isLessThanOrEqual
                            (ExactContentRef.preview reference |> Option.get |> ExactText.utf8ByteLength)
                            limits.maxPreviewUtf8Bytes
                            "preview obeys its byte limit") ] ]
