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
    val internal childIndex: home: string -> rootId: SessionId -> ChildIndexCache
    val maxDepth: int
    val internal memoryTool: string
    val internal askUserTool: string
    val internal rootOnly: Set<string>
    val internal valid: name: string -> bool
    val internal findTemplate: catalog: CatalogEntry list -> name: string option -> Result<CatalogEntry option, string>
    val internal probeGitWorktree: cwd: string -> hostEnv: Map<string, string> -> CancellationToken -> Task<bool>

    val gitDirtyFiles:
        cwd: string -> hostEnv: Map<string, string> -> CancellationToken -> Task<Result<string list, string>>

    val internal cachedGitDirtyFiles:
        ModifiedTracker ->
        Map<string, string> ->
            (CancellationToken -> string -> CancellationToken -> Task<Result<string list, string>>)

    val createWorktree:
        home: string ->
        repoDir: string ->
        slugName: string ->
        baseRef: string option ->
        hostEnv: Map<string, string> ->
        CancellationToken ->
            Task<Result<WorktreeInfo, string>>

    /// The caller establishes orphan eligibility or holds the owning session lease.
    val pruneWorktree:
        home: string ->
        path: string ->
        owner: WorktreeInfo option ->
        Map<string, string> ->
        CancellationToken ->
            Task<Result<bool, string>>

    val internal resume: string -> SessionMeta -> Map<string, string> -> CancellationToken -> Task<Result<unit, string>>

    val internal cleanup: home: string -> WorktreeInfo -> Map<string, string> -> Task<Result<unit, string>>

    val internal cleanupChild:
        home: string ->
        hostEnv: Map<string, string> ->
        childId: SessionId ->
        matches: (SessionMeta -> bool) ->
        tree: WorktreeInfo ->
            Task<Result<unit, string>>

    val internal directory: cwd: string -> path: string -> Result<string, string>

[<Sealed; NoEquality; NoComparison>]
type internal ChildControl =
    member Drain: DrainMode -> string list
    member CloseAndDrain: unit -> string list

[<Sealed; NoEquality; NoComparison>]
type AgentTree =
    new:
        home: string *
        hostEnv: Map<string, string> *
        parent: SessionMeta *
        depth: int *
        catalog: CatalogEntry list *
        run: (SessionMeta -> (DrainMode -> string list) -> CancellationToken -> Task<Outcome>) *
        ct: CancellationToken ->
            AgentTree

    internal new:
        home: string *
        hostEnv: Map<string, string> *
        parent: SessionMeta *
        depth: int *
        catalog: CatalogEntry list *
        run: (SessionMeta -> ChildControl -> CancellationToken -> Task<Outcome>) *
        register: (SessionMeta -> (ChildCommand -> bool) -> unit) *
        unregister: (string -> unit) *
        ct: CancellationToken *
        ?index: ChildIndexCache ->
            AgentTree

    member internal PrepareSpawn: SpawnRequest -> Result<SpawnRequest, string>
    member internal SpawnPrepared: requestedCwd: string * effective: SpawnRequest -> Task<Result<SessionMeta, string>>
    member Spawn: SpawnRequest -> Task<Result<SessionMeta, string>>
    member Send: name: string * message: string -> Task<Result<unit, string>>

    member Wait:
        names: string list option * mode: WaitMode * timeoutMs: int option * ct: CancellationToken ->
            Task<(string * Outcome) list>

    member Kill: name: string -> Task<Result<unit, string>>
    member Active: unit -> (string * string) list
    member StopAsync: unit -> Task<unit>
    member internal StopAndDisposeControlsAsync: unit -> Task<unit>
    interface IAsyncDisposable
