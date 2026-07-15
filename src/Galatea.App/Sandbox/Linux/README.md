# Linux Sandbox Backend

Status: implementation plan for `Managed v1`; not implemented.

This document refines the [backend research vocabulary](../README.md)
under the boundary rules of [docs/sandbox.md](../../../../docs/sandbox.md) for Linux. It defines only Linux
mechanisms, prerequisites, launch ordering, refusal conditions, and proof tests.

## Decision

Linux is the first enforcing backend. It uses a Galatea-owned native helper with
a versioned fixed protocol, not a shell wrapper or third-party CLI contract.

The baseline requires:

- user, mount, PID, IPC, UTS, and network namespaces;
- private mount propagation and a replaceable root;
- `no_new_privs` and seccomp filter support;
- cgroup v2 delegation with `pids.max` and cgroup-wide kill;
- safe descriptor-table unsharing and closure; and
- a narrowly privileged setup path when the App cannot allocate those resources
  directly.

`Probe` tests behavior rather than accepting a kernel version or installed
binary as proof. A missing primitive makes the requested support row
`Unsupported`; there is no weaker Linux mode.

## Managed v1 Matrix

| Portable row | Linux enforcement | Unsupported when |
| --- | --- | --- |
| Filesystem | New user/mount namespaces, private propagation, new root, pinned read-only/read-write mounts, private `/proc` and temp | A source cannot be pinned, an alias is ambiguous, setup is incomplete, or a protected store is reachable |
| Execution base | Pinned launcher, explicit support mounts and cwd inside the new root | Launcher, loader, cwd, or support files require ambient host reach |
| Process inputs | Exact environment; stdio plus bootstrap control descriptor; unshare and close all other descriptors | Closure can race, a retained descriptor changes identity, or an unlisted value remains |
| IPC/devices | Private IPC/network/filesystem views and minimal explicit `/dev` | A host socket, bus, agent, display, daemon, keyring, or device remains reachable |
| Network | Private network namespace, no external interface, loopback down, no `CAP_NET_ADMIN` | DNS, loopback, IPv4, IPv6, direct IP, packet, or netlink escape reaches outside |
| Identity/process | User and PID namespaces, dropped capabilities, `no_new_privs`, seccomp, namespace init/reaper | The target can regain privilege, mutate the boundary, or inspect/signal outside processes |
| Resources | App wall/output bounds, inherited `RLIMIT_NOFILE`, cgroup `pids.max`, size-bounded temp `tmpfs` | A bound cannot be installed before target execution or attributed to the session |
| Lifetime | Per-session cgroup, PID-namespace reaper, bounded shutdown, cgroup-wide kill and empty check | Any descendant can escape or cleanup cannot prove an empty process set |
| Profile identity | Hash of profile, protected stores, resolved mounts, helper/policy versions, and cgroup identity | Any component drifts between probe, session creation, and launch |

CPU, memory, disk, and inode quotas remain future rows. Landlock may add defense
in depth but cannot replace the complete boundary above.

## Filesystem Compilation

The App rejects roots that intersect a protected store and compiles each root to
a pinned file and mount identity. The helper revalidates and mounts those handles;
it never reopens owner path strings.

The compiled graph includes the launcher, loader, libraries, support commands,
cwd, private temp, and minimal device files. The new root exposes nothing else.
The old root is detached before target code runs, and the target receives no
mount or namespace-changing capability.

Lexical containment is insufficient. Symlinks, magic links, bind mounts, mount
propagation, rename, and hard links are part of compilation and testing. A
directory grant includes every object already reachable through it; a profile is
refused when the compiler cannot prove that object graph disjoint from protected
stores.

## Atomic Launch

Before a model-authored process launch, the Instance Runtime opens the durable
tool-effect attempt identified by its `AttemptKey`. Recovery may inspect
journaled cgroup/helper identity for that exact attempt, but must never cross the
launch barrier a second time. Startup and dynamic adapter resource identity is a
separate deferred design and is not specified by this helper contract.

`OpenBoundary` derives the private temp root and session cgroup identity from the
durable `AttemptKey` and journals any additional evidence. `StartProcess` then:

