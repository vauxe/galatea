# Sandbox Design

This document defines the target sandbox for local external processes. It is a
design contract, not a claim that `run`, stdio MCP, or network access are
currently confined.

## Goal

Galatea may let a model ask for local process reach through tools such as `run`
or stdio MCP. A local process can execute arbitrary code, inherit ambient
descriptors, read credential files, use local IPC, spawn children, consume host
resources, and keep running after the parent call times out. The sandbox must
therefore be an operating-system boundary around a process tree, not a command
parser, prompt, allowlist, model critic, or stderr heuristic.

The design has one rule:

> Compile owner-granted reach into one managed authority profile, and start a
> local process only when the selected platform backend can enforce every part of
> that profile.

Backend support is observable, not aspirational: a backend must publish a support
matrix, pass its probes, and refuse profile shapes it cannot enforce. If a
configured managed process tool cannot be supported at load time, the tool is not
registered. If a registered tool receives a per-call shape the backend cannot
launch, the call returns `Refused`.

The only escape hatch is explicit `Unconfined` execution. Owner-trusted wrappers,
containers, remote executors, and HTTP MCP endpoints are separate adapters; they
must not be reported as Galatea-managed confinement.

## Current State

`ToolAccess` currently records readable paths, writable paths, and a timeout.
Structured `fs_*` tools enforce those path bounds in-process and reject access to
the runtime store.

`run` and stdio MCP are not sandboxed today. When enabled, they run with the
Galatea process's effective privileges. `run` also has a best-effort stderr
denial heuristic; that is current behavior only and must not be part of the
managed sandbox contract.

Streamable HTTP MCP endpoints are owner-trusted network endpoints, not local
sandboxed processes. They may be remote, private-network, or loopback endpoints.
They need a separate endpoint policy covering scheme, host and IP class, DNS,
TLS/auth, redirects, and localhost/private-network reach.

## Process Modes

Local external execution has two explicit modes:

1. **Managed:** Galatea owns the sandbox. A platform backend must prove it can
   enforce the managed authority profile before launch.
2. **Unconfined:** the child runs with the Galatea process's effective
   privileges. This mode is available only when the owner explicitly asks for it.

Not every process-like adapter is a process mode. An owner-provided wrapper,
container invocation, or delegated executor may still be useful, but it is not a
`ProcessSandboxProfile` variant. Galatea owns only the wrapper process, stdio,
and environment unless the adapter exposes an explicit cleanup contract. Logs,
tool descriptions, and outcomes must say that such execution is owner-trusted and
not Galatea-enforced.

## Managed Authority Profile

A managed profile has deny-by-default values for every profile part. A backend
may register managed process support only when it can enforce each default, and
may accept explicit grants only for profile fields it can enforce.

Managed v1 keeps the owner configuration surface closed: filesystem roots,
working-directory policy, timeout/output limits, and the chosen top-level
launcher. There is no v1 grant syntax for secrets, non-stdio descriptors,
arbitrary IPC, network, devices, identity changes, or CPU/memory controls. Those
parts stay denied or make the profile unsupported until a later design gives them
their own contract.

1. **Filesystem:** explicit readable roots and explicit writable roots. There are
   no deny masks in v1; a broad root plus exclusions is too easy to misread
   across platforms. Restricted profiles start from a private filesystem view,
   not from read-only host `/`. Backend support mounts must be small, read-only,
   documented system paths needed to start the chosen launcher. Special files
   inside granted roots, such as Unix sockets, FIFOs, device nodes, and Docker
   sockets, are hidden or make the grant invalid unless explicitly granted
   through the relevant IPC/device field.
2. **Working directory:** the child starts in a private temp directory or an
   explicit writable root. The runtime process's inherited current directory is
   never reused implicitly. A working directory equal to, containing, or under the
   runtime store is rejected.
3. **Launcher and executable reach:** Galatea resolves only the top-level
   launcher or wrapper before launch. It does not parse shell command text to
   resolve every command inside it. Managed v1 launches that resolved top-level
   program with argv. If `run` remains a shell-command surface, the shell is the
   launcher: command-internal lookup, shebang dispatch, interpreter loading, and
   shell startup behavior happen inside the sandboxed filesystem and environment.
   The shell, startup files, support `PATH`, and every executable reachable
   through that `PATH` are part of the execution grant; writable `PATH` entries
   and shell startup files from writable roots are rejected.
4. **Environment and secrets:** the child receives an allowlisted environment.
   Secret-bearing variables and credential discovery variables are absent by
   default, including `HOME`, `USERPROFILE`, `APPDATA`, `XDG_*`, `SSH_AUTH_SOCK`,
   `GIT_ASKPASS`, cloud credential variables, proxy variables, and dynamic
   loader injection variables unless explicitly granted.
5. **Descriptors and handles:** the child inherits only stdio and explicitly
   granted descriptors or Windows handles. Handles are non-inheritable by
   default, and launch uses an operating-system allowlist mechanism such as
   `close_range`, `closefrom`, `posix_spawn_file_actions`, or Windows
   `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`. A platform that can only set
   close-on-exec on a best-effort basis is unsupported for managed launch.
