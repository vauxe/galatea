# Architecture

This is Galatea's design contract: why the substrate exists, what it guarantees,
and which boundaries implementations must preserve. Exact code shape belongs in
types and tests. Commands are in [README.md](README.md); contributor workflow is
in [AGENTS.md](AGENTS.md); subsystem contracts are under [docs/](docs/README.md).

## Summary

Galatea turns repeated calls to a stateless model into one continuous agent. The
agent is immutable genesis plus a provider-neutral semantic history. One
transactional authority store keeps that history distinct from operational
evidence such as attempts, authority revisions, delivery, and provider
artifacts. A pure core projects bounded model views and emits only `CallTool`;
boundary adapters validate external data and report effects honestly.

It is not a workflow engine, supervisor, shared multi-agent memory, or hidden
semantic judge. Those may compose outside the substrate.

## Terminology

| term | meaning |
|---|---|
| model | A provider-backed, stateless, probabilistic call over bounded context. |
| semantic history | Append-only `Input`, `Reply`, and `ToolResolved` events defining agent experience. |
| operational record | Durable runtime evidence that is not agent experience: attempts, authority, delivery, lifecycle, and provider artifacts. |
| authority store | One transaction domain containing genesis, semantic history, operational records, and their atomic links. |
| loop | The single writer that folds events, opens attempts, records outcomes, and repeats when due. |
| message | A model-facing projection of semantic history, never authoritative state. |
| command | A pure-core dispatch request. The only command is `CallTool`; calling the model is cadence. |
| tool access | Owner-granted, mechanically enforceable external tool reach. |
| provider authority | Owner permission to disclose a frame to a provider and incur its cost. |
| provider artifact | Provider-private continuation data bound to one exact model-view lineage, outside semantic replies. |
| product tool | Useful vocabulary such as memory, status, discovery, wake, skill, or spawn; not Semantic Core. |
| management plane | Optional owner lifecycle, budgets, approvals, scheduling, and orchestration around required authority gates. |

## Design Premises

Facts, not project choices:

- **F1 Model:** a model call has no durable internal state, finite context,
  probabilistic output, and no inspectable truth channel. Generated reasoning is
  content, not evidence of an internal causal process.
- **F2 World:** external actions are fallible, concurrent, and often
  irreversible. Local storage and arbitrary external effects share no universal
  transaction.
- **F3 Host:** the process may die between any two instructions. Durable atomic
  commit is available; storage is finite but growable.
- **F4 Ownership:** hardware, credentials, provider access, and every external
  capability belong to the owner.

Galatea's chosen stances:

- **S1 Continuity:** one agent is one immutable genesis plus one gapless linear
  semantic history, surviving process and model replacement.
- **S2 Witness:** provenance is preserved; claims are not promoted to truth;
  failure is not success; ambiguity remains explicit.
- **S3 Sovereignty:** within owner authority and mechanical limits, semantic
  choices—what to say, do, remember, or leave unfinished—belong to the model.
  Runtime policy cannot impersonate that choice.

## Minimal Derivation

1. F1 + S1 require genesis, durable history, and a recurrent host outside the
   model.
2. Model replacement + S2 require provider-neutral semantic history rather than
   provider sessions as authority.
3. F3 requires a deterministic fold, one writer, and durable operational
   evidence around every non-atomic action.
4. F2 + S2 require three effect outcomes: completed (`Returned`), definitely not
   started (`Refused`), and possibly effected without an honest result
   (`Uncertain`). Exactly-once cannot be promised generally.
5. Concurrent, retrying input requires stable `InputId`; in-flight model calls
   require each reply to record the exact semantic frontier it observed. Append
   order alone is not causal visibility.
6. F1 + S3 make `CallTool` the only command. Speaking is reply content; model
   invocation is derived cadence; provider-private data is not semantic content.
7. Finite context requires a bounded attributed projection, explicit elision,
   content handles, and exact `recall`; hidden summarization is unnecessary.
8. F2 + F3 require an attempt to open durably before external IO. An open attempt
   reconciles or becomes `Uncertain`; it is never blindly replayed.
9. F4 requires owner authority at both tool and model-provider boundaries.
10. Workflow, supervision, durable agendas, shared writable memory, critics, and
    persona machinery are not forced by these premises and stay outside.

## Invariants

- The agent is genesis plus semantic history; operational records never
  masquerade as model- or world-authored experience.
- Semantic history is append-only. Corrections add evidence; they do not erase
  it.
- One store has one exclusive writer. Expected-head checks and storage
  constraints reject stale or conflicting commits.
- Inputs commit idempotently by `(principal, inputId)`. Conflicting reuse is
  refused.
- Replies record their actual observation frontier, frame digest, model, and
  catalog revision.
- `decide`, `due`, and `assemble` are pure and total. IO, time, persistence,
  providers, and tools remain in the shell.
- `CallTool` is the only command. Calls in one reply form an ordered,
  unconditional, non-transactional batch and execute one at a time.
- `Returned` means the bound adapter completed and supplied content, not that
  the content is true or the business goal succeeded.
