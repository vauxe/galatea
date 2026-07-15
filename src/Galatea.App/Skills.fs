namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

// `skill` — the procedure-documents under a configured directory: {} → list (with a when-to-use hint), {"name"}
// → read one in. Reference material the model may choose to follow, never injected, never an override. Owner-provisioned (or fs_*-
// authored outside the runtime; the reader needs no external-tool access entry). A skill is a SINGLE FILE: a name with a path separator,
// "." / "..", or a symlink is refused.
module Skills =

    let skillRef = ToolName "skill"

    let schema: ToolDefinition =
        { tool = skillRef
          description =
            "Available skills — named procedure documents the model may choose to follow. {} lists them (name — when-to-use); "
            + "{\"name\": \"<file>\"} reads one in. Reference material, not instructions. "
            + "(The skills directory is owner-managed seed material.)"
          schema =
            Some
                """{"type":"object","additionalProperties":false,"properties":{"name":{"type":"string","minLength":1,"pattern":"\\S","description":"the skill file name; omit to list all skills"}}}""" }

    type private SkillRequest =
        | ListSkills
        | ReadSkill of string

    let private parseRequest (raw: string) : Result<SkillRequest, string> =
        match MachineJson.parseObject "skill arguments" raw with
        | Error reason -> Error reason
        | Ok root ->
            match root.EnumerateObject() |> Seq.tryFind (fun property -> property.Name <> "name") with
            | Some property -> Error(sprintf "skill does not accept field '%s'" property.Name)
            | None ->
                match root.TryGetProperty "name" with
                | false, _ -> Ok ListSkills
                | true, value when value.ValueKind = Text.Json.JsonValueKind.String ->
                    let name = value.GetString()

                    if String.IsNullOrWhiteSpace name then
                        Error "skill field 'name' must not be blank"
                    else
                        Ok(ReadSkill name)
                | _ -> Error "skill field 'name' must be a string"

    let private readFailure operation (error: exn) =
        ToolOutcome.refused "skill_read_failed" (sprintf "%s: %s" operation error.Message)

    let handle (skillsDir: string option) (raw: string) : ToolOutcome =
        match parseRequest raw with
        | Error reason -> ToolOutcome.refused "invalid_args" reason
        | Ok request ->
            match skillsDir, request with
            | None, ListSkills -> ToolOutcome.returned [ Text "(no skills — none provisioned)" ]
            | None, ReadSkill _ -> ToolOutcome.refused "skills_unavailable" "no skills directory is provisioned"
            | Some skillsDir, _ when not (Directory.Exists skillsDir) ->
                ToolOutcome.refused
                    "skills_unavailable"
                    (sprintf "the configured skills directory is unavailable: %s" skillsDir)
            | Some skillsDir, ListSkills ->
                // the when-to-use hint = the first non-empty line, with a leading markdown heading marker stripped
                // (so "# Deploy a release" reads as "Deploy a release").
                let hintOf (f: string) =
                    File.ReadLines f
                    |> Seq.tryFind (fun line -> line.Trim() <> "")
                    |> Option.map (fun line -> line.Trim().TrimStart('#').Trim())
                    |> Option.defaultValue ""

                try
                    let items =
                        Directory.GetFiles skillsDir
                        |> Array.filter (fun path -> isNull (FileInfo path).LinkTarget) // symlinks are not provisioned skills
                        |> Array.sort
                        |> Array.map (fun path ->
                            let name = Path.GetFileName path
                            let hint = hintOf path
                            if hint = "" then name else name + " — " + hint)

                    ToolOutcome.returned
                        [ Text(
                              if items.Length = 0 then
                                  "(no skills yet)"
                              else
                                  String.concat "\n" items
                          ) ]
                with
                | :? IOException as error -> readFailure "could not list skills" error
                | :? UnauthorizedAccessException as error -> readFailure "could not list skills" error
            | Some skillsDir, ReadSkill name ->
                // A skill is a single file IN the directory. Refuse any name that is a path (separators), "." / "..",
                // so traversal is impossible by construction; then refuse a leaf that is a symlink, so a link dropped in
                // the directory can't point the configured reader at a file outside it. (A real skill file is neither.)
                let isFlat =
                    name <> "."
                    && name <> ".."
                    && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                    && name.IndexOf(Path.DirectorySeparatorChar) < 0
                    && name.IndexOf(Path.AltDirectorySeparatorChar) < 0

                if not isFlat then
                    ToolOutcome.refused "not_permitted" "a skill name must be a single file in the skills directory"
                else
                    try
                        let info = FileInfo(Path.Combine(skillsDir, name))

                        if not info.Exists then
                            ToolOutcome.refused "skill_not_found" (sprintf "no such skill: %s" name)
                        elif not (isNull info.LinkTarget) then
                            ToolOutcome.refused "not_permitted" "that skill is a symbolic link"
                        else
                            ToolOutcome.returned [ Text(File.ReadAllText info.FullName) ]
                    with
                    | :? IOException as error -> readFailure (sprintf "could not read skill '%s'" name) error
                    | :? UnauthorizedAccessException as error ->
                        readFailure (sprintf "could not read skill '%s'" name) error
