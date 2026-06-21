namespace Galatea.App

open System.IO
open Galatea.Core

// Her seed — her spine as data, written into Memory once on her first wake (when Memory is empty), then hers to
// grow from. Only the constitution ships (seed/constitution.md); her Self starts empty — her character is unwritten,
// hers to grow by living (the constitution says exactly this), never seeded, since a seeded disposition would author
// what must emerge. Read once at genesis, never after, so editing it between wakes can't rewrite an existing being.
// A fork may still add an optional seed/persona.md (Self scope); none ships by default.
module Genesis =

    // A seed entry's Write payload (scope, content) — applied via Memory.remember (Write …).
    type SeedMemo = Scope * Part list

    let private parseScope =
        function
        | "Constitution" | "constitution" -> Constitution
        | _ -> Self

    // Parse a seed markdown file into memos. An optional frontmatter block (--- … ---) may declare scope:; each
    // non-blank, non-heading body line is one entry (an optional `- ` bullet is stripped). Pure.
    let parseSeed (defaultScope: Scope) (text: string) : SeedMemo list =
        let lines = text.Replace("\r\n", "\n").Split('\n')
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
        body
        |> Array.map (fun l -> l.Trim())
        // drop blanks, headings, and a stray --- fence so a markdown rule or malformed file never seeds garbage
        |> Array.filter (fun l -> l <> "" && not (l.StartsWith "#") && l <> "---")
        |> Array.map (fun l ->
            let l = if l.StartsWith "- " then l.Substring(2).Trim() else l
            (scope, [ Text l ]))
        |> Array.toList

    // Load the seed: constitution.md → the Constitution spine (required — a missing file fails loudly rather than
    // substituting a hardcoded spine), persona.md → an optional Self seed a fork may add (none ships by default —
    // her Self starts empty). Returns the memos (constitution first) + a truthful notice of what was used.
    let loadSeed (seedDir: string) : SeedMemo list * string =
        let read name =
            let p = Path.Combine(seedDir, name)
            if File.Exists p then Some(File.ReadAllText p) else None
        let consti =
            match read "constitution.md" with
            | Some t -> parseSeed Constitution t
            | None -> failwithf "no %s — her constitution (spine) is required to wake a being" (Path.Combine(seedDir, "constitution.md"))
        let persona, pSrc =
            match read "persona.md" with
            | Some t -> parseSeed Self t, "persona.md"
            | None -> [], "no persona"
        consti @ persona, sprintf "seed: constitution.md + %s" pSrc
