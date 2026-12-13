module Galatea.Core.History

val activePath: Entry list -> Entry list
val repair: Entry list -> Event list
val isSettledCutpoint: Entry list -> cutSeq: int64 -> bool
val settledCutpoints: Entry list -> int64 list
val forkEntries: Entry list -> cutSeq: int64 -> Result<Entry list, string>
val internal newestFirst: Entry list -> Entry list
val internal calls: TurnBlock list -> ToolCall list
val internal settled: includeCompactions: bool -> path: Entry list -> int64 list
val internal repairTail: newest: Entry list -> Event list
