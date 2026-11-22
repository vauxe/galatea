namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.IO
open System.Text
open Galatea.Agent
open Galatea.App.Common

/// The `skill` tool lists installed Skills and loads one SKILL.md. Skill text cannot grant authority.
module SkillTool =
    [<Literal>]
    let private maximumInstructionBytes = 256 * 1024

    /// Catalog entries shown in the tool description; `skill` with no name lists all of them.
    [<Literal>]
    let private describedSkills = 64

    /// Discovers Skills in order; the first Skill with a name wins. Returns Skills and notices.
    let internal discover (directories: string list) =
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
                            if names.Add skill.name then
                                skill :: skills, notices
                            else
                                skills,
                                $"%s{skill.instructions}: duplicate Skill name '%s{skill.name}' was skipped"
                                :: notices)

                    collect skills notices rest)

        collect [] [] directories

    let private catalog (skills: ActivatedSkill list) =
        skills
        |> List.map (fun skill -> $"- %s{skill.name}: %s{skill.description}")
        |> String.concat "\n"

    let private load (skills: ActivatedSkill list) (name: string) =
        match
            skills
            |> List.tryFind (fun skill -> String.Equals(skill.name, name, StringComparison.Ordinal))
        with
        | None -> Error $"Unknown Skill '%s{name}'. Call skill without a name to list installed Skills."
        | Some skill ->
            try
                let bytes =
                    BoundedIO.readDirectFile maximumInstructionBytes "Skill instructions" skill.instructions

                let body = Utf8.decode bytes

                Ok
                    $"Skill %s{skill.name}\nDirectory: %s{skill.directory}\nRead files it mentions relative to that directory.\n\n%s{body}"
            with
            | :? DecoderFallbackException -> Error $"%s{skill.instructions} is not UTF-8 text."
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> Error $"%s{skill.instructions} no longer exists."
            | :? InvalidDataException as failure -> Error $"%s{skill.instructions}: %s{failure.Message}"
            | :? IOException as failure -> Error $"%s{skill.instructions}: %s{failure.Message}"
            | :? NotSupportedException as failure -> Error $"%s{skill.instructions}: %s{failure.Message}"
            | :? UnauthorizedAccessException as failure -> Error $"%s{skill.instructions}: %s{failure.Message}"

    let internal adapter (skills: ActivatedSkill list) : ToolAdapter =
        let listed =
            catalog (List.truncate describedSkills skills)
            + (if skills.Length > describedSkills then
                   "\n(More Skills are installed; call skill without a name to list them.)"
               else
                   "")

        let parse arguments =
            ToolJson.parseObject [ "name" ] arguments
            |> Result.bind (fun root -> ToolJson.optionalString root "name")

        { spec =
            { name = "skill"
              description =
                "Load an installed Skill's instructions by name, or list installed Skills when no name is given. "
                + "Load a Skill when the task matches its description. Installed Skills:\n"
                + listed
              schema =
                """{"type":"object","properties":{"name":{"type":"string","description":"The Skill to load. Omit to list installed Skills."}},"additionalProperties":false}""" }
          source = "Galatea"
          kind = ToolKind.Harness
          inlineWait = TimeSpan.FromSeconds 30.
          target = fun _ arguments -> parse arguments |> Result.map (fun _ -> Target.Nothing)
          run =
            fun _ arguments cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    return
                        match parse arguments with
                        | Error reason -> Outcome.Failed reason
                        | Ok None -> Outcome.Returned [ Part.Text(catalog skills) ]
                        | Ok(Some name) ->
                            match load skills name with
                            | Ok text -> Outcome.Returned [ Part.Text text ]
                            | Error reason -> Outcome.Failed reason
                } }

    /// The `skill` tool for Skills under `directories` and activated plugin Skills, with discovery notices.
    /// No tool is created when nothing is installed.
    let create (directories: string list) (pluginsDirectory: string) (plugins: string list) =
        AgentPlugins.activate pluginsDirectory plugins
        |> Result.mapError _.Message
        |> Result.bind (fun activation ->
            let pluginNotices =
                activation.notices
                |> List.map (fun notice -> $"%s{notice.selection}/%s{notice.subject}: %s{notice.reason}")

            discover (directories @ (activation.plugins |> List.choose _.skillsDirectory))
            |> Result.map (fun (skills, notices) ->
                (if skills.IsEmpty then None else Some(adapter skills)), pluginNotices @ notices))
