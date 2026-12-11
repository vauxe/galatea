namespace Galatea.Agent

open System
open System.IO

type SessionId = SessionId of string
type MessageId = MessageId of string
type TaskId = TaskId of string

/// A file stored under a Session directory, named relative to that directory.
type FileRef = FileRef of string

type GroupId = GroupId of string

[<RequireQualifiedAccess>]
type PeerOrigin =
    | Session of SessionId
    | Group of GroupId

/// Who produced an input. The model sees this provenance with the content.
[<RequireQualifiedAccess>]
type Source =
    | User
    | Peer of PeerOrigin
    | Task of TaskId
    | System of string

[<RequireQualifiedAccess>]
type TodoStatus =
    | Pending
    | InProgress
    | Done
    | Skipped
    | Failed

module TodoStatus =
    let key =
        function
        | TodoStatus.Pending -> "pending"
        | TodoStatus.InProgress -> "in_progress"
        | TodoStatus.Done -> "done"
        | TodoStatus.Skipped -> "skipped"
        | TodoStatus.Failed -> "failed"

    let internal parse =
        function
        | "pending" -> Some TodoStatus.Pending
        | "in_progress" -> Some TodoStatus.InProgress
        | "done" -> Some TodoStatus.Done
        | "skipped" -> Some TodoStatus.Skipped
        | "failed" -> Some TodoStatus.Failed
        | _ -> None

type TodoItem = { title: string; status: TodoStatus }

module TodoItem =
    let confirmation (items: TodoItem list) =
        if items.IsEmpty then
            "Todo list cleared."
        else
            "Todo list updated."

[<RequireQualifiedAccess>]
type Part =
    | Text of string
    | Image of FileRef * mediaType: string
    /// Output too large to inline: a preview for the model and the saved full text.
    | Saved of FileRef * preview: string
    | Diff of preview: string * saved: FileRef option
    | TodoList of TodoItem list

module internal Part =
    let text parts =
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | _ -> None)
        |> String.concat ""

    let displayText parts =
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | Part.TodoList items -> Some(TodoItem.confirmation items)
            | Part.Saved(_, preview) -> Some preview
            | Part.Image _
            | Part.Diff _ -> None)
        |> String.concat ""

    let previewText parts =
        (displayText parts).ReplaceLineEndings " "

/// One tool call as the provider issued it.
type ToolCall =
    {
        id: string
        name: string
        arguments: string
    }

[<RequireQualifiedAccess>]
type Outcome =
    | Returned of Part list
    | Failed of string
    | Denied of string
    /// Never started, or stopped before it started.
    | Cancelled
    /// Started, but its result was not observed.
    | Unknown of string

[<RequireQualifiedAccess>]
type ActiveTaskState =
    | Pending
    | Approved
    | WaitingForPermission of directory: string option
    | WaitingForAnswer
    | Running

[<RequireQualifiedAccess>]
type TaskState =
    | Active of ActiveTaskState
    | Done of Outcome

module ActiveTaskState =
    let isWaiting =
        function
        | ActiveTaskState.WaitingForPermission _
        | ActiveTaskState.WaitingForAnswer -> true
        | _ -> false

module TaskState =
    let isWaiting =
        function
        | TaskState.Active state -> ActiveTaskState.isWaiting state
        | TaskState.Done _ -> false

[<RequireQualifiedAccess>]
type StopReason =
    | Natural
    | ToolUse
    | OutputLimit
    | ContextLimit
    | Other of string

/// Token counts as providers report them. `input` counts all input tokens, including cached
/// ones; `cacheRead` and `cacheWrite` are subsets of it.
type Usage =
    {
        input: int64
        output: int64
        cacheRead: int64
        cacheWrite: int64
    }

module Usage =
    let zero =
        {
            input = 0L
            output = 0L
            cacheRead = 0L
            cacheWrite = 0L
        }

    let add a b =
        {
            input = a.input + b.input
            output = a.output + b.output
            cacheRead = a.cacheRead + b.cacheRead
            cacheWrite = a.cacheWrite + b.cacheWrite
        }

    /// Tokens charged against a Session budget.
    let spent usage = usage.input + usage.output

