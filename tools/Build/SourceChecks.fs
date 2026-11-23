module Galatea.Build.SourceChecks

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
// 2. Subsystem directories declare their assigned namespace and only reference allowed layers (`ARCHITECTURE.md`).

let private readers = ConcurrentDictionary<Type, PropertyInfo array>()

let private shouldSkipType (target: Type) =
    target.IsPrimitive
    || target.IsEnum
    || target = typeof<string>
    || target = typeof<Ident>
    || (let ns = Option.ofObj target.Namespace |> Option.defaultValue ""

        ns = "FSharp.Compiler.Text"
        || ns = "FSharp.Compiler.Xml"
        || ns = "FSharp.Compiler.SyntaxTrivia")

let private propertiesOf (target: Type) =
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

let private walkAst (onNode: obj -> unit) (root: obj | null) =
    let visited =
        Collections.Generic.HashSet<obj>(Collections.Generic.ReferenceEqualityComparer.Instance)

    let rec loop (value: obj | null) =
        match value with
        | null -> ()
        | value ->
            let target = value.GetType()

            if not (shouldSkipType target) && (target.IsValueType || visited.Add value) then
                onNode value

                let loopProperties () =
                    for prop in propertiesOf target do
                        loop (prop.GetValue value)

                match value with
                | :? SynExpr as expression ->
                    match expression with
                    // Match the member path together with its receiver.
                    | SynExpr.DotGet(expr = receiver) -> loop receiver
                    | _ -> loopProperties ()
                | :? IEnumerable as items ->
                    for item in items do
                        loop item
                | _ -> loopProperties ()

    loop root

let rec private catchesEverything =
    function
    | SynPat.Wild _
    | SynPat.Named _ -> true
    | SynPat.Paren(pattern, _)
    | SynPat.As(lhsPat = pattern) -> catchesEverything pattern
    | SynPat.Or(lhsPat = left; rhsPat = right) -> catchesEverything left || catchesEverything right
    | _ -> false

let private identText (lid: SynLongIdent) =
    lid.LongIdent |> List.map _.idText |> String.concat "."

let rec private isThrowTarget (expr: SynExpr) =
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

let rec private alwaysRethrows (expr: SynExpr) =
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

let private marker = "// boundary:"

let private hasBoundaryReason (line: string) =
    let index = line.IndexOf(marker, StringComparison.Ordinal)

    if index < 0 then
        false
    else
        let reason = line.Substring(index + marker.Length).Trim()
        reason.Length >= 8 && (reason |> Seq.exists Char.IsLetter)

let private isCommentLine (line: string) =
    line.TrimStart().StartsWith("//", StringComparison.Ordinal)

let private hasColocatedBoundary (lines: string array) (clauseRange: range) =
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

