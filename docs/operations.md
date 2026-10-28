# Common operations

Configuration lives in the automatically created [application data directory](layout-and-config.md#application-data).
Stop the backend before you edit `config.json`.
After the change, restart the backend.
Default launch owns Runtime; closing its terminal client stops execution.
An attached `open` client leaves the explicit shared host running when it closes.
If you run `serve` in the foreground, press Ctrl+C to request host shutdown.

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

In another terminal, run `dotnet run --project src/Galatea.App --no-build -- open`.
Send a message.
A reply confirms that the selected model handled a request.
The client shows credential or endpoint failures as problems.

An existing Session keeps its saved model selection.
To test the new default, use `/clear` to start a new conversation.

For ChatGPT subscription access, follow [Use a ChatGPT plan](#use-a-chatgpt-plan).
Other providers and credential fields are listed in [model configuration](layout-and-config.md#model-providers).
Keep raw keys out of configuration and version control.

## Use a ChatGPT plan

Stop the backend before changing registrations or signing out.
Run these commands from the repository root:

```sh
dotnet run --project src/Galatea.App -- auth login
dotnet run --project src/Galatea.App --no-build -- auth models
```

The login command opens **Continue with ChatGPT** in your browser.
If browser launch fails, open the displayed local URL on the same computer.
The callback listens only on `127.0.0.1` and expires after five minutes.
The model command lists model identifiers and display names for the selected account.
It does not perform paid inference.

Set the model section in your application configuration:

```json
{"model":{"kind":"openai-chatgpt","model":"your-model-id"}}
```

Replace `your-model-id` with an identifier from `auth models`.
Restart Galatea after saving the configuration.
Eligible requests use your ChatGPT plan and its applicable limits.
[ChatGPT usage settings](https://chatgpt.com/settings/usage) shows plan usage and app-specific limits.

Use `auth status` to inspect the selected account and plan permission.
If plan permission is disabled, run `auth consent` to request it explicitly.
Use `auth logout` to revoke the selected renewable session and clear its local tokens.
If revocation cannot be confirmed, disconnect Galatea in ChatGPT Settings.
An interrupted refresh can require `auth login` to recover.

Each authentication command accepts an optional absolute registration-file path.
For another account or workspace, run `auth login /absolute/path/account.json`.
Set `model.auth_file` to that path to select the registration for inference.
Without a path, commands select the configured subscription file or the documented default.
Keep registration files private; never place them in a repository.

For migration, remove the old private `base_url` and Codex `auth_file` settings.
Then complete `auth login` to create a Galatea registration.
Galatea does not use, refresh, or import Codex credentials.
The legacy `openai-chatgpt-lite` name selects the same official subscription adapter.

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

Start `serve` before the attached script commands below.

After you start a conversation, send a `goal` control with an `objective`.
Identify the Session with its identity or root selector.
For an existing goal, read its revision and send it as `expected_revision`.
Use `0` for a Session without a goal record.
These requests create a conversation selected as `docs` and give it a goal.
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
Describe acceptance criteria in the objective.
The model selects ordinary tools for tests and reviews before deciding completion.
The control rejects the obsolete `requirements` field.

A goal continues across natural model stops.
After restart, unfinished work stays paused until explicit resume.
When it needs input, the goal waits.
When it reaches a resource or continuation limit, the goal pauses.
Completion, failure, and cancellation each produce a structured outcome.

Use a real model for goals.
The echo stub cannot make goal decisions.
See [goal control fields](client.md#inbound-objects).

<a id="resolve-blocked-work"></a>

## Inspect unknown outcomes

After interruption, inspect the saved request and available tool handles.
Send observations as a message with their source.
Resume the Session explicitly when it should continue.
The next model request includes retained guidance and tool results.

Interrupted external operations are not replayed.
New observations do not replace an unknown result.
The obsolete `resolve` control is rejected.

A pause stops new task dispatch.
Tools that already run continue.
Runtime continues to record results from running tools.

Cancel stops the selected run and its open Goal, while retaining unread guidance.
The Session displays Stopped and waits for a new user message, Session resume, or explicit Goal activation.
A new message does not clear an independent pause or resource block.
Resume permits pending work without reactivating a cancelled Goal.
The next request includes the retained guidance and stop boundary.

Cancellation does not prove that an external process stopped.
Use `shell` termination and its observed result to assess a command process.

## Inspect history and compact a conversation

Open a saved Session to load its conversation history.
Use the conversation search and content reader to inspect retained records.
Script clients use `history` with `session_id` and a `conversation`, `record_text`, or `content_bytes` view.
A cursor continues the same snapshot; a new query includes later commits.
The model can use `open` for content digests that its Session has received.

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
