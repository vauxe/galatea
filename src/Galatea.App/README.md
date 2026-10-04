# Galatea.App

App loads configuration and creates model and tool adapters.
It connects users to the execution engine.
It assembles [Core](../Galatea.Core/README.md),
[Runtime](../Galatea.Runtime/README.md), [Protocol](../Galatea.Protocol/README.md),
and [Tui](../Galatea.Tui/README.md).

## Startup path

`Program` routes command-line arguments. The terminal UI and `open` share [Connection](Connection.fs).
`HostProcess` supplies the backend launch command.
When necessary, the connection starts a candidate backend and waits for readiness.
The `open` command uses `LocalClient` to relay JSON Lines.
The connection discovers the local HTTP endpoint and merges responses with NDJSON events.

The `serve` command starts `AgentHost`.
The host loads configuration and opens the store.
It creates providers and tools, then constructs Runtime's `Execution`.
It coordinates recovery, scheduling, client requests, and Runtime notifications.

## Source map

| files | responsibility |
|---|---|
| [Program.fs](Program.fs), [HostProcess.fs](HostProcess.fs), [LocalClient.fs](LocalClient.fs) | Route commands, launch and detach the backend, and bridge the stdio client connection. |
| [Connection.fs](Connection.fs), [BackendDiscovery.fs](BackendDiscovery.fs) | Discover the private endpoint, start the backend, and share bounded HTTP communication between clients. |
| [AgentHost.fs](AgentHost.fs) | Assemble backend services and manage host lifetime. |
| [Config.fs](Config.fs), [AgentDirectory.fs](AgentDirectory.fs), [Maintenance.fs](Maintenance.fs) | Load configuration, initialize application data, and perform backup and restore. |
| [Model/ProviderTypes.fs](Model/ProviderTypes.fs), [Model/ProviderFactory.fs](Model/ProviderFactory.fs), other `Model/` files | Classify and create providers. Handle codecs, streams, media, authentication, and transports. |
| [FileTools.fs](FileTools.fs), [LocalFiles.fs](LocalFiles.fs), `LocalFile*.fs`, [WorkspaceCopy.fs](WorkspaceCopy.fs) | Enforce file scopes, apply version-checked patches, and create isolated workspace copies. |
| [Shell.fs](Shell.fs), other `Shell*.fs` files, [DockerSandbox.fs](DockerSandbox.fs) | Run the shell adapter and durable worker. Check authority and connect to Docker Sandbox. |
| [McpTools.fs](McpTools.fs), other `Mcp*.fs` files | Implement MCP transports, handshake, discovery, and tool adapters. |
| [Skills.fs](Skills.fs), [AgentPlugins.fs](AgentPlugins.fs) | Load installed packages and Skills and read confined resources. |
| [DelegateTool.fs](DelegateTool.fs), [CheckTool.fs](CheckTool.fs), [ReviewCheck.fs](ReviewCheck.fs) | Implement delegation, configured checks, and snapshot reviews. |
| [BuiltinTools.fs](BuiltinTools.fs), [RecallTool.fs](RecallTool.fs), [TimerTool.fs](TimerTool.fs), [ToolDiscovery.fs](ToolDiscovery.fs) | Define tool declarations and publication policy. Provide status, recall, timers, and tool selection. |
| [ClientTransport.fs](ClientTransport.fs), [HttpInput.fs](HttpInput.fs), [Attachments.fs](Attachments.fs) | Connect clients, accept HTTP input, and admit attachments. |
| [ClientBinding.fs](ClientBinding.fs), [ClientControl.fs](ClientControl.fs), [ClientCapabilities.fs](ClientCapabilities.fs) | Validate client bindings and controls and expose authorized capabilities. |
| [ClientWorkspace.fs](ClientWorkspace.fs), [ClientSettings.fs](ClientSettings.fs) | Authorize file and Git inspection. Capture references and update configuration. |
| [ClientPresentation.fs](ClientPresentation.fs), [GoalPresentation.fs](GoalPresentation.fs), [AgentContext.fs](AgentContext.fs) | Project backend records for clients and assemble model instructions and notes. |
| [Json.fs](Json.fs), [UnicodeText.fs](UnicodeText.fs), [BoundedIO.fs](BoundedIO.fs), [HttpBody.fs](HttpBody.fs), [ContentMedia.fs](ContentMedia.fs) | Parse data and process text and media. Bound I/O operations and HTTP body reads. |

Start with `Program` and `AgentHost`.
Then follow the required adapter or client path.
Tools implement Runtime's `ToolAdapter` contract.
`AgentHost` assembles these tools.
[Galatea.App.fsproj](Galatea.App.fsproj) lists all files in F# compilation order.

Exact behavior belongs to [configuration](../../docs/layout-and-config.md),
[providers](../../docs/providers.md), [tools](../../docs/tool-interface.md),
[shell](../../docs/shell.md), [delegation](../../docs/subagents.md), and
[clients](../../docs/client.md).
