namespace Galatea.Runtime

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type ContentOperation =
    | Publish
    | Validate
    | Read
    | Collect

[<RequireQualifiedAccess>]
type ContentFailure =
    | InvalidContent of ContentError
    | Missing
    | ReferenceMismatch
    | Corrupt
    | StorageFailure of message: string

type ContentError =
    { operation: ContentOperation
      digest: ContentDigest option
      reason: ContentFailure }

[<RequireQualifiedAccess>]
type ContentCollectionLimit =
    | Values
    | Objects
    | FileEntries

[<RequireQualifiedAccess>]
type ContentCollectionLimitsError = Invalid of ContentCollectionLimit

type ContentCollectionLimits =
    private
        { maximumValuesValue: int
          maximumObjectsValue: int
          maximumFileEntriesValue: int }

module ContentCollectionLimits =
    let tryCreate maximumValues maximumObjects maximumFileEntries =
        if maximumValues < 1 then
            Error(ContentCollectionLimitsError.Invalid ContentCollectionLimit.Values)
        elif maximumObjects < 1 then
            Error(ContentCollectionLimitsError.Invalid ContentCollectionLimit.Objects)
        elif maximumFileEntries < 1 then
            Error(ContentCollectionLimitsError.Invalid ContentCollectionLimit.FileEntries)
        else
            Ok
                { maximumValuesValue = maximumValues
                  maximumObjectsValue = maximumObjects
                  maximumFileEntriesValue = maximumFileEntries }

    let internal maximumValues limits = limits.maximumValuesValue
    let internal maximumObjects limits = limits.maximumObjectsValue
    let internal maximumFileEntries limits = limits.maximumFileEntriesValue

type ContentCollection =
    private
        { removedValuesValue: int
          removedObjectsValue: int
          removedFilesValue: int
          moreValue: bool }

module ContentCollection =
    let removedValues collection = collection.removedValuesValue
    let removedObjects collection = collection.removedObjectsValue
    let removedFiles collection = collection.removedFilesValue
    let hasMore collection = collection.moreValue

