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

The terminal UI is not implemented and its framework is undecided. Candidates
include Hex1b, XenoAtom.Terminal.UI, Terminal.Gui, and the F# libraries SageTUI
and Mire. Choose through a small prototype against the
[terminal interaction checks](client.md#tests), considering F# integration,
terminal compatibility, and maintenance cost. No TUI framework dependency has
been added.

## Order

Build and test each slice of the new design independently of the legacy data
model. Keep this page current and evaluate model-facing changes through the
[evaluation gate](evaluation.md#gate).

1. **Evaluation baseline.** Establish task fixtures, graders, and repeated runs
   under [Evaluation](evaluation.md). A stub tests the runner; real-provider
   runs measure task capability.
2. **Native loop and durable execution.** Build Session, Input, Call, and Attempt
   on a fresh schema. Connect a model and tools end to end, including streaming,
   parallel tools, user input during execution, cancellation, retries, budgets,
   and recovery. Use [Architecture](../ARCHITECTURE.md),
   [Providers](providers.md), and [Tool interface](tool-interface.md).
3. **Context and memory.** Add compaction, file notes, recall, retention, and
   backup under [Context and memory](memory.md). Exercise restart and cleanup
   while results are still pending.
4. **Goals and collaboration.** Add ordinary delegation, timers, goal continuation,
   concrete checks, and reviews under [Goals](../ARCHITECTURE.md#goals),
   [Delegation](subagents.md), and [Checks](tool-interface.md#checks).
   Cancellation, deadlines, and child budget accounting must work before
   unattended continuation is enabled.
5. **Clients and integrations.** Build the protocol and terminal interface under
   [Client](client.md). Add further input channels and adapters as tasks need
   them. Load extensions at startup; extra plugin formats and a generic hook
   framework are outside this implementation.

A missing required check is refused at admission, never treated as passed.
Wider integration support does not block evaluation of the core loop.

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
