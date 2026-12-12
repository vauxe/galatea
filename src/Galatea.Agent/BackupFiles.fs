namespace Galatea.Agent

open System
open System.ComponentModel
open System.IO
open System.Security.Cryptography
open System.Text
open Microsoft.Win32.SafeHandles
open Microsoft.Data.Sqlite
open Galatea.UnixFileStatus
open StoreSql

[<RequireQualifiedAccess>]
type internal StoreCopy =
    | Snapshot
    | Restore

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
        output.Flush true

        if preserveAttributes then
            File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode input.SafeFileHandle)
            File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc input.SafeFileHandle)

    /// Reads cleanup intents from a private snapshot. SQLite may replay its journal.
    let deletedSessionDirectories snapshot =
        inspectDatabase (Path.Combine(snapshot, "galatea.sqlite")) SqliteOpenMode.ReadWrite (fun tx ->
            if readSchemaVersion tx = StoreSchema.schemaVersion then
                StoreSessions.deletedSessionDirectories tx |> Set.ofList
            else
                Set.empty)

    let private manifest = "manifest.sha256"

    // Walk only the private, link-free stage. Manifest bytes never supply a path to open.
    let private entries root emit =
        let file relative =
            use stream = File.OpenRead(Path.Combine(root, relative))
            let digest = SHA256.HashData stream |> Convert.ToHexStringLower
            let path = Encoding.UTF8.GetBytes(relative: string) |> Convert.ToBase64String
            emit (Encoding.ASCII.GetBytes($"{digest} {path}\n"))

        let rec visit directory =
            let names = Directory.GetFileSystemEntries directory
            Array.Sort(names, StringComparer.Ordinal)

            for path in names do
                if Directory.Exists path then
                    visit path
                else
                    file (Path.GetRelativePath(root, path))

        file "galatea.sqlite"
        let sessions = Path.Combine(root, "sessions")

        if Directory.Exists sessions then
            visit sessions

    let writeManifest root =
        use stream =
            new FileStream(Path.Combine(root, manifest), FileMode.CreateNew, FileAccess.Write)

        entries root (fun bytes -> stream.Write bytes)
        stream.Flush true

    let private verifyManifest fd root =
        use handle = openRequired fd manifest manifest

        if handleType handle <> 0x8000 then
            raise (unsupported manifest)

        use stream = new FileStream(handle, FileAccess.Read)

        let mismatch () =
            raise (InvalidDataException "Backup contents do not match manifest.sha256.")

        entries root (fun (expected: byte[]) ->
            let actual = Array.zeroCreate<byte> expected.Length

            if
                stream.ReadAtLeast(actual, actual.Length, false) <> actual.Length
                || not (expected.AsSpan().SequenceEqual(actual))
            then
                mismatch ())

        if stream.ReadByte() <> -1 then
            mismatch ()

    let private copy mode fd snapshot =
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

            syncDirectory destination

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

                if mode = StoreCopy.Restore && name <> "galatea.sqlite" then
                    raise (InvalidDataException "A published backup cannot contain a live journal or WAL.")

                writeFile file (Path.Combine(snapshot, name)) false
            | None -> ()

        let deleted =
            match mode with
            | StoreCopy.Snapshot -> deletedSessionDirectories snapshot |> Set.add ".staging"
            | StoreCopy.Restore -> Set.empty

        match tryOpenAt fd "sessions" "sessions" with
        | Some handle ->
            use directory = handle

            if handleType directory <> 0x4000 then
                raise (unsupported "sessions")

            withDescriptor directory (fun sessions ->
                copyDirectory deleted sessions "sessions" (Path.Combine(snapshot, "sessions")))
        | None -> ()

        if mode = StoreCopy.Restore then
            verifyManifest fd snapshot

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
            action (fun mode snapshot ->
                copy mode fd snapshot
                checkLock ()))
