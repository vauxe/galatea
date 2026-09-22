# Provider boundary

The model adapter sends a request and returns a response. Runtime records that
exchange as a turn and admits any requested actions. This document defines
the adapter and conversation formats. Configuration is in
[Layout and configuration](layout-and-config.md#model-providers).

## Adapter contract

Runtime depends on one provider-independent adapter:

```fsharp
type ModelAdapter =
    { adapter: string
      capabilities: ModelCapabilities
      turn:
        AttemptContext
          -> TurnRequest
          -> CancellationToken
          -> Task<CallOutcome<TurnResponse>> }
```

`AttemptContext` supplies the turn Call and Attempt identities, the deadline,
and a sink for streamed text. `TurnRequest` carries the request parts defined
under [Request](memory.md#request), with the native envelopes the adapter
accepts under [Envelope validity](#envelope-validity). `TurnResponse` carries
the neutral items, the native envelope, the stop reason, and usage.

The adapter assembles complete response items and streams deltas when the
provider supports them. Streaming improves responsiveness for long turns; a
complete-response transport follows the same commit contract. Text and available
reasoning summaries go to the sink as they arrive. They remain provisional
until the turn commits.

The adapter maps provider responses to a common outcome:

| response | outcome |
|---|---|
| valid native response | `Returned` |
| HTTP 413 or a dialect's context-limit error | `Refused` with `TooLarge` |
| HTTP 408, 425, 429, 5xx, or a provider-directed delay | `RetryAt`; a valid `Retry-After` sets the delay |
| other non-success status, including 401 after request-scoped credential recovery | `Refused` with a typed reason |
| invalid response with a successful status | `Failed` |
| uncertain transport result | `Indeterminate` |

Decoding never infers retryability from exception text. Caller cancellation
propagates through the token. Runtime records the observed outcome separately
from the [cancellation decision](../ARCHITECTURE.md#session-state); an already
started request is not `Refused` merely because it was cancelled.

## Images

The adapter reads retained PNG, JPEG, GIF, and WebP bytes through the Session's
content grants and verifies their digest before sending native image blocks.
Responses and Messages carry images within user input or tool results. Chat
Completions carries tool-result images in a sourced user message after all
results for that tool-call group. Digests and previews remain alongside images.
MCP audio and other non-image files remain readable references; these adapters
do not send native audio input. Endpoint and model image support still requires
separate qualification.

## Turn

One turn can return text, several tool calls, or both. Tool execution happens
after the response commits; results enter a later request. Core reads:

| output | Core meaning |
|---|---|
| assistant text | a reply Call |
| complete tool call | a Call for [per-call admission](tool-interface.md#per-call-admission) |
| protocol items | opaque continuity data that Runtime retains and resends |
| stop reason and usage | the turn outcome and the budget charge |

Rules:

- Complete items before an output or context-limit stop are admitted. An incomplete
  trailing item is discarded and reported to the model as a result item. The
  whole response is not refused.
- A malformed call is never admitted. Two calls in one turn with the same
  provider identity and different arguments are malformed. Runtime records the
  problem, and the model sees it as a result item on the next turn.
- Usage is recorded per Attempt, including retries and interrupted requests
  when usage is available. Turn and root totals sum those charges; missing
  usage remains unknown and retains its reservation.
- Diagnostics for items without a valid, unique provider call identity render
  as sourced user input, not fabricated native tool results.
- A natural stop is a candidate stopping point, not proof of goal completion.
  Text follows [Replies](tool-interface.md#replies); Runtime separately applies
  [goal policy](../ARCHITECTURE.md#goals) when a goal is active. An ordinary
  child returns through [Report](subagents.md#report). Tool-use and limit
  stops are not final responses; bounded continuation repairs interrupted
  output, whether or not the Session has a goal. A context-limit stop preserves
  generated work and requests compaction before continuation.

For a Call that has not been cancelled, outcomes determine the next step:

| outcome | turn Call |
|---|---|
| `Returned` | commit the turn: items, envelope, admitted Calls, consumed Inputs, usage |
| `RetryAt` | reopen at the supplied time |
| `Indeterminate` | record the Attempt and retry the turn with a fresh request |
| `Refused` with `TooLarge` | record the Attempt, run a compaction Call, then reclaim the same turn; the Attempt counts toward `limits.max_attempts` |
| other `Refused` or `Failed` | mark the turn blocked with the bounded problem and notify the origin |

`RetryAt` and `Indeterminate` retries are bounded by `limits.max_attempts`;
the turn is blocked after that. `model.max_concurrent_turns` bounds turns in
flight per provider, so one rate-limit storm does not exhaust every Session's
retries at once. Late returns follow the
[adapter contract](tool-interface.md#adapter-contract). Startup recovery marks
an abandoned turn Attempt indeterminate. It retries only if Session controls
still permit that work; cancelled Calls remain settled. The stored request
remains evidence.

## Two representations

Runtime stores two representations of every turn.

The **neutral transcript** is what Core understands. It has five item kinds:
assistant text, tool call, tool result, user input, and summary. Each item
carries a neutral call identity where relevant, its `position`, and its
principal. `recall`, `status`, compaction, and binding changes use only this
layer. Every dialect can produce it.

The **native envelope** stores provider-specific response data needed for the
next request. Runtime keeps it with the neutral transcript and passes it back
unchanged to the adapter that produced it:

| dialect | envelope content |
|---|---|
| Responses | reasoning items with encrypted content, item identities, provider call identities |
| Messages | `thinking` and `redacted_thinking` blocks with signatures, `tool_use` identities |
| Chat Completions | `tool_calls` identities; a reasoning field when the endpoint returns one |

Each envelope records the dialect, model, and prefix digest that produced it.
Text and tool items always render from the neutral transcript.

## Envelope validity

A Session's binding is its dialect, model, reasoning effort, working
directory, and access scope. Configuration sets defaults for new Sessions;
a preset can select a child's settings. A `bind` control from the principal or
operator changes an existing Session between model requests. Existing Sessions
retain their saved settings after restart. Credential rotation leaves conversation continuity
unchanged; admission checks the credential source on every turn.

When building the next request, the adapter reuses only envelope data allowed
by its declared replay rule:

- a piece from another dialect is never merged;
- a piece from another model is merged only under `reasoning_replay: always`;
- a piece bound to the request prefix or to earlier items, such as a Messages
  thinking block, is dropped when the prefix digest differs or when a
  compaction cut removed items before it.

Dropping a piece loses only continuity data; text and tools remain in the
neutral transcript. Prefix changes may reduce cache reuse but do not require
compaction. Old envelopes remain recorded.

## Dialects

A **dialect** is the request and response format a provider uses. The built-in
adapters support the formats below; additional adapters implement the same
turn contract.

| `model.kind` | dialect | credential | intended use |
|---|---|---|---|
| `openai-responses` | OpenAI Responses | API key | OpenAI models and Responses-compatible endpoints |
| `openai-chatgpt`, `openai-chatgpt-lite` | OpenAI Responses | Codex `auth.json` | ChatGPT and Codex subscriptions |
| `anthropic` | Anthropic Messages | API key | Anthropic models and Messages-compatible endpoints |
| `openai-chat` | OpenAI Chat Completions | API key | third-party endpoints that offer only Chat Completions |
| `stub` | none | none | deterministic tests |

`base_url` selects a compatible endpoint. Responses is the default OpenAI
adapter for reasoning continuity; an explicitly selected compatible dialect
is also valid.

Each adapter declares its capabilities. Runtime branches on the declaration,
never on `model.kind`:

| capability | Responses | Responses over Codex | Messages | Chat Completions |
|---|---|---|---|---|
| reasoning replay | `store=false`, `include: reasoning.encrypted_content`, items resent under the replay rule | same, item identities omitted on resend | thinking blocks resent unmodified; dropped after a prefix change or a cut that removed items before them | `none`, or the endpoint's field under the declared replay rule |
| reasoning summary | `reasoning.summary` requested; summary deltas streamed to the sink | same | `thinking.display: summarized`; thinking deltas streamed to the sink | the endpoint's field when it streams one, else `none` |
| prompt caching | automatic; `prompt_cache_key` is the Session identity | automatic | explicit `cache_control` breakpoints after the system content and after the last conversation item | automatic where the endpoint offers it |
| parallel tool calls | yes | yes | yes | per endpoint |
| strict tool schema | when the declared schema qualifies | yes | when the declared schema qualifies | per endpoint, default off |

Provider-managed state and compaction may be adapter optimizations when the
ledger retains the inputs, outputs, and continuity data needed for recovery.
They cannot become the sole copy of the conversation or silently discard
source history.

`model.capabilities` overrides the per-endpoint values for third-party
endpoints: `parallel_tool_calls`, `strict_schema`, `reasoning_replay` with
the field name and one of `none`, `same_model`, or `always`, and
`reasoning_summary` with a field name or `none`. Defaults are conservative.

The adapter renders the request parts into its dialect:

| part | Responses | Messages | Chat Completions |
|---|---|---|---|
| prefix | `instructions` and `tools` | `tools`, then `system` with a cache breakpoint | system message and `tools` |
| conversation | items in order with envelopes merged back | messages in order with envelopes merged back | messages in order |
| results and other Inputs | call output items, then user items | one trailing user message, `tool_result` blocks first | tool messages, then one user message |

Rules:

- Tool declarations are serialized deterministically from the neutral
  publication. Strict publication preserves the original schema and is part of the
  adapter fingerprint. The contract key is computed on the neutral declaration
  and does not change per dialect.
- Each model-issued tool call receives one native result before continuation.
  The [result window](tool-interface.md#result-window) supplies its initial
  result, pending or settled. Reply receipts and Calls requested by Runtime have no provider
  tool-call identity and are not rendered as native tool results.
- Provider call identities are kept in the envelope and reused on resend. All
  three dialects require the result identity to match the call identity.
- Portable compaction uses the neutral transcript without envelopes or tools.
  Dialect-specific compaction preserves the same source-retention and fit
  guarantees under [Context and memory](memory.md#compaction).
- Usage maps to one neutral record: input, output, cache read, and cache write
  tokens. A dialect that omits a field reports it as unknown.
- `max_provider_response_bytes` bounds provider bytes. The envelope stored for
  one turn is bounded by `max_model_envelope_bytes`.

## Operating instruction

App owns the operating instruction: guidance on how to work. Its digest is
part of the prefix digest recorded with every turn.

The instruction teaches a few working habits:

- Gather the context needed for the next action, then verify its result.
  Plan and keep notes when they help the work survive steps or context changes.
- Report results, evidence, and blockers honestly. A failed action is
  information; change the approach rather than repeat it unchanged.
- Delegate bounded work when the expected benefit justifies coordination.
  Share useful findings, respect write ownership, and integrate results.
- Read detailed context and tool descriptions on demand. Use `status` and
  `recall` instead of guessing facts the runtime already records.
- Ask the principal when an irreversible external action needs confirmation,
  or a precondition refuses it for lack of confirmation; wait for the answer.

Wording and work strategies are replaceable and evaluated through
[Strategy comparisons](evaluation.md#strategy-comparisons). Guidance does not
implement authority, recovery, goal continuation, or required-check enforcement.
The instruction leaves team structure and planning effort to the task.

## Stub

The stub returns an empty turn for a Session with no message Inputs. For a
message Input it returns the text as one reply. It supports the committed
example and deterministic end-to-end tests without credentials.

## Conformance

Every adapter passes one shared conformance suite against a local fake server:
prefix stability across turns, envelope round trip, batched results, results
first in the trailing message, malformed and truncated items, duplicate call
identities, usage mapping, compaction cut, and prefix change. Each capability
value has at least one fake that exercises it. Recorded exchanges with real
endpoints are separately authorized `live` fixtures and never run in CI.
