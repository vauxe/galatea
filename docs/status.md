# Implementation status

The old execution loop and database format have been replaced on
`refactor/native-agent`. The unreleased schema numbering has been reset to 1;
earlier development stores are not migrated. The audit corrections below are implemented.
The [refactoring plan](refactoring-plan.md) still has
outstanding acceptance work; deterministic tests do not establish live-provider
compatibility or real-terminal usability.
[Architecture](../ARCHITECTURE.md) defines the design.

## Implementation overview

These subsystems are connected. Verification and deployment limits follow.

| area | behavior |
|---|---|
| execution | Session, Input, Call, and Attempt records; native model/tool loops; concurrent tools, exclusion keys, pending results, input during execution, and separate reply delivery |
| persistence and recovery | atomic receipts and commits, bounded history and content, interrupted-attempt recovery, fingerprint checks, reconciliation, cancellation, and paused backup restore |
| resource control | shared root budgets, reservations for unknown usage, provider capacity, deadlines, retries, and no-progress pauses |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket transports; native reasoning continuity, streaming, usage, retained images, and context-limit recovery |
| tools | scoped files and version-checked patches, durable Docker Sandbox shell, Skills and supported plugin components, versioned Skill copies, MCP, tool discovery, status, and recall |
| context | recorded instructions and notes, bounded request composition, compaction and fallback, retained exact content, retention, and portable backup |
| delegation and goals | concurrent child Sessions, independent file copies, briefs and steering, deferred reports and timers, goal continuation, executable checks, snapshot reviews, and evidence-bound outcomes |
| clients | shared executor with automatic startup and idle exit, JSONL stdio clients, bounded Unix sockets, authenticated HTTP input with principal-specific routing, durable file attachments, controls and queries, and a Hex1b terminal client through `Galatea.Protocol` |

The default TUI, `--request`, `open`, `serve`, `backup`, and `restore` are wired
through App. See [configuration](layout-and-config.md) and
[operations](operations.md) for commands and deployment settings.

## Shared local executor

The TUI, `open`, and `--request` connect to one backend per data store and start
it automatically when needed. The store lock selects the owner. A connection
handshake establishes readiness and supplies the client's default directory;
it does not change message identity. New local Sessions use that directory,
and existing Sessions keep their saved bindings. File authority follows each
Session unless configuration sets an explicit root.

Disconnecting a client leaves admitted work running. Automatic hosts exit when
no local clients or work needing execution remain, including future retries,
timers, deadlines, and child reports. Paused or user-waiting Sessions alone do
not prevent idle exit. Explicit `serve` and configured HTTP listeners persist.
`open` waits for receipts at EOF, not task completion.

