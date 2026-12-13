namespace Galatea.Server

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Engine

module internal PrivateFiles =
    val geteuid: unit -> uint32
    val read: path: string -> limit: int -> privateMode: bool -> byte[] option
    val replace: path: string -> bytes: byte[] -> unit

// Shared by the schedule store and HTTP. Session environments are filtered in both directions.
module internal ScheduleJson =
    val autonomy: Autonomy -> string
    val parseAutonomy: string -> Autonomy
    val writeDirs: Utf8JsonWriter -> (string * bool) list -> unit
    val dirs: JsonElement -> (string * bool) list
    val writeSession: Utf8JsonWriter -> SessionCreate -> unit
    val session: JsonElement -> SessionCreate
    val writeEntry: Utf8JsonWriter -> ScheduleEntry -> unit
    val entry: JsonElement -> ScheduleEntry

module Cron =
    /// Next minute strictly after the supplied instant, in UTC. Sunday is 0 or 7.
    val next: expression: string -> after: DateTimeOffset -> Result<DateTimeOffset, string>
    val internal nextAndTtl: string -> DateTimeOffset option -> DateTimeOffset -> TimeSpan -> DateTimeOffset * TimeSpan

[<Sealed; NoEquality; NoComparison>]
type Scheduler =
    new: home: string * engine: SessionEngine * ?defaultTtl: TimeSpan -> Scheduler
    member TryBeginIdleDrain: unit -> bool
    member Manage: op: ScheduleOp * ct: CancellationToken -> Task<ScheduleReply>
    member internal Tick: now: DateTimeOffset -> unit
    member Start: unit -> unit
    member DisposeAsync: unit -> ValueTask
    interface IAsyncDisposable
