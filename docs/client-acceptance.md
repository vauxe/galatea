# Client acceptance

This document defines automated checks and complete interaction journeys.
It also defines responsiveness measurements and acceptance in real terminal windows.
It records the sources used for interaction design.
Verification follows the [terminal scope](terminal-client.md#scope).
[Implementation status](status.md#verification) records verification boundaries and outstanding acceptance.

Use [Client protocol](client.md) for wire contracts, [Client
architecture](../src/Galatea.App/Tui/README.md) for state and rendering rules, and
[Terminal client](terminal-client.md) for interaction requirements. Test
commands and CI gates belong to [AGENTS.md](../AGENTS.md#build-test-and-run).

Workspace browser and capture acceptance applies only when those optional features are enabled.
Existing feature tests remain useful regression coverage.
Question tests cover keyboard choices, free text, draft preservation, reconnect, stale questions, and duplicate submissions.
Host review tests distinguish approval decisions from execution results and preserve literal commands and decision reasons.
Check reviewing, awaiting user approval, approval, denial, review failure, cancellation, and separate execution outcomes.
Verify one command card and readable states without color at the required viewport sizes.
Distinguish Docker execution, unrestricted host account access, and separately reviewed stdin or EOF.
Preserve the original scope when displaying historical native resource requests.
Verify that redraw and inspection never execute a command or submit an answer.
Include lost answer receipts followed by panel closure and a resolved or replaced shared question.
Verify the Question panel at 120×40, 80×24, and 40×12, including long question text.
Read the full question and distinguish choices whose only differences occur beyond the first visible line.
The baseline still requires path or attachment input, source inspection, and read-only diff display.

## Tests

Exercise complete conversation journeys, including interruptions between submission and response.
Combine each affected journey with empty drafts, newer typing, saved attachments, disconnection, and Session switching where applicable.
Cover both compact and ordinary terminal widths.
These scenarios cover important state boundaries; they do not exhaust every possible event ordering.

| journey | required observations |
|---|---|
| First message and further guidance | Create one Session. Keep later typing editable while output streams. Deliver guidance to the intended Session. |
| Model and tool execution | Inspect progress without executing actions. Preserve approval scope and distinguish cancellation from completed effects. |
| Stop and continue | Esc dismisses local interactions before interrupting work. Preserve the draft. Pause, Resume, Stop, and Compact need no empty confirmation page. |
| Questions and approvals | Keep answer drafts separate. Repeated confirmation uses the original identity. A late answer cannot answer a newer question. |
| Recall, rewind, and fork | Recall copies input without changing history. Rewind selects a prior turn. Fork preserves the source. Confirm uncertain operations through their original actions. |
| References and files | Capture complete content before submission. Preserve newer attachments when older captures or receipts arrive. Inspection and copying never submit context implicitly. |
| Navigation and settings | Return to the original draft and focus. Changing the highlighted Session does not retarget an operation. Settings drafts require explicit save. |
| Delivery failure and reconnection | Retain the original payload and identity. Preserve newer drafts. Refresh facts without replaying mutations automatically. |
| Shared Sessions and late results | Other clients can change the selected path. Reload history while retaining local drafts. Late results remain with their originating request. |
| Shell and agent work | Keep independent drafts and cancellation targets. Explicit agent controls do not interrupt the user's local shell. |
| Limits and unavailable content | Refuse before losing drafts or claiming success. Preserve inspection and recovery when a new operation is unavailable. |
| Exit and restart | Preserve unconfirmed work during guarded keyboard exit. Explicit quit follows the host mode. Restart restores saved facts, not unsaved client drafts. |

Preserve coverage for implemented behavior and failure contracts.
For workspace text, test malformed ranges, UTF-8 alignment, version changes, duplicate replies, and independent picker and reader ownership.
For lists, test multiple pages, covered responses, Back navigation, stale cursors, and changed Git versions.
Reject malformed directory, search, and capture responses before they change accepted data or drafts.

Check real backend workspace responses against the shared validators.
Invalid replies must preserve content and report failure, including replies to saved return panels.
Shared terminal fixtures live under `tests/TerminalSupport`.
The App test harness injects interface operations.

When tests inspect control geometry, wait for committed bounds.
Visible screen text does not prove that the corresponding layout is committed.
Task-returning fixtures use native asynchronous test bodies and await UI continuations.
The shared runner does not isolate synchronous cases on dedicated threads.
CI also checks terminal lifecycle with one shared thread-pool worker.

Test host liveness between a recorded invocation and worker registration.
Before sending selection keys, PTY tests wait for the requested options to appear.
Test both in-process operations and the local transport with the same accepted inputs.
Optional extensions need acceptance when they enter the supported scope.

Record the operating system, terminal, and features covered by each real-window check.

Test targets, pending states, outcomes, and recovery with pure-transition unit
cases and fake-protocol e2e journeys. Test categories and runners follow
[AGENTS.md](../AGENTS.md#build-test-and-run). The following are requirements,
not a list of completed acceptance; [Status](status.md#verification) records
current verification boundaries.

| boundary | required cases |
|---|---|
| interface and lifetime | Test malformed script input, strict typed boundaries, request matching, stale results, and multiple clients sharing one Session. Test quit, terminal closure, signals, owned-process cleanup, and storage failure. |
| script interface | Test one or several requests, EOF while work runs, waiting for input, limits, broken output, and explicit quit. Verify standalone draining and shutdown. Verify attached-client disconnection without host shutdown and truthful exit status. |
| commit and effects | Test a batch containing a picker-dismissal key followed by text. Test blocked sends while input and events continue. Test old picker results, old connection results, and shutdown with pending effects. Verify that repeated drawing emits no actions and changes no state. |
| admission recovery | Test rejection before and after new typing. Verify preservation of the cursor, selection, undo history, and references. Test recovered-message ownership and return to the newer draft. Test deferred admission and global capacity limits. Test reopening after unknown admission without replay, then explicit redelivery with the same identity. Verify host shutdown stops execution while attached-client disconnection preserves it. |
| pending input withdrawal | Test overflow without a larger model, dispatch conflicts, repeated withdrawal, retained history, and two-client synchronization. Verify withdrawal before dispatch and preservation of independent stops. Verify that a shorter replacement can proceed after explicit resume. |
| status and controls | Test absent estimates, absent budgets, exhausted balances, reservations, root and child scope, and disconnection. Test links and return navigation. Test Goal revisions, waiting, suspension, explicit resume, and concurrent edits. Verify the difference between Clear and Stop. Verify the distinction between effective and pending bindings. |
| capabilities | Test selected tools that are unavailable or hidden by discovery. Test failed activation, unloaded Skills, access failures, and sanitized source descriptions. Test pagination after binding or permission changes. Verify that inspection does not execute tools, request models, load Skills, or connect to MCP servers. |
| attention and feedback | Test filtered pages containing idle waiting goals, duplicate titles, and known child reasons. Test competing, hidden, and repeated conditions, plus late success. Verify that inspection does not resolve a condition. Verify that concurrent updates preserve observation drafts. Test results arriving before the next frame and long waits without invented progress or retries. |
| conversation and streams | Edit, read, select, and resize during output. Test concurrent Sessions and explicit long operations. Test streaming across the 20-row and 21-row boundaries. Test identity through confirmation, changed text, shortened previews, interruption, and retry. Verify retained reasoning after reopening saved state. Verify that the client neither duplicates replies nor fabricates success. |
| source and content | Test structured text and media parts, including a 66-byte retained text part. Test identical but distinct parts, missing previews, and unavailable bytes. Verify that full reads replace previews and that diagnostics remain separate. Verify unchanged literal text and labels for folded, unloaded, truncated, and stale content. Verify that complete copying cannot substitute a preview or current file. |
| search and request independence | Test matches in hidden reasoning, tool text, and across page boundaries. Reveal the matching source, then return to the original folds and anchor. With identical backend input, verify identical request fixtures after display, inspection, and appearance changes. |
| Markdown and geometry | Test growing tables with widening columns, late reference definitions, open fences, open links, and changed confirmation. Test horizontal reading, cache eviction, reflow, and height-only resize. Test full parsing when an append cannot preserve the existing layout. Verify correct preservation or invalidation of source-based selections. |
| input ownership | Test Enter during execution, pending cancellation, empty Enter, and empty Tab. Test field, list, and completion focus, plus every arrow and history boundary. Test multiline soft wraps, long-short-long rows, CJK, combining characters, emoji, and resize. Verify one action per key, the fixed shortcut table, and terminal key aliases. |
| history editing | Test double Esc, prompt selection, pagination, cancellation, and accepted restoration at compact widths. Verify complete text, saved attachments, fork prefixes, stale replies, and newer drafts. After disconnection, confirm the retained prompt through the picker, even when refreshed history excludes it. Repeat `/fork` and verify that it confirms the original fork. Verify that preparation failures leave history unchanged. |
| paste and completion | With a menu open, send a bracketed paste containing multiline text, `/`, `!`, and `@`. Verify one undo step and full refusal when the paste exceeds its limit. Test completion before a suffix, dismissal of individual occurrences, and stale token or directory results. Verify that completion does not implicitly create references, upload content, or send messages. |
| browsers and navigation | Verify full available list height in Sessions, Files, Changes, and Search. Test preservation of filters, scroll, and identity through return and refresh. Distinguish child disclosure from Right and Open. Test the guarded empty-composer Left action and one anchored menu. Test consumed outside-dismissal clicks, nested return, and removal of the origin. Verify that hidden controls receive no input. |
| workspace and references | Test directory queries and capture before Session creation, identical filenames, changed previews, diff bases, byte limits, and redelivery. Verify that capture stays with its original draft and blocks only that draft's submission. Verify that browsing never attaches content and sending never rereads a path. |
| settings | Test current values, candidates, defaults, complete Goal objectives, locale independence, explicit scope, and Apply. Test preview, Discard, default restoration, and preserved fields after failure. Test serialized saves, stale completions, and explicit retry. Verify that saving establishes neither authority nor connection readiness. |
| user shell | Test EOF input, absence of a terminal, local-directory refusal, and target and sharing choices captured at launch. Test separate stderr, nonzero exits, empty results, interruption, exit, and descendants. Test output controls, screen omissions, capture limits, and incomplete pipes. Test the 64 KiB message boundary with the descriptive prefix included. Above that limit, verify a visible refusal and retained local output. Verify that delivery retry neither reruns the command nor wakes the model. Verify that local-only content stays outside backend history and application logs. |
| selection and clipboard | In views that support text selection, test summaries, bodies, blank separators, pages, wide content, soft wraps, code, and literal formulas. Test pointer and keyboard paths. Verify one copy per release or double-click, and no clipboard writes from empty clicks or redraws. Distinguish selection gestures from disclosure and control activation. Verify that right-click clears only its matching selection after success. Without a selection, it must preserve the cursor and open no menu. Verify that failure and late feedback preserve newer selections. Test `/copy` with missing, referenced, and unfinished replies. |
| appearance and hints | Test dark, light, and unknown backgrounds, Color Off, and palette reduction. Verify that selection, focus, and state remain clear without color. Test theme and symbol changes, the fixed bindings, and hints for current actions and unavailability. Test quantized contrast, grapheme clipping, CJK punctuation, and glyphs with ambiguous widths. |

Exercise layout at 120×40, 80×24, 60×40, 160×16, and 40×12, plus both sides of
split thresholds. Include long paths, six-line drafts, references, Shell
controls, notices, menus, and empty startup. Verify readers beside the
conversation, below it, and in a single region. Verify that every control
remains reachable. Verify preservation of the source cursor, reading anchor, and
selection.

Check that focus changes preserve the composer's size. Check symmetric input
padding, one shared supporting row, and the blank outer bottom row. Short
windows reclaim decoration before required controls. Optional telemetry cannot
displace identity/problems/attention. Full values remain in Status, and
fullscreen views retain inspectable conditions.

Composer and bottom-pane regressions also check these observable contracts:

- Measure the same editor width during transitions and rendering, including the insertion cursor at a wrap boundary.
- Keep the draft and cursor through Help, composer focus, and compact resize.
- Show the Send binding for drafts and recovery actions for disconnected input.
- Keep Reconnect and Status available through keyboard focus and activation.
- Preserve required controls when references, Shell mode, and Jump to latest compete for rows.
- Keep focus changes from moving the composer in short windows.
- Route Left, Tab, and Up through the fixed bindings and focused interaction from empty and nonempty editors.
- Keep command suggestions and Send hints away from adjacent reference and Shell buttons.
- Preserve deferred transcript projection when hidden conversations receive updates.

Shell preview fixtures include 10/60/1,000 logical lines and long unbroken lines at 40/80 columns.
They include stdout/stderr and output beyond the capture cap.
The compact preview stays within six wrapped rows. Verify that disclosure and selection do not rerun
commands, change sharing, or force the latest position. Verify the same behavior
when final output replaces live output.

Complete journeys combine these boundaries:

| journey | observations |
|---|---|
| configure, compose, capture, send | readiness differs from saved settings; setup preserves draft; capture binds version; admission differs from execution |
| read older output, inspect a child/operation, send guidance | target scope, folds, selection and anchors survive; only explicit return resumes following |
| search or inspect file/diff, copy/add excerpt, return | source/completeness/copy scope, query, selection, draft and origin remain correct |
| inspect waiting/failure, visit Settings, return/retry | inspection is not resolution; obsolete controls disappear without erasing input; retry does not rerun unrelated work |
| preview settings, reopen, discard/apply, fail saving | draft/effective/default remain separate; only Apply takes effect; persistence failure is visible |
| run/cancel local shell, leave and reopen retained work | useful compact output and explicit sharing; owned execution stops on exit; saved work requires explicit resume |

Run keyboard-only and pointer paths with background and other-client updates.
During pending operations, switch Sessions, resize, and remove the return
target. Check identity, feedback, references, selection, and focus. Screenshots
alone prove none of those transitions. Real-window acceptance records terminal,
OS, font, width settings, palette and background.

For each claimed screen-reader combination, record the versions. Without sight
or pointer input, verify control discovery, editing, sending, and reading
replies and tool output. Also verify errors, return navigation, reading order,
and streaming announcements.

### Real-terminal acceptance

Start with the user's actual operating system and terminal.
Verify editing, Chinese input, bracketed paste, sending, history, copying, resize, and interruption during streaming.
Exercise interrupted execution, reopening saved state, rejected admission, and explicit resume while preserving a newer draft.
For enabled local commands, verify output, cancellation, and sharing refusal at the message limit.
Verify copying by pasting into another application.

Record the environment and each tested journey before claiming support.
Additional platform, terminal, and screen-reader combinations require their own evidence when support is requested.
Headless checks, screenshots, and PTY fixtures provide separate evidence from human interaction.

### Responsiveness measurements

Measure user-visible response separately from backend or model completion.
Use these measurements to investigate latency or validate a performance change.
Record these intervals under a named terminal, window size, build, and workload:

| interaction | start | end |
|---|---|---|
| editing or selection | decoded input reaches the host | the resulting text, cursor, or highlight is presented |
| opening a view | the navigation action is dispatched | its first usable frame is presented, including an operable loading view if data is pending |
| streaming | a delta reaches the client | its text is presented |
| resize | the new dimensions reach the host | the layout and preserved reading anchor are presented |

Record sample count, median, P95, and the longest observed delay. Record memory
allocations over the workload. Measure short and long loaded histories, large
Markdown tails, and input during sustained streaming and resize. Coalescing
stream updates must not hide delayed input or starve the newest visible text.
Report queueing and frame work separately when diagnosing a slow path.

Automated host measurements end when the host emits or replays output.
They do not measure when pixels appear in a terminal window.
Label that boundary explicitly.

For a measured performance requirement, establish regression budgets from a reproducible baseline on the supported environment.
Record the workload, source revision, environment, budgets, and results in a reproducible report.
Local reports may use ignored `artifacts/`.
Before citing a report in shared documentation, commit it or publish it as an accessible CI artifact.
Update [implementation status](status.md#verification) when the qualification boundary changes.
A faster machine, different sample workload, or relaxed assertion does not by
itself demonstrate an improvement. Keep network and model latency separate.
For transport measurements, record receipt latency, event delivery, input response during streaming, CPU use, and memory allocations.

## Design references

The local sibling Codex checkout also informs the bottom-pane boundary.
Its `codex-rs/tui/src/bottom_pane/mod.rs` separates local input ownership from higher-level interrupt and exit decisions.
Its `bottom_pane/footer.rs` renders explicit properties without owning resources.
Galatea applies those responsibilities within its existing snapshot and transition architecture.
These source comparisons do not establish terminal usability or performance measurements.

The layout draws on these primary sources, reviewed on 2026-09-25. They explain
the referenced tools, not validation of Galatea's layout or numeric thresholds.

| source | lesson used here |
|---|---|
| [Codex IDE](https://learn.chatgpt.com/docs/codex/ide) and [review pane](https://learn.chatgpt.com/docs/code-review?surface=app) | Keep source, diff, and discussion connected. Line-specific feedback can guide later work. Repository changes are not necessarily agent changes. |
| [Cursor Agents Window](https://cursor.com/docs/agent/agents-window) and [fullscreen tabs](https://cursor.com/changelog/3-4) | A work surface can coexist with chat or occupy the work area while input remains available. |
| [VS Code Agents window (Preview)](https://code.visualstudio.com/docs/agents/run/agents-window) | The active Session owns the chat, files, changes, and working directory. Files and diffs can open beside chat. |
| [Zed Agent Panel](https://zed.dev/docs/ai/agent-panel) and [parallel agents](https://zed.dev/docs/ai/parallel-agents) | Link conversation to change review; organize threads by project and status. Following agent file navigation is optional. |
| [Claude Code IDE integration](https://code.claude.com/docs/en/ide-integrations) | Connect selected code to input. Distinguish permission for proposed edits from inspection of applied edits. |
| [Neovim windows](https://neovim.io/doc/user/windows/) | A view is separate from its content; changing visible windows need not discard the document or reading state. |
| [Helix pickers](https://docs.helix-editor.com/master/pickers.html) and [keymap](https://docs.helix-editor.com/keymap.html#picker) | Reuse searchable selection and explicit accept/dismiss interactions across objects. |
| [Lazygit layout configuration](https://github.com/jesseduffield/lazygit/blob/master/docs/Config.md) | Width and height both matter; list and detail can stack, and focused content can receive more space. |

The shared interaction rules also draw on these sources, reviewed on 2026-09-26:

| source | lesson used here |
|---|---|
| [Spectrum design tokens](https://opensource.adobe.com/spectrum-design-data/tokens/) | Name visual roles centrally so components share meaning across themes. |
| [VS Code Quick Picks](https://code.visualstudio.com/api/ux-guidelines/quick-picks) | Give choices brief context and a clear scope. Reuse selection behavior without making every picker an identical form. |
| [Game Accessibility Guidelines](https://gameaccessibilityguidelines.com/basic/) | Keep controls consistent, avoid distracting repetition, and communicate essential information through more than color. |
| [W3C non-text contrast](https://www.w3.org/WAI/WCAG22/Understanding/non-text-contrast.html) and [focus visibility](https://www.w3.org/WAI/WCAG22/Understanding/focus-not-obscured-minimum.html) | Check necessary control cues against adjacent surfaces and keep the focused control visible. |
| [WCAG2ICT](https://www.w3.org/TR/wcag2ict-22/) and [status messages](https://www.w3.org/WAI/WCAG22/Understanding/status-messages.html) | Adapt accessibility principles to non-web software. Qualify how users perceive state. Do not assume that a terminal provides web accessibility semantics. |

Galatea borrows the conversation-to-review workflow, not desktop pane density.
Its file context remains explicit, and separate Sessions do not imply separate
working copies. This layout retains ordinary text input and the existing
interruption contract. It adds no worktree automation, arbitrary splits,
embedded editor, or new execution mode. These references are documentation and
source evidence, not hands-on acceptance of those products or this terminal
layout.

The [terminal interaction contract](terminal-client.md) and [client
protocol](client.md) are authoritative. References to other clients do not
introduce their queueing, permission, or approval models. Implementation and
acceptance gaps stay in [Status](status.md).

## Simplified harness transition

This refactor covers existing TUI and script clients.
A new WebUI is not an acceptance requirement.

Test standalone quit, terminal closure, and supported termination signals during model requests, tools, and child execution.
Verify that no new work starts after shutdown begins and no agent process detaches to continue execution.
Check owned process trees and terminal restoration, including failed or timed-out cleanup.
Test forced termination separately; it cannot establish that shutdown handlers ran.

Test standalone script EOF with accepted work, an active Goal, required user input, and resource exhaustion.
Accepted work drains in the same foreground process.
Explicit quit, signals, and broken stdout stop it.
Verify the reported exit outcome and absence of hidden execution after process exit.

Test preserved Goals and unknown observations after restart.
Require explicit resume and never replay the old tool invocation.
Test stale decisions, unread guidance, and capacity retained by running local processes.
Keep lifecycle tests separate from task-quality grading and real-terminal acceptance.

Test attached-client Quit agent, silent connection loss, and slow-client eviction.
Client disconnection must leave the foreground host's execution and Goal state unchanged.
Verify visible host status and the distinction between Stop work, Close Session, and Quit agent.
Reconnect must refresh history without resubmitting actions or duplicating model requests.

Test attached-client closure and signals with local user commands; clean up those commands without stopping the shared host.
Test messages committed immediately before and after cancellation, explicit pause, and restart suspension.
Distinguish Session resume from Goal reactivation in controls, labels, and resulting state.
Test snapshot subscription while commits arrive and after bounded-queue overflow.
Test the target command modes and rejection of removed hosting and compaction options.

Test multiple TUI windows and script clients submitting to one Session.
Verify ordered messages, synchronized committed results, local drafts, and one execution loop.
Test the last client closing and any authorized client requesting host shutdown.
Test a lost shutdown receipt without treating disconnection as confirmed termination.
Host restart must require explicit resume; client reconnection must not.
Verify connection checks for attached TUI and script clients; direct in-process calls need no transport credential.

With equivalent accepted inputs, TUI and script entry points must invoke the same Runtime rules for Goals, authority, and cancellation.

Test Session selection captured at submission, source attribution, conflicting request IDs, and Goal controls independently.
Test HTTP body limits, script line limits, file reads, queue capacity, and model-context fit at their respective boundaries.
A refusal must identify the relevant boundary, preserve a locally held draft, and avoid partial message admission.
