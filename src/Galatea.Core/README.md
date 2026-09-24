# Galatea.Core

Core defines the data and pure rules shared by Runtime and App. Runtime uses
them to record and schedule work; App uses them to connect models and tools.
Core has no dependency on another Galatea project.

## Main concepts

A `Session` identifies a conversation and its execution settings. An `Input`
records something received. A `Call` records an action to perform, and an
`Attempt` records one execution of that action. Retrying a Call creates another
Attempt with the same Call identity.

For model work, `TurnRequest` carries the context and `TurnResponse` carries
the output. `Admission.items` checks each output item; Runtime then admits
the resulting replies and tool requests. `Transcript` converts records into
conversation items. Provider-specific replay data stays in `NativeEnvelope`.

Goals and delegation build on this same model. A goal records authorized work
and its progress; a delegated task runs in a child Session.

## Files

| file | responsibility |
|---|---|
| [Records.fs](Records.fs) | Session, Input, model request/response, Call, Attempt, bindings, controls, and execution outcomes. |
| [Admission.fs](Admission.fs) | Validate input sources and model output items; build transcript items and order new inputs. |
| [Content.fs](Content.fs) | Validated text, content digests, references, content parts, and size checks. |
| [RecordIdentity.fs](RecordIdentity.fs) | Distinct identity types and stable derivation for Sessions, Inputs, Calls, and Attempts. |
| [Goals.fs](Goals.fs) | Goal and check types; validate goal definitions and decisions against recorded evidence. |
| [Primitives.fs](Primitives.fs) | UTC instants, strict UTF-8, unambiguous field encoding, and SHA-256 helpers. |

Read `Records.fs` and `Admission.fs` first, then follow their content and
identity types. Read `Goals.fs` when following continued work or delegation.
[Galatea.Core.fsproj](Galatea.Core.fsproj) lists the required F# compilation order.

The [architecture](../../ARCHITECTURE.md) owns the execution model;
[provider contracts](../../docs/providers.md) and
[content rules](../../docs/memory.md#content) define the relevant boundaries.
