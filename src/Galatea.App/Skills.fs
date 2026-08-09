namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type SkillsFailure =
    | InvalidLimit
    | InvalidDirectory of string
    | InvalidSkill of string
    | ResultCapacityTooSmall

type private Skill =
    { name: string
      description: string
      source: string
      digest: ContentDigest }

module Skills =

    [<Literal>]
    let authority = "galatea.skills"

    [<Literal>]
    let private maximumSkills = 64

    [<Literal>]
    let private maximumDescriptionBytes = 1024L

    [<Literal>]
    let private maximumResourceBytes = 1024 * 1024

    let private implementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-agent-skills-v1")
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the Agent Skills implementation: %A" failure))

    let private invalidSkill source reason =
        Error(SkillsFailure.InvalidSkill(sprintf "%s: %s" source reason))

    let private isLink (path: string) =
        try
            File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    let private validName (value: string) =
        value.Length > 0
        && value.Length <= 64
        && value
           |> Seq.forall (fun character ->
               Char.IsAsciiLetterLower character
               || Char.IsAsciiDigit character
               || character = '-')
        && Char.IsAsciiLetterOrDigit value[0]
        && Char.IsAsciiLetterOrDigit value[value.Length - 1]
        && not (value.Contains("--", StringComparison.Ordinal))

    let private scalar (value: string) =
        let value = value.Trim()

        if value.Length >= 2 && value[0] = '"' && value[value.Length - 1] = '"' then
            try
                JsonSerializer.Deserialize<string> value
            with :? JsonException ->
                value
        elif value.Length >= 2 && value[0] = '\'' && value[value.Length - 1] = '\'' then
            value.Substring(1, value.Length - 2).Replace("''", "'", StringComparison.Ordinal)
        else
            value

    let private metadata (source: string) (text: string) =
        let lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split([| '\n' |])

        if
            lines.Length < 3
            || not (String.Equals(lines[0].Trim(), "---", StringComparison.Ordinal))
        then
            invalidSkill source "SKILL.md must start with YAML frontmatter"
        else
            let closing =
                lines
                |> Array.mapi (fun index line -> index, line)
                |> Array.tryFind (fun (index, line) ->
                    index > 0 && String.Equals(line.Trim(), "---", StringComparison.Ordinal))
                |> Option.map fst

            match closing with
            | None -> invalidSkill source "SKILL.md frontmatter is not closed"
            | Some closing ->
                let fields =
                    [ 1 .. closing - 1 ]
                    |> List.choose (fun index ->
                        let line = lines[index]

                        if String.IsNullOrWhiteSpace line || Char.IsWhiteSpace line[0] then
                            None
                        else
                            let colon = line.IndexOf ':'

                            if colon <= 0 then
                                None
                            else
                                Some(line.Substring(0, colon).Trim(), line.Substring(colon + 1).Trim()))

                let unique name =
                    fields
                    |> List.filter (fst >> fun field -> String.Equals(field, name, StringComparison.Ordinal))
                    |> function
                        | [ _, value ] -> Some(scalar value)
                        | [] -> None
                        | _ -> invalidOp (sprintf "skill metadata field '%s' is duplicated" name)

                try
                    match unique "name", unique "description" with
                    | Some name, Some description when validName name && not (String.IsNullOrWhiteSpace description) ->
                        match ExactText.tryCreate maximumDescriptionBytes description with
                        | Ok _ -> Ok(name, description)
                        | Error _ -> invalidSkill source "description exceeds 1024 UTF-8 bytes"
                    | Some _, Some _ -> invalidSkill source "name or description is invalid"
                    | _ -> invalidSkill source "name and description metadata are required"
                with :? InvalidOperationException as failure ->
                    invalidSkill source failure.Message

    let private discover maximumFileBytes directory =
        if maximumFileBytes <= 0 then
            Error SkillsFailure.InvalidLimit
        elif not (Directory.Exists directory) then
            Ok []
        elif isLink directory then
            Error(SkillsFailure.InvalidDirectory "the skills directory must not be a link")
        else
            try
                let directories =
                    Directory.EnumerateDirectories directory
                    |> Seq.truncate (maximumSkills + 1)
                    |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
                    |> Seq.toList

                if directories.Length > maximumSkills then
                    Error(SkillsFailure.InvalidDirectory "the skills directory exceeds 64 entries")
                else
                    let rec collect skills =
                        function
                        | [] -> Ok(List.rev skills)
                        | skillDirectory :: tail when isLink skillDirectory ->
                            invalidSkill skillDirectory "skill directories must not be links"
                        | skillDirectory :: tail ->
                            let source = Path.Combine(skillDirectory, "SKILL.md")

                            if not (File.Exists source) then
                                invalidSkill source "SKILL.md is missing"
                            else
                                try
                                    let bytes = BoundedIO.readDirectFile maximumFileBytes "skill instructions" source
                                    let text = UTF8Encoding(false, true).GetString bytes

                                    match metadata source text with
                                    | Error failure -> Error failure
                                    | Ok(name, description) when
                                        not (
                                            String.Equals(
                                                name,
                                                Path.GetFileName skillDirectory,
                                                StringComparison.Ordinal
                                            )
                                        )
                                        ->
                                        invalidSkill source "metadata name must equal the skill directory name"
                                    | Ok(name, description) ->
                                        let digest =
                                            ContentDigest.compute (int64 maximumFileBytes) bytes
                                            |> Result.defaultWith (fun failure ->
                                                invalidOp (sprintf "validated skill digest failed: %A" failure))

                                        collect
                                            ({ name = name
                                               description = description
                                               source = source
                                               digest = digest }
                                             :: skills)
                                            tail
                                with
                                | :? Text.DecoderFallbackException ->
                                    invalidSkill source "SKILL.md must be strict UTF-8"
                                | :? InvalidDataException as failure -> invalidSkill source failure.Message
                                | :? IOException as failure -> invalidSkill source failure.Message
                                | :? UnauthorizedAccessException as failure -> invalidSkill source failure.Message

                    collect [] directories
            with
            | :? IOException as failure -> Error(SkillsFailure.InvalidDirectory failure.Message)
            | :? UnauthorizedAccessException as failure -> Error(SkillsFailure.InvalidDirectory failure.Message)

    let private exact maximum value =
        ExactText.tryCreate maximum value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "skill result text is invalid: %A" failure))

    let private textContent (contentLimits: ContentLimits) maximum value =
        match ExactText.tryCreate maximum value with
        | Error failure -> Error(sprintf "%A" failure)
        | Ok text ->
            StateContent.tryCreate contentLimits [ AgentContent.Text text ]
            |> Result.mapError (fun failure -> sprintf "%A" failure)

    let private diagnostic contentLimits maximum status reason =
        let value = JsonSerializer.Serialize {| status = status; reason = reason |}

        textContent contentLimits maximum value
        |> Result.defaultWith (fun _ ->
            textContent contentLimits maximum "{\"status\":\"refused\"}"
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not construct skill diagnostic: %A" failure)))

    let private singleText input =
        match StateContent.content input with
        | [ AgentContent.Text text ] -> Ok(ExactText.value text)
        | _ -> Error "skill input must be one JSON text value"

    let private unknown allowed (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name allowed))
        |> Option.map _.Name

    let private requiredString (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String && not (isNull (value.GetString())) ->
            Ok(value.GetString())
        | _ -> Error(sprintf "skill input requires string field '%s'" name)

    let private optionalPageSize (root: JsonElement) =
        match root.TryGetProperty "page_size" with
        | false, _ -> Ok 16
        | true, value ->
            let mutable parsed = 0

            if value.TryGetInt32(&parsed) && parsed >= 1 && parsed <= 32 then
                Ok parsed
            else
                Error "skill page_size must be a whole number from 1 through 32"

    let private optionalOffset (root: JsonElement) =
        match root.TryGetProperty "offset" with
        | false, _ -> Ok 0
        | true, value ->
            let mutable parsed = 0

            if value.TryGetInt32(&parsed) && parsed >= 0 then
                Ok parsed
            else
                Error "skill offset must be a non-negative whole number"

    let private catalog maximum contentLimits (skills: Skill list) (root: JsonElement) =
        match unknown (set [ "operation"; "offset"; "page_size" ]) root with
        | Some field -> Error(sprintf "skill catalog does not accept field '%s'" field)
        | None ->
            match optionalOffset root, optionalPageSize root with
            | Ok offset, Ok pageSize ->
                let page = skills |> List.skip (min offset skills.Length) |> List.truncate pageSize
                let items = JsonArray()

                page
                |> List.iter (fun skill ->
                    let item = JsonObject()
                    item["name"] <- JsonValue.Create skill.name
                    item["description"] <- JsonValue.Create skill.description
                    items.Add item)

                let result = JsonObject()
                result["status"] <- JsonValue.Create "ok"
                result["skills"] <- items
                let next = offset + page.Length

                if next < skills.Length then
                    result["next_offset"] <- JsonValue.Create next

                textContent contentLimits maximum (result.ToJsonString())
                |> Result.mapError (fun _ -> "skill catalog page exceeds retained-result capacity")
            | Error failure, _
            | _, Error failure -> Error failure

    let private findSkill (skills: Skill list) name =
        match
            skills
            |> List.tryFind (fun skill -> String.Equals(skill.name, name, StringComparison.Ordinal))
        with
        | Some skill -> Ok skill
        | None -> Error(sprintf "unknown skill '%s'" name)

    let private loadSkill maximumFileBytes maximum contentLimits skills root =
        match unknown (set [ "operation"; "name" ]) root with
        | Some field -> Error(sprintf "skill load does not accept field '%s'" field)
        | None ->
            requiredString "name" root
            |> Result.bind (findSkill skills)
            |> Result.bind (fun skill ->
                try
                    let body =
                        BoundedIO.readDirectUtf8File maximumFileBytes "skill instructions" skill.source

                    let bytes = Utf8.encode body

                    match ContentDigest.compute (int64 maximumFileBytes) bytes with
                    | Ok digest when digest = skill.digest ->
                        let value =
                            "source="
                            + JsonSerializer.Serialize skill.source
                            + "\ndigest="
                            + ContentDigest.toText digest
                            + "\n"
                            + body

                        textContent contentLimits maximum value
                        |> Result.mapError (fun _ -> "skill instructions exceed retained-result capacity")
                    | _ -> Error "skill instructions changed after activation; start a new run"
                with
                | :? InvalidDataException as failure -> Error failure.Message
                | :? IOException as failure -> Error failure.Message
                | :? UnauthorizedAccessException as failure -> Error failure.Message)

    let private safeResourcePath skill requested =
        if String.IsNullOrWhiteSpace requested || Path.IsPathFullyQualified requested then
            Error "skill resource path must be relative"
        else
            let normalized = requested.Replace('\\', '/')
            let segments = normalized.Split('/', StringSplitOptions.None)

            if
                segments.Length < 2
                || (segments[0] <> "scripts"
                    && segments[0] <> "references"
                    && segments[0] <> "assets")
                || segments
                   |> Array.exists (fun segment -> segment = "" || segment = "." || segment = "..")
            then
                Error "skill resources must be below scripts, references, or assets"
            else
                let root = Path.GetDirectoryName skill.source
                let path = Path.GetFullPath(Path.Combine(Array.append [| root |] segments))

                let prefix =
                    Path.TrimEndingDirectorySeparator root + Path.DirectorySeparatorChar.ToString()

                if not (path.StartsWith(prefix, StringComparison.Ordinal)) then
                    Error "skill resource path leaves its package"
                else
                    Ok path

    let private mediaType path =
        Format.imageMediaTypeOf path |> Option.defaultValue "application/octet-stream"

    let private loadResource maximum contentLimits agent skills root =
        match unknown (set [ "operation"; "name"; "path" ]) root with
        | Some field -> Error(sprintf "skill resource does not accept field '%s'" field)
        | None ->
            match requiredString "name" root, requiredString "path" root with
            | Ok name, Ok requested ->
                findSkill skills name
                |> Result.bind (fun skill -> safeResourcePath skill requested |> Result.map (fun path -> skill, path))
                |> Result.bind (fun (skill, path) ->
                    try
                        if not (File.Exists path) || isLink path then
                            Error "skill resource is missing, linked, or not a regular file"
                        else
                            let bytes = BoundedIO.readDirectFile maximumResourceBytes "skill resource" path

                            let inlineText =
                                try
                                    Some(UTF8Encoding(false, true).GetString bytes)
                                with :? Text.DecoderFallbackException ->
                                    None

                            match inlineText with
                            | Some body ->
                                let value =
                                    "source="
                                    + JsonSerializer.Serialize path
                                    + "\npackage_digest="
                                    + ContentDigest.toText skill.digest
                                    + "\n"
                                    + body

                                textContent contentLimits maximum value
                                |> Result.mapError (fun _ -> "text skill resource exceeds retained-result capacity")
                            | None ->
                                Content.publish
                                    contentLimits.maxReferencedBytes
                                    (Agent.store agent)
                                    (mediaType path)
                                    bytes
                                |> Result.mapError (fun failure ->
                                    sprintf "could not retain skill resource: %A" failure)
                                |> Result.bind (fun reference ->
                                    let metadata =
                                        JsonSerializer.Serialize
                                            {| source = path
                                               package_digest = ContentDigest.toText skill.digest
                                               digest = reference |> ExactContentRef.digest |> ContentDigest.toText
                                               media_type = ExactContentRef.mediaType reference
                                               byte_length = ExactContentRef.byteLength reference |}

                                    match ExactText.tryCreate maximum metadata with
                                    | Error _ -> Error "skill resource metadata exceeds retained-result capacity"
                                    | Ok text ->
                                        StateContent.tryCreate
                                            contentLimits
                                            [ AgentContent.Text text; AgentContent.Reference reference ]
                                        |> Result.mapError (fun failure ->
                                            sprintf "skill resource is invalid: %A" failure))
                    with
                    | :? InvalidDataException as failure -> Error failure.Message
                    | :? IOException as failure -> Error failure.Message
                    | :? UnauthorizedAccessException as failure -> Error failure.Message)
            | Error failure, _
            | _, Error failure -> Error failure

    let private invoke maximumFileBytes maximum contentLimits agent skills input =
        singleText input
        |> Result.bind (MachineJson.parseObject "skill arguments")
        |> Result.bind (fun root ->
            requiredString "operation" root
            |> Result.bind (function
                | "catalog" -> catalog maximum contentLimits skills root
                | "load" -> loadSkill maximumFileBytes maximum contentLimits skills root
                | "resource" -> loadResource maximum contentLimits agent skills root
                | _ -> Error "skill operation must be catalog, load, or resource"))

    let private adapter maximumFileBytes maximum contentLimits agent skills =
        let prepare input =
            Ok(fun _ (_: CancellationToken) ->
                task {
                    match invoke maximumFileBytes maximum contentLimits agent skills input with
                    | Ok result -> return ToolInvocation.Completed(result, Some ResourceUsage.zero)
                    | Error failure ->
                        return
                            ToolInvocation.Refused(
                                diagnostic contentLimits maximum "refused" failure,
                                Some ResourceUsage.zero
                            )
                })

        let reconcile _ _ =
            Task.FromResult(
                ToolReconciliation.ProvenStopped(
                    diagnostic
                        contentLimits
                        maximum
                        "observation_unavailable"
                        "a previous skill file observation cannot be reconstructed",
                    Some ResourceUsage.zero
                )
            )

        ToolAdapter.create implementation prepare reconcile

    let private credential directory skills =
        let fields =
            skills
            |> List.collect (fun skill -> [ skill.name; skill.description; ContentDigest.toText skill.digest ])

        Canonical.fields ([ "galatea-skills-authority-v1"; directory ] @ fields)
        |> Utf8.encode
        |> ContentDigest.compute Int64.MaxValue
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "skill authority digest failed: %A" failure))
        |> ContentDigest.toText

    let create directory stateLimits agent attemptLimits resources reservation =
        let contentLimits = StateLimits.content stateLimits

        let maximum =
            min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

        if maximum < 1024L then
            Error SkillsFailure.ResultCapacityTooSmall
        else
            let maximumFileBytes = int (min (int64 Int32.MaxValue) (maximum - 512L))

            discover maximumFileBytes directory
            |> Result.map (function
                | [] -> None
                | skills ->
                    let binding =
                        ActionBinding.tryCreate
                            "galatea-agent-skills"
                            implementation
                            authority
                            (credential directory skills)
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "could not construct skill binding: %A" failure))

                    let schema =
                        """{"oneOf":[{"type":"object","additionalProperties":false,"required":["operation"],"properties":{"operation":{"const":"catalog"},"offset":{"type":"integer","minimum":0},"page_size":{"type":"integer","minimum":1,"maximum":32}}},{"type":"object","additionalProperties":false,"required":["operation","name"],"properties":{"operation":{"const":"load"},"name":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["operation","name","path"],"properties":{"operation":{"const":"resource"},"name":{"type":"string"},"path":{"type":"string"}}}]}"""

                    Some
                        { discovery =
                            { name = "skill"
                              description =
                                "List configured Agent Skills, load one exact SKILL.md, or load one explicit package resource. Skill text cannot add authority or tools."
                              inputSchema = schema
                              adapter = adapter maximumFileBytes maximum contentLimits agent skills }
                          grant =
                            { binding = binding
                              limits = attemptLimits
                              resources = resources
                              reservation = reservation
                              notificationRule = None
                              safety =
                                { effect = Some ActionEffectKind.ReadOnly
                                  repeatability = Some Repeatability.unsafeToRepeat
                                  conflicts = Some ConflictScope.broad
                                  recovery = Some RecoveryRule.ReconcileOnly } }
                          availability = ToolAvailability.Published })
