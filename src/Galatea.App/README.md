# Galatea.App

App loads configuration and creates model and tool adapters.
It connects users to the execution engine.
It hosts [Runtime](../Galatea.Runtime/README.md) and contains the
[Protocol](Protocol/README.md), [Terminal](Terminal/README.md), and [Tui](Tui/README.md) modules.
These modules retain their logical namespaces and direct tests.

## Startup path

`Program` routes command-line arguments and owns foreground shutdown signals.
Default launch uses [InProcessTransport](InProcessTransport.fs) for direct client operations.
The `open` command uses [HttpClientConnection](HttpClientConnection.fs) to attach to an existing shared host.
Interactive streams select the TUI; redirected streams select `ScriptClient` for plain text or JSONL.
Standalone script EOF drains accepted work; attached script EOF waits only for request responses.
The HTTP connection merges responses with NDJSON events.

The `serve` command starts `AgentHost`.
The host loads configuration and opens the store.
It creates providers and tools, then constructs Runtime's `Execution`.
It coordinates recovery, scheduling, client requests, and Runtime notifications.

MCP setup accepts host cancellation and retains ownership until cleanup.
On startup failure or exit, the host attempts every registered mount cleanup independently.
The shared wait limit reports unfinished cleanup without hiding earlier failures.
Shell command sessions end with the backend; host cleanup terminates every command and waits within the shared limit.
The shell rechecks launch cancellation after every Store change, so Resume cannot preserve an old stopped command.

App supplies child cleanup independently of tool activation.
It asks each shell target to terminate and confirm the commands that child launched.
Runtime receives confirmed completion or a reason containing unresolved handles.

## Source map

