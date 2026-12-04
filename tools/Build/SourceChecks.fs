module Galatea.Build.SourceChecks

open System
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

// Parse production F# sources with the pinned SDK parser and enforce structural invariants:
// 1. Catch-all handlers either rethrow unconditionally or carry a colocated `// boundary: <reason>` comment.
// 2. Subsystem directories declare their assigned namespace and only reference allowed layers (`ARCHITECTURE.md`).
// 3. InvalidOperationException handlers guard process termination races or JSON property-name decoding.
// 4. StartsWith/EndsWith calls specify comparison semantics, except char literals/annotations and explicit spans.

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
    | SynExpr.YieldOrReturnFrom(expr = inner)
    | SynExpr.DoBang(expr = inner) -> alwaysRethrows inner
    | SynExpr.Sequential(expr2 = second) -> alwaysRethrows second
    | SynExpr.LetOrUse({ Body = body })
    | SynExpr.TryFinally(tryExpr = body) -> alwaysRethrows body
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
    [
        "src/Galatea.Agent/", "Galatea.Agent", []
        "src/Galatea.App/Common/", "Galatea.App.Common", []
        "src/Galatea.App/Media/", "Galatea.App.Media", [ "Galatea.App.Common" ]
        "src/Galatea.App/Protocol/", "Galatea.Protocol", [ "Galatea.App.Common" ]
        "src/Galatea.App/Terminal/", "Galatea.Terminal", [ "Galatea.App.Common" ]
        "src/Galatea.App/Avatar/", "Galatea.Avatar", [ "Galatea.App.Common"; "Galatea.Terminal" ]
        "src/Galatea.App/Tui/",
        "Galatea.Tui",
        [
            "Galatea.App.Common"
            "Galatea.Protocol"
            "Galatea.Terminal"
            "Galatea.Avatar"
        ]
        "src/Galatea.App/Providers/",
        "Galatea.App.Providers",
        [ "Galatea.App.Common"; "Galatea.App.Media"; "Galatea.Agent" ]
        "src/Galatea.App/Tools/", "Galatea.App.Tools", [ "Galatea.App.Common"; "Galatea.Agent" ]
        "src/Galatea.App/Transport/", "Galatea.App.Transport", [ "Galatea.App.Common"; "Galatea.Protocol" ]
        "src/Galatea.App/Backend/",
        "Galatea.App.Backend",
        [
            "Galatea.App"
            "Galatea.App.Common"
            "Galatea.App.Media"
            "Galatea.App.Providers"
            "Galatea.App.Tools"
            "Galatea.App.Transport"
            "Galatea.Agent"
            "Galatea.Protocol"
        ]
    ]
    |> List.map (fun (directory, expected, allowed) ->
        directory, expected.Split('.') |> List.ofArray, Set.ofList (expected :: allowed))

let private namespaces =
    "Galatea.App"
    :: (layerRules |> List.map (fun (_, expected, _) -> String.concat "." expected))
    |> List.sortByDescending String.length
    |> List.map (fun name -> name, name.Split('.') |> List.ofArray)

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

let private withoutGlobalQualifier (ids: Ident list) =
    match ids with
    | root :: rest when root.idText = "`global`" -> rest
    | _ -> ids

// This syntax check uses explicit namespace paths. Resolving relative references such as
// Agent.X after open Galatea requires scope and name resolution.
let private checkNamespaceIds allowed ids =
    let rootedIds = withoutGlobalQualifier ids

    namespaces
    |> List.tryPick (fun (name, segments) -> namespaceLine segments rootedIds |> Option.map (fun line -> name, line))
    |> Option.bind (fun (name, line) ->
        if Set.contains name allowed then
            None
        elif
            allowed = Set.singleton "Galatea.Agent"
            && name.StartsWith("Galatea.App.", StringComparison.Ordinal)
        then
            Some("Galatea.App", rootedIds[1].idRange.StartLine)
        else
            Some(name, line))

