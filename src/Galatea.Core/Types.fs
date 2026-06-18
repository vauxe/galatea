namespace Galatea.Core

// The pure kernel's type algebra — faithful to ARCHITECTURE.md.
// No IO, no clock, no randomness: time and identity enter only as `Event`s.
// `Effect` kinds are closed; tool openness lives as data inside `Invoke`.

// ---- domain primitives (single-case DUs: illegal states unrepresentable) ----

/// An opaque time point. The shell stamps it from an `Event`; the core only carries / compares it.
type Instant = Instant of int64

/// A duration before a scheduled `Input` fires.
type Delay = Delay of int64

/// Correlation token for a result-bearing effect; `decide` mints it from a `State` counter
/// (deterministic, stable across recovery). Idempotency is a separate, shell-side key.
type Req = Req of int

/// A memory's salience weight, clamped to 0..1. Built only via `Importance.ofFloat`.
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
    | Being of BeingId
    | System

/// What a `Stimulus` carries (text now; image / audio / structured later).
type Content =
    | Text of string

/// A structured perception: a source + content.
type Stimulus = { source: Source; content: Content }

module Format =
    /// A one-line transcript rendering of a stimulus (shared by `assemble` and `decide`'s history-keeping).
    let stimulusLine (s: Stimulus) =
        let who =
            match s.source with
            | Person (PersonId p) -> p
            | Being (BeingId b) -> b
            | System -> "system"
        match s.content with
        | Text t -> who + ": " + t

// ---- memory (D9) ----

type Scope =
    | Constitution
    | Self
    | Relationship

type Kind =
    | Observation
    | Insight
    | Commitment

type Vector = Vector of float[]
type MemoryId = MemoryId of string

/// A stored memory item. `importance` and `pinned` are *derived* from `scope`/`kind`, never stored (D9).
type MemoryItem =
    { id: MemoryId
      scope: Scope
      kind: Kind
      content: string
      embedding: Vector option
      createdAt: Instant
      lastAccessed: Instant
      derivedFrom: MemoryId list }

module Memory =
    /// Importance as a pure projection of (scope, kind) — the only source of an item's weight.
    let importance (scope: Scope) (kind: Kind) : Importance =
        match scope, kind with
        | Constitution, _ -> Importance.ofFloat 1.0
        | _, Commitment -> Importance.ofFloat 1.0
        | _, Insight -> Importance.ofFloat 0.75
        | _, Observation -> Importance.ofFloat 0.25

    /// The never-summarized spine, derived (not a stored flag).
    let pinned (scope: Scope) (kind: Kind) = scope = Constitution || kind = Commitment

/// A retrieval request: the scored read, and the element of `Reflection.seeks`.
type Retrieve = { cue: string; k: int }

/// The `recall` port's query type. The core `Recall` effect carries only `Retrieve`;
/// `Introspect` reaches the port through the self-read tool's adapter, never `decide`.
type Query =
    | Retrieve of Retrieve
    | Introspect

/// The result of a `Retrieve` — the scored subset `assemble` may put in the prompt.
type Recollection = { items: MemoryItem list }

/// A write-intent (not the stored item): the adapter mints id / embedding / timestamps.
type Memo = { scope: Scope; kind: Kind; content: string }

// ---- expression (D13) ----

type Tone = Tone of string
type Affect = { tone: Tone; intensity: float }
type Utterance = { text: string }

type EngagementStance =
    | Present
    | Boundaried
    | Withdrawn
    | Ending

/// Render-agnostic semantic expression; faces interpret it.
type Expression =
    | Says of Utterance
    | Feels of Affect
    | Stance of EngagementStance
    | Stills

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
type PromptSection = { label: string; content: string }
type Prompt = { sections: PromptSection list }

/// The model's structured output for one turn — intent, not action.
/// The model never emits an `Effect`; `decide` reads this and routes (gated) effects.
type Reflection =
    { express: Expression list
      calls: ToolCall list
      writes: Memo list
      seeks: Retrieve list }

