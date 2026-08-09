namespace Galatea.Core

open System

[<RequireQualifiedAccess>]
type ReminderCalendarStepError =
    | NegativeComponent
    | Empty

type ReminderCalendarStep =
    private
        { monthsValue: int
          daysValue: int }

module ReminderCalendarStep =

    let tryCreate months days =
        if months < 0 || days < 0 then
            Error ReminderCalendarStepError.NegativeComponent
        elif months = 0 && days = 0 then
            Error ReminderCalendarStepError.Empty
        else
            Ok
                { monthsValue = months
                  daysValue = days }

    let months step = step.monthsValue
    let days step = step.daysValue

[<RequireQualifiedAccess>]
type ReminderSkippedTimeResolution =
    | OffsetBefore
    | OffsetAfter

[<RequireQualifiedAccess>]
type ReminderRepeatedTimeResolution =
    | Earlier
    | Later

[<RequireQualifiedAccess>]
type ReminderCalendarRuleError =
    | InvalidAnchor
    | MissingTimeZone
    | InvalidTimeZone
    | TimeZoneTooLarge

type ReminderCalendarRule =
    private
        { anchorValue: DateTime
          timeZoneValue: string
          stepValue: ReminderCalendarStep
          skippedValue: ReminderSkippedTimeResolution
          repeatedValue: ReminderRepeatedTimeResolution }

module ReminderCalendarRule =

    let tryCreate (anchor: DateTime) (timeZone: string) step skipped repeated =
        if
            anchor.Kind <> DateTimeKind.Unspecified
            || anchor.Ticks % TimeSpan.TicksPerMillisecond <> 0L
        then
            Error ReminderCalendarRuleError.InvalidAnchor
        elif String.IsNullOrWhiteSpace timeZone then
            Error ReminderCalendarRuleError.MissingTimeZone
        else
            match ExactText.tryCreate 256L timeZone with
            | Error ContentError.InvalidText -> Error ReminderCalendarRuleError.InvalidTimeZone
            | Error _ -> Error ReminderCalendarRuleError.TimeZoneTooLarge
            | Ok _ ->
                try
                    TimeZoneInfo.FindSystemTimeZoneById timeZone |> ignore

                    Ok
                        { anchorValue = anchor
                          timeZoneValue = timeZone
                          stepValue = step
                          skippedValue = skipped
                          repeatedValue = repeated }
                with
                | :? TimeZoneNotFoundException
                | :? InvalidTimeZoneException -> Error ReminderCalendarRuleError.InvalidTimeZone

    let anchor rule = rule.anchorValue
    let timeZone rule = rule.timeZoneValue
    let step rule = rule.stepValue
    let skippedTime rule = rule.skippedValue
    let repeatedTime rule = rule.repeatedValue

[<RequireQualifiedAccess>]
type ReminderScheduleRequest =
    | Absolute of Instant
    | Relative of delayMilliseconds: int64
    | Elapsed of intervalMilliseconds: int64
    | Calendar of ReminderCalendarRule

[<RequireQualifiedAccess>]
type ReminderScheduleKind =
    | OneTime
    | Elapsed
    | Calendar

[<RequireQualifiedAccess>]
type ReminderScheduleError =
    | InvalidDelay
    | InvalidInterval
    | InstantOverflow

[<RequireQualifiedAccess>]
type ReminderOccurrenceResolutionError =
    | InvalidSequence
    | TimeZoneUnavailable
    | LocalTimeUnresolvable

type ReminderSchedule =
    private
    | OneTimeSchedule of Instant
    | ElapsedSchedule of first: Instant * intervalMilliseconds: int64
    | CalendarSchedule of ReminderCalendarRule

type ReminderDueRange =
    private
        { firstSequenceValue: int64
          lastSequenceValue: int64
          countValue: int64
          firstScheduledAtValue: Instant
          lastScheduledAtValue: Instant }

[<RequireQualifiedAccess>]
type ReminderDueRangeError = InvalidRange