| files | responsibility |
|---|---|
| [Program.fs](Program.fs), [InProcessTransport.fs](InProcessTransport.fs), [ScriptClient.fs](ScriptClient.fs) | Own foreground execution, connect direct clients, and apply script EOF policies. |
| [HttpClientConnection.fs](HttpClientConnection.fs), [BackendDiscovery.fs](BackendDiscovery.fs) | Discover the private endpoint and share bounded HTTP communication between clients. |
| [AgentHost.fs](AgentHost.fs), [ResourceCleanup.fs](ResourceCleanup.fs) | Assemble backend services, manage host lifetime, and bound resource cleanup waits. |
| [ResultWorkflow.fs](ResultWorkflow.fs) | Compose request and response validation with short-circuiting and resource cleanup. |
| [BackendRequests.fs](BackendRequests.fs) | Handle each client request against the running backend and return expected failures as results, including capture-token refusals. |
| [Config.fs](Config.fs), [AgentDirectory.fs](AgentDirectory.fs), [Maintenance.fs](Maintenance.fs) | Load configuration, initialize application data, and perform backup and restore. |
| [Model/ProviderTypes.fs](Model/ProviderTypes.fs), [Model/ProviderFactory.fs](Model/ProviderFactory.fs), other `Model/` files | Classify and create providers. Handle codecs, streams, media, authentication, and transports. |
| [Model/ProviderErrors.fs](Model/ProviderErrors.fs) | Classify native errors, retain diagnostics, and combine execution evidence with common outcomes. |
| [ContentTool.fs](ContentTool.fs) | Read shared retained evidence by digest or entry ID. |
| [Model/ModelCapabilities.fs](Model/ModelCapabilities.fs), [Model/models.json](Model/models.json) | Resolve image capabilities for the selected model and endpoint, with explicit overrides. |
| [ImageColorProfile.fs](ImageColorProfile.fs) | Preserve original RGB ICC data when re-encoding PNG, JPEG, and WebP images. |
| [ImagePreparation.fs](ImagePreparation.fs) | Decode, normalize, and resize model images under explicit detail budgets. |
| [ViewImageTool.fs](ViewImageTool.fs) | Validate sandbox images and return retained bytes with image detail. |
| [ExecutionEnvironment.fs](ExecutionEnvironment.fs) | Read files in the selected environment, check its policy, and run bounded commands with owned processes. |
| [HostFileAccess.fs](HostFileAccess.fs), `HostFile*.fs` | Bound host reads for clients and workspace instructions. |
| [ToolAuthorizationCoordinator.fs](ToolAuthorizationCoordinator.fs) | Apply backend tool policy and coordinate shared authorization before adapter execution. |
| [ReviewFiles.fs](ReviewFiles.fs), [ToolApprovalReviewer.fs](ToolApprovalReviewer.fs) | Run bounded independent review with descriptor-bound read-only workspace inspections. |
| [Shell.fs](Shell.fs), [ShellCommands.fs](ShellCommands.fs), [ShellContracts.fs](ShellContracts.fs) | Run sandbox commands and explicitly approved host commands through host-owned command sessions. |
| [DockerSandbox.fs](DockerSandbox.fs) | Activate a Docker Sandbox binding and verify its identity and policy. |
| [LinuxChildProcesses.fs](LinuxChildProcesses.fs) | Check Linux helper ownership, signal stable process handles, and reap adopted child exits. |
| [HelperProcess.fs](HelperProcess.fs) | Start the application helper from the current executable or assembly. |
| [OwnedProcess.fs](OwnedProcess.fs) | Own Linux command lifetime and descendant cleanup through a separate control pipe. |
| [WindowsProcessJob.fs](WindowsProcessJob.fs) | Create and assign process jobs that terminate their members when closed. |
| [McpTools.fs](McpTools.fs), other `Mcp*.fs` files | Implement MCP transports, handshake, discovery, and tool adapters. |
| [Skills.fs](Skills.fs), [AgentPlugins.fs](AgentPlugins.fs) | Load installed packages and Skills and read confined resources. |
| [DelegateTool.fs](DelegateTool.fs) | Implements child Session creation, messages, follow-ups, inspection, waiting, and cancellation. |
| [ToolContracts.fs](ToolContracts.fs) | Construct tool declarations and validate operation fields. |
| [QuestionTool.fs](QuestionTool.fs) | Records structured questions and admits explicitly correlated user answers. |
| [ClientTransport.fs](ClientTransport.fs), [HttpInput.fs](HttpInput.fs), [Attachments.fs](Attachments.fs) | Decode HTTP requests, dispatch typed operations, subscribe to events, and admit attachments. |
| [BindingValidation.fs](BindingValidation.fs), [ClientControl.fs](ClientControl.fs), [ClientCapabilities.fs](ClientCapabilities.fs) | Validate Session bindings and client controls and expose authorized capabilities. |
| [ClientWorkspace.fs](ClientWorkspace.fs), [ClientSettings.fs](ClientSettings.fs) | Authorize file and Git inspection. Capture references and update configuration. |
| [ClientHistory.fs](ClientHistory.fs) | Read retained history and authorized content. Fit captured pages to the response limit. |
| [ClientProjection.fs](ClientProjection.fs), [GoalPresentation.fs](GoalPresentation.fs), [AgentContext.fs](AgentContext.fs) | Project backend records for clients and assemble model instructions with optional note paths. |
| [Json.fs](Json.fs), [UnicodeText.fs](UnicodeText.fs), [BoundedIO.fs](BoundedIO.fs), [HttpBody.fs](HttpBody.fs), [ContentMedia.fs](ContentMedia.fs) | Parse data and process text and media. Bound I/O operations and HTTP body reads. |

Start with `Program` and `AgentHost`.
Then follow the required adapter or client path.
Tools implement Runtime's `ToolAdapter` contract.
`AgentHost` assembles these tools.
The in-process stdio harness lives in [BackendFixture.fs](../../tests/Galatea.App.Tests/BackendFixture.fs).
[Galatea.App.fsproj](Galatea.App.fsproj) lists all files in F# compilation order.

Exact behavior belongs to [configuration](../../docs/layout-and-config.md),
[providers](../../docs/providers.md), [tools](../../docs/tool-interface.md),
[shell](../../docs/shell.md), [delegation](../../docs/subagents.md), and
[clients](../../docs/client.md).

## Optional avatar presentation

[Avatar](Avatar) contains the PMX loader, animation evaluator, GPU bridge, and frame coordinator inside App.
[Tui.AvatarView](Tui/AvatarView.fs) connects that renderer to the selected conversation without submitting backend work.
[Terminal avatar](../../docs/avatar.md) defines configuration, resource ownership, and build requirements.
