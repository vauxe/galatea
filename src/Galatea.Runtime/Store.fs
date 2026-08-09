namespace Galatea.Runtime

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type StoreOperation =
    | Create
    | Open

[<RequireQualifiedAccess>]
type StoreFailure =
    | InvalidPath
    | Missing
    | AlreadyExists
    | UnsupportedSchema
    | InvalidDatabase
    | StorageFailure of message: string

type StoreError =
    { operation: StoreOperation
      databasePath: string
      reason: StoreFailure }

type Store =
    private
        { directoryPath: string
          statePath: string }

module Store =

    [<DllImport("libc", EntryPoint = "link", SetLastError = true)>]
    extern int private createHardLink(string existingPath, string newPath)

    [<Literal>]
    let private stateFileName = "state.sqlite"

    let databasePath store = store.statePath
    let directoryPath store = store.directoryPath

    let internal openConnection mode store =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- store.statePath
        builder.Mode <- mode
        builder.Pooling <- false
        builder.Cache <- SqliteCacheMode.Private
        let connection = new SqliteConnection(builder.ToString())
        connection.Open()

        use configuration = connection.CreateCommand()
        configuration.CommandText <- "PRAGMA foreign_keys=ON; PRAGMA trusted_schema=OFF; PRAGMA busy_timeout=5000;"
        configuration.ExecuteNonQuery() |> ignore
        connection

    let private error operation databasePath reason =
        Error
            { operation = operation
              databasePath = databasePath
              reason = reason }

    let private tryPaths operation (directory: string) =
        if String.IsNullOrWhiteSpace directory then
            error operation (if isNull directory then "" else directory) StoreFailure.InvalidPath
        else
            try
                let directoryPath = Path.GetFullPath directory
                Ok(directoryPath, Path.Combine(directoryPath, stateFileName))
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> error operation directory StoreFailure.InvalidPath

    let private storageFailure (failure: exn) =
        StoreFailure.StorageFailure failure.Message

    let private invalidDatabase (failure: SqliteException) =
        match failure.SqliteErrorCode with
        | 11
        | 26 -> StoreFailure.InvalidDatabase
        | _ -> storageFailure failure

    let private validated operation directoryPath databasePath =
        try
            if Schema.validate databasePath then
                Ok
                    { directoryPath = directoryPath
                      statePath = databasePath }
            else
                error operation databasePath StoreFailure.UnsupportedSchema
        with
        | :? SqliteException as failure -> error operation databasePath (invalidDatabase failure)
        | :? IOException as failure -> error operation databasePath (storageFailure failure)
        | :? UnauthorizedAccessException as failure -> error operation databasePath (storageFailure failure)

    let openExisting directory =
        match tryPaths StoreOperation.Open directory with
        | Error failure -> Error failure
        | Ok(directoryPath, databasePath) ->
            if not (File.Exists databasePath) then
                error StoreOperation.Open databasePath StoreFailure.Missing
            else
                validated StoreOperation.Open directoryPath databasePath

    let private deleteOwnedStaging stagingPath =
        try
            if File.Exists stagingPath then
                File.Delete stagingPath
        with _ ->
            ()

    let private reserveStaging directoryPath =
        let stagingPath =
            Path.Combine(directoryPath, ".state.sqlite." + Guid.NewGuid().ToString("N") + ".creating")

        use stream =
            new FileStream(stagingPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)

        stagingPath

    let private flushToDisk stagingPath =
        use stream =
            new FileStream(stagingPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)

        stream.Flush true

    let private publishNoReplace stagingPath databasePath =
        if OperatingSystem.IsWindows() then
            File.Move(stagingPath, databasePath, false)
        else
            // File.Move without overwrite performs a check followed by rename on Unix. Two creators can both pass
            // that check and replace each other. A same-directory hard link publishes the inode atomically and fails
            // when the destination already exists.
            if createHardLink (stagingPath, databasePath) <> 0 then
                let failure =
                    Win32Exception(Marshal.GetLastWin32Error(), "could not publish agent store")

                raise (IOException(failure.Message, failure))

            try
                File.Delete stagingPath
            with _ ->
                ()

    let internal createWith initialize directory =
        match tryPaths StoreOperation.Create directory with
        | Error failure -> Error failure
        | Ok(directoryPath, databasePath) ->
            try
                Directory.CreateDirectory directoryPath |> ignore

                if File.Exists databasePath || Directory.Exists databasePath then
                    error StoreOperation.Create databasePath StoreFailure.AlreadyExists
                else
                    let stagingPath = reserveStaging directoryPath

                    try
                        Schema.initialize stagingPath

                        initialize
                            { directoryPath = directoryPath
                              statePath = stagingPath }

                        if not (Schema.validate stagingPath) then
                            error StoreOperation.Create databasePath StoreFailure.InvalidDatabase
                        else
                            flushToDisk stagingPath

                            try
                                publishNoReplace stagingPath databasePath

                                Ok
                                    { directoryPath = directoryPath
                                      statePath = databasePath }
                            with :? IOException as failure ->
                                if File.Exists databasePath || Directory.Exists databasePath then
                                    error StoreOperation.Create databasePath StoreFailure.AlreadyExists
                                else
                                    error StoreOperation.Create databasePath (storageFailure failure)
                    finally
                        deleteOwnedStaging stagingPath
            with
            | :? SqliteException as failure -> error StoreOperation.Create databasePath (invalidDatabase failure)
            | :? IOException as failure -> error StoreOperation.Create databasePath (storageFailure failure)
            | :? UnauthorizedAccessException as failure ->
                error StoreOperation.Create databasePath (storageFailure failure)

    let create directory = createWith ignore directory
