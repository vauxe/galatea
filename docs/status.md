# Implementation status

This page records implementation gaps, compatibility and deployment limits, and verification boundaries.
[Architecture](../ARCHITECTURE.md) and subsystem documents own the contracts and behavior descriptions.
Git history records changes. Keep this page understandable from a fresh checkout.
Update this page when a gap or qualification boundary changes.

## Design transition

The store uses format 12. The host protocol uses version 5.
Clients reject missing or incompatible host versions.
Stores require the exact current schema and store format version.

No automatic migration or importer exists; incompatible stores are rejected without modification.
Retain the matching build for old history, or select a fresh data directory.

## Refactor acceptance

The M1–M9 implementation checklist and automated gates are complete for code revision `7573007`.
Overall refactor acceptance remains open: the reduction in unnecessary complexity has not been established.
The 47 implementation reviews below do not prove that broader goal.
The final changes after that revision are documentation only. This inventory preserves the original requirements from
Claude session `1853acd7-fd22-4873-b691-a59e1946bc77`, including the subsequent decisions to remove durable shell
and custom key bindings, retain Avatar, reduce configuration, and use plain English.
The user requires solo execution and local commits without pushing.
The working checkout is the shared `refactor/m1-surface` branch.

An item is **unreviewed** until its implementation and acceptance have been checked against the original requirement.
**Partial** means a confirmed implementation gap remains. **Implemented** means structural review is complete
but required execution evidence is missing. **Verified** requires the implementation location, reviewed revision,
and relevant test or manual evidence. Record those beside the item when its state changes.
Retain every identifier and criterion, including verified items, until the entire refactor is accepted.

The full structural review is recorded below. Implementation choices resolve the original sketches against
actual consumers, orthogonal state, resource ownership, and the current user-supplied documentation rules.
They preserve behavior except for the explicitly authorized feature/configuration removals.
The dispositions after the tables explain retained representations; they are not hidden deferrals.
Final verification on 2026-11-13 used SDK 10.0.403 and fresh fixture stores:

| platform and command | result |
|---|---|
| macOS arm64: `dotnet run --project tools/Build -- --target check` | Passed lint, locked restore/build, all 11 project/kind runs: 1,477 passed, 30 skipped. |
| Linux arm64 container: FAKE `source-check`, `unit`, then `full`, from an archive of `7573007` | Passed source enforcement and all 11 project/kind runs: 1,505 passed, 2 skipped, including PTY and Linux process fixtures. |
| Documentation and source audit | 31 English documents have no broken local links/anchors; changed tests retain case names and assertion calls; compatibility remains store 12 / protocol 5. |

The history-edit fixture's layout race was fixed without removing assertions and passed five repeated journeys at both viewport sizes before the full gates.
On 2026-11-13 the user explicitly waived real-terminal manual acceptance for this refactor.
This supplies no physical-terminal evidence; platform, live-provider, native/GPU, and real-Docker qualification limits below remain unchanged.

### Open complexity acceptance

The original goal is lower maintenance cost through fewer unnecessary mechanisms, repeated definitions, and exposed options.
Passing tests and smaller functions establish behavior and structural properties; they do not establish that overall cost decreased.
A review of added indirection, repeated panel setup, and asynchronous test scaffolding remains required.
Do not close that review by reducing physical lines alone.

The takeover comparison, `051d41e` to `7ba176a`, adds 2,534 production-code lines, 11,790 test lines, and 193 build-tool lines.
Of the production increase, 602 lines are blank and 307 are namespace, import, or module declarations.
The asynchronous-test commit `fe6afec` accounts for 11,358 of the test-line increase; excluding whitespace and comments,
its F# token count increases from 608,538 to 619,026 (about 1.7%). These counts identify expansion, not its maintenance value.
Across the full refactor, `385e5e6` to `7ba176a`, production code increases by 1,741 lines.
The earlier overall-completion statement was too broad; implementation and regression completion remain valid.

### M1 Surface and deployment facts

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M1.1 | Remove unused Store members, test-only paired APIs and constructors, obsolete configuration aliases, and removed-option compatibility messages. Check references across the repository. | Verified. `56acb77`, `82a0721`, and `a30b2bf` remove the unused Store surface, paired provider test APIs, old aliases, and dedicated removed-option messages. Repository reference searches find no remaining production consumers; provider fixtures now own their helpers. |
| M1.2 | Keep user and deployment facts configurable; move internal safety and scheduling limits into constants with a concrete owner. Review each retained key and its consumer. | Verified. `ConfigDto` retains provider/credential/endpoint facts, tool authority, paths, mounts, presets/plugins, sandbox selection, and two disk capacities. `HostLimits`, `ExecutionLimits.defaults`, and `ApprovalLimits.defaults` own fixed safety/scheduling bounds. Every retained section has a validator and a concrete activation consumer; see the configuration disposition below. |
| M1.3 | Keep appearance, color, simple symbols, and Avatar preferences. Remove customizable bindings and fixed internal preference knobs. Verify the fixed shortcut table and preference validation. | Verified. `ClientPreferences` accepts only appearance, color, symbols, and Avatar. `TerminalKeys` owns fixed bindings; footer fields and copy-on-selection are fixed. Preference/key tests cover removed fields and aliases. Acceptance documentation no longer asks for user-reassigned shortcuts. |
| M1.4 | Replace durable shell workers and restart recovery with host-owned in-memory command sessions. Remove worker protocols, state files, launch modes, and obsolete codecs. Verify shutdown, output bounds, stale handles, and retained tool operations. | Verified. `ShellCommands` owns in-memory commands and their bounded pipes/process cleanup. Worker files, entry mode, environment variable, state codecs, reconciliation, and backup evidence directories are removed (`cb50e3a`). Shell/host-execution fixtures cover stale handles, output bounds, stdin/EOF, termination, and owner shutdown. Platform qualification remains in Verification. |
| M1.5 | Keep implementation gaps in this page and move the Avatar research log outside committed subsystem documentation. | Verified. `1c43b1d` removes historical status prose and moves the Avatar research log out of tracked documentation. Tracked-file/reference searches confirm its absence. This page retains current gaps and the active acceptance inventory. |