6. **IPC and local authority:** local authority channels are denied independent
   of network policy. Unix sockets, abstract sockets, D-Bus, SSH/GPG agents,
   Docker sockets, Wayland/X11, macOS Mach services, keychains, Windows named
   pipes, COM/RPC, window-station or desktop access, and credential brokers are
   blocked unless an explicit grant names them and the backend can enforce the
   grant.
7. **Network:** TCP, UDP, raw sockets, DNS, IPv4, IPv6, loopback, and proxy-env
   reach are denied unless explicitly granted. Granting network does not grant
   local IPC or credential channels.
8. **Identity and process authority:** the child runs with a low-privilege
   identity. Supplementary groups, Linux capabilities, Windows privileges,
   ptrace/debug APIs, process memory reads, and signals or job control against
   parent and sibling processes are denied unless explicitly granted and
   enforceable.
9. **Resource limits:** managed launch has a finite resource envelope: wall time,
   output size, process count, file descriptors, private temp/disk/inode usage,
   and, where the platform can enforce them, CPU and memory. A backend that
   cannot provide a basic denial-of-service envelope must not register managed
   process support.
10. **Process lifetime:** the backend owns the process tree. Timeout, close, and
    runtime shutdown must terminate descendants, not only the immediate child.

The runtime store is not a deny mask. Any owner grant that equals the store,
contains the store, or sits under the store is rejected while the profile is
compiled. Synthetic mountpoint directories are allowed only when they do not bind
host paths that expose the store.

Path strings are not the security boundary. Backends must either pin filesystem
objects by handle/inode where the platform allows it, or reject roots whose
symlinks, hardlinks, bind mounts, reparse points, junctions, case rules, or
volume aliases make exact enforcement ambiguous.

## Backend Contract

A managed backend implements a two-step contract:

1. **Probe:** report whether this host can enforce every requested profile part.
   The probe result names the support matrix rows it accepts and the rows it must
   refuse.
2. **Launch:** start the process tree only for a profile the probe accepted.

Unsupported profile shapes are refused, not downgraded. An owner config change
may add an explicit grant and recompile the profile, but no approval path may
silently turn a managed profile into unconfined execution. The owner must choose
`Unconfined` for that.

## Outcome Semantics

`Refused` means the process tool did not produce an honest completed result.
Refusal reasons should distinguish at least:

- `profile_unsupported`: the backend cannot enforce the requested profile;
- `invalid_grant`: the profile names authority that cannot be granted safely;
- `launch_failed_before_start`: setup failed before the child started;
- `timeout_after_start_effects_unknown`: the child started but did not complete
  before timeout; and
- `termination_unconfirmed`: the backend could not confirm process-tree cleanup.

A process result maps to `Returned` only when the process completes inside the
sandbox before timeout. If the process started, emitted partial output, and then
timed out, the outcome is `Refused`; the partial output is diagnostic only. A
program that receives `EACCES` inside the sandbox and exits nonzero before the
timeout normally maps to `Returned`, not `Refused`, unless the backend has a
reliable out-of-band denial signal.

## Ownership Boundary

The sandbox belongs in `Galatea.App`, beside local process startup for `run` and
stdio MCP. `Galatea.Core` and `Galatea.Runtime` do not learn platform sandbox
mechanisms; `decide` and `assemble` stay pure and total.

Inward tools such as memory tools, `recall`, `status`, `find_tool`, `wake`,
`skill`, and `spawn` do not go through this process sandbox. They have separate
runtime contracts.

## Backends

### Linux

Linux is the first target because it can express the managed profile most
directly.

The Linux backend should be a small launcher/helper using bubblewrap or an
equivalent namespace mechanism plus explicit post-setup hardening. The support
matrix must cover:

- filesystem view: mount namespace, explicit bind mounts, private temp, private
  `/proc`, minimal `/dev`, and read-only support roots;
- working directory: private temp or an accepted writable root;
- descriptors: non-inheritable defaults plus launch-time descriptor allowlist;
- identity: user namespace or other low-privilege identity, dropped groups and
  capabilities, `no_new_privs`, and no parent/sibling debug authority;
- IPC: IPC namespace where applicable, hidden runtime socket directories, and
  refusal for grants containing sockets, FIFOs, or device nodes until explicit
  IPC/device grants exist;
- network: network namespace when network is denied, plus seccomp or equivalent
  socket-family restrictions where needed;
- resources: process count, file descriptors, output, wall time, private temp,
  and any CPU/memory limits the selected primitive can enforce; and
- lifetime: PID namespace, subreaper, cgroup, or equivalent process-tree cleanup.

After the filesystem view exists, apply `no_new_privs` and seccomp in the inner
process. This order matters because some bubblewrap deployments need setuid
before `no_new_privs`.

