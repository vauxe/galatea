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
        [ testCase "file reads retain strict UTF-8 and exact byte limits"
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
                  | result -> failtestf "Expected a bounded read refusal, got %A" result

                  File.WriteAllBytes(path, [| 0xffuy |])

                  match BoundedIO.tryReadUtf8File 10 "text" path with
                  | Error(:? DecoderFallbackException) -> ()
                  | result -> failtestf "Expected strict UTF-8 refusal, got %A" result
              finally
                  File.Delete path

          testCase "native ENOENT is recognized by both read boundaries"
          <| fun () ->
              let path =
                  Path.Combine(Path.GetTempPath(), "galatea-missing-" + Guid.NewGuid().ToString("N"))

              for result in
                  [ BoundedIO.tryReadDirectFile 10 "text" path |> Result.map ignore
                    BoundedIO.tryReadUtf8File 10 "text" path |> Result.map ignore ] do
                  match result with
                  | Error failure -> Expect.isTrue (BoundedIO.isMissing failure) "missing direct native open"
                  | Ok _ -> failtest "Expected a missing file refusal"

          testCase "file refusals are captured while bugs and cancellation escape"
          <| fun () ->
              for failure in
                  [ IOException "io" :> exn
                    InvalidDataException "limit"
                    NotSupportedException "seek"
                    UnauthorizedAccessException "access"
                    DecoderFallbackException "utf8" ] do
                  match BoundedIO.tryFile (fun () -> raise failure) with
                  | Error found -> Expect.isTrue (obj.ReferenceEquals(found, failure)) "retain the original failure"
                  | Ok _ -> failtest "Expected a file refusal"

              Expect.throwsT<InvalidOperationException>
                  (fun () -> BoundedIO.tryFile (fun () -> invalidOp "bug") |> ignore)
                  "bugs escape"

              Expect.throwsT<OperationCanceledException>
                  (fun () ->
                      BoundedIO.tryFile (fun () -> raise (OperationCanceledException(CancellationToken(true))))
                      |> ignore)
                  "cancellation escapes" ]
