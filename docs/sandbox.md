# Sandbox Design

This document defines the portable sandbox contract and staged implementation
path for Galatea-managed external reach. It does not claim that today's process
tools are confined.

## Goal

The sandbox protects the owner without changing Galatea's model-facing tool
language. For a call the selected boundary can enforce, the model sees the same
tool name, schema, arguments, shell semantics, session behavior, stdio streams,
and exit status under `Managed` and `Unconfined` execution. The boundary changes
external effects, not the tool protocol.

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

## Authority

Owner configuration grants capabilities. Model tool calls do not grant or expand
authority.

Each local process entry selects one `ProcessConfinement`. Existing `ToolAccess`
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
an adapter, not a third process-confinement mode. Any local wrapper process still
uses `Managed` or `Unconfined`; the adapter contract describes only the effects
whose enforcement is outside Galatea. Owner-visible status and logs must identify
that boundary honestly.

Changing confinement, adding network reach, exposing a credential, or granting
local IPC is an owner configuration change. The default build has no runtime
approval protocol or prompt callback that widens authority. Deployment-specific
owner policy lives outside this contract and is never an enforcement primitive.

Managed profile compilation receives the set of protected Galatea stores. A
filesystem grant that names, contains, or sits under any protected store is
invalid, including through path aliases. This set includes the current store and,
for delegated work, every parent or shared store the child must not observe.
`Unconfined` execution and owner-trusted adapters cannot make this guarantee and
must be reported as such.

If a managed backend cannot enforce a profile, the tool call or MCP mount returns
`Refused`. It does not register a weaker replacement tool.

Configured local process tools and MCP mounts that are refused before they enter
the tool catalog must still be visible through `status` or an equivalent
diagnostic notice with the refusal reason. Absence must not be the only signal.

Managed backends fail closed. Missing enforcement dependencies, an unenforced
profile row, ambiguous path authority, setup failure, or lost boundary integrity
returns `Refused`. Warning-only downgrade is not a managed sandbox outcome.

## Model-Facing Contract

The model-facing language stays stable:

- `run` remains shell-shaped. Pipes, redirection, globbing, command substitution,
  shell builtins, and command lookup keep normal shell semantics inside the
  selected boundary.
- Sessions inherit the boundary chosen at launch. `write_stdin` can only write to
  an existing contained session; it cannot widen authority. Dead, refused, or
  untracked sessions return `Refused`.
- The model never receives a sandbox-specific replacement tool, reduced MCP
  schema, rewritten argument schema, or alternate command syntax.
- Stale sessions, unavailable configured tools, MCP startup failures, and backend
  refusal are visible through `status`, `find_tool`, or an equivalent diagnostic
  notice. Those notices explain availability; they do not ask the model to manage
  sandbox policy.
- Command parsing is never a security boundary. It may render owner-visible
  diagnostics, but cannot grant authority.
- Stdio MCP discovery runs inside the selected process boundary. Galatea passes
  through the server's schema; it does not discover with weaker authority or
  rewrite schemas to fit the sandbox.

## Process Authority Profile

`ProcessAuthorityProfile` is App-local data. It is not an agent profile, seed
setting, model command, loop command, or `Galatea.Runtime` concept.

The portable profile contains these rows:

- **Filesystem:** explicit readable and writable roots. Managed execution starts
  from a private filesystem view or equivalent OS restriction, not global read
  access plus deny carveouts. Special files such as sockets, FIFOs, devices, and
  container daemon sockets are hidden or refused unless an IPC/device grant
  covers them. Patterns and missing paths are accepted only when the backend also
  blocks future creation and alias bypasses; otherwise the profile is refused.
- **Execution base:** explicit cwd and a pinned top-level shell or launcher.
  Galatea's inherited cwd is not reused implicitly. For shell-shaped `run`,
  command lookup and shell syntax execute inside the sandbox. The shell, support
  `PATH`, loader reach, helper binaries, private temp, and any proxy or CA files
  are explicit profile inputs rather than ambient host inheritance.
- **Process inputs:** an environment allowlist plus an inherited descriptor or
  handle allowlist. Stdio is the default. Credential discovery, loader injection,
  proxy, desktop/session variables, credential files, and other handles are
  absent unless an explicit row grants them.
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

Path strings are not the security boundary. Backends must pin or reject roots
whose symlinks, hardlinks, bind mounts, reparse points, junctions, case rules,
or volume aliases make exact enforcement ambiguous.

### Managed v1

The first managed profile is deliberately closed:

- explicit read/write roots, cwd, launcher, execution support files, and private
  temp;
- an allowlisted environment and stdio-only inheritance;
- no credentials, local IPC, devices, or desktop/session authority;
- `Network = Denied`, including DNS, loopback, and direct IP reach; and
- bounded wall time, output, process count, descriptors/handles, private temp,
  and process-tree lifetime.