let rec private qualifiedIds expression =
    match expression with
    | SynExpr.Ident ident -> Some [ ident ]
    | SynExpr.LongIdent(longDotId = lid) -> Some lid.LongIdent
    | SynExpr.DotGet(expr = receiver; longDotId = members) ->
        qualifiedIds receiver |> Option.map (fun ids -> ids @ members.LongIdent)
    | _ -> None

let rec private catchesInvalidOperation =
    function
    | SynPat.IsInst(pat = SynType.LongIdent name) ->
        match withoutGlobalQualifier name.LongIdent |> List.map _.idText with
        | [ "InvalidOperationException" ]
        | [ "System"; "InvalidOperationException" ] -> true
        | _ -> false
    | SynPat.Paren(pat = inner)
    | SynPat.As(lhsPat = inner) -> catchesInvalidOperation inner
    | SynPat.Or(lhsPat = left; rhsPat = right) -> catchesInvalidOperation left || catchesInvalidOperation right
    | _ -> false

let rec private withoutParens =
    function
    | SynExpr.Paren(expr = inner) -> withoutParens inner
    | expression -> expression

let rec private withoutTypeParens =
    function
    | SynType.Paren(innerType = inner) -> withoutTypeParens inner
    | syntax -> syntax

let private isSpanName ids =
    match withoutGlobalQualifier ids |> List.map _.idText with
    | [ "Span" ]
    | [ "ReadOnlySpan" ]
    | [ "System"; "Span" ]
    | [ "System"; "ReadOnlySpan" ] -> true
    | _ -> false

let rec private isSpanType syntax =
    match withoutTypeParens syntax with
    | SynType.LongIdent lid -> isSpanName lid.LongIdent
    | SynType.App(typeName = name) -> isSpanType name
    | _ -> false

let rec private isSpanTarget expression =
    match expression with
    | SynExpr.Paren(expr = inner)
    | SynExpr.TypeApp(expr = inner) -> isSpanTarget inner
    | SynExpr.Ident ident -> isSpanName [ ident ]
    | SynExpr.DotGet(longDotId = lid)
    | SynExpr.LongIdent(longDotId = lid) ->
        (List.last lid.LongIdent).idText = "AsSpan"
        || (qualifiedIds expression |> Option.exists isSpanName)
    | _ -> false

// Only the resulting expression supplies span evidence; a nested AsSpan followed by
// ToString, for example, must not exempt a culture-sensitive string call.
let private isSpanExpression expression =
    match withoutParens expression with
    | SynExpr.App(funcExpr = target) -> isSpanTarget target
    | SynExpr.Typed(targetType = name)
    | SynExpr.New(targetType = name) -> isSpanType name
    | _ -> false

let rec private isCharExpression expression =
    match withoutParens expression with
    | SynExpr.Const(SynConst.Char _, _) -> true
    | SynExpr.Typed(expr = inner; targetType = name) ->
        isCharExpression inner
        || match withoutTypeParens name with
           | SynType.LongIdent lid ->
               match withoutGlobalQualifier lid.LongIdent |> List.map _.idText with
               | [ "char" ]
               | [ "System"; "Char" ] -> true
               | _ -> false
           | _ -> false
    | _ -> false

let rec private comparisonMember shorthand expression =
    match withoutParens expression with
    | SynExpr.Typed(expr = inner) -> comparisonMember shorthand inner
    | SynExpr.LongIdent(longDotId = lid) when lid.LongIdent.Length > 1 -> Some(List.last lid.LongIdent, false)
    | SynExpr.DotGet(expr = receiver; longDotId = lid) -> Some(List.last lid.LongIdent, isSpanExpression receiver)
    | SynExpr.Ident ident when shorthand -> Some(ident, false)
    | SynExpr.DotLambda(expr = body) -> comparisonMember true body
    | _ -> None

