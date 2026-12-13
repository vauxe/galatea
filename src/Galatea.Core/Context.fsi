namespace Galatea.Core

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Context =
    val project: systemPrefix: string -> entries: Entry list -> Context
    val internal window: newest: Entry list -> string option * Entry list
    val internal render: systemPrefix: string -> summary: string option -> newest: Entry list -> Context
