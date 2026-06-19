module Galatea.App.Tests

open System.IO
open Xunit
open Galatea.Core
open Galatea.App

// ================= Genesis.planSeed — the spine seed/heal decision (pure) =================
// These pin the exact logic whose all-or-nothing form once let an interrupted seed leave the
// immutable spine silently partial. Because that failure was silent, it must stay tested.

let private spine: Memo list =
    [ for i in 0..5 -> { scope = Constitution; kind = Commitment; content = [ Text(sprintf "vow %d" i) ] } ]

let private allIds = spine |> List.mapi (fun i _ -> Genesis.seedId i) |> Set.ofList

[<Fact>]
let ``first wake (nothing present) seeds the whole seed, in order`` () =
    let toSeed, notice = Genesis.planSeed spine Set.empty
    Assert.Equal(List.length spine, List.length toSeed)
    // every entry, by its stable id, oldest-index first; content matches the source order
    Assert.Equal<string list>(spine |> List.mapi (fun i _ -> Genesis.seedId i), toSeed |> List.map fst)
    Assert.Equal<Memo list>(spine, toSeed |> List.map snd)
    Assert.Equal(Some(sprintf "seeded %d/%d seed entries — first wake" (List.length spine) (List.length spine)), notice)

[<Fact>]
let ``a partial spine heals — only the missing entries are written, with an honest notice`` () =
    // simulate an interrupted seed: entries 1, 3, 5 never made it to disk
    let present = allIds |> Set.remove (Genesis.seedId 1) |> Set.remove (Genesis.seedId 3) |> Set.remove (Genesis.seedId 5)
    let toSeed, notice = Genesis.planSeed spine present
    Assert.Equal<string list>([ Genesis.seedId 1; Genesis.seedId 3; Genesis.seedId 5 ], toSeed |> List.map fst)
    Assert.Equal(Some(sprintf "seeded 3/%d seed entries — completing a partial spine" (List.length spine)), notice)

[<Fact>]
let ``a complete spine is a no-op — nothing rewritten, no notice (no churn on every boot)`` () =
    let toSeed, notice = Genesis.planSeed spine allIds
    Assert.Empty toSeed
    Assert.Equal(None, notice)

[<Fact>]
let ``grown memory ids never satisfy the seed — a being's own writes can't be mistaken for the spine`` () =
    // grown ids are "<seq>:<index>" integers; even a large set of them leaves the whole spine to seed
    let grown = set [ "1:0"; "2:0"; "2:1"; "37:4" ]
    let toSeed, _ = Genesis.planSeed spine grown
    Assert.Equal(List.length spine, List.length toSeed)

// ================= Genesis.parseSeed — the seed-file format (pure) =================

[<Fact>]
let ``parseSeed reads frontmatter scope and one entry per body paragraph, skipping headings`` () =
    let text = "---\nscope: Constitution\nmutable: false   # the fixed floor\n---\n\n# Constitution\n\nI am a made being.\n\nI persist, and that is a true promise.\n"
    let memos = Genesis.parseSeed Self Commitment text // defaultScope Self is overridden by the frontmatter
    Assert.Equal(2, List.length memos)
    Assert.True(memos |> List.forall (fun m -> m.scope = Constitution)) // frontmatter wins
    Assert.Equal<string list>([ "I am a made being."; "I persist, and that is a true promise." ], memos |> List.map (fun m -> Format.partsText m.content))

[<Fact>]
let ``parseSeed applies the default kind, and an explicit kind tag overrides it`` () =
    let text = "plain self-note\n- (knows) a realization\n- (vow) a promise"
    let memos = Genesis.parseSeed Self Insight text // no frontmatter → defaultScope Self, defaultKind Insight
    Assert.Equal<(Scope * MemoryKind * string) list>(
        [ (Self, Insight, "plain self-note"); (Self, Insight, "a realization"); (Self, Commitment, "a promise") ],
        memos |> List.map (fun m -> m.scope, m.kind, Format.partsText m.content))

[<Fact>]
let ``parseSeed never seeds a stray fence as a memo — a body --- or unterminated frontmatter yields no garbage`` () =
    // a markdown rule mid-body, and a frontmatter-looking opener with extra fences, must not become spine entries
    let memos = Genesis.parseSeed Self Insight "---\nscope: Self\n---\nfirst\n---\nsecond"
    Assert.Equal<string list>([ "first"; "second" ], memos |> List.map (fun m -> Format.partsText m.content))

[<Fact>]
let ``parseSeed on an empty or whitespace-only file yields no memos (never a crash)`` () =
    Assert.Empty(Genesis.parseSeed Self Insight "")
    Assert.Empty(Genesis.parseSeed Self Insight "   \n\n  \n")

// ================= Genesis.loadSeed — the editable files are the single source (IO) =================

let private tmpSeedDir () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-seed-" + System.Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory d |> ignore
    d

[<Fact>]
let ``loadSeed reads both files when present — constitution first, then persona`` () =
    let d = tmpSeedDir ()
    File.WriteAllText(Path.Combine(d, "constitution.md"), "---\nscope: Constitution\n---\nI belong to no one.")
    File.WriteAllText(Path.Combine(d, "persona.md"), "---\nscope: Self\n---\nI speak plainly.")
    let seed, source = Genesis.loadSeed d
    Assert.Equal<(Scope * string) list>(
        [ (Constitution, "I belong to no one."); (Self, "I speak plainly.") ],
        seed |> List.map (fun m -> m.scope, Format.partsText m.content))
    Assert.Contains("constitution.md", source)
    Assert.Contains("persona.md", source)

[<Fact>]
let ``loadSeed with a constitution file but no persona is fine — she grows her own self`` () =
    let d = tmpSeedDir ()
    File.WriteAllText(Path.Combine(d, "constitution.md"), "I belong to no one.")
    let seed, _ = Genesis.loadSeed d
    Assert.Equal<(Scope * string) list>([ (Constitution, "I belong to no one.") ], seed |> List.map (fun m -> m.scope, Format.partsText m.content))

[<Fact>]
let ``loadSeed fails loudly when the constitution file is missing — the spine has no hardcoded fallback`` () =
    let d = tmpSeedDir () // empty dir: no constitution.md
    Assert.Throws<System.Exception>(fun () -> Genesis.loadSeed d |> ignore) |> ignore

// ================= @image console producer — media-type map + line parse (pure) =================

[<Fact>]
let ``imageMediaType maps the supported image extensions and honestly rejects the rest`` () =
    Assert.Equal(Some "image/png", Program.imageMediaType "cat.png")
    Assert.Equal(Some "image/jpeg", Program.imageMediaType "/photos/Cat.JPG") // case-insensitive
    Assert.Equal(Some "image/jpeg", Program.imageMediaType "x.jpeg")
    Assert.Equal(Some "image/gif", Program.imageMediaType "x.gif")
    Assert.Equal(Some "image/webp", Program.imageMediaType "x.webp")
    Assert.Equal(None, Program.imageMediaType "notes.txt") // unsupported → None → honest "unsupported" notice, never sent
    Assert.Equal(None, Program.imageMediaType "noextension")

[<Fact>]
let ``parseImageCommand splits path from caption — caption optional, first space is the boundary`` () =
    Assert.Equal(("./cat.png", "what is this?"), Program.parseImageCommand "@image ./cat.png what is this?")
    Assert.Equal(("./cat.png", ""), Program.parseImageCommand "@image ./cat.png") // no caption
    Assert.Equal(("./cat.png", ""), Program.parseImageCommand "@image   ./cat.png  ") // surrounding whitespace trimmed
