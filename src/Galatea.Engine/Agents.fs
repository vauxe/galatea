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
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Threading.Channels
open Galatea

[<RequireQualifiedAccess>]
type internal ChildCommand =
    | Cancel
    | Steer of string
    | Board of string

module Agents =
    let maxDepth = 2

    let private validSlug (name: string) =
        not (String.IsNullOrEmpty name)
        && Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9_-]{0,31}\z", RegexOptions.NonBacktracking)

    let internal valid name =
        validSlug name && name <> "all" && name <> "root" && name <> "user"

    let internal directory cwd path =
        HostPaths.fullPathFrom cwd path
        |> Result.bind HostPaths.resolveRealPath
        |> Result.bind (fun path ->
            if Directory.Exists path then
                Ok path
            else
                Error $"Directory not found: {path}")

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
                        Error(Encoding.UTF8.GetString r.stderr)
                    elif r.truncated then
                        Error "Git output truncated."
                    else
                        Ok((Encoding.UTF8.GetString r.stdout).TrimEnd()))
        }

    let gitDirtyFiles cwd hostEnv ct =
        task {
            let! status = git cwd hostEnv [ "status"; "--porcelain" ] ct

            return
                [
                    for line in (Result.defaultValue "" status).Split('\n') do
                        if line.Length > 3 then
                            line[3..]
                ]
        }

    [<Struct; NoEquality; NoComparison>]
    type private GitStatus =
        {
            revision: int64
            ownerToken: CancellationToken
            work: Task<struct (int64 * string list)>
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
                | Error _ -> return []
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

    let isWorktreeClean (tree: WorktreeInfo) hostEnv ct =
        task {
            let! status = git tree.path hostEnv [ "status"; "--porcelain" ] ct

            if status <> Ok "" || tree.baseCommit = "" then
                return false
            else
                let! ahead =
                    git tree.path hostEnv [ "rev-list"; "--count"; tree.baseCommit + "..HEAD"; "--" ] ct

                return ahead = Ok "0"
        }

    let removeWorktree (tree: WorktreeInfo) hostEnv ct =
        task {
            let! removed =
                git tree.baseRepo hostEnv [ "worktree"; "remove"; "--force"; "--"; tree.path ] ct

            let! pruned = git tree.baseRepo hostEnv [ "worktree"; "prune" ] ct

            return
                if Directory.Exists tree.path then
                    Error(
                        match removed with
                        | Error e -> e
                        | Ok _ -> "Worktree remains."
                    )
                else
                    Result.map ignore pruned
        }

    let private managed home (tree: WorktreeInfo) =
        HostPaths.resolveRealPath home
        |> Result.exists (fun root -> Path.GetDirectoryName tree.path = Path.Combine(root, "worktrees"))
        && (Guid.TryParseExact(Path.GetFileName tree.path, "N") |> fst)
        && HostPaths.resolveRealPath tree.path = Ok tree.path

    // Automatic cleanup removes only the checkout. Its branch remains the durable resume point.
    let internal resume home (meta: SessionMeta) env ct =
        task {
            match meta.worktree with
            | Some t when not (managed home t) || t.path <> meta.cwd -> return Error "Unmanaged worktree."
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

    let internal cleanup home (tree: WorktreeInfo) env force =
        task {
            if not (managed home tree) then
                return Error "Unmanaged worktree."
            elif not (Directory.Exists tree.path) then
                return Ok()
            else
                let! remove =
                    if force then
                        Task.FromResult true
                    else
                        isWorktreeClean tree env CancellationToken.None

                if remove then
                    return! removeWorktree tree env CancellationToken.None
                else
                    return Ok()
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

                    // Git may have published the checkout before cancellation wins the wait.
                    try
                        let! added =
                            git repoDir hostEnv [ "worktree"; "add"; "-b"; branch; "--"; path; commit ] ct

                        if Result.isError added then
                            let! _ = cleanup home tree hostEnv true
                            ()

                        return Result.map (fun _ -> tree) added
                    with :? OperationCanceledException as ex ->
                        let! _ = cleanup home tree hostEnv true
                        Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
                        return Error "Cancelled."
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
                    |> List.filter (fun c -> c.name = "memory" || c.name = "ask_user")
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
            SessionWriter.Open(home, meta.id)
            |> Result.bind (fun writer ->
                use writer = writer
                Storage.protect (fun () -> writer.WriteMeta meta))

        match context with
        | SpawnContext.Fresh -> fresh ()
        | SpawnContext.Fork ->
            Journal.readEntries (Path.Combine(home, "sessions", parent.id))
            |> Result.bind (fun entries ->
                match History.settledCutpoints entries |> List.tryLast with
                | None -> fresh ()
                | Some cut -> Journal.forkWith neutralize home parent.id cut meta |> Result.map ignore)

[<NoEquality; NoComparison>]
type private ChildControl =
    {
        gate: Lock
        steer: Channel<string>
        cts: CancellationTokenSource
        mutable closed: bool
    }

    // Called under gate. A completed channel may still hold an entire unread buffer.
    member child.Close() =
        child.closed <- true
        child.steer.Writer.TryComplete() |> ignore

    // Bind to this run and serialize delivery with the final peek and close.
    member child.Push command =
        Sync.withLock child.gate (fun () ->
            if child.closed || child.cts.IsCancellationRequested then
                false
            else
                match command with
                | ChildCommand.Board message -> child.steer.Writer.TryWrite message
                | ChildCommand.Steer text -> child.steer.Writer.TryWrite("[from user]: " + text)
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
        run: SessionMeta -> (unit -> string list) -> CancellationToken -> Task<Outcome>,
        register: SessionMeta -> (ChildCommand -> bool) -> unit,
        unregister: string -> unit,
        ct: CancellationToken
    ) =
    // Most children never delegate. Avoid a full session listing for each leaf.
    let knownChildren =
        lazy
            (Journal.listSessions home false
             |> Result.defaultWith (IOException >> raise)
             |> List.choose (fun m ->
                 if
                     m.parentId = Some parent.id
                     && m.role = SessionRole.Child
                     && Option.exists Agents.valid m.childName
                 then
                     m.childName |> Option.map (fun name -> name, (m.id, m.worktree))
                 else
                     None)
             |> dict
             |> Collections.Generic.Dictionary)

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

    let launch name (meta: SessionMeta) message =
        let steer = Channel.CreateUnbounded<string>()
        let cts = CancellationTokenSource.CreateLinkedTokenSource ct

        let child =
            {
                gate = Lock()
                steer = steer
                cts = cts
                closed = false
            }

        steer.Writer.TryWrite message |> ignore

        let drain () =
            Sync.withLock child.gate (fun () ->
                let mutable value = ""

                [
                    while steer.Reader.TryRead(&value) do
                        yield value
                ])

        let work =
            task {
                try
                    try
                        register meta child.Push
                        do! Task.Yield()
                        let mutable result = Outcome.Cancelled
                        let mutable again = true

                        while again do
                            let mutable initial = drain ()

                            let inputs () =
                                let pending = initial
                                initial <- []
                                if pending.IsEmpty then drain () else pending

                            let! response = run meta inputs cts.Token
                            result <- response

                            again <-
                                Sync.withLock child.gate (fun () ->
                                    if
                                        response.IsFinished
                                        && not cts.IsCancellationRequested
                                        && (steer.Reader.TryPeek() |> fst)
                                    then
                                        true
                                    else
                                        child.Close()
                                        false)

                        return result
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

    let reserve (req: SpawnRequest) =
        let template =
            catalog
            |> List.tryFind (fun t -> t.kind = CatalogKind.Agent && Some t.name = req.template)

        if closed || ct.IsCancellationRequested then
            Error "Parent stopped."
        elif depth >= Agents.maxDepth then
            Error "Maximum depth reached."
        elif not (Agents.valid req.name) then
            Error "Invalid agent name."
        elif knownChildren.Value.ContainsKey req.name || pendingNames.Contains req.name then
            Error "Name already in use. Use send."
        elif req.template.IsSome && template.IsNone then
            Error "Unknown agent template."
        else
            Agents.directory parent.cwd (defaultArg req.cwd ".")
            |> Result.map (fun cwd ->
                pendingNames.Add req.name |> ignore
                cwd, template)

    let releaseName name =
        serialize () (fun () ->
            pendingNames.Remove name |> ignore
            Task.FromResult())

    let registerChild (req: SpawnRequest) cwd template (tree: WorktreeInfo option) =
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
                cwd = tree |> Option.map _.path |> Option.defaultValue cwd
                readOnly =
                    parent.readOnly
                    || req.readOnly
                    || Option.exists (fun (t: CatalogEntry) -> t.readOnly) template
                    || List.exists (fun (dir, ro) -> ro && HostPaths.within dir cwd) parent.addDirs
                autonomy = max parent.autonomy (defaultArg req.autonomy parent.autonomy)
                model =
                    req.model
                    |> Option.orElse (Option.bind (fun (t: CatalogEntry) -> t.model) template)
                    |> Option.defaultValue parent.model
                createdAt = now
                updatedAt = now
            }

        Agents.persist home parent req.context meta
        |> Result.map (fun () ->
            knownChildren.Value[req.name] <- meta.id, tree
            launch req.name meta req.task
            meta)

    new(home, hostEnv, parent, depth, catalog, run, ct) =
        new AgentTree(home, hostEnv, parent, depth, catalog, run, (fun _ _ -> ()), ignore, ct)

    member _.Spawn(req: SpawnRequest) =
        task {
            match! serialize (Error "Parent stopped.") (fun () -> Task.FromResult(reserve req)) with
            | Error reason -> return Error reason
            | Ok(cwd, template) ->
                // The async finally reacquires changes even if Git or persistence throws.
                use _reservation =
                    { new IAsyncDisposable with
                        member _.DisposeAsync() = ValueTask(releaseName req.name)
                    }

                let! created =
                    task {
                        if req.worktree || Option.exists (fun (t: CatalogEntry) -> t.worktree) template then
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
                            Task.FromResult(Result.bind (registerChild req cwd template) created))

                match result, created with
                | Error _, Ok(Some tree) ->
                    let! _ = Agents.cleanup home tree hostEnv true
                    ()
                | _ -> ()

                return result
        }

    member _.Send(name: string, message: string) =
        serialize (Error "Agent unavailable.") (fun () ->
            task {
                let text = "[from parent]: " + message
                let mutable delivered = false

                match activeRuns.TryGetValue name with
                | true, run ->
                    let child = run.control
                    delivered <- Sync.withLock child.gate (fun () -> child.steer.Writer.TryWrite text)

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
                    match knownChildren.Value.TryGetValue name with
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

    member _.Kill(name: string, cleanupWorktree: bool) =
        serialize (Error "Agent unavailable.") (fun () ->
            task {
                match activeRuns.TryGetValue name with
                | true, child ->
                    child.control.Push ChildCommand.Cancel |> ignore
                    let! _ = child.task
                    ()
                | _ -> ()

                match knownChildren.Value.TryGetValue name with
                | true, (_, Some tree) -> return! Agents.cleanup home tree hostEnv cleanupWorktree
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

                    for _, tree in knownChildren.Value.Values do
                        for t in Option.toList tree do
                            let! _ = Agents.cleanup home t hostEnv false
                            ()
                }
            )
