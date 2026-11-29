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

    member _.Record(session: SessionId, canonicalPath: string, bytes: byte array, ?commit: (unit -> unit) -> unit) =
        let fingerprint = SHA256.HashData bytes

        let store () =
            lock gate (fun () ->
                let files =
                    match observed.TryGetValue session with
                    | true, files -> files
                    | false, _ ->
                        let files = Dictionary<string, byte array>(StringComparer.Ordinal)
                        observed.Add(session, files)
                        files

                files[canonicalPath] <- fingerprint)

        match commit with
        | Some commit -> commit store
        | None -> store ()

    member _.VerifyUnchanged(session: SessionId, canonicalPath: string) : Result<byte array option, string> =
        let recorded =
            lock gate (fun () ->
                match observed.TryGetValue session with
                | true, files ->
                    match files.TryGetValue canonicalPath with
                    | true, fingerprint -> Some fingerprint
                    | false, _ -> None
                | false, _ -> None)

        match recorded with
        | None -> Ok None
        | Some _ when not (File.Exists canonicalPath) -> Error deleted
        | Some fingerprint ->
            BoundedIO.tryFile (fun () -> BoundedIO.readFile FileTracker.maximumTextBytes "text file" canonicalPath)
            |> Result.mapError (fun failure ->
                match failure with
                | :? IOException when not (File.Exists canonicalPath) -> deleted
                | _ -> $"%s{canonicalPath}: %s{failure.Message}")
            |> Result.bind (fun current ->
                let hash = SHA256.HashData current

                if CryptographicOperations.FixedTimeEquals(hash.AsSpan(), fingerprint.AsSpan()) then
                    Ok(Some current)
                else
                    Error changed)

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
