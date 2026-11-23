module Galatea.Build.DocChecks

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.RegularExpressions

type DocCheck =
    { FilesChecked: int
      LinksChecked: int
      Failures: string array }

let private headingPattern = Regex(@"^#{1,6}\s+(.*)$", RegexOptions.Compiled)
let private codeSpanPattern = Regex(@"`([^`]*)`", RegexOptions.Compiled)
let private linkPattern = Regex(@"\[[^\]]*\]\(([^)]+)\)", RegexOptions.Compiled)

let private ignoredDirectories =
    HashSet<string>([ "artifacts"; "bin"; "obj"; "vendor" ], StringComparer.Ordinal)

let internal headingAnchor (heading: string) =
    let stripped = codeSpanPattern.Replace(heading.Trim().ToLowerInvariant(), "$1")
    let builder = StringBuilder(stripped.Length)
    let mutable inSpace = false

    for ch in stripped do
        if Char.IsLetterOrDigit ch || ch = '_' || ch = '-' then
            builder.Append ch |> ignore
            inSpace <- false
        elif Char.IsWhiteSpace ch then
            if builder.Length > 0 && not inSpace then
                builder.Append '-' |> ignore
                inSpace <- true

    builder.ToString().TrimEnd('-')

let private extractAnchors (content: string) =
    let anchors = HashSet<string>(StringComparer.Ordinal)
    let counts = Dictionary<string, int>(StringComparer.Ordinal)
    let mutable inCode = false

    for rawLine in content.Split '\n' do
        let line = rawLine.TrimEnd '\r'
        let trimmed = line.TrimStart()

        if trimmed.StartsWith("```", StringComparison.Ordinal) then
            inCode <- not inCode
        elif not inCode then
            let m = headingPattern.Match line

            if m.Success then
                let baseAnchor = headingAnchor m.Groups[1].Value

                if baseAnchor.Length > 0 then
                    match counts.TryGetValue baseAnchor with
                    | true, seen ->
                        let next = seen + 1
                        counts[baseAnchor] <- next
                        anchors.Add $"{baseAnchor}-{next}" |> ignore
                    | false, _ ->
                        counts[baseAnchor] <- 0
                        anchors.Add baseAnchor |> ignore

    anchors

let private normalizeRelative (path: string) =
    let parts = Stack<string>()

    for segment in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries) do
        match segment with
        | "." -> ()
        | ".." when parts.Count > 0 && parts.Peek() <> ".." -> parts.Pop() |> ignore
        | value -> parts.Push value

    parts |> Seq.rev |> String.concat "/"

let private resolveTarget (sourceFile: string) (targetPath: string) =
    if String.IsNullOrEmpty targetPath then
        normalizeRelative sourceFile
    else
        let slash = sourceFile.LastIndexOf '/'
        let directory = if slash >= 0 then sourceFile.Substring(0, slash) else ""

        if String.IsNullOrEmpty directory then
            normalizeRelative targetPath
        else
            normalizeRelative $"{directory}/{targetPath}"

let checkFiles (docs: (string * string) list) (exists: string -> bool) =
    let normalizedDocs =
        docs |> List.map (fun (path, content) -> normalizeRelative path, content)

    let anchorsByFile =
        normalizedDocs
        |> List.map (fun (path, content) -> path, extractAnchors content)
        |> dict

    let failures = ResizeArray<string>()
    let mutable linksChecked = 0

    for sourcePath, content in normalizedDocs do
        let mutable inCode = false
        let lines = content.Split '\n'

        for index in 0 .. lines.Length - 1 do
            let line = lines[index].TrimEnd '\r'
            let trimmed = line.TrimStart()

            if trimmed.StartsWith("```", StringComparison.Ordinal) then
                inCode <- not inCode
            elif not inCode then
                for m in linkPattern.Matches line do
                    let rawTarget = m.Groups[1].Value.Trim()

                    let target =
                        match rawTarget.IndexOf ' ' with
                        | space when space > 0 -> rawTarget.Substring(0, space)
                        | _ -> rawTarget

                    if
                        not (
                            String.IsNullOrEmpty target
                            || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                            || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                        )
                    then
                        linksChecked <- linksChecked + 1

                        let pathPart, anchorPart =
                            match target.IndexOf '#' with
                            | hash when hash >= 0 -> target.Substring(0, hash), Some(target.Substring(hash + 1))
                            | _ -> target, None

                        let resolved = resolveTarget sourcePath pathPart
                        let lineNumber = index + 1

                        if resolved.StartsWith("..", StringComparison.Ordinal) || not (exists resolved) then
                            failures.Add $"{sourcePath}:{lineNumber}: broken link target '{target}'."
                        else
                            match anchorPart with
                            | Some anchor when not (String.IsNullOrEmpty anchor) ->
                                match anchorsByFile.TryGetValue resolved with
                                | true, anchors when not (anchors.Contains anchor) ->
                                    failures.Add
                                        $"{sourcePath}:{lineNumber}: missing anchor '#{anchor}' in '{resolved}'."
                                | _ -> ()
                            | _ -> ()

    { FilesChecked = normalizedDocs.Length
      LinksChecked = linksChecked
      Failures = failures.ToArray() }

let private enumerateMarkdown (repo: string) =
    let results = ResizeArray<string>()

    let rec walk (directory: string) =
        for file in Directory.EnumerateFiles(directory, "*.md") do
            results.Add(Path.GetRelativePath(repo, file).Replace('\\', '/'))

        for sub in Directory.EnumerateDirectories directory do
            let name = Path.GetFileName sub |> nonNull

            let skip =
                ignoredDirectories.Contains name
                || (name.StartsWith(".", StringComparison.Ordinal) && name <> ".github")

            if not skip then
                walk sub

    walk repo
    results |> Seq.sort |> Seq.toList

let checkRepository (repo: string) =
    let docs =
        enumerateMarkdown repo
        |> List.map (fun relative -> relative, File.ReadAllText(Path.Combine(repo, relative)))

    let exists (relative: string) =
        let fullPath = Path.Combine(repo, relative)
        File.Exists fullPath || Directory.Exists fullPath

    let result = checkFiles docs exists

    if result.Failures.Length > 0 then
        for failure in result.Failures do
            eprintfn "%s" failure

        failwithf "Doc checks failed with %d broken link(s)." result.Failures.Length

    printfn "Checked %d Markdown files: %d local links and anchors valid." result.FilesChecked result.LinksChecked