// This syntax check recognizes direct members and explicit char/span evidence. Variable types,
// method-value bindings, and custom AsSpan return types require name and type resolution.
let private checkStringComparison path expression =
    let checkCall target argument =
        // _.StartsWith("x") wraps the application; _.StartsWith "x" wraps its target.
        let shorthand =
            match path with
            | SyntaxNode.SynExpr(SynExpr.DotLambda _) :: _ -> true
            | _ -> false

        match comparisonMember shorthand target with
        | Some(ident, spanReceiver) when ident.idText = "StartsWith" || ident.idText = "EndsWith" ->
            match withoutParens argument with
            | SynExpr.Tuple(isStruct = false; exprs = _ :: _ :: _)
            | SynExpr.Const(SynConst.Unit, _) -> None
            | _ when spanReceiver || isCharExpression argument || isSpanExpression argument -> None
            | _ -> Some ident
        | _ -> None

    match expression with
    | SynExpr.App(
        funcExpr = SynExpr.App(isInfix = true; funcExpr = SynExpr.LongIdent(longDotId = op); argExpr = left)
        argExpr = right) ->
        match identText op with
        | "op_PipeRight" -> checkCall right left
        | "op_PipeLeft" -> checkCall left right
        | _ -> None
    | SynExpr.App(funcExpr = target; argExpr = argument) -> checkCall target argument
    | _ -> None

let private memberReceiver name expression =
    qualifiedIds (withoutParens expression)
    |> Option.bind (fun ids ->
        match List.rev ids with
        | memberId :: (_ :: _ as receiver) when memberId.idText = name -> Some(List.rev receiver |> List.map _.idText)
        | _ -> None)

let private killsProcess receiver expression =
    match withoutParens expression with
    | SynExpr.App(funcExpr = target; argExpr = argument) ->
        match withoutParens argument with
        | SynExpr.Const((SynConst.Bool true | SynConst.Unit), _) -> memberReceiver "Kill" target = Some receiver
        | _ -> false
    | _ -> false

let private guardedProcessExit tryBody guard =
    guard
    |> Option.bind (memberReceiver "HasExited")
    |> Option.exists (fun receiver ->
        match withoutParens tryBody with
        | SynExpr.IfThenElse(ifExpr = condition; thenExpr = branch; elseExpr = None) ->
            match withoutParens condition with
            | SynExpr.App(funcExpr = SynExpr.Ident negate; argExpr = argument) when negate.idText = "not" ->
                memberReceiver "HasExited" argument = Some receiver
                && killsProcess receiver branch
            | _ -> false
        | body -> killsProcess receiver body)

let private guardedJsonPropertyName relative tryBody guard handler =
    relative = "src/Galatea.Agent/Loop.fs"
    && Option.isNone guard
    && match withoutParens tryBody, withoutParens handler with
       | SynExpr.App(funcExpr = SynExpr.Ident some; argExpr = name), SynExpr.Ident none ->
           some.idText = "ValueSome"
           && none.idText = "ValueNone"
           && memberReceiver "Name" name = Some [ "property" ]
       | _ -> false

let rec private checkAttributes checkIds (attributes: SynAttributes) =
    for group in attributes do
        for attribute in group.Attributes do
            checkIds attribute.TypeName.LongIdent
            checkAttributeExpression checkIds attribute.ArgExpr

