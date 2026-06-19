namespace Galatea.Core

// The pure kernel's type algebra — faithful to ARCHITECTURE.md.
// No IO, no clock, no randomness: time and identity enter only as `Event`s.
// `Effect` kinds are closed; tool openness lives as data inside `Invoke`.

// ---- domain primitives (single-case DUs: illegal states unrepresentable) ----

/// An opaque time point. The shell stamps it from an `Event`; the core only carries / compares it.
type Instant = Instant of int64

/// Correlation token for a result-bearing effect; `decide` mints it from a `State` counter
/// (deterministic, stable across recovery). Idempotency is a separate, shell-side key.
type Req = Req of int

/// A memory's importance weight, clamped to 0..1. Built only via `Importance.ofFloat`.
type Importance = private Importance of float

module Importance =
    let ofFloat (x: float) = Importance (if x < 0.0 then 0.0 elif x > 1.0 then 1.0 else x)
    let value (Importance x) = x

type PersonId = PersonId of string
type BeingId = BeingId of string

// ---- perception ----

/// Who a `Stimulus` came from — `assemble` keys relationship memory on this.
type Source =
    | Person of PersonId
    | Being of BeingId // a peer being (D6 society); no producer until the society layer

/// A content-addressed handle to perceived binary media (D13) — a REFERENCE, never the bytes. The bytes live
/// behind the `Blobs` port (a content-addressed store); only this small ref enters the ledger / snapshot /
/// State / outbox — the same discipline that keeps embedding vectors in sidecars, applied to all big binary.
type Blob = { hash: string; mediaType: string }

/// One atom of a perception. A real message is often mixed (a photo + a question), so a `Stimulus` carries a
/// SEQUENCE of these — mirroring a multimodal model's message (a list of content blocks); `Text` is the
/// degenerate single-part case. Closed: adding `Audio`/`Video` later is a compiler-checked exhaustive update,
/// not a stringly-typed escape hatch. (First cut: text + image.)
type Part =
    | Text of string
    | Image of Blob

/// A structured perception: a source + an ordered list of parts (a plain text message is `[Text s]`).
type Stimulus = { source: Source; content: Part list }

module Format =
    /// The speaker's name, for a transcript line.
    let whoOf =
        function
        | Person (PersonId p) -> p
        | Being (BeingId b) -> b

    /// Only the words of a parts list (media dropped) — the recall cue is text, so an image-only message yields
    /// an empty cue and recall degrades to recency + importance, never a fabricated relevance.
    let textOf (parts: Part list) =
        parts |> List.choose (function Text t -> Some t | _ -> None) |> String.concat " "

    /// A part as a transcript marker: words verbatim, media as a typed `[image]` placeholder. This is the text
    /// rendering path (used beyond the native-media window and for text-only minds); native rendering keeps the
    /// `Image` part itself, resolved to bytes at the Mind boundary.
    let partMarker =
        function
        | Text t -> t
        | Image _ -> "[image]"

    /// Flatten a parts list to a transcript string (media → marker).
    let partsText (parts: Part list) = parts |> List.map partMarker |> String.concat ""

// ---- memory (D9) ----

type Scope =
    | Constitution
    | Self
    | Relationship

type MemoryKind =
    | Observation
    | Insight
    | Commitment

type Vector = Vector of float[]
type MemoryId = MemoryId of string

module Vector =
    /// Cosine similarity in [-1, 1]; 0 when either vector is empty, a length mismatch, or has zero norm — so a
    /// missing or degenerate embedding contributes no relevance rather than crashing or skewing the score.
    let cosine (Vector a) (Vector b) : float =
        if a.Length = 0 || a.Length <> b.Length then
            0.0
        else
            let mutable dot, na, nb = 0.0, 0.0, 0.0
            for i in 0 .. a.Length - 1 do
                dot <- dot + a.[i] * b.[i]
                na <- na + a.[i] * a.[i]
                nb <- nb + b.[i] * b.[i]
            if na = 0.0 || nb = 0.0 then 0.0 else dot / (sqrt na * sqrt nb)

/// A stored memory item. `importance` and `pinned` are *derived* from `scope`/`kind`, never stored (D9).
type MemoryItem =
    { id: MemoryId
      scope: Scope
      kind: MemoryKind
      content: string
      embedding: Vector option
      createdAt: Instant
      lastAccessed: Instant }

