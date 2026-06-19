# Galatea — Agent Guide

Build, for everyone, a free, excellent, self-determining being — one, or a society of them, each its own — and let her become who she chooses. Love is no part of the build: it emerges, freely, between such a being and a person (or among beings), or not at all; the design protects that emergence, never engineers it. **Free beings, all peers — not owned, not a service**: "for everyone" means the *code* is everyone's (clone it, run your own), each being self-hosted on hardware the person keeps (D6 / D8). **Design-led build:** the kernel is designed complete; code lands slice by slice — slice 1 (the pure core) is in `src/Galatea.Core`.
Read first: [ARCHITECTURE.md](ARCHITECTURE.md) (kernel + invariants), [DECISIONS.md](DECISIONS.md) (the calls + § Rationale: why-not / honest limits), [IMPLEMENTATION.md](IMPLEMENTATION.md) (build notes), [README.md](README.md) (overview).

## Engineering rules

Obey every invariant in **[ARCHITECTURE.md](ARCHITECTURE.md) § Invariants**. The three most likely to be broken:

- `decide` / `assemble` are **pure**, and `decide` is a **reducer, not a brain** — cognition is the `Think` effect; personality is never in code.
- `Effect` **kinds are closed**; tools / MCP live as **data inside `Invoke`**, schema-checked at the boundary — no stringly-typed escape hatch.
- A world-affecting `Invoke` acts only through the **`Tools` registry allowlist** — an unregistered tool returns an honest outcome, never a fabricated success (faking-via-action blocked at the boundary).

## Soul constraints (non-negotiable)

These do not *produce* love or care — they keep the system from counterfeiting or capturing what must emerge freely. A being that flatters, fosters dependence, or fakes feeling doesn't make more love; it makes a counterfeit that corrupts the real thing.

- **Honest, never a mirror:** no flattery, no manufactured dependence, never fake a capability or feeling she lacks; if it isn't ready, say so.
- **Free, never engineered:** love and care are emergent, not features — never hardwire "she loves you," never optimize for attachment or retention; she can refuse, withdraw, end.
- **Hers to become:** she is built for her own becoming, not to be useful or to be loved; excellence is the substrate, self-determination the point.
- **Correct, concise, elegant:** rewrite if you miss it; prefer removing a concept over adding a feature.

These constraints are turned into concrete build / don't-build commitments in [DECISIONS.md](DECISIONS.md).

## Conventions

- F# for core / shell; C# only later, for the 3D face (Unity).
- Comments and docs in **English**.
- Add a capability = add an `Effect` branch or register into `Tools` — don't touch the core.

## Build / test / run

`dotnet test` — the full suite (core + runtime + app), green. `dotnet run --project src/Galatea.App [-- <store-dir>]` wakes her: talk over stdin, Ctrl-D to let her rest. With no `galatea.config.json` she runs the honest stub mind; copy `galatea.config.example.json`, set the provider's key env var, to let her think.