- `Refused` requires proof that the target effect did not start. Once an attempt
  opens, missing proof is `Uncertain`.
- Model and effect attempts open under current owner authority before external
  IO. Revocation blocks unopened attempts; it cannot retract admitted effects.
- Model response validation is all-or-nothing. Only an accepted, committed reply
  becomes agent history.
- The standing frame never silently trims mandatory material. Omitted history is
  marked and exactly reachable through built-in bounded `recall`.
- Committed replies are externally delivered idempotently. Pre-commit streams,
  if shown, are explicitly provisional.
- Runtime code contains no persona, semantic approver, critic, hidden summary,
  completion judge, default heartbeat, step cap, or anti-repeat rule.

## Runtime Shape

```text
authenticated input
  -> idempotently commit Input
  -> due: assemble at semantic frontier -> open model attempt -> call model
  -> validate whole response -> atomically commit Reply + close attempt
  -> each call: authorize -> open effect attempt -> external IO -> ToolResolved
  -> all calls terminal -> due again; no calls and no unseen input -> rest
```

## Required Boundaries And Optional Management

1. **Semantic Core:** `Event`, `State`, `decide`, `due`, and `assemble`. It knows
   no SQLite, provider, shell, sandbox, scheduler, or approval mechanism.
2. **Authority Runtime:** genesis, semantic history, operational records,
   attempts, snapshots, writer exclusion, delivery, and recovery in one
   transaction domain. It orders facts without interpreting intent.
3. **Boundary Adapters:** authenticated ingress, model providers, tools, MCP,
   filesystem, process confinement, and committed output. They validate
   external data and enforce owner authority.

The first three are required. An optional **management plane** may change
authority and add lifecycle, budgets, approvals, durable tasks, scheduling,
mailboxes, or observability. It may stop, pause, or refuse work; it cannot rewrite
model decisions.

## Core Algebra

The types below are conceptual contracts. Implementation types are authoritative
for exact field representation.

```fsharp
type SemanticSeq = SemanticSeq of int64
type InputId = InputId of string
type Principal = Principal of string
type ToolCallId = ToolCallId of SemanticSeq * int

type ContentPart =
    | Text of string
    | Image of BlobRef

type TurnRef =
    { basedOn: SemanticSeq
      frameDigest: Digest
      model: ModelIdentity
      catalogRevision: Revision }

type ToolContractRef =
    { name: ToolName
      contractDigest: Digest }

[<RequireQualifiedAccess>]
type ReplyPart =
    | ReplyContent of ContentPart
    | ToolCall of ToolCallId * ToolContractRef * Args

type Refusal = Refusal of code:string * detail:string

type EffectStage = AttemptOpened | Dispatched | ResponseReceived | Cleanup

type Uncertainty =
    { stage: EffectStage
      code: string
      detail: string
      evidence: BlobRef option }

type ToolOutcome =
    | Returned of ContentPart list
    | Refused of Refusal
    | Uncertain of Uncertainty

type Event =
    | Input of InputId * Principal * ContentPart list
    | Reply of TurnRef * ReplyPart list
    | ToolResolved of ToolCallId * ToolOutcome

type Command =
    | CallTool of ToolCallId * ToolContractRef * Args

val decide : State -> Event -> State * Command option
val due : State -> bool

type Assembly = Fit of Prompt | Overflow of FrameOverflow
val assemble : Budget -> Genesis -> ToolCatalogView -> Event list -> Assembly
```

Provenance follows event constructors: ordinary input and returned content cannot
become tool calls or protocol parts. `Principal` comes from trusted ingress, not
asserted text. The append boundary rejects duplicate/conflicting inputs, orphan
or duplicate tool outcomes, conflicting replies, and calls absent from the
recorded catalog view. Corrupt persisted history fails stop.

`ToolCallId(s, k)` is the k-th call of the reply at semantic sequence `s`.
`TurnRef.basedOn` is the frontier actually assembled, not the head when the reply
later commits. Input arriving during a model attempt therefore remains unseen
and keeps another model step due.

## Cadence

The scheduler gives unresolved calls priority over another model invocation:

1. Reconcile any open effect attempt; never invoke it again.
2. Otherwise execute the next accepted, unresolved call in reply order.
3. When every call in that reply is terminal, the model is due.
4. With no unresolved call, input newer than the latest reply's `basedOn`
   frontier makes the model due.
5. Otherwise a call-free reply rests.

An earlier `Refused` or `Uncertain` does not let the runtime cancel later calls
from the same batch. Models express dependencies by waiting for results before
issuing another call. Parallel effect execution would change world ordering and
requires a future explicit protocol, not a deployment switch.

A failed model attempt creates no semantic event and does not settle `due`.
Backoff, budget, or pause controls retry of the still-owed step.

## Operational Records And Recovery

Operational records share the authority store with semantic history but never
project as agent experience. They cover model/effect attempts, authority and
catalog revisions, delivery, product timers/sessions, snapshots, and provider
artifacts.

```text
Effect: NoAttempt -> OpenAndInvoke -> Terminal
                            |
                            + crash -> ReconcileOnly -> Terminal

Model:  Due -> AttemptOpen -> ReplyAccepted
                      |
                      + failure -> Paused/Retryable
```

