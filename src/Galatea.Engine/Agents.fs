namespace Galatea.Engine

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<RequireQualifiedAccess>]
type SpawnContext =
    | Fresh
    | Fork

[<RequireQualifiedAccess>]
type WaitMode =
    | Any
    | All

type SpawnRequest =
    {
        name: string
        task: string
        template: string option
        context: SpawnContext
        worktree: bool
        cwd: string option
        model: string option
        readOnly: bool
        autonomy: Autonomy option
    }

open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.RegularExpressions
open Galatea

[<RequireQualifiedAccess>]
type internal SearchCandidates =
    | GitFiles of string list
    | Walk
    | TruncatedWalk

[<RequireQualifiedAccess>]
type internal ChildCommand =
    | Cancel
    | Steer of string

[<RequireQualifiedAccess>]
type internal Delivery =
    | Accepted
    | QueueFull
    | Closed

[<RequireQualifiedAccess>]
type internal NotificationStatus =
    | Delivered
    | QueueFull
    | Offline

[<RequireQualifiedAccess>]
type internal NotificationReceipt =
    | Direct of NotificationStatus
    | Broadcast of delivered: int * queueFull: int

type internal AgentNotice =
    {
        seq: int64
        senderId: SessionId
        path: string
        summary: string
    }

module internal Notifications =
    let capacity = 64
    type Inbox = Dictionary<struct (SessionId * string), AgentNotice>

    // The session gate orders sequence allocation, replacement and inbox detachment.
    let enqueue (inbox: Inbox) notice =
        let key = struct (notice.senderId, notice.path)

        if inbox.Count >= capacity && not (inbox.ContainsKey key) then
            NotificationStatus.QueueFull
        else
            inbox[key] <- notice
            NotificationStatus.Delivered

    let drain (inbox: Inbox) : (InputSource * string * MediaRef list) list =
        let notices = Array.zeroCreate<AgentNotice> inbox.Count
        inbox.Values.CopyTo(notices, 0)
        Array.sortInPlaceBy _.seq notices

        notices
        |> Array.map (fun n -> Notice, $"[notify #{n.seq} from {n.senderId}] {n.path}: {n.summary}", [])
        |> Array.toList

type internal ChildIndex = ConcurrentDictionary<struct (SessionId * string), SessionId * WorktreeInfo option>

[<NoEquality; NoComparison>]
type internal ChildIndexCache =
    {
        get: unit -> ChildIndex
        tryCached: unit -> ChildIndex option
        tryReserve: unit -> bool
        release: unit -> unit
    }