### M2 Strict boundaries

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M2.1 | Share one strict JSON kernel between Runtime and App. Separate structural decoding from pure semantic validation and preserve JSON error paths. | Verified. `Runtime.StrictJson` owns strict structural decoding, absent/null validation, nested paths, and tagged dispatch. App DTO validators perform pure semantic mapping. Strict JSON and configuration/protocol fixtures cover nested wrong-type and required-member paths. |
| M2.2 | Use shared converters for closed sets and for open sets that retain unknown values. Audit both round trips and invalid values. | Verified. `WireValueConverter` shares string read/write behavior; closed values validate keys and open wire sets preserve unknown names. Round-trip/invalid-value fixtures cover both. The 15 attribute adapters retain only typed key mappings; see the converter disposition below. |
| M2.3 | Decode configuration into typed DTOs and return validation errors. Cover empty objects, invalid types, unknown fields, duplicate fields, required members, and explicit null. | Verified. `ConfigDto` and `Config.validate` replace exception-driven field traversal (`777e77d`). `HostConfigurationTests` cover empty objects, missing required members, wrong types, unknown/repeated fields, explicit null, and semantic JSON paths. The parser contains no `invalidOp`. |
| M2.4 | Decode client requests and host replies strictly by their tagged shapes. Apply the agreed absent/null rules and keep one protocol-version definition. | Verified. `Protocol`/`RequestWire` and `ClientProtocol`/`NotificationWire` dispatch strict DTOs by tag. Request encoding and `HostJson` omit absent option members; nullable edit fields have explicit contracts. Request/reply tests cover duplicate, unknown, missing, and null members. `WireProtocol.version` is the only version definition. |
| M2.5 | Migrate remaining Runtime boundary validators and remove duplicate member checks, obsolete JSON helper groups, and replaced converters. Worker-state decoding is removed with M1.4. Provider codecs retain their external API compatibility policy. | Verified. `GoalTool`, `UserQuestions`, `HostExecutionRequest`, and approval decisions use strict DTO decoding and pure validation. Production `ClientJson` and replaced member-check helpers are gone; test-only JSON inspection remains in fixtures. Worker-state decoding was deleted; external provider codecs retain their documented tolerant-field policy. |

### M3 Failure values and exception boundaries

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M3.1 | Return typed expected failures from decisions and preserve them to the App boundary. Keep recoverable transaction rejection separate from fatal stored-data corruption. | Verified. `DispatchError`, `Dispatch.propagate`, `Store.TransactDispatch`, and Runtime planning preserve stale-request/budget/rejection identity where dispatch branches on it. Public Store and notification boundaries format errors for App. `StoreFailure` remains fatal and rolls back. See the error-boundary disposition below. |
| M3.2 | Audit caller-supplied values so invalid input produces refusal instead of a fatal store failure. Remove ambiguous duplicated requirement helpers. | Verified. `Dispatch.rejectOnError` names caller-input refusal; `Stored.corruptOnError` names stored-data/invariant failure; `Invariant.hold` names bugs. Input, control, Unicode, approval, and transaction tests verify refusal without poisoning the Store, including successful writes after rejection. |
| M3.3 | Catch concrete I/O failures at their owning boundaries. Restrict catch-all handling to justified lifecycle boundaries. Unexpected tool exceptions remain failures. | Verified. Concrete JSON, file, process, and transport catches remain at their owners. Unexpected tool execution exceptions become `CallOutcome.Failed`. The reviewed catch-all inventory names operation/lifecycle and cleanup/rethrow boundaries; it is enforced by `lint`, not inferred from a passing application test. |
| M3.4 | Check the original zero `InvalidOperationException` catches target and restrict catch-all handling to an explicit, current allow-list. Enforce the accepted rules with source checks. Verify error identity, rollback, and failed-I/O behavior. | Verified. `SourceConventionTests` restricts `InvalidOperationException` catches to six named BCL boundaries. `SourceChecks.fsx` parses patterns and checks 139 reviewed catch-all handlers in 49 files, including stale entries. A temporary unreviewed catch was rejected by the real FAKE target. The literal zero-catch proposal is refined as described below. |

### M4 Typed state and stored records

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M4.1 | Represent closed approval, worker, dialect, Session activity, cancellation, and Goal states with typed cases and explicit stored keys where applicable. Account for worker removal under M1.4. | Verified. Core approval, Session state/activity, provider dialect, cancellation, and Goal values use typed cases and explicit stored keys (`641e874`, `1dd2377`, `f176608`). Worker state disappears with M1.4. Serialization and state-projection fixtures reject invalid stored cases and exercise round trips. |
| M4.2 | Replace the original flag/sentinel control representation with explicit state and named cancellation operations. Remove duplicated predicates. Verify pause, stop, cancellation, and dispatch combinations. | Verified. `SessionState` is a closed projection; `ControlState` owns `cancelAll`, `cancelsEverything`, and `permitsDispatch`. `SessionStore.decideControlState` is pure. Independent manual/budget pause facts are deliberately retained rather than collapsed into an exclusive state; see the control disposition below. Control/dispatch/recovery fixtures cover their combinations. |
| M4.3 | Resolve the original host-permission representation against the implemented unrestricted-host and Docker boundaries. Record any scope adjustment and verify that typed authority cannot widen execution access. | Verified. `HostExecutionRequest` accepts explicit unrestricted host authority only; Docker owns restricted execution scope. The proposed `Scoped` host branch is removed with native resource sandboxing, not added as an empty case. Host-execution and binding tests reject restricted requests and prevent child authority widening. |
| M4.4 | Compose turn requests from shared typed values instead of duplicated fields. Use typed metadata records and one codec instead of positional metadata construction. | Verified. `TurnRequest` now composes `ModelRequestRecord` as `facts` with conversation/envelopes; read properties project that single value. Stored metadata uses typed records and one codec (`StoreMetadata`). Request reconstruction, image policy, compaction, provider, and recovery fixtures retain their values and assertions. |
| M4.5 | Centralize persisted JSON paths, ID parameters, payload reads, and scalar helpers. Do not write debug formatting as stored state. | Verified. `Database` owns ID parameters, payload/scalar helpers; `StoreMetadata` owns typed records and codecs. No debug formatting writes stored state. `MetadataPathTests` checks literal SQL JSON paths against those records; the path-constant proposal is resolved by this executable agreement check, as described below. |
| M4.6 | Keep one unpublished storage change at format 12. Verify strict records, backup, retention, recovery, and incompatible-store rejection with fresh temporary stores. | Verified. `Schema.formatVersion` is 12. This closure changes no SQL, stored codec, or `ModelRequestRecord` shape. Serialization, backup, retention, interruption/recovery, and incompatible-store fixtures use temporary stores; no user data or migration is introduced. |