let private layerRules =
    [ "src/Galatea.Agent/",
      "Galatea.Agent",
      [ "Galatea.Protocol"
        "Galatea.Terminal"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App" ]
      "src/Galatea.App/Common/",
      "Galatea.App.Common",
      [ "Galatea.Agent"
        "Galatea.Protocol"
        "Galatea.Terminal"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App.Media"
        "Galatea.App.Providers"
        "Galatea.App.Tools"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Media/",
      "Galatea.App.Media",
      [ "Galatea.Agent"
        "Galatea.Protocol"
        "Galatea.Terminal"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App.Providers"
        "Galatea.App.Tools"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Protocol/",
      "Galatea.Protocol",
      [ "Galatea.Agent"
        "Galatea.Terminal"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App.Media"
        "Galatea.App.Providers"
        "Galatea.App.Tools"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Terminal/",
      "Galatea.Terminal",
      [ "Galatea.Agent"
        "Galatea.Protocol"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App.Media"
        "Galatea.App.Providers"
        "Galatea.App.Tools"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Avatar/",
      "Galatea.Avatar",
      [ "Galatea.Agent"
        "Galatea.Protocol"
        "Galatea.Tui"
        "Galatea.App.Media"
        "Galatea.App.Providers"
        "Galatea.App.Tools"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Tui/",
      "Galatea.Tui",
      [ "Galatea.Agent"
        "Galatea.App.Media"
        "Galatea.App.Providers"
        "Galatea.App.Tools"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Providers/",
      "Galatea.App.Providers",
      [ "Galatea.Protocol"
        "Galatea.Terminal"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App.Tools"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Tools/",
      "Galatea.App.Tools",
      [ "Galatea.Protocol"
        "Galatea.Terminal"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App.Media"
        "Galatea.App.Providers"
        "Galatea.App.Transport"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Transport/",
      "Galatea.App.Transport",
      [ "Galatea.Agent"
        "Galatea.Terminal"
        "Galatea.Avatar"
        "Galatea.Tui"
        "Galatea.App.Media"
        "Galatea.App.Providers"
        "Galatea.App.Tools"
        "Galatea.App.Backend" ]
      "src/Galatea.App/Backend/", "Galatea.App.Backend", [ "Galatea.Terminal"; "Galatea.Avatar"; "Galatea.Tui" ] ]
    |> List.map (fun (directory, expected, forbidden) ->
        directory,
        expected.Split('.') |> List.ofArray,
        forbidden |> List.map (fun name -> name, name.Split('.') |> List.ofArray))

let private appSublayers =
    layerRules
    |> List.choose (fun (_, expected, _) ->
        match expected with
        | [ "Galatea"; "App"; sublayer ] -> Some sublayer
        | _ -> None)
    |> Set.ofList

let rec private namespaceLine segments (ids: Ident list) =
    match segments, ids with
    | [ segment ], ident :: _ when ident.idText = segment -> Some ident.idRange.StartLine
    | segment :: tail, ident :: rest when ident.idText = segment -> namespaceLine tail rest
    | _ -> None

let private checkDeclarations relative expected tree (failures: ResizeArray<string>) =
    match tree with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = declarations)) ->
        let expectedName = String.concat "." expected

        for SynModuleOrNamespace(longId = ids; kind = kind; range = declarationRange) in declarations do
            let names = ids |> List.map _.idText
            let declared = String.concat "." names

            let report message =
                failures.Add($"{relative}:{declarationRange.StartLine}: {message}")

            match kind with
            | SynModuleOrNamespaceKind.DeclaredNamespace when names = expected -> ()
            | SynModuleOrNamespaceKind.NamedModule when (namespaceLine expected ids).IsSome -> ()
            | SynModuleOrNamespaceKind.DeclaredNamespace ->
                report $"declared namespace {declared} must match {expectedName}."
            | SynModuleOrNamespaceKind.NamedModule -> report $"declared module {declared} must be under {expectedName}."
            | SynModuleOrNamespaceKind.AnonModule ->
                report $"anonymous module must declare a namespace or module under {expectedName}."
            | SynModuleOrNamespaceKind.GlobalNamespace -> report $"declared namespace global must match {expectedName}."
    | ParsedInput.SigFile _ -> ()

// This syntax check uses explicit namespace paths. Resolving relative references such as
// Agent.X after open Galatea requires scope and name resolution.
let private checkNamespaceIds forbidden forbidAppRoot (ids: Ident list) =
    let rootedIds =
        match ids with
        | root :: rest when root.idText = "`global`" -> rest
        | _ -> ids

    forbidden
    |> List.tryPick (fun (name, segments) -> namespaceLine segments rootedIds |> Option.map (fun line -> name, line))
    |> Option.orElseWith (fun () ->
        match rootedIds with
        | galatea :: app :: rest when forbidAppRoot && galatea.idText = "Galatea" && app.idText = "App" ->
            match rest with
            | next :: _ when Set.contains next.idText appSublayers -> None
            | _ -> Some("Galatea.App", app.idRange.StartLine)
        | _ -> None)

let rec private qualifiedIds expression =
    match expression with
    | SynExpr.Ident ident -> Some [ ident ]
    | SynExpr.LongIdent(longDotId = lid) -> Some lid.LongIdent
    | SynExpr.DotGet(expr = receiver; longDotId = members) ->
        qualifiedIds receiver |> Option.map (fun ids -> ids @ members.LongIdent)
    | _ -> None

type SourceCheck =
    { Failures: string array
      CatchAlls: int
      DocumentedBoundaries: int
      RethrowingCatchAlls: int }

let private checker = FSharpChecker.Create()

let checkSource (relative: string) (source: string) =
    let lines = source.Split('\n') |> Array.map _.TrimEnd('\r')

    let layer =
        layerRules
        |> List.tryFind (fun (directory, _, _) -> relative.StartsWith(directory, StringComparison.Ordinal))

    let failures = ResizeArray<string>()
    let mutable catchAlls = 0
    let mutable rethrowingCatchAlls = 0
    let mutable documentedBoundaries = 0

    let options =
        { FSharpParsingOptions.Default with
            // Allow the parser to return an anonymous module so the layer rule can report its location.
            IsExe = layer.IsSome
            SourceFiles = [| relative |] }

    let parsed =
        checker.ParseFile(relative, SourceText.ofString source, options)
        |> Async.RunSynchronously

    if parsed.ParseHadErrors then
        failures.Add($"{relative}: failed to parse F# syntax tree.")
    else
        let layerViolations = Collections.Generic.HashSet<string * int>()

        let checkIds =
            match layer with
            | Some(_, expected, forbidden) ->
                checkDeclarations relative expected parsed.ParseTree failures
                let forbidAppRoot = expected <> [ "Galatea"; "App"; "Backend" ]

                fun ids ->
                    checkNamespaceIds forbidden forbidAppRoot ids
                    |> Option.iter (layerViolations.Add >> ignore)
            | None -> ignore

        walkAst
            (fun node ->
                match node with
                | :? SynExpr as expression ->
                    match expression with
                    | SynExpr.TryWith(withCases = clauses) ->
                        for SynMatchClause(pat = pattern; whenExpr = guard; resultExpr = body; range = clauseRange) in
                            clauses do
                            if catchesEverything pattern then
                                catchAlls <- catchAlls + 1

                                if guard.IsNone && alwaysRethrows body then
                                    rethrowingCatchAlls <- rethrowingCatchAlls + 1
                                elif hasColocatedBoundary lines clauseRange then
                                    documentedBoundaries <- documentedBoundaries + 1
                                else
                                    failures.Add(
                                        $"{relative}:{clauseRange.StartLine}: catch-all handler must rethrow or have a colocated '// boundary: <reason>' comment."
                                    )
                    | SynExpr.DotGet _ when layer.IsSome -> qualifiedIds expression |> Option.iter checkIds
                    | _ -> ()
                | :? SynLongIdent as lid when layer.IsSome -> checkIds lid.LongIdent
                | :? SynModuleDecl as declaration when layer.IsSome ->
                    match declaration with
                    | SynModuleDecl.ModuleAbbrev(longId = ids) -> checkIds ids
                    | _ -> ()
                | _ -> ())
            (box parsed.ParseTree)

        for namespaceName, line in layerViolations |> Seq.sortBy (fun (name, line) -> line, name) do
            failures.Add($"{relative}:{line}: forbidden cross-layer reference to {namespaceName}.")

    { Failures = failures.ToArray()
      CatchAlls = catchAlls
      DocumentedBoundaries = documentedBoundaries
      RethrowingCatchAlls = rethrowingCatchAlls }

let checkRepository (repo: string) =
    let checks =
        Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.fs", SearchOption.AllDirectories)
        |> Seq.sort
        |> Seq.choose (fun path ->
            let relative = Path.GetRelativePath(repo, path).Replace('\\', '/')

            if
                relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal)
            then
                None
            else
                Some(checkSource relative (File.ReadAllText path)))
        |> Seq.toArray

    let failures = checks |> Array.collect _.Failures

    if failures.Length > 0 then
        for failure in failures do
            eprintfn "%s" failure

        failwithf "Source checks failed with %d violation(s)." failures.Length

    printfn
        "Checked %d files: %d catch-all handlers (%d boundary, %d rethrow); module boundaries clean."
        checks.Length
        (checks |> Array.sumBy _.CatchAlls)
        (checks |> Array.sumBy _.DocumentedBoundaries)
        (checks |> Array.sumBy _.RethrowingCatchAlls)
