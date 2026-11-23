# Security

Galatea serves one user under their operating-system account. It uses the tools selected in
`config.json`. These tools can access files, processes, or remote services within
their permissions. Request validation cannot remove permissions that a tool
process or service already has.

## Supported versions

Until the project publishes versioned releases, security fixes target only the
current `main` branch. The project does not support historical commits or
unversioned snapshots.

## Report a vulnerability

Do not publish vulnerability details in a public issue.

1. If GitHub permits access to private security advisories, open a
   [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
2. Otherwise, contact a maintainer through an existing private channel.
3. If no private channel is available, open a public issue that requests only
   private contact.

Do not include an exploit, affected path, or secret in the public issue.
In the private report, identify the commit and include the relevant adapter
configuration with secrets removed. Give the minimum reproduction steps.
Describe the expected behavior and the observed behavior.

## Threat model

The host account and configured adapters define Galatea's authority.
[Execution](docs/execution.md#boundaries) lists the resources each adapter can reach and the operating-system or remote-service control that enforces each boundary.
File tools and host shell commands run with the backend account's permissions; [permission modes and rules](docs/agent.md#permissions) decide whether each call runs.

Treat provider responses, user input, Skill material, local files, process output, and MCP declarations and results as untrusted content.
Type checks and byte limits restrict data shape and size. Source labels identify attribution. These controls do not establish truth or prevent prompt injection.
In `Auto` mode, a model classifier decides undecided calls; it can make mistakes and is not an isolation boundary.
`Bypass` mode runs every call without a prompt; use it only inside an isolated environment.

[User and workspace instructions](docs/configuration.md#user-and-workspace-instructions) defines workspace instruction loading and intended conflict handling.

A timeout or client interruption does not prove that an external action stopped. Interrupted external operations are not replayed; recovery reports them as unknown.

Sessions share history and Session files within one application data directory.
Session separation controls context and execution, not confidentiality between tasks.
Use separate application data directories and operating-system boundaries when workloads need confidential separation.

## Credentials and provider data

Configure credentials and endpoints through [model configuration](docs/configuration.md#model-providers).
Trust the selected endpoint before supplying credentials or conversation data.
Use HTTP only for a trusted loopback endpoint. Use HTTPS for other endpoints.

Keep credentials out of configuration and version control.
Restrict authentication files and their directories to trusted operating-system identities.
Use the [ChatGPT authentication commands](docs/configuration.md#chatgpt-plan) to manage Galatea registrations.
The [provider contract](docs/providers.md) defines credential protection and refresh coordination.

Provider clients disable redirects and cookies. For each model request, the
selected provider receives instructions, conversation, selected tool definitions,
and required content. The provider's policies determine data retention, access,
and use for training.

## Stored data

The [application data directory](docs/configuration.md#application-data) contains configuration, authentication files, conversation history, task output, and the shared host socket.
The host puts `host.sock` at mode `0600` inside its `0700` data directory. Attached clients check ownership and permissions before connecting. Every accepted client has the host account’s Session access.
Tool arguments, results, and saved output can contain sensitive information.
Protect this directory and backups with filesystem and storage access controls.
Use the [backup procedure](docs/configuration.md#store-and-backup) for a consistent copy.

## Deployment checklist

- Apply least privilege to the host account.
- Choose the permission mode deliberately. The default allows workspace edits and sandboxed shell commands. Deny rules apply in every mode.
  Add deny rules for credentials and system paths, for example `read(~/.ssh/**)`.
- The agent shell always uses the [workspace write sandbox](docs/execution.md#workspace-write-sandbox).
  Keep backend programs and credentials outside the writable paths. Control host file-tool access with permission rules.
- MCP calls follow the permission mode; review does not isolate MCP transports or remote services.
- Protect the application data directory, backups, and authentication files.
- Pass only the credentials that the selected provider needs.
- Select working directories, Skills, MCP servers, and child tool lists for the intended task authority.
- Review Git configuration and hooks before running workspace commands outside the sandbox.
- Apply host limits for CPU, memory, disk, processes, and network access.
- Restrict host network output to the intended provider and MCP destinations.

Protocol limits restrict decoding and retained state. Host controls
provide physical resource isolation.
