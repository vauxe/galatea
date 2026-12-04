namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Threading
open Galatea.Agent
open Galatea.App.Common

module internal FileTracker =
    [<Literal>]
    let maximumTextBytes = 20 * 1024 * 1024

type internal FileTracker() =
    let gate = obj ()
    let observed = Dictionary<SessionId, Dictionary<string, byte array>>()
    let pathLocks = Dictionary<string, SemaphoreSlim * int>(StringComparer.Ordinal)

    let deleted =
        "The file was deleted on disk since this Session last read or wrote it. Inspect the directory before modifying."

    let changed =
        "The file changed on disk since this Session last read or wrote it (modified externally or by another Session). Read it again before modifying."

    let acquirePath canonicalPath =
        lock gate (fun () ->
            match pathLocks.TryGetValue canonicalPath with
            | true, (semaphore, count) ->
                pathLocks[canonicalPath] <- semaphore, count + 1
                semaphore
            | false, _ ->
                let semaphore = new SemaphoreSlim(1, 1)
                pathLocks.Add(canonicalPath, (semaphore, 1))
                semaphore)

    let releasePath canonicalPath =
        lock gate (fun () ->
            let semaphore, count = pathLocks[canonicalPath]

            if count = 1 then
                pathLocks.Remove canonicalPath |> ignore
                semaphore.Dispose()
            else
                pathLocks[canonicalPath] <- semaphore, count - 1)

    let observation session canonicalPath =
        lock gate (fun () ->
            match observed.TryGetValue session with
            | true, files ->
                match files.TryGetValue canonicalPath with
                | true, fingerprint -> Some fingerprint
                | false, _ -> None
            | false, _ -> None)

    let verify canonicalPath (recorded: byte array option) openInput =
        match recorded with
        | None -> Ok None
        | Some fingerprint ->
            BoundedIO.tryFile (fun () ->
                use stream = openInput ()

                BoundedIO.readOpenFile FileTracker.maximumTextBytes "text file" stream)
            |> Result.mapError (fun failure ->
                if BoundedIO.isMissing failure then
                    deleted
                else
                    $"%s{canonicalPath}: %s{failure.Message}")
            |> Result.bind (fun current ->
                let hash = SHA256.HashData current

                if CryptographicOperations.FixedTimeEquals(hash.AsSpan(), fingerprint.AsSpan()) then
                    Ok(Some current)
                else
                    Error changed)

    member _.PrepareRecord(session: SessionId, canonicalPath: string, bytes: byte array) =
        let fingerprint = SHA256.HashData bytes

        fun () ->
            lock gate (fun () ->
                let files =
                    match observed.TryGetValue session with
                    | true, files -> files
                    | false, _ ->
                        let files = Dictionary<string, byte array>(StringComparer.Ordinal)
                        observed.Add(session, files)
                        files

                files[canonicalPath] <- fingerprint)

    member this.Record(session, canonicalPath, bytes, ?commit) =
        let store = this.PrepareRecord(session, canonicalPath, bytes)

        match commit with
        | Some commit -> commit store
        | None -> store ()

    member _.VerifyUnchanged(session, canonicalPath) =
        verify canonicalPath (observation session canonicalPath) (fun () -> BoundedIO.openBoundedFile canonicalPath)

    member _.WithWriteFile(session, canonicalPath, create, action) =
        let recorded = observation session canonicalPath

        try
            SafeFs.withFileParent canonicalPath (create && recorded.IsNone) (fun parent name ->
                let openInput () = SafeFs.openAt parent name

                verify canonicalPath recorded openInput
                |> Result.bind (action parent name openInput))
        with :? IOException as failure when BoundedIO.isMissing failure ->
            Error(
                if recorded.IsSome then
                    deleted
                else
                    $"File not found: %s{canonicalPath}"
            )

    member _.WithPathLock(canonicalPath: string, work: unit -> 'T, ?cancellation: CancellationToken) =
        task {
            let cancellation = defaultArg cancellation CancellationToken.None
            let semaphore = acquirePath canonicalPath

            try
                do! semaphore.WaitAsync cancellation

                try
                    cancellation.ThrowIfCancellationRequested()
                    return work ()
                finally
                    semaphore.Release() |> ignore
            finally
                releasePath canonicalPath
        }

    member _.ClearSession(session: SessionId) =
        lock gate (fun () -> observed.Remove session |> ignore)