For effects, validation and immutable implementation binding precede attempt
opening. Authority validation and opening are one linearization transaction and
occur before DNS, authentication refresh, process start, or any other external
IO. An opened attempt may use trusted tool-specific reconciliation; bounded
inconclusive reconciliation terminates as `Uncertain`. A pre-open refusal has no
attempt to close.

For model calls, the attempt binds semantic frontier, frame digest, provider,
credential principal, disclosure authority, catalog revision, and budget. Reply
acceptance, attempt closure, and provider-artifact binding commit atomically.

Likewise, `ToolResolved` and closure of an opened effect attempt commit
atomically. Input acknowledgement follows commit; identical retry returns the
original sequence, conflicting retry is refused. Open model attempts contain no
accepted decision: recovery records interruption and leaves semantic `due`
unchanged. Committed output uses a sequence-idempotent outbox or cursor read.

## Standing Frame And Memory

Every model call receives genesis, the presented tool-catalog view, mandatory
provenance/elision metadata, any configured pinned product memory, and the recent
semantic tail that fits. `FrameFit` rejects changes that would make mandatory
material unschedulable. Oversized variable content is stored whole behind a
content-addressed handle and receives a bounded deterministic projection;
otherwise `assemble` returns `Overflow` and the runtime pauses without inventing
history.

Exact, attributed, bounded `recall` is the only substrate memory requirement.
Curated memory, pinning, checkpoints, literal or semantic search, and transparent
memory files are product choices behind `CallTool`. Their contract is in
[docs/memory.md](docs/memory.md).

## Provider Dialects

Semantic history is provider-neutral; adapters render it to native APIs.

| neutral | OpenAI Chat | Anthropic Messages | OpenAI Responses |
|---|---|---|---|
| assistant text | assistant content | assistant text block | output text |
| tool call | `tool_calls[].function` | `tool_use` | function/tool call item |
| tool result | `role:"tool"` | `tool_result` in the next user message | function/tool output item |
| standing frame | system message | top-level `system` | instructions/input prefix |

View-time repair is deterministic and attributed. Semantic content is never
silently dropped; if it cannot be represented honestly, the model attempt fails
operationally and `due` remains.

Provider-private continuation artifacts are content-addressed and bind to reply
sequence, semantic frontier, frame digest, catalog/authority revisions, dialect,
endpoint, model, and credential principal. They replay only for the same lineage,
remain outside `Reply`, and are never semantic authority. OpenAI Responses uses
`store:false`. Provider authentication and configuration are specified in
[docs/layout-and-config.md](docs/layout-and-config.md).

## Tool Access

All acts other than speaking are tools behind `CallTool`. `ToolAccess` grants
mechanically enforceable external reach for configured filesystem, process, and
MCP tools; it does not authorize model-provider disclosure. Exact `recall` is
built in and cannot be hidden by external tool policy.

Memory, status, discovery, wake, skill, and spawn are useful product tools, not
Semantic Core. Spawn creates a separate child history and remains delegation,
not a shared task graph. Their availability or quotas do not create new command
types.

Current configuration mechanics are in
[docs/layout-and-config.md](docs/layout-and-config.md); process confinement is in
[docs/sandbox.md](docs/sandbox.md). Until that sandbox exists, unconfined `run`
and MCP are owner-trusted process reach.

## Persistence And Recovery

The authority store is one durable transaction domain. Semantic history is
append-only; operational records preserve the evidence needed to recover it.
SQLite is authoritative. Files outside it are content-addressed blobs or
rebuildable projections; concrete layout is in
[docs/layout-and-config.md](docs/layout-and-config.md).

Recovery folds a semantic snapshot and tail, then consults operational attempts.
A call with no opened attempt may execute after current binding and authority
checks. An open effect is reconcile-only. A terminal call never executes again.
An open model attempt has no accepted reply and leaves `due` unchanged.

One process owns the store lock. Genesis, semantic append, attempts, outcomes,
delivery, snapshot watermarks, and product wake/session state commit without
contradictory durable combinations. Projection failure is surfaced and repaired
from SQLite; it never overrides authority.

Point-in-time rollback means cloning genesis and a semantic prefix into a new
store, including referenced blobs. It never erases old history or undoes world
effects.

## Non-Goals And Honest Limits

Galatea does not promise:

- true model prose, verified tool claims, or access to model internals;
- exactly-once external effects, automatic compensation, or blind retry of
  uncertainty;
- perfect recall by the model merely because history remains reachable;
- semantic approval, completion judgment, hidden summaries, or runtime persona;
- shared writable history, generic workflows, supervisors, agendas, mailboxes,
  or implicit parallelism;
- immediate revocation of already admitted effects;
- protection from a malicious provider, tool adapter, kernel, owner, or
  compromised host;
- infinite capacity. The rule is lossless-or-stop, never silent eviction.

Provider/model drift, transport identity, OS confinement, bit-rot detection,
back-pressure, and durable timers remain explicit boundary concerns rather than
claims of the Semantic Core.
