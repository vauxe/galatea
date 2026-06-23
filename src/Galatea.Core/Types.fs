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
    | Revise of Part list                 // revise her standing self in place — the one reserved, named entry, superseded (not appended), furnished unconditionally by name
    | Retire of MemoryId

type ToolCall = { tool: ToolRef; args: Args }
type ToolSchema = { tool: ToolRef; description: string }
type ToolCatalog = { tools: ToolSchema list }

type Outcome = Returned of Part list | Refused of string   // a tool ran (opaque, untrusted, possibly multimodal) or the boundary refused; never fabricated

type Cadence =                           // the close of this thought
    | Continue                           // carry on — sustain the next think
    | Rest of Instant option             // come to rest; Some t arms her own next rousing at t (her sole own-time, self-scheduled), None rests until perceived (not a temperament — there is no slot for one)
type Intent =
    { express: string list
      calls: ToolCall list
      writes: MemoryEdit list
      after: Cadence }

type Pending = Pending of int            // correlation token for a result-bearing effect

type Resolution =
    | Thought of Intent                  // the mind answered
    | Invoked of ToolRef * Outcome       // a tool answered — carries WHICH tool, so the ledger self-attributes the result (no out-of-band map); a tool that gives no answer is an Invoked Refused, never a Faulted
    | Faulted of string                  // her MIND gave no honest answer (unreachable / timeout, or the stall reflex on a byte-identical loop) — never a tool

type Event =
    | Perceived of Message
    | Woke of Instant                    // her own appointed time arrived (a Wake came due) — she rouses on her own clock, no external stir
    | Resolved of Pending * Resolution

type Effect =
    | Think of Pending                   // the engine: call the model — her deliberative cognition (result-bearing)
    | Invoke of Pending * ToolCall       // the one opaque world door (result-bearing)
    | Express of string                  // her voice (fire-and-forget)
    | Remember of MemoryEdit             // author her self (fire-and-forget)
    | Wake of Instant                    // arm her own next rousing (a Woke at that Instant) — fire-and-forget, her self-scheduled own-time

// View types (the shell's; what assemble builds for the model) — not folded by decide.
type Moment =
    | Heard of Message
    | Said of string
    | Noted of ToolRef * Outcome   // a memory she read comes back THROUGH recall as a Noted, so there is no separate "Remembered"
    | Compressed of Part list      // older tail the body autonomically condensed when the window filled — lossless underneath (recall reaches the verbatim source); never produced by decide, only by the shell's compress reflex

type Budget = { chars: int }
type PromptSection = { label: string; parts: Part list }
type Prompt = { sections: PromptSection list }

// What a parked Pending awaits.
type Parked = AwaitingThink | AwaitingInvoke

type State =
    { pending: Map<Pending, Parked>      // in-flight result-bearing effects; the join is the count of AwaitingInvoke here
      rouse: bool                        // think again once current work settles (sustain, or a perception arrived mid-thought)
      fixedPoint: (Intent * int) option  // the cognition's fixed point: her last sustained Intent + its in-a-row repeat count (None = none); one field, so they can't drift. decide compares it (speak-once); the stall guard reads .repeats.
      minted: int }                      // monotonic Pending source — how many have been minted
    // wall-clock is the shell's (the Woke carries it for wake-disarm); decide never reads it, so it is not stored.
    // at-rest ⟺ nothing in flight — derived, never stored (one truth, so the two can't drift out of sync).
    member this.active = not (Map.isEmpty this.pending)
    // the stall count: extra consecutive repeats of her current sustained thought (0 = seen once / no fixed point).
    member this.repeats = match this.fixedPoint with Some(_, k) -> k | None -> 0

module State =
    let initial =
        { pending = Map.empty
          rouse = false
          fixedPoint = None
          minted = 0 }
