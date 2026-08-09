namespace Galatea.Runtime

open System
open System.Collections.Generic
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.Json
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type BackupOperation =
    | Create
    | Restore

[<RequireQualifiedAccess>]
type BackupLimit =
    | DatabaseBytes
    | ContentObjects
    | ContentObjectBytes
    | TotalContentBytes
    | ManifestBytes

[<RequireQualifiedAccess>]
type BackupLimitsError = Invalid of BackupLimit

type BackupLimits =
    private
        { maximumDatabaseBytesValue: int64
          maximumContentObjectsValue: int
          maximumContentObjectBytesValue: int64
          maximumTotalContentBytesValue: int64
          maximumManifestBytesValue: int64 }

module BackupLimits =
    let tryCreate
        maximumDatabaseBytes
        maximumContentObjects
        maximumContentObjectBytes
        maximumTotalContentBytes
        maximumManifestBytes
        =
        if maximumDatabaseBytes < 1L then
            Error(BackupLimitsError.Invalid BackupLimit.DatabaseBytes)
        elif maximumContentObjects < 0 || maximumContentObjects > Array.MaxLength then
            Error(BackupLimitsError.Invalid BackupLimit.ContentObjects)
        elif
            maximumContentObjectBytes < 0L
            || maximumContentObjectBytes > int64 Array.MaxLength
        then
            Error(BackupLimitsError.Invalid BackupLimit.ContentObjectBytes)
        elif maximumTotalContentBytes < 0L then
            Error(BackupLimitsError.Invalid BackupLimit.TotalContentBytes)
        elif maximumManifestBytes < 1L || maximumManifestBytes > int64 Array.MaxLength then
            Error(BackupLimitsError.Invalid BackupLimit.ManifestBytes)
        else
            Ok
                { maximumDatabaseBytesValue = maximumDatabaseBytes
                  maximumContentObjectsValue = maximumContentObjects
                  maximumContentObjectBytesValue = maximumContentObjectBytes
                  maximumTotalContentBytesValue = maximumTotalContentBytes
                  maximumManifestBytesValue = maximumManifestBytes }

    let internal maximumDatabaseBytes limits = limits.maximumDatabaseBytesValue
    let internal maximumContentObjects limits = limits.maximumContentObjectsValue
    let internal maximumContentObjectBytes limits = limits.maximumContentObjectBytesValue
    let internal maximumTotalContentBytes limits = limits.maximumTotalContentBytesValue
    let internal maximumManifestBytes limits = limits.maximumManifestBytesValue

[<RequireQualifiedAccess>]
type BackupFailure =
    | InvalidPath
    | OverlappingPath
    | Missing
    | AlreadyExists
    | InvalidLayout
    | InvalidManifest
    | UnsupportedFormat
    | LimitExceeded of BackupLimit
    | InvalidDatabase
    | AgentIdentityMismatch
    | ContentSetMismatch
    | InvalidContent of ContentDigest * ContentFailure
    | StorageFailure of message: string

type BackupError =
    { operation: BackupOperation
      path: string
      reason: BackupFailure }

