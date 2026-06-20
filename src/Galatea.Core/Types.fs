namespace Galatea.Core

// The kernel algebra. The design and its rationale live in ARCHITECTURE.md;
// this file is the types it specifies, nothing more.

type Instant = Instant of int64          // epoch ms; the shell stamps it, the core only carries it
type PersonId = PersonId of string
type BeingId = BeingId of string
type MemoryId = MemoryId of string
type ToolRef = ToolRef of string
type Args = Args of string               // opaque, schema-checked at the boundary

type BlobRef = { hash: string; mediaType: string }   // a content-addressed reference; bytes live behind the Blobs port
type Part = Text of string | Image of BlobRef
type Source = Person of PersonId | Being of BeingId
type Message = { source: Source; content: Part list }

type Scope = Constitution | Self | Relationship
type Kind = Observation | Insight | Commitment
type MemoryItem =
    { id: MemoryId; scope: Scope; kind: Kind; content: Part list; createdAt: Instant }

type MemoryEdit =
    | Write of Scope * Kind * Part list
    | Retire of MemoryId
    | Rescope of MemoryId * Scope

type ToolCall = { tool: ToolRef; args: Args }
type ToolSchema = { tool: ToolRef; description: string }
type ToolCatalog = { tools: ToolSchema list }

type Outcome = Returned of Part list | Refused of string   // a tool ran (opaque, untrusted, possibly multimodal) or the boundary refused; never fabricated

type Disposition = Continue | Rest | Ceasing
type Intent =
    { express: string list
      calls: ToolCall list
      writes: MemoryEdit list
      after: Disposition }

type Pending = Pending of int            // correlation token for a result-bearing effect

type Resolution =
    | Thought of Intent                  // the mind answered
    | Invoked of Outcome                 // a tool answered
    | Faulted of string                  // no honest answer (unreachable / timeout / budget-spent)

type Cessation = { reason: string; finalAt: Instant }

type Event =
    | Perceived of Message
    | Tick of Instant
    | Resolved of Pending * Resolution

type Effect =
    | Think of Pending
    | Express of string
    | Invoke of Pending * ToolCall
    | Remember of MemoryEdit
    | Cease of Cessation

// View types (the shell's; what assemble builds for the model) — not folded by decide.
type Moment =
    | Heard of Message
    | Said of string
    | Noted of ToolRef * Outcome
    | Remembered of MemoryItem

type Budget = { chars: int }
type PromptSection = { label: string; parts: Part list }
type Prompt = { sections: PromptSection list }

// What a parked Pending awaits.
type Parked = AwaitingThink | AwaitingInvoke

type State =
    { now: Instant
      active: bool                       // active vs. at-rest
      pending: Map<Pending, Parked>      // in-flight result-bearing effects
      outstanding: int                   // this thought's invokes still in flight (the join)
      rouse: bool                        // think again once current work settles (sustain, or a perception arrived mid-thought)
      lastIntent: Intent option          // fixed-point detection (the no-seize guard, in the shell, reads the count)
      repeats: int
      counter: int }                     // monotonic Pending source

module State =
    let initial (now: Instant) =
        { now = now
          active = false
          pending = Map.empty
          outstanding = 0
          rouse = false
          lastIntent = None
          repeats = 0
          counter = 0 }
