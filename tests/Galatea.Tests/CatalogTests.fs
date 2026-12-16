module Galatea.Tests.CatalogTests

open System
open System.IO
open Expecto
open Galatea.Engine
open Galatea.Tests.EngineFixture

let private parse repo name =
    Catalog.parseFrontmatter CatalogKind.Agent repo name ("/agents/" + name + ".md")

let private front fields = "---\n" + fields + "\n---\nbody\n"

let private unitCases =
    testList
        "unit.catalog"
        [
            test "flat frontmatter supports quoted text, bools and Markdown body" {
                let raw =
                    front "name: docs\ndescription: 'why: now'\nmodel: \"review\"\nreadonly: true\nworktree: false"

                let entry = parse false "docs" (raw.ReplaceLineEndings "\r\n") |> ok

                Expect.equal
                    entry
                    {
                        name = "docs"
                        path = "/agents/docs.md"
                        description = "why: now"
                        kind = CatalogKind.Agent
                        model = Some "review"
                        readOnly = true
                        worktree = false
                        body = "body\n"
                        fromRepo = false
                    }
                    "decoded"

                Expect.equal (parse false "plain" "# Header" |> ok).body "# Header" "no frontmatter"
            }
            test "invalid slugs, duplicate fields, nested and malformed frontmatter fail" {
                for name in [ "-a"; "Upper"; "a b"; ""; "a\n"; "../name"; String.replicate 65 "x" ] do
                    Expect.isError (parse false name "text") name

                for fields in
                    [
                        "name: other"
                        "name: valid\nname: valid"
                        "readonly: yes"
                        "worktree: 1"
                        "invalid"
                        "  model: x"
                        "unexpected: x"
                        "description: 'broken"
                    ] do
                    Expect.isError (parse false "valid" (front fields)) fields

                Expect.isError (parse false "valid" "---\nname: valid\n") "missing end"
            }
            test "repository templates can only request tighter constraints" {
                for fields in [ "model: custom"; "readonly: false"; "worktree: false" ] do
                    Expect.isError (parse true "safe" (front fields)) fields

                let entry = parse true "safe" (front "readonly: true\nworktree: true") |> ok
                Expect.isTrue (entry.readOnly && entry.worktree && entry.fromRepo) "tightened"
            }
        ]

