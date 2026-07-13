# Sandbox Design

This document defines the portable contract for Galatea-managed external
processes. Platform documents supply mechanisms and proof. The current build
runs `run`, pipe-backed process sessions, and stdio MCP unconfined.

## Contract

A local process is arbitrary code on the owner's machine. It can read files,
inherit handles, use local IPC, spawn descendants, consume resources, and
outlive one request. A meaningful sandbox therefore constrains the complete
process set at an OS boundary.

For every enforceable call, `Managed` and `Unconfined` preserve the same
model-facing tool name, schema, arguments, shell behavior, streams, and
exit-status semantics. They differ only in granted external
authority and the evidence available about enforcement.

The contract covers:

- adaptive shell-shaped `run` calls, their yielded pipe sessions, and descendants;
- stdio MCP initialization, discovery, calls, and the server lifetime; and
- future local-process adapters.

Built-in in-process tools retain their own contracts. A future filesystem tool
must use an OS boundary that can exclude every protected instance store.
Streamable HTTP MCP uses endpoint policy rather than local-process confinement.

## Owner Authority

Owner configuration compiles each local process entry into one
`ProcessConfinement`:

```fsharp
type ProcessConfinement =
    | Managed of ProcessAuthorityProfile
    | Unconfined
```

`Managed` means every requested profile row is enforced before target code
runs. An unsupported or ambiguous row makes the candidate unavailable.
`Unconfined` grants the process Galatea's effective host privileges. Runtime
status reports the selected mode; `Managed` never degrades to `Unconfined`.

The profile is content-addressed and covers:

- **Filesystem:** explicit read/write roots, private temporary storage, and
  pinned-object enforcement across links, mounts, reparse points, case rules,
  devices, sockets, and future path creation.
- **Execution base:** cwd, pinned launcher or shell, command lookup support,
  loader files, and helper binaries.
- **Process inputs:** an environment allowlist and inherited-handle allowlist;
  stdio is the default inherited set.
- **IPC and devices:** explicit grants for sockets, agents, desktop/session
  services, daemon endpoints, named pipes, keychains, COM/RPC, and devices.
- **Network:** `Denied`, `MediatedAllowlist`, or `FullDirect`.
  A mediated profile blocks direct egress outside its mediator.
- **Identity:** low-privilege execution without debug/process-memory access,
  cross-boundary signaling, or ambient privilege escalation.
- **Resources:** wall time, output, process count, handles, and private
  temporary use; requested CPU, memory, disk, or inode limits are mandatory
  when present.
- **Lifetime:** call timeout, session close, MCP unmount, and App shutdown terminate
  the complete contained process set.

Profile compilation receives every protected Galatea store. A filesystem grant
that reaches a protected store by any supported alias is invalid. This
protection is enforceable only for `Managed`; current unconfined adapters share
Galatea's OS identity and can modify the store.

### Managed v1

The first profile is closed:

- explicit roots, cwd, launcher, execution support, and private temp;
- allowlisted environment and stdio-only inheritance;
- no credentials, local IPC, devices, or desktop/session authority;
- `Network = Denied`, including DNS, loopback, and direct IP; and
- bounded wall time, output, process count, handles, private temp, and
  process-tree lifetime.

A backend either enforces this complete profile or reports it unsupported.
Mediated network, direct network, credential brokering, additional IPC, and
optional CPU/memory/disk/inode limits extend the same profile later.

## Activation And Tool Calls

