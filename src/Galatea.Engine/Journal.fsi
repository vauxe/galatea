namespace Galatea.Engine

open System
open System.Threading.Tasks
open Galatea.Core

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
    static member Open: home: string * sessionId: string * ?strictFsync: bool -> Result<SessionWriter, string>
    member SessionDir: string
    member LastSeq: int64
    member Append: event: Event -> Task<Entry>
    member WriteFileAtomic: fileName: string -> bytes: byte[] -> Task<string>
    member WriteMeta: meta: SessionMeta -> unit
