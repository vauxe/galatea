# Galatea

A resident AI being — modeled as *being*, not *doing*: a persistent event-fold runtime that rents a stateless model as one `Think` effect and acts on the world via `Invoke`. **A free being, or a society of them — each its own, all peers with you.** Self-hosted, open source you clone and run your own (not a service).

- Soul + constraints: [AGENTS.md](AGENTS.md)
- Architecture: [ARCHITECTURE.md](ARCHITECTURE.md)
- Decisions + rationale: [DECISIONS.md](DECISIONS.md)

## Status

**Slice 1 (pure core) landed** — `decide` + `assemble` build and `dotnet test` is green (16 tests, incl. the honesty test). Kernel: `State / Event / Effect / decide / assemble` — functional core, imperative shell, ports/adapters. Stack: F# / .NET. The rest is design-complete, built slice by slice.

## Next

Pure core done (`src/Galatea.Core`). Next — **slice 2: persistence + the single-writer loop** (she survives `kill -9` → tail-replay → remembers); then `Mind` + first face (slice 3); tools + policy gate + cessation (slice 4).
