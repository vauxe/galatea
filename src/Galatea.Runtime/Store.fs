namespace Galatea.Runtime

open System
open System.IO
open System.Collections.Generic
open Microsoft.Data.Sqlite
open Galatea.Core

type EntryReceipt =
    { entry: EntryId
      session: SessionId
      position: int64
      duplicate: bool }

module EntryReceipt =
    let internal duplicateIn transaction inputId meaning expectedSession mismatch =
        StoreRecords.query
            transaction
            "SELECT session_id, position, meaning_digest FROM entries WHERE id = @id;"
            [ "@id", box (EntryId.toText inputId) ]
            (fun reader ->
                let session =
                    SessionId.tryParse (reader.GetString 0)
                    |> Result.mapError _.Message
                    |> Stored.corruptOnError

                if
                    reader.GetString 2 <> meaning
                    || (expectedSession |> Option.exists ((<>) session))
                then
                    Dispatch.reject mismatch

                { entry = inputId
                  session = session
                  position = reader.GetInt64 1
                  duplicate = true })
        |> List.tryHead

type MessageAdmission =
    { requestId: string
      selector: string
      requestedWorkdir: string option
      binding: SessionBinding
      content: AgentContent }

type Store internal (connection: SqliteConnection, ownership: FileStream) =
    let gate = obj ()
    let changed = ChangeSignal()
    let mutable changeVersion = 0L
    let mutable stopping = false
    let mutable providerCalls = Set.empty<CallId>

    let contentGate = obj ()
    let mutable contentCaptures = 0
    let mutable maximumContentBytes: int64 option = None
    let captures = ContentCaptureState()

    let contentFiles = new ContentFileState()

    let mutable executionLimits = ExecutionLimits.defaults
    let mutable childReportCursor = 0L, 0L


    let startupPosition =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT next_position FROM metadata WHERE id = 1;"
        command.ExecuteScalar() :?> int64

    // Capture only unfinished work that predates this store owner.
    let mutable startupRoots =
        use snapshot = connection.BeginTransaction(deferred = true)

        StoreRecords.unfinishedRootsIn
            { connection = connection
              transaction = snapshot
              limits = executionLimits
              providerCalls = providerCalls
              stopping = false }

    /// Close admission for this host. Observation and cleanup writes remain available.
    member _.StopAdmission() = lock gate (fun () -> stopping <- true)

    member _.IsStopping = lock gate (fun () -> stopping)

    member internal _.StartupPosition = startupPosition

    member internal _.StartupRoots = lock gate (fun () -> startupRoots)

    member internal _.CompleteStartupRecovery() =
        lock gate (fun () -> startupRoots <- [])

    /// Fires inside the Store lock after a committed change. Handlers must only signal.
    member _.Changed = changed.Changed

    /// Capture notification state before each sample so committed changes cannot be missed.
    member internal _.WaitUntil(sample, cancellation) = changed.WaitUntil(sample, cancellation)

    /// Process-local notification version; durable records remain authoritative.
    member internal _.ChangeVersion = System.Threading.Volatile.Read(&changeVersion)

    member internal _.WithContentLock(action) = lock contentGate action

    /// Protect uncommitted content without holding a lock during preparation.
    member _.BeginContentCapture() =
        lock contentGate (fun () -> contentCaptures <- contentCaptures + 1)
        let mutable disposed = false

        { new IDisposable with
            member _.Dispose() =
                lock contentGate (fun () ->
                    if not disposed then
                        disposed <- true
                        contentCaptures <- contentCaptures - 1) }

    // Retention reads these only while holding the content lock.
    member internal _.ContentCaptureActive = contentCaptures <> 0

    member internal _.PendingCaptureDigests = captures.PendingDigests

    member internal _.MaximumContentBytes = maximumContentBytes

    member _.ConfigureContent(maximumBytes) =
        if maximumBytes |> Option.exists (fun value -> value < 0L) then
            invalidArg "maximumBytes" "Content byte limit must be nonnegative."

        lock contentGate (fun () -> maximumContentBytes <- maximumBytes)

    /// Tokens and the bytes they protect have the same Store owner and lifetime.
    member _.IssueCapture(target, workdir, digest, byteLength) =
        lock contentGate (fun () -> captures.Issue(target, workdir, digest, byteLength))

    member _.RedeemCaptures(target, workdir, tokens) =
        lock contentGate (fun () -> captures.Redeem(target, workdir, tokens))

    // Accessed only while holding the content lock; callers receive copied ranges.
    member internal _.ContentReadCache
        with get () = contentFiles.ReadCache
        and set value = contentFiles.ReadCache <- value

    member internal _.WithConnection(action) = lock gate (fun () -> action connection)

    // A scan hint, not ledger state. Reopening starts at the beginning, and
    // wrapping revisits any batch whose transaction did not commit.
    member internal _.ChildReportCursor
        with get () = lock gate (fun () -> childReportCursor)
        and set value = lock gate (fun () -> childReportCursor <- value)

    member _.Directory =
        Path.GetDirectoryName(connection.DataSource)
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "Store path has no directory.")

    member internal this.NextContentFiles(maximum: int) =
        let directory = Path.Combine(this.Directory, "content")
        lock gate (fun () -> contentFiles.Next(directory, maximum))

    member internal _.TransactDispatch(body) =
        lock gate (fun () ->
            try
                let before = Database.scalar connection null "SELECT total_changes();" []
                use transaction = connection.BeginTransaction()

                let result =
                    body
                        { connection = connection
                          transaction = transaction
                          limits = executionLimits
                          providerCalls = providerCalls
                          stopping = stopping }

                transaction.Commit()

                if Database.scalar connection null "SELECT total_changes();" [] <> before then
                    System.Threading.Interlocked.Increment(&changeVersion) |> ignore
                    changed.Pulse()

                Ok result
            with
            | :? DispatchException as failure -> Error failure.Error
            | :? StoreFailure -> reraise ()
            | failure -> raise (StoreFailure failure))

    member internal this.Transact(body) =
        this.TransactDispatch(body) |> Result.mapError DispatchError.message

    member internal this.TransactDispatchWithContent(body) =
        this.WithContentLock(fun () -> this.TransactDispatch body)

    member internal this.TransactWithContent(body) =
        this.WithContentLock(fun () -> this.Transact body)

    member internal this.ProviderCapacityAvailable() =
        this.Transact StoreRecords.providerCapacityIn

    /// Hold until the actual provider task ends, including after logical cancellation or timeout.
    member this.OwnProviderCall(id) =
        lock gate (fun () ->
            this.Transact(fun transaction ->
                StoreRecords.requireAdmission transaction
                let call, state = StoreRecords.callIn transaction id

                if
                    call.target <> CallTarget.Model
                    || state <> CallState.Running
                    || StoreRecords.callCancelled transaction call
                then
                    Dispatch.reject "Provider invocation requires an active model Call."

                if Set.contains id providerCalls then
                    Dispatch.reject "This model Call already owns a provider invocation.")
            |> Result.defaultWith invalidOp

            providerCalls <- Set.add id providerCalls
            let mutable released = false

            { new IDisposable with
                member _.Dispose() =
                    lock gate (fun () ->
                        if not released then
                            released <- true
                            providerCalls <- Set.remove id providerCalls
                            changed.Pulse()) })

    member _.Configure(value) =
        if
            value.maxRunningCalls < 1
            || value.maxProviderTurns < 1
            || value.maxPendingInputs < 1
            || value.maxRootSessions < 1
            || value.maxSubagents < 1
            || value.maxOutputRepairs < 1
            || value.maxGoalContinuations < 1
            || value.maxOutputTokens < 1L
        then
            invalidArg "value" "Execution limits must be positive."

        executionLimits <- value

    interface IDisposable with
        member _.Dispose() =
            lock contentGate (fun () ->
                contentFiles.ClearReadCache()

                lock gate (fun () ->
                    (contentFiles :> IDisposable).Dispose()
                    connection.Dispose()
                    ownership.Dispose()))

module Store =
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
                    Schema.validate connection |> Stored.corruptOnError |> ignore
                    use command = connection.CreateCommand()

                    command.CommandText <-
                        "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;"

                    command.ExecuteNonQuery() |> ignore
                    Ok(Some(new Store(connection, ownership)))
                // boundary: Failed SQLite initialization releases owned connection and lock handles before returning Error.
                with failure ->
                    connection.Dispose()
                    ownership.Dispose()
                    Error failure.Message
        // boundary: Store directory open reports filesystem or lock setup failures as Result.
        with failure ->
            Error failure.Message

    let openDirectory directory =
        match tryOpenDirectory directory with
        | Ok(Some store) -> Ok store
        | Ok None -> Error "Another backend owns this store."
        | Error detail -> Error detail