type AssistantTurn =
    {
        model: string
        parts: Part list
        calls: ToolCall list
        reasoning: string option
        /// Provider replay data, opaque to the core.
        native: string option
        usage: Usage
        stop: StopReason
    }

[<RequireQualifiedAccess>]
type internal TurnCompletion =
    | Natural
    | ToolBatch
    | Incomplete of string

module internal AssistantTurn =
    let completion (turn: AssistantTurn) =
        match turn.stop, turn.calls with
        | StopReason.Natural, [] -> TurnCompletion.Natural
        | StopReason.ToolUse, _ :: _ -> TurnCompletion.ToolBatch
        | StopReason.Natural, _ -> TurnCompletion.Incomplete "the model reported a natural stop with tool calls"
        | StopReason.ToolUse, [] -> TurnCompletion.Incomplete "the model reported tool use without calls"
        | StopReason.OutputLimit, _ -> TurnCompletion.Incomplete "the model reached the output limit"
        | StopReason.ContextLimit, _ -> TurnCompletion.Incomplete "the model reached the context limit"
        | StopReason.Other reason, _ -> TurnCompletion.Incomplete reason

    let prepare turn =
        let completion = completion turn

        match completion with
        | TurnCompletion.Incomplete reason ->
            { turn with
                calls = []
                native = None
                stop =
                    if turn.stop = StopReason.Natural then
                        StopReason.Other reason
                    else
                        turn.stop
            },
            completion
        | _ -> turn, completion

    let incompleteNotice reason =
        "The model turn stopped incomplete: " + reason + "."

/// The reply paired with a tool call before the next model request.
[<RequireQualifiedAccess>]
type TaskReply =
    /// The task completed within its inline wait.
    | Finished of Outcome
    /// The task continues in the background; a notification follows its completion.
    | Started of TaskId * output: FileRef

[<RequireQualifiedAccess>]
type MessageBody =
    | Input of Source * Part list
    | Assistant of AssistantTurn
    | Result of callId: string * TaskReply
    /// A compaction boundary. Context starts here.
    | Summary of string
    | Notice of string

module internal ChildReport =
    let private terminal =
        function
        | MessageBody.Notice reason -> Some(Error reason)
        | MessageBody.Assistant turn ->
            match AssistantTurn.completion turn with
            | TurnCompletion.ToolBatch -> None
            | TurnCompletion.Natural -> Some(Ok [ Part.Text(Part.text turn.parts) ])
            | TurnCompletion.Incomplete reason ->
                let partial = Part.text turn.parts
                let notice = AssistantTurn.incompleteNotice reason

                Some(
                    Error(
                        if String.IsNullOrWhiteSpace partial then
                            notice
                        else
                            notice + "\n\n" + partial
                    )
                )
        | _ -> None

    let outcome last =
        match last |> Option.bind terminal with
        | Some(Ok parts) -> Outcome.Returned parts
        | Some(Error reason) -> Outcome.Failed reason
        | None ->
            match last with
            | Some(MessageBody.Assistant _) ->
                Outcome.Failed "The child agent stopped before completing its tool calls."
            | _ -> Outcome.Failed "The child agent stopped without an answer."

    let parts body =
        terminal body
        |> Option.map (function
            | Ok parts -> parts
            | Error reason -> [ Part.Text reason ])

type Message =
    {
        id: MessageId
        session: SessionId
        parent: MessageId option
        at: DateTimeOffset
        body: MessageBody
    }

[<RequireQualifiedAccess>]
type PermissionMode =
    | Plan
    | Auto
    | Ask
    | Bypass

module PermissionMode =
    let restrict parent requested =
        match parent, requested with
        | PermissionMode.Plan, _
        | _, PermissionMode.Plan -> PermissionMode.Plan
        | PermissionMode.Ask, _
        | _, PermissionMode.Ask -> PermissionMode.Ask
        | PermissionMode.Auto, _
        | _, PermissionMode.Auto -> PermissionMode.Auto
        | _ -> PermissionMode.Bypass

[<RequireQualifiedAccess>]
type WorkspaceAccess =
    | ReadOnly
    | ReadWrite

type ExtraDir =
    {
        path: string
        access: WorkspaceAccess
    }

