# Sandbox Backend Research

Status: research material for an unimplemented feature. Nothing here is a
present-day contract; the binding boundary policy and evidence rules are in
[docs/sandbox.md](../../../docs/sandbox.md), and the platform notes in this
directory refine the working vocabulary below for one OS each.

## Working Vocabulary

Owner configuration compiles each local process entry to `Managed` (a
content-addressed authority profile, every row enforced before target code
runs) or `Unconfined`. An unsupported or ambiguous profile row makes the
candidate unavailable; `Managed` never degrades to `Unconfined`.

A profile covers filesystem roots and pinned-object enforcement across
aliases, execution base (cwd, launcher, loader, helpers), environment and
inherited-handle allowlists, IPC/device grants, network
(`Denied | MediatedAllowlist | FullDirect`), low-privilege identity, resource
bounds, and process-set lifetime.

**Managed v1** is the first, closed profile: explicit roots and private temp,
allowlisted environment, stdio-only inheritance, no credentials or local IPC
or devices, `Network = Denied` (including DNS and loopback), and bounded wall
time, output, process count, handles, and process-tree lifetime. A backend
enforces this complete profile or reports it unsupported.

A backend's lifecycle verbs, used by the platform notes:

- `Probe` — report per-row support with evidence; behavioral tests, not
  version checks.
- `OpenBoundary` — prepare private roots, ACLs, mediators, cgroups, or
  equivalent state, keyed by the durable pre-IO attempt identity.
- `StartProcess` — recheck the profile and mutable prerequisites immediately
  before launch.
- `Reconcile` — recover from durable attempt identity only; never start the
  target again.
- `StopProcess` / `StopBoundary` — bounded cleanup of the complete contained
  process set, independent of caller cancellation.

Platform notes:

- [Linux](Linux/README.md)
- [macOS](MacOS/README.md)
- [Windows](Windows/README.md)
