# Galatea

A runtime that closes a stateless large model into a continuous, persistent agent. The runtime is a **body** — **derived** from what a model is (a stateless, opaque, token-only function): it **animates** a continuous life over a lossless record, renting the model as one `Think` effect and acting on the world via `Invoke`. No scripted turn, no conversational ceiling.

Its governing principle is to make the agent **all-capable** — every part earns its place by making it *more* capable, never less; the few limits kept (a lossless record, an honest boundary, the model in control of its own context) are the floor that capability rests on, not restraint. What it *becomes in use* — a **tool**, a **companion**, or a continuous **being** — remains the user's, set by how you run, seed, and wire it. Whatever self, persona, or care appears is **emergent** — the body has nowhere to engineer or fake it; any persona you want lives in the constitution seed you provide, not in a body engine. Self-hosted, open source you clone and run your own.

- The derivation (complete design): [ARCHITECTURE.md](ARCHITECTURE.md)
- Working rules: [AGENTS.md](AGENTS.md)

## What it is

- **A continuous loop the model governs.** The model owns the control flow — it thinks, acts, recalls, and decides when to **rest**; the body sustains and rouses it on a new perception or its own clock. By default there is no step ceiling: it can pursue a task across many steps with no turn cap, bounded only by the real substrate (context, compute) surfaced honestly. The body renders no verdict on depth or progress and imposes no anti-repeat reflex — cadence is derived (a reply that calls tools carries on, one that calls nothing rests). An integrator who wants a hard cap for cost or latency can set one; the substrate does not impose one.
- **A lossless record the agent reaches itself.** The event log is append-only — never *deleted*; the curated self (memories + profile) is the model-edited head over it. The agent reaches the record — its own reasoning included — by recency and the exact `recall` it directs (keyword / id / time, or the transcript), never a body-side relevance guess. Letting go is the agent's, never a runtime eviction.
- **Multimodal perception & memory.** It perceives images natively, and the record holds and re-sees them. (Multimodal *output* awaits the faces that render it.)
- **Its own time.** It arms its own next rousing — to reflect, revise its profile, or return to an open task — self-scheduled; the body imposes no rhythm of its own. A purely reactive tool deployment can simply leave own-time unused.
- **The whole world.** One honest door — files, code, network, any tool, the open universe of MCP — owner-granted, default none.
- **Refuse and rest, honored by default.** By default the interpreter honors the model's stop / refuse / decide rather than overriding it — "stopping" is dormancy (it rests, schedules nothing, waits), not a hard seal. Whether to wire an approval or override edge — to run it as a controlled tool — is the integrator's choice; the substrate neither requires nor forbids it.
- **Honest at the boundary.** The one thing the body always enforces is the honest boundary: a tool can't fabricate success, and fact is kept distinct from claim. Persona, warmth, and judgment are the model's and the seed's — never manufactured or policed by the body.

**One bit slides the same machine along the tool ↔ being spectrum:** whether the interpreter honors or overrides the model's stop / refuse / decide. The build leaves it at *honor* by default and wires no override edge; the deployment decides.

## Status

**The design is the derivation** ([ARCHITECTURE.md](ARCHITECTURE.md)); **the kernel runs** (core + runtime + app, green). Wired today:

- **Memory** — a lossless event log with a model-curated head (`remember` / `revise` / `retire`, every edit journaled, the head rebuilt from the log at boot); `recall` reads it by recency / keyword / id / time, and `scope:history` over the full transcript.
- **Standing frame** — a seeded constitution rendered beside a self-authored **profile**; self-scheduled own-time (`wake`).
- **World** (behind `Invoke`) — `run` (a shell: search / net / processes / sequencing, sync or as a session), self-implemented `fs_read` / `fs_write` / `fs_edit`, an `mcp` mount (stdio or HTTP) with `find_tool` over the catalog, `spawn` for a child instance; plus the inward `recall` / `status`, the `skill` reader, and an overflow `compress` reflex (the design: as the view fills, the model writes an inline checkpoint *turn* — a synthesis of the whole working context — and the body then drops the old verbatim it subsumes, lossless underneath — see ARCHITECTURE § The window).
- **Mind** — three native dialects (OpenAI Chat Completions, Anthropic Messages, OpenAI Responses) over any compatible base URL, streaming live, with owner-provisioned reasoning knobs.

Deferred by design: the OS sandbox for `run`, semantic `search` and an at-scale recall index, and an authenticated peer bus. Anything further composes on existing seams — see ARCHITECTURE § Beyond the kernel.

## Run

`./run-tests.sh` runs the suite (Expecto; `--filter-test-list unit` for the fast pure subset). `dotnet run --project src/Galatea.App [-- <store-dir>]` starts it: talk over stdin, Ctrl-D to let it rest, `@image <path> [caption]` to show it a picture. With no `galatea.config.json` it runs an honest stub mind; copy `galatea.config.example.json` and set the provider's key env var to let it think (the real config holds keys — gitignored, never committed).

`seed/constitution.md` is the seeded given (the irreducible facts of its making — neutral by default; an owner may shape the use and any persona here). Optionally drop a `seed/profile.md` to give it a **starting self** it then revises freely at runtime (seeded once at genesis; absent, the profile begins empty and is grown as it runs).

## Next

The deferred-by-design substrate above, then the web / 3D faces — and the § Beyond the kernel composition: a society of instances, each person running their own, reaching one another as peers. All on existing seams; none touches the core.
