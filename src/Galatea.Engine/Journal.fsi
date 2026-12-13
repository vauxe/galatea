namespace Galatea.Engine

open System
open System.Threading.Tasks
open Galatea.Core

type BoardEntry =
    {
        seq: int64
        ts: DateTimeOffset
        rootSeq: int64
        author: string
        mentions: string list
        text: string
    }

module BoardEntry =
    val mentionSuffix: BoardEntry -> string
    val write: System.Text.Json.Utf8JsonWriter -> BoardEntry -> unit
    val read: System.Text.Json.JsonElement -> BoardEntry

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
        id: string
        role: SessionRole
        parentId: string option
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

module Journal =
    val internal writeBoard: IO.FileStream -> ReadOnlyMemory<byte> -> ValueTask
    val internal maxBoardPosts: int
    val internal boardFileName: string
    val readBoard: sessionDir: string -> Result<BoardEntry list, string>
    val readEntries: sessionDir: string -> Result<Entry list, string>
    val readAfterSeq: sessionDir: string -> afterSeq: int64 -> Result<Entry list, string>
    val readMeta: sessionDir: string -> Result<SessionMeta, string>
    val listSessions: home: string -> rootsOnly: bool -> Result<SessionMeta list, string>
    val latestNote: entries: Entry list -> string option

    val internal forkWith:
        (Entry list -> Entry list) -> string -> string -> int64 -> SessionMeta -> Result<string, string>

    val forkSession:
        home: string -> sourceSessionId: string -> cutSeq: int64 -> newMeta: SessionMeta -> Result<string, string>

[<Sealed; NoEquality; NoComparison>]
type SessionWriter =
    interface IDisposable
    interface IAsyncDisposable
    static member Open: home: string * sessionId: string * ?strictFsync: bool -> Result<SessionWriter, string>

    static member internal Open:
        home: string * sessionId: string * keepStreamOpen: bool * ?strictFsync: bool -> Result<SessionWriter, string>

    member SessionDir: string
    member LastSeq: int64
    member internal InitialRootSeq: int64
    member Entries: unit -> Entry list

    member internal AppendBoardPostAsync:
        write: (IO.FileStream -> ReadOnlyMemory<byte> -> ValueTask) *
        prepare: (unit -> int64) *
        author: string *
        mentions: string list *
        text: string *
        publish: ((unit -> BoardEntry) -> 'a) ->
            Task<'a>

    member internal AppendBoardRewindAsync:
        write: (IO.FileStream -> ReadOnlyMemory<byte> -> ValueTask) *
        toRootSeq: int64 *
        publish: ((unit -> string option) -> 'a) ->
            Task<'a>

    member internal LastBoardSeq: int64
    member ReadBoard: unit -> BoardEntry list
    member AppendBoardPost: rootSeq: int64 * author: string * mentions: string list * text: string -> BoardEntry
    member AppendBoardRewind: toRootSeq: int64 -> unit
    member Append: event: Event -> Task<Entry>
    member WriteFileAtomic: fileName: string -> bytes: byte[] -> Task<string>
    member WriteMeta: meta: SessionMeta -> unit
