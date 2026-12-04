namespace Galatea.Agent

open System
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type ProviderErrorKind =
    | RateLimit
    | Unavailable
    | ContextLimit
    | Authentication
    | InvalidRequest
    | Other

type ProviderError =
    {
        kind: ProviderErrorKind
        message: string
        /// Whether generation may have started; only requests that did not start are retried.
        started: bool
        retryAfter: TimeSpan option
    }

type ModelAdapter =
    {
        /// Streams one model request. The callback receives (isReasoning, text) deltas.
        stream:
            ModelRequest -> (bool -> string -> unit) -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>>
    }

/// Where a call's relative paths resolve, for its permission target.
type ToolScope =
    {
        /// The Session working directory.
        directory: string option
        /// The Session's storage directory, where task outputs and saved files live.
        sessionDirectory: string
    }

type ToolContext =
    {
        isChild: bool
        session: SessionId
        turn: MessageId
        settings: Settings
        /// The Session working directory; relative paths resolve against it.
        directory: string option
        /// The Session's storage directory, where task outputs and saved files live.
        sessionDirectory: string
        /// The resolved path from the permission decision, when the host admitted a path target.
        reviewedPath: string option
        worktreeReads: unit -> Result<string option * string list, string>
        /// Publishes adapter state while the Session and issuing turn are active.
        commitObservation: (unit -> unit) -> unit
        /// Requests a pause after this turn if every tool call returns successfully.
        yieldTurn: unit -> unit
        /// Appends to the task's output file, which clients and the model can read while it runs.
        write: string -> unit
        /// Saves bytes under the Session directory and returns their reference, for images and attachments.
        save: string -> byte array -> FileRef
    }

    member context.CommitIfActive(commit: unit -> unit) =
        let mutable committed = false

        context.commitObservation (fun () ->
            commit ()
            committed <- true)

        if committed then
            Ok()
        else
            Error "The calling turn is no longer active."

[<RequireQualifiedAccess>]
type ToolSource =
    | Local of label: string
    | External of group: string * label: string

    member this.Label =
        match this with
        | ToolSource.Local label
        | ToolSource.External(_, label) -> label

    member this.Group =
        match this with
        | ToolSource.Local _ -> None
        | ToolSource.External(group, _) -> Some group

type ToolResult =
    {
        outcome: Outcome
        facts: TaskFacts option
    }

module ToolResult =
    let ofOutcome outcome = { outcome = outcome; facts = None }

    let fromTask (result: Task<Outcome>) =
        task {
            let! outcome = result
            return ofOutcome outcome
        }

type ToolAdapter =
    {
        spec: ToolSpec
        source: ToolSource
        kind: ToolKind
        /// How long the final tool batch waits for the result before the call continues in the background.
        inlineWait: string -> TimeSpan
        /// What the call acts on, for permission decisions.
        target: ToolScope -> string -> Result<Target, string>
        run: ToolContext -> string -> CancellationToken -> Task<ToolResult>
    }

[<RequireQualifiedAccess>]
type Verdict =
    | Allow
    | Block

type ClassifyRequest =
    {
        settings: Settings
        userMessages: string list
        call: ToolCall
        subject: Subject
    }

/// `Auto` mode: decides calls no rule decides. An error or block opens a permission prompt.
type Classifier = ClassifyRequest -> CancellationToken -> Task<Result<Verdict * Usage, string>>

[<RequireQualifiedAccess>]
type Event =
    | MessageAppended of StoredMessage
    | Delta of SessionId * after: MessageId option * reasoning: bool * text: string
    | TaskChanged of TaskRecord
    | PermissionRequested of TaskRecord
    | Retry of SessionId * attempt: int * delay: TimeSpan * reason: string
    | SessionFault of SessionId * reason: string
    | SessionChanged of SessionId
    | TurnFinished of SessionId * input: MessageId

    | GroupUpdated of GroupId
    | GroupMessage of GroupMessageRecord
    | GroupDelta of GroupId * SessionId * handle: string * text: string
    | GroupDeleted of GroupId

type SessionCapabilities =
    {
        isChild: bool
        mode: PermissionMode
        workspace: Workspace
        allowUnsandboxed: bool
    }

type ToolSnapshot =
    {
        adapters: ToolAdapter list
        shell: (SessionCapabilities -> ToolAdapter) option
    }

module ToolSnapshot =
    let defaults tools = { adapters = tools; shell = None }

type ModelBindingRequest =
    {
        provider: string option
        model: string option
        effort: string option option
    }

[<RequireQualifiedAccess>]
type SpawnWorkspace =
    | ReadOnly
    | Worktree
    | None
    | ReadOnlyWorktree of id: string

module SpawnWorkspace =
    let tryParse workspace worktreeId =
        match workspace, worktreeId with
        | None, None
        | Some "readonly", None -> Some SpawnWorkspace.ReadOnly
        | Some "worktree", None -> Some SpawnWorkspace.Worktree
        | Some "none", None -> Some SpawnWorkspace.None
        | Some "readonly_worktree", Some id -> Some(SpawnWorkspace.ReadOnlyWorktree id)
        | _ -> None

type SpawnRequest =
    {
        parent: Settings
        prompt: string
        instructions: string option
        effort: string option option
        context: SpawnContext
        wait: bool
        autoClose: bool
        workspace: SpawnWorkspace
        provider: string option
        model: string option
        profile: string option
        tools: Set<string> option
    }

