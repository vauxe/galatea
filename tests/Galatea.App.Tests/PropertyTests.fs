module Galatea.App.PropertyTests

// Property-based tests for the adapters' boundary helpers. takeRecent is the recency window recall leans on;
// Oversized.bound is the idempotent guard that keeps any one tool result inside the working frame. Both have laws
// that must hold for every input, so they are pinned with generators rather than a few examples.

open Expecto
open Galatea.TestSupport
open Galatea.Core
open Galatea.App
open System.Threading.Tasks

// An in-memory BlobStore so the property stays pure (no filesystem). Content-addressing is irrelevant to the law under
// test — bound only needs a working put/get — so a monotonic counter suffices as the ref hash.
let private memBlobs () : BlobStore =
    let store = System.Collections.Generic.Dictionary<string, byte[]>()

    { put =
        fun mediaType bytes ->
            let h = string store.Count
            store.[h] <- bytes
            Task.FromResult { hash = h; mediaType = mediaType }
      get =
        fun h ->
            Task.FromResult(
                match store.TryGetValue h with
                | true, b -> Some b
                | _ -> None
            ) }

let private textLen =
    function
    | Returned parts ->
        parts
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
                    "takeRecent keeps the most-recent min(n, len) items, oldest-first; None keeps all"
                    (fun (n: int) (xs: int list) ->
                        let r = BuiltinTools.takeRecent (Some n) xs
                        let kept = min (max 0 n) (List.length xs)
                        // the right count, and exactly the suffix of that length (most-recent, order preserved)
                        List.length r = kept
                        && r = (xs |> List.skip (List.length xs - List.length r))
                        && BuiltinTools.takeRecent None xs = xs)

                testPropertyWithConfig
                    fsConfig
                    "Oversized.bound caps the text at the threshold and is idempotent"
                    (fun (s: string) ->
                        // 16384 = Oversized's private threshold. Test the generated string AND a forced-large version, so the
                        // truncate-to-a-blob path is actually exercised (FsCheck's default strings rarely exceed the threshold).
                        let check (input: string) =
                            let blobs = memBlobs ()
                            let once = (Oversized.bound blobs (Returned [ Text input ])).Result
                            let twice = (Oversized.bound blobs once).Result
                            textLen once <= 16384 && once = twice

                        check s && check (String.replicate 600 (if s = "" then "x" else s)))

                testPropertyWithConfig
                    fsConfig
                    "Config.mergeLayers: the later layer wins on a shared scalar key"
                    (fun (a: int64) (b: int64) ->
                        let merged =
                            Config.mergeLayers [ sprintf """{"paceMs":%d}""" a; sprintf """{"paceMs":%d}""" b ]

                        Config.parsePaceMs merged = b)

                testPropertyWithConfig
                    fsConfig
                    "Config.mergeLayers: concat + dedup collapses a layer merged onto itself to one element"
                    (fun (n: byte) ->
                        // an array key merged with an identical array stays a singleton (idempotent dedup), never grows
                        let layer = sprintf """{"tools":[{"kind":"fs","reads":["/w%d"]}]}""" (int n)
                        List.length (Config.parseTools (Config.mergeLayers [ layer; layer ])) = 1) ] ]
