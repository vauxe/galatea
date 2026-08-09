namespace Galatea.Runtime

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Microsoft.Data.Sqlite

type DispatcherLease
    internal
    (agent: Agent, owner: DispatcherOwner, generation: int64, lockStream: FileStream, processGate: SemaphoreSlim) =

    let syncRoot = obj ()

    let drained =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let fenceGate = new SemaphoreSlim(1, 1)
    let mutable status = DispatcherLeaseStatus.Active
    let mutable activeOperations = 0
    let mutable resourcesReleased = false

    member internal _.Agent = agent
    member internal _.Owner = owner
    member internal _.Generation = generation
    member internal _.FenceGate = fenceGate

    member internal _.Status = lock syncRoot (fun () -> status)

    member private _.ReleaseOperation() =
        lock syncRoot (fun () ->
            if activeOperations <= 0 then
                invalidOp "dispatcher operation lease was released more than once"

            activeOperations <- activeOperations - 1

            if status = DispatcherLeaseStatus.Fencing && activeOperations = 0 then
                drained.TrySetResult() |> ignore)

    member private this.TryEnter(matchesAuthorization: unit -> bool) =
        lock syncRoot (fun () ->
            if status <> DispatcherLeaseStatus.Active then
                Error DispatcherFailure.NotActive
            elif not (matchesAuthorization ()) then
                Error DispatcherFailure.AuthorizationMismatch
            else
                activeOperations <- activeOperations + 1
                let mutable disposed = 0

                Ok
                    { new IDisposable with
                        member _.Dispose() =
                            if Interlocked.Exchange(&disposed, 1) = 0 then
                                this.ReleaseOperation() })

    member internal this.TryEnterAuthorization() = this.TryEnter(fun () -> true)

    member internal this.TryEnterSend authorization =
        this.TryEnter(fun () ->
            DispatchAuthorization.agent authorization = Agent.id agent
            && DispatchAuthorization.dispatcherOwner authorization = owner
            && DispatchAuthorization.dispatcherGeneration authorization = generation)

    member internal this.TryEnterBoundSend(boundOwner, boundGeneration) =
        this.TryEnter(fun () -> boundOwner = owner && boundGeneration = generation)

    member internal _.BeginFence() =
        lock syncRoot (fun () ->
            match status with
            | DispatcherLeaseStatus.Active ->
                status <- DispatcherLeaseStatus.Fencing

                if activeOperations = 0 then
                    drained.TrySetResult() |> ignore
            | DispatcherLeaseStatus.Fencing
            | DispatcherLeaseStatus.Fenced -> ()

            drained.Task)

    member internal _.MarkFenced() =
        lock syncRoot (fun () -> status <- DispatcherLeaseStatus.Fenced)

    member internal _.ReleasePhysicalFence() =
        lock syncRoot (fun () ->
            if not resourcesReleased then
                resourcesReleased <- true

                try
                    lockStream.Unlock(0L, 1L)
                with _ ->
                    ()

                lockStream.Dispose()
                processGate.Release() |> ignore)

