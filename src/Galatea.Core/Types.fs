namespace Galatea.Core

// The kernel algebra. The design and its rationale live in ARCHITECTURE.md § The algebra;
// this file is the types it specifies, nothing more.

type Instant = Instant of int64          // epoch ms; the shell stamps it, the core only carries it
type Sender = Sender of string           // who reached the loop: a person, a peer instance, or the clock (Sender "clock") — opaque; the core never branches on which
type MemoryId = MemoryId of string
type ToolRef = ToolRef of string
type Args = Args of string               // opaque, schema-checked at the boundary

// The loop's handle for a TOOL call. The shell mints it (monotonic) when it forms the reply event; the core only reads
// it. Stored in the events and the projected record, so recovery just reads it back (the counter resumes past the max).
// Pairs an Invoke with its Answered, and a Call block with its Result. Never a provider id; never carried for a Think
// (cognition is serial — one model call in flight, so it needs no handle).
type CallId = CallId of int

type BlobRef = { hash: string; mediaType: string }   // a content-addressed reference; bytes live behind the Blobs port

type ToolCall = { tool: ToolRef; args: Args }
type ToolSchema = { tool: ToolRef; description: string }
type ToolCatalog = { tools: ToolSchema list }

// The content atom — the mainstream API's own typed blocks; shared by events (what was said) and the projected record
// (a Call and its Result co-located by the shared CallId). Text/Image are the modalities; Call/Result are the tool
// round-trip. A perception or a memory uses only Text/Image; a reply adds Call; the projected Tool turn adds Result.
type Block =
    | Text of string
    | Image of BlobRef                                 // bytes behind the Blobs port
    | Call of CallId * ToolRef * Args                  // a tool the model invoked (CallId = the shell's mint)
    | Result of CallId * ToolRef * Outcome             // its answer, co-located with the Call by the shared CallId
and Outcome =
    | Returned of Block list                           // a tool ran (opaque, untrusted, possibly multimodal Text/Image)
    | Refused of string                                // the boundary refused, or the tool gave no usable answer — never fabricated

type MemoryItem =
    { id: MemoryId; content: Block list; createdAt: Instant }   // the grown self; the constitution is a separate seeded given, never a memory item
type MemoryEdit =
    | Write of Block list                 // append a grown memory — the constitution is structurally un-authorable by the mind
    | Revise of Block list                // revise the standing self in place — the one reserved, named entry, superseded (not appended), furnished unconditionally by name
    | Retire of MemoryId
// Memory is reached entirely through tools (remember / revise / retire): the kernel knows nothing of it. MemoryItem /
// MemoryEdit are the Memory port's vocabulary, constructed by the tool handlers, never folded by decide.

// The model's reply, as the Mind port returns it — before the shell mints CallIds and forms the Replied event.
type Reply =
    { say: string                         // the assistant's text (the words the shell surfaces)
      calls: ToolCall list                // tool calls, in order; the shell mints a CallId for each
      reasoning: string option }          // the model's verbatim reasoning (opaque; None where the provider returns none)

// The kernel — the events decide folds. Each result-bearing return is its own case; only a tool call carries a CallId
// (parallel correlation). The serial Think's reply and fault carry none.
type Event =
    | Perceived of Sender * Block list    // the world reached the loop: a person, a peer, or the clock when a wake comes due (Text / Image)
    | Replied of Block list * string option   // the in-flight Think replied: content blocks (Text / Image / Call) + the model's verbatim reasoning string
    | Answered of CallId * Outcome        // a tool call (that CallId) resolved — discharges the join
    | Faulted of string                   // the Think gave NO honest answer (unreachable, a classifier refusal, the stall reflex) — rest + a notice, never a fabricated reply

type Effect =
    | Think                               // call the model (serial — no id): the deliberative cognition
    | Invoke of CallId * ToolRef * Args   // run ONE tool (memory / own-time / recall / the world / spawn — all tools), correlated by CallId
// An Effect is a dispatch decide must correlate (Think → Replied/Faulted, Invoke → Answered). Speaking has no result to
// fold, so it is NOT an effect — the shell surfaces the reply's text (gated by the stall reflex). Memory and own-time
// are tools behind Invoke, never effects; there is no Cease — stopping is resting.

// The record — the model-facing VIEW assemble projects from the Event ledger (Role/Turn group Blocks into native
// messages); never folded by decide.
type Role = User of Sender | Assistant | Tool   // the mainstream API's own roles — User carries the sender the API lacks
type Turn =
    { role: Role
      content: Block list
      reasoning: string option }          // assistant turns only: the model's verbatim reasoning STRING — opaque to the kernel, replayed to the same model where required, dropped on any model/credential change

type Budget = { chars: int }
// The view assemble furnishes for one model call. Structured, not a flattened text blob: the adapter renders `system`
// verbatim into the provider's system field, `recent` into native multi-turn messages (each Call block to a native
// tool-call, each Result to its native tool-result, paired by the shared CallId), and `catalog` into native tool
// definitions. Drawing the boundary at the model's native (messages + tools) interface — not a re-invented text wire —
// is the derivation's "one interpreter table" (ARCHITECTURE § The standing frame) made faithful.
type Prompt =
    { system: Block list     // the complete, already-framed standing frame (constitution + standing self), or the autonomic-compress directive — rendered verbatim into the system field
      recent: Turn list      // the budget-trimmed recent tail, projected from the ledger; the adapter lays it out as native turns
      catalog: ToolCatalog } // the tools offerable this turn → native tool definitions; empty for the autonomic compress (which only condenses to text)

type State =
    { thinking: bool                          // a Think is in flight (serial — at most one); set when decide emits Think, cleared on its Replied/Faulted
      awaiting: Set<CallId>                    // tool calls in flight; the join is complete when this empties
      rouse: bool                              // think again once current work settles (a reply called tools, or a perception arrived mid-thought)
      fixedPoint: ((string * ToolCall list) * int) option }   // the cognition's fixed point: the last reply's (say, calls) + its in-a-row repeat count (None = none); the stall reflex compares it
    // wall-clock is the shell's; decide never reads it, so it is not stored. The CallId counter is the shell's (it mints
    // when forming events), so it is not stored either. at-rest ⟺ nothing in flight — derived, never stored.
    member this.active = this.thinking || not (Set.isEmpty this.awaiting)
    // the stall count: extra consecutive repeats of the current reply (0 = seen once / no fixed point).
    member this.repeats = match this.fixedPoint with Some(_, k) -> k | None -> 0

module State =
    let initial =
        { thinking = false
          awaiting = Set.empty
          rouse = false
          fixedPoint = None }