Landlock is not a full managed backend by itself. It may be a supporting layer or
a fallback only for profiles whose whole matrix can still be enforced by other
host primitives. It is not used to claim restricted reads, IPC isolation,
network denial, inherited-descriptor protection, resource limits, or
pseudo-filesystem exposure that the backend cannot express. WSL1 and hosts
without usable namespace or process-control primitives are unsupported for
managed sandboxing.

### macOS

macOS managed sandboxing is unavailable for the full profile until a concrete
support matrix and refusal matrix exist. Seatbelt through `/usr/bin/sandbox-exec`
may help with path and network policy, but that alone is not a complete managed
backend because the full profile also includes descriptors, local authority
channels, identity/debug authority, resource limits, and process-tree lifetime.

Launcher hygiene such as environment clearing and descriptor allowlists may still
be implemented, but it must not be reported as Galatea-managed confinement.

### Windows

Windows managed sandboxing is unavailable for arbitrary filesystem profiles until
one concrete grant-materialization design is chosen. A Windows backend must not
pretend Unix-style mount projection exists.

The future support matrix must choose and test one filesystem design, such as an
AppContainer/package SID with DACL grants, a dedicated sandbox account with
scoped ACL grants, private staging plus copy-out, or a broker. It must then test
separate rows for job-object process-tree control, TCP/UDP filtering, named
pipes, COM/RPC, window station and desktop interaction, credential access, handle
inheritance, and low-privilege identity. Host ACL changes are allowed only as
scoped, auditable, reversible, crash-safe setup support; they are not the whole
sandbox boundary.

## MCP and Trusted Adapters

Stdio MCP servers are local external processes. They use the same managed profile
contract as `run`, but their default grants are separate configuration, not
inherited from `run`. A stdio MCP server is sandboxed for its whole lifetime.
Unsafe MCP process reach must be explicit `Unconfined` execution.

Streamable HTTP MCP is outside local process sandboxing. It needs the separate
endpoint trust and network policy described in Current State.

Owner-trusted wrappers, container CLIs, and delegated executors are explicit
adapter choices, not managed sandbox profiles. Their tool descriptions and logs
must say that enforcement is external to Galatea. Galatea owns only wrapper
startup, stdio, and environment unless the adapter provides a cleanup contract
for the internal process tree.

## Implementation Path

1. Add `LocalProcessMode = Managed of ManagedProfile | Unconfined` and a
   managed-backend `probe`/`launch` interface in `Galatea.App`.
2. Define fixed v1 defaults for every managed profile part: filesystem, working
   directory, launcher, environment, descriptors, IPC, network, identity,
   resources, and lifetime.
3. Compile existing `ToolAccess` into managed filesystem roots,
   working-directory policy, timeout, and output limits. Do not add broad grant
   config in v1; any profile field outside the closed v1 surface remains denied
   or unsupported.
4. Remove the current `run` stderr denial heuristic when `run` moves onto a
   managed backend. A completed process denial is a process result unless the
   backend supplies an out-of-band denial signal.
5. Keep `run` unregistered by default until a managed backend accepts the profile
   or explicit `Unconfined` execution is configured. Preserve `unconfined: true`
   only as a legacy spelling for `Unconfined`.
6. Implement Linux managed sandboxing first with the shared profile tests.
7. Move stdio MCP startup onto the same profile model after `run` is proven.
8. Keep macOS and Windows managed sandboxing unavailable until each has a
   concrete support/refusal matrix.
9. Add HTTP MCP endpoint policy separately from local process sandboxing.
10. Add owner-trusted wrapper or delegated executor support only as an adapter,
    not as a third sandbox mode.

## Validation

Backend tests must cover:

- startup omission for unsupported managed tools versus per-call `Refused` for
  unsupported registered calls;
- explicit read, write, and denied paths;
- store grants rejected at profile compile time;
- symlink, hardlink, bind mount, reparse point, junction, case, and alias races;
- denied path creation under writable parents;
- special files under granted roots: sockets, FIFOs, device nodes, and Docker
  sockets;
- working directory defaults and rejection of inherited/store working dirs;
- launcher resolution, argv mode, shell mode if supported, writable `PATH`
  rejection, and shell startup file isolation;
- inherited descriptor and Windows handle leaks;
- environment and credential discovery leaks;
- local IPC and credential broker access;
- network denial, including loopback, DNS, IPv6, UDP, raw sockets, and proxy env;
- identity and process authority: groups, capabilities, privileges, debug APIs,
  memory reads, and signals to parent/sibling processes;
- private `/proc`, minimal `/dev`, private temp, and support-root minimality;
- resource limits for process count, output, file descriptors, temp/disk/inodes,
  wall time, and platform-supported CPU/memory;
- process-tree termination on timeout, close, and runtime shutdown, including
  confirmed versus unconfirmed cleanup;
- timeout after partial output returns `Refused` with diagnostic output only;
- `Managed` and `Unconfined` remain distinguishable in config, logs, and tool
  descriptions;
- owner-trusted adapters are never described as Galatea-managed confinement;
- backend probes refuse unsupported profile shapes before launch;
- backend refusal reason classes are stable enough for tests; and
- no fallback from managed sandboxing to unconfined execution.
