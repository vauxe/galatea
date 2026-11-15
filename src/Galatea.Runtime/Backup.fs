namespace Galatea.Runtime

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open Microsoft.Data.Sqlite
open Galatea.Core
open StoreRecords

type private BackupFile =
    { path: string
      byteLength: int64
      digest: string }

type private BackupManifest =
    { notesRoot: string
      files: BackupFile list }

module Backup =
    let private manifestLimit = 33_554_432L

    let private invalidData detail = raise (InvalidDataException detail)

    let private fullPath path =
        try
            if not (Path.IsPathFullyQualified(path: string)) then
                Error "Backup paths must be absolute."
            else
                Ok(Path.GetFullPath path)
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException as failure -> Error failure.Message

    let private directory path =
        if OperatingSystem.IsWindows() then
            Directory.CreateDirectory path |> ignore
        else
            Directory.CreateDirectory(
                path,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )
            |> ignore

    let private direct (path: string) =
        let attributes = File.GetAttributes path

        if
            attributes.HasFlag FileAttributes.ReparsePoint
            || attributes.HasFlag FileAttributes.Device
        then
            invalidData "Backup paths cannot be links or devices."

        attributes

    let private copyFile (source: string) (target: string) (relative: string) =
        if (direct source).HasFlag FileAttributes.Directory then
            invalidData "Expected a backup file."

        let parent =
            Path.GetDirectoryName target
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidData "Invalid backup path.")

        directory parent
        use input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
        let length = input.Length

        let digest =
            use output =
                new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)

            use hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
            let buffer = Array.zeroCreate<byte> 81920
            let mutable copied = 0L
            let mutable reading = true

            while reading do
                let count = input.Read(buffer, 0, buffer.Length)

                if count = 0 then
                    reading <- false
                else
                    copied <- copied + int64 count

                    if copied > length then
                        raise (IOException "A source file changed during backup.")

                    hash.AppendData(buffer, 0, count)
                    output.Write(buffer, 0, count)

            if copied <> length then
                raise (IOException "A source file changed during backup.")

            output.Flush true
            Convert.ToHexStringLower(hash.GetHashAndReset())
        // Notes can be edited outside Runtime. Refuse an observed change instead
        // of publishing a file assembled from different versions.
        input.Position <- 0L

        if
            input.Length <> length
            || Convert.ToHexStringLower(SHA256.HashData input) <> digest
        then
            raise (IOException "A source file changed during backup.")

        { path = relative
          byteLength = length
          digest = digest }

    let private hashFile (path: string) (relative: string) =
        if (direct path).HasFlag FileAttributes.Directory then
            invalidData "Expected a backup file."

        use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        { path = relative
          byteLength = input.Length
          digest = SHA256.HashData input |> Convert.ToHexStringLower }

    let private within root path =
        let relative = Path.GetRelativePath(root, path)

        not (Path.IsPathFullyQualified relative)
        && relative <> ".."
        && not (relative.StartsWith(".." + string<char> Path.DirectorySeparatorChar, StringComparison.Ordinal))

    let private publish target action =
        let staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp"

        try
            directory staging
            action staging
            Directory.Move(staging, target)
        finally
            if Directory.Exists staging then
                Directory.Delete(staging, true)

    let rec private copyNotes staging add source relative depth =
        if depth > 128 then
            invalidData "Notes directory is too deep for a portable backup."

        if not ((direct source).HasFlag FileAttributes.Directory) then
            invalidData "Notes root must be a directory."

        for path in Directory.EnumerateFileSystemEntries source do
            let name =
                Path.GetFileName path
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidData "Invalid notes path.")

            let relative = relative + "/" + name

            if (direct path).HasFlag FileAttributes.Directory then
                copyNotes staging add path relative (depth + 1)
            else
                add (copyFile path (Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar))) relative)

    let private createSnapshot (store: Store) notesRoot destination =
        try
            store.WithContentLock(fun () ->
                store.WithConnection(fun connection ->
                    publish destination (fun staging ->
                        let databasePath = Path.Combine(staging, "store", "agent.sqlite")
                        directory (Path.Combine(staging, "store"))
                        directory (Path.Combine(staging, "notes"))

                        do
                            use snapshot =
                                new SqliteConnection(
                                    SqliteConnectionStringBuilder(DataSource = databasePath, Pooling = false)
                                        .ToString()
                                )

                            snapshot.Open()
                            connection.BackupDatabase snapshot

                        let files = ResizeArray<BackupFile>()
                        let mutable manifestBytes = 256L

                        let add file =
                            if file.path.Contains('\\') then
                                invalidData "Portable backup names cannot contain backslashes."

                            manifestBytes <- manifestBytes + int64 (Utf8.byteCount file.path) + 128L

                            if manifestBytes > manifestLimit then
                                invalidData "Backup manifest exceeds 32 MiB."

                            files.Add file

                        add (hashFile databasePath "store/agent.sqlite")
                        let contentRoot = Path.Combine(store.Directory, "content")

                        if Directory.Exists contentRoot then
                            direct contentRoot |> ignore

                        use command = connection.CreateCommand()

                        command.CommandText <-
                            "SELECT digest, byte_length FROM content_objects WHERE available = 1 ORDER BY digest;"

                        use reader = command.ExecuteReader()

                        while reader.Read() do
                            let digest =
                                ContentDigest.tryParse (reader.GetString 0)
                                |> Result.mapError _.Message
                                |> Stored.corruptOnError
                                |> ContentDigest.toText

                            let relative = "store/content/" + digest

                            let file =
                                copyFile
                                    (Path.Combine(store.Directory, "content", digest))
                                    (Path.Combine(staging, "store", "content", digest))
                                    relative

                            if file.digest <> digest || file.byteLength <> reader.GetInt64 1 then
                                invalidData "Retained content does not match its database metadata."

                            add file

                        if Directory.Exists notesRoot then
                            copyNotes staging add notesRoot "notes" 0

                        let archived = Path.Combine(store.Directory, "evidence")

                        if Directory.Exists archived then
                            copyNotes staging add archived "store/evidence" 0

                        let manifest =
                            { notesRoot = notesRoot
                              files = List.ofSeq files }

                        let bytes = Serialization.encode manifest

                        if int64 bytes.Length > manifestLimit then
                            invalidData "Backup manifest exceeds 32 MiB."

                        use output =
                            new FileStream(
                                Path.Combine(staging, "manifest.json"),
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None
                            )

                        output.Write bytes
                        output.Flush true)))

            Ok()
        with
        | :? StoreFailure -> reraise ()
        // boundary: Snapshot staging reports filesystem or I/O failures as operation errors while preserving StoreFailure.
        | failure -> Error failure.Message

    let create (store: Store) notesRoot destination =
        fullPath notesRoot
        |> Result.bind (fun notesRoot ->
            fullPath destination
            |> Result.bind (fun destination ->
                if within store.Directory destination || within notesRoot destination then
                    Error "Backup destination must be outside the store and notes directories."
                elif Directory.Exists destination || File.Exists destination then
                    Error "Backup destination already exists."
                else
                    createSnapshot store notesRoot destination))

    let private readManifest source =
        let path = Path.Combine(source, "manifest.json")
        direct source |> ignore
        direct path |> ignore
        use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if input.Length > manifestLimit then
            invalidData "Backup manifest exceeds 32 MiB."

        let bytes = Array.zeroCreate<byte> (int input.Length)
        input.ReadExactly bytes

        let manifest =
            try
                Serialization.decode<BackupManifest> bytes
            with :? JsonException as failure ->
                raise (InvalidDataException("Backup manifest is malformed.", failure))

        if not (Path.IsPathFullyQualified manifest.notesRoot) then
            invalidData "Backup notes root must be an absolute path."

        manifest

    let private entryPath root relative =
        if
            String.IsNullOrWhiteSpace relative
            || relative.Contains('\\')
            || relative.Contains('\u0000')
        then
            invalidData "Invalid backup entry path."

        let parts = relative.Split('/')

        if parts |> Array.exists (fun part -> part = "" || part = "." || part = "..") then
            invalidData "Invalid backup entry path."

        if relative.StartsWith("store/content/", StringComparison.Ordinal) then
            if parts.Length <> 3 then
                invalidData "Invalid content entry path."

            ContentDigest.tryParse parts[2]
            |> Result.mapError _.Message
            |> Result.defaultWith invalidData
            |> ignore

        if
            relative <> "store/agent.sqlite"
            && not (relative.StartsWith("store/content/", StringComparison.Ordinal))
            && not (relative.StartsWith("notes/", StringComparison.Ordinal))
            && not (relative.StartsWith("store/evidence/", StringComparison.Ordinal))
        then
            invalidData "Unknown backup entry."

        let path =
            Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)))

        if not (within root path) then
            invalidData "Backup entry escapes its directory."

        let mutable current = root

        for part in parts do
            current <- Path.Combine(current, part)

            if File.Exists current || Directory.Exists current then
                direct current |> ignore

        path

    let private verifyRestoredContentIn transaction (filesByPath: Map<string, BackupFile>) =
        let integrity =
            match scalar transaction "PRAGMA quick_check;" [] with
            | :? string as value -> value
            | _ -> invalidData "Backup integrity result is missing."

        if integrity <> "ok" then
            invalidData "Backup database failed integrity verification."

        if
            query transaction "PRAGMA foreign_key_check;" [] (fun _ -> true)
            |> List.isEmpty
            |> not
        then
            invalidData "Backup database has broken record references."

        for digest, length in
            query transaction "SELECT digest, byte_length FROM content_objects WHERE available = 1;" [] (fun reader ->
                reader.GetString 0, reader.GetInt64 1) do
            let relative = "store/content/" + digest

            if
                filesByPath
                |> Map.tryFind relative
                |> Option.exists (fun entry -> entry.digest = digest && entry.byteLength = length)
                |> not
            then
                invalidData "Backup is missing retained content."

    let private restoreSnapshot limits source destination =
        try
            let manifest = readManifest source

            let comparer =
                if OperatingSystem.IsWindows() then
                    StringComparer.OrdinalIgnoreCase
                else
                    StringComparer.Ordinal

            let identities = Collections.Generic.HashSet<string>(comparer)

            if
                manifest.files
                |> List.filter (fun file -> file.path = "store/agent.sqlite")
                |> List.length
                <> 1
            then
                invalidData "Backup must contain one database."

            publish destination (fun staging ->
                directory (Path.Combine(staging, "notes"))

                for entry in manifest.files do
                    let sourcePath = entryPath source entry.path
                    let targetPath = entryPath staging entry.path

                    if not (identities.Add targetPath) || entry.byteLength < 0L then
                        invalidData "Duplicate or invalid backup entry."

                    ContentDigest.tryParse entry.digest
                    |> Result.mapError _.Message
                    |> Result.defaultWith invalidData
                    |> ignore

                    let copied = copyFile sourcePath targetPath entry.path

                    if copied.byteLength <> entry.byteLength || copied.digest <> entry.digest then
                        invalidData "Backup file failed integrity verification."

                let filesByPath =
                    manifest.files |> List.map (fun entry -> entry.path, entry) |> Map.ofList

                use restored =
                    Store.openDirectory (Path.Combine(staging, "store"))
                    |> Result.defaultWith invalidData

                let notes = Path.Combine(destination, "notes")

                let remap (path: string) =
                    if Path.IsPathFullyQualified path && within manifest.notesRoot path then
                        Path.GetFullPath(Path.Combine(notes, Path.GetRelativePath(manifest.notesRoot, path)))
                    else
                        path

                restored.Transact(fun transaction ->
                    verifyRestoredContentIn transaction filesByPath

                    let sessions =
                        query transaction "SELECT payload FROM sessions;" [] (fun reader ->
                            Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0))

                    let remapBinding (binding: SessionBinding) =
                        { binding with
                            workingDirectory = remap binding.workingDirectory }

                    for session in sessions do
                        let updated =
                            { session with
                                binding = remapBinding session.binding }

                        execute
                            transaction
                            "UPDATE sessions SET payload = @payload, presentation_epoch = NULL WHERE id = @id;"
                            [ "@id", box (SessionId.toText session.id); "@payload", Database.blob updated ]
                        |> ignore

                        let controls = controlsIn transaction session.id

                        saveControls
                            transaction
                            session.id
                            { controls with
                                paused = session.assignment.IsNone || controls.paused }

                        let position = nextPosition transaction

                        let input =
                            { id =
                                EntryId.derive
                                    [ "restore"
                                      SessionId.toText session.id
                                      string<int64> position
                                      Guid.NewGuid().ToString("N") ]
                                |> Result.mapError _.Message
                                |> Invariant.hold
                              session = session.id
                              position = position
                              source = InputSource.Runtime "restore"
                              kind = InputKind.Notice
                              content =
                                content
                                    limits
                                    "Restored from a verified backup. This Session is paused. Notes paths refer to the restored notes directory; existing Call bindings are unchanged." }

                        appendInput transaction input "restore")
                |> Result.defaultWith invalidData)

            Ok()
        // boundary: Restore owns an untrusted backup and its unpublished staging Store; a staged StoreFailure rejects this operation.
        with failure ->
            Error failure.Message

    let restore limits source destination =
        fullPath source
        |> Result.bind (fun source ->
            fullPath destination
            |> Result.bind (fun destination ->
                if within source destination then
                    Error "Restore destination must be outside the backup."
                elif Directory.Exists destination || File.Exists destination then
                    Error "Backup destination already exists."
                else
                    restoreSnapshot limits source destination))
