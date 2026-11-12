# Galatea.Core

Core defines the data and pure rules that Runtime and App share.
Runtime uses these definitions to record and schedule work.
App uses them to connect models and tools.
Core is a group of pure modules compiled inside Runtime.
These modules do not access storage, adapters, or client state.

## Main concepts

A `Session` identifies a conversation and its execution settings.
An `Input` records information available to the model.
A `ControlRecord` retains a structured Session command outside that inbox.
Both use `EntryId` for history identity and ordering.

A `Call` records an action to perform.
A `CallObservation` retains the invocation observations and usage. It uses the invocation CallId and has no separate identity or retry lifecycle.
Explicit resume creates a fresh model request; it does not replay interrupted tools.

For model work, `TurnRequest` combines shared `ModelRequestRecord` facts with the composed conversation and native envelopes.
The stored facts keep their existing format; context is reconstructed from retained history. `TurnResponse` carries output.
`Admission.response` bounds the complete response; `Admission.items` checks each item.
Runtime records replies and admits tool requests.
`Transcript` converts records into conversation items.
`NativeEnvelope` holds provider-specific replay data.

Goals and delegation briefs store objective text directly as `ExactText`.
They share nonblank objective validation through `Goal.validateObjective`.

An optional `Goal` records status, revision, reason, observations, and continuation count.
Ordinary assignments do not require a Goal.
`goal_decide` requests waiting, completion, or failure.
Runtime can schedule bounded continuation after a natural model stop.
A delegated task uses the same record model in a child Session.

## Files

| file | responsibility |
|---|---|
| [Records.fs](Records.fs) | Defines Sessions, Inputs, model requests and responses, Calls, invocation observations, bindings, controls, and execution outcomes. |
| [Admission.fs](Admission.fs) | Validates input sources and model output items. Builds transcript items and orders new inputs. |
| [Content.fs](Content.fs) | Defines validated text, content digests, references, and content parts. Enforces size checks. |
| [RecordIdentity.fs](RecordIdentity.fs) | Defines distinct identity types and stable derivation for Sessions, Inputs, and Calls. |
| [Goal.fs](Goal.fs) | Defines optional Goal state, decisions, observations, and pure continuation rules. |
| [Primitives.fs](Primitives.fs) | Provides UTC instants, strict UTF-8, unambiguous field encoding, and SHA-256 helpers. |

Read `Records.fs` and `Admission.fs` first.
Then follow their content and identity types.
For continued work or delegation, read `Goal.fs`.
[Galatea.Runtime.fsproj](../Galatea.Runtime.fsproj) lists the required F# compilation order.

The [architecture](../../../ARCHITECTURE.md) owns the execution model.
[Provider contracts](../../../docs/providers.md) define model boundaries.
[Content rules](../../../docs/memory.md#content) define the content boundary.