type WorktreeRef =
    {
        id: string
        repoRoot: string
        path: string
        baseCommit: string
    }

[<RequireQualifiedAccess>]
type WorktreeState =
    | Creating
    | Active
    | Sealed
    | ReclaimPending
    | Reclaimed

type WorktreeSeal =
    {
        diffSummary: string option
        clean: bool
    }

type WorktreeRecord =
    {
        id: string
        ownerSession: SessionId option
        repoRoot: string
        path: string
        baseCommit: string
        state: WorktreeState
        diffSummary: string option
        createdAt: DateTimeOffset
        updatedAt: DateTimeOffset
    }

    member this.reference: WorktreeRef =
        {
            id = this.id
            repoRoot = this.repoRoot
            path = this.path
            baseCommit = this.baseCommit
        }

[<RequireQualifiedAccess>]
type Workspace =
    | None
    | Dir of path: string * access: WorkspaceAccess
    | Worktree of worktree: WorktreeRef * access: WorkspaceAccess

module Workspace =
    let directory =
        function
        | Workspace.None -> None
        | Workspace.Dir(path, _) -> Some path
        | Workspace.Worktree(wt, _) -> Some wt.path

    let internal projectMemoryDirectory =
        function
        | Workspace.None -> None
        | Workspace.Dir(path, _) -> Some path
        | Workspace.Worktree(wt, WorkspaceAccess.ReadWrite) ->
            Some(Galatea.HostPaths.projectDirectoryFromGitCommon wt.repoRoot)
        | Workspace.Worktree(wt, WorkspaceAccess.ReadOnly) -> Some wt.path

    let effective canWrite =
        function
        | Workspace.Worktree(tree, WorkspaceAccess.ReadWrite) when not (canWrite tree) ->
            Workspace.Worktree(tree, WorkspaceAccess.ReadOnly)
        | workspace -> workspace

    let readOnlyDirectory =
        function
        | Some path -> Workspace.Dir(path, WorkspaceAccess.ReadOnly)
        | None -> Workspace.None

    let reviewMount unavailable =
        function
        | Some wt when wt.state = WorktreeState.Active || wt.state = WorktreeState.Sealed ->
            Ok(Workspace.Worktree(wt.reference, WorkspaceAccess.ReadOnly))
        | _ -> Error unavailable

    let isWritable =
        function
        | Workspace.Dir(_, WorkspaceAccess.ReadWrite)
        | Workspace.Worktree(_, WorkspaceAccess.ReadWrite) -> true
        | _ -> false

    let ownedWorktree =
        function
        | Workspace.Worktree(wt, WorkspaceAccess.ReadWrite) -> Some wt
        | _ -> None

    let isBlindReview =
        function
        | Workspace.Worktree(_, WorkspaceAccess.ReadOnly) -> true
        | _ -> false

    let worktreeRef =
        function
        | Workspace.Worktree(wt, _) -> Some wt
        | _ -> None

