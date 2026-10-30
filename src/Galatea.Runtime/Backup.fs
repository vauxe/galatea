namespace Galatea.Runtime

open System
open System.IO
open System.Security.Cryptography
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
    let private require = Database.require

    let private fullPath path =
        if not (Path.IsPathFullyQualified(path: string)) then
            invalidOp "Backup paths must be absolute."

        Path.GetFullPath path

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
            invalidOp "Backup paths cannot be links or devices."

        attributes

    let private copyFile (source: string) (target: string) (relative: string) =
        if (direct source).HasFlag FileAttributes.Directory then
            invalidOp "Expected a backup file."

        let parent =
            Path.GetDirectoryName target
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp "Invalid backup path.")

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
                        invalidOp "A source file changed during backup."

                    hash.AppendData(buffer, 0, count)
                    output.Write(buffer, 0, count)

            if copied <> length then
                invalidOp "A source file changed during backup."

            output.Flush true
            Convert.ToHexStringLower(hash.GetHashAndReset())
        // Notes can be edited outside Runtime. Refuse an observed change instead
        // of publishing a file assembled from different versions.
        input.Position <- 0L

        if
            input.Length <> length
            || Convert.ToHexStringLower(SHA256.HashData input) <> digest
        then
            invalidOp "A source file changed during backup."

        { path = relative
          byteLength = length
          digest = digest }

    let private hashFile (path: string) (relative: string) =
        if (direct path).HasFlag FileAttributes.Directory then
            invalidOp "Expected a backup file."

        use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        { path = relative
          byteLength = input.Length
          digest = SHA256.HashData input |> Convert.ToHexStringLower }

    let private within root path =
        let relative = Path.GetRelativePath(root, path)

        not (Path.IsPathFullyQualified relative)
        && relative <> ".."
        && not (relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal))

    let private publish target action =
        let target = fullPath target

        if Directory.Exists target || File.Exists target then
            invalidOp "Backup destination already exists."

        let staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp"

        try
            directory staging
            action staging
            Directory.Move(staging, target)
        finally
            if Directory.Exists staging then
                Directory.Delete(staging, true)

    let createWithEvidence (store: Store) notesRoot destination (evidenceRoots: (string * string) list) =
        try
            let notesRoot = fullPath notesRoot
            let destination = fullPath destination

            if within store.Directory destination || within notesRoot destination then
                invalidOp "Backup destination must be outside the store and notes directories."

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
                                invalidOp "Portable backup names cannot contain backslashes."

                            manifestBytes <- manifestBytes + int64 (Utf8.byteCount file.path) + 128L

                            if manifestBytes > manifestLimit then
                                invalidOp "Backup manifest exceeds 32 MiB."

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
                                |> require
                                |> ContentDigest.toText

                            let relative = "store/content/" + digest

                            let file =
                                copyFile
                                    (Path.Combine(store.Directory, "content", digest))
                                    (Path.Combine(staging, "store", "content", digest))
                                    relative

                            if file.digest <> digest || file.byteLength <> reader.GetInt64 1 then
                                invalidOp "Retained content does not match its database metadata."

                            add file

                        let rec copyNotes source relative depth =
                            if depth > 128 then
                                invalidOp "Notes directory is too deep for a portable backup."

                            if not ((direct source).HasFlag FileAttributes.Directory) then
                                invalidOp "Notes root must be a directory."

                            for path in Directory.EnumerateFileSystemEntries source do
                                let name =
                                    Path.GetFileName path
                                    |> Option.ofObj
                                    |> Option.defaultWith (fun () -> invalidOp "Invalid notes path.")

                                let relative = relative + "/" + name

                                if (direct path).HasFlag FileAttributes.Directory then
                                    copyNotes path relative (depth + 1)
                                elif
                                    not (
                                        (relative.StartsWith("store/evidence/", StringComparison.Ordinal)
                                         && name = "worker.lock")
                                        || (not evidenceRoots.IsEmpty
                                            && relative = "store/evidence/availability.json")
                                    )
                                then
                                    add (
                                        copyFile
                                            path
                                            (Path.Combine(
                                                staging,
                                                relative.Replace('/', Path.DirectorySeparatorChar)
                                            ))
                                            relative
                                    )

                        if Directory.Exists notesRoot then
                            copyNotes notesRoot "notes" 0

                        let archived = Path.Combine(store.Directory, "evidence")

                        if Directory.Exists archived then
                            copyNotes archived "store/evidence" 0

                        for name, source in evidenceRoots do
                            if
                                String.IsNullOrWhiteSpace name
                                || name |> Seq.exists (fun c -> not (Char.IsAsciiLetterOrDigit c || c = '-'))
                            then
                                invalidOp "Evidence name must be one path segment."

                            if Directory.Exists source then
                                copyNotes source ("store/evidence/" + name) 0

                        if not evidenceRoots.IsEmpty then
                            let relative = "store/evidence/availability.json"
                            let target = Path.Combine(staging, "store", "evidence", "availability.json")
                            directory (Path.GetDirectoryName target |> Option.ofObj |> Option.get)

                            let inventory =
                                {| retained_evidence_present = Directory.Exists archived
                                   sources =
                                    evidenceRoots
                                    |> List.map (fun (name, source) ->
                                        {| path = "store/evidence/" + name
                                           available = Directory.Exists source
                                           missing =
                                            if Directory.Exists source then
                                                None
                                            else
                                                Some "No local evidence directory was available at backup." |})
                                   scope =
                                    "Only manifest-listed files are retained. Missing files and external effects cannot be reconstructed." |}

                            File.WriteAllBytes(target, Serialization.encode inventory)
                            add (hashFile target relative)

                        let manifest =
                            { notesRoot = notesRoot
                              files = List.ofSeq files }

                        let bytes = Serialization.encode manifest

                        if int64 bytes.Length > manifestLimit then
                            invalidOp "Backup manifest exceeds 32 MiB."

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
        with failure ->
            Error failure.Message

    let create store notesRoot destination =
        createWithEvidence store notesRoot destination []

    let private readManifest source =
        let path = Path.Combine(source, "manifest.json")
        direct source |> ignore
        direct path |> ignore
        use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if input.Length > manifestLimit then
            invalidOp "Backup manifest exceeds 32 MiB."

        let bytes = Array.zeroCreate<byte> (int input.Length)
        input.ReadExactly bytes
        let manifest = Serialization.decode<BackupManifest> bytes

        if not (Path.IsPathFullyQualified manifest.notesRoot) then
            invalidOp "Backup notes root must be an absolute path."

        manifest

    let private entryPath root relative =
        if
            String.IsNullOrWhiteSpace relative
            || relative.Contains('\\')
            || relative.Contains('\u0000')
        then
            invalidOp "Invalid backup entry path."

        let parts = relative.Split('/')

        if parts |> Array.exists (fun part -> part = "" || part = "." || part = "..") then
            invalidOp "Invalid backup entry path."

        if relative.StartsWith("store/content/", StringComparison.Ordinal) then
            if parts.Length <> 3 then
                invalidOp "Invalid content entry path."

            ContentDigest.tryParse parts[2]
            |> Result.mapError _.Message
            |> require
            |> ignore

        if
            relative <> "store/agent.sqlite"
            && not (relative.StartsWith("store/content/", StringComparison.Ordinal))
            && not (relative.StartsWith("notes/", StringComparison.Ordinal))
            && not (relative.StartsWith("store/evidence/", StringComparison.Ordinal))
        then
            invalidOp "Unknown backup entry."

        let path =
            Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)))

        if not (within root path) then
            invalidOp "Backup entry escapes its directory."

        let mutable current = root

        for part in parts do
            current <- Path.Combine(current, part)

            if File.Exists current || Directory.Exists current then
                direct current |> ignore

        path

    let restore limits source destination =
        try
            let source = fullPath source
            let destination = fullPath destination

            if within source destination then
                invalidOp "Restore destination must be outside the backup."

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
                invalidOp "Backup must contain one database."

            publish destination (fun staging ->
                directory (Path.Combine(staging, "notes"))

                for entry in manifest.files do
                    let sourcePath = entryPath source entry.path
                    let targetPath = entryPath staging entry.path

                    if not (identities.Add targetPath) || entry.byteLength < 0L then
                        invalidOp "Duplicate or invalid backup entry."

                    ContentDigest.tryParse entry.digest
                    |> Result.mapError _.Message
                    |> require
                    |> ignore

                    let copied = copyFile sourcePath targetPath entry.path

                    if copied.byteLength <> entry.byteLength || copied.digest <> entry.digest then
                        invalidOp "Backup file failed integrity verification."

                let filesByPath =
                    manifest.files |> List.map (fun entry -> entry.path, entry) |> Map.ofList

                use restored = Store.openDirectory (Path.Combine(staging, "store")) |> require
                let notes = Path.Combine(destination, "notes")

                let remap (path: string) =
                    if Path.IsPathFullyQualified path && within manifest.notesRoot path then
                        Path.GetFullPath(Path.Combine(notes, Path.GetRelativePath(manifest.notesRoot, path)))
                    else
                        path

                restored.Transact(fun transaction ->
                    let integrity =
                        match scalar transaction "PRAGMA quick_check;" [] with
                        | :? string as value -> value
                        | _ -> invalidOp "Backup integrity result is missing."

                    if integrity <> "ok" then
                        invalidOp "Backup database failed integrity verification."

                    if
                        query transaction "PRAGMA foreign_key_check;" [] (fun _ -> true)
                        |> List.isEmpty
                        |> not
                    then
                        invalidOp "Backup database has broken record references."

                    for digest, length in
                        query
                            transaction
                            "SELECT digest, byte_length FROM content_objects WHERE available = 1;"
                            []
                            (fun reader -> reader.GetString 0, reader.GetInt64 1) do
                        let relative = "store/content/" + digest

                        if
                            filesByPath
                            |> Map.tryFind relative
                            |> Option.exists (fun entry -> entry.digest = digest && entry.byteLength = length)
                            |> not
                        then
                            invalidOp "Backup is missing retained content."

                    let sessions =
                        query transaction "SELECT payload FROM sessions;" [] (fun reader ->
                            Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0))

                    let remapBinding (binding: SessionBinding) =
                        { binding with
                            workingDirectory = remap binding.workingDirectory
                            readScope = List.map remap binding.readScope
                            writeScope = List.map remap binding.writeScope }

                    for session in sessions do
                        let updated =
                            { session with
                                binding = remapBinding session.binding
                                assignment =
                                    session.assignment
                                    |> Option.map (fun assignment ->
                                        { assignment with
                                            grant =
                                                { assignment.grant with
                                                    binding = remapBinding assignment.grant.binding } }) }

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
                                      string position
                                      Guid.NewGuid().ToString("N") ]
                                |> Result.mapError _.Message
                                |> require
                              session = session.id
                              position = position
                              source = InputSource.Runtime "restore"
                              kind = InputKind.Notice
                              content =
                                content
                                    limits
                                    "Restored from a verified backup. This Session is paused. Notes paths refer to the restored notes directory; existing Call bindings are unchanged." }

                        appendInput transaction input "restore")
                |> require)

            Ok()
        with failure ->
            Error failure.Message
