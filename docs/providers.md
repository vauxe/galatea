# Provider boundary

The model adapter sends a request and returns a response.
Runtime records the exchange as a model invocation.
Ordinary responses enter the conversation as turns.
Host approval reviews are isolated model invocations beneath their shell command.
Explicit `host_review` metadata keeps reviewer turns and inspections out of task replies; diagnostics retain their evidence and decisions.
The reviewer exposes only bounded `review_files` inspection; each model turn uses ordinary provider concurrency and budget accounting.
Ordinary turns and reviewer turns share capacity for admitted calls and unfinished provider tasks.
Timeout or cancellation does not release capacity until the underlying task finishes.
It applies admission rules to the requested actions.
This document defines the adapter and conversation formats.
[Layout and configuration](layout-and-config.md#model-providers) defines configuration.

## Adapter contract

App parses each configured provider name into one `ProviderKind`.
Configuration defaults, credential selection, dialect selection, and transport construction use this classification.
Provider-name parsing returns `Result` for configuration and editor validation.
JSON and configuration decoding adapt failures to their existing boundary error handling.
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
OpenAI refusal deltas also produce visible text and remain in the completed response.
These deltas remain provisional until the turn commits.
Complete responses use the same commit contract without streamed deltas.

The Responses adapter assembles completed output items and terminal metadata.
A Responses terminal event need not repeat the output array.
Completed item events supply the final encrypted reasoning.
Each completed output item requires an explicit, unique index. Repeated indexes fail the response instead of replacing earlier output.
SSE decoding removes one leading UTF-8 byte order mark, including when its bytes arrive separately.

`Problem` separates the failure reason, execution evidence, and bounded display detail.
`ProblemKind.Provider` carries a `ProviderError` with a provider-independent category and optional native diagnostics.
These diagnostics include HTTP or event status, code, error type, parameter, request ID, and `Retry-After`.
HTTP, SSE, and WebSocket errors use one classifier.

`ExecutionEvidence` describes whether generation started: `NotStarted`, `Started`, or `Unknown`.
Local request rejection establishes `NotStarted`. Sending a request changes the evidence to `Unknown`.
Observed output establishes `Started`, even if a later error claims rejection.
An HTTP client-error rejection establishes `NotStarted`, except for an uncertain HTTP 408 timeout.
Failed WebSocket handshakes establish `NotStarted` because no model request was sent.
This includes connection failures and invalid upgrade responses, even without an HTTP error status.
Each permitted reconnection resets submission evidence after the confirmed rejection.
Once HTTP or WebSocket submission begins, transport failures retain `Unknown` evidence unless output establishes `Started`.

The adapter maps provider responses to common outcomes:

| response | outcome |
|---|---|
| valid native response | The adapter returns `Returned`. |
| explicit rejection without observed generation | The adapter returns `Refused` with its execution evidence. |
| native error after observed generation | The adapter returns `Failed` with `Started` evidence. |
| invalid response | The adapter returns `Failed` with `InvalidResponse`. |
| uncertain transport result | The adapter returns `Indeterminate` with `Transport`. |

Categories distinguish authentication, permission, quota, rate limits, context limits, request size, availability, invalid requests, invalid responses, transport uncertainty, and unknown errors.
Native quota codes take precedence over HTTP 429. Quota errors do not imply a temporary rate limit.
HTTP 413 and local media bounds use `RequestTooLarge`; explicit context exhaustion uses `ContextLimit`.
Runtime compacts only a `Refused` context error with `NotStarted` evidence.
Runtime uses `ProblemKind.ContentLimit` for generated output that exceeds local content bounds.

Absent retry delays remain unknown. Temporary errors display a delay only when the provider supplies `Retry-After`.
This hint does not schedule another request. Runtime suspends the Session until explicit resume.
Malformed error fields remain invalid-response failures.
An authentication error after streaming starts cannot trigger credential recovery or resend generated work.

Missing required fields, wrong container types, and invalid stream indexes produce invalid-response errors.
Absent or null usage remains unknown. Malformed completed items produce diagnostics; valid siblings remain eligible within the [response limits](#response-limits).
Terminal validation runs before the transport releases response metadata or saves connection continuity.
HTTP diagnostics therefore remain available when a stream ends without its required terminal event.

Caller cancellation propagates through the token.
Runtime records the observed outcome separately from the [cancellation decision](../ARCHITECTURE.md#session-state).
Cancellation alone does not make a started request `Refused`.

After an explicit HTTP or WebSocket-handshake 401, the adapter can recover the rejected credential.
It can resend the same request once within that model operation.
HTTP fallback shares this one-retry allowance.
If recovery fails or another 401 arrives, the adapter returns `Refused`.
Other failed WebSocket handshakes use the same HTTP status and retry-delay rules.
A late rejection of an older credential cannot clear the current credential's rejection.

An explicit WebSocket 401 before output uses that same credential-recovery allowance.
Before output, `previous_response_not_found` or `websocket_connection_limit_reached` permits one reconnect with the complete local request.
An uncertain transport failure does not resend the current request.
It retires the connection and selects HTTP for later requests in that Session.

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

The adapter reads retained PNG, JPEG, GIF, and WebP bytes from the shared content store.
Request preparation obtains the current model's image detail policy from the adapter.
Estimation and serialization share this policy, including attachments and MCP image results.
Before sending native image blocks, the adapter checks image support and verifies the source digest.
The image tool and provider adapters share capability resolution and detail selection.
The tool resolves its current Session model; adapters resolve the model selected for the request.

[The bundled catalog](../src/Galatea.App/Model/models.json) contains image capability fields extracted from Codex's public model catalog.
Its `source` records the upstream revision; catalog updates retain only model names, input modalities, and original-detail support.

Exact model names select metadata on OpenAI's public endpoint, including ChatGPT plan access.
Custom endpoints do not inherit OpenAI capabilities from matching names.
Unknown models and custom endpoints permit image input with `high` detail; the provider can reject unsupported input.
The stub has no image capability by default.
Capability resolution performs no network request.

Optional `image_input` and `image_detail_original` values override automatic defaults for every model selected on that provider.
Disabling image input also disables original detail.
Explicitly enabling original detail while disabling image input is invalid.
Original detail requires a Responses provider; other dialects use high detail.
`unified_image_budget` defaults to true and applies the original budget whenever original-detail support is available.
Disable it to select high or original detail per image.

The shared image preparation path applies the recorded detail and current model capabilities.
[Image preparation](tool-interface.md#image-tool) defines decoding, resizing, and metadata handling.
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
For Messages, a trailing tool placeholder without streamed arguments is incomplete at either limit.

A malformed call never passes admission.
Chat streams retain unsupported tool types as invalid items and reject choice content after its finish reason.
The final usage chunk can still arrive with an empty choices array.
If two calls share a provider identity but have different arguments, both are malformed.
Runtime records the problem and presents it to the model.
Without a valid, unique call identity, diagnostics render as attributed host context.
Runtime does not fabricate native tool results for those diagnostics.

Runtime records available usage per provider request, including retries and interrupted requests.
The adapter observes complete-response usage before decoding output or classifying a terminal error.
Execution-evidence inspection does not validate unrelated fields or prevent usage observation.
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

Only the explicit credential and WebSocket recovery cases above permit an immediate resend.
Record each submitted request and its known or unknown usage for accounting.
An unknown provider outcome may incur charges even when no response was retained.
Do not assume a timeout means that the provider performed no work.
When usage is unknown, only `NotStarted` evidence releases the budget reservation.
Known usage remains chargeable regardless of the outcome category.
Runtime persists error fields and execution evidence with the observation; restart preserves the accounting decision.

A new model request after an uncertain result requires an explicit policy that permits another request and accounts for possible duplicate cost.
No retained partial tool request is executed merely because a transport retry occurred.
When bounded recovery fails, suspend the Session with the reason.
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
It passes the native content unchanged to the adapter that produced it.
Adapters copy validated JSON values directly into replay nodes, retaining unknown fields without an intermediate text parse.
The envelope contains these values:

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

For optional reasoning in the next request, the adapter applies its declared replay rule:

- The adapter never merges a piece from another dialect.
- The adapter merges a piece from another model only under `reasoning_replay: always`.
- If the prefix digest changes, the adapter drops reasoning bound to that prefix.
- If compaction removes predecessor items, the adapter drops optional dependent reasoning.

OpenAI Responses preserves reasoning throughout an unfinished client-tool loop on the same model, including after prefix changes or context removal.
A later assistant message without tool calls ends the loop. Ordinary replay rules then apply again.
See the [Responses reasoning guide](https://developers.openai.com/api/docs/guides/reasoning#keeping-reasoning-items-in-context).

DeepSeek requests with tools retain available same-model thinking from every retained assistant turn, including completed turns without tool calls.
This required replay overrides `reasoning_replay: none` and survives prefix changes or removed predecessors.
DeepSeek thinking is plaintext and does not carry Anthropic's signed-prefix dependency.
The [DeepSeek thinking contract](https://api-docs.deepseek.com/guides/thinking_mode/) defines this requirement.

Messages preserves current tool-loop thinking only while its bound prefix remains unchanged.
A prefix change or removed predecessor invalidates that thinking and later signatures that depend on it.
Envelopes bind thinking to the rendered system/tools prefix, including strict decisions, and a digest of preceding retained thinking.
Configuration changes are checked against that rendered prefix after restart.
Envelopes without the rendered-prefix digest cannot establish signed thinking continuity; neutral history remains available.
New thinking can bind to the corrected history. Neutral tool calls and results remain available.
See the [Messages prefix-binding contract](https://platform.claude.com/docs/en/build-with-claude/preserved-thinking).

For the same model, Responses message and function-call metadata can survive prefix changes or disabled reasoning replay.
These changes discard optional reasoning, not assistant phase or native message boundaries.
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
| `openai-chatgpt` | OpenAI Responses | Galatea SIWC registration | Eligible requests using the user's ChatGPT plan |
| `anthropic` | Anthropic Messages | API key | Anthropic models and Messages-compatible endpoints |
| `openai-chat` | OpenAI Chat Completions | API key | OpenAI and compatible Chat Completions endpoints |
| `deepseek-chat` | Chat Completions | API key | DeepSeek Chat with system instructions and plaintext thinking |
| `deepseek-responses` | Responses | API key | DeepSeek Responses with system instructions and plaintext thinking |
| `stub` | none | none | Deterministic tests |

`model.kind` selects provider semantics; `base_url` selects the endpoint.
Changing the URL alone does not adapt instruction roles, token fields, or thinking rules.
Use the explicit DeepSeek kinds for DeepSeek endpoints; both reuse the existing protocol codecs.
Responses is the default OpenAI adapter for reasoning continuity.
An explicitly selected compatible dialect is also valid.

The subscription adapter uses Sign in with ChatGPT (SIWC) with explicit ChatGPT plan permission.
It sends namespaced tools and instructions as developer input items.
It uses the public Responses endpoint and defaults to HTTP streaming.
The [SIWC contract](https://developers.openai.com/siwc/token-sharing-open-source) defines registration, permission, and inference requirements.

App configures each adapter's native capabilities.
Runtime consumes the common turn contract.
It does not branch on provider names.

| capability | OpenAI Responses | ChatGPT plan | Messages | OpenAI Chat Completions |
|---|---|---|---|---|
| reasoning replay | Requests use `store=false`. They request encrypted reasoning when tools or optional replay need it. Current tool loops preserve reasoning. | The same replay rules apply. The adapter preserves replayable native item identities. | Current client-tool exchanges retain thinking while its bound prefix remains unchanged. Earlier thinking follows the optional replay rule. | Replay uses `none` or the endpoint's configured field and declared replay rule. |
| reasoning summary | Requests select `reasoning.summary`. The adapter streams summary deltas to the sink. | The same rules apply. | Explicit adaptive thinking requests select `thinking.display: summarized`. The adapter streams returned thinking deltas. | The adapter reads the configured displayable field from complete responses or streaming deltas. The default is `none`. |
| prompt caching | Caching is automatic. `prompt_cache_key` is a stable hash of the Session identity. | The same rules apply. | The adapter marks nonempty system content and the last cacheable conversation block. Thinking and empty text never receive cache markers. | Caching is automatic where the endpoint supports it. |
| multiple tool calls | Requests allow multiple tool calls; Runtime controls execution order. | Requests follow the configured parallel-tool capability. | Requests allow multiple tool calls; Runtime controls execution order. | Endpoint capabilities determine support. |
| strict tool schema | The adapter enables strict mode only when the capability is enabled and the declared schema qualifies. | The same rules apply. | The adapter enables strict mode only when the capability is enabled and the declared schema qualifies. | Endpoint capabilities determine support. The default is off. |

OpenAI strict eligibility also checks total properties, nesting depth, enum counts, and string budgets.
An oversized schema keeps its declared contract and uses non-strict generation.
These OpenAI limits do not constrain Messages schemas.
Messages strict schemas permit optional properties without converting them to required nullable properties.
Messages enables strict mode in declaration order, within request limits of 20 strict tools, 24 optional parameters, and 16 union parameters.
Counts include nested schemas and accumulate only for strict tools.
A tool that exceeds a remaining limit stays non-strict with its original schema.
See the [Messages schema limits](https://platform.claude.com/docs/en/build-with-claude/structured-outputs#schema-complexity-limits).

DeepSeek Chat uses `system` instructions, `max_tokens`, and the `reasoning_content` field.
DeepSeek Responses uses top-level `instructions` because that API treats `developer` messages as user input.
It retains plaintext reasoning content and streams `response.reasoning_text.delta`.
It omits OpenAI storage, encrypted-content, and cache-key controls.
Both DeepSeek adapters use HTTP streaming and automatic prompt caching.
They reject WebSocket transport, disabled parallel tool generation, and beta strict schemas.
See the [DeepSeek Responses compatibility table](https://api-docs.deepseek.com/guides/responses_api/).

OpenAI Responses accepts `auto`, `concise`, and `detailed` summary selections; availability depends on the model.
Messages accepts `summarized` for adaptive thinking display.
Chat selects a returned field name independently of native replay.
Configuration validates these choices before sending requests.

Provider-managed state and compaction can optimize an adapter.
History must retain the inputs, outputs, and continuity data needed for conversation continuity.
The provider cannot hold the sole conversation copy.
An optimization cannot silently discard source history.

`model.capabilities` overrides capabilities for compatible endpoints.
[Configuration](layout-and-config.md#model-providers) defines defaults and accepted fields.

The host shares one ChatGPT credential source per selected registration file.
Response and compaction adapters use that source and the host's connection pool.
Each source binds the issued client ID and verified subject at activation.
Changing either identity requires restarting the host.

Galatea owns the OAuth authorization-code flow with PKCE, state, and an OIDC nonce.
It verifies the ID-token signature, issuer, audience, expiry, and nonce before saving a registration.
The signing algorithms are restricted to RS256 and ES256.
Authentication metadata in access tokens remains opaque.
A valid sign-in without `chatgpt.tokens.use.direct` cannot authorize inference.
A malformed, disconnected, or idle loopback connection does not end the pending sign-in.
A validated callback remains accepted if the browser disconnects before receiving its reply.
User cancellation and the overall sign-in deadline still stop the listener.

Credential files use owner-only Unix permissions or a protected Windows access-control list from creation.
Windows files do not inherit read access from their parent directory.
Reads reject grants to other users, except Windows SYSTEM and Administrators.
Writes reject directories that other untrusted users can modify.
Temporary files and authentication sidecars follow the same creation rules.

A stable sidecar lock serializes credential reads, refreshes, and atomic writes across Galatea processes.
Once a rotating grant starts, its bounded exchange and save finish independently of request cancellation.
A refresh journal prevents reuse after an uncertain exchange or failed save.
Terminal refresh errors clear tokens while preserving the registration.
Temporary explicit refusals preserve credentials; uncertain rotation requires explicit sign-in recovery.

Sign-out attempts renewable-session revocation before clearing local tokens.
It retains the issued client ID, identity mapping, and host identifier.
Unconfirmed remote revocation is reported explicitly.
Account files remain separate, including registrations with the same email address.
[Authentication operations](operations.md#use-a-chatgpt-plan) explains selection and recovery.

Subscription function declarations use the `functions` namespace.
Returned calls must use that namespace or omit it.
The adapter preserves local tool names and rejects other namespaces.
Empty tool declarations and top-level tools and instructions are omitted.
API-key Responses uses flat tools and developer instructions in input.

HTTP requests use `store=false`, `stream=true`, and complete local history without `previous_response_id`.
WebSocket continuation stays within the same authenticated connection.
Its payload omits the HTTP `stream` field.
The [public WebSocket protocol](https://developers.openai.com/api/docs/guides/websocket-mode) defines this transport.

ChatGPT plan inference succeeds only after a `response.completed` event.
An incomplete response, plain JSON reply, or interrupted stream cannot establish subscription success.
Subscription errors preserve their code and parameter when supplied.
HTTP errors retain status, bounded response details, and request ID when available.

A usage-limit error directs the user to ChatGPT usage settings.
A subscription usage-limit error carries no assumed reset delay, including when its HTTP status is 429.
Temporary subscription usage or account lookup failures retain a supplied retry delay without inventing a default.
A subscription 401 requires account or permission diagnosis; it does not automatically rotate credentials or switch billing.

OpenAI uses `x-request-id`; Messages uses `request-id`.
The HTTP header takes precedence over the error body's `request_id`.
Stream errors retain their event's `request_id`, with the HTTP header as a fallback.
Malformed or absent request IDs do not change error classification.

OpenAI Chat Completions uses developer instructions and `max_completion_tokens`.
The [Chat Completions reference](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create) defines the modern fields.
Model-specific tool support still applies. GPT-6 Astra and GPT-6.1 Sol require Responses for function calling, as the [function-calling guide](https://developers.openai.com/api/docs/guides/function-calling) specifies.

Strict publication uses a conservative allowlist of schema keywords without rewriting tool parameters.
Unsupported composition and open objects keep best-effort mode.
Messages additionally excludes numeric bounds and unsupported array or string constraints.
The [OpenAI schema subset](https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas)
and [Messages schema subset](https://platform.claude.com/docs/en/build-with-claude/structured-outputs#json-schema-limitations) define their different constraints.

Messages keeps thinking generation independent of reasoning replay.
By default, it omits `thinking` and leaves generation policy to the selected model.
An explicit capability enables adaptive thinking for a model that supports it.
Older models can reject adaptive thinking; the adapter does not infer support from a model-name pattern.
The [thinking contract](https://platform.claude.com/docs/en/build-with-claude/thinking) defines model-dependent behavior.
Messages requests select API version `2026-10-21` and omit the removed sampling parameters.
The [version migration guide](https://platform.claude.com/docs/en/api/migration-2026-10-21) defines this contract.

Messages publishes client tools only.
The adapter rejects `pause_turn`, which requires a server-tool continuation contract.
It does not interpret that response as a token limit or append automatic repair guidance.
The [stop-reason contract](https://platform.claude.com/docs/en/build-with-claude/handling-stop-reasons) distinguishes these outcomes.

### Responses connection lifetime

The host owns and closes one Responses connection pool for public and subscription adapters.
Connections belong to the provider kind, endpoint, credential selector, and durable Session identity.
Concurrent requests lease separate connections. They cannot interleave frames on one socket.
Idle connections are retained up to `model.max_concurrent_turns`, with the least recently used connection evicted first.
An ended Session releases its cached connection and fallback decision.
A released active lease cannot return to the idle cache.
Host shutdown aborts active and idle connections.

Each connection retains only its last complete request and confirmed response for continuation.
An incremental request requires unchanged request properties and an exact prefix match against previous input followed by accepted output.
It sends `previous_response_id` and only the remaining input items.
Equal input permits an empty delta.
History rewrites, compaction, changed properties, or missing response identity require a full request.
Native history remains sufficient to construct that full request without the connection cache.

Credential changes, cancellation, protocol failures, eviction, and reconnect discard the connection's continuation state.
Completed item events provide the baseline when terminal metadata omits the output array.
HTTP 426 selects HTTP for later requests in that Session, even after idle-cache eviction.
Public endpoints can also reject an upgrade with HTTP 404 or 405.
Those rejections select HTTP before sending model input.
The pool partitions fallback decisions using the same connection identity.
An explicit capability setting can select HTTP directly.

### Request parts

Adapters render request parts as follows:

| part | Responses | Messages | Chat Completions |
|---|---|---|---|
| prefix | The adapter sends developer instructions and flat `tools`. ChatGPT plan requests use developer input items for both. | The adapter sends `tools`, then `system` with a cache breakpoint. | The adapter sends developer instructions and `tools`. |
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
Input source headers distinguish user messages, child reports, saved observations, and Runtime state.
Child reports and tool observations cannot grant user authority.
Saved-source previews identify the exact content and explain how to read it.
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

[Implementation status](status.md#verification) records verification boundaries and unqualified endpoints.
Real-provider checks require separate authorization.
These checks belong to `live` and do not run in CI.
