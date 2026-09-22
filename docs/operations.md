# Common operations

Configuration lives in the automatically created [application data directory](layout-and-config.md#application-data).
Stop Galatea before editing `config.json`, then restart it.

## Use a real model provider

Set `model.kind`, `model.model`, and the appropriate credential source in
[model configuration](layout-and-config.md#model-providers). For an API
provider, export the environment variable named by `key_env` in the launching
shell. For a ChatGPT subscription, use the selected Codex authentication file.
Keep raw keys out of configuration and version control.

## Give the agent local file access

Launch from the workspace. File tools use that directory by default.
Set `tools.local.root` only when the authorized root should differ from the
invocation directory. Add absolute exclusions as needed, or disable file tools
with `tools.local.enabled: false`.

`open` returns a byte range and its digest. Read the whole file before using
that digest to update or delete it. `apply_patch` refuses stale versions;
reread the file and revise the patch. Multi-file changes report which writes
are confirmed if another write fails.

The echo stub does not request tools. A tool-using model is required for tasks.
For command execution, configure a pre-existing
[Docker Sandbox](layout-and-config.md#docker-sandbox-and-local-tools).

## Mount an MCP server

Add a mount to the top-level `mcp` array. The configured command or HTTP URL
establishes its execution boundary. Startup discovers the server's tools and
prefixes their names. Use `tools` to search a large registry and select tool
contracts for subsequent model requests.

## Keep working toward a goal

After starting a conversation, send a `goal` control with its Session identity,
`objective`, and optional configured check names in `requirements`. A goal
continues across natural model stops and restarts. It waits for needed input,
pauses at resource or no-progress limits, and emits a structured outcome when
it completes, fails, or is cancelled. Use a real model; the echo stub cannot
make goal decisions. See [goal control fields](client.md#inbound-objects).

## Resolve blocked work

Inspect the Call and its external effect before resolving an unknown outcome.
Send an authorized `resolve` control with evidence and one of `retry`,
`returned`, or `failed`. Retrying reuses the original Call identity.
A model Call cannot be resolved as returned because that would invent a model
response. See [operator resolution](tool-interface.md#operator-resolution).

A pause stops new dispatch without cancelling tools already running. A cancel
records a boundary and prevents later task actions; it does not assert that an
external process stopped. Use `shell` termination and its observed result to
assess a command process.

## Inspect history and compact a conversation

`recall` searches the Session's history or retained content metadata. A cursor
continues the same snapshot; start a new query to see later commits. Empty
pages can have a cursor because each scan is bounded. Use a record identity,
`offset`, and `max_bytes` to read the rest of a large record. `open` reads content
digests that the Session has received.

Send a `compact` control to summarize older conversation while retaining
complete recent turns. This records a model Call and consumes budget. Existing
records remain searchable; a summary does not replace the original evidence.
[Context settings](layout-and-config.md#context-and-compaction) govern automatic
compaction.

## Back up or restore a store

The database and referenced content belong together. Do not copy a live WAL
database as a single file. The [store reference](layout-and-config.md#store-and-backup)
and [implementation status](status.md) identify the available backup path.
