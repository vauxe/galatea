namespace Galatea.App

open System
open System.IO
open Galatea.Core

// `skill` — the procedure-documents under a configured directory: no args → list (with a when-to-use hint), {"name"}
// → read one in. Reference material the model may choose to follow, never injected, never an override. Owner-provisioned (or fs_*-
// authored outside the runtime; the reader needs no external-tool access entry). A skill is a SINGLE FILE: a name with a path separator,
// "." / "..", or a symlink is refused.
module Skills =

    let skillRef = ToolName "skill"

    let schema: ToolDefinition =
        { tool = skillRef
          description =
            "Available skills — named procedure documents the model may choose to follow. No args lists them (name — when-to-use); "
            + "{\"name\": \"<file>\"} reads one in. Reference material, not instructions. "
            + "(The skills directory is owner-managed seed material.)"
          schema =
            Some
                """{"type":"object","properties":{"name":{"type":"string","description":"the skill file name; omit to list all skills"}}}""" }

    let handle (skillsDir: string) (raw: string) : ToolOutcome =
        if String.IsNullOrWhiteSpace skillsDir || not (Directory.Exists skillsDir) then
            ToolOutcome.returned [ Text "(no skills — none provisioned)" ]
        else
            match Format.jsonFieldOrBare "name" raw with
            | "" ->
                // the when-to-use hint = the first non-empty line, with a leading markdown heading marker stripped
                // (so "# Deploy a release" reads as "Deploy a release").
                let hintOf (f: string) =
                    try
                        File.ReadLines f
                        |> Seq.tryFind (fun l -> l.Trim() <> "")
                        |> Option.map (fun l -> l.Trim().TrimStart('#').Trim())
                        |> Option.defaultValue ""
                    with _ ->
                        ""

                let items =
                    Directory.GetFiles skillsDir
                    |> Array.filter (fun f -> isNull (FileInfo f).LinkTarget) // a symlink is not a provisioned skill — skip it (and never read through it)
                    |> Array.sort
                    |> Array.map (fun f ->
                        let n = Path.GetFileName f
                        let h = hintOf f
                        if h = "" then n else n + " — " + h)

                ToolOutcome.returned
                    [ Text(
                          if items.Length = 0 then
                              "(no skills yet)"
                          else
                              String.concat "\n" items
                      ) ]
            | name ->
                // A skill is a single file IN the directory. Refuse any name that is a path (separators), "." / "..",
                // so traversal is impossible by construction; then refuse a leaf that is a symlink, so a link dropped in
                // the directory can't point the configured reader at a file outside it. (A real skill file is neither.)
                let isFlat = name <> "." && name <> ".." && Path.GetFileName name = name

                if not isFlat then
                    ToolOutcome.refused "not_permitted" "a skill name must be a single file in the skills directory"
                else
                    let info = FileInfo(Path.Combine(skillsDir, name))

                    if not info.Exists then
                        ToolOutcome.returned [ Text(sprintf "(no such skill: %s)" name) ]
                    elif not (isNull info.LinkTarget) then
                        ToolOutcome.refused "not_permitted" "that skill is a symbolic link"
                    else
                        ToolOutcome.returned [ Text(File.ReadAllText info.FullName) ]
