# Architecture

This is Galatea's design contract. Each kind of statement has one owner:

- This file owns the premises, derivation, progress contract, and numbered
  invariants.
- Types and tests own representation: `src/Galatea.Core/Types.fs` defines the
  semantic algebra; `src/Galatea.Core/Decide.fs` defines transitions.
- Notes under [docs/](docs/README.md) own subsystem mechanics and tunable limits.
- [README.md](README.md#current-status) owns implementation status and deferred
  work.
- [AGENTS.md](AGENTS.md) owns contributor workflow.

## Summary

Galatea lets independent model calls participate in one logical agent. Its
identity and history are stored durably outside model-internal or provider-held
state.

The model chooses what to say and which offered tools to call. Galatea validates
additions to semantic history, constructs bounded input for each model call,
orders durable facts, and performs external work only with explicit owner
permission while recording outcomes and uncertainty. This is a minimal agent
substrate, not a workflow engine.

## Terms

| term | meaning |
|---|---|
| semantic history | The append-only `Input`, `Reply`, and `ToolResolved` events that define the agent's experience. |
| genesis | The immutable initial record created before semantic history. It fixes the instance identity, constitution, and optional initial profile. |
| operational record | Durable runtime evidence outside that experience, such as attempts, authority revisions, delivery state, and provider artifacts. |
| instance store | One transaction domain containing one genesis, one semantic history, and their operational records. |
| semantic frontier | The exact current head of semantic history to which new work and asynchronous results are bound. |
| principal | A stable, non-secret identifier for a source or credential context presented at a boundary. It is not by itself proof of authentication. |
| owner authority | Permission to disclose data, spend resources, or reach an external capability. |
| model view (frame) | The complete attributed, bounded input assembled for one model call from genesis, standing material, the tool catalog, provenance, and projected semantic history. |
| semantic group | One `Input`, or one `Reply` together with its following `ToolResolved` outcomes, treated as an indivisible unit when projecting a model view. |
| standing material | Attributed, rebuildable non-history material furnished to every model view. |
| due work | A model or tool step required by the current semantic state and not yet resolved by an accepted event. |
| attempt | A durable operational record opened before provider or effectful-tool dispatch. It binds the proposed dispatch to its exact inputs and proves neither dispatch nor success. |
| quiescence | Evidence that an ordered tool invocation cannot dispatch again or produce another observation. |
| provider artifact | Operational continuation data bound to one exact provider, model view, and credential context. |
| loop | The single writer that admits input, records attempts and outcomes, and advances due work. |

Code represents a model view as `ModelFrame`. `FrameBudget` is a deterministic
upper bound supplied to assembly. A value can fit more than one such bound;
`frameDigest`, not the bound, identifies the assembled value.

## First Principles

### External facts

Galatea cannot change these boundary conditions:

- **F1 — Model-invocation boundary.** Each model call is conditioned on an
  explicitly supplied view. Galatea cannot treat additional model-internal or
  provider-held state as authoritative, portable, or recoverable continuity.
  Returned content can evidence what crossed the boundary, not the truth of its
  claims or hidden reasoning. Equivalent calls need not return equivalent
  output.
- **F2 — External-effect boundary.** Galatea cannot assume one atomic
  transaction covering local state and an arbitrary provider, tool, delivery
  channel, or external target. A request may take effect when its response is
  lost, may continue after local cancellation, and may be non-idempotent or
  irreversible. Attempt, observed response, target effect, content truth, and
  quiescence are distinct facts.
- **F3 — Execution boundary.** Volatile work can stop outside a successful
  durable commit. Independently arriving inputs and completions can interleave;
  local observation or admission order does not establish causality.
- **F4 — Capacity boundary.** Model context, protocol values, memory, queues,
  storage, and available execution time are finite, and demand may exceed them.

### Assumptions

The contract is conditional on a small trusted base:

- **A1 — Local durability.** The host can provide atomic, durable commits for
  local state under process interruption or crash within one transaction
  domain.
- **A2 — Trusted mechanism.** The local mechanisms that validate transitions,
  serialize persistence, and guard external IO, together with selected
  adapters, uphold their stated contracts. Model, provider, tool, and ingress
  content remains untrusted data. A malicious owner, adapter, kernel, or host
  is outside this contract.
- **A3 — Owner control.** The owner controls the process identity,
  configuration, credential sources, and the principals and grants presented
  to Galatea. Their authenticity is an input to, not a result of, discovery.

Galatea adopts these design stances:

- **S1 — Continuity.** One agent has one immutable genesis and one gapless,
  linear semantic history, independent of process or model replacement.
- **S2 — Honest evidence.** Committed observations, claims, attempts, known
  refusals, and uncertainty stay distinguishable.
- **S3 — Semantic agency.** Within owner authority and mechanical limits, the
  model chooses what to say, call, remember, or leave unfinished. Galatea
  controls authority and mechanical order, not semantic approval or completion
  judgment.
- **S4 — Reachable omission.** A bounded model view may omit history only when
  it identifies the omitted source exactly and keeps that source reachable.
- **S5 — Ordered-effect safety.** An effectful tool invocation that may still be
  running is neither replayed nor overtaken.
- **S6 — Owner authority.** Every disclosure, spend, and external reach requires
  owner authority. Authority is limited to the selected source or capability;
  one grant never implies another.

These constraints imply the following contract, not one implementation:

1. F1 + S1 require genesis, durable semantic history, and a recurring host
   outside the model.
2. F1 + S2 make provider-neutral history authoritative. Provider-held session
   state cannot replace it; attempts remain operational evidence.
3. F2 + F3 + A1 + S2 require durable intent before non-atomic outward IO and
   explicit uncertainty afterward. Provider and effectful-tool dispatches
   record that intent as an attempt; S5 tracks quiescence separately from
   result knowledge.
4. F3 + A1 + S1 require one local linearization order for semantic admission.
   That sequence records admission, not causality between independent senders.
5. F1 + F4 + S4 require bounded, attributed projection and exact retrieval.
6. S6 + A3 require authority checks at every disclosure and external-reach
   boundary.
7. F4 requires finite envelopes and visible exhaustion at selected live IO
   boundaries. It does not require global quotas.
8. F2 + F3 + A1 require recovery from committed facts, stale-completion
   rejection, and delivery only after semantic commit.

## Layers

The preceding responsibilities map to three implementation layers:

1. **Core** owns the semantic algebra and pure `decide`, `due`, and
   `assemble` functions. It contains no IO, clock, provider, persistence, or
   tool implementation.
2. **Runtime** owns genesis, semantic and operational records, the recovery
   snapshot, the single-writer loop, attempts, delivery, and recovery in one
   transaction domain.
3. **App** owns configuration, ingress, provider and tool adapters, authority,
   process wiring, and derived state rebuilt from genesis and semantic history.

An optional management plane may own lifecycle, budgets, approvals, schedules,
and orchestration. Those concerns do not enter Core.

## Runtime Shape

```text
adapter-attributed input
  -> durable admission + Input
  -> assemble model view -> open attempt -> provider IO
       -> atomically accept Reply
       -> execute each tool call in order
            -> validate
            -> if external IO is required, open attempt before dispatch
            -> invoke -> atomically accept ToolResolved
                 may still run -> retain ordering barrier -> reconcile only
       -> call-free Reply -> no due work -> admit next input

model failure/interruption -> durable pause -> explicit input may continue
```

## Invariants

These seven safety obligations are the design contract. Types and tests own
record shapes; README owns status; subsystem notes own mechanics and limits.

### I1 — Semantic identity and admission

**Identity.** One agent is one immutable genesis plus one gapless, append-only
semantic history. Only the pure transition function admits events. Committed
events are never rewritten. Genesis must exist before semantic or
recovery-driving records are used.

**Admission.** Runtime serializes admission and identifies retries by validated
`(principal, inputId)` supplied by the ingress adapter plus payload digest. The
admission record and semantic `Input` commit atomically. Ingress may report
acceptance only after that commit. An exact retry reuses the existing fact;
conflicting reuse is refused.

Input is admitted only while no earlier semantic work is due, or explicitly
after a persisted model pause. It cannot overtake prior model or tool work.
Before the atomic commit, it is pending ingress, not accepted input.

Durable sequence records admission order. It does not claim causal order between
independent senders.

**No hidden history.** Standing material, tool catalogs, attempts, provider
artifacts, and projections are attributed inputs or operational evidence. They
never become hidden semantic events.

### I2 — Model dispatch

**Completion.** A due model step remains due until one `Reply` commits. At most
one reply advances a semantic frontier.

**Attempt.** Before provider IO, Runtime records a durable attempt bound to:

- the current semantic frontier,
- the exact frame digest and the hard response-admission capacity,
- the selected model, provider, credential principal, and authority,
- the offered tool catalog and its selected implementation and authority
  context.

A session-local projection preference is not a durable dispatch fact. It may
change which frame is assembled; the frame digest binds that result. The
recorded admission capacity is fixed before IO and bounds response and provider
artifact acceptance.

A response commits only against that still-open attempt and an unchanged
semantic frontier. Every other dispatch fact remains fixed by the attempt.

**Retry.** Redispatching the same due model step requires durable attempt
identity, stale-completion rejection, and visible repeated spend. Without them,
failure or interruption pauses the model step instead of redispatching.

**Acceptance.** Runtime accepts a provider response all-or-nothing. The `Reply`,
attempt closure, and optional provider artifact association commit atomically.
A response calling an unpresented tool contract is refused.

The credential principal is fixed by the recorded dispatch context. A provider
artifact is valid only for that same provider, model view, and credential
context.

### I3 — Ordered tool effects

**Order.** Every model-authored external action is a `ToolCall` from an accepted
reply. Calls in one reply are unconditional, non-transactional, and serial.
No later call or model step overtakes pending work. Provider invocation,
ingress, delivery, and cleanup are operational work, not fictional tool calls.

**Classification.** Trusted App code classifies each selected tool
implementation as immediate or effectful. An immediate handler opens no effect
attempt and changes at most rebuildable state. An effectful handler performs a
side-effect-free preflight. Before external IO, Runtime atomically validates the
recorded call, implementation identity, offered catalog, and authority, then
opens an attempt.

Trusted adapters must uphold these rules; type signatures alone cannot prove
adapter behavior.

**Evidence.**

- `Returned` proves that the adapter completed and supplied content.
- `Refused` proves that no effectful target was dispatched. Boundary
  validation, side-effect-free preflight, or an immediate handler may already
  have run.
- `Uncertain` records missing proof after an attempt opened.

No outcome proves returned content true.

**Quiescence.** The semantic outcome and the operational stop state are
independent. `MayStillRun` keeps a durable ordering barrier even after
`ToolResolved` commits. Only adapter-specific evidence establishes
`ProvenStopped`.

Reconciliation stays bound to the recorded implementation and authority
context. It never redispatches, substitutes an implementation, or invents
output. App-owned derived state changes only after the matching semantic
outcome commits and remains rebuildable from genesis and history.

### I4 — Bounded, attributable model views

Every model view contains:

- genesis,
- standing material supplied by App,
- the offered tool catalog,
- provenance and elision metadata,
- the newest complete semantic groups that fit the explicit deterministic
  budget.

Elision happens only between semantic groups. It records the exact omitted
sequence range and keeps that range available through attributed, bounded
retrieval.

Semantic admission is lossless-or-stop. Oversized content is first published
and verified as a typed, content-addressed blob. The semantic event then uses an
attributed preview and exact handle. Publication always precedes a durable
reference. If verification fails, or even the smallest honest representation
does not fit, nothing commits.

Provider rendering preserves accepted content, order, and attribution,
including empty turns. If a provider cannot represent accepted content, the
attempt fails instead of deleting it.

### I5 — Explicit authority

Selecting a role furnishes only the local inputs allowed by the
[documented role layout](docs/layout-and-config.md#boundaries). Choosing a
project or store location grants no provider disclosure, credential, process,
general filesystem, or remote reach. Provider authority and tool authority are
separate owner-selected domains. Configuration and discovery must not widen a
selected scope implicitly.

Configuration and discovery produce candidates only. App validates the offered
contract, selected implementation identity, and authority before catalog
publication and again immediately before external IO. Invalid or ambiguous
candidates are not published. If any of those facts differ from the accepted
dispatch context, the call is blocked.

Role-local inputs are bounded by the documented role layout. Any live
procedure-document source outside that layout requires an explicit absolute
path in owner configuration.

### I6 — Durable truth, recovery, and delivery

**Store.** The instance store is the only transaction domain for genesis,
semantic history, and operational facts. Exactly one cooperating writer
serializes changes, and every state-dependent commit is conditional on the
current semantic frontier. Creation commits complete schema and identity
atomically or remains safe to retry.

Immutable blobs may live beside the store. Runtime recovery snapshots and
App-owned derived state are rebuildable projections; they have no independent
authority.

**Recovery.** Recovery validates the recorded semantic frontier and operational
references before work. Repairs are fenced by store identity and semantic
frontier. Recovery never redispatches an open operation: model attempts become
interrupted; unresolved effects remain reconcile-only.

**Delivery.** Reply delivery begins only after semantic commit. Delivery is
at-least-once and uses semantic sequence as its deduplication key.

### I7 — Visible finite work

Every supported live operation whose input, output, wait, or retained working
set can grow without bound has an explicit finite envelope. These envelopes
cover at least:

- model-view projection and other traversal of growing derived state,
- each ingress item and ingress queue,
- each complete protocol value,
- each bounded interaction with a provider, tool, or continuing process,
- due work advanced in one loop pass.

A complete protocol value fails as a whole on overflow or invalid encoding.
Bounded queues apply backpressure instead of accumulating without limit. A
bounded result is insufficient if producing it first materializes an unbounded
source.

Exhaustion appears as backpressure, refusal, failure, a retained barrier, or a
pause. Due semantic work stays due. These controls provide mechanical safety,
not semantic approval or total spend, store-growth, or process quotas. A process
may intentionally continue beyond one bounded interaction only under explicit
process authority; its lifetime is not misrepresented as the call deadline.

## Progress Contract

Safety does not imply task completion. While the instance store and selected
adapters remain available and no retained effect barrier applies, the loop must
either advance due work or expose a refusal, failure, pause, or exhaustion of a
finite work bound. It must not silently abandon accepted semantic work.

This contract promises visible disposition, not fair external scheduling,
successful tools, a correct answer, or Runtime judgment that a task is
complete.

## Trust Boundaries

Owner authority constrains what Galatea may disclose or invoke; it is not an OS
confinement boundary. Selected adapters remain part of the trusted mechanism
(A2) and execute within whatever isolation their mechanism actually provides.
See [SECURITY.md](SECURITY.md), [docs/sandbox.md](docs/sandbox.md), and
[docs/layout-and-config.md](docs/layout-and-config.md) for current mechanisms
and enforcement limits.

## Non-Goals and Honest Limits

Galatea does not promise:

- truth of model prose, verified tool claims, or access to model internals;
- exactly-once external effects, automatic compensation, or blind retry;
- perfect model recall merely because history remains reachable;
- semantic approval, hidden summaries, runtime persona, or completion judgment;
- shared writable history, transparent fork merging, active-active failover,
  workflows, supervisors, agendas, mailboxes, or implicit parallelism;
- rollback of a world that has already observed effects;
- protection from a malicious provider, tool adapter, kernel, owner, or
  compromised host;
- infinite capacity or global quotas for total spend, store growth,
  children, or processes.

Deferred boundary work is tracked in
[README.md § Current Status](README.md#current-status). Items listed there do not
extend this contract.
