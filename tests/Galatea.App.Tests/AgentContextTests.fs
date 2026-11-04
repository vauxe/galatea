module Galatea.App.AgentContextTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let private body text = Content.text limits text |> ok

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-context-" + Guid.NewGuid().ToString("N"))

    let data = Path.Combine(root, "data")
    let work = Path.Combine(root, "work")

    try
        Directory.CreateDirectory work |> ignore
        AgentDirectory.initialize data
        let workspace = HostFileAuthority.tryCreate work [] |> ok
        let notes = AgentContext.activateNotes data None
        action data work workspace notes
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private admit (store: Store) work =
    store.AdmitMessage(
        limits,
        { requestId = "first"
          selector = "main"
          requestedWorkdir = None
          binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = work
              tools = set [ "open"; "shell" ] }
          content = body (String.replicate 4000 "task ") }
    )
    |> ok

let tests =
    testList
        "agent context"
        [ testList
              "integration"
              [ testCase "prefix combines defaults, optional user instructions, and scoped workspace instructions"
                <| fun () ->
                    temporary (fun data work workspace notes ->
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let receipt = admit store work
                        let session = store.Session receipt.session |> ok |> Option.get
                        let path = Path.Combine(work, "AGENTS.md")
                        File.WriteAllText(path, "Follow the project checks.")

                        let prefix () =
                            AgentContext.prefix
                                limits
                                data
                                { workspace = WorkspaceAccess.Root workspace
                                  excluded = []
                                  notes = notes }
                                (Some work)
                                work
                                session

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
                testCase "child directories cannot expand the default workspace instruction boundary"
                <| fun () ->
                    temporary (fun data work _ notes ->
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let parent = store.Session (admit store work).session |> ok |> Option.get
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

                            AgentContext.prefix
                                limits
                                data
                                { workspace = WorkspaceAccess.WorkingDirectory
                                  excluded = []
                                  notes = notes }
                                None
                                (store.RootWorkingDirectory parent.id |> ok)
                                child
                            |> Content.preview

                        let inside = prefix nested
                        Expect.stringContains inside "ROOT_MARKER" "the trusted root instructions are inherited"
                        Expect.stringContains inside "NESTED_MARKER" "nested instructions remain available"
                        let escaped = prefix outside

                        Expect.isFalse
                            (escaped.Contains "HOST_ONLY_MARKER")
                            "a model-selected directory grants no host read"

                        Expect.stringContains
                            (prefix work)
                            "ROOT_MARKER"
                            "root Sessions retain default instruction loading")
                testCase "existing invalid user instructions fail instead of being skipped"
                <| fun () ->
                    temporary (fun data work workspace notes ->
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let session = store.Session (admit store work).session |> ok |> Option.get
                        let path = Path.Combine(data, "AGENTS.md")

                        let prefix () =
                            AgentContext.prefix
                                limits
                                data
                                { workspace = WorkspaceAccess.Root workspace
                                  excluded = []
                                  notes = notes }
                                (Some work)
                                work
                                session
                            |> ignore

                        for bytes in [ [| 0xFFuy |]; Array.create 65_537 (byte 'x') ] do
                            File.WriteAllBytes(path, bytes)
                            Expect.throws prefix "malformed or oversized instructions are refused"

                        File.Delete path
                        Directory.CreateDirectory path |> ignore
                        Expect.throws prefix "a directory is not silently treated as a missing file"

                        if not (OperatingSystem.IsWindows()) then
                            Directory.Delete path
                            let source = Path.Combine(data, "other-instructions.md")
                            File.WriteAllText(source, "Linked instructions.")
                            File.CreateSymbolicLink(path, source) |> ignore
                            Expect.throws prefix "linked user instructions are refused")
                testCase "prefix advertises only sandbox notes without reading or creating note files"
                <| fun () ->
                    temporary (fun data work workspace notes ->
                        use store = Store.openDirectory (Path.Combine(data, "store")) |> ok
                        let receipt = admit store work
                        let session = store.Session receipt.session |> ok |> Option.get
                        let root = Path.Combine(work, "notes")
                        let sandboxNotes = AgentContext.activateNotes data (Some root)
                        let plan = Path.Combine(root, "plan-" + SessionId.toText session.id + ".md")
                        let index = Path.Combine(root, "index.md")
                        File.WriteAllText(index, "private note body")

                        let prefix () =
                            AgentContext.prefix
                                limits
                                data
                                { workspace = WorkspaceAccess.Root workspace
                                  excluded = []
                                  notes = sandboxNotes }
                                (Some work)
                                work
                                session

                        let first = prefix ()

                        let unavailable =
                            AgentContext.prefix
                                limits
                                data
                                { workspace = WorkspaceAccess.Root workspace
                                  excluded = []
                                  notes = notes }
                                (Some work)
                                work
                                session

                        Expect.isFalse
                            ((Content.preview unavailable).Contains "Notes directory:")
                            "host notes are not advertised"

                        let noShell =
                            AgentContext.prefix
                                limits
                                data
                                { workspace = WorkspaceAccess.Root workspace
                                  excluded = []
                                  notes = sandboxNotes }
                                None
                                work
                                session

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
