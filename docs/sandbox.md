# Sandbox Design

This document defines the portable sandbox contract and staged implementation
path for Galatea-managed external reach. Today's process tools run unconfined.

## Goal

The sandbox protects the owner while preserving Galatea's model-facing tool
language. For a call the selected boundary can enforce, `Managed` and
`Unconfined` execution expose the same tool name, schema, arguments, shell
semantics, session behavior, stdio streams, and exit status. The boundary changes
external effects while the tool protocol stays stable.

A local external process is arbitrary code running on the owner's machine. It
can read files, inherit descriptors, use local IPC, spawn children, consume
resources, and outlive one tool call. Enforcement therefore surrounds the
process tree at an OS boundary. Prompt rules, parsers, path strings, allowlists,
model critics, and stderr remain diagnostic inputs only.

## Scope

The final sandbox covers every local external process Galatea starts:

- shell-shaped `run`, including sessions and descendants;
- stdio MCP servers, including discovery and the whole server lifetime; and
- future local external-process tools mounted through `CallTool`.

Built-in structured tools keep their own in-process contracts. Exact
`recall` is substrate-required; memory, status, discovery, wake, skill, and spawn
are built-in tools. The current build exposes no `fs_*` tool: path-string
validation cannot prove filesystem confinement. Any future bounded filesystem
tool belongs behind this managed OS boundary and must never expose an authority
store.

Streamable HTTP MCP endpoints are explicit network reach governed by the
endpoint policy below.

## Authority

Owner configuration is the sole source of capabilities. Model tool calls
exercise authority already granted to their immutable binding.

For each accepted process call, the Authority Runtime validates the immutable
tool binding and current authority, then commits `EffectAttemptOpened` before
any helper setup, authentication, DNS, process start, or other external IO. That
commit is the authority linearization point: later revocation blocks future
attempts but cannot retroactively withdraw this one. The sandbox backend reports
whether target code crossed its execution barrier so the runtime can close the
attempt honestly.

Each local process entry selects one `ProcessConfinement`. Existing `ToolAccessConfig`
entries and future sandbox fields compile into a
`ProcessAuthorityProfile`. The profile describes the authority a local external
process may use: filesystem roots, cwd, launcher, environment, inherited handles,
IPC, network, identity, resources, and lifetime.

```fsharp
type ProcessConfinement =
    | Managed of ProcessAuthorityProfile
    | Unconfined
```

`Managed` means Galatea enforces every requested profile row before child code
runs. `Unconfined` means the process runs with Galatea's effective host
privileges. Galatea never falls back from `Managed` to `Unconfined`.

An owner-trusted wrapper, container CLI, delegated executor, or remote runner is
an adapter. Its local wrapper process is classified as `Managed` or
`Unconfined`; its contract separately identifies effects enforced outside
Galatea. Owner-visible status and logs report both boundaries.

Changing confinement, adding network reach, exposing a credential, or granting
local IPC requires an owner configuration change. The default build widens
authority only through that path. Deployment-specific owner policy remains
outside this enforcement contract.

Managed profile compilation receives the set of protected Galatea stores. A
filesystem grant that names, contains, or sits under any protected store is
invalid, including through path aliases. This set includes the current store and,
for delegated work, every parent or shared store the child must not observe.
`Unconfined` execution and owner-trusted adapters cannot make this guarantee and
must be reported as such.

If a managed backend cannot enforce a profile, the tool call or MCP mount returns
`Refused` and remains unavailable in the catalog.

`status` or an equivalent diagnostic notice lists configured local process tools
and MCP mounts refused before catalog entry, together with their refusal reason.

Managed backends fail closed. Missing enforcement dependencies, an unenforced
profile row, ambiguous path authority, setup failure, or boundary-integrity loss
returns `Refused` only when non-execution and cleanup are proven. Once an attempt
is open, missing proof returns `Uncertain` even if target start was not observed.
These evidence rules fully determine the managed outcome; warnings cannot
substitute for enforcement.

## Model-Facing Contract

