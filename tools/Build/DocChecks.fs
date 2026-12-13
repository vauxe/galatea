module Galatea.Build.DocChecks

open System
open System.Collections.Generic
open System.IO
open System.Text
open Markdig
open Markdig.Syntax
open Markdig.Syntax.Inlines

type DocCheck =
    {
        FilesChecked: int
        LinksChecked: int
        Failures: string array
    }

let private pipeline = MarkdownPipelineBuilder().UsePreciseSourceLocation().Build()

let private ignoredDirectories =
    HashSet<string>([ "artifacts"; "bin"; "obj"; "vendor" ], StringComparer.Ordinal)

let internal headingAnchor (heading: string) =
    let stripped = heading.Trim().ToLowerInvariant()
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

let private extractAnchors (document: MarkdownDocument) =
    let anchors = HashSet<string>(StringComparer.Ordinal)

    for heading in document.Descendants<HeadingBlock>() do
        let text = StringBuilder()

        let content = heading.Inline |> Option.ofObj |> Option.toList

        for inlineContent in content do
            for node in (inlineContent :> MarkdownObject).Descendants() do
                match node with
                | :? LiteralInline as literal -> text.Append(literal.Content.ToString()) |> ignore
                | :? CodeInline as code -> text.Append(code.Content) |> ignore
                | :? AutolinkInline as autolink -> text.Append(autolink.Url) |> ignore
                | :? LineBreakInline -> text.Append(' ') |> ignore
                | _ -> ()

        let baseAnchor = headingAnchor (text.ToString())

        if baseAnchor.Length > 0 then
            let mutable suffix = 0
            let mutable anchor = baseAnchor

            while not (anchors.Add anchor) do
                suffix <- suffix + 1
                anchor <- $"{baseAnchor}-{suffix}"

    anchors

let private links (document: MarkdownDocument) =
    seq {
        for (node: MarkdownObject) in (document :> MarkdownObject).Descendants() do
            let destination =
                match node with
                | :? LinkInline as link when isNull link.Reference ->
                    link.Url |> Option.ofObj |> Option.map (fun url -> link.Line + 1, url)
                | :? LinkReferenceDefinition as reference ->
                    reference.Url |> Option.ofObj |> Option.map (fun url -> reference.Line + 1, url)
                | _ -> None

            yield! Option.toList destination
    }
    |> Seq.sortBy fst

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
        docs
        |> List.map (fun (path, content) -> normalizeRelative path, Markdown.Parse(content, pipeline))

    let anchorsByFile =
        normalizedDocs
        |> List.map (fun (path, content) -> path, extractAnchors content)
        |> dict

    let failures = ResizeArray<string>()
    let mutable linksChecked = 0

    for sourcePath, document in normalizedDocs do
        for lineNumber, target in links document do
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

                let decode (value: string) =
                    try
                        Uri.UnescapeDataString value
                    with :? UriFormatException ->
                        value

                let resolved = resolveTarget sourcePath (decode pathPart)
                let anchorPart = anchorPart |> Option.map decode

                if resolved.StartsWith("..", StringComparison.Ordinal) || not (exists resolved) then
                    failures.Add $"{sourcePath}:{lineNumber}: broken link target '{target}'."
                else
                    match anchorPart with
                    | Some anchor when not (String.IsNullOrEmpty anchor) ->
                        match anchorsByFile.TryGetValue resolved with
                        | true, anchors when not (anchors.Contains anchor) ->
                            failures.Add $"{sourcePath}:{lineNumber}: missing anchor '#{anchor}' in '{resolved}'."
                        | _ -> ()
                    | _ -> ()

    {
        FilesChecked = normalizedDocs.Length
        LinksChecked = linksChecked
        Failures = failures.ToArray()
    }

let private enumerateMarkdown (repo: string) =
    let results = ResizeArray<string>()

    let rec walk (directory: string) =
        for file in Directory.EnumerateFiles(directory, "*.md") do
            if directory <> repo || not (file.EndsWith(".zh-CN.md", StringComparison.Ordinal)) then
                results.Add(Path.GetRelativePath(repo, file).Replace('\\', '/'))

        for sub in Directory.EnumerateDirectories directory do
            let name = Path.GetFileName sub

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
