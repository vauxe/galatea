module Galatea.Core.PropertyTests

// Property-based tests for the pure kernel — the laws the algebra must hold for ALL inputs, not just the
// hand-picked examples in UnitTests.fs. FsCheck generates States/Events/Turns and shrinks any counterexample to
// its minimal form. These pin the derivation's load-bearing guarantees: decide is total and routes (never both
// thinks and invokes at once), an absorbed answer is inert, and assemble respects the budget.

open Expecto
open Galatea.TestSupport
open Galatea.Core

let private isThink = function Think -> true | _ -> false
let private isInvoke = function Invoke _ -> true | _ -> false

let tests =
    testList "Galatea.Core.PropertyTests" [
        testList "unit" [
            testPropertyWithConfig fsConfig "decide is total — it never throws for any State and Event" (fun (s: State) (e: Event) ->
                Decide.decide s e |> ignore
                true)

            testPropertyWithConfig fsConfig "decide never emits a Think and an Invoke in the same fold" (fun (s: State) (e: Event) ->
                let _, effs = Decide.decide s e
                not (List.exists isThink effs && List.exists isInvoke effs))

            testPropertyWithConfig fsConfig "an Answered for an unknown CallId is absorbed — no state change, no effects" (fun (n: int) (o: Outcome) ->
                // State.initial has an empty `awaiting`, so any CallId is unknown → the answer is inert.
                Decide.decide State.initial (Answered(CallId n, o)) = (State.initial, []))

            testPropertyWithConfig fsConfig "assemble trims recent to the budget the givens leave, keeping the newest" (fun (recent: Turn list) (chars: int) ->
                // Turn-granularity trim: the kept tail is a SUFFIX of recent (the newest turns), and it either fits
                // the budget or is a single turn kept whole (the live working thread is never dropped). With no
                // constitution / profile, the whole budget is the recent's; images are free, so only text/reasoning count.
                let kept = (Assemble.assemble { chars = chars } [] [] recent { tools = [] }).recent
                let isSuffix = (recent |> List.skip (List.length recent - List.length kept)) = kept
                let bounded = Assemble.turnsLength kept <= max 0 chars || List.length kept <= 1
                isSuffix && bounded)
        ]
    ]
