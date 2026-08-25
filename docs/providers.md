# Provider Boundary

## Runtime Contract

Runtime depends on one provider-independent adapter:

```fsharp
type ModelAdapter =
    { adapter: string
      decide:
        AttemptContext
          -> ModelContext
          -> CancellationToken
          -> Task<CallOutcome<Galatea.Core.ModelResponse>> }
```

`AttemptContext` supplies the stable Operation, Attempt kind, and deadline.
`ModelContext` is the complete typed semantic input. A returned response
contains one structurally decoded `Decision` and exact bounded provider
evidence. Core performs semantic transition validation after the provider
returns.

App keeps provider wire types outside this contract. `ProviderBridge` converts
the Core context to a protocol-neutral `ModelFrame`. Each provider adapter
converts that frame to its native request and converts the native response back
to ordered neutral content and tool-call parts.

## Request Projection

One frame contains:

- system content with the instruction, Decision format, thread, profile,
  permissions, capability catalog, and omission counts;
- goals, selected history, memories, and the triggering Event;
- a deterministically sorted tool catalog;
- a stable model-turn identity derived from the model Operation.

Content remains typed until the wire adapter renders it. Text is copied
exactly. Images use retained digest-addressed blobs. References carry their
digest, media type, byte length, and preview. History keeps its identity,
position, timestamp, kind, and source.

`max_provider_response_bytes` bounds provider bytes. The neutral evidence
stored for one response is bounded by `max_model_envelope_bytes`.

## Decision Projection

State permissions publish these semantic functions when allowed:

- `galatea_replace_profile`;
- `galatea_create_goal`;
- `galatea_revise_goal`;
- `galatea_change_goal_status`;
- `galatea_create_memory`;
- `galatea_revise_memory`;
- `galatea_set_memory_pin`;
- `galatea_retire_memory`.

Reminder permission adds `galatea_schedule_reminder` and
`galatea_cancel_reminder`. Continuation permission adds `galatea_continue`.
Names beginning with `galatea_` are reserved for semantic functions.

External tools use their exact publication name, description, and JSON object
schema. Their `ToolContractKey` is derived from those fields. A response can
therefore call only the exact contract placed in that `ModelContext`.

The decoder processes response parts in order:

- assistant text parts form one `CapabilityCall.Reply` at the first text
  position;
- semantic function calls become typed `StateChange`, reminder, or
  continuation values;
- published tool calls become `CapabilityCall.Tool` with exact JSON input.

Semantic functions reject unknown fields. Tool arguments must be strict JSON
objects. Decision construction enforces `max_actions`, one reply, one
continuation, unique reminder keys, and one mutation for each existing state
target. A provider response stopped at its output limit is refused as an
incomplete Decision.

## Durable Model Lifecycle

Runtime creates the running model Attempt before invoking the provider. The
Attempt stores the `ModelContext` passed to the provider and the
`DecisionBasis` built beside it. The provider call runs outside SQLite and
receives the Attempt deadline and cancellation token.

Outcome handling follows the common lifecycle:

| outcome | Operation transition |
|---|---|
| returned Decision, applied | settle the model Operation and atomically commit state and child work |
| returned Decision, stale or rejected | record `DecisionOutcome`; retry the same model Operation with a fresh Attempt |
| `RetryAt` | reopen at the supplied `ready_at` |
| `Indeterminate` | record the terminal Attempt and retry the repeatable model Operation |
| `Refused` or `Failed` | block the Operation with the bounded problem |

The provider response cannot mutate state directly. Only the later conditional
Decision transaction can apply it. A late provider return changes state only
while its exact Attempt is still running.

Startup recovery marks an abandoned running model Attempt indeterminate and
makes the same model Operation ready. A retry builds a fresh context unless the
stored Attempt is being inspected as historical evidence.

## Supported Providers

| `model.kind` | protocol |
|---|---|
| `stub` | deterministic local adapter |
| `openai-chat` | OpenAI Chat Completions |
| `openai-responses` | OpenAI Responses |
| `anthropic` | Anthropic Messages |
| `openai-chatgpt` | authenticated ChatGPT/Codex Responses transport |
| `openai-chatgpt-lite` | Lite authenticated ChatGPT/Codex Responses transport |

API-key adapters read the environment variable selected by `key_env`.
ChatGPT adapters use the configured Codex authentication file or its default
path and refresh access through that authentication source.

Each adapter owns one wire protocol and bounded decoder. It maps roles, content
parts, tools, termination reasons, and usage data without changing Core
semantics. HTTP bodies and streamed events stay within the configured response
bound.

## Stub

The stub returns an empty Decision for startup. For another Event with text and
reply permission, it returns that text as one reply. It supports the committed
example and deterministic end-to-end tests without credentials.
