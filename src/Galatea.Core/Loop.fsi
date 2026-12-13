module Galatea.Core.Loop

open System.Threading
open System.Threading.Tasks

val sliceBatches:
    allowParallel: bool -> toolMap: Map<string, Tool> -> calls: ToolCall list -> (Concurrency * ToolCall list) list

val run: LoopConfig -> Entry list -> CancellationToken -> Task<Outcome>