module Content =

    type private CatalogEntry =
        { mediaType: string; byteLength: int64 }

    [<Literal>]
    let private unreferencedValues =
        "SELECT c.content_id FROM content_values c WHERE NOT EXISTS (SELECT 1 FROM profile p WHERE p.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM history h WHERE h.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM events e WHERE e.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM goals g WHERE g.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM memories m WHERE m.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM state_changes s WHERE s.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM actions a WHERE a.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM action_attempts a WHERE a.request_content_id = c.content_id OR a.notification_rule_content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM action_changes a WHERE a.content_id = c.content_id OR a.running_handle_content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM subagents s WHERE s.initial_content_id = c.content_id OR s.terminal_content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM subagent_commands s WHERE s.content_id = c.content_id) AND NOT EXISTS (SELECT 1 FROM reminders r WHERE r.content_id = c.content_id) ORDER BY c.content_position"

    [<Literal>]
    let private unreferencedObjects =
        "SELECT o.digest FROM content_objects o WHERE NOT EXISTS (SELECT 1 FROM content_parts p WHERE p.digest = o.digest) AND NOT EXISTS (SELECT 1 FROM goal_evidence e WHERE e.kind = 'content' AND e.reference = o.digest) AND NOT EXISTS (SELECT 1 FROM memory_evidence e WHERE e.kind = 'content' AND e.reference = o.digest) ORDER BY o.digest"

    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int private openDirectory(string path, int flags)

    [<DllImport("libc", EntryPoint = "fsync", SetLastError = true)>]
    extern int private fsyncDirectory(int descriptor)

    [<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
    extern int private closeDirectory(int descriptor)

    [<DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern bool private moveFileDurable(string source, string target, int flags)

    [<Literal>]
    let private writeThrough = 0x8

    let private error operation digest reason =
        Error
            { operation = operation
              digest = digest
              reason = reason }

    let private storageFailure (failure: exn) =
        ContentFailure.StorageFailure failure.Message

    let private contentDirectory store =
        Path.Combine(Store.directoryPath store, "content")

    let private contentPath store digest =
        Path.Combine(contentDirectory store, ContentDigest.toText digest)

    let private syncDirectory directory =
        if not (OperatingSystem.IsWindows()) then
            let descriptor = openDirectory (directory, 0)

            if descriptor < 0 then
                raise (Win32Exception(Marshal.GetLastWin32Error(), "could not open content directory"))

            try
                if fsyncDirectory descriptor <> 0 then
                    raise (Win32Exception(Marshal.GetLastWin32Error(), "could not flush content directory"))
            finally
                closeDirectory descriptor |> ignore

    let private ensureContentDirectory store =
        let directory = contentDirectory store
        let existed = Directory.Exists directory
        Directory.CreateDirectory directory |> ignore

        if not existed then
            syncDirectory (Store.directoryPath store)

        directory

    let private promoteDurable source target =
        if OperatingSystem.IsWindows() then
            let rec attempt (remaining: int) (delayMilliseconds: int) =
                if moveFileDurable (source, target, writeThrough) then
                    ()
                else
                    let code = Marshal.GetLastWin32Error()

                    if remaining > 0 && (code = 32 || code = 33) then
                        Threading.Thread.Sleep delayMilliseconds
                        attempt (remaining - 1) (min 100 (delayMilliseconds * 2))
                    else
                        raise (Win32Exception(code, "could not publish durable content"))

            attempt 8 10
        else
            File.Move(source, target, false)
            syncDirectory (Path.GetDirectoryName target)

    let private writeDurable (directory: string) (path: string) (bytes: byte[]) =
        let stagingPath =
            Path.Combine(
                directory,
                "."
                + Path.GetFileName(path)
                + "."
                + Guid.NewGuid().ToString("N")
                + ".publishing"
            )

        try
            let writeStaging () =
                use stream =
                    new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                stream.Write(bytes, 0, bytes.Length)
                stream.Flush true

            writeStaging ()

            try
                promoteDurable stagingPath path
            with failure ->
                if not (File.Exists path) then
                    raise failure
        finally
            try
                if File.Exists stagingPath then
                    File.Delete stagingPath
            with _ ->
                ()

    let private readCatalog (connection: SqliteConnection) (transaction: SqliteTransaction) digest =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT media_type, byte_length FROM content_objects WHERE digest = @digest;"

        command.Parameters.AddWithValue("@digest", ContentDigest.toText digest)
        |> ignore

        use reader = command.ExecuteReader()

        if reader.Read() then
            Some
                { mediaType = reader.GetString 0
                  byteLength = reader.GetInt64 1 }
        else
            None

    let private insertCatalog
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        digest
        mediaType
        byteLength
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "INSERT INTO content_objects(digest, media_type, byte_length) VALUES (@digest, @media_type, @byte_length);"

        command.Parameters.AddWithValue("@digest", ContentDigest.toText digest)
        |> ignore

        command.Parameters.AddWithValue("@media_type", mediaType) |> ignore
        command.Parameters.AddWithValue("@byte_length", byteLength) |> ignore
        command.ExecuteNonQuery() |> ignore

    let private referenceMatches entry reference =
        entry.byteLength = ExactContentRef.byteLength reference
        && String.Equals(entry.mediaType, ExactContentRef.mediaType reference, StringComparison.Ordinal)

    let private readFile operation maximumBytes store reference =
        let digest = ExactContentRef.digest reference
        let expectedLength = ExactContentRef.byteLength reference

        if maximumBytes < 0L then
            error
                operation
                (Some digest)
                (ContentFailure.InvalidContent(ContentError.InvalidLimit ContentValueLimit.Bytes))
        elif expectedLength > maximumBytes || expectedLength > int64 Array.MaxLength then
            error
                operation
                (Some digest)
                (ContentFailure.InvalidContent(ContentError.LimitExceeded ContentValueLimit.Bytes))
        else
            let path = contentPath store digest

            try
                use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

                if stream.Length <> expectedLength then
                    error operation (Some digest) ContentFailure.Corrupt
                else
                    let bytes = Array.zeroCreate<byte> (int expectedLength)

                    try
                        stream.ReadExactly bytes

                        if stream.ReadByte() <> -1 then
                            error operation (Some digest) ContentFailure.Corrupt
                        else
                            match ContentDigest.compute maximumBytes bytes with
                            | Ok actual when actual = digest -> Ok bytes
                            | Ok _
                            | Error _ -> error operation (Some digest) ContentFailure.Corrupt
                    with :? EndOfStreamException ->
                        error operation (Some digest) ContentFailure.Corrupt
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> error operation (Some digest) ContentFailure.Missing

    let private protect operation digest action =
        try
            action ()
        with
        | :? InvalidOperationException as failure -> error operation digest (storageFailure failure)
        | :? SqliteException as failure -> error operation digest (storageFailure failure)
        | :? IOException as failure -> error operation digest (storageFailure failure)
        | :? UnauthorizedAccessException as failure -> error operation digest (storageFailure failure)
        | :? Win32Exception as failure -> error operation digest (storageFailure failure)

    let private prepare maximumBytes mediaType (bytes: byte[]) =
        match ContentDigest.compute maximumBytes bytes with
        | Error failure -> error ContentOperation.Publish None (ContentFailure.InvalidContent failure)
        | Ok _ ->
            let snapshot = Array.copy bytes

            match ContentDigest.compute maximumBytes snapshot with
            | Error failure -> error ContentOperation.Publish None (ContentFailure.InvalidContent failure)
            | Ok digest ->
                match ExactContentRef.tryCreate digest mediaType snapshot.LongLength None with
                | Error failure -> error ContentOperation.Publish (Some digest) (ContentFailure.InvalidContent failure)
                | Ok reference -> Ok(reference, snapshot)

    let publish maximumBytes store mediaType bytes =
        match prepare maximumBytes mediaType bytes with
        | Error failure -> Error failure
        | Ok(reference, snapshot) ->
            let digest = ExactContentRef.digest reference

            protect ContentOperation.Publish (Some digest) (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite store
                use transaction = connection.BeginTransaction(false)

                match readCatalog connection transaction digest with
                | Some entry when not (referenceMatches entry reference) ->
                    error ContentOperation.Publish (Some digest) ContentFailure.ReferenceMismatch
                | Some _ ->
                    match readFile ContentOperation.Publish maximumBytes store reference with
                    | Error failure -> Error failure
                    | Ok _ ->
                        transaction.Commit()
                        Ok reference
                | None ->
                    let directory = ensureContentDirectory store
                    let path = contentPath store digest

                    if not (File.Exists path) then
                        writeDurable directory path snapshot

                    match readFile ContentOperation.Publish maximumBytes store reference with
                    | Error failure -> Error failure
                    | Ok _ ->
                        insertCatalog
                            connection
                            transaction
                            digest
                            (ExactContentRef.mediaType reference)
                            snapshot.LongLength

                        transaction.Commit()
                        Ok reference)

    let internal validateInTransaction
        operation
        maximumBytes
        store
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        reference
        =
        let digest = ExactContentRef.digest reference

        match readCatalog connection transaction digest with
        | None -> error operation (Some digest) ContentFailure.Missing
        | Some entry when not (referenceMatches entry reference) ->
            error operation (Some digest) ContentFailure.ReferenceMismatch
        | Some _ -> readFile operation maximumBytes store reference

    let private readValidated operation maximumBytes store reference =
        let digest = ExactContentRef.digest reference

        protect operation (Some digest) (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly store
            use transaction = connection.BeginTransaction(true)

            match validateInTransaction operation maximumBytes store connection transaction reference with
            | Error failure -> Error failure
            | Ok bytes ->
                transaction.Commit()
                Ok bytes)

    let validate maximumBytes store reference =
        readValidated ContentOperation.Validate maximumBytes store reference
        |> Result.map ignore

    let read maximumBytes store reference =
        readValidated ContentOperation.Read maximumBytes store reference

    let find maximumBytes store digest =
        protect ContentOperation.Read (Some digest) (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly store
            use transaction = connection.BeginTransaction(true)

            match readCatalog connection transaction digest with
            | None ->
                transaction.Commit()
                Ok None
            | Some entry ->
                match ExactContentRef.tryCreate digest entry.mediaType entry.byteLength None with
                | Error _ -> error ContentOperation.Read (Some digest) ContentFailure.Corrupt
                | Ok reference ->
                    match
                        validateInTransaction ContentOperation.Read maximumBytes store connection transaction reference
                    with
                    | Error failure -> Error failure
                    | Ok bytes ->
                        transaction.Commit()
                        Ok(Some(reference, bytes)))

    let collectOrphan store digest =
        protect ContentOperation.Collect (Some digest) (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadWrite store
            use transaction = connection.BeginTransaction(false)

            match readCatalog connection transaction digest with
            | Some _ ->
                transaction.Commit()
                Ok false
            | None ->
                let directory = contentDirectory store
                let path = contentPath store digest
                let exists = File.Exists path

                if exists then
                    File.Delete path
                    syncDirectory directory

                transaction.Commit()
                Ok exists)

    let private selectBounded (connection: SqliteConnection) (transaction: SqliteTransaction) sql maximum =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql + " LIMIT @limit;"
        command.Parameters.AddWithValue("@limit", maximum) |> ignore
        use reader = command.ExecuteReader()
        let values = ResizeArray<string>()

        while reader.Read() do
            values.Add(reader.GetString 0)

        List.ofSeq values

    let private hasAny (connection: SqliteConnection) (transaction: SqliteTransaction) sql =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT EXISTS(" + sql + " LIMIT 1);"
        Convert.ToInt64(command.ExecuteScalar()) = 1L

    let private executeForValue (connection: SqliteConnection) (transaction: SqliteTransaction) sql parameter value =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql
        command.Parameters.AddWithValue(parameter, value) |> ignore
        command.ExecuteNonQuery()

    let private removeDatabaseGarbage limits store =
        protect ContentOperation.Collect None (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadWrite store
            use transaction = connection.BeginTransaction(false)

            let values =
                selectBounded connection transaction unreferencedValues (ContentCollectionLimits.maximumValues limits)

            for contentId in values do
                executeForValue
                    connection
                    transaction
                    "DELETE FROM content_parts WHERE content_id = @content_id;"
                    "@content_id"
                    contentId
                |> ignore

                let removed =
                    executeForValue
                        connection
                        transaction
                        "DELETE FROM content_values WHERE content_id = @content_id;"
                        "@content_id"
                        contentId

                if removed <> 1 then
                    invalidOp "unreferenced content changed during collection"

            let objects =
                selectBounded
                    connection
                    transaction
                    unreferencedObjects
                    (ContentCollectionLimits.maximumObjects limits)

            for digest in objects do
                let removed =
                    executeForValue
                        connection
                        transaction
                        "DELETE FROM content_objects WHERE digest = @digest;"
                        "@digest"
                        digest

                if removed <> 1 then
                    invalidOp "unreferenced content object changed during collection"

            let more =
                hasAny connection transaction unreferencedValues
                || hasAny connection transaction unreferencedObjects

            transaction.Commit()

            let digests =
                objects
                |> List.map (fun value ->
                    ContentDigest.tryParse value
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid collected content digest: %A" failure)))

            Ok(List.length values, List.length objects, digests, more))

    let private collectNamedFiles store digests =
        let rec collect removed =
            function
            | [] -> Ok removed
            | digest :: tail ->
                match collectOrphan store digest with
                | Error failure -> Error failure
                | Ok true -> collect (removed + 1) tail
                | Ok false -> collect removed tail

        collect 0 digests

    let private scanOrphans limits store =
        protect ContentOperation.Collect None (fun () ->
            let directory = contentDirectory store

            if not (Directory.Exists directory) then
                Ok([], false)
            else
                use entries = Directory.EnumerateFiles(directory).GetEnumerator()
                let digests = ResizeArray<ContentDigest>()
                let mutable scanned = 0

                while scanned < ContentCollectionLimits.maximumFileEntries limits
                      && entries.MoveNext() do
                    scanned <- scanned + 1

                    match Path.GetFileName(entries.Current) |> ContentDigest.tryParse with
                    | Ok digest -> digests.Add digest
                    | Error _ -> ()

                let truncated = entries.MoveNext()
                Ok(List.ofSeq digests, truncated))

    let collect limits store =
        match removeDatabaseGarbage limits store with
        | Error failure -> Error failure
        | Ok(removedValues, removedObjects, removedDigests, databaseHasMore) ->
            match collectNamedFiles store removedDigests with
            | Error failure -> Error failure
            | Ok removedAfterCatalog ->
                match scanOrphans limits store with
                | Error failure -> Error failure
                | Ok(orphanDigests, scanTruncated) ->
                    match collectNamedFiles store orphanDigests with
                    | Error failure -> Error failure
                    | Ok removedOrphans ->
                        Ok
                            { removedValuesValue = removedValues
                              removedObjectsValue = removedObjects
                              removedFilesValue = removedAfterCatalog + removedOrphans
                              moreValue = databaseHasMore || scanTruncated }
