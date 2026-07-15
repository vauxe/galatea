# Windows Sandbox Backend

Status: proof plan; `Managed v1` support is `Unsupported`.

This document refines the [backend research vocabulary](../README.md)
under the boundary rules of [docs/sandbox.md](../../../../docs/sandbox.md) for Windows. It defines the
preferred identity boundary, privileged setup, launch ordering, recovery, and
remaining blockers.

## Decision

The preferred host-process design is:

- one unique Less Privileged AppContainer (LPAC) identity per backend session;
- exact filesystem grants to that Package SID;
- no network capabilities, with a WFP deny fence if behavioral probes require
  one;
- explicit handle inheritance and a non-interactive desktop;
- a non-breakaway Job assigned at process creation; and
- a Galatea-owned native broker with a versioned fixed protocol.

A shared long-lived SID is invalid: concurrent profiles would observe the union
of DACL and network grants. Session monikers are unique and never reused.

Production is blocked until a native spike proves the matrix. In particular, no
v1 mechanism is selected for a hard runtime handle-count limit or size-bounded
private temp storage. Microsoft's composable process-sandbox APIs are explicitly
experimental and are not a baseline dependency.

## Privilege Boundary

Galatea.App remains unprivileged. An installed broker may use elevation only for
AppContainer setup, scoped ACL changes, WFP filters, private storage, and crash
recovery. Its endpoint accepts only the Galatea installation identity and exposes
no raw process, token, ACL, WFP, or arbitrary-path operation.

The target receives no owner token, profile, credentials, registry/COM
capability, interactive desktop, ambient handle, or device authority. WMI, Task
Scheduler, BITS, services, COM/RPC, and named-pipe peers are outside the boundary
and must not serve as escape brokers.

## Managed v1 Proof Matrix

Every production cell is currently `Unsupported`; candidates below guide the
spike.

| Portable row | Candidate enforcement | Unsupported when |
| --- | --- | --- |
| Filesystem | Unique LPAC SID, exact DACL grants, LPAC storage, alias-safe root pinning | An ungranted/global object is readable, setup is partial, aliases are ambiguous, or a protected store is reachable |
| Execution/inputs | Pinned executable and inner shell, explicit cwd/support graph, fresh environment, `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` | Search or startup uses ambient user state, or an unlisted handle/value reaches the child |
| IPC/devices | LPAC object namespace, no capabilities, non-interactive desktop, compatible Win32k disable | Host pipes, ALPC/RPC/COM, registry, global objects, GUI, credentials, services, or devices are reachable |
| Network | No AppContainer network capability; Package-SID WFP denial when required | IPv4, IPv6, DNS, loopback, direct IP, raw socket, or brokered network activity succeeds |
| Identity | Unique LPAC SID, low integrity, restricted privileges, mitigations | Target can impersonate the owner, open outside processes, inject code, raise integrity, or reuse an identity |
| Process count/lifetime | Job `ActiveProcessLimit`, no breakaway, kill-on-close, completion-port accounting | A child/delegated process escapes or cleanup cannot prove an empty Job |
| Handle count | No selected complete mechanism | Runtime-created handles cannot be rejected at the configured bound |
| Wall/output/temp | App wall/output bounds; per-session storage, with fixed-capacity storage as a candidate | Termination leaves processes/output, or temp usage is not hard-bounded and recoverable |
| Profile identity | Hash of profile, protected stores, SID, ACL/WFP/Job plans, helper, and host support state | Any component drifts before launch |

CPU and memory Job limits are possible future rows. The unresolved handle and
temp rows keep complete managed v1 refused.

## Session Identity and Filesystem

`OpenBoundary` derives a unique installation-scoped AppContainer moniker from
the durable `AttemptKey` and binds its Package SID to the complete profile. The
moniker is tombstoned after cleanup because recreating it derives the same SID
and could reactivate a stale ACE.

The compiler rejects roots intersecting protected stores and records volume,
file id, reparse state, access mode, and original security descriptor. It refuses
drive roots, unsupported filesystems, remote shares, ambiguous overlaps, and
hard-link/reparse graphs it cannot prove safe.

The broker revalidates object identity, adds only the session SID's minimum ACE,
and journals the exact inverse. Read-only and writable rights remain distinct.
Lexical paths are never the boundary, and broad deny ACL rewrites are forbidden.

## Atomic Setup and Launch

