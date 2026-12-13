namespace Galatea.Engine

[<RequireQualifiedAccess>]
type CatalogKind =
    | Skill
    | Agent

type CatalogEntry =
    {
        name: string
        description: string
        kind: CatalogKind
        model: string option
        readOnly: bool
        worktree: bool
        body: string
        fromRepo: bool
    }

module Catalog =
    val parseFrontmatter:
        kind: CatalogKind -> fromRepo: bool -> name: string -> markdown: string -> Result<CatalogEntry, string>

    val load: home: string -> workspace: string option -> CatalogEntry list
    val internal cachedLoader: home: string -> (string -> CatalogEntry list)
    val renderCatalogIndex: entries: CatalogEntry list -> string