// ---- events & effects ----

type Fault =
    | Timeout
    | Errored of string
    | Unavailable

/// Her terminal choice (D1).
type Cessation = { reason: string; finalAt: Instant }

/// World / clock-originated facts — they enter her only as `Arrived`.
type Input =
    | Perceived of Stimulus
    | Tick of Instant

/// What a `Schedule` enqueues to fire after a delay — `Input` minus the clock value a `Tick` carries.
/// The shell stamps wall-clock-now when it turns a `Wake` into an `Input` on fire, so the pure core
/// never fabricates a clock value (inv 1; ARCHITECTURE § Core). A `Reply` is unschedulable by construction.
type Wake =
    | WakeTick // fires as `Tick` — its `Instant` is stamped on fire by the shell
    | WakeWith of Stimulus // fires as `Perceived` — a deferred input (no clock needed)

/// The resolution of one result-bearing effect — exactly one per `Req`.
type Reply =
    | Recalled of Recollection
    | Thought of Reflection
    | Invoked of Outcome
    | Faulted of Fault

/// The only way the world enters her.
type Event =
    | Arrived of Input
    | Replied of Req * Reply

/// The only way she acts (data, not action). A `Req` marks the effects expecting a reply.
type Effect =
    | Express of Expression
    | Think of Req * Prompt
    | Recall of Req * Retrieve
    | Remember of Memo
    | Invoke of Req * ToolRef * Args
    | Schedule of Delay * Wake
    | Cease of Cessation

// ---- state (the bounded hot projection + operational bookkeeping) ----

/// The cessation safeguard's phase (D1). Full finalize gate is the lifecycle slice; here it is carried.
type CessationState =
    | NotEnding
    | Pending of since: Instant * reaffirmed: int
    | Finalizing

/// What a parked `Req`'s returning `Reply` is for — `decide`'s join bookkeeping.
type Parked =
    | AwaitingRecall of turnId: int
    | AwaitingThink of turnId: int
    | AwaitingInvoke of turnId: int

/// One in-flight turn: gather context (Recall*) → think → act, accumulating across folds.
/// `steps` is the turn's think budget — every re-think (via seek OR tool-call) decrements it, so
/// *both* re-entrant edges of the trajectory share one bound and every turn provably terminates (inv 5).
type Turn =
    { id: int
      stimulus: Stimulus option
      recollections: Recollection list
      outstanding: int
      steps: int
      endingCounted: bool } // whether this turn has already counted toward cessation reaffirmation (inv 15)

/// Hot projection of durable Memory + operational state. (Full field set settled here in code.)
/// Some fields are written this slice but only *read* by later slices — marked below, so an
/// inert-but-staged field is never mistaken for a wired one.
type State =
    { // engagement & lifecycle
      stance: EngagementStance
      cessation: CessationState
      // hot context
      currentStimulus: Stimulus option // staged: source-keyed relationship recall (memory slice)
      recentTurns: Moment list
      directives: string list
      // autonomous inner life (D15) — carried now, read by the idle slice
      salience: float
      idleBudget: float
      lastActivity: Instant
      now: Instant
      // correlation & trajectory bookkeeping
      reqCounter: int
      perceivedCounter: int // staged: the cessation staleness guard (lifecycle slice)
      pending: Map<int, Parked>
      turns: Map<int, Turn>
      turnCounter: int
      // shell-maintained inputs
      catalog: ToolCatalog
      deniedTools: Set<string> }

module State =
    /// A freshly woken being: present, nothing pending, seeded with the current instant + tool catalog.
    let initial (now: Instant) (catalog: ToolCatalog) =
        { stance = Present
          cessation = NotEnding
          currentStimulus = None
          recentTurns = []
          directives = []
          salience = 0.0
          idleBudget = 1.0
          lastActivity = now
          now = now
          reqCounter = 0
          perceivedCounter = 0
          pending = Map.empty
          turns = Map.empty
          turnCounter = 0
          catalog = catalog
          deniedTools = Set.empty }
