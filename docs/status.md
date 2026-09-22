# Implementation status

This page records the gap between the [design](../ARCHITECTURE.md) and the
running code. Follow the [refactoring plan](refactoring-plan.md) for delivery
order and acceptance criteria.

## Implemented

The active branch uses the new Session, Input, Call, and Attempt records.
The old Decision/Operation loop, database format, and its callers have been
removed. An incompatible store fails without migration or reset.

| area | current implementation |
|---|---|
| model loop | native text and tool items, per-item admission, original tool identities, result pairing, and separate reply delivery |
| persistence | fresh SQLite schema, exclusive ownership, durable receipts, transactional commits, ordered outcomes, and bounded history/content cleanup, verified portable backup, and paused restore |
| scheduling | durable timers and exactly-once local deferred delivery, concurrent tools, exclusion keys, result windows, pending acknowledgements, and input admission while work runs |
| controls and recovery | pause, resume, cancel, close, budget, and evidence-based resolution; recorded cancellation boundary, bounded retries, matching fingerprints, and adapter reconciliation |
| budgets | atomic shared root reservations and usage across descendants; unknown usage retains its reservation |
| providers | retained image input and tool results; Responses, Messages, Chat Completions codecs; HTTP/SSE adapters; Codex credentials and WebSocket transport with local fixture qualification |
| tools | independent file workspace copies for delegation, ordinary child Sessions, progress and terminal reports, model presets, atomic brief revisions, steering, cancellation, inherited authority and deadlines, status, bounded history/content recall, Session-scoped content references, files, durable sandbox shell, Skills with versioned workspace copies, selected plugin Skills, MCP transports, and bounded tool discovery |
| context | stable operating/profile/workspace instructions, recorded notes presentations, conservative request estimates, automatic and explicit compaction, exact retained rounds, bounded summary retries and fallback, recovery on the original Call, optional summary model, message batching, and durable oversized-input refusal |
| goals | authorized root and child goals, natural-stop checks and isolated assessments, exact-version completion validation, continuation and waiting, no-progress pause, deadlines, cancellation, and durable outcomes; configured MCP, sandbox command, and snapshot review checks use ordinary Calls without fabricated native messages |
| clients | authenticated HTTP requests and origin-scoped event streams, durable local file attachments, bounded JSONL stdio and multi-client Unix socket serve, receipts, Attempt-scoped streams, lifecycle and goal controls, resolution, structured goal updates, partial execution bindings with saved reasoning effort, live Session snapshots with goals, binding, budget and context estimates, bounded Call previews, and selector-based recall queries; Hex1b terminal editing, persistent inline app, per-Session drafts, commands, normal scrollback, bounded previews, service attachment and stdio fallback |
| evaluation | isolated process runner, three artifact-graded tasks, native tool execution through a scripted local provider, bounded logs, deadlines, and recorded baseline |

## Remaining work

The refactor is in progress. The coordinated record/store/loop replacement is
working; scheduler and provider conformance are being completed before the
remaining integrations are connected.

- Complete the remaining provider conformance cases.
- Exercise tool and package integrations through artifact regressions.
- Finish terminal usability qualification.
- Run the integrated recovery and artifact regressions, then qualify real
  terminals and separately authorized provider deployments.

The default TUI, `--request`, `open`, `serve`, `backup`, and `restore` are wired through the application. The
previous `--thread` and configuration formats are not supported. Configuration
and operations describe the new activation and tools. Subsystem contracts
remain the reference for the remaining work.

## Evidence

The pre-refactor reference is `d94cb85`. Its 144 passing tests qualified that
implementation, not the new design. Phase 0 committed the evaluation runner
and plan in `7397ccb`. The [recorded stub baseline](../eval/baselines/d94cb85-stub.json)
contains three tasks with five trials each: all 15 artifact checks fail as
expected for an echo model, without executor or infrastructure failures.