Before a model-authored process launch, the Instance Runtime opens the durable
tool-effect attempt identified by its `AttemptKey`. Recovery may inspect matching
journaled objects for that exact attempt but never resume or recreate its target.
Startup and dynamic adapter resource identity is a separate deferred design and
is not specified by this broker contract.

Session setup is a recoverable transaction:

1. create and journal the unique LPAC profile and private storage;
2. pin filesystem objects, apply exact ACEs, and verify access with the final
   LPAC token;
3. install Package-SID WFP filters when required by the host probe; and
4. create the private desktop and Job with active-process/kill-on-close policy
   and no breakaway.

Process launch then:

1. revalidates the profile, SID, object ids, ACLs, filters, storage, Job, helper,
   and protected stores;
2. builds a fresh environment and `STARTUPINFOEX` containing LPAC security
   capabilities, the explicit handle list, Job list, mitigations, and desktop;
3. creates the pinned executable suspended, without an outer command shell;
4. verifies token identity/integrity/capabilities, Job membership, inherited
   handles, desktop, and mitigations; and
5. resumes only after the App accepts broker-authenticated boundary evidence.

Assigning the Job through the process-creation attribute avoids a runnable gap
before containment. A host that cannot do this refuses managed launch. Any setup
or verification failure terminates the Job and rolls back the transaction before
target code runs.

## Network, Resources, and Recovery

Managed v1 supplies no capability SIDs. The spike proves whether AppContainer
network denial is sufficient on the supported OS matrix or needs WFP ALE deny
filters keyed to the Package SID. WFP coverage includes IPv4, IPv6, dual-stack,
and IPv4-mapped IPv6. Proxy configuration is not enforcement.

The Job is the authoritative process set. The App owns wall/output counters; all
stop paths terminate the Job and verify it empty. Periodic handle monitoring is
not a hard handle bound. Private temp similarly requires fixed-capacity storage
whose mount, ACL, and crash lifecycle are proven.

Cleanup reverses authority in this order: empty the Job, remove desktop/Job
state, remove WFP filters, remove only matching session ACEs, delete private
storage and AppContainer profile, then tombstone the moniker. Recovery acts only
when journaled object identity still matches. Anything uncertain returns
`CleanupUncertain` and the session is never reused. If target code started, that
process outcome maps to `ToolOutcome.Uncertain`, not `Refused`; if start cannot
be ruled out after an attempt opened, it is likewise `Uncertain`.

## Required Proofs

The native spike must test:

- junctions, symlinks, mount/reparse points, hard links, alternate streams, 8.3
  names, case variants, UNC/device/volume paths, rename, and protected stores;
- DLL/executable search, environment expansion, profiles, registry, credentials,
  COM/RPC/ALPC, pipes, global objects, clipboard, windows, devices, and leaked
  handles;
- process opens, debugging, token duplication, impersonation, injection,
  integrity changes, and mitigation downgrade;
- IPv4, IPv6, mapped IPv6, DNS, direct IP, loopback, raw sockets, and delegation
  through host services;
- Job breakaway/nesting, WMI/Task Scheduler/BITS/service delegation, orphaned
  descendants, resource exhaustion, and broker death; and
- cancellation at every transaction phase, App/broker crash, reboot, identity
  drift, partial rollback, moniker collision, and concurrent distinct profiles.

The spike either closes both resource blockers and narrows this into an
implementation contract, or records the need for a stronger container or VM
boundary.

## References

- Microsoft: [AppContainer isolation](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation)
- Microsoft: [Launch an AppContainer](https://learn.microsoft.com/en-us/windows/win32/secauthz/implementing-an-appcontainer)
- Microsoft: [`SECURITY_CAPABILITIES`](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-security_capabilities)
- Microsoft: [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)
- Microsoft: [`UpdateProcThreadAttribute`](https://learn.microsoft.com/en-us/windows/desktop/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute)
- Microsoft: [`CreateEnvironmentBlock`](https://learn.microsoft.com/en-us/windows/win32/api/userenv/nf-userenv-createenvironmentblock)
- Microsoft: [Application Layer Enforcement](https://learn.microsoft.com/en-us/windows/win32/fwp/application-layer-enforcement--ale-)
- Microsoft: [Process connection to a window station](https://learn.microsoft.com/en-us/windows/win32/winstation/process-connection-to-a-window-station)
- Microsoft: [Reparse Points](https://learn.microsoft.com/en-us/windows/win32/fileio/reparse-points)
- Microsoft: [Create Process in Sandbox](https://learn.microsoft.com/en-us/windows/win32/secauthz/createprocessinsandbox) (experimental; not a baseline dependency)