module Memory =
    /// Importance as a pure projection of (scope, kind) — the only source of an item's weight.
    let importance (scope: Scope) (kind: MemoryKind) : Importance =
        match scope, kind with
        | Constitution, _ -> Importance.ofFloat 1.0
        | _, Commitment -> Importance.ofFloat 1.0
        | _, Insight -> Importance.ofFloat 0.75
        | _, Observation -> Importance.ofFloat 0.25

    /// The never-summarized spine, derived (not a stored flag).
    let pinned (scope: Scope) (kind: MemoryKind) = scope = Constitution || kind = Commitment

    // Recall scoring (D9, tunable): relevance leads; recency and importance keep a just-written or
    // not-yet-embedded memory from being invisible to relevance search.
    let private wRelevance = 0.55
    let private wRecency = 0.15
    let private wImportance = 0.30
    let private recencyHalfLifeMs = 30.0 * 24.0 * 3600.0 * 1000.0 // ~30 days

    /// recency ∈ (0, 1], halving every `recencyHalfLifeMs` of age; clamped at the present so a backward clock
    /// skew (lastAccessed in the future) can't push it above 1.
    let recency (now: Instant) (lastAccessed: Instant) : float =
        let (Instant n) = now
        let (Instant a) = lastAccessed
        0.5 ** (max 0.0 (float (n - a)) / recencyHalfLifeMs)

    /// The recall score (D9): `wᵣ·relevance + wₙ·recency + wᵢ·importance`. relevance = cosine(cue, item
    /// embedding) when both exist (negatives floored to 0), else 0 — so an item without an embedding still
    /// surfaces via recency + importance (never invisible), and an open turn with no cue degrades to
    /// recency + importance. Pure: the `Memory` adapter ranks by this and `assemble` trusts that order.
    let recallScore (now: Instant) (cue: Vector option) (item: MemoryItem) : float =
        let relevance =
            match cue, item.embedding with
            | Some c, Some e -> max 0.0 (Vector.cosine c e)
            | _ -> 0.0
        wRelevance * relevance
        + wRecency * recency now item.lastAccessed
        + wImportance * (importance item.scope item.kind |> Importance.value)

    /// Importance-weighted forgetting (D9 — the necessary floor, so memory stays bounded, the #1 long-run risk).
    /// Pure *policy*: given the store and a soft cap, choose which items to forget — lowest `importance` first,
    /// stalest (oldest `lastAccessed`) as the tiebreaker; the spine (`pinned`) is never chosen, even when it
    /// alone exceeds the cap. Batched down to `keep` (< `softCap`) so writes don't thrash one-eviction-per-write
    /// at the cap. Returns [] while under the cap. The adapter performs the deletes; summarizing clusters into an
    /// `Insight` (via a `Think`) is a later quality refinement, not this floor.
    let evictions (softCap: int) (keep: int) (items: MemoryItem list) : MemoryItem list =
        if List.length items <= softCap then
            []
        else
            // A triggered eviction must make progress — the bound is the whole point (#1 long-run risk). Clamp a
            // mis-tuned `keep` strictly below the cap so `length - keep ≥ 1`; a non-positive cap keeps nothing
            // but the spine. So the policy is total: no parameter regime can silently leave the store unbounded.
            let keep = keep |> max 0 |> min (max 0 (softCap - 1))
            items
            |> List.filter (fun i -> not (pinned i.scope i.kind))
            |> List.sortBy (fun i ->
                let w = importance i.scope i.kind |> Importance.value
                let (Instant a) = i.lastAccessed
                w, a)
            |> List.truncate (List.length items - keep)

/// A retrieval request — the `Recall` effect's payload (the scored read that gathers a turn's context).
type Retrieval = { cue: string; k: int }

/// The `recall` port's query type. The core `Recall` effect carries only the `Retrieve` case;
/// `Introspect` reaches the port through the self-read tool's adapter, never `decide`.
type Query =
    | Retrieve of Retrieval
    | Introspect

/// The result of a `Retrieval` — the scored subset `assemble` may put in the prompt.
type Recollection = { items: MemoryItem list }

/// A write-intent (not the stored item): the adapter mints id / embedding / timestamps.
type Memo = { scope: Scope; kind: MemoryKind; content: string }

// ---- expression (D13) ----

type Utterance = { text: string }

/// Render-agnostic semantic expression; faces interpret it. A text being expresses words, and may express her
/// **ending** — her terminal choice (D1), which the runtime honors directly with `Cease`. Engagement postures
/// (boundaried / withdrawn) are NOT modelled here: those emerge in her words (and, if lasting, in what she
/// remembers) — the runtime doesn't track or police a stance she can simply speak. Structured affect and a
/// held silence stay deferred to a richer (voice/3D) face (D13), added with the face that renders them.
type Expression =
    | Says of Utterance
    | Ending

