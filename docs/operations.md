# Common operations

Configuration lives in the automatically created [application data directory](layout-and-config.md#application-data).
Stop the backend before you edit `config.json`.
After the change, restart the backend.
Closing a terminal client leaves the backend and admitted work running.
If you run `serve` in the foreground, press Ctrl+C to request backend shutdown.

## Use a real model provider

For the Responses API, put this model section in `config.json`.
Replace `your-model-id` with a model that your account can use:

```json
{"model":{"kind":"openai-responses","model":"your-model-id","key_env":"OPENAI_API_KEY"}}
```

Set `OPENAI_API_KEY` in the environment that launches the backend.
Then run this command:

```sh
dotnet run --project src/Galatea.App --no-build -- serve
```

In another terminal, open the client.
Send a message.
A reply confirms that the selected model handled a request.
The client shows credential or endpoint failures as problems.

An existing Session keeps its saved model selection.
To test the new default, use `/clear` to start a new conversation.

For a ChatGPT subscription, use `openai-chatgpt` or `openai-chatgpt-lite` and the selected Codex authentication file.
Other providers and credential fields are listed in [model configuration](layout-and-config.md#model-providers).
Keep raw keys out of configuration and version control.

## Give the agent local file access

Launch the client from the workspace.
New local Sessions receive file access to that directory by default.
Set `tools.local.root` to limit the permitted working directories and file scopes.
The configured root is an authority ceiling.
A new Session uses its selected working directory as its initial workspace scope.

If necessary, add absolute exclusions.
To disable workspace file access, set `tools.local.enabled` to `false`.

The `open` file tool returns a byte range and its digest.
Before you use that digest to update or delete the file, read the whole file.
`apply_patch` refuses stale versions.
If it refuses a stale version, read the file again.
Then revise the patch.
If one write fails, a multi-file change reports the writes that it confirmed.

The echo stub does not request tools.
Use a tool-using model for tasks that need tools.
For command execution, configure a pre-existing [Docker Sandbox](layout-and-config.md#docker-sandbox-and-local-tools).

The terminal client's `!` commands run locally under your operating system account.
These commands use the selected conversation directory.
They do not use the agent's Docker Sandbox.
The terminal client owns their process lifetime.

## Mount an MCP server

Add a mount to the top-level `mcp` array.
The configured command or HTTP URL establishes its execution boundary.
At startup, Galatea discovers the server's tools and adds their name prefixes.
To inspect loaded tools, open `/tools` in the terminal client.

The model uses `tools` to search a large registry.
Its selections supply tool contracts for subsequent requests.

## Keep working toward a goal

After you start a conversation, send a `goal` control with an `objective`.
Identify the Session with its identity or root selector.
For an existing goal, read its revision and send it as `expected_revision`.
Use `0` for a Session without a goal record.
For example, these requests create a conversation selected as `docs` and give it a goal:
Replace `/path/to/workspace` with an existing absolute directory.

```sh
printf '%s\n' '{"kind":"message","id":"docs-start-1","session":"docs","workdir":"/path/to/workspace","text":"Review the README for missing setup steps."}' | dotnet run --project src/Galatea.App --no-build -- open
printf '%s\n' '{"kind":"control","id":"docs-goal-1","session":"docs","control":"goal","expected_revision":0,"objective":"Review the README and report any missing setup steps."}' | dotnet run --project src/Galatea.App --no-build -- open
```

Each command emits JSONL responses and events.
Match the `accepted` receipt by request ID.
At EOF, `open` waits for pending responses before it exits.
Use a new `id` for each new request.
To retrieve a receipt, send the same request with the same ID again.
Galatea does not apply that request again.

Watch the conversation in the terminal client.
To inspect its saved state, send this query:

```sh
printf '%s\n' '{"kind":"sessions","id":"docs-state-1","query":"docs"}' | dotnet run --project src/Galatea.App --no-build -- open
```

The response contains matching Session snapshots with goal and budget state.
To require checks before success, add their configured names to `requirements`.
If the Session can use the configured `tests` check, specify `"requirements":["tests"]`.

A goal continues across natural model stops and backend restarts.
When it needs input, the goal waits.
When it reaches a resource or continuation limit, the goal pauses.
Completion, failure, and cancellation each produce a structured outcome.

Use a real model for goals.
The echo stub cannot make goal decisions.
See [goal control fields](client.md#inbound-objects).

## Resolve blocked work

Before you resolve an unknown outcome, inspect the Call and its external effect.
Send an authorized `resolve` control with evidence.
Select `retry`, `returned`, or `failed`.
Retrying reuses the original Call identity.
Runtime refuses `returned` resolutions for model Calls because such resolutions would invent a model response.
See [operator resolution](tool-interface.md#operator-resolution).

A pause stops new task dispatch.
Tools that already run continue.
Runtime continues to record results and reconcile effects.

A cancel records a boundary that prevents later task actions.
Cancellation does not prove that an external process stopped.
Use `shell` termination and its observed result to assess a command process.

## Inspect history and compact a conversation

The `recall` tool searches the Session's history or retained content metadata.
A cursor continues the same snapshot.
To see later commits, start a new query.
Empty pages can have a cursor because each scan is bounded.
To read the rest of a large record, specify its identity, `offset`, and `max_bytes`.
`open` reads content digests that the Session has received.

Send a `compact` control to summarize older conversation while retaining complete recent turns.
This records a model Call and consumes budget.
Existing records remain searchable.
A summary does not replace the original evidence.

```sh
printf '%s\n' '{"kind":"control","id":"docs-compact-1","session":"docs","control":"compact"}' | dotnet run --project src/Galatea.App --no-build -- open
```

The receipt confirms admission.
Later Session state and history show whether compaction completed or needs attention.
[Context settings](layout-and-config.md#context-and-compaction) govern automatic compaction.

## Back up or restore a store

The database and referenced content belong together.
Do not copy a live WAL database as a single file.
Use the backup and restore commands in the [store reference](layout-and-config.md#store-and-backup).
See [implementation status](status.md) for remaining limitations.
