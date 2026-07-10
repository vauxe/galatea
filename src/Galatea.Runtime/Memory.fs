namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

// Runtime/tool vocabulary for curated memory. Core only sees memory as a CallTool/ToolOutcome round-trip; the loop never
// folds memory directly.
type MemoryId = MemoryId of string

type MemoryItem =
    { id: MemoryId
      content: ContentPart list
      createdAt: Instant
      pinned: bool } // pinned entries are furnished into every model call's standing frame — which entries ride the
// frame is the model's decision, subject only to the mechanical budget. The constitution is a
// separate seeded given, never a memory item.

type MemoryEdit =
    | Upsert of MemoryId option * ContentPart list * bool option // None id → a fresh content-addressed id; the bool pins
    // (None keeps the entry's current pin; false for a new entry).
    // The reserved id "profile" is the pinned self-entry whenever it exists.
    | Retire of MemoryId

type CuratedMemory =
    { validate: MemoryEdit -> Task<Result<unit, string>>
      commit: int64 -> MemoryEdit -> Task<unit> // the authoritative successful ToolResolved timestamp
      readAll: unit -> Task<MemoryItem list>
      previewPinned: MemoryEdit -> Task<ContentPart list> } // exact post-edit standing projection, without mutation
