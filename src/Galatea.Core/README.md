# Galatea.Core

Core defines the data and pure rules that Runtime and App share.
Runtime uses these definitions to record and schedule work.
App uses them to connect models and tools.
Core has no dependency on another Galatea project.

## Main concepts

A `Session` identifies a conversation and its execution settings.
An `Input` records received information. A `Call` records an action to perform.
An `Attempt` records one execution or one check of the action's external result.
A retry creates another Attempt and retains the Call identity.

For model work, `TurnRequest` carries context and `TurnResponse` carries output.
`Admission.items` checks each output item.
Runtime then admits the resulting replies and tool requests.
`Transcript` converts records into conversation items.
`NativeEnvelope` holds provider-specific replay data.

A `WorkDefinition` records an objective, required checks, and deadline.
Goals and delegation briefs share its validation and narrowing rules.

A `Work` record owns execution policy, phase, completion candidates, and the continuation count.
Ordinary assignments and continued goals use the same lifecycle rules.
`goal_decide` requests waiting, completion, or failure.
Runtime can schedule bounded continuation after a natural model stop.
A delegated task uses the same record model in a child Session.

## Files

| file | responsibility |
|---|---|
| [Records.fs](Records.fs) | Defines Sessions, Inputs, model requests and responses, Calls, Attempts, bindings, controls, and execution outcomes. |
| [Admission.fs](Admission.fs) | Validates input sources and model output items. Builds transcript items and orders new inputs. |
| [Content.fs](Content.fs) | Defines validated text, content digests, references, and content parts. Enforces size checks. |
| [RecordIdentity.fs](RecordIdentity.fs) | Defines distinct identity types and stable derivation for Sessions, Inputs, Calls, and Attempts. |
| [Work.fs](Work.fs) | Defines work policies, phases, completion candidates, and checks. Owns pure completion, resumption, and settlement rules. |
| [Primitives.fs](Primitives.fs) | Provides UTC instants, strict UTF-8, unambiguous field encoding, and SHA-256 helpers. |

Read `Records.fs` and `Admission.fs` first.
Then follow their content and identity types.
For continued work or delegation, read `Work.fs`.
[Galatea.Core.fsproj](Galatea.Core.fsproj) lists the required F# compilation order.

The [architecture](../../ARCHITECTURE.md) owns the execution model.
[Provider contracts](../../docs/providers.md) define model boundaries.
[Content rules](../../docs/memory.md#content) define the content boundary.
