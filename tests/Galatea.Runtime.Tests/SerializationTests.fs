module Galatea.Runtime.SerializationTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open System.Collections.Generic
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite
open Galatea.Runtime.UnitTestSupport


// ================= JSON round-trip (the durable ledger / snapshot / outbox path) =================

let ``each Event kind round-trips through JSON`` () =
    // every event the loop folds — Perceived (with a Call block), Replied (carrying its verbatim reasoning string),
    // Answered (Returned and Refused outcomes), and a mind Faulted — survives the durable form intact.
    let evs =
        [ Perceived(Sender "ada", [ Text "hi" ])
          Replied([ Text "hello"; Call(CallId 1, ToolRef "search", Args "cats") ], Some "my private reasoning")
          Answered(CallId 1, Returned [ Text "hit" ])
          Answered(CallId 2, Refused "no answer")
          Faulted "mind unreachable" ]
    for ev in evs do
        Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``a Perceived carrying an image Blob round-trips through the ledger JSON`` () =
    // a multipart Perceived with a Blob ref is journaled and re-folded on recovery, so pin the Image union case.
    let ev = Perceived(Sender "ada", [ Image { hash = "abc123"; mediaType = "image/png" }; Text "what is this?" ])
    Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``a rich State round-trips through JSON — the awaiting set included`` () =
    let s =
        { s0 with
            thinking = true
            rouse = true
            awaiting = Set.ofList [ CallId 1; CallId 2 ] }
    Expect.equal (Json.deserialize<State>(Json.serialize s)) (s) "should be equal"

let ``an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe`` () =
    // `active` is a DERIVED member, never a stored field — it recomputes from `thinking`/`awaiting`. An instance already
    // running across an older build may have a snapshot that stored "active": recovery must tolerate the unmapped field,
    // never break on it, and the derived value must win over the stale stored one. We inject a deliberately WRONG stored
    // value (false) while awaiting is non-empty (derived true), so the assert proves derivation, not echo.
    let s = { s0 with awaiting = Set.ofList [ CallId 1 ] } // derived active = true
    let legacy = "{\"active\":false," + (Json.serialize s).Substring(1) // re-introduce the dropped field, WRONG value
    let recovered = Json.deserialize<State> legacy
    Expect.equal (recovered) (s) "should be equal"      // the unmapped field is ignored; every stored field round-trips intact
    Expect.isTrue (recovered.active) "should hold"       // active recomputes from the (non-empty) awaiting — not the stale stored false
    // the inverse, so the assert above isn't vacuous: a stored active=true with EMPTY awaiting must recover as derived-false.
    let idle = { s0 with rouse = true } // awaiting empty + not thinking → derived active = false
    let legacyIdle = "{\"active\":true," + (Json.serialize idle).Substring(1)
    Expect.isFalse ((Json.deserialize<State> legacyIdle).active) "active recomputes from empty awaiting — not the stale stored true"

let ``each Effect kind round-trips through JSON`` () =
    let effs = [ Think; Invoke(CallId 2, ToolRef "search", Args "cats") ]
    for e in effs do
        Expect.equal (Json.deserialize<Effect>(Json.serialize e)) (e) "should be equal"

let ``each OutboxStatus round-trips — Held survives the durable form`` () =
    for status in [ Queued; Held; Started; Done ] do
        let e = { id = "1:0"; effect = Think; status = status }
        Expect.equal (Json.deserialize<OutboxEntry>(Json.serialize e)) (e) "should be equal"

// ================= Store =================

let tests =
    testList "Galatea.Runtime.SerializationTests" [
        testList "unit" [
            testCase "each Event kind round-trips through JSON" ``each Event kind round-trips through JSON``
            testCase "a Perceived carrying an image Blob round-trips through the ledger JSON" ``a Perceived carrying an image Blob round-trips through the ledger JSON``
            testCase "a rich State round-trips through JSON — the awaiting set included" ``a rich State round-trips through JSON — the awaiting set included``
            testCase "an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe" ``an old snapshot carrying the now-removed 'active' field still recovers — field-drop is forward-safe``
            testCase "each Effect kind round-trips through JSON" ``each Effect kind round-trips through JSON``
            testCase "each OutboxStatus round-trips — Held survives the durable form" ``each OutboxStatus round-trips — Held survives the durable form``
        ]
    ]
