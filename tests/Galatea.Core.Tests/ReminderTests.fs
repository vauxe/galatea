module Galatea.Core.ReminderTests

open System
open Expecto
open Galatea.Core

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private instant milliseconds = Instant milliseconds

let private occurrence schedule sequence =
    ReminderSchedule.tryOccurrence schedule sequence
    |> requireOk "occurrence resolution"
    |> Option.defaultWith (fun () -> failtestf "occurrence %d does not exist" sequence)

let private unixMilliseconds year month day hour minute =
    DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()

let ``absolute relative and elapsed schedules keep exact sequence time`` () =
    let acceptedAt = instant 1_000L

    let absolute =
        ReminderSchedule.resolve acceptedAt (ReminderScheduleRequest.Absolute(instant 500L))
        |> requireOk "absolute schedule"

    let relative =
        ReminderSchedule.resolve acceptedAt (ReminderScheduleRequest.Relative 250L)
        |> requireOk "relative schedule"

    let elapsed =
        ReminderSchedule.resolve acceptedAt (ReminderScheduleRequest.Elapsed 100L)
        |> requireOk "elapsed schedule"

    Expect.equal (occurrence absolute 1L) (instant 500L) "an absolute schedule preserves its instant"

    Expect.isNone
        (ReminderSchedule.tryOccurrence absolute 2L
         |> requireOk "completed one-time schedule")
        "a one-time schedule has one occurrence"

    Expect.equal (occurrence relative 1L) (instant 1_250L) "a relative delay resolves at acceptance"
    Expect.equal (occurrence elapsed 3L) (instant 1_300L) "elapsed time derives from one fixed anchor"

    let due =
        ReminderSchedule.dueRange elapsed 1L (instant 1_450L)
        |> requireOk "elapsed due range"
        |> Option.defaultWith (fun () -> failtest "elapsed work should be due")

    Expect.equal (ReminderDueRange.firstSequence due) 1L "the due range begins at the requested sequence"
    Expect.equal (ReminderDueRange.lastSequence due) 4L "all elapsed occurrences through now coalesce"
    Expect.equal (ReminderDueRange.count due) 4L "the coalesced count remains exact"
    Expect.equal (ReminderDueRange.lastScheduledAt due) (instant 1_400L) "the final due instant remains visible"

    Expect.isError
        (ReminderSchedule.resolve acceptedAt (ReminderScheduleRequest.Elapsed 0L))
        "a recurring elapsed interval must advance"

let ``calendar schedules resolve skipped and repeated local times explicitly`` () =
    let step = ReminderCalendarStep.tryCreate 0 1 |> requireOk "daily calendar step"
    let skippedAnchor = DateTime(2026, 3, 7, 2, 30, 0, DateTimeKind.Unspecified)

    let calendar skipped repeated anchor =
        ReminderCalendarRule.tryCreate anchor "America/New_York" step skipped repeated
        |> requireOk "calendar rule"
        |> ReminderScheduleRequest.Calendar
        |> ReminderSchedule.resolve (instant 0L)
        |> requireOk "calendar schedule"

    let offsetBefore =
        calendar ReminderSkippedTimeResolution.OffsetBefore ReminderRepeatedTimeResolution.Earlier skippedAnchor

    let offsetAfter =
        calendar ReminderSkippedTimeResolution.OffsetAfter ReminderRepeatedTimeResolution.Earlier skippedAnchor

    Expect.equal
        (occurrence offsetBefore 2L)
        (instant (unixMilliseconds 2026 3 8 7 30))
        "the offset before the spring gap maps the skipped clock time forward"

    Expect.equal
        (occurrence offsetAfter 2L)
        (instant (unixMilliseconds 2026 3 8 6 30))
        "the offset after the spring gap maps the skipped clock time backward"

    let repeatedAnchor = DateTime(2026, 10, 31, 1, 30, 0, DateTimeKind.Unspecified)

    let earlier =
        calendar ReminderSkippedTimeResolution.OffsetBefore ReminderRepeatedTimeResolution.Earlier repeatedAnchor

    let later =
        calendar ReminderSkippedTimeResolution.OffsetBefore ReminderRepeatedTimeResolution.Later repeatedAnchor

    Expect.equal
        (occurrence earlier 2L)
        (instant (unixMilliseconds 2026 11 1 5 30))
        "the earlier repeated local time selects the earlier UTC instant"

    Expect.equal
        (occurrence later 2L)
        (instant (unixMilliseconds 2026 11 1 6 30))
        "the later repeated local time selects the later UTC instant"

let ``reminder and occurrence identities are runtime-derived and stable`` () =
    let reminder =
        ReminderId.derive [ "agent"; "creating-action" ]
        |> requireOk "reminder identity"

    let first =
        ReminderOccurrenceId.derive reminder 7L |> requireOk "occurrence identity"

    let repeated =
        ReminderOccurrenceId.derive reminder 7L
        |> requireOk "repeated occurrence identity"

    Expect.equal first repeated "the reminder and sequence determine the occurrence identity"
    Expect.isError (ReminderOccurrenceId.derive reminder 0L) "occurrence sequences are positive"

let tests =
    testList
        "Galatea.Core.ReminderTests"
        [ testList
              "unit"
              [ testCase
                    "absolute relative and elapsed schedules keep exact sequence time"
                    ``absolute relative and elapsed schedules keep exact sequence time``
                testCase
                    "calendar schedules resolve skipped and repeated local times explicitly"
                    ``calendar schedules resolve skipped and repeated local times explicitly``
                testCase
                    "reminder and occurrence identities are runtime-derived and stable"
                    ``reminder and occurrence identities are runtime-derived and stable`` ] ]
