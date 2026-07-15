# Security

Galatea is self-hosted, with no shared service or repository telemetry. Security
depends on the reach and provider access configured by the owner.

## Current Boundaries

- Provider keys come from environment variables named by `keyEnv`; config stores
  names, not raw keys. Keep real config and environment files out of git.
- External tool reach is opt-in. Selecting a model provider is separate: it
  authorizes provider cost and disclosure of the assembled frame, not tool reach.
- Configured skill directories are explicit local reads available to the `skill`
  built-in tool; they are not external-tool access grants.
- Galatea exposes no built-in raw filesystem tool. Path-string checks are not a
  security boundary; any future project-owned filesystem tool requires OS-backed
  confinement. An owner-mounted MCP server may still expose filesystem reach
  under that adapter's trust boundary.
- `run` and stdio MCP are currently unconfined. They execute with this process's
  privileges and can reach or modify the instance store. The single-writer lock
  coordinates Galatea processes; it is not a defense against same-identity
  arbitrary code. `run` requires `"unconfined": true` and emits a startup
  warning. Streamable HTTP MCP endpoints are owner-trusted.
- Tool and provider output is untrusted content even when attributed and
  bounded; it may be false, stale, or prompt-injecting.

## Effect Contract

The binding rules are the numbered invariants in
[ARCHITECTURE.md](ARCHITECTURE.md#invariants): a durable attempt before
provider dispatch or effectful tool IO (I3, I6), three-state tool outcomes
with an independent quiescence barrier and reconcile-without-replay (I6–I7,
I12), blob publication before reference (I10), and revocable complete-domain
config authority (I11). `Returned` proves only that the bound adapter supplied
content, not that the content is true or its business goal succeeded (I6).

Implemented and deferred boundaries are listed in
[README.md § Current Status](README.md#current-status); guards G1–G6 bind
deferred features before they exist. The current unconfined process boundary
and the evidence rules for any future sandbox backend are in
[docs/sandbox.md](docs/sandbox.md).

## Reporting

Report vulnerabilities privately through GitHub private vulnerability
reporting. Include:

- commit or version,
- tool access and provider config shape,
- minimal reproduction,
- expected and observed behavior.
