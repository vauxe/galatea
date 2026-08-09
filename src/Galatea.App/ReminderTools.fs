namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal ReminderTools =

    let internal reminderImplementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-remind-v1")
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the remind implementation: %A" failure))

    let internal cancellationImplementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-cancel-reminder-v1")
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the cancel-reminder implementation: %A" failure))

    let private singleText = ToolJson.singleText "state tool"
    let private unknownField = ToolJson.unknownField
    let private required = ToolJson.required "reminder tool"
    let private stringValue = ToolJson.stringValue ""
    let private integer64 = ToolJson.integer64 ""
    let private integer32 = ToolJson.integer32 ""
    let private optional = ToolJson.optional

    let private enumValue name choices (value: JsonElement) =
        stringValue name value
        |> Result.bind (fun text ->
            choices
            |> List.tryPick (fun (expected, mapped) ->
                if String.Equals(text, expected, StringComparison.Ordinal) then
                    Some mapped
                else
                    None)
            |> function
                | Some mapped -> Ok mapped
                | None -> Error(sprintf "reminder field '%s' has an unsupported value" name))

    let private calendarRequest (root: JsonElement) =
        let allowed =
            Set.ofList [ "kind"; "first_local"; "time_zone"; "months"; "days"; "skipped"; "repeated" ]

        match unknownField allowed root with
        | Some field -> Error(sprintf "calendar reminder does not accept field '%s'" field)
        | None ->
            match
                required "first_local" root |> Result.bind (stringValue "first_local"),
                required "time_zone" root |> Result.bind (stringValue "time_zone"),
                required "months" root |> Result.bind (integer32 "months"),
                required "days" root |> Result.bind (integer32 "days"),
                required "skipped" root
                |> Result.bind (
                    enumValue
                        "skipped"
                        [ "offset_before", ReminderSkippedTimeResolution.OffsetBefore
                          "offset_after", ReminderSkippedTimeResolution.OffsetAfter ]
                ),
                required "repeated" root
                |> Result.bind (
                    enumValue
                        "repeated"
                        [ "earlier", ReminderRepeatedTimeResolution.Earlier
                          "later", ReminderRepeatedTimeResolution.Later ]
                )
            with
            | Ok localText, Ok timeZone, Ok months, Ok days, Ok skipped, Ok repeated ->
                let mutable local = DateTime.MinValue

                if
                    not (
                        DateTime.TryParseExact(
                            localText,
                            "yyyy-MM-dd'T'HH:mm:ss.fff",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            &local
                        )
                    )
                then
                    Error "calendar field 'first_local' must use yyyy-MM-ddTHH:mm:ss.fff without an offset"
                else
                    match ReminderCalendarStep.tryCreate months days with
                    | Error failure -> Error(sprintf "calendar step is invalid: %A" failure)
                    | Ok step ->
                        ReminderCalendarRule.tryCreate
                            (DateTime.SpecifyKind(local, DateTimeKind.Unspecified))
                            timeZone
                            step
                            skipped
                            repeated
                        |> Result.map ReminderScheduleRequest.Calendar
                        |> Result.mapError (fun failure -> sprintf "calendar rule is invalid: %A" failure)
            | Error failure, _, _, _, _, _
            | _, Error failure, _, _, _, _
            | _, _, Error failure, _, _, _
            | _, _, _, Error failure, _, _
            | _, _, _, _, Error failure, _
            | _, _, _, _, _, Error failure -> Error failure

    let private scheduleRequest (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            Error "reminder field 'schedule' must be an object"
        else
            match required "kind" value |> Result.bind (stringValue "kind") with
            | Error failure -> Error failure
            | Ok kind when String.Equals(kind, "absolute", StringComparison.Ordinal) ->
                match unknownField (Set.ofList [ "kind"; "at" ]) value with
                | Some field -> Error(sprintf "absolute reminder does not accept field '%s'" field)
                | None ->
                    required "at" value
                    |> Result.bind (integer64 "at")
                    |> Result.map (Instant >> ReminderScheduleRequest.Absolute)
            | Ok kind when String.Equals(kind, "relative", StringComparison.Ordinal) ->
                match unknownField (Set.ofList [ "kind"; "after_ms" ]) value with
                | Some field -> Error(sprintf "relative reminder does not accept field '%s'" field)
                | None ->
                    required "after_ms" value
                    |> Result.bind (integer64 "after_ms")
                    |> Result.map ReminderScheduleRequest.Relative
            | Ok kind when String.Equals(kind, "elapsed", StringComparison.Ordinal) ->
                match unknownField (Set.ofList [ "kind"; "every_ms" ]) value with
                | Some field -> Error(sprintf "elapsed reminder does not accept field '%s'" field)
                | None ->
                    required "every_ms" value
                    |> Result.bind (integer64 "every_ms")
                    |> Result.map ReminderScheduleRequest.Elapsed
            | Ok kind when String.Equals(kind, "calendar", StringComparison.Ordinal) -> calendarRequest value
            | Ok _ -> Error "reminder schedule kind is unsupported"

    let private parseRemind limits input =
        let payloadLimits = ReminderLimits.payloadContent limits

        singleText input
        |> Result.bind (MachineJson.parseObject "remind arguments")
        |> Result.bind (fun root ->
            match unknownField (Set.ofList [ "content"; "schedule" ]) root with
            | Some field -> Error(sprintf "remind does not accept field '%s'" field)
            | None ->
                match
                    required "content" root |> Result.bind (stringValue "content"),
                    required "schedule" root |> Result.bind scheduleRequest
                with
                | Ok text, Ok schedule ->
                    ExactText.tryCreate payloadLimits.maxInlineUtf8Bytes text
                    |> Result.mapError (fun failure -> sprintf "reminder content is invalid: %A" failure)
                    |> Result.bind (fun exact ->
                        StateContent.tryCreate payloadLimits [ AgentContent.Text exact ]
                        |> Result.mapError (fun failure -> sprintf "reminder content is invalid: %A" failure))
                    |> Result.map (fun content -> schedule, content)
                | Error failure, _
                | _, Error failure -> Error failure)

    let private parseCancellation input =
        singleText input
        |> Result.bind (MachineJson.parseObject "cancel_reminder arguments")
        |> Result.bind (fun root ->
            match unknownField (Set.singleton "reminder_id") root with
            | Some field -> Error(sprintf "cancel_reminder does not accept field '%s'" field)
            | None ->
                required "reminder_id" root
                |> Result.bind (stringValue "reminder_id")
                |> Result.bind (fun value ->
                    ReminderId.tryParse value
                    |> Result.mapError (fun _ -> "cancel_reminder field 'reminder_id' is invalid")))

    let private resultContent maximum contentLimits value =
        ToolResult.text maximum contentLimits "{\"status\":\"unavailable\"}" value

    let private diagnostic = ToolResult.diagnostic

    let private commandResult maximum contentLimits result =
        let status =
            match ReminderCommandResult.outcome result with
            | ReminderCommandOutcome.Created -> "created"
            | ReminderCommandOutcome.Cancelled -> "cancelled"
            | ReminderCommandOutcome.AlreadyInactive -> "already_inactive"

        JsonSerializer.Serialize
            {| reminder_id = ReminderCommandResult.reminder result |> ReminderId.toText
               status = status |}
        |> resultContent maximum contentLimits

    let private reminderResult maximum contentLimits reminder status =
        JsonSerializer.Serialize
            {| reminder_id = Reminder.id reminder |> ReminderId.toText
               status = status |}
        |> resultContent maximum contentLimits

    let private uncertain =
        function
        | ReminderFailure.CorruptStore _
        | ReminderFailure.StorageFailure _ -> true
        | _ -> false

    let private reconcile maximum contentLimits dispatcher request (_: CancellationToken) =
        task {
            let action = request |> ToolRecoveryRequest.attempt |> ActionAttempt.action

            match Reminders.tryCommandResult dispatcher action with
            | Ok(Some result) ->
                return
                    ToolReconciliation.ProvenStopped(
                        commandResult maximum contentLimits result,
                        Some ResourceUsage.zero
                    )
            | Ok None ->
                return
                    ToolReconciliation.ProvenStopped(
                        diagnostic maximum contentLimits "not_applied" "the atomic command journal has no effect",
                        Some ResourceUsage.zero
                    )
            | Error failure ->
                return
                    ToolReconciliation.StillUnknown(
                        Some(diagnostic maximum contentLimits "recovery_pending" (sprintf "%A" failure.reason)),
                        Some ResourceUsage.zero
                    )
        }

    let internal remindAdapter limits maximum contentLimits dispatcher clock =
        let prepare input =
            match parseRemind limits input with
            | Error failure -> Error(diagnostic maximum contentLimits "refused" failure)
            | Ok(scheduleRequest, reminderContent) ->
                Ok(fun request (_: CancellationToken) ->
                    task {
                        let createdAt = clock ()

                        match ReminderSchedule.resolve createdAt scheduleRequest with
                        | Error failure ->
                            return
                                ToolInvocation.Refused(
                                    diagnostic maximum contentLimits "refused" (sprintf "%A" failure),
                                    Some ResourceUsage.zero
                                )
                        | Ok schedule ->
                            let creation: ReminderCreation =
                                { schedule = schedule
                                  content = reminderContent
                                  createdAt = createdAt }

                            match
                                Reminders.create limits dispatcher (ToolInvocationRequest.attempt request) creation
                            with
                            | Ok result ->
                                let status =
                                    match ReminderCreateResult.disposition result with
                                    | ReminderWriteDisposition.Created -> "created"
                                    | ReminderWriteDisposition.Existing -> "existing"

                                return
                                    ToolInvocation.Completed(
                                        reminderResult
                                            maximum
                                            contentLimits
                                            (ReminderCreateResult.reminder result)
                                            status,
                                        Some ResourceUsage.zero
                                    )
                            | Error failure when uncertain failure.reason ->
                                return
                                    ToolInvocation.Uncertain(
                                        diagnostic maximum contentLimits "uncertain" (sprintf "%A" failure.reason),
                                        Some ResourceUsage.zero
                                    )
                            | Error failure ->
                                return
                                    ToolInvocation.Refused(
                                        diagnostic maximum contentLimits "refused" (sprintf "%A" failure.reason),
                                        Some ResourceUsage.zero
                                    )
                    })

        ToolAdapter.create reminderImplementation prepare (reconcile maximum contentLimits dispatcher)

    let internal cancellationAdapter limits maximum contentLimits dispatcher clock =
        let prepare input =
            match parseCancellation input with
            | Error failure -> Error(diagnostic maximum contentLimits "refused" failure)
            | Ok reminderId ->
                Ok(fun request (_: CancellationToken) ->
                    task {
                        match
                            Reminders.cancel
                                limits
                                dispatcher
                                (ToolInvocationRequest.attempt request)
                                reminderId
                                (clock ())
                        with
                        | Ok result ->
                            let status =
                                match ReminderCancellationResult.outcome result with
                                | ReminderCancellationOutcome.Cancelled -> "cancelled"
                                | ReminderCancellationOutcome.AlreadyInactive -> "already_inactive"

                            return
                                ToolInvocation.Completed(
                                    reminderResult
                                        maximum
                                        contentLimits
                                        (ReminderCancellationResult.reminder result)
                                        status,
                                    Some ResourceUsage.zero
                                )
                        | Error failure when uncertain failure.reason ->
                            return
                                ToolInvocation.Uncertain(
                                    diagnostic maximum contentLimits "uncertain" (sprintf "%A" failure.reason),
                                    Some ResourceUsage.zero
                                )
                        | Error failure ->
                            return
                                ToolInvocation.Refused(
                                    diagnostic maximum contentLimits "refused" (sprintf "%A" failure.reason),
                                    Some ResourceUsage.zero
                                )
                    })

        ToolAdapter.create cancellationImplementation prepare (reconcile maximum contentLimits dispatcher)
