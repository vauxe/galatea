module Galatea.Core.Properties

// Property-based tests for the pure kernel — the laws the algebra must hold for ALL inputs, not just the
// hand-picked examples in Tests.fs. FsCheck generates States/Events/Moments and shrinks any counterexample
// to its minimal form. These pin the derivation's load-bearing guarantees: decide is total and routes
// (never both thinks and invokes at once), an absorbed resolution is inert, and assemble honors the budget.

open Galatea.Core
open Xunit
open FsCheck
open FsCheck.Xunit

// Domain strings are never null (they come from JSON or a person, never the CLR null) — so exclude null from
// the default string generator; a null would test an unreachable shape and only add noise.
type Generators =
    static member String() =
        Arb.Default.String() |> Arb.filter (fun (s: string) -> not (isNull s))

let private isThink = function Think _ -> true | _ -> false
let private isInvoke = function Invoke _ -> true | _ -> false

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``decide is total — it never throws for any State and Event`` (s: State) (e: Event) =
    Decide.decide s e |> ignore
    true

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``decide never emits a Think and an Invoke in the same fold`` (s: State) (e: Event) =
    let _, effs = Decide.decide s e
    not (List.exists isThink effs && List.exists isInvoke effs)

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``a Resolved for an unknown Pending is absorbed — no state change, no effects`` (n: int) (r: Resolution) =
    // State.initial has no pending, so any Pending is unknown → the resolution is inert.
    Decide.decide State.initial (Resolved(Pending n, r)) = (State.initial, [])

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``assemble trims Recent within the budget the givens leave`` (recent: Moment list) (chars: int) =
    // With no constitution / standing self, the whole budget is the Recent section's; images are free, so only
    // text counts — and assemble must keep the Recent text within it (the trim that keeps her newest thread).
    let prompt = Assemble.assemble { chars = chars } [] [] recent { tools = [] }
    let recentLen =
        prompt.sections
        |> List.filter (fun s -> s.label = "Recent")
        |> List.collect (fun s -> s.parts)
        |> Assemble.partsLength
    recentLen <= max 0 chars
