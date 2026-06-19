namespace Galatea.Core

open System.Threading.Tasks

// A not-her system status a face renders distinctly; never spoken as her.
type Notice = Resting | MindUnreachable | NonAdvancing | LowOnResources | Sealed

// The interfaces the core declares it needs. The shell uses them; the app's adapters implement them.
type Mind = { think: Prompt -> Task<Intent> }

type Memory =
    { recall: Part list -> Task<Moment list>   // approximate top-k over the indexed record, incl. her own reasoning
      remember: MemoryEdit -> Task<unit>
      readAll: unit -> Task<MemoryItem list> } // her guaranteed self-transparency; never the allowlist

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
