namespace Galatea.Runtime

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text.Json
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type BackupLimit =
    | DatabaseBytes
    | ContentObjects
    | ContentObjectBytes
    | TotalContentBytes
    | ManifestBytes

type BackupLimits =
    private
        { maximumDatabaseBytes: int64
          maximumContentObjects: int
          maximumContentObjectBytes: int64
          maximumTotalContentBytes: int64
          maximumManifestBytes: int64 }

module BackupLimits =
    let tryCreate databaseBytes contentObjects contentObjectBytes totalContentBytes manifestBytes =
        if databaseBytes < 1L then
            Error BackupLimit.DatabaseBytes
        elif contentObjects < 0 then
            Error BackupLimit.ContentObjects
        elif contentObjectBytes < 0L || contentObjectBytes > int64 Array.MaxLength then
            Error BackupLimit.ContentObjectBytes
        elif totalContentBytes < 0L then
            Error BackupLimit.TotalContentBytes
        elif manifestBytes < 1L || manifestBytes > int64 Array.MaxLength then
            Error BackupLimit.ManifestBytes
        else
            Ok
                { maximumDatabaseBytes = databaseBytes
                  maximumContentObjects = contentObjects
                  maximumContentObjectBytes = contentObjectBytes
                  maximumTotalContentBytes = totalContentBytes
                  maximumManifestBytes = manifestBytes }

[<RequireQualifiedAccess>]
type BackupOperation =
    | Create
    | Restore

[<RequireQualifiedAccess>]
type BackupFailure =
    | InvalidPath
    | OverlappingPath
    | Missing
    | AlreadyExists
    | InvalidLayout
    | InvalidManifest
    | LimitExceeded of BackupLimit
    | InvalidDatabase
    | AgentIdentityMismatch
    | ContentSetMismatch
    | InvalidContent of ContentDigest
    | Storage of string

type BackupError =
    { operation: BackupOperation
      path: string
      reason: BackupFailure }

