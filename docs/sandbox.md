# Sandbox Design

This document defines the target sandbox for Galatea-managed external reach. It
is the final implementation contract, not a claim about today's confinement.

## Goal

The sandbox protects the owner without reducing Galatea's model-facing
capability.

Transparency is a hard contract. For an approved and enforceable call, the model
sees the same tool names, schemas, arguments, shell semantics, session behavior,
stdio streams, exit status, and MCP tool schemas whether the owner chose
`Managed`, `Unconfined`, or an owner-trusted adapter. The sandbox constrains
external effects; it does not replace the model-facing interface with a weaker
one.

Approval and sandbox selection are owner-side protocol. The model is not asked
to choose a sandbox mode, add an escalation flag, or retry with a different
command shape. The sandbox-specific model-visible outcome is `Refused` when
approval is denied, times out, is unavailable, or Galatea cannot honestly enforce
the approved boundary. Refusal is a failure signal, not a degraded capability.

Stdio MCP schemas are part of the model-facing surface. Discovery always runs
inside the selected boundary and verifies the configured schema contract. If that
contract cannot be obtained under the selected boundary, the mount is refused and
reported. Galatea does not rewrite server schemas, discover them with weaker
authority, or expose a smaller sandbox-shaped schema.

A local external process is arbitrary code running on the owner's machine. It
can read files, inherit descriptors, use local IPC, spawn children, consume
resources, and outlive one tool call. The boundary is therefore an OS boundary
around a process tree, not a prompt rule, command parser, path-string check,
allowlist, model critic, or stderr heuristic.

## Scope

The final sandbox covers every local external process Galatea starts:

- shell-shaped `run`, including sessions and descendants;
- stdio MCP servers, including discovery and the whole server lifetime; and
- future local external-process tools mounted through `CallTool`.

Built-in structured tools keep their own in-process contracts. This includes
bounded `fs_*`, memory tools, `recall`, `status`, `find_tool`, `wake`, `skill`,
and `spawn`. Bounded `fs_*` tools must never expose the runtime store.

Streamable HTTP MCP endpoints are explicit network reach, not local processes.
They use the endpoint policy below.

## Owner Grants

Owner configuration grants capabilities. Model tool calls do not grant or expand
authority.

Existing `ToolAccess` entries and future sandbox fields compile into a
`ProcessAuthorityProfile`. The profile describes the authority a local external
process may use: confinement mode, filesystem roots, cwd, launcher,
environment, credentials, descriptors or handles, IPC, network, identity,
resources, and lifetime.

Changing from `Managed` to `Unconfined`, adding a network domain, exposing a
credential, or granting local IPC is an owner configuration change. The sandbox
layer has no prompt callback that silently widens authority.

Approvals may explain, refuse, select a predeclared profile, or persist owner
policy. They are not sandbox authority. Exact approval caches are UX state, not
enforcement. There is no `RequireEscalated`-style path inside `Managed`; a call
that needs different effects needs a different owner-granted profile or explicit
`Unconfined` execution. Shell parsing and prefix matching may support display or
approval UX, but never grant authority.

The runtime store is never grantable. A grant that names the store, contains it,
or sits under it is invalid, including through path aliases.

## Approval Lifetime and Effect

An approval chooses how long an owner grant lives:

- **One-shot:** applies only to the current pending tool call.
- **Session:** applies to this Galatea process or owner session and may be cached
  by exact grant to avoid repeat prompts.
- **Persistent:** applies only when the owner explicitly saves it to owner
  configuration.

When the App can determine before launch that a call needs additional owner
authority, the call waits at the owner-approval boundary before any child process
starts. If the owner approves, Galatea compiles the new profile and runs the same
tool call. The model does not need to observe a refusal and issue a second tool
call.

Approval produces a new owner-granted profile. A new tool call can use that
profile immediately. Existing `run` sessions and stdio MCP servers do not gain
authority in place; they keep the profile identity they started with until they
are stopped and restarted. A live update is allowed only for a backend row that
the `SupportReport` marks live-updatable and only after the backend proves the
running process cannot bypass the update.

`Refused` is the result when the owner denies approval, approval times out, the
session is non-interactive, the request is invalid, or the backend still cannot
enforce the approved profile. It is not the normal approval protocol.

## Confinement Modes

Execution has two confinement choices:

