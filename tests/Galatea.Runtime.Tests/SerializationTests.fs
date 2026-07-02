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
    // every event the loop folds — Input (with a ToolCall part), Reply (carrying its verbatim reasoning string),
    // ToolResolved (Returned and Refused outcomes), and ModelError — survives the durable form intact.
    let evs =
        [ Input(Sender "ada", [ Text "hi" ])
          Reply([ Text "hello"; ToolCall(ToolCallId 1, ToolName "search", Args "cats") ], Some "my private reasoning")
          ToolResolved(ToolCallId 1, Returned [ Text "hit" ])
          ToolResolved(ToolCallId 2, Refused "no answer")
          Mark "(process started — model: anthropic claude-x)"
          ModelError "model unreachable" ]
    for ev in evs do
        Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``an Input carrying an image Blob round-trips through the ledger JSON`` () =
    // a multipart Input with a Blob ref is journaled and re-folded on recovery, so pin the Image union case.
    let ev = Input(Sender "ada", [ Image { hash = "abc123"; mediaType = "image/png" }; Text "what is this?" ])
    Expect.equal (Json.deserialize<Event>(Json.serialize ev)) (ev) "should be equal"

let ``a rich State round-trips through JSON — the pendingToolCalls set included`` () =
    let s =
        { s0 with
            modelCallInFlight = true
            continueRequested = true
            pendingToolCalls = Set.ofList [ ToolCallId 1; ToolCallId 2 ] }
    Expect.equal (Json.deserialize<State>(Json.serialize s)) (s) "should be equal"

let ``a stale snapshot carrying an unmapped 'active' field cannot override derived active`` () =
    // `active` is a DERIVED member, never a stored field — it recomputes from `modelCallInFlight`/`pendingToolCalls`.
    // If a stale serialized value is present, the derived value must win. We inject a deliberately WRONG stored
    // value (false) while pendingToolCalls is non-empty (derived true), so the assert proves derivation, not echo.
    let s = { s0 with pendingToolCalls = Set.ofList [ ToolCallId 1 ] } // derived active = true
    let unmapped = "{\"active\":false," + (Json.serialize s).Substring(1) // re-introduce the dropped field, WRONG value
    let recovered = Json.deserialize<State> unmapped
    Expect.equal (recovered) (s) "should be equal"      // the unmapped field is ignored; every stored field round-trips intact
    Expect.isTrue (recovered.active) "should hold"       // active recomputes from the (non-empty) pendingToolCalls — not the stale stored false
    // the inverse, so the assert above isn't vacuous: a stored active=true with EMPTY pendingToolCalls must recover as derived-false.
    let idle = { s0 with continueRequested = true } // pendingToolCalls empty + not modelCallInFlight → derived active = false
    let unmappedIdle = "{\"active\":true," + (Json.serialize idle).Substring(1)
    Expect.isFalse ((Json.deserialize<State> unmappedIdle).active) "active recomputes from empty pendingToolCalls — not the stale stored true"

let ``each Command kind round-trips through JSON`` () =
    let commands = [ CallModel; CallTool(ToolCallId 2, ToolName "search", Args "cats") ]
    for e in commands do
        Expect.equal (Json.deserialize<Command>(Json.serialize e)) (e) "should be equal"

let ``each OutboxStatus round-trips — Paced survives the durable form`` () =
    for status in [ Queued; Paced; Started; Done ] do
        let e = { id = "1:0"; command = CallModel; status = status }
        Expect.equal (Json.deserialize<OutboxEntry>(Json.serialize e)) (e) "should be equal"

// ================= Store =================

let tests =
    testList "Galatea.Runtime.SerializationTests" [
        testList "unit" [
            testCase "each Event kind round-trips through JSON" ``each Event kind round-trips through JSON``
            testCase "an Input carrying an image Blob round-trips through the ledger JSON" ``an Input carrying an image Blob round-trips through the ledger JSON``
            testCase "a rich State round-trips through JSON — the pendingToolCalls set included" ``a rich State round-trips through JSON — the pendingToolCalls set included``
            testCase "a stale snapshot carrying an unmapped 'active' field cannot override derived active" ``a stale snapshot carrying an unmapped 'active' field cannot override derived active``
            testCase "each Command kind round-trips through JSON" ``each Command kind round-trips through JSON``
            testCase "each OutboxStatus round-trips — Paced survives the durable form" ``each OutboxStatus round-trips — Paced survives the durable form``
        ]
    ]
