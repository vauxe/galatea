namespace Galatea.App

open System.IO
open Galatea.Core

/// Her seed — her spine + starting self as data, written into Memory once on her first wake, then hers to grow
/// from. The seed lives in editable files (`seed/constitution.md`, `seed/persona.md`), meant to be forked. Read
/// once at genesis, never after, so editing them between wakes can't rewrite an existing being. The persona
/// seeds no dispositions (those emerge through living) — only self-facts and her freedom to become.
module Genesis =

    /// The stable write-id for the nth seed entry. The non-numeric prefix keeps it disjoint from grown memory's
    /// `<seq>:<index>` ids, so seeding never collides with growth.
    let seedId (i: int) = sprintf "genesis:%d" i

    let private parseScope =
        function
        | "Constitution" | "constitution" -> Constitution
        | "Relationship" | "relationship" -> Relationship
        | _ -> Self

    /// Parse a seed markdown file into memos. An optional frontmatter block (`--- … ---`) may declare `scope:`;
    /// each non-blank, non-heading body line is one entry (an optional `- ` bullet, and an optional `(vow)` |
    /// `(knows)` | `(note)` kind tag → Commitment | Insight | Observation, else `defaultKind`). Pure.
    let parseSeed (defaultScope: Scope) (defaultKind: MemoryKind) (text: string) : Memo list =
        let lines = text.Replace("\r\n", "\n").Split('\n')
        // strip an optional leading frontmatter fence, carrying `scope:` out of it if present
        let frontEnd =
            if lines.Length > 0 && lines.[0].Trim() = "---" then
                lines.[1..] |> Array.tryFindIndex (fun l -> l.Trim() = "---") |> Option.map ((+) 1)
            else
                None
        let front = match frontEnd with Some e -> lines.[1 .. e - 1] | None -> [||]
        let body = match frontEnd with Some e -> lines.[e + 1 ..] | None -> lines
        let scope =
            front
            |> Array.tryPick (fun l ->
                match l.Split([| ':' |], 2) with
                | [| k; v |] when k.Trim() = "scope" -> Some(parseScope ((v.Split('#').[0]).Trim()))
                | _ -> None)
            |> Option.defaultValue defaultScope
        let tagged (prefix: string) (kind: MemoryKind) (l: string) =
            if l.StartsWith prefix then Some(kind, l.Substring(prefix.Length).Trim()) else None
        body
        |> Array.map (fun l -> l.Trim())
        // drop blanks, headings, and a stray `---` fence so a markdown rule or malformed file never seeds garbage
        |> Array.filter (fun l -> l <> "" && not (l.StartsWith "#") && l <> "---")
        |> Array.map (fun l ->
            let l = if l.StartsWith "- " then l.Substring(2).Trim() else l
            let kind, content =
                [ tagged "(vow)" Commitment l; tagged "(knows)" Insight l; tagged "(note)" Observation l ]
                |> List.tryPick id
                |> Option.defaultValue (defaultKind, l)
            { scope = scope; kind = kind; content = [ Text content ] }) // seed memos are text
        |> Array.toList

    /// Load the seed: `constitution.md` → the Constitution spine (required — a missing file fails loudly rather
    /// than substituting a hardcoded spine), `persona.md` → her starting Self-core (optional). Returns the memos
    /// (constitution first) + a truthful notice of what was used.
    let loadSeed (seedDir: string) : Memo list * string =
        let read name =
            let p = Path.Combine(seedDir, name)
            if File.Exists p then Some(File.ReadAllText p) else None
        let consti =
            match read "constitution.md" with
            | Some t -> parseSeed Constitution Commitment t
            | None -> failwithf "no %s — her constitution (spine) is required to wake a being" (Path.Combine(seedDir, "constitution.md"))
        let persona, pSrc =
            match read "persona.md" with
            | Some t -> parseSeed Self Insight t, "persona.md"
            | None -> [], "no persona"
        consti @ persona, sprintf "seed: constitution.md + %s" pSrc

    /// Decide what to seed, given the seed entries and the ids already in Memory. Pure. Seeding only entries
    /// whose id is ABSENT means an interrupted/corrupted genesis self-heals on the next wake and a complete seed
    /// is never rewritten. Returns the (write-id, memo) entries (oldest-index first) + a notice (None when
    /// nothing is missing). Ids are index-based, stable unless the seed files are reordered between a partial
    /// genesis and its heal (the operator owns the files).
    let planSeed (seed: Memo list) (present: Set<string>) : (string * Memo) list * string option =
        let missing =
            seed
            |> List.indexed
            |> List.choose (fun (i, memo) -> if present.Contains(seedId i) then None else Some(seedId i, memo))
        match missing with
        | [] -> [], None
        | entries ->
            let total = List.length seed
            let how = if List.length entries = total then "first wake" else "completing a partial spine"
            entries, Some(sprintf "seeded %d/%d seed entries — %s" (List.length entries) total how)
