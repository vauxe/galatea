# Sandbox Boundary

Status: no managed sandbox backend is implemented. This note records the
current trust boundary, why weaker mechanisms are rejected, and the evidence
rules any future backend must satisfy. Interface signatures and platform
mechanisms are deliberately not specified here until implementation starts;
that research lives beside the future implementation in
[src/Galatea.App/Sandbox/](../src/Galatea.App/Sandbox/README.md).

## Current Boundary

A local process is arbitrary code on the owner's machine: it can read files,
inherit handles, use local IPC, spawn descendants, consume resources, and
outlive one request. A meaningful sandbox therefore constrains the complete
process set at an OS boundary — nothing weaker counts as enforcement.

Until that exists:

- `run`, pipe-backed process sessions, and stdio MCP execute unconfined under
  Galatea's OS identity. Configuration makes this explicit: a `run` entry is
  accepted only with the literal `unconfined: true`, so the owner asserts the
  missing boundary rather than inheriting it silently.
- Unconfined adapters share Galatea's identity and can modify the instance
  store; strong store integrity begins only at an OS boundary (I12 in
  [ARCHITECTURE.md](../ARCHITECTURE.md#invariants)).
- Streamable HTTP MCP accepts one owner-selected absolute `http` or `https`
  URL, sends every request only to that exact URL, and disables redirects. It
  uses platform DNS/address selection and TLS validation; Galatea adds call
  deadlines, complete-response byte limits, protocol/session-id validation,
  and exact JSON-RPC response correlation across initialize, discovery, calls,
  resources, prompts, and SSE. It does not implement an IP allowlist, DNS
  pinning, or application authentication. The endpoint and downstream effects
  remain owner-trusted.
- Path-string `fs_*` tools are rejected at configuration time. A path string
  plus root check cannot enforce filesystem authority across links,
  hardlinks, mounts, and races, so no such tool exists until an OS-backed
  boundary can actually enforce one — and that boundary must be able to
  exclude every protected Galatea store by any supported alias.
- An executor, container CLI, or remote runner is an adapter, not proof of
  confinement; its local launcher is itself confined or unconfined, and
  owner-visible status must report which effects Galatea enforces versus
  another system.

## Rules For A Future Managed Backend

- Managed and unconfined execution preserve the same model-facing tool name,
  schema, arguments, shell behavior, streams, and exit-status semantics; they
  differ only in granted authority and enforcement evidence.
- A backend enforces the complete requested authority profile or reports it
  unsupported; an unavoidable allowance outside a requested row makes that
  row unsupported. Managed never degrades to unconfined.
- Profile compilation receives every protected Galatea store; a filesystem
  grant that reaches a protected store by any supported alias is invalid.
- A stdio MCP server is one activation-scoped local process: initialization
  and discovery run inside its selected boundary, the boundary stays active
  for the server lifetime, and discovery is never retried with weaker
  authority.
- A future durable spawn child needs its own profile compilation, stdio MCP
  activation, backend session, and protected-store membership; the current
  child is delegation inside the parent's unconfined process
  (ARCHITECTURE.md § Tool Access).
- The generic catalog, attempt, and quiescence rules of
  [ARCHITECTURE.md](../ARCHITECTURE.md#invariants) apply unchanged. The
  process layer adds only evidence mapping: a completed exit (including
  nonzero) is `Returned`; proven non-start with contained, cleaned partial
  setup is `Refused`; timeout, cleanup uncertainty, lost response, or
  boundary-integrity loss after attempt opening is `Uncertain`. Partial
  stdout/stderr are diagnostic evidence, never a completed result or proof of
  non-execution.
- Recovery reconciles from durable pre-IO attempt identity and never starts
  the target again (I12); authority changes create a new profile and
  boundary — running processes never gain authority in place.
- Call timeout, session close, MCP unmount, and App shutdown terminate the
  complete contained process set within a bounded cleanup deadline
  independent of caller cancellation.
