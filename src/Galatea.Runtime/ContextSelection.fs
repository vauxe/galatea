namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type ContextSelectionLimit = | HistoryCandidates

[<RequireQualifiedAccess>]
type ContextSelectionLimitsError = Invalid of ContextSelectionLimit

type ContextSelectionLimits = private ContextSelectionLimits of int

module ContextSelectionLimits =

    let tryCreate maximumHistoryCandidates =
        if maximumHistoryCandidates < 0 || maximumHistoryCandidates >= Int32.MaxValue then
            Error(ContextSelectionLimitsError.Invalid ContextSelectionLimit.HistoryCandidates)
        else
            Ok(ContextSelectionLimits maximumHistoryCandidates)

    let maximumHistoryCandidates (ContextSelectionLimits value) = value

[<RequireQualifiedAccess>]
type ContextSelectionFailure =
    | MissingThread
    | InvalidContentReference of ContentFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type ContextSelectionError = { reason: ContextSelectionFailure }

module ContextSelection =

    let private error reason = Error { reason = reason }

    let private page maximum kind candidates remainder =
        CandidatePage.tryCreate maximum kind candidates remainder
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "runtime produced an invalid context candidate page: %A" failure))

    let private historyRemainder count first last =
        if count = 0L then
            None
        else
            let firstReference = CandidateRef.History first
            let lastReference = CandidateRef.History last

            CandidateRemainder.tryCreate count firstReference lastReference (ContextContinuation.At firstReference)
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "runtime produced an invalid history remainder: %A" failure))
            |> Some

    let private historyIdentity (connection: SqliteConnection) (transaction: SqliteTransaction) sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            Rows.parameter command name value

        match command.ExecuteScalar() with
        | :? string as value ->
            HistoryId.tryParse value
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored context history identity is invalid: %A" failure))
            |> Some
        | _ -> None

    let private historyPage
        limits
        stateLimits
        agent
        thread
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        =
        let threadIdentity = ThreadId.toText thread

        let count =
            Rows.scalarInt64
                connection
                transaction
                "SELECT history_count FROM threads WHERE thread_id = @thread_id;"
                [ "@thread_id", box threadIdentity ]

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT history_id, history_position FROM history WHERE thread_id = @thread_id ORDER BY history_position DESC LIMIT @limit;"

        Rows.parameter command "@thread_id" threadIdentity
        Rows.parameter command "@limit" (ContextSelectionLimits.maximumHistoryCandidates limits)
        use reader = command.ExecuteReader()
        let latest = ResizeArray<HistoryId * int64>()

        while reader.Read() do
            let id =
                HistoryId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored context history identity is invalid: %A" failure))

            latest.Add(id, reader.GetInt64(1))

        let selected = latest |> List.ofSeq |> List.rev
        let selectedCount = int64 selected.Length

        if selectedCount > count then
            invalidOp "stored thread history count is smaller than its selected window"

        let omittedCount = count - selectedCount

        let remainder =
            if omittedCount = 0L then
                None
            else
                let first =
                    historyIdentity
                        connection
                        transaction
                        "SELECT history_id FROM history WHERE thread_id = @thread_id ORDER BY history_position LIMIT 1;"
                        [ "@thread_id", box threadIdentity ]
                    |> Option.defaultWith (fun () -> invalidOp "stored thread history count has no first record")

                let last =
                    match selected with
                    | (_, firstSelectedPosition) :: _ ->
                        historyIdentity
                            connection
                            transaction
                            "SELECT history_id FROM history WHERE thread_id = @thread_id AND history_position < @selected_position ORDER BY history_position DESC LIMIT 1;"
                            [ "@thread_id", box threadIdentity
                              "@selected_position", box firstSelectedPosition ]
                    | [] ->
                        historyIdentity
                            connection
                            transaction
                            "SELECT history_id FROM history WHERE thread_id = @thread_id ORDER BY history_position DESC LIMIT 1;"
                            [ "@thread_id", box threadIdentity ]
                    |> Option.defaultWith (fun () -> invalidOp "stored thread history count has no last omitted record")

                historyRemainder omittedCount first last

        let candidates =
            selected
            |> List.map (fun (id, _) ->
                State.loadHistoryInTransaction stateLimits agent connection transaction id
                |> Option.defaultWith (fun () -> invalidOp "selected context history disappeared")
                |> ContextCandidate.History)

        Ok(page (ContextSelectionLimits.maximumHistoryCandidates limits) CandidateKind.History candidates remainder)

    let read limits stateLimits policy agent thread =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)

            let threadExists =
                (Rows.scalarInt64
                    connection
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM threads WHERE thread_id = @thread_id AND agent_id = @agent_id);"
                    [ "@thread_id", box (ThreadId.toText thread)
                      "@agent_id", box (AgentId.toText (Agent.id agent)) ]) = 1L

            if not threadExists then
                error ContextSelectionFailure.MissingThread
            else
                match State.loadCurrentViewsInTransaction stateLimits agent connection transaction with
                | Error failure -> error (ContextSelectionFailure.InvalidContentReference failure)
                | Ok views ->
                    match historyPage limits stateLimits agent thread connection transaction with
                    | Error failure -> error failure
                    | Ok history ->
                        let goals =
                            views
                            |> CurrentViews.goals
                            |> List.map ContextCandidate.Goal
                            |> fun candidates -> page candidates.Length CandidateKind.Goal candidates None

                        let memories =
                            views
                            |> CurrentViews.memories
                            |> List.map ContextCandidate.Memory
                            |> fun candidates -> page candidates.Length CandidateKind.Memory candidates None

                        let byKind =
                            Map.ofList
                                [ CandidateKind.Goal, goals
                                  CandidateKind.History, history
                                  CandidateKind.Memory, memories ]

                        let pages =
                            policy |> SelectionPolicy.kinds |> List.map (fun kind -> Map.find kind byKind)

                        transaction.Commit()
                        Ok pages
        with
        | :? InvalidOperationException as failure -> error (ContextSelectionFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error (ContextSelectionFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error (ContextSelectionFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error (ContextSelectionFailure.StorageFailure failure.Message)
