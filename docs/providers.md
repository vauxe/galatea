# Provider boundary

The model adapter sends a request and returns a response.
Runtime records the exchange as a turn.
It applies admission rules to the requested actions.
This document defines the adapter and conversation formats.
[Layout and configuration](layout-and-config.md#model-providers) defines configuration.

## Adapter contract

App parses each configured provider name into one `ProviderKind`.
Configuration defaults, credential selection, dialect selection, and transport construction use this classification.
If a name is unknown, configuration loading fails.
The provider kind remains in App.

Runtime receives a provider-independent model operation.
Its input contains request parts, a request identity, a deadline, cancellation, and bounded stream and usage sinks.
Its output contains neutral items, optional native continuity data, stop reason, observed usage, and a typed failure when applicable.
A provider request is not a tool invocation or a generic durable Call.

`TurnRequest` carries the parts defined under [Request](memory.md#request).
Native envelopes satisfy [Envelope validity](#envelope-validity).
`TurnResponse` carries neutral items, visible reasoning when available, the native envelope, stop reason, and usage.

The adapter assembles complete response items.
During streaming, it sends text and displayable reasoning deltas to the sink as they arrive.
These deltas remain provisional until the turn commits.
Complete responses use the same commit contract without streamed deltas.

The Responses adapter assembles completed output items and terminal metadata.
A Codex terminal event need not repeat the output array.
Completed item events supply the final encrypted reasoning.

The adapter maps provider responses to common outcomes:

| response | outcome |
|---|---|
| valid native response | The adapter returns `Returned`. |
| HTTP 413 or a dialect's context-limit error | The adapter returns `Refused` with `TooLarge`. |
| HTTP 408, 425, 429, 5xx, or a provider-directed delay | The adapter returns `Refused`. Its diagnostic includes the suggested `Retry-After` delay. |
| other non-success status | The adapter returns `Refused` with a typed reason. This includes 401 after request-scoped credential recovery. |
| invalid response with a successful status | The adapter returns `Failed`. |
| uncertain transport result | The adapter reports an unknown outcome. |

Stream error events use the same classification.
The adapter reads their explicit native error type, code, or status.
Without an HTTP retry header, temporary overload, rate-limit, and server errors report a default delay suggestion.
This suggestion does not schedule another request. Runtime suspends the Session until explicit resume.
Decoding does not infer retryability from exception text.

Missing required fields, wrong container types, and invalid stream indexes produce invalid-response errors.
Absent or null usage remains unknown. Malformed completed items produce diagnostics; valid siblings remain eligible within the [response limits](#response-limits).

Caller cancellation propagates through the token.
Runtime records the observed outcome separately from the [cancellation decision](../ARCHITECTURE.md#session-state).
Cancellation alone does not make a started request `Refused`.

After an explicit HTTP or WebSocket-handshake 401, the adapter can recover the rejected credential.
It can resend the same request once within that model operation.
HTTP fallback shares this one-retry allowance.
If recovery fails or another 401 arrives, the adapter returns `Refused`.
Other failed WebSocket handshakes use the same HTTP status and retry-delay rules.
A late rejection of an older credential cannot clear the current credential's rejection.

## Visible reasoning

The adapter separates displayable provider reasoning from opaque replay data.
It returns the completed summary with the response.
If the provider supplies only deltas, the adapter assembles deltas from that model request.
Encrypted content, signatures, and redacted blocks never become display text.

Malformed reasoning metadata in completed items produces an item diagnostic.
The adapter preserves valid text and tool calls from that response.
Malformed stream events follow the invalid-response rules above.

Runtime retains visible reasoning with the committed model response.
The existing content bounds and retention rules apply.
This metadata is not an extra reply or success evidence.
A failed or cancelled stream alone does not establish a confirmed summary.

Compaction or model changes can exclude native data from the next request.
They do not delete retained history.
Clients retrieve visible summaries through authorized history queries.
They do not decode native envelopes for display.
An absent provider summary differs from summary detail removed by retention.

## Images

The adapter reads retained PNG, JPEG, GIF, and WebP bytes through the Session's content grants.
Before sending native image blocks, the adapter verifies the digest.
Responses and Messages carry images within user input or tool results.

Chat Completions carries tool-result images in a sourced user message.
That message follows all results for the tool-call group.
Digests and previews remain alongside images.

MCP audio and other non-image files remain readable references.
These adapters do not send native audio input.
Endpoint and model image support requires separate qualification.

## Turn

One turn can return text, several tool calls, or both.
Tools execute after the response commits.
Their results enter a later request.
Runtime assigns the following meanings:

| output | meaning |
|---|---|
| assistant text | Runtime publishes committed root text or admits child delivery. |
| complete tool call | Runtime applies [invocation admission](tool-interface.md#invocation-lifecycle). |
| protocol items | Runtime retains opaque continuity data for adapter replay. |
| stop reason and usage | Runtime records the turn outcome and budget charge. |

Before an output or context-limit stop, complete items remain eligible for admission.
The adapter discards an incomplete trailing item.
Runtime reports that problem on the next turn.
It does not refuse the entire response.

A malformed call never passes admission.
If two calls share a provider identity but have different arguments, both are malformed.
Runtime records the problem and presents it to the model.
Without a valid, unique call identity, diagnostics render as attributed host context.
Runtime does not fabricate native tool results for those diagnostics.

Runtime records available usage per provider request, including retries and interrupted requests.
It merges observed usage with final response usage.
If a `Returned` response has a valid merged input/output total, Runtime settles that charge.
A confirmed rejection before billable execution releases its reservation when no usage was reported.
A later refusal cannot erase reported usage or its existing reservation.
Partially reported input or output tokens also raise the charge when they exceed the reservation.

Otherwise, unknown usage remains charged conservatively.
Other outcomes or incomplete usage retain the existing charge.
Observed usage can already have increased that charge.

Root budgets sum these charges under [Budgets and limits](../ARCHITECTURE.md#budgets-and-limits).
A Responses `content_filter` stop preserves complete output and reported usage.
It counts as a natural stop, not an output-limit continuation.

A natural stop is a candidate stopping point, not proof of goal completion.
Text follows [Replies](tool-interface.md#replies).
For an active goal, Runtime separately applies [goal policy](../ARCHITECTURE.md#goals).
An ordinary child follows [Report](subagents.md#report).

Tool-use and limit stops are not final responses.
Bounded continuation repairs interrupted output, with or without a goal.
A context-limit stop preserves generated work.
Runtime requests compaction before continuation.

### Failure and retry

Commit complete valid output before executing its tools.
Record a context-size rejection and compact before a smaller request.
On other failures, report the typed reason and preserve observed usage.
An incomplete response cannot authorize execution from its partial arguments.

The adapter may retry an explicit transient rejection under its bounded transport policy.
Record each submitted request and its known or unknown usage for accounting.
An unknown provider outcome may incur charges even when no response was retained.
Do not assume a timeout means that the provider performed no work.

A new model request after an uncertain result requires an explicit policy that permits another request and accounts for possible duplicate cost.
No retained partial tool request is executed merely because a transport retry occurred.
When the retry bound is reached, suspend the Session with the reason.
Provider-wide capacity bounds limit simultaneous requests across Sessions.

On restart, an unfinished provider request remains an unknown observation.
Suspend the affected Session until explicit resume.
Resume prepares current context and never replays its uncommitted tools.
Late responses follow the [run cancellation boundary](../ARCHITECTURE.md#session-state).

Each model request references its included conversation position and applicable Goal revision for decision admission.
A model change affects the next request and its native replay eligibility.
Adapter installation fingerprints are not a universal scheduling or recovery contract.

## Two representations

Runtime can retain two representations of a turn.
The **neutral transcript** contains the items that Runtime understands.
It has four item kinds: sourced input, assistant text, tool call, and tool result.

Inputs include user messages, summaries, and runtime notices.
Each Input retains its source.
Tool calls and results retain the provider's call identity.
Runtime stores history positions in the underlying records.
Compaction and cross-dialect replay use this representation.
Every dialect can produce it.

The **native envelope** stores provider-specific data needed for the next request.
Runtime retains it alongside the neutral transcript when available.
It passes the native content unchanged to the adapter that produced it:

| dialect | envelope content |
|---|---|
| Responses | The envelope contains original message, function-call, and reasoning items. These include assistant phase, content parts, identities, and encrypted content. |
| Messages | The envelope contains `thinking` and `redacted_thinking` blocks with signatures. The neutral transcript retains `tool_use` identities. |
| Chat Completions | The envelope contains the configured reasoning field and its value, when available. The neutral transcript retains `tool_calls` identities. |

Each envelope records its dialect, model, prefix digest, and neutral item span.
`startIndex` and `itemCount` define that span.
The envelope also records reported output-token usage.
When replay uses the same model, Runtime counts this measurement once in its estimate.
It does not count both native and neutral representations as separate responses.
If usage is unknown, Runtime uses a conservative content estimate.

When compaction retains a complete envelope span, Runtime adjusts its index.
It also records whether compaction removed earlier items.
The native content remains unchanged.
This provenance distinguishes intact history from a retained tail.

Runtime uses neutral items to admit actions.
For a valid Responses envelope, original items replace their neutral spans.
The adapter does not append duplicate messages or calls.
If admission removes malformed or duplicate items, the adapter discards that response's envelope.
Its positions no longer match the neutral transcript.

If an envelope exceeds its size limit, valid text, calls, and usage remain available.
The adapter reports the continuity omission to the model.
Without a valid envelope, the adapter renders the neutral transcript.

## Envelope validity

A Session binding selects the dialect, model, and reasoning effort.
It also specifies the working directory, tool grants, and file access scope.
Configuration supplies defaults for new Sessions.
A preset can select a child's settings.
Between model requests, the user can change a Session through `bind`.
Existing Sessions retain their saved settings after restart.

Credential rotation preserves conversation continuity.
Each request authorizes through its configured credential source.

For the next request, the adapter reuses only data permitted by its declared replay rule:

- The adapter never merges a piece from another dialect.
- The adapter merges a piece from another model only under `reasoning_replay: always`.
- If the prefix digest changes, the adapter drops reasoning bound to that prefix.
- If compaction removes predecessor items, the adapter drops dependent reasoning, such as Messages thinking blocks.

For the same model, Responses message and function-call metadata can survive prefix changes or disabled reasoning replay.
These changes discard reasoning, not assistant phase or native message boundaries.
The same separation applies to safe metadata in retained compaction spans.

Discarding a piece removes continuity data from the next request.
Its text and tool items remain in the neutral transcript.
Prefix changes can reduce cache reuse without requiring compaction.
Old envelopes remain recorded.

## Dialects

A **dialect** is a provider's request and response format.
Built-in adapters support the following formats.
Additional adapters implement the same turn contract.

| `model.kind` | dialect | credential | intended use |
|---|---|---|---|
| `openai-responses` | OpenAI Responses | API key | OpenAI models and Responses-compatible endpoints |
| `openai-chatgpt`, `openai-chatgpt-lite` | OpenAI Responses | Codex `auth.json` | ChatGPT and Codex subscriptions |
| `anthropic` | Anthropic Messages | API key | Anthropic models and Messages-compatible endpoints |
| `openai-chat` | OpenAI Chat Completions | API key | Third-party endpoints that offer only Chat Completions |
| `stub` | none | none | Deterministic tests |

`base_url` selects a compatible endpoint.
Responses is the default OpenAI adapter for reasoning continuity.
An explicitly selected compatible dialect is also valid.

App configures each adapter's native capabilities.
Runtime consumes the common turn contract.
It does not branch on provider names.

| capability | Responses | Responses over Codex | Messages | Chat Completions |
|---|---|---|---|---|
| reasoning replay | Requests set `store=false` and `include: reasoning.encrypted_content`. The adapter resends items under the replay rule. | The same rules apply. The adapter omits unprefixed item identities on resend. Lite requests reasoning across all turns. | The adapter resends thinking blocks unchanged. It drops them after a prefix change or removal of predecessor items. | Replay uses `none` or the endpoint's configured field and declared replay rule. |
| reasoning summary | Requests select `reasoning.summary`. The adapter streams summary deltas to the sink. | The same rules apply. | Requests select `thinking.display: summarized`. The adapter streams thinking deltas to the sink. | The adapter reads the configured displayable field from complete responses or streaming deltas. The default is `none`. |
| prompt caching | Caching is automatic. `prompt_cache_key` is a stable hash of the Session identity. | The same rules apply. | The adapter sets explicit `cache_control` after system content and the last conversation item. | Caching is automatic where the endpoint supports it. |
| multiple tool calls | Requests allow multiple tool calls; Runtime controls execution order. | Ordinary Responses allows multiple calls. Lite disables this option. | Requests allow multiple tool calls; Runtime controls execution order. | Endpoint capabilities determine support. |
| strict tool schema | The adapter enables strict mode only when the capability is enabled and the declared schema qualifies. | The same rules apply. | The adapter enables strict mode only when the capability is enabled and the declared schema qualifies. | Endpoint capabilities determine support. The default is off. |

Provider-managed state and compaction can optimize an adapter.
History must retain the inputs, outputs, and continuity data needed for conversation continuity.
The provider cannot hold the sole conversation copy.
An optimization cannot silently discard source history.

`model.capabilities` overrides capabilities for compatible endpoints.
[Configuration](layout-and-config.md#model-providers) defines defaults and accepted fields.

The host shares one Codex credential source per selected authentication file.
Response and compaction adapters use that source.
Refresh changes the shared credential without changing the Session identity.

Codex requests use the durable Session identity in `session-id` and `thread-id` headers.
They also use it in WebSocket metadata.
Responses Lite includes its WebSocket marker.
Lite puts tool declarations and instructions in developer input items with stable identities.
It does not use top-level tools and instructions for those values.

Adapters render request parts as follows:

| part | Responses | Messages | Chat Completions |
|---|---|---|---|
| prefix | The adapter sends `instructions` and `tools`. Lite uses developer input items. | The adapter sends `tools`, then `system` with a cache breakpoint. | The adapter sends a system message and `tools`. |
| conversation | The adapter sends ordered items with valid envelopes merged back. | The adapter sends ordered messages with valid envelopes merged back. | The adapter sends ordered messages. |
| results and other Inputs | The adapter sends call output items, then user items. | The adapter sends one trailing user message with `tool_result` blocks first. | The adapter sends tool messages, then one user message. |

Adapters serialize tool declarations deterministically from the neutral publication.
Strict publication preserves the original schema.
Captured declarations identify the tool catalog used by that request.
A dialect adaptation does not change the tool's authority or argument meaning.

Before continuation, each model-issued tool call receives one native result.
The [tool adapter](tool-interface.md#long-operations) supplies an observed result or an explicit operation handle.
Local message receipts and host notices are not model-issued tools.
Adapters do not render them as native tool results.

The neutral transcript retains provider call identities for resend.
Responses envelopes also retain those identities in native items.
All three dialects require each result identity to match its call identity.

Portable compaction uses the neutral transcript without envelopes or tools.
Dialect-specific compaction must preserve the same source-retention and fit guarantees.
[Compaction](memory.md#compaction) defines those guarantees.

Usage maps to input, output, cache read, and cache write tokens.
If a dialect omits a field, the adapter reports it as unknown.

## Response limits

`max_provider_response_bytes` bounds provider bytes.
`max_model_envelope_bytes` bounds each turn's retained envelope.

Before admission, Runtime applies content limits to the complete neutral response.
The item count and total content part count each obey the part limit.
Text, tool arguments, diagnostics, and visible reasoning share the inline-byte limit.
References and their previews share their respective byte limits.
Tool names and provider identities each remain limited to 256 characters.
[Limits](layout-and-config.md#limits) gives the application values.

If a response exceeds these bounds, Runtime records a bounded failure and its reported usage.
It does not retain that response payload, admit tools, consume selected inputs, or append context.
The current Session pauses until explicit resume; a cancelled response cannot pause newer work.
Output overflow does not request input compaction.
Compaction responses use the same checks and preserve the previous context on failure.

## Operating instruction

App owns the [operating instruction](../src/Galatea.App/Instructions.md).
It directs the model to use tools for actions and observations.
It requires honest reports of results and uncertainty.
It directs the model to consult retained history and handle concurrent work and new guidance.
Plans and notes are optional.

Persona instructions can shape the model's voice.
They cannot change claims about actual capabilities or results.
The instruction's digest contributes to the prefix digest recorded with each turn.

[Strategy comparisons](evaluation.md#strategy-comparisons) evaluates replacement wording and work strategies.
Guidance does not implement authority, recovery, goal continuation, or task correctness.
The task determines team structure and planning effort.

## Stub

If the last conversation item is a user Input, the stub returns its original content as one reply.
Otherwise, it returns an empty turn.
It selects no tools.
It needs no credentials.

## Conformance

Native adapter conformance tests use local fake servers.
They cover prefix and envelope continuity, result ordering and pairing, malformed or truncated items, usage, compaction, and capability overrides.
They also cover complete and streamed visible reasoning, interrupted streams, and exclusion of opaque data from display text.
The stub uses deterministic tests.

[Implementation status](status.md) records verification results and unqualified endpoints.
Real-provider checks require separate authorization.
These checks belong to `live` and do not run in CI.
