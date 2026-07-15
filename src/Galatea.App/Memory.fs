namespace Galatea.App

open System.Threading.Tasks
open Galatea.Core

// Runtime/tool vocabulary for curated memory. Core only sees memory as a tool call/outcome round-trip; the loop never
// folds memory directly.
type MemoryId = MemoryId of string

type MemoryItem =
    { id: MemoryId
      content: ContentPart list
      committedAt: Instant
      pinned: bool }

type MemoryEdit =
    | Upsert of id: MemoryId option * content: ContentPart list * pin: bool option
    | Retire of id: MemoryId

type CuratedMemory =
    { validate: MemoryEdit -> Task<Result<unit, string>>
      commit: Instant -> MemoryEdit -> Task<unit>
      readAll: unit -> Task<MemoryItem list>
      previewPinned: MemoryEdit -> Task<ContentPart list> }
