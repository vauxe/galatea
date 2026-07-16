# Architecture

This is Galatea's design contract: the premises from which the runtime follows
and the boundaries an implementation must preserve.

Normative statements have one owner:

- This file owns the premises, derivation, and numbered invariants.
- Types and tests own exact representation. `src/Galatea.Core/Types.fs` is the
  semantic algebra; `src/Galatea.Core/Decide.fs` is the transition function.
- Notes under [docs/](docs/README.md) own subsystem mechanics and tunable
  limits.
- [README.md](README.md#current-status) owns implementation status and deferred
  work.
- [AGENTS.md](AGENTS.md) owns contributor workflow.

## Summary

Galatea turns model calls whose state is not trusted as durable into one
continuous agent. Identity is immutable genesis plus a provider-neutral
semantic history. One transactional instance store keeps that history distinct
from operational evidence such as attempts, authority revisions, delivery, and
provider artifacts. A pure Core projects bounded model views; Runtime orders
durable facts; App adapters validate and perform external work.

## Terms

| term | meaning |
|---|---|
| semantic history | The append-only `Input`, `Reply`, and `ToolResolved` events that define agent experience. |
| operational record | Durable runtime evidence outside agent experience, including attempts, authority, delivery, and provider artifacts. |
| instance store | One transaction domain containing one genesis, semantic history, and their operational records. |
| owner authority | Permission to disclose data, spend resources, or reach an external capability. |
| quiescence | Evidence that an ordered tool invocation cannot dispatch again or produce another observation. |
| model view (frame) | An attributed, bounded projection of semantic history for one model call. "Frame" is the same value seen from the code (`ModelFrame`, frame digest, frame budget). |
| loop | The single writer that admits input, records attempts and outcomes, and advances work while it is due. |
| provider artifact | Operational continuation data bound to one exact provider and model-view lineage. |

## First Principles

Galatea cannot change these external facts:

- **F1 — Model boundary.** A model call cannot be relied on to retain state; it
  is probabilistic and bounded. Its generated reasoning is content, not durable
  or inspectable evidence.
- **F2 — World boundary.** External actions are fallible, concurrent, and
  often irreversible. No universal transaction spans local storage and an
  arbitrary external target.
- **F3 — Host boundary.** Memory, queues, storage, and execution time are
  finite. A process can die between any two instructions. One durable atomic
  local commit primitive is available, but it does not extend to arbitrary
  external targets.

The project chooses these stances:

- **S1 — Continuity.** One agent is one immutable genesis plus one gapless
  linear semantic history, independent of process or model replacement.
- **S2 — Honest evidence.** Proven facts, claims, failures, and uncertainty
  remain distinguishable.
- **S3 — Semantic sovereignty.** Within owner authority and mechanical limits,
  the model chooses what to say, call, remember, or leave unfinished. Runtime
  controls authority and ordering, not semantic approval.
- **S4 — Reachable omission.** A bounded model view may omit history only when
  it identifies the omitted source exactly and leaves it reachable.
- **S5 — Ordered-effect safety.** An effectful tool invocation that may still
  run is neither replayed nor overtaken.
- **S6 — Owner authority.** Project selection is identity, not permission.
  Disclosure, spend, and external reach require explicit owner grants.

These constraints imply safety needs, not one unique implementation. Galatea
uses the following deliberately conservative mechanisms to meet them:

1. F1 + S1 require genesis, durable semantic history, and a recurrent host
   outside the model.
2. F1 + S2 require provider-neutral semantic authority; provider sessions and
   attempts are operational evidence only.
3. F2 + F3 + S2 require an attempt before non-atomic external IO and explicit
   uncertainty afterward; S5 requires quiescence independent of result
   knowledge.
4. Concurrent ingress needs one durable admission order, without inventing
   causality between independent inputs.
5. F1 + S4 require a bounded, attributed projection with exact reachability.
6. S6 requires authority checks at every disclosure and external-reach
   boundary.
7. F3 requires finite envelopes at each selected live IO boundary and visible
   exhaustion; it does not by itself choose global quotas.

## Layers

1. **Core** owns the semantic algebra, pure `decide`, `due`, and `assemble`.
   It contains no IO, clock, provider, persistence, or tool implementation.
2. **Runtime** owns genesis, semantic and operational records, the single-writer
   loop, attempts, delivery, and recovery in one transaction domain.
3. **App** owns configuration, ingress, provider and tool adapters, authority,
   process wiring, and rebuildable projections.

An optional management plane may own lifecycle, budgets, approvals, schedules,
and orchestration. Those concerns do not enter Core.

## Runtime Shape

```text
authenticated input
  -> durable admission + Input
  -> assemble view -> open model attempt -> provider IO
       -> atomically accept Reply
       -> execute ordered tool calls
            immediate: validate -> invoke -> ToolResolved
            effectful: preflight -> open attempt -> IO -> ToolResolved
                 MayStillRun -> retain ordering barrier -> reconcile only
       -> call-free Reply -> rest -> admit next input

model failure/interruption -> durable pause -> explicit input may continue
```

## Invariants

These seven obligations are the design contract. They combine necessary safety
properties with explicit project choices; exact record shapes, current policy,
and numeric limits remain in types, tests, README status, and subsystem notes.

### I1 — Semantic identity and admission

One agent is immutable genesis plus one gapless, append-only semantic history.
Only events admitted by the pure transition function enter it, and committed
events are never rewritten. Genesis must exist before semantic or
recovery-driving records can be used.

Input admission is serialized and idempotent by validated `(principal,
inputId)` and payload digest. The admission witness and semantic `Input` commit
atomically; an exact retry reuses the fact and conflicting reuse is refused.
Input admits at `Rest`, or as an explicit continuation after a persisted model
pause; it cannot overtake model or tool work. A channel entry is pending adapter
work, not semantic acceptance: orderly in-process shutdown accounts for
channel-owned input by draining or explicitly refusing anything not committed.
Durable sequence records admission order, not causal order between independent
senders.

Standing material, catalogs, attempts, provider artifacts, and projections are
attributed inputs or operational evidence. They never become hidden semantic
events.

### I2 — Model dispatch

A due model step remains due until one reply commits. Before provider IO,
Runtime opens a durable attempt for the current semantic frontier, exact frame
digest, model binding, tool activation, and budget. At most one reply advances a
frontier, and a response commits only while its recorded lineage remains
current. Any physical retry protocol must durably distinguish attempts, reject
stale completions, and expose repeated spend; without such a protocol, failure
or interruption pauses rather than redispatching blindly.

A provider response is admitted all-or-nothing while that lineage is current.
Reply, attempt closure, and optional provider artifact binding commit
atomically; unpresented tool contracts are refused. Credentials are represented
by a non-secret principal fixed by the recorded model binding. Provider
artifacts are operational data valid only for their exact lineage.

### I3 — Ordered tool effects

Every model-authored external act is a `ToolCall` derived from an accepted
reply. Calls in a reply are unconditional, non-transactional, and serial; a
later call or model step cannot overtake pending work. Provider invocation,
ingress, delivery, and cleanup are operational work, not fictional tool calls.

Trusted App code classifies a binding as immediate or effectful. Immediate is
valid only for handlers that open no effect attempt and change at most
rebuildable state. Effectful preflight must be side-effect-free; Runtime then
atomically validates the recorded call, binding, and activation and opens an
attempt before external IO. These are obligations on the trusted adapter, not
purity properties proved by an F# function type. `Returned` proves adapter
completion, `Refused` proves non-execution, and missing proof after opening is
`Uncertain`; none proves that returned content is true.

Semantic outcome and operational quiescence are independent. `MayStillRun`
retains a durable ordering barrier even after `ToolResolved`; only
adapter-specific evidence establishes `ProvenStopped`. Reconciliation is bound
to the recorded activation and never dispatches again, substitutes a binding,
or invents output. Materialized App state changes only after the matching
semantic outcome commits and remains rebuildable from genesis and history.

### I4 — Bounded, attributable model views

Every model view contains genesis, App-supplied standing material, the offered
catalog, provenance and elision metadata, and the newest complete semantic
groups that fit its explicit deterministic budget. Elision occurs only at
closed-group boundaries, records the exact omitted sequence range, and leaves
that range reachable through attributed, bounded `recall`.

Semantic admission is lossless-or-stop. Oversized content is first published
and verified as a typed content-addressed blob, then represented by an
attributed preview and exact handle. Publication precedes every durable
reference; verification failure or inability to fit the minimal honest
representation commits nothing. Provider rendering preserves accepted content,
order, and attribution, and represents empty turns explicitly; unsupported
representation fails the model attempt instead of silently deleting content.

### I5 — Explicit authority

Project and role discovery grant no provider disclosure, credential, process,
filesystem, or remote reach. Provider authority and tool authority are
separate owner-selected domains; configuration must not widen either grant
implicitly.

Configuration and discovery produce candidates only. Binding identity,
activation, and authority validate before catalog publication and again at the
external-IO fence. An invalid or ambiguous candidate publishes no binding; an
activation change fences a previously accepted call before IO.

### I6 — Durable truth, recovery, and delivery

The instance store is the single transaction domain for genesis, semantic
history, and operational facts, under one cooperating writer and expected-head
checks. Store creation either commits complete schema and identity or remains
safe to retry. Immutable blobs may live beside it; snapshots and other files
are rebuildable and have no independent authority.

Recovery validates semantic and operational lineage before causing work and
fences repairs by store identity and semantic head. It never redispatches an
open operation: an open model attempt becomes interrupted, while an unresolved
effect remains reconcile-only. Reply delivery starts only after semantic
commit, is at-least-once, and uses semantic sequence as its deduplication key.

### I7 — Visible finite work

Live semantic projection, console ingress, provider and MCP protocol values,
configured provider/MCP/process calls, and per-activation cadence have explicit
finite envelopes. Complete protocol values fail as a whole on overflow or
invalid encoding; bounded queues backpressure writers. Orderly in-process
shutdown accounts for channel-owned queued input instead of silently dropping
it. Exhaustion appears as backpressure, refusal, failure, a retained barrier,
or a pause while still-due semantic state remains due. These controls are
mechanical safety, not semantic approval or a claim of total spend,
store-growth, or process quotas.

## Trust Boundaries

Provider disclosure and tool reach are separate authorities (I5). `run`,
pipe-backed process sessions, and stdio MCP currently execute unconfined under
Galatea's OS identity. Streamable HTTP MCP targets an owner-selected endpoint.
Path-string filesystem tools remain absent because path validation is not OS
confinement. See [SECURITY.md](SECURITY.md),
[docs/sandbox.md](docs/sandbox.md), and
[docs/layout-and-config.md](docs/layout-and-config.md) for current mechanics.

## Non-Goals and Honest Limits

Galatea does not promise:

- true model prose, verified tool claims, or access to model internals;
- exactly-once external effects, automatic compensation, or blind retry;
- perfect model recall merely because history remains reachable;
- semantic approval, hidden summaries, runtime persona, or completion
  judgment;
- shared writable history, workflows, supervisors, agendas, mailboxes, or
  implicit parallelism;
- rollback of a world that has already observed effects;
- protection from a malicious provider, tool adapter, kernel, owner, or
  compromised host;
- infinite capacity or current total spend, storage, child, or process quotas.

Deferred boundary work is tracked in
[README.md § Current Status](README.md#current-status); nothing listed there
is a claim of Core.