The model-facing language stays stable:

- `run` remains shell-shaped. Pipes, redirection, globbing, command substitution,
  shell builtins, and command lookup keep normal shell semantics inside the
  selected boundary.
- Sessions inherit the boundary chosen at launch. `write_stdin` can only write to
  an existing contained session; it cannot widen authority. Dead, refused, or
  untracked sessions return `Refused`.
- Tool identity, MCP schemas, argument schemas, and command syntax remain the
  same under both confinement modes.
- Both confinement modes use exactly the shared
  `Returned | Refused | Uncertain` tool-result envelope.
- Stale sessions, unavailable configured tools, MCP startup failures, and backend
  refusal are visible through optional `status`, `find_tool`, or an equivalent
  diagnostic notice. Those notices explain availability and remain diagnostic
  only.
- Stdio MCP discovery runs inside the selected process boundary. Galatea passes
  through the server's schema; it does not discover with weaker authority or
  rewrite schemas to fit the sandbox.

## Process Authority Profile

`ProcessAuthorityProfile` is App-local data compiled from owner configuration
and consumed by local process backends. `Galatea.Runtime` sees only the generic
effect-attempt lifecycle.

The portable profile contains these rows:

- **Filesystem:** explicit readable and writable roots define a private
  filesystem view or equivalent OS restriction. Special files such as sockets,
  FIFOs, devices, and container daemon sockets are hidden or refused unless an
  IPC/device grant covers them. Patterns and missing paths are accepted only when
  the backend also blocks future creation and alias bypasses; otherwise the
  profile is refused.
- **Execution base:** explicit cwd and a pinned top-level shell or launcher.
  For shell-shaped `run`, command lookup and shell syntax execute inside the
  sandbox. The profile supplies the cwd, shell, support `PATH`, loader reach,
  helper binaries, private temp, and any proxy or CA files.
- **Process inputs:** an environment allowlist plus an inherited descriptor or
  handle allowlist define the complete inherited input set. Stdio is the
  default. Credential discovery, loader injection, proxy, desktop/session
  variables, credential files, and other handles require an explicit grant.
- **IPC and devices:** denied by default. This includes Unix sockets, D-Bus,
  SSH/GPG agents, container daemon sockets, Wayland/X11, macOS Mach/XPC and
  keychains, Windows named pipes and COM/RPC, desktop access, and devices.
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
  the identity of the fully compiled profile, including protected stores and
  backend support roots. Process start refuses if session, profile, or backend
  state no longer matches.

Backends enforce filesystem grants on pinned OS objects. They reject roots whose
symlinks, hardlinks, bind mounts, reparse points, junctions, case rules, or
volume aliases make exact enforcement ambiguous.

### Managed v1

The first managed profile is deliberately closed:

- explicit read/write roots, cwd, launcher, execution support files, and private
  temp;
- an allowlisted environment and stdio-only inheritance;
- no credentials, local IPC, devices, or desktop/session authority;
- `Network = Denied`, including DNS, loopback, and direct IP reach; and
- bounded wall time, output, process count, descriptors/handles, private temp,
  and process-tree lifetime.

Managed v1 accepts exactly the rows listed above. A backend that cannot enforce
one of these defaults returns `Refused`. `MediatedAllowlist`, `FullDirect`,
credential exposure or brokering, additional IPC, and optional
CPU/memory/disk/inode quotas require later extensions of the same profile.

## App Interface

The App layer owns local process confinement. `Managed` execution uses this
interface; owner-trusted adapters use separate interfaces and reporting:

```fsharp
type SupportCell =
    | Enforced
    | Refused of ToolRefusal

type ManagedProcessBackend =
    abstract Probe :
        ProcessAuthorityProfile -> CancellationToken -> Task<SupportReport>
    abstract StartSession :
        ProcessAuthorityProfile
            -> CancellationToken
            -> Task<Result<BackendSession, ToolRefusal>>
    abstract StartProcess :
        BackendSession
            -> LocalProcessRequest
            -> CancellationToken
            -> Task<Result<ContainedProcess, ToolRefusal>>
    abstract StopProcess : ContainedProcess -> Task<CleanupOutcome>
    abstract StopSession : BackendSession -> Task<CleanupOutcome>
```

