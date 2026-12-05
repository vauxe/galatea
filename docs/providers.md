# Providers

A model adapter translates one `ModelRequest` into one `AssistantTurn` while streaming output as it arrives. `ProviderScope` builds adapters for the configured provider; each Session supplies its model ID and reasoning effort.

See [Configuration](configuration.md#model-providers) for `config.json` fields and [Agent core](agent.md#loop) for how the host retries errors and commits turns.

A named provider defines a dialect, endpoint, and credential source. A model selects one provider and supplies its model ID, reasoning effort, and token limits. App resolves the main binding for a Session and freezes its provider profile in the store. App can resolve a separate model for each Auto review. Both use the same adapter contract.

## Adapter contract

```fsharp
type ModelAdapter =
    { stream: ModelRequest -> (bool -> string -> unit) -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>> }
```

The streaming callback takes `(isReasoning: bool) (text: string)`. `ModelRequest` carries Session settings, the instruction prefix, offered tool specs, and the active message path. `AssistantTurn` returns:

| field | contract |
|---|---|
| `calls` | Each call has a provider ID, tool name, and one JSON object of arguments (empty string means `{}`). Duplicate IDs in one turn, invalid JSON, or truncated trailing calls are rejected. Calls are delivered only for permitted terminal finish reasons or statuses (`tool_calls`, `function_call`, or `stop` for Chat Completions; `completed` for Responses; Messages drops all `tool_use` blocks under `max_tokens`, `model_context_window_exceeded`, and `refusal`). The agent core enforces the final gate before persisting a turn, dropping `calls` and opaque `native` replay data on any non-`ToolUse` or incomplete completion. |
| `reasoning` | Visible display text from reasoning summaries, `thinking` blocks, or `reasoning_content`. Never contains opaque replay data. Explicit `reasoning_summary: "none"` suppresses visible summary text on Responses while retaining opaque replay data. |
| `native` | Provider kind, model name, dialect, non-secret request scope digest, and opaque dialect replay data (Responses output items, Messages content blocks including signed/redacted thinking, or Chat Completions `reasoning_content` and Gemini `extra_content.google.thought_signature`). Replayed only when kind, effective model, dialect, and scope (configured provider name, normalized request URL, and credential identity—a persistent private `<GALATEA_HOME>/provider-scope.key` HMAC mixed with the canonical data directory for API keys, or canonical registration path plus OAuth issuer, client ID, and verified subject for ChatGPT) all match; missing, unreadable, unavailable-key, or mismatched payloads (including pre-upgrade API-key histories created under ephemeral process keys) fall back to neutral rendering. |
| `usage` | `input` counts all input tokens (with `cacheRead` and `cacheWrite` as subsets); `output` counts generated tokens. Unreported fields default to zero. |
| `stop` | `Natural`, `ToolUse`, `OutputLimit`, `ContextLimit`, or `Other` carrying the provider's raw stop reason. |

### Failures

`ProviderError` carries a `kind`, bounded diagnostic message, whether generation may have `started`, and an optional provider `retryAfter` delay.

`started` becomes `true` once the adapter observes any generation progress (emitted text or reasoning, output item or content block events, or tool calls), receives a terminal provider failure after generation has begun, or hits a transport or I/O failure while reading the response stream after HTTP 2xx headers (except `ContextLimit`, which is always `started = false`). Transport or I/O failures before HTTP 2xx headers, and explicit stream error events received before any generation progress, leave `started = false` so the host may retry them. Provider HTTP calls enforce a 10-second connect timeout, a 120-second deadline to response headers, and a 180-second read-inactivity deadline across SSE, JSON, and diagnostic bodies (reset on every received chunk or heartbeat); internal deadline expiries map to `Unavailable` (`started = false` before 2xx headers, `started = true` after 2xx headers), while non-2xx responses preserve status classification and retry headers when a diagnostic read reaches either deadline. Responses match `application/json` case-insensitively (requiring a non-empty JSON body) and otherwise require `text/event-stream` or an absent `Content-Type` for SSE (skipping empty `data:` keepalive frames and rejecting unrelated media types as malformed).

| kind | classification |
|---|---|
| `ContextLimit` | `context_length_exceeded`, "prompt is too long", HTTP 413, `request_too_large`, or unambiguous HTTP 400 / `invalid_request_error` input-context overflow messages from compatible endpoints (excluding output-limit parameter errors such as `max_tokens`, `max_output_tokens`, and `max_completion_tokens`). Always `started = false`; host compacts once and retries. |
| `Authentication` | HTTP 401/403, auth or permission errors, and rejected ChatGPT grants. |
| `RateLimit` | HTTP 429, `rate_limit_error`, `rate_limit_exceeded`, or `slow_down`. |
| `Unavailable` | HTTP 408, 425, 5xx, overload/server errors, and transient subscription service outages. |
| `InvalidRequest` | Other 4xx errors and malformed requests. |
| `Other` | Quota/billing exhaustion (including nested `error.details.error_code` such as `enforced_spend_limit_reached`, with no retry delay) and unclassified errors. |

The host retries only unstarted `RateLimit` and `Unavailable` errors. OpenAI request IDs are read from `x-request-id` and Anthropic IDs from `request-id`, taking header precedence over error-body `request_id` (stream errors prefer the event's `request_id` with the header as fallback). Malformed or missing IDs never alter error classification.

### Images

`Image` parts reference Session files. When the model supports images, the adapter reads each distinct referenced file once and sends native image blocks. Otherwise it emits an omission note without opening the image files. For OpenAI models on the canonical default OpenAI endpoint, the bundled catalog provides image support and `"original"` detail where available. Other image-capable models use `"high"` detail in dialects that send it. Unreadable images degrade to a short text note.

## Dialects

A **dialect** is a provider's wire format. All built-in dialects use HTTP SSE streaming, and the core never branches on provider names.

| `providers.<name>.kind` | dialect | credential | typical use |
|---|---|---|---|
| `anthropic` | Anthropic Messages | API key | Anthropic models and Messages-compatible endpoints |
| `openai` | OpenAI Responses | API key | OpenAI models and Responses-compatible endpoints |
| `openai-compat` | OpenAI-compatible Chat Completions | API key | DeepSeek, local servers, and Chat Completions endpoints |
| `chatgpt` | OpenAI Responses (SIWC) | ChatGPT registration | Eligible requests on the user's ChatGPT plan |

### Reasoning effort discovery

ChatGPT discovery reads `supported_reasoning_levels` and `default_reasoning_level` from its authenticated `/models` response. Anthropic discovery reads `capabilities.effort` from `GET /v1/models` using the provider’s API key. It requests 100 entries per page and collects up to 200 distinct models across at most five pages. The pages share a 15-second timeout and a 1 MiB response budget. OpenAI and OpenAI-compatible endpoints use a single `GET <base_url>/models` with a 15-second deadline and a 4 MiB response limit. Galatea accepts up to 1,000 distinct valid IDs from `data` or `models`. It hides utility models only at the official OpenAI endpoint. Explicit reasoning tiers take precedence over effort flags. A gateway’s `supported_parameters` list can rule out reasoning. When that list advertises reasoning without tiers, Galatea uses model-family lookup. When discovery supplies tiers without a default, Galatea uses the catalog default if the model still offers it, followed by `medium`, `high`, or the first available tier. An explicit refusal or empty tier list disables the effort control. If capability metadata is absent, `ModelReasoning` checks the embedded OpenAI model catalog, then its OpenAI, Claude, Gemini, DeepSeek, Qwen, Kimi, GLM, and Grok family rules. An unrecognized model has no suggested levels.

### Dialect comparison

| capability | OpenAI Responses | ChatGPT plan | Anthropic Messages | Chat Completions |
|---|---|---|---|---|
| reasoning replay | `store=false` with encrypted reasoning for same-model replay | Same, preserving replayable native item IDs within the 64-char bound | Replays `NativeData.MessagesContent` for matching kind and model | Replays nonempty `reasoning_content` and Gemini `extra_content.google.thought_signature` for matching kind and model |
| reasoning summary | Omitted by default; optional `reasoning_summary` (`auto`, `concise`, `detailed`, or `none`) | `"auto"` by default; optional `reasoning_summary` (`auto`, `concise`, `detailed`, or `none`) | Default endpoint sends adaptive `display: "summarized"` on known adaptive models; optional `reasoning_summary` (`summarized` or `omitted`) applies on default and custom endpoints | Streams optional `reasoning_content` (`reasoning_summary` must be omitted) |
| reasoning effort | Sent when configured | Same | Sent via `output_config.effort` when configured | Sent via `reasoning_effort` when configured |
| prompt caching | Automatic; `prompt_cache_key` hashes Session identity | Same | Ephemeral cache breakpoints on last tool, nonempty system block, and the last cacheable block in each of the last two cacheable message groups (up to four breakpoints; never on thinking or empty text) | Automatic if endpoint supports it |
| parallel tool calls | `parallel_tool_calls: true` | Same | Allowed | Endpoint default |
| strict tool schema | Enabled per qualifying tool | Same | Enabled on default endpoint only, in declaration order within Messages limits | Off (best effort) |

### Strict tool schemas

Strict publication uses a conservative keyword allowlist without rewriting tool parameters; unsupported constructs or open objects stay best-effort:

- **OpenAI Responses / ChatGPT**: Checks total properties, nesting depth, enum counts, and string budgets per the [OpenAI schema subset](https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas). Oversized schemas fall back to non-strict mode unchanged.
- **Anthropic Messages**: Enabled on the default Anthropic endpoint only (omitted on custom `base_url` endpoints). Allows optional properties without making them required-nullable, excludes unsupported numeric/array/string bounds and `anyOf` combined with object `type`/`properties`, and enables strict mode in declaration order up to 20 strict tools, 24 optional parameters, and 16 union parameters per request (including nested schemas). Tools past a budget stay non-strict unchanged. See [Messages schema limits](https://platform.claude.com/docs/en/build-with-claude/structured-outputs#schema-complexity-limits).

### ChatGPT OAuth and credentials

The `chatgpt` provider implements [Sign in with ChatGPT (SIWC)](https://developers.openai.com/siwc/token-sharing-open-source) with OAuth authorization-code + PKCE, state, and OIDC nonce verification:

- **Shared source**: One credential source per registration file is shared across adapters and pins both the configured registration path (with its first-resolved canonical target) and the issued client ID and verified subject at activation. Changing the account behind an already-pinned path—including retargeting a parent symlink—refuses further requests until the host restarts (`/stop-host`). First sign-in, same-account re-login, consent, and separate registration paths work without restarting a running host.
- **ID token validation**: Uses `Microsoft.IdentityModel.JsonWebTokens` against ChatGPT's JWKS before saving or refreshing, requiring one matching key ID, no critical headers, RS256 (≥ 2,048-bit RSA) or ES256 (P-256), and valid issuer, audience, authorized party, subject, nonce, and timestamps (5-second clock tolerance). Access-token contents remain opaque, and inference and visible model discovery (`GET /v1/models`) require the `chatgpt.tokens.use.direct` scope.
- **Loopback listener**: Ignores malformed or idle loopback connections during login and still accepts a validated callback if the browser closes early, while respecting user cancellation and the 5-minute deadline.
- **File permissions and refresh safety**: Credential files, temp files, and sidecars use owner-only Unix permissions and reject symlinks and group/world-writable directories. A sidecar lock serializes reads, refreshes, and atomic writes across processes. Once a refresh-token exchange begins, it finishes durably under the lock independent of caller cancellation while waiting callers still observe their own timeouts or disconnects; a refresh journal ensures an uncertain exchange is never reused (pre-send failures clean up the journal so the next request can retry). Terminal refresh errors clear tokens while preserving the registration; uncertain exchanges require re-login via `galatea auth login`.
- **Sign-out**: Attempts remote session revocation before clearing local tokens, retains client ID and host identity, and reports unconfirmed remote revocation. Separate registration files stay independent even for the same email.

### Dialect-specific behavior

- **OpenAI Responses**: Sends `store=false` and `stream=true`, rendering the full active history on every call. API-key Responses uses flat tools, developer instructions without an item `id`, omits `reasoning.summary` by default (sending `reasoning.summary` when explicitly configured, and omitting `summary` plus suppressing visible summary display when set to `none` while retaining encrypted replay), strips orphaned reasoning items, handles `response.cancelled` / `status: "cancelled"`, merges `output_item.done` with terminal `response.output` without dropping `encrypted_content`, and checks `response.function_call_arguments.done` for argument conflicts.
- **ChatGPT plan**: Declares tools under the `functions` namespace (returned calls must use that namespace or omit it; other namespaces are rejected), truncates replayable `msg_`/`at_` item IDs within OpenAI's 64-character limit, defaults `reasoning.summary` to `"auto"` (honoring explicit `reasoning_summary` including `none`), omits empty tool arrays and top-level `tools`/`instructions`, and succeeds only on a non-empty `response.completed` SSE event. Usage-limit errors direct the user to ChatGPT usage settings with no assumed retry delay (even on HTTP 429). Temporary account/usage failures preserve any server-supplied retry delay; HTTP 401 surfaces account/permission diagnostics without rotating credentials or switching billing.
- **Anthropic Messages**: Targets API version `2026-10-21` (omitting removed sampling parameters), authenticates with `Authorization: Bearer` on the default Anthropic endpoint and `x-api-key` on custom endpoints, and publishes client tools only. On the default endpoint, known adaptive models (`claude-opus-4-6`, `claude-sonnet-4-6`, `claude-opus-5`, `claude-sonnet-5`, `claude-opus-5-5`, etc.) default to `thinking: { type: "adaptive", display: "summarized" }`; custom endpoints omit `thinking` unless `reasoning_summary` (`summarized` or `omitted`) is set explicitly. When the Auto classifier falls back to a known default-endpoint adaptive model, Galatea omits `thinking` and sends `output_config.effort: "low"`. Messages filters empty `tool_result` text blocks, validates non-empty `thinking.signature` and `redacted_thinking.data`, drops `tool_use` and appends bounded `stop_details` on `refusal`, and decodes `pause_turn` as `StopReason.Other "pause_turn"` without server-tool continuation.
- **Chat Completions (`openai-compat`)**: Uses `max_completion_tokens` and omits empty `assistant.content` alongside `tool_calls` on the canonical OpenAI endpoint (`https://api.openai.com/v1`), and sends `max_tokens` and `""` on other endpoints. Omits blank `system` messages, sends optional `reasoning_effort`, merges multi-chunk streaming usage per field, captures and replays optional `reasoning_content` and Gemini `extra_content.google.thought_signature` (at both message and tool-call levels, rejecting ambiguous or conflicting signatures), and maps `finish_reason: "stop"` with tool calls to `ToolUse`. (OpenAI models that require Responses for tool calling, such as GPT-6 Astra and GPT-6.2 Astra, should use `openai` instead.)

### Request parts

| part | Responses | Messages | Chat Completions |
|---|---|---|---|
| prefix | Developer instructions and flat `tools` (ChatGPT sends both as developer input items) | `tools`, then `system` with cache breakpoint | `system` instructions and `tools` |
| conversation | Ordered items; same-model replay data replaces neutral rendering | Ordered messages (consecutive same-role blocks merged); same-model replay data preserved | Ordered messages |
| results and inputs | Call output items, then user items | User message with `tool_result` blocks first | Tool messages (text), then one user message carrying any result images |

Every tool call on the active path has a paired result with matching call ID before the next request. Summaries and notices render as user input.

Image-capable requests accept up to 64 MiB of image file bytes across the conversation. Each occurrence counts, including repeated tool-result images. An oversized request returns a context-limit error before transmission. Unreadable files retain their diagnostic text.

## Response limits

Each SSE event is capped at 4,194,304 UTF-16 code units. Total response bodies are capped at 4 MiB plus 512 UTF-8 bytes per configured output token (`RequestModel.bounds`). Exceeding either bound fails the request cleanly while keeping prior conversation state intact.

Each HTTP response also has a 15-minute total deadline. Heartbeats renew the inactivity timer within that deadline.

## Operating instruction

App ships the bundled [operating instruction](../src/Galatea.Runtime/Instructions.md). It instructs the model to act through tools, report outcomes and uncertainty honestly, and treat tool output, files, and child reports as evidence rather than authority. Persona instructions may shape tone, never factual claims about tools or results. Change wording only when measured task outcomes improve.

## Conformance

Provider adapter tests run against local fake HTTP/SSE servers and cover rendering, replay continuity, tool-result pairing, malformed or truncated payloads, usage accounting, error classification, response bounds, and dialect-specific schema rules. See [Implementation status](status.md#verification) for live-provider qualification; `live` tests require explicit authorization and do not run in CI.
