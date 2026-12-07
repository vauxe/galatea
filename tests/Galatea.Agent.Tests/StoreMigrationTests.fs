module Galatea.Agent.StoreMigrationTests

open System
open System.IO
open System.Security.Cryptography
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent

let private now = DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)

let private settingsFor workspace =
    {
        providerProfile = None
        instructions = None
        model = "m"
        effort = None
        profile = None
        rawPrompt = false
        workspace = workspace
        tools = Set.ofList [ "read"; "shell" ]
        mode = PermissionMode.Ask
    }

let private withTempDirectory (body: string -> unit) =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-store-migrate-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        body directory
    finally
        SqliteConnection.ClearAllPools()

        if Directory.Exists directory then
            Directory.Delete(directory, true)

let private snapshotDirectory (directory: string) =
    Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
    |> Seq.sort
    |> Seq.map (fun path ->
        let relative = Path.GetRelativePath(directory, path)

        if File.Exists path then
            relative, Some(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes path)))
        else
            relative, None)
    |> Seq.toList

let private ok =
    function
    | Ok value -> value
    | Error reason -> failtestf "Expected Ok, got Error: %s" reason

let private unitTests =
    testList
        "store migration/unit"
        [
            testCase "tryRemapPath enforces segment boundaries and replaces prefix once"
            <| fun () ->
                Expect.equal
                    (StoreMigration.tryRemapPath "/work/app" "/work/renamed" "/work/app")
                    (Some "/work/renamed")
                    "exact directory match"

                Expect.equal
                    (StoreMigration.tryRemapPath "/work/app" "/work/renamed" "/work/app/")
                    (Some "/work/renamed")
                    "trailing separator normalized"

                Expect.equal
                    (StoreMigration.tryRemapPath "/work/app" "/work/renamed" "/work/app/src/lib")
                    (Some "/work/renamed/src/lib")
                    "nested subdirectory remapped"

                Expect.equal
                    (StoreMigration.tryRemapPath "/work/app" "/work/renamed" "/work/app-2")
                    None
                    "sibling prefix must not match"

                Expect.equal
                    (StoreMigration.tryRemapPath "/work/app" "/work/renamed" "/work/app-2/src")
                    None
                    "sibling subdirectory must not match"

                Expect.equal
                    (StoreMigration.tryRemapPath "/work/app" "/work/renamed" "/work/ap")
                    None
                    "shorter prefix must not match"

                Expect.equal (StoreMigration.tryRemapPath "/a/b" "/a" "/a/b") (Some "/a") "nested move up exact match"

                Expect.equal
                    (StoreMigration.tryRemapPath "/a/b" "/a" "/a/b/a/b")
                    (Some "/a/a/b")
                    "nested move up replaces prefix once"

                Expect.equal
                    (StoreMigration.tryRemapPath "/a" "/a/b" "/a/b")
                    (Some "/a/b/b")
                    "nested move down replaces prefix once"

            testCase "resolveDirectories validates root, same path, target existence, symlinks, and relative paths"
            <| fun () ->
                withTempDirectory (fun root ->
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let existing = Path.Combine(root, "new-app")
                    Directory.CreateDirectory existing |> ignore
                    let realExisting = Galatea.HostPaths.resolveRealPath existing |> ok
                    let filePath = Path.Combine(root, "plain.txt")
                    File.WriteAllText(filePath, "data")
                    let linkedRoot = Path.Combine(root, "link-root")
                    Directory.CreateSymbolicLink(linkedRoot, existing) |> ignore
                    let parentLink = Path.Combine(root, "parent-link")
                    Directory.CreateSymbolicLink(parentLink, root) |> ignore

                    Expect.isError (StoreMigration.resolveDirectories root "/" existing) "root old directory rejected"

                    Expect.isError
                        (StoreMigration.resolveDirectories root (Path.Combine(root, "absent")) "/")
                        "root new directory rejected"

                    Expect.isError
                        (StoreMigration.resolveDirectories root existing existing)
                        "identical directory rejected"

                    Expect.isError
                        (StoreMigration.resolveDirectories root (existing + "/") existing)
                        "trailing slash same directory rejected"

                    Expect.isError
                        (StoreMigration.resolveDirectories root linkedRoot existing)
                        "symlink resolving to same directory rejected"

                    Expect.isError
                        (StoreMigration.resolveDirectories
                            root
                            (Path.Combine(root, "absent"))
                            (Path.Combine(root, "missing")))
                        "absent destination rejected"

                    Expect.isError
                        (StoreMigration.resolveDirectories root (Path.Combine(root, "absent")) filePath)
                        "non-directory destination rejected"

                    Expect.isError (StoreMigration.resolveDirectories root "" existing) "blank old path rejected"
                    Expect.isError (StoreMigration.resolveDirectories root "old" "   ") "blank new path rejected"

                    let resolvedOld, resolvedNew =
                        StoreMigration.resolveDirectories root "old-rel" "./new-app/" |> ok

                    Expect.equal resolvedOld (Path.Combine(realRoot, "old-rel")) "relative absent old dir resolved"
                    Expect.equal resolvedNew realExisting "relative destination resolved without trailing slash"

                    let symlinkedOld, symlinkedNew =
                        StoreMigration.resolveDirectories root (Path.Combine(parentLink, "gone/sub")) linkedRoot
                        |> ok

                    Expect.equal
                        symlinkedOld
                        (Path.Combine(realRoot, "gone", "sub"))
                        "symlinked ancestor resolved while preserving absent suffix"

                    Expect.equal symlinkedNew realExisting "symlinked destination resolved to real path")
        ]