There is no v1 grant syntax for a row not listed above. A backend that cannot
enforce one of these defaults returns `Refused`. `MediatedAllowlist`,
`FullDirect`, credential exposure or brokering, additional IPC, and optional
CPU/memory/disk/inode quotas extend the same profile later; they do not weaken v1.

## App Interface

The App layer owns local process confinement. The managed interface contains no
owner-trusted state:

```fsharp
type SupportCell =
    | Enforced
    | Refused of Refusal

type ManagedProcessBackend =
    abstract Probe :
        ProcessAuthorityProfile -> CancellationToken -> Task<SupportReport>
    abstract StartSession :
        ProcessAuthorityProfile
            -> CancellationToken
            -> Task<Result<BackendSession, Refusal>>
    abstract StartProcess :
        BackendSession
            -> LocalProcessRequest
            -> CancellationToken
            -> Task<Result<ContainedProcess, Refusal>>
    abstract StopProcess : ContainedProcess -> Task<CleanupOutcome>
    abstract StopSession : BackendSession -> Task<CleanupOutcome>
```

`Probe` returns a `SupportReport`: row, requested policy, effective primitive,
unavoidable allowances, refusal reason, cleanup obligations, and backend/helper
identity and version. It is asynchronous because behavioral probes may be
required. `StartSession` allocates backend state such as temporary roots, ACLs,
proxies, or cgroups and records the accepted profile id. `StartProcess` re-checks
that identity and all mutable prerequisites before starting a child, then returns
a contained handle with streams, stdin, wait, shutdown, and boundary-integrity
evidence. `StopProcess` and `StopSession` release backend state and report whether
cleanup was confirmed. Probe and start cancellation cleans any partial setup;
stop operations have their own bounded cleanup deadline so caller cancellation
cannot silently abandon backend state.

Authority changes require a new profile and normally a new backend session.
Existing processes never gain authority in place.

## Outcomes

Tool boundaries stay honest:

- `Returned`: the process completed before timeout and the backend kept the
  requested boundary in force.
- `Refused`: the process did not produce an honest completed result.

Profile compilation, probe, session setup, or launch can return a typed refusal:
unsupported profile, invalid grant, backend unavailable, setup failure, or launch
failure before an honest process result exists.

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
`EACCES`. Every refusal or post-launch outcome that cannot prove an honest
completed result maps to `Refused`. Partial stdout or stderr from a timed-out or
cleanup-failed process is diagnostic only; stderr text is never boundary
evidence.

## Architecture Boundary

The sandbox belongs in `Galatea.App`, beside local process startup for `run`,
run sessions, stdio MCP, endpoint policy, and owner configuration.
`Galatea.Core` and `Galatea.Runtime` do not learn platform sandbox mechanisms.
`decide` and `assemble` stay pure and total. The command algebra stays
`CallTool`-only.

The loop remains the single writer for a store. Managed profile compilation
rejects grants that expose any protected store, but the sandbox does not change
persistence, replay, loop cadence, model selection, persona, goals, or runtime
profile behavior.

`spawn` creates a child store, so child external reach is compiled fresh for that
child and against the protected parent-store set. Stdio MCP processes and managed
backend sessions are not shared across stores by default. An explicitly shared
adapter must report that its effects are owner-trusted; any local wrapper still
has its own process confinement.

## Local Process Backends

Every backend enforces the same `ProcessAuthorityProfile`, preserves the same
Galatea-owned tool surface, and publishes a support/refusal matrix for each
profile row. A matrix cell is `Enforced` or `Refused`; there is no
supported-with-warnings or externally-enforced managed state. The report also
lists unavoidable platform allowances such as required system IPC, service
lookups, helper access, or pseudo-filesystems.

No child code runs before the backend applies the requested boundary. Backend
probes include behavioral checks where install state is insufficient, such as
direct-egress blocking, private `/proc` availability, seccomp availability, and
Windows Filtering Platform enforcement.

Platform mechanism and proof contracts live beside their future App
implementations:

- [Linux](../src/Galatea.App/Sandbox/Linux/README.md) is the implementation
  contract for the first enforcing backend.
- [macOS](../src/Galatea.App/Sandbox/MacOS/README.md) records the host-process
  proof plan and current descendant/resource blockers.
- [Windows](../src/Galatea.App/Sandbox/Windows/README.md) records the LPAC proof
  plan, privileged setup, recovery contract, and current resource blockers.

The platform documents may refuse a portable row; they may not redefine it.

### Linux

Linux is the first managed backend because its primitives can express the closed
v1 profile directly. It uses a Galatea-owned fixed-protocol helper. The helper
may use system primitives and audited helper binaries, but its protocol and
support report are Galatea's contract.

