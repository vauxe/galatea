namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime
open YamlDotNet.Core
open YamlDotNet.RepresentationModel

[<RequireQualifiedAccess>]
type SkillsFailure =
    | InvalidLimit
    | InvalidDirectory of string
    | InvalidSkill of string

type SkillCatalogEntry =
    { name: string
      description: string
      source: string
      version: string }

type private ActivatedSkill =
    { name: string
      description: string
      directory: string
      instructions: string
      digest: ContentDigest
      packageDigest: ContentDigest option
      resourceDigests: Map<string, ContentDigest> }

type SkillNotice = { source: string; reason: string }

type SkillActivation =
    { registration: ToolAdapter option
      names: string list
      catalog: SkillCatalogEntry list
      notices: SkillNotice list }

module Skills =

    [<Literal>]
    let private maximumResourceBytes = 1024 * 1024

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
        && Char.IsAsciiLetterOrDigit value[0]
        && Char.IsAsciiLetterOrDigit value[value.Length - 1]
        && not (value.Contains("--", StringComparison.Ordinal))
        && value
           |> Seq.forall (fun character ->
               Char.IsAsciiLetterLower character
               || Char.IsAsciiDigit character
               || character = '-')

    let private characterCount (value: string) =
        let mutable count = 0
        let mutable runes = value.EnumerateRunes()

        while runes.MoveNext() do
            count <- count + 1

        count

    let private fields (mapping: YamlMappingNode) : (string * YamlNode) list =
        mapping.Children
        |> Seq.choose (fun pair ->
            match pair.Key with
            | :? YamlScalarNode as key -> key.Value |> Option.ofObj |> Option.map (fun value -> value, pair.Value)
            | _ -> None)
        |> Seq.toList

    let private scalarField name (values: (string * YamlNode) list) =
        values
        |> List.choose (fun (key, value) ->
            if key = name then
                match value with
                | :? YamlScalarNode as scalar ->
                    match scalar.Value |> Option.ofObj with
                    | Some text -> Some(Ok text)
                    | None -> Some(Error(sprintf "%s must be a string" name))
                | _ -> Some(Error(sprintf "%s must be a string" name))
            else
                None)

    let private validateOptional source (values: (string * YamlNode) list) =
        let oneScalar name validate =
            match scalarField name values with
            | [] -> Ok()
            | [ Ok value ] -> validate value
            | [ Error reason ] -> invalidSkill source reason
            | _ -> invalidSkill source (name + " must occur at most once")

        oneScalar "license" (fun _ -> Ok())
        |> Result.bind (fun () -> oneScalar "allowed-tools" (fun _ -> Ok()))
        |> Result.bind (fun () ->
            oneScalar "compatibility" (fun value ->
                let count = characterCount value

                if count >= 1 && count <= 500 then
                    Ok()
                else
                    invalidSkill source "compatibility must contain 1-500 characters"))
        |> Result.bind (fun () ->
            match values |> List.filter (fst >> (=) "metadata") with
            | [] -> Ok()
            | [ _, (:? YamlMappingNode as metadata) ] ->
                if
                    metadata.Children
                    |> Seq.forall (fun pair ->
                        match pair.Key, pair.Value with
                        | (:? YamlScalarNode as key), (:? YamlScalarNode as value) ->
                            Option.isSome (Option.ofObj key.Value)
                            && Option.isSome (Option.ofObj value.Value)
                        | _ -> false)
                then
                    Ok()
                else
                    invalidSkill source "metadata must map strings to strings"
            | [ _ ] -> invalidSkill source "metadata must be a mapping"
            | _ -> invalidSkill source "metadata must occur at most once")

    let private metadata source (body: string) =
        let lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split '\n'

        if lines.Length < 3 || lines[0].Trim() <> "---" then
            invalidSkill source "SKILL.md must start with YAML frontmatter"
        else
            match
                lines
                |> Array.mapi (fun index line -> index, line)
                |> Array.tryPick (fun (index, line) ->
                    if index > 0 && line.Trim() = "---" then
                        Some index
                    else
                        None)
            with
            | None -> invalidSkill source "SKILL.md frontmatter is not closed"
            | Some closing ->
                try
                    use reader = new StringReader(lines[1 .. closing - 1] |> String.concat "\n")
                    let yaml = YamlStream()
                    yaml.Load reader

                    if yaml.Documents.Count <> 1 then
                        invalidSkill source "frontmatter must contain one YAML document"
                    else
                        match yaml.Documents[0].RootNode with
                        | :? YamlMappingNode as mapping ->
                            let values = fields mapping

                            match scalarField "name" values, scalarField "description" values with
                            | [ Ok name ], [ Ok description ] when
                                validName name
                                && not (String.IsNullOrWhiteSpace description)
                                && characterCount description <= 1024
                                ->
                                validateOptional source values |> Result.map (fun () -> name, description)
                            | _ -> invalidSkill source "name and description must be unique and valid"
                        | _ -> invalidSkill source "frontmatter must be a YAML mapping"
                with :? YamlException as failure ->
                    invalidSkill source ("frontmatter is invalid YAML: " + failure.Message)

    let private readInstructions maximumBytes source =
        try
            if isLink source then
                invalidSkill source "SKILL.md must not be a link"
            else
                let bytes = BoundedIO.readDirectFile maximumBytes "skill instructions" source
                let body = UTF8Encoding(false, true).GetString bytes

                Ok(body, ContentDigest.compute bytes)
        with
        | :? DecoderFallbackException -> invalidSkill source "SKILL.md must be strict UTF-8"
        | :? InvalidDataException as failure -> invalidSkill source failure.Message
        | :? IOException as failure -> invalidSkill source failure.Message
        | :? UnauthorizedAccessException as failure -> invalidSkill source failure.Message

    let private notice source =
        function
        | SkillsFailure.InvalidSkill reason -> { source = source; reason = reason }
        | failure ->
            { source = source
              reason = sprintf "%A" failure }

    let private discover maximumBytes directory =
        if maximumBytes <= 0 then
            Error SkillsFailure.InvalidLimit
        elif not (Directory.Exists directory) then
            Ok([], [])
        elif isLink directory then
            Error(SkillsFailure.InvalidDirectory "the skills directory must not be a link")
        else
            try
                let directories =
                    Directory.EnumerateDirectories directory
                    |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
                    |> Seq.toList

                let rec collect activated notices =
                    function
                    | [] -> Ok(List.rev activated, List.rev notices)
                    | skillDirectory :: tail when isLink skillDirectory ->
                        collect
                            activated
                            ({ source = skillDirectory
                               reason = "skill directories must not be links" }
                             :: notices)
                            tail
                    | skillDirectory :: tail ->
                        let source = Path.Combine(skillDirectory, "SKILL.md")

                        if not (File.Exists source) then
                            collect activated notices tail
                        else
                            match readInstructions maximumBytes source with
                            | Error failure -> collect activated (notice source failure :: notices) tail
                            | Ok(body, digest) ->
                                match metadata source body with
                                | Error failure -> collect activated (notice source failure :: notices) tail
                                | Ok(name, description) ->
                                    let directoryName =
                                        skillDirectory |> Path.GetFileName |> Option.ofObj |> Option.defaultValue ""

                                    if directoryName <> name then
                                        collect
                                            activated
                                            ({ source = source
                                               reason = "metadata name must equal the skill directory name" }
                                             :: notices)
                                            tail
                                    else
                                        collect
                                            ({ name = name
                                               description = description
                                               directory = skillDirectory
                                               instructions = source
                                               digest = digest
                                               packageDigest = None
                                               resourceDigests = Map.empty }
                                             :: activated)
                                            notices
                                            tail

                collect [] [] directories
            with
            | :? IOException as failure -> Error(SkillsFailure.InvalidDirectory failure.Message)
            | :? UnauthorizedAccessException as failure -> Error(SkillsFailure.InvalidDirectory failure.Message)

    let private content limits value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            AgentContent.tryCreate limits [ ContentPart.Text text ]
            |> Result.mapError (sprintf "%A"))

    let private diagnostic limits reason =
        JsonSerializer.Serialize
            {| status = "refused"
               reason = reason |}
        |> content limits
        |> Result.defaultWith (fun _ ->
            content limits "{\"status\":\"refused\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid skill diagnostic: " + failure)))
        |> Problem.create

    let private unknown allowed (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name allowed))
        |> Option.map _.Name

    let private requiredString (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> JsonValue.toResult (sprintf "skill input requires string field '%s'" name) value
        | _ -> Error(sprintf "skill input requires string field '%s'" name)

    let private optionalInt (name: string) minimum maximum fallback (root: JsonElement) =
        match root.TryGetProperty name with
        | false, _ -> Ok fallback
        | true, value ->
            let mutable parsed = 0

            if value.TryGetInt32(&parsed) && parsed >= minimum && parsed <= maximum then
                Ok parsed
            else
                Error(sprintf "skill %s must be from %d through %d" name minimum maximum)

    let private catalog limits skills root =
        match unknown (set [ "operation"; "offset"; "page_size" ]) root with
        | Some field -> Error(sprintf "skill catalog does not accept field '%s'" field)
        | None ->
            match optionalInt "offset" 0 Int32.MaxValue 0 root, optionalInt "page_size" 1 32 16 root with
            | Ok offset, Ok pageSize ->
                let page = skills |> List.skip (min offset skills.Length) |> List.truncate pageSize
                let items = JsonArray()

                for skill in page do
                    let item = JsonObject()
                    item["name"] <- JsonValue.Create skill.name
                    item["description"] <- JsonValue.Create skill.description
                    items.Add item

                let result = JsonObject()
                result["status"] <- JsonValue.Create "ok"
                result["skills"] <- items
                let next = offset + page.Length

                if next < skills.Length then
                    result["next_offset"] <- JsonValue.Create next

                result.ToJsonString() |> content limits
            | Error failure, _
            | _, Error failure -> Error failure

    let private findSkill skills name =
        skills
        |> List.tryFind (fun skill -> String.Equals(skill.name, name, StringComparison.Ordinal))
        |> Option.map Ok
        |> Option.defaultValue (Error(sprintf "unknown skill '%s'" name))

    let private load maximumBytes limits skills root =
        match unknown (set [ "operation"; "name" ]) root with
        | Some field -> Error(sprintf "skill load does not accept field '%s'" field)
        | None ->
            requiredString "name" root
            |> Result.bind (findSkill skills)
            |> Result.bind (fun skill ->
                readInstructions maximumBytes skill.instructions
                |> Result.mapError (sprintf "%A")
                |> Result.bind (fun (body, digest) ->
                    if digest <> skill.digest then
                        Error "skill instructions changed after activation; start a new run"
                    else
                        "source="
                        + JsonSerializer.Serialize skill.instructions
                        + "\nskill_digest="
                        + ContentDigest.toText digest
                        + "\n"
                        + body
                        |> content limits))

    let private resourcePath (skill: ActivatedSkill) requested =
        if String.IsNullOrWhiteSpace requested || Path.IsPathFullyQualified requested then
            Error "skill resource path must be relative"
        else
            let segments = requested.Replace('\\', '/').Split('/', StringSplitOptions.None)

            if
                segments
                |> Array.exists (fun segment -> segment = "" || segment = "." || segment = "..")
            then
                Error "skill resource path must stay within the skill directory"
            else
                let rec resolve parent index =
                    if index = segments.Length then
                        Ok parent
                    else
                        let next = Path.Combine(parent, segments[index])

                        if isLink next then
                            Error "skill resource path must not contain links"
                        else
                            resolve next (index + 1)

                resolve skill.directory 0

    let private mediaType (path: string) =
        match
            Path.GetExtension(path)
            |> Option.ofObj
            |> Option.defaultValue ""
            |> fun extension -> extension.ToLowerInvariant()
        with
        | ".png" -> "image/png"
        | ".jpg"
        | ".jpeg" -> "image/jpeg"
        | ".gif" -> "image/gif"
        | ".webp" -> "image/webp"
        | _ -> "application/octet-stream"

    let private resource limits (store: Store) skills root =
        match unknown (set [ "operation"; "name"; "path" ]) root with
        | Some field -> Error(sprintf "skill resource does not accept field '%s'" field)
        | None ->
            match requiredString "name" root, requiredString "path" root with
            | Ok name, Ok requested ->
                findSkill skills name
                |> Result.bind (fun skill -> resourcePath skill requested |> Result.map (fun path -> skill, path))
                |> Result.bind (fun (skill, path) ->
                    try
                        if not (File.Exists path) then
                            Error "skill resource is missing or is not a regular file"
                        else
                            let bytes = BoundedIO.readDirectFile maximumResourceBytes "skill resource" path

                            let resourceDigest = ContentDigest.compute bytes

                            if
                                not skill.resourceDigests.IsEmpty
                                && Map.tryFind (Path.GetRelativePath(skill.directory, path)) skill.resourceDigests
                                   <> Some resourceDigest
                            then
                                invalidOp "The saved Skill resource was modified."

                            let inlineText =
                                try
                                    Some(UTF8Encoding(false, true).GetString bytes)
                                with :? DecoderFallbackException ->
                                    None

                            let reference mediaType =
                                let captured = store.CaptureContent(limits, mediaType, bytes)

                                AgentContent.tryCreate limits [ ContentPart.Reference captured ]
                                |> Result.mapError (sprintf "%A")

                            match inlineText with
                            | Some body ->
                                let presentation =
                                    "source="
                                    + JsonSerializer.Serialize path
                                    + "\nskill_digest="
                                    + ContentDigest.toText skill.digest
                                    + "\nresource_digest="
                                    + ContentDigest.toText resourceDigest
                                    + "\n"
                                    + body

                                if int64 (Utf8.byteCount presentation) <= limits.maxInlineUtf8Bytes then
                                    content limits presentation
                                else
                                    reference "text/plain; charset=utf-8"
                            | None -> reference (mediaType path)
                    with
                    | :? InvalidOperationException as failure -> Error failure.Message
                    | :? InvalidDataException as failure -> Error failure.Message
                    | :? IOException as failure -> Error failure.Message
                    | :? UnauthorizedAccessException as failure -> Error failure.Message)
            | Error failure, _
            | _, Error failure -> Error failure

    let private invoke maximumBytes limits store skills input =
        MachineJson.parseObject "skill arguments" (ExactText.value input)
        |> Result.bind (fun root ->
            requiredString "operation" root
            |> Result.bind (function
                | "catalog" -> catalog limits skills root
                | "load" -> load maximumBytes limits skills root
                | "resource" -> resource limits store skills root
                | _ -> Error "skill operation must be catalog, load, or resource"))

    let activate directories materializeRoot limits store =
        if
            limits.maxInlineUtf8Bytes < 1024L
            || limits.maxInlineUtf8Bytes > int64 Int32.MaxValue
        then
            Error SkillsFailure.InvalidLimit
        else
            let maximumBytes = int (limits.maxInlineUtf8Bytes - 512L)

            let rec discoverAll skills notices =
                function
                | [] -> Ok(List.rev skills |> List.collect id, List.rev notices |> List.collect id)
                | directory :: tail ->
                    discover maximumBytes directory
                    |> Result.bind (fun (found, foundNotices) ->
                        discoverAll (found :: skills) (foundNotices :: notices) tail)

            discoverAll [] [] directories
            |> Result.map (fun (discovered, discoveryNotices) ->
                let activated, duplicateNotices, _ =
                    discovered
                    |> List.fold
                        (fun (accepted, skipped, names) skill ->
                            if Set.contains skill.name names then
                                accepted,
                                ({ source = skill.instructions
                                   reason = sprintf "duplicate activated skill name '%s' was skipped" skill.name }
                                 :: skipped),
                                names
                            else
                                skill :: accepted, skipped, Set.add skill.name names)
                        ([], [], Set.empty)

                let skills, materializationNotices =
                    List.rev activated
                    |> List.map (fun skill ->
                        match materializeRoot with
                        | None -> Some skill, None
                        | Some root ->
                            try
                                let directory, digest, resources =
                                    SkillMaterialization.create root skill.name skill.directory

                                if Map.tryFind "SKILL.md" resources <> Some skill.digest then
                                    invalidOp "Skill instructions changed during activation."

                                let copied =
                                    { skill with
                                        directory = directory
                                        instructions = Path.Combine(directory, "SKILL.md")
                                        packageDigest = Some digest
                                        resourceDigests = resources }

                                Some copied, None
                            with failure ->
                                None,
                                Some
                                    { source = skill.instructions
                                      reason = "Skill materialization failed: " + failure.Message })
                    |> List.unzip

                let skills = List.choose id skills

                { registration =
                    match skills with
                    | [] -> None
                    | _ ->
                        let declaration =
                            BuiltinTools.declaration
                                "skill"
                                "List activated Skills, load a SKILL.md, or read a resource. Skill text cannot grant authority."
                                """{"type":"object","properties":{"operation":{"type":"string","enum":["catalog","load","resource"]},"name":{"type":"string"},"path":{"type":"string"},"offset":{"type":"integer","minimum":0},"page_size":{"type":"integer","minimum":1,"maximum":32}},"required":["operation"],"additionalProperties":false}"""

                        Some
                            { declaration = declaration
                              isAvailable = fun _ -> true
                              bind =
                                ToolAdapter.binding
                                    (BuiltinTools.fingerprint (
                                        declaration.contractKey
                                        :: (skills
                                            |> List.collect (fun skill ->
                                                [ skill.name
                                                  skill.directory
                                                  ContentDigest.toText skill.digest
                                                  skill.packageDigest
                                                  |> Option.map ContentDigest.toText
                                                  |> Option.defaultValue "" ]))
                                    ))
                                    ReplayPolicy.Repeatable
                                    (fun _ _ -> Ok None)
                              reconcile = None
                              execute =
                                fun _ call cancellation ->
                                    task {
                                        cancellation.ThrowIfCancellationRequested()

                                        match invoke maximumBytes limits store skills call.arguments with
                                        | Ok content -> return CallOutcome.Returned(Some content)
                                        | Error reason -> return CallOutcome.Refused(diagnostic limits reason)
                                    } }
                  names = skills |> List.map _.name
                  catalog =
                    skills
                    |> List.map (fun skill ->
                        { name = skill.name
                          description = skill.description
                          source = skill.instructions
                          version = skill.packageDigest |> Option.defaultValue skill.digest |> ContentDigest.toText })
                  notices =
                    discoveryNotices
                    @ List.rev duplicateNotices
                    @ List.choose id materializationNotices })

    let create directory limits store =
        activate [ directory ] None limits store |> Result.map _.registration
