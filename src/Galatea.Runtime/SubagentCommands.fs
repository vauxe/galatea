namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal SubagentCommands =

    open SubagentStore

    let steer limits dispatcher attempt subagentId content recordedAt =
        let actionId = ActionAttempt.action attempt

        withDispatcher dispatcher (Some actionId) (Some subagentId) (fun agent ->
            protect (Some actionId) (Some subagentId) (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)
                ensureCurrent dispatcher (Some actionId) (Some subagentId) connection transaction

                let _, actionStatus =
                    actionContext dispatcher agent (Some actionId) (Some subagentId) connection transaction attempt

                match loadCommand limits connection transaction actionId with
                | Some existing ->
                    if
                        SubagentCommand.kind existing <> SubagentCommandKind.Steer
                        || SubagentCommand.subagent existing <> subagentId
                        || SubagentCommand.content existing <> Some content
                    then
                        abort (Some actionId) (Some subagentId) SubagentFailure.CommandConflict

                    transaction.Commit()
                    Ok(SubagentCommandResult.create existing SubagentWriteDisposition.Existing)
                | None ->
                    if not (String.Equals(actionStatus, "authorized", StringComparison.Ordinal)) then
                        abort (Some actionId) (Some subagentId) SubagentFailure.ActionNotAuthorized

                    let subagent =
                        load limits connection transaction subagentId
                        |> Option.defaultWith (fun () ->
                            abort (Some actionId) (Some subagentId) SubagentFailure.Missing)

                    let contentId = validateContent limits agent connection transaction content

                    let outcome, eventId =
                        if Subagent.status subagent = SubagentStatus.Running then
                            let occurrence: EventOccurrence =
                                { upstreamIdentity =
                                    UpstreamIdentity.tryCreate ("steer:" + ActionId.toText actionId)
                                    |> Result.defaultWith (fun failure ->
                                        invalidOp (sprintf "invalid subagent steer identity: %A" failure))
                                  thread = subagent |> Subagent.childThread |> ThreadContext.id
                                  source = eventSource subagentId
                                  kind = EventKind.Continuation
                                  content = StateContent.content content
                                  admittedAt = recordedAt }

                            match
                                Admission.admitInTransaction
                                    (SubagentLimits.admission limits)
                                    agent
                                    connection
                                    transaction
                                    occurrence
                            with
                            | Ok result ->
                                SubagentCommandOutcome.Accepted,
                                Some(result |> AdmissionResult.event |> AgentEvent.id)
                            | Error failure ->
                                abort (Some actionId) (Some subagentId) (SubagentFailure.Admission failure.reason)
                        else
                            SubagentCommandOutcome.Inactive, None

                    retain
                        limits
                        (Some actionId)
                        (Some subagentId)
                        connection
                        transaction
                        (384L + contentUnits content)

                    insertCommand
                        connection
                        transaction
                        actionId
                        subagentId
                        SubagentCommandKind.Steer
                        outcome
                        (Some contentId)
                        eventId
                        recordedAt

                    let command =
                        loadCommand limits connection transaction actionId
                        |> Option.defaultWith (fun () -> invalidOp "recorded subagent steer command is missing")

                    transaction.Commit()
                    Ok(SubagentCommandResult.create command SubagentWriteDisposition.Created)))

    let cancel limits dispatcher attempt subagentId recordedAt =
        let actionId = ActionAttempt.action attempt

        withDispatcher dispatcher (Some actionId) (Some subagentId) (fun agent ->
            protect (Some actionId) (Some subagentId) (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)
                ensureCurrent dispatcher (Some actionId) (Some subagentId) connection transaction

                let _, actionStatus =
                    actionContext dispatcher agent (Some actionId) (Some subagentId) connection transaction attempt

                match loadCommand limits connection transaction actionId with
                | Some existing ->
                    if
                        SubagentCommand.kind existing <> SubagentCommandKind.Cancel
                        || SubagentCommand.subagent existing <> subagentId
                    then
                        abort (Some actionId) (Some subagentId) SubagentFailure.CommandConflict

                    transaction.Commit()
                    Ok(SubagentCommandResult.create existing SubagentWriteDisposition.Existing)
                | None ->
                    if not (String.Equals(actionStatus, "authorized", StringComparison.Ordinal)) then
                        abort (Some actionId) (Some subagentId) SubagentFailure.ActionNotAuthorized

                    let subagent =
                        load limits connection transaction subagentId
                        |> Option.defaultWith (fun () ->
                            abort (Some actionId) (Some subagentId) SubagentFailure.Missing)

                    let outcome =
                        match Subagent.status subagent with
                        | SubagentStatus.Running ->
                            let updated =
                                Rows.execute
                                    connection
                                    transaction
                                    "UPDATE subagents SET status = 'cancel_requested', cancel_requested_at = @recorded_at WHERE subagent_id = @subagent_id AND status = 'running';"
                                    [ "@recorded_at", box (instantValue recordedAt)
                                      "@subagent_id", box (SubagentId.toText subagentId) ]

                            if updated <> 1 then
                                abort (Some actionId) (Some subagentId) SubagentFailure.CommandConflict

                            SubagentCommandOutcome.Accepted
                        | SubagentStatus.CancelRequested -> SubagentCommandOutcome.Accepted
                        | SubagentStatus.Completed
                        | SubagentStatus.Failed
                        | SubagentStatus.Lost
                        | SubagentStatus.Cancelled -> SubagentCommandOutcome.Inactive

                    retain limits (Some actionId) (Some subagentId) connection transaction 384L

                    insertCommand
                        connection
                        transaction
                        actionId
                        subagentId
                        SubagentCommandKind.Cancel
                        outcome
                        None
                        None
                        recordedAt

                    let command =
                        loadCommand limits connection transaction actionId
                        |> Option.defaultWith (fun () -> invalidOp "recorded subagent cancel command is missing")

                    transaction.Commit()
                    Ok(SubagentCommandResult.create command SubagentWriteDisposition.Created)))

    let finish limits dispatcher subagentId kind content recordedAt =
        withDispatcher dispatcher None (Some subagentId) (fun agent ->
            protect None (Some subagentId) (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)
                ensureCurrent dispatcher None (Some subagentId) connection transaction

                let subagent =
                    load limits connection transaction subagentId
                    |> Option.defaultWith (fun () -> abort None (Some subagentId) SubagentFailure.Missing)

                match Subagent.terminal subagent with
                | Some(storedKind, storedContent, _) ->
                    if storedKind <> kind || storedContent <> content then
                        abort None (Some subagentId) SubagentFailure.CommandConflict

                    transaction.Commit()
                    Ok(SubagentTerminalResult.create subagent SubagentWriteDisposition.Existing)
                | None ->
                    if
                        recordedAt < Subagent.createdAt subagent
                        || (kind = SubagentTerminalKind.Cancelled
                            && Subagent.status subagent <> SubagentStatus.CancelRequested)
                        || (kind <> SubagentTerminalKind.Cancelled
                            && Subagent.status subagent = SubagentStatus.CancelRequested)
                    then
                        abort None (Some subagentId) SubagentFailure.InvalidTerminal

                    let contentId = validateContent limits agent connection transaction content
                    retain limits None (Some subagentId) connection transaction (384L + contentUnits content)
                    let status = terminalText kind

                    let updated =
                        Rows.execute
                            connection
                            transaction
                            "UPDATE subagents SET status = @status, terminal_kind = @status, terminal_content_id = @content_id, terminal_at = @recorded_at WHERE subagent_id = @subagent_id AND status IN ('running', 'cancel_requested') AND terminal_kind IS NULL;"
                            [ "@status", box status
                              "@content_id", box contentId
                              "@recorded_at", box (instantValue recordedAt)
                              "@subagent_id", box (SubagentId.toText subagentId) ]

                    if updated <> 1 then
                        abort None (Some subagentId) SubagentFailure.CommandConflict

                    let finished =
                        load limits connection transaction subagentId
                        |> Option.defaultWith (fun () -> invalidOp "finished subagent is missing")

                    transaction.Commit()
                    Ok(SubagentTerminalResult.create finished SubagentWriteDisposition.Created)))