module Backup =

    type private ContentEntry =
        { digest: ContentDigest
          mediaType: string
          byteLength: int64 }

    type private DatabaseEntry =
        { digest: ContentDigest
          byteLength: int64 }

    type private Manifest =
        { agent: AgentId
          database: DatabaseEntry
          content: ContentEntry list }

    exception private Abort of BackupFailure

    [<Literal>]
    let private databaseFileName = "agent.sqlite"

    [<Literal>]
    let private manifestFileName = "manifest.json"

    [<Literal>]
    let private contentDirectoryName = "content"

    let private abort reason = raise (Abort reason)

    let private error operation path reason =
        Error
            { operation = operation
              path = path
              reason = reason }

    let private normalize operation (value: string | null) =
        match Option.ofObj value with
        | None -> error operation "" BackupFailure.InvalidPath
        | Some value when String.IsNullOrWhiteSpace value -> error operation value BackupFailure.InvalidPath
        | Some value ->
            try
                Ok(Path.GetFullPath value)
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> error operation value BackupFailure.InvalidPath

    let private pathPart label getter path =
        getter path
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp (sprintf "path has no %s: %s" label path))

    let private parentDirectory path =
        pathPart "parent directory" Path.GetDirectoryName path

    let private fileName path =
        pathPart "file name" Path.GetFileName path

    let private pathComparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let private containsPath (parent: string) (child: string) =
        let parent =
            parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        let child =
            child.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        String.Equals(parent, child, pathComparison)
        || child.StartsWith(parent + Path.DirectorySeparatorChar.ToString(), pathComparison)

    let private openDatabase mode path =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- path
        builder.Mode <- mode
        builder.Pooling <- false
        builder.Cache <- SqliteCacheMode.Private
        let connection = new SqliteConnection(builder.ToString())
        connection.Open()
        connection

    let private digestBytes (bytes: byte[]) =
        ContentDigest.tryParse (Convert.ToHexString(bytes).ToLowerInvariant())
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid SHA-256 digest: %A" failure))

    let private digestFile limit maximum path : DatabaseEntry =
        if not (File.Exists path) then
            abort BackupFailure.Missing

        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if stream.Length < 0L || stream.Length > maximum then
            abort (BackupFailure.LimitExceeded limit)

        { digest = SHA256.HashData(stream) |> digestBytes
          byteLength = stream.Length }

    let private checkedTotal total amount =
        if amount < 0L || total > Int64.MaxValue - amount then
            abort (BackupFailure.LimitExceeded BackupLimit.TotalContentBytes)

        total + amount

    let private readCatalog limits (connection: SqliteConnection) : ContentEntry list =
        use transaction = connection.BeginTransaction()
        use count = connection.CreateCommand()
        count.Transaction <- transaction
        count.CommandText <- "SELECT COUNT(*) FROM content_objects;"

        if Convert.ToInt64(count.ExecuteScalar()) > int64 limits.maximumContentObjects then
            abort (BackupFailure.LimitExceeded BackupLimit.ContentObjects)

        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT digest, media_type, byte_length FROM content_objects ORDER BY digest;"
        use reader = command.ExecuteReader()
        let entries = ResizeArray<ContentEntry>()
        let mutable total = 0L

        while reader.Read() do
            let digest =
                ContentDigest.tryParse (reader.GetString 0)
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)

            let mediaType = reader.GetString 1
            let byteLength = reader.GetInt64 2

            if byteLength > limits.maximumContentObjectBytes then
                abort (BackupFailure.LimitExceeded BackupLimit.ContentObjectBytes)

            total <- checkedTotal total byteLength

            if total > limits.maximumTotalContentBytes then
                abort (BackupFailure.LimitExceeded BackupLimit.TotalContentBytes)

            ExactContentRef.tryCreate digest mediaType byteLength None
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)
            |> ignore

            entries.Add
                { digest = digest
                  mediaType = mediaType
                  byteLength = byteLength }

        reader.Close()
        transaction.Commit()
        List.ofSeq entries

    let private validateDatabase limits path =
        let database = digestFile BackupLimit.DatabaseBytes limits.maximumDatabaseBytes path
        use connection = openDatabase SqliteOpenMode.ReadOnly path

        match AgentStoreSchema.validate connection with
        | Error _ -> abort BackupFailure.InvalidDatabase
        | Ok() -> ()

        use integrity = connection.CreateCommand()
        integrity.CommandText <- "PRAGMA integrity_check;"

        if not (String.Equals(Convert.ToString(integrity.ExecuteScalar()), "ok", StringComparison.Ordinal)) then
            abort BackupFailure.InvalidDatabase

        use state = connection.CreateCommand()
        state.CommandText <- "SELECT payload FROM state WHERE id = 'current';"

        let agent =
            match state.ExecuteScalar() with
            | :? (byte array) as payload ->
                Codec.decode<AgentState> payload
                |> Result.map AgentState.agent
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidDatabase)
            | _ -> abort BackupFailure.InvalidDatabase

        agent, database, readCatalog limits connection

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

        if value.ValueKind <> JsonValueKind.String then
            abort BackupFailure.InvalidManifest

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> abort BackupFailure.InvalidManifest)

    let private int64Field (values: Dictionary<string, JsonElement>) name =
        let mutable parsed = 0L

        if
            values[name].ValueKind <> JsonValueKind.Number
            || not (values[name].TryGetInt64(&parsed))
        then
            abort BackupFailure.InvalidManifest

        parsed

    let private readManifest limits path =
        if not (File.Exists path) then
            abort BackupFailure.Missing

        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        if stream.Length < 0L || stream.Length > limits.maximumManifestBytes then
            abort (BackupFailure.LimitExceeded BackupLimit.ManifestBytes)

        let bytes = Array.zeroCreate<byte> (int stream.Length)
        stream.ReadExactly bytes

        use document =
            JsonDocument.Parse(
                bytes,
                JsonDocumentOptions(
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 16
                )
            )

        let root = fields [ "agent_id"; "database"; "content" ] document.RootElement

        let agent =
            AgentId.tryParse (textField root "agent_id")
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)

        let databaseValue = fields [ "sha256"; "byte_length" ] root["database"]

        let database =
            { digest =
                ContentDigest.tryParse (textField databaseValue "sha256")
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)
              byteLength = int64Field databaseValue "byte_length" }

        if database.byteLength < 0L || database.byteLength > limits.maximumDatabaseBytes then
            abort (BackupFailure.LimitExceeded BackupLimit.DatabaseBytes)

        let contentValue = root["content"]

        if contentValue.ValueKind <> JsonValueKind.Array then
            abort BackupFailure.InvalidManifest

        let entries = ResizeArray<ContentEntry>()
        let mutable prior: string option = None
        let mutable total = 0L

        for value in contentValue.EnumerateArray() do
            if entries.Count = limits.maximumContentObjects then
                abort (BackupFailure.LimitExceeded BackupLimit.ContentObjects)

            let item = fields [ "digest"; "media_type"; "byte_length" ] value
            let digestText = textField item "digest"

            match prior with
            | Some previous when StringComparer.Ordinal.Compare(previous, digestText) >= 0 ->
                abort BackupFailure.InvalidManifest
            | _ -> prior <- Some digestText

            let digest =
                ContentDigest.tryParse digestText
                |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)

            let mediaType = textField item "media_type"
            let byteLength = int64Field item "byte_length"

            if byteLength < 0L || byteLength > limits.maximumContentObjectBytes then
                abort (BackupFailure.LimitExceeded BackupLimit.ContentObjectBytes)

            total <- checkedTotal total byteLength

            if total > limits.maximumTotalContentBytes then
                abort (BackupFailure.LimitExceeded BackupLimit.TotalContentBytes)

            ExactContentRef.tryCreate digest mediaType byteLength None
            |> Result.defaultWith (fun _ -> abort BackupFailure.InvalidManifest)
            |> ignore

            entries.Add
                { digest = digest
                  mediaType = mediaType
                  byteLength = byteLength }

        { agent = agent
          database = database
          content = List.ofSeq entries }

    let private writeManifest limits path manifest =
        use buffer = new MemoryStream()

        use writer =
            new Utf8JsonWriter(buffer, JsonWriterOptions(Indented = false, SkipValidation = false))

        let enforce () =
            writer.Flush()

            if buffer.Length > limits.maximumManifestBytes then
                abort (BackupFailure.LimitExceeded BackupLimit.ManifestBytes)

        writer.WriteStartObject()
        writer.WriteString("agent_id", AgentId.toText manifest.agent)
        writer.WriteStartObject("database")
        writer.WriteString("sha256", manifest.database.digest |> ContentDigest.toText)
        writer.WriteNumber("byte_length", manifest.database.byteLength)
        writer.WriteEndObject()
        writer.WriteStartArray("content")
        enforce ()

        for entry in manifest.content do
            writer.WriteStartObject()
            writer.WriteString("digest", entry.digest |> ContentDigest.toText)
            writer.WriteString("media_type", entry.mediaType)
            writer.WriteNumber("byte_length", entry.byteLength)
            writer.WriteEndObject()
            enforce ()

        writer.WriteEndArray()
        writer.WriteEndObject()
        enforce ()

        use output =
            new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        let bytes = buffer.ToArray()
        output.Write bytes
        output.Flush true

    let private copyFile limit maximum source target =
        if not (File.Exists source) then
            abort BackupFailure.Missing

        use input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)

        if input.Length < 0L || input.Length > maximum then
            abort (BackupFailure.LimitExceeded limit)

        use output =
            new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        input.CopyTo output
        output.Flush true

    let private contentPath (root: string) (digest: ContentDigest) =
        Path.Combine(root, contentDirectoryName, ContentDigest.toText digest)

    let private validateContentFile (limits: BackupLimits) (root: string) (entry: ContentEntry) =
        let path = contentPath root entry.digest

        let actual =
            digestFile BackupLimit.ContentObjectBytes limits.maximumContentObjectBytes path

        if actual.byteLength <> entry.byteLength || actual.digest <> entry.digest then
            abort (BackupFailure.InvalidContent entry.digest)

    let private exactLayout (root: string) (manifest: Manifest) =
        let rootInfo = DirectoryInfo root

        if not rootInfo.Exists || rootInfo.Attributes.HasFlag FileAttributes.ReparsePoint then
            abort BackupFailure.InvalidLayout

        let files =
            rootInfo.GetFiles()
            |> Array.map _.Name
            |> Array.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))

        if files <> [| databaseFileName; manifestFileName |] then
            abort BackupFailure.InvalidLayout

        let directories = rootInfo.GetDirectories()

        if
            directories.Length <> 1
            || directories[0].Name <> contentDirectoryName
            || directories[0].Attributes.HasFlag FileAttributes.ReparsePoint
        then
            abort BackupFailure.InvalidLayout

        if directories[0].GetDirectories().Length <> 0 then
            abort BackupFailure.InvalidLayout

        let expected =
            manifest.content
            |> List.map (fun entry -> entry.digest |> ContentDigest.toText)
            |> List.toArray

        let actual =
            directories[0].GetFiles()
            |> Array.map (fun file ->
                if file.Attributes.HasFlag FileAttributes.ReparsePoint then
                    abort BackupFailure.InvalidLayout

                file.Name)
            |> Array.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))

        if actual <> expected then
            abort BackupFailure.ContentSetMismatch

    let private validateArtifact limits root =
        let manifest = readManifest limits (Path.Combine(root, manifestFileName))
        exactLayout root manifest

        let agent, database, catalog =
            validateDatabase limits (Path.Combine(root, databaseFileName))

        if agent <> manifest.agent then
            abort BackupFailure.AgentIdentityMismatch

        if database <> manifest.database then
            abort BackupFailure.InvalidDatabase

        if catalog <> manifest.content then
            abort BackupFailure.ContentSetMismatch

        manifest.content |> List.iter (validateContentFile limits root)
        manifest

    let private stagingPath (finalPath: string) =
        let parent = parentDirectory finalPath
        let name = fileName finalPath
        Path.Combine(parent, "." + name + "." + Guid.NewGuid().ToString("N") + ".tmp")

    let private protect operation path work =
        try
            work ()
            Ok()
        with
        | Abort reason -> error operation path reason
        | :? JsonException -> error operation path BackupFailure.InvalidManifest
        | :? IOException as failure -> error operation path (BackupFailure.Storage failure.Message)
        | :? UnauthorizedAccessException as failure -> error operation path (BackupFailure.Storage failure.Message)
        | :? SqliteException as failure -> error operation path (BackupFailure.Storage failure.Message)
        | :? InvalidOperationException as failure -> error operation path (BackupFailure.Storage failure.Message)

    let private removeStaging path =
        if Directory.Exists path then
            Directory.Delete(path, true)

    let private snapshot limits store staging =
        Directory.CreateDirectory staging |> ignore
        Directory.CreateDirectory(Path.Combine(staging, contentDirectoryName)) |> ignore
        let snapshotPath = Path.Combine(staging, databaseFileName)

        AgentStore.withContentLock store (fun () ->
            use source = openDatabase SqliteOpenMode.ReadOnly (AgentStore.databasePath store)
            use destination = openDatabase SqliteOpenMode.ReadWriteCreate snapshotPath
            source.BackupDatabase destination
            destination.Close()

            use flush =
                new FileStream(snapshotPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)

            flush.Flush true

            let agent, database, catalog = validateDatabase limits snapshotPath

            for entry in catalog do
                let sourcePath =
                    contentPath (parentDirectory (AgentStore.databasePath store)) entry.digest

                let targetPath = contentPath staging entry.digest
                copyFile BackupLimit.ContentObjectBytes limits.maximumContentObjectBytes sourcePath targetPath
                validateContentFile limits staging entry

            writeManifest
                limits
                (Path.Combine(staging, manifestFileName))
                { agent = agent
                  database = database
                  content = catalog })

    let create limits store backupDirectory =
        match normalize BackupOperation.Create backupDirectory with
        | Error failure -> Error failure
        | Ok target ->
            let source = parentDirectory (AgentStore.databasePath store)

            if containsPath source target || containsPath target source then
                error BackupOperation.Create target BackupFailure.OverlappingPath
            elif File.Exists target || Directory.Exists target then
                error BackupOperation.Create target BackupFailure.AlreadyExists
            else
                let staging = stagingPath target

                match
                    protect BackupOperation.Create target (fun () ->
                        snapshot limits store staging
                        validateArtifact limits staging |> ignore
                        Directory.Move(staging, target))
                with
                | Ok() -> Ok()
                | Error failure ->
                    try
                        removeStaging staging
                    with _ ->
                        ()

                    Error failure

    let restore limits backupDirectory targetDirectory =
        match normalize BackupOperation.Restore backupDirectory, normalize BackupOperation.Restore targetDirectory with
        | Error failure, _
        | _, Error failure -> Error failure
        | Ok source, Ok target ->
            if containsPath source target || containsPath target source then
                error BackupOperation.Restore target BackupFailure.OverlappingPath
            elif not (Directory.Exists source) then
                error BackupOperation.Restore source BackupFailure.Missing
            elif File.Exists target || Directory.Exists target then
                error BackupOperation.Restore target BackupFailure.AlreadyExists
            else
                let staging = stagingPath target
                let mutable restored: AgentStore option = None

                match
                    protect BackupOperation.Restore target (fun () ->
                        let manifest = validateArtifact limits source
                        Directory.CreateDirectory staging |> ignore
                        Directory.CreateDirectory(Path.Combine(staging, contentDirectoryName)) |> ignore

                        copyFile
                            BackupLimit.DatabaseBytes
                            limits.maximumDatabaseBytes
                            (Path.Combine(source, databaseFileName))
                            (Path.Combine(staging, databaseFileName))

                        for entry in manifest.content do
                            copyFile
                                BackupLimit.ContentObjectBytes
                                limits.maximumContentObjectBytes
                                (contentPath source entry.digest)
                                (contentPath staging entry.digest)

                        let agent, database, catalog =
                            validateDatabase limits (Path.Combine(staging, databaseFileName))

                        if agent <> manifest.agent then
                            abort BackupFailure.AgentIdentityMismatch

                        if database <> manifest.database then
                            abort BackupFailure.InvalidDatabase

                        if catalog <> manifest.content then
                            abort BackupFailure.ContentSetMismatch

                        manifest.content |> List.iter (validateContentFile limits staging)
                        Directory.Move(staging, target)

                        restored <-
                            AgentStore.openExisting target
                            |> Result.mapError (fun failure -> BackupFailure.Storage(sprintf "%A" failure))
                            |> Result.defaultWith abort
                            |> Some)
                with
                | Ok() ->
                    match restored with
                    | Some store ->
                        AgentViews.rebuild store |> ignore
                        Ok store
                    | None -> error BackupOperation.Restore target BackupFailure.InvalidDatabase
                | Error failure ->
                    try
                        removeStaging staging
                    with _ ->
                        ()

                    Error failure