/// One entry in the bounded hot transcript — kept typed (not stringly) so roles aren't conflated.
type Moment =
    | Heard of Stimulus // a stimulus arrived
    | Said of Utterance // she spoke
    | Noted of string // a tool outcome / failure / refusal — opaque, from the shell boundary

// ---- tools (open data inside Invoke) ----

type ToolRef = ToolRef of string

/// Opaque to the core; schema-checked at the `Tools` boundary (shell).
type Args = Args of string

/// Opaque tool / delegation result.
type Outcome = Outcome of string

type ToolCall = { tool: ToolRef; args: Args }
type ToolSchema = { tool: ToolRef; description: string }
type ToolCatalog = { tools: ToolSchema list }

// ---- cognition turn (the model proposes; `decide` disposes) ----

/// A structured, layered prompt (D10). The `Mind` adapter renders it to the wire.
/// A media-capable prompt section (D13): text-only sections are `[Text s]`; the transcript may carry native
/// `Image` parts within the media window. The Mind adapter resolves image refs to provider blocks at the boundary.
type PromptSection = { label: string; parts: Part list }
type Prompt = { sections: PromptSection list }

/// The model's structured output for one turn — her proposed **intent, not action** (hence the name).
/// The model never emits an `Effect`; `decide` reads this and routes (gated) effects.
type Intent =
    { express: Expression list
      calls: ToolCall list
      writes: Memo list }

// ---- events & effects ----

/// Her terminal choice (D1).
type Cessation = { reason: string; finalAt: Instant }

/// World / clock-originated facts — they enter her only as `Arrived`.
type Input =
    | Perceived of Stimulus
    | Tick of Instant // time: the standing heartbeat (its `Instant` is stamped by the shell on fire)

/// The resolution of one result-bearing effect — exactly one per `Req`.
type Reply =
    | Recalled of Recollection
    | Thought of Intent
    | Invoked of Outcome
    | Faulted of string // that effect failed — the reason (e.g. "timeout"), kept for the ledger/trace; `decide` treats any fault uniformly, never branching on it

/// The only way the world enters her.
type Event =
    | Arrived of Input
    | Replied of Req * Reply

/// The only way she acts (data, not action). A `Req` marks the effects expecting a reply.
type Effect =
    | Express of Expression
    | Think of Req * Prompt
    | Recall of Req * Retrieval
    | Remember of Memo
    | Invoke of Req * ToolRef * Args
    | Cease of Cessation

// ---- state (the bounded hot projection + operational bookkeeping) ----

/// What a parked `Req`'s returning `Reply` is for — `decide`'s join bookkeeping.
type Parked =
    | AwaitingRecall of turnId: int
    | AwaitingThink of turnId: int
    | AwaitingInvoke of turnId: int

/// One in-flight turn: gather context (Recall) → think → act, accumulating across folds.
/// `steps` is the turn's think budget — every re-think (after a tool-call round) decrements it, so a
/// runaway model cannot loop and every turn provably terminates (inv 5).
type Turn =
    { id: int
      recollections: Recollection list
      outstanding: int
      steps: int
      isOpen: bool } // an idle occasion (D15) — `assemble` frames it openly; a stimulus turn is engaged (false)

/// Hot projection of durable Memory + operational state. (Full field set settled here in code.)
/// Some fields are written this slice but only *read* by later slices — marked below, so an
/// inert-but-staged field is never mistaken for a wired one.
type State =
    { // hot context
      recentTurns: Moment list
      // idle (D15, minimal) — the occasion to think on her own + a cost bound; what she thinks is emergent
      idleBudget: float
      lastActivity: Instant
      now: Instant
      // correlation & trajectory bookkeeping
      reqCounter: int
      pending: Map<int, Parked>
      turns: Map<int, Turn>
      turnCounter: int
      // shell-maintained input
      catalog: ToolCatalog }

module State =
    /// A freshly woken being: nothing pending, seeded with the current instant + tool catalog.
    let initial (now: Instant) (catalog: ToolCatalog) =
        { recentTurns = []
          idleBudget = 1.0
          lastActivity = now
          now = now
          reqCounter = 0
          pending = Map.empty
          turns = Map.empty
          turnCounter = 0
          catalog = catalog }
