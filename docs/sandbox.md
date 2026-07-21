# Sandbox Boundary

Status: Galatea has no managed sandbox backend. This note defines the current
trust boundary and the evidence a future backend must provide. It deliberately
does not choose interfaces or platform mechanisms before implementation begins.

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
- Galatea rejects path-based `fs_*` tools. A path and root check cannot enforce
  authority across links, hardlinks, mounts, and races. Any future OS boundary
  must exclude every protected Galatea store through every supported alias.
- An executor, container CLI, or remote runner is an adapter, not proof of
  confinement. Its launcher is still either confined or unconfined. Status must
  distinguish Galatea-enforced controls from controls supplied elsewhere.

## Rules For A Future Managed Backend

- Managed and unconfined execution expose the same model-facing tool name,
  schema, arguments, shell behavior, streams, and exit status. Only authority
  and enforcement evidence differ.
- A backend either enforces the complete requested authority profile or reports
  it unsupported. Any unavoidable extra allowance makes the affected row
  unsupported. Managed execution never falls back to unconfined execution.
- Profile compilation receives every protected Galatea store. A filesystem
  grant is invalid if any supported alias can reach one of those stores.
- One stdio MCP server is one activation-scoped process. Initialization and
  discovery run inside the selected boundary, which remains active for the
  server lifetime. Discovery never retries with weaker authority.
- A future durable `spawn` child needs its own profile compilation, stdio MCP
  activation, backend session, and protected-store membership. The current
  child delegates inside the parent's unconfined process; see
  [Joined Scratch Spawn](layout-and-config.md#joined-scratch-spawn).
- Architecture catalog, attempt, and quiescence rules still apply. The process
  layer maps evidence as follows:

  | evidence | outcome |
  |---|---|
  | completed exit, including nonzero | `Returned` |
  | proven non-start plus contained and cleaned partial setup | `Refused` |
  | timeout, uncertain cleanup, lost response, or boundary-integrity loss after attempt opening | `Uncertain` |

  Partial stdout or stderr is diagnostic evidence. It is never a completed
  result or proof of non-execution.
- Recovery starts from durable pre-IO attempt identity and never restarts the
  target (I6). Authority changes create a new profile and boundary; a running
  process never gains authority in place.
- Call timeout, session close, MCP unmount, and App shutdown terminate the whole
  contained process set within a bounded cleanup deadline independent of caller
  cancellation.
