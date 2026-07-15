# macOS Sandbox Backend

Status: proof plan; `Managed v1` support is `Unsupported`.

This document refines the [backend research vocabulary](../README.md)
under the boundary rules of [docs/sandbox.md](../../../../docs/sandbox.md) for macOS. It records the
platform-specific candidates and the evidence required to report enforcement.

## Decision

Do not ship `sandbox-exec` plus process groups as `Managed`. That combination
does not yet prove hostile-descendant accounting, process-count enforcement, or
cleanup.

The first macOS increment is a disposable native-helper spike. Production stays
fail-closed until one design enforces every v1 row.

## Why macOS Is Not Linux v1

Apple's supported App Sandbox is code-signing and entitlement based. An embedded
tool inherits the containing app's sandbox; access comes from declared
capabilities, the app container, and security-scoped resources. That does not by
itself establish a different arbitrary profile for every Galatea shell session.

Apple's public App Sandbox documentation also does not specify a supported API
for applying Galatea-generated Seatbelt policy text to an arbitrary child.
`/usr/bin/sandbox-exec` existing on a host is therefore not a support contract.

Most importantly, no selected public primitive provides a cgroup- or Job-shaped
boundary for an uncooperative process tree. Process groups can be escaped with a
new session or outside-service delegation; per-process rlimits do not provide a
per-sandbox process count. These are hard blockers, not missing polish.

## Managed v1 Proof Matrix

Every production cell is currently `Unsupported`; candidates below guide the
spike.

| Portable row | Candidate | Evidence required |
| --- | --- | --- |
| Filesystem | Deny-by-default App Sandbox or generated Seatbelt policy with pinned roots | Exact roots without parent, protected-store, alias, container, or bookmark leakage |
| Execution/inputs | Signed fixed-protocol helper, pinned launcher/cwd/support roots, exact environment and descriptor actions | Shell semantics without ambient home, loader, credentials, GUI state, or leaked descriptors |
| IPC/devices | Deny Mach/XPC, Apple Events, Unix sockets, keychain, pasteboard, GUI, agents, buses, and devices | Unavoidable services are enumerated and cannot delegate outside authority |
| Network | Sandbox-level client/server denial | IPv4, IPv6, DNS, direct IP, loopback, inherited sockets, and framework-mediated requests fail |
| Identity | Sandbox policy with no task-port/debug or privilege-transition authority | Target cannot inspect, signal, attach to, or delegate work for Galatea/siblings |
| Resources | App wall/output, rlimits, private-temp accounting, plus an unidentified tree-wide process bound | Every v1 limit applies before execution to the complete hostile process set |
| Lifetime | An unidentified kernel-backed descendant boundary | `fork`, double-fork, `setsid`, launchd/XPC delegation, and ignored signals cannot escape cleanup |
| Profile identity | Hash of policy, entitlements, signatures, roots, helper, and protected stores | Any signing, policy, path, or backend drift makes launch unsupported |

Filesystem/IPC remain unproven for dynamic arbitrary-shell profiles. Resources
and lifetime are the current hard blockers.

## Candidate Directions

The spike evaluates, in order:

1. a signed App Sandbox execution service, only if roots can vary without
   interactive UI or accumulated authority and descendants stay contained;
2. generated Seatbelt policy, only if the mechanism is supportable across the
   supported OS matrix and passes the complete proof suite; and
3. a Galatea-owned virtual machine with verified image, file sharing, network,
   lifecycle, and attestation.

An owner-provided VM, container, SSH host, or executor remains an owner-trusted
adapter. A VM owned and verified by Galatea would be a distinct backend, not
evidence that a host-process backend works.

## Spike Contract

The native helper must apply the final boundary before target code runs:

1. pin the profile, launcher, cwd, support roots, and private temp;
2. validate helper signature, entitlements, and launch constraints;
3. create a child behind a launch barrier;
4. attach the complete sandbox and descendant boundary;
5. install file, IPC, device, network, environment, descriptor, and resource
   policy; and
6. release the barrier only after the App validates boundary evidence.

The spike must test APFS/path aliases, inherited descriptors and Mach ports,
XPC/launchd/Apple Events/keychain/GUI delegation, all network forms, task/debug
authority, fork/daemon/session escape, resource exhaustion, concurrent profiles,
and cancellation/crash/reboot recovery.

PID polling, process snapshots, recursive `kill`, or a successful sample command
do not close the lifetime row. The spike ends with either a smaller evidence-
backed implementation contract or an ADR selecting virtualization.

## References

- Apple: [App Sandbox](https://developer.apple.com/documentation/security/app-sandbox)
- Apple: [Protecting user data with App Sandbox](https://developer.apple.com/documentation/security/protecting-user-data-with-app-sandbox)
- Apple: [Configuring the macOS App Sandbox](https://developer.apple.com/documentation/xcode/configuring-the-macos-app-sandbox)
- Apple: [Accessing files from the macOS App Sandbox](https://developer.apple.com/documentation/security/accessing-files-from-the-macos-app-sandbox)
- Apple: [Embedding a command-line tool in a sandboxed app](https://developer.apple.com/documentation/xcode/embedding-a-helper-tool-in-a-sandboxed-app)
- Apple: [Discovering and diagnosing App Sandbox violations](https://developer.apple.com/documentation/security/discovering-and-diagnosing-app-sandbox-violations)
- Apple: [Constraining a tool's launch environment](https://developer.apple.com/documentation/security/constraining-a-tool%27s-launch-environment)
