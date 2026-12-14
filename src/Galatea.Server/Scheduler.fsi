namespace Galatea.Server

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Engine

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

module internal ScheduleJson =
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
