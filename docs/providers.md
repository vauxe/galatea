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
| `calls` | Each call has a provider ID, tool name, and one JSON object of arguments (empty string means `{}`). Duplicate IDs in one turn, invalid JSON, or truncated trailing calls are rejected. |
| `reasoning` | Visible display text from reasoning summaries, `thinking` blocks, or `reasoning_content`. Never contains opaque replay data. |
| `native` | Provider kind, model name, dialect, non-secret request scope digest, and opaque dialect replay data (Responses output items, Messages content blocks including signed/redacted thinking, or Chat Completions reasoning). Replayed only when kind, effective model, dialect, and scope (configured provider name, effective request URL, and credential identity—random per-process HMAC for API keys, or canonical registration path plus OAuth issuer, client ID, and verified subject for ChatGPT) all match; missing, unreadable, or mismatched payloads fall back to neutral rendering. |
| `usage` | `input` counts all input tokens (with `cacheRead` and `cacheWrite` as subsets); `output` counts generated tokens. Unreported fields default to zero. |
| `stop` | `Natural`, `ToolUse`, `OutputLimit`, `ContextLimit`, or `Other` carrying the provider's raw stop reason. |

### Failures

`ProviderError` carries a `kind`, bounded diagnostic message, whether generation may have `started`, and an optional provider `retryAfter` delay.

`started` becomes `true` once the adapter observes any generation progress (emitted text or reasoning, output item or content block events, or tool calls), receives a terminal provider failure after generation has begun, or hits a transport or I/O failure while reading the response stream after HTTP 2xx headers (except `ContextLimit`, which is always `started = false`). Transport or I/O failures before HTTP 2xx headers, and explicit stream error events received before any generation progress, leave `started = false` so the host may retry them. Provider HTTP calls enforce a 10-second connect timeout, a 120-second deadline to response headers, and a 60-second read-inactivity deadline across SSE, JSON, and diagnostic bodies (reset on every received chunk or heartbeat); internal deadline expiries map to `Unavailable` (`started = false` before 2xx headers, `started = true` after 2xx headers), while stalled non-2xx diagnostic bodies preserve HTTP status classification.

| kind | classification |
|---|---|
| `ContextLimit` | `context_length_exceeded`, "prompt is too long", HTTP 413, or `request_too_large`. Always `started = false`; host compacts once and retries. |
| `Authentication` | HTTP 401/403, auth or permission errors, and rejected ChatGPT grants. |
| `RateLimit` | HTTP 429, `rate_limit_error`, `rate_limit_exceeded`, or `slow_down`. |
| `Unavailable` | HTTP 408, 425, 5xx, overload/server errors, and transient subscription service outages. |
| `InvalidRequest` | Other 4xx errors and malformed requests. |
| `Other` | Quota/billing exhaustion and unclassified errors. |

