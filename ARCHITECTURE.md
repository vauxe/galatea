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

## Terminology

| term | meaning |
|---|---|
| model | A provider-backed, stateless, probabilistic call over bounded context. |
| semantic history | Append-only `Input`, `Reply`, and `ToolResolved` events defining agent experience. |
| operational record | Authority-only durable runtime evidence: attempts, authority, delivery, lifecycle, and provider artifacts. |
| authority store | One transaction domain containing genesis, semantic history, operational records, and their atomic links. |
| loop | The single writer that folds events, opens attempts, records outcomes, and repeats when due. |
| message | A model-facing projection derived from semantic history. |
| command | A pure-core dispatch request; the command algebra consists of `CallTool`, while model invocation is cadence. |
| tool access | Owner-selected external reach whose enforcement strength is explicit in its adapter. |
| provider authority | Owner permission to disclose a frame to a provider and incur its cost. |
| provider artifact | Operational continuation data bound to one exact provider/model-view lineage. |
| built-in tool | App-owned tool present independently of external tool configuration, such as memory, status, discovery, wake, skill, or spawn. |
| management plane | Optional owner lifecycle, budgets, approvals, scheduling, and orchestration around required authority gates. |

## Design Premises

External facts:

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
- **S2 Witness:** provenance and epistemic status remain explicit: claims remain
  claims, failures remain failures, and ambiguity remains visible.
- **S3 Sovereignty:** within owner authority and mechanical limits, semantic
  choices—what to say, do, remember, or leave unfinished—belong to the model.
  Runtime policy governs authority and timing around those choices.

## Minimal Derivation

1. F1 + S1 require genesis, durable history, and a recurrent host outside the
   model.
2. Model replacement + S2 place semantic authority in provider-neutral history;
   provider sessions supply operational continuation only.
3. F3 requires a deterministic fold, one writer, and durable operational
   evidence around every non-atomic action.
4. F2 + S2 require three effect outcomes: completed (`Returned`), definitely not
   started (`Refused`), and possibly effected without an honest result
   (`Uncertain`).
5. Concurrent, retrying input requires stable `InputId`; in-flight model calls
   require each reply to record the exact semantic frontier it observed. Append
   order alone is not causal visibility.
6. F1 + S3 require one command form: `CallTool`. Speaking is reply content,
   model invocation is derived cadence, and provider-private data is operational.
7. Finite context requires a bounded attributed projection, explicit elision,
   content handles, and exact `recall`.
8. F2 + F3 require an attempt to open durably before external IO. An open attempt
   reaches a terminal result through reconciliation or `Uncertain`.
9. F4 requires owner authority at both tool and model-provider boundaries.
10. Workflow, supervision, durable agendas, shared writable memory, critics, and
    persona belong to optional application or management layers.

## Invariants

- Agent experience consists exactly of genesis plus semantic history.
  Operational records remain authority-store evidence.
- Semantic history is append-only. Corrections add evidence while earlier events
  remain intact.
- One store has one exclusive writer. Expected-head checks and storage
  constraints reject stale or conflicting commits.
- Inputs commit idempotently by `(principal, inputId)` and the digest of the raw
  authenticated payload. Context-dependent admission may replace that payload
  with a lossless bounded view, but never changes retry identity. Conflicting
  reuse is refused before another model cadence.
- Replies record their actual observation frontier, frame digest, model, and
  catalog revision.
- `decide`, `due`, and `assemble` are pure and total. IO, time, persistence,
  providers, and tools remain in the shell.
- Calls in one reply form an ordered, unconditional, non-transactional batch and
  execute one at a time.
- `Returned` records adapter completion and supplied content. Truth and business
  success require their own evidence.
- `Refused` requires proof that the target effect did not start. Once an attempt
  opens, missing proof is `Uncertain`.
- Model and effect attempts open under current owner authority before external
  IO. Revocation applies to unopened attempts; opened attempts retain their
  admitted authority.
- Model response validation is all-or-nothing. Only an accepted, committed reply
  becomes agent history.
- The standing frame includes all mandatory material. Omitted history carries an
  explicit marker and remains exactly reachable through built-in bounded
  `recall`.
- Reply delivery starts only after semantic commit. Every delivery carries its
  stable semantic sequence; a crash may redeliver it, so consumers deduplicate
  by that sequence. Default stdout emits committed replies as unambiguous JSONL.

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

1. **Semantic Core:** `Event`, `State`, `decide`, `due`, and `assemble`; pure
   values and functions define semantic state and derived commands.
