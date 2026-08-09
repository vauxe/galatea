namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal SubagentReads =

    open SubagentStore

    let private read limits agent action subagent selector =
        protect action subagent (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)
            let result = selector connection transaction
            transaction.Commit()
            Ok result)

    let openSubagent limits agent subagentId =
        read limits agent None (Some subagentId) (fun connection transaction ->
            load limits connection transaction subagentId
            |> Option.defaultWith (fun () -> abort None (Some subagentId) SubagentFailure.Missing))

    let tryOpenByStartAction limits agent actionId =
        read limits agent (Some actionId) None (fun connection transaction ->
            loadByStartAction limits connection transaction actionId)

    let tryCommand limits agent actionId =
        read limits agent (Some actionId) None (fun connection transaction ->
            loadCommand limits connection transaction actionId)

    let history stateLimits limits agent subagentId =
        protect None (Some subagentId) (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)

            let subagent =
                load limits connection transaction subagentId
                |> Option.defaultWith (fun () -> abort None (Some subagentId) SubagentFailure.Missing)

            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT history_id FROM history WHERE thread_id = @thread_id ORDER BY history_position LIMIT @limit;"

            Rows.parameter
                command
                "@thread_id"
                (subagent |> Subagent.childThread |> ThreadContext.id |> ThreadId.toText)

            Rows.parameter command "@limit" (SubagentLimits.maximumHistoryItems limits + 1)
            use reader = command.ExecuteReader()
            let ids = ResizeArray<HistoryId>()

            while reader.Read() do
                ids.Add(
                    HistoryId.tryParse (reader.GetString(0))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "stored subagent history identity is invalid: %A" failure))
                )

            reader.Close()

            if ids.Count > SubagentLimits.maximumHistoryItems limits then
                abort None (Some subagentId) SubagentFailure.HistoryLimitExceeded

            let result =
                ids
                |> Seq.map (fun historyId ->
                    State.loadHistoryInTransaction stateLimits agent connection transaction historyId
                    |> Option.defaultWith (fun () -> invalidOp "selected subagent history is missing"))
                |> List.ofSeq

            transaction.Commit()
            Ok result)

    let tryPendingEvent stateLimits limits agent subagentId =
        protect None (Some subagentId) (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)

            let subagent =
                load limits connection transaction subagentId
                |> Option.defaultWith (fun () -> abort None (Some subagentId) SubagentFailure.Missing)

            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT event_id FROM events WHERE thread_id = @thread_id AND status = 'pending' ORDER BY admission_position LIMIT 1;"

            Rows.parameter
                command
                "@thread_id"
                (subagent |> Subagent.childThread |> ThreadContext.id |> ThreadId.toText)

            let value = command.ExecuteScalar()

            let result =
                match value with
                | :? string as eventText ->
                    let eventId =
                        EventId.tryParse eventText
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "stored subagent pending event is invalid: %A" failure))

                    match State.loadInTransaction stateLimits agent connection transaction eventId with
                    | Ok pending -> Some(PendingState.event pending)
                    | Error failure -> invalidOp (sprintf "stored subagent pending event cannot be opened: %A" failure)
                | _ -> None

            transaction.Commit()
            Ok result)
