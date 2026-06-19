namespace Galatea.Core

// The pure kernel's type algebra. No IO, no clock, no randomness: time and identity enter only as `Event`s.
// `Effect` kinds are closed; tool openness lives as data inside `Invoke`.

// ---- domain primitives (single-case DUs: illegal states unrepresentable) ----

/// An opaque time point. The shell stamps it from an `Event`; the core only carries / compares it.
type Instant = Instant of int64

/// A result-bearing effect's correlation token, minted from a `State` counter (deterministic across recovery).
type Req = Req of int

/// A memory's importance weight, clamped to 0..1.
type Importance = private Importance of float

module Importance =
    let ofFloat (x: float) = Importance (if x < 0.0 then 0.0 elif x > 1.0 then 1.0 else x)
    let value (Importance x) = x

type PersonId = PersonId of string
type BeingId = BeingId of string

// ---- perception ----

type Source =
    | Person of PersonId
    | Being of BeingId // a peer being; no producer until the society layer

/// A content-addressed handle to perceived media — a reference, never the bytes. The bytes live behind the
/// `Blobs` port; only this small ref enters the ledger / snapshot / State / outbox (as for embedding vectors).
type Blob = { hash: string; mediaType: string }

/// One atom of a perception. A message is often mixed (a photo + a question), so a `Stimulus` carries a list
/// of these — mirroring a multimodal model's content blocks; `Text` is the single-part case. Closed: an
/// `Audio`/`Video` arm later is compiler-forced.
type Part =
    | Text of string
    | Image of Blob

type Stimulus = { source: Source; content: Part list }

module Format =
    let whoOf =
        function
        | Person (PersonId p) -> p
        | Being (BeingId b) -> b

    /// A part as a transcript marker: words verbatim, media as `[image]` (the text path; native rendering keeps
    /// the `Image` part, resolved to bytes at the Mind boundary).
    let partMarker =
        function
        | Text t -> t
        | Image _ -> "[image]"

    let partsText (parts: Part list) = parts |> List.map partMarker |> String.concat ""

// ---- memory ----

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
    /// Cosine similarity in [-1, 1]; 0 on an empty/length-mismatched/zero-norm vector — a degenerate embedding
    /// contributes no relevance rather than crashing or skewing the score.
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