let private files =
    testList
        "integration.catalog"
        [
            testCaseTask "engine catalog cache shares a workspace scan for two seconds and isolates directories"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let load = Catalog.cachedLoader (tmp.Dir "home")
                    let repo = tmp.Dir "repo"
                    let path = tmp.Write "repo/.galatea/agents/check.md" "first"
                    let initial = load repo
                    File.WriteAllText(path, "second")
                    Expect.isEmpty (load (tmp.Dir "other")) "another workspace"

                    for _ in 1..1024 do
                        Expect.isTrue (obj.ReferenceEquals(load repo, initial)) "shared snapshot"

                    do! System.Threading.Tasks.Task.Delay 2050
                    Expect.equal (load repo |> List.exactlyOne).body "second" "expired"
                }

            test "merges the two namespaces without shadowing or rendering prompt bodies" {
                use tmp = new TempDir()
                tmp.Write "home/skills/refactor/SKILL.md" (front "description: local") |> ignore

                tmp.Write "home/agents/user.md" (front "description: private\nmodel: preferred")
                |> ignore

                tmp.Write "repo/.galatea/skills/refactor/SKILL.md" "overridden" |> ignore
                tmp.Write "repo/.galatea/agents/refactor.md" "collision" |> ignore
                tmp.Write "repo/.galatea/agents/user.md" "overridden" |> ignore
                tmp.Write "repo/.galatea/agents/bad.md" (front "model: custom") |> ignore

                tmp.Write "repo/.galatea/skills/check/SKILL.md" (front "description: testing")
                |> ignore

                tmp.Write "repo/.galatea/agents/fix.md" (front "readonly: true\ndescription: fixes")
                |> ignore

                let load = Catalog.load (tmp.Path "home")
                Expect.equal (load None |> List.map _.name) [ "refactor"; "user" ] "user only"
                let entries = load (Some(tmp.Path "repo"))

                Expect.equal
                    (entries |> List.map (fun e -> e.name, e.fromRepo))
                    [ "check", true; "refactor", false; "fix", true; "user", false ]
                    "winners"

                let index = Catalog.renderCatalogIndex entries
                Expect.equal index (Catalog.renderCatalogIndex (List.rev entries)) "deterministic"
                Expect.stringContains index "testing" "descriptions"
                Expect.isFalse (index.Contains("body", StringComparison.Ordinal)) "no prompt"
                Expect.isFalse (index.Contains("preferred", StringComparison.Ordinal)) "no model"
            }
            test "skill extensions skip their indented values without weakening known fields or agent validation" {
                use tmp = new TempDir()

                let metadata =
                    "metadata:\n  tags:\n    - build\n    - docs\n  model: ignore\nallowed-tools: |\n  first\n  second\ndescription: Example\nreadonly: true"

                let skill = tmp.Write "home/skills/demo/SKILL.md" (front metadata)
                let agent = tmp.Write "home/agents/demo.md" "body"
                let entries = Catalog.load (tmp.Path "home") None
                Expect.equal (entries |> List.map _.path) [ skill; agent ] "canonical paths"
                Expect.isTrue entries.Head.readOnly "known key after nested data"

                Expect.stringContains
                    (Catalog.renderCatalogIndex entries)
                    $"- skill `demo` ({skill}) — Example"
                    "usable skill path"

                Expect.isError (parse false "demo" (front metadata)) "agent is strict"

                for key in
                    [
                        "name: wrong"
                        "readonly: maybe"
                        "worktree: false"
                        "model: forbidden"
                        "description: 'unclosed"
                        "description: text\n  nested"
                    ] do
                    Expect.isError
                        (Catalog.parseFrontmatter CatalogKind.Skill true "demo" skill (front ("extra:\n  - x\n" + key)))
                        key
            }
            test "a malformed user document does not transfer its name to a repo entry" {
                use tmp = new TempDir()
                tmp.Write "home/agents/reserved.md" "---\nreadonly: broken\n---" |> ignore
                tmp.Write "repo/.galatea/agents/reserved.md" "replacement" |> ignore
                Expect.isEmpty (Catalog.load (tmp.Path "home") (Some(tmp.Path "repo"))) "name stays reserved"
            }
            test "symlinked catalog roots, skill folders, parents and leaves are skipped" {
                use tmp = new TempDir()
                let outside = tmp.Dir "outside"
                let content = tmp.Write "outside/SKILL.md" "secret"
                tmp.Write "outside/foo.md" "secret" |> ignore
                tmp.Dir "home/skills/sample" |> ignore
                Directory.CreateSymbolicLink(tmp.Path "home/agents", outside) |> ignore
                Directory.CreateSymbolicLink(tmp.Path "home/skills/via", outside) |> ignore

                File.CreateSymbolicLink(tmp.Path "home/skills/sample/SKILL.md", content)
                |> ignore

                tmp.Dir "repo/.galatea/agents" |> ignore

                File.CreateSymbolicLink(tmp.Path "repo/.galatea/agents/bad.md", content)
                |> ignore

                Directory.CreateSymbolicLink(tmp.Path "repo/.galatea/skills", tmp.Path "home/skills")
                |> ignore

                let load dir =
                    Catalog.load (tmp.Path "home") (Some(tmp.Path dir))

                Expect.isEmpty (load "repo") "component traversal"
                tmp.Write "outside/agents/x.md" "secret" |> ignore
                tmp.Dir "alias" |> ignore
                Directory.CreateSymbolicLink(tmp.Path "alias/.galatea", outside) |> ignore
                Expect.isEmpty (load "alias") "linked repository config"
            }
            test "unrelated files and links do not consume repository candidate slots" {
                use tmp = new TempDir()
                let home = tmp.Dir "home"

                for kind in [ "skills"; "agents" ] do
                    let folder = $"{kind}/.galatea/{kind}"
                    let readme = tmp.Write $"{folder}/README.md" "ignore"
                    tmp.Write $"{folder}/.DS_Store" "ignore" |> ignore

                    for i in 1..32 do
                        let path = if kind = "skills" then $"s{i}/SKILL.md" else $"s{i}.md"
                        tmp.Write $"{folder}/{path}" "valid" |> ignore
                        File.CreateSymbolicLink(tmp.Path $"{folder}/link{i}.md", readme) |> ignore

                    let names = Catalog.load home (Some(tmp.Path kind)) |> List.map _.name
                    Expect.equal names ([ for i in 1..32 -> $"s{i}" ] |> List.sort) kind
            }
            test "repository scans discard a partial directory at the raw safety limit" {
                use tmp = new TempDir()
                let source = tmp.Write "repo/.galatea/agents/valid.md" "valid"

                let load () =
                    Catalog.load (tmp.Path "home") (Some(tmp.Path "repo"))

                for i in 1..1023 do
                    File.CreateSymbolicLink(tmp.Path $"repo/.galatea/agents/link{i}", source)
                    |> ignore

                Expect.equal (load () |> List.map _.name) [ "valid" ] "reached EOF at limit"
                tmp.Write "repo/.galatea/agents/.DS_Store" "extra" |> ignore
                Expect.isEmpty (load ()) "never admit a partial prefix"
            }
            test "a truncated user scan blocks both repository namespaces even with skipped entries" {
                use tmp = new TempDir()
                let home = tmp.Dir "home"
                let local = tmp.Write "home/agents/reserved.md" "mine"

                for i in 1..256 do
                    File.CreateSymbolicLink(tmp.Path $"home/agents/link{i}.md", local) |> ignore

                let listing = Workspace.listDir home "agents" 256 |> ok
                Expect.isTrue listing.truncated "raw limit reached"
                Expect.isLessThanOrEqual listing.entries.Length 1 "links filtered"
                tmp.Write "repo/.galatea/agents/reserved.md" "replacement" |> ignore
                tmp.Write "repo/.galatea/skills/other/SKILL.md" "other" |> ignore
                let loaded = Catalog.load home (Some(tmp.Path "repo"))
                Expect.isFalse (loaded |> List.exists _.fromRepo) "no repository entries"
            }
            test "repo byte and combined count limits" {
                use tmp = new TempDir()

                let load () =
                    Catalog.load (tmp.Path "home") (Some(tmp.Path "repo"))

                tmp.Write "repo/.galatea/agents/big.md" (String.replicate 16385 "é") |> ignore
                tmp.Write "repo/.galatea/agents/fit.md" (String.replicate 16384 "é") |> ignore
                Expect.equal (load () |> List.map _.name) [ "fit" ] "32 KiB in UTF-8"

                for i in 1..32 do
                    tmp.Write $"repo/.galatea/skills/s{i}/SKILL.md" "skill" |> ignore

                Expect.equal (load () |> List.length) 32 "combined cap"
                tmp.Write "repo/.galatea/skills/overflow/SKILL.md" "extra" |> ignore
                let entries = load ()
                Expect.isLessThanOrEqual entries.Length 32 "overflow"
                Expect.equal (load ()) entries "stable"
            }
        ]

let tests = testList "catalog" [ unitCases; files ]