### M5 Tool knowledge and protocol

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M5.1 | Prepare each tool Call once and reuse its typed resources and execution closure through authorization and execution. Test preparation refusal and failure. | Verified. `ToolAdapter.prepare` returns typed resources and a run closure. Authorization retains that exact prepared closure through execution. Admission and recovered/physical execution remain separate preparation boundaries, verified by preparation-refusal/failure and changed-adapter tests (`6918955`); see the preparation disposition below. |
| M5.2 | Build Call summaries in the tool owner and carry them over the protocol. The original proposal includes a closed presentation category plus action and target; compare the implemented contract with those requirements and record any adjustment explicitly. | Verified. Tool-owned summarizers produce `CallSummary` and the host projects bounded `ToolSummary` fields. `ToolSummaryTests`, projection tests, and strict reply fixtures cover action/subject/outcome/detail. An unused closed presentation category is deliberately omitted; see the summary disposition below. |
| M5.3 | Render summaries generically in Tui. Remove tool-name-specific argument interpretation and obsolete tool formatting. Audit remaining JSON access and isolate generic fallback or retained metadata handling. | Verified. `ToolPresentation` renders host summaries generically. Its generic JSON fallback is the only tool-body JSON formatter; transcript modules do not interpret tool arguments or branch on tool names. Separate client query/retained-metadata decoders remain at their own boundaries. |
| M5.4 | Keep protocol version 5 and one definition. Verify strict absent/null behavior, reply shapes, and compatibility rejection end to end. | Verified. `WireProtocol.version` remains 5. Strict request/reply fixtures and in-process/HTTP/PTY journeys cover absent/null fields, summary reply shapes, version handshake, and rejection of incompatible clients. |

### M6 Pure decisions and decomposition

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M6.1 | Separate reads, pure decisions, and writes in prepared controls, turn commit, compaction completion, and history cleanup. Keep transactional reads and writes together and verify rollback and recovery. | Verified. `SessionStore.decideControlState`, `Admission.items`, `CompactionStore.completedSummary`/`retainSummaryUsers`, and `RetentionStore.payloadPlan` separate decisions from effects. Callers retain transactional reads/writes and commit ordering. Runtime control, rollback, interrupted-turn, compaction, and retention suites pass during editing. |
| M6.2 | Move capture caches, content enumeration, and read caches from Store into concrete resource owners. Preserve the Store member API and bounded lifetimes. | Verified. `ContentState.fs` owns capture tokens, count/byte eviction, verified read caching, and the disposable content enumerator (`6494157`). Store keeps its member API and lock order. Capture eviction, directory/Session binding, and retention-protection fixtures pass. |
| M6.3 | Assemble AgentHost in dependency order and give constructed resources explicit shutdown owners. Remove mutable forward wiring. | Verified. `AgentHost.runConfigured` constructs dependencies before subscribing typed host events and starting work. The two mutable forward callback assignments are removed. The subscription, provider scope, Runtime/transport tasks, shell, and MCP mounts have explicit shutdown owners. Host lifecycle, approval, startup failure, and multiple-client fixtures verify assembly and cleanup. |
| M6.4 | Separate MCP HTTP, shell execution, and approval review decisions from their I/O loops. Unify genuinely duplicate bounded reads; review the original `/proc` merge proposal against the distinct readers before treating it as resolved. | Verified. `BoundedIO` owns shared bounded stream reading. MCP separates JSON-RPC classification/session validation from HTTP/SSE loops; shell commands own pipe/process state; review separates response/decision validation from provider/inspection rounds. The original session explicitly dropped the `/proc` merge after finding four readers with distinct purposes. |
| M6.5 | Give panel variants a discriminated union and focused state/update/view modules. Consolidate the three editor maps and duplicated page/panel action plumbing while preserving covered-page and per-conversation drafts. | Verified. `a7ecd46` and `b771bb5` establish `PanelState`, focused view modules, `ClientPanelUpdate`, one `EditorKey` store, and one `PanelOwner`/`PanelAction` route. Workspace reference pickers retain both browsing and search. Existing panel, covered-page, draft, capture, settings, and navigation assertions are preserved. |
| M6.6 | Split client updates by message family and call direct handlers instead of redispatching synthetic action events. Preserve feedback and request invalidation. | Verified. `ClientState` dispatches action, Session, history, workspace, metadata, configuration, and question families to direct handlers. `ClientTransition` owns preparation, navigation, Git refresh, and presentation. Remaining recursive action handling is the explicit dynamic command/page-action list, not synthetic notification redispatch. |
| M6.7 | Keep TerminalClient to assembly and its event loop. Split transcript Markdown classification, layout, and selection/scrolling responsibilities. | Verified. `TerminalClient` assembles owners and runs them; `TerminalClientRuntime` owns events/effects and `TerminalClientView` prepares frames. Transcript source/types, Markdown classification, layout, and selection/scrolling are separate modules. Source maps and transcript/layout/interaction fixtures follow those boundaries. |
| M6.8 | Review functions against the original approximate 200-line size target. Decompose by decisions and data flow; mechanical relocation alone does not satisfy this criterion. | Verified. Syntax-tree review finds no application decision binding above the approximate target except 201/202-line lexer/status functions. The three larger Terminal library lifetime/drawing bindings and two Avatar asset-import bindings remain in the explicitly retained scope; see the size disposition below. Large client dispatch/render/assembly functions have been decomposed by data flow. |
| M6.9 | Pass client regression and PTY journeys, then perform the required real-terminal acceptance. Record OS, terminal, build, and tested journeys. | Verified. Automated client/PTY journeys are included in the final platform gates. The history-edit fixture awaits committed picker/notice geometry before dismissal and passes five repeated runs at both viewport sizes. The user explicitly waived real-terminal manual acceptance on 2026-11-13; physical terminal qualification remains outside this refactor's acceptance scope. |

