namespace Galatea.Core

[<RequireQualifiedAccess>]
type ReminderDue =
    | Absolute of Instant
    | Relative of delayMilliseconds: int64

[<RequireQualifiedAccess>]
type ReminderDueError =
    | InvalidDelay
    | InstantOverflow

module ReminderDue =

    let resolve (Instant acceptedAt) =
        function
        | ReminderDue.Absolute at -> Ok at
        | ReminderDue.Relative delay when delay < 0L -> Error ReminderDueError.InvalidDelay
        | ReminderDue.Relative delay when acceptedAt > System.Int64.MaxValue - delay ->
            Error ReminderDueError.InstantOverflow
        | ReminderDue.Relative delay -> Ok(Instant(acceptedAt + delay))