The host retries only unstarted `RateLimit` and `Unavailable` errors. OpenAI request IDs are read from `x-request-id` and Anthropic IDs from `request-id`, taking header precedence over error-body `request_id` (stream errors prefer the event's `request_id` with the header as fallback). Malformed or missing IDs never alter error classification.

### Images

`Image` parts reference Session files. The adapter reads each referenced image once and sends native image blocks when supported. For OpenAI models on the default endpoint, image support and detail come from the bundled model catalog; other endpoints assume image support. Unreadable images degrade to a short text note instead of failing the request.

## Dialects

A **dialect** is a provider's wire format. All built-in dialects use HTTP SSE streaming, and the core never branches on provider names.

| `providers.<name>.kind` | dialect | credential | typical use |
|---|---|---|---|
| `anthropic` | Anthropic Messages | API key | Anthropic models and Messages-compatible endpoints |
| `openai` | OpenAI Responses | API key | OpenAI models and Responses-compatible endpoints |
| `openai-compat` | OpenAI-compatible Chat Completions | API key | DeepSeek, local servers, and Chat Completions endpoints |
| `chatgpt` | OpenAI Responses (SIWC) | ChatGPT registration | Eligible requests on the user's ChatGPT plan |

### Dialect comparison

| capability | OpenAI Responses | ChatGPT plan | Anthropic Messages | Chat Completions |
|---|---|---|---|---|
| reasoning replay | `store=false` with encrypted reasoning for same-model replay | Same, preserving replayable native item IDs | Replays `NativeData.MessagesContent` for matching kind and model | Replays nonempty `reasoning_content` for matching kind and model |
| reasoning summary | `reasoning.summary: "auto"` streamed as reasoning deltas | Same | Streams returned `thinking` blocks | Streams optional `reasoning_content` |
| reasoning effort | Sent when configured | Same | Sent via `output_config.effort` when configured | Sent via `reasoning_effort` when configured |
| prompt caching | Automatic; `prompt_cache_key` hashes Session identity | Same | Ephemeral cache breakpoints on last tool, nonempty system block, and the last cacheable block in each of the last two cacheable message groups (up to four breakpoints; never on thinking or empty text) | Automatic if endpoint supports it |
| parallel tool calls | `parallel_tool_calls: true` | Same | Allowed | Endpoint default |
| strict tool schema | Enabled per qualifying tool | Same | Enabled in declaration order within Messages limits | Off (best effort) |

### Strict tool schemas

Strict publication uses a conservative keyword allowlist without rewriting tool parameters; unsupported constructs or open objects stay best-effort:

- **OpenAI Responses / ChatGPT**: Checks total properties, nesting depth, enum counts, and string budgets per the [OpenAI schema subset](https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas). Oversized schemas fall back to non-strict mode unchanged.
- **Anthropic Messages**: Allows optional properties without making them required-nullable, excludes unsupported numeric/array/string bounds, and enables strict mode in declaration order up to 20 strict tools, 24 optional parameters, and 16 union parameters per request (including nested schemas). Tools past a budget stay non-strict unchanged. See [Messages schema limits](https://platform.claude.com/docs/en/build-with-claude/structured-outputs#schema-complexity-limits).

### ChatGPT OAuth and credentials

The `chatgpt` provider implements [Sign in with ChatGPT (SIWC)](https://developers.openai.com/siwc/token-sharing-open-source) with OAuth authorization-code + PKCE, state, and OIDC nonce verification:

- **Shared source**: One credential source per registration file is shared across adapters and binds the issued client ID and verified subject at activation; changing either requires restarting the host.
- **ID token validation**: Uses `Microsoft.IdentityModel.JsonWebTokens` against ChatGPT's JWKS before saving or refreshing, requiring one matching key ID, no critical headers, RS256 (≥ 2,048-bit RSA) or ES256 (P-256), and valid issuer, audience, authorized party, subject, nonce, and timestamps (5-second clock tolerance). Access-token contents remain opaque, and inference requires the `chatgpt.tokens.use.direct` scope.
- **Loopback listener**: Ignores malformed or idle loopback connections during login and still accepts a validated callback if the browser closes early, while respecting user cancellation and the 5-minute deadline.
- **File permissions and refresh safety**: Credential files, temp files, and sidecars use owner-only Unix permissions and reject group/world-writable directories. A sidecar lock serializes reads, refreshes, and atomic writes across processes. Once a refresh-token exchange begins, it runs to completion independent of caller cancellation, guarded by a refresh journal so an uncertain exchange is never reused (pre-send failures clean up the journal so the next request can retry). Terminal refresh errors clear tokens while preserving the registration; uncertain exchanges require re-login via `galatea auth login`.
- **Sign-out**: Attempts remote session revocation before clearing local tokens, retains client ID and host identity, and reports unconfirmed remote revocation. Separate registration files stay independent even for the same email.

### Dialect-specific behavior

- **OpenAI Responses**: Sends `store=false` and `stream=true`, rendering the full active history on every call. API-key Responses uses flat tools and developer instructions.
- **ChatGPT plan**: Declares tools under the `functions` namespace (returned calls must use that namespace or omit it; other namespaces are rejected), omits empty tool arrays and top-level `tools`/`instructions`, and succeeds only on a `response.completed` SSE event. Usage-limit errors direct the user to ChatGPT usage settings with no assumed retry delay (even on HTTP 429). Temporary account/usage failures preserve any server-supplied retry delay; HTTP 401 surfaces account/permission diagnostics without rotating credentials or switching billing.
- **Anthropic Messages**: Targets API version `2026-10-21` (omitting removed sampling parameters), publishes client tools only, and omits `thinking` from requests while streaming and retaining any returned `thinking` and `redacted_thinking` blocks. `pause_turn` is decoded as `StopReason.Other "pause_turn"` and accepted without server-tool continuation.
- **Chat Completions (`openai-compat`)**: Sends `system` instructions, `max_tokens`, and optional `reasoning_effort`, and reads/replays optional `reasoning_content` on both streaming deltas and full messages. (OpenAI models that require Responses for tool calling, such as GPT-6 Astra and GPT-6.1 Sol, should use `openai` instead.)

### Request parts

| part | Responses | Messages | Chat Completions |
|---|---|---|---|
| prefix | Developer instructions and flat `tools` (ChatGPT sends both as developer input items) | `tools`, then `system` with cache breakpoint | `system` instructions and `tools` |
| conversation | Ordered items; same-model replay data replaces neutral rendering | Ordered messages (consecutive same-role blocks merged); same-model replay data preserved | Ordered messages |
| results and inputs | Call output items, then user items | User message with `tool_result` blocks first | Tool messages (text), then one user message carrying any result images |

Every tool call on the active path has a paired result with matching call ID before the next request. Summaries and notices render as user input.

## Response limits

Each SSE event is capped at 4,194,304 UTF-16 code units. Total response bodies are capped at 4 MiB plus 512 UTF-8 bytes per configured output token (`RequestModel.bounds`). Exceeding either bound fails the request cleanly while keeping prior conversation state intact.

## Operating instruction

App ships the bundled [operating instruction](../src/Galatea.App/Instructions.md). It instructs the model to act through tools, report outcomes and uncertainty honestly, and treat tool output, files, and child reports as evidence rather than authority. Persona instructions may shape tone, never factual claims about tools or results. Change wording only when measured task outcomes improve.

## Conformance

Provider adapter tests run against local fake HTTP/SSE servers and cover rendering, replay continuity, tool-result pairing, malformed or truncated payloads, usage accounting, error classification, response bounds, and dialect-specific schema rules. See [Implementation status](status.md#verification) for live-provider qualification; `live` tests require explicit authorization and do not run in CI.
