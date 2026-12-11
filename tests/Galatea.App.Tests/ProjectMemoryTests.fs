module Galatea.App.ProjectMemoryTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.IO
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Tools

let private error =
    function
    | Error reason -> reason
    | Ok _ -> failtest "Expected a refusal."

let private testFile name run =
    testCase name (fun () ->
        Fixtures.withDirectorySync "galatea-memory-" (fun root ->
            let data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName
            let workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
            run data workspace (ProjectMemory.forWorkspace data workspace)))

let private assertDenied =
    function
    | Decision.Deny _ -> ()
    | decision -> failtestf "Expected a denial, got %O" decision

let private settings workspace mode =
    { ModelFixture.settings "fake" [ "memory" ] mode with
        workspace = workspace
    }

let private scope workspace directory =
    {
        directory = Workspace.directory workspace
        workspace = workspace
        sessionDirectory = directory
    }

let tests =
    testList
        "project-memory/unit"
        [
            testFile "creates privately, appends literally, reads, replaces and clears" (fun data workspace file ->
                Expect.equal (file.Read()) (Ok None) "missing memory"
                Expect.equal (file.Clear()) (Ok false) "missing memory is already clear"

                Expect.isFalse
                    (Directory.Exists(Path.Combine(data, "memory")))
                    "reads and clears create no directories"

                let alias = Path.Combine(workspace, "home")
                Directory.CreateSymbolicLink(alias, data) |> ignore
                let aliased = ProjectMemory.forWorkspace alias workspace
                Expect.equal aliased.Path file.Path "the trusted application directory alias resolves to the same path"

                Expect.equal (aliased.Append "first\r\n") (Ok()) "append creates"
                Expect.equal (file.Append "後") (Ok()) "append preserves the existing newline"
                Expect.equal (file.Read()) (Ok(Some "first\r\n後")) "literal content"

                let privateDir =
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

                let privateFile = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                Expect.equal (File.GetUnixFileMode(Path.Combine(data, "memory"))) privateDir "private memory root"

                Expect.equal
                    (File.GetUnixFileMode(Path.GetDirectoryName file.Path |> nonNull))
                    privateDir
                    "private workspace memory directory"

                Expect.equal (File.GetUnixFileMode file.Path) privateFile "private file"

                use original = new StreamReader(File.OpenRead file.Path)
                Expect.equal (file.Write "new") (Ok()) "replacement succeeds"
                Expect.equal (original.ReadToEnd()) "first\r\n後" "an open reader keeps the pre-replacement file"
                Expect.equal (file.Read()) (Ok(Some "new")) "old text removed"
                Expect.equal (file.Clear()) (Ok true) "clear removes the file"
                Expect.equal (file.Read()) (Ok None) "clear persists")

            testFile "invalid append leaves the memory directory absent" (fun data _ file ->
                for content, reason in
                    [
                        "nul\000", "NUL"
                        String(char 0xD800, 1), "UTF-8"
                        String('x', ProjectMemory.maximumBytes + 1), "bytes"
                        String.replicate (ProjectMemory.maximumLines + 1) "line\n", "lines"
                    ] do
                    Expect.stringContains (file.Append content |> error) reason "invalid append is refused"

                Expect.isFalse (Directory.Exists(Path.Combine(data, "memory"))) "no memory root is created"
                Expect.isFalse (Directory.Exists(Path.GetDirectoryName file.Path)) "no workspace bucket is created")

            testFile "enforces combined limits and preserves the original on refusal" (fun _ _ file ->
                let fullLines = String.replicate ProjectMemory.maximumLines "note\r\n"
                Expect.equal (file.Write fullLines) (Ok()) "exact line limit fits"

                let lineError = file.Append "next" |> error
                Expect.stringContains lineError "201 lines and 1204 bytes" "combined count includes the appended line"
                Expect.stringContains lineError "Shorten" "user can repair the input"
                Expect.equal (file.Read()) (Ok(Some fullLines)) "line overflow leaves the file untouched"

                let fullBytes = String.replicate (ProjectMemory.maximumBytes / 2) "é"
                Expect.equal (file.Write fullBytes) (Ok()) "exact UTF-8 byte limit fits"
                Expect.stringContains (file.Append "!" |> error) "16385 bytes" "combined UTF-8 byte count"
                Expect.stringContains (file.Write "nul\000" |> error) "NUL" "rejects binary text"

                Expect.stringContains
                    (file.Write(String(char 0xD800, 1)) |> error)
                    "UTF-8"
                    "rejects unpaired surrogate"

                Expect.equal (file.Read()) (Ok(Some fullBytes)) "refusals preserve the bytes")

            testFile "editor can shorten legacy memory and refuses a stale replacement or clear" (fun _ _ file ->
                Expect.equal (file.Write "old") (Ok()) "seed"
                let legacy = String('x', ProjectMemory.maximumBytes + 1)
                File.WriteAllText(file.Path, legacy)
                Expect.isError (file.Read()) "tool reads a bounded complete value"
                Expect.equal (file.ReadForEdit()) (Ok(Some legacy)) "editor sees all of the legacy file"
                Expect.equal (file.SaveEdit(Some legacy, "shorter")) (Ok()) "editor can repair legacy memory"
                let snapshot = file.ReadForEdit() |> Result.defaultWith failtest

                Expect.equal (file.Append "\nnew fact") (Ok()) "host writes while editor is open"
                Expect.stringContains (file.SaveEdit(snapshot, "editor change") |> error) "changed while" "stale write"
                Expect.stringContains (file.SaveEdit(snapshot, "") |> error) "changed while" "stale clear"
                Expect.equal (file.Read()) (Ok(Some "shorter\nnew fact")) "new contents survive both stale saves"

                let latest = file.ReadForEdit() |> Result.defaultWith failtest
                Expect.equal (file.SaveEdit(latest, "")) (Ok()) "unchanged snapshot permits clear"
                Expect.equal (file.Read()) (Ok None) "empty editor save deletes")

            testFile
                "refuses memory directory links, a linked leaf and malformed legacy text"
                (fun data workspace file ->
                    let memoryRoot = Path.Combine(data, "memory")
                    let bucket = Path.GetDirectoryName file.Path |> nonNull
                    let outside = Path.Combine(workspace, "MEMORY.md")
                    File.WriteAllText(outside, "outside")

                    let refuse () =
                        Expect.isError (file.Read()) "read refuses an unsafe path"
                        Expect.isError (file.Write "bad") "write refuses an unsafe path"
                        Expect.isError (file.Append "bad") "append refuses an unsafe path"
                        Expect.isError (file.Clear()) "clear refuses an unsafe path"
                        Expect.equal (File.ReadAllText outside) "outside" "outside file is untouched"

                    Directory.CreateSymbolicLink(memoryRoot, workspace) |> ignore
                    refuse ()
                    Directory.Delete memoryRoot
                    Directory.CreateDirectory memoryRoot |> ignore

                    Directory.CreateSymbolicLink(bucket, workspace) |> ignore
                    refuse ()
                    Directory.Delete bucket
                    Directory.CreateDirectory bucket |> ignore

                    File.CreateSymbolicLink(file.Path, outside) |> ignore
                    refuse ()
                    File.Delete file.Path
                    Directory.CreateDirectory file.Path |> ignore
                    refuse ()
                    Directory.Delete file.Path

                    let invalid = [| 0xFFuy |]
                    File.WriteAllBytes(file.Path, invalid)
                    Expect.isError (file.ReadForEdit()) "corrupt text cannot be edited"
                    Expect.isError (file.Append "bad") "corrupt text cannot be appended to"
                    Expect.equal (File.ReadAllBytes file.Path) invalid "corrupt original is preserved")

            testCaseTask "parallel appends preserve every successful contribution and respect foreign locks"
            <| fun () ->
                Fixtures.withDirectory "galatea-memory-append-" (fun root ->
                    task {
                        let file = ProjectMemory.forWorkspace root root
                        Expect.equal (file.Write "start\n") (Ok()) "seed"

                        let! results =
                            [| for index in 1..16 -> Task.Run(fun () -> file.Append $"note {index}\n") |]
                            |> Task.WhenAll

                        Expect.allEqual results (Ok()) "every append committed"

                        let value = file.Read() |> Result.defaultWith failtest |> Option.get
                        let lines = value.TrimEnd('\n').Split('\n') |> Set.ofArray

                        Expect.equal
                            lines
                            (set [ yield "start"; for index in 1..16 -> $"note {index}" ])
                            "no lost updates"

                        let busy =
                            SafeFs.withFileParent file.Path (fun directory _ ->
                                SafeFs.withDirectoryLock directory (fun () -> file.Append "busy"))

                        Expect.stringContains (error busy) "busy" "another file descriptor holds the directory lock"
                        Expect.equal (file.Read()) (Ok(Some value)) "failed lock acquisition changes nothing"
                    })

            testFile
                "strict tool target, root catalog and mode decisions use the actual memory path"
                (fun data workspace file ->
                    let adapter = MemoryTool.create data
                    let writable = Workspace.Dir(workspace, WorkspaceAccess.ReadWrite)
                    let read = """{"action":"read"}"""

                    let target =
                        adapter.target (scope writable data) read |> Result.defaultWith failtest

                    Expect.equal target (Target.Path file.Path) "explicit file target"
                    Expect.equal adapter.effect ToolEffect.IsolatedWrite "every action uses edit permissions"

                    for input in
                        [
                            "[]"
                            """{"action":"other"}"""
                            """{"action":"read","action":"write"}"""
                            """{"action":"clear","content":null}"""
                            """{"action":"read","content":""}"""
                            """{"action":"read","path":"/tmp/other"}"""
                            """{"action":"append","content":123}"""
                            """{"action":"append","content":null}"""
                            """{"action":"write"}"""
                        ] do
                        Expect.isError (adapter.target (scope writable data) input) input

                    let available child mode workspace =
                        ToolCatalog.SelectAdapters(
                            ToolSnapshot.defaults [ adapter ],
                            {
                                isChild = child
                                mode = mode
                                workspace = workspace
                                allowUnsandboxed = false
                            }
                        )
                        |> Map.containsKey "memory"

                    Expect.isTrue (available false PermissionMode.Default writable) "writable root"
                    Expect.isFalse (available true PermissionMode.Bypass writable) "child"
                    Expect.isFalse (available false PermissionMode.Plan writable) "Plan"
                    Expect.isFalse (available false PermissionMode.Bypass Workspace.None) "no workspace"

                    Expect.isFalse
                        (available false PermissionMode.Default (Workspace.Dir(workspace, WorkspaceAccess.ReadOnly)))
                        "read-only"

                    let permissions =
                        {
                            directory = Directory.GetParent data |> Option.ofObj |> Option.map _.FullName
                            sessionDirectory = Path.Combine(data, "session")
                            worktreeRoot = None
                            projectMemory = Some(Path.GetDirectoryName file.Path |> nonNull)
                            readablePaths = []
                            deniedPaths = [ data ]
                            extraDirs = []
                            readOnlyExtraPaths = []
                            protectedPaths = [ data ]
                            home = workspace
                        }

                    let subject =
                        {
                            tool = "memory"
                            effect = adapter.effect
                            target = target
                        }

                    let decide mode policy rules =
                        Permissions.decide mode policy rules permissions subject

                    let allow =
                        Permissions.suggest subject
                        |> Option.defaultWith (fun () -> failtest "path rule")

                    Expect.equal
                        (decide PermissionMode.Default EscalationPolicy.Ask Permissions.empty)
                        Decision.Ask
                        "protected even under a broad workspace"

                    Expect.equal
                        (decide PermissionMode.Default EscalationPolicy.Auto Permissions.empty)
                        Decision.Classify
                        "Auto uses the classifier"

                    Expect.equal
                        (decide PermissionMode.Bypass EscalationPolicy.Auto Permissions.empty)
                        Decision.Allow
                        "Bypass permits"

                    Expect.equal
                        (decide PermissionMode.Default EscalationPolicy.Ask { Permissions.empty with allow = allow })
                        Decision.Allow
                        "explicit allow"

                    assertDenied (
                        decide
                            PermissionMode.Bypass
                            EscalationPolicy.Auto
                            { Permissions.empty with
                                deny = allow
                                allow = allow
                            }
                    )

                    assertDenied (
                        decide PermissionMode.Plan EscalationPolicy.Auto { Permissions.empty with allow = allow }
                    ))

            testFile
                "managed writers share repository memory and borrowed reviews keep the checkout key"
                (fun data repo file ->
                    let checkout = Directory.CreateDirectory(Path.Combine(data, "checkout")).FullName
                    let gitCommon = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName

                    let wt =
                        {
                            id = "wt"
                            path = checkout
                            repoRoot = gitCommon
                            baseCommit = "base"
                        }

                    let owned = Workspace.Worktree(wt, WorkspaceAccess.ReadWrite)
                    let borrowed = Workspace.Worktree(wt, WorkspaceAccess.ReadOnly)
                    let adapter = MemoryTool.create data
                    let arguments = """{"action":"write","content":"value"}"""

                    Expect.equal
                        (adapter.target (scope owned data) arguments)
                        (Ok(Target.Path file.Path))
                        "same file as repository"

                    Expect.equal (file.Write "shared marker") (Ok()) "seed repo memory"
                    let checkoutMemory = ProjectMemory.forWorkspace data checkout
                    Expect.equal (checkoutMemory.Write "review marker") (Ok()) "seed checkout memory"

                    let prefix workspace tools =
                        InstructionKey.create (settings workspace PermissionMode.Default) tools
                        |> AgentInstructions.buildKey data

                    let writer = prefix owned (set [ "memory" ])
                    let reviewer = prefix borrowed (set [ "read" ])
                    Expect.stringContains writer "shared marker" "managed writer reads repository memory"
                    Expect.stringContains writer "editable with the memory tool" "conditional write guidance"
                    Expect.stringContains writer "Use memory to maintain" "selected tool guidance"
                    Expect.stringContains reviewer "review marker" "borrowed reviewer reads checkout memory"

                    Expect.isFalse
                        (reviewer.Contains "shared marker")
                        "repository memory remains private to its workspace"

                    Expect.isFalse (reviewer.Contains checkoutMemory.Path) "review guidance omits the memory path"

                    Expect.isFalse
                        (reviewer.Contains "Find the optional project MEMORY.md at the path in the instruction prefix.")
                        "read guidance does not point outside the checkout"

                    File.Delete checkoutMemory.Path
                    File.CreateSymbolicLink(checkoutMemory.Path, file.Path) |> ignore
                    let skipped = prefix borrowed (set [ "read" ])
                    Expect.stringContains skipped "Project memory could not be included." "reports a skipped file"
                    Expect.isFalse (skipped.Contains checkoutMemory.Path) "skipped-file messages omit memory paths"

                    let renamed = repo + "-old"
                    let other = Directory.CreateDirectory(Path.Combine(data, "other")).FullName
                    Directory.Move(repo, renamed)
                    Directory.CreateSymbolicLink(repo, other) |> ignore

                    Expect.equal
                        (adapter.target (scope owned data) arguments)
                        (Ok(Target.Path file.Path))
                        "permission target stays bound"

                    Expect.notEqual
                        (ProjectMemory.forWorkspace data repo).Path
                        file.Path
                        "new drafts follow valid user path aliases")

            testCaseTask "the host admits each memory action through normal permission handling"
            <| fun () ->
                Fixtures.withDirectory "galatea-memory-modes-" (fun root ->
                    task {
                        let data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName
                        let workspace = Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                        let file = ProjectMemory.forWorkspace data root
                        let adapter = MemoryTool.create data
                        let model = ModelFixture.FakeModel("")
                        let classified = ConcurrentQueue<Subject>()
                        let mutable rules = Permissions.empty
                        use store = Store.Open(Path.Combine(data, "agent"))

                        let config =
                            { HostConfig.defaults store (fun _ -> model.Adapter) [ adapter ] with
                                rules = fun () -> rules
                                permissionScope =
                                    fun _ scope _ -> Task.FromResult(Ok { scope with protectedPaths = [ data ] })
                                classifier =
                                    Some(fun request _ ->
                                        classified.Enqueue request.subject
                                        Task.FromResult(Ok(Verdict.Allow, Usage.zero)))
                            }

                        use host = Host.Start(store, config)

                        let finish () =
                            task {
                                let! settled = host.WhenIdle(TimeSpan.FromSeconds 10.)
                                Expect.isTrue settled "the host reaches a stable state"
                            }

                        let start policy arguments =
                            task {
                                let session =
                                    host.CreateSession(
                                        store,
                                        { settings workspace PermissionMode.Default with
                                            escalation = policy
                                        }
                                    )
                                    |> Result.defaultWith failtest

                                let call =
                                    {
                                        id = "memory-call"
                                        name = "memory"
                                        arguments = arguments
                                    }

                                model.Reply(fun _ -> ModelFixture.turn "fake" "" [ call ] Usage.zero)
                                model.Reply(fun _ -> ModelFixture.turn "fake" "done" [] Usage.zero)

                                host.Send(session.id, [ Part.Text "go" ])
                                |> Result.defaultWith failtest
                                |> ignore

                                do! finish ()
                                return store.Tasks session.id |> List.exactlyOne
                            }

                        let subject =
                            {
                                tool = "memory"
                                effect = ToolEffect.IsolatedWrite
                                target = Target.Path file.Path
                            }

                        let! write = start EscalationPolicy.Ask """{"action":"write","content":"record"}"""

                        Expect.equal
                            write.state
                            (TaskState.Active(ActiveTaskState.WaitingForPermission(Some root)))
                            "Ask parks the call"

                        Expect.equal (file.Read()) (Ok None) "no write before approval"

                        let alwaysAllow () =
                            rules <-
                                { rules with
                                    allow = Permissions.suggest subject |> Option.get
                                }

                            Ok()

                        Expect.isOk
                            (host.Answer(write.id, true, beforeApprove = alwaysAllow))
                            "approve and persist path rule"

                        do! finish ()
                        Expect.equal (file.Read()) (Ok(Some "record")) "approved write runs"

                        let! read = start EscalationPolicy.Ask """{"action":"read"}"""

                        Expect.equal
                            read.state
                            (TaskState.Done(Outcome.Returned [ Part.Text "record" ]))
                            "explicit allow applies to tool read"

                        rules <-
                            { Permissions.empty with
                                deny = rules.allow
                            }

                        let! denied = start EscalationPolicy.Ask """{"action":"clear"}"""

                        match denied.state with
                        | TaskState.Done(Outcome.Denied _) -> ()
                        | state -> failtestf "Expected a denied clear, got %O" state

                        Expect.equal (file.Read()) (Ok(Some "record")) "denial leaves memory intact"
                        rules <- Permissions.empty
                        let! cleared = start EscalationPolicy.Auto """{"action":"clear"}"""
                        Expect.equal (List.ofSeq classified) [ subject ] "Auto classifier sees the explicit edit path"

                        Expect.equal
                            cleared.state
                            (TaskState.Done(Outcome.Returned [ Part.Text "Project memory cleared." ]))
                            "classifier permits clear"

                        Expect.equal (file.Read()) (Ok None) "clear removes the file"
                    })

            testCaseTask "a real memory append keeps the prefix frozen until successful compaction"
            <| fun () ->
                Fixtures.withDirectory "galatea-memory-frozen-" (fun root ->
                    task {
                        let data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName
                        let workspace = Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                        let file = ProjectMemory.forWorkspace data root
                        Expect.equal (file.Write "original-note") (Ok()) "seed memory"
                        let adapter = MemoryTool.create data
                        let model = ModelFixture.FakeModel("")

                        let action =
                            {
                                id = "append"
                                name = "memory"
                                arguments = """{"action":"append","content":"\nnew-fact"}"""
                            }

                        model.Reply(fun _ -> ModelFixture.turn "fake" "" [ action ] Usage.zero)
                        model.Reply(fun _ -> ModelFixture.turn "fake" "done" [] Usage.zero)

                        use store = Store.Open(Path.Combine(data, "agent"))

                        let config =
                            { HostConfig.defaults store (fun _ -> model.Adapter) [ adapter ] with
                                instructions = AgentInstructions.buildKey data
                            }

                        use host = Host.Start(store, config)

                        let create () =
                            host.CreateSession(store, settings workspace PermissionMode.Bypass)
                            |> Result.defaultWith failtest

                        let send id =
                            host.Send(id, [ Part.Text "go" ]) |> Result.defaultWith failtest |> ignore
                            host.WhenIdle(TimeSpan.FromSeconds 10.)

                        let session = create ()
                        let! settled = send session.id
                        Expect.isTrue settled "append turn settles"

                        Expect.equal
                            (file.Read())
                            (Ok(Some "original-note\nnew-fact"))
                            "model tool writes through the host"

                        model.Reply(fun _ -> ModelFixture.turn "fake" "summary of decisions" [] Usage.zero)
                        Expect.isOk (host.Compact session.id) "manual compaction starts"
                        let! compacted = host.WhenIdle(TimeSpan.FromSeconds 10.)
                        Expect.isTrue compacted "compaction settles"

                        Expect.isTrue
                            (store.Path session.id
                             |> List.exists (fun message ->
                                 match message.body with
                                 | MessageBody.Summary _ -> true
                                 | _ -> false))
                            "successful compaction publishes a summary"

                        model.Reply(fun _ -> ModelFixture.turn "fake" "resumed" [] Usage.zero)
                        let! resumed = send session.id
                        Expect.isTrue resumed "compacted Session resumes"
                        model.Reply(fun _ -> ModelFixture.turn "fake" "fresh" [] Usage.zero)
                        let! fresh = send (create ()).id
                        Expect.isTrue fresh "fresh Session settles"

                        match model.Requests with
                        | [ first; after; summary; resumed; fresh ] ->
                            Expect.stringContains
                                first.instructions
                                "original-note"
                                "initial instructions read existing memory"

                            Expect.equal
                                after.instructions
                                first.instructions
                                "append does not invalidate the frozen instructions"

                            Expect.equal
                                summary.instructions
                                first.instructions
                                "full compaction begins with the frozen prefix"

                            Expect.stringContains
                                resumed.instructions
                                "new-fact"
                                "successful compaction refreshes memory"

                            Expect.stringContains fresh.instructions "new-fact" "fresh Session reads the new memory"
                        | requests -> failtestf "Expected five model requests, got %d" requests.Length
                    })
        ]
