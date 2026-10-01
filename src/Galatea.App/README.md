# Galatea.App

App loads configuration, creates model and tool adapters, and connects users
to the execution engine. It assembles [Core](../Galatea.Core/README.md),
[Runtime](../Galatea.Runtime/README.md),
[Protocol](../Galatea.Protocol/README.md), and [Tui](../Galatea.Tui/README.md).

## Startup path

`Program` routes command-line arguments. The default terminal UI, `open`, and
`--request` connect through `Tui.Connection.Connect`. `HostProcess` supplies
the backend launch command; the connection starts a candidate when needed
and waits for readiness. `open` uses `LocalClient` to relay JSON Lines, while
`--request` sends one protocol request.

The `serve` path starts `AgentHost`, which loads configuration, opens the store,
creates providers and tools, and constructs Runtime's `Execution`. It then
coordinates recovery, scheduling, client requests, and Runtime notifications.

## Source map

| files | responsibility |
|---|---|
| [Program.fs](Program.fs), [HostProcess.fs](HostProcess.fs), [LocalClient.fs](LocalClient.fs) | Command routing, backend launch and process detachment, and the stdio client bridge. |
| [AgentHost.fs](AgentHost.fs) | Assemble the store, adapters, execution engine, and client services; manage host lifetime. |
| [ClientWorkspace.fs](ClientWorkspace.fs), [ClientSettings.fs](ClientSettings.fs) | Authorized file and Git inspection, retained reference capture, and atomic configuration updates. |
| [Config.fs](Config.fs), [AgentDirectory.fs](AgentDirectory.fs), [Maintenance.fs](Maintenance.fs) | Parse configuration, initialize application data, and expose backup/restore commands. |
| [Model/ProviderTypes.fs](Model/ProviderTypes.fs), [Model/ProviderFactory.fs](Model/ProviderFactory.fs), and the other `Model/` files | Classify providers and create model adapters; encode provider protocols, process streams, resolve media, and handle authentication and transports. |
| [FileTools.fs](FileTools.fs), `LocalFile*.fs`, [WorkspaceCopy.fs](WorkspaceCopy.fs) | Scoped file tools, version-checked patches, and isolated workspace copies. |
| [Shell.fs](Shell.fs), `Shell*.fs`, [DockerSandbox.fs](DockerSandbox.fs) | Shell adapter, durable worker evidence, command checks, and Docker Sandbox integration. |
| [McpTools.fs](McpTools.fs) and the other `Mcp*.fs` files | MCP connections, discovery, and tool adapters. |
| [Skills.fs](Skills.fs), [AgentPlugins.fs](AgentPlugins.fs) | Load packages and Skills from their installed directories and read confined resources. |
| [DelegateTool.fs](DelegateTool.fs), [CheckTool.fs](CheckTool.fs), [ReviewCheck.fs](ReviewCheck.fs) | Delegation, configured checks, and snapshot reviews. |
| [BuiltinTools.fs](BuiltinTools.fs), [RecallTool.fs](RecallTool.fs), [TimerTool.fs](TimerTool.fs), [ToolDiscovery.fs](ToolDiscovery.fs) | Shared tool declarations and publication policy, status, recall, timers, and tool selection. |
| [ClientTransport.fs](ClientTransport.fs), [HttpInput.fs](HttpInput.fs), the other `Client*.fs` files, [GoalPresentation.fs](GoalPresentation.fs), [Attachments.fs](Attachments.fs) | Client transport, binding and control validation, protocol notifications, and attachment admission. |
| [AgentContext.fs](AgentContext.fs) | Assemble instructions and notes for model requests. |
| [Json.fs](Json.fs), [UnicodeText.fs](UnicodeText.fs), [BoundedIO.fs](BoundedIO.fs), [HttpBody.fs](HttpBody.fs), [ContentMedia.fs](ContentMedia.fs) | Shared parsing, text, size-limited stream and HTTP body reading, and media helpers. |

Start with `Program` and `AgentHost`, then follow the adapter or client path
you need. New provider behavior belongs under `Model/`; tools implement
Runtime's `ToolAdapter` contract and are assembled in `AgentHost`.
[Galatea.App.fsproj](Galatea.App.fsproj) lists all files in F# compilation order.

Exact behavior belongs to [configuration](../../docs/layout-and-config.md),
[providers](../../docs/providers.md), [tools](../../docs/tool-interface.md),
[shell](../../docs/shell.md), [delegation](../../docs/subagents.md), and
[clients](../../docs/client.md).