module ExtraDir =
    let internal containsPath (directory: string) (path: string) =
        let prefix =
            if Path.EndsInDirectorySeparator directory then
                directory
            else
                directory + string Path.DirectorySeparatorChar

        directory = path || path.StartsWith(prefix, StringComparison.Ordinal)

    let internal protectsPath directory path =
        let path = Path.GetFullPath path

        containsPath directory path
        || (try
                Galatea.HostPaths.protects directory path
            with :? IOException ->
                // A binding that cannot resolve has no confirmed aliases.
                false)

    let internal readOnlyPaths (directories: ExtraDir list) =
        directories
        |> List.choose (fun directory ->
            match directory.access with
            | WorkspaceAccess.ReadOnly -> Some directory.path
            | WorkspaceAccess.ReadWrite -> None)

    let private canonical path =
        not (String.IsNullOrWhiteSpace path)
        && Path.IsPathFullyQualified path
        && not (Seq.exists Char.IsControl path)
        && (Galatea.HostPaths.fullPath path |> Result.map Path.TrimEndingDirectorySeparator) = Ok path
        && not (isNull (Path.GetDirectoryName path))

    let private validateFrom samePath primary extras =
        let rec check seen (extras: ExtraDir list) =
            match extras with
            | [] -> Ok()
            | directory :: remaining ->
                if not (canonical directory.path) then
                    Error $"Extra directory '{directory.path}' must be a canonical absolute non-root path."
                elif List.exists (samePath directory.path) seen then
                    Error $"Extra directory '{directory.path}' duplicates another workspace directory."
                else
                    check (directory.path :: seen) remaining

        if List.length extras > Galatea.ContentLimits.maxExtraDirs then
            Error $"A Session can mount at most {Galatea.ContentLimits.maxExtraDirs} extra directories."
        else
            check primary extras

    let validatePaths extras =
        validateFrom Galatea.HostPaths.samePath [] extras

    let private validateWith samePath workspace extras =
        match Workspace.directory workspace, extras with
        | _, [] -> Ok()
        | None, _ -> Error "Extra directories require a primary workspace."
        | Some _, _ when Workspace.isBlindReview workspace ->
            Error "Blind review Sessions cannot mount extra directories."
        | Some primary, _ -> validateFrom samePath [ Path.TrimEndingDirectorySeparator primary ] extras

    let validate workspace extras =
        validateWith Galatea.HostPaths.samePath workspace extras

    let internal validateStored workspace extras = validateWith (=) workspace extras

[<RequireQualifiedAccess>]
type TaskFacts = Shell of exitCode: int option * timedOut: bool

[<RequireQualifiedAccess>]
type SpawnContext =
    | Fresh
    | Fork

module SpawnContext =
    let tryParse =
        function
        | None
        | Some "fresh" -> Some SpawnContext.Fresh
        | Some "fork" -> Some SpawnContext.Fork
        | _ -> None

type Settings =
    {
        providerProfile: string option
        instructions: string option
        model: string
        effort: string option
        workspace: Workspace
        extraDirs: ExtraDir list
        profile: string option
        rawPrompt: bool
        tools: Set<string>
        mode: PermissionMode
    }

    member this.directory = Workspace.directory this.workspace

    member this.effectiveExtraDirs =
        if this.workspace = Workspace.None || Workspace.isBlindReview this.workspace then
            []
        else
            let readOnlyRoots = ExtraDir.readOnlyPaths this.extraDirs

            let readOnly =
                this.mode = PermissionMode.Plan || not (Workspace.isWritable this.workspace)

            this.extraDirs
            |> List.map (fun directory ->
                if
                    directory.access = WorkspaceAccess.ReadWrite
                    && (readOnly
                        || List.exists (fun root -> ExtraDir.protectsPath root directory.path) readOnlyRoots)
                then
                    { directory with
                        access = WorkspaceAccess.ReadOnly
                    }
                else
                    directory)

[<RequireQualifiedAccess>]
type GroupDispatch =
    | NoteOnly
    | Coordinator
    | All
    | Handles of handles: string list

[<RequireQualifiedAccess>]
type GroupActorKind =
    | User
    | Agent
    | System

[<RequireQualifiedAccess>]
type GroupMemberRecord =
    {
        groupId: GroupId
        sessionId: SessionId
        handle: string
        position: int64
        isCoordinator: bool
        muted: bool
        deliveredSeq: int64
        joinedAt: DateTimeOffset
    }

[<RequireQualifiedAccess>]
type GroupRecord =
    {
        id: GroupId
        title: string
        archived: bool
        createdAt: DateTimeOffset
        updatedAt: DateTimeOffset
        latestSeq: int64
        members: GroupMemberRecord list
    }

[<RequireQualifiedAccess>]
type GroupSummaryRecord =
    {
        id: GroupId
        title: string
        archived: bool
        updatedAt: DateTimeOffset
        memberCount: int64
    }

[<RequireQualifiedAccess>]
type GroupMessageRecord =
    {
        id: string
        seq: int64
        groupId: GroupId
        senderKind: GroupActorKind
        sessionId: SessionId option
        handle: string
        content: string
        createdAt: DateTimeOffset
    }

[<RequireQualifiedAccess>]
type GroupWakeKind =
    | Parallel
    | Continue