module ReminderDueRange =
    let tryCreate firstSequence lastSequence firstScheduledAt lastScheduledAt =
        if firstSequence <= 0L || lastSequence < firstSequence then
            Error ReminderDueRangeError.InvalidRange
        else
            Ok
                { firstSequenceValue = firstSequence
                  lastSequenceValue = lastSequence
                  countValue = lastSequence - firstSequence + 1L
                  firstScheduledAtValue = firstScheduledAt
                  lastScheduledAtValue = lastScheduledAt }

    let firstSequence range = range.firstSequenceValue
    let lastSequence range = range.lastSequenceValue
    let count range = range.countValue
    let firstScheduledAt range = range.firstScheduledAtValue
    let lastScheduledAt range = range.lastScheduledAtValue

module ReminderSchedule =

    let private resultOfOption failure =
        function
        | Some value -> Ok value
        | None -> Error failure

    let private tryAddInstant (Instant value) amount =
        if amount < 0L || value > Int64.MaxValue - amount then
            None
        else
            Some(Instant(value + amount))

    let tryCreateOneTime at = Ok(OneTimeSchedule at)

    let tryCreateElapsed first intervalMilliseconds =
        if intervalMilliseconds <= 0L then
            Error ReminderScheduleError.InvalidInterval
        else
            Ok(ElapsedSchedule(first, intervalMilliseconds))

    let tryCreateCalendar rule = Ok(CalendarSchedule rule)

    let resolve acceptedAt =
        function
        | ReminderScheduleRequest.Absolute at -> tryCreateOneTime at
        | ReminderScheduleRequest.Relative delay when delay < 0L -> Error ReminderScheduleError.InvalidDelay
        | ReminderScheduleRequest.Relative delay ->
            tryAddInstant acceptedAt delay
            |> Option.map OneTimeSchedule
            |> resultOfOption ReminderScheduleError.InstantOverflow
        | ReminderScheduleRequest.Elapsed interval when interval <= 0L -> Error ReminderScheduleError.InvalidInterval
        | ReminderScheduleRequest.Elapsed interval ->
            tryAddInstant acceptedAt interval
            |> Option.map (fun first -> ElapsedSchedule(first, interval))
            |> resultOfOption ReminderScheduleError.InstantOverflow
        | ReminderScheduleRequest.Calendar rule -> Ok(CalendarSchedule rule)

    let kind =
        function
        | OneTimeSchedule _ -> ReminderScheduleKind.OneTime
        | ElapsedSchedule _ -> ReminderScheduleKind.Elapsed
        | CalendarSchedule _ -> ReminderScheduleKind.Calendar

    let oneTimeAt =
        function
        | OneTimeSchedule value -> Some value
        | _ -> None

    let elapsed =
        function
        | ElapsedSchedule(first, interval) -> Some(first, interval)
        | _ -> None

    let calendar =
        function
        | CalendarSchedule rule -> Some rule
        | _ -> None

    let private calendarLocal rule sequence =
        let multiplier = sequence - 1L
        let months = int64 (ReminderCalendarStep.months (ReminderCalendarRule.step rule))
        let days = int64 (ReminderCalendarStep.days (ReminderCalendarRule.step rule))

        let multiply value =
            if value = 0L then Some 0L
            elif multiplier > Int64.MaxValue / value then None
            else Some(multiplier * value)

        match multiply months, multiply days with
        | Some totalMonths, Some totalDays when totalMonths <= int64 Int32.MaxValue && totalDays <= int64 Int32.MaxValue ->
            try
                ReminderCalendarRule.anchor rule
                |> _.AddMonths(int totalMonths)
                |> _.AddDays(float totalDays)
                |> Some
            with :? ArgumentOutOfRangeException ->
                None
        | _ -> None

    let private probeOffset (zone: TimeZoneInfo) (local: DateTime) direction =
        let rec find remaining (probe: DateTime) =
            if remaining = 0 then
                None
            else
                try
                    let next = probe.AddHours(float direction)

                    if zone.IsInvalidTime next || zone.IsAmbiguousTime next then
                        find (remaining - 1) next
                    else
                        Some(zone.GetUtcOffset next)
                with :? ArgumentOutOfRangeException ->
                    None

        find (24 * 7) local

    let private calendarInstant rule (local: DateTime) =
        try
            let zone = TimeZoneInfo.FindSystemTimeZoneById(ReminderCalendarRule.timeZone rule)

            let offset =
                if zone.IsInvalidTime local then
                    let direction =
                        match ReminderCalendarRule.skippedTime rule with
                        | ReminderSkippedTimeResolution.OffsetBefore -> -1
                        | ReminderSkippedTimeResolution.OffsetAfter -> 1

                    probeOffset zone local direction
                    |> resultOfOption ReminderOccurrenceResolutionError.LocalTimeUnresolvable
                elif zone.IsAmbiguousTime local then
                    let ordered =
                        zone.GetAmbiguousTimeOffsets local
                        |> Array.map (fun candidate -> DateTimeOffset(local, candidate).UtcDateTime.Ticks, candidate)
                        |> Array.sortBy fst

                    match ReminderCalendarRule.repeatedTime rule with
                    | ReminderRepeatedTimeResolution.Earlier -> Ok(snd ordered[0])
                    | ReminderRepeatedTimeResolution.Later -> Ok(snd ordered[ordered.Length - 1])
                else
                    Ok(zone.GetUtcOffset local)

            offset
            |> Result.map (fun value -> Instant(DateTimeOffset(local, value).ToUnixTimeMilliseconds()))
        with
        | :? TimeZoneNotFoundException
        | :? InvalidTimeZoneException -> Error ReminderOccurrenceResolutionError.TimeZoneUnavailable
        | :? ArgumentException
        | :? ArgumentOutOfRangeException -> Error ReminderOccurrenceResolutionError.LocalTimeUnresolvable

    let tryOccurrence schedule sequence =
        if sequence <= 0L then
            Error ReminderOccurrenceResolutionError.InvalidSequence
        else
            match schedule with
            | OneTimeSchedule at -> Ok(if sequence = 1L then Some at else None)
            | ElapsedSchedule(first, interval) ->
                let multiplier = sequence - 1L

                if multiplier > Int64.MaxValue / interval then
                    Ok None
                else
                    tryAddInstant first (multiplier * interval) |> Ok
            | CalendarSchedule rule ->
                calendarLocal rule sequence
                |> Option.map (calendarInstant rule >> Result.map Some)
                |> Option.defaultValue (Ok None)

    let private atOrBefore (Instant candidate) (Instant now) = candidate <= now

    let dueRange schedule firstSequence now =
        if firstSequence <= 0L then
            Error ReminderOccurrenceResolutionError.InvalidSequence
        else
            let rec lastDue low high =
                if high - low <= 1L then
                    Ok low
                else
                    let middle = low + (high - low) / 2L

                    match tryOccurrence schedule middle with
                    | Error failure -> Error failure
                    | Ok(Some at) when atOrBefore at now -> lastDue middle high
                    | Ok _ -> lastDue low middle

            let rec findUpper low high =
                match tryOccurrence schedule high with
                | Error failure -> Error failure
                | Ok(Some at) when atOrBefore at now && high = Int64.MaxValue -> Ok high
                | Ok(Some at) when atOrBefore at now ->
                    let width = high - firstSequence + 1L

                    let next =
                        if width > Int64.MaxValue - high then
                            Int64.MaxValue
                        else
                            high + width

                    findUpper high next
                | Ok _ -> lastDue low high

            match tryOccurrence schedule firstSequence with
            | Error failure -> Error failure
            | Ok None -> Ok None
            | Ok(Some firstAt) when not (atOrBefore firstAt now) -> Ok None
            | Ok(Some firstAt) ->
                let last =
                    if firstSequence = Int64.MaxValue then
                        Ok firstSequence
                    else
                        findUpper firstSequence (firstSequence + 1L)

                last
                |> Result.bind (fun lastSequence ->
                    tryOccurrence schedule lastSequence
                    |> Result.map (fun lastAt ->
                        let resolvedLast =
                            lastAt
                            |> Option.defaultWith (fun () ->
                                invalidOp "a due reminder range ended without an occurrence")

                        ReminderDueRange.tryCreate firstSequence lastSequence firstAt resolvedLast
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "a resolved reminder range is invalid: %A" failure))
                        |> Some))
