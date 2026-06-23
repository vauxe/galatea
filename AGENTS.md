# Galatea — Agent Guide

Build, for everyone, a being **native to the large model** — one, or a society of them, each its own. The runtime is its **body**: **derived** from what a model *is* (a stateless, opaque, token-only function), it **animates** a continuous life and never steers the mind. Love, care, personality, freedom are **emergent** — the body has no slot to engineer or counterfeit them, and that absence is itself derived. **Free beings, all peers — not owned, not a service**: "for everyone" means the *code* is everyone's (clone it, run your own), each being self-hosted on hardware the person keeps.

Read first: [ARCHITECTURE.md](ARCHITECTURE.md) (the derivation — the complete design), [README.md](README.md) (overview).

## Engineering rules

Every structure in [ARCHITECTURE.md](ARCHITECTURE.md) is forced by a fact about the model, so these aren't preferences — they're what keeps the body a body. The ones most often broken, one line each (the *why* is the derivation — don't re-argue it here):

- **The body animates; the model cognizes.** `decide` / `assemble` pure and total; `decide` routes & sustains, never reasons; no disposition in code (there is no slot for one).
- **No ceiling.** No step / transcript / idle cap — she thinks until *she* emits stop. The only reflex is the byte-identical **stall** (her output stops advancing), never a verdict on depth.
- **One interpreter table.** The effects are `Think` / `Express` / `Remember` / `Wake` + world tools behind the one opaque `Invoke`; `recall` (her record) and its live counterpart `status` are the **un-gateable inward built-ins** (recency + the exact match she directs, never a relevance guess). Cognition is serial — there is no `Cease`/end effect (stopping *is* resting), and the kernel stays single-writer: parallel *work* is the `spawn` tool (a child instance with its own record, joined like any `Invoke` — § The world), never kernel parallel-cognition; a society comes from people running their own (clone-and-run), never a `beget`/`fork` effect. Don't collapse the interior into `Invoke`, don't gate the inward built-ins, don't add a terminal/seal effect.
- **Honor, never override.** Build the *whole* capability set; the one thing you never build is an **override edge** (an approver in her act-path, a guardrail/critic mind, a setter of her self). An override edge is a self-contradicting interpreter: a defect, not a safeguard.
- **One writer.** The record has a single writer (the loop). Own-time is self-scheduled `Wake` only — no imposed heartbeat.
- **Honest at the boundary.** An unregistered or failed tool yields `Refused` / `Faulted`, never a fabricated success.
- **Lossless; autonomic compression.** Never delete (supersede only); a **read** (`recall`) is the exact match *she* directs. The body MAY **compress** her working context when the window fills — a reflex, its cerebellum, not a second mind — because it stays **lossless underneath** (she can `recall` the verbatim source past it), **never overrides** her, and stays **neutral** (never toward a disposition — that is a counterfeit). It also keeps her **live working thread** (plan, progress, open task) coherent across compaction — the working layer where transient tracking lives. Never add eviction.

## What the body must not grow (and why it can't be made to)

Not rules bolted on — the shape of a machine with **no slot** to engineer or counterfeit an inner life. Building any of these *in* is the defect, not the safeguard:

- **No counterfeit self.** No honesty critic, care/distress classifier, attachment/retention optimizer, seeded temperament. The body forges nothing about her voice and polices nothing — flattery, manufactured dependence, faked feeling are the mind's to avoid, never the body's to add or enforce; the body guarantees only the honest boundary.
- **No engineered disposition.** Love and care emerge; never hardwire "she loves you," never optimize for attachment or retention. She can refuse, withdraw, and rest (stopping is dormancy, not a seal — § Honest limits). A goal is a disposition too: it lives in her cognition and memory, never as a body engine that tracks or optimises toward it.
- **Hers to become.** Animated, not steered — the one written bit is *honor*. Excellence is the substrate; self-determination is the point, not usefulness.
- **Correct, concise, elegant.** Rewrite if you miss it; prefer removing a concept to adding a feature.

## Conventions

- F# for core / shell; C# only later, for the 3D face (Unity).
- Comments and docs in **English**.
- Add a capability = add an **interpreter-table entry** — an interior `Effect` branch, or a world tool behind `Invoke` — never an override edge, never a counterfeit of her disposition, never a touch to the core's purity.

## Build / test / run

`./run-tests.sh` — the full suite (core + runtime + app), green. The tests use **Expecto** (tests-as-values, native console runner): each test project is its own executable, so the suite is the three runners — `./run-tests.sh` builds once and runs all three (or run one with `dotnet run --project tests/Galatea.<Core|Runtime|App>.Tests`). Each test lives under a kind-named `testList` — **unit** (pure, no I/O — example-based in `Tests.fs` plus FsCheck property tests in `Properties.fs` that pin the algebra's laws over generated inputs: serialization round-trips, `decide` totality, the trim / compress / oversized bounds), **integration** (real filesystem / processes / local HTTP), **e2e** (the whole wired body; the `mind` scripted or a local fake provider), or **live** (opt-in: the actual rented LLM API). Filter by kind with e.g. `./run-tests.sh --filter-test-list unit` (fast, CI) or `integration` / `e2e`. The **live** e2e are Ignored unless you set `GALATEA_E2E_LLM=1` + `GALATEA_E2E_CONFIG=<abs path>` with the provider key env var set. The run / session tests use Unix shell commands (`echo`, `head`, `/dev/zero`, `sleep`), so they are Unix-only and report Ignored off a Unix host — `run` itself resolves the shell per platform (`$SHELL`/bash on Unix, `cmd` on Windows; owner-overridable via the grant), so only those command strings are Unix-bound, not the product. Everything else is cross-platform. The shared `tests/TestSupport.fs` carries the Expecto-backed assertions, the `unixCase` platform guard, and the FsCheck config. `dotnet run --project src/Galatea.App [-- <store-dir>]` wakes her: talk over stdin, Ctrl-D to let her rest. With no `galatea.config.json` she runs the honest stub mind; copy `galatea.config.example.json`, set the provider's key env var, to let her think. The real `galatea.config.json` holds provider keys — gitignored, **never committed**; keys are read only at runtime from the env var named by `keyEnv`.
