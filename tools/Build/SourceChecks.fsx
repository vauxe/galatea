#r "FSharp.Compiler.Service.dll"

open System
open System.Collections
open System.Collections.Concurrent
open System.IO
open System.Reflection
open Microsoft.FSharp.Reflection
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

// Parse production F# sources with the pinned SDK parser and enforce two structural invariants:
// 1. Catch-all handlers either rethrow unconditionally or carry a colocated `// boundary: <reason>` comment.
// 2. Subsystem directories only reference allowed Galatea namespaces (`ARCHITECTURE.md`).

let readers = ConcurrentDictionary<Type, PropertyInfo array>()

let shouldSkipType (target: Type) =
    target.IsPrimitive
    || target.IsEnum
    || target = typeof<string>
    || target = typeof<Ident>
    || (let ns = Option.ofObj target.Namespace |> Option.defaultValue ""

        ns = "FSharp.Compiler.Text"
        || ns = "FSharp.Compiler.Xml"
        || ns = "FSharp.Compiler.SyntaxTrivia")

let propertiesOf (target: Type) =
    readers.GetOrAdd(
        target,
        Func<Type, PropertyInfo array>(fun candidate ->
            if shouldSkipType candidate then
                [||]
            elif FSharpType.IsTuple candidate then
                candidate.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
                |> Array.filter (fun prop -> prop.GetIndexParameters().Length = 0)
            elif FSharpType.IsUnion(candidate, true) || FSharpType.IsRecord(candidate, true) then
                candidate.GetProperties(BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.Instance)
                |> Array.filter (fun prop ->
                    prop.GetIndexParameters().Length = 0
                    && prop.IsDefined(typeof<CompilationMappingAttribute>, false)
                    && not (shouldSkipType prop.PropertyType))
            else
                [||])
    )

let walkAst (onNode: obj -> unit) (root: obj | null) =
    let visited =
        Collections.Generic.HashSet<obj>(Collections.Generic.ReferenceEqualityComparer.Instance)

    let rec loop (value: obj | null) =
        match value with
        | null -> ()
        | value ->
            let target = value.GetType()

            if not (shouldSkipType target) && (target.IsValueType || visited.Add value) then
                onNode value

                match value with
                | :? string -> ()
                | :? IEnumerable as items ->
                    for item in items do
                        loop item
                | _ ->
                    for prop in propertiesOf target do
                        loop (prop.GetValue value)

    loop root

let rec catchesEverything =
    function
    | SynPat.Wild _
    | SynPat.Named _ -> true
    | SynPat.Paren(pattern, _)
    | SynPat.As(lhsPat = pattern) -> catchesEverything pattern
    | SynPat.Or(lhsPat = left; rhsPat = right) -> catchesEverything left || catchesEverything right
    | _ -> false

let identText (lid: SynLongIdent) =
    lid.LongIdent |> List.map _.idText |> String.concat "."

let rec isThrowTarget (expr: SynExpr) =
    match expr with
    | SynExpr.Paren(expr = inner)
    | SynExpr.TypeApp(expr = inner) -> isThrowTarget inner
    | SynExpr.Ident ident -> ident.idText = "reraise" || ident.idText = "raise"
    | SynExpr.LongIdent(longDotId = lid) ->
        let name = identText lid

        name = "reraise"
        || name = "raise"
        || name.EndsWith(".Throw", StringComparison.Ordinal)
    | SynExpr.DotGet(longDotId = lid) -> (identText lid).EndsWith("Throw", StringComparison.Ordinal)
    | _ -> false

let rec alwaysRethrows (expr: SynExpr) =
    match expr with
    | SynExpr.Paren(expr = inner)
    | SynExpr.YieldOrReturn(expr = inner)
    | SynExpr.YieldOrReturnFrom(expr = inner) -> alwaysRethrows inner
    | SynExpr.Sequential(expr2 = second) -> alwaysRethrows second
    | SynExpr.LetOrUse({ Body = body }) -> alwaysRethrows body
    | SynExpr.App(funcExpr = target) when isThrowTarget target -> true
    | SynExpr.App(isInfix = true; funcExpr = SynExpr.Ident op; argExpr = right) when op.idText = "op_PipeRight" ->
        alwaysRethrows right
    | SynExpr.IfThenElse(thenExpr = thenBranch; elseExpr = Some elseBranch) ->
        alwaysRethrows thenBranch && alwaysRethrows elseBranch
    | SynExpr.Match(clauses = clauses) ->
        not clauses.IsEmpty
        && (clauses
            |> List.forall (fun (SynMatchClause(resultExpr = branch)) -> alwaysRethrows branch))
    | _ -> false

let marker = "// boundary:"

let hasBoundaryReason (line: string) =
    let index = line.IndexOf(marker, StringComparison.Ordinal)

    if index < 0 then
        false
    else
        let reason = line.Substring(index + marker.Length).Trim()
        reason.Length >= 8 && (reason |> Seq.exists Char.IsLetter)

let isCommentLine (line: string) =
    line.TrimStart().StartsWith("//", StringComparison.Ordinal)

