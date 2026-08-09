namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type ContinuationFailure =
    | Dispatcher of DispatcherFailure
    | MissingAction
    | InvalidAction
    | Admission of AdmissionFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type ContinuationError =
    { actionId: ActionId
      reason: ContinuationFailure }

module Continuation =

    let private error actionId reason =
        Error { actionId = actionId; reason = reason }

    let private source =
        EventSource.tryCreate "runtime" "continuation" None
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "runtime continuation source is invalid: %A" failure))

    let dispatch limits dispatcher admittedAt actionId =
        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> error actionId (ContinuationFailure.Dispatcher failure.reason)
        | Ok operationLease ->
            use _operationLease = operationLease

            try
                let agent = Dispatcher.agent dispatcher

                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)

                if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
                    error actionId (ContinuationFailure.Dispatcher DispatcherFailure.NotActive)
                else
                    use command = connection.CreateCommand()
                    command.Transaction <- transaction

                    command.CommandText <-
                        "SELECT a.thread_id, a.content_id, a.intent_kind, a.status, e.reply_adapter, e.reply_channel, e.reply_principal, e.reply_assurance FROM actions a JOIN events e ON e.event_id = a.event_id WHERE a.action_id = @action_id;"

                    Rows.parameter command "@action_id" (ActionId.toText actionId)
                    use reader = command.ExecuteReader()

                    if not (reader.Read()) then
                        error actionId ContinuationFailure.MissingAction
                    else
                        let threadText = reader.GetString(0)
                        let contentId = reader.GetString(1)
                        let kind = reader.GetString(2)
                        let status = reader.GetString(3)

                        let replyPrincipal =
                            if reader.IsDBNull(6) then
                                None
                            else
                                AuthenticatedPrincipal.tryCreate (reader.GetString(6)) (reader.GetString(7))
                                |> Result.defaultWith (fun failure ->
                                    invalidOp (sprintf "stored continuation reply principal is invalid: %A" failure))
                                |> Some

                        let replyDestination =
                            EventSource.tryCreate (reader.GetString(4)) (reader.GetString(5)) replyPrincipal
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "stored continuation reply destination is invalid: %A" failure))

                        if reader.Read() then
                            invalidOp "continuation action identity has duplicate rows"

                        reader.Close()

                        if
                            not (String.Equals(kind, "internal_continuation", StringComparison.Ordinal))
                            || (not (String.Equals(status, "recorded", StringComparison.Ordinal))
                                && not (String.Equals(status, "settled", StringComparison.Ordinal)))
                        then
                            error actionId ContinuationFailure.InvalidAction
                        else
                            let thread =
                                ThreadId.tryParse threadText
                                |> Result.defaultWith (fun failure ->
                                    invalidOp (sprintf "stored continuation thread is invalid: %A" failure))

                            let content =
                                Rows.loadContent connection transaction (AdmissionLimits.content limits) contentId

                            let upstream =
                                UpstreamIdentity.tryCreate (ActionId.toText actionId)
                                |> Result.defaultWith (fun failure ->
                                    invalidOp (sprintf "continuation upstream identity is invalid: %A" failure))

                            let occurrence =
                                { upstreamIdentity = upstream
                                  thread = thread
                                  source = source
                                  kind = EventKind.Continuation
                                  content = content
                                  admittedAt = admittedAt }

                            match
                                Admission.admitInTransactionWithReplyDestination
                                    limits
                                    agent
                                    connection
                                    transaction
                                    occurrence
                                    replyDestination
                            with
                            | Error failure -> error actionId (ContinuationFailure.Admission failure.reason)
                            | Ok admitted ->
                                let updated =
                                    Rows.execute
                                        connection
                                        transaction
                                        "UPDATE actions SET status = 'settled' WHERE action_id = @action_id AND status = 'recorded';"
                                        [ "@action_id", box (ActionId.toText actionId) ]

                                if updated = 0 && not (String.Equals(status, "settled", StringComparison.Ordinal)) then
                                    invalidOp "continuation action changed while dispatching"

                                if updated = 1 then
                                    CurrentInputs.removeOpenOperationInTransaction connection transaction actionId

                                transaction.Commit()
                                Ok(AdmissionResult.event admitted)
            with
            | :? InvalidOperationException as failure ->
                error actionId (ContinuationFailure.CorruptStore failure.Message)
            | :? SqliteException as failure -> error actionId (ContinuationFailure.StorageFailure failure.Message)
            | :? IOException as failure -> error actionId (ContinuationFailure.StorageFailure failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error actionId (ContinuationFailure.StorageFailure failure.Message)