### M7 State and resource owners

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M7.1 | Commit client state on one event loop through a bounded Channel. Deliver worker results and view feedback through that owner; verify producer backpressure, ordering, cancellation, and shutdown. | Verified. `UiApp` owns the bounded mailbox; `ClientRun` has one snapshot assignment. Worker results await admission, and view feedback uses `ViewChanged`/`ReadersPrepared` through the same pure transition. Mailbox/owner/lifecycle fixtures cover backpressure, ordering, cancellation, blocked effects, and shutdown. |
| M7.2 | Remove whole-state reconcile traversals and single-flight helper classes by assigning updates to their concrete state owners. Preserve selection, unread state, focus, layout, and late-result identity. | Verified. `23b2fcf` replaces whole-state diffs with explicit conversation presentation targets. Reader layout visits current frame targets; `ClientEditors` owns draft feedback/lifetimes. Reconcile traversals and single-flight helper classes are removed. Selection, unread state, deferred projection, layout, and stale-result fixtures pass. |
| M7.3 | Make request handling task-returning and Git queries asynchronous. Audit Avatar worker blocking waits while retaining Avatar. Await real physical completion without blocking the UI owner. | Verified. `ClientHandlers.request` returns Tasks and Git labels use asynchronous bounded reads. Avatar pipe waits run off the UI owner; child GPU calls retain their required OS-thread affinity, while parent rendering runs in its render worker and disposal joins physical work. Avatar worker/late-frame/cleanup fixtures cover failure and cancellation; native/GPU code is unchanged. |
| M7.4 | Give Store-change waiting one owned mechanism and replace busy polling with completion signals. Verify changes during sampling, independent waiters, cancellation, and claim/registration races. | Verified. `ChangeSignal` owns generation capture before authoritative sampling. Store event notifications and async waits share that producer. `Execution.WaitForIdle` awaits completion rather than polling `IsBusy`. Signal, scheduling, registration-race, independent-waiter, and cancellation fixtures cover wakeups. |
| M7.5 | Give MCP connections and transports explicit idempotent resource lifetimes. Review existing concrete owners before adding disposal interfaces or wrappers. | Verified. MCP `Connection`/`HttpConnection` and owned stdio transport centralize idempotent close, pending-call failure, session expiry, and physical cleanup. Functional adapter records retain explicit dispose callbacks; no unused disposal facade is added. MCP concurrent-close, hanging-call, failed-startup, and cleanup-error fixtures verify ownership. |
| M7.6 | Audit every Tui lock against the original zero-shared-state-lock goal, excluding terminal-device I/O. Give remaining mutable state a concrete owner; justify any required cross-thread I/O synchronization explicitly. | Verified. `7d080d2` removes sender and shell shared-state locks through Channel completion, per-pipe captures, and one preview consumer. The two remaining Tui lock sites belong to the bounded shared glyph-cache owner. This documented exception protects one budget across immutable parallel readers; no UI callback, rendering, or I/O occurs inside them. |
| M7.7 | Pass lifecycle and multiple-client tests, plus the real-terminal journeys required by M6.9. Check reconnect, blocked effects, exit, and late callbacks. | Verified. Automated lifecycle/multiple-client cases cover reconnect, blocked sends/effects, late callbacks, exit, physical completion, and shared Session history. The user explicitly waived the manual journeys on 2026-11-13, as recorded in M6.9. |

### M8 Native asynchronous tests

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M8.1 | Use native asynchronous test bodies for task-returning operations. Remove blocking task waits in test bodies and the dedicated-thread compensation runner. | Verified. `testCaseTask` with native F# tasks replaces blocking task bridges throughout tests. `TestSupport` no longer creates dedicated threads or rewrites synchronous test cases. Repository searches find no test-body `GetAwaiter().GetResult`. |
| M8.2 | Await asynchronous helpers, callbacks, gates, deadlines, and cleanup. Preserve assertions, all fixture inputs, test kinds, sequencing, and cancellation/error identity. Audit discarded Tasks, including higher-order helper calls. | Verified. Async helpers, gates, callbacks, deadlines, and cleanup are awaited. `withAsyncCleanup` preserves finally behavior and `throwsTask` preserves exception identity. `657962b` fixes the omitted higher-order helper await. Fixture/assertion inventories and test kinds/sequencing are preserved; current request-composition edits retain all literals and assertion calls in 23 changed test files. |
| M8.3 | Retain only justified synchronous process entry, bounded setup, and intentionally blocked native/I/O fixtures. Verify continuation progress without dedicated-worker compensation. | Verified. Remaining synchronous waits belong to process entry, bounded Git setup, synchronous Store callbacks testing lock release, or deliberately noncooperative process/native/I/O fixtures. Task results are read only after completion. Terminal CI includes a one-worker lifecycle check without dedicated-test-thread compensation. |

### M9 Configuration and documentation

