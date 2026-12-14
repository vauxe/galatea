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
type internal ChildCommand =
    | Cancel
    | Steer of string
    | Board of string

type internal ChildIndex =
    System.Collections.Concurrent.ConcurrentDictionary<struct (SessionId * string), SessionId * WorktreeInfo option>

[<NoEquality; NoComparison>]
type internal ChildIndexCache =
    {
        get: unit -> ChildIndex
        tryCached: unit -> ChildIndex option
    }

module Agents =
    let maxDepth = 2
    let internal memoryTool = "memory"
    let internal askUserTool = "ask_user"
    let internal rootOnly = Set.ofList [ memoryTool; askUserTool ]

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

    let internal childIndex home rootId =
        let gate = Lock()
        let mutable cached: ChildIndex option = None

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

    let private git cwd env args ct =
        task {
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

            let! result =
                Process.runDirect
                    {
                        command = "git"
                        args = flags @ args
                        cwd = cwd
                        env = env
                        stdin = [||]
                        timeoutMs = 30000
                        maxOutputBytes = 262144
                    }
                    ct

            return
                result
                |> Result.bind (fun r ->
                    if r.exitCode <> 0 then
                        let reason = (Encoding.UTF8.GetString r.stderr).Trim()

                        Error(
                            if reason = "" then
                                $"Git exited with code {r.exitCode}."
                            else
                                reason
                        )
                    elif r.truncated then
                        Error "Git output truncated."
                    else
                        Ok((Encoding.UTF8.GetString r.stdout).TrimEnd()))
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
    type private GitStatus =
        {
            revision: int64
            ownerToken: CancellationToken
            work: Task<struct (int64 * Result<string list, string>)>
        }

    // One cache per root, with the host environment fixed at registration.
    // Each waiter can leave independently. Only the root cancels shared Git I/O.
    let internal cachedGitDirtyFiles (tracker: ModifiedTracker) hostEnv =
        let gate = Lock()

        let cache = Collections.Generic.Dictionary<string, GitStatus>()

        let stale now entry =
            entry.ownerToken.IsCancellationRequested
            || (entry.work.IsCompleted
                && (not entry.work.IsCompletedSuccessfully
                    || (let struct (expires, _) = entry.work.Result in expires <= now)))

        fun rootToken cwd (ct: CancellationToken) ->
            task {
                ct.ThrowIfCancellationRequested()

                match directory Environment.CurrentDirectory cwd with
                | Error e -> return Error e
                | Ok path ->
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
                                        let! files = gitDirtyFiles path hostEnv rootToken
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

    let private clean path (owner: WorktreeInfo option) hostEnv ct =
        task {
            let! status =
                git
                    path
                    hostEnv
                    [
                        "status"
                        "--porcelain"
                        "--ignored"
                        "--untracked-files=normal"
                        "--ignore-submodules=none"
                    ]
                    ct

            match status, owner with
            | Ok "", None -> return true
            | Ok "", Some tree when tree.baseCommit <> "" ->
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
                return
                    if Directory.Exists meta.cwd then
                        Ok()
                    else
                        Error "Missing workspace."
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
                    let repo = owner |> Option.map _.baseRepo |> Option.defaultValue path

                    let args =
                        [
                            "worktree"
                            "remove"
                            if force then
                                "--force"
                            "--"
                            path
                        ]

                    let! removed = git repo env args ct

                    return
                        match removed with
                        | Error e -> Error e
                        | Ok _ when Directory.Exists path -> Error "Worktree remains."
                        | Ok _ -> Ok true
        }

    let pruneWorktree home path owner env ct = remove home path owner env false ct

    let internal cleanup home (tree: WorktreeInfo) env force =
        task {
            let! removed = remove home tree.path (Some tree) env force CancellationToken.None
            return Result.map ignore removed
        }

    let createWorktree home repoDir slugName baseRef hostEnv ct =
        task {
            match HostPaths.resolveRealPath home with
            | Error reason -> return Error reason
            | Ok _ when not (validSlug slugName) -> return Error "Invalid agent name."
            | Ok home ->
                let! resolved =
                    git
                        repoDir
                        hostEnv
                        [
                            "rev-parse"
                            "--verify"
                            "--end-of-options"
                            (defaultArg baseRef "HEAD") + "^{commit}"
                        ]
                        ct

                match resolved with
                | Error e -> return Error e
                | Ok commit ->
                    let id = Guid.NewGuid().ToString("N")
                    let root = Path.Combine(home, "worktrees")
                    Config.ensurePrivateDir root
                    let path = Path.Combine(root, id)
                    let branch = $"galatea/{slugName}-{id[..7]}"

                    let tree =
                        {
                            path = path
                            branch = branch
                            baseRepo = repoDir
                            baseCommit = commit
                        }

                    // Only this unpublished GUID can be discarded even if Git left a partial checkout.
                    let rollback () =
                        task {
                            let! removed = cleanup home tree hostEnv true

                            if Result.isError removed && managed home path && Directory.Exists path then
                                Storage.protect (fun () -> Directory.Delete(path, true)) |> ignore

                            let! _ = git repoDir hostEnv [ "worktree"; "prune" ] CancellationToken.None
                            ()
                        }

                    let! added =
                        task {
                            try
                                return! git repoDir hostEnv [ "worktree"; "add"; "-b"; branch; "--"; path; commit ] ct
                            with ex ->
                                do! rollback ()
                                Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
                                return raise ex
                        }

                    if Result.isError added then
                        do! rollback ()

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
                            | TurnBlock.Content _ -> true)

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

type private ChildInput =
    | Direct of string
    | BoardNotice of string

[<NoEquality; NoComparison>]
type internal ChildControl =
    private
        {
            gate: Lock
            steer: Queue<ChildInput>
            cts: CancellationTokenSource
            mutable closed: bool
        }

    // All queue access and admission decisions share gate.
    member child.Accepting = not child.closed && not child.cts.IsCancellationRequested
    member child.Close() = child.closed <- true

    member private child.Read(includeBoard) =
        [
            while child.steer.Count > 0 do
                match child.steer.Dequeue() with
                | Direct text -> yield text
                | BoardNotice text when includeBoard -> yield text
                | BoardNotice _ -> ()
        ]

    member child.Drain mode =
        Sync.withLock child.gate (fun () ->
            if mode = DrainMode.FinishIfEmpty && child.steer.Count = 0 then
                child.Close()

            child.Read true)

    member child.CloseAndDrain() =
        Sync.withLock child.gate (fun () ->
            child.Close()
            // Unconsumed notifications are already durable in the root board.
            child.Read false)

    member child.Push command =
        Sync.withLock child.gate (fun () ->
            if not child.Accepting then
                false
            else
                match command with
                | ChildCommand.Board message -> child.steer.Enqueue(BoardNotice message)
                | ChildCommand.Steer text -> child.steer.Enqueue(Direct("[from user]: " + text))
                | ChildCommand.Cancel ->
                    child.Close()
                    Sync.observeFault (child.cts.CancelAsync())

                true)

[<NoEquality; NoComparison>]
type private ChildRun =
    {
        sessionId: string
        task: Task<Outcome>
        control: ChildControl
        mutable observed: bool
    }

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
        register: SessionMeta -> (ChildCommand -> bool) -> unit,
        unregister: string -> unit,
        ct: CancellationToken,
        ?index: ChildIndexCache
    ) =
    let knownChildren =
        index |> Option.defaultWith (fun () -> Agents.childIndex home parent.id)

    let key name = struct (parent.id, name)
    let pendingNames = Collections.Generic.HashSet<string>()

    let drained =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let activeRuns = ConcurrentDictionary<string, ChildRun>()
    let changes = new SemaphoreSlim(1, 1)
    let lifetime = Lock()
    let mutable users = 0
    let mutable disposing = false
    let completed = ResizeArray<string * ChildRun>()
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
        task {
            match Storage.protect (fun () -> Journal.lockExisting home childId) with
            | Error _ -> return Ok()
            | Ok(_, lease, current) ->
                use _lease = lease

                if current.worktree = Some tree then
                    return! Agents.cleanup home tree hostEnv false
                else
                    return Ok()
        }

    let launch name (meta: SessionMeta) message =
        let cts = CancellationTokenSource.CreateLinkedTokenSource ct

        let child =
            {
                gate = Lock()
                steer = Queue<ChildInput>()
                cts = cts
                closed = false
            }

        child.steer.Enqueue(Direct message)

        let work =
            task {
                try
                    try
                        register meta child.Push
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

                    unregister meta.id
            }

        activeRuns[name] <-
            {
                sessionId = meta.id
                task = work
                control = child
                observed = false
            }

    let prepare (req: SpawnRequest) =
        let template =
            catalog
            |> List.tryFind (fun t -> t.kind = CatalogKind.Agent && Some t.name = req.template)

        if depth >= Agents.maxDepth then
            Error "Maximum depth reached."
        elif not (Agents.valid req.name) then
            Error "Invalid agent name."
        elif req.template.IsSome && template.IsNone then
            Error "Unknown agent template."
        else
            // A missing target still needs review. Check existence when reserving the name.
            Agents.resolveDirectory parent.cwd (defaultArg req.cwd ".")
            |> Result.map (fun cwd ->
                { req with
                    cwd = Some cwd
                    worktree = req.worktree || Option.exists (fun (t: CatalogEntry) -> t.worktree) template
                    readOnly =
                        parent.readOnly
                        || req.readOnly
                        || Option.exists (fun (t: CatalogEntry) -> t.readOnly) template
                        || List.exists (fun (dir, ro) -> ro && HostPaths.within dir cwd) parent.addDirs
                    autonomy = Some(max parent.autonomy (defaultArg req.autonomy parent.autonomy))
                    model =
                        req.model
                        |> Option.orElse (Option.bind (fun (t: CatalogEntry) -> t.model) template)
                        |> Option.orElse (Some parent.model)
                })

    let reserve (index: ChildIndex) (req: SpawnRequest) reviewed =
        if closed || ct.IsCancellationRequested then
            Error "Parent stopped."
        elif index.ContainsKey(key req.name) || pendingNames.Contains req.name then
            Error "Name already in use. Use send."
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
            launch req.name meta req.task
            meta)

    let spawn (req: SpawnRequest) reviewed =
        task {
            match! withChildren "Parent stopped." (fun index -> Task.FromResult(reserve index req reviewed)) with
            | Error reason -> return Error reason
            | Ok(index, req, cwd) ->
                // The async finally reacquires changes even if Git or persistence throws.
                use _reservation =
                    { new IAsyncDisposable with
                        member _.DisposeAsync() = ValueTask(releaseName req.name)
                    }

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

                let! result =
                    serialize (Error "Parent stopped.") (fun () ->
                        if closed || ct.IsCancellationRequested then
                            Task.FromResult(Error "Parent stopped.")
                        else
                            Task.FromResult(Result.bind (registerChild index req) created))

                match result, created with
                | Error _, Ok(Some tree) ->
                    let! _ = Agents.cleanup home tree hostEnv false
                    ()
                | _ -> ()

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
        withChildren "Agent unavailable." (fun index ->
            task {
                let text = "[from parent]: " + message
                let mutable delivered = false

                match activeRuns.TryGetValue name with
                | true, run ->
                    let child = run.control

                    Sync.withLock child.gate (fun () ->
                        if child.Accepting then
                            child.steer.Enqueue(Direct text)
                            delivered <- true)

                    if not delivered then
                        let! _ = run.task

                        if not run.observed then
                            completed.Add(name, run)
                            activeRuns.TryRemove name |> ignore
                | _ -> ()

                if delivered then
                    return Ok()
                elif closed || ct.IsCancellationRequested then
                    return Error "Agent unavailable."
                else
                    match index.TryGetValue(key name) with
                    | false, _ -> return Error "Unknown child."
                    | true, (id, _) ->
                        match Journal.readMeta (Path.Combine(home, "sessions", id)) with
                        | Error e -> return Error e
                        | Ok m when
                            m.id <> id
                            || m.parentId <> Some parent.id
                            || m.childName <> Some name
                            || m.role <> SessionRole.Child
                            ->
                            return Error "Child metadata mismatch."
                        | Ok m ->
                            let! ready = Agents.resume home m hostEnv ct

                            let restricted =
                                List.exists (fun (root, ro) -> ro && HostPaths.within root m.cwd) parent.addDirs

                            return
                                ready
                                |> Result.map (fun () ->
                                    launch
                                        name
                                        { m with
                                            readOnly = m.readOnly || parent.readOnly || restricted
                                            addDirs = parent.addDirs
                                            autonomy = max m.autonomy parent.autonomy
                                        }
                                        text)
            })

    member _.Wait(names: string list option, mode, timeoutMs: int option, ct: CancellationToken) =
        task {
            let! runs =
                serialize Array.empty (fun () ->
                    let selected (name, child: ChildRun) =
                        not child.observed && Option.forall (List.contains name) names

                    [|
                        yield! completed
                        for pair in activeRuns do
                            yield pair.Key, pair.Value
                    |]
                    |> Array.filter selected
                    |> Task.FromResult)

            if runs.Length = 0 then
                return []
            else
                let tasks = runs |> Array.map (fun (_, r) -> r.task)

                let waiting =
                    match mode with
                    | WaitMode.Any -> Task.WhenAny tasks :> Task
                    | WaitMode.All -> Task.WhenAll tasks :> Task

                try
                    do! waiting.WaitAsync(TimeSpan.FromMilliseconds(float (defaultArg timeoutMs -1)), ct)
                with :? TimeoutException ->
                    ()

                return!
                    serialize [] (fun () ->
                        task {
                            let answers = ResizeArray<_>()

                            for name, r in runs do
                                if
                                    not r.observed
                                    && r.task.IsCompleted
                                    && (mode = WaitMode.All || answers.Count = 0)
                                then
                                    let! outcome = r.task
                                    r.observed <- true
                                    answers.Add(name, outcome)
                                    activeRuns.TryRemove(Collections.Generic.KeyValuePair(name, r)) |> ignore

                            completed.RemoveAll(fun (_, r) -> r.observed) |> ignore
                            return List.ofSeq answers
                        })
        }

    member _.Kill(name: string) =
        withChildren "Agent unavailable." (fun index ->
            task {
                match activeRuns.TryGetValue name with
                | true, child ->
                    child.control.Push ChildCommand.Cancel |> ignore
                    let! _ = child.task
                    ()
                | _ -> ()

                match index.TryGetValue(key name) with
                | true, (childId, Some tree) -> return! cleanupChild childId tree
                | true, (_, None) -> return Ok()
                | _ -> return Error "Unknown child."
            })

    member _.Active() =
        [
            for p in activeRuns do
                if not p.Value.task.IsCompleted then
                    p.Key, p.Value.sessionId
        ]

    member _.StopAsync() =
        serialize () (fun () ->
            task {
                closed <- true

                for child in activeRuns.Values do
                    child.control.Push ChildCommand.Cancel |> ignore

                let! _ = activeRuns.Values |> Seq.map _.task |> Task.WhenAll
                activeRuns.Clear()
                completed.Clear()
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