1. **Managed:** Galatea owns the sandbox and enforces the full
   `ProcessAuthorityProfile` before launch.
2. **Unconfined:** the process runs with Galatea's effective host privileges.
   This is an explicit owner choice.

If a managed backend cannot enforce the requested profile, the tool call or MCP
mount returns `Refused`. Galatea never falls back from `Managed` to
`Unconfined`, and never registers a weaker model-facing tool.

Configured local process tools and MCP mounts that are refused before they enter
the tool catalog must still be visible through `status` or an equivalent
diagnostic notice with the refusal reason. Absence must not be the only signal.

Managed backends fail closed. Missing enforcement dependencies, skipped path
rules, point-in-time glob expansion, credential-mask degradation, external proxy
substitution, unsupported live updates, and broad platform escape hatches are
`Refused` unless the owner explicitly configures them as `Unconfined` or
owner-trusted adapters. Warning-only downgrade is not a managed sandbox outcome.

Owner-provided wrappers, container CLIs, delegated executors, and remote runners
are owner-trusted adapters unless Galatea controls their enforcement contract
end to end. Owner-visible logs, status, and audit metadata must say when
enforcement is external to Galatea; model-facing tool schemas and descriptions
stay stable.

## Model-Facing UX Contract

The model-facing language stays stable:

- `run` remains shell-shaped. Pipes, redirection, globbing, command substitution,
  shell builtins, and command lookup keep normal shell semantics inside the
  selected boundary.
- Sessions inherit the boundary chosen at launch. `write_stdin` can only write to
  an existing contained session; it cannot widen authority. Dead, refused, or
  untracked sessions return `Refused`.
- The model never receives a sandbox-specific replacement tool, reduced MCP
  schema, rewritten argument schema, or alternate command syntax.
- Stale tool calls, unavailable configured tools, MCP startup failures, hidden or
  disabled tools, schema mismatch, backend degradation, and recent denials are
  visible through `status`, `find_tool`, or an equivalent diagnostic notice.
  Those notices explain availability; they do not ask the model to manage
  sandbox policy.
- Command parsing is never a security boundary. It can help render approvals or
  build exact owner-policy cache keys.

## Process Authority Profile

`ProcessAuthorityProfile` is App-local data. It is not an agent profile, seed
setting, model command, loop command, or `Galatea.Runtime` concept.

The profile contains these rows:

- **Filesystem:** explicit readable and writable roots. Managed execution starts
  from a private filesystem view or equivalent OS restriction, not global read
  access plus deny carveouts. Special files such as sockets, FIFOs, devices, and
  container daemon sockets are hidden or refused unless an IPC/device grant
  covers them. Patterns and missing paths are accepted only when the backend also
  blocks future creation and alias bypasses; otherwise the profile is refused.
- **Working directory:** an explicit cwd policy. The cwd is a private temp root
  or an accepted readable/executable root; it does not have to be writable.
  Galatea's inherited cwd is not reused implicitly. A model-provided cwd is only
  a selector inside owner-granted cwd roots. Backend-provided execution roots,
  launcher support files, proxy/CA files, temp roots, and helper binaries are
  part of the profile, not ambient host inheritance.
- **Launcher:** Galatea resolves and pins the top-level shell or launcher before
  launch. For shell-shaped `run`, command lookup, pipes, redirection, globbing,
  command substitution, and shell builtins happen inside the sandbox. The shell,
  startup files, support `PATH`, loader reach, and helper executables are part of
  the granted execution base.
- **Environment:** allowlisted environment only. Credential discovery, dynamic
  loader injection, proxy, and desktop/session variables are absent unless the
  owner grants them.
- **Credentials:** baseline policy is deny or direct expose. Broker injection is
  an optional credential row and must name the source, exact destination hosts,
  protocol/header shape, and plaintext-injection rules. If a declared source is
  missing, unreadable, malformed, unsupported, or cannot be verified, the backend
  refuses or denies it. It never warns and exposes the original secret, and never
  defaults injection to every allowed network host.
- **Descriptors and handles:** stdio only by default. Other inherited
  descriptors or handles require explicit grants and a backend allowlist.
- **IPC and local authority:** denied by default. This includes Unix sockets,
  D-Bus, SSH/GPG agents, Docker sockets, Wayland/X11, macOS Mach/XPC and
  keychains, Windows named pipes and COM/RPC, desktop access, and credential
  brokers.