[<RequireQualifiedAccess>]
type GroupWake =
    {
        inputId: MessageId
        groupId: GroupId
        sessionId: SessionId
        kind: GroupWakeKind
        triggerSeq: int64
        attachedSeq: int64 option
    }

[<RequireQualifiedAccess>]
type GroupMemberSession =
    | Existing of SessionId
    | Create of SessionId * Settings

[<RequireQualifiedAccess>]
type GroupMemberEdit =
    | Add of session: GroupMemberSession * handle: string * isCoordinator: bool
    | Remove of SessionId
    | SetMuted of SessionId * bool
    | SetCoordinator of SessionId

type GroupEdit =
    {
        title: string option
        clearCoordinator: bool
        archived: bool option
        members: GroupMemberEdit list
    }

[<RequireQualifiedAccess>]
type SessionLineage =
    | Root of selector: string option
    | Child of parent: SessionId * origin: MessageId

type Session =
    {
        id: SessionId
        lineage: SessionLineage
        title: string option
        head: MessageId option
        settings: Settings
        spent: Usage
        budget: int64 option
        closed: bool
        autoClose: bool
        activatedTools: Set<string>
        createdAt: DateTimeOffset
    }

    member this.parent =
        match this.lineage with
        | SessionLineage.Root _ -> None
        | SessionLineage.Child(parent, _) -> Some parent

    member this.root =
        match this.lineage with
        | SessionLineage.Root _ -> this.id
        | SessionLineage.Child(parent, _) -> parent

    member this.selector =
        match this.lineage with
        | SessionLineage.Root selector -> selector
        | SessionLineage.Child _ -> None

/// How a visible worktree's owner relates to the reading Session.
[<RequireQualifiedAccess>]
type internal WorktreeRelation =
    | Owner
    | Child
    | GroupPeer

module internal WorktreeRelation =
    /// The single worktree visibility rule. A reader sees its own worktree. It sees a child's or Group peer's only
    /// with a workspace and outside a blind review. Ownerless and unrelated worktrees stay hidden. The predicates
    /// run only when needed and in this order.
    let visible (reader: Session) (owner: SessionId option) isChild isGroupPeer =
        match owner with
        | None -> None
        | Some owner when owner = reader.id -> Some WorktreeRelation.Owner
        | Some _ when
            reader.settings.workspace = Workspace.None
            || Workspace.isBlindReview reader.settings.workspace
            ->
            None
        | Some owner when isChild owner -> Some WorktreeRelation.Child
        | Some owner when isGroupPeer owner -> Some WorktreeRelation.GroupPeer
        | Some _ -> None

module internal BuiltInTool =
    [<Literal>]
    let AgentSpawn = "agent_spawn"

    [<Literal>]
    let GroupPost = "group_post"

    [<Literal>]
    let GroupRead = "group_read"

    let isGroup name = name = GroupPost || name = GroupRead

    [<Literal>]
    let AgentManage = "agent_manage"

    [<Literal>]
    let AgentSend = "agent_send"

    [<Literal>]
    let TaskStop = "task_stop"

    [<Literal>]
    let AskUser = "ask_user"

    [<Literal>]
    let SessionQuery = "session_query"

    [<Literal>]
    let ToolSearch = "tool_search"

    [<Literal>]
    let Todo = "todo"

    [<Literal>]
    let Memory = "memory"

    let delegation = set [ AgentSpawn; AgentSend; AgentManage ]

    let automatic = set [ GroupPost; GroupRead; ToolSearch ]

    let rootOnly = Set.union delegation automatic |> Set.add Memory

module internal TextBoundary =
    /// A UTF-16 prefix never ends with an unmatched high surrogate, including at end of input.
    let prefix limit (text: string) =
        let mutable length = min limit text.Length

        while length > 0 && Char.IsHighSurrogate text[length - 1] do
            length <- length - 1

        text.Substring(0, length)

    let utf8PrefixLength limit (text: string) =
        let mutable used = 0L
        let mutable length = 0
        let mutable runes = text.EnumerateRunes()

        while used < limit && runes.MoveNext() do
            let rune = runes.Current
            used <- used + int64 rune.Utf8SequenceLength

            if used <= limit then
                length <- length + rune.Utf16SequenceLength

        length