module Backup =

    type private CatalogEntry =
        { digest: ContentDigest
          mediaType: string
          byteLength: int64 }

    type private DatabaseEntry =
        { digest: ContentDigest
          byteLength: int64 }

    type private Manifest =
        { agent: AgentId
          database: DatabaseEntry
          content: CatalogEntry list }

    exception private BackupAbort of BackupFailure

    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int private openDirectory(string path, int flags)

    [<DllImport("libc", EntryPoint = "fsync", SetLastError = true)>]
    extern int private fsyncDirectory(int descriptor)

    [<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
    extern int private closeDirectory(int descriptor)

    [<Literal>]
    let private manifestFileName = "manifest.json"

    [<Literal>]
    let private databaseFileName = "state.sqlite"

    [<Literal>]
    let private contentDirectoryName = "content"

    [<Literal>]
    let private formatIdentity = "galatea.agent-backup"

    [<Literal>]
    let private formatVersion = 1L

    let private abort reason = raise (BackupAbort reason)

    let private error operation path reason =
        Error
            { operation = operation
              path = path
              reason = reason }

    let private normalize operation (value: string) =
        if String.IsNullOrWhiteSpace value then
            error operation (if isNull value then "" else value) BackupFailure.InvalidPath
        else
            try
                Ok(Path.GetFullPath value)
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> error operation value BackupFailure.InvalidPath

    let private comparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let private inside (parent: string) (child: string) =
        let separator = Path.DirectorySeparatorChar.ToString()

        let root =
            parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        let candidate =
            child.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        String.Equals(root, candidate, comparison)
        || candidate.StartsWith(root + separator, comparison)

    let private syncDirectory path =
        if not (OperatingSystem.IsWindows()) then
            let descriptor = openDirectory (path, 0)

            if descriptor < 0 then
                raise (Win32Exception(Marshal.GetLastWin32Error(), "could not open backup directory"))

            try
                if fsyncDirectory descriptor <> 0 then
                    raise (Win32Exception(Marshal.GetLastWin32Error(), "could not flush backup directory"))
            finally
                closeDirectory descriptor |> ignore

    let private ensureDirectory path =
        let existed = Directory.Exists path
        Directory.CreateDirectory path |> ignore

        if not existed then
            let parent = Path.GetDirectoryName path

            if not (String.IsNullOrEmpty parent) then
                syncDirectory parent

    let private writeNew path (bytes: byte[]) =
        use stream =
            new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        stream.Write(bytes, 0, bytes.Length)
        stream.Flush true

    let private copyNew limit maximum source target =
        if not (File.Exists source) then
            abort BackupFailure.Missing

        use input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
        let length = input.Length

        if length < 0L || length > maximum then
            abort (BackupFailure.LimitExceeded limit)

        use output =
            new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        let buffer = Array.zeroCreate<byte> 81920
        let mutable remaining = length

        while remaining > 0L do
            let requested = min (int64 buffer.Length) remaining |> int
            let count = input.Read(buffer, 0, requested)

            if count = 0 then
                abort BackupFailure.InvalidLayout

            output.Write(buffer, 0, count)
            remaining <- remaining - int64 count

        if input.ReadByte() <> -1 then
            abort (BackupFailure.LimitExceeded limit)

        output.Flush true

    let private flushFile path =
        use stream =
            new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)

        stream.Flush true

    let private hashFile maximum path =
        if not (File.Exists path) then
            abort BackupFailure.Missing

        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
        let length = stream.Length

        if length < 0L || length > maximum then
            abort (BackupFailure.LimitExceeded BackupLimit.DatabaseBytes)

        use hasher = IncrementalHash.CreateHash HashAlgorithmName.SHA256
        let buffer = Array.zeroCreate<byte> 81920
        let mutable remaining = length

        while remaining > 0L do
            let requested = min (int64 buffer.Length) remaining |> int
            let count = stream.Read(buffer, 0, requested)

            if count = 0 then
                abort BackupFailure.InvalidDatabase

            hasher.AppendData(buffer, 0, count)
            remaining <- remaining - int64 count

        if stream.ReadByte() <> -1 then
            abort (BackupFailure.LimitExceeded BackupLimit.DatabaseBytes)

        let hash = hasher.GetHashAndReset()

        let digest =
            ContentDigest.tryParse (Convert.ToHexString(hash).ToLowerInvariant())
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid SHA-256 result: %A" failure))

        { digest = digest; byteLength = length }

    let private openDatabase mode path =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- path
        builder.Mode <- mode
        builder.Pooling <- false
        builder.Cache <- SqliteCacheMode.Private
        let connection = new SqliteConnection(builder.ToString())
        connection.Open()
        connection

    let private checkedTotal current amount =
        if amount < 0L || current > Int64.MaxValue - amount then
            abort (BackupFailure.LimitExceeded BackupLimit.TotalContentBytes)

        current + amount

    let private readCatalog limits (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use count = connection.CreateCommand()
        count.Transaction <- transaction
        count.CommandText <- "SELECT COUNT(*) FROM content_objects;"
        let objectCount = Convert.ToInt64(count.ExecuteScalar())

        if objectCount > int64 (BackupLimits.maximumContentObjects limits) then
            abort (BackupFailure.LimitExceeded BackupLimit.ContentObjects)

        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT digest, media_type, byte_length FROM content_objects ORDER BY digest;"
        use reader = command.ExecuteReader()
        let entries = ResizeArray<CatalogEntry>()
        let mutable total = 0L

        while reader.Read() do
            let digest =
                ContentDigest.tryParse (reader.GetString 0)
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)

            let mediaType = reader.GetString 1
            let byteLength = reader.GetInt64 2

            if byteLength > BackupLimits.maximumContentObjectBytes limits then
                abort (BackupFailure.LimitExceeded BackupLimit.ContentObjectBytes)

            total <- checkedTotal total byteLength

            if total > BackupLimits.maximumTotalContentBytes limits then
                abort (BackupFailure.LimitExceeded BackupLimit.TotalContentBytes)

            ExactContentRef.tryCreate digest mediaType byteLength None
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)
            |> ignore

            entries.Add
                { digest = digest
                  mediaType = mediaType
                  byteLength = byteLength }

        List.ofSeq entries

    let private readAgentId (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT agent_id FROM agents WHERE singleton = 1;"

        match command.ExecuteScalar() with
        | :? string as value ->
            AgentId.tryParse value
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)
        | _ -> abort BackupFailure.InvalidDatabase

    let private writeManifest limits path manifest =
        use buffer = new MemoryStream()

        use writer =
            new Utf8JsonWriter(buffer, JsonWriterOptions(Indented = false, SkipValidation = false))

        let enforceLimit () =
            writer.Flush()

            if buffer.Length > BackupLimits.maximumManifestBytes limits then
                abort (BackupFailure.LimitExceeded BackupLimit.ManifestBytes)

        writer.WriteStartObject()
        writer.WriteString("format", formatIdentity)
        writer.WriteNumber("format_version", formatVersion)
        writer.WriteString("schema_identity", Schema.identity)
        writer.WriteNumber("schema_version", Schema.version)
        writer.WriteString("agent_id", AgentId.toText manifest.agent)
        writer.WriteStartObject("database")
        writer.WriteString("file", databaseFileName)
        writer.WriteString("sha256", manifest.database.digest |> ContentDigest.toText)
        writer.WriteNumber("byte_length", manifest.database.byteLength)
        writer.WriteEndObject()
        writer.WriteStartArray("content")
        enforceLimit ()

        for entry in manifest.content do
            writer.WriteStartObject()
            writer.WriteString("digest", entry.digest |> ContentDigest.toText)
            writer.WriteString("media_type", entry.mediaType)
            writer.WriteNumber("byte_length", entry.byteLength)
            writer.WriteEndObject()
            enforceLimit ()

        writer.WriteEndArray()
        writer.WriteEndObject()
        enforceLimit ()
        let bytes = buffer.ToArray()

        writeNew path bytes

    let private fields (expected: string list) (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            abort BackupFailure.InvalidManifest

        let allowed = HashSet<string>(expected, StringComparer.Ordinal)
        let found = Dictionary<string, JsonElement>(StringComparer.Ordinal)

        for property in value.EnumerateObject() do
            if
                not (allowed.Contains property.Name)
                || not (found.TryAdd(property.Name, property.Value))
            then
                abort BackupFailure.InvalidManifest

        if found.Count <> allowed.Count then
            abort BackupFailure.InvalidManifest

        found

    let private textField (values: Dictionary<string, JsonElement>) name =
        let value = values[name]

        if value.ValueKind <> JsonValueKind.String || isNull (value.GetString()) then
            abort BackupFailure.InvalidManifest

        value.GetString()

    let private int64Field (values: Dictionary<string, JsonElement>) name =
        let value = values[name]
        let mutable result = 0L

        if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&result)) then
            abort BackupFailure.InvalidManifest

        result

    let private readManifest limits path =
        if not (File.Exists path) then
            abort BackupFailure.Missing

        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
        let length = stream.Length

        if length < 0L || length > BackupLimits.maximumManifestBytes limits then
            abort (BackupFailure.LimitExceeded BackupLimit.ManifestBytes)

        let bytes = Array.zeroCreate<byte> (int length)
        let mutable offset = 0

        while offset < bytes.Length do
            let count = stream.Read(bytes, offset, bytes.Length - offset)

            if count = 0 then
                abort BackupFailure.InvalidManifest

            offset <- offset + count

        if stream.ReadByte() <> -1 then
            abort (BackupFailure.LimitExceeded BackupLimit.ManifestBytes)

        use document =
            JsonDocument.Parse(
                bytes,
                JsonDocumentOptions(
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 16
                )
            )

        let root =
            fields
                [ "format"
                  "format_version"
                  "schema_identity"
                  "schema_version"
                  "agent_id"
                  "database"
                  "content" ]
                document.RootElement

        if
            not (String.Equals(textField root "format", formatIdentity, StringComparison.Ordinal))
            || int64Field root "format_version" <> formatVersion
            || not (String.Equals(textField root "schema_identity", Schema.identity, StringComparison.Ordinal))
            || int64Field root "schema_version" <> Schema.version
        then
            abort BackupFailure.UnsupportedFormat

        let agent =
            AgentId.tryParse (textField root "agent_id")
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)

        let database = fields [ "file"; "sha256"; "byte_length" ] root["database"]

        if not (String.Equals(textField database "file", databaseFileName, StringComparison.Ordinal)) then
            abort BackupFailure.InvalidManifest

        let databaseDigest =
            ContentDigest.tryParse (textField database "sha256")
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)

        let databaseLength = int64Field database "byte_length"

        if databaseLength < 0L || databaseLength > BackupLimits.maximumDatabaseBytes limits then
            abort (BackupFailure.LimitExceeded BackupLimit.DatabaseBytes)

        let contentValue = root["content"]

        if contentValue.ValueKind <> JsonValueKind.Array then
            abort BackupFailure.InvalidManifest

        let entries = ResizeArray<CatalogEntry>()
        let mutable previous: string option = None
        let mutable total = 0L

        for value in contentValue.EnumerateArray() do
            if entries.Count = BackupLimits.maximumContentObjects limits then
                abort (BackupFailure.LimitExceeded BackupLimit.ContentObjects)

            let item = fields [ "digest"; "media_type"; "byte_length" ] value
            let digestText = textField item "digest"

            match previous with
            | Some prior when StringComparer.Ordinal.Compare(prior, digestText) >= 0 ->
                abort BackupFailure.InvalidManifest
            | Some _
            | None -> previous <- Some digestText

            let digest =
                ContentDigest.tryParse digestText
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)

            let mediaType = textField item "media_type"
            let byteLength = int64Field item "byte_length"

            if byteLength < 0L || byteLength > BackupLimits.maximumContentObjectBytes limits then
                abort (BackupFailure.LimitExceeded BackupLimit.ContentObjectBytes)

            total <- checkedTotal total byteLength

            if total > BackupLimits.maximumTotalContentBytes limits then
                abort (BackupFailure.LimitExceeded BackupLimit.TotalContentBytes)

            ExactContentRef.tryCreate digest mediaType byteLength None
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)
            |> ignore

            entries.Add
                { digest = digest
                  mediaType = mediaType
                  byteLength = byteLength }

        { agent = agent
          database =
            { digest = databaseDigest
              byteLength = databaseLength }
          content = List.ofSeq entries }

    let private regularFile path =
        if not (File.Exists path) then
            abort BackupFailure.Missing

        let attributes = File.GetAttributes path

        if
            attributes.HasFlag FileAttributes.Directory
            || attributes.HasFlag FileAttributes.ReparsePoint
        then
            abort BackupFailure.InvalidLayout

    let private exactLayout limits (directory: string) (manifest: Manifest) =
        let rootEntries =
            Directory.EnumerateFileSystemEntries directory
            |> Seq.truncate 4
            |> Seq.map Path.GetFileName
            |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
            |> Seq.toList

        if rootEntries <> [ contentDirectoryName; manifestFileName; databaseFileName ] then
            abort BackupFailure.InvalidLayout

        let manifestPath = Path.Combine(directory, manifestFileName)
        let databasePath = Path.Combine(directory, databaseFileName)
        let contentPath = Path.Combine(directory, contentDirectoryName)
        regularFile manifestPath
        regularFile databasePath

        if
            not (Directory.Exists contentPath)
            || (File.GetAttributes contentPath).HasFlag FileAttributes.ReparsePoint
        then
            abort BackupFailure.InvalidLayout

        let expected = manifest.content |> List.map (_.digest >> ContentDigest.toText)

        let actual =
            Directory.EnumerateFileSystemEntries contentPath
            |> Seq.truncate (BackupLimits.maximumContentObjects limits + 1)
            |> Seq.map (fun path ->
                regularFile path
                Path.GetFileName path)
            |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
            |> Seq.toList

        if actual <> expected then
            abort BackupFailure.InvalidLayout

    let private validateArtifact limits directory =
        let manifest = readManifest limits (Path.Combine(directory, manifestFileName))
        exactLayout limits directory manifest
        let databasePath = Path.Combine(directory, databaseFileName)

        let actualDatabase =
            hashFile (BackupLimits.maximumDatabaseBytes limits) databasePath

        if actualDatabase <> manifest.database then
            abort BackupFailure.InvalidDatabase

        let store =
            Store.openExisting directory
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)

        let agent =
            Agent.openExisting directory
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)

        if Agent.id agent <> manifest.agent then
            abort BackupFailure.AgentIdentityMismatch

        use connection = Store.openConnection SqliteOpenMode.ReadOnly store
        use transaction = connection.BeginTransaction(true)
        let catalog = readCatalog limits connection transaction

        if catalog <> manifest.content then
            abort BackupFailure.ContentSetMismatch

        for entry in catalog do
            let reference =
                ExactContentRef.tryCreate entry.digest entry.mediaType entry.byteLength None
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)

            match
                Content.validateInTransaction
                    ContentOperation.Validate
                    (BackupLimits.maximumContentObjectBytes limits)
                    store
                    connection
                    transaction
                    reference
            with
            | Ok _ -> ()
            | Error failure -> abort (BackupFailure.InvalidContent(entry.digest, failure.reason))

        transaction.Commit()
        manifest

    let private stagingPath (finalPath: string) =
        let parent = Path.GetDirectoryName finalPath

        if String.IsNullOrEmpty parent then
            abort BackupFailure.InvalidPath

        ensureDirectory parent

        let name = DirectoryInfo(finalPath).Name
        Path.Combine(parent, "." + name + "." + Guid.NewGuid().ToString("N") + ".creating")

    let private deleteOwnedStaging path =
        try
            if Directory.Exists path then
                Directory.Delete(path, true)
        with _ ->
            ()

    let private publish staging finalPath =
        Directory.Move(staging, finalPath)
        syncDirectory (Path.GetDirectoryName finalPath)

    let private protect operation path action =
        try
            Ok(action ())
        with
        | BackupAbort failure -> error operation path failure
        | :? JsonException -> error operation path BackupFailure.InvalidManifest
        | :? SqliteException as failure -> error operation path (BackupFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error operation path (BackupFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure ->
            error operation path (BackupFailure.StorageFailure failure.Message)
        | :? Win32Exception as failure -> error operation path (BackupFailure.StorageFailure failure.Message)
        | :? InvalidOperationException as failure -> error operation path (BackupFailure.StorageFailure failure.Message)

    let private createSnapshot limits agent staging observer =
        let store = Agent.store agent
        let sourceDatabase = Store.databasePath store

        if FileInfo(sourceDatabase).Length > BackupLimits.maximumDatabaseBytes limits then
            abort (BackupFailure.LimitExceeded BackupLimit.DatabaseBytes)

        ensureDirectory staging
        let contentDirectory = Path.Combine(staging, contentDirectoryName)
        ensureDirectory contentDirectory

        use source = Store.openConnection SqliteOpenMode.ReadOnly store
        use sourceTransaction = source.BeginTransaction(true)
        let agentId = readAgentId source sourceTransaction

        if agentId <> Agent.id agent then
            abort BackupFailure.AgentIdentityMismatch

        let catalog = readCatalog limits source sourceTransaction
        observer ()
        let snapshotPath = Path.Combine(staging, databaseFileName)

        use destination = openDatabase SqliteOpenMode.ReadWriteCreate snapshotPath
        source.BackupDatabase destination
        destination.Close()
        flushFile snapshotPath

        if not (Schema.validate snapshotPath) then
            abort BackupFailure.InvalidDatabase

        use snapshot = openDatabase SqliteOpenMode.ReadOnly snapshotPath
        use snapshotTransaction = snapshot.BeginTransaction(true)
        let snapshotCatalog = readCatalog limits snapshot snapshotTransaction
        snapshotTransaction.Commit()

        if snapshotCatalog <> catalog then
            abort BackupFailure.ContentSetMismatch

        for entry in catalog do
            let reference =
                ExactContentRef.tryCreate entry.digest entry.mediaType entry.byteLength None
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)

            match
                Content.validateInTransaction
                    ContentOperation.Read
                    (BackupLimits.maximumContentObjectBytes limits)
                    store
                    source
                    sourceTransaction
                    reference
            with
            | Error failure -> abort (BackupFailure.InvalidContent(entry.digest, failure.reason))
            | Ok bytes -> writeNew (Path.Combine(contentDirectory, entry.digest |> ContentDigest.toText)) bytes

        sourceTransaction.Commit()
        syncDirectory contentDirectory

        let database = hashFile (BackupLimits.maximumDatabaseBytes limits) snapshotPath

        writeManifest
            limits
            (Path.Combine(staging, manifestFileName))
            { agent = agentId
              database = database
              content = catalog }

        syncDirectory staging

    let internal createWithObserver limits agent backupDirectory observer =
        match normalize BackupOperation.Create backupDirectory with
        | Error failure -> Error failure
        | Ok finalPath ->
            let sourcePath = agent |> Agent.store |> Store.directoryPath

            if inside sourcePath finalPath || inside finalPath sourcePath then
                error BackupOperation.Create finalPath BackupFailure.OverlappingPath
            elif File.Exists finalPath || Directory.Exists finalPath then
                error BackupOperation.Create finalPath BackupFailure.AlreadyExists
            else
                let mutable staging = ""
                let mutable published = false

                let result =
                    protect BackupOperation.Create finalPath (fun () ->
                        staging <- stagingPath finalPath
                        Directory.CreateDirectory staging |> ignore
                        createSnapshot limits agent staging observer
                        validateArtifact limits staging |> ignore
                        publish staging finalPath
                        published <- true)

                if not published && not (String.IsNullOrEmpty staging) then
                    deleteOwnedStaging staging

                result

    let create limits agent backupDirectory =
        createWithObserver limits agent backupDirectory ignore

    let private copyArtifact limits source staging manifest =
        ensureDirectory staging
        let contentTarget = Path.Combine(staging, contentDirectoryName)
        ensureDirectory contentTarget

        copyNew
            BackupLimit.ManifestBytes
            (BackupLimits.maximumManifestBytes limits)
            (Path.Combine(source, manifestFileName))
            (Path.Combine(staging, manifestFileName))

        copyNew
            BackupLimit.DatabaseBytes
            (BackupLimits.maximumDatabaseBytes limits)
            (Path.Combine(source, databaseFileName))
            (Path.Combine(staging, databaseFileName))

        for entry in manifest.content do
            copyNew
                BackupLimit.ContentObjectBytes
                (BackupLimits.maximumContentObjectBytes limits)
                (Path.Combine(source, contentDirectoryName, entry.digest |> ContentDigest.toText))
                (Path.Combine(contentTarget, entry.digest |> ContentDigest.toText))

        syncDirectory contentTarget
        syncDirectory staging

    let private fenceRestoredDispatcher restoredAt staging =
        let store =
            Store.openExisting staging
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)

        use connection = Store.openConnection SqliteOpenMode.ReadWrite store
        use transaction = connection.BeginTransaction(false)
        let (Instant at) = restoredAt

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "UPDATE dispatcher_state SET status = 'fenced', fenced_at = @fenced_at WHERE singleton = 1 AND status = 'active';"

        command.Parameters.AddWithValue("@fenced_at", at) |> ignore
        command.ExecuteNonQuery() |> ignore
        transaction.Commit()
        flushFile (Path.Combine(staging, databaseFileName))

    let restore limits restoredAt backupDirectory targetDirectory =
        match normalize BackupOperation.Restore backupDirectory, normalize BackupOperation.Restore targetDirectory with
        | Error failure, _
        | _, Error failure -> Error failure
        | Ok source, Ok finalPath ->
            if inside source finalPath || inside finalPath source then
                error BackupOperation.Restore finalPath BackupFailure.OverlappingPath
            elif not (Directory.Exists source) then
                error BackupOperation.Restore source BackupFailure.Missing
            elif File.Exists finalPath || Directory.Exists finalPath then
                error BackupOperation.Restore finalPath BackupFailure.AlreadyExists
            else
                let mutable staging = ""
                let mutable published = false

                let result =
                    protect BackupOperation.Restore finalPath (fun () ->
                        let sourceManifest = readManifest limits (Path.Combine(source, manifestFileName))
                        exactLayout limits source sourceManifest
                        staging <- stagingPath finalPath
                        Directory.CreateDirectory staging |> ignore
                        copyArtifact limits source staging sourceManifest
                        validateArtifact limits staging |> ignore
                        File.Delete(Path.Combine(staging, manifestFileName))
                        syncDirectory staging
                        fenceRestoredDispatcher restoredAt staging

                        if not (Schema.validate (Path.Combine(staging, databaseFileName))) then
                            abort BackupFailure.InvalidDatabase

                        let restored =
                            Agent.openExisting staging
                            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)

                        if Agent.id restored <> sourceManifest.agent then
                            abort BackupFailure.AgentIdentityMismatch

                        publish staging finalPath
                        published <- true

                        Agent.openExisting finalPath
                        |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase))

                if not published && not (String.IsNullOrEmpty staging) then
                    deleteOwnedStaging staging

                result