type HostConfig =
    {
        model: Settings -> ModelAdapter
        retainedResult: ToolCall -> string option
        retentionHeading: string
        toolSnapshot: unit -> ToolSnapshot
        resolveBindModel: Settings -> ModelBindingRequest -> Result<Settings, string>
        resolveSpawn: SpawnRequest -> Result<Settings, string>
        /// Register the unowned Creating row and activate it after creating the directory. Store claims it with the child.
        acquireWorktree: SessionId -> string -> CancellationToken -> Task<Result<WorktreeRef, string>>
        /// Apply cleanly into the target directory and return a stat summary. Refusals must leave the target intact.
        applyWorktree: WorktreeRef -> string -> CancellationToken -> Task<Result<string, string>>
        readableWakeTrees: (Session -> WorktreeRecord list -> CancellationToken -> Task<Set<string>>) option
        canReadWorktree: Session -> WorktreeRecord -> bool
        discardWorktree: WorktreeRef -> Result<unit, string>
        /// Capture the diff after writers stop. Set clean only when the checkout has no changes relative to its base.
        sealWorktree: WorktreeRef -> CancellationToken -> Task<Result<WorktreeSeal, string>>
        /// Remove the physical worktree. A retry can follow an interrupted removal. The host owns the audit row.
        reclaimWorktree: WorktreeRef -> CancellationToken -> Task<Result<unit, string>>
        instructions: Session -> Set<string> -> string
        stop: Session -> string -> CancellationToken -> Task<Result<unit, string>>
        permissionScope: Session -> Scope -> Result<Scope, string>
        allowUnsandboxed: unit -> bool
        rules: unit -> Rules
        classifier: Classifier option
        contextWindow: Settings -> int64
        reservedOutput: Settings -> int64
        /// Concurrent leaf tool tasks in this host; further leaf tasks wait as Pending.
        maxTasks: int
        deferredMcpThreshold: int option
        maxActiveWorktrees: int option
        maxGroupAutoHops: int option
        /// Inline result size; larger text is saved with a preview.
        inlineChars: int
        retryDelays: TimeSpan list
        classifierTimeout: TimeSpan
        clock: unit -> DateTimeOffset
        /// The user's home directory, for `~/` permission patterns.
        home: string
        publish: Event -> unit
        onSessionCleared: SessionId -> unit
    }

module HostConfig =
    let internal probeWake config reader trees (ct: CancellationToken) =
        match config.readableWakeTrees with
        | Some probe -> probe reader trees ct
        | None ->
            let allowed = config.canReadWorktree reader

            trees
            |> List.choose (fun tree ->
                ct.ThrowIfCancellationRequested()
                if allowed tree then Some tree.id else None)
            |> Set.ofList
            |> Task.FromResult

    let worktreeReader (store: Store) sameRepository (reader: Session) =
        let descendants = lazy (store.Descendants reader.id |> List.map _.id |> Set.ofList)

        let peers =
            lazy
                (store.GroupOf reader.id
                 |> Option.bind store.GetGroup
                 |> Option.map (fun group -> group.members |> List.map _.sessionId |> Set.ofList)
                 |> Option.defaultValue Set.empty)

        let repo = lazy (sameRepository reader)

        fun (tree: WorktreeRecord) ->
            match tree.ownerSession with
            | None -> false
            | Some owner when owner = reader.id -> true
            | Some _ when
                reader.settings.workspace = Workspace.None
                || Workspace.isBlindReview reader.settings.workspace
                ->
                false
            | Some owner ->
                descendants.Value.Contains owner
                || (peers.Value.Contains owner && repo.Value tree)


    let defaults (store: Store) model tools =
        let snapshot = ToolSnapshot.defaults tools

        {
            model = model
            retainedResult = fun _ -> None
            retentionHeading = "Pinned tool results:"
            toolSnapshot = fun () -> snapshot
            resolveSpawn =
                fun request ->
                    Ok
                        { request.parent with
                            instructions = Option.orElse request.parent.instructions request.instructions
                            effort = request.effort |> Option.defaultValue request.parent.effort
                            providerProfile = Option.orElse request.parent.providerProfile request.provider
                            model = defaultArg request.model request.parent.model
                            profile = Option.orElse request.parent.profile request.profile
                        }
            acquireWorktree = fun _ _ _ -> Task.FromResult(Error "Managed worktrees are unavailable.")
            applyWorktree = fun _ _ _ -> Task.FromResult(Error "Applying managed worktrees is unavailable.")
            readableWakeTrees = None
            canReadWorktree = worktreeReader store (fun _ _ -> true)
            discardWorktree = fun _ -> Ok()
            sealWorktree = fun _ _ -> Task.FromResult(Ok { diffSummary = None; clean = false })
            reclaimWorktree = fun _ _ -> Task.FromResult(Ok())
            instructions = fun _ _ -> ""
            stop = fun _ _ _ -> Task.FromResult(Ok())
            permissionScope = fun _ -> Ok
            resolveBindModel =
                fun s request ->
                    Ok
                        { s with
                            providerProfile = Option.orElse s.providerProfile request.provider
                            model = defaultArg request.model s.model
                            effort = request.effort |> Option.defaultValue s.effort
                        }
            allowUnsandboxed = fun () -> true
            rules = fun () -> Permissions.empty
            classifier = None
            contextWindow = fun _ -> 200_000L
            reservedOutput = fun _ -> 32_000L
            maxTasks = 16
            deferredMcpThreshold = Some 10
            maxActiveWorktrees = Some 16
            maxGroupAutoHops = Some 24
            inlineChars = 30_000
            retryDelays = [ 1.; 2.; 4.; 8.; 16. ] |> List.map TimeSpan.FromSeconds
            classifierTimeout = TimeSpan.FromSeconds 30.
            clock = fun () -> DateTimeOffset.UtcNow
            home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
            publish = ignore
            onSessionCleared = ignore
        }