1. creates a helper child stopped behind a one-way launch barrier and places it
   in the session cgroup before it can fork;
2. creates the required namespaces and makes mount propagation private;
3. constructs the root from pinned handles, mounts private `/proc` and temp, sets
   cwd, and detaches the old root;
4. completes uid/gid mapping and permanently drops setup capabilities;
5. unshares the descriptor table, retains only verified stdio/control handles,
   constructs the environment, and installs resource bounds;
6. sets `no_new_privs`, installs the seccomp policy, and starts the PID-namespace
   init/reaper; and
7. returns boundary evidence and executes the pinned launcher only after the App
   validates it.

The helper avoids an unsafe multithreaded post-fork path. Any failure before
`execve` kills the cgroup, removes partial state, and returns `NotStarted` with
proof. For an accepted tool call, the runtime maps that proof to `Refused`.

Seccomp blocks boundary-changing operations not needed after launch, including
namespace/mount changes, cross-process inspection, keyring operations, BPF,
performance events, and asynchronous interfaces that could bypass the policy
unless separately proven safe. It is not treated as a sandbox by itself.
Processes may use pipes and private IPC within their contained session; `IPC
denied` means no authority crossing the boundary.

## Cleanup and Recovery

Normal stop asks the namespace init to terminate the tree, waits for a bounded
grace period, kills the cgroup, and verifies it is empty before removing mounts,
temp, and cgroup state. Timeout, session close, MCP unmount, App shutdown, helper
failure, and integrity failure share this path.

Startup recovery acts only on journaled cgroups, mounts, and temp roots whose
identity still matches. Ambiguous state remains for owner-visible repair. An
unconfirmed empty process set or incomplete cleanup returns `CleanupUncertain`
and makes the session unusable. If target code started, that process outcome maps
to `ToolOutcome.Uncertain`, not `Refused`; if start cannot be ruled out after an
attempt opened, it is likewise `Uncertain`.

## Required Proofs

The production helper must pass tests for:

- every filesystem alias above, deleted/open objects, protected stores, and
  concurrent root mutation;
- private `/proc`, `ptrace`, process-memory reads, cross-boundary signals,
  namespace creation/joining, and privilege-gaining executables;
- leaked files, sockets, pidfds, directory handles, PTYs, and descriptor-creation
  races in other App threads;
- host and abstract Unix sockets, D-Bus, SSH/GPG agents, container daemons,
  displays, keyrings, and devices;
- IPv4, IPv6, IPv4-mapped IPv6, DNS, loopback, direct IP, raw/packet sockets, and
  netlink reconfiguration;
- fork bombs, descriptor/output/temp exhaustion, daemonization, orphaned
  grandchildren, and hostile signal handling; and
- cancellation at every setup step, helper/App crash, reboot recovery, cleanup
  identity mismatch, and concurrent profiles.

The support report records profile id, helper/policy versions, namespaces,
cgroup, mounts, retained descriptors, identity/capability state, resource bounds,
and network state. Child stderr is never evidence.

## References

- Linux kernel: [No New Privileges Flag](https://www.kernel.org/doc/html/latest/userspace-api/no_new_privs.html)
- Linux kernel: [Seccomp BPF](https://www.kernel.org/doc/html/latest/userspace-api/seccomp_filter.html)
- Linux kernel: [Landlock userspace API](https://www.kernel.org/doc/html/latest/userspace-api/landlock.html)
- Linux kernel: [Control Group v2](https://www.kernel.org/doc/html/latest/admin-guide/cgroup-v2.html)
- Linux man-pages: [mount namespaces](https://man7.org/linux/man-pages/man7/mount_namespaces.7.html)
- Linux man-pages: [PID namespaces](https://man7.org/linux/man-pages/man7/pid_namespaces.7.html)
- Linux man-pages: [user namespaces](https://man7.org/linux/man-pages/man7/user_namespaces.7.html)
- Linux man-pages: [`close_range(2)`](https://man7.org/linux/man-pages/man2/close_range.2.html)
