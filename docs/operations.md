# Common operations

After the [quick start](../README.md#quick-start), use this guide to connect a
model, grant file access, add tools, or manage stored data. The examples edit
`config.json` in the [application data directory](layout-and-config.md#application-data).

## Use a real model provider

1. Stop the running Galatea process.
2. Make the credential available through the environment variable named by
   `key_env`. Use the secret-injection mechanism of your shell or deployment;
   do not put the credential in `config.json`.
3. Replace the stub `model` object. This minimal example uses OpenAI Responses:

   ```json
   {
     "model": {
       "kind": "openai-responses",
       "model": "<model-name>",
       "key_env": "OPENAI_API_KEY"
     }
   }
   ```

4. Open the agent and enter a simple request:

   ```sh
   dotnet run --project src/Galatea.App --no-build
   ```

Configuration and data-directory validation happen before the store opens.
Startup checks that the configured credential source exists. The remote
service validates the credential on the first model request. Receiving a
JSONL reply confirms that Galatea can call the model, save its response, and
deliver the reply. Successful startup alone does not verify the credential.
Other provider kinds and fields are defined in
[Layout and configuration](layout-and-config.md#model-providers).

## Give the agent local file access

1. Choose an existing absolute workspace outside the application data directory.
2. Add a `tools.local` object. Start with file access only:

   ```json
   {
     "model": { "kind": "stub" },
     "tools": {
       "skills": true,
       "local": {
         "root": "/absolute/workspace",
         "exclude": ["/absolute/workspace/private"],
         "files": true
       },
       "mcp": []
     }
   }
   ```

3. Open the agent with a working directory inside that root:

   ```sh
   dotnet run --project src/Galatea.App --no-build -- --cwd /absolute/workspace
   ```

The stub verifies activation but does not request tools. With a tool-using
provider, ask the agent to read a known file, then confirm that excluded and
out-of-root paths remain unavailable. On Windows, use absolute Windows paths
and escape each backslash in JSON.

Enable the shell only after creating and reviewing a Docker Sandbox. Its
workspace must equal `tools.local.root`; see
[Docker Sandbox and local tools](layout-and-config.md#docker-sandbox-and-local-tools).

## Mount an MCP server

1. Build or install the server independently.
2. Add one explicit mount under `tools.mcp` and use a unique `prefix`. An HTTP
   mount requires an absolute URL. A stdio command may use the host `PATH`, but
   an absolute executable path makes deployment resolution explicit.
3. Open the agent. Startup succeeds only after the entire mount initializes
   and all tool pages pass validation.
4. With a tool-using provider, ask it to call `status`. The returned
   `offered_tools` array contains each published `<prefix>_<tool-name>`.

Transport fields and discovery limits are in
[Layout and configuration](layout-and-config.md#mcp-mounts).

## Back up or restore a store

The shipped CLI has no backup or restore command. A host application calls the
`Galatea.Runtime.Backup` API.

1. Stop scheduling and recovery. Confirm that shell sessions and their host
   processes have ended and no shell I/O remains in progress.
2. Call `Backup.create` with an open store, explicit `BackupLimits`, and a new
   backup directory.
3. Copy deployment-owned configuration, packages, and credentials separately.
4. To restore, call `Backup.restore` with the backup directory and an absent
   target store directory. It validates the complete artifact before
   publishing the target.

The callable API, artifact contents, and shell preconditions are defined in
[Store and backup](layout-and-config.md#store-and-backup).

## Resolve blocked work

The shipped CLI also has no blocked-operation command. An application using
Runtime resolves one in three steps:

1. Inspect the stored Operation and check the file, process, or service it
   acted on for evidence of what happened.
2. Select `Retry`, `Returned`, or `Failed` using the exact rules in
   [Operator resolution](tool-interface.md#operator-resolution).
3. Call [`AgentOperation.resolve`](../src/Galatea.Runtime/AgentOperation.fs) with
   the selected value, resolver source, and resolution time.

Choose a resolution only when the evidence supports it, even if the blocked
operation is preventing new work from starting.
