# Implementation status

This page lists what works today and what remains to implement. Use the design
documents for intended behavior and the operational guides for the current
commands and configuration.

## Implementation approach

The design is a fresh implementation with a new store, APIs, and configuration.
It requires no old-data migration, compatibility wrappers, or parallel legacy
path. Reuse code only where it fits the new contracts; replace obsolete code
and tests rather than preserving their behavior.

The table below describes the existing implementation, not completion of the
new design.

## Implemented

| area | state |
|---|---|
| durable kernel | Event, Operation, Attempt; intent before I/O; repeatable and at-most-once replay; reconciliation; `Blocked`; fingerprint binding; evidence-based recovery |
| providers | stub, OpenAI Chat Completions, OpenAI Responses, Anthropic Messages, ChatGPT and Codex transports; whole-Decision decoding; history rendered as labeled text |
| tools | `status`, `recall`, `skill`, `open`, `search`, `apply_patch`, durable Docker Sandbox `shell`, `subagent`, MCP over stdio and Streamable HTTP, console reply, reminders |
| packages | Agent Skills packages and the `skills/` component of Agent Plugins 1.0.0 |
| storage | six SQLite tables, history with results ordered by completion commit, digest-addressed content, generated views, retention, backup and restore |
| clients | console JSONL over stdin and stdout; default `open` and `serve`; automatic data initialization; new conversations use the invocation directory |
| evaluation | F# process runner, isolated trial copies, three artifact-graded tasks, bounded logs, deadlines, and versioned result records; no live capability measurements yet |

The terminal UI is not implemented and its framework is undecided. Candidates
include Hex1b, XenoAtom.Terminal.UI, Terminal.Gui, and the F# libraries SageTUI
and Mire. Choose through a small prototype against the
[terminal interaction checks](client.md#tests), considering F# integration,
terminal compatibility, and maintenance cost. No TUI framework dependency has
been added.

## Order

Follow the [refactoring plan](refactoring-plan.md) for phase dependencies,
replacement boundaries, and acceptance criteria. Update progress here rather
than maintaining another completion checklist in the plan.

The pre-refactor baseline is `d94cb85`. Its local verification passed the
solution build, 144 tests, formatting, static analysis, dependency audit, and
documentation link checks. These checks validate the existing code; they are
not a task-capability evaluation of the new design.

Phase 0 has a working runner and deterministic baseline. The
[recorded stub run](../eval/baselines/d94cb85-stub.json) covers three tasks with
five trials each: all 15 artifact checks fail as expected for an echo model,
with successful executor exits and no infrastructure errors. Runner tests
verify correct and incorrect artifacts, unsupported execution, process failure,
output limits, deadlines, and evidence preservation. They are included in CI.
Token usage and cost are unmeasured; no live capability baseline is claimed.

The next step is phase 1: replace the records, store, and minimal loop together.
TUI prototyping can begin after the minimal protocol exists, without delaying
core execution work.

## Configuration changes

Add configuration with the feature that consumes it, document its actual
units and defaults in [Layout and configuration](layout-and-config.md), and
remove obsolete fields with their replacements. Prefer useful defaults to
exposing every strategy as a permanent setting. The subsystem contracts own
the required behavior; they do not require a particular public configuration
schema before implementation.

The new loop, goal policy, context handling, and client protocol remain to be
implemented. This includes request receipts, streams identified by Attempt,
content-reference reads, shared budget reservations, and atomic version checks
with file writes. These are design contracts, not verified current capabilities.
The existing store accepts only an exact schema match.
