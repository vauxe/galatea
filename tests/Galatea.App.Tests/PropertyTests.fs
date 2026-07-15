module Galatea.App.PropertyTests

// Property-based tests for adapter boundary helpers whose laws must hold for every input.

open Expecto
open Galatea.TestSupport
open Galatea.Core
open Galatea.App
open System.Threading.Tasks

// An in-memory BlobStore so the property stays pure (no filesystem). Content-addressing is irrelevant to the law under
// test — bound only needs a working put/get — so a monotonic counter suffices as the ref hash.
let private memBlobs () : BlobStore =
    let store = System.Collections.Generic.Dictionary<string, BlobRef * byte[]>()

    { put =
        fun mediaType bytes ->
            let h = string store.Count

            let reference =
                { hash = h
                  mediaType = mediaType
                  byteLength = int64 bytes.Length }

            store.[h] <- reference, bytes

            Task.FromResult reference
      get =
        fun reference ->
            Task.FromResult(
                match store.TryGetValue reference.hash with
                | true, (actual, bytes) when actual = reference -> Some bytes
                | _ -> None
            )
      find =
        fun hash ->
            Task.FromResult(
                match store.TryGetValue hash with
                | true, value -> Some value
                | _ -> None
            ) }

let private textLen =
    function
    | Returned parts ->
        parts.content
        |> List.sumBy (function
            | Text t -> t.Length
            | _ -> 0)
    | Refused _ -> 0

let tests =
    testList
        "Galatea.App.PropertyTests"
        [ testList
              "unit"
              [ testPropertyWithConfig
                    fsConfig
                    "Oversized admission satisfies its predicate and is idempotent"
                    (fun (s: string) ->
                        let check (input: string) =
                            let blobs = memBlobs ()
                            let fits outcome = textLen outcome <= 512

                            let once =
                                (Oversized.admitOutcome blobs fits (ToolOutcome.returned [ Text input ])).Result

                            let twice =
                                once
                                |> Option.bind (fun value -> (Oversized.admitOutcome blobs fits value).Result)

                            once |> Option.exists fits && once = twice

                        check s && check (String.replicate 600 (if s = "" then "x" else s)))

                testPropertyWithConfig
                    fsConfig
                    "Config.mergeLayers: a later array replaces the inherited array"
                    (fun (a: byte) (b: byte) ->
                        let earlier = sprintf """{"tools":[{"kind":"mcp","command":"a%d"}]}""" (int a)
                        let later = sprintf """{"tools":[{"kind":"mcp","command":"b%d"}]}""" (int b)

                        match Config.parseTools (Config.mergeLayers [ earlier; later ]) with
                        | [ Mcp { transport = McpStdio(command, []) } ] -> command = sprintf "b%d" (int b)
                        | _ -> false) ] ]
