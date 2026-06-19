namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

/// A shell-emitted system line (wake / status), rendered distinctly as not-her — never her voice, never in her
/// prompt, never an `Express`.
type Notice = { text: string }

// The ports the core needs. Adapters implement these and are swappable.

type Mind = Prompt -> Task<Intent>

/// Multimodal content → a vector for relevance recall: a `Part` list (text + image refs) embedded into one
/// vector space, so a text query and an image match by meaning. `None` on any failure (unconfigured /
/// unreachable / off-spec / empty): recall then degrades to recency + importance, never crashes.
type Embedder = Part list -> Task<Vector option>

type Memory =
    { recall: Query -> Task<Recollection>
      remember: string -> Memo -> Task<unit> } // the shell passes a deterministic write-id, so a tail-replayed Remember overwrites rather than duplicates

/// Content-addressed store for perceived media: bytes live here, never in the ledger / State (only the `Blob`
/// ref does). `put` returns the ref (its hash is the key → dedup + idempotent replay); `get` fetches the bytes
/// for the Mind adapter to render natively, `None` when absent → an honest `[image unavailable]`.
type Blobs =
    { put: string -> byte[] -> Task<Blob> // mediaType -> bytes -> reference
      get: string -> Task<byte[] option> } // hash -> bytes

type Tools =
    { invoke: ToolRef -> Args -> Task<Outcome>
      catalog: unit -> ToolCatalog }

type Faces =
    { express: Expression -> Task<unit>
      notify: Notice -> Task<unit> }

type Clock =
    { now: unit -> Instant } // wall-clock for stamping a firing Tick + the cessation seal — shell-only, never the core
