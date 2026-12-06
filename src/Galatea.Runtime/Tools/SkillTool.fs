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
        BoundedIO.tryFile (fun () ->
            if HostFilePath.containsLink path then
                Error $"%s{path}: SKILL.md path must not contain links."
            else
                let bytes =
                    BoundedIO.readDirectFile maximumInstructionBytes "Skill instructions" path

                let body = Utf8.decode bytes

                Ok
                    $"Skill %s{name}\nDirectory: %s{(Path.GetDirectoryName path)}\nRead files it mentions relative to that directory.\n\n%s{body}")
        |> Result.mapError (fun failure ->
            match failure with
            | :? DecoderFallbackException -> $"%s{path} is not UTF-8 text."
            | _ when BoundedIO.isMissing failure -> $"%s{path} no longer exists."
            | _ -> $"%s{path}: %s{failure.Message}")
        |> Result.bind id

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

        {
            spec =
                {
                    name = "skill"
                    description =
                        "Load an available Skill's instructions by name, or list available Skills when no name is given. "
                        + "Load a Skill when the task matches its description. Available Skills:\n"
                        + listed
                    schema =
                        """{"type":"object","properties":{"name":{"type":"string","description":"The Skill to load. Omit to list available Skills."}},"additionalProperties":false}"""
                }
            source = ToolSource.Local "Galatea"
            kind = ToolKind.Harness
            inlineWait = fun _ -> ToolInlineWait.milliseconds 30000u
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
                                    | Some {
                                               content = SkillContent.BuiltIn render
                                           } -> Ok(render context)
                                    | Some { content = SkillContent.File path } -> loadFile name path
                                    | None ->
                                        Error
                                            $"Unknown Skill '%s{name}'. Call skill without a name to list available Skills."

                                match content with
                                | Ok text -> Outcome.Returned [ Part.Text text ]
                                | Error reason -> Outcome.Failed reason
                    }
                    |> ToolResult.fromTask
        }

    /// Discovers installed Skills and returns a tool when at least one is available.
    let create directories =
        discover Set.empty directories
        |> Result.map (fun (skills, notices) -> (if skills.IsEmpty then None else Some(adapter skills)), notices)

    let private bundledText (name: string) =
        lazy
            (use stream =
                typeof<ActivatedSkill>.Assembly.GetManifestResourceStream name
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp $"Missing bundled Skill resource %s{name}.")

             use reader = new StreamReader(stream)
             reader.ReadToEnd().TrimEnd())

    let private guideText = bundledText "Galatea.guide.md"
    let private queryText = bundledText "Galatea.galatea-query.md"

    let private recipe name description instructions : ActivatedSkill =
        {
            name = name
            description = description
            content = SkillContent.BuiltIn(fun _ -> instructions)
        }

    let private recipes =
        [
            {
                name = "galatea-query"
                description = "Full SQLite schema, JSON/FTS5/regex functions, and example queries for session_query."
                content = SkillContent.BuiltIn(fun _ -> queryText.Value)
            }
            recipe
                "galatea-review"
                "Independently review a sealed Worktree with fresh context and host-recorded test results."
                """Read session_id, worktree_id and base_commit from the agent_spawn result. Close the completed writer with agent_manage(action="close") to seal its changes and record diff_summary.
Check the returned worktree_state. If it is "reclaimed", the candidate made zero changes and has no checkout to review. Only spawn a reviewer with context="fresh" and workspace="readonly_worktree" for a "sealed" candidate or a still "active" writer. Pass the candidate's worktree_id with wait: true and auto_close: true for a one-shot review.
The borrowed mount stays read-only and closing the reviewer preserves the writer's checkout.
Give the reviewer the user requirements, base commit and acceptance tests. Leave out the author's conclusions.
Have the reviewer inspect the changed files and untracked files, report concrete findings, and run read-only checks where feasible.
Use session_query to read owner_session_id, base_commit, state and diff_summary from the worktrees table by candidate ID.
Query the relevant child session's shell tasks by its recorded ID. Inspect facts.exitCode and facts.timedOut.
The client protocol calls these fields exit_code and timed_out. A timeout or absent exit code leaves that check unverified.
When accepting a sealed candidate, use agent_manage(action="apply", session=<writer ID>) from the clean parent repository. Set reclaim=true to remove the checkout after applying.
Report findings with locations and distinguish measured outcomes from the reviewer's judgment."""
            recipe
                "galatea-race"
                "Compare independent Worktree candidates at the same Git baseline and integrate the selected changes."
                """Agree on acceptance checks before starting. Record the repository HEAD and keep it fixed during spawning.
Issue independent agent_spawn calls in parallel with context="fresh", workspace="worktree", wait: true, auto_close: true and identical requirements.
Record session_id, worktree_id and base_commit from each agent_spawn result. Let the one-shot writers report and close. Inspect state and diff_summary in the worktrees table via session_query.
Compare only candidates with the same base_commit. Query tasks.facts for each child's shell exitCode and timedOut.
In a Group, same-repository peers with an ordinary workspace can read the candidate checkouts.
Inspect each sealed Worktree's full diff and untracked files, and apply the same acceptance checks.
Apply the winner to the clean parent repository with agent_manage(action="apply", session=<winner ID>, reclaim=true). Inspect the unstaged changes and rerun the acceptance checks there.
Identify each losing child Session and Worktree explicitly. Once cleanup is authorized, reclaim each losing checkout with galatea worktrees prune --id <id> to keep Session history."""
        ]

    let internal withGuide providerName profileNames prefixes directories =
        let name = "galatea-guide"

        discover (Set.ofList (name :: List.map (fun (skill: ActivatedSkill) -> skill.name) recipes)) directories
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
                    [
                        guideText.Value
                        ""
                        "## Current Session"
                        "Working directory: " + defaultArg context.directory "(none)"
                        "Session storage directory: " + context.sessionDirectory
                        "Model: " + settings.model
                        "Provider profile: " + defaultArg (providerName settings) "(none)"
                        match settings.mode with
                        | PermissionMode.Plan -> "Permission mode: Plan"
                        | PermissionMode.Bypass -> "Permission mode: Bypass"
                        | PermissionMode.Ask -> "Permission mode: Ask"
                        | PermissionMode.Auto -> "Permission mode: Auto"
                        "Enabled tools: " + names (Set.toList settings.tools)
                        "Mounted MCP servers: " + names prefixes
                        "Installed user Skills: "
                        + names (files |> List.map (fun (skill: ActivatedSkill) -> skill.name))
                        "Available Profiles: " + profiles
                    ]

            let guide =
                {
                    name = name
                    description =
                        "Explain Galatea commands, permissions, and this Session's runtime configuration offline."
                    content = SkillContent.BuiltIn render
                }

            adapter (guide :: recipes @ files), notices)