/// A stored memory item. `content` is multimodal (text + image refs); `importance` and `pinned` are derived
/// from `scope`/`kind`, never stored.
type MemoryItem =
    { id: MemoryId
      scope: Scope
      kind: MemoryKind
      content: Part list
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

    /// The never-summarized spine.
    let pinned (scope: Scope) (kind: MemoryKind) = scope = Constitution || kind = Commitment

    // Recall weights (tunable): relevance leads; recency + importance keep a just-written or not-yet-embedded
    // memory from being invisible to relevance search.
    let private wRelevance = 0.55
    let private wRecency = 0.15
    let private wImportance = 0.30
    let private recencyHalfLifeMs = 30.0 * 24.0 * 3600.0 * 1000.0 // ~30 days

    /// recency ∈ (0, 1], halving every `recencyHalfLifeMs`; clamped at the present so a future `lastAccessed`
    /// (backward clock skew) can't exceed 1.
    let recency (now: Instant) (lastAccessed: Instant) : float =
        let (Instant n) = now
        let (Instant a) = lastAccessed
        0.5 ** (max 0.0 (float (n - a)) / recencyHalfLifeMs)

    /// `wᵣ·relevance + wₙ·recency + wᵢ·importance`. relevance = cosine(cue, embedding) when both exist (negatives
    /// floored), else 0 — so an unembedded item still surfaces, and an empty cue degrades to recency + importance.
    let recallScore (now: Instant) (cue: Vector option) (item: MemoryItem) : float =
        let relevance =
            match cue, item.embedding with
            | Some c, Some e -> max 0.0 (Vector.cosine c e)
            | _ -> 0.0
        wRelevance * relevance
        + wRecency * recency now item.lastAccessed
        + wImportance * (importance item.scope item.kind |> Importance.value)

    /// Importance-weighted forgetting (the floor that keeps memory bounded). Pure policy: forget lowest
    /// `importance` first, stalest `lastAccessed` as tiebreaker; the spine (`pinned`) is never chosen. Batched
    /// down to `keep` so writes don't thrash at the cap; [] while under the cap.
    let evictions (softCap: int) (keep: int) (items: MemoryItem list) : MemoryItem list =
        if List.length items <= softCap then
            []
        else
            // A triggered eviction must make progress: clamp `keep` strictly below the cap so `length - keep ≥ 1`
            // (a non-positive cap keeps only the spine), so no parameter regime leaves the store unbounded.
            let keep = keep |> max 0 |> min (max 0 (softCap - 1))
            items
            |> List.filter (fun i -> not (pinned i.scope i.kind))
            |> List.sortBy (fun i ->
                let w = importance i.scope i.kind |> Importance.value
                let (Instant a) = i.lastAccessed
                w, a)
            |> List.truncate (List.length items - keep)

/// The `Recall` effect's payload — the scored read that gathers a turn's context. The cue is the full
/// perceived content (text + image refs), embedded multimodally by the adapter; empty for an open idle turn.
type Retrieval = { cue: Part list; k: int }

/// The `recall` port's query. The `Recall` effect carries only `Retrieve`; `Introspect` reaches the port
/// through the self-read tool's adapter, never `decide`.
type Query =
    | Retrieve of Retrieval
    | Introspect

type Recollection = { items: MemoryItem list }

/// A write-intent (not the stored item): the adapter mints id / embedding / timestamps. `content` is multimodal
/// (text + image refs she references from her context).
type Memo = { scope: Scope; kind: MemoryKind; content: Part list }

// ---- expression ----

type Utterance = { text: string }

/// Render-agnostic semantic expression; faces interpret it. A text being expresses words, and may express her
/// `Ending` — her terminal choice, honored directly with `Cease`. Postures (boundaried / withdrawn) emerge in
/// her words, not here; structured affect / held silence are deferred to the face that renders them.
type Expression =
    | Says of Utterance
    | Ending

/// One entry in the bounded hot transcript — typed so roles aren't conflated.
type Moment =
    | Heard of Stimulus
    | Said of Utterance
    | Noted of string // a tool outcome / failure, opaque, from the shell boundary

// ---- tools (open data inside Invoke) ----

type ToolRef = ToolRef of string

/// Opaque to the core; schema-checked at the `Tools` boundary.
type Args = Args of string

/// Opaque tool / delegation result.
type Outcome = Outcome of string

type ToolCall = { tool: ToolRef; args: Args }
type ToolSchema = { tool: ToolRef; description: string }
type ToolCatalog = { tools: ToolSchema list }

// ---- cognition turn (the model proposes; `decide` disposes) ----

/// A layered prompt the `Mind` adapter renders to the wire. A section is `[Text s]` for text; the transcript
/// may carry native `Image` parts (resolved to provider blocks at the boundary).
type PromptSection = { label: string; parts: Part list }
type Prompt = { sections: PromptSection list }

/// The model's structured output for one turn — intent, not action. `decide` reads it and routes effects.
type Intent =
    { express: Expression list
      calls: ToolCall list
      writes: Memo list }

// ---- events & effects ----

type Cessation = { reason: string; finalAt: Instant }

/// World / clock facts — they enter her only as `Arrived`.
type Input =
    | Perceived of Stimulus
    | Tick of Instant // the standing heartbeat; its `Instant` is stamped by the shell

/// The resolution of one result-bearing effect — exactly one per `Req`.
type Reply =
    | Recalled of Recollection
    | Thought of Intent
    | Invoked of Outcome
    | Faulted of string // that effect failed; `decide` treats any fault uniformly, never branching on the reason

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

// ---- state ----

/// What a parked `Req`'s returning `Reply` is for — `decide`'s join bookkeeping.
type Parked =
    | AwaitingRecall of turnId: int
    | AwaitingThink of turnId: int
    | AwaitingInvoke of turnId: int

/// One in-flight turn: gather context (Recall) → think → act, across folds. `steps` is the think budget — each
/// re-think decrements it, so a runaway model can't loop and every turn terminates.
type Turn =
    { id: int
      recollections: Recollection list
      outstanding: int
      steps: int
      isOpen: bool } // an idle occasion (open framing) vs a stimulus turn (false)

/// Hot projection of durable Memory + operational state.
type State =
    { recentTurns: Moment list
      idleBudget: float // the occasion to think on her own + a cost bound; what she thinks is emergent
      lastActivity: Instant
      now: Instant
      reqCounter: int
      pending: Map<int, Parked>
      turns: Map<int, Turn>
      turnCounter: int
      catalog: ToolCatalog } // shell-maintained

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
