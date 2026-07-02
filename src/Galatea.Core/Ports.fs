namespace Galatea.Core

open System.Threading.Tasks

// A system status (not the model's output) rendered distinctly; never emitted as the model's spoken output.
type Notice = ModelUnavailable

// Raised by a Model adapter when the provider REJECTS the request because the prompt exceeds the model's context window.
// The runtime keeps no tokenizer (it can only APPROXIMATE the limit with a char budget, which is blind to image payloads, the
// tool catalog, and char-vs-token density), so an open-loop estimate can always overshoot. This closes the loop: the shell
// catches it and retries on a smaller tail (dropping the oldest messages) rather than failing — so a mis-sized window
// cannot leave the runtime stuck. Distinct from a generic provider error precisely because it is RECOVERABLE by sending less.
exception ContextWindowExceeded of string

// The interfaces the core declares it needs. The shell uses them; the app's adapters implement them.
// Model returns a ModelResponse (text + tool calls + reasoning); the shell derives a ToolCallId per call and folds it as a
// Reply event. The adapter is where each provider's native wire — and any opaque reasoning carry — lives.
// The CancellationToken cancels a timed-out (or shutting-down) model call so the underlying request / SSE stream is TORN
// DOWN, not just abandoned — without it a hung provider call leaks its socket + stream until its own backstop fires,
// and the late exception is unobserved. The loop cancels it at the per-model-call deadline.
type Model = { respond: Prompt -> System.Threading.CancellationToken -> Task<ModelResponse> }

type Tools =
    { call: ToolRequest -> Task<ToolOutcome>       // unregistered → Refused, never a fabricated success
      catalog: unit -> ToolCatalog }

type Ui =
    { display: string -> Task<unit>      // the canonical surfacing of the reply's words (after the fold), or — when the
                                         // reply streamed live — the finalizer of the already-shown line
      stream: string -> unit             // a live text delta as it arrives during a model call (a progressive preview; the adapter
                                         // calls it, a non-streaming model never does); `display` reconciles the two
      notify: Notice -> Task<unit> }

type Clock = { now: unit -> Instant }

type BlobStore =
    { put: string -> byte[] -> Task<BlobRef>   // (mediaType, bytes) → a content-addressed ref; the put sets the ref's mediaType
      get: string -> Task<byte[] option> }