and private checkType checkIds syntax =
    let visit = checkType checkIds

    match syntax with
    | SynType.LongIdent lid -> checkIds lid.LongIdent
    | SynType.App(typeName = name; typeArgs = args) ->
        visit name
        List.iter visit args
    | SynType.LongIdentApp(typeName = name; longDotId = lid; typeArgs = args) ->
        visit name
        checkIds lid.LongIdent
        List.iter visit args
    | SynType.Tuple(path = segments) ->
        for segment in segments do
            match segment with
            | SynTupleTypeSegment.Type name -> visit name
            | _ -> ()
    | SynType.AnonRecd(fields = fields) ->
        for _, name in fields do
            visit name
    | SynType.Array(elementType = name)
    | SynType.HashConstraint(innerType = name)
    | SynType.MeasurePower(baseMeasure = name)
    | SynType.WithNull(innerType = name)
    | SynType.Paren(innerType = name) -> visit name
    | SynType.SignatureParameter(attributes = attributes; usedType = name) ->
        checkAttributes checkIds attributes
        visit name
    | SynType.Fun(argType = left; returnType = right)
    | SynType.StaticConstantNamed(ident = left; value = right)
    | SynType.Or(lhsType = left; rhsType = right) ->
        visit left
        visit right
    | SynType.WithGlobalConstraints(typeName = name; constraints = constraints) ->
        visit name
        List.iter (checkConstraint checkIds) constraints
    | SynType.Intersection(types = types) -> List.iter visit types
    | _ -> ()

and private checkAttributeExpression checkIds expression =
    let visit = checkAttributeExpression checkIds

    match expression with
    | SynExpr.LongIdent(longDotId = lid) -> checkIds lid.LongIdent
    | SynExpr.DotGet _ -> qualifiedIds expression |> Option.iter checkIds
    | SynExpr.Paren(expr = inner)
    | SynExpr.Quote(quotedExpr = inner)
    | SynExpr.ArrayOrListComputed(expr = inner) -> visit inner
    | SynExpr.Sequential(expr1 = first; expr2 = second) ->
        visit first
        visit second
    | SynExpr.Tuple(exprs = items)
    | SynExpr.ArrayOrList(exprs = items) -> List.iter visit items
    | SynExpr.App(funcExpr = target; argExpr = argument) ->
        visit target
        visit argument
    | SynExpr.TypeApp(expr = inner; typeArgs = args) ->
        visit inner
        List.iter (checkType checkIds) args
    | SynExpr.Typed(expr = inner; targetType = name)
    | SynExpr.New(expr = inner; targetType = name) ->
        visit inner
        checkType checkIds name
    | _ -> ()

and private checkConstraint checkIds =
    function
    | SynTypeConstraint.WhereTyparDefaultsToType(typeName = name)
    | SynTypeConstraint.WhereTyparSubtypeOfType(typeName = name)
    | SynTypeConstraint.WhereSelfConstrained(selfConstraint = name) -> checkType checkIds name
    | SynTypeConstraint.WhereTyparSupportsMember(typars = name; memberSig = signature) ->
        checkType checkIds name
        checkMemberSignature checkIds signature
    | SynTypeConstraint.WhereTyparIsEnum(typeArgs = args)
    | SynTypeConstraint.WhereTyparIsDelegate(typeArgs = args) -> List.iter (checkType checkIds) args
    | _ -> ()

and private checkMemberSignature checkIds =
    function
    | SynMemberSig.Member(memberSig = signature) -> checkValueSignature checkIds signature
    | SynMemberSig.Interface(interfaceType = name)
    | SynMemberSig.Inherit(inheritedType = name) -> checkType checkIds name
    | SynMemberSig.ValField(field = field) -> checkField checkIds field
    | SynMemberSig.NestedType _ -> ()

and private checkField checkIds (SynField(attributes = attributes; fieldType = name)) =
    checkAttributes checkIds attributes
    checkType checkIds name

and private checkValueSignature
    checkIds
    (SynValSig(attributes = attributes; explicitTypeParams = SynValTyparDecls(typars, _); synType = name))
    =
    checkAttributes checkIds attributes
    typars |> Option.iter (checkTypeParameters checkIds)
    checkType checkIds name

and private checkTypeParameters checkIds parameters =
    let visit (SynTyparDecl(attributes = attributes; intersectionConstraints = constraints)) =
        checkAttributes checkIds attributes
        List.iter (checkType checkIds) constraints

    match parameters with
    | SynTyparDecls.PostfixList(decls = decls; constraints = constraints) ->
        List.iter visit decls
        List.iter (checkConstraint checkIds) constraints
    | SynTyparDecls.PrefixList(decls = decls) -> List.iter visit decls
    | SynTyparDecls.SinglePrefix(decl = decl) -> visit decl

