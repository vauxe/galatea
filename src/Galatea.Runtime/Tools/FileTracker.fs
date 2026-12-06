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

type internal FileTracker(?maximumSessions: int, ?maximumPathsPerSession: int) =
    let maximumSessions = defaultArg maximumSessions 1024
    let maximumPathsPerSession = defaultArg maximumPathsPerSession 256

    do
        if maximumSessions < 1 || maximumPathsPerSession < 1 then
            invalidArg (nameof maximumSessions) "File observation limits must be positive."

    let gate = Lock()
    // The oldest observation is first in each dictionary. Close and rewind drop the Session immediately.
    let observed = OrderedDictionary<SessionId, OrderedDictionary<string, byte array>>()
    let overflowing = HashSet<SessionId>()
    let pathLocks = Dictionary<string, SemaphoreSlim * int>(StringComparer.Ordinal)
    let activeSessions = Dictionary<SessionId, int>()

    let deleted =
        "The file was deleted on disk since this Session last read or wrote it. Inspect the directory before modifying."

    let changed =
        "The file changed on disk since this Session last read or wrote it (modified externally or by another Session). Read it again before modifying."

    let rec trimPaths session (files: OrderedDictionary<string, byte array>) =
        if files.Count > maximumPathsPerSession then
            match files.Keys |> Seq.tryFindIndex (pathLocks.ContainsKey >> not) with
            | Some index ->
                files.RemoveAt index
                trimPaths session files
            | None -> overflowing.Add session |> ignore
        else
            overflowing.Remove session |> ignore

    let rec trimSessions () =
        if observed.Count > maximumSessions then
            let unused =
                observed
                |> Seq.tryFindIndex (fun entry -> not (activeSessions.ContainsKey entry.Key))

            match unused with
            | Some index ->
                overflowing.Remove(observed.GetAt(index).Key) |> ignore
                observed.RemoveAt index
                trimSessions ()
            | None -> ()

    let acquirePath session canonicalPath =
        Galatea.Sync.withLock gate (fun () ->
            match activeSessions.TryGetValue session with
            | true, count -> activeSessions[session] <- count + 1
            | false, _ -> activeSessions.Add(session, 1)

            match pathLocks.TryGetValue canonicalPath with
            | true, (semaphore, count) ->
                pathLocks[canonicalPath] <- semaphore, count + 1
                semaphore
            | false, _ ->
                let semaphore = new SemaphoreSlim(1, 1)
                pathLocks.Add(canonicalPath, (semaphore, 1))
                semaphore)

    let releasePath session canonicalPath =
        Galatea.Sync.withLock gate (fun () ->
            let active = activeSessions[session]

            if active = 1 then
                activeSessions.Remove session |> ignore
            else
                activeSessions[session] <- active - 1

            let semaphore, count = pathLocks[canonicalPath]

            if count = 1 then
                pathLocks.Remove canonicalPath |> ignore
                semaphore.Dispose()

                // Observations can exceed the limits while every eviction candidate has a writer.
                for session in Array.ofSeq overflowing do
                    let files = observed[session]

                    if files.ContainsKey canonicalPath then
                        trimPaths session files

            else
                pathLocks[canonicalPath] <- semaphore, count - 1

            trimSessions ())

    let recentSession session =
        let index = observed.IndexOf session

        if index >= 0 then
            let files = observed.GetAt(index).Value
            observed.RemoveAt index
            observed.Add(session, files)
            Some files
        else
            None

    let observation session canonicalPath =
        Galatea.Sync.withLock gate (fun () ->
            recentSession session
            |> Option.bind (fun files ->
                let mutable fingerprint = Array.empty

                if files.TryGetValue(canonicalPath, &fingerprint) then
                    files.Remove canonicalPath |> ignore
                    files.Add(canonicalPath, fingerprint)
                    Some fingerprint
                else
                    None))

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
            Galatea.Sync.withLock gate (fun () ->
                let files =
                    match recentSession session with
                    | Some files -> files
                    | None ->
                        let files = OrderedDictionary<string, byte array>(StringComparer.Ordinal)
                        observed.Add(session, files)
                        files

                files.Remove canonicalPath |> ignore
                files.Add(canonicalPath, fingerprint)
                trimPaths session files
                trimSessions ())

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

    member _.WithPathLock(session, canonicalPath: string, work: unit -> 'T, ?cancellation: CancellationToken) =
        task {
            let cancellation = defaultArg cancellation CancellationToken.None
            let semaphore = acquirePath session canonicalPath

            try
                do! semaphore.WaitAsync cancellation

                try
                    cancellation.ThrowIfCancellationRequested()
                    return work ()
                finally
                    semaphore.Release() |> ignore
            finally
                releasePath session canonicalPath
        }

    member _.ClearSession(session: SessionId) =
        Galatea.Sync.withLock gate (fun () ->
            overflowing.Remove session |> ignore
            observed.Remove session |> ignore)
