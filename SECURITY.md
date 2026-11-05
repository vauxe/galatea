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

The host account and configured adapters define Galatea's authority. The
[process and network boundary](docs/sandbox.md) specifies the resources that each
adapter can access. It also identifies the operating-system, Docker, or remote
service controls that enforce each boundary.

Treat provider responses, user input, Skill material, local files, and process
output as untrusted content. Apply the same rule to MCP declarations and
results. Type checks and byte limits restrict data shape and size. Source
labels identify attribution. These controls do not establish truth or prevent
prompt injection.

[Instruction trust and precedence](docs/layout-and-config.md#instruction-trust-and-precedence) defines workspace instruction loading and intended conflict handling.

A timeout or client interruption does not prove that the external action stopped.
Interrupted external operations are not replayed.
After restart, unfinished Sessions wait for explicit resume.
See [unknown outcomes](docs/operations.md#inspect-unknown-outcomes) for inspection and recovery.

Sessions share retained history and content within the same application data directory.
Session separation controls context and execution, not confidentiality between tasks.
Execution grants, sandbox policy, transport access checks, and credential protection remain enforced.
Use separate stores and operating-system boundaries when workloads need confidential separation.

## Credentials and provider data

Configure credentials and endpoints through [model configuration](docs/layout-and-config.md#model-providers).
Trust the selected endpoint before supplying credentials or conversation data.
Use HTTP only for a trusted loopback endpoint. Use HTTPS for other endpoints.

Keep credentials out of configuration and version control.
Restrict authentication files and their directories to trusted operating-system identities.
Use the [ChatGPT authentication commands](docs/operations.md#use-a-chatgpt-plan) to manage Galatea registrations.
The [provider contract](docs/providers.md#dialects) defines credential protection and refresh coordination.

Provider clients disable redirects and cookies. For each model request, the
selected provider receives instructions, conversation, selected tool definitions,
and required content. The provider's policies determine data retention, access,
and use for training.

## Stored data

The [application data directory](docs/layout-and-config.md#application-data) contains configuration, authentication files, conversation history, and tool data.
Tool arguments, results, and referenced content can contain sensitive information.
Protect this directory and backups with filesystem and storage access controls.
Use the [backup procedure](docs/layout-and-config.md#store-and-backup) to preserve consistent history and referenced content.

## Deployment checklist

- Apply least privilege to the host account.
- Enable `tools.host_execution` only when the configured reviewer may authorize host actions.
  Every approved host command uses backend account permissions and inherited environment, outside Docker.
  Keep backend programs and application data outside writable sandbox mounts.
  Model review is the default; use `tools.approval: "user"` for manual review.
  Model review can make mistakes and does not create an operating-system isolation boundary.
  Local browsing exclusions do not restrict shell commands. Secrets in mounted directories remain visible according to mount permissions.
- MCP tool calls default to individual review. Review does not isolate MCP transports or remote services.
  Use task authorization only when the complete configured tool boundary is appropriate for the root task and its children.
- Protect the application data directory, backups, and authentication files.
- Pass only the credentials that the selected provider needs.
- Select local roots, exclusions, packages, MCP servers, and child tool lists
  for the intended task authority.
- Set Docker Sandbox filesystem and network policy for ordinary model workspace operations.
  Host file exclusions apply to client reads and instructions; they do not restrict sandbox commands.
- The shell can write the whole workspace, including `.git`. Git hooks and
  configuration written there run on the host. Review them, or mount `.git`
  read-only in the sandbox if the model does not need to commit.
- Apply host limits for CPU, memory, disk, processes, and network access.
- Restrict host network output to the intended provider and MCP destinations.

Protocol limits restrict decoding and retained state. Host and Docker controls
provide physical resource isolation.