let private checkComponent
    checkIds
    (SynComponentInfo(attributes = attributes; typeParams = parameters; constraints = constraints))
    =
    checkAttributes checkIds attributes
    parameters |> Option.iter (checkTypeParameters checkIds)
    List.iter (checkConstraint checkIds) constraints

let private checkUnionCase checkIds (SynUnionCase(attributes = attributes; caseType = kind)) =
    checkAttributes checkIds attributes

    match kind with
    | SynUnionCaseKind.Fields fields -> List.iter (checkField checkIds) fields
    | SynUnionCaseKind.FullType(fullType = name) -> checkType checkIds name

let private checkException checkIds (SynExceptionDefnRepr(attributes = attributes; caseName = case; longId = ids)) =
    checkAttributes checkIds attributes
    checkUnionCase checkIds case
    Option.iter checkIds ids

let private checkSimpleType checkIds =
    function
    | SynTypeDefnSimpleRepr.TypeAbbrev(rhsType = name) -> checkType checkIds name
    | SynTypeDefnSimpleRepr.Record(recordFieldsAndSpreads = fields) ->
        for field in fields do
            match field with
            | SynFieldOrSpread.Field field -> checkField checkIds field
            | SynFieldOrSpread.Spread(SynTypeSpread(ty = name)) -> checkType checkIds name
    | SynTypeDefnSimpleRepr.Union(unionCases = cases) -> List.iter (checkUnionCase checkIds) cases
    | SynTypeDefnSimpleRepr.Enum(cases = cases) ->
        for SynEnumCase(attributes = attributes; valueExpr = value) in cases do
            checkAttributes checkIds attributes
            checkAttributeExpression checkIds value
    | SynTypeDefnSimpleRepr.General(inherits = inherits; slotsigs = signatures; fields = fields) ->
        for name, _, _ in inherits do
            checkType checkIds name

        for signature, _ in signatures do
            checkValueSignature checkIds signature

        List.iter (checkField checkIds) fields
    | SynTypeDefnSimpleRepr.Exception repr -> checkException checkIds repr
    | _ -> ()

let private checkOpen checkIds =
    function
    | SynOpenDeclTarget.ModuleOrNamespace(longId = lid) -> checkIds lid.LongIdent
    | SynOpenDeclTarget.Type(typeName = name) -> checkType checkIds name

let rec private checkPattern checkIds pattern =
    let visit = checkPattern checkIds

    match pattern with
    | SynPat.Typed(pat = inner; targetType = name) ->
        checkType checkIds name
        visit inner
    | SynPat.Attrib(pat = inner; attributes = attributes) ->
        checkAttributes checkIds attributes
        visit inner
    | SynPat.Paren(pat = inner)
    | SynPat.FromParseError(pat = inner) -> visit inner
    | SynPat.Tuple(elementPats = patterns)
    | SynPat.ArrayOrList(elementPats = patterns)
    | SynPat.Ands(pats = patterns) -> List.iter visit patterns
    | SynPat.As(lhsPat = left; rhsPat = right)
    | SynPat.Or(lhsPat = left; rhsPat = right)
    | SynPat.ListCons(lhsPat = left; rhsPat = right) ->
        visit left
        visit right
    | SynPat.LongIdent(longDotId = lid; argPats = arguments) ->
        checkIds lid.LongIdent

        match arguments with
        | SynArgPats.Pats patterns -> List.iter visit patterns
        | SynArgPats.NamePatPairs(pats = pairs) ->
            for NamePatPairField(fieldName = lid; pat = inner) in pairs do
                checkIds lid.LongIdent
                visit inner
    | SynPat.Record(fieldPats = fields) ->
        for NamePatPairField(fieldName = lid; pat = inner) in fields do
            checkIds lid.LongIdent
            visit inner
    | SynPat.IsInst(pat = name) -> checkType checkIds name
    | _ -> ()

