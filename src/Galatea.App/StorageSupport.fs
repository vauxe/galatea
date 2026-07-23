namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

// Windows scanners/indexers can briefly open a newly fsynced temp file before its atomic promotion. Retry only the
// sharing/lock violations that are known to be transient; every other IO failure keeps its original fail-fast behavior.
module internal AtomicFile =

    let private transientSharingViolation (ex: IOException) =
        let win32Code = ex.HResult &&& 0xFFFF
        OperatingSystem.IsWindows() && (win32Code = 32 || win32Code = 33)

    let private move (overwrite: bool) (source: string) (target: string) =
        let rec attempt (remaining: int) (delayMs: int) =
            try
                File.Move(source, target, overwrite)
            with :? IOException as ex when remaining > 0 && transientSharingViolation ex ->
                System.Threading.Thread.Sleep delayMs
                attempt (remaining - 1) (min 100 (delayMs * 2))

        attempt 8 10 // at most 550 ms of bounded backoff

    let create source target = move false source target
    let replace source target = move true source target

    // Publish a small text file atomically: write a dot-prefixed unique temp beside the target (directory created if
    // needed), flush it to disk, then promote it over the target — which stays intact until the new content is durable.
    // A failed publication best-effort-removes the temp; cleanup failure never masks the write/flush/publication error.
    let writeUtf8Replacing (path: string) (text: string) =
        let directory = Path.GetDirectoryName path

        if String.IsNullOrEmpty directory then
            invalidArg "path" "an atomic write target must have a directory"

        Directory.CreateDirectory directory |> ignore

        let temp =
            Path.Combine(directory, "." + Path.GetFileName path + "." + Guid.NewGuid().ToString "N" + ".tmp")

        try
            let writeTemp () =
                use stream =
                    new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                let bytes = Utf8.encode text
                stream.Write(bytes, 0, bytes.Length)
                stream.Flush true

            writeTemp ()
            replace temp path
        with _ ->
            if File.Exists temp then
                try
                    File.Delete temp
                with _ ->
                    ()

            reraise ()

// Wall-clock time stamps memory commits and due wake times.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

// A derived projection interprets a successful terminal event only together with the exact semantic call it closes.
// The call map is transient fold state, not another authority.
module private SemanticProjection =

    let private advance folder (pending, projected) record =
        match record.event with
        | Reply parts ->
            let pending' =
                (pending, ReplyPart.calls record.sequence parts)
                ||> List.fold (fun calls call -> Map.add call.id call calls)

            pending', folder projected record None
        | ToolResolved(id, outcome) ->
            match Map.tryFind id pending with
            | Some call -> Map.remove id pending, folder projected record (Some(call, outcome))
            | None -> pending, folder projected record None
        | Input _ -> pending, folder projected record None

    let fold folder initial (records: SemanticRecord list) =
        records |> List.fold (advance folder) (Map.empty, initial) |> snd

    let foldStore dir folder initial =
        Store.foldSemantic dir (advance folder) (Map.empty, initial) |> snd
