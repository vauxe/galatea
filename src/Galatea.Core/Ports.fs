namespace Galatea.Core

open System.Threading.Tasks

// A system status (not the model's output) a face renders distinctly; never emitted as the model's spoken output.
type Notice = MindUnreachable | NonAdvancing

// The interfaces the core declares it needs. The shell uses them; the app's adapters implement them.
// Mind returns the model's Reply (text + tool calls + reasoning); the shell mints a CallId per call and folds it as a
// Replied event. The adapter is where each provider's native wire — and any opaque reasoning carry — lives.
type Mind = { think: Prompt -> Task<Reply> }

type Memory =
    { remember: MemoryEdit -> Task<unit>
      readAll: unit -> Task<MemoryItem list> } // guaranteed full self-transparency; never the allowlist

type Tools =
    { invoke: ToolCall -> Task<Outcome>        // unregistered → Refused, never a fabricated success
      catalog: unit -> ToolCatalog }

type Faces =
    { express: string -> Task<unit>
      notify: Notice -> Task<unit> }

type Clock = { now: unit -> Instant }

type Blobs =
    { put: string -> byte[] -> Task<BlobRef>   // (mediaType, bytes) → a content-addressed ref; the put sets the ref's mediaType
      get: string -> Task<byte[] option> }
