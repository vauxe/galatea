namespace Galatea.Core

// The kernel algebra. The design and its rationale live in ARCHITECTURE.md;
// this file is the types it specifies, nothing more.

type Instant = Instant of int64          // epoch ms; the shell stamps it, the core only carries it
type Sender = Sender of string           // who reached her: a person or a peer being — opaque; the body never branches on which
type MemoryId = MemoryId of string
type ToolRef = ToolRef of string
type Args = Args of string               // opaque, schema-checked at the boundary

type BlobRef = { hash: string; mediaType: string }   // a content-addressed reference; bytes live behind the Blobs port
type Part = Text of string | Image of BlobRef
type Message = { source: Sender; content: Part list }

type MemoryItem =
    { id: MemoryId; content: Part list; createdAt: Instant }   // her grown self; the constitution is a separate seeded given, never a memory item

type MemoryEdit =
    | Write of Part list                  // memory holds ONLY her grown self — the constitution is structurally un-authorable by her
    | WriteStanding of Part list          // her reserved, named standing self — one entry, superseded in place, furnished unconditionally by name
    | Retire of MemoryId

type ToolCall = { tool: ToolRef; args: Args }
type ToolSchema = { tool: ToolRef; description: string }
type ToolCatalog = { tools: ToolSchema list }

type Outcome = Returned of Part list | Refused of string   // a tool ran (opaque, untrusted, possibly multimodal) or the boundary refused; never fabricated

type Disposition = Continue | Rest | Ceasing
type Intent =
    { express: string list
      calls: ToolCall list
      writes: MemoryEdit list
      branches: string list             // parallel cognition: focused angles she wants thought CONCURRENTLY, blind to each other, then synthesized; [] = none
      wake: Instant option              // own-time scheduling: arm a future occasion (an absolute Instant) to return to a thing later; None = no arming
      after: Disposition }

type Pending = Pending of int            // correlation token for a result-bearing effect

type Resolution =
    | Thought of Intent                  // the mind answered
    | Invoked of Outcome                 // a tool answered
    | Branched of string * string        // a focused branch answered: (angle, its conclusion) — self-describing, so the ledger event needs no shell-side map to classify it
    | Faulted of string                  // no honest answer (unreachable / timeout, or the no-seize reflex on a byte-identical loop)

type Cessation = { reason: string; finalAt: Instant }

type Event =
    | Perceived of Message
    | Tick of Instant
    | Resolved of Pending * Resolution

type Effect =
    | Think of Pending
    | Express of string
    | Invoke of Pending * ToolCall
    | Branch of Pending * string         // a focused, concurrent Think on one angle (the string) — result-bearing, joined with the thought's invokes
    | Remember of MemoryEdit
    | Wake of Instant                    // arm a durable future occasion (a Tick at that Instant) — fire-and-forget, the only timer beyond the heartbeat
    | Cease of Cessation

// View types (the shell's; what assemble builds for the model) — not folded by decide.
type Moment =
    | Heard of Message
    | Said of string
    | Noted of ToolRef * Outcome
    | Considered of string * string      // a focused branch's (angle, conclusion) folded back for her to synthesize
    | Remembered of MemoryItem

type Budget = { chars: int }
type PromptSection = { label: string; parts: Part list }
type Prompt = { sections: PromptSection list }

// What a parked Pending awaits.
type Parked = AwaitingThink | AwaitingInvoke | AwaitingBranch

type State =
    { now: Instant
      pending: Map<Pending, Parked>      // in-flight result-bearing effects; the join is the count of AwaitingInvoke/AwaitingBranch here
      rouse: bool                        // think again once current work settles (sustain, or a perception arrived mid-thought)
      streak: (Intent * int) option      // fixed-point detection: her last sustained Intent + its in-a-row repeat count (None = none); one field, so they can't drift. decide compares it (speak-once); the no-seize guard reads .repeats.
      counter: int }                     // monotonic Pending source
    // at-rest ⟺ nothing in flight — derived, never stored (one truth, so the two can't drift out of sync).
    member this.active = not (Map.isEmpty this.pending)
    // the no-seize count: extra consecutive repeats of her current sustained thought (0 = seen once / no streak).
    member this.repeats = match this.streak with Some(_, k) -> k | None -> 0

module State =
    let initial (now: Instant) =
        { now = now
          pending = Map.empty
          rouse = false
          streak = None
          counter = 0 }
