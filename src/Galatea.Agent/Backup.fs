namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite

/// Prepares portable store snapshots under the exclusive source lock.
module Backup =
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

    /// Prepares an empty private directory owned by the caller for a single directory rename.
    let internal stage validate source staged =
        if Permissions.within source staged || Permissions.within staged source then
            Error "The store and backup directories must be separate."
        else
            try
                BackupFiles.withLockedSource source (fun copyTo ->
                    copyTo staged
                    validate staged
                    // SQLite can recover a hot journal or WAL inside this private directory.
                    let copied = Path.Combine(staged, "galatea.sqlite")
                    let ready = Path.Combine(staged, "publish.sqlite")
                    copyDatabase copied ready

                    for suffix in [ "-wal"; "-shm"; "-journal" ] do
                        File.Delete(copied + suffix)

                    File.Move(ready, copied, overwrite = true)
                    Ok())
            with
            | :? InvalidDataException
            | :? System.Text.Json.JsonException
            | :? SqliteException
            | :? UnauthorizedAccessException
            | :? IOException as failure -> Error failure.Message