- **Network:** one of `Denied`, `MediatedAllowlist`, or `FullDirect`.
  `MediatedAllowlist` routes allowed traffic through a Galatea-controlled
  mediator and blocks direct egress outside that channel. `FullDirect` is an
  explicit owner grant of ambient network reach for that process. Proxy
  environment variables alone are not enforcement.
- **Identity and process authority:** low-privilege identity, no debug or
  process-memory reach into Galatea, parent, or sibling processes, no signaling
  outside containment, and no ambient privilege escalation.
- **Resources:** bounded wall time, output, process count, descriptors/handles,
  and private temp usage. CPU, memory, disk, and inode quotas are optional rows:
  if requested and unsupported, the profile is refused.
- **Lifetime:** timeout, session close, MCP unmount, and App shutdown terminate
  the contained process set, not only the immediate child.
- **Profile identity:** a stable profile id or hash. Long-lived sessions carry
  the profile identity they started with; process start refuses if session,
  profile, or backend state no longer matches.

Path strings are not the security boundary. Backends must pin or reject roots
whose symlinks, hardlinks, bind mounts, reparse points, junctions, case rules,
or volume aliases make exact enforcement ambiguous.

## App Interface

The App layer owns local process confinement:

```fsharp
type LocalExternalReach =
    | Managed of ProcessAuthorityProfile
    | Unconfined
    | OwnerTrustedAdapter of AdapterContract

type SupportCell =
    | Enforced
    | Refused of Refusal
    | OwnerTrustedAdapter of AdapterContract

type ManagedProcessBackend =
    abstract Probe : ProcessAuthorityProfile -> SupportReport
    abstract StartSession : ProcessAuthorityProfile -> BackendSessionResult
    abstract StartProcess : BackendSession -> LocalProcessRequest -> Async<ContainedProcessResult>
    abstract StopProcess : ContainedProcess -> Async<CleanupOutcome>
    abstract StopSession : BackendSession -> Async<CleanupOutcome>
```

`LocalExternalReach` represents every configured external reach. `Managed` is
Galatea-enforced confinement. `Unconfined` is explicit ambient host process
reach. `OwnerTrustedAdapter` means enforcement is outside Galatea and must be
reported as such.

`Probe` returns a `SupportReport`: row, requested policy, effective primitive,
unavoidable allowances, refusal reason, cleanup obligations, optional
live-updatable rows, and backend/helper identity and version. `StartSession`
prepares backend state such as proxies, temporary roots, ACLs, or install checks
and records the accepted profile id. `StartProcess` re-checks and pins launcher,
roots, network policy, and backend state before every process start, then returns
either a completed one-shot result or a contained long-lived process handle with
streams, stdin, shutdown, cleanup evidence, and boundary-integrity status.
`StopProcess` and `StopSession` release backend state and report whether cleanup
was confirmed.

Authority changes normally require stopping the affected process or session and
starting a new one under a new profile. Live updates are optional backend rows,
not part of the base interface, and must prove existing processes cannot bypass
the update.

## Outcomes

Tool boundaries stay honest:

- `Returned`: the process completed before timeout and the backend kept the
  requested boundary in force.
- `Refused`: the process did not produce an honest completed result.

Refusal reasons distinguish unsupported profile, invalid grant, backend not
installed or provisioned, setup failure, launch failure after partial setup,
timeout, cleanup uncertainty, and backend integrity failure.

The process layer records machine-readable outcome detail before mapping to the
tool boundary:

```fsharp
type ProcessOutcome =
    | Completed of ProcessExit * BoundaryEvidence
    | Refused of RefusalKind
    | TimedOut of DiagnosticOutput
    | CleanupUncertain of DiagnosticOutput
    | BackendIntegrityFailure of string
```

Partial stdout or stderr from a timed-out or cleanup-failed process is
diagnostic only. A sandboxed program that receives `EACCES` inside the boundary
and exits nonzero before timeout is normally a completed process result, unless
the backend reports an out-of-band boundary failure.

## Architecture Boundary

The sandbox belongs in `Galatea.App`, beside local process startup for `run`,
run sessions, stdio MCP, endpoint policy, provider adapters, and owner
configuration. `Galatea.Core` and `Galatea.Runtime` do not learn platform
sandbox mechanisms. `decide` and `assemble` stay pure and total. The command
algebra stays `CallTool`-only.