module Agents =
    let maxDepth = 2

    let internal maxActiveChildren = 2048
    // Allow a full generation to resume before its previous outcomes are collected.
    let internal maxUnobservedRuns = 2 * maxActiveChildren
    let internal steerCapacity = 4096
    let internal memoryTool = "memory"
    let internal askUserTool = "ask_user"
    let internal rootOnly = Set.ofList [ memoryTool; askUserTool ]

    let internal findTemplate (catalog: CatalogEntry list) (name: string option) =
        match name with
        | None -> Ok None
        | Some name ->
            match List.tryFind (fun t -> t.kind = CatalogKind.Agent && t.name = name) catalog with
            | None -> Error "Unknown agent template."
            | Some entry -> Ok(Some entry)

    let private validSlug (name: string) =
        not (String.IsNullOrEmpty name)
        && Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9_-]{0,31}\z", RegexOptions.NonBacktracking)

    let internal valid name =
        validSlug name && name <> "all" && name <> "root" && name <> "user"

    // Retain only the two levels owned by this root lease, regardless of directory order.
    let private scanChildren home rootId =
        let sessions =
            Journal.scanSessions home false |> Result.defaultWith (IOException >> raise)

        let parents = HashSet<SessionId>([ rootId ])
        let index = ChildIndex()

        for m in sessions do
            if m.role = SessionRole.Child && m.parentId = Some rootId then
                parents.Add m.id |> ignore

        for m in sessions do
            match m.role, m.parentId, m.childName with
            | SessionRole.Child, Some parent, Some name when parents.Contains parent && valid name ->
                index[struct (parent, name)] <- m.id, m.worktree
            | _ -> ()

        index

    let internal childIndex home rootId initial =
        let gate = Lock()
        let mutable cached: ChildIndex option = initial
        let mutable active = 0

        let get () =
            Sync.withLock gate (fun () ->
                match cached with
                | Some index -> index
                | None ->
                    let index = scanChildren home rootId
                    cached <- Some index
                    index)

        {
            get = get
            tryCached = fun () -> Sync.withLock gate (fun () -> cached)
            tryReserve =
                fun () ->
                    Sync.withLock gate (fun () ->
                        if active >= maxActiveChildren then
                            false
                        else
                            active <- active + 1
                            true)
            release = fun () -> Sync.withLock gate (fun () -> active <- active - 1)
        }

    let internal resolveDirectory cwd path =
        HostPaths.fullPathFrom cwd path |> Result.bind HostPaths.resolveRealPath

    let internal requireDirectory path =
        if Directory.Exists path then
            Ok path
        else
            Error $"Directory not found: {path}"

    let internal directory cwd path =
        resolveDirectory cwd path |> Result.bind requireDirectory

    let private runGit maxOutputBytes admission cwd env args ct =
        let flags =
            [
                "--no-pager"
                "-c"
                "core.hooksPath=/dev/null"
                "-c"
                "core.fsmonitor=false"
                "-c"
                "core.sshCommand=false"
            ]

        Process.runDirectWith
            admission
            {
                command = "git"
                args = flags @ args
                cwd = cwd
                env = env
                stdin = [||]
                timeoutMs = 30000
                maxOutputBytes = maxOutputBytes
            }
            ct

    let private gitWith admission cwd env args ct =
        task {
            let! result = runGit 262144 admission cwd env args ct

            match result with
            | Error reason -> return Error reason
            | Ok r when r.exitCode <> 0 ->
                match (Encoding.UTF8.GetString r.stderr).Trim() with
                | "" -> return Error $"Git exited with code {r.exitCode}."
                | reason -> return Error reason
            | Ok r when r.truncated -> return Error "Git output truncated."
            | Ok r -> return Ok((Encoding.UTF8.GetString r.stdout).TrimEnd())
        }

    let private git = gitWith Spawn.Admission.Immediate

    let internal probeGitWorktree cwd hostEnv ct =
        task {
            let run = git cwd (Map.add "LC_ALL" "C" hostEnv)

            let notRepo (message: string) =
                message.StartsWith("fatal: not a git repository (or any ", StringComparison.Ordinal)

            match! run [ "rev-parse"; "--verify"; "HEAD^{commit}" ] ct with
            | Ok _ -> return true
            | Error reason when notRepo reason ->
                match! run [ "rev-parse"; "--git-dir" ] ct with
                | Error message when notRepo message -> return false
                | Ok _
                | Error _ -> return raise (IOException $"Git probe failed: {reason}")
            | Error reason -> return raise (IOException $"Git probe failed: {reason}")
        }

    let gitDirtyFiles cwd hostEnv ct =
        task {
            let! status = git cwd hostEnv [ "status"; "--porcelain" ] ct

            return
                status
                |> Result.map (fun text ->
                    [
                        for line in text.Split('\n') do
                            if line.Length > 3 then
                                line[3..]
                    ])
        }

    [<Struct; NoEquality; NoComparison>]
    type private GitSnapshot<'a> =
        {
            revision: int64
            ownerToken: CancellationToken
            work: Task<struct (int64 * 'a)>
        }

    // One cache per root, with the host environment fixed at registration.
    // Each waiter can leave independently. Only the root cancels shared Git I/O.
    let private cachedGit (tracker: ModifiedTracker) (load: 'key -> CancellationToken -> Task<'a>) =
        let gate = Lock()

        let cache = Dictionary<'key, GitSnapshot<'a>>()

        let stale now entry =
            entry.ownerToken.IsCancellationRequested
            || (entry.work.IsCompleted
                && (not entry.work.IsCompletedSuccessfully
                    || (let struct (expires, _) = entry.work.Result in expires <= now)))

        fun rootToken path (ct: CancellationToken) ->
            task {
                ct.ThrowIfCancellationRequested()

                let work =
                    Sync.withLock gate (fun () ->
                        let revision = tracker.Revision
                        let now = Environment.TickCount64

                        match cache.TryGetValue path with
                        | true, entry when entry.revision = revision && not (stale now entry) -> entry.work
                        | _ ->
                            for KeyValue(key, entry) in cache do
                                if stale now entry then
                                    cache.Remove key |> ignore

                            let work =
                                task {
                                    do! Task.Yield()
                                    let! files = load path rootToken
                                    return struct (Environment.TickCount64 + 1500L, files)
                                }

                            Sync.observeFault work

                            cache[path] <-
                                {
                                    revision = revision
                                    ownerToken = rootToken
                                    work = work
                                }

                            work)

                let! struct (_, files) = work.WaitAsync ct
                return files
            }

    let internal cachedGitDirtyFiles tracker hostEnv =
        let lookup = cachedGit tracker (fun path -> gitDirtyFiles path hostEnv)

        fun rootToken cwd (ct: CancellationToken) ->
            ct.ThrowIfCancellationRequested()

            match directory Environment.CurrentDirectory cwd with
            | Error e -> Task.FromResult(Error e)
            | Ok path -> lookup rootToken path ct

    let internal cachedGitFiles tracker hostEnv =
        let load root ct =
            task {
                let! listing =
                    runGit
                        (8 * 1024 * 1024)
                        Spawn.Admission.Immediate
                        root
                        hostEnv
                        [ "ls-files"; "--cached"; "--others"; "--exclude-standard"; "-z" ]
                        ct

                match listing with
                | Ok r when r.truncated -> return SearchCandidates.TruncatedWalk
                | Error _ -> return SearchCandidates.Walk
                | Ok r when r.exitCode <> 0 -> return SearchCandidates.Walk
                | Ok r ->
                    let text = Encoding.UTF8.GetString r.stdout

                    if text <> "" && (text[text.Length - 1] <> '\000' || text.Contains '\uFFFD') then
                        return SearchCandidates.Walk
                    else
                        // Workspace tools open paths relative to /. Git can also report nested repositories as directories.
                        let prefix = Path.GetRelativePath("/", root)

                        return
                            SearchCandidates.GitFiles
                                [
                                    for path in text.Split('\000', StringSplitOptions.RemoveEmptyEntries) do
                                        if not (path.EndsWith("/", StringComparison.Ordinal)) then
                                            if prefix = "." then path else Path.Combine(prefix, path)
                                ]
            }

        let ignored struct (root, relative: string) ct =
            task {
                // Without --no-index a tracked descendant (e.g. .keep) masks the directory's ignore rule.
                // Prefix leading ':' so Git evaluates literal directory names instead of pathspec magic.
                let pathspec =
                    if relative.StartsWith(":", StringComparison.Ordinal) then
                        "./" + relative
                    else
                        relative

                let! result =
                    runGit
                        4096
                        Spawn.Admission.Immediate
                        root
                        hostEnv
                        [ "check-ignore"; "-q"; "--no-index"; "--"; pathspec ]
                        ct

                return not (Result.exists (fun r -> r.exitCode = 1) result)
            }

        let lookup = cachedGit tracker load
        let checkIgnore = cachedGit tracker ignored

        fun rootToken (target: string) (ct: CancellationToken) ->
            task {
                ct.ThrowIfCancellationRequested()

                let roots =
                    if Workspace.isDirectory target then
                        Workspace.gitAncestors target
                    else
                        []

                match roots with
                | [] -> return SearchCandidates.Walk
                | root :: _ ->
                    match! lookup rootToken root ct with
                    | SearchCandidates.GitFiles files when target <> root ->
                        let! isIgnored =
                            checkIgnore rootToken (struct (root, Path.GetRelativePath(root, target))) ct

                        if isIgnored then
                            return SearchCandidates.Walk
                        else
                            let prefix = Path.GetRelativePath("/", target) + "/"

                            return
                                files
                                |> List.filter (fun path -> path.StartsWith(prefix, StringComparison.Ordinal))
                                |> SearchCandidates.GitFiles
                    | (SearchCandidates.GitFiles _ | SearchCandidates.TruncatedWalk | SearchCandidates.Walk) as source ->
                        return source
            }

    let private clean path (owner: WorktreeInfo option) hostEnv ct =
        task {
            let args =
                [
                    "status"
                    "--porcelain"
                    "--ignored"
                    "--untracked-files=normal"
                    "--ignore-submodules=none"
                ]

            let! status = git path hostEnv args ct

            match status, owner with
            | Ok "", None -> return true
            | Ok "", Some tree ->
                let! ahead =
                    git path hostEnv [ "rev-list"; "--count"; tree.baseCommit + "..HEAD"; "--" ] ct

                return ahead = Ok "0"
            | Ok _, _
            | Error _, _ -> return false
        }

    let private managed home (path: string) =
        HostPaths.resolveRealPath home
        |> Result.exists (fun root -> Path.GetDirectoryName path = Path.Combine(root, "worktrees"))
        && (Guid.TryParseExact(Path.GetFileName path, "N") |> fst)
        && HostPaths.resolveRealPath path = Ok path

    // Automatic cleanup removes only the checkout. Its branch remains the durable resume point.
    let internal resume home (meta: SessionMeta) env ct =
        task {
            match meta.worktree with
            | Some t when not (managed home t.path) || t.path <> meta.cwd -> return Error "Unmanaged worktree."
            | Some t when not (Directory.Exists t.path) ->
                let! added = git t.baseRepo env [ "worktree"; "add"; "--"; t.path; t.branch ] ct
                return Result.map ignore added
            | Some _
            | None ->
                if Directory.Exists meta.cwd then
                    return Ok()
                else
                    return Error "Missing workspace."
        }

    let private mainWorktree cwd env ct =
        task {
            let! listing = git cwd env [ "worktree"; "list"; "--porcelain"; "-z" ] ct

            return
                listing
                |> Result.bind (fun text ->
                    let first = text.Split('\000', 2)[0]
                    let prefix = "worktree "

                    if first.StartsWith(prefix, StringComparison.Ordinal) then
                        HostPaths.resolveRealPath first[prefix.Length ..]
                        |> Result.bind requireDirectory
                    else
                        Error "Missing main Git worktree.")
        }

    let private remove home path (owner: WorktreeInfo option) env force ct =
        task {
            if
                not (managed home path)
                || Option.exists (fun (tree: WorktreeInfo) -> tree.path <> path) owner
            then
                return Error "Unmanaged worktree."
            elif not (Directory.Exists path) then
                return Ok false
            else
                let! ready =
                    if force then
                        Task.FromResult true
                    else
                        clean path owner env ct

                if not ready then
                    return Ok false
                else
                    let cwd = owner |> Option.map _.baseRepo |> Option.defaultValue path

                    let args =
                        [
                            "worktree"
                            "remove"
                            if force then
                                "--force"
                            "--"
                            path
                        ]

                    let admission =
                        if force then
                            Spawn.Admission.Cleanup
                        else
                            Spawn.Admission.Immediate

                    match! gitWith admission cwd env args ct with
                    | Error e -> return Error e
                    | Ok _ when Directory.Exists path -> return Error "Worktree remains."
                    | Ok _ -> return Ok true
        }

    let internal rollbackWorktree home (tree: WorktreeInfo) env =
        task {
            match! remove home tree.path (Some tree) env true CancellationToken.None with
            | Ok _ -> ()
            | Error reason -> raise (IOException $"Failed to roll back worktree '{tree.path}': {reason}")
        }

    let pruneWorktree home path owner env ct = remove home path owner env false ct

    let internal cleanup home (tree: WorktreeInfo) env =
        task {
            let! removed = pruneWorktree home tree.path (Some tree) env CancellationToken.None
            return Result.map ignore removed
        }

    let internal cleanupChild home hostEnv childId (matches: SessionMeta -> bool) tree =
        task {
            match Storage.protect (fun () -> Journal.lockExisting home childId) with
            | Error _ -> return Ok()
            | Ok(_, lease, current) ->
                use _lease = lease

                if matches current then
                    return! cleanup home tree hostEnv
                else
                    return Ok()
        }

    let createWorktree home repoDir slugName baseRef hostEnv ct =
        task {
            match HostPaths.resolveRealPath home with
            | Error reason -> return Error reason
            | Ok _ when not (validSlug slugName) -> return Error "Invalid agent name."
            | Ok home ->
                match directory Environment.CurrentDirectory repoDir with
                | Error reason -> return Error reason
                | Ok resolved ->
                    let root = Path.Combine(home, "worktrees")
                    let runGit = git resolved hostEnv
                    let revision = defaultArg baseRef "HEAD" + "^{commit}"

                    match! runGit [ "rev-parse"; "--verify"; "--end-of-options"; revision ] ct with
                    | Error e -> return Error e
                    | Ok commit ->
                        // A managed parent can disappear before its child needs to resume.
                        match! mainWorktree resolved hostEnv ct with
                        | Error e when HostPaths.within root resolved -> return Error e
                        | repo ->
                            let baseRepo = Result.defaultValue resolved repo
                            let id = Guid.NewGuid().ToString("N")
                            Config.ensurePrivateDir root
                            let path = Path.Combine(root, id)
                            let branch = $"galatea/{slugName}-{id[..7]}"

                            let tree =
                                {
                                    path = path
                                    branch = branch
                                    baseRepo = baseRepo
                                    baseCommit = commit
                                }

                            // Only this unpublished GUID can be discarded even if Git left a partial checkout.
                            let rollback () =
                                task {
                                    let! removed = remove home tree.path (Some tree) hostEnv true CancellationToken.None

                                    if Result.isError removed && managed home path && Directory.Exists path then
                                        Storage.protect (fun () -> Directory.Delete(path, true)) |> ignore

                                    let! _ =
                                        gitWith
                                            Spawn.Admission.Cleanup
                                            resolved
                                            hostEnv
                                            [ "worktree"; "prune" ]
                                            CancellationToken.None

                                    ()
                                }

                            let mutable success = false

                            use _rollback =
                                Sync.onDisposeAsync (fun () -> if success then Task.CompletedTask else rollback ())

                            let! added = runGit [ "worktree"; "add"; "-b"; branch; "--"; path; commit ] ct
                            success <- Result.isOk added
                            return Result.map (fun _ -> tree) added
        }

    // Preserve sequence numbers (including compaction cutoffs) and keep each retained call adjacent to its results.
    let private neutralize (entries: Entry list) =
        let copy = List.toArray entries

        for i in 0 .. copy.Length - 1 do
            match copy[i].event with
            | Event.ModelTurn(TurnContent.ToolCalls blocks, usage) ->
                let calls =
                    blocks
                    |> List.choose (function
                        | TurnBlock.Call c -> Some c
                        | TurnBlock.Content _ -> None)

                let hidden =
                    calls
                    |> List.filter (fun c -> rootOnly.Contains c.name)
                    |> List.map _.id
                    |> Set.ofList

                if not hidden.IsEmpty then
                    let kept =
                        blocks
                        |> List.filter (function
                            | TurnBlock.Call c -> not (hidden.Contains c.id)
                            | TurnBlock.Content(ContentBlock.Text _) -> true
                            | TurnBlock.Content(ContentBlock.Opaque _) -> false)

                    let results =
                        [
                            for e in copy[i + 1 .. i + calls.Length] do
                                match e.event with
                                | Event.ToolResult r when not (hidden.Contains r.callId) -> yield e.event
                                | Event.ToolResult _
                                | Event.Input _
                                | Event.ModelTurn _
                                | Event.Compaction _
                                | Event.Rewind _ -> ()
                        ]

                    let events =
                        [
                            for _ in hidden do
                                Event.Input(Notice, "[Root-only tool omitted]", [])
                            if results.IsEmpty then
                                Event.ModelTurn(
                                    TurnContent.FinalText [ ContentBlock.Text "[Root-only actions completed]" ],
                                    usage
                                )
                            else
                                Event.ModelTurn(TurnContent.ToolCalls kept, usage)
                            yield! results
                        ]

                    events
                    |> List.iteri (fun j event -> copy[i + j] <- { copy[i + j] with event = event })
            | Event.ModelTurn _
            | Event.Input _
            | Event.ToolResult _
            | Event.Compaction _
            | Event.Rewind _ -> ()

        Array.toList copy

    let internal persist home (parent: SessionMeta) context (meta: SessionMeta) =
        let fresh () =
            SessionWriter.Create(home, meta)
            |> Result.map (fun writer -> (writer :> IDisposable).Dispose())

        match context with
        | SpawnContext.Fresh -> fresh ()
        | SpawnContext.Fork ->
            Journal.readEntries (Path.Combine(home, "sessions", parent.id))
            |> Result.bind (fun entries ->
                match History.settledCutpoints entries |> List.tryLast with
                | None -> fresh ()
                | Some cut -> Journal.forkWith neutralize home parent.id cut meta |> Result.map ignore)

[<NoEquality; NoComparison>]
type internal ChildControl =
    private
        {
            gate: Lock
            steer: Queue<string>
            cts: CancellationTokenSource
            mutable closed: bool
        }

    // All queue access and admission decisions share gate.
    member child.Accepting = not child.closed && not child.cts.IsCancellationRequested
    member child.Online = Sync.withLock child.gate (fun () -> child.Accepting)
    member child.Close() = child.closed <- true

    member private child.Read() =
        [
            while child.steer.Count > 0 do
                yield child.steer.Dequeue()
        ]

    member child.Drain mode =
        Sync.withLock child.gate (fun () ->
            if mode = DrainMode.FinishIfEmpty && child.steer.Count = 0 then
                child.Close()

            child.Read())

    member child.CloseAndDrain() =
        Sync.withLock child.gate (fun () ->
            child.Close()
            child.Read())

    member child.Send input =
        Sync.withLock child.gate (fun () ->
            if not child.Accepting then
                Delivery.Closed
            elif child.steer.Count >= Agents.steerCapacity then
                Delivery.QueueFull
            else
                child.steer.Enqueue input
                Delivery.Accepted)

    member child.Push command =
        match command with
        | ChildCommand.Steer text -> child.Send("[from user]: " + text)
        | ChildCommand.Cancel ->
            Sync.withLock child.gate (fun () ->
                if child.Accepting then
                    child.Close()
                    Sync.observeFault (child.cts.CancelAsync())
                    Delivery.Accepted
                else
                    Delivery.Closed)

[<NoEquality; NoComparison>]
type private ChildRun =
    {
        name: string
        sessionId: string
        completion: TaskCompletionSource<Outcome>
        control: ChildControl
    }

    member run.Task = run.completion.Task

[<Sealed; NoEquality; NoComparison>]
type AgentTree
    internal
    (
        home: string,
        hostEnv,
        parent: SessionMeta,
        depth: int,
        catalog: CatalogEntry list,
        run: SessionMeta -> ChildControl -> CancellationToken -> Task<Outcome>,
        register: SessionMeta -> ChildControl -> unit,
        unregister: string -> unit,
        ct: CancellationToken,
        ?index: ChildIndexCache
    ) =
    let knownChildren =
        index |> Option.defaultWith (fun () -> Agents.childIndex home parent.id None)

    let key name = struct (parent.id, name)
    let pendingNames = HashSet<string>()

    let drained =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    // Completion must not acquire changes: Send, Kill and Stop join children while holding it.
    // A node moves from activeRuns to completed and is detached exactly once by any form of Wait.
    let runsGate = Lock()
    let activeRuns = Dictionary<string, LinkedListNode<ChildRun>>()
    let completed = LinkedList<ChildRun>()
    let waiters = LinkedList<TaskCompletionSource>()

    let running name =
        Sync.withLock runsGate (fun () ->
            match activeRuns.TryGetValue name with
            | true, node -> Some node.Value
            | false, _ -> None)

    // Admission holds changes. Include checkouts that have reserved a name but have yet to launch.
    let full () =
        Sync.withLock runsGate (fun () ->
            pendingNames.Count + activeRuns.Count + completed.Count
            >= Agents.maxUnobservedRuns)

    let observe (node: LinkedListNode<ChildRun>) =
        completed.Remove node
        let child = node.Value
        child.name, child.Task.GetAwaiter().GetResult()

    let wake (node: LinkedListNode<TaskCompletionSource>) =
        waiters.Remove node
        node.Value.SetResult()

    // Wake one consumer per result. Once no producer remains, all sleepers can finish.
    let signal () =
        if activeRuns.Count = 0 then
            while waiters.Count > 0 do
                wake (nonNull waiters.First)
        elif waiters.Count > 0 then
            wake (nonNull waiters.First)

    let waitAny timeout (token: CancellationToken) =
        task {
            let started = Environment.TickCount64
            let mutable waiting = true
            let mutable answers = []

            while waiting do
                let waiter =
                    Sync.withLock runsGate (fun () ->
                        match completed.First with
                        | null when activeRuns.Count = 0 -> None
                        | null ->
                            // Excess callers share the last signal instead of growing the queue.
                            if waiters.Count >= Agents.maxActiveChildren then
                                Some(nonNull waiters.Last)
                            else
                                Some(
                                    waiters.AddLast(
                                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                                    )
                                )
                        | node ->
                            answers <- [ observe node ]
                            None)

                match waiter with
                | None -> waiting <- false
                | Some node ->
                    // A filtered waiter may claim the result first. Preserve the deadline on retry.
                    let remaining =
                        if timeout = Timeout.Infinite then
                            timeout
                        else
                            int (max 0L (int64 timeout - (Environment.TickCount64 - started)))

                    let mutable notified = false

                    try
                        try
                            do! node.Value.Task.WaitAsync(TimeSpan.FromMilliseconds(float remaining), token)
                            notified <- true
                        with :? TimeoutException ->
                            waiting <- false
                    finally
                        if not notified then
                            Sync.withLock runsGate (fun () ->
                                if not (isNull node.List) then
                                    wake node
                                elif completed.Count > 0 then
                                    // Cancellation won a race with notification. Pass the result on.
                                    signal ())

            return answers
        }

    let changes = new SemaphoreSlim(1, 1)
    let lifetime = Lock()
    let mutable users = 0
    let mutable disposing = false
    let mutable closed = false

    let serialize stopped f =
        task {
            let admitted =
                Sync.withLock lifetime (fun () ->
                    if drained.Task.IsCompleted then
                        false
                    else
                        users <- users + 1
                        true)

            if not admitted then
                return stopped
            else
                try
                    do! changes.WaitAsync()

                    try
                        return! f ()
                    finally
                        changes.Release() |> ignore
                finally
                    Sync.withLock lifetime (fun () ->
                        users <- users - 1
                        // No caller can be mutating pendingNames, waiting on or releasing changes.
                        if users = 0 && disposing && closed && pendingNames.Count = 0 then
                            changes.Dispose()
                            drained.SetResult())
        }

    // Cold metadata I/O must never hold the per-turn changes semaphore.
    let withChildren stopped f =
        task {
            let index = knownChildren.get ()
            return! serialize (Error stopped) (fun () -> f index)
        }

    let cleanupChild childId tree =
        Agents.cleanupChild home hostEnv childId (fun m -> m.worktree = Some tree) tree

    // The root index is shared by every depth. Reserve before checkout or resume,
    // and transfer the reservation to the launched task only on success.
    let withSlot start =
        task {
            if not (knownChildren.tryReserve ()) then
                return Error "Active child limit reached."
            else
                let mutable launched = false

                try
                    let! result = start ()
                    launched <- Result.isOk result
                    return result
                finally
                    if not launched then
                        knownChildren.release ()
        }

    let launch name (meta: SessionMeta) message =
        let cts = CancellationTokenSource.CreateLinkedTokenSource ct

        let child =
            {
                gate = Lock()
                steer = Queue<string>()
                cts = cts
                closed = false
            }

        child.steer.Enqueue message

        let node =
            LinkedListNode<ChildRun>(
                {
                    name = name
                    sessionId = meta.id
                    completion = TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously)
                    control = child
                }
            )

        Sync.withLock runsGate (fun () -> activeRuns.Add(name, node))

        let work =
            task {
                try
                    try
                        register meta child
                        do! Task.Yield()
                        return! run meta child cts.Token
                    with
                    | :? OperationCanceledException when cts.IsCancellationRequested -> return Outcome.Cancelled
                    // boundary: isolate child failures from the parent and return them through wait.
                    | ex -> return Outcome.Failed ex.Message
                finally
                    Sync.withLock child.gate (fun () ->
                        child.Close()
                        cts.Dispose())

                    try
                        unregister meta.id
                    finally
                        knownChildren.release ()
            }

        work.ContinueWith(
            (fun (finished: Task<Outcome>) ->
                Sync.withLock runsGate (fun () ->
                    activeRuns.Remove name |> ignore
                    completed.AddLast node
                    node.Value.completion.SetFromTask finished
                    signal ())),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        )
        |> Sync.observeFault

    let readOnlyDirectory cwd =
        List.exists (fun (root, ro) -> ro && HostPaths.within root cwd) parent.addDirs

    let prepare (req: SpawnRequest) =
        if depth >= Agents.maxDepth then
            Error "Maximum depth reached."
        elif not (Agents.valid req.name) then
            Error "Invalid agent name."
        else
            Agents.findTemplate catalog req.template
            |> Result.bind (fun template ->
                // A missing target still needs review. Check existence when reserving the name.
                Agents.resolveDirectory parent.cwd (defaultArg req.cwd ".")
                |> Result.map (fun cwd ->
                    { req with
                        cwd = Some cwd
                        worktree = req.worktree || (template |> Option.exists _.worktree)
                        readOnly =
                            parent.readOnly
                            || req.readOnly
                            || (template |> Option.exists _.readOnly)
                            || readOnlyDirectory cwd
                        autonomy = Some(Autonomy.restrict parent.autonomy (defaultArg req.autonomy parent.autonomy))
                        model =
                            req.model
                            |> Option.orElse (template |> Option.bind _.model)
                            |> Option.orElse (Some parent.model)
                    }))

    let stopped () = closed || ct.IsCancellationRequested

    let reserve (index: ChildIndex) (req: SpawnRequest) reviewed =
        if stopped () then
            Error "Parent stopped."
        elif index.ContainsKey(key req.name) || pendingNames.Contains req.name then
            Error "Name already in use. Use send."
        elif full () then
            Error "Child result queue full. Use wait."
        else
            prepare req
            |> Result.bind (fun effective ->
                if Option.exists ((<>) effective) reviewed then
                    Error "Spawn constraints changed during review."
                else
                    Agents.requireDirectory effective.cwd.Value
                    |> Result.map (fun cwd ->
                        pendingNames.Add req.name |> ignore
                        index, effective, cwd))

    let releaseName name =
        serialize () (fun () ->
            pendingNames.Remove name |> ignore
            Task.FromResult())

    let registerChild (index: ChildIndex) (req: SpawnRequest) (tree: WorktreeInfo option) =
        let now = DateTimeOffset.UtcNow

        let meta =
            { parent with
                id = Guid.NewGuid().ToString("N")
                role = SessionRole.Child
                parentId = Some parent.id
                childName = Some req.name
                title = req.name
                template = req.template
                worktree = tree
                cwd = tree |> Option.map _.path |> Option.defaultValue req.cwd.Value
                readOnly = req.readOnly
                autonomy = req.autonomy.Value
                model = req.model.Value
                createdAt = now
                updatedAt = now
            }

        Agents.persist home parent req.context meta
        |> Result.map (fun () ->
            index[key req.name] <- meta.id, tree
            // Transfer the pending reservation to activeRuns in the same serialized operation.
            pendingNames.Remove req.name |> ignore
            launch req.name meta req.task
            meta)

    let createChild index (req: SpawnRequest) cwd =
        task {
            let! created =
                task {
                    if req.worktree then
                        try
                            let! result = Agents.createWorktree home cwd req.name None hostEnv ct
                            return Result.map Some result
                        with :? OperationCanceledException when ct.IsCancellationRequested ->
                            return Error "Parent stopped."
                    else
                        return Ok None
                }

            match created with
            | Error reason -> return Error reason
            | Ok tree ->
                let mutable published = false

                use _rollback =
                    Sync.onDisposeAsync (fun () ->
                        match tree with
                        | Some t when not published -> Agents.rollbackWorktree home t hostEnv
                        | Some _
                        | None -> Task.CompletedTask)

                return!
                    serialize (Error "Parent stopped.") (fun () ->
                        if stopped () then
                            Task.FromResult(Error "Parent stopped.")
                        else
                            let result = registerChild index req tree
                            published <- Result.isOk result
                            Task.FromResult result)
        }

    let spawn (req: SpawnRequest) reviewed =
        task {
            match! withChildren "Parent stopped." (fun index -> Task.FromResult(reserve index req reviewed)) with
            | Error reason -> return Error reason
            | Ok(index, req, cwd) ->
                let mutable published = false

                use _reservation =
                    Sync.onDisposeAsync (fun () ->
                        if published then
                            Task.CompletedTask
                        else
                            releaseName req.name)

                let! result = withSlot (fun () -> createChild index req cwd)
                published <- Result.isOk result
                return result
        }

    new(home, hostEnv, parent, depth, catalog, run, ct) =
        let runChild m (child: ChildControl) = run m child.Drain
        new AgentTree(home, hostEnv, parent, depth, catalog, runChild, (fun _ _ -> ()), ignore, ct)

    member internal _.PrepareSpawn req = prepare req

    member internal _.SpawnPrepared(requestedCwd, effective: SpawnRequest) =
        spawn
            { effective with
                cwd = Some requestedCwd
            }
            (Some effective)

    member _.Spawn req = spawn req None

    member _.Send(name: string, message: string) =
        let text = "[from parent]: " + message

        let lookup (index: ChildIndex) =
            if stopped () then
                Error "Agent unavailable."
            else
                match index.TryGetValue(key name) with
                | false, _ -> Error "Unknown child."
                | true, (id, _) ->
                    Journal.readMeta (Path.Combine(home, "sessions", id))
                    |> Result.bind (fun m ->
                        if
                            m.id = id
                            && m.parentId = Some parent.id
                            && m.childName = Some name
                            && m.role = SessionRole.Child
                        then
                            Ok m
                        else
                            Error "Child metadata mismatch.")

        withChildren "Agent unavailable." (fun index ->
            task {
                let current = running name

                let delivery =
                    match current with
                    | Some run -> run.control.Send text
                    | None -> Delivery.Closed

                match delivery with
                | Delivery.Accepted -> return Ok()
                | Delivery.QueueFull -> return Error "Child steering queue full."
                | Delivery.Closed ->
                    match current with
                    | Some run ->
                        let! _ = run.Task
                        ()
                    | None -> ()

                    match lookup index with
                    | Error e -> return Error e
                    | Ok _ when full () -> return Error "Child result queue full. Use wait."
                    | Ok m ->
                        return!
                            withSlot (fun () ->
                                task {
                                    let! ready = Agents.resume home m hostEnv ct
                                    let restricted = readOnlyDirectory m.cwd

                                    let effective =
                                        { m with
                                            readOnly = m.readOnly || parent.readOnly || restricted
                                            addDirs = parent.addDirs
                                            autonomy = Autonomy.restrict parent.autonomy m.autonomy
                                        }

                                    return ready |> Result.map (fun () -> launch name effective text)
                                })
            })

    member _.Wait(names: string list option, mode, timeoutMs: int option, ct: CancellationToken) =
        let timeout = defaultArg timeoutMs Timeout.Infinite

        match names, mode with
        | None, WaitMode.Any -> waitAny timeout ct
        | Some _, WaitMode.Any
        | _, WaitMode.All ->
            task {
                let! runs =
                    serialize Array.empty (fun () ->
                        Sync.withLock runsGate (fun () ->
                            let selected (node: LinkedListNode<ChildRun>) =
                                Option.forall (List.contains node.Value.name) names

                            [|
                                let mutable next = completed.First

                                while not (isNull next) do
                                    let node = nonNull next

                                    if selected node then
                                        yield node

                                    next <- node.Next

                                for node in activeRuns.Values do
                                    if selected node then
                                        yield node
                            |])
                        |> Task.FromResult)

                if runs.Length = 0 then
                    return []
                else
                    let tasks = Array.map (fun (node: LinkedListNode<ChildRun>) -> node.Value.Task) runs

                    let waiting =
                        match mode with
                        | WaitMode.Any -> Task.WhenAny tasks :> Task
                        | WaitMode.All -> Task.WhenAll tasks :> Task

                    try
                        do! waiting.WaitAsync(TimeSpan.FromMilliseconds(float timeout), ct)
                    with :? TimeoutException ->
                        ()

                    return
                        Sync.withLock runsGate (fun () ->
                            let answers = ResizeArray<_>()

                            for node in runs do
                                if (mode = WaitMode.All || answers.Count = 0) && not (isNull node.List) then
                                    answers.Add(observe node)

                            List.ofSeq answers)
            }

    member _.Kill(name: string) =
        withChildren "Agent unavailable." (fun index ->
            task {
                match running name with
                | Some child ->
                    child.control.Push ChildCommand.Cancel |> ignore
                    let! _ = child.Task
                    ()
                | None -> ()

                match index.TryGetValue(key name) with
                | true, (childId, Some tree) -> return! cleanupChild childId tree
                | true, (_, None) -> return Ok()
                | false, _ -> return Error "Unknown child."
            })

    member _.Active() =
        Sync.withLock runsGate (fun () -> [ for node in activeRuns.Values -> node.Value.name, node.Value.sessionId ])

    member _.StopAsync() =
        serialize () (fun () ->
            task {
                closed <- true

                let children =
                    Sync.withLock runsGate (fun () -> [| for node in activeRuns.Values -> node.Value |])

                for child in children do
                    child.control.Push ChildCommand.Cancel |> ignore

                try
                    let! _ = children |> Array.map _.Task |> Task.WhenAll
                    ()
                finally
                    Sync.withLock runsGate (fun () ->
                        completed.Clear()
                        signal ())
            })

    // A turn owns the controls. Session cleanup owns idle worktrees.
    member internal this.StopAndDisposeControlsAsync() =
        task {
            Sync.withLock lifetime (fun () -> disposing <- true)
            do! this.StopAsync()
            do! drained.Task
        }

    interface IAsyncDisposable with
        member this.DisposeAsync() =
            ValueTask(
                task {
                    do! this.StopAndDisposeControlsAsync()

                    match knownChildren.tryCached () with
                    | None -> ()
                    | Some index ->
                        for KeyValue(struct (owner, _), (childId, tree)) in index do
                            if owner = parent.id then
                                for t in Option.toList tree do
                                    let! _ = cleanupChild childId t
                                    ()
                }
            )
