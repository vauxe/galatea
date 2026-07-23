# Sandbox Boundary

Galatea currently has no managed sandbox backend. This note describes the
implemented trust boundary. [README Current Status](../README.md#current-status)
alone owns the deferred status of a future backend.

## Current Boundary

A local process is arbitrary code running with the owner's OS identity. It can
read files, inherit handles, use local IPC, start descendants, consume
resources, and outlive a request. A sandbox counts as enforcement only when it
constrains the complete process set at an OS boundary.

Until that boundary exists:

- `run`, pipe-backed sessions, and stdio MCP are unconfined. A `run` config must
  contain literal `unconfined: true`, making the missing boundary explicit.
- Unconfined adapters can modify the instance store. Strong store integrity
  begins only at an OS boundary; see I6 in
  [ARCHITECTURE.md](../ARCHITECTURE.md#invariants).
- Streamable HTTP MCP sends requests only to one owner-selected absolute
  `http` or `https` URL and does not follow redirects. Platform DNS, address
  selection, and TLS validation still apply. Galatea adds deadlines,
  complete-response byte limits, protocol and session-ID validation, and exact
  JSON-RPC correlation across initialization, discovery, calls, resources,
  prompts, and SSE. It adds no IP allowlist, DNS pinning, or application
  authentication. The endpoint and its effects remain owner-trusted.
- `skill` reads only flat, direct, seekable files from one owner-selected live
  directory. Its bounds and entry checks prevent accidental unbounded values;
  Unix opens additionally refuse the final link atomically and cannot wait on a
  FIFO peer. These checks do not confine hard links, mounts, filesystem races,
  or the owner-trusted host.
- Galatea rejects path-based `fs_*` tools. A path and root check cannot enforce
  authority across links, hardlinks, mounts, and races. Any future OS boundary
  must exclude every protected Galatea store through every supported alias.
- An executor, container CLI, or remote runner is an adapter, not proof of
  confinement. Its launcher is still either confined or unconfined. Status must
  distinguish Galatea-enforced controls from controls supplied elsewhere.

## Questions For A Future Backend

This section is not a design contract. Before implementation, a proposal must
update `ARCHITECTURE.md` and answer these questions without weakening I2, I3,
I5, I6, or I7:

- What exact authority profile is enforced, and how does an unsupported row
  fail without falling back to unconfined execution?
- How are every protected Galatea store and its supported aliases excluded?
- What process set belongs to one call or stdio MCP mount, and what evidence
  proves that the complete set stopped within a bounded cleanup deadline?
- How do completed output, proven non-start, uncertain execution, partial
  diagnostics, recovery, and authority changes map to existing attempt,
  outcome, and quiescence facts?
- How do `spawn` children and long-lived MCP servers receive separate boundary
  identities and lifecycles?

Selecting a container CLI, remote runner, or API shape does not answer these
questions by itself.
