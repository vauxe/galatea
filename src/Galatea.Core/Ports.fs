namespace Galatea.Core

open System.Threading.Tasks

// A system status (not the model's output) rendered distinctly; never emitted as the model's spoken output.
type Notice = ModelUnavailable

// Raised by a Model adapter when the provider rejects the request for exceeding the context window; retry with less recent history.
exception ContextWindowExceeded of string

// The interfaces the core declares it needs. The shell uses them; the app's adapters implement them.
type Model =
    { respond: Prompt -> System.Threading.CancellationToken -> Task<ModelResponse> }

type Tools =
    { call: ToolRequest -> Task<ToolOutcome> // unregistered → Refused, never a fabricated success
      catalog: unit -> ToolCatalog }

type Ui =
    { display: string -> Task<unit> // the canonical surfacing of the reply's words (after the fold), or — when the
      // reply streamed live — the finalizer of the already-shown line
      stream: string -> unit // a live text delta as it arrives during a model call (a progressive preview; the adapter
      // calls it, a non-streaming model never does); `display` reconciles the two
      notify: Notice -> Task<unit> }

type Clock = { now: unit -> Instant }

type BlobStore =
    { put: string -> byte[] -> Task<BlobRef> // (mediaType, bytes) → a content-addressed ref; the put sets the ref's mediaType
      get: string -> Task<byte[] option> }
