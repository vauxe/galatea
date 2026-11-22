# Providers

A model adapter turns one model request into one assistant turn and streams text as it arrives.
`ProviderScope` creates adapters for the configured provider. Each Session's settings select the model and reasoning effort.
[Configuration](configuration.md#model-providers) defines the model fields; [Agent core](agent.md#loop) defines how the host uses turns and failures.

## Adapter contract

```fsharp
type ModelAdapter =
    { stream: ModelRequest -> (Delta -> unit) -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>> }
```

A `ModelRequest` holds the Session settings, the instruction prefix, the offered tool specs, and the active path of messages.
An `AssistantTurn` holds the model name, text parts, tool calls, visible reasoning, opaque replay data (`native`), usage, and a stop reason.

| field | contract |
|---|---|
| calls | Each call has a provider identity, a tool name, and arguments that are one JSON object; an empty argument string means no arguments. A repeated identity in one turn, invalid JSON, or a truncated trailing call is not accepted. |
| reasoning | Display text from reasoning summaries, `thinking` blocks, or DeepSeek `reasoning_content`. It never contains opaque replay data. |
| native | The producing provider kind and model plus dialect data: Responses output items, Messages content blocks (including signed `thinking` and `redacted_thinking`), or DeepSeek Chat reasoning. It is replayed only to the same provider kind and model; data this build cannot read is ignored. |
| usage | `input` counts every input token, including cached ones; `cacheRead` and `cacheWrite` are subsets of it; `output` counts generated tokens. Unreported fields are zero. |
| stop | `Natural`, `ToolUse`, `OutputLimit`, `ContextLimit`, or `Other` with the provider's raw value. |

### Failures

A `ProviderError` has a kind, a bounded message, whether generation may have started, and an optional retry delay from the provider.
Generation counts as started once the stream shows output; transport failures after submission count as started unless the provider confirms a rejection.

| kind | classification |
|---|---|
| `ContextLimit` | `context_length_exceeded`, "prompt is too long", HTTP 413, or `request_too_large`. Never started, so the host compacts once and retries. |
| `Authentication` | HTTP 401 or 403, authentication or permission errors, and rejected ChatGPT grants. |
| `RateLimit` | HTTP 429, `rate_limit_error`, `rate_limit_exceeded`, or `slow_down`. |
| `Unavailable` | HTTP 408, 425, or 5xx, overload and server errors, and temporarily unavailable subscription services. |
| `InvalidRequest` | Other 4xx responses and invalid requests. |
| `Other` | Quota and billing exhaustion (waiting does not restore credit) and anything unclassified. |

The host retries only `RateLimit` and `Unavailable` failures that did not start.
OpenAI request IDs come from `x-request-id` and Messages IDs from `request-id`, falling back to the error body; they appear in the message for diagnosis.
A ChatGPT usage-limit error points to ChatGPT usage settings and assumes no reset delay.

### Images

An `Image` part refers to a Session file. The adapter reads each image the request presents once and sends native image blocks when the model accepts images.
The bundled catalog decides image support and original detail for OpenAI models on the default endpoint; other endpoints assume support except the stub.
An unreadable image becomes a short note in the request instead of failing it.

## Dialects

A **dialect** is a provider's request and response format.
Built-in adapters support the following formats.
Additional adapters implement the same `ModelAdapter` contract.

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
It uses HTTP streaming on the public Responses endpoint.
The [SIWC contract](https://developers.openai.com/siwc/token-sharing-open-source) defines registration, permission, and inference requirements.

App configures each adapter's native capabilities. The core consumes only `AssistantTurn` and `ProviderError` and does not branch on provider names.

| capability | OpenAI Responses | ChatGPT plan | Messages | OpenAI Chat Completions |
|---|---|---|---|---|
| reasoning replay | Requests use `store=false` and request encrypted reasoning for same-model replay. Current tool loops preserve reasoning. | The same replay rules apply. The adapter preserves replayable native item identities. | Current client-tool exchanges retain thinking while its bound prefix remains unchanged. Earlier thinking uses same-model replay. | No replay data is kept, except DeepSeek Chat `reasoning_content`. |
| reasoning summary | Requests select `reasoning.summary: "auto"`. The adapter streams summary deltas to the sink. | The same rules apply. | The adapter streams and retains returned `thinking` text as visible reasoning. | None (`deepseek-chat` streams and retains `reasoning_content`). |
| prompt caching | Caching is automatic. `prompt_cache_key` is a stable hash of the Session identity. | The same rules apply. | The adapter marks nonempty system content and the last cacheable conversation block. Thinking and empty text never receive cache markers. | Caching is automatic where the endpoint supports it. |
| multiple tool calls | Requests send `parallel_tool_calls: true`; the host runs the calls as tasks. | The same rules apply. | Requests allow multiple tool calls. | Requests send `parallel_tool_calls: false` when tools exist. |
| strict tool schema | The adapter enables strict mode when the declared schema qualifies. | The same rules apply. | The adapter enables strict mode when the declared schema qualifies. | Off (best-effort schemas). |

OpenAI strict eligibility also checks total properties, nesting depth, enum counts, and string budgets.
An oversized schema keeps its declared contract and uses non-strict generation.
These OpenAI limits do not constrain Messages schemas.
Messages strict schemas permit optional properties without converting them to required nullable properties.
Messages enables strict mode in declaration order, within request limits of 20 strict tools, 24 optional parameters, and 16 union parameters.
Counts include nested schemas and accumulate only for strict tools.
A tool that exceeds a remaining limit stays non-strict with its original schema.
See the [Messages schema limits](https://platform.claude.com/docs/en/build-with-claude/structured-outputs#schema-complexity-limits).

DeepSeek Chat uses `system` instructions, `max_tokens`, and the `reasoning_content` field.
With thinking enabled, assistant history with tool calls always includes `reasoning_content`.
Replay uses matching native reasoning when available, then the turn's visible reasoning, then an empty string.
DeepSeek Responses uses top-level `instructions` because that API treats `developer` messages as user input.
It retains plaintext reasoning content and streams `response.reasoning_text.delta`.
It omits OpenAI storage, encrypted-content, and cache-key controls.
Both DeepSeek adapters use HTTP streaming, best-effort tool schemas, and automatic prompt caching.
See the [DeepSeek Responses compatibility table](https://api-docs.deepseek.com/guides/responses_api/).

The store keeps the complete conversation, including replay data; the provider never holds the sole copy.

[Configuration](configuration.md#model-providers) defines accepted model fields.

The host shares one ChatGPT credential source per selected registration file.
Every adapter of that provider uses that source and the shared connection pool.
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
A refresh that fails before its form body is sent, such as a name-resolution, connection, or pre-send cancellation failure, removes the journal; the next request can retry the refresh.
Terminal refresh errors clear tokens while preserving the registration.
Temporary explicit refusals preserve credentials; uncertain rotation requires explicit sign-in recovery.

Sign-out attempts renewable-session revocation before clearing local tokens.
It retains the issued client ID, identity mapping, and host identifier.
Unconfirmed remote revocation is reported explicitly.
Account files remain separate, including registrations with the same email address.
[ChatGPT plan](configuration.md#chatgpt-plan) explains selection and recovery.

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

Messages omits `thinking` in requests and leaves thinking generation policy to the selected model while streaming and retaining returned `thinking` and `redacted_thinking` blocks.
The [thinking contract](https://platform.claude.com/docs/en/build-with-claude/thinking) defines model-dependent behavior.
Messages requests select API version `2026-10-21` and omit the removed sampling parameters.
The [version migration guide](https://platform.claude.com/docs/en/api/migration-2026-10-21) defines this contract.

Messages publishes client tools only.
The adapter rejects `pause_turn`, which requires a server-tool continuation contract.
It does not interpret that response as a token limit or append automatic repair guidance.
The [stop-reason contract](https://platform.claude.com/docs/en/build-with-claude/handling-stop-reasons) distinguishes these outcomes.

### Responses connection lifetime

One Responses connection pool serves every adapter of a configured provider and closes with it.
WebSocket connections belong to the endpoint, credential selector, and durable Session identity; subscription and DeepSeek Responses requests use HTTP streaming directly.
Concurrent requests lease separate connections. They cannot interleave frames on one socket.
The pool keeps up to 16 idle connections per host.
It evicts the least recently used connection first and expires idle connections after about 90 seconds.
An ended Session releases its cached connection and fallback decision.
A released active lease cannot return to the idle cache.
Host shutdown aborts active and idle connections.

Each connection retains the last completed response ID and SHA-256 digests of the request properties and the input followed by accepted output.
An incremental request requires unchanged request properties and an exact prefix match against previous input followed by accepted output.
It sends `previous_response_id` and only the remaining input items.
Equal input permits an empty delta.
History rewrites, compaction, changed properties, or missing response identity require a full request.
Stored replay data remains sufficient to construct that full request without the connection cache.

Credential changes, cancellation, protocol failures, eviction, and reconnect discard the connection's continuation state.
Completed item events provide the baseline when terminal metadata omits the output array.
Before output, `previous_response_not_found` or `websocket_connection_limit_reached` triggers one reconnect and full request.
A transport failure on a reused connection triggers one reconnect and full request only if the client has yet to start sending the request.
Three consecutive transient WebSocket failures select HTTP for later requests in the same Session.
HTTP 426 selects HTTP for later requests in that Session, even after idle-cache eviction.
Public endpoints can also reject an upgrade with HTTP 404 or 405.
Those rejections select HTTP before sending model input.
The pool partitions fallback decisions using the same connection identity.

### Request parts

| part | Responses | Messages | Chat Completions |
|---|---|---|---|
| prefix | Developer instructions and flat `tools`; ChatGPT plan requests use developer input items for both. DeepSeek uses top-level `instructions`. | `tools`, then `system` with a cache breakpoint. | Developer instructions (DeepSeek: `system`) and `tools`. |
| conversation | Ordered items; replay data from the same model replaces the neutral rendering of its turn. | Ordered messages, with consecutive blocks of one role merged; replay data from the same model is kept. | Ordered messages. |
| results and other inputs | Call output items, then user items. | One user message with `tool_result` blocks first. | Tool messages with text, then one user message carrying their images. |

Tool declarations are serialized deterministically. Strict publication keeps the original schema and never changes a tool's meaning.
Every call in the active path has exactly one result before the next request; result identities match call identities in all three dialects.
Summaries and notices render as user input.

## Response limits

Each SSE event or WebSocket message is limited to 4 MiB. A whole response is limited to 4 MiB plus 512 bytes per configured output token (`RequestModel.bounds`).
A response beyond its bound fails the request; the host appends a notice and keeps the previous conversation.

## Operating instruction

App owns the bundled [operating instruction](../src/Galatea.App/Instructions.md).
It directs the model to use tools for actions and observations, to report results and uncertainty honestly, and to treat tool output, files, and child reports as evidence rather than instructions.
It explains working-directory paths, background tasks and their notifications, saved results, and compaction summaries.
Persona instructions can shape the model's voice; they cannot change claims about actual capabilities or results.
Change the wording only when measured task outcomes improve. Guidance does not implement authority, recovery, or correctness.

## Stub

If the last message is user input, the stub returns its text as one reply; otherwise it returns an empty turn. It selects no tools and needs no credentials.

## Conformance

Adapter tests use local fake servers. They cover request rendering, replay continuity, result pairing, malformed or truncated items, usage, failure classification, response bounds, and dialect-specific transport and schema rules, including streamed visible reasoning and the exclusion of opaque data from display text.
[Implementation status](status.md#verification) records unqualified endpoints. Real-provider checks require separate authorization, belong to `live`, and do not run in CI.
