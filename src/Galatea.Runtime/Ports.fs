namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

/// A system notice shown beside her expression (D4 crisis) — shell-emitted, rendered distinctly as not-her.
type Notice = { text: string }

// The ports the core needs. Task-world (the shell is async); the `Async` in ARCHITECTURE is illustrative.
// Adapters implement these and are swappable (D5).

type Mind = Prompt -> Task<Reflection>

type Memory =
    { recall: Query -> Task<Recollection>
      remember: string -> Memo -> Task<unit> } // the shell passes a deterministic seq-derived write-id; the adapter stores under it (minting embedding/timestamps), so a tail-replayed Remember overwrites rather than duplicates (D11)

type Tools =
    { invoke: ToolRef -> Args -> Task<Outcome>
      catalog: unit -> ToolCatalog }

type Faces =
    { express: Expression -> Task<unit>
      notify: Notice -> Task<unit> }

type Clock =
    { now: unit -> Instant // wall-clock, for stamping a firing Tick / timer fireAt — shell-only, never the core
      arm: Delay -> unit } // wake the loop after a delay
