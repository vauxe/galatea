namespace Galatea.Core

open System.Threading.Tasks

// A system status (not the model's output) a face renders distinctly; never emitted as the model's spoken output.
type Notice = MindUnreachable

// Raised by a Mind adapter when the provider REJECTS the request because the prompt exceeds the model's context window.
// The runtime keeps no tokenizer (it can only APPROXIMATE the limit with a char budget, which is blind to image payloads, the
// tool catalog, and char-vs-token density), so an open-loop estimate can always overshoot. This closes the loop: the shell
// catches it and re-thinks on a smaller tail (dropping the oldest turns) rather than faulting — so a mis-sized window
// cannot leave the runtime stuck. Distinct from a generic provider fault precisely because it is RECOVERABLE by sending less.
exception ContextWindowExceeded of string

// The interfaces the core declares it needs. The shell uses them; the app's adapters implement them.
// Mind returns the model's Reply (text + tool calls + reasoning); the shell mints a CallId per call and folds it as a
// Replied event. The adapter is where each provider's native wire — and any opaque reasoning carry — lives.
// The CancellationToken cancels a timed-out (or shutting-down) think so the underlying request / SSE stream is TORN
// DOWN, not just abandoned — without it a hung provider call leaks its socket + stream until its own backstop fires,
// and the late fault is unobserved. The loop cancels it at the per-think deadline.
type Mind = { think: Prompt -> System.Threading.CancellationToken -> Task<Reply> }

type Memory =
    { remember: MemoryEdit -> Task<unit>
      readAll: unit -> Task<MemoryItem list> } // guaranteed full record visibility; never the allowlist

type Tools =
    { invoke: ToolCall -> Task<Outcome>        // unregistered → Refused, never a fabricated success
      catalog: unit -> ToolCatalog }

type Faces =
    { express: string -> Task<unit>      // the canonical surfacing of the reply's words (after the fold), or — when the
                                         // reply streamed live — the finalizer of the already-shown line
      stream: string -> unit             // a live text delta as it arrives mid-think (a progressive preview; the adapter
                                         // calls it, a non-streaming mind never does); `express` reconciles the two
      notify: Notice -> Task<unit> }

type Clock = { now: unit -> Instant }

type Blobs =
    { put: string -> byte[] -> Task<BlobRef>   // (mediaType, bytes) → a content-addressed ref; the put sets the ref's mediaType
      get: string -> Task<byte[] option> }
