namespace Galatea.Agent

open System
open System.ComponentModel
open System.IO
open Microsoft.Win32.SafeHandles
open Microsoft.Data.Sqlite
open Galatea.UnixFileStatus
open StoreSql

/// Source names are opened relative to the directory being enumerated, even if it gets renamed.
module internal BackupFiles =
    let private failure relative (code: int) =
        IOException($"Cannot copy '%s{relative}' as a regular file or directory: %s{(Win32Exception code).Message}")

    let private openRequired parent name relative =
        tryOpenAt parent name relative
        |> Option.defaultWith (fun () -> raise (failure relative 2))

    let private unsupported relative =
        IOException $"Cannot copy '%s{relative}': expected a regular file or directory."

    let private writeFile (handle: SafeFileHandle) target preserveAttributes =
        use input = new FileStream(handle, FileAccess.Read)

        use output =
            new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        input.CopyTo output

        if preserveAttributes then
            output.Flush()
            File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode input.SafeFileHandle)
            File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc input.SafeFileHandle)

    /// Reads cleanup intents from a private snapshot. SQLite may replay its journal.
    let deletedSessionDirectories snapshot =
        inspectDatabase (Path.Combine(snapshot, "galatea.sqlite")) SqliteOpenMode.ReadWrite (fun tx ->
            if readSchemaVersion tx = StoreSchema.schemaVersion then
                StoreSessions.deletedSessionDirectories tx |> Set.ofList
            else
                Set.empty)

    let private copy fd snapshot =
        let rec copyDirectory (deleted: Set<string>) parent relative destination =
            createPrivateDirectory destination

            eachName parent relative (fun name ->
                if relative <> "sessions" || not (deleted.Contains name) then
                    let child = Path.Combine(relative, name)
                    use handle = openRequired parent name child
                    let path = Path.Combine(destination, name)

                    match handleType handle with
                    | 0x8000 -> writeFile handle path true
                    | 0x4000 -> withDescriptor handle (fun next -> copyDirectory Set.empty next child path)
                    | _ -> raise (unsupported child))

        for name in [ "galatea.sqlite"; "galatea.sqlite-wal"; "galatea.sqlite-journal" ] do
            let opened =
                if name = "galatea.sqlite" then
                    Some(openRequired fd name name)
                else
                    tryOpenAt fd name name

            match opened with
            | Some handle ->
                use file = handle

                if handleType file <> 0x8000 then
                    raise (unsupported name)

                writeFile file (Path.Combine(snapshot, name)) false
            | None -> ()

        let deleted = deletedSessionDirectories snapshot

        match tryOpenAt fd "sessions" "sessions" with
        | Some handle ->
            use directory = handle

            if handleType directory <> 0x4000 then
                raise (unsupported "sessions")

            withDescriptor directory (fun sessions ->
                copyDirectory deleted sessions "sessions" (Path.Combine(snapshot, "sessions")))
        | None -> ()

    let withSourceLock root openedWhile action =
        withDescriptor root (fun fd ->
            use sourceLock = tryLock fd "store.lock" StoreLockMode.Exclusive |> Option.toObj

            let checkLock () =
                // A lockless archive can be read on read-only media. A Host must create its lock before writing.
                if isNull sourceLock then
                    use appeared = tryOpenAt fd "store.lock" "store.lock" |> Option.toObj

                    if not (isNull appeared) then
                        raise (IOException openedWhile)

            action fd checkLock)

    let withLockedSource source action =
        // An absolute pathname ignores openat's directory argument on both platforms.
        let source = Path.TrimEndingDirectorySeparator(Path.GetFullPath source)
        use root = openRequired -1 source "."

        if handleType root <> 0x4000 then
            raise (unsupported ".")

        withSourceLock root "The source store opened while it was being copied." (fun fd checkLock ->
            action (fun snapshot ->
                copy fd snapshot
                checkLock ()))
