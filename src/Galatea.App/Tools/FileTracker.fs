namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Threading
open Galatea.Agent
open Galatea.App.Common

type internal FileFingerprint =
    { length: int64
      lastWriteUtcTicks: int64
      sha256: byte array }

module internal FileTracker =
    [<Literal>]
    let maximumTextBytes = 20 * 1024 * 1024

type internal FileTracker() =
    let gate = obj ()
    let observed = Dictionary<SessionId, Dictionary<string, FileFingerprint>>()
    let pathLocks = Dictionary<string, SemaphoreSlim * int>(StringComparer.Ordinal)

    let deleted =
        "The file was deleted on disk since this Session last read or wrote it. Inspect the directory before modifying."

    let changed =
        "The file changed on disk since this Session last read or wrote it (modified externally or by another Session). Read it again before modifying."

    member _.Record(session: SessionId, canonicalPath: string, bytes: byte array, ?commit: (unit -> unit) -> unit) =
        let info = FileInfo canonicalPath

        let fingerprint =
            { length = if info.Exists then info.Length else bytes.LongLength
              lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks
              sha256 = SHA256.HashData bytes }

        let store () =
            lock gate (fun () ->
                let files =
                    match observed.TryGetValue session with
                    | true, files -> files
                    | false, _ ->
                        let files = Dictionary<string, FileFingerprint>(StringComparer.Ordinal)
                        observed.Add(session, files)
                        files

                files[canonicalPath] <- fingerprint)

        match commit with
        | Some commit -> commit store
        | None -> store ()

    member _.VerifyUnchanged(session: SessionId, canonicalPath: string) : Result<unit, string> =
        let recorded =
            lock gate (fun () ->
                match observed.TryGetValue session with
                | true, files ->
                    match files.TryGetValue canonicalPath with
                    | true, fingerprint -> Some fingerprint
                    | false, _ -> None
                | false, _ -> None)

        match recorded with
        | None -> Ok()
        | Some _ when not (File.Exists canonicalPath) -> Error deleted
        | Some fingerprint ->
            try
                let current =
                    BoundedIO.readFile FileTracker.maximumTextBytes "text file" canonicalPath

                let hash = SHA256.HashData current

                if CryptographicOperations.FixedTimeEquals(hash.AsSpan(), fingerprint.sha256.AsSpan()) then
                    Ok()
                else
                    Error changed
            with
            | :? IOException when not (File.Exists canonicalPath) -> Error deleted
            | :? InvalidDataException as failure -> Error $"%s{canonicalPath}: %s{failure.Message}"
            | :? IOException as failure -> Error $"%s{canonicalPath}: %s{failure.Message}"
            | :? NotSupportedException as failure -> Error $"%s{canonicalPath}: %s{failure.Message}"
            | :? UnauthorizedAccessException as failure -> Error $"%s{canonicalPath}: %s{failure.Message}"

    member _.WithPathLock(canonicalPath: string, work: unit -> 'T, ?cancellation: CancellationToken) =
        let semaphore =
            lock gate (fun () ->
                match pathLocks.TryGetValue canonicalPath with
                | true, (semaphore, count) ->
                    pathLocks[canonicalPath] <- semaphore, count + 1
                    semaphore
                | false, _ ->
                    let semaphore = new SemaphoreSlim(1, 1)
                    pathLocks.Add(canonicalPath, (semaphore, 1))
                    semaphore)

        try
            semaphore.Wait(defaultArg cancellation CancellationToken.None)

            try
                work ()
            finally
                semaphore.Release() |> ignore
        finally
            lock gate (fun () ->
                let _, count = pathLocks[canonicalPath]

                if count = 1 then
                    pathLocks.Remove canonicalPath |> ignore
                    semaphore.Dispose()
                else
                    pathLocks[canonicalPath] <- semaphore, count - 1)

    member _.ClearSession(session: SessionId) =
        lock gate (fun () -> observed.Remove session |> ignore)
