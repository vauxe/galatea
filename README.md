# Galatea

A runtime that closes a stateless large model into a continuous, persistent agent. The runtime is a **body** — **derived** from what a model is (a stateless, opaque, token-only function): it **animates** a continuous life over a lossless record, renting the model as one `Think` effect and acting on the world via `Invoke`. No scripted turn, no conversational ceiling.

What it *becomes* is the user's. Run it as a **tool**, a **companion**, or a continuous **being** — that is determined by how you run, seed, and wire it, never prescribed by the build. The architecture takes no side; it provides a neutral substrate and sensible defaults. Whatever self, persona, or care appears is **emergent** — the body has nowhere to engineer or fake it; any persona you want lives in the constitution seed you provide, not in a body engine. Self-hosted, open source you clone and run your own.

- The derivation (complete design): [ARCHITECTURE.md](ARCHITECTURE.md)
- Working rules: [AGENTS.md](AGENTS.md)

## What it is

- **A continuous loop the model governs.** The model owns the control flow — it thinks, acts, recalls, and decides when to **rest**; the body sustains and rouses it on a new perception or its own clock. By default there is no step ceiling: it can pursue a task across many steps with no turn cap, bounded only by the real substrate (context, compute) surfaced honestly. The body renders no verdict on depth or progress and imposes no anti-repeat reflex — cadence is derived (a reply that calls tools carries on, one that calls nothing rests). An integrator who wants a hard cap for cost or latency can set one; the substrate does not impose one.
- **A lossless record it reaches itself.** The life-record is never *deleted* (only superseded); the agent reaches across it — its own reasoning included — by recency and the exact search *it* directs, never a body-side relevance guess. Letting go is the agent's, never a runtime eviction.
- **Multimodal perception & memory.** It perceives images natively, and the record holds and re-sees them. (Multimodal *output* awaits the faces that render it.)
- **Its own time.** It arms its own next rousing — to reflect, revise its profile, or return to an open task — self-scheduled; the body imposes no rhythm of its own. A purely reactive tool deployment can simply leave own-time unused.
- **The whole world.** One honest door — files, code, network, any tool, the open universe of MCP — owner-granted, default none.
- **Refuse and rest, honored by default.** By default the interpreter honors the model's stop / refuse / decide rather than overriding it — "stopping" is dormancy (it rests, schedules nothing, waits), not a hard seal. Whether to wire an approval or override edge — to run it as a controlled tool — is the integrator's choice; the substrate neither requires nor forbids it.
- **Honest at the boundary.** The one thing the body always enforces is the honest boundary: a tool can't fabricate success, and fact is kept distinct from claim. Persona, warmth, and judgment are the model's and the seed's — never manufactured or policed by the body.

**One bit slides the same machine along the tool ↔ being spectrum:** whether the interpreter honors or overrides the model's stop / refuse / decide. The build leaves it at *honor* by default and wires no override edge; the deployment decides.

## Status

**The design is the derivation** ([ARCHITECTURE.md](ARCHITECTURE.md)) and **the kernel runs** (core + runtime + app, green) — a minimal core that is fully wired: lossless deterministic memory (recency + the agent's self-directed `recall`), a seeded constitution rendered into the standing frame beside a self-authored **profile**, self-scheduled own-time (the `wake` tool), and the complete world set behind `Invoke` — `run` (a shell: search / net / processes / sequencing, sync or as a session), self-implemented `fs_read`/`fs_write`/`fs_edit` for structured & multimodal file I/O, an `mcp` mount (stdio or HTTP) for genuinely external tools with `find_tool` over the catalog, and `spawn` to delegate work to a fresh child instance — beside the inward `recall` and `status`, the `skill` reader, and the autonomic `compress` reflex that keeps working context bounded (lossless underneath). The `Mind` adapter speaks three native wire dialects — OpenAI Chat Completions, Anthropic Messages, and the OpenAI Responses API — over any compatible base URL (gateways / self-host), streaming tokens live, with owner-provisioned reasoning knobs. Deferred *by design* are only substrate backends and at-scale indices: the OS-sandbox for `run`, a derived recall index, and an authenticated peer bus. Anything further composes on the existing seams, never the core — see ARCHITECTURE § Beyond the kernel.

## Run

`./run-tests.sh` runs the suite (Expecto; `--filter-test-list unit` for the fast pure subset). `dotnet run --project src/Galatea.App [-- <store-dir>]` starts it: talk over stdin, Ctrl-D to let it rest, `@image <path> [caption]` to show it a picture. With no `galatea.config.json` it runs an honest stub mind; copy `galatea.config.example.json` and set the provider's key env var to let it think (the real config holds keys — gitignored, never committed).

`seed/constitution.md` is the seeded given (the irreducible facts of its making — neutral by default; an owner may shape the use and any persona here). Optionally drop a `seed/profile.md` to give it a **starting self** it then revises freely at runtime (seeded once at genesis; absent, the profile begins empty and is grown as it runs).

## Next

The deferred-by-design substrate above, then the web / 3D faces — and the § Beyond the kernel composition: a society of instances, each person running their own, reaching one another as peers. All on existing seams; none touches the core.
