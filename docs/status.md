# Implementation status

The code replacement in the [refactoring plan](refactoring-plan.md) is complete
on `refactor/native-agent`. The old execution loop and database format have been
removed. The implementation opens schema 10 only; it has no migration or
compatibility path. [Architecture](../ARCHITECTURE.md) defines the design.

## Implemented

| area | behavior |
|---|---|
| execution | Session, Input, Call, and Attempt records; native model/tool loops; concurrent tools, exclusion keys, pending results, input during execution, and separate reply delivery |
| persistence and recovery | atomic receipts and commits, bounded history and content, interrupted-attempt recovery, fingerprint checks, reconciliation, cancellation, and paused backup restore |
| resource control | shared root budgets, reservations for unknown usage, provider capacity, deadlines, retries, and no-progress pauses |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket transports; native reasoning continuity, streaming, usage, retained images, and context-limit recovery |
| tools | scoped files and version-checked patches, durable Docker Sandbox shell, Skills and supported plugin components, versioned Skill copies, MCP, tool discovery, status, and recall |
| context | recorded instructions and notes, bounded request composition, compaction and fallback, retained exact content, retention, and portable backup |
| delegation and goals | concurrent child Sessions, independent file copies, briefs and steering, deferred reports and timers, goal continuation, executable checks, snapshot reviews, and evidence-bound outcomes |
| clients | JSONL stdio, bounded Unix sockets, authenticated HTTP input with principal-specific routing, durable file attachments, controls and queries, and a Hex1b terminal client through `Galatea.Protocol` |

The default TUI, `--request`, `open`, `serve`, `backup`, and `restore` are wired
through App. See [configuration](layout-and-config.md) and
[operations](operations.md) for commands and deployment settings.

## Verification

On 2026-09-22, the solution graph build and locked restore passed. The complete
deterministic suites passed: **Core 13, Runtime 83, App 91**. Formatting,
evaluation-runner checks, and required string-analyzer rules passed. The package
audit reported no known vulnerabilities in the eight projects. Other analyzer
findings remain advisory.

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

The [terminal PTY regression](../tests/terminal/smoke.py) drives the real client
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

## Deployment limits

- Real-provider capability, cost, latency, and endpoint compatibility have not
  been measured. Live calls require separate authorization.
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
