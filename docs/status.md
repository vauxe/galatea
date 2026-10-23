# Implementation status

This page records what the code implements and where it differs from the design.
[Architecture](../ARCHITECTURE.md) and the subsystem documents define the contracts.
Git history records changes. This page does not.

## Implemented scope

| area | current implementation | contract |
|---|---|---|
| execution | Session, Input, Call, and Attempt records; concurrent tools; cancellation, recovery, committed root replies, and durable child delivery | [Architecture](../ARCHITECTURE.md) |
| persistence | SQLite admission and result transactions, retained requests and content, bounded history, and paused backup restore | [Storage and backup](layout-and-config.md#store-and-backup) |
| scheduling | One owner coordinates recovery, dispatch, result commits, and shutdown; independent Sessions prepare instruction and notes files asynchronously | [Calls](../ARCHITECTURE.md#calls) |
| resource control | Root budgets shared with children, unknown-usage reservations, model and tool capacity, deadlines, retry limits, and bounded goal continuation allowances | [Budgets and limits](../ARCHITECTURE.md#budgets-and-limits) |
| context | Native history, recorded goal and notes presentations, compaction, recall, retention, and conservative token estimates | [Context and memory](memory.md) |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket adapters; native replay, visible reasoning, streaming, usage, images, and context-limit recovery | [Provider boundary](providers.md) |
| tools | Scoped files, version-checked patches, Docker Sandbox shell, installed Skills and supported plugin components, reconnecting MCP mounts, discovery, recall, timers, and configured checks | [Tool interface](tool-interface.md) |
| delegation and goals | One Work lifecycle for ordinary assignments and continued goals; transactional candidate invalidation, deferred reports, bounded continuation, and snapshot reviews | [Delegation](subagents.md) |
| clients | One shared backend per store, automatic startup and idle exit, local HTTP requests and NDJSON events, script relay, and the Protocol/Terminal-based TUI | [Protocol](client.md), [terminal interactions](terminal-client.md) |
| configuration | User configuration and data in the selected application directory; workspace model and reasoning defaults for new local Sessions | [Layout and configuration](layout-and-config.md) |

## Known gaps

### Runtime and storage

- Stores have no migration. A store from a build with a different schema does not open.
  Stored payloads still use domain record codecs, so internal record changes can require a new store.
- Continuation and control records still share the Input storage and request-composition path with conversation material.
- Goal verification does not lock workspace writes or bind all checks to one artifact version.
  Other Sessions or processes can change shared files while required checks run.
- An operation can outlive its Attempt deadline. Runtime tracks its capacity and reports a late failure, but cannot stop it.
  Request preparation reads instruction and notes files without cancellation, so shutdown waits for those bounded reads.
- Real Docker termination of durable shell commands is unqualified.
  An ended Session cannot collect remaining shell output through model tools.

### Tools and providers

- The Docker Sandbox shell can write the whole workspace, including `.git`. The [deployment checklist](../SECURITY.md#deployment-checklist) states the mitigation.
- Built-in tools validate arguments in code beside their declared JSON schema. The schema does not express per-operation fields.
- The selected Codex `auth.json` has a single-writer contract. A concurrent Codex CLI refresh makes Galatea fail closed with a `codex login` instruction.

## Client architecture

- Workspace, general settings, and recall replies travel as untyped JSON objects.
  The client reads them with lenient defaults, so a missing field becomes an empty value instead of an error.
  Capability pages use shared typed records and strict decoding before client state accepts them.
- Panel state stores these replies as JSON and selects panels by name strings.
- The terminal client commits frame view state, such as focus, scroll position, and reader geometry, directly under its lock.
  Reader geometry still derives from the drawn frame instead of entering the update as an input.
- User `!` commands support Linux glibc. The Windows detached-process path compiles but has no acceptance. macOS is unsupported.
- Discovery permission tests run on Linux. Windows and macOS discovery paths need execution on those platforms.

The [terminal scope](terminal-client.md#scope) defines required workflows and optional extensions.
This table records current limits within that scope.

| area | current boundary or remaining work |
|---|---|
| recovery feedback | Conditions retain operation and source identity, survive dismissal, and reject stale resolutions. Ownership of local and global errors is not yet consistent across surfaces. Recovery journeys need real-terminal acceptance. |
| selection and copying | Transcript bodies, summaries, and diagnostic values have source-aware selection. Browser labels can remain controls. Selection preservation is not yet consistent across readers. |
| input hints | Composer and major actions use effective key bindings. Panel-local hints are optional. Discoverability and pending feedback need acceptance. |
| paste | Bracketed paste remains literal and size-bounded. Ordinary key events carry no reliable paste identity. Timing-based detection and folded-paste editing are outside the required scope. |
| user shell sharing | Capture retains up to 128 KiB per stream. Sharing uses one text message with a 64 KiB limit, including its descriptive prefix. An oversized result stays local with a refusal notice. |
| content inspection | Text reads retain exact source and completeness. Binary or undecoded attachments show the latest loaded byte slice. Completeness feedback across readers is unqualified. |
| search | Backend recall matches decoded strings in retained history and surviving metadata. External content bodies and precise UI match locations are outside verified coverage. |
| symbols and colors | Unicode/Simple symbols and color fallback are implemented. Some generated labels still contain Unicode punctuation. Contrast, glyph widths, and font fallback need acceptance in the selected terminal. |
| clipboard | Native clipboard helpers are implemented. Interoperability needs a real copy-and-paste check. |
| accessibility | Keyboard operation has automated coverage. Real-terminal focus and readability need acceptance. Screen-reader support requires qualification for each claimed combination. |

### Terminal rendering and performance

- Width changes reflow loaded history. Row aggregation grows with loaded content, and large tables can take time to prepare.
- Unsafe Markdown appends can make the parser process an entire entry again.
- The glyph-cache budget does not limit loaded source text or all layout data.
- If a terminal reports no modes and lacks private mode save and restore, cleanup uses conventional defaults without acceptance.
- Terminals without color-change notifications keep startup colors. Actual IME composition has no acceptance.
- Deterministic tests cover input batching, bounded dispatcher work, and layout reuse. No fixed latency budget is enforced.

## Verification

[AGENTS.md](../AGENTS.md) defines the build and test targets.
`check` runs lint, the solution build, and the unit, integration, and e2e lists.
Tests use local fixtures, scripted models, and fake servers.
They do not establish real-provider or Docker acceptance, or an improvement in task quality.

| boundary | evidence |
|---|---|
| Runtime and storage | [Runtime tests](../tests/Galatea.Runtime.Tests) cover admission, redelivery, concurrency, cancellation, budgets, recovery, compaction, retention, goals, verification binding failures, reviews, and backup. |
| Model protocols | [Provider tests](../tests/Galatea.App.Tests/ProviderTests.fs) and [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs) cover native pairing, replay, malformed output, usage, transport failures, and bounded credential refresh. |
| Tools | [MCP tests](../tests/Galatea.App.Tests/McpTests.fs), [MCP HTTP tests](../tests/Galatea.App.Tests/McpHttpTests.fs), [file tests](../tests/Galatea.App.Tests/FileAdapterTests.fs), [shell tests](../tests/Galatea.App.Tests/ShellTests.fs), and [check tests](../tests/Galatea.App.Tests/CheckTests.fs) cover tool authority and recovery. Coverage includes protected directory names, deadlines, reconnection, concurrent HTTP session replacement, and cancellation ordering and isolation. |
| Backend lifecycle | [Host tests](../tests/Galatea.App.Tests/HostProcessTests.fs), [native tests](../tests/Galatea.App.Tests/NativeTests.fs), and [transport tests](../tests/Galatea.App.Tests/ClientTransportTests.fs) cover startup, multiple clients, disconnection, idle exit, failure, and shutdown. |
| Local HTTP | [Discovery tests](../tests/Galatea.App.Tests/BackendDiscoveryTests.fs), [HTTP tests](../tests/Galatea.App.Tests/HttpInputTests.fs), and [connection tests](../tests/Galatea.App.Tests/ConnectionTests.fs) cover private discovery, authentication, bounds, subscription, and response matching. |
| Client state and effects | [State tests](../tests/Galatea.App.Tests/ClientArchitectureStateTests.fs), [admission tests](../tests/Galatea.App.Tests/ClientAdmissionTests.fs), and [effect tests](../tests/Galatea.App.Tests/ClientEffectsTests.fs) cover ownership, interleavings, draft recovery, limits, and late results. |
| Terminal behavior | [Interaction tests](../tests/Galatea.App.Tests/TerminalInteractionTests.fs), [multiple-client tests](../tests/Galatea.App.Tests/MultiClientInteractionTests.fs), and [Terminal tests](../tests/Galatea.Terminal.Tests) exercise text, selection, layout, protocol events, and incremental frames. |
| Real client process | [Linux PTY tests](../tests/Galatea.App.Tests/TerminalPtyTests.fs) drive the actual TUI with fixtures. They establish exercised process behavior, not human visual acceptance. |

The [integrated Runtime test](../tests/Galatea.Runtime.Tests/IntegratedTests.fs) combines a large result, concurrent children, interrupted compaction, reopening, deferred reports, and a verified final goal.
It does not prove that a real model can rediscover all work from its request after recovery.

Earlier authorized live-provider runs predate the current code.
They do not establish the reliability of any provider or of the current task loop.

## Outstanding acceptance

Prioritize the selected operating system, terminal, provider, and enabled execution environment.
The [required journeys](client-acceptance.md#real-terminal-acceptance) define local acceptance.

- Live-provider compatibility, reliability, cost, and latency are unqualified, including the ChatGPT Lite endpoint.
  Paid runs need separate authorization and a concrete budget.
- Goal continuation and verification strategies have no comparative task evaluation.
- Docker deployment is unqualified. Shell fixtures use real local processes with a test Docker CLI.
- Backend detachment and the full suites run on Linux and macOS. Windows has unit coverage only.
- Startup, selection, scrolling, resize during streaming, IME, clipboard, colors, focus, and readability need human acceptance in the selected terminal.
  Screen-reader acceptance applies to each claimed combination.

## Deployment limits

Project configuration accepts only `model` and `reasoning_effort` in the selected workspace.
The implementation does not search parent directories or provide project trust registries and hooks.
Projects cannot activate their own providers or tools.
Skills load from installed directories.
Plugin support covers only the components in the [tool contract](tool-interface.md).

Delegation uses shared workspace directories and preserves inherited file scopes.
The parent coordinates concurrent edits.
The Docker shell requires full workspace authority, so narrower child scopes can make it unavailable.