| ID | Required result and acceptance | State and evidence |
|---|---|---|
| M9.1 | Recheck retained configuration against M1.2, including capability overrides, resource limits, and `local.enabled`. Record each concrete user/deployment need or a justified adjustment to the original removal proposal. | Verified. The retained-key review matches M1.2. Capability overrides support custom endpoints and model-specific behavior absent from metadata. `local.enabled` independently disables client file access/instruction loading even with a configured root; removing it would change an authority control. Fixed resource bounds remain constants. See the configuration disposition below. |
| M9.2 | Keep design, external contracts, operations, and implementation gaps with one owner each. Compress the terminal guide without losing behavior or navigation. Check local links and agreement with code. | Verified. Root entry/policy documents link to owning design, external contracts, operations, and status. The terminal guide is reduced from 593 to 317 lines in this closure, preserving controls and linking component acceptance. Removed binding and runner descriptions are corrected. Local English-document links/anchors pass. |
| M9.3 | Resolve the original move of client architecture into `Tui/README.md` against the current documentation ownership rules. Record and justify the selected organization instead of silently treating the move as complete. | Verified. `docs/client-architecture.md` remains the owning contract required by the current user-supplied AGENTS guide. `Tui/README.md` is its source map and links to it. This current documentation authority supersedes the original physical-move sketch without duplicating or dropping the contract. |
| M9.4 | Keep the six implementation principles in AGENTS and move detailed testing procedures to their owner. Use plain English and update all runner descriptions after M8. | Verified. AGENTS contains the six implementation principles; `docs/testing.md` owns runner/process procedures. AGENTS, testing, source maps, and client acceptance describe native async fixtures and the actual runner. Plain-English rules replace STE100. |

### Reviewed implementation choices

The original user requested the simplest correct design from current code, and the current workflow requires concrete consumers for APIs and configuration.
The following are implementation choices under that direction, rather than additional product features or postponed refactors.

- **Configuration (M1.2/M9.1):** The original M1 handback explicitly corrected the proposal to remove capability overrides; the subsequent work retained them.
  Provider kind and model name cannot determine private endpoint support for schemas, replay, adaptive thinking, or image detail.
  `Config.validateCapabilities`, provider request renderers, and model-capability tests are concrete consumers.
  The proposed root-implies-enabled change is also rejected: the root chooses a read ceiling, while `local.enabled` independently disables host file operations and workspace instruction loading.
  Both are deployment/authority facts. Internal queue, retry, timeout, response-size, and scheduling bounds are constants.
- **Converters (M2.2):** Keep one `WireValueConverter` and the 15 type-attribute adapters containing only key mappings.
  Structural input DTOs use `StrictJson`; these adapters share all actual JSON read/write logic.
  A reflection-based converter factory would add a registry and construction machinery without another consumer or removing domain key definitions.
- **Failure boundaries (M3):** Preserve typed dispatch errors through the decisions that branch on them; public Store and notification APIs format text at their boundary.
  Do not add public error categories that no App consumer handles. Expected validation returns values; transaction rejection rolls back and corruption stays fatal.
  The literal zero `InvalidOperationException` catch target is refined to forbid expected-business-failure throw/catch paths.
  Six allow-listed source files still require concrete BCL catches for malformed Unicode or process-state races. Reviewed cleanup/rethrow handlers are allowed alongside operation/loop owners.
- **Control facts (M4.2):** Manual pause, budget pause, stop, end, and pending compaction are independent persisted facts.
  Raising a budget must not clear manual pause; Resume must not clear budget pause. An exclusive state would lose valid combinations or encode their cross-product.
  Keep those facts, the closed `SessionState` projection, pure control decisions, and named cancellation/dispatch predicates. Do not change format 12 to rename a valid representation.
- **Stored paths (M4.5):** Typed metadata records and `MetadataPathTests` check agreement with literal SQL paths.
  Keep SQL readable instead of introducing a second constant vocabulary that duplicates record member names.
- **Tool preparation and summaries (M5):** One prepared closure spans each authorization/execution attempt.
  Admission needs resource claims before persistence; dispatch/recovery must prepare against the current adapter, and retained-history summaries must work without a live delegate.
  Do not keep an unbounded delegate cache merely to claim one parse across these different lifetimes.
  Tool owners retain argument knowledge; `action`, `subject`, `outcome`, and `detail` serve actual generic rendering.
  No renderer consumes the proposed extra closed presentation category, so it is omitted.
- **Function size (M6.8):** The approximate 200-line target applies to decomposed application decisions.
  The 201-line lexer and 202-line status formatter meet that approximate target.
  The original M6 handback explicitly excluded the Terminal library; its larger drawing, native startup, and event-loop lifetime bindings remain there.
  Avatar was retained for small error/wait changes, not an asset-import rewrite; its two larger staged CPU importers remain unchanged.
- **Resource interfaces and locking (M7):** MCP adapters already expose concrete owners through functional records with explicit disposal.
  Keep those tested lifetimes instead of adding unused `IDisposable` facades.
  Keep synchronous GPU-affinity/process-entry/disposal boundaries off the UI owner.
  The two short glyph-cache lock sites are an explicit exception to the blanket zero-lock sketch: they preserve one shared retention budget across immutable parallel readers.
- **Document location (M9.3):** The current user-supplied AGENTS guide names client architecture as an owning document under `docs/`.
  Retain it there and keep the Tui README as a source map. Moving it would contradict that later instruction.

### Final acceptance

