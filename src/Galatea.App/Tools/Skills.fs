namespace Galatea.App.Tools

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.App.Common
open YamlDotNet.Core
open YamlDotNet.RepresentationModel

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type SkillsFailure =
    | InvalidLimit
    | InvalidDirectory of string
    | InvalidSkill of string

    member this.Message =
        match this with
        | SkillsFailure.InvalidLimit -> "The Skill catalog limit is invalid."
        | SkillsFailure.InvalidDirectory reason -> "Invalid Skills directory: " + reason
        | SkillsFailure.InvalidSkill reason -> "Invalid Skill: " + reason

type SkillCatalogEntry =
    { name: string
      description: string
      source: string
      version: string }

type internal ActivatedSkill =
    { name: string
      description: string
      directory: string
      instructions: string
      digest: ContentDigest }

type SkillNotice = { source: string; reason: string }

module Skills =

    [<Literal>]
    let private maximumResourceBytes = 1024 * 1024

    let private invalidSkill source reason =
        Error(SkillsFailure.InvalidSkill(sprintf "%s: %s" source reason))

    let private containsLink path =
        Path.GetFullPath path |> HostFilePath.containsLink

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
            if containsLink source then
                invalidSkill source "SKILL.md path must not contain links"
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
              reason = failure.Message }

    let internal discover maximumBytes directory =
        if maximumBytes <= 0 then
            Error SkillsFailure.InvalidLimit
        elif not (Directory.Exists directory) then
            Ok([], [])
        elif containsLink directory then
            Error(SkillsFailure.InvalidDirectory "the skills path must not contain links")
        else
            try
                let directories =
                    Directory.EnumerateDirectories directory
                    |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
                    |> Seq.toList

                let rec collect activated notices =
                    function
                    | [] -> Ok(List.rev activated, List.rev notices)
                    | skillDirectory :: tail when containsLink skillDirectory ->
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
                                               digest = digest }
                                             :: activated)
                                            notices
                                            tail

                collect [] [] directories
            with
            | :? IOException as failure -> Error(SkillsFailure.InvalidDirectory failure.Message)
            | :? UnauthorizedAccessException as failure -> Error(SkillsFailure.InvalidDirectory failure.Message)
