namespace Galatea.Engine

open System
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

type SessionId = string

[<RequireQualifiedAccess>]
type SessionErrorKind =
    | NotFound
    | Busy
    | Deleting

[<Sealed>]
type SessionErrorException =
    inherit IO.IOException
    new: kind: SessionErrorKind * message: string -> SessionErrorException
    member Kind: SessionErrorKind

type BoardEntry =
    {
        seq: int64
        ts: DateTimeOffset
        rootSeq: int64
        author: string
        authorId: SessionId option
        mentions: string list
        mentionIds: SessionId list
        text: string
    }

module BoardEntry =
    val mentionSuffix: BoardEntry -> string
    val write: Utf8JsonWriter -> BoardEntry -> unit
    val read: JsonElement -> BoardEntry

[<RequireQualifiedAccess>]
type SessionRole =
    | Root
    | Child

type WorktreeInfo =
    {
        path: string
        branch: string
        baseRepo: string
        baseCommit: string
    }

type SessionMeta =
    {
        id: SessionId
        role: SessionRole
        parentId: SessionId option
        childName: string option
        template: string option
        readOnly: bool
        title: string
        cwd: string
        addDirs: (string * bool) list
        model: string
        autonomy: Autonomy
        worktree: WorktreeInfo option
        createdAt: DateTimeOffset
        updatedAt: DateTimeOffset
    }

module internal Spill =
    val inlineLimit: int
    val pointer: id: string -> string

module MediaRef =
    val internal maxWindowBytes: int
    val internal supportedMime: string -> bool
    val write: Utf8JsonWriter -> MediaRef -> unit
    val read: JsonElement -> MediaRef

module ToolCall =
    val write: Utf8JsonWriter -> ToolCall -> unit
    val read: JsonElement -> ToolCall

module ToolResult =
    val write: Utf8JsonWriter -> ToolResult -> unit
    val read: JsonElement -> ToolResult

module Entry =
    val write: Utf8JsonWriter -> Entry -> unit
    val read: JsonElement -> Entry

module SessionMeta =
    val write: Utf8JsonWriter -> SessionMeta -> unit
    val read: JsonElement -> SessionMeta
    val writeDirs: Utf8JsonWriter -> (string * bool) list -> unit
    val readDirs: JsonElement -> (string * bool) list

module Journal =
    val internal writeBoard: IO.FileStream -> ReadOnlyMemory<byte> -> ValueTask
    val internal maxBoardPosts: int
    val internal boardFileName: string
    val internal readBoardOrThrow: sessionDir: string -> BoardEntry list
    val readBoard: sessionDir: string -> Result<BoardEntry list, string>
    val internal readEntriesOrThrow: sessionDir: string -> Entry list
    val readEntries: sessionDir: string -> Result<Entry list, string>
    val readAfterSeq: sessionDir: string -> afterSeq: int64 -> Result<Entry list, string>
    val readMeta: sessionDir: string -> Result<SessionMeta, string>
    val internal readRoot: home: string -> id: SessionId -> string * SessionMeta
    val internal lockExisting: home: string -> id: string -> string * Galatea.UnixFileStatus.LockLease * SessionMeta
    val internal scanSessions: home: string -> rootsOnly: bool -> Result<SessionMeta list, string>
    val listSessions: home: string -> rootsOnly: bool -> Result<SessionMeta list, string>
    val internal latestNoteOnPath: path: Entry list -> string option
    val latestNote: entries: Entry list -> string option

    val internal forkWith:
        (Entry list -> Entry list) -> string -> string -> int64 -> SessionMeta -> Result<string, string>

    val forkSession:
        home: string -> sourceSessionId: string -> cutSeq: int64 -> newMeta: SessionMeta -> Result<string, string>

[<Sealed; NoEquality; NoComparison>]
type SessionWriter =
    interface IDisposable
    interface IAsyncDisposable
    static member Create: home: string * meta: SessionMeta * ?strictFsync: bool -> Result<SessionWriter, string>

    static member OpenExisting:
        home: string * sessionId: string * ?strictFsync: bool * ?expectedRole: SessionRole ->
            Result<SessionWriter * SessionMeta, string>

    static member internal OpenExistingOrThrow:
        home: string * sessionId: string * ?strictFsync: bool * ?expectedRole: SessionRole ->
            SessionWriter * SessionMeta

    member internal Drain: unit -> Task
    member internal StageDelete: home: string * children: SessionMeta list -> string
    member SessionDir: string
    member internal HasPendingWrites: bool
    member internal IsFaulted: bool
    member LastSeq: int64
    member internal InitialRootSeq: int64
    member Entries: unit -> Entry list

    member internal AppendBoardPostAsync:
        write: (IO.FileStream -> ReadOnlyMemory<byte> -> ValueTask) *
        prepare: (unit -> int64) *
        author: string *
        mentions: string list *
        text: string *
        publish: ((unit -> BoardEntry) -> 'a) *
        ?authorId: SessionId *
        ?mentionIds: SessionId list ->
            Task<'a>

    member internal LastBoardSeq: int64
    member ReadBoard: unit -> BoardEntry list
    member AppendBoardPost: rootSeq: int64 * author: string * mentions: string list * text: string -> BoardEntry
    member internal Append: event: Event * publish: (Entry -> int64 -> (unit -> unit) -> unit) -> Task<Entry>
    member Append: event: Event -> Task<Entry>
    member WriteFileAtomic: fileName: string -> bytes: byte[] -> Task<string>
    member WriteMeta: meta: SessionMeta -> unit