The loop remains the single writer for a store. The sandbox rejects local
process grants that expose the store, but does not change persistence, replay,
loop cadence, model selection, persona, goals, or runtime profile behavior.

`spawn` creates a child store, so child external reach is compiled fresh for that
store. Shared adapters are allowed only when they are explicitly owner-trusted or
their profile excludes every relevant store and sharing is intended. Stdio MCP
processes are not shared across stores by default.

## Local Process Backends

Every backend enforces the same `ProcessAuthorityProfile`, preserves the same
Galatea-owned tool surface, and publishes a support/refusal matrix for each
profile row. Matrix cells are supported, refused, or owner-trusted adapter; there
is no supported-with-warnings state. The matrix also lists platform-default
allowances the backend cannot remove, such as required system IPC, service
lookups, helper access, or pseudo-filesystems. Platform mechanisms differ
because OS security primitives differ.

No child code runs before the backend applies the requested boundary. Backend
probes include behavioral checks where install state is insufficient, such as
direct-egress blocking, private `/proc` availability, seccomp availability, and
Windows Filtering Platform enforcement.

### Linux

The Linux backend uses a Galatea-owned fixed-protocol helper. The helper may use
system primitives and audited helper binaries, but the backend contract is the
helper protocol.

The support matrix must cover private filesystem and `/proc` views, explicit
read/write grants, user/PID isolation, direct-egress denial with mediated
network for allowed traffic, descriptor allowlists, IPC denial, resource bounds,
and process-tree cleanup. `no_new_privs`, seccomp, cgroups, rlimits, namespaces,
or equivalent primitives are used where they are the enforcing mechanism.

Landlock may be an additional defense layer, but is not a complete backend by
itself.

### macOS

The macOS backend uses a generated Seatbelt profile plus App-owned process
supervision. `/usr/bin/sandbox-exec` is an implementation mechanism, not the
portable contract.

The support matrix must cover filesystem rules including path normalization and
rename bypass resistance, mediated network with direct-egress denial, Mach/XPC
allowlists, Unix socket policy, environment and credential policy before launch,
descriptor allowlists, descendant cleanup, and available resource limits.
Authority Seatbelt cannot express is refused.

### Windows

The Windows backend uses native Windows authority. The selected design is a
dedicated sandbox identity plus a native helper invoked through a fixed
protocol.

The support matrix must cover one-time provisioning, Windows Filtering Platform
egress fencing keyed on the sandbox identity, scoped and recoverable NTFS ACL
grants, launch as the sandbox identity, restricted token and integrity settings,
Job object containment, handle allowlists, non-interactive desktop isolation,
compatible process mitigations, fresh sandbox-user environment, and
`shell:false` outer launch with the configured inner shell inside the sandbox.

Host ACL mutation is setup support, not the whole sandbox. It must be scoped,
auditable, reversible, and recoverable after crashes.

## Network and Endpoint Policy

Managed local process network is selected by the profile:

- `Denied` blocks network reach.
- `MediatedAllowlist` blocks direct egress and sends approved traffic through a
  host proxy or equivalent mediator.
- `FullDirect` grants direct network reach and is logged as such.

For mediated traffic:

- proxy access uses per-session authentication or equivalent attribution, and
  unknown tokens fail closed;
- domain policy is structured: no protocol, path, port, or broad wildcard in
  domain entries;
- allow and deny rules are checked after canonicalization, with deny precedence;
- HTTP request filtering fails closed if enabled and the filter throws;
- opaque `CONNECT`, SOCKS, and generic TCP are enforceable only by destination
  policy unless TLS is terminated or a protocol-aware mediator is configured;
- DNS, redirects, loopback, link-local and private ranges, IPv6, and proxy
  bypass attempts are covered by tests; and
- live policy updates are allowed only where the backend declares that optional
  row and proves existing processes cannot bypass the update.

TLS termination, protocol-aware filtering, and broker credential injection are
optional mediated-network rows. When enabled, the mediator substitutes real
credentials only for exact configured hosts over verified paths.

Streamable HTTP MCP endpoints use endpoint policy instead of local process
policy. The policy validates scheme, host, DNS results, resolved IP class,
redirects, TLS/auth requirements, request and response size, timeout, session
ids, SSE behavior, and localhost or private-network grants for initialize,
discovery, tool calls, resources, and prompts. It controls only Galatea's traffic
to the endpoint; the remote endpoint's downstream effects remain owner-trusted.

