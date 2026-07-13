# Architecture

This is Galatea's design contract: why the substrate exists, what it guarantees,
and which boundaries implementations must preserve. Exact code shape belongs in
types and tests. Commands are in [README.md](README.md); contributor workflow is
in [AGENTS.md](AGENTS.md); subsystem contracts are under [docs/](docs/README.md).
This document describes the target contract. [README.md](README.md#current-status)
is the source of truth for current implementation status.

## Summary

Galatea turns repeated calls to a stateless model into one continuous agent. The
agent is immutable genesis plus a provider-neutral semantic history. One
transactional instance store keeps that history distinct from operational
evidence such as attempts, authority revisions, delivery, and provider
artifacts. A pure core projects bounded model views and emits only `CallTool`;
boundary adapters validate external data and report effects honestly.

## Terminology

| term | meaning |
|---|---|
| model | A provider-backed, stateless, probabilistic call over bounded context. |
| semantic history | Append-only `Input`, `Reply`, and `ToolResolved` events defining agent experience. |
| operational record | Durable runtime evidence outside agent experience: attempts, owner authority, delivery, lifecycle, and provider artifacts. |
| instance store | One transaction domain containing one agent's genesis, semantic history, operational records, and their atomic links. |
| instance identity | Stable `InstanceId` recorded at genesis; same-identity writable continuation requires exclusive relocation, not copying. |
| owner authority | Revocable permission to disclose data, spend resources, or reach an external capability. |
| logical step | One still-owed model invocation, tool call, or adapter transition; it may have several fenced physical attempts. |
| attempt generation | Monotonic identity of one physical try within a logical step; a newer generation fences older responses. |
| quiescence | Operational proof that this adapter invocation cannot dispatch again or produce another observation: `ProvenStopped`, otherwise `MayStillRun`. Autonomous consequences already accepted by the target remain world state. |
| loop | The single writer that folds events, opens attempts, records outcomes, and repeats when due. |
| message | A model-facing projection derived from semantic history. |
| command | A model-authored dispatch request; the command algebra consists of `CallTool`, while model invocation is cadence. |
| tool access | Owner-selected external reach whose enforcement strength is explicit in its adapter. |
| provider authority | Owner permission to disclose a frame to a provider and incur its cost. |
| provider artifact | Operational continuation data bound to one exact provider/model-view lineage. |
| adapter activation | Owner-driven operational work that makes one external adapter ready and publishes its tool bindings. |
| resource generation | One activation-scoped external resource and its lease; catalog bindings name the generation they execute against. |
| built-in tool | App-owned tool present independently of external tool configuration, currently memory, status, discovery, wake, skill, and spawn. |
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

## Derivation

The premises force these consequences:

1. F1 + S1 require genesis, durable history, and a recurrent host outside the
   model.
2. Model replacement + S2 place semantic authority in provider-neutral history;
   provider sessions can supply operational continuation only.
3. F2 + F3 require durable evidence around every non-atomic external action, a
   terminal semantic representation for ambiguity, and a separate proof of
   whether the target may still act.
4. F2 + S1 require an explicit ordering rule for concurrent ingress. The
   minimal rule is one serialized semantic-admission boundary, making append
   order causal order.
5. Finite context requires a bounded attributed projection whose omitted source
   remains exactly reachable.
6. F4 requires owner authority at every disclosure, spend, and external-reach
   boundary.

Galatea chooses the following minimal mechanisms. They are engineering choices,
not the only logically possible implementations of those consequences.

| need | chosen mechanism |
|---|---|
| continuous identity | immutable genesis plus gapless semantic history |
| deterministic evolution | pure `decide`, `due`, and `assemble` |
| concurrent ingress | stable `InputId` plus operational queueing while a semantic step is open |
| model-authored external action | one command, `CallTool` |
| honest external effects | attempt-before-IO and `Returned | Refused | Uncertain` |
| serial world ordering | an operational quiescence barrier independent of semantic outcome |
| owner-driven external lifecycle | operational adapter activation before catalog publication |
| finite model input | closed semantic groups, explicit elision, content handles, and exact `recall` |
| crash consistency | one single-writer instance store plus content-addressed blobs |
| optional product policy | App-owned tools and an optional management plane outside Core |

## Invariants

- Agent experience consists exactly of genesis plus semantic history.
  Operational records remain instance-store evidence.
- Semantic history is append-only. Corrections add evidence while earlier events
  remain intact.
- One instance store has one cooperating writer. Expected-head checks and
  storage constraints reject stale or conflicting commits. Strong integrity
  against same-identity unconfined code begins only at an OS confinement
  boundary.
- Inputs commit idempotently by `(principal, inputId)` and the digest of the raw
  authenticated payload. Context-dependent admission may replace that payload
  with a lossless bounded view, but never changes retry identity. Conflicting
  reuse is refused before another model cadence. The admission witness and the
  semantic `Input` commit atomically.
- Authenticated ingress may arrive concurrently, but semantic admission is
  serialized. From model-attempt opening through its reply/tool continuation,
  later ingress waits outside semantic history. Admission resumes only when the
  loop rests or enters an operational model pause; input admitted after a pause
  is an explicit continuation.
- Replies record the exact semantic head they observed, plus frame digest,
  model, and catalog revision. A reply commits only while that head is still
  current, so semantic append order is also causal order.
- `decide`, `due`, and `assemble` are pure and total. IO, time, persistence,
  providers, and tools remain in the shell.
- Every model-authored external act is `CallTool`. Owner-driven activation,
  provider invocation, ingress, delivery, and cleanup are operational lifecycle
  work and require appropriate durable authority and evidence. Every actual
  external dispatch opens an attempt before IO; ingress admission and durable
  delivery cursors do not pretend to be effects they are not.
- Calls in one reply form an ordered, unconditional, non-transactional batch and
  execute one at a time.
- `Returned` records adapter completion and supplied content. Truth and business
  success require their own evidence.
- `Refused` requires proof that the target effect did not start. Once an attempt
  opens, missing proof is `Uncertain`.
- A terminal `ToolOutcome` closes the semantic call. It does not by itself prove
  target quiescence. `Uncertain` with `MayStillRun` retains an operational
  barrier, so later ordered calls and model cadence cannot overtake a target
  that may still affect the world.
- Every physical provider dispatch, tool effect, and effectful adapter activation
  opens as a new generation under current owner authority before external IO.
  Revocation applies to unopened attempts; opened attempts retain their admitted
  authority, while their responses remain subject to generation fencing.
- Model response validation is all-or-nothing. Only an accepted, committed reply
  becomes agent history.
- The standing frame includes all mandatory material. Omitted history carries an
  exact semantic cut and remains reachable through bounded `recall` at the same
  snapshot.
- A semantic event may reference a blob only after the typed content-addressed
  blob is durably published and verified.
- Reply delivery starts only after semantic commit. Every delivery carries its
  stable semantic sequence; a crash may redeliver it, so consumers deduplicate
  by that sequence. Default stdout emits committed replies as unambiguous JSONL.

## Runtime Shape

```text
authenticated input
  -> wait until no model/reply/tool step owns semantic admission
  -> atomically commit InputAdmission + Input
  -> due: assemble current head -> open model attempt generation -> call model
       success -> validate whole response -> atomically commit Reply + close attempt
         -> each call: authorize -> replay-safe invoke, or open effect attempt -> external IO
              -> ToolResolved; retain a barrier independently when target may still run
         -> all calls terminal and barriers clear -> due again without admitting ingress
         -> call-free reply -> rest -> admit queued ingress
       failure/interruption -> preserve due -> persist operational pause
         -> admit queued ingress only as explicit continuation

owner config
  -> open resource generation -> initialize/discover/reconcile
  -> publish binding at an effect-closed catalog boundary, or keep unavailable
  -> de-publish binding before drain/cleanup
```

## Required Boundaries And Optional Management

1. **Semantic Core:** `Event`, `State`, `decide`, `due`, and `assemble`; pure
   values and functions define semantic state and derived commands.
2. **Instance Runtime:** genesis, semantic history, operational records,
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

The conceptual types below show only load-bearing domain relationships;
implementation types and tests define concrete fields and serialization.
Opaque names such as `Digest` and `BlobRef` deliberately omit
representation. Authority and catalog revisions are different types and cannot
be substituted for one another.

```fsharp
type SemanticSeq = SemanticSeq of int64
type Principal = Principal of string
type ToolArgs = ToolArgs of string
type ToolCallId = ToolCallId of SemanticSeq * int

type ContentRef =
    { blob: BlobRef
      preview: string }

type ContentPart =
    | Text of string
    | Image of BlobRef
    | Referenced of ContentRef

type ElisionCut =
    { omitted: SemanticRange }

type ToolContractRef =
    { name: ToolName
      contractDigest: Digest }

[<RequireQualifiedAccess>]
type ReplyPart =
    | Content of ContentPart
    | ToolCall of ToolContractRef * ToolArgs

type ToolRefusal = { code: string; detail: string }

type EffectAttemptStage = AttemptOpened | Dispatched | ResponseReceived | Cleanup

type Quiescence = ProvenStopped | MayStillRun

type EffectUncertainty =
    { stage: EffectAttemptStage
      code: string
      detail: string
      evidence: BlobRef option }

type ToolReceipt = private ToolReceipt of string

type ToolReturn =
    { content: ContentPart list
      receipt: ToolReceipt option }

type ToolOutcome =
    | Returned of ToolReturn
    | Refused of ToolRefusal
    | Uncertain of EffectUncertainty

type Event =
    | Input of Principal * ContentPart list
    | Reply of ReplyPart list
    | ToolResolved of ToolCallId * ToolOutcome

type Phase =
    | Rest
    | ModelDue
    | ToolsDue of current: PendingToolCall * remaining: PendingToolCall list

type State =
    { head: SemanticSeq
      phase: Phase }

type Command =
    | CallTool of ToolCallId * ToolContractRef * ToolArgs

val decide : State -> Event -> State * Command option
val due : State -> bool

type FrameBudget = { chars: int }
type StandingMaterial = StandingMaterial of ContentPart list
type Assembly = Fit of Prompt | Overflow of FrameOverflow
val assemble :
    FrameBudget
        -> Genesis
        -> StandingMaterial
        -> ToolCatalogView
        -> Event list
        -> Assembly
```

Event constructors enforce provenance: input and returned content remain content,
while tool calls and protocol parts require their dedicated constructors.
Trusted ingress supplies `Principal`; Runtime keeps its retry `InputId` outside
semantic history. The append boundary rejects
duplicate/conflicting inputs, orphan or duplicate tool outcomes, conflicting
replies, and calls absent from the recorded catalog view. Corrupt persisted
history fails stop.

`ToolCallId(s, k)` is derived as the k-th call of the reply at semantic sequence
`s`; it is not caller-supplied reply data. The derivation is shared by folding,
projection, persistence validation, and operational lineage, so replay cannot
substitute an unrelated call identity.
The operational `ModelAttempt` records the semantic head and exact frame lineage
actually dispatched. That head must still be current when its reply commits.
Input arriving during the attempt stays queued outside semantic history and is
admitted only after the current reply/tool continuation rests.

`Genesis` is immutable agent identity. `StandingMaterial` is an opaque
App-supplied value such as pinned curated memory. Core orders and
measures it but does not select, parse, or mutate it. They remain separate
assembly inputs so mutable standing material cannot masquerade as identity.

`ContentRef` is the bounded semantic representation of exact typed content; its
blob remains authoritative. `ElisionCut` is projection metadata rather than
model-authored text. It binds every omission to an exact semantic range; exact
recall uses semantic sequence coordinates rather than parsing a marker.

## Serial Semantic Projection

Semantic sequence is both durable commit order and causal order.
The accepted `ModelAttempt` relationally links its reply sequence to the exact
head and frame assembled for that physical dispatch. The single writer owns
semantic admission from that attempt through its ordered reply/tool
continuation; ingress that arrives meanwhile remains in the operational queue.
Reply acceptance requires the transactional head to equal the attempt's
`basedOn`.

A provider view therefore projects semantic events in append order. Inputs
cannot interleave a reply with its ordered tool results, so provider tool
adjacency needs no compensating reorder or second causal index. Every projected
message retains its source semantic sequence. Elision cuts only at a closed
semantic-group boundary and records the exact omitted prefix, so `recall`
coordinates remain semantic rather than view-position coordinates.

## Cadence

The scheduler preserves semantic order and external-world order independently:

1. Reconcile an open attempt or retained quiescence barrier without invoking the
   target again.
2. If a barrier remains `MayStillRun`, pause later ordered work until
   quiescence is proven. Forced overlap belongs to a separate explicit
   concurrency protocol, not the serial substrate.
3. Otherwise execute the next accepted, unresolved call in reply order.
4. When every call in that reply is terminal and every ordering barrier is
   clear, the model is due.
5. A call-free reply rests and releases semantic admission.
6. The loop then admits queued input; every newly committed input makes the
   model due.

Every call in the batch reaches a terminal semantic outcome in order. A
`Refused` call permits the next call because non-execution is proven. A
`Returned` call permits it when the adapter proves dispatch completion and any
activation-scoped lease has a separately tracked lifecycle. An `Uncertain` call
permits it only when quiescence is also proven. Models express dependencies by
waiting for results before issuing another call. Parallel or owner-authorized
overlap changes world ordering and therefore requires an explicit protocol.

Only a committed reply settles `due`. A failed or ambiguous model dispatch
remains operational evidence and pauses the still-owed step. Another physical
attempt requires reconciliation, explicit owner continuation, or newly admitted
input; it is never an adapter-internal blind replay.

## Operational Records And Recovery

Operational records share the instance store with semantic history. They cover
input admissions, model/effect/resource attempts and generations, quiescence
barriers, owner-authority and catalog revisions, delivery, wake timers,
snapshots, leases, and provider artifacts.

```text
Logical step: Owed -> GenerationOpen -> SemanticTerminal
                            |                |
                            |                +-> ProvenStopped -> ordering clear
                            |                +-> MayStillRun  -> barrier retained
                            + crash -> ReconcileOnly

Resource: Opening(generation) -> Ready(generation, lease)
             |                         |
             +-> Unavailable           +-> Draining -> Inactive
             +-> UncertainBlocked              +-----> UncertainBlocked
```

### Adapter Activation And Catalog Publication

Configuration creates activation candidates, not catalog entries. Before stdio
MCP launch, remote initialization/discovery, credential refresh, DNS, or other
effectful setup, the Instance Runtime opens an activation attempt bound to the
adapter id, resource generation, config digest, owner-authority revision, and
backend identity. Recovery reconciles an open generation through stable backend
evidence; it never starts another server or repeats discovery while that
generation is open or `UncertainBlocked`. A new generation requires proven
quiescence. Backend idempotency may help reconcile the same generation; it does
not turn ambiguity into permission to create another one.

Successful discovery is validated as untrusted data. It marks the resource
`Ready(generation, lease)`. A catalog binding contains the public
`ToolContractRef`, implementation digest, and resource generation. The
model-visible catalog revision hashes only public contracts. A separate binding
set receipt binds that catalog to tool authority and concrete implementations;
an accepted model attempt records both identities. Catalog publication occurs
only at an effect-closed boundary, so one catalog and binding set remain pinned
for a complete reply/tool-result group. This
eliminates mid-group reservation invalidation instead of compensating for it.
Additive publication also passes `FrameFit`; a ready resource whose catalog
cannot fit remains undisclosed rather than making cadence unschedulable.
Activation failure is operational `Unavailable` or `UncertainBlocked`; it is
not a `ToolResolved` event because the model made no call. Diagnostics expose
configured-but-unavailable adapters.

Reconciliation may move `UncertainBlocked` to `Ready` only for the same proven
generation, or to `Inactive` once cleanup/non-existence is proven. It never
silently converts an uncertain generation into a fresh activation.

Loss, revocation, reconfiguration, or shutdown first removes the generation's
bindings from the next catalog revision, then moves the resource through
`Draining` before cleanup. Already accepted calls retain their exact binding and
generation; new calls cannot bind to a de-published generation. If the retained
generation is provably unavailable before effect-attempt opening, the call is
`Refused`. Ambiguity after opening is `Uncertain` and retains a barrier whenever
the target may still run. Cleanup uncertainty enters `UncertainBlocked` rather
than making the generation immediately reusable.

### Tool Effects

A binding is either immediate or effectful. Immediate means its handler can run
before semantic commit without creating non-rebuildable external state; any
materialized state is a projection of the committed outcome. Effectful means
binding and owner-authority validation plus effect-attempt opening form one
transaction before external IO. This distinction belongs to the App binding,
not to Core or the model-visible tool contract.

Effectful argument preparation is pure and precedes attempt opening. It either
returns an exact refusal or a prepared invocation that captures the validated
request; only that prepared invocation may cross the external-IO boundary.
Therefore a deterministically invalid request cannot leave an operational
attempt or recover later as an unknown effect.

An opened attempt may use trusted tool-specific reconciliation. Inconclusive
reconciliation blocks later cadence without inventing a result; a reconciler
from a different activation is never substituted by name, and a result that
contradicts an already committed outcome cannot clear its barrier. Pre-open
refusal and immediate outcomes commit without fictional effect records.
`ToolResolved` and the observed effect state commit atomically. Quiescence is
separate operational evidence linked to that attempt, not a field in semantic
`ToolOutcome`. A semantic terminal with `MayStillRun` leaves its ordering
barrier active. If an in-process task has not finished, no terminal outcome is
fabricated; targets that may outlive the task require durable adapter-specific
reconciliation evidence.
The effect record links to the authoritative `ToolResolved` sequence; it does
not carry a second serialized copy of the semantic outcome.

`Refused` asserts non-execution, so an adapter cannot pair it with
`MayStillRun`. Runtime converts that contradictory observation to `Uncertain`
and retains the barrier; persistence rejects the invalid pair.
If reconciliation proves `InvocationStopped` before any semantic outcome was
recovered, Runtime commits an `Uncertain` unavailable-result outcome with
`ProvenStopped`. Result knowledge and world-order quiescence remain independent;
their combination must not leave a permanent false barrier.

No generic handler wrapper may infer `ProvenStopped` merely because an arbitrary
task returned. Each effectful adapter names its completion boundary explicitly:
for example, a completed MCP response closes that RPC invocation, and a
completed `run` invocation closes after either the shell and captured streams
end or ownership of the still-running command transfers to its process-local
session. Autonomous work that a target has
already accepted is a world consequence, not permission for this invocation to
dispatch again. An exception after dispatch supplies no such proof and remains
`MayStillRun` until adapter-specific reconciliation proves otherwise.

Curated-memory edits are intent until a matching `Returned` result carries a
validated memory receipt for the call id and edit digest. The current memory
view is a pure fold of those receipts and advances only with the semantic
commit; its file projection follows that fold. Generic adapter completion is
not silently reinterpreted as domain success.

Scheduled wakes use the same authority pattern without pretending a local
projection write is an external effect. A successful immediate call returns a
versioned receipt containing the absolute instant. The `wakes` table advances
only after that outcome commits and is rebuilt by folding semantic history. A
due clock input repeats the absolute instant in semantic content, so recovery
can derive consumption; the live projection is disarmed only after that exact
input commits or is observed as an exact duplicate.

### Model Dispatch

A logical model step remains due until one reply commits. It records the exact
semantic head and frame lineage plus the current physical attempt generation.
Every provider dispatch opens a new generation before external IO and binds it
to the semantic head, frame digest, provider/dialect, endpoint, credential
principal, disclosure authority, catalog revision, and spend reservation.
Any permitted redispatch returns to the Instance Runtime, which opens a new
generation and obtains budget admission before external IO, atomically fencing
response acceptance from older generations. Adapters do not hide redispatch
inside one attempt.

A definitely pre-dispatch failure may retry under owner policy. Once a request
may have reached the provider, another dispatch requires policy that explicitly
permits duplicate disclosure and spend, or provider idempotency that proves the
same operation. Otherwise the owed step pauses for reconciliation or owner
choice. Unknown usage remains charged against its reservation until reconciled.
The reservation records either a finite owner ceiling or an explicit unbounded
policy; absence of a default quota never becomes an implicit finite promise.

Only the unfenced current generation for the logical step may commit a reply.
Acceptance checks its immutable semantic head and frame lineage and requires
that head to remain current; there is no admissible intervening semantic tail.
Late, fenced, or competing responses become operational evidence and never
enter semantic history. Reply acceptance, attempt closure, spend settlement,
and provider-artifact binding commit atomically at the next sequence.

`credentialPrincipal` identifies the authorized account/tenant and auth
modality, never raw credential material. Token refresh within that principal is
operational. Provider artifacts invalidate when any disclosure lineage changes:
provider dialect, endpoint identity, model, credential principal, provider
authority or public catalog revision, semantic head, frame digest, or
provider-declared session validity. Tool authority alone is recorded in the
model attempt and does not rewrite an otherwise identical provider view.
Artifact storage keeps only digest and payload under `reply_seq`; its complete
lineage is reconstructed from the uniquely linked accepted model attempt rather
than serialized a second time.

An identical raw-input retry reuses the existing semantic fact without creating
model cadence; conflicting reuse is refused. Committed output is a durable
cursor: delivery is at least once and semantic sequence is its deduplication key.

Ingress writes an admission witness containing principal, `InputId`, raw-payload
digest, and the linked semantic sequence in the same transaction as `Input`.
This preserves the fact
that idempotency is based on authenticated raw input even when its bounded
semantic representation is a content reference. Delivery uses its durable
cursor as the appropriate evidence; it does not open a fictional effect attempt
unless an adapter performs a distinct external dispatch that needs one.

## Standing Frame And Memory

Every model call receives immutable genesis, App-supplied standing material, the
presented tool catalog, mandatory provenance/elision metadata, and the newest
closed semantic groups that fit. Core treats standing material as opaque content;
curated-memory policy remains in App.

`FrameFit` has one falsifiable scope: under Core's documented pure character
charge, `Assemble.inputChars(prompt) <= FrameBudget.chars`. The charge includes
standing content, catalog names/descriptions/schemas, projected messages,
artifacts, and conservative image-handle cost. Standing-frame admission derives
a progress reserve from the canonical elision marker and the bounded minimal
content/result representations, using the same charge. Input and reply are
independently meaningful progress frontiers, so admission reserves the larger
of their two exact minimum projections. This is a local boundedness and
liveness invariant, not a token-count claim.

Provider acceptance is a separate `ProviderFit` gate in App. Before provider IO,
the adapter measures the complete native request—roles, wrappers, tool schemas,
images, continuation artifacts, and configured output-token reserve—using a
provider-specific estimator. If a candidate is too large, App requests the next
smaller closed projection. If the minimum candidate is still too large, the
model step pauses before IO. A provider may still reject its own estimate; that
failure remains operational, leaves `due` unchanged, and never causes silent
content removal.

Before variable-sized semantic content commits, the loop tests the actual Core
candidate. If necessary, it durably stores full content in a typed
content-addressed blob and admits the largest attributed preview and exact
handle that fit. A structured content list becomes one composite blob and one
handle, so its
minimal representation is bounded independently of original part count. A
mixed model response keeps calls in place and replaces each contiguous text run
with a marker backed by one exact ordered-response blob. If even the handle-only
candidate cannot fit, the operation stops.

Blob addresses bind media type and bytes; references also carry the derived byte
length. Assembly charges a conservative size-derived image cost. Memory
admission and provider rendering resolve the complete reference through the
verified store. Missing, corrupt, relabeled, or resized references stop instead
of changing the committed frame behind its digest.

A returned curated-memory result with a valid receipt changes the next standing
frame. Before that `ToolResolved` commits, outcome admission therefore tests the
complete candidate group against the prospective pinned frame, including every
remaining result reservation. A derived edit that cannot close is refused and
never becomes current memory.

Exact, attributed, bounded `recall` is the only substrate memory requirement.
Curated memory, pinning, checkpoints, literal or semantic search, and transparent
memory files are application policy behind `CallTool`. Their contract is in
[docs/memory.md](docs/memory.md).

Recall snapshots and cursors are scope-specific:

| scope | authority | order and continuation | fixed snapshot |
|---|---|---|---|
| curated memory | folded semantic receipts | memory id, exclusive `afterId` | semantic head |
| semantic history | semantic events and typed content refs | descending semantic sequence, exclusive `beforeSeq` | semantic head |
| blob content | verified immutable blob | byte or part offset | blob address |
| provider artifacts | operational artifact ledger | reply sequence and artifact position | semantic head plus artifact-ledger revision |

Every cursor binds normalized filters, ordering, position, and its complete
snapshot. Semantic coordinates alone cannot freeze provider artifacts because
those operational records may change without a semantic append.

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

Provider-private continuation artifacts are content-addressed and replay only
for the lineage defined under Model Dispatch. They remain operational data
outside `Reply`; semantic authority stays with the committed reply. OpenAI
Responses uses `store:false`. Provider authentication and configuration are specified in
[docs/layout-and-config.md](docs/layout-and-config.md).

## Tool Access

Every model-authored act other than reply content is a tool behind `CallTool`.
Owner-driven adapter lifecycle and model cadence remain operational, as defined
above. Tool reach and model-provider disclosure are separate owner authorities.
The current build's external reach consists of unconfined `run`, pipe-backed
process sessions, and owner-trusted MCP adapters. `run` is the only command-start
operation. It waits adaptively and either returns a terminal observation or
yields the same App-owned, process-local resource to `run_session`; there is no
second synchronous process lifecycle. `run_session` has only `io` and `close`
actions. Calls pull unread output instead of injecting it as semantic `Input`,
and an explicit EOF half-closes stdin so pipe-driven commands can finish
naturally. The App fixes the effective shell and selected-project working
directory before publishing the binding; an omitted `cwd` uses that project and
a relative `cwd` resolves against it. Natural completion immediately releases
the live process and pipe resources. The Host retains at most the 128 most
recent bounded terminal observations for one-shot consumption and discards the
oldest completed entry on overflow. Session actions inherit the runtime's
single-writer serial cadence; overlapping actions are refused before process
I/O. Non-empty input after completion is refused without consuming the terminal
observation. `run_session` is not a parallel command protocol, and the process
protocol is not terminal emulation:
there is no TTY, job control, window size, or signal-character interpretation.
Normal App shutdown closes every owned session and the descendants the process
API can still observe. This is lifecycle cleanup, not process-set confinement;
an unconfined command that deliberately detaches is outside that guarantee. The
process-local unread buffer retains the newest 65,536 characters;
`droppedChars` makes older discarded text explicit, while capture failure is
reported separately from command output. Because stdout and stderr are separate
pipes, their merged observation order is not a causal ordering guarantee.
Session ids and buffers are not durable, and crash recovery neither reopens nor
replays a command. Stdio MCP grants local process reach under Galatea's OS
identity; Streamable HTTP MCP grants disclosure and downstream reach to its
configured endpoint. They share protocol semantics, not a trust mechanism.
It exposes no path-string `fs_*` capability: bounded filesystem reach waits for
an OS-backed boundary that can actually enforce it. Exact `recall` is built in
and cannot be hidden by external tool policy.

The current App layer owns memory, status, discovery, wake, skill, and spawn.
Spawn is a joined, depth-bounded effect: the parent attempt opens before a fresh
scratch child is created; the child receives only its authored brief and
optional context, runs with separate semantic history and curated memory, and
returns only after it rests, its output is collected, and local cleanup
completes. Failure after attempt opening is `Uncertain` unless non-execution is
proven. The current scratch child has no call-linked durable identity, so crash
recovery remains blocked with inconclusive evidence and never creates another
child by replay. Stable identity derived from the parent instance identity plus
`ToolCallId`, durable lineage, and reconciliation of that same child remain the
required recovery design. Parent and child stores are separate transaction
domains. Availability and quotas vary without changing the command algebra.

Current configuration mechanics are in
[docs/layout-and-config.md](docs/layout-and-config.md); process confinement is in
[docs/sandbox.md](docs/sandbox.md). Until that sandbox exists, unconfined `run`,
pipe-backed process sessions, and stdio MCP are owner-trusted process reach;
Streamable HTTP MCP remains an owner-trusted remote endpoint.

## Persistence And Recovery

The instance store has one durable SQLite transaction domain. Semantic history
is append-only; operational records preserve the evidence needed to recover it.
SQLite is authoritative for stable `InstanceId`, genesis, history, and
operational facts. A new instance creates its id once. Backups and copies are
read-only inspection/export views. A same-identity writable continuation is an
exclusive relocation: an external operational guarantee must make the source
incapable of writing again. The local store lock proves only one cooperating
writer for one directory, not global uniqueness across copies.
Referenced blob files are immutable content named by those facts; other files
are rebuildable projections. Concrete layout is in
[docs/layout-and-config.md](docs/layout-and-config.md).

SQLite and blob files cannot share one atomic commit, so publication is ordered:

1. Encode media type and bytes, compute the content address, reserve that final
   address with the Instance Runtime publication coordinator, and write a unique
   temporary file in the blob directory.
2. Flush the file, atomically publish it at the hash path, flush equivalent
   directory metadata, and verify the published envelope and address.
3. Only then commit a SQLite row or semantic event containing its `BlobRef`.
4. Release the final-address reservation after the referencing transaction
   commits, or after publication is abandoned.

A crash before step 3 may leave an unreferenced blob; a crash after step 3 must
not leave a missing referenced blob. Backup copies every blob referenced by its
consistent SQLite snapshot while garbage-collection deletion is excluded.
Garbage collection removes only sufficiently old final blobs absent from both
the reference snapshot and the reserved final-address set. Age is retention
policy; the reservation closes the publication-to-reference race.
Projection files advance after the authoritative commit and are rebuilt when
absent or divergent.

Recovery folds a semantic snapshot and tail, then consults operational attempts.
A call enters execution after current binding and authority checks open its
attempt. Recovery reconciles open effects and preserves terminal calls. It marks
an open model attempt `Interrupted`, then derives the operational pause from
durable failed or interrupted attempt evidence at the current semantic head.
Repeated restarts therefore cannot redispatch the still-owed step; newly
admitted input or an explicit owner continuation must advance its lineage.

One process owns the store lock. Genesis, semantic append, attempts, outcomes,
delivery, and snapshot watermarks commit without contradictory durable
combinations. Process handles remain ephemeral while their attempt and recovery
identities are durable. Wake state is a rebuildable projection of committed
receipts and due clock inputs, not a second authority.
Projection failure is surfaced and repaired from SQLite, which remains
authoritative.

An instance backup contains a consistent SQLite checkpoint plus every blob
referenced by that checkpoint, copied while garbage-collection deletion is
excluded. It may contain open operational attempts; recovery pauses or
reconciles those records rather than replaying them. A backup is read-only by
default. Writable continuation preserving its `InstanceId` is supported only as
an explicitly source-fenced relocation; without that fence, writable restore is
unsupported. Arbitrary semantic prefixes remain read-only views because later
external effects cannot be rolled back or hidden from a truthful continuation.

## Non-Goals And Honest Limits

Galatea does not promise:

- true model prose, verified tool claims, or access to model internals;
- exactly-once external effects, automatic compensation, or blind retry of
  uncertainty;
- perfect recall by the model merely because history remains reachable;
- semantic approval, completion judgment, hidden summaries, or runtime persona;
- shared writable history, generic workflows, supervisors, agendas, mailboxes,
  or implicit parallelism;
- writable history forks or point-in-time rollback of a world that has already
  observed effects;
- immediate revocation of already admitted effects;
- protection from a malicious provider, tool adapter, kernel, owner, or
  compromised host;
- infinite capacity. The rule is lossless-or-stop, never silent eviction.

Provider/model drift, transport identity, OS confinement, proactive bit-rot
scrubbing, back-pressure, and durable timers remain explicit boundary concerns
rather than claims of the Semantic Core.
