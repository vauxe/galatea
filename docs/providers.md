# Provider Boundary

## Boundary

Runtime calls one `AgentModel`:

```fsharp
type AgentModel =
    { adapter: string
      decide: string -> ModelContext -> CancellationToken -> Task<AgentModelResult> }
```

The operation identity and typed `ModelContext` are the complete input. The
result is a validated `Decision` plus exact provider evidence, or a refused,
failed, or unknown outcome.

`Galatea.App` separates this contract from provider wire formats with a
protocol-neutral `ModelFrame` and `ModelResponse`. OpenAI and Anthropic adapters
translate those values to their native HTTP messages.

## Request Projection

`ProviderBridge` converts a `ModelContext` into one frame containing:

- system content with the instruction, decision format, thread, profile,
  capabilities, and omission counts;
- recent messages for goals, selected history, memories, and the triggering
  event;
- a sorted tool catalog containing the semantic functions and external tools
  allowed by the exact context capabilities;
- a stable model-turn identity derived from the model operation.

Content remains typed until the provider adapter renders it. Text is copied
exactly. Images use digest-addressed blobs. Referenced content carries its
digest, media type, byte length, and preview. History messages retain their
derived identities, timestamps, and typed source labels in global order.

Provider response bytes are bounded by `max_provider_response_bytes`. The
serialized neutral response retained as model evidence is bounded by
`max_model_envelope_bytes`.

## Decision Functions

When state capability is present, the catalog includes:

- `galatea_replace_profile`;
- `galatea_create_goal`;
- `galatea_revise_goal`;
- `galatea_change_goal_status`;
- `galatea_create_memory`;
- `galatea_revise_memory`;
- `galatea_set_memory_pin`;
- `galatea_retire_memory`.

Reminder capability adds `galatea_schedule_reminder` and
`galatea_cancel_reminder`. Continuation capability adds `galatea_continue`.
Names beginning with `galatea_` are reserved for these semantic functions.

External tools use their published names, descriptions, and input schemas.
The catalog is sorted deterministically. Each external publication has a Core
contract key derived from the same exact fields.

Assistant text becomes one `Reply` effect. Native tool calls for semantic
functions become their corresponding effect cases. Native calls for published
tools become `CallTool` with the publication's contract key and exact JSON
arguments.

The decoder processes response parts in order. Multiple assistant text parts
form one reply at the position of the first text part. Reply parts are text.
Tool arguments use strict JSON objects and each semantic function rejects
unknown fields. Decision construction then enforces the configured effect
count, one reply, one continuation, and one mutation per existing state target.

A response terminated at its output limit is refused as an incomplete
decision. Projection refusals retain a bounded diagnostic. For an accepted
decision, the serialized protocol-neutral response is retained as the model
observation evidence when it fits `max_model_envelope_bytes`.

## Durable Model Attempts

Before calling a provider, Runtime creates a model operation containing the
exact typed context and writes a `Repeatable` attempt for that operation. The
configured model deadline supplies cancellation and bounds Runtime's wait with
`Task.WaitAsync`. An adapter that ignores cancellation therefore cannot hold
its runner indefinitely. A returned decision changes agent state only
in the later atomic decision transaction.

Outcome handling is:

| provider result | durable effect |
|---|---|
| valid complete decision | settle event and model operation; commit state and child operations |
| response rejected by projection, Core, or Runtime precommit checks | record `Refused`; return event to `Ready` |
| bounded response failure | record `Failed`; return event to `Ready` |
| transport exception, expired Runtime deadline, or interrupted call | record `Unknown`; keep the same model operation ready to repeat |

The host stops the current drain cycle after these retryable outcomes. A later
wake resumes from the recorded event or operation.

Startup recovery handles model attempts before provider activation. A running
attempt left by the previous process becomes `Unknown`, and its stored model
operation becomes ready. Recovery repeats that exact operation context rather
than rebuilding it from newer state.

## Provider Adapters

| configured kind | adapter |
|---|---|
| `stub` | deterministic local response |
| `openai-chat` | OpenAI Chat Completions |
| `openai-responses` | OpenAI Responses |
| `anthropic` | Anthropic Messages |
| `openai-chatgpt` | ChatGPT/Codex Responses transport |
| `openai-chatgpt-lite` | Lite ChatGPT/Codex Responses transport |

API-key adapters read the environment variable selected by `key_env`.
ChatGPT adapters read the configured Codex authentication file or its default
path and use the authenticated session source.

Each adapter has one explicit protocol. It maps neutral message roles, content
parts, and tools to requests, then maps response content, tool calls,
termination reasons, and usage fields into `ModelResponse`. HTTP response
bodies and streamed events use bounded, strict decoding.

## Stub

The stub makes an empty decision for startup events. For another event with
nonempty text and reply capability, it returns that text as one `Reply`. It is
used by the committed example and deterministic end-to-end tests.
