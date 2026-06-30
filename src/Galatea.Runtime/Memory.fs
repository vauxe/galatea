namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

// Runtime/tool vocabulary for curated memory. Core only sees memory as an Invoke/Outcome round-trip; the loop never
// folds memory directly.
type MemoryId = MemoryId of string

type MemoryItem =
    { id: MemoryId
      content: Block list
      createdAt: Instant } // the constitution is a separate seeded given, never a memory item

type MemoryEdit =
    | Write of Block list                 // append a memory record
    | Revise of Block list                // revise the reserved profile entry in place
    | Retire of MemoryId

type Memory =
    { remember: MemoryEdit -> Task<unit>
      readAll: unit -> Task<MemoryItem list> } // guaranteed full record visibility; never the allowlist
