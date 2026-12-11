module Galatea.App.BoundedIOTests

open System
open System.IO
open System.Text
open System.Threading
open Expecto
open Galatea.App.Common

let tests =
    testList
        "bounded file input/unit"
        [
            testCaseTask "seek metadata failures surface through the asynchronous read"
            <| fun () ->
                task {
                    use stream =
                        { new MemoryStream() with
                            override _.Length = raise (IOException "Length unavailable.")
                        }

                    let reading =
                        BoundedIO.readStream 32L (fun () -> IOException "Too long.") CancellationToken.None stream

                    do!
                        Galatea.TestSupport.throwsTask<IOException>
                            (fun () ->
                                task {
                                    let! _ = reading
                                    ()
                                })
                            "the returned task carries the metadata failure"
                }

            testCase "file reads retain strict UTF-8 and exact byte limits"
            <| fun () ->
                let path =
                    Path.Combine(Path.GetTempPath(), "galatea-bounded-" + Guid.NewGuid().ToString("N"))

                try
                    let bytes = Array.append (Encoding.UTF8.GetPreamble()) (Utf8.encode "界")
                    File.WriteAllBytes(path, bytes)

                    Expect.equal
                        (BoundedIO.tryReadUtf8File bytes.Length "text" path)
                        (Ok "界")
                        "BOM is stripped after bounding the bytes"

                    match BoundedIO.tryReadUtf8File (bytes.Length - 1) "text" path with
                    | Error(:? InvalidDataException) -> ()
                    | result -> failtestf "Expected a bounded read refusal, got %O" result

                    File.WriteAllBytes(path, [| 0xffuy |])

                    match BoundedIO.tryReadUtf8File 10 "text" path with
                    | Error(:? DecoderFallbackException) -> ()
                    | result -> failtestf "Expected strict UTF-8 refusal, got %O" result
                finally
                    File.Delete path

            testCaseTask "UTF-8 frames survive buffer refills and preserve line boundaries"
            <| fun () ->
                task {
                    let first = "first\r\n"
                    let split = String.replicate (4096 - first.Length - 1) "x" + "界"
                    let maximum = Utf8.byteCount split + 1

                    use input =
                        new MemoryStream(
                            [|
                                yield! Utf8.encode (first + split + "\r\n")
                                yield 0xFFuy
                                yield 10uy
                                yield! Utf8.encode "last\r"
                            |]
                        )

                    let reader = BoundedLineReader(input, maximum)
                    let read () = reader.ReadUtf8 CancellationToken.None

                    let text =
                        Option.map (Result.map (fun (frame: ReadOnlyMemory<byte>) -> Utf8.decodeSpan frame.Span))

                    let! short = read ()
                    let! spanning = read ()
                    Expect.equal (text short) (Some(Ok "first")) "the next read leaves the earlier frame intact"
                    Expect.equal (text spanning) (Some(Ok split)) "the exact-limit CRLF frame crosses a UTF-8 split"

                    let! invalid = read ()
                    Expect.equal invalid (Some(Error "Input line is not valid UTF-8.")) "malformed bytes are refused"

                    let! final = read ()
                    Expect.equal (text final) (Some(Ok "last\r")) "EOF retains a CR without a following LF"

                    let! eof = read ()
                    Expect.isNone eof "EOF returns no further frame"

                    use oversized = new MemoryStream(Utf8.encode "界\r\n")
                    let limited = BoundedLineReader(oversized, 3)
                    let! exceeded = limited.ReadUtf8 CancellationToken.None
                    Expect.equal exceeded (Some(Error "Input line exceeds its byte limit.")) "the limit includes the CR"
                }

            testCase "direct file reads traverse a search-only ancestor on Linux"
            <| fun () ->
                if OperatingSystem.IsLinux() then
                    let root = Directory.CreateTempSubdirectory("galatea-search-only-")
                    let path = Path.Combine(root.FullName, "input")
                    File.WriteAllText(path, "ok")

                    try
                        File.SetUnixFileMode(
                            root.FullName,
                            UnixFileMode.UserExecute
                            ||| UnixFileMode.GroupExecute
                            ||| UnixFileMode.OtherExecute
                        )

                        use input = BoundedIO.openDirectNoFollowPath path

                        Expect.equal
                            (BoundedIO.readOpenFile 2 "input" input |> Utf8.decode)
                            "ok"
                            "search permission suffices"
                    finally
                        File.SetUnixFileMode(
                            root.FullName,
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                        )

                        root.Delete(true)

            testCase "native ENOENT is recognized by both read boundaries"
            <| fun () ->
                let path =
                    Path.Combine(Path.GetTempPath(), "galatea-missing-" + Guid.NewGuid().ToString("N"))

                for result in
                    [
                        BoundedIO.tryReadDirectFile 10 "text" path |> Result.map ignore
                        BoundedIO.tryReadUtf8File 10 "text" path |> Result.map ignore
                    ] do
                    match result with
                    | Error failure -> Expect.isTrue (BoundedIO.isMissing failure) "missing direct native open"
                    | Ok _ -> failtest "Expected a missing file refusal"

            testCase "file refusals are captured while bugs and cancellation escape"
            <| fun () ->
                for failure in
                    [
                        IOException "io" :> exn
                        InvalidDataException "limit"
                        NotSupportedException "seek"
                        UnauthorizedAccessException "access"
                        DecoderFallbackException "utf8"
                    ] do
                    match BoundedIO.tryFile (fun () -> (raise failure: unit)) with
                    | Error found -> Expect.isTrue (obj.ReferenceEquals(found, failure)) "retain the original failure"
                    | Ok _ -> failtest "Expected a file refusal"

                Expect.throwsT<InvalidOperationException>
                    (fun () -> BoundedIO.tryFile (fun () -> (invalidOp "bug": unit)) |> ignore)
                    "bugs escape"

                Expect.throwsT<OperationCanceledException>
                    (fun () ->
                        BoundedIO.tryFile (fun () ->
                            (raise (OperationCanceledException(CancellationToken(true))): unit))
                        |> ignore)
                    "cancellation escapes"
        ]
