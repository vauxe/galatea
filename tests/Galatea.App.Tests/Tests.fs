module Galatea.App.Tests

open Xunit
open Galatea.Core
open Galatea.App

// ================= Genesis.planSeed — the spine seed/heal decision (pure) =================
// These pin the exact logic whose all-or-nothing form once let an interrupted seed leave the
// immutable spine silently partial. Because that failure was silent, it must stay tested.

let private allIds = Genesis.constitution |> List.mapi (fun i _ -> Genesis.seedId i) |> Set.ofList

[<Fact>]
let ``first wake (nothing present) seeds the whole constitution, in order`` () =
    let toSeed, notice = Genesis.planSeed Set.empty
    Assert.Equal(List.length Genesis.constitution, List.length toSeed)
    // every entry, by its stable id, oldest-index first; content matches the source order
    Assert.Equal<string list>(
        Genesis.constitution |> List.mapi (fun i _ -> Genesis.seedId i),
        toSeed |> List.map fst)
    Assert.Equal<Memo list>(Genesis.constitution, toSeed |> List.map snd)
    Assert.Equal(Some(sprintf "seeded %d/%d constitution entries — first wake" (List.length Genesis.constitution) (List.length Genesis.constitution)), notice)

[<Fact>]
let ``a partial spine heals — only the missing entries are written, with an honest notice`` () =
    // simulate an interrupted seed: entries 1, 3, 5 never made it to disk
    let present = allIds |> Set.remove (Genesis.seedId 1) |> Set.remove (Genesis.seedId 3) |> Set.remove (Genesis.seedId 5)
    let toSeed, notice = Genesis.planSeed present
    Assert.Equal<string list>([ Genesis.seedId 1; Genesis.seedId 3; Genesis.seedId 5 ], toSeed |> List.map fst)
    Assert.Equal(Some(sprintf "seeded 3/%d constitution entries — completing a partial spine" (List.length Genesis.constitution)), notice)

[<Fact>]
let ``a complete spine is a no-op — nothing rewritten, no notice (no churn on every boot)`` () =
    let toSeed, notice = Genesis.planSeed allIds
    Assert.Empty toSeed
    Assert.Equal(None, notice)

[<Fact>]
let ``grown memory ids never satisfy the seed — a being's own writes can't be mistaken for the spine`` () =
    // grown ids are "<seq>:<index>" integers; even a large set of them leaves the whole spine to seed
    let grown = set [ "1:0"; "2:0"; "2:1"; "37:4" ]
    let toSeed, _ = Genesis.planSeed grown
    Assert.Equal(List.length Genesis.constitution, List.length toSeed)
