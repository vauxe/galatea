namespace Galatea.Core

// The core algebra. The design and its rationale live in ARCHITECTURE.md § Core Algebra;
// this file is the types it specifies, nothing more.

type Instant = Instant of int64 // epoch ms; the shell stamps it, the core only carries it
type Sender = Sender of string // who reached the loop: a person, a peer instance, or the clock (Sender "clock") — opaque; the core never branches on which
type ToolName = ToolName of string
type Args = Args of string // opaque, schema-checked at the boundary

// Derived coordinate for a tool call: the k-th call of the reply committed at ledger seq s is ToolCallId(s, k).
type ToolCallId = ToolCallId of int * int

type BlobRef = { hash: string; mediaType: string } // a content-addressed reference; bytes live behind the BlobStore port

type ToolRequest = { tool: ToolName; args: Args }

type ToolDefinition =
    { tool: ToolName
      description: string
      schema: string option } // raw JSON Schema for provider-native tool parameters; None means accept-any

type ToolCatalog = { tools: ToolDefinition list }

// The content atom: text, media, and tool round-trips as model-native message parts.
type Part =
    | Text of string
    | Image of BlobRef // bytes behind the BlobStore port
    | ToolCall of ToolCallId * ToolName * Args // a tool the model requested (ToolCallId = a derived coordinate)
    | ToolResult of ToolCallId * ToolName * ToolOutcome // its result, correlated by the shared ToolCallId

and ToolOutcome =
    | Returned of Part list // a tool ran (opaque, untrusted, possibly multimodal Text/Image)
    | Refused of string // the tool outcome boundary refused, or the tool gave no usable answer — never fabricated

// The model call result before the shell derives ToolCallIds and forms the Reply event.
type ModelResponse =
    { text: string
      toolCalls: ToolRequest list
      reasoning: string option } // opaque provider-returned reasoning; None where the provider returns none

// The core events decide folds. Each result-bearing return is its own case; only a tool call carries a ToolCallId
// (parallel correlation). The serial model step's Reply and ModelError carry none.
type Event =
    | Input of Sender * Part list // an external input reached the loop: a person, a peer, or the clock when a wake comes due (Text / Image)
    | Reply of Part list * string option // the due model step returned: content parts (Text / Image / ToolCall) + the model's verbatim reasoning string
    | ToolResolved of ToolCallId * ToolOutcome // a tool call (that ToolCallId) resolved — discharges the join
    | ModelError of string // the model step gave NO honest answer (unreachable, a classifier refusal) — rest + a notice, never a fabricated reply
    | Mark of string // a runtime-attributed lifecycle fact (process start + active model identity) — folds inertly, projects as a substrate message, never a trigger

type Command = CallTool of ToolCallId * ToolName * Args // run ONE tool through the tool outcome boundary, correlated by ToolCallId
// The model step is loop cadence (`Decide.due`), not a command; speaking is surfaced from Reply text.

// The model-facing view assemble projects from the Event ledger (Role/Message group parts into native messages);
// never folded by decide.
type Role =
    | User of Sender
    | Agent
    | Tool // neutral projection roles — User carries the sender; adapters map Agent to each dialect's assistant/model role

type Message =
    { role: Role
      content: Part list
      reasoning: string option } // Agent messages only: the model's verbatim reasoning STRING — opaque to the core, replayed to the same model where required, dropped on any model/credential change

type Budget = { chars: int }
// Structured view for one model call; adapters render it to the provider's native messages and tool definitions.
type Prompt =
    { system: Part list // the complete, already-framed standing frame (constitution + pinned entries) — rendered verbatim into the system field
      recent: Message list // the budget-trimmed recent tail, projected from the ledger; the adapter lays it out as native messages
      catalog: ToolCatalog } // the tools offerable for this model call -> native tool definitions; empty when no tools are offerable

type State =
    { pendingToolCalls: Set<ToolCallId> // tool calls in flight; the join is complete when this empties
      callOwed: bool } // a model step is owed (input arrived, or a reply called tools) — `Decide.due` reads it off this
    // wall-clock is the shell's; decide never reads it, so it is not stored. ToolCallIds are derived coordinates, so no
    // counter exists to store. at-rest ⟺ nothing owed and nothing in flight — derived, never stored.
    member this.active = this.callOwed || not (Set.isEmpty this.pendingToolCalls)

module State =
    let initial =
        { pendingToolCalls = Set.empty
          callOwed = false }