module Dispatcher =

    [<Literal>]
    let private lockFileName = "dispatcher.lock"

    let private pathComparer =
        if OperatingSystem.IsWindows() then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    let private processGates = ConcurrentDictionary<string, SemaphoreSlim>(pathComparer)

    let private error agent reason =
        Error
            { databasePath = agent |> Agent.store |> Store.databasePath
              reason = reason }

    let private corrupt agent (failure: exn) =
        error agent (DispatcherFailure.CorruptStore failure.Message)

    let private storage agent (failure: exn) =
        error agent (DispatcherFailure.StorageFailure failure.Message)

    let private now () =
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

    let private acquirePhysicalFence (path: string) (cancellationToken: CancellationToken) =
        let rec acquire () =
            task {
                cancellationToken.ThrowIfCancellationRequested()

                let stream =
                    new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite)

                try
                    stream.Lock(0L, 1L)
                    return stream
                with :? IOException ->
                    stream.Dispose()
                    do! Task.Delay(25, cancellationToken)
                    return! acquire ()
            }

        acquire ()

    let private activate agent owner =
        use connection =
            Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

        use transaction = connection.BeginTransaction(false)
        use current = connection.CreateCommand()
        current.Transaction <- transaction
        current.CommandText <- "SELECT generation FROM dispatcher_state WHERE singleton = 1;"
        let value = current.ExecuteScalar()

        if isNull value || Convert.IsDBNull value then
            invalidOp "dispatcher state is missing"

        let generation = Convert.ToInt64 value

        if generation = Int64.MaxValue then
            transaction.Rollback()
            Error DispatcherFailure.GenerationExhausted
        else
            let next = generation + 1L
            let ownerText = DispatcherOwner.text owner

            let updated =
                Rows.execute
                    connection
                    transaction
                    "UPDATE dispatcher_state SET generation = @generation, owner = @owner, owner_utf8_bytes = @owner_utf8_bytes, status = 'active', acquired_at = @acquired_at, fenced_at = NULL WHERE singleton = 1;"
                    [ "@generation", box next
                      "@owner", box ownerText
                      "@owner_utf8_bytes", box (int64 (Utf8.byteCount ownerText))
                      "@acquired_at", box (now ()) ]

            if updated <> 1 then
                invalidOp "dispatcher state could not become active"

            transaction.Commit()
            Ok next

    let acquire (agent: Agent) owner (cancellationToken: CancellationToken) =
        task {
            let lockPath =
                Path.Combine(agent |> Agent.store |> Store.directoryPath, lockFileName)

            let processGate = processGates.GetOrAdd(lockPath, fun _ -> new SemaphoreSlim(1, 1))
            let mutable processGateHeld = false
            let mutable stream: FileStream option = None

            let releaseAcquisition () =
                stream |> Option.iter _.Dispose()
                stream <- None

                if processGateHeld then
                    processGate.Release() |> ignore
                    processGateHeld <- false

            try
                do! processGate.WaitAsync(cancellationToken)
                processGateHeld <- true
                let! physicalFence = acquirePhysicalFence lockPath cancellationToken
                stream <- Some physicalFence

                match activate agent owner with
                | Error failure ->
                    physicalFence.Unlock(0L, 1L)
                    releaseAcquisition ()
                    return error agent failure
                | Ok generation -> return Ok(DispatcherLease(agent, owner, generation, physicalFence, processGate))
            with
            | :? OperationCanceledException ->
                releaseAcquisition ()
                return error agent DispatcherFailure.AcquisitionCanceled
            | :? InvalidOperationException as failure ->
                releaseAcquisition ()
                return corrupt agent failure
            | :? SqliteException as failure ->
                releaseAcquisition ()
                return storage agent failure
            | :? UnauthorizedAccessException as failure ->
                releaseAcquisition ()
                return storage agent failure
            | :? IOException as failure ->
                releaseAcquisition ()
                return storage agent failure
        }

    let private persistFence (lease: DispatcherLease) =
        let agent = lease.Agent

        try
            use connection =
                Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

            use transaction = connection.BeginTransaction(false)

            let updated =
                Rows.execute
                    connection
                    transaction
                    "UPDATE dispatcher_state SET status = 'fenced', fenced_at = @fenced_at WHERE singleton = 1 AND generation = @generation AND owner = @owner AND status = 'active';"
                    [ "@fenced_at", box (now ())
                      "@generation", box lease.Generation
                      "@owner", box (DispatcherOwner.text lease.Owner) ]

            if updated <> 1 then
                invalidOp "the durable dispatcher no longer matches its physical fence"

            transaction.Commit()
            Ok()
        with
        | :? InvalidOperationException as failure -> corrupt agent failure
        | :? SqliteException as failure -> storage agent failure
        | :? UnauthorizedAccessException as failure -> storage agent failure
        | :? IOException as failure -> storage agent failure

    let fence (lease: DispatcherLease) =
        task {
            do! lease.FenceGate.WaitAsync()

            try
                if lease.Status = DispatcherLeaseStatus.Fenced then
                    return Ok()
                else
                    let drained = lease.BeginFence()
                    do! drained

                    match persistFence lease with
                    | Error failure -> return Error failure
                    | Ok() ->
                        lease.ReleasePhysicalFence()
                        lease.MarkFenced()
                        return Ok()
            finally
                lease.FenceGate.Release() |> ignore
        }

    let status (lease: DispatcherLease) = lease.Status

    let internal beginAuthorization (lease: DispatcherLease) =
        lease.TryEnterAuthorization()
        |> Result.mapError (fun reason ->
            { databasePath = lease.Agent |> Agent.store |> Store.databasePath
              reason = reason })

    let internal isCurrentInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (lease: DispatcherLease)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT generation, owner, status FROM dispatcher_state WHERE singleton = 1;"
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "dispatcher state is missing"

        let generation = reader.GetInt64(0)

        let owner =
            if reader.IsDBNull(1) then
                None
            else
                Some(reader.GetString(1))

        let status = reader.GetString(2)

        if reader.Read() then
            invalidOp "dispatcher state has duplicate rows"

        generation = lease.Generation
        && owner = Some(DispatcherOwner.text lease.Owner)
        && String.Equals(status, "active", StringComparison.Ordinal)

    let beginSend (lease: DispatcherLease) authorization =
        lease.TryEnterSend authorization
        |> Result.mapError (fun reason ->
            { databasePath = lease.Agent |> Agent.store |> Store.databasePath
              reason = reason })

    let internal beginBoundSend (lease: DispatcherLease) owner generation =
        lease.TryEnterBoundSend(owner, generation)
        |> Result.mapError (fun reason ->
            { databasePath = lease.Agent |> Agent.store |> Store.databasePath
              reason = reason })

    let agent (lease: DispatcherLease) = lease.Agent
    let internal owner (lease: DispatcherLease) = lease.Owner
    let internal generation (lease: DispatcherLease) = lease.Generation

    let readCurrent agent =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (agent |> Agent.store)

            use transaction = connection.BeginTransaction(true)
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT generation, owner, owner_utf8_bytes, status FROM dispatcher_state WHERE singleton = 1;"

            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                invalidOp "dispatcher state is missing"

            let generation = reader.GetInt64(0)

            let ownerValue =
                if reader.IsDBNull(1) then
                    None
                else
                    Some(reader.GetString(1))

            let ownerBytes =
                if reader.IsDBNull(2) then
                    None
                else
                    Some(reader.GetInt64(2))

            let statusText = reader.GetString(3)

            if reader.Read() then
                invalidOp "dispatcher state has duplicate rows"

            let dispatcherOwner =
                match ownerValue, ownerBytes with
                | None, None -> None
                | Some value, Some byteLength when int64 (Utf8.byteCount value) = byteLength ->
                    DispatcherOwner.tryCreate value
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored dispatcher owner: %A" failure))
                    |> Some
                | _ -> invalidOp "stored dispatcher owner is incomplete"

            let storeStatus =
                match statusText, dispatcherOwner with
                | "vacant", None -> DispatcherStoreStatus.Vacant
                | "active", Some _ -> DispatcherStoreStatus.Active
                | "fenced", Some _ -> DispatcherStoreStatus.Fenced
                | _ -> invalidOp "stored dispatcher status is inconsistent"

            transaction.Commit()
            Ok(DispatcherSnapshot.create generation dispatcherOwner storeStatus)
        with
        | :? InvalidOperationException as failure -> corrupt agent failure
        | :? SqliteException as failure -> storage agent failure
        | :? UnauthorizedAccessException as failure -> storage agent failure
        | :? IOException as failure -> storage agent failure
