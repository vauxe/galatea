namespace Galatea.Runtime

open System
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type RetentionDependency =
    | CurrentView
    | PendingEvent
    | OpenOperation
    | ActiveReminder
    | ModelCallContext
    | RecoveryRecord
    | RetainedReference

type RetentionBlocker =
    private
        { historyValue: HistoryId
          dependencyValue: RetentionDependency
          ownerValue: string }

module RetentionBlocker =
    let history blocker = blocker.historyValue
    let dependency blocker = blocker.dependencyValue
    let owner blocker = blocker.ownerValue

[<RequireQualifiedAccess>]
type RetentionFailure =
    | DetailNotAvailable of HistoryId
    | Dependency of RetentionBlocker

module internal Retention =

    let private blocker history dependency owner =
        Error(
            RetentionFailure.Dependency
                { historyValue = history
                  dependencyValue = dependency
                  ownerValue = owner }
        )

    let private tryText (connection: SqliteConnection) (transaction: SqliteTransaction) sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        match command.ExecuteScalar() with
        | :? string as value -> Some value
        | _ -> None

    let private detailPosition (connection: SqliteConnection) (transaction: SqliteTransaction) history =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT history_position, detail_kind FROM history WHERE history_id = @history_id;"

        command.Parameters.AddWithValue("@history_id", HistoryId.toText history)
        |> ignore

        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "validated history detail is missing"

        let position = reader.GetInt64 0
        let detailKind = reader.GetString 1

        if reader.Read() then
            invalidOp "history identity has duplicate rows"

        position, detailKind

    let private currentStateChange (connection: SqliteConnection) (transaction: SqliteTransaction) position =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT kind, target_identity, resulting_revision FROM state_changes WHERE history_position = @history_position;"

        command.Parameters.AddWithValue("@history_position", position) |> ignore
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let kind = reader.GetString 0
            let target = if reader.IsDBNull 1 then None else Some(reader.GetString 1)
            let revision = if reader.IsDBNull 2 then None else Some(reader.GetInt64 2)

            if reader.Read() then
                invalidOp "history position has duplicate state changes"

            Some(kind, target, revision)

    let private currentViewOwner nextViews position storedChange =
        if
            position = 1L
            && (nextViews |> CurrentViews.profile |> Profile.revision) = Revision.initial
        then
            Some "profile"
        else
            match storedChange with
            | Some("profile_replaced", None, Some revision) when
                nextViews |> CurrentViews.profile |> Profile.revision |> Revision.toInt64 = revision
                ->
                Some "profile"
            | Some(kind, Some identity, Some revision) when
                kind = "goal_created" || kind = "goal_revised" || kind = "goal_status_changed"
                ->
                let id =
                    GoalId.tryParse identity
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid retained goal identity: %A" failure))

                match CurrentViews.findGoal id nextViews with
                | Some goal when Goal.revision goal |> Revision.toInt64 = revision -> Some("goal:" + identity)
                | Some _
                | None -> None
            | Some(kind, Some identity, Some revision) when
                kind = "memory_created"
                || kind = "memory_revised"
                || kind = "memory_pin_changed"
                ->
                let id =
                    MemoryItemId.tryParse identity
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid retained memory identity: %A" failure))

                match CurrentViews.findMemory id nextViews with
                | Some memory when Memory.revision memory |> Revision.toInt64 = revision -> Some("memory:" + identity)
                | Some _
                | None -> None
            | Some _
            | None -> None

    let private evidenceReferences
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        history
        position
        evidence
        =
        evidence
        |> Evidence.references
        |> List.exists (function
            | EvidenceRef.History id -> id = history
            | EvidenceRef.Event event ->
                tryText
                    connection
                    transaction
                    "SELECT event_id FROM events WHERE event_id = @event_id AND accepted_history_position = @history_position;"
                    [ "@event_id", box (EventId.toText event); "@history_position", box position ]
                |> Option.isSome
            | EvidenceRef.Content _ -> false)

    let private retainedReferenceOwner connection transaction nextViews history position =
        let goalOwner =
            nextViews
            |> CurrentViews.goals
            |> List.tryPick (fun goal ->
                goal
                |> Goal.status
                |> GoalStatus.evidence
                |> Option.filter (evidenceReferences connection transaction history position)
                |> Option.map (fun _ -> "goal:" + (goal |> Goal.id |> GoalId.toText)))

        match goalOwner with
        | Some _ -> goalOwner
        | None ->
            nextViews
            |> CurrentViews.memories
            |> List.tryPick (fun memory ->
                memory
                |> Memory.body
                |> MemoryBody.evidence
                |> fun evidence ->
                    if evidenceReferences connection transaction history position evidence then
                        Some("memory:" + (memory |> Memory.id |> MemoryItemId.toText))
                    else
                        None)

    let private checkOne connection transaction currentCall currentEvent nextViews history =
        let position, detailKind = detailPosition connection transaction history

        if not (String.Equals(detailKind, "available", StringComparison.Ordinal)) then
            Error(RetentionFailure.DetailNotAvailable history)
        else
            match currentViewOwner nextViews position (currentStateChange connection transaction position) with
            | Some owner -> blocker history RetentionDependency.CurrentView owner
            | None ->
                match
                    tryText
                        connection
                        transaction
                        "SELECT e.event_id FROM action_changes c JOIN events e ON e.event_id = c.event_id WHERE c.history_position = @history_position AND e.status = 'pending' AND e.event_id <> @current_event ORDER BY e.admission_position LIMIT 1;"
                        [ "@history_position", box position
                          "@current_event", box (EventId.toText currentEvent) ]
                with
                | Some owner -> blocker history RetentionDependency.PendingEvent owner
                | None ->
                    match
                        tryText
                            connection
                            transaction
                            "SELECT a.action_id FROM actions a WHERE a.status = 'recorded' AND (a.history_position = @history_position OR EXISTS (SELECT 1 FROM action_changes c WHERE c.action_id = a.action_id AND c.history_position = @history_position)) ORDER BY a.action_id LIMIT 1;"
                            [ "@history_position", box position ]
                    with
                    | Some owner -> blocker history RetentionDependency.OpenOperation owner
                    | None ->
                        match
                            tryText
                                connection
                                transaction
                                "SELECT r.reminder_id FROM reminders r JOIN actions a ON a.action_id = r.creating_action_id WHERE r.status = 'active' AND a.history_position = @history_position ORDER BY r.reminder_position LIMIT 1;"
                                [ "@history_position", box position ]
                        with
                        | Some owner -> blocker history RetentionDependency.ActiveReminder owner
                        | None ->
                            match
                                tryText
                                    connection
                                    transaction
                                    "SELECT m.call_id FROM model_context_reads r JOIN model_calls m ON m.call_id = r.call_id WHERE r.target_kind = 'history' AND r.target_identity = @history_id AND m.status = 'recorded' AND m.call_id <> @current_call ORDER BY m.call_id LIMIT 1;"
                                    [ "@history_id", box (HistoryId.toText history)
                                      "@current_call", box (ModelCallId.toText currentCall) ]
                            with
                            | Some owner -> blocker history RetentionDependency.ModelCallContext owner
                            | None ->
                                match
                                    tryText
                                        connection
                                        transaction
                                        "SELECT a.action_id FROM actions a WHERE a.status IN ('authorized', 'open') AND (a.history_position = @history_position OR EXISTS (SELECT 1 FROM action_changes c WHERE c.action_id = a.action_id AND c.history_position = @history_position)) ORDER BY a.action_id LIMIT 1;"
                                        [ "@history_position", box position ]
                                with
                                | Some owner -> blocker history RetentionDependency.RecoveryRecord owner
                                | None ->
                                    match retainedReferenceOwner connection transaction nextViews history position with
                                    | Some owner -> blocker history RetentionDependency.RetainedReference owner
                                    | None -> Ok()

    let validateInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        currentCall
        currentEvent
        nextViews
        transition
        =
        let targets =
            transition
            |> ValidatedTransition.changes
            |> List.collect (
                AppliedStateChange.change
                >> function
                    | AppliedChange.HistoryDetailRetired details -> details |> List.map RetiredHistoryDetail.id
                    | _ -> []
            )

        let rec validate =
            function
            | [] -> Ok()
            | history :: tail ->
                match checkOne connection transaction currentCall currentEvent nextViews history with
                | Ok() -> validate tail
                | Error failure -> Error failure

        validate targets
