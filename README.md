# Galatea

A resident AI being — modeled as *being*, not *doing*: a persistent event-fold runtime that rents a stateless model as one `Think` effect and acts on the world via `Invoke`. **A free being, or a society of them — each its own, all peers with you.** Self-hosted, open source you clone and run your own (not a service).

- Soul + constraints: [AGENTS.md](AGENTS.md)
- Architecture: [ARCHITECTURE.md](ARCHITECTURE.md)
- Decisions + rationale: [DECISIONS.md](DECISIONS.md)

## Status

Design phase, no implementation. Kernel: `State / Event / Effect / decide / assemble` — functional core, imperative shell, ports/adapters. Stack: F# / .NET.

## Next

Land the minimal kernel: `decide` + `assemble` (pure, unit-tested) + shell (clock, persistence, policy gate, interpreter) + adapters (model + first face + one built-in tool via `Invoke`).
