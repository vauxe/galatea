namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite

/// Portable copies of a store: the database and every Session directory. Both operations need exclusive
/// access, so no host is running against the store while it is copied or replaced.
module Backup =
    let private database directory = Path.Combine(directory, "agent.sqlite")

    /// Holds the store lock exclusively, or returns None while any host has the store open.
    let private exclusive (directory: string) =
        Directory.CreateDirectory directory |> ignore

        try
            Some(
                new FileStream(
                    Path.Combine(directory, "store.lock"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None
                )
            )
        with :? IOException ->
            None

    let rec private copyTree (source: string) (target: string) =
        Directory.CreateDirectory target |> ignore

        for file in Directory.EnumerateFiles source do
            File.Copy(file, Path.Combine(target, Path.GetFileName file |> nonNull))

        for folder in Directory.EnumerateDirectories source do
            copyTree folder (Path.Combine(target, Path.GetFileName folder |> nonNull))

    let private empty (directory: string) =
        not (Directory.Exists directory)
        || Seq.isEmpty (Directory.EnumerateFileSystemEntries directory)

    let private copyDatabase (source: string) (target: string) =
        use from =
            new SqliteConnection($"Data Source=%s{source};Mode=ReadOnly;Pooling=False")

        use into = new SqliteConnection($"Data Source=%s{target};Pooling=False")
        from.Open()
        into.Open()
        from.BackupDatabase into

    /// Copies a store into an empty destination directory.
    let create (storeDirectory: string) (destination: string) =
        if not (File.Exists(database storeDirectory)) then
            Error "There is no store to back up."
        elif not (empty destination) then
            Error "The backup destination must be absent or empty."
        else
            match exclusive storeDirectory with
            | None -> Error "A host is using the store. Stop it before backing up."
            | Some held ->
                use _held = held
                Directory.CreateDirectory destination |> ignore
                copyDatabase (database storeDirectory) (database destination)

                let sessions = Path.Combine(storeDirectory, "sessions")

                if Directory.Exists sessions then
                    copyTree sessions (Path.Combine(destination, "sessions"))

                Ok()

    /// Restores a backup into a directory that holds no store yet.
    let restore (source: string) (storeDirectory: string) =
        if not (File.Exists(database source)) then
            Error "The source is not a store backup."
        elif File.Exists(database storeDirectory) then
            Error "A store already exists here. Restore into a fresh application data directory."
        else
            match exclusive storeDirectory with
            | None -> Error "A host is using the store directory."
            | Some held ->
                use _held = held
                copyDatabase (database source) (database storeDirectory)

                let sessions = Path.Combine(source, "sessions")

                if Directory.Exists sessions then
                    copyTree sessions (Path.Combine(storeDirectory, "sessions"))

                Ok()
