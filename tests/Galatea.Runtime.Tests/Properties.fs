module Galatea.Runtime.Properties

// Property-based tests for the durable boundary and the compress reflex. The serialization round-trip is the one
// that earns its keep: it exercises the tolerant Cadence / Resolution converters across every generated shape
// (Rest with/without an Instant, Invoked carrying any ToolRef, deep Intents in the pending map) — far past the
// few hand-written examples. Compress is pinned to its non-growing invariant.

open Expecto
open Galatea.TestSupport
open Galatea.Core
open Galatea.Runtime
open System.Threading.Tasks

let tests =
    testList "Galatea.Runtime.Properties" [
        testList "unit" [
            testPropertyWithConfig fsConfig "an Event round-trips through the ledger JSON" (fun (e: Event) ->
                Json.deserialize<Event> (Json.serialize e) = e)

            testPropertyWithConfig fsConfig "the kernel State round-trips through the snapshot JSON" (fun (s: State) ->
                Json.deserialize<State> (Json.serialize s) = s)

            testPropertyWithConfig fsConfig "an Effect round-trips through the outbox JSON" (fun (eff: Effect) ->
                Json.deserialize<Effect> (Json.serialize eff) = eff)

            testPropertyWithConfig fsConfig "Compress.apply never grows the recent tail" (fun (recent: Moment list) (headroom: int) ->
                // The reflex only ever condenses or leaves the tail untouched — it must not produce more than it was
                // given, for any headroom (including zero / negative, where it returns the tail unchanged).
                let rlen ms = Assemble.partsLength (Assemble.renderMoments ms)
                let out = (Compress.apply (fun _ -> Task.FromResult [ Text "condensation" ]) headroom recent).Result
                rlen out <= rlen recent)
        ]
    ]
