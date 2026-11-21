# Galatea.App

App loads configuration, creates model and tool adapters, and runs them on the [`Galatea.Agent`](../Galatea.Agent) core.
It also contains the [Protocol](Protocol/README.md), [Terminal](Terminal/README.md), and [Tui](Tui/README.md) modules, which keep their own namespaces and direct tests.
Common, Media, Providers, Tools, Transport, and Backend each use the matching `Galatea.App.<directory>` namespace.

## Startup path

`Program` routes command-line arguments and owns foreground shutdown signals.
An interactive launch, `attach`, and `list` find or start the background host through [Supervisor](Supervisor.fs) and attach with [HttpClientConnection](Transport/HttpClientConnection.fs).
`host` runs `AgentBackend.start` over [HttpInput](Transport/HttpInput.fs) under the supervisor lock. The background form detaches and exits when idle.
A redirected launch runs `AgentBackend.standalone` with [InProcessTransport](Transport/InProcessTransport.fs) and `ScriptClient` for plain text or JSONL.

`AgentBackend` loads configuration, builds services through [Composition](Backend/Composition.fs) (provider adapter and tool set), opens the store, publishes the host record, settles orphaned roots, and serves client requests.
`Composition` supplies Media's image detection and preparation to the `read` tool.
`AgentService` owns the core `Host` for one transport; [BackendProjection](Backend/BackendProjection.fs) and [BackendPresentation](Backend/BackendPresentation.fs) map stored Sessions, messages, and tasks to protocol records as pure functions, and the terminal client derives its display from those records.
Startup failure or exit closes MCP mounts and other acquired resources within the shared cleanup wait.

## Source map

| files | responsibility |
|---|---|
| [Program.fs](Program.fs), [Supervisor.fs](Supervisor.fs), [ScriptClient.fs](ScriptClient.fs), [AuthCommands.fs](AuthCommands.fs) | Command routing, the background host's start and detachment, headless scripts, and authentication. |
| [Config.fs](Config.fs), [ClientSettings.fs](ClientSettings.fs), [Maintenance.fs](Maintenance.fs) | Configuration, settings reads and updates, backup, and restore. |
| [Backend/](Backend/) | Client protocol on the core host: composition, request handling, projection, presentation, Session files, and instruction assembly. |
| [ClientTransport.fs](Transport/ClientTransport.fs), [InProcessTransport.fs](Transport/InProcessTransport.fs), [HttpInput.fs](Transport/HttpInput.fs), [HttpClientConnection.fs](Transport/HttpClientConnection.fs), [BackendDiscovery.fs](Transport/BackendDiscovery.fs) | In-process connections, bounded loopback HTTP, and the private host registry. |
| [Providers/](Providers/) | `ModelAdapter` for each dialect, including request encoding, streaming, response decoding, transports, and bounds. |
| [ProviderTypes.fs](Providers/ProviderTypes.fs), [ProviderErrors.fs](Providers/ProviderErrors.fs), [ProviderHttp.fs](Providers/ProviderHttp.fs), [ModelCapabilities.fs](Providers/ModelCapabilities.fs), [models.json](Providers/models.json) | Provider kinds and configuration, error classification, HTTP helpers, and the bundled image capability catalog. |
| [ChatGptOAuth.fs](Providers/ChatGptOAuth.fs), [ChatGptCredentials.fs](Providers/ChatGptCredentials.fs), [ChatGptAuth.fs](Providers/ChatGptAuth.fs), [ChatGptLogin.fs](Providers/ChatGptLogin.fs) | ChatGPT sign-in, credential storage, and refresh. |
| [Tools/](Tools/) | `read`, `edit`, `write`, `shell`, `skill`, MCP tool adapters, and the `ToolSet` factory. |
| [McpContracts.fs](Tools/McpContracts.fs), [McpStdioTransport.fs](Tools/McpStdioTransport.fs), [McpJsonRpcClient.fs](Tools/McpJsonRpcClient.fs), [McpHandshake.fs](Tools/McpHandshake.fs), [McpHttpClient.fs](Tools/McpHttpClient.fs), [McpDiscovery.fs](Tools/McpDiscovery.fs) | MCP contracts, stdio and HTTP transports, handshake, and discovery. |
| [Skills.fs](Tools/Skills.fs), [AgentPlugins.fs](Tools/AgentPlugins.fs) | Installed Skills and plugin packages. |
| [DockerSandbox.fs](Tools/DockerSandbox.fs), [ExecutionEnvironment.fs](Tools/ExecutionEnvironment.fs), [ShellProcess.fs](Tools/ShellProcess.fs) | Docker Sandbox activation and policy checks, command planning, and process launch. |
| [ImagePreparation.fs](Media/ImagePreparation.fs), [ImageColorProfile.fs](Media/ImageColorProfile.fs), [ContentMedia.fs](Media/ContentMedia.fs) | Image type detection, decoding, color profiles, and resizing. |
| [OwnedProcess.fs](Common/OwnedProcess.fs), [LinuxChildProcesses.fs](Common/LinuxChildProcesses.fs), [WindowsProcessJob.fs](Common/WindowsProcessJob.fs), [HelperProcess.fs](Common/HelperProcess.fs), [ResourceCleanup.fs](Common/ResourceCleanup.fs) | Process ownership, descendant cleanup, and bounded cleanup waits. |
| [CommandProcessContracts.fs](Common/CommandProcessContracts.fs), [CommandProcess.fs](Common/CommandProcess.fs), [LinuxCommandProcess.fs](Common/LinuxCommandProcess.fs), [WindowsCommandProcess.fs](Common/WindowsCommandProcess.fs) | Shared noninteractive commands with closed stdin and separate output pipes. |
| [AgentDirectory.fs](Common/AgentDirectory.fs), [HostFilePath.fs](Common/HostFilePath.fs) | Application data initialization and local path and link checks. |
| [StrictJson.fs](Common/StrictJson.fs), [Text.fs](Common/Text.fs), [UnicodeText.fs](Common/UnicodeText.fs), [BoundedIO.fs](Common/BoundedIO.fs), [HttpBody.fs](Common/HttpBody.fs), [ResultWorkflow.fs](Common/ResultWorkflow.fs) | Strict decoding, text and digest values, bounded reads and line framing, and the `result` workflow. |

Start with `Program` and `Backend/AgentBackend.fs`, then follow the adapter or client path you need.
The in-process harness lives in [BackendFixture.fs](../../tests/Galatea.App.Tests/BackendFixture.fs).
[Galatea.App.fsproj](Galatea.App.fsproj) lists all files in F# compilation order.

Exact behavior belongs to [configuration](../../docs/configuration.md), [agent core](../../docs/agent.md), [providers](../../docs/providers.md), [execution](../../docs/execution.md), and [clients](../../docs/client.md).

## Optional avatar presentation

[Avatar](Avatar) contains the PMX loader, animation evaluator, GPU bridge, and frame coordinator.
[Tui.AvatarView](Tui/AvatarView.fs) connects that renderer to the selected conversation without submitting backend work.
[Terminal avatar](../../docs/avatar.md) defines configuration, resource ownership, and build requirements.
