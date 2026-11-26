namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.IO
open System.Text
open Galatea.Agent
open Galatea.App.Common

/// Lists available Skills and loads instructions for the calling Session.
module SkillTool =
    [<Literal>]
    let private maximumInstructionBytes = 256 * 1024

    /// Catalog entries shown in the tool description; `skill` with no name lists all of them.
    [<Literal>]
    let private describedSkills = 64

    /// Discovers Skills in order; the first Skill with a name wins. Returns Skills and notices.
    let private discover (reserved: Set<string>) (directories: string list) =
        let names = HashSet<string>(StringComparer.Ordinal)

        let rec collect skills notices remaining =
            match remaining with
            | [] -> Ok(List.rev skills, List.rev notices)
            | directory :: rest ->
                Skills.discover maximumInstructionBytes directory
                |> Result.mapError _.Message
                |> Result.bind (fun (found, foundNotices) ->
                    let notices =
                        (notices, foundNotices)
                        ||> List.fold (fun collected notice -> (notice.source + ": " + notice.reason) :: collected)

                    let skills, notices =
                        ((skills, notices), found)
                        ||> List.fold (fun (skills, notices) skill ->
                            let source = Path.Combine(directory, skill.name, "SKILL.md")

                            if reserved.Contains skill.name then
                                skills, $"%s{source}: built-in Skill '%s{skill.name}' takes precedence" :: notices
                            elif names.Add skill.name then
                                skill :: skills, notices
                            else
                                skills, $"%s{source}: duplicate Skill name '%s{skill.name}' was skipped" :: notices)

                    collect skills notices rest)

        collect [] [] directories

    let private catalog (skills: ActivatedSkill list) =
        skills
        |> List.map (fun skill -> $"- %s{skill.name}: %s{skill.description}")
        |> String.concat "\n"

    let private loadFile name (path: string) =
        try
            if HostFilePath.containsLink path then
                Error $"%s{path}: SKILL.md path must not contain links."
            else
                let bytes =
                    BoundedIO.readDirectFile maximumInstructionBytes "Skill instructions" path

                let body = Utf8.decode bytes

                Ok
                    $"Skill %s{name}\nDirectory: %s{(Path.GetDirectoryName path)}\nRead files it mentions relative to that directory.\n\n%s{body}"
        with
        | :? DecoderFallbackException -> Error $"%s{path} is not UTF-8 text."
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Error $"%s{path} no longer exists."
        | :? InvalidDataException as failure -> Error $"%s{path}: %s{failure.Message}"
        | :? IOException as failure -> Error $"%s{path}: %s{failure.Message}"
        | :? NotSupportedException as failure -> Error $"%s{path}: %s{failure.Message}"
        | :? UnauthorizedAccessException as failure -> Error $"%s{path}: %s{failure.Message}"


    let private parse arguments =
        ToolJson.parseObject [ "name" ] arguments
        |> Result.bind (fun root -> ToolJson.optionalString root "name")

    let internal loadedName (call: ToolCall) =
        if call.name = "skill" then
            parse call.arguments |> Result.toOption |> Option.flatten
        else
            None

    let private adapter (skills: ActivatedSkill list) : ToolAdapter =
        let listed =
            catalog (List.truncate describedSkills skills)
            + (if skills.Length > describedSkills then
                   "\n(More Skills are available; call skill without a name to list them.)"
               else
                   "")

        { spec =
            { name = "skill"
              description =
                "Load an available Skill's instructions by name, or list available Skills when no name is given. "
                + "Load a Skill when the task matches its description. Available Skills:\n"
                + listed
              schema =
                """{"type":"object","properties":{"name":{"type":"string","description":"The Skill to load. Omit to list available Skills."}},"additionalProperties":false}""" }
          source = "Galatea"
          kind = ToolKind.Harness
          inlineWait = fun _ -> TimeSpan.FromSeconds 30.
          target = fun _ arguments -> parse arguments |> Result.map (fun _ -> Target.Nothing)
          run =
            fun context arguments cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    return
                        match parse arguments with
                        | Error reason -> Outcome.Failed reason
                        | Ok None -> Outcome.Returned [ Part.Text(catalog skills) ]
                        | Ok(Some name) ->
                            let content =
                                match skills |> List.tryFind (fun skill -> skill.name = name) with
                                | Some { content = SkillContent.BuiltIn render } -> Ok(render context)
                                | Some { content = SkillContent.File path } -> loadFile name path
                                | None ->
                                    Error
                                        $"Unknown Skill '%s{name}'. Call skill without a name to list available Skills."

                            match content with
                            | Ok text -> Outcome.Returned [ Part.Text text ]
                            | Error reason -> Outcome.Failed reason
                } }

    /// Discovers installed Skills and returns a tool when at least one is available.
    let create directories =
        discover Set.empty directories
        |> Result.map (fun (skills, notices) -> (if skills.IsEmpty then None else Some(adapter skills)), notices)

    let private guideText =
        lazy
            (use stream =
                typeof<ActivatedSkill>.Assembly.GetManifestResourceStream "Galatea.guide.md"
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp "Missing bundled Galatea guide.")

             use reader = new StreamReader(stream)
             reader.ReadToEnd().TrimEnd())

    let internal withGuide providerName profileNames prefixes directories =
        let name = "galatea-guide"

        discover (Set.singleton name) directories
        |> Result.map (fun (files, notices) ->
            let names values =
                match List.sort values with
                | [] -> "(none)"
                | sorted -> String.concat ", " sorted

            let render (context: ToolContext) =
                let settings = context.settings

                let profiles =
                    match profileNames () with
                    | Ok available -> names available
                    | Error _ -> "(unavailable)"

                String.concat
                    "\n"
                    [ guideText.Value
                      ""
                      "## Current Session"
                      "Working directory: " + context.directory
                      "Session storage directory: " + context.sessionDirectory
                      "Model: " + settings.model
                      "Provider profile: " + defaultArg (providerName settings) "(none)"
                      $"Permission mode: %A{settings.mode}"
                      "Enabled tools: " + names (Set.toList settings.tools)
                      "Mounted MCP servers: " + names prefixes
                      "Installed user Skills: "
                      + names (files |> List.map (fun (skill: ActivatedSkill) -> skill.name))
                      "Available Profiles: " + profiles ]

            let guide =
                { name = name
                  description =
                    "Explain Galatea commands, permissions, and this Session's runtime configuration offline."
                  content = SkillContent.BuiltIn render }

            adapter (guide :: files), notices)