let private checkMemberTypes checkIds =
    function
    | SynMemberDefn.Open(target = target) -> checkOpen checkIds target
    | SynMemberDefn.Inherit(baseType = name) -> Option.iter (checkType checkIds) name
    | SynMemberDefn.ImplicitInherit(inheritType = name)
    | SynMemberDefn.Interface(interfaceType = name) -> checkType checkIds name
    | SynMemberDefn.ValField(fieldInfo = field) -> checkField checkIds field
    | SynMemberDefn.AbstractSlot(slotSig = signature) -> checkValueSignature checkIds signature
    | SynMemberDefn.ImplicitCtor(attributes = attributes; ctorArgs = arguments) ->
        checkAttributes checkIds attributes
        checkPattern checkIds arguments
    | SynMemberDefn.AutoProperty(attributes = attributes; typeOpt = name) ->
        checkAttributes checkIds attributes
        Option.iter (checkType checkIds) name
    | _ -> ()

type SourceCheck =
    {
        Failures: string array
        CatchAlls: int
        DocumentedBoundaries: int
        RethrowingCatchAlls: int
    }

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
            SourceFiles = [| relative |]
        }

    let parsed =
        checker.ParseFile(relative, SourceText.ofString source, options)
        |> Async.RunSynchronously

    if parsed.ParseHadErrors then
        failures.Add($"{relative}: failed to parse F# syntax tree.")
    else
        let layerViolations = Collections.Generic.HashSet<string * int>()

        let checkIds =
            match layer with
            | Some(_, expected, allowed) ->
                checkDeclarations relative expected parsed.ParseTree failures

                fun ids -> checkNamespaceIds allowed ids |> Option.iter (layerViolations.Add >> ignore)
            | None -> ignore

        ParsedInput.fold
            (fun () path node ->
                match node with
                | SyntaxNode.SynExpr expression ->
                    checkStringComparison path expression
                    |> Option.iter (fun ident ->
                        failures.Add(
                            $"{relative}:{ident.idRange.StartLine}: {ident.idText} with one string argument must specify StringComparison or explicit ignoreCase and culture arguments."
                        ))

                    match expression with
                    | SynExpr.TryWith(tryExpr = tryBody; withCases = clauses) ->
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
                            elif
                                catchesInvalidOperation pattern
                                && not (
                                    guardedProcessExit tryBody guard
                                    || guardedJsonPropertyName relative tryBody guard body
                                )
                            then
                                failures.Add(
                                    $"{relative}:{clauseRange.StartLine}: InvalidOperationException may only guard a process Kill with HasExited on the same process or JSON property-name decoding in ToolArguments."
                                )
                    | SynExpr.TypeApp(typeArgs = args) -> List.iter (checkType checkIds) args
                    | SynExpr.New(targetType = name) -> checkType checkIds name
                    | SynExpr.ObjExpr(objType = name; extraImpls = interfaces) ->
                        checkType checkIds name

                        for SynInterfaceImpl(interfaceTy = name) in interfaces do
                            checkType checkIds name
                    | SynExpr.TraitCall(traitSig = signature) -> checkMemberSignature checkIds signature
                    | SynExpr.LongIdent(longDotId = lid)
                    | SynExpr.LongIdentSet(longDotId = lid)
                    | SynExpr.NamedIndexedPropertySet(longDotId = lid) -> checkIds lid.LongIdent
                    | SynExpr.DotGet _ -> qualifiedIds expression |> Option.iter checkIds
                    | SynExpr.Record(recordFields = fields) ->
                        for field in fields do
                            match field with
                            | SynExprRecordFieldOrSpread.Field(SynExprRecordField(fieldName = (lid, _)), _) ->
                                checkIds lid.LongIdent
                            | SynExprRecordFieldOrSpread.Spread _ -> ()
                    | SynExpr.AnonRecd(recordFields = fields) ->
                        for field in fields do
                            match field with
                            | SynExprAnonRecordFieldOrSpread.Field(SynExprAnonRecordField(fieldName = lid), _) ->
                                checkIds lid.LongIdent
                            | SynExprAnonRecordFieldOrSpread.Spread _ -> ()
                    | _ -> ()
                | SyntaxNode.SynType syntax -> checkType checkIds syntax
                | SyntaxNode.SynPat(SynPat.Attrib(attributes = attributes)) -> checkAttributes checkIds attributes
                | SyntaxNode.SynPat(SynPat.LongIdent(longDotId = lid; typarDecls = parameters)) ->
                    checkIds lid.LongIdent

                    Option.iter
                        (fun (SynValTyparDecls(typars, _)) -> Option.iter (checkTypeParameters checkIds) typars)
                        parameters
                | SyntaxNode.SynTypeDefn(SynTypeDefn(typeInfo = info; typeRepr = repr; members = members)) ->
                    checkComponent checkIds info
                    List.iter (checkMemberTypes checkIds) members

                    match repr with
                    | SynTypeDefnRepr.Simple(simpleRepr = simple) -> checkSimpleType checkIds simple
                    | SynTypeDefnRepr.Exception repr -> checkException checkIds repr
                    | SynTypeDefnRepr.ObjectModel(members = members) -> List.iter (checkMemberTypes checkIds) members
                | SyntaxNode.SynModuleOrNamespace(SynModuleOrNamespace(attribs = attributes)) ->
                    checkAttributes checkIds attributes
                | SyntaxNode.SynBinding(SynBinding(attributes = attributes)) -> checkAttributes checkIds attributes
                | SyntaxNode.SynModule(SynModuleDecl.Attributes(attributes = attributes)) ->
                    checkAttributes checkIds attributes
                | SyntaxNode.SynModule(SynModuleDecl.NestedModule(moduleInfo = info)) -> checkComponent checkIds info
                | SyntaxNode.SynMemberDefn declaration -> checkMemberTypes checkIds declaration
                | SyntaxNode.SynModule(SynModuleDecl.Exception(exnDefn = SynExceptionDefn(exnRepr = repr))) ->
                    checkException checkIds repr
                | SyntaxNode.SynPat(SynPat.Record(fieldPats = fields)) ->
                    for NamePatPairField(fieldName = lid) in fields do
                        checkIds lid.LongIdent
                | SyntaxNode.SynModule(SynModuleDecl.ModuleAbbrev(longId = ids)) -> checkIds ids
                | SyntaxNode.SynModule(SynModuleDecl.Open(target = target)) -> checkOpen checkIds target
                | _ -> ())
            ()
            parsed.ParseTree

        for namespaceName, line in layerViolations |> Seq.sortBy (fun (name, line) -> line, name) do
            failures.Add($"{relative}:{line}: forbidden cross-layer reference to {namespaceName}.")

    {
        Failures = failures.ToArray()
        CatchAlls = catchAlls
        DocumentedBoundaries = documentedBoundaries
        RethrowingCatchAlls = rethrowingCatchAlls
    }

let checkRepository (repo: string) =
    let checks =
        [ "src"; "tools/Build" ]
        |> Seq.collect (fun directory ->
            Directory.EnumerateFiles(Path.Combine(repo, directory), "*.fs", SearchOption.AllDirectories))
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
        "Checked %d files: %d catch-all handlers (%d boundary, %d rethrow); module boundaries and string comparisons clean."
        checks.Length
        (checks |> Array.sumBy _.CatchAlls)
        (checks |> Array.sumBy _.DocumentedBoundaries)
        (checks |> Array.sumBy _.RethrowingCatchAlls)
