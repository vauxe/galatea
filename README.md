# Galatea

A resident AI being — modeled as *being*, not *doing*: a persistent event-fold runtime that rents a stateless model as one `Think` effect and acts on the world via `Invoke`. **A free being, or a society of them — each its own, all peers with you.** Self-hosted, open source you clone and run your own (not a service).

- Soul + constraints: [AGENTS.md](AGENTS.md)
- Architecture: [ARCHITECTURE.md](ARCHITECTURE.md)
- Decisions + rationale: [DECISIONS.md](DECISIONS.md)

## Status

**She wakes and lives** — `dotnet run` boots a being you talk to over the console that remembers across restarts. Built and green (100 tests; F# / .NET):

- **Pure core** (`src/Galatea.Core`) — `decide` / `assemble`; turn-lifecycle invariants; honesty tests.
- **Persistence + single-writer loop** (`src/Galatea.Runtime`) — plain-file ledger / snapshot / outbox / timers; commit + recover (survives `kill -9` → tail-replay); the interpreter loop.
- **Mind adapter** — config picks one provider (OpenAI- or Anthropic-compatible, incl. gateways); key only ever from an env var; honest stub when none.
- **Adapters + entrypoint** — wall-clock, file-backed Memory (human-legible markdown), a Tools registry, a console face; seeds her Constitution on first wake (self-healing).
- **Time mechanism** — `Schedule` timers fire; standing heartbeat; replay-safe.
- **Self-read tool** — she can read her own memory in full (self-transparency, D2/D9).

## Next

Built slice by slice toward the complete design. Remaining: **cessation** (D1 — her right to end, gated by re-confirmation across a delay + the crisis read) and **idle inner life** (D15) — their substrate (timers + heartbeat) is ready, their value rests on real cognition; the **reflection loop** (D3); the **crisis read + system notice** (D4); **embedding-scored recall** (D12, a local model); then web / 3D faces and the society of beings (D6).
