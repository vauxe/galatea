namespace Galatea.Runtime

open System
open System.IO
open Microsoft.Data.Sqlite
open Galatea.Core

/// Storage failure: callers must stop dispatch and preserve the original cause.
type StoreFailure(cause: exn) =
    inherit Exception("Store operation failed: " + cause.Message, cause)

type MessageReceipt =
    { input: InputId
      session: SessionId
      position: int64
      duplicate: bool }

module MessageReceipt =
    let internal duplicateIn transaction inputId meaning expectedSession mismatch =
        StoreRecords.query
            transaction
            "SELECT session_id, position, meaning_digest FROM inputs WHERE id = @id;"
            [ "@id", box (InputId.toText inputId) ]
            (fun reader ->
                let session = SessionId.tryParse (reader.GetString 0) |> Database.require

                if
                    reader.GetString 2 <> meaning
                    || (expectedSession |> Option.exists ((<>) session))
                then
                    invalidOp mismatch

                { input = inputId
                  session = session
                  position = reader.GetInt64 1
                  duplicate = true })
        |> List.tryHead

type MessageAdmission =
    { requestId: string
      selector: string
      requestedWorkdir: string option
      source: InputSource
      binding: SessionBinding
      content: AgentContent }

type Store internal (connection: SqliteConnection, ownership: FileStream) =
    let gate = obj ()
    let changed = Event<unit>()

    let contentGate = obj ()

    let mutable contentReadCache: ((ContentDigest * int64 * DateTime * DateTime) * byte[]) option =
        None

    let mutable executionLimits = ExecutionLimits.defaults
    let mutable checks = Set.empty
    let mutable childReportCursor = 0L, 0L

    let mutable contentFiles: System.Collections.Generic.IEnumerator<string> option =
        None

    member internal _.Changed = changed.Publish

    member internal _.WithContentLock(action) = lock contentGate action
    // Accessed only while holding the content lock; callers receive copied ranges.
    member internal _.ContentReadCache
        with get () = contentReadCache
        and set value = contentReadCache <- value

    member internal _.WithConnection(action) = lock gate (fun () -> action connection)

    // A scan hint, not ledger state. Reopening starts at the beginning, and
    // wrapping revisits any batch whose transaction did not commit.
    member internal _.ChildReportCursor
        with get () = lock gate (fun () -> childReportCursor)
        and set value = lock gate (fun () -> childReportCursor <- value)

    member internal _.Directory =
        Path.GetDirectoryName(connection.DataSource)
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "Store path has no directory.")

    member internal this.NextContentFiles(maximum: int) =
        let directory = Path.Combine(this.Directory, "content")

        lock gate (fun () ->
            if contentFiles.IsNone && Directory.Exists directory then
                contentFiles <- Some(Directory.EnumerateFileSystemEntries(directory).GetEnumerator())

            let result = ResizeArray<string>()
            let mutable scanning = true

            while scanning && result.Count < maximum do
                match contentFiles with
                | Some entries when entries.MoveNext() -> result.Add entries.Current
                | Some entries ->
                    entries.Dispose()
                    contentFiles <- None
                    scanning <- false
                | None -> scanning <- false

            List.ofSeq result)

    member internal _.TransactDispatch(body) =
        lock gate (fun () ->
            try
                let before = Database.scalar connection null "SELECT total_changes();" []
                use transaction = connection.BeginTransaction()

                let result =
                    body
                        { connection = connection
                          transaction = transaction
                          checks = checks
                          limits = executionLimits }

                transaction.Commit()

                if Database.scalar connection null "SELECT total_changes();" [] <> before then
                    changed.Trigger()

                Ok result
            with
            | :? DispatchException as failure -> Error failure.Error
            | :? SqliteException as failure -> raise (StoreFailure failure)
            | :? InvalidOperationException as failure -> Error(DispatchError.Rejected failure.Message)
            | :? System.Text.Json.JsonException as failure -> raise (StoreFailure failure))

    member internal this.Transact(body) =
        this.TransactDispatch(body) |> Result.mapError DispatchError.message

    member internal this.TransactDispatchWithContent(body) =
        this.WithContentLock(fun () -> this.TransactDispatch body)

    member internal this.TransactWithContent(body) =
        this.WithContentLock(fun () -> this.Transact body)

    member _.Configure(value) =
        if
            value.maxRunningCalls < 1
            || value.maxProviderTurns < 1
            || value.maxAttempts < 1
            || value.maxPendingInputs < 1
            || value.maxRootSessions < 1
            || value.maxSubagents < 1
            || value.maxOutputRepairs < 1
            || value.maxGoalContinuations < 1
            || value.maxOutputTokens < 1L
        then
            invalidArg "value" "Execution limits must be positive."

        executionLimits <- value

    member _.ConfigureChecks(names: Set<string>) =
        if
            names
            |> Set.exists (fun name -> String.IsNullOrWhiteSpace name || name.Length > 256)
        then
            invalidArg "names" "Check names must be nonempty and bounded."

        lock gate (fun () -> checks <- names)

    interface IDisposable with
        member _.Dispose() =
            lock contentGate (fun () ->
                contentReadCache <- None

                lock gate (fun () ->
                    contentFiles |> Option.iter (fun entries -> entries.Dispose())
                    connection.Dispose()
                    ownership.Dispose()))