2. **Authority Runtime:** genesis, semantic history, operational records,
   attempts, snapshots, writer exclusion, delivery, and recovery in one
   transaction domain; it records and orders facts.
3. **Boundary Adapters:** authenticated ingress, model providers, tools, MCP,
   filesystem, process confinement, and committed output. They validate
   external data and enforce owner authority.

The first three are required. An optional **management plane** owns lifecycle,
budgets, approvals, durable tasks, scheduling, mailboxes, observability, and
authority changes. Its controls can stop, pause, or refuse work while semantic
decisions remain model-authored.

## Core Algebra

The types below define domain vocabulary and relationships. Implementation types
and tests remain authoritative for concrete field representation and
serialization. `Id` denotes stable identity, `Ref` a content-addressed reference,
`Basis` the recorded context behind a reply, and `Outcome` a terminal tool
result. Authority and catalog revisions are different types and cannot be
substituted for one another.

```fsharp
type SemanticSeq = SemanticSeq of int64
type InputId = InputId of string
type Principal = Principal of string
type ToolArgs = ToolArgs of string
type ToolCallId = ToolCallId of SemanticSeq * int

type ContentPart =
    | Text of string
    | Image of BlobRef

type ReplyBasis =
    { basedOn: SemanticSeq
      frameDigest: Digest
      model: ModelIdentity
      catalogRevision: CatalogRevision }

type ToolContractRef =
    { name: ToolName
      contractDigest: Digest }

[<RequireQualifiedAccess>]
type ReplyPart =
    | Content of ContentPart
    | ToolCall of ToolCallId * ToolContractRef * ToolArgs

type ToolRefusal = { code: string; detail: string }

type EffectAttemptStage = AttemptOpened | Dispatched | ResponseReceived | Cleanup

type EffectUncertainty =
    { stage: EffectAttemptStage
      code: string
      detail: string
      evidence: BlobRef option }

type ToolOutcome =
    | Returned of ContentPart list
    | Refused of ToolRefusal
    | Uncertain of EffectUncertainty

type Event =
    | Input of InputId * Principal * ContentPart list
    | Reply of ReplyBasis * ReplyPart list
    | ToolResolved of ToolCallId * ToolOutcome

type Command =
    | CallTool of ToolCallId * ToolContractRef * ToolArgs

val decide : State -> Event -> State * Command option
val due : State -> bool

type FrameBudget = { chars: int }
type Assembly = Fit of Prompt | Overflow of FrameOverflow
val assemble : FrameBudget -> Genesis -> ToolCatalogView -> Event list -> Assembly
```

Event constructors enforce provenance: input and returned content remain content,
while tool calls and protocol parts require their dedicated constructors.
Trusted ingress supplies `Principal`. The append boundary rejects
duplicate/conflicting inputs, orphan or duplicate tool outcomes, conflicting
replies, and calls absent from the recorded catalog view. Corrupt persisted
history fails stop.

`ToolCallId(s, k)` is the k-th call of the reply at semantic sequence `s`.
`ReplyBasis.basedOn` is the frontier actually assembled, not the head when the
reply later commits. Input arriving during a model attempt therefore remains
unseen and keeps another model step due.

## Cadence

The scheduler gives unresolved calls priority over another model invocation:

1. Reconcile any open effect attempt to a terminal outcome without invoking the
   target again.
2. Otherwise execute the next accepted, unresolved call in reply order.
3. When every call in that reply is terminal, the model is due.
4. With no unresolved call, input newer than the latest reply's `basedOn`
   frontier makes the model due.
5. Otherwise a call-free reply rests.

Every call in the batch reaches a terminal outcome in order, including calls
after `Refused` or `Uncertain`. Models express dependencies by waiting for
results before issuing another call. Parallel effect execution would change
world ordering and therefore requires an explicit protocol.

Only a committed reply settles `due`. A failed model attempt remains operational
evidence; backoff, budget, or pause controls retry of the still-owed step.

## Operational Records And Recovery

Operational records share the authority store with semantic history and remain
an authority-only recovery layer. They cover model/effect attempts, authority
and catalog revisions, delivery, wake timers, snapshots, and provider
artifacts.

```text
Effect: NoAttempt -> OpenAndInvoke -> Terminal
                            |
                            + crash -> ReconcileOnly -> Terminal

Model:  Due -> AttemptOpen -> ReplyAccepted
                      |
                      + failure -> Paused/Retryable
```