Close each row only with evidence for its own criterion and the reviewed code revision.
The affected tests, complete macOS `check`, Linux `source-check`/`unit`/`full`, document links, compatibility versions, and final diff review are complete for the revision above.
An implementation change invalidates earlier evidence for the behavior it affects.
Document-only changes require the checks in [AGENTS](../AGENTS.md#build-test-and-run), without another application build.
Do not report overall completion while any row is unreviewed, partial, or awaiting required acceptance.
The user's explicit manual-acceptance waiver above removes that gate for this refactor only; it supplies no manual test evidence.
Record a scope adjustment with its reason and authority; a proposed or deferred adjustment stays open.

## Runtime and storage

- Root Sessions support rewind and fork at retained initial user-message boundaries.
  Both create a successor path that references an earlier prefix; previous paths remain stored.
  Navigation to abandoned paths and path-metadata collection remain unimplemented.
  A query-work fixture checks that unrelated Sessions do not increase selected-path traversal work.
  A fork can also select the current prefix when tool pairing is complete.
  Mid-turn guidance cannot be selected independently.
  Double Esc and `/rewind` open the turn picker; `/fork` branches the current conversation.
  With no active interaction, Esc interrupts running work and preserves the draft.
  Pause, Resume, Stop, and Compact execute directly; Close retains confirmation.
  Accepted prompt edits restore complete text and saved attachments through scoped capture tokens.
  Unconfirmed edits remain in the turn picker; repeating `/fork` confirms an unconfirmed fork without creating another branch.
  Prepared image parts cannot currently be restored into the composer.
  Keyboard fixtures provide automated evidence; human real-terminal acceptance remains separate.
  Missing retained source data prevents selection instead of reconstructing it from a later summary.
  File rollback, workspace snapshots, and branch merging remain outside these controls.

- Dispatch and work queries read execution facts in single transactions, independently of display labels.
  Session notifications are coalesced before snapshot construction; unchanged scheduler visits emit no update.
  Context-estimation fixtures compare native replay costs with an independent pairwise span oracle.
  End-to-end latency and allocation improvements remain unmeasured.
- Operations can outlive their deadlines. Runtime tracks occupied capacity but cannot guarantee that external work stops.
  Bounded shutdown waits report unfinished work; they do not prove cancellation completed.
- Real Docker command termination is unqualified.
  After a Session ends, its model tools cannot collect remaining shell output.
- Shell command sessions live in backend memory. A restart ends every command and discards its output.
  macOS and Windows shell execution terminates the process tree without descendant containment and remains unqualified.
- Backups preserve history, content, and notes, not workspace contents or external process state.
  Shell commands end with the backend, so backups hold no shell state.
- Compaction uses actual summary size to retain complete user originals within the retention target at the latest eligible complete boundary.
  Summaries use model output and content limits.
  Diagnostics expose planned sizes, installed retention counts, completion status, and invocation duration.
  Scripted fixtures check budget accounting and preservation; real-model task quality and cost improvements remain unqualified.
- Goal completion records model judgment. Checks and reviews do not lock shared files or certify their future state.
- Content collection waits for active preparation and unsettled work to finish.
  The optional content capacity limit refuses new bytes while protected objects occupy that capacity.
  It does not bound database metadata, notes, or unavailable files awaiting deletion.

The provider name `openai-chatgpt-lite` and capability `legacy_chat` are rejected.
Use `openai-chatgpt` for subscription access. `openai-chat` endpoints must accept developer instructions and `max_completion_tokens`.

## Tools and providers

- Explicit DeepSeek Chat and Responses kinds share the existing codecs with provider-specific instruction, token, and thinking rules.
  Local protocol fixtures cover request rendering, streaming, and retained thinking; live-provider behavior remains unqualified.
  DeepSeek beta strict mode and server tools are not implemented.

- Shared authorization wraps all activated tools. Backend policy selects allow, deny, review per invocation, or explicit task authority.
  MCP tools default to individual review; built-ins retain their configured authority.
  Root task grants survive compaction. Children inherit them; root Stop, root Close, backend restart, or changed authority prevent reuse.
  Generic task grants cover the configured tool's complete service boundary, not inferred per-file or per-recipient restrictions.
  Service-specific narrower grants and automatic Docker resource reconfiguration remain unimplemented.
  Review and manual approval share the existing cancellation, provider-budget, presentation, and atomic-consumption lifecycle.
  Durable review metadata stores each approval state under a stable key; the wire version is unchanged.
- Optional `tools.host_execution` adds review and backend execution within one Session-bound shell invocation.
  Host commands require explicit unrestricted account access; native resource sandboxing has been removed.
  Requests without `permissions: {"unrestricted": true}` fail decoding and cannot enter approval or execution.
  Docker Sandbox mounts and network policy define the fixed resource scope.
  Galatea binds a pre-created sandbox; automatic provisioning and per-Session sandbox selection remain unimplemented.
  `tools.approval` defaults to isolated model review; `user` retains manual approval.
  Review invocations use provider concurrency limits, budget reservation, and actual usage accounting.
  Ordinary and review providers share physical-task capacity; timeout does not free a still-running provider slot.
  Insufficient required context or invalid output prevents approval.
  Changed guidance or Goal definitions refresh model review within shared attempt, time, and token budgets; changes after final review refuse execution.
  Manual answers bind the exact action independently of later messages; pause delays consumption until resume.
  Requests expire on stop or backend restart. Host stdin and EOF receive independent review within the launch scope.
  Fixed reviewer operations inspect workspace files through directory-bound descriptors; normal inspection rounds do not consume retry attempts.
  Each review has fixed budgets of three evidence attempts, 90 seconds, and a 262,144-token reservation.
  Manual questions support complete bounded stdin and launch text through wire protocol version 5.
  Host bodies and approval reasons use payload retention; issued launch arguments remain protected until Session closure.
  Docker manages destination-based network policy; Galatea does not mutate those rules. PTY interaction remains unimplemented.
  Local fixtures exercise restricted-request refusal, stdin approval, reviewer inspection, denial, cancellation, Session boundaries, and host command control.
  Host execution fixtures pass on Linux arm64 in a container; macOS, Windows, Linux x64 outside CI, and live-model review behavior remain unqualified.
  Reviewer file inspection needs `openat2` (Linux 5.6 or later); without it, inspection fails and the review refuses execution.


See [provider contracts](providers.md) and the [tool interface](tool-interface.md) for supported behavior.

- Retained content reads and Goal observation citations now span all Sessions in the same store.
  `open` still requires a known digest or entry ID; it does not discover or search Sessions.
  Sandbox activation does not provision a read-only history mount.
  Direct live SQLite reads through Docker mounts remain unqualified, including WAL and shared-memory visibility.
- Workspace `open(path)`, `search`, and `apply_patch` have been removed.
  Use sandbox shell for text reads, searches, and edits, including `git apply` for unified diffs.
  `view_image` executes through the configured sandbox.
  Existing tool calls are not rewritten or replayed.
  Remove `search` and `apply_patch` from old selections; select `view_image` only when a sandbox is activated.
  Host application-data notes remain preserved; configure notes inside the sandbox workspace for model access.
  Local fixtures cover image reads through simulated Docker and explicit test-only host execution.
  They also cover bounded reads, cancellation, sandbox policy refusal, and image-capability refusal.
  Sandbox activation fixtures reject linked workspace and application-data paths, including linked ancestors, before invoking the CLI.
  Image fixtures cover decoding, GIF normalization, detail persistence, and Codex-compatible dimension budgets.
  They check output formats, JPEG quantization and 4:4:4 sampling, lossless WebP transparency, all eight EXIF orientations, and RGB ICC preservation.
  Resizing, orientation, and encoding use SkiaSharp; sampled pixels and encoded bytes can differ from Codex.
  The application does not implement a separate resampler or require pixel equality with Codex.
  The decoder still reduces 16-bit PNG channels to 8 bits before resizing; Codex retains 16-bit precision through resizing.
  Re-encoding retains readable original RGB ICC data without forcing sRGB conversion.
  Fixtures cover omission of unreadable source ICC metadata and propagation of encoded-container errors.
  EXIF orientation is applied to pixels; source EXIF metadata is not preserved.
  Image capabilities resolve automatically from a bundled catalog, with optional overrides and compatibility defaults.
  Fixtures cover model changes, unknown models, custom endpoints, and override precedence.
  The image tool always advertises optional detail; tool execution, request estimates, and providers share its selection rule.
  Remote catalog refresh is not implemented; bundled metadata changes with application updates.
  Codex Code Mode and environment selection arguments are not implemented.
  Real Docker workspace, network isolation, and image execution remain unqualified by those fixtures.

- Live-provider acceptance remains unqualified, including SIWC browser login, account eligibility, and subscription inference.
  Protocol fixtures do not establish backend acceptance or complete API feature parity.
  Fixtures cover native error classification, partial-stream failures, and accounting after restart.
  Request-size failures and confirmed context rejections have separate recovery behavior.
  Fixtures also cover split SSE byte order marks, repeated output indexes, malformed metadata with valid usage, and terminal-error diagnostics.
  Handshake fixtures distinguish failures before submission from uncertain HTTP fallback and WebSocket requests.
- Messages server-tool continuation through `pause_turn` is unsupported and fails explicitly.
  Optional server tools, Responses multiplexing, and `generate=false` prewarming remain unimplemented.
- `shell`, `delegate`, and `skill` schemas express per-operation fields through shared contract definitions.
  The retained content tool derives permitted top-level fields from its declaration.
  Adapters still validate field values and nested objects.
- Request diagnostics retain dispatch estimates and expose a client protocol query.
  Exact historical provider requests and a dedicated terminal diagnostics view remain unavailable.
- Structured questions support keyboard choice selection and free-text answers through a dedicated terminal panel and the client protocol.
  Real-terminal acceptance of this question panel remains unqualified.
- SIWC account selection, consent, model discovery, and sign-out use CLI commands and explicit registration files.
  Integrated TUI account controls and automatic model pickers remain unimplemented.
- SIWC credential transfer to self-hosted VMs has no dedicated import command.
  Browser sign-in requires a callback reachable on the browser's own computer.
  SSH and headless Linux login display [manual forwarding steps](operations.md#sign-in-over-ssh) without starting a browser.
  Real SSH forwarding and browser authorization remain unqualified.

## Client architecture

The [client architecture](../src/Galatea.App/Tui/README.md) and [terminal scope](terminal-client.md#scope) define required behavior and optional extensions.

- WebUI, separately packaged clients, and generated cross-language contracts are unimplemented.
  Framework replacement and language migration have no comparative benchmark; they remain conditional options.
- Protocol errors contain text and request correlation, without stable machine-readable error codes.
- Host approval and execution share one command entry with separate backend review state and execution results.
  Structured decisions survive reconnect and history loading; reviewer purpose is explicit metadata.
  Automated projection and terminal-frame fixtures cover updates, narrow layouts, retained decisions, and Color Off.
  Real-window acceptance of these approval views remains unqualified.
- History search matches serialized retained record text.
  Each request scans at most 128 records; a continuation cursor can accompany an empty result page.
  Paging sorts record identities before reading payloads and batches dispatched-input associations.
  Database selection cost still grows with retained history; no fixed history-read latency is qualified.
  Decoded-value search, external content bodies, and precise UI match locations remain unqualified.
- Binary or undecoded attachments expose only the latest loaded byte slice; completeness feedback across readers remains unqualified.
- Ordinary key events carry no reliable paste identity.
  Timing-based paste detection and folded-paste editing are outside the required scope.
- Shell output sharing has a message-size limit below the combined capture limit; oversized results remain local.
  See [user shell commands](terminal-client.md#local-shell-commands) for the limits and refusal behavior.
- Some generated labels still contain Unicode punctuation when simple symbols are selected.
  Glyph width, font fallback, contrast, clipboard interoperability, and accessibility require real-terminal acceptance.

### Terminal rendering and performance

See [terminal interaction](terminal-client.md) and [avatar rendering](avatar.md) for controls, resource limits, and build instructions.

- Loaded-history reflow and large tables can delay layout. Unsafe Markdown appends can trigger a full entry reparse.
  The glyph-cache budget does not bound loaded source text or all layout data.
- No fixed latency budget or stable end-to-end performance gain is qualified.
  Frame timing ends at output completion, not physical presentation.
- A blocked terminal can prevent escape-based mode restoration, even when operating-system terminal settings are restored.
  Cleanup defaults remain unqualified for terminals without mode reporting or private mode save and restore.
- Terminals without color-change notifications retain startup colors. IME composition still needs acceptance.
- Avatar settings are startup-only; the Interface panel preserves them but cannot edit them.
- Avatar presentation is terminal-only; experimental graphical windows and their command and configuration interfaces have been removed.
- Same-frame source and reconstructed-character captures are implemented, including asset fingerprints and separate pixel timing.
  A versioned profile supplies explicit indexed material roles, procedural HDR studio reflections, and optional filtered or multi-direction soft shadows.
  Optional pigment overrides replace baked texture lighting on uniformly painted surfaces while retaining texture alpha.
  Optional per-material diffuse bands provide tinted, filtered shape shading while retaining physical cast shadows and material reflections.
  Local comparisons cover Miku at 80×24 and 120×36, including fixed-frame Windows Terminal captures.
  These captures show a flatter facial treatment; they do not establish improved glyph reconstruction or full animated terminal acceptance.
  Authored facial shadow masks, external HDR environments, and local reflection occlusion remain absent.
  Premium collectible appearance remains an artistic qualification target, not an established equivalence.
  A local derived Miku asset applies bounded outer-hair normal smoothing; all other model bytes remain identical.
  Matched motion clips cover this refinement, but coarse silhouettes and painted texture shading remain visible.
- Local second-model checks cover Animasa Luka converted from the bundled MMD model into PMX.
  Conversion preserves vertex positions, normals, UVs, and triangle indices; all 31 material roles use explicit profile entries.
  Offline captures cover seven views and ten seconds of animation.
  Strong reflections expose coarse geometry and normal seams; this establishes compatibility, not premium appearance or MMD physics equivalence.
  Three optional expression names are absent, and this model has no secondary-motion profile.
- Single-map soft shadows still produce mottling around layered hair, neck, and collar geometry in the reference character.
  Optional sixteen-direction shadows reduce visibility error against a local independent ray reference in one fixed pose.
  This reference excludes material boundaries and translucent pixels; animated contact regions and other assets still require qualification.
  Finite emitter samples and depth-map resolution still limit contact precision and penumbra smoothness.
- Local Windows Terminal 1.24 captures cover 80×24 and 120×36 avatar grids with CaskaydiaMono Nerd Font at 16 points.
  All 803 candidate characters advance one cell; captured glyphs show no unexpected empty or missing-control matches.
  The packaged Fairfax templates still differ from the measured terminal coverage.
  Runtime font calibration and automatic font adaptation are unsupported.
  Temporal fitting bounds current-frame error while penalizing changes in the displayed reconstruction.
  Studio reflection integration runs during the native build; driver initialization and first submission still delay the first frame.
  Other font configurations, physical keyboard translation, and human IME operation remain unqualified.
  Cross-cell optimization and approximate candidate indexing are unimplemented.
- PMX loading supports SDEF but skips non-vertex Morphs; full MMD physics and animation import are absent.
  Explicit secondary-motion profiles supply fixed-step bone springs with bounded tip-to-capsule collision projection.
  Mesh collision, segment collision, and self-collision remain absent; conflicting constraints can retain intersections.
  Animation expects common Japanese bone and expression names; alternate naming and automatic rest-pose retargeting are unsupported.
- GPU submission and readback remain serial. Pipe transfers, selected snapshots, and UI composition still allocate.
  System-wide driver failures and operating-system I/O remain outside the renderer's bounded cleanup waits.

## Deployment limits

- Workspace configuration supplies only documented Session defaults and cannot activate providers or tools.
  Parent-directory discovery, project trust registries, and hooks are unavailable.
  Skills load from installed directories; plugin support is limited to the [tool contract](tool-interface.md).
- Delegation shares workspace directories and inherits tool selections; the parent coordinates concurrent edits.
- Shell uses the configured Docker Sandbox permissions, including writable `.git` when that directory is writable in the sandbox.
  See the [deployment checklist](../SECURITY.md#deployment-checklist) for mitigation.
- User `!` commands require the documented Linux [process-owner capabilities](sandbox.md#host-side-adapters).
  The Windows detached-process path compiles but lacks execution acceptance; macOS is unsupported for this path.

## Verification

[AGENTS.md](../AGENTS.md#build-test-and-run) defines automated checks.
They cover execution, persistence, recovery, tools, provider protocols, client state, and terminal behavior using fixtures and local processes.
Regression fixtures cover completion target mismatches, running-tool and waiting-Goal filters, and delegation argument refusal before dispatch.
Client fixtures cover independent history synchronization, search, and details, including requests sent through the general submission path.
Mailbox and client-owner fixtures cover producer backpressure, independent input capacity, preference coalescing, cancellation, and late results after shutdown.
Runtime signal fixtures cover changes during sampling and independent waiter cancellation.
Linux PTY checks exercise the real client with fixtures; they do not establish human visual acceptance.

| boundary | current qualification |
|---|---|
| Process and full-suite checks | Linux arm64 container and macOS arm64 fixtures. Windows requires execution on its own platform. |
| Test process ownership | Linux covers timeout, parent exit, detached descendants, and adopted exit reaping. macOS fixtures cover cleanup of process groups on command exit and timeout. Windows Job cleanup requires platform execution. |
| SIWC credential permissions | Unix exercised. Windows ACL creation and rejection tests require Windows execution. |
| Discovery permissions | Linux tested; Windows and macOS paths need platform acceptance. |
| Terminal output cancellation | Unix exercised; Windows synchronous I/O cancellation remains unqualified. |
| Native avatar | Local discrete GPU through WSL/D3D12. Windows and macOS execution remain unqualified. |
| GPU checks | Fitting oracle, synthetic scenes, fixed-sequence output comparison, and native-thread cleanup on that local environment. |
| Shell | Local process fixtures with a test Docker CLI. Real Docker deployment and termination remain unqualified. macOS and Windows execution paths are not qualified on their own platforms. |
| Providers | Fake servers and protocol fixtures. Earlier live runs predate the current code. |

These checks do not establish real-model recovery quality, task-quality gains, provider reliability, or physical terminal refresh rates.
Keep only qualification boundaries here; detailed measurements belong in separate run reports.
Referenced reports must be committed or published as accessible CI artifacts.

## Outstanding acceptance

Prioritize the selected operating system, terminal, provider, and enabled execution environment.
Use the [required terminal journeys](client-acceptance.md#real-terminal-acceptance) for local acceptance.

- Qualify live-provider compatibility, reliability, cost, and latency. Paid runs require separate authorization and a concrete budget.
- Compare Goal continuation and verification strategies through task evaluation.
- Qualify real Docker deployment and command termination.
- Run platform checks for each claimed operating system and GPU environment.
- Check startup, recovery, selection, copying, scrolling, resize during streaming, IME, clipboard, colors, focus, and readability in the selected terminal.
  Screen-reader support requires qualification for each claimed combination.
