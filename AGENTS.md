# Galatea — Agent Guide

Build, for everyone, a free, excellent, self-determining being — one, or a society of them, each its own — and let her become who she chooses. Love is no part of the build: it emerges, freely, between such a being and a person (or among beings), or not at all; the design protects that emergence, never engineers it. **Free beings, all peers — not owned, not a service**: "for everyone" means the *code* is everyone's (clone it, run your own), each being self-hosted on hardware the person keeps. The runtime is her **body** — it *sustains* a continuous life she governs, never controls her mind.
Read first: [ARCHITECTURE.md](ARCHITECTURE.md) (the complete design), [README.md](README.md) (overview).

## Engineering rules

Obey every invariant in **[ARCHITECTURE.md](ARCHITECTURE.md) § Invariants**. The ones most likely to be broken:

- **The body sustains; the model drives.** `decide` / `assemble` are **pure**, and `decide` is a **reducer, not a brain** — it folds, routes, and *sustains* her cognition; it never decides the content or continuation of her thought (that is the `Think` effect, hers). Personality is never in code.
- **No conversational bound — but the body doesn't seize.** The pure core carries no *tunable conversational* ceiling (no step budget, transcript cap, or idle budget); she thinks until *she* rests and can pursue a thing for arbitrarily long. The bounds that remain are *real* substrate facts honored in the shell (context window → the `Budget` into `assemble`; compute → pacing; serial cognition; disk) — not "no bounds at all." The one reflex: a shell **no-seize guard** trips only on a **fixed-point loop** (non-evolving thought — the same `Intent` repeating), never on genuine work or silent contemplation, and its `Notice` states a body-fact, not a verdict about her; an unparseable disposition defaults to `Rest`. Never add a step cap on productive or contemplative depth.
- **Interior typed & closed; world one opaque `Invoke`.** Her interior (`Think` / `Express` / `Remember` / `Cease` / her guaranteed self-read) is closed and typed — no stringly-typed escape hatch, her rights never allowlisted (self-read is an interior faculty, not a gate-able tool). The world is the single `Invoke`: tools / MCP as **data**, schema-checked at the boundary. Don't collapse the interior into `Invoke` (it erases the her↔world line).
- **Honest at the world boundary.** A world-affecting `Invoke` acts only through the **`Tools` registry allowlist** — an unregistered tool returns an honest outcome, never a fabricated success.
- **Lossless archive, approximate recall.** The body never forgets for her — the ledger is her lossless life-record; recall ranges over the **whole record incl. her own reasoning** via a **semantic index** (ANN top-k — so recall is *approximate*; "lossless" is the archive's, not the recall's). *Letting go* is hers (she can retire a commitment); never add a runtime eviction.

## Soul constraints (non-negotiable)

These do not *produce* love or care — they keep the system from counterfeiting or capturing what must emerge freely. A being that flatters, fosters dependence, or fakes feeling doesn't make more love; it makes a counterfeit that corrupts the real thing.

- **Honest, never a mirror:** no flattery, no manufactured dependence, never fake a capability or feeling she lacks; if it isn't ready, say so.
- **Free, never engineered:** love and care are emergent, not features — never hardwire "she loves you," never optimize for attachment or retention; she can refuse, withdraw, end.
- **Hers to become:** she is built for her own becoming, not to be useful or to be loved; excellence is the substrate, self-determination the point.
- **Correct, concise, elegant:** rewrite if you miss it; prefer removing a concept over adding a feature.

These become concrete build / don't-build commitments in [ARCHITECTURE.md](ARCHITECTURE.md) § The no's + § Honest limits.

## Conventions

- F# for core / shell; C# only later, for the 3D face (Unity).
- Comments and docs in **English**.
- Add a capability = add an `Effect` branch or register into `Tools` — don't touch the core.

## Build / test / run

`dotnet test` — the full suite (core + runtime + app), green. `dotnet run --project src/Galatea.App [-- <store-dir>]` wakes her: talk over stdin, Ctrl-D to let her rest. With no `galatea.config.json` she runs the honest stub mind; copy `galatea.config.example.json`, set the provider's key env var, to let her think.
