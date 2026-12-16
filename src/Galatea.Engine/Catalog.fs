namespace Galatea.Engine

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.RegularExpressions
open Galatea

[<RequireQualifiedAccess>]
type CatalogKind =
    | Skill
    | Agent

type CatalogEntry =
    {
        name: string
        path: string
        description: string
        kind: CatalogKind
        model: string option
        readOnly: bool
        worktree: bool
        body: string
        fromRepo: bool
    }


module Catalog =
    let private slug =
        Regex(@"\A[a-z0-9][a-z0-9_-]{0,63}\z", RegexOptions.NonBacktracking)

    let private invalid reason = raise (InvalidDataException reason)

    let private scan kind (markdown: string) =
        let values = Dictionary<string, string>()
        let text = markdown.Replace("\r\n", "\n", StringComparison.Ordinal)
        let mutable pos = 0

        if text.StartsWith("---\n", StringComparison.Ordinal) then
            pos <- 4
            let mutable reading = true
            let mutable skipping = false

            while reading do
                if pos >= text.Length then
                    invalid "Unterminated frontmatter."

                let lf = text.IndexOf('\n', pos)
                let finish = if lf < 0 then text.Length else lf
                let line = text.Substring(pos, finish - pos)
                pos <- min text.Length (finish + 1)

                if line = "---" then
                    reading <- false
                elif skipping && line.Length > 0 && Char.IsWhiteSpace line[0] then
                    ()
                elif line.Trim() <> "" && not (line.StartsWith("#", StringComparison.Ordinal)) then
                    let colon = line.IndexOf ':'

                    if colon <= 0 || Char.IsWhiteSpace line[0] then
                        invalid "Expected a flat scalar."

                    let key = line.Substring(0, colon).TrimEnd()
                    let raw = line.Substring(colon + 1).Trim()

                    skipping <- not (List.contains key [ "name"; "description"; "model"; "readonly"; "worktree" ])

                    if skipping then
                        if kind = CatalogKind.Agent then
                            invalid "Unknown field."
                    else
                        let value =
                            if raw.Length > 0 && (raw[0] = '"' || raw[0] = '\'') then
                                if raw.Length < 2 || raw[raw.Length - 1] <> raw[0] then
                                    invalid "Unclosed scalar."

                                raw.Substring(1, raw.Length - 2)
                            else
                                raw

                        if not (values.TryAdd(key, value)) then
                            invalid "Duplicate field."

        values, text.Substring pos

    let parseFrontmatter kind fromRepo name path markdown =
        Storage.protect (fun () ->
            let fields, body = scan kind markdown

            let get key =
                match fields.TryGetValue key with
                | true, v -> Some v
                | false, _ -> None

            if
                not (slug.IsMatch(name: string))
                || (get "name" |> Option.defaultValue name) <> name
            then
                invalid "Invalid or mismatched name."

            let model = get "model"

            if fromRepo && model.IsSome then
                invalid "Repository entries cannot choose a model."

            let restriction key =
                match get key with
                | Some "true" -> true
                | Some "false" when not fromRepo -> false
                | None -> false
                | Some _ -> invalid $"Invalid restriction '{key}'."

            let description = get "description" |> Option.defaultValue ""

            if description.Length > 512 || String.exists Char.IsControl description then
                invalid "Invalid description."

            {
                name = name
                path = path
                description = description
                kind = kind
                model = model
                readOnly = restriction "readonly"
                worktree = restriction "worktree"
                body = body
                fromRepo = fromRepo
            })

    let private read root rel kind fromRepo name =
        Workspace.openNoFollowUnderRoot root rel
        |> Result.bind (fun file ->
            use handle = file

            Storage.protect (fun () ->
                if UnixFileStatus.handleType handle <> 0x8000 then
                    invalid "Expected a Markdown file."

                use stream = new FileStream(handle, FileAccess.Read)
                let limit = if fromRepo then 32768 else 262144

                let text =
                    UTF8Encoding(false, true).GetString(UnixFileStatus.readBounded stream limit)

                if text.Contains '\000' then
                    invalid "Binary catalog entry."

                text.TrimStart '\uFEFF'))
        |> Result.bind (parseFrontmatter kind fromRepo name (Path.GetFullPath(rel, Path.GetFullPath root)))
        |> Result.toOption

    let private sorted entries =
        entries |> List.sortBy (fun e -> e.kind, e.name)

    let load home workspace =
        let entries = ResizeArray<CatalogEntry>()
        let userNames = HashSet<string>()
        let mutable userOverflow = false

        let collect root fromRepo =
            // Never use a readdir prefix. Limit repository candidates only after sorting and filtering.
            let scanLimit = if fromRepo then 1024 else 256
            let mutable remaining = if fromRepo then 32 else 256

            for kind, dir in [ CatalogKind.Skill, "skills"; CatalogKind.Agent, "agents" ] do
                let folder = if fromRepo then ".galatea/" + dir else dir

                match Workspace.listDir root folder scanLimit with
                | Error _ -> ()
                | Ok listing when listing.truncated ->
                    if not fromRepo then
                        userOverflow <- true
                | Ok listing ->
                    for item in listing.entries do
                        let candidate =
                            match kind with
                            | CatalogKind.Skill when item.EndsWith("/", StringComparison.Ordinal) ->
                                Some(item.TrimEnd('/'), item + "SKILL.md")
                            | CatalogKind.Agent when item.EndsWith(".md", StringComparison.Ordinal) ->
                                Some(Path.GetFileNameWithoutExtension item, item)
                            | CatalogKind.Agent
                            | CatalogKind.Skill -> None

                        match candidate with
                        | Some(name, file) when slug.IsMatch name && not (fromRepo && userNames.Contains name) ->
                            // Reserve user names even when the corresponding document is malformed.
                            if not fromRepo then
                                userNames.Add name |> ignore

                            if remaining > 0 then
                                remaining <- remaining - 1
                                read root (folder + "/" + file) kind fromRepo name |> Option.iter entries.Add
                        | _ -> ()

        collect home false

        if not userOverflow then
            workspace |> Option.iter (fun root -> collect root true)

        sorted (List.ofSeq entries)

    // One home per engine. Share the scan within a workspace without holding the gate during I/O.
    let internal cachedLoader home =
        let gate = Threading.Lock()
        let cache = Dictionary<string, struct (int64 * Lazy<CatalogEntry list>)>()
        let mutable nextSweep = 0L

        fun cwd ->
            let snapshot =
                Sync.withLock gate (fun () ->
                    let now = Environment.TickCount64

                    if now >= nextSweep then
                        for KeyValue(path, struct (expires, _)) in cache do
                            if expires <= now then
                                cache.Remove path |> ignore

                        nextSweep <- now + 2000L

                    match cache.TryGetValue cwd with
                    | true, struct (expires, entries) when expires > now -> entries
                    | _ ->
                        let entries = lazy (load home (Some cwd))
                        cache[cwd] <- struct (now + 2000L, entries)
                        entries)

            snapshot.Value

    let renderCatalogIndex entries =
        sorted entries
        |> List.map (fun entry ->
            match entry.kind with
            | CatalogKind.Skill -> $"- skill `{entry.name}` ({entry.path}) — {entry.description}"
            | CatalogKind.Agent -> $"- agent `{entry.name}` — {entry.description}")
        |> String.concat "\n"