`Probe` returns a `SupportReport`: one `SupportCell` per profile row with the
requested policy, effective primitive, unavoidable allowances, and refusal
reason, plus cleanup obligations and backend/helper identity and version. It
is asynchronous because behavioral probes may be required. An `Enforced` cell
may report only allowances already permitted by the requested row; an allowance
outside that row makes the cell `Refused`. `StartSession` allocates backend state
such as temporary roots, ACLs, proxies, or cgroups and records the accepted
profile id. `StartProcess` re-checks that identity and all mutable prerequisites
before starting a child, then returns a contained handle with streams, stdin,
wait, shutdown, and boundary-integrity evidence. `StopProcess` and `StopSession`
release backend state and report whether cleanup was confirmed. Probe and start
cancellation cleans any partial setup; stop operations have their own bounded
cleanup deadline so caller cancellation cannot silently abandon backend state.

The Authority Runtime owns semantic outcomes and durable attempt state. It opens
the attempt first, invokes this interface, then atomically commits `ToolResolved`
with attempt closure. On restart an open attempt uses a non-effecting backend
reconciliation operation; `StartProcess` is reserved for newly opened attempts.

Authority changes require a new profile and normally a new backend session.
Existing processes never gain authority in place.

## Outcomes

Tool boundaries stay honest:

- `Returned`: the process completed before timeout and the backend kept the
  requested boundary in force.
- `Refused`: the runtime/backend can prove target code did not start and any
  partial setup was contained and cleaned.
- `Uncertain`: the effect attempt is open and the boundary cannot prove a
  completed result or the absence of target effects, whether or not a start was
  observed.

Profile compilation and probe occur without target effects. Session setup or
launch can still return a typed refusal only when the backend proves target code
did not run and cleanup completed; otherwise the opened attempt is uncertain.

After launch, the process layer records machine-readable outcome detail before
mapping it to the tool boundary:

```fsharp
type ProcessOutcome =
    | Completed of ProcessExit * BoundaryEvidence
    | TimedOut of DiagnosticOutput
    | CleanupUncertain of DiagnosticOutput
    | BackendIntegrityFailure of string
```

`Completed` maps to `Returned`, including a nonzero exit caused by an in-boundary
`EACCES`. A typed failure maps to `Refused` only with proof of non-execution and
cleanup. `TimedOut`, `CleanupUncertain`, and `BackendIntegrityFailure` after the
attempt opens map to typed `Uncertain` whenever that proof is absent; partial
stdout or stderr is diagnostic evidence, never a completed result or proof that
effects did not occur. Stderr text is never boundary evidence.

## Architecture Boundary

`Galatea.App` owns the sandbox beside local process startup for `run`, run
sessions, stdio MCP, endpoint policy, and owner configuration. Platform
mechanisms remain behind App interfaces; `Galatea.Runtime` owns the generic
effect-attempt lifecycle. `decide` and `assemble` stay pure and total, and the
command algebra stays `CallTool`-only.

The loop remains the single writer for a store. Managed profile compilation
rejects grants that expose any protected store. Persistence, replay, loop
cadence, model selection, persona, goals, and runtime profile behavior retain
their existing owners and contracts.

`spawn` creates a child store, so child external reach is compiled fresh for that
child and against the protected parent-store set. Each store receives separate
stdio MCP processes and managed backend sessions by default. An explicitly
shared adapter must report that its effects are owner-trusted; any local wrapper
still has its own process confinement.

## Local Process Backends

Every backend enforces the same `ProcessAuthorityProfile`, preserves the same
Galatea-owned tool surface, and publishes a closed `Enforced | Refused` support
matrix for each profile row. The report also lists unavoidable platform
allowances such as required system IPC, service lookups, helper access, or
pseudo-filesystems.