## MCP and Trusted Adapters

Stdio MCP servers are local external processes. They use the same confinement
boundary as `run`, with separate default grants and whole-lifetime confinement.
Discovery launches the server inside the selected boundary and must produce the
configured model-facing schema contract. A failed managed launch or schema
mismatch reports refusal or startup failure; it does not discover tools with
weaker authority or mount a reduced catalog.

Executor-backed stdio MCP is still local external process reach unless the
executor is modeled as an owner-trusted adapter. `sandbox: none` startup is valid
only for explicit `Unconfined` execution.

MCP schema parity is a configuration contract, not a runtime guess. The owner
pins the expected manifest or accepts an initial discovered manifest as the
configured contract. After that, Galatea either mounts that schema under the
selected boundary or refuses the mount. Galatea does not rewrite schemas,
discover them unconfined, or mount a weaker fallback. MCP server-provided
sandbox metadata is advisory compatibility data, not the boundary.

Owner-trusted wrappers, container CLIs, delegated executors, and remote runners
may be mounted only as adapters unless their enforcement is brought under the
same managed backend contract.

The `srt` shell-string CLI shape is an owner-trusted adapter unless Galatea owns
a typed backend contract for argv, environment, status, cleanup evidence, and
boundary-integrity reporting.

## Required Implementation

The final implementation contains:

1. `LocalExternalReach` and `ProcessAuthorityProfile` in `Galatea.App`.
2. A managed-backend probe/session/process/stop interface with `SupportReport`.
3. Compilation from owner configuration and existing `ToolAccess` into
   `ProcessAuthorityProfile`.
4. A single local process runner used by `run`, run sessions, and stdio MCP.
5. Managed Linux, macOS, and Windows backends with support/refusal matrices.
6. Endpoint policy for Streamable HTTP MCP and other owner-granted HTTP reach.
7. Credential policy for deny, direct expose, and optional broker injection.
8. Machine-readable process outcomes mapped honestly to `Returned` and
   `Refused`.
9. Owner-visible logs, status, and audit metadata that distinguish managed
   confinement, unconfined execution, and owner-trusted adapters without changing
   model-facing schemas or descriptions.
10. `status` or substrate notices for configured tools and MCP mounts that were
    refused before registration.

Implementation may be delivered incrementally, but the design target is this
complete contract. Partial platform support, credential brokering, TLS
termination, protocol-aware filtering, CPU/memory/disk/inode quotas, and live
policy update are represented as backend refusal for unsupported profile rows,
not as a separate design version.

## Validation

Tests must prove:

- transparency: managed and unconfined `run` expose the same shell/session
  behavior, successful approval resumes the same pending tool call, `write_stdin`
  cannot widen session authority, stale sessions refuse, and stdio MCP discovery
  never uses weaker authority, rewrites server schemas, or exposes a reduced
  catalog;
- no downgrade: unsupported managed profiles return `Refused` and never change
  schema, warn-open, or fall back to unconfined execution;
- filesystem confinement: store rejection, path normalization, aliases,
  symlinks, hardlinks, bind mounts, reparse points, junctions, case behavior,
  and denied-path creation;
- environment confinement: no credential discovery, dynamic loader injection,
  descriptor or handle leaks, local IPC, desktop services, container daemons, or
  credential brokers unless explicitly granted and enforceable;
- network confinement: direct egress remains blocked without proxy variables,
  `MediatedAllowlist` traffic obeys mediator, token, domain, request, DNS,
  redirect, and IP-class policy, and `FullDirect` is logged as explicit
  owner-granted ambient network;
- credential policy: brokered credentials never expose real secrets inside the
  sandbox and inject only at exact configured hosts;
- process authority: identity isolation blocks debug, process-memory,
  parent-spawn, and signaling escapes;
- lifecycle: resource limits and process-tree cleanup hold on timeout, session
  close, MCP unmount, and App shutdown; and
- observability: model-facing notices report tool availability and refusal
  without changing tool schemas, while owner-visible logs, status, and audit
  metadata distinguish cleanup success, cleanup uncertainty, managed execution,
  unconfined execution, owner-trusted adapters, schema mismatches, backend
  degradation, denials, remembered approvals, and live-update limitations.