New deterministic tests cover native tool cycles, rollback, input redelivery,
causal ordering, concurrent and serialized tools, input during slow work,
cancellation, reservations, restart, unknown effects, and sourced resolution.
Provider tests cover native request shapes, reasoning replay, malformed items,
stream assembly, native context-limit classification over HTTP and streaming,
continuation after context-limited output, and Codex WebSocket frames.
Tool tests cover exact retained bytes and corruption, retention failure,
overlapped patches, narrowed authority, Skills and plugin boundaries, MCP
pagination and bearer headers, catalog selection after restart, and a shell
process surviving Runtime reconstruction without duplicate launch or input.
Context tests cover frozen recall cursors and byte ranges, content-access
separation, native pairs across compaction, exact retained turns after restart,
invalid-summary fallback, cancellation, interrupted compaction, and smaller
requests retried on the original Call. Instruction-read failure pauses only
the affected Session. Notes survive restart as recorded presentations and
refresh after compaction or backup restore; patches across workspace and notes validate every
target before writing. Retention tests cover protected Call ancestry, durable
receipts and outcomes after payload removal, bounded passes, and rollback
before file deletion. Backup tests cover notes and content round trips, paused
restore with unknown effects, corruption and path refusal, and fresh profiles.
Timer tests cover native pending results, restart, cancellation, Session access,
retention, backup, and due delivery without occupying execution capacity.
Delegation tests cover concurrent children, exact briefs, report deduplication,
shared reservations, per-Session model dispatch, durable and deduplicated brief
revisions, inherited controls and authority, deadlines, queue
backpressure, atomic local reply receipts, and backup with both active children
and owed reports. Cancellation tests preserve native tool pairs for later
guidance without waking cancelled work. Goal foundation tests cover authorized
revision, continuation deduplication, restart, cancellation, frozen Call revisions,
atomic check receipts, and rejection of missing, stale, failed, or superseded
evidence. Check tests cover native result delivery, fixed configuration,
per-check replay and exclusion conditions, authority narrowing, reconciliation,
large retained reports, ambiguous receipts, and failed checker executions
superseding old passes, including interruption before adapter activation and
sourced resolution. Runtime-check tests cover admission deduplication, revision
validation, ordinary tool execution, and content access without waking a normal
turn or inventing native call/result pairs. Revision-scoped cancellation preserves
unrelated work and newer guidance, suppresses late actions while retaining
outcomes and usage, and stops descendant dispatch through the cancelled
delegation Call. Scripted goal-loop tests cover required-check completion,
no-progress pause and resume, waiting across restart, resuming after an internal
result, rejected-assessment feedback and bounded retries, obsolete failures and
restart recovery, and outcome delivery after pause, close, or deadline expiry.
Delegation tests also cover goal-bearing briefs, waiting questions, atomic goal
revision, preserved requirements, ordinary check failures in reports, and parent
access to check logs. A scripted App test runs an ordinary child alongside a
child goal and waits for both reports. Client tests cover goal admission, rejected ambiguous controls, durable structured
outcomes, redelivery, and reconnect snapshots. They do not establish real-model
planning or judgment quality. Command-check tests use a real local test process
to verify exact receipts and retained logs, ambiguous and contradictory output,
interruption and process reconnection without duplicate launch, and superseding
unknown evidence with its confirmed result. Production commands still require
the configured Docker Sandbox. Review tests cover fixed configuration,
immutable file capture, omitted producer context, content reads through the
native tool loop, a single shared execution slot, goal assessment without extra
producer turns, restart and deduplication, and malformed verdicts remaining
unknown. Deferred check evidence retains the original Call identity. Binding tests cover
partial updates, redelivery after newer updates and restart, changes refused
during a running request, excluded paths, and notes-only access not granting
external writes. The provider fixture verifies the saved reasoning effort on
the outgoing request. EOF tests drain 32 independent conversations; the host
waits for the scheduling scan that delivers a newly finished child report.
Reconnect tests check budget, binding, running and blocked Calls, context
estimates, and correlated selector-based recall. Query-only connections preserve
Input, Call, and Attempt records without invoking a model. Socket tests cover
owner-only permissions, multiple clients, private receipts and queries, broadcast
replies, Session reconnection and redelivery, preserved regular files at the
socket path, and continued service without clients. A blocked-writer test checks
bounded buffering and disconnection without blocking producers.

On 2026-09-22, the solution graph build and locked restore passed. Core passed
13 tests, Runtime 81, and App 78. Evaluation-runner checks passed; the package
audit reported no known vulnerabilities. Analyzer checks passed the required
string rules. This is a deterministic integration checkpoint, not completed
refactoring or a live capability, cost, or terminal-usability qualification.

The terminal client uses Hex1b 0.168.0 through `Galatea.Protocol` only. Its
PTY regression drives the real application against a scripted socket server:
Chinese multiline bracketed paste, editing during streaming and repeated reply
commitment, resize, cancellation, and exit. A continuous-key test caught lost
input when Flow steps replaced their internal app; the shipped path keeps one
app alive. These automated checks do not qualify real-window IME, selection,
copying, or scrollback behavior across terminal emulators. Run
`python3 tests/terminal/smoke.py` after building on Linux.

At the terminal checkpoint, the solution graph build, 78 App tests, the PTY
regression, formatting, required string-analyzer rules, and package audit pass.
The final query-display adjustment also passed the 33-test App unit suite.

The terminal follow-up verifies two messages on the same real `open` Session
and a rejected creation retried with the original working directory. Only a
new Session receives `workdir`; normal guidance keeps the stored binding.

The attachment checkpoint passes the solution graph build, Core 13, Runtime 81,
and App 83 tests. Tests cover immutable local uploads through the real `open`
process, redelivery after file removal and restart, complete versus partial
image reads, native image shapes in all three dialects, digest validation, and
Chat tool-result ordering. Schema 10 opens only fresh or matching stores.

The Skills checkpoint passes the solution graph build and all 84 App tests. A
real copied script produces a fixture artifact; tests also verify resource-only
version changes, preserved old copies, read-only files, changed-copy rejection,
and refusal of linked packages. This does not qualify a Docker deployment.

The HTTP checkpoint passes the solution graph build, all 86 App tests, and
the real-client PTY regression. Tests verify two principals sharing selectors
and request IDs, private live replies, foreign-history and control refusal,
local-attachment refusal, bounded malformed requests, and receipt recovery
after restarting the server. HTTP deployment behind a TLS proxy is unqualified.

The workspace-copy checkpoint passes the solution graph build and all 88 App
tests. Concurrent native delegation uses two independent read-only copies;
tests also cover preserved edits on redelivery, separate snapshots for new
Calls, narrowed authority, excluded resources, links, and cancellation cleanup.
The existing Docker shell is withheld from these narrower file scopes.

The large-report fix passes the solution graph build, all 82 Runtime tests,
and all 88 App tests. A report exceeding the inline limit retains its full JSON,
grants parent access, and survives restart with one committed delivery.

The native artifact screening run passes all three tasks across five trials
each. The updated echo executor still fails all 15 artifact checks as expected,
with no executor failures. The scripted fixture handles pending results and
sourced completions; these results qualify execution and grading, not model
capability. CI runs one trial per task.