The [shared-host follow-up](refactoring-plan.md#shared-local-executor-follow-up)
has been implemented without a schema change. Its process regression uses a
local fake model and real client/backend processes; it does not qualify live
providers or terminal usability. Linux is the platform exercised for automatic
process detachment; macOS and Windows remain unqualified for that path.

## Audit corrections

| contract | correction and regression evidence |
|---|---|
| Core types | Content validation shares one error type. Hashing only computes digests; receiving boundaries enforce byte limits. Unused wrappers and public helpers were removed, and `Problem` is a record. Internal names and stored JSON changed; earlier development stores are not migrated. [Core tests](../tests/Galatea.Core.Tests/DomainTests.fs) check validation errors; [content tests](../tests/Galatea.Runtime.Tests/ContentTests.fs) check retention limits before writing. |
| Requests and retries | Store validates the binding used to prepare both the request and its notes presentation. Stale preparation rolls back. Retries preserve Call identity and check the original adapter fingerprint while using the current binding; compaction retains its cut and assessment retains valid evidence. [Execution tests](../tests/Galatea.Runtime.Tests/ContractTests.fs) cover concurrent changes, model switching across retries and reopening, and an explicit compaction model. |
| Tool results | The execution loop retains large content before committing its outcome. Retention failure preserves `Returned`, digest, and length without repeating the action. The same tests exercise ordinary results and check evidence through actual model requests. `tools.inline_result_bytes` is configurable, with a 16,384-byte default. |
| Compaction and goals | Recorded presentations restore the exact current goal, requirements, deadline, source, and bounded unfinished-work references. Goal revisions stay outside the prefix. Tests verify stable prefixes and a pending timer's visibility after failed compaction and store reopening. Repeated A → B → A binding changes create distinct presentation records. |
| Tool authority | The saved tool selection survives scope changes. Publication, discovery, checks, and dispatch share adapter availability rules. [Binding tests](../tests/Galatea.App.Tests/BindingTests.fs) cover read-only → write, notes-only access, and withheld external writers. |
| Files and Skill resources | Patch staging records temporary files before writing, so a write or permission-copy failure still cleans them up. Search checks its cumulative limit against the bytes actually read. Large UTF-8 Skill resources become exact content references; [Skill tests](../tests/Galatea.App.Tests/SkillsTests.fs) verify their media type and saved bytes. |
| Session creation | The TUI queues messages until creation is acknowledged and retains each new selector's directory. Refusal or disconnect restores unacknowledged messages to drafts; a new selector without an override uses the invocation directory. [Client tests](../tests/Galatea.App.Tests/TuiTests.fs) cover switching selectors and retrying refused creation; the [PTY regression](../tests/Galatea.App.Tests/TerminalPtyTests.fs) covers draft recovery in the real client. |
| Shell recovery and backup | Reconciliation can read prior worker evidence after scope narrows or the working directory disappears. Missing records leave effects unknown; reconciliation cannot relaunch a command or command check. Portable backup refuses running or blocked shell Calls, including zero-output effects. [Shell tests](../tests/Galatea.App.Tests/ShellTests.fs) cover interruption before commit, backup admission, and paused restore; [command-check tests](../tests/Galatea.App.Tests/CommandCheckTests.fs) cover missing worker evidence. |
| Agent status | The model-facing snapshot includes the binding, remaining root budget, capacity, and effectively offered tools. [Status tests](../tests/Galatea.App.Tests/StatusTests.fs) inspect the result received through the execution loop. |

Responses replay now preserves original messages, phases, content parts, tool
items, and reasoning through the existing native envelope. Tests cover replay
without duplicate items, changed prefixes, disabled reasoning, malformed
admission, metadata-only terminal events, and oversized continuity. Cache-write
usage is decoded. Codex Lite uses developer prefix items and its WebSocket
marker; headers and metadata use the durable Session identity, with shared
credential refresh. HTTP and WebSocket now share bounded 401 recovery: a
successful credential refresh resends the current request instead of blocking
its Call. Local tests cover recovery through both transports, a second rejection,
refresh failure, and cancellation after token rotation. ChatGPT Lite endpoint
compatibility still needs live qualification.

Context estimates exclude database wrappers and storage escaping. A native
envelope records its neutral span and reported output usage, so replay does not
count the same response twice. Unknown or incompatible measurements keep the
conservative content estimate. Regression tests cover span boundaries, model
changes, unknown usage, reservations, and replacement by actual usage. The
compaction shrink check uses the same estimate, so storage escaping cannot make
a larger summary appear smaller.
Guidance asks the model to avoid repeating an answer when a late result only
confirms it; Runtime still delivers the result.

## Outstanding acceptance

- The [client design](client.md#terminal-client) now covers Conversation, Work
  overview, and Workspace. The Hex1b implementation still has a four-line stream
  pane, printed command results, Esc cancellation, and Ctrl+C exit. Structured
  conversation rendering, overview and settings panels, file/Git browsing,
  references, external-editor integration, and the revised mouse, clipboard,
  focus, and key behavior remain to be implemented and qualified.
- The protocol can query a known child identity through `recall`, but ordinary
  messages resolve root selectors, and `sessions` lists open roots. It lacks
  direct user guidance to a child, paged discovery of ended Sessions and children,
  workspace and directory-creation operations, and settings discovery/default
  updates. These extensions still need concrete request/response schemas and
  codecs under the client operation contract. New roots currently require an
  existing directory. Receipts do not report per-message processing.
  UI controls must not infer these capabilities.
- `ClientState.update` separates state transitions from I/O but still parses
  slash commands and emits formatted `Print` effects. `InlineTerminal` reserves
  at most 13 live rows and prints older output into terminal scrollback. The
  selected [Hex1b rendering design](client.md#rendering) replaces this adapter
  with a dedicated conversation viewport. Its text rendering, paged history,
  selection through content changes, and complete interaction and performance
  acceptance remain outstanding. No web or desktop UI is implemented.
- Phase 7 has checks and continuation tests, but no evaluation-runner comparison
  of continuation and review strategies.
- Phase 8 includes the remaining terminal interaction work above and real-terminal
  IME, selection, copying, and scrollback qualification. Existing PTY checks
  establish protocol and input behavior only.

These items keep phase 9 open. The implementation corrections above do not
substitute for the missing measurements or human qualification.

## Verification

On 2026-09-23, the solution graph build, formatting, and required string-analyzer
rules passed. The deterministic suites passed: **Core 13, Runtime 104, App 121**.
The terminal PTY and shared-host process regressions now run as F# integration
tests in the App suite. Evaluation-runner checks passed.
The [process regression](../tests/Galatea.App.Tests/HostProcessTests.fs)
covers separate client directories, client exit during
work, idle-boundary reconnection, delayed timers, duplicate receipts, malformed
input, half-closed sockets, and persistent foreground hosting.
[Client tests](../tests/Galatea.App.Tests/TuiTests.fs) force two startup candidates
to launch together and reject oversized encoded requests without losing their
request IDs or disconnecting the client. Binding tests also cover removing all
workspace access while retaining the working directory. The five native
artifact tasks each passed five trials. After the final client fixes, the
schema-1 build also passed one additional trial per task. After replacing the
Python drivers with the compiled F# `Galatea.Eval` project, all five tasks
passed once more. The live driver passed compilation and startup checks;
this migration did not rerun paid model scenarios. These scripted runs measure
harness behavior, not model capability. Locked restore passed on 2026-09-23;
the package audit passed on 2026-09-22, and package versions have not changed since.
Other analyzer findings remain advisory.

An authorized live smoke test on 2026-09-23 used `gpt-6-luna` through Galatea's
Responses adapter, with low reasoning effort and a 512-token output cap. The
first request exposed an oversized `prompt_cache_key`; the adapter now hashes
the Session identity to a stable 64-character key, covered by a regression test.
After the fix, one model Attempt returned `GALATEA_LUNA_OK 323` for 17 × 19 in
2.32 seconds end to end and recorded 1,211 input and 12 output tokens. This
qualifies basic API authentication, text replies, and usage recording only.

The subsequent [live user scenarios](../eval/baselines/2026-09-23-live-luna.json)
used the same model at low reasoning effort with a 2,048-token output cap.
They exercised order reports, refunds, follow-up requirements, process restart,
conversation recall, and F# file edits. Across the preliminary run and continued
sessions, 41 model Calls and 35 tool Calls recorded 149,034 input tokens
(132,095 cached) and 3,122 output tokens.

Initial autonomous results failed: the order total was 16,300 and then 10,300
instead of 8,300, despite claimed verification; the F# repair did not compile
because it lacked a numeric type constraint. File reads supplied the correct
data. The order Session also paused when its next reservation exceeded the
remaining budget. After raising that budget and continuing the original stores,
refund updates, a new order, and recall after restart passed artifact checks.
After explicit compiler feedback, the code repair and a further discount
requirement passed independent F# checks. All five continuation checks passed;
the initial failures remain failures. The model had file tools but no shell;
the test driver supplied compiler feedback. These runs do not establish
autonomous task reliability, live shell/MCP/delegation behavior, or TUI usability.

The [provider-fix regression](../eval/baselines/2026-09-23-provider-fixes.json)
retains the intermediate failures: the order total was 12,700 instead of 8,300,
the order flow paused on an inflated reservation, and the F# repair failed to
compile. Offline reconstruction after removing duplicate replay accounting
reduces that reservation from 37,469 to 27,123 against 30,747 remaining tokens.

A build before the schema numbering reset passed a separate three-message `gpt-6-luna`/low
workflow: edit a JSON field, update another field in the same conversation,
then restart and recall both changes without tools. It used 10 model Calls and
7 tool Calls under the original 60,000-token budget, recording 23,648 input,
532 output, 20,396 cache-read, and 3,222 cache-write tokens. The three assistant
`final_answer` phases and all 10 replay spans were retained. An independent
ledger replay matched every request, result, content digest, and client reply.
This validates the repaired path; it does not turn the earlier task failures
into passes or establish broad task reliability.

The shared [provider conformance tests](../tests/Galatea.App.Tests/ProviderTests.fs)
exercise all five non-stub provider kinds against local fake servers: native
call/result pairing, prefix stability and changes, retained rounds after a
compaction cut, malformed items, usage, and retries. [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs)
also exercise WebSocket replay and compressed HTTP SSE fallback. These tests
supply the compaction cut at the adapter boundary; Runtime composition has
separate tests. They do not establish live endpoint compatibility.

The tests exercise admission rollback and redelivery, native call/result
pairing, concurrency, cancellation, shared budgets, unknown effects, retries,
provider replay and malformed output, content authority, stale patches,
compaction, retention, checks, reviews, client reconnection, and origin routing.
Backup tests include active children and undelivered reports or timer notices.

The [integrated task](../tests/Galatea.Runtime.Tests/IntegratedTests.fs) combines
a retained large result, two concurrent artifact-producing children, interrupted
compaction, store reopening, report delivery, and a required final check. Recovery
reuses the compaction Call, preserves both child artifacts, and completes the
goal only after the combined file passes its version-bound check. Fresh-data
CLI verification also passed initialization, Chinese echo, redelivery, backup,
and paused restore.

That fixture retains the large result explicitly and keeps child identities and
the content reference in test variables across reopening. It does not establish
automatic large-result conversion or that a resumed model can recover all
required work from its request alone.

The [terminal PTY regression](../tests/Galatea.App.Tests/TerminalPtyTests.fs) drives the real client
with Chinese multiline paste, editing during streaming and repeated replies,
resize, cancellation, and exit. It checks input and protocol behavior; it does
not establish real-window usability.

The pre-refactor [stub baseline](../eval/baselines/d94cb85-stub.json) and the
new [stub baseline](../eval/baselines/1288626-stub.json) each fail all 15 artifact
checks as expected for an echo model, with no executor failures. The
[native scripted baseline](../eval/baselines/1288626-scripted.json) passes three
tasks with five trials each. It uses real Galatea tools to produce artifacts
and records the revision and fixture digests. CI runs one trial per task.
These measurements qualify the harness and grading, not model capability.

The [2026-09-23 scripted baseline](../eval/baselines/2026-09-23-scripted.json)
records five tasks with five passing trials each, including interruption and
collaboration. A precommit rerun exposed a fixture race: it also interrupted an
unconfirmed reply. The baseline preserves that failure. After making the fixture
wait for non-model Calls to settle, all 25 trials passed again. The interruption
task kills the agent during a model request
and restarts the same store; the resumed request supplies the earlier file
read without reinjecting the objective. The collaboration task uses two child
Sessions, their deferred reports, and parent reads of their separate artifacts
before integration. The independent graders check the resulting files. This
fixture does not force compaction or compare continuation and review strategies.
Token usage and cost are unmeasured; the runner does not enforce task budgets.

## Deployment limits

- Live coverage is limited to the smoke test and user scenarios above, which
  include initial task failures. Broad compatibility, task reliability, and
  representative cost and latency remain unqualified. Further live-provider
  qualification requires separate authorization.
- Real-window IME, selection, copying, and scrollback across terminal emulators
  need human qualification. PTY results do not substitute for it.
- Docker deployment and HTTP operation behind a TLS proxy have not been
  qualified. Shell fixtures use real local processes with a test Docker CLI.
- Isolated delegation copies files. It withholds the whole-workspace Docker
  shell because that adapter cannot enforce the copy's narrower scope. Copies
  are not a process sandbox and are not merged back automatically.
- Media adapters send native images; audio remains a retained reference.
  Platform-specific full integration runs were performed on Linux; CI defines
  unit jobs for Linux, macOS, and Windows.
