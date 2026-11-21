namespace Galatea.App.Tools

open System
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

    type internal Skill =
        { name: string
          description: string
          directory: string
          instructions: string }

    /// Discovers Skills in order; the first Skill with a name wins. Returns Skills and notices.
    let internal discover (directories: string list) =
        directories
        |> List.fold
            (fun state directory ->
                state
                |> Result.bind (fun (skills: Skill list, notices: string list) ->
                    Skills.discover maximumInstructionBytes directory
                    |> Result.mapError _.Message
                    |> Result.map (fun (found, foundNotices) ->
                        let notices =
                            notices
                            @ (foundNotices |> List.map (fun notice -> notice.source + ": " + notice.reason))

                        found
                        |> List.fold
                            (fun (skills: Skill list, notices) skill ->
                                if skills |> List.exists (fun known -> known.name = skill.name) then
                                    skills,
                                    notices
                                    @ [ $"%s{skill.instructions}: duplicate Skill name '%s{skill.name}' was skipped" ]
                                else
                                    skills
                                    @ [ { name = skill.name
                                          description = skill.description
                                          directory = skill.directory
                                          instructions = skill.instructions } ],
                                    notices)
                            (skills, notices))))
            (Ok([], []))

    let private catalog (skills: Skill list) =
        skills
        |> List.map (fun skill -> $"- %s{skill.name}: %s{skill.description}")
        |> String.concat "\n"

    let private load (skills: Skill list) (name: string) =
        match
            skills
            |> List.tryFind (fun skill -> String.Equals(skill.name, name, StringComparison.Ordinal))
        with
        | None -> Error $"Unknown Skill '%s{name}'. Call skill without a name to list installed Skills."
        | Some skill ->
            try
                let bytes =
                    BoundedIO.readDirectFile maximumInstructionBytes "Skill instructions" skill.instructions

                let body = UTF8Encoding(false, true).GetString bytes

                Ok
                    $"Skill %s{skill.name}\nDirectory: %s{skill.directory}\nRead files it mentions relative to that directory.\n\n%s{body}"
            with
            | :? DecoderFallbackException -> Error $"%s{skill.instructions} is not UTF-8 text."
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> Error $"%s{skill.instructions} no longer exists."

    let internal adapter (skills: Skill list) : ToolAdapter =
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
