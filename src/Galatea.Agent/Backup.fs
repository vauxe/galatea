namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open Galatea.UnixFileStatus

/// Portable copies of a store: the database and every Session directory. Both operations need exclusive
/// access, so no host is running against the store while it is copied or replaced.
module Backup =
    let private database directory =
        Path.Combine(directory, "galatea.sqlite")

    let private empty (directory: string) =
        if Directory.Exists directory then
            Seq.isEmpty (Directory.EnumerateFileSystemEntries directory)
        else
            not (File.Exists directory)

    let private overlap left right =
        Permissions.within left right || Permissions.within right left

    let private copyDatabase (source: string) (target: string) =
        use from =
            new SqliteConnection(
                SqliteConnectionStringBuilder(DataSource = source, Mode = SqliteOpenMode.ReadWrite, Pooling = false)
                    .ToString()
            )

        use into =
            new SqliteConnection(SqliteConnectionStringBuilder(DataSource = target, Pooling = false).ToString())

        from.Open()
        into.Open()
        from.BackupDatabase into

    let private withSource source action =
        try
            BackupFiles.withLockedSource source action
        with
        | :? InvalidDataException
        | :? System.Text.Json.JsonException
        | :? SqliteException
        | :? UnauthorizedAccessException
        | :? IOException as failure -> Error failure.Message

    let internal copy validate copyTo target =
        let snapshot = Path.Combine(target, ".sqlite-" + Guid.NewGuid().ToString("N"))

        Galatea.UnixFileStatus.createPrivateDirectory snapshot

        try
            copyTo snapshot
            validate snapshot
            // SQLite may recover a hot journal or WAL only inside this private copy.
            let ready = Path.Combine(snapshot, "publish.sqlite")
            copyDatabase (database snapshot) ready
            let sessions = Path.Combine(snapshot, "sessions")

            if Directory.Exists sessions then
                Directory.Move(sessions, Path.Combine(target, "sessions"))

            File.Move(ready, database target)
        finally
            Directory.Delete(snapshot, true)

    /// Copies a store into an empty destination directory.
    let create (storeDirectory: string) (destination: string) =
        if overlap storeDirectory destination then
            Error "The store and backup directories must be separate."
        elif not (File.Exists(database storeDirectory)) then
            Error "There is no galatea.sqlite store to back up."
        elif not (empty destination) then
            Error "The backup destination must be absent or empty."
        else
            withSource storeDirectory (fun copyTo ->
                Directory.CreateDirectory destination |> ignore
                copy ignore copyTo destination
                Ok())

    /// Restores a backup into an absent or empty directory.
    let restore (source: string) (storeDirectory: string) =
        if overlap source storeDirectory then
            Error "The backup and store directories must be separate."
        elif not (File.Exists(database source)) then
            Error "The backup must contain a regular galatea.sqlite file."
        elif not (empty storeDirectory) then
            Error "The restore destination must be absent or empty."
        else
            withSource source (fun copyTo ->
                Directory.CreateDirectory storeDirectory |> ignore
                let lockPath = Path.Combine(storeDirectory, "store.lock")

                // The destination was empty. Only this exclusive creator may remove the lock on failure.
                use held = openLock lockPath StoreLockMode.Exclusive true

                let mutable restored = false

                try
                    if
                        Directory.EnumerateFileSystemEntries storeDirectory
                        |> Seq.exists (fun entry -> entry <> lockPath)
                    then
                        Error "The restore destination must be absent or empty."
                    else
                        copy Store.Validate copyTo storeDirectory
                        restored <- true
                        Ok()
                finally
                    if not restored && Galatea.UnixFileStatus.matchesEntry held lockPath then
                        File.Delete lockPath)
