# Architecture

This is Galatea's design contract: why the substrate exists, what it
guarantees, and which boundaries implementations must preserve.

Normative definitions have one owner. Other documents may summarize them, but
must link back rather than introduce a second contract:

- This file owns premises, derivation, and the numbered invariants (I1…).
- Types and tests own exact code shape. `src/Galatea.Core/Types.fs` is the
  semantic algebra; `src/Galatea.Core/Decide.fs` is the complete transition
  function. This file does not restate them.
- Subsystem notes under [docs/](docs/README.md) own mechanics and tunable
  limits (buffer sizes, timeouts, retention counts). Invariants here never pin
  a tunable value.
- [README.md](README.md#current-status) owns implementation status.
  Conditional mechanisms apply only when the corresponding feature exists;
  deferred designs are not present-day invariants, only their guards (G1–G6)
  are.
- [AGENTS.md](AGENTS.md) owns contributor workflow.

## Summary

Galatea turns repeated calls to a stateless model into one continuous agent.
The agent is immutable genesis plus a provider-neutral semantic history. One
transactional instance store keeps that history distinct from operational
evidence such as attempts, authority revisions, delivery, and provider
artifacts. A pure core projects bounded model views and exposes pending tool
calls; boundary adapters validate external data and report effects honestly.

## Terminology

| term | meaning |
|---|---|
| model | A provider-backed, stateless, probabilistic call over bounded context. |
| semantic history | Append-only `Input`, `Reply`, and `ToolResolved` events defining agent experience. |
| operational record | Durable runtime evidence outside agent experience: attempts, owner authority, delivery, lifecycle, and provider artifacts. |
| instance store | One transaction domain containing one agent's genesis, semantic history, operational records, and their atomic links. |
| owner authority | Revocable permission to disclose data, spend resources, or reach an external capability. |
| logical step | One still-owed model invocation, tool call, or adapter transition. |
| quiescence | For an ordered tool effect, operational proof that its invocation cannot dispatch again or produce another observation: `ProvenStopped`, otherwise `MayStillRun`. Autonomous consequences already accepted by the target remain world state. |
| loop | The single writer that folds events, opens attempts, records outcomes, and repeats when due. |
| message | A model-facing projection derived from semantic history. |
| tool call | A model-authored request to invoke one offered tool contract. Model invocation itself is runtime cadence. |
| tool access | Owner-selected external reach whose enforcement strength is explicit in its adapter. |
| provider authority | Owner permission to disclose a frame to a provider and incur its cost. |
| provider artifact | Operational continuation data bound to one exact provider/model-view lineage. |
| built-in tool | App-owned tool present independently of external tool configuration, currently memory, status, wake, skill, and spawn. |
| management plane | Optional owner lifecycle, budgets, approvals, scheduling, and orchestration around required authority gates. |

## Design Premises

External constraints:

- **F1 Model boundary:** Galatea cannot rely on a model call to retain durable
  state. Its usable input is finite, its output is probabilistic, and it has no
  inspectable truth channel. Generated reasoning is content, not evidence of
  an internal causal process.
- **F2 World:** external actions are fallible, concurrent, and often
  irreversible. Local storage and arbitrary external effects share no
  universal transaction.
- **F3 Host:** live memory, queue capacity, and execution time are finite;
  external operations may not terminate; and the process may die between any
  two instructions. Durable atomic commit is available, and storage is finite
  but growable.

Galatea's chosen stances:

- **S1 Continuity:** one agent is one immutable genesis plus one gapless
  linear semantic history, surviving process and model replacement.
- **S2 Witness:** provenance and epistemic status remain explicit: claims
  remain claims, failures remain failures, and ambiguity remains visible.
- **S3 Sovereignty:** within owner authority and mechanical limits, semantic
  choices—what to say, do, remember, or leave unfinished—belong to the model.
  Runtime policy governs authority and timing around those choices.
- **S4 Auditability:** bounded model views may omit semantic content only when
  the omitted source remains exactly addressable.
- **S5 Ordered-effect safety:** a model-authored effect invocation that may
  still run is never blindly replayed or overtaken by a later call or model
  cadence.
- **S6 Owner authority:** hardware, credentials, provider access, and external
  capabilities are owner-controlled. Disclosure, spend, and external reach
  require an owner-selected grant; selecting a project is not such a grant.

## Derivation

Given the external constraints and chosen stances, the substrate requires:

1. F1 + S1 require genesis, durable history, and a recurrent host outside the
   model.
2. S1's model replacement + S2 place semantic authority in provider-neutral
   history; provider sessions can supply operational continuation only.
3. F2 + F3 + S2 require durable evidence around non-atomic effects; S5 also
   requires quiescence state independent of result knowledge.
4. When adapters accept concurrent ingress, S1 requires an explicit
   linearization rule. The chosen serialized semantic-admission boundary
   supplies that order without inventing causality between independent inputs.
5. F1's finite context + S4 require a bounded attributed projection whose
   omitted source remains exactly reachable.
6. S6 requires authority checks at every disclosure, spend, and external-reach
   boundary.
7. F3 + S2 require finite live-work envelopes at the boundary that owns each
   operation. Saturation or exhaustion must remain visible as backpressure,
   refusal, failure, or pause; it cannot silently become a dropped fact or a
   partial protocol value.

These constraints do not select a unique implementation. Galatea uses the
following mechanisms:

| need | chosen mechanism |
|---|---|
| continuous identity | immutable genesis plus gapless semantic history |
| deterministic evolution | pure `decide`, `due`, and `assemble` |
| concurrent ingress | stable `InputId` plus operational queueing while a semantic step is open |
| model-authored external action | an ordered `ToolCall` derived from the accepted reply |
| honest external effects | attempt-before-IO and `Returned | Refused | Uncertain` |
| ordered tool effects | an operational quiescence barrier independent of semantic outcome |
| finite model input | closed semantic groups, explicit elision, content handles, and exact `recall` |
| finite live work | bounded queues and history windows, deadlines, byte limits, and a per-activation cadence limit |
| crash consistency | one single-writer instance store plus content-addressed blobs |
| optional product policy | App-owned tools and an optional management plane outside Core |

## Layers

1. **Semantic Core:** `Event`, `State`, `decide`, `due`, and `assemble`; pure
   values and functions define semantic state and pending tool calls. `decide`,
   `due`, and `assemble` are pure and total; IO, time, persistence, providers,
   and tools remain in the shell.
2. **Instance Runtime:** genesis, semantic history, operational records,
   attempts, snapshots, writer exclusion, delivery, and recovery in one
   transaction domain; it records and orders facts.
3. **Boundary Adapters:** authenticated ingress, model providers, tools, MCP,
   filesystem, process confinement, and committed output. They validate
   external data and enforce owner authority.

The three are required. An optional **management plane** owns lifecycle,
budgets, approvals, durable tasks, scheduling, mailboxes, observability, and
authority changes. Its controls can stop, pause, or refuse work while semantic
decisions remain model-authored.

## Runtime Shape

```text
authenticated input
  -> wait until no model/reply/tool step owns semantic admission
  -> atomically commit InputAdmission + Input
  -> due: assemble current head -> open model attempt -> call model
       success -> validate whole response -> atomically commit Reply + close attempt
         -> each call: authorize -> replay-safe invoke, or open effect attempt -> external IO
              -> ToolResolved; retain a barrier independently when target may still run
         -> all calls terminal and barriers clear -> due again without admitting ingress
         -> call-free reply -> rest -> admit queued ingress
       failure/interruption -> preserve due -> persist operational pause
         -> admit queued ingress only as explicit continuation

logical step: Owed -> AttemptOpen -> SemanticTerminal
                         |                |
                         |                +-> ProvenStopped -> ordering clear
                         |                +-> MayStillRun  -> barrier retained
                         + crash -> ReconcileOnly or explicit pause
```

## Invariants

Numbered for reference, these are normative obligations of the current design.
They refine F1-F3/S1-S6 only where the chosen mechanism needs a stable rule;
exact representations and tunable limits remain owned by types, tests, and
subsystem notes.

### Semantic record and admission

- **I1** One agent is immutable genesis plus one gapless, append-only semantic
  history. Only admissible `Input`, `Reply`, and `ToolResolved` events enter
  that history; committed facts are never rewritten. Standing material,
  catalogs, provider artifacts, attempts, and materialized views remain
  attributed inputs or operational evidence, never hidden semantic events.
  Invalid lineage or exhausted sequence space fails closed, and admission
  reserves enough coordinates for an accepted continuation to close.
- **I2** Input admission is serialized and idempotent by `(principal,
  inputId)` plus the validated pre-admission envelope serialization digest.
  Its operational witness and semantic `Input` commit atomically; an exact
  retry reuses the fact and conflicting reuse is refused. Uncommitted ingress
  stays the adapter's responsibility. `InputId` is not semantic content,
  `Principal` is bounded and non-empty, and `clock` accepts only a raw envelope
  and admitted semantic input that are both canonical for the same absolute
  instant. Input admitted after an operational pause is an explicit
  continuation, not an implicit retry. Semantic sequence is durable admission
  order, not invented causality between independent inputs.

### Dispatch and effects

- **I3** A model step stays due until one reply commits. Runtime opens one
  durable attempt before provider IO, bound to the current semantic head,
  exact frame and catalog, provider/model/endpoint, credential principal, and
  disclosure authority. A response is accepted all-or-nothing only while
  that lineage is current; reply, attempt closure, and any provider-artifact
  binding commit atomically, and calls absent from the recorded catalog are
  refused.
- **I4** A model request that may have dispatched is never blindly replayed.
  In the current no-retry substrate, each semantic frontier admits at most one
  physical model attempt. Failure pauses the step; only newly admitted input
  may advance beyond it, while any future same-frontier retry must satisfy G1. A
  credential principal names an authorized account and auth modality, never
  secret material, and cannot change between recorded attempt and dispatch.
  Provider artifacts are content-addressed operational data valid only for the
  exact disclosure lineage and provider-declared session lifetime.
- **I5** Every model-authored external act is an ordered tool call.
  `ToolCallId(s, k)` is derived from the accepted reply sequence and call
  index, never supplied by a caller, and the same derivation drives folding,
  projection, persistence, and effect lineage. Calls in one reply are
  unconditional, non-transactional, and serial: a later call or model step
  cannot overtake an unresolved call or retained barrier. Parallel execution
  requires a separate explicit protocol. Provider invocation, ingress,
  delivery, adapter lifecycle, and cleanup are operational work and never
  create fictional effect attempts.
- **I6** Tool bindings are App-classified as immediate or effectful. Immediate
  handlers open no effect attempt and may create only rebuildable state.
  Effectful handlers perform pure preflight, then atomically validate binding
  and authority and open an attempt before external IO. `Returned` proves
  adapter completion, not truth or business success; `Refused` proves
  non-execution; missing proof after an attempt opens is `Uncertain`.
  Runtime converts `Refused` with `MayStillRun` to `Uncertain`; persistence
  rejects that contradictory pair.
- **I7** Semantic outcome and operational quiescence are independent.
  Quiescence evidence is linked to the attempt and commits atomically with
  `ToolResolved`; `MayStillRun` retains a durable ordering barrier afterward.
  Only adapter-specific evidence may establish `ProvenStopped`.
  Reconciliation is activation-bound and reconcile-only: it never invokes the
  target again, invents target output, substitutes another binding, or clears
  a result contradiction. Proven stop without recovered output records an
  honest unavailable-result `Uncertain`; inconclusive evidence blocks later
  cadence without changing semantic history.
- **I8** Materialized App state is a rebuildable projection, never authority.
  It changes only after the matching `ToolResolved` commits and is recoverable
  by folding genesis and semantic history. The projection derives from the
  recorded call contract and arguments, its terminal outcome, and the semantic
  record; no additional hidden result metadata can replace or duplicate that
  lineage. A wake disarms only after its canonical input commits
  or is found as an exact duplicate. Curated-memory mechanics are in
  [docs/memory.md](docs/memory.md).

### Frames and exact content

- **I9** Every model frame contains immutable genesis, App-supplied standing
  material, the offered catalog, mandatory provenance/elision metadata, and
  the newest closed semantic groups that fit its explicit `FrameBudget` under
  Core's documented deterministic UTF-16-based charge, not a provider-token
  estimate. Charge overflow remains greater than every legal budget; it never
  collapses onto the maximum legal value. Groups retain append order, and
  accepted standing material leaves enough room to close the current progress
  frontier. Runtime retains only the budget-bounded newest complete-group
  suffix needed for future assembly; durable history remains the source of
  reachability. Elision occurs only at closed-group boundaries, records the
  exact omitted sequence range, and leaves that source reachable through
  exact, attributed, bounded-page `recall`; external tool policy cannot hide
  recall.
- **I10** Semantic admission is lossless-or-stop. Each actual candidate is
  tested before commit; oversized content is first published and verified as
  a typed content-addressed blob, then represented by the largest attributed
  preview and exact handle that fit. Blob identity binds media type and bytes,
  reads verify identity and length, and publication precedes every durable
  reference. A crash may leave an unreferenced blob, never a missing referenced
  one. Verification failure stops; if the minimal honest representation cannot
  fit, nothing semantic commits.

### Authority, persistence, and delivery

- **I11** Project discovery never grants provider disclosure, credentials,
  process execution, file reach, or remote reach. Provider and tool authority
  are separate owner-selected complete domains; later config layers replace a
  domain rather than deep-merge grants. Configuration and discovery create
  candidates only: strict schemas, unique public names, binding identity, and
  authority must validate before catalog publication or external IO, and an
  invalid or ambiguous candidate publishes no bindings. Model-visible schemas
  and tool arguments are object-root strict JSON with recursively unique member
  names before disclosure or semantic commit. Domain preflight occurs after a
  call commits and before external IO; activation changes fence accepted calls
  before IO.
- **I12** SQLite is the single durable transaction domain for genesis,
  semantic history, and operational facts, guarded by one cooperating writer
  and expected-head checks. Blobs are immutable referenced content; other
  files and the semantic snapshot are rebuildable projections and carry no
  independent authority. Under writer exclusion, recovery validates semantic
  history and model attempts incrementally in sequence order and streams
  projection folds instead of materializing the complete ledger. Store
  identity and semantic head fence every recovery repair before commit; all
  recovery-driving lineage, ordering, barriers, and pending delivery facts
  validate before they can cause external work. Recovery never redispatches:
  the exact prevalidated open model attempt becomes `Interrupted`, while
  unresolved effects remain reconcile-only. Strong integrity against
  unconfined code starts at an OS confinement boundary.
- **I13** Reply delivery begins only after semantic commit, is at-least-once
  behind a durable cursor, and uses semantic sequence as its stable
  deduplication key.
- **I14** Live runtime work has an explicit finite envelope. Provider and MCP
  calls have deadlines; complete provider HTTP responses and MCP protocol
  messages have byte limits; over-limit or invalidly encoded protocol input
  fails as a whole rather than becoming a truncated value. Each console line
  and image-file ingress has a byte limit; the ingress queue has finite capacity
  and backpressures its writer instead of dropping accepted input. One
  activation performs only a bounded number of due model/tool
  actions; exhaustion preserves the still-due semantic state and records an
  operational pause. Adapter-specific diagnostic truncation is allowed only
  when the loss is explicit. These limits are mechanical safety, not semantic
  approval, completion judgment, or a total spend/store quota.

### Guards on deferred features

These bind features that do not exist yet; they are constraints on adding
them, not descriptions of current behavior.

- **G1** A retry protocol that allows multiple physical tries for one logical
  step must accept exactly one winning response, reject stale responses, and
  expose duplicate spend.
- **G2** Dynamic adapter lifecycle requires durable binding identity, safe
  publication and drain ordering, and reconcile-before-reactivation recovery.
- **G3** Blob deletion or garbage collection must not be introduced without
  closing its race with publication and reference.
- **G4** A durable spawn requires binding one parent call to one child before
  child IO and reconciling that same child; until then, inconclusive spawn
  evidence blocks and never creates another child by replay.
- **G5** In-process credential-principal rotation requires an explicit
  authority-publication protocol.
- **G6** A semantic search index must be local by default, derived from
  semantic history, watermark its offset, scan when behind, and rebuild when
  corrupt — never a source of truth.

## Provider Dialects

Semantic history is provider-neutral; adapters render it to native APIs. The
provider boundary returns one ordered sequence of text and tool-call parts,
and validation preserves the dialect's logical order — dialects with ordered
sibling items preserve authored interleaving, while OpenAI Chat defines
assistant `content` and `tool_calls` as separate fields, so its logical order
is content followed by calls regardless of SSE chunk arrival.

| neutral | OpenAI Chat | Anthropic Messages | OpenAI Responses |
|---|---|---|---|
| assistant text | assistant content | assistant text block | output text |
| tool call | `tool_calls[].function` | `tool_use` | function/tool call item |
| tool result | `role:"tool"` | `tool_result` in the next user message | function/tool output item |
| standing frame | system message | top-level `system` | instructions/input prefix |

View-time repair is deterministic and attributed. Semantic content is never
silently dropped; if it cannot be represented honestly, the model attempt
fails operationally and `due` remains. Provider rejection is likewise
operational and never authorizes silent content removal; provider-native
complete-request fit is a separate deferred gate. OpenAI Responses uses
`store:false`. Provider authentication and configuration are specified in
[docs/layout-and-config.md](docs/layout-and-config.md).

## Tool Access

Every model-authored act other than reply content is a tool call (I5); tool
reach and provider disclosure are separate authorities (I11).
Enforcement strength is explicit per adapter class:

- `run`, pipe-backed process sessions, and stdio MCP are owner-trusted process
  reach under Galatea's OS identity until OS confinement exists.
- Streamable HTTP MCP is an owner-trusted remote endpoint; it shares protocol
  semantics with stdio MCP, not a trust mechanism.
- Path-string `fs_*` tools stay absent: a path check cannot enforce
  filesystem authority, so bounded filesystem reach waits for an OS-backed
  boundary. The boundary contract is [docs/sandbox.md](docs/sandbox.md).
- Built-in tools (memory, status, wake, skill, spawn) are App-owned
  policy reached through tool calls, not Core concepts. Exact `recall` is
  built in and cannot be hidden by external tool policy (I9).

Spawn is a joined, depth-bounded effect: the parent attempt opens before a
fresh scratch child is created; the child receives only its authored brief and
optional context, runs with separate genesis, semantic history, and curated
memory in its own transaction domain, and returns only after it rests, its
output is collected, and local cleanup completes. Spawn is delegation, not an
isolation boundary: the child reuses the parent's already activated model and
external bindings in the same unconfined process. Failure after attempt opening is
`Uncertain` unless non-execution is proven, and recovery follows G4.
Availability and quotas may vary without changing Core's tool-call semantics.

Tool-entry configuration, `run`/session mechanics and their operational
limits, and MCP mounting are specified in
[docs/layout-and-config.md](docs/layout-and-config.md).

## Non-Goals And Honest Limits

Galatea does not promise:

- true model prose, verified tool claims, or access to model internals;
- exactly-once external effects, automatic compensation, or blind retry of
  uncertainty;
- perfect recall by the model merely because history remains reachable;
- semantic approval, completion judgment, hidden summaries, or runtime
  persona;
- shared writable history, generic workflows, supervisors, agendas,
  mailboxes, or implicit parallelism;
- writable history forks or point-in-time rollback of a world that has
  already observed effects;
- immediate revocation of already admitted effects;
- protection from a malicious provider, tool adapter, kernel, owner, or
  compromised host;
- infinite capacity. Semantic admission is lossless-or-stop; complete protocol
  observations fail on overflow, while adapter-specific diagnostic views may
  truncate only when the loss is explicit.

Provider/model drift, transport identity, OS confinement, proactive bit-rot
scrubbing, durable timers, and total spend/store/process quotas remain explicit
boundary concerns rather than claims of the Semantic Core.