module Store =
    /// Observe a Call owner's effective end state without acquiring executor ownership.
    let callOwnerEnded directory callId : Result<bool, string> =
        try
            use connection =
                new SqliteConnection(
                    SqliteConnectionStringBuilder(
                        DataSource = Path.Combine(directory, "agent.sqlite"),
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false,
                        DefaultTimeout = 1
                    )
                        .ToString()
                )

            connection.Open()
            use snapshot = connection.BeginTransaction(deferred = true)

            let transaction =
                { connection = connection
                  transaction = snapshot
                  checks = Set.empty
                  limits = ExecutionLimits.defaults }

            let owner =
                StoreRecords.query
                    transaction
                    "SELECT session_id FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText callId) ]
                    (fun reader -> SessionId.tryParse (reader.GetString 0) |> Database.require)
                |> List.tryHead
                |> Option.defaultWith (fun () -> invalidOp "Call owner is unavailable: Call not found.")

            Ok((StoreRecords.dispatchControlsIn transaction owner).ended)
        with failure ->
            Error failure.Message

    let tryOpenDirectory directory =
        try
            Directory.CreateDirectory directory |> ignore

            let ownership =
                try
                    Some(
                        new FileStream(
                            Path.Combine(directory, "agent.lock"),
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.None
                        )
                    )
                with :? IOException as error when
                    // Unix EAGAIN/EWOULDBLOCK, or Windows sharing/lock violation.
                    error.HResult = 11
                    || error.HResult = 35
                    || (error.HResult &&& 0xFFFF) = 32
                    || (error.HResult &&& 0xFFFF) = 33 ->
                    None

            match ownership with
            | None -> Ok None
            | Some ownership ->
                let database = Path.Combine(directory, "agent.sqlite")

                let connection =
                    new SqliteConnection(
                        SqliteConnectionStringBuilder(DataSource = database, Pooling = false).ToString()
                    )

                try
                    if not (File.Exists database) then
                        let staging = database + "." + Guid.NewGuid().ToString("N") + ".tmp"

                        try
                            do
                                use initial =
                                    new SqliteConnection(
                                        SqliteConnectionStringBuilder(DataSource = staging, Pooling = false).ToString()
                                    )

                                initial.Open()
                                Schema.create initial

                            File.Move(staging, database)
                        finally
                            if File.Exists staging then
                                File.Delete staging

                    connection.Open()
                    Schema.validate connection |> Database.require |> ignore
                    use command = connection.CreateCommand()

                    command.CommandText <-
                        "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;"

                    command.ExecuteNonQuery() |> ignore
                    Ok(Some(new Store(connection, ownership)))
                with failure ->
                    connection.Dispose()
                    ownership.Dispose()
                    Error failure.Message
        with failure ->
            Error failure.Message

    let openDirectory directory =
        match tryOpenDirectory directory with
        | Ok(Some store) -> Ok store
        | Ok None -> Error "Another backend owns this store."
        | Error detail -> Error detail