The generic resource-generation, catalog, attempt, and quiescence rules are
owned by
[ARCHITECTURE.md](../ARCHITECTURE.md#adapter-activation-and-catalog-publication).
This section adds only process-boundary evidence.

### Adapter Activation

Before local process start, remote connection, DNS, authentication,
initialization, or discovery, the Instance Runtime opens a resource generation
bound to the stable adapter id, config/profile digests, owner-authority revision,
and backend/helper identity. The backend uses that generation to name
recoverable OS resources. Recovery reconciles it and never launches another
server while it is open or `UncertainBlocked`.

Successful discovery is validated as untrusted data and returns a ready lease.
Catalog publication waits for an effect-closed boundary. Revocation or loss
de-publishes the generation before draining its process tree. Failure is
operational `Unavailable` or `UncertainBlocked`; no `ToolResolved` event exists
because the model made no call.

### Tool Effect

An accepted tool call pins the contract and implementation binding shown to the
model. The Instance Runtime validates current owner authority and opens the
effect attempt in one transaction before process start or MCP `tools/call`.

If the binding is provably unavailable before opening, the call resolves
`Refused`. After opening, the backend either supplies a completed result,
proves non-execution, or reports attempt uncertainty with explicit quiescence.
`MayStillRun` retains the architecture's serial barrier. Recovery invokes
reconciliation only; target start and `tools/call` are reserved for new attempt
generations.

## Backend Interface

The App layer owns confinement behind one portable evidence contract:

```fsharp
type SupportCell =
    | Enforced of EnforcementEvidence
    | Unsupported of string

type BoundaryResult<'a> =
    | Ready of 'a
    | NotStarted of NonExecutionProof
    | Uncertain of AttemptUncertainty

type RecoveryResult =
    | Running of ContainedProcess
    | Completed of ProcessExit * BoundaryEvidence
    | NotStarted of NonExecutionProof
    | RecoveryUncertain of AttemptUncertainty

type ManagedProcessBackend =
    abstract Probe :
        ProcessAuthorityProfile -> CancellationToken -> Task<SupportReport>
    abstract OpenBoundary :
        AttemptKey
            -> ProcessAuthorityProfile
            -> CancellationToken
            -> Task<BoundaryResult<BackendSession>>
    abstract StartProcess :
        AttemptKey
            -> BackendSession
            -> LocalProcessRequest
            -> CancellationToken
            -> Task<BoundaryResult<ContainedProcess>>
    abstract Reconcile :
        AttemptKey
            -> RecoveryEvidence
            -> CancellationToken
            -> Task<RecoveryResult>
    abstract StopProcess : ContainedProcess -> Task<CleanupOutcome>
    abstract StopBoundary : BackendSession -> Task<CleanupOutcome>
```

`Probe` reports one support cell per profile row, effective primitive,
unavoidable allowance, cleanup obligation, and backend identity. An allowance
outside the requested row makes that row unsupported.

`AttemptKey` exists durably before external IO. The backend derives recovery
object names from it and records any additional pre-start evidence before
opening the target execution barrier. `OpenBoundary` prepares private roots,
ACLs, mediators, cgroups, or equivalent state. `StartProcess` rechecks the
profile and mutable prerequisites immediately before launch.

`AttemptUncertainty` is generic operational evidence and includes
`ProvenStopped | MayStillRun`. It maps to Core `EffectUncertainty` only for a
model-authored tool call. `NotStarted` includes proof that target code did not
run and partial setup was contained and cleaned. Any weaker observation is
`Uncertain`. Stop operations
use their own bounded cleanup deadline, independent of caller cancellation.
Authority changes create a new profile and boundary; running processes never
gain authority in place.

## Outcome Evidence

The process layer records machine-readable evidence before mapping to the tool
envelope:

```fsharp
type ProcessObservation =
    | Exited of ProcessExit * BoundaryEvidence
    | DidNotStart of NonExecutionProof
    | TimedOut of DiagnosticEvidence
    | CleanupUncertain of DiagnosticEvidence
    | IntegrityLost of DiagnosticEvidence
```

The mapping is:

- `Exited` becomes `Returned`, including a nonzero exit.
- `DidNotStart` becomes `Refused`.
- timeout, cleanup uncertainty, lost response, or boundary-integrity loss after
  attempt opening becomes `Uncertain`.

Partial stdout and stderr are diagnostic evidence. They are neither a completed
result nor proof that no effect occurred.

## MCP And Endpoint Policy

A stdio MCP server is one activation-scoped local process. Initialization and
discovery run inside its selected boundary; the boundary remains active for the
server lifetime. Galatea passes through validated server schemas and never
retries discovery with weaker authority.

Dynamic MCP tool-list changes stage a catalog revision for the next
effect-closed boundary. Existing accepted calls retain their recorded binding
and resource generation until semantic completion and operational quiescence.

Streamable HTTP MCP policy applies consistently to initialize, discovery, tool
calls, resources, prompts, and SSE. It binds endpoint identity, connection-time
DNS and redirect rules, address classes, TLS/authentication, sizes, deadlines,
and session ids. It governs Galatea's connection; downstream effects of the
remote server remain owner-trusted.

An executor, container CLI, or remote runner is an adapter rather than proof of
confinement. Its local launcher is independently `Managed` or `Unconfined`,
and owner-visible status reports which effects are enforced by Galatea versus
another system.

## Architecture Boundary

`Galatea.App` owns profile compilation, process backends, endpoint policy,
stdio MCP lifecycle, and owner configuration. `Galatea.Runtime` owns durable
resource/effect attempt generations, leases, quiescence barriers, and their
atomic links to catalog publication and semantic outcomes. Core remains pure,
total, and `CallTool`-only.

The current joined spawn child has a separate scratch store and curated memory,
but reuses the parent's already activated model and external bindings in the
same unconstrained process. It is delegation, not an isolation boundary. A
future durable child requires its own profile compilation, stdio MCP activation,
backend session, and protected-store membership. A deliberately shared adapter
is reported as owner-trusted and still classifies its local launcher.

Portable profile semantics live here. Platform mechanisms and proof status live
beside their App implementations:

- [Linux](../src/Galatea.App/Sandbox/Linux/README.md)
- [macOS](../src/Galatea.App/Sandbox/MacOS/README.md)
- [Windows](../src/Galatea.App/Sandbox/Windows/README.md)

## Validation

Tests must prove:

- managed and unconfined modes preserve one model-facing protocol;
- every support report matches behavioral enforcement and no managed request
  falls back to unconfined execution;
- a resource generation opens before MCP start/discovery, publishes bindings
  only at an effect-closed boundary, de-publishes before drain, and reconciles
  rather than relaunches after interruption;
- every effect outcome follows the non-execution/completion/uncertainty evidence
  rules, and `MayStillRun` retains its ordering barrier;
- filesystem aliases, process authority, environment, handles, IPC, devices,
  network, resources, and process-tree lifetime satisfy every accepted profile
  row;
- timeout, close, unmount, shutdown, and partial setup clean the complete process
  set or record cleanup uncertainty; and
- owner diagnostics distinguish managed, unconfined, unavailable, uncertain,
  degraded, and denied states without changing tool schemas.
