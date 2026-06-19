namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

/// A shell-emitted system line (wake / status), rendered distinctly as not-her. Never her voice, never
/// injected into her prompt, never an `Express`.
type Notice = { text: string }

// The ports the core needs. Task-world (the shell is async); the `Async` in ARCHITECTURE is illustrative.
// Adapters implement these and are swappable (D5).

type Mind = Prompt -> Task<Intent>

/// Turns text into a vector for relevance recall (D9/D12) — a local/remote embedding model behind a port,
/// like `Mind`. `None` on any failure (unconfigured, unreachable, off-spec): recall then degrades to
/// recency + importance, never crashes and never fabricates relevance. (The memory substance stays local.)
type Embedder = string -> Task<Vector option>

type Memory =
    { recall: Query -> Task<Recollection>
      remember: string -> Memo -> Task<unit> } // the shell passes a deterministic seq-derived write-id; the adapter stores under it (minting embedding/timestamps), so a tail-replayed Remember overwrites rather than duplicates (D11)

/// Content-addressed store for perceived media (D13). The bytes live here, never in the ledger / snapshot /
/// State / outbox — only a small `Blob` reference does (the same discipline as embedding sidecars). `put`
/// returns the reference (its hash is the key, so identical bytes dedup and a tail-replayed `Perceived` re-
/// references the same blob); `get` fetches the bytes for the Mind adapter to render natively at the boundary,
/// `None` when absent → an honest `[image unavailable]`, never a fabricated image.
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
    { now: unit -> Instant } // wall-clock, for stamping a firing Tick + the cessation seal — shell-only, never the core
