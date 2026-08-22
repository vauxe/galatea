namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open Galatea.Core

[<RequireQualifiedAccess>]
type AgentPluginsFailure =
    | InvalidDirectory of string
    | InvalidPlugin of string

type PluginNotice =
    { selection: string
      subject: string
      reason: string }

type ActivatedPlugin =
    { selection: string
      name: string
      manifestDigest: ContentDigest
      skillsDirectory: string option }

type PluginActivation =
    { plugins: ActivatedPlugin list
      skillDirectories: string list
      notices: PluginNotice list }

module AgentPlugins =

    [<Literal>]
    let private manifestSchema =
        "https://agent-plugins.org/schemas/1.0.0/plugin.schema.json"

    [<Literal>]
    let private maximumManifestBytes = 1024 * 1024

    let private invalidDirectory reason =
        Error(AgentPluginsFailure.InvalidDirectory reason)

    let private invalidPlugin selection reason =
        Error(AgentPluginsFailure.InvalidPlugin(selection + ": " + reason))

    let private isLink (path: string) =
        try
            File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    let private validName (value: string) =
        value.Length >= 1
        && value.Length <= 64
        && Char.IsAsciiLetterOrDigit value[0]
        && Char.IsAsciiLetterOrDigit value[value.Length - 1]
        && not (value.Contains("--", StringComparison.Ordinal))
        && not (value.Contains("..", StringComparison.Ordinal))
        && value
           |> Seq.forall (fun character ->
               Char.IsAsciiLetterLower character
               || Char.IsAsciiDigit character
               || character = '-'
               || character = '.')

    let private requireUniqueProperties selection path (value: JsonElement) =
        let names = HashSet<string>(StringComparer.Ordinal)

        value.EnumerateObject()
        |> Seq.tryPick (fun property ->
            if names.Add property.Name then
                None
            else
                Some(sprintf "%s contains duplicate field '%s'" path property.Name))
        |> Option.map (invalidPlugin selection)
        |> Option.defaultValue (Ok())

    let private requireString selection path (value: JsonElement) =
        if value.ValueKind = JsonValueKind.String && not (isNull (value.GetString())) then
            Ok(value.GetString())
        else
            invalidPlugin selection (path + " must be a string")

    let private validateAuthor selection (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            invalidPlugin selection "plugin.json.author must be an object"
        else
            requireUniqueProperties selection "plugin.json.author" value
            |> Result.bind (fun () ->
                value.EnumerateObject()
                |> Seq.tryPick (fun property ->
                    if property.Name <> "name" && property.Name <> "email" && property.Name <> "url" then
                        Some(sprintf "plugin.json.author.%s is not recognized" property.Name)
                    elif property.Value.ValueKind <> JsonValueKind.String then
                        Some(sprintf "plugin.json.author.%s must be a string" property.Name)
                    else
                        None)
                |> Option.map (invalidPlugin selection)
                |> Option.defaultValue (Ok()))

    let private validateKeywords selection (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            invalidPlugin selection "plugin.json.keywords must be an array of strings"
        elif
            value.EnumerateArray()
            |> Seq.exists (fun item -> item.ValueKind <> JsonValueKind.String)
        then
            invalidPlugin selection "plugin.json.keywords must contain only strings"
        else
            Ok()

    let private validateManifest selection (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            invalidPlugin selection "plugin.json must contain an object"
        else
            requireUniqueProperties selection "plugin.json" root
            |> Result.bind (fun () ->
                match root.TryGetProperty "$schema", root.TryGetProperty "name" with
                | (true, schema), (true, name) ->
                    requireString selection "plugin.json.$schema" schema
                    |> Result.bind (fun schemaValue ->
                        if schemaValue <> manifestSchema then
                            invalidPlugin selection "plugin.json.$schema targets an unsupported Agent Plugins version"
                        else
                            requireString selection "plugin.json.name" name)
                    |> Result.bind (fun nameValue ->
                        if validName nameValue then
                            Ok nameValue
                        else
                            invalidPlugin selection "plugin.json.name is not a valid Agent Plugins package name")
                | (false, _), _ -> invalidPlugin selection "plugin.json.$schema is required"
                | _, (false, _) -> invalidPlugin selection "plugin.json.name is required")
            |> Result.bind (fun name ->
                let known =
                    set
                        [ "$schema"
                          "name"
                          "version"
                          "description"
                          "author"
                          "homepage"
                          "repository"
                          "license"
                          "keywords"
                          "extensions" ]

                let fatal =
                    root.EnumerateObject()
                    |> Seq.tryPick (fun property ->
                        match property.Name with
                        | "version"
                        | "description"
                        | "homepage"
                        | "repository"
                        | "license" when property.Value.ValueKind <> JsonValueKind.String ->
                            Some(sprintf "plugin.json.%s must be a string" property.Name)
                        | "author" ->
                            match validateAuthor selection property.Value with
                            | Error(AgentPluginsFailure.InvalidPlugin message) -> Some message
                            | Error failure -> Some(sprintf "%A" failure)
                            | Ok() -> None
                        | "keywords" ->
                            match validateKeywords selection property.Value with
                            | Error(AgentPluginsFailure.InvalidPlugin message) -> Some message
                            | Error failure -> Some(sprintf "%A" failure)
                            | Ok() -> None
                        | _ -> None)

                match fatal with
                | Some message -> Error(AgentPluginsFailure.InvalidPlugin message)
                | None ->
                    let notices =
                        root.EnumerateObject()
                        |> Seq.choose (fun property ->
                            if property.Name = "extensions" && property.Value.ValueKind <> JsonValueKind.Object then
                                Some
                                    { selection = selection
                                      subject = "plugin.json.extensions"
                                      reason = "the non-object field was ignored" }
                            elif not (Set.contains property.Name known) then
                                Some
                                    { selection = selection
                                      subject = "plugin.json." + property.Name
                                      reason = "the unknown field was ignored" }
                            else
                                None)
                        |> Seq.toList

                    Ok(name, notices))

    let private loadManifest selection pluginRoot =
        let source = Path.Combine(pluginRoot, "plugin.json")

        if not (File.Exists source) then
            invalidPlugin selection "plugin.json is missing or is not a regular file"
        elif isLink source then
            invalidPlugin selection "plugin.json must not be a link"
        else
            try
                let bytes = BoundedIO.readDirectFile maximumManifestBytes "plugin manifest" source
                let text = UTF8Encoding(false, true).GetString bytes

                let options =
                    JsonDocumentOptions(
                        AllowTrailingCommas = false,
                        CommentHandling = JsonCommentHandling.Disallow,
                        MaxDepth = 64
                    )

                use document = JsonDocument.Parse(text, options)

                validateManifest selection document.RootElement
                |> Result.bind (fun (name, notices) ->
                    ContentDigest.compute bytes.LongLength bytes
                    |> Result.map (fun digest -> name, digest, notices)
                    |> Result.mapError (fun failure ->
                        AgentPluginsFailure.InvalidPlugin(sprintf "%s: %A" selection failure)))
            with
            | :? DecoderFallbackException -> invalidPlugin selection "plugin.json must be strict UTF-8"
            | :? JsonException as failure -> invalidPlugin selection ("plugin.json is invalid: " + failure.Message)
            | :? InvalidDataException as failure -> invalidPlugin selection failure.Message
            | :? IOException as failure -> invalidPlugin selection failure.Message
            | :? UnauthorizedAccessException as failure -> invalidPlugin selection failure.Message

    let private fixedComponents selection pluginRoot =
        let skills = Path.Combine(pluginRoot, "skills")
        let mcp = Path.Combine(pluginRoot, "mcp.json")

        let skillsDirectory, skillNotices =
            if Directory.Exists skills && not (isLink skills) then
                Some skills, []
            elif File.Exists skills || Directory.Exists skills || isLink skills then
                None,
                [ { selection = selection
                    subject = "skills"
                    reason = "the fixed component path is not a regular directory and was ignored" } ]
            else
                None, []

        let mcpNotices =
            if File.Exists mcp && not (isLink mcp) then
                [ { selection = selection
                    subject = "mcp.json"
                    reason = "MCP components are not activated by this skills-only client" } ]
            elif File.Exists mcp || Directory.Exists mcp || isLink mcp then
                [ { selection = selection
                    subject = "mcp.json"
                    reason = "the fixed component path is not a regular file and was ignored" } ]
            else
                []

        skillsDirectory, skillNotices @ mcpNotices

    let private activateOne pluginsRoot selection =
        if not (validName selection) then
            invalidPlugin selection "the configured selection is not a valid package name"
        else
            let pluginRoot = Path.Combine(pluginsRoot, selection)

            if not (Directory.Exists pluginRoot) then
                invalidPlugin selection "the selected package directory is missing"
            elif isLink pluginRoot then
                invalidPlugin selection "the selected package directory must not be a link"
            else
                loadManifest selection pluginRoot
                |> Result.map (fun (name, digest, manifestNotices) ->
                    let skillsDirectory, componentNotices = fixedComponents selection pluginRoot

                    { selection = selection
                      name = name
                      manifestDigest = digest
                      skillsDirectory = skillsDirectory },
                    manifestNotices @ componentNotices)

    let activate pluginsRoot selections =
        if List.isEmpty selections then
            Ok
                { plugins = []
                  skillDirectories = []
                  notices = [] }
        elif selections.Length <> (selections |> List.distinct |> List.length) then
            invalidDirectory "plugin selections must be unique"
        elif not (Directory.Exists pluginsRoot) then
            invalidDirectory "the plugins directory is missing"
        elif isLink pluginsRoot then
            invalidDirectory "the plugins directory must not be a link"
        else
            let rec collect plugins notices =
                function
                | [] ->
                    let activated = List.rev plugins

                    Ok
                        { plugins = activated
                          skillDirectories = activated |> List.choose _.skillsDirectory
                          notices = List.rev notices |> List.collect id }
                | selection :: tail ->
                    activateOne pluginsRoot selection
                    |> Result.bind (fun (plugin, pluginNotices) ->
                        collect (plugin :: plugins) (pluginNotices :: notices) tail)

            collect [] [] selections
