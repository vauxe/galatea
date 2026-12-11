# Security

Galatea runs for a single user under that user's operating-system account. Built-in file and sandboxed shell tools are available by default, while `config.json` configures model providers, permission rules, MCP servers, and lifecycle hooks. Request validation cannot remove OS or remote-service permissions that an underlying process or credential already holds.

## Supported versions

Until versioned releases are published, security fixes target only the current `main` branch. Historical commits and unversioned snapshots are not supported.

## Report a vulnerability

Do not disclose vulnerability details in a public issue.

1. If GitHub private security advisories are available, open a [draft security advisory](https://github.com/vauxe/galatea/security/advisories/new).
2. Otherwise, contact a maintainer through an existing private channel.
3. If no private channel exists, open a public issue asking only for private contact.

Do not put exploits, affected paths, or secrets in a public issue. In the private report, include the commit hash, the relevant sanitized configuration, minimal reproduction steps, expected behavior, and observed behavior.

## Threat model

The host operating-system account and configured adapters define Galatea's authority. [Execution boundaries](docs/execution.md#boundaries) list what each adapter can reach and what enforces its boundary.

- The `read` and `apply_patch` tools run on the host under the backend account, gated by [permission modes, escalation policy, and rules](docs/agent.md#permissions) and unified `PathPolicy` boundaries. For `read`, credential-denylist paths and `<sibling>-tmp` (outside the Session's own files and workspace memory) are denied to child Sessions and require one-time root approval outside `Bypass` (with persistent suggestions suppressed). For `apply_patch`, protected paths (the credential denylist, `<sibling>-tmp`, `.git/hooks`, `.git/config`, and worktree `.git` pointers) are denied to child Sessions and excluded from automatic root write scope (falling through to explicit rules and escalation outside `Bypass`); `apply_patch` also validates symlink-free targets with `O_NOFOLLOW`, serializes cooperating host mutations per canonical path, and refuses edits in `Plan` or read-only workspaces.
- The [`web_fetch` tool](docs/execution.md#web-fetch) sends GET requests under URL permission rules (inherited by child Sessions when selected), rejecting local hostnames and non-public IP literals before connecting. Direct and bypassed hops validate every DNS answer and connect only to public IP addresses; when a system or environment proxy applies to a hop, the request routes through that configured proxy and destination reachability rests on the proxy. URLs can transmit information in their paths and queries.
- The agent `shell` tool runs offline by default inside an [OS sandbox](docs/execution.md#workspace-write-sandbox) that kernel-masks the credential denylist (including `<GALATEA_HOME>`, `host.sock`, and `<sibling>-tmp`), protects `.git/hooks` and `.git/config` read-only (including unlink/rename protection), and gives writable sandboxes a Session-scoped `0700` private scratch directory and cache redirection. When `permissions.allow_unsandboxed` is `true`, root Sessions outside `Plan` with a writable ordinary directory (`Workspace.Dir(_, ReadWrite)`, not managed worktrees) may request `unsandboxed: true` with a nonblank description (mutually exclusive with `network`) to run directly under the backend account with host file, Galatea data, `host.sock`, and network access, gated by permission review and with configured credential variables and `shell.pass_env` omitted. `shell` approvals are always one-time (no persistent command-prefix allow rules). See the [platform limits](docs/status.md#deployment-limits) for other local endpoints.
- Child sessions use bounded [delegation](docs/agent.md#delegation). A writable child's offline shell confines writes to its active managed Git worktree and Session-scoped private temporary directory. The OS shell sandbox masks the managed worktree root and exposes only the caller's own checkout and explicitly authorized read-only worktrees (descendant checkouts and same-Group, same-repository peer checkouts for non-`None`, non-blind-review members; blind reviews additionally restrict reads to system paths and their mounted checkout). Host Git invocations for worktree creation, cleanliness checks, diff sealing, and controlled apply clear custom repository content filters, hooks, and external diff/SSH drivers, verify checkout repository identity against the recorded common directory, and refuse applying into dirty targets, managed worktree directories, or submodule gitlink changes. Automatic reclamation on close and default pruning never prune unrelated user worktrees or delete ignored files, unmerged commits, locked administration entries, or checkouts with open borrowers; explicit reclamation (`--id` or `--all-sealed`) removes the targeted unborrowed sealed checkout, including ignored files and unmerged commits.
- Group messages enter member Sessions as `Source.Peer(PeerOrigin.Group _)`, never `Source.User`, so peer statements cannot enter the `Auto` classifier's user-authorization context. Raw Group tables are excluded from `session_query` so Group transcripts require open membership through `group_read`. Group members refuse direct human private input and `/btw` side questions, and Group worktree authorization is checked identically for file reads, shell mounts, `readonly_worktree` delegation, and timeline annotations.
- User-configured lifecycle hooks and stdio MCP servers run unsandboxed under the backend account, and lifecycle hooks are not gated by permission rules. Marking an MCP mount `read_only: true` in user `config.json` treats its tools as `ToolEffect.ReadOnly` (auto-allowed by default under `Default`/`Plan`, subject to static rules, and usable without a workspace); this trust boundary comes strictly from user configuration and is never inferred from untrusted MCP server metadata.

Treat provider responses, user input, Skill files, local files, command output, and MCP schemas and results as untrusted data. Type checks and byte limits bound shape and size, and source labels record where content came from, but none of these prevent prompt injection.

In the default `Default` mode with `Auto` escalation, a model classifier evaluates undecided calls outside the automatic scope; it can make mistakes and is not a security boundary. `Bypass` mode runs calls that pass static `deny` rules and tool/read-only boundaries without asking (except explicit `ask` rules on `todo`/`tool_search`, and `ask_user` under `Deny`); use it only inside an isolated environment. See [Permissions](docs/agent.md#permissions) for the exact decision order.

See [User and workspace instructions](docs/configuration.md#user-and-workspace-instructions) for workspace instruction loading and precedence.

A timeout or client interruption does not prove that an external effect stopped. Interrupted effects are never replayed automatically; recovery reports them as `Unknown`.

All Sessions in one application data directory share history and Session storage. Session separation isolates conversation context, not confidentiality. Use separate data directories and OS accounts or containers when workloads require confidential isolation.

## Credentials and provider data

Configure endpoints and credentials through [model providers](docs/configuration.md#model-providers). Trust an endpoint before sending credentials or conversation data to it. Use plain HTTP only for trusted loopback addresses; use HTTPS everywhere else.

Keep secrets out of configuration files and version control, and restrict authentication and key files and directories to trusted OS accounts. Pasted API keys from setup are stored in owner-only `0600` files under `<GALATEA_HOME>/keys/` (`0700`) and referenced by `key_file` rather than placed in `config.json` or settings snapshots. Manage ChatGPT registrations through setup or [ChatGPT auth commands](docs/configuration.md#chatgpt-plan); [Providers](docs/providers.md) specifies token validation and refresh safety.

Provider HTTP clients disable redirects and cookies. Each model request sends instructions, active conversation history, offered tool definitions, and referenced content to the selected provider, whose policies govern data retention and training use.

## Stored data

The [application data directory](docs/configuration.md#application-data) holds configuration, authentication files, conversation history, task output, and the shared host socket. The host creates `host.sock` at mode `0600` inside a `0700` data directory, and attached clients verify ownership and permissions before connecting. Every accepted client has the host account's full Session access and can update host configuration, including trusted hook commands and MCP mounts.

Tool arguments, results, and saved output can contain sensitive data. Protect the data directory and backups with OS access controls, and use the [backup procedure](docs/configuration.md#store-and-backup) for consistent copies.

## Deployment checklist

- Run the host under a least-privilege OS account.
- Pick the permission mode and escalation policy deliberately and add static deny rules for any additional sensitive paths or scopes (deny rules apply in every mode, including `Bypass`).
- Keep host binaries and credentials outside writable paths; the built-in credential denylist masks `<GALATEA_HOME>` and standard user secret locations in the [workspace write sandbox](docs/execution.md#workspace-write-sandbox) and gates host reads outside `Bypass`, while custom secret locations still rely on explicit deny rules.
- Remember that MCP approval checks do not isolate MCP transports or remote services.
- Protect the application data directory, backups, and authentication files.
- Export only the credentials needed by the configured provider.
- Scope working directories, Skills, MCP mounts, and child tool selections to the task.
- Review repository Git configuration and hooks before running commands outside the sandbox.
- Enforce OS limits on CPU, memory, disk, processes, and outbound network access to intended provider, MCP, and web endpoints.

Protocol limits bound decoding and in-memory state; host OS controls provide physical resource isolation.
