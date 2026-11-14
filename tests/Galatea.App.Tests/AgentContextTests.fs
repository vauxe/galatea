module Galatea.App.AgentContextTests

open System
open System.IO
open Expecto
open Galatea.App.Fixtures
open Galatea.Core
open Galatea.Runtime

let private contextLimits = { limits with maxParts = 32 }

let private contextCase name action =
    testCase name (fun () ->
        withDirectorySync "galatea-context-" (fun root ->
            let data = Path.Combine(root, "data")
            let work = Path.Combine(root, "work")
            Directory.CreateDirectory work |> ignore
            AgentDirectory.initialize data
            let workspace = HostFileAuthority.tryCreate work [] |> ok
            let notes = AgentContext.activateNotes data None |> Result.defaultWith failtest
            use store = Store.openDirectory (Path.Combine(data, "store")) |> ok

            let receipt =
                store.AdmitMessage(
                    contextLimits,
                    { requestId = "first"
                      selector = "main"
                      requestedWorkdir = None
                      binding =
                        { model = "test"
                          dialect = "test"
                          reasoningEffort = None
                          workingDirectory = work
                          tools = set [ "open"; "shell" ] }
                      content = Content.text contextLimits (String.replicate 4000 "task ") |> ok }
                )
                |> ok

            let session = store.Session receipt.session |> ok |> Option.get
            action data work workspace notes store session))

let private tryBuildPrefix data workspace notes shellWork rootWork session =
    AgentContext.prefix
        contextLimits
        data
        { workspace = workspace
          excluded = []
          notes = notes }
        shellWork
        rootWork
        session

let private buildPrefix data workspace notes shellWork rootWork session =
    tryBuildPrefix data workspace notes shellWork rootWork session |> ok

