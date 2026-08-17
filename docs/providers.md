# Provider Boundary

Galatea stores agent continuity in Runtime. A provider supplies one bounded
model observation. Provider sessions, caches, response identifiers, and
transport connections may reduce repeated work, but none of them are agent
state.

This note owns provider selection, model-frame translation, proposal
projection, transport reuse, and credential handling. The shared state and
action rules remain in [Architecture](../ARCHITECTURE.md).

## Ownership

The host selects one exact provider kind, account, model, endpoint, credential
source, and wire protocol for a run. Each model attempt remains bound to that
selection through settlement.

Before provider I/O, Runtime records the model call, exact context, provider
binding, dispatcher generation, authority restriction, deadline, and resource
reservation. App translates that recorded context to a provider frame and
translates one complete provider response back to a proposal. A provider
adapter cannot commit state or dispatch an action.

The authority binding and wire binding are separate. The authority binding
identifies the host account that may authorize the call. The wire binding also
identifies the selected protocol, endpoint, model, and credential principal.
A stored observation must match the call and both bindings before it can be
decoded.

## Request Frame

The frame keeps system instructions, sourced recent messages, tool calls, tool
results, and the current tool catalog structurally separate. Provider dialects
whose sender role is unauthenticated receive a bounded sender prefix on the
wire. This does not rewrite the accepted event or semantic history.

Every media or exact-content reference is resolved and verified before
provider I/O. A missing or corrupt object stops the call instead of sending a
frame that claims the object is available.

A persistent target receives:

- the one-purpose state functions below;
- `galatea_continue` only when internal continuation is currently allowed;
- each configured external tool under its native name and JSON input schema.

A scratch subagent receives its selected external tools. Ordinary assistant
content is its terminal report.

The `galatea_*` names are reserved. Activation fails if a configured external
tool uses one of those names. This prevents a host tool from impersonating a
state change and prevents a state function from shadowing an external action.

## Target Proposal

One provider response projects directly into one proposal:

- ordinary assistant text becomes one reply action;
- a configured external tool call keeps its native name and arguments and
  becomes one tool action;
- a state-function call becomes one semantic state change;
- an offered `galatea_continue` call becomes one internal continuation action.

All projected parts are validated and committed together. State functions own
semantic state changes. External tool calls own their configured effects.

The target proposal functions are:

| function | required fields | effect |
|---|---|---|
| `galatea_replace_profile` | `expected_revision`, `content` | Replace the current profile. |
| `galatea_create_goal` | `content` | Create one runtime-identified goal. |
| `galatea_revise_goal` | `goal_id`, `expected_revision`, `content` | Replace one goal's content. |
| `galatea_change_goal_status` | `goal_id`, `expected_revision`, `status` | Change one goal's status. |
| `galatea_create_memory` | `content`, `evidence`, `memory_kind`, `pin` | Create one runtime-identified memory item. |
| `galatea_revise_memory` | `memory_id`, `expected_revision`, `content`, `evidence`, `memory_kind` | Replace one memory body. |
| `galatea_set_memory_pin` | `memory_id`, `expected_revision`, `pin` | Change one memory pin. |
| `galatea_retire_memory` | `memory_id`, `expected_revision` | Retire one memory item. |
| `galatea_retire_history_detail` | `history` | Retire named history details at their expected revisions. |
| `galatea_continue` | `content` | Request one later internal turn when offered. |

`content` is a non-empty bounded array of typed text, media, or exact-reference
parts. Evidence is a non-empty bounded set of event, history, or content
identities. Goal status is `active`, `deferred`, `completed`, or `retired`;
every non-active status carries its required reason, and completion also
carries evidence. Memory kind is `note`, `direct_statement`, `observation`,
`inference`, or `summary`; inference and summary carry their additional proof
fields. Pin is `pinned` or `unpinned`.

The provider receives an exact JSON Schema for every offered function. The
decoder independently validates required and known fields, identities,
revisions, variants, and bounds. Runtime validation remains authoritative after
provider schema acceptance.

Text parts from one response are combined into one reply. Its action position
is the position of the first text part; later text does not create another
reply. Native tool calls keep their response order. Proposal validation still
enforces at most one reply and one continuation and rejects duplicate mutation
of one current value. Empty output is a valid empty proposal.

A response ending at its output limit produces no proposal. Its bounded text
and native parts remain provider evidence, but no prefix becomes a reply or
state change.

## Observation and Continuation

The adapter records the bounded provider observation before proposal decoding.
The observation retains normalized termination and usage, native response
parts, and any opaque continuation artifact. Valid response parts remain
usable when an optional usage count is malformed.

Each frame has one logical turn identity. Provider continuation state may be
reused only while that identity remains the same. A turn change clears saved
turn state, prior response identifiers, and transport continuation.

Continuation is an optimization. The adapter uses it only when the new logical
request is proven to extend the recorded request in the form required by that
provider. Otherwise it sends the complete logical frame. Losing continuation
state may increase work, but it cannot lose agent state or change accepted
history.

## Transport and Credentials

Provider HTTP clients do not follow redirects. A provider POST carries bounded
context and authority headers; forwarding it to another endpoint would change
the selected trust boundary.

Mutable credentials are resolved at the last application-controlled boundary
before network I/O. Header names and values are checked before use. A 401 marks
the exact bearer used by that request. Credential recovery may prepare a later
Runtime-owned attempt, but it never resends the same model request inside the
transport adapter.

ChatGPT subscription providers use the selected Codex `auth.json` principal.
Galatea does not log in. The selected file has a single-writer contract while
Galatea runs because Codex does not share a Galatea-specific file lock. Parsed
authority-bearing fields must be unique. Unknown Codex extension fields are
preserved when a refreshed credential is written back.

A refresh may rotate the access and refresh tokens only for the same resolved
principal. Galatea writes the updated file through an owner-private temporary
file and atomic replacement. Once a refresh request may have rotated a token,
its bounded exchange and local write-back finish independently of cancellation
of the waiting model call. A refresh that changes principal is rejected.

ChatGPT may select HTTP after a WebSocket connection attempt fails, but only
before an inference frame is sent. Only an explicit upgrade-required response
marks WebSocket as unsupported for later calls. After a WebSocket send begins,
loss is ambiguous; the adapter neither falls back nor redispatches that attempt.
Stream progress deltas are not accepted a second time as semantic output. Only
complete semantic items and the terminal response settle the observation.

Runtime enforces the recorded model-attempt deadline even if an adapter ignores
cancellation. Reaching it records a lost call and stops waiting. It does not
prove that provider work stopped.

## Related Notes

- [Layout and Configuration](layout-and-config.md) defines provider settings.
- [State, Memory, and Context](memory.md) defines model-call persistence and recovery.
- [Tool Interface](tool-interface.md) defines configured external actions.
- [Security](../SECURITY.md) defines the trust and credential boundary.