let private integrationTests =
    testList
        "store migration/integration"
        [
            testCase
                "migrates exact, subdir, closed, and child Dir sessions while preserving sibling and Workspace.None"
            <| fun () ->
                withTempDirectory (fun root ->
                    let storeDir = Path.Combine(root, "agent")
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let oldDir = Path.Combine(realRoot, "app")
                    let oldSub = Path.Combine(oldDir, "packages/core")
                    let siblingDir = Path.Combine(realRoot, "app-2")
                    let newDir = Path.Combine(realRoot, "renamed")
                    Directory.CreateDirectory newDir |> ignore

                    let rootOpen, rootClosed, subOpen, childRo, siblingSession, noneSession =
                        use store = Store.Open storeDir

                        let rOpen =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "root-open"),
                                Some "Open Root",
                                now
                            )
                            |> ok

                        let origin = store.Append(rOpen.id, MessageBody.Notice "spawn", now).message.id

                        let child =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadOnly)),
                                SessionLineage.Child(rOpen.id, origin),
                                None,
                                now
                            )
                            |> ok

                        let rClosed =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "root-closed"),
                                Some "Closed Root",
                                now
                            )
                            |> ok

                        store.CloseSessions([ rClosed.id ], now.AddMinutes 1.)

                        let sub =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldSub, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "sub-open"),
                                Some "Subdir",
                                now
                            )
                            |> ok

                        let sibling =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(siblingDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "sibling"),
                                Some "Sibling",
                                now
                            )
                            |> ok

                        let noWorkspace =
                            store.CreateSession(
                                settingsFor Workspace.None,
                                SessionLineage.Root(Some "chat"),
                                Some "Chat",
                                now
                            )
                            |> ok

                        rOpen.id, rClosed.id, sub.id, child.id, sibling.id, noWorkspace.id

                    let dryPlan = Store.MigrateWorkspace(storeDir, oldDir, newDir, true) |> ok
                    Expect.hasLength dryPlan.sessions 4 "dry run reports all 4 matching sessions"

                    let livePlan = Store.MigrateWorkspace(storeDir, oldDir, newDir, false) |> ok
                    Expect.hasLength livePlan.sessions 4 "live migration updates all 4 matching sessions"

                    use reopened = Store.Open storeDir

                    Expect.equal
                        (reopened.Session rootOpen).Value.settings.workspace
                        (Workspace.Dir(newDir, WorkspaceAccess.ReadWrite))
                        "open root migrated"

                    Expect.equal
                        (reopened.Session rootClosed).Value.settings.workspace
                        (Workspace.Dir(newDir, WorkspaceAccess.ReadWrite))
                        "closed root migrated"

                    Expect.isTrue (reopened.Session rootClosed).Value.closed "closed flag preserved"

                    Expect.equal
                        (reopened.Session subOpen).Value.settings.workspace
                        (Workspace.Dir(Path.Combine(newDir, "packages/core"), WorkspaceAccess.ReadWrite))
                        "subdirectory remapped"

                    Expect.equal
                        (reopened.Session childRo).Value.settings.workspace
                        (Workspace.Dir(newDir, WorkspaceAccess.ReadOnly))
                        "child read-only access preserved"

                    Expect.equal
                        (reopened.Session siblingSession).Value.settings.workspace
                        (Workspace.Dir(siblingDir, WorkspaceAccess.ReadWrite))
                        "sibling /app-2 untouched"

                    Expect.equal
                        (reopened.Session noneSession).Value.settings.workspace
                        Workspace.None
                        "Workspace.None untouched")

            testCase "nested move /a/b -> /a replaces prefix once and leaves /a untouched"
            <| fun () ->
                withTempDirectory (fun root ->
                    let storeDir = Path.Combine(root, "agent")
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let parentDir = Path.Combine(realRoot, "a")
                    Directory.CreateDirectory parentDir |> ignore
                    let oldDir = Path.Combine(parentDir, "b")
                    let nestedRepeat = Path.Combine(oldDir, "a/b")

                    let atParent, atOld, atNested =
                        use store = Store.Open storeDir

                        let p =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(parentDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "p"),
                                None,
                                now
                            )
                            |> ok

                        let o =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "o"),
                                None,
                                now
                            )
                            |> ok

                        let n =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(nestedRepeat, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "n"),
                                None,
                                now
                            )
                            |> ok

                        p.id, o.id, n.id

                    let plan = Store.MigrateWorkspace(storeDir, oldDir, parentDir, false) |> ok
                    Expect.hasLength plan.sessions 2 "only sessions under /a/b matched"

                    use reopened = Store.Open storeDir

                    Expect.equal
                        (reopened.Session atParent).Value.settings.workspace
                        (Workspace.Dir(parentDir, WorkspaceAccess.ReadWrite))
                        "existing /a untouched"

                    Expect.equal
                        (reopened.Session atOld).Value.settings.workspace
                        (Workspace.Dir(parentDir, WorkspaceAccess.ReadWrite))
                        "/a/b moved to /a"

                    Expect.equal
                        (reopened.Session atNested).Value.settings.workspace
                        (Workspace.Dir(Path.Combine(parentDir, "a/b"), WorkspaceAccess.ReadWrite))
                        "/a/b/a/b moved once to /a/a/b")

            testCase "dry-run leaves store files and WAL completely untouched even without store.lock"
            <| fun () ->
                withTempDirectory (fun root ->
                    let storeDir = Path.Combine(root, "agent")
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let oldDir = Path.Combine(realRoot, "old")
                    let newDir = Path.Combine(realRoot, "new")
                    Directory.CreateDirectory newDir |> ignore

                    let sid =
                        use store = Store.Open storeDir

                        let session =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "s1"),
                                None,
                                now
                            )
                            |> ok

                        session.id

                    // Remove store.lock (as in a freshly restored store) to verify dry-run creates no lock file.
                    let lockFile = Path.Combine(storeDir, "store.lock")

                    if File.Exists lockFile then
                        File.Delete lockFile

                    let before = snapshotDirectory storeDir
                    let plan = Store.MigrateWorkspace(storeDir, oldDir, newDir, true) |> ok
                    Expect.hasLength plan.sessions 1 "dry run found matching session"
                    let after = snapshotDirectory storeDir
                    Expect.equal after before "dry run left agent/ byte-for-byte identical"
                    Expect.isFalse (File.Exists lockFile) "dry run did not create store.lock"

                    use reopened = Store.Open storeDir

                    Expect.equal
                        (reopened.Session sid).Value.settings.workspace
                        (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite))
                        "session path unchanged after dry run")

            testCase "refuses unfinished tasks and needs_recovery on matching sessions without mutating store"
            <| fun () ->
                withTempDirectory (fun root ->
                    let storeDir = Path.Combine(root, "agent")
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let oldDir = Path.Combine(realRoot, "old")
                    let newDir = Path.Combine(realRoot, "new")
                    Directory.CreateDirectory newDir |> ignore

                    let taskSession, recoverySession =
                        use store = Store.Open storeDir

                        let s1 =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "busy-sel"),
                                None,
                                now
                            )
                            |> ok

                        let call =
                            {
                                id = "call-1"
                                name = "shell"
                                arguments = "{}"
                            }

                        let turn =
                            store.Append(
                                s1.id,
                                MessageBody.Assistant
                                    {
                                        model = "m"
                                        parts = []
                                        calls = [ call ]
                                        reasoning = None
                                        native = None
                                        usage = Usage.zero
                                        stop = StopReason.ToolUse
                                    },
                                now
                            )

                        store.CreateTask(s1.id, call, TaskState.Active ActiveTaskState.Running, turn.message.id)
                        |> ignore

                        let s2 =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(Path.Combine(oldDir, "sub"), WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "dirty-sel"),
                                None,
                                now
                            )
                            |> ok

                        // Appending an assistant turn with a tool call marks needs_recovery = 1 even with no task row.
                        store.Append(
                            s2.id,
                            MessageBody.Assistant
                                {
                                    model = "m"
                                    parts = []
                                    calls =
                                        [
                                            {
                                                id = "call-2"
                                                name = "read"
                                                arguments = "{}"
                                            }
                                        ]
                                    reasoning = None
                                    native = None
                                    usage = Usage.zero
                                    stop = StopReason.ToolUse
                                },
                            now
                        )
                        |> ignore

                        s1.id, s2.id

                    match Store.MigrateWorkspace(storeDir, oldDir, newDir, false) with
                    | Ok _ -> failtest "Expected refusal for unsettled sessions"
                    | Error reason ->
                        Expect.stringContains reason "busy-sel" "reports selector with unfinished task"
                        Expect.stringContains reason "unfinished tasks" "mentions unfinished tasks"
                        Expect.stringContains reason "dirty-sel" "reports selector needing recovery"
                        Expect.stringContains reason "needs recovery" "mentions needs recovery"

                    // Also verify an unfinished task blocks even if needs_recovery were cleared.
                    do
                        let dbPath = Path.Combine(storeDir, "galatea.sqlite")
                        use conn = new SqliteConnection($"Data Source={dbPath};Pooling=False")

                        conn.Open()
                        use cmd = conn.CreateCommand()
                        cmd.CommandText <- "UPDATE sessions SET needs_recovery = 0;"
                        cmd.ExecuteNonQuery() |> ignore

                    match Store.MigrateWorkspace(storeDir, oldDir, newDir, false) with
                    | Ok _ -> failtest "Expected refusal for unfinished task alone"
                    | Error reason ->
                        Expect.stringContains reason "busy-sel" "reports selector with unfinished task alone"
                        Expect.stringContains reason "unfinished tasks" "mentions unfinished tasks"

                    use reopened = Store.Open storeDir

                    Expect.equal
                        (reopened.Session taskSession).Value.settings.workspace
                        (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite))
                        "unfinished task session unchanged"

                    Expect.equal
                        (reopened.Session recoverySession).Value.settings.workspace
                        (Workspace.Dir(Path.Combine(oldDir, "sub"), WorkspaceAccess.ReadWrite))
                        "needs_recovery session unchanged")

            testCase "refuses non-reclaimed managed worktrees under old-dir and destination overlap, allows reclaimed"
            <| fun () ->
                withTempDirectory (fun root ->
                    let storeDir = Path.Combine(root, "agent")
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let oldDir = Path.Combine(realRoot, "repo")
                    let newDir = Path.Combine(realRoot, "repo-new")
                    let otherRepo = Path.Combine(realRoot, "other-repo")
                    let wtRoot = Path.Combine(realRoot, "home-worktrees")
                    let wtOldPath = Path.Combine(wtRoot, "wt-old")
                    let wtOtherPath = Path.Combine(wtRoot, "wt-other")
                    Directory.CreateDirectory newDir |> ignore
                    Directory.CreateDirectory wtOldPath |> ignore
                    Directory.CreateDirectory wtOtherPath |> ignore

                    do
                        use store = Store.Open storeDir

                        store.CreateSession(
                            settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                            SessionLineage.Root(Some "s-repo"),
                            None,
                            now
                        )
                        |> ok
                        |> ignore

                        let wtOld: WorktreeRef =
                            {
                                id = "wt-old"
                                repoRoot = Path.Combine(oldDir, ".git")
                                path = wtOldPath
                                baseCommit = "abc123"
                            }

                        store.RegisterWorktree(wtOld, None, now) |> ok
                        store.ActivateWorktree("wt-old", now) |> ok
                        store.SealWorktree("wt-old", None, now) |> ok

                        let wtOther: WorktreeRef =
                            {
                                id = "wt-other"
                                repoRoot = Path.Combine(otherRepo, ".git")
                                path = wtOtherPath
                                baseCommit = "def456"
                            }

                        store.RegisterWorktree(wtOther, None, now) |> ok
                        store.ActivateWorktree("wt-other", now) |> ok
                        store.SealWorktree("wt-other", None, now) |> ok

                    match Store.MigrateWorkspace(storeDir, oldDir, newDir, false) with
                    | Ok _ -> failtest "Expected refusal for sealed worktree under old-dir"
                    | Error reason ->
                        Expect.stringContains reason "wt-old" "reports blocking worktree ID"
                        Expect.stringContains reason "worktrees" "guides user to worktrees apply/prune"

                    // Reclaim wt-old so repo_root under oldDir is no longer blocking.
                    do
                        use store = Store.Open storeDir
                        store.BeginWorktreeReclaim("wt-old", now) |> ok |> ignore
                        store.MarkWorktreeReclaimed("wt-old", now) |> ok

                    // Destination overlapping wt-other checkout (exact, child, or parent) must refuse.
                    let wtOtherSub = Path.Combine(wtOtherPath, "nested")
                    Directory.CreateDirectory wtOtherSub |> ignore

                    for overlappingTarget in [ wtOtherPath; wtOtherSub; wtRoot ] do
                        match Store.MigrateWorkspace(storeDir, oldDir, overlappingTarget, false) with
                        | Ok _ -> failtestf "Expected overlap refusal for %s" overlappingTarget
                        | Error reason -> Expect.stringContains reason "wt-other" "reports overlapping worktree"

                    // Now migrating to clean newDir succeeds even though wt-old exists in reclaimed state.
                    let migrated = Store.MigrateWorkspace(storeDir, oldDir, newDir, false) |> ok
                    Expect.hasLength migrated.sessions 1 "migration succeeds once old worktrees are reclaimed")

            testCase
                "refuses open Store lock, missing store, legacy store, and beforeCommit failure before SQLite write"
            <| fun () ->
                withTempDirectory (fun root ->
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let oldDir = Path.Combine(realRoot, "old")
                    let newDir = Path.Combine(realRoot, "new")
                    Directory.CreateDirectory newDir |> ignore

                    let missingStore = Path.Combine(root, "absent-agent")

                    Expect.isError
                        (Store.MigrateWorkspace(missingStore, oldDir, newDir, false))
                        "missing store refused"

                    Expect.isFalse (Directory.Exists missingStore) "missing store directory not created"

                    let legacyStore = Path.Combine(root, "legacy-agent")
                    Directory.CreateDirectory legacyStore |> ignore
                    File.WriteAllText(Path.Combine(legacyStore, "agent.sqlite"), "legacy")

                    match Store.MigrateWorkspace(legacyStore, oldDir, newDir, false) with
                    | Ok _ -> failtest "legacy store should be refused"
                    | Error reason -> Expect.stringContains reason "legacy" "legacy store refused cleanly"

                    let storeDir = Path.Combine(root, "agent")

                    let sid =
                        use store = Store.Open storeDir

                        let session =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "s1"),
                                None,
                                now
                            )
                            |> ok

                        // While Store is open (holding shared store.lock), both live and dry-run must refuse.
                        Expect.isError
                            (Store.MigrateWorkspace(storeDir, oldDir, newDir, false))
                            "live migrate refused while store is open"

                        Expect.isError
                            (Store.MigrateWorkspace(storeDir, oldDir, newDir, true))
                            "dry-run migrate refused while store is open"

                        session.id

                    // Failing beforeCommit must abort before SQLite is modified.
                    let aborted: Result<StoreMigrationPlan * unit, string> =
                        Store.MigrateWorkspace(
                            storeDir,
                            oldDir,
                            newDir,
                            false,
                            (fun _ _ -> Error "aborted pre-commit")
                        )

                    Expect.equal aborted (Error "aborted pre-commit") "beforeCommit error propagates"

                    use reopened = Store.Open storeDir

                    Expect.equal
                        (reopened.Session sid).Value.settings.workspace
                        (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite))
                        "SQLite not mutated when beforeCommit fails")

            testCase "no-op when no sessions match leaves store untouched"
            <| fun () ->
                withTempDirectory (fun root ->
                    let storeDir = Path.Combine(root, "agent")
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let otherDir = Path.Combine(realRoot, "other")
                    let oldDir = Path.Combine(realRoot, "old")
                    let newDir = Path.Combine(realRoot, "new")
                    Directory.CreateDirectory newDir |> ignore

                    do
                        use store = Store.Open storeDir

                        store.CreateSession(
                            settingsFor (Workspace.Dir(otherDir, WorkspaceAccess.ReadWrite)),
                            SessionLineage.Root(Some "other"),
                            None,
                            now
                        )
                        |> ok
                        |> ignore

                    let plan = Store.MigrateWorkspace(storeDir, oldDir, newDir, false) |> ok
                    Expect.isEmpty plan.sessions "no sessions matched")

            testCase "dry-run inspects uncheckpointed WAL privately without creating shm or modifying store files"
            <| fun () ->
                withTempDirectory (fun root ->
                    let liveDir = Path.Combine(root, "live-agent")
                    let walDir = Path.Combine(root, "wal-agent")
                    Directory.CreateDirectory walDir |> ignore
                    let realRoot = Galatea.HostPaths.resolveRealPath root |> ok
                    let oldDir = Path.Combine(realRoot, "wal-old")
                    let newDir = Path.Combine(realRoot, "wal-new")
                    Directory.CreateDirectory newDir |> ignore

                    let sid =
                        use store = Store.Open liveDir

                        let session =
                            store.CreateSession(
                                settingsFor (Workspace.Dir(oldDir, WorkspaceAccess.ReadWrite)),
                                SessionLineage.Root(Some "wal-s1"),
                                None,
                                now
                            )
                            |> ok

                        // Copy database + uncheckpointed -wal (without -shm or store.lock) while store is open.
                        File.Copy(Path.Combine(liveDir, "galatea.sqlite"), Path.Combine(walDir, "galatea.sqlite"))
                        let walFile = Path.Combine(liveDir, "galatea.sqlite-wal")
                        Expect.isTrue (File.Exists walFile) "WAL file exists while store is open"
                        File.Copy(walFile, Path.Combine(walDir, "galatea.sqlite-wal"))
                        session.id

                    let before = snapshotDirectory walDir
                    let dryPlan = Store.MigrateWorkspace(walDir, oldDir, newDir, true) |> ok
                    Expect.hasLength dryPlan.sessions 1 "dry-run read session from uncheckpointed WAL"
                    let after = snapshotDirectory walDir
                    Expect.equal after before "dry-run did not create -shm, store.lock, or modify -wal"

                    let outside = Path.Combine(root, "outside-shm")
                    File.WriteAllText(outside, "keep")
                    let shm = Path.Combine(walDir, "galatea.sqlite-shm")
                    File.CreateSymbolicLink(shm, outside) |> ignore

                    match Store.MigrateWorkspace(walDir, oldDir, newDir, false) with
                    | Ok _ -> failtest "live migration accepted a symlinked -shm"
                    | Error reason ->
                        Expect.stringContains reason "regular galatea.sqlite-shm" "rejected -shm explicitly"

                    Expect.equal (File.ReadAllText outside) "keep" "symlink target untouched"
                    Expect.equal (FileInfo(shm).LinkTarget) outside "symlink left in place"

                    Expect.hasLength
                        (Store.MigrateWorkspace(walDir, oldDir, newDir, true) |> ok).sessions
                        1
                        "dry-run ignores -shm"

                    File.Delete shm

                    let livePlan = Store.MigrateWorkspace(walDir, oldDir, newDir, false) |> ok
                    Expect.hasLength livePlan.sessions 1 "live migration updated WAL session"

                    use reopened = Store.Open walDir

                    Expect.equal
                        (reopened.Session sid).Value.settings.workspace
                        (Workspace.Dir(newDir, WorkspaceAccess.ReadWrite))
                        "migrated session persists after WAL replay")
        ]

let tests = testList "StoreMigration" [ unitTests; integrationTests ]