For effects, activating a catalog atomically records exactly one concrete
adapter/configuration binding for each public contract. Validation against that
immutable binding precedes attempt opening. Authority validation and opening
are one linearization transaction and occur before DNS, authentication refresh,
process start, or any other external IO. An opened attempt may use trusted
tool-specific reconciliation; bounded inconclusive reconciliation terminates as
`Uncertain`. Pre-open refusal records the refusal directly.

For model calls, the attempt binds semantic frontier, frame digest, provider,
credential principal, disclosure authority, catalog revision, and budget. Reply
acceptance, attempt closure, and provider-artifact binding commit atomically.

Likewise, `ToolResolved` and closure of an opened effect attempt commit
atomically. Curated-memory edits are intent until a matching successful
`ToolResolved` commits; the current memory view and its file projection advance
from that event and its exact commit timestamp. An identical raw-payload retry
reuses the existing semantic fact without creating model cadence, while
conflicting reuse is refused. Open model attempts contain no accepted decision:
recovery records interruption and leaves semantic `due` unchanged. Committed
output is a durable cursor: delivery is at least once and the semantic sequence
is its deduplication key.

## Standing Frame And Memory

Every model call receives genesis, the presented tool-catalog view, mandatory
provenance/elision metadata, any configured pinned curated memory, and the recent
semantic tail that fits. `FrameFit` rejects changes that would make mandatory
material unschedulable. Before any variable-sized semantic event commits, the
loop tests the actual candidate frame. If necessary, it stores full content in a
typed content-addressed blob and admits the largest preview that really fits. A
structured content list becomes one composite blob and one handle, so its
minimal representation has a fixed upper bound independent of the original part
count. A mixed model response keeps calls in place and replaces each contiguous
text run with a marker backed by one exact ordered-response blob.
Admission uses the actual candidate frame rather than a guessed per-message
threshold. If even the minimal lossless view cannot fit, the operation stops.

Blob addresses bind media type and bytes; references also carry the derived byte
length. Assembly charges a conservative size-derived image cost. Memory
admission and provider rendering resolve the complete reference through the
verified store. Missing, corrupt, relabeled, or resized references stop instead
of changing the committed frame behind its digest.

A successful curated-memory result changes the next standing frame. Before that
`ToolResolved` commits, outcome admission therefore tests the complete candidate
group against the prospective pinned frame, including every remaining result
reservation. A derived edit that cannot close is refused and never becomes
current memory.

Exact, attributed, bounded `recall` is the only substrate memory requirement.
Curated memory, pinning, checkpoints, literal or semantic search, and transparent
memory files are application policy behind `CallTool`. Their contract is in
[docs/memory.md](docs/memory.md).

## Provider Dialects

Semantic history is provider-neutral; adapters render it to native APIs. The
provider boundary returns one ordered sequence of text and tool-call parts;
validation preserves the dialect's logical order. Dialects with ordered sibling
items preserve authored interleaving. OpenAI Chat defines assistant `content`
and `tool_calls` as separate fields, so its logical order is content followed by
calls; SSE chunk arrival does not create a stronger semantic order.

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
endpoint, model, and credential principal. They replay only for the same lineage
and remain operational data outside `Reply`; semantic authority stays with the
committed reply. OpenAI Responses uses `store:false`. Provider authentication
and configuration are specified in
[docs/layout-and-config.md](docs/layout-and-config.md).

## Tool Access

All acts other than speaking are tools behind `CallTool`. Tool reach and
model-provider disclosure are separate owner authorities.
The current build exposes only unconfined `run` and owner-trusted MCP adapters.
It exposes no path-string `fs_*` capability: bounded filesystem reach waits for
an OS-backed boundary that can actually enforce it. Exact `recall` is built in
and cannot be hidden by external tool policy.

The App layer owns memory, status, discovery, wake, skill, and spawn. Spawn
creates a separate child history for delegation. Availability and quotas vary
without changing the command algebra.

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
A call enters execution after current binding and authority checks open its
attempt. Recovery reconciles open effects, preserves terminal calls, and keeps
`due` unchanged for interrupted model attempts without an accepted reply.

One process owns the store lock. Genesis, semantic append, attempts, outcomes,
delivery, snapshot watermarks, and wake state commit without
contradictory durable combinations. Process sessions remain ephemeral.
Projection failure is surfaced and repaired from SQLite, which remains
authoritative.

Point-in-time rollback clones genesis and a semantic prefix, including referenced
blobs, into a new store. The source history and prior world effects remain.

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

Provider/model drift, transport identity, OS confinement, proactive bit-rot scrubbing,
back-pressure, and durable timers remain explicit boundary concerns rather than
claims of the Semantic Core.
