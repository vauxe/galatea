namespace Galatea.Runtime

open System
open System.IO
open System.Collections.Generic
open Galatea.Core

type private PendingCapture =
    { target: SessionId option
      workdir: string
      digest: string
      bytes: int64 }

/// Store holds its content lock across registry access and retention decisions.
type internal ContentCaptureState() =
    let captures = Dictionary<string, PendingCapture>()
    let order = Queue<string>()
    let mutable bytes = 0L
    let maximumBytes = 64L * 1024L * 1024L
    let maximumCount = 128

    member _.PendingDigests =
        captures.Values |> Seq.map _.digest |> Seq.distinct |> Seq.toArray

    member _.Issue(target, workdir, digest, byteLength) =
        if byteLength < 0L || byteLength > maximumBytes then
            Error "Capture is too large for the pending capture limit."
        else
            while order.Count >= maximumCount || bytes + byteLength > maximumBytes do
                let old = order.Dequeue()
                bytes <- bytes - captures[old].bytes
                captures.Remove old |> ignore

            let token = Guid.NewGuid().ToString("N")

            captures[token] <-
                { target = target
                  workdir = workdir
                  digest = digest
                  bytes = byteLength }

            order.Enqueue token
            bytes <- bytes + byteLength
            Ok token

    member _.Redeem(target, workdir, tokens) =
        let rec redeem reversed =
            function
            | [] -> Ok(List.rev reversed)
            | token :: rest ->
                match captures.TryGetValue token with
                | true, captured when captured.target = target && captured.workdir = workdir ->
                    redeem (captured.digest :: reversed) rest
                | _ -> Error "Captured reference is unavailable for this message target."

        redeem [] tokens

/// File read cache and incremental sweep state. Store supplies the existing locks.
type internal ContentFileState() =
    let mutable readCache: ((ContentDigest * int64 * DateTime * DateTime) * byte[]) option =
        None

    let mutable files: IEnumerator<string> option = None

    member _.ReadCache
        with get () = readCache
        and set value = readCache <- value

    member _.Next(directory, maximum: int) =
        if files.IsNone && Directory.Exists directory then
            files <- Some(Directory.EnumerateFileSystemEntries(directory).GetEnumerator())

        let result = ResizeArray<string>()
        let mutable scanning = true

        while scanning && result.Count < maximum do
            match files with
            | Some entries when entries.MoveNext() -> result.Add entries.Current
            | Some entries ->
                entries.Dispose()
                files <- None
                scanning <- false
            | None -> scanning <- false

        List.ofSeq result

    member _.ClearReadCache() = readCache <- None

    interface IDisposable with
        member _.Dispose() =
            files |> Option.iter (fun entries -> entries.Dispose())
