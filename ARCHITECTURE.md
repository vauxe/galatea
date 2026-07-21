# Architecture

This is Galatea's design contract. Each kind of statement has one owner:

- This file owns the premises, derivation, and numbered invariants.
- Types and tests own representation: `src/Galatea.Core/Types.fs` defines the
  semantic algebra; `src/Galatea.Core/Decide.fs` defines transitions.
- Notes under [docs/](docs/README.md) own subsystem mechanics and tunable limits.
- [README.md](README.md#current-status) owns implementation status and deferred
  work.
- [AGENTS.md](AGENTS.md) owns contributor workflow.

## Summary

Model calls do not provide durable state. Galatea keeps identity and semantic
history outside the model, so independent calls can participate in one agent
with continuous identity and history.

One transactional instance store holds immutable genesis, provider-neutral
semantic history, and separate operational evidence. Core builds bounded model
views. Runtime orders durable facts. App validates and performs external work.

## Terms

| term | meaning |
|---|---|
| semantic history | The append-only `Input`, `Reply`, and `ToolResolved` events that define the agent's experience. |
| operational record | Durable runtime evidence outside that experience, such as attempts, authority revisions, delivery state, and provider artifacts. |
| instance store | One transaction domain containing one genesis, one semantic history, and their operational records. |
| owner authority | Permission to disclose data, spend resources, or reach an external capability. |
| quiescence | Evidence that an ordered tool invocation cannot dispatch again or produce another observation. |
| model view (frame) | An attributed, bounded projection of semantic history for one model call. In code, this is a `ModelFrame` with a frame digest and budget. |
| loop | The single writer that admits input, records attempts and outcomes, and advances due work. |
| provider artifact | Operational continuation data bound to one exact provider and model-view lineage. |

## First Principles

Galatea cannot change these external facts:

- **F1 — Model boundary.** A model call is probabilistic and bounded. It cannot
  be trusted to retain state. Generated reasoning is content, not durable or
  inspectable evidence.
- **F2 — World boundary.** External actions can fail, overlap, and be
  irreversible. No universal transaction covers both local storage and an
  arbitrary external target.
- **F3 — Host boundary.** Memory, queues, storage, and execution time are
  finite. A process can die between any two instructions. The host provides one
  durable atomic commit primitive, but only for local state.

The project chooses these stances:

- **S1 — Continuity.** One agent has one immutable genesis and one gapless,
  linear semantic history, independent of process or model replacement.
- **S2 — Honest evidence.** Proven facts, claims, failures, and uncertainty stay
  distinguishable.
- **S3 — Semantic sovereignty.** Within owner authority and mechanical limits,
  the model chooses what to say, call, remember, or leave unfinished. Runtime
  controls authority and order, not semantic approval.
- **S4 — Reachable omission.** A bounded model view may omit history only when
  it identifies the omitted source exactly and keeps that source reachable.
- **S5 — Ordered-effect safety.** An effectful tool invocation that may still be
  running is neither replayed nor overtaken.
- **S6 — Owner authority.** Selecting a project establishes identity, not
  permission. Disclosure, spend, and external reach require explicit grants.

These constraints imply safety requirements, not one implementation. Galatea
uses conservative mechanisms:

1. F1 + S1 require genesis, durable semantic history, and a recurring host
   outside the model.
2. F1 + S2 make provider-neutral history authoritative. Provider sessions and
   attempts remain operational evidence.
3. F2 + F3 + S2 require a durable attempt before non-atomic external IO and
   explicit uncertainty afterward. S5 tracks quiescence separately from result
   knowledge.
4. Concurrent input requires one durable admission order. That order must not
   invent causality between independent senders.
5. F1 + S4 require bounded, attributed projection and exact recall.
6. S6 requires authority checks at every disclosure and external-reach boundary.
7. F3 requires finite envelopes and visible exhaustion at every selected live IO
   boundary. It does not require global quotas.

## Layers

1. **Core** owns the semantic algebra and pure `decide`, `due`, and
   `assemble` functions. It contains no IO, clock, provider, persistence, or
   tool implementation.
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

These seven obligations are the design contract. Types and tests own record
shapes; README owns status; subsystem notes own mechanics and limits.

### I1 — Semantic identity and admission

**Identity.** One agent is one immutable genesis plus one gapless, append-only
semantic history. Only the pure transition function admits events. Committed
events are never rewritten. Genesis must exist before semantic or
recovery-driving records are used.

**Admission.** Runtime serializes input and identifies retries by validated
`(principal, inputId)` plus payload digest. The admission witness and semantic
`Input` commit atomically. An exact retry reuses the existing fact; conflicting
reuse is refused.

Input is admitted at `Rest`, or explicitly after a persisted model pause. It
cannot overtake model or tool work. A channel entry is pending adapter work, not
accepted input. At orderly shutdown, the adapter drains or explicitly refuses
every uncommitted channel-owned input.

Durable sequence records admission order. It does not claim causal order between
independent senders.

**No hidden history.** Standing material, catalogs, attempts, provider
artifacts, and projections are attributed inputs or operational evidence. They
never become hidden semantic events.

### I2 — Model dispatch

**Completion.** A due model step remains due until one `Reply` commits. At most
one reply advances a semantic frontier.

**Attempt.** Before provider IO, Runtime records a durable attempt bound to:

- the current semantic frontier,
- the exact frame digest,
- the model binding,
- the exact tool activation,
- the frame budget.

A response commits only while that lineage remains current.

**Retry.** Physical retry requires durable attempt identity, stale-completion
rejection, and visible repeated spend. Without it, failure or interruption
pauses the model step instead of redispatching.

**Acceptance.** Runtime accepts a provider response all-or-nothing. The `Reply`,
attempt closure, and optional provider artifact binding commit atomically. A
response calling an unpresented tool contract is refused.

Credentials are represented by a non-secret principal fixed by the recorded
model binding. A provider artifact is valid only for its exact lineage.

### I3 — Ordered tool effects

**Order.** Every model-authored external action is a `ToolCall` from an accepted
reply. Calls in one reply are unconditional, non-transactional, and serial.
No later call or model step overtakes pending work. Provider invocation,
ingress, delivery, and cleanup are operational work, not fictional tool calls.

**Binding.** Trusted App code classifies each binding as immediate or effectful.
An immediate handler opens no effect attempt and changes at most rebuildable
state. An effectful handler performs a side-effect-free preflight. Before
external IO, Runtime atomically validates the recorded call, binding, and
activation, then opens an attempt.

Trusted adapters must uphold these rules; an F# function type cannot prove them.

**Evidence.**

- `Returned` proves that the adapter completed and supplied content.
- `Refused` proves that the invocation did not run.
- `Uncertain` records missing proof after an attempt opened.

No outcome proves returned content true.

**Quiescence.** The semantic outcome and the operational stop state are
independent. `MayStillRun` keeps a durable ordering barrier even after
`ToolResolved` commits. Only adapter-specific evidence establishes
`ProvenStopped`.

Reconciliation stays bound to the recorded activation. It never redispatches,
substitutes a binding, or invents output. Materialized App state changes only
after the matching semantic outcome commits and remains rebuildable from
genesis and history.

### I4 — Bounded, attributable model views

Every model view contains:

- genesis,
- App-supplied standing material,
- the offered tool catalog,
- provenance and elision metadata,
- the newest complete semantic groups that fit the explicit deterministic
  budget.

Elision happens only at closed-group boundaries. It records the exact omitted
sequence range and keeps that range available through attributed, bounded
`recall`.

Semantic admission is lossless-or-stop. Oversized content is first published
and verified as a typed, content-addressed blob. The semantic event then uses an
attributed preview and exact handle. Publication always precedes a durable
reference. If verification fails, or even the smallest honest representation
does not fit, nothing commits.

Provider rendering preserves accepted content, order, and attribution,
including empty turns. If a provider cannot represent accepted content, the
attempt fails instead of deleting it.

### I5 — Explicit authority

Project and role discovery grant no provider disclosure, credential, process,
filesystem, or remote reach. Provider authority and tool authority are separate
owner-selected domains. Configuration must not widen either grant implicitly.

Configuration and discovery produce candidates only. App validates binding
identity, activation, and authority before catalog publication and again at the
external-IO fence. Invalid or ambiguous candidates publish no binding. If
activation changes after acceptance, the fence blocks the call.

### I6 — Durable truth, recovery, and delivery

**Store.** The instance store is the only transaction domain for genesis,
semantic history, and operational facts. One cooperating writer and
expected-head checks protect it. Creation commits complete schema and identity
or remains safe to retry.

Immutable blobs may live beside the store. Snapshots and other files are
rebuildable projections; they have no independent authority.

**Recovery.** Recovery validates semantic and operational lineage before work.
Repairs are fenced by store identity and semantic head. Recovery never
redispatches an open operation: model attempts become interrupted; unresolved
effects remain reconcile-only.

**Delivery.** Reply delivery begins only after semantic commit. Delivery is
at-least-once and uses semantic sequence as its deduplication key.

### I7 — Visible finite work

The following live boundaries have explicit finite envelopes:

- semantic projection,
- console ingress,
- provider and MCP protocol values,
- configured provider, MCP, and process calls,
- per-activation cadence.

A complete protocol value fails as a whole on overflow or invalid encoding.
Bounded queues apply backpressure. Orderly in-process shutdown accounts for
queued, channel-owned input instead of dropping it.

Exhaustion appears as backpressure, refusal, failure, a retained barrier, or a
pause. Due semantic work stays due. These controls provide mechanical safety,
not semantic approval or total spend, store-growth, or process quotas.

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
- semantic approval, hidden summaries, runtime persona, or completion judgment;
- shared writable history, workflows, supervisors, agendas, mailboxes, or
  implicit parallelism;
- rollback of a world that has already observed effects;
- protection from a malicious provider, tool adapter, kernel, owner, or
  compromised host;
- infinite capacity or current total spend, storage, child, or process quotas.

Deferred boundary work is tracked in
[README.md § Current Status](README.md#current-status). Nothing listed there is
a claim of Core.
