namespace Galatea.Engine

open System
open System.IO
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type SessionId = string
type ModelInfo = ModelConfig

type ApprovalDecision =
    | Approve
    | Deny of string option

type ApprovalRequest =
    {
        approvalId: string
        sessionId: SessionId
        callId: string
        agentName: string
        toolName: string
        action: string
        reason: string
    }

[<RequireQualifiedAccess>]
type SessionStatus =
    | Idle
    | Working
    | NeedsApproval

type ActiveChildSummary =
    {
        name: string
        sessionId: SessionId
        parentId: SessionId
    }

type SessionSummary =
    {
        meta: SessionMeta
        status: SessionStatus
    }

type SessionCreate =
    {
        cwd: string
        title: string
        model: string option
        autonomy: Autonomy option
        readOnly: bool
        addDirs: (string * bool) list
        env: Map<string, string>
        template: string option
        worktree: bool
    }

type HistorySnapshot =
    {
        status: SessionStatus
        pendingApprovals: Map<string, ApprovalRequest>
        activeChildren: ActiveChildSummary list
        activeProcs: ProcessSummary list
        entries: Entry list
        latestNote: string option
        snapshotSeq: int64
    }

[<RequireQualifiedAccess>]
type Setting =
    | Plan of bool
    | Model of string
    | Autonomy of Autonomy
    | AddDir of path: string * readOnly: bool

type HeadlessRequest =
    {
        sessionId: SessionId
        prompt: string
        media: MediaRef list
        jsonSchema: string option
        maxTime: TimeSpan option
        maxTokens: int64 option
        fallbackModels: string list
    }

[<RequireQualifiedAccess>]
type SessionCommand =
    | UserInput of string * MediaRef list
    | NoticeInput of text: string
    | Print of HeadlessRequest
    | Steer of string
    | BoardPost of mentions: string list * text: string
    | Approve of approvalId: string * decision: ApprovalDecision
    | Cancel
    | Compact of focus: string option
    | Rewind of toSeq: int64
    | Fork of cutSeq: int64
    | Rename of title: string
    | UpdateSettings of Setting
    | KillProc of procId: string
    | Btw of question: string

[<RequireQualifiedAccess>]
type CommandReply =
    | Accepted
    | Refused of string
    | Forked of SessionSummary
    | Answer of string
    | BoardPosted of entry: BoardEntry * notified: string list * offline: string list

type MediaUpload = { bytes: byte[] }

[<RequireQualifiedAccess>]
type ScheduleTrigger =
    | Once of DateTimeOffset
    | Cron of string

type ScheduleEntry =
    {
        id: string
        trigger: ScheduleTrigger
        session: SessionCreate
        prompt: string
        enabled: bool
    }

[<RequireQualifiedAccess>]
type ScheduleOp =
    | List
    | Add of ScheduleEntry
    | Remove of string
    | Run of string

[<RequireQualifiedAccess>]
type ScheduleReply =
    | Entries of ScheduleEntry list
    | Started of SessionId
    | Refused of string

[<RequireQualifiedAccess>]
type ServerEvent =
    | Snapshot of HistorySnapshot
    | Delta of agentName: string * text: string
    | ToolEvent of agentName: string * Galatea.Core.ToolEvent
    | EntryCommitted of Entry
    | BoardPosted of BoardEntry
    | ApprovalRequired of ApprovalRequest
    | ApprovalResolved of approvalId: string
    | StatusChanged of SessionStatus
    | Completed of Outcome
    | Error of string

[<NoEquality; NoComparison>]
type EngineClient =
    {
        listModels: CancellationToken -> Task<ModelInfo list>
        listSessions: CancellationToken -> Task<SessionSummary list>
        createSession: SessionCreate -> CancellationToken -> Task<SessionSummary>
        deleteSession: SessionId -> CancellationToken -> Task<unit>
        getBoard: SessionId -> int64 -> CancellationToken -> Task<BoardEntry list>
        getHistory: SessionId -> int64 -> CancellationToken -> Task<HistorySnapshot>
        sendCommand: SessionId -> SessionCommand -> CancellationToken -> Task<CommandReply>
        uploadMedia: SessionId -> MediaUpload -> CancellationToken -> Task<MediaRef>
        getMedia: SessionId -> string -> CancellationToken -> Task<Stream>
        subscribe: SessionId -> int64 -> CancellationToken -> IAsyncEnumerable<ServerEvent>
        manageSchedules: ScheduleOp -> CancellationToken -> Task<ScheduleReply>
    }

[<Sealed; NoEquality; NoComparison>]
type internal Subscriber =
    new: local: bool -> Subscriber
    member Publish: event: ServerEvent -> bool
    member Next: ct: CancellationToken -> Task<ServerEvent option>
    member Close: unit -> unit

module internal JsonSchema =
    val compile: schema: string -> Result<(string -> bool), string>

[<Sealed; NoEquality; NoComparison>]
type SessionEngine =
    internal new:
        home: string *
        config: AppConfig *
        fetch: (WebFetchRequest -> CancellationToken -> Task<Result<WebFetchResult, string>>) *
        ?writeBoard: (FileStream -> ReadOnlyMemory<byte> -> ValueTask) ->
            SessionEngine

    new: home: string * config: AppConfig -> SessionEngine
    member ListModels: CancellationToken -> Task<ModelInfo list>
    member ListSessions: CancellationToken -> Task<SessionSummary list>
    member CreateSession: SessionCreate * CancellationToken -> Task<SessionSummary>
    member DeleteSession: SessionId * CancellationToken -> Task<unit>
    member GetBoard: SessionId * afterSeq: int64 * CancellationToken -> Task<BoardEntry list>
    member GetHistory: SessionId * afterSeq: int64 * CancellationToken -> Task<HistorySnapshot>
    member SendCommand: SessionId * SessionCommand * CancellationToken -> Task<CommandReply>
    member UploadMedia: SessionId * MediaUpload * CancellationToken -> Task<MediaRef>
    member GetMedia: SessionId * fileId: string * CancellationToken -> Task<Stream>
    member Subscribe: SessionId * afterSeq: int64 * CancellationToken -> IAsyncEnumerable<ServerEvent>
    member internal LocalEvents: SessionId * int64 * CancellationToken -> IAsyncEnumerable<ServerEvent>
    /// Only an admitted turn publishes Completed. Refusals have no event stream of their own.
    member TryStartHeadless: HeadlessRequest * CancellationToken -> Result<Task<Outcome>, string>
    member RunHeadless: HeadlessRequest * CancellationToken -> Task<Outcome>
    member SpentTokens: int64
    member ActiveSessionCount: unit -> int
    member TryBeginIdleDrain: unit -> bool
    member IsDraining: bool
    member DisposeAsync: unit -> ValueTask
    interface IAsyncDisposable

module InProcessEngineClient =
    val create: SessionEngine -> EngineClient
