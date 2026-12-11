namespace Galatea.App.Tools

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open Galatea.App.Common
open YamlDotNet.Core
open YamlDotNet.RepresentationModel

module internal YamlFrontmatter =
    let delimiters delimiter =
        Regex(
            $"\\A{delimiter}\\r?\\n(?<yaml>[\\s\\S]*?)^{delimiter}(?:\\r?\\n|\\z)",
            RegexOptions.Multiline ||| RegexOptions.CultureInvariant
        )

    let split (delimiters: Regex) (text: string) =
        let header = delimiters.Match text

        if header.Success then
            Some(header.Groups["yaml"].Value, header.Length)
        else
            None

    let mapping (text: string) documentError mappingError invalidYaml =
        try
            use reader = new StringReader(text)
            let yaml = YamlStream()
            yaml.Load reader

            if yaml.Documents.Count <> 1 then
                Error documentError
            else
                match yaml.Documents[0].RootNode with
                | :? YamlMappingNode as root -> Ok root
                | _ -> Error mappingError
        with :? YamlException as failure ->
            Error(invalidYaml failure.Message)

    let scalarText (node: YamlNode) =
        match node with
        | :? YamlScalarNode as scalar -> scalar.Value |> Option.ofObj
        | _ -> None

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type internal SkillContent =
    | File of path: string
    | BuiltIn of (Galatea.Agent.ToolContext -> string)

[<NoEquality; NoComparison>]
type internal ActivatedSkill =
    {
        name: string
        description: string
        content: SkillContent
    }

module internal Skills =
    [<Literal>]
    let maximumInstructionBytes = 256 * 1024

    let private frontmatter = YamlFrontmatter.delimiters @"[^\S\n]*---[^\S\n]*"

    let private invalidSkill source reason = Error($"{source}: {reason}")

    let private invalidDirectory reason =
        Error("Invalid Skills directory: " + reason)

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

    let private fields (mapping: YamlMappingNode) : (string * YamlNode) list =
        mapping.Children
        |> Seq.choose (fun pair -> YamlFrontmatter.scalarText pair.Key |> Option.map (fun key -> key, pair.Value))
        |> Seq.toList

    let private scalarField name (values: (string * YamlNode) list) =
        values
        |> List.choose (fun (key, value) ->
            if key = name then
                match YamlFrontmatter.scalarText value with
                | Some text -> Some(Ok text)
                | None -> Some(Error($"{name} must be a string"))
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
                let count = UnicodeText.scalarCount value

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
                        (YamlFrontmatter.scalarText pair.Key).IsSome
                        && (YamlFrontmatter.scalarText pair.Value).IsSome)
                then
                    Ok()
                else
                    invalidSkill source "metadata must map strings to strings"
            | [ _ ] -> invalidSkill source "metadata must be a mapping"
            | _ -> invalidSkill source "metadata must occur at most once")

    let private metadata source (body: string) =
        let normalized =
            body.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal)

        let lines = normalized.Split('\n', 3)

        if lines.Length < 3 || lines[0].Trim() <> "---" then
            invalidSkill source "SKILL.md must start with YAML frontmatter"
        else
            match YamlFrontmatter.split frontmatter normalized with
            | None -> invalidSkill source "SKILL.md frontmatter is not closed"
            | Some(yaml, _) ->
                let yaml =
                    if yaml.EndsWith '\n' then
                        yaml.Substring(0, yaml.Length - 1)
                    else
                        yaml

                YamlFrontmatter.mapping
                    yaml
                    "frontmatter must contain one YAML document"
                    "frontmatter must be a YAML mapping"
                    (fun detail -> "frontmatter is invalid YAML: " + detail)
                |> Result.mapError (fun reason -> $"{source}: {reason}")
                |> Result.bind (fun mapping ->
                    let values = fields mapping

                    match scalarField "name" values, scalarField "description" values with
                    | [ Ok name ], [ Ok description ] when
                        validName name
                        && not (String.IsNullOrWhiteSpace description)
                        && UnicodeText.scalarCount description <= 1024
                        ->
                        validateOptional source values |> Result.map (fun () -> name, description)
                    | _ -> invalidSkill source "name and description must be unique and valid")

    let private readInstructions source =
        BoundedIO.tryFile (fun () ->
            if containsLink source then
                invalidSkill source "SKILL.md path must not contain links"
            else
                let bytes =
                    BoundedIO.readDirectFile maximumInstructionBytes "skill instructions" source

                Ok(Utf8.decode bytes))
        |> Result.mapError (fun failure ->
            let reason =
                match failure with
                | :? DecoderFallbackException -> "SKILL.md must be strict UTF-8"
                | _ -> failure.Message

            source + ": " + reason)
        |> Result.bind id

    let discover directory =
        try
            if containsLink directory then
                invalidDirectory "the skills path must not contain links"
            elif File.Exists directory then
                invalidDirectory "the skills path must be a directory"
            elif not (Directory.Exists directory) then
                Ok([], [])
            else
                let directories =
                    Directory.EnumerateDirectories directory
                    |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
                    |> Seq.toList

                let rec collect activated notices =
                    function
                    | [] -> Ok(List.rev activated, List.rev notices)
                    | skillDirectory :: tail when containsLink skillDirectory ->
                        collect activated ($"{skillDirectory}: skill directories must not be links" :: notices) tail
                    | skillDirectory :: tail ->
                        let source = Path.Combine(skillDirectory, "SKILL.md")

                        if not (File.Exists source) then
                            collect activated notices tail
                        else
                            match readInstructions source |> Result.bind (metadata source) with
                            | Error reason -> collect activated (reason :: notices) tail
                            | Ok(name, _) when Path.GetFileName skillDirectory <> name ->
                                collect
                                    activated
                                    ($"{source}: metadata name must equal the skill directory name" :: notices)
                                    tail
                            | Ok(name, description) ->
                                let skill =
                                    {
                                        name = name
                                        description = description
                                        content = SkillContent.File source
                                    }

                                collect (skill :: activated) notices tail

                collect [] [] directories
        with
        | :? IOException
        | :? UnauthorizedAccessException as failure -> invalidDirectory failure.Message
