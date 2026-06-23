module Galatea.Runtime.Properties

// Property-based tests for the durable boundary and the compress reflex. The serialization round-trip is the
// one that earns its keep: it exercises the tolerant Cadence / Resolution converters across every generated
// shape (Rest with/without an Instant, Invoked carrying any ToolRef, deep Intents in the pending map) — far
// past the few hand-written examples. Compress is pinned to its non-growing invariant.

open Galatea.Core
open Galatea.Runtime
open System.Threading.Tasks
open Xunit
open FsCheck
open FsCheck.Xunit

// Durable values never carry a null string — exclude it so a counterexample means a real encoding asymmetry.
type Generators =
    static member String() =
        Arb.Default.String() |> Arb.filter (fun (s: string) -> not (isNull s))

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``an Event round-trips through the ledger JSON`` (e: Event) =
    Json.deserialize<Event> (Json.serialize e) = e

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``the kernel State round-trips through the snapshot JSON`` (s: State) =
    Json.deserialize<State> (Json.serialize s) = s

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``an Effect round-trips through the outbox JSON`` (eff: Effect) =
    Json.deserialize<Effect> (Json.serialize eff) = eff

[<Trait("kind", "unit")>]
[<Property(Arbitrary = [| typeof<Generators> |])>]
let ``Compress.apply never grows the recent tail`` (recent: Moment list) (headroom: int) =
    // The reflex only ever condenses or leaves the tail untouched — it must not produce more than it was given,
    // for any headroom (including zero / negative, where it returns the tail unchanged).
    let rlen ms = Assemble.partsLength (Assemble.renderMoments ms)
    let out = (Compress.apply (fun _ -> Task.FromResult [ Text "summary" ]) headroom recent).Result
    rlen out <= rlen recent
