# Galatea

Galatea is designed as a persistent autonomous agent. It keeps its profile,
goals, memory, history, running work, and reminders outside any one model call.
For each decision, it builds a bounded context and uses configured tools with
durable recovery.

A replaceable model chooses replies, state updates, and tool calls. The runtime
records events, executes tools, preserves uncertainty, enforces resource
limits, and resumes after interruption.

## Current and Target Design

[ARCHITECTURE.md](ARCHITECTURE.md) and the subsystem notes listed under
[Documentation](#documentation) describe the intended design.
[Current Status](#current-status) is the authoritative inventory of implemented
and deferred target behavior.

Core, Runtime, and App implement the current durable loop. Read the
[Agent Loop](ARCHITECTURE.md#agent-loop) for the target flow and
[State](ARCHITECTURE.md#state) for the persistent agent model.

## Current Quick Start

Install the exact .NET SDK pinned by `global.json`, then run from the repository
root.

These commands use the current role, constitution, and store interface.

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build src/Galatea.App/Galatea.App.fsproj --no-restore -v quiet
dotnet run --project src/Galatea.App --no-build -- --role ./seed
```

Building the App project also builds its Core and Runtime project references.
See [AGENTS.md](AGENTS.md#build-test-run) for repository-wide build and test
commands.

The command uses the repository seed as an explicit role path. On first use,
Galatea records its constitution and optional profile in a new store. It does
not modify `seed/`. Without provider configuration, it uses a stub adapter.
For ongoing use, configure a [named role](#current-roles-and-seed). Without
`--store`, each role-and-project pair selects a different store.

To use a real provider:

1. Copy `galatea.config.example.json` to
   `~/.config/galatea/config.json`, or pass `--config <path>`.
2. Select an active provider profile.
3. Configure its credential source.

The current API-key profile schema uses the environment variable named by
`keyEnv`. The `openai-chatgpt` providers reuse a Codex login session.
Configuration stores credential references, never secret values. The example
file documents the current schema.

## Documentation

Choose the next document by the question you are answering:

| question | source |
|---|---|
| Why does the system have these boundaries? | [Architecture](ARCHITECTURE.md), the root design contract. |
| How are seed, skills, models, tools, directories, and limits selected? | [Layout and Configuration](docs/layout-and-config.md). |
| How are state, conversations, retained content, recovery, and model context handled? | [State, Memory, and Context](docs/memory.md). |
| How should local resources, commands, and exact text changes reach the model? | [Tool Interface](docs/tool-interface.md) and [Shell](docs/shell.md). |
| When is a separate agent context useful? | [Subagents](docs/subagents.md). |
| What are the trust and execution boundaries? | [Security](SECURITY.md) and the [Sandbox Boundary](docs/sandbox.md). |
| How should a change be made and verified? | [Agent Guide](AGENTS.md) and [Contributing](CONTRIBUTING.md). |
| How are project-owned MCP adapters mounted? | [Project MCP Servers](mcp/README.md). |

Read the architecture before changing the agent loop, state, context, or tool
lifecycle. Subsystem notes own mechanics and limits. The Current Status section
owns implemented and deferred feature status; SECURITY owns current security
claims.

## Current CLI Input and Output

- Type text on stdin.
- Use `@image <path> [caption]` for an image.
- Send Ctrl-D to stop input and let the process exit.

Each committed reply with non-empty rendered text creates one stdout JSONL
delivery with `sequence` and `text`. Delivery is at least once. A call-only or
empty-text reply remains in history but creates no stdout delivery.
Embedded newlines remain escaped. Logs and notices go to stderr.

## Current Status

The core loop is implemented. The lists below separate current behavior from
deliberately deferred boundaries. This section is a reference inventory, not
the first-read explanation.

Implemented:

- One SQLite store (`schema_version` 1) with transactional, retry-safe
  initialization, a recorded seed, append-only history, and
  separately linked runtime records. Incompatible versions and invalid
  cross-record references fail closed.
- Idempotent, serialized input acceptance; attempt-before-IO model and tool
  dispatch; three-state tool results; blocked progress while external
  operations may still run; recovery that checks the original operation
  without repeating it; and commit-before-delivery output. Bounded console
  input joins a stable history position before physical dispatch. Open
  attempts, accepted tool work, and operations that may still run preserve
  ordering. Input not yet accepted is explicitly accounted for at shutdown.
- Model-context size checks with content-addressed blobs and explicit omission,
  plus exact `recall` over memory, history, blobs, and replay data.
  History and replay-data searches materialize only a metadata-selected newest
  prefix under fixed record and stored UTF-8 byte limits. An exclusive cursor
  keeps every unselected candidate reachable.
- Strict UTF-8 for Galatea-owned file, protocol, process-pipe, and hashing bytes,
  plus durable byte-length metadata. Core uses a provider-independent UTF-8
  structural measure; valid provider-returned input token counts calibrate only
  the next session-local optional-history selection, never the hard size
  boundary.
- Built-in `recall`, `status`, `remember`/`retire`, `wake`, bounded `skill`, and
  joined scratch `spawn` tools.
- Configuration-enabled `run` with pipe-backed process sessions, plus stdio
  and HTTP MCP mounts.
- Finite limits for model context, individual input and protocol values,
  queues, provider/MCP interactions, direct skill-file reads, and model/tool
  actions per loop pass, with visible refusal, incompleteness, or pause on
  exhaustion.
- Native adapters for OpenAI-compatible Chat Completions, Anthropic Messages,
  OpenAI Responses, and standard/Lite ChatGPT subscription access. The
  subscription adapters use `codex login`; the current configuration shape is
  documented by `galatea.config.example.json`.

Deferred:

Each item states the current gap; the linked contract owns the target.

- **Seed, profile, goals, and autonomy.** Creation currently requires
  `constitution.md`, optionally seeds the reserved mutable `profile` memory,
  and furnishes the constitution on every model call. It does not implement
  `seed.md`, a durable goals view, or autonomous goal selection. See
  [State](ARCHITECTURE.md#state) and [Seed](ARCHITECTURE.md#seed).
- **State, context, threads, and retention.** Append-only history and linked
  runtime rows are retained indefinitely, and there is no consistent store
  backup operation. `recall` spans memory, history, blobs, and replay data.
  Model context omits explicit loop instructions, current goals, some source
  labels, and durable thread identity. Current `remember` and `retire` tools
  update reserved memory; the target instead commits profile, goal, and memory
  changes with the transition. Runtime does not run independent thread
  contexts concurrently. See
  [State, Memory, and Context](docs/memory.md).
- **Tool calls and output.** Linked attempt rows change status, and most model
  and tool I/O records intent before dispatch. Each non-empty reply creates one
  pending stdout delivery; output failure stops the loop. Current tool outcomes
  do not separate invocation outcome from effect settlement, and concurrent
  runs do not use the target one-dispatcher-per-store authorization boundary.
  See
  [Actions](ARCHITECTURE.md#actions),
  [Tool Interface](docs/tool-interface.md#lifecycle), and
  [Working Directory and Output](docs/layout-and-config.md#working-directory-and-output).
- **Configuration and tool publication.** Role and project select a store; up
  to three configuration layers replace top-level domains. MCP tools are
  discovered at startup, and the successful set stays fixed. There is no target
  live restriction gate, stable external-principal binding for credentials, or
  host-owned safety classification for discovered tools. See
  [Layout and Configuration](docs/layout-and-config.md).
- **Local tools and shell.** `open`, `search`, and `apply_patch` are absent;
  native media is image-only. Configured `run` publishes separate pipe-backed
  `run` and `run_session`, keeps the newest 65,536 unread UTF-8 bytes, and has
  no PTY. See [Tool Interface](docs/tool-interface.md) and
  [Shell](docs/shell.md).
- **Reminders and subagents.** The target `remind` and `cancel_reminder` tools
  are not implemented. Current `wake` is a model-triggered one-shot instant.
  `spawn` blocks on a scratch child and deletes it after return. There is no
  startup event, running subagent handle, or independently persistent peer-agent
  protocol. See [Agent Loop](ARCHITECTURE.md#agent-loop) and
  [Subagents](docs/subagents.md).
- **Scheduling.** Tool calls run serially. Runtime permits one model attempt per
  history position, and `maxCadenceSteps` can stop the process while work
  remains. There is no target continuation event or fair-turn rule across
  ready work. See [Agent Loop](ARCHITECTURE.md#agent-loop),
  [Concurrency](docs/tool-interface.md#concurrency), and
  [Limits](docs/layout-and-config.md#limits).
- **Finite work.** Some App rebuild, current-memory, wake, bootstrap, and
  blob-integrity paths still read complete growing values. A transition does
  not yet preserve the target minimum next context and separate recovery
  reserve. See
  [Limits](docs/layout-and-config.md#limits).
- **OS sandbox.** Host process adapters and local filesystem tools remain
  unconfined and may reach the selected store. They do not provide the target
  state-integrity boundary. See [Sandbox Boundary](docs/sandbox.md).

The existing Runtime can run independently, but it does not yet implement the
target seed semantics, explicit goals, concurrent threads, startup event,
autonomous continuation, retention policy, or durable subagent lifecycle.

## Current Roles and Seed

Roles live under `~/.config/galatea/roles/<name>/` unless `--role <path>` is
used. A role requires `constitution.md` and may contain `profile.md` and a
`skills/` directory.

The repository's `seed/constitution.md` is current seed material. The quick
start uses it by explicit path; Galatea never discovers it implicitly. For
ongoing use, a user may copy it into a named role. When a store is created,
Galatea records the exact constitution and optional profile in SQLite.
Existing stores do not follow later constitution or profile edits.

The current constitution is instruction-bearing and appears in every model
call. It should not duplicate provider or tool schemas, prescribe one universal
reasoning workflow, contain current work, or compensate for omitted inputs.

The optional profile becomes mutable durable context. Pinning controls repeated
inclusion and context cost, not permission.

An existing explicit store needs only `--store <dir>` to reopen. Optional
`--role` and `--project` values must match its recorded initial record; they
cannot retarget the agent.

Galatea uses a role's `skills/` directory automatically when it exists. These
procedure documents are read live rather than copied into the initial record.
Advanced config may set `skills` to `null` to disable them or to an absolute
path to use a different directory.

## License

Galatea is released under the [MIT License](LICENSE).