let hasColocatedBoundary (lines: string array) (clauseRange: range) =
    let startIndex = clauseRange.StartLine - 1
    let endIndex = min (lines.Length - 1) (clauseRange.EndLine - 1)

    let scan indices =
        indices
        |> Seq.takeWhile (fun i -> isCommentLine lines[i])
        |> Seq.exists (fun i -> hasBoundaryReason lines[i])

    startIndex >= 0
    && startIndex < lines.Length
    && (hasBoundaryReason lines[startIndex]
        || scan (seq { startIndex - 1 .. -1 .. 0 })
        || scan (seq { startIndex + 1 .. endIndex }))

let layerRules =
    [ true, "src/Galatea.Agent/", [ "Core"; "Runtime"; "Json"; "Protocol"; "Terminal"; "Avatar"; "Tui"; "App" ]
      true, "src/Galatea.App/Protocol/", [ "Core"; "Runtime"; "Terminal"; "Avatar"; "Tui" ]
      true, "src/Galatea.App/Terminal/", [ "Core"; "Runtime"; "Protocol"; "Avatar"; "Tui" ]
      true, "src/Galatea.App/Avatar/", [ "Core"; "Runtime"; "Protocol"; "Tui" ]
      true, "src/Galatea.App/Tui/", [ "Runtime" ]
      true, "src/Galatea.App/Tools/", [ "Core"; "Runtime"; "Json"; "Protocol"; "Avatar"; "Tui" ]
      false, "src/Galatea.App/Providers/LegacyAuth.fs", [ "Runtime"; "Terminal"; "Avatar"; "Tui" ]
      true, "src/Galatea.App/Providers/", [ "Core"; "Runtime"; "Terminal"; "Avatar"; "Tui" ]
      true, "src/Galatea.App/Backend/", [ "Core"; "Runtime"; "Terminal"; "Avatar"; "Tui" ] ]
    |> List.map (fun (isPrefix, path, layers) -> isPrefix, path, Set.ofList layers)

let forbiddenLayers (relative: string) =
    layerRules
    |> List.tryPick (fun (isPrefix, target, layers) ->
        if
            (isPrefix && relative.StartsWith(target, StringComparison.Ordinal))
            || relative = target
        then
            Some layers
        else
            None)
    |> Option.defaultValue Set.empty

let checkNamespaceIds (forbidden: Set<string>) (ids: Ident list) =
    match ids with
    | root :: layer :: _ when root.idText = "Galatea" && forbidden.Contains layer.idText ->
        Some($"Galatea.{layer.idText}", layer.idRange.StartLine)
    | _ -> None

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))
let checker = FSharpChecker.Create()
let failures = ResizeArray<string>()
let mutable totalCatchAlls = 0
let mutable rethrowingCatchAlls = 0
let mutable documentedBoundaries = 0
let mutable checkedFiles = 0

for path in
    Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.fs", SearchOption.AllDirectories)
    |> Seq.sort do
    let relative = Path.GetRelativePath(repo, path).Replace('\\', '/')

    if
        not (
            relative.Contains("/obj/", StringComparison.Ordinal)
            || relative.Contains("/bin/", StringComparison.Ordinal)
        )
    then
        checkedFiles <- checkedFiles + 1
        let source = File.ReadAllText path
        let lines = source.Split('\n') |> Array.map _.TrimEnd('\r')
        let forbidden = forbiddenLayers relative

        let options =
            { FSharpParsingOptions.Default with
                SourceFiles = [| path |] }

        let parsed =
            checker.ParseFile(path, SourceText.ofString source, options)
            |> Async.RunSynchronously

        if parsed.ParseHadErrors then
            failures.Add($"{relative}: failed to parse F# syntax tree.")
        else
            let layerViolations = Collections.Generic.HashSet<string * int>()

            walkAst
                (fun node ->
                    match node with
                    | :? SynExpr as expression ->
                        match expression with
                        | SynExpr.TryWith(withCases = clauses) ->
                            for SynMatchClause(pat = pattern; whenExpr = guard; resultExpr = body; range = clauseRange) in
                                clauses do
                                if catchesEverything pattern then
                                    totalCatchAlls <- totalCatchAlls + 1

                                    if guard.IsNone && alwaysRethrows body then
                                        rethrowingCatchAlls <- rethrowingCatchAlls + 1
                                    elif hasColocatedBoundary lines clauseRange then
                                        documentedBoundaries <- documentedBoundaries + 1
                                    else
                                        failures.Add(
                                            $"{relative}:{clauseRange.StartLine}: catch-all handler must rethrow or have a colocated '// boundary: <reason>' comment."
                                        )
                        | SynExpr.DotGet(expr = SynExpr.Ident first; longDotId = rest) when not forbidden.IsEmpty ->
                            checkNamespaceIds forbidden (first :: rest.LongIdent)
                            |> Option.iter (layerViolations.Add >> ignore)
                        | _ -> ()
                    | :? SynLongIdent as lid when not forbidden.IsEmpty ->
                        checkNamespaceIds forbidden lid.LongIdent
                        |> Option.iter (layerViolations.Add >> ignore)
                    | _ -> ())
                (box parsed.ParseTree)

            for namespaceName, line in layerViolations |> Seq.sortBy snd do
                failures.Add($"{relative}:{line}: forbidden cross-layer reference to {namespaceName}.")

if failures.Count > 0 then
    for failure in failures do
        eprintfn "%s" failure

    exit 1

printfn
    "Checked %d files: %d catch-all handlers (%d boundary, %d rethrow); module boundaries clean."
    checkedFiles
    totalCatchAlls
    documentedBoundaries
    rethrowingCatchAlls
