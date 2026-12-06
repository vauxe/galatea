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

[<NoEquality; NoComparison>]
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

[<NoEquality; NoComparison>]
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
        worktreeReads: CancellationToken -> Task<Result<string option * string list, string>>
        /// Publishes adapter state while the Session and issuing turn are active.
        commitObservation: (unit -> unit) -> unit
        /// Requests a pause after this turn if every tool call returns successfully.
        yieldTurn: unit -> unit
        /// Appends to the task's output file, which clients and the model can read while it runs.
        write: string -> unit
        /// Saves bytes under the Session directory and returns their reference, for images and attachments.
        save: string -> byte array -> FileRef
    }

    member context.CommitIfActive(commit: unit -> 'T) =
        let mutable result = Error "The calling turn is no longer active."

        context.commitObservation (fun () -> result <- Ok(commit ()))

        result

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

[<Struct>]
type PositiveMs = private PositiveMs of uint32

module PositiveMs =
    let create duration =
        if duration = 0u || duration = UInt32.MaxValue then
            invalidArg (nameof duration) "A bounded tool wait must fit a positive timer interval."

        PositiveMs duration

    let duration (PositiveMs value) = TimeSpan.FromMilliseconds(float value)

[<RequireQualifiedAccess>]
type ToolInlineWait =
    | Background
    | Bounded of PositiveMs
    | Infinite

module ToolInlineWait =
    let milliseconds duration =
        ToolInlineWait.Bounded(PositiveMs.create duration)

[<NoEquality; NoComparison>]
type ToolAdapter =
    {
        spec: ToolSpec
        source: ToolSource
        kind: ToolKind
        /// How long the final tool batch waits for the result before the call continues in the background.
        inlineWait: string -> ToolInlineWait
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
    | SessionCleared of SessionId
    | TurnFinished of SessionId * input: MessageId

    | GroupUpdated of GroupId * membershipChanges: SessionId list
    | GroupMessage of GroupMessageRecord
    | GroupDelta of GroupId * SessionId * handle: string * text: string
    | GroupDeleted of GroupId * SessionId list

type SessionCapabilities =
    {
        isChild: bool
        mode: PermissionMode
        workspace: Workspace
        allowUnsandboxed: bool
    }

[<NoEquality; NoComparison>]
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

/// A reserved checkout slot becomes a durable Creating row when registration succeeds.
type WorktreeCheckout internal (register: WorktreeRef * DateTimeOffset -> Result<unit, string>, release: unit -> unit) =
    member _.Register(tree, now) = register (tree, now)

    interface IDisposable with
        member _.Dispose() = release ()

type InstructionKey =
    {
        directory: string option
        mode: PermissionMode
        instructions: string option
        profile: string option
        rawPrompt: bool
        offeredTools: Set<string>
    }

module InstructionKey =
    let create (settings: Settings) offeredTools =
        {
            directory = settings.directory
            mode = settings.mode
            instructions = settings.instructions
            profile = settings.profile
            rawPrompt = settings.rawPrompt
            offeredTools = offeredTools
        }

[<NoEquality; NoComparison>]
type WorktreeHooks =
    {
        /// Register the unowned Creating row and activate it after creating the directory. Store claims it with the child.
        acquire: SessionId -> string -> WorktreeCheckout -> CancellationToken -> Task<Result<WorktreeRef, string>>
        /// Apply cleanly into the target directory and return a stat summary. Refusals must leave the target intact.
        apply: WorktreeRef -> string -> CancellationToken -> Task<Result<string, string>>
        readableWakeTrees: (Session -> WorktreeRecord list -> CancellationToken -> Task<Set<string>>) option
        canRead: Session -> WorktreeRecord -> CancellationToken -> Task<bool>
        discard: WorktreeRef -> Task<Result<unit, string>>
        /// Capture the diff after writers stop. Set clean only when the checkout has no changes relative to its base.
        seal: WorktreeRef -> CancellationToken -> Task<Result<WorktreeSeal, string>>
        /// Remove the physical worktree. A retry can follow an interrupted removal. The host owns the audit row.
        reclaim: WorktreeRef -> CancellationToken -> Task<Result<unit, string>>
        maxActive: int option
    }

[<NoEquality; NoComparison>]
type HostConfig =
    {
        model: Settings -> ModelAdapter
        providerName: Settings -> string option
        retainedResult: ToolCall -> string option
        retentionHeading: string
        toolSnapshot: unit -> ToolSnapshot
        resolveBindModel: Settings -> ModelBindingRequest -> Result<Settings, string>
        resolveSpawn: SpawnRequest -> Result<Settings, string>
        worktrees: WorktreeHooks
        instructions: InstructionKey -> string
        stop: Session -> string -> CancellationToken -> Task<Result<unit, string>>
        permissionScope: Session -> Scope -> CancellationToken -> Task<Result<Scope, string>>
        allowUnsandboxed: unit -> bool
        rules: unit -> Rules
        classifier: Classifier option
        contextWindow: Settings -> int64
        reservedOutput: Settings -> int64
        /// Concurrent leaf tool tasks in this host; further leaf tasks wait as Pending.
        maxTasks: int
        deferredMcpThreshold: int option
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
        match config.worktrees.readableWakeTrees with
        | Some probe -> probe reader trees ct
        | None ->
            task {
                let allowed = config.worktrees.canRead reader
                let mutable readable = Set.empty

                for tree in trees do
                    ct.ThrowIfCancellationRequested()
                    let! granted = allowed tree ct

                    if granted then
                        readable <- Set.add tree.id readable

                return readable
            }

    let worktreeReader (store: Store) sameRepository (reader: Session) =
        let descendants = lazy (store.Descendants reader.id |> List.map _.id |> Set.ofList)

        let peers =
            lazy
                (store.GroupOf reader.id
                 |> Option.bind store.GetGroup
                 |> Option.map (fun group -> group.members |> List.map _.sessionId |> Set.ofList)
                 |> Option.defaultValue Set.empty)

        fun (tree: WorktreeRecord) ct ->
            match tree.ownerSession with
            | None -> Task.FromResult false
            | Some owner when owner = reader.id -> Task.FromResult true
            | Some _ when
                reader.settings.workspace = Workspace.None
                || Workspace.isBlindReview reader.settings.workspace
                ->
                Task.FromResult false
            | Some owner when descendants.Value.Contains owner -> Task.FromResult true
            | Some owner when peers.Value.Contains owner -> sameRepository tree ct
            | Some _ -> Task.FromResult false

    let defaults (store: Store) model tools =
        let snapshot = ToolSnapshot.defaults tools

        {
            model = model
            providerName = fun settings -> settings.providerProfile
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
            worktrees =
                {
                    acquire = fun _ _ _ _ -> Task.FromResult(Error "Managed worktrees are unavailable.")
                    apply = fun _ _ _ -> Task.FromResult(Error "Applying managed worktrees is unavailable.")
                    readableWakeTrees = None
                    canRead = worktreeReader store (fun _ _ -> Task.FromResult true)
                    discard = fun _ -> Task.FromResult(Ok())
                    seal = fun _ _ -> Task.FromResult(Ok { diffSummary = None; clean = false })
                    reclaim = fun _ _ -> Task.FromResult(Ok())
                    maxActive = Some 16
                }
            instructions = fun _ -> ""
            stop = fun _ _ _ -> Task.FromResult(Ok())
            permissionScope = fun _ scope _ -> Task.FromResult(Ok scope)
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
            maxGroupAutoHops = Some 24
            inlineChars = Galatea.ContentLimits.inlineChars
            retryDelays = [ 1.; 2.; 4.; 8.; 16. ] |> List.map TimeSpan.FromSeconds
            classifierTimeout = TimeSpan.FromSeconds 30.
            clock = fun () -> DateTimeOffset.UtcNow
            home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
            publish = ignore
            onSessionCleared = ignore
        }