let tests =
    testList
        "agent context"
        [ testList
              "integration"
              [ contextCase
                    "prefix combines defaults, optional user instructions, and scoped workspace instructions"
                    (fun data work workspace notes _ session ->
                        let path = Path.Combine(work, "AGENTS.md")
                        File.WriteAllText(path, "Follow the project checks.")

                        let prefix () =
                            buildPrefix data (WorkspaceAccess.Root workspace) notes (Some work) work session

                        let first = prefix ()
                        Expect.equal (prefix ()) first "same sources produce the exact same prefix"

                        Expect.stringContains
                            (Content.preview first)
                            "Use tools for actions and observations; do not invent results."
                            "bundled instructions work without a user file"

                        let user = Path.Combine(data, "AGENTS.md")
                        Expect.isFalse (File.Exists user) "initialization does not create user instructions"
                        File.WriteAllText(Path.Combine(data, "seed.md"), "Obsolete instructions.")
                        Expect.equal (prefix ()) first "old seed files are not loaded"
                        File.WriteAllText(user, "In role-play, speak as the librarian Lia.")
                        let customized = prefix ()
                        let text = Content.preview customized
                        Expect.stringContains text "librarian Lia" "user role instructions are included"
                        Expect.stringContains text "do not invent results" "customization preserves built-in rules"

                        let userIndex = text.IndexOf("librarian Lia", StringComparison.Ordinal)

                        let projectIndex =
                            text.IndexOf("Follow the project checks.", StringComparison.Ordinal)

                        Expect.isTrue (userIndex < projectIndex) "user instructions precede project instructions"

                        File.WriteAllText(user, "In role-play, speak as an explorer.")
                        Expect.notEqual (prefix ()) customized "user edits take effect on the next request"
                        File.Delete user
                        Expect.equal (prefix ()) first "removing user instructions restores defaults"

                        Expect.stringContains
                            (Content.preview first)
                            "Follow the project checks."
                            "workspace instructions are included"

                        File.WriteAllText(path, "Use the revised checks.")
                        Expect.notEqual (prefix ()) first "source changes take effect on the next request")
                contextCase
                    "child directories cannot expand the default workspace instruction boundary"
                    (fun data work _ notes store parent ->
                        let nested = Path.Combine(work, "nested")
                        let outside = Path.Combine(data, "outside")
                        Directory.CreateDirectory nested |> ignore
                        Directory.CreateDirectory outside |> ignore
                        File.WriteAllText(Path.Combine(work, "AGENTS.md"), "ROOT_MARKER")
                        File.WriteAllText(Path.Combine(nested, "AGENTS.md"), "NESTED_MARKER")
                        File.WriteAllText(Path.Combine(outside, "AGENTS.md"), "HOST_ONLY_MARKER")

                        let prefix directory =
                            let child =
                                { parent with
                                    binding =
                                        { parent.binding with
                                            workingDirectory = directory
                                            tools = Set.empty } }

                            buildPrefix
                                data
                                WorkspaceAccess.WorkingDirectory
                                notes
                                None
                                (store.RootWorkingDirectory parent.id |> ok)
                                child
                            |> Content.preview

                        let inside = prefix nested
                        Expect.stringContains inside "ROOT_MARKER" "the trusted root instructions are inherited"
                        Expect.stringContains inside "NESTED_MARKER" "nested instructions remain available"

                        Expect.isFalse
                            ((prefix outside).Contains "HOST_ONLY_MARKER")
                            "a model-selected directory grants no host read"

                        Expect.stringContains
                            (prefix work)
                            "ROOT_MARKER"
                            "root Sessions retain default instruction loading")
                contextCase
                    "existing invalid user instructions fail instead of being skipped"
                    (fun data work workspace notes _ session ->
                        let path = Path.Combine(data, "AGENTS.md")

                        let prefix () =
                            tryBuildPrefix data (WorkspaceAccess.Root workspace) notes (Some work) work session

                        for bytes in [ [| 0xFFuy |]; Array.create 65_537 (byte 'x') ] do
                            File.WriteAllBytes(path, bytes)
                            Expect.isError (prefix ()) "malformed or oversized instructions are refused"

                        File.Delete path
                        Directory.CreateDirectory path |> ignore
                        Expect.isError (prefix ()) "a directory is not silently treated as a missing file"

                        if not (OperatingSystem.IsWindows()) then
                            Directory.Delete path
                            let source = Path.Combine(data, "other-instructions.md")
                            File.WriteAllText(source, "Linked instructions.")
                            File.CreateSymbolicLink(path, source) |> ignore
                            Expect.isError (prefix ()) "linked user instructions are refused")
                contextCase
                    "prefix refuses invalid authority, excessive depth, and aggregate instruction size"
                    (fun data work workspace notes _ session ->
                        Expect.isError
                            (tryBuildPrefix
                                data
                                WorkspaceAccess.WorkingDirectory
                                notes
                                None
                                (Path.Combine(work, "missing"))
                                session)
                            "an unavailable instruction authority is refused"

                        let nested = [ 1..128 ] |> List.fold (fun path _ -> Path.Combine(path, "d")) work

                        Directory.CreateDirectory nested |> ignore

                        let child =
                            { session with
                                binding =
                                    { session.binding with
                                        workingDirectory = nested } }

                        Expect.equal
                            (tryBuildPrefix data (WorkspaceAccess.Root workspace) notes None work child)
                            (Error "Workspace instruction path is too deep.")
                            "ancestor traversal is bounded before instruction reads"

                        File.WriteAllText(Path.Combine(data, "AGENTS.md"), String.replicate 60000 "u")
                        File.WriteAllText(Path.Combine(work, "AGENTS.md"), String.replicate 60000 "w")

                        Expect.isError
                            (tryBuildPrefix data (WorkspaceAccess.Root workspace) notes None work session)
                            "individually bounded files cannot exceed the combined content limit")
                contextCase
                    "prefix advertises only sandbox notes without reading or creating note files"
                    (fun data work workspace notes _ session ->
                        let root = Path.Combine(work, "notes")

                        let sandboxNotes =
                            AgentContext.activateNotes data (Some root) |> Result.defaultWith failtest

                        let plan = Path.Combine(root, "plan-" + SessionId.toText session.id + ".md")
                        let index = Path.Combine(root, "index.md")
                        File.WriteAllText(index, "private note body")

                        let prefix () =
                            buildPrefix data (WorkspaceAccess.Root workspace) sandboxNotes (Some work) work session

                        let first = prefix ()

                        let unavailable =
                            buildPrefix data (WorkspaceAccess.Root workspace) notes (Some work) work session

                        Expect.isFalse
                            ((Content.preview unavailable).Contains "Notes directory:")
                            "host notes are not advertised"

                        let noShell =
                            buildPrefix data (WorkspaceAccess.Root workspace) sandboxNotes None work session

                        Expect.isFalse
                            ((Content.preview noShell).Contains "Notes directory:")
                            "notes need an active sandbox"

                        Expect.stringContains
                            (Content.preview first)
                            plan
                            "plan can be created in the existing directory"

                        Expect.isFalse
                            ((Content.preview first).Contains "private note body")
                            "notes require an explicit read"

                        File.WriteAllText(index, String.replicate 300000 "x")
                        Expect.equal (prefix ()) first "note contents and size do not change request preparation"
                        Expect.isFalse (File.Exists plan) "the model owns plan creation"
                        Expect.isEmpty (Directory.GetDirectories root) "preparation creates no session directories") ] ]
