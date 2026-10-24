namespace Galatea.App

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Protocol
open Galatea.Runtime

/// Operator workspace operations. The host supplies the authority and the
/// effective Session (or unsent draft) scopes; request text never grants scope.
module internal ClientWorkspace =
    type private GitChange =
        { path: string
          index: string
          worktree: string
          untracked: bool
          conflicted: bool
          renamed_from: string option }

    let private resolve authority workdir scopes path =
        let full =
            LocalFilePath.resolve FileTools.limits authority workdir path
            |> Failures.require

        if scopes |> List.exists (fun scope -> LocalFilePath.within scope full) then
            full
        else
            invalidOp "Path is outside the current workspace scope."

    let private runGit (cancellation: CancellationToken) environment accepted workdir arguments input =
        let start = ProcessStartInfo("git", UseShellExecute = false)
        start.WorkingDirectory <- workdir
        start.RedirectStandardOutput <- true
        start.RedirectStandardError <- true
        start.RedirectStandardInput <- Option.isSome input

        for name in
            start.Environment.Keys
            |> Seq.filter (fun name -> name.StartsWith("GIT_", StringComparison.Ordinal))
            |> Seq.toArray do
            start.Environment.Remove name |> ignore

        start.Environment["GIT_OPTIONAL_LOCKS"] <- "0"
        start.Environment["GIT_TERMINAL_PROMPT"] <- "0"
        start.Environment["LC_ALL"] <- "C"

        for name, value in environment do
            start.Environment[name] <- value

        for argument in arguments do
            start.ArgumentList.Add argument

        use gitProcess = new Process(StartInfo = start)

        if not (gitProcess.Start()) then
            invalidOp "Could not start Git."

        let readBounded (stream: Stream) =
            task {
                use output = new MemoryStream()
                let buffer = Array.zeroCreate<byte> 8192
                let mutable reading = true

                while reading do
                    let! count = stream.ReadAsync(buffer.AsMemory())

                    if count = 0 then
                        reading <- false
                    elif output.Length + int64 count > 1_048_576L then
                        // Git would otherwise block on the unread pipe and surface as a timeout.
                        gitProcess.Kill(true)
                        raise (InvalidDataException "Git output exceeds 1 MiB.")
                    else
                        output.Write(buffer, 0, count)

                return Utf8.decode (output.ToArray())
            }

        let output = readBounded gitProcess.StandardOutput.BaseStream
        let error = readBounded gitProcess.StandardError.BaseStream

        let sending =
            input
            |> Option.map (fun value ->
                task {
                    do! gitProcess.StandardInput.WriteAsync(value: string)
                    gitProcess.StandardInput.Close()
                })

        try
            // Each query is bounded on its own and by the client request that asked for it.
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 5.)

            try
                gitProcess.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult()
            with :? OperationCanceledException ->
                gitProcess.Kill(true)
                cancellation.ThrowIfCancellationRequested()
                invalidOp "Git query timed out."

            let stdout = output.GetAwaiter().GetResult()
            let stderr = error.GetAwaiter().GetResult()
            sending |> Option.iter (fun task -> task.GetAwaiter().GetResult())

            if not (List.contains gitProcess.ExitCode accepted) then
                invalidOp ("Git query failed: " + stderr.Trim())

            stdout
        with failure ->
            if not gitProcess.HasExited then
                gitProcess.Kill(true)

            raise failure

    // Only metadata discovery reads repository configuration. Actual queries use a private Git directory with
    // no executable configuration, while sharing the original immutable objects and read-only index.
    let private gitMetadata cancellation accepted workdir arguments =
        runGit cancellation [] accepted workdir arguments None

    let private gitWithInput cancellation accepted workdir arguments input =
        let locations =
            gitMetadata
                cancellation
                [ 0 ]
                workdir
                [ "rev-parse"
                  "--path-format=absolute"
                  "--git-dir"
                  "--git-common-dir"
                  "--show-toplevel"
                  "--show-object-format" ]
            |> _.TrimEnd('\n')
            |> _.Split('\n')

        if locations.Length <> 4 || not (List.contains locations[3] [ "sha1"; "sha256" ]) then
            invalidOp "Unsupported Git repository layout or object format."

        let gitDirectory, commonDirectory, root, objectFormat =
            locations[0], locations[1], locations[2], locations[3]

        let head =
            gitMetadata cancellation [ 0; 1 ] workdir [ "rev-parse"; "--verify"; "--quiet"; "HEAD" ]
            |> _.Trim()

        if head = "" then
            gitMetadata cancellation [ 0 ] workdir [ "symbolic-ref"; "--quiet"; "HEAD" ]
            |> ignore
        elif
            head.Length <> (if objectFormat = "sha1" then 40 else 64)
            || not (head |> Seq.forall Uri.IsHexDigit)
        then
            invalidOp "Git returned an invalid HEAD object identity."

        let view =
            Path.Combine(Path.GetTempPath(), "galatea-git-view-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory view |> ignore

        try
            Directory.CreateDirectory(Path.Combine(view, "refs")) |> ignore
            Directory.CreateDirectory(Path.Combine(view, "objects")) |> ignore
            Directory.CreateDirectory(Path.Combine(view, "info")) |> ignore
            File.WriteAllText(Path.Combine(view, "HEAD"), (if head = "" then "ref: refs/heads/unborn" else head) + "\n")

            let config =
                StringBuilder(
                    "[core]\nrepositoryformatversion = "
                    + (if objectFormat = "sha1" then "0" else "1")
                    + "\nbare = false\n"
                )

            let values =
                gitMetadata
                    cancellation
                    [ 0; 1 ]
                    workdir
                    [ "config"
                      "--null"
                      "--get-regexp"
                      "^core\\.(filemode|ignorecase|symlinks|precomposeunicode|autocrlf|eol)$" ]

            for entry in values.Split('\000', StringSplitOptions.RemoveEmptyEntries) do
                let fields = entry.Split('\n', 2)
                let name = fields[0].Substring(5).ToLowerInvariant()

                let value =
                    if fields.Length = 1 then
                        "true"
                    else
                        fields[1].ToLowerInvariant()

                let allowed =
                    match name with
                    | "eol" -> [ "lf"; "crlf"; "native" ]
                    | "autocrlf" -> [ "true"; "false"; "input" ]
                    | _ -> [ "true"; "false"; "yes"; "no"; "on"; "off"; "0"; "1" ]

                if not (List.contains value allowed) then
                    invalidOp "Unsupported Git working-tree configuration value."

                config.Append(name).Append(" = ").Append(value).Append('\n') |> ignore

            if objectFormat = "sha256" then
                config.Append("[extensions]\nobjectformat = sha256\n") |> ignore

            File.WriteAllText(Path.Combine(view, "config"), config.ToString())

            let globalExclude =
                gitMetadata cancellation [ 0; 1 ] workdir [ "config"; "--path"; "--get"; "core.excludesFile" ]
                |> _.TrimEnd('\n')

            let defaultExclude =
                match Environment.GetEnvironmentVariable "XDG_CONFIG_HOME" |> Option.ofObj with
                | Some directory when directory <> "" -> Path.Combine(directory, "git", "ignore")
                | _ ->
                    Path.Combine(
                        Environment.GetFolderPath Environment.SpecialFolder.UserProfile,
                        ".config",
                        "git",
                        "ignore"
                    )

            let exclusions =
                [ (if globalExclude = "" then
                       defaultExclude
                   else
                       Path.GetFullPath(globalExclude, workdir))
                  Path.Combine(commonDirectory, "info", "exclude") ]
                |> List.filter File.Exists
                |> List.map (fun path -> BoundedIO.readDirectFile 1_048_576 "Git ignore file" path |> Utf8.decode)

            File.WriteAllText(Path.Combine(view, "info", "exclude"), String.concat "\n" exclusions)

            runGit
                cancellation
                [ "GIT_DIR", view
                  "GIT_WORK_TREE", root
                  "GIT_INDEX_FILE", Path.Combine(gitDirectory, "index")
                  "GIT_OBJECT_DIRECTORY", Path.Combine(commonDirectory, "objects")
                  "GIT_CONFIG_NOSYSTEM", "1"
                  "GIT_CONFIG_GLOBAL", Path.Combine(view, "no-global-config")
                  "GIT_ATTR_NOSYSTEM", "1"
                  "GIT_NO_REPLACE_OBJECTS", "1" ]
                accepted
                workdir
                arguments
                input
        finally
            Directory.Delete(view, true)

    let private gitWithCodes cancellation accepted workdir arguments =
        gitWithInput cancellation accepted workdir arguments None

    let private git cancellation workdir arguments =
        gitWithCodes cancellation [ 0 ] workdir arguments

    let private literalPathspec relative =
        if relative = "." then "." else ":(literal)" + relative

    let private gitRoot cancellation authority workdir =
        let root =
            gitMetadata cancellation [ 0 ] workdir [ "rev-parse"; "--show-toplevel" ]
            |> _.Trim()

        let full = Path.GetFullPath root

        if not (LocalFilePath.within (LocalAuthority.root authority) full) then
            invalidOp "The Git repository is outside workspace authority."

        full

    let private tryGitRoot cancellation authority workdir =
        try
            Some(gitRoot cancellation authority workdir)
        with :? InvalidOperationException as failure when
            failure.Message.Contains("not a git repository", StringComparison.Ordinal) ->
            None

    let private statusEntries cancellation authority root directory readScope =
        let relative = Path.GetRelativePath(root, directory)

        let raw =
            git
                cancellation
                root
                [ "-c"
                  "status.relativePaths=false"
                  "status"
                  "--porcelain=v1"
                  "--ignore-submodules=all"
                  "-z"
                  "--untracked-files=normal"
                  "--"
                  literalPathspec relative ]

        let records = raw.Split('\000', StringSplitOptions.RemoveEmptyEntries)
        let entries = ResizeArray<GitChange>()
        let mutable index = 0

        while index < records.Length do
            let record = records[index]

            if record.Length < 4 || record[2] <> ' ' then
                invalidOp "Git returned malformed status."

            let code = record.Substring(0, 2)
            let named = record.Substring(3)
            let renamed = code.IndexOf('R') >= 0 || code.IndexOf('C') >= 0

            let previous =
                if renamed then
                    index <- index + 1

                    if index >= records.Length then
                        invalidOp "Git returned incomplete rename status."

                    Some records[index]
                else
                    None

            let full = Path.GetFullPath(named, root)

            let visible candidate =
                LocalFilePath.within (LocalAuthority.root authority) candidate
                && not (LocalFilePath.excluded authority candidate)
                && (readScope |> List.exists (fun scope -> LocalFilePath.within scope candidate))

            if visible full then
                entries.Add
                    { path = full
                      index = code.Substring(0, 1)
                      worktree = code.Substring(1, 1)
                      untracked = code = "??"
                      conflicted =
                        code = "UU"
                        || code = "AA"
                        || code = "DD"
                        || code = "AU"
                        || code = "UA"
                        || code = "DU"
                        || code = "UD"
                      renamed_from =
                        previous
                        |> Option.map (fun old -> Path.GetFullPath(old, root))
                        |> Option.filter visible }

            index <- index + 1

        entries.ToArray()

    let private ignoredEntries cancellation root (paths: string array) =
        if paths.Length = 0 then
            Set.empty
        else
            let names = paths |> Array.map (fun path -> Path.GetRelativePath(root, path))
            let input = String.concat "\000" names + "\000"

            if Utf8.byteCount input > 1_048_576 then
                invalidOp "Directory names exceed the Git query limit."

            let raw =
                gitWithInput cancellation [ 0; 1 ] root [ "check-ignore"; "-z"; "--stdin" ] (Some input)

            raw.Split('\000', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun path -> Path.GetFullPath(path.TrimEnd('/'), root))
            |> Set.ofArray

    let private encodeCursor path fingerprint after showIgnored =
        JsonSerializer.SerializeToUtf8Bytes
            {| path = path
               fingerprint = fingerprint
               after = after
               show_ignored = showIgnored |}
        |> Convert.ToBase64String

    let private decodeCursor path fingerprint showIgnored value =
        try
            if Utf8.byteCount value > 16_384 then
                invalidOp "Directory cursor is too large."

            use cursor = JsonDocument.Parse(Convert.FromBase64String value)
            let root = cursor.RootElement

            if
                root.GetProperty("path").GetString() <> path
                || root.GetProperty("fingerprint").GetString() <> fingerprint
                || root.GetProperty("show_ignored").GetBoolean() <> showIgnored
            then
                invalidOp "Directory changed; refresh its first page."

            let after = root.GetProperty("after").GetInt32()

            if after < 0 then
                invalidOp "Invalid directory cursor."

            after
        with
        | :? FormatException
        | :? JsonException
        | :? KeyNotFoundException -> invalidOp "Invalid directory cursor."

    let private encodeStatusCursor directory repository version after =
        JsonSerializer.SerializeToUtf8Bytes
            {| directory = directory
               repository = repository
               version = version
               after = after |}
        |> Convert.ToBase64String

    let private decodeStatusCursor directory repository version value =
        try
            if Utf8.byteCount value > 16_384 then
                invalidOp "Git status cursor is too large."

            use cursor = JsonDocument.Parse(Convert.FromBase64String value)
            let data = cursor.RootElement

            if
                data.GetProperty("directory").GetString() <> directory
                || data.GetProperty("repository").GetString() <> repository
                || data.GetProperty("version").GetString() <> version
            then
                invalidOp "Git status changed; refresh its first page."

            let after = data.GetProperty("after").GetInt32()

            if after < 0 then
                invalidOp "Invalid Git status cursor."

            after
        with
        | :? FormatException
        | :? JsonException
        | :? KeyNotFoundException -> invalidOp "Invalid Git status cursor."

    let private diffPage (bytes: byte[]) offset maximum =
        if offset < 0L || offset > int64 bytes.Length then
            invalidOp "Diff offset is outside the result."

        if maximum < 1 || maximum > 262_144 then
            invalidOp "Diff page size must be 1 to 262,144 bytes."

        let start = int offset

        if start > 0 then
            try
                Utf8.decode bytes[0 .. start - 1] |> ignore
            with :? DecoderFallbackException ->
                invalidOp "Diff offset is not on a UTF-8 boundary."

        let mutable ending = min bytes.Length (start + maximum)
        let mutable page = ""
        let mutable fitted = false

        while not fitted && ending > start do
            try
                page <- Utf8.decode bytes[start .. ending - 1]

                if (JsonSerializer.SerializeToUtf8Bytes page).Length <= 524_288 then
                    fitted <- true
                else
                    ending <- start + (ending - start) / 2
            with :? DecoderFallbackException ->
                ending <- ending - 1

        if not fitted && start < bytes.Length then
            invalidOp "Diff page size cannot hold the next UTF-8 character."

        page, int64 ending

    let private capturePreview (bytes: byte[]) =
        try
            let value = Utf8.decode bytes
            let truncated = bytes.Length > 4096
            let maximum = if truncated then 4093 else 4096
            let preview = UnicodeText.prefixUtf8Bytes (int64 maximum) value
            Some(if truncated then preview + "…" else preview), truncated, false
        with :? DecoderFallbackException ->
            None, false, true

    let private captured limits (store: Store) authority workdir reads request =
        match request with
        | WorkspaceAction.CaptureText(text, source) ->
            CaptureSource.validate source
            let bytes = Utf8.encode text

            if bytes.Length = 0 || int64 bytes.Length > limits.maxReferencedBytes then
                invalidOp "Selected text is empty or exceeds the content byte limit."

            let reference =
                store.RetainContent(limits.maxReferencedBytes, "text/plain; charset=utf-8", None, bytes)
                |> Failures.require

            let preview, previewTruncated, _ = capturePreview bytes

            WorkspaceReply.Capture
                { token = ""
                  digest = ContentDigest.toText (ExactContentRef.digest reference)
                  media_type = ExactContentRef.mediaType reference
                  byte_length = ExactContentRef.byteLength reference
                  preview = preview
                  preview_truncated = previewTruncated
                  origin = CaptureOrigin.Text source }
        | WorkspaceAction.CaptureFile(path, offset, maximum, expected) ->
            let path = resolve authority workdir reads path

            let maximum =
                maximum |> Option.defaultValue (int (min limits.maxReferencedBytes 262_144L))

            if maximum < 1 || int64 maximum > limits.maxReferencedBytes then
                invalidOp "Capture exceeds the content byte limit."

            let opened =
                LocalFileOpen.openPath
                    FileTools.limits
                    authority
                    workdir
                    { path = path
                      offset = offset
                      maximumBytes = Some maximum }
                |> Failures.require

            if LocalOpen.byteLength opened <> int64 maximum && not (LocalOpen.complete opened) then
                invalidOp "Capture range is incomplete."

            let bytes = LocalOpen.bytes opened
            let version = ContentDigest.toText (LocalOpen.digest opened)

            if expected |> Option.exists ((<>) version) then
                invalidOp "The selected file changed since preview; refresh before capture."

            let media = LocalOpen.mediaType opened

            let reference =
                store.RetainContent(limits.maxReferencedBytes, media, None, bytes)
                |> Failures.require

            let preview, previewTruncated, _ = capturePreview bytes

            WorkspaceReply.Capture
                { token = ""
                  digest = ContentDigest.toText (ExactContentRef.digest reference)
                  media_type = ExactContentRef.mediaType reference
                  byte_length = ExactContentRef.byteLength reference
                  preview = preview
                  preview_truncated = previewTruncated
                  origin = CaptureOrigin.File(path, LocalOpen.rangeStart opened, LocalOpen.rangeEnd opened) }

        | _ -> invalidOp "Expected a capture operation."

    /// Digest strings here must have been redeemed from host-issued capture
    /// tokens. This only assembles already retained bytes into message content.
    let attachCaptured limits (store: Store) (body: AgentContent) digests =
        try
            let parts =
                digests
                |> List.map (fun text ->
                    let digest = ContentDigest.tryParse text |> Failures.require

                    let reference =
                        store.ContentReference digest
                        |> Failures.require
                        |> Option.defaultWith (fun () -> invalidOp "Captured content is unavailable.")

                    if
                        ExactContentRef.mediaType reference
                        |> _.StartsWith("image/", StringComparison.Ordinal)
                    then
                        ContentPart.Media reference
                    else
                        ContentPart.Reference reference)

            AgentContent.tryCreate limits (AgentContent.parts body @ parts)
            |> Result.mapError Failures.describe
        with
        | :? StoreFailure -> reraise ()
        | failure -> Error failure.Message

    let private previewLineOffset (path: string) line =
        if line < 1 then
            invalidOp "Preview line must be positive."
        elif line = 1 then
            0L, None
        else
            let attributes = File.GetAttributes path

            if
                attributes.HasFlag FileAttributes.ReparsePoint
                || attributes.HasFlag FileAttributes.Directory
                || attributes.HasFlag FileAttributes.Device
            then
                invalidOp "Preview line requires a regular file."

            let scanLimit = 16_777_216

            let length, bytes =
                BoundedIO.readDirectFileRange scanLimit "preview line scan" path 0L scanLimit

            let mutable currentLine = 1
            let mutable found = None
            let mutable index = 0

            while index < bytes.Length && found.IsNone do
                if bytes[index] = byte '\n' then
                    currentLine <- currentLine + 1

                    if currentLine = line then
                        found <- Some(int64 index + 1L)

                index <- index + 1

            match found with
            | Some offset -> offset, Some length
            | None when length > int64 bytes.Length ->
                invalidOp "Requested line is beyond the 16 MiB preview scan limit."
            | None -> invalidOp "Requested line is beyond the end of the file."

    let handle
        limits
        (store: Store)
        authority
        workdir
        readScope
        writeScope
        (request: WorkspaceAction)
        (cancellation: CancellationToken)
        =
        try
            let output =
                match request with
                | WorkspaceAction.List(path, cursor, pageSize, showIgnored) ->
                    if pageSize < 1 || pageSize > 128 then
                        invalidOp "Directory page size must be 1 to 128."

                    let directory = resolve authority workdir readScope path

                    if not (Directory.Exists directory) then
                        invalidOp "Directory does not exist."

                    let discovered =
                        Directory.EnumerateFileSystemEntries directory
                        |> Seq.truncate 10_001
                        |> Seq.toArray

                    if discovered.Length > 10_000 then
                        invalidOp "Directory exceeds 10,000 entries."

                    let scoped =
                        discovered
                        |> Array.filter (fun entry ->
                            not (LocalFilePath.excluded authority entry)
                            && (readScope |> List.exists (fun scope -> LocalFilePath.within scope entry)))
                        |> Array.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))

                    let repository = tryGitRoot cancellation authority directory

                    let changed =
                        repository
                        |> Option.map (fun root -> statusEntries cancellation authority root directory readScope)
                        |> Option.defaultValue [||]

                    let ignored =
                        match repository with
                        | Some root when not showIgnored -> ignoredEntries cancellation root scoped
                        | _ -> Set.empty

                    let visible =
                        scoped
                        |> Array.filter (fun entry ->
                            showIgnored
                            || (Path.GetFileName entry <> ".git" && not (ignored.Contains entry)))

                    use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256

                    for entry in visible do
                        let attributes = File.GetAttributes entry
                        let changedAt = File.GetLastWriteTimeUtc entry

                        hash.AppendData(
                            Utf8.encode (
                                entry
                                + "\000"
                                + (int attributes).ToString()
                                + "\000"
                                + changedAt.Ticks.ToString()
                                + "\000"
                            )
                        )

                    for entry in changed do
                        hash.AppendData(Utf8.encode (entry.path + "\000" + entry.index + entry.worktree + "\000"))

                    let fingerprint =
                        hash.GetHashAndReset() |> Convert.ToHexString |> _.ToLowerInvariant()

                    let after =
                        cursor
                        |> Option.map (decodeCursor directory fingerprint showIgnored)
                        |> Option.defaultValue 0

                    if after > visible.Length then
                        invalidOp "Invalid directory cursor."

                    let page = visible |> Array.skip after |> Array.truncate pageSize
                    let next = after + page.Length

                    let cursor =
                        if next < visible.Length then
                            Some(encodeCursor directory fingerprint next showIgnored)
                        else
                            None

                    let items =
                        page
                        |> Array.map (fun entry ->
                            let attributes = File.GetAttributes entry
                            let isDirectory = attributes.HasFlag FileAttributes.Directory

                            let related =
                                changed
                                |> Array.filter (fun change ->
                                    LocalFilePath.samePath entry change.path
                                    || (isDirectory && LocalFilePath.within entry change.path))

                            let status =
                                if related.Length = 0 then
                                    None
                                else
                                    Some
                                        { staged =
                                            related
                                            |> Array.exists (fun change -> change.index <> " " && not change.untracked)
                                          unstaged =
                                            related
                                            |> Array.exists (fun change ->
                                                change.worktree <> " " && not change.untracked)
                                          untracked = related |> Array.exists _.untracked
                                          conflicted = related |> Array.exists _.conflicted }

                            { name = Path.GetFileName entry |> nonNull
                              path = entry
                              directory = isDirectory
                              link = attributes.HasFlag FileAttributes.ReparsePoint
                              git = status })

                    WorkspaceReply.List
                        { path = directory
                          items = Array.toList items
                          cursor = cursor
                          repository = repository }
                | WorkspaceAction.Search(path, query, mode, continuation, pageSize) ->
                    let directory = resolve authority workdir readScope path

                    let mode =
                        match mode with
                        | WorkspaceSearchMode.Text -> LocalSearchMode.Text
                        | WorkspaceSearchMode.Paths -> LocalSearchMode.Paths

                    let page =
                        LocalFileSearch.search
                            FileTools.limits
                            authority
                            workdir
                            { path = directory
                              mode = mode
                              query = query
                              continuation = continuation
                              pageSize = pageSize }
                            cancellation
                        |> Failures.require

                    let hits =
                        LocalSearchPage.hits page
                        |> List.map (fun hit ->
                            { path = LocalSearchHit.path hit
                              kind =
                                match LocalSearchHit.kind hit with
                                | LocalSearchHitKind.File -> SearchHitKind.File
                                | LocalSearchHitKind.Directory -> SearchHitKind.Directory
                                | LocalSearchHitKind.Text -> SearchHitKind.Text
                              line = LocalSearchHit.line hit |> Option.map int64
                              column = LocalSearchHit.byteColumn hit
                              preview = LocalSearchHit.preview hit
                              preview_truncated = LocalSearchHit.previewTruncated hit })

                    WorkspaceReply.Search
                        { hits = hits
                          continuation = LocalSearchPage.continuation page
                          skipped_excluded = int64 (LocalSearchPage.skippedExcluded page)
                          skipped_links = int64 (LocalSearchPage.skippedLinks page)
                          skipped_binary = int64 (LocalSearchPage.skippedBinary page)
                          skipped_oversized = int64 (LocalSearchPage.skippedOversized page) }
                | WorkspaceAction.Preview(path, position, maximum) ->
                    let full = resolve authority workdir readScope path

                    let requestedLine =
                        match position with
                        | PreviewPosition.Line line -> Some line
                        | PreviewPosition.Offset _ -> None

                    let before = requestedLine |> Option.map (fun _ -> File.GetLastWriteTimeUtc full)

                    let offset, scannedLength =
                        match position with
                        | PreviewPosition.Line line -> previewLineOffset full line
                        | PreviewPosition.Offset offset -> offset, None

                    let opened =
                        LocalFileOpen.previewPath
                            FileTools.limits
                            authority
                            workdir
                            { path = full
                              offset = offset
                              maximumBytes = Some maximum }
                        |> Failures.require

                    if
                        (scannedLength |> Option.exists ((<>) (LocalOpen.fileByteLength opened)))
                        || (before |> Option.exists ((<>) (File.GetLastWriteTimeUtc full)))
                    then
                        invalidOp "File changed while locating the requested line; refresh preview."

                    WorkspaceReply.Preview
                        { path = full
                          version = ContentDigest.toText (LocalOpen.digest opened)
                          totalBytes = LocalOpen.fileByteLength opened
                          rangeStart = LocalOpen.rangeStart opened
                          rangeEnd = LocalOpen.rangeEnd opened
                          lineStart = requestedLine |> Option.map int64
                          text = LocalOpen.text opened
                          mediaType = Some(LocalOpen.mediaType opened)
                          comparison = None }
                | WorkspaceAction.GitStatus(path, cursor, pageSize) ->
                    if pageSize < 1 || pageSize > 128 then
                        invalidOp "Git status page size must be 1 to 128."

                    let directory = resolve authority workdir readScope path

                    if not (Directory.Exists directory) then
                        invalidOp "Directory does not exist."

                    let root = gitRoot cancellation authority directory

                    let entries: GitStatusEntry array =
                        statusEntries cancellation authority root directory readScope
                        |> Array.sortBy (fun change -> change.path, change.index, change.worktree)
                        |> Array.map (fun change ->
                            { path = change.path
                              index = change.index
                              worktree = change.worktree
                              untracked = change.untracked
                              conflicted = change.conflicted
                              renamed_from = change.renamed_from })

                    let version =
                        entries
                        |> JsonSerializer.SerializeToUtf8Bytes
                        |> ContentDigest.compute
                        |> ContentDigest.toText

                    let after =
                        cursor
                        |> Option.map (decodeStatusCursor directory root version)
                        |> Option.defaultValue 0

                    if after > entries.Length then
                        invalidOp "Invalid Git status cursor."

                    let mutable count = 0
                    let mutable bytes = 0
                    let mutable adding = true

                    while adding && after + count < entries.Length && count < pageSize do
                        let itemBytes = (JsonSerializer.SerializeToUtf8Bytes entries[after + count]).Length

                        if bytes + itemBytes > 262_144 then
                            if count = 0 then
                                invalidOp "A Git status entry exceeds the page byte limit."

                            adding <- false
                        else
                            bytes <- bytes + itemBytes
                            count <- count + 1

                    let page = entries[after .. after + count - 1]
                    let next = after + count

                    let cursor =
                        if next < entries.Length then
                            Some(encodeStatusCursor directory root version next)
                        else
                            None

                    WorkspaceReply.GitStatus
                        { repository = root
                          entries = Array.toList page
                          cursor = cursor
                          total_entries = int64 entries.Length
                          source_version = version }
                | WorkspaceAction.GitDiff(path, staged, offset, maximum, expected) ->
                    if offset > 0L && (expected |> Option.forall String.IsNullOrEmpty) then
                        invalidOp "Diff continuation requires expected_version."

                    let full = resolve authority workdir readScope path

                    if Directory.Exists full then
                        invalidOp "Select a file to read its diff."

                    let root = gitRoot cancellation authority workdir
                    let relative = Path.GetRelativePath(root, full)

                    let tracked =
                        git cancellation root [ "ls-files"; "--cached"; "--"; literalPathspec relative ]
                        |> String.IsNullOrWhiteSpace
                        |> not

                    let diff, comparison =
                        if not tracked && not staged && File.Exists full then
                            let empty = if OperatingSystem.IsWindows() then "NUL" else "/dev/null"

                            gitWithCodes
                                cancellation
                                [ 0; 1 ]
                                root
                                [ "diff"; "--no-index"; "--no-ext-diff"; "--no-textconv"; "--"; empty; full ],
                            DiffComparison.EmptyToWorkingTree
                        else
                            let args =
                                if staged then
                                    [ "diff"
                                      "--cached"
                                      "--ignore-submodules=all"
                                      "--no-ext-diff"
                                      "--no-textconv"
                                      "--"
                                      literalPathspec relative ]
                                else
                                    [ "diff"
                                      "--ignore-submodules=all"
                                      "--no-ext-diff"
                                      "--no-textconv"
                                      "--"
                                      literalPathspec relative ]

                            git cancellation root args,
                            (if staged then
                                 DiffComparison.HeadToIndex
                             else
                                 DiffComparison.IndexToWorkingTree)

                    let bytes = Utf8.encode diff
                    let version = ContentDigest.compute bytes |> ContentDigest.toText

                    if expected |> Option.exists ((<>) version) then
                        invalidOp "Diff changed; refresh its first page."

                    let page, ending = diffPage bytes offset maximum

                    WorkspaceReply.GitDiff(
                        root,
                        { path = full
                          comparison = Some comparison
                          text = Some page
                          rangeStart = offset
                          rangeEnd = ending
                          totalBytes = bytes.LongLength
                          version = version
                          mediaType = None
                          lineStart = None }
                    )
                | WorkspaceAction.Mkdir path ->
                    let full = resolve authority workdir writeScope path

                    let mutable parent = Path.GetDirectoryName full |> Option.ofObj

                    while parent |> Option.exists (Directory.Exists >> not) do
                        let missing = parent.Value
                        resolve authority workdir writeScope missing |> ignore
                        parent <- Path.GetDirectoryName missing |> Option.ofObj

                    if File.Exists full then
                        invalidOp "A file already exists at that path."

                    let existed = Directory.Exists full
                    Directory.CreateDirectory full |> ignore
                    WorkspaceReply.Mkdir(full, not existed)
                | WorkspaceAction.CaptureFile _
                | WorkspaceAction.CaptureText _ -> captured limits store authority workdir readScope request

            Ok output
        with
        | :? StoreFailure -> reraise ()
        | failure -> Error failure.Message
