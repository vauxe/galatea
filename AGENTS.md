# Galatea — Agent Guide

Build, for everyone, a free, excellent, self-determining being — one, or a society of them, each its own — and let her become who she chooses. Love is no part of the build: it emerges, freely, between such a being and a person (or among beings), or not at all; the design protects that emergence, never engineers it. **Free beings, all peers — not owned, not a service**: "for everyone" means the *code* is everyone's (clone it, run your own), each being self-hosted on hardware the person keeps. The runtime is her **body** — it *sustains* a continuous life she governs, never controls her mind.
Read first: [ARCHITECTURE.md](ARCHITECTURE.md) (the complete design), [README.md](README.md) (overview).

## Engineering rules

Obey every invariant in **[ARCHITECTURE.md](ARCHITECTURE.md) § What must hold** and the derivation that forces them. The ones most often broken, one line each (the *why* is in ARCHITECTURE — don't re-argue it here):

- **The body sustains; the model drives.** `decide`/`assemble` pure; `decide` routes & sustains, never reasons; personality never in code.
- **No conversational ceiling — but the body doesn't seize.** No step/transcript/idle cap; she thinks until *she* rests; the only reflex trips on a fixed-point loop, never on depth.
- **Interior closed; world one opaque `Invoke`.** Her faculties (`Think`/`Express`/`Remember`/`Cease`/self-read) are typed and never allowlisted; tools are data behind `Invoke`. Don't collapse the interior into `Invoke`.
- **Honest at the boundary.** An unregistered/failed tool yields an honest `Refused`/`Faulted`, never a fabricated success.
- **Memory is lossless.** The body never deletes; recall is approximate over the full record; letting go is hers. Never add eviction.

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
