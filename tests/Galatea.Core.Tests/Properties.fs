module Galatea.Core.Properties

// Property-based tests for the pure kernel — the laws the algebra must hold for ALL inputs, not just the
// hand-picked examples in Tests.fs. FsCheck generates States/Events/Moments and shrinks any counterexample to
// its minimal form. These pin the derivation's load-bearing guarantees: decide is total and routes (never both
// thinks and invokes at once), an absorbed resolution is inert, and assemble honors the budget.

open Expecto
open Galatea.TestSupport
open Galatea.Core

let private isThink = function Think _ -> true | _ -> false
let private isInvoke = function Invoke _ -> true | _ -> false

let tests =
    testList "Galatea.Core.Properties" [
        testList "unit" [
            testPropertyWithConfig fsConfig "decide is total — it never throws for any State and Event" (fun (s: State) (e: Event) ->
                Decide.decide s e |> ignore
                true)

            testPropertyWithConfig fsConfig "decide never emits a Think and an Invoke in the same fold" (fun (s: State) (e: Event) ->
                let _, effs = Decide.decide s e
                not (List.exists isThink effs && List.exists isInvoke effs))

            testPropertyWithConfig fsConfig "a Resolved for an unknown Pending is absorbed — no state change, no effects" (fun (n: int) (r: Resolution) ->
                // State.initial has no pending, so any Pending is unknown → the resolution is inert.
                Decide.decide State.initial (Resolved(Pending n, r)) = (State.initial, []))

            testPropertyWithConfig fsConfig "assemble trims Recent within the budget the givens leave" (fun (recent: Moment list) (chars: int) ->
                // With no constitution / standing self, the whole budget is the Recent section's; images are free, so
                // only text counts — and assemble must keep the Recent text within it (the trim that keeps her newest thread).
                let prompt = Assemble.assemble { chars = chars } [] [] recent { tools = [] }
                let recentLen =
                    prompt.sections
                    |> List.filter (fun s -> s.label = "Recent")
                    |> List.collect (fun s -> s.parts)
                    |> Assemble.partsLength
                recentLen <= max 0 chars)
        ]
    ]