The v1 support matrix covers private filesystem and `/proc` views, explicit
read/write grants, user/PID/network isolation, descriptor allowlists, IPC denial,
resource bounds, and process-tree cleanup. `no_new_privs`, seccomp, cgroups,
rlimits, namespaces, or equivalent primitives are used only for rows they
actually enforce. Landlock may add defense in depth but is not a backend by
itself.

Hosts without the required primitives refuse `Managed`; they do not select a
weaker launcher.

### macOS

The candidate macOS host-process backend uses a signed native helper plus either
a supported App Sandbox execution service or a generated Seatbelt profile.
`/usr/bin/sandbox-exec` availability is not proof of a supported backend.

Its support matrix must independently prove every v1 row, including filesystem
alias resistance, Mach/XPC and Unix-socket denial, environment and descriptor
allowlists, descendant cleanup, and resource limits. Authority the complete
backend cannot express is refused. Managed v1 currently remains `Refused` because
no kernel-backed hostile-descendant/process-count boundary has been selected.

### Windows

The candidate Windows host-process backend uses a fixed-protocol native broker,
a unique Less Privileged AppContainer identity per session, scoped filesystem
grants, explicit handle inheritance, a non-interactive desktop, Job objects, and
Windows Filtering Platform when an independent egress fence is required.

A single long-lived SID cannot safely carry concurrent distinct profiles: each
process would see the union of filesystem and network grants keyed to that SID.
Session identities are therefore unique and never reused. The same identity
boundary governs filesystem and egress policy.

The target starts suspended with LPAC identity, explicit handles, desktop,
process mitigations, Job containment without breakaway, and egress fencing in
force before it resumes. Host ACL mutation is setup support, not the whole
sandbox; it must be scoped, auditable, reversible, and recoverable after crashes.
Managed v1 currently remains `Refused` until hard handle-count and private-temp
bounds are selected and the complete matrix passes behavioral probes.

## Network and Endpoint Policy

Managed v1 supports only `Denied`. Later profiles may select:

- `MediatedAllowlist` blocks direct egress and sends approved traffic through a
  host proxy or equivalent mediator.
- `FullDirect` grants direct network reach and is logged as such.

For mediated traffic:

- the process cannot bypass the mediator, even after removing proxy environment
  variables;
- each connection canonicalizes the destination, resolves all addresses, applies
  deny-before-allow rules to every result, and connects only to a validated
  address; redirects repeat the same checks;
- loopback, link-local, private and reserved ranges, IPv4/IPv6, DNS rebinding,
  and proxy bypass attempts fail closed unless explicitly granted;
- proxy access has per-session attribution and unknown credentials fail closed;
  and
- opaque `CONNECT`, SOCKS, and generic TCP are limited to enforceable destination
  policy unless a protocol-aware mediator is configured.

TLS termination, protocol-aware filtering, and broker credential injection are
optional future rows. When enabled, credentials are injected only for exact
configured destinations over verified paths; real credentials are never exposed
inside the sandbox as a fallback.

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
contract. MCP-provided sandbox metadata is advisory; it is not the boundary.

Galatea passes through server-provided schemas and handles dynamic catalog
changes as MCP behavior, not sandbox policy. Manifest pinning, if added, is a
separate catalog/versioning feature.

## Implementation Path

1. Add `ProcessConfinement`, `ProcessAuthorityProfile`, `SupportReport`, typed
   refusals, `ProcessOutcome`, and the asynchronous backend interface in
   `Galatea.App`.
2. Introduce one local-process runner and route synchronous `run`, run sessions,
   and stdio MCP through it while preserving current `Unconfined` behavior and
   model-facing schemas.
3. Lock the shared contract with tests for streams, exit status, timeout,
   process-tree cleanup, profile identity, refusal, and owner-visible reporting.
4. Implement Linux `Managed v1` for `run`. Remove the current stderr denial
   heuristic when process outcomes come from the backend.
5. Move stdio MCP managed startup onto the proven Linux backend.
6. Run the macOS and Windows proof increments independently. Promote one to a
   production backend only after it proves every v1 row; until then that platform
   returns `Refused` for `Managed` and never downgrades.
7. Add mediated network, HTTP endpoint policy, credentials, and optional resource
   rows as separate increments after the local process boundary is proven.

The interface is cross-platform from the first increment; Linux is only the
first enforcing backend.

## Validation

Tests must prove:

- transparency: managed and unconfined `run` expose the same shell/session
  protocol, `write_stdin` cannot widen session authority, stale sessions refuse,
  and stdio MCP discovery never retries with weaker authority or rewrites server
  schemas;
- no downgrade: unsupported managed profiles return `Refused` and never change
  schema, warn open, or fall back to unconfined execution;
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