The backend applies the requested boundary before opening the child execution
barrier. Probes include behavioral checks where install state is insufficient,
such as direct-egress blocking, private `/proc` availability, seccomp
availability, and Windows Filtering Platform enforcement.

Platform mechanism and proof contracts live beside their future App
implementations:

- [Linux](../src/Galatea.App/Sandbox/Linux/README.md) is the implementation
  contract for the first enforcing backend.
- [macOS](../src/Galatea.App/Sandbox/MacOS/README.md) records the host-process
  proof plan and current descendant/resource blockers.
- [Windows](../src/Galatea.App/Sandbox/Windows/README.md) records the LPAC proof
  plan, privileged setup, recovery contract, and current resource blockers.

Platform documents report support or refusal for each portable row; this
document remains authoritative for row semantics.

## Network and Endpoint Policy

Managed v1 has one network state: `Denied`. Mediated allowlists, direct network
reach, protocol-aware filtering, and credential brokering require separate
future contracts.

Streamable HTTP MCP endpoints use endpoint policy instead of local process
policy. The same connection-time DNS and redirect rules apply to initialize,
discovery, tool calls, resources, prompts, and SSE. The policy also bounds TLS and
authentication requirements, request/response size, timeout, and session ids. It
controls only Galatea's traffic to the endpoint; the remote endpoint's downstream
effects remain owner-trusted.

## MCP and Trusted Adapters

Stdio MCP servers are local external processes. They use the same confinement
boundary as `run`, with separate grants and whole-lifetime confinement. Discovery
launches the server inside that boundary. A failed managed launch reports refusal;
it does not retry discovery with weaker authority.

Executor-backed stdio MCP is still local external process reach unless the
executor's local launcher is `Managed` or explicit `Unconfined`. Remote effects
remain owner-trusted unless Galatea controls and verifies the remote enforcement
contract. Enforcement evidence comes from the selected backend; MCP-provided
sandbox metadata remains diagnostic.

Galatea passes through server-provided schemas and handles dynamic catalog
changes as MCP behavior. The architecture's content-addressed `ToolContractRef`
and concrete binding digest remain the separate catalog/versioning boundary;
the sandbox preserves their semantics.

## Validation

Tests must prove:

- transparency: managed and unconfined `run` expose the same shell/session
  protocol, `write_stdin` cannot widen session authority, stale sessions refuse,
  and stdio MCP discovery never retries with weaker authority or rewrites server
  schemas;
- no downgrade: unsupported managed profiles return `Refused` and never change
  schema, warn open, or fall back to unconfined execution;
- outcome honesty: every pre-execution rejection is `Refused`, while timeout,
  response loss, cleanup uncertainty, or integrity loss after attempt open is
  `Uncertain` unless non-execution and cleanup are proven, with machine-readable
  stage and evidence;
- attempt recovery: open process attempts reconcile only, never start the target
  again, and bounded inconclusive reconciliation terminates as `Uncertain`;
- filesystem confinement: every protected store is rejected, and aliases,
  symlinks, hardlinks, bind mounts, reparse points, junctions, case behavior, and
  denied-path creation cannot escape a grant;
- process confinement: environment, credentials, descriptors/handles, IPC,
  devices, desktop services, debug/process-memory reach, and signaling outside
  containment stay denied unless explicitly granted and enforceable;
- lifecycle: limits and process-tree cleanup hold on timeout, session close, MCP
  unmount, App shutdown, and partial setup failure;
- platform separation: support reports match behavioral probes, and concurrent
  Windows profiles cannot observe the union of one another's filesystem or
  network grants;
- network confinement when added: direct egress remains blocked without proxy
  variables, and DNS results, redirects, address classes, IPv4/IPv6, rebinding,
  mediator attribution, and exact credential destinations are enforced at
  connection time; and
- observability: model-facing notices report tool availability and refusal
  without changing tool schemas, while owner-visible logs, status, and audit
  metadata distinguish cleanup success, cleanup uncertainty, managed execution,
  unconfined execution, owner-trusted adapters, backend degradation, and denials.
