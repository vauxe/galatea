# Provider boundary

The model provider receives a bounded view of the agent and proposes one
structured `Decision`. It never writes agent state or starts tools directly.
The [Architecture](../ARCHITECTURE.md#core-concepts) defines this lifecycle.
Provider configuration fields are defined in
[Layout and configuration](layout-and-config.md#model-providers).

## Runtime contract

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

`AttemptContext` supplies stable Operation and Attempt identities, the Attempt
kind, and the deadline.

`ModelContext` is the complete typed semantic input. A returned response
contains one structurally decoded `Decision` and exact bounded provider
evidence. Core performs semantic transition validation after the provider
returns.

App keeps protocol-specific request and response types outside this contract.
`ProviderBridge` converts the Core context to a `ModelFrame`, a neutral form
shared by all providers. Each adapter renders that frame as its native request,
then converts the native response back to ordered neutral content and tool-call
parts.

The protocol client returns a typed `ModelCallOutcome`. A native response is
`Returned`; a conclusive rejection is `Refused`; an invalid successful response
is `Failed`; a provider-directed delay is `RetryAfter`; and an uncertain
transport result is `Indeterminate`. The bridge is the only place that converts
the relative delay to Runtime's absolute `RetryAt`. Caller cancellation still
propagates through the cancellation token instead of becoming a provider
outcome.

## Request projection

One frame contains:

- system content with the instruction, Decision format, thread, profile,
  permissions, available capability descriptions, and omission counts;
- goals, selected history, memories, and the triggering Event;
- tool declarations in deterministic order;
- a model-turn identity derived from the current Attempt.

Content remains typed until the provider adapter renders it. Text is copied
exactly. Images use retained digest-addressed blobs. References carry their
digest, media type, byte length, and preview. History keeps its identity,
position, timestamp, kind, and source.

`max_provider_response_bytes` bounds provider bytes. The neutral evidence
stored for one response is bounded by `max_model_envelope_bytes`.

## Response decoding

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

## Durable model lifecycle

Runtime creates the running model Attempt before invoking the provider. The
Attempt stores the `ModelContext` passed to the provider and the
`DecisionBasis` built beside it. The provider call runs outside SQLite and
receives the Attempt deadline and cancellation token.

Outcome handling follows the common lifecycle:

| outcome | Operation transition |
|---|---|
| returned Decision, applied | mark the model Operation `Settled` and atomically commit state and child work |
| returned Decision, stale or rejected | record `DecisionOutcome`; retry the same model Operation with a fresh Attempt |
| `RetryAt` | reopen at the supplied `ready_at` |
| `Indeterminate` | record the terminal Attempt and retry the repeatable model Operation |
| `Refused` or `Failed` | mark the Operation `Blocked` with the bounded problem |

HTTP 408, 425, 429, and 5xx responses become `RetryAfter`; a valid
`Retry-After` header controls the delay. Other non-success statuses, including
401 after request-scoped credential recovery, are conclusive `Refused`
outcomes. Provider response decoding never infers retryability from exception
text.

The provider response cannot mutate state directly. Only the later conditional
Decision transaction can apply it. A late provider return changes state only
while its exact Attempt is still running.

Startup recovery marks an abandoned running model Attempt indeterminate and
makes the same model Operation ready. A retry builds a fresh context; the
stored Attempt remains historical evidence.

## Supported providers

| `model.kind` | protocol |
|---|---|
| `stub` | deterministic local adapter |
| `openai-chat` | OpenAI Chat Completions |
| `openai-responses` | OpenAI Responses |
| `anthropic` | Anthropic Messages |
| `openai-chatgpt` | authenticated ChatGPT/Codex Responses transport |
| `openai-chatgpt-lite` | Lite authenticated ChatGPT/Codex Responses transport |

Each adapter owns one external protocol and bounded decoder. It maps roles,
content parts, tools, termination reasons, and usage data without changing Core
semantics. HTTP bodies and streamed events stay within the configured response
bound.

## Stub

The stub returns an empty Decision for startup. For another Event with text and
reply permission, it returns that text as one reply. It supports the committed
example and deterministic end-to-end tests without credentials.

## Related documents

| subject | document |
|---|---|
| context selection and revision checks | [State, history, and context](memory.md) |
| tool publication and capability execution | [Tool interface](tool-interface.md) |
| credentials and endpoint trust | [Security](../SECURITY.md#credentials-and-provider-data) |
