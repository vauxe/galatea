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
open ResultWorkflow

/// Operator workspace operations. The host supplies the authority and the
/// configured host boundary; Session tool selections do not constrain user operations.
module internal ClientWorkspace =
    type private GitChange =
        { path: string
          index: string
          worktree: string
          untracked: bool
          conflicted: bool
          renamed_from: string option }

    let private resolve authority workdir path =
        HostFilePath.resolve HostFileLimits.defaults authority workdir path
        |> Result.mapError _.Message

    let private runGit (cancellation: CancellationToken) environment accepted workdir arguments input =
        result {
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

            do! check (gitProcess.Start()) "Could not start Git."

            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 5.)

            let readBounded (stream: Stream) =
                task {
                    use output = new MemoryStream()
                    let buffer = Array.zeroCreate<byte> 8192
                    let mutable reading = true

                    while reading do
                        let! count = stream.ReadAsync(buffer.AsMemory(), deadline.Token)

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
                        do! gitProcess.StandardInput.WriteAsync((value: string).AsMemory(), deadline.Token)
                        gitProcess.StandardInput.Close()
                    })

            try
                // Each query is bounded on its own and by the client request that asked for it.
                let! () =
                    try
                        let pending =
                            [| yield output :> Task
                               yield error :> Task
                               yield gitProcess.WaitForExitAsync(deadline.Token)
                               yield! sending |> Option.toArray |> Array.map (fun work -> work :> Task) |]

                        Task.WhenAll(pending).WaitAsync(deadline.Token).GetAwaiter().GetResult()
                        Ok()
                    with :? OperationCanceledException ->
                        if not gitProcess.HasExited then
                            gitProcess.Kill(true)

                        cancellation.ThrowIfCancellationRequested()
                        Error "Git query timed out."

                let stdout = output.GetAwaiter().GetResult()
                let stderr = error.GetAwaiter().GetResult()
                sending |> Option.iter (fun task -> task.GetAwaiter().GetResult())

                do! check (List.contains gitProcess.ExitCode accepted) ("Git query failed: " + stderr.Trim())
                return stdout
            finally
                if not gitProcess.HasExited then
                    gitProcess.Kill(true)

        }

    // Only metadata discovery reads repository configuration. Actual queries use a private Git directory with
    // no executable configuration, while sharing the original immutable objects and read-only index.
    let private gitMetadata cancellation accepted workdir arguments =
        runGit cancellation [] accepted workdir arguments None

    let private gitWithInput cancellation accepted workdir arguments input =
        result {
            let! locations =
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
                |> Result.map (fun value -> value.TrimEnd('\n').Split('\n'))

            do!
                check
                    (locations.Length = 4 && List.contains locations[3] [ "sha1"; "sha256" ])
                    "Unsupported Git repository layout or object format."

            let gitDirectory, commonDirectory, root, objectFormat =
                locations[0], locations[1], locations[2], locations[3]

            let! head =
                gitMetadata cancellation [ 0; 1 ] workdir [ "rev-parse"; "--verify"; "--quiet"; "HEAD" ]
                |> Result.map _.Trim()

            if head = "" then
                do!
                    gitMetadata cancellation [ 0 ] workdir [ "symbolic-ref"; "--quiet"; "HEAD" ]
                    |> Result.map ignore
            else
                do!
                    check
                        (head.Length = (if objectFormat = "sha1" then 40 else 64)
                         && head |> Seq.forall Uri.IsHexDigit)
                        "Git returned an invalid HEAD object identity."

            let view =
                Path.Combine(Path.GetTempPath(), "galatea-git-view-" + Guid.NewGuid().ToString("N"))

            Directory.CreateDirectory view |> ignore

            try
                Directory.CreateDirectory(Path.Combine(view, "refs")) |> ignore
                Directory.CreateDirectory(Path.Combine(view, "objects")) |> ignore
                Directory.CreateDirectory(Path.Combine(view, "info")) |> ignore

                File.WriteAllText(
                    Path.Combine(view, "HEAD"),
                    (if head = "" then "ref: refs/heads/unborn" else head) + "\n"
                )

                let config =
                    StringBuilder(
                        "[core]\nrepositoryformatversion = "
                        + (if objectFormat = "sha1" then "0" else "1")
                        + "\nbare = false\n"
                    )

                let! values =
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

                    do! check (List.contains value allowed) "Unsupported Git working-tree configuration value."

                    config.Append(name).Append(" = ").Append(value).Append('\n') |> ignore

                if objectFormat = "sha256" then
                    config.Append("[extensions]\nobjectformat = sha256\n") |> ignore

                File.WriteAllText(Path.Combine(view, "config"), config.ToString())

                let! globalExclude =
                    gitMetadata cancellation [ 0; 1 ] workdir [ "config"; "--path"; "--get"; "core.excludesFile" ]
                    |> Result.map (fun value -> value.TrimEnd('\n'))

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

                return!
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
        }

    let private gitWithCodes cancellation accepted workdir arguments =
        gitWithInput cancellation accepted workdir arguments None

    let private git cancellation workdir arguments =
        gitWithCodes cancellation [ 0 ] workdir arguments

    let private literalPathspec relative =
        if relative = "." then "." else ":(literal)" + relative

    let private gitRoot cancellation authority workdir =
        result {
            let! root =
                gitMetadata cancellation [ 0 ] workdir [ "rev-parse"; "--show-toplevel" ]
                |> Result.map _.Trim()

            let full = Path.GetFullPath root

            do!
                check
                    (HostFilePath.within (HostFileAuthority.root authority) full)
                    "The Git repository is outside workspace authority."

            return full
        }

    let private tryGitRoot cancellation authority workdir =
        match gitRoot cancellation authority workdir with
        | Ok root -> Ok(Some root)
        | Error detail when detail.Contains("not a git repository", StringComparison.Ordinal) -> Ok None
        | Error detail -> Error detail

    let private statusEntries cancellation authority root directory =
        result {
            let relative = Path.GetRelativePath(root, directory)

            let! raw =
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

                do! check (record.Length >= 4 && record[2] = ' ') "Git returned malformed status."

                let code = record.Substring(0, 2)
                let named = record.Substring(3)
                let renamed = code.IndexOf('R') >= 0 || code.IndexOf('C') >= 0

                if renamed then
                    index <- index + 1
                    do! check (index < records.Length) "Git returned incomplete rename status."

                let previous = if renamed then Some records[index] else None

                let full = Path.GetFullPath(named, root)

                let visible candidate =
                    HostFilePath.within (HostFileAuthority.root authority) candidate
                    && not (HostFilePath.excluded authority candidate)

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

            return entries.ToArray()
        }

    let private ignoredEntries cancellation root (paths: string array) =
        result {
            if paths.Length = 0 then
                return Set.empty
            else
                let names = paths |> Array.map (fun path -> Path.GetRelativePath(root, path))
                let input = String.concat "\000" names + "\000"

                do! check (Utf8.byteCount input <= 1_048_576) "Directory names exceed the Git query limit."

                let! raw = gitWithInput cancellation [ 0; 1 ] root [ "check-ignore"; "-z"; "--stdin" ] (Some input)

                return
                    raw.Split('\000', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun path -> Path.GetFullPath(path.TrimEnd('/'), root))
                    |> Set.ofArray
        }

    let private encodeCursor path fingerprint after showIgnored =
        JsonSerializer.SerializeToUtf8Bytes
            {| path = path
               fingerprint = fingerprint
               after = after
               show_ignored = showIgnored |}
        |> Convert.ToBase64String

    let private decodeCursor path fingerprint showIgnored value =
        result {
            let! storedPath, storedFingerprint, storedIgnored, after =
                JsonCursor.decode
                    16_384
                    "Directory"
                    (fun root ->
                        JsonValue.stringField root "path",
                        JsonValue.stringField root "fingerprint",
                        JsonValue.requiredField root "show_ignored" |> JsonValue.asBoolean,
                        JsonValue.requiredField root "after" |> JsonValue.asInt32)
                    value

            do!
                check
                    (storedPath = path
                     && storedFingerprint = fingerprint
                     && storedIgnored = showIgnored)
                    "Directory changed; refresh its first page."

            do! check (after >= 0) "Invalid directory cursor."
            return after
        }

    let private encodeStatusCursor directory repository version after =
        JsonSerializer.SerializeToUtf8Bytes
            {| directory = directory
               repository = repository
               version = version
               after = after |}
        |> Convert.ToBase64String

    let private decodeStatusCursor directory repository version value =
        result {
            let! storedDirectory, storedRepository, storedVersion, after =
                JsonCursor.decode
                    16_384
                    "Git status"
                    (fun root ->
                        JsonValue.stringField root "directory",
                        JsonValue.stringField root "repository",
                        JsonValue.stringField root "version",
                        JsonValue.requiredField root "after" |> JsonValue.asInt32)
                    value

            do!
                check
                    (storedDirectory = directory
                     && storedRepository = repository
                     && storedVersion = version)
                    "Git status changed; refresh its first page."

            do! check (after >= 0) "Invalid Git status cursor."
            return after
        }

    let private diffPage (bytes: byte[]) offset maximum =
        result {
            do! check (offset >= 0L && offset <= int64 bytes.Length) "Diff offset is outside the result."

            do! check (maximum >= 1 && maximum <= 262_144) "Diff page size must be 1 to 262,144 bytes."

            let start = int offset

            if start > 0 then
                try
                    Utf8.decode bytes[0 .. start - 1] |> ignore
                with :? DecoderFallbackException ->
                    return! Error "Diff offset is not on a UTF-8 boundary."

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

            do! check (fitted || start >= bytes.Length) "Diff page size cannot hold the next UTF-8 character."
            return page, int64 ending
        }

    let private capturePreview (bytes: byte[]) =
        try
            let value = Utf8.decode bytes
            let truncated = bytes.Length > 4096
            let maximum = if truncated then 4093 else 4096
            let preview = UnicodeText.prefixUtf8Bytes (int64 maximum) value
            Some(if truncated then preview + "…" else preview), truncated
        with :? DecoderFallbackException ->
            None, false

    let private captured limits (store: Store) authority workdir issueCapture request =
        use captureScope = store.BeginContentCapture()

        let retain media bytes origin =
            result {
                let! reference = store.RetainContent(limits.maxReferencedBytes, media, None, bytes)
                let digest = ContentDigest.toText (ExactContentRef.digest reference)
                let byteLength = ExactContentRef.byteLength reference
                let! token = issueCapture digest byteLength
                let preview, previewTruncated = capturePreview bytes

                return
                    WorkspaceReply.Capture
                        { token = token
                          digest = digest
                          media_type = ExactContentRef.mediaType reference
                          byte_length = byteLength
                          preview = preview
                          preview_truncated = previewTruncated
                          origin = origin }
            }

        result {
            match request with
            | WorkspaceAction.CaptureText(text, source) ->
                do! CaptureSource.validate source
                let bytes = Utf8.encode text

                do!
                    check
                        (bytes.Length > 0 && int64 bytes.Length <= limits.maxReferencedBytes)
                        "Selected text is empty or exceeds the content byte limit."

                return! retain "text/plain; charset=utf-8" bytes (CaptureOrigin.Text source)
            | WorkspaceAction.CaptureFile(path, offset, maximum, expected) ->
                let! path = resolve authority workdir path

                let maximum =
                    maximum |> Option.defaultValue (int (min limits.maxReferencedBytes 262_144L))

                do!
                    check
                        (maximum >= 1 && int64 maximum <= limits.maxReferencedBytes)
                        "Capture exceeds the content byte limit."

                let! opened =
                    HostFileRead.readPath
                        HostFileLimits.defaults
                        authority
                        workdir
                        { path = path
                          offset = offset
                          maximumBytes = Some maximum }
                    |> Result.mapError _.Message

                do!
                    check
                        (HostFileReadResult.byteLength opened = int64 maximum
                         || HostFileReadResult.complete opened)
                        "Capture range is incomplete."

                let bytes = HostFileReadResult.bytes opened
                let version = ContentDigest.toText (HostFileReadResult.digest opened)

                do!
                    check
                        (expected |> Option.forall ((=) version))
                        "The selected file changed since preview; refresh before capture."

                return!
                    retain
                        (HostFileReadResult.mediaType opened)
                        bytes
                        (CaptureOrigin.File(
                            path,
                            HostFileReadResult.rangeStart opened,
                            HostFileReadResult.rangeEnd opened
                        ))

            | _ -> return invalidOp "Expected a capture operation."
        }

    /// Digest strings here must have been redeemed from host-issued capture tokens.
    let attachCaptured limits (store: Store) (body: AgentContent) digests =
        result {
            let reference text =
                result {
                    let! digest = ContentDigest.tryParse text |> Result.mapError _.Message
                    let! retained = store.ContentReference digest
                    let! reference = retained |> ofOption "Captured content is unavailable."

                    return
                        if
                            ExactContentRef.mediaType reference
                            |> _.StartsWith("image/", StringComparison.Ordinal)
                        then
                            ContentPart.Media reference
                        else
                            ContentPart.Reference reference
                }

            let! parts = traverse reference digests

            return!
                AgentContent.tryCreate limits (AgentContent.parts body @ parts)
                |> Result.mapError _.Message
        }

    let private previewLineOffset (path: string) line =
        result {
            do! check (line >= 1) "Preview line must be positive."

            if line = 1 then
                return 0L, None
            else
                let attributes = File.GetAttributes path

                do!
                    check
                        (not (
                            attributes.HasFlag FileAttributes.ReparsePoint
                            || attributes.HasFlag FileAttributes.Directory
                            || attributes.HasFlag FileAttributes.Device
                        ))
                        "Preview line requires a regular file."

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
                | Some offset -> return offset, Some length
                | None when length > int64 bytes.Length ->
                    return! Error "Requested line is beyond the 16 MiB preview scan limit."
                | None -> return! Error "Requested line is beyond the end of the file."
        }

    let handle
        limits
        (store: Store)
        authority
        workdir
        issueCapture
        (request: WorkspaceAction)
        (cancellation: CancellationToken)
        =
        try
            result {
                match request with
                | WorkspaceAction.List(path, cursor, pageSize, showIgnored) ->
                    do! check (pageSize >= 1 && pageSize <= 128) "Directory page size must be 1 to 128."

                    let! directory = resolve authority workdir path

                    do! check (Directory.Exists directory) "Directory does not exist."

                    let discovered =
                        Directory.EnumerateFileSystemEntries directory
                        |> Seq.truncate 10_001
                        |> Seq.toArray

                    do! check (discovered.Length <= 10_000) "Directory exceeds 10,000 entries."

                    let scoped =
                        discovered
                        |> Array.filter (fun entry -> not (HostFilePath.excluded authority entry))
                        |> Array.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))

                    let! repository = tryGitRoot cancellation authority directory

                    let! changed =
                        repository
                        |> traverseOption (fun root -> statusEntries cancellation authority root directory)
                        |> Result.map (Option.defaultValue [||])

                    let! ignored =
                        match repository with
                        | Some root when not showIgnored -> ignoredEntries cancellation root scoped
                        | _ -> Ok Set.empty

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

                    let! after =
                        cursor
                        |> traverseOption (decodeCursor directory fingerprint showIgnored)
                        |> Result.map (Option.defaultValue 0)

                    do! check (after <= visible.Length) "Invalid directory cursor."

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
                                    HostFilePath.samePath entry change.path
                                    || (isDirectory && HostFilePath.within entry change.path))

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

                    return
                        WorkspaceReply.List
                            { path = directory
                              items = Array.toList items
                              cursor = cursor
                              repository = repository }
                | WorkspaceAction.Search(path, query, mode, continuation, pageSize) ->
                    let! directory = resolve authority workdir path

                    let mode =
                        match mode with
                        | WorkspaceSearchMode.Text -> HostFileSearchMode.Text
                        | WorkspaceSearchMode.Paths -> HostFileSearchMode.Paths

                    let! page =
                        HostFileSearch.search
                            HostFileLimits.defaults
                            authority
                            workdir
                            { path = directory
                              mode = mode
                              query = query
                              continuation = continuation
                              pageSize = pageSize }
                            cancellation
                        |> Result.mapError _.Message

                    let hits =
                        HostFileSearchPage.hits page
                        |> List.map (fun hit ->
                            { path = HostFileSearchHit.path hit
                              kind =
                                match HostFileSearchHit.kind hit with
                                | HostFileSearchHitKind.File -> SearchHitKind.File
                                | HostFileSearchHitKind.Directory -> SearchHitKind.Directory
                                | HostFileSearchHitKind.Text -> SearchHitKind.Text
                              line = HostFileSearchHit.line hit |> Option.map int64
                              column = HostFileSearchHit.byteColumn hit
                              preview = HostFileSearchHit.preview hit
                              preview_truncated = HostFileSearchHit.previewTruncated hit })

                    return
                        WorkspaceReply.Search
                            { hits = hits
                              continuation = HostFileSearchPage.continuation page
                              skipped_excluded = int64 (HostFileSearchPage.skippedExcluded page)
                              skipped_links = int64 (HostFileSearchPage.skippedLinks page)
                              skipped_binary = int64 (HostFileSearchPage.skippedBinary page)
                              skipped_oversized = int64 (HostFileSearchPage.skippedOversized page) }
                | WorkspaceAction.Preview(path, position, maximum) ->
                    let! full = resolve authority workdir path

                    let requestedLine =
                        match position with
                        | PreviewPosition.Line line -> Some line
                        | PreviewPosition.Offset _ -> None

                    let before = requestedLine |> Option.map (fun _ -> File.GetLastWriteTimeUtc full)

                    let! offset, scannedLength =
                        match position with
                        | PreviewPosition.Line line -> previewLineOffset full line
                        | PreviewPosition.Offset offset -> Ok(offset, None)

                    let! opened =
                        HostFileRead.previewPath
                            HostFileLimits.defaults
                            authority
                            workdir
                            { path = full
                              offset = offset
                              maximumBytes = Some maximum }
                        |> Result.mapError _.Message

                    do!
                        check
                            ((scannedLength |> Option.forall ((=) (HostFileReadResult.fileByteLength opened)))
                             && (before |> Option.forall ((=) (File.GetLastWriteTimeUtc full))))
                            "File changed while locating the requested line; refresh preview."

                    return
                        WorkspaceReply.Preview
                            { path = full
                              version = ContentDigest.toText (HostFileReadResult.digest opened)
                              totalBytes = HostFileReadResult.fileByteLength opened
                              rangeStart = HostFileReadResult.rangeStart opened
                              rangeEnd = HostFileReadResult.rangeEnd opened
                              lineStart = requestedLine |> Option.map int64
                              text = HostFileReadResult.text opened
                              mediaType = Some(HostFileReadResult.mediaType opened)
                              comparison = None }
                | WorkspaceAction.GitStatus(path, cursor, pageSize) ->
                    do! check (pageSize >= 1 && pageSize <= 128) "Git status page size must be 1 to 128."

                    let! directory = resolve authority workdir path

                    do! check (Directory.Exists directory) "Directory does not exist."

                    let! root = gitRoot cancellation authority directory

                    let! changes = statusEntries cancellation authority root directory

                    let entries: GitStatusEntry array =
                        changes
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

                    let! after =
                        cursor
                        |> traverseOption (decodeStatusCursor directory root version)
                        |> Result.map (Option.defaultValue 0)

                    do! check (after <= entries.Length) "Invalid Git status cursor."

                    let mutable count = 0
                    let mutable bytes = 0
                    let mutable adding = true

                    while adding && after + count < entries.Length && count < pageSize do
                        let itemBytes = (JsonSerializer.SerializeToUtf8Bytes entries[after + count]).Length

                        if bytes + itemBytes > 262_144 then
                            do! check (count > 0) "A Git status entry exceeds the page byte limit."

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

                    return
                        WorkspaceReply.GitStatus
                            { repository = root
                              entries = Array.toList page
                              cursor = cursor
                              total_entries = int64 entries.Length
                              source_version = version }
                | WorkspaceAction.GitDiff(path, staged, offset, maximum, expected) ->
                    do!
                        check
                            (offset <= 0L || (expected |> Option.exists (String.IsNullOrEmpty >> not)))
                            "Diff continuation requires expected_version."

                    let! full = resolve authority workdir path

                    do! check (not (Directory.Exists full)) "Select a file to read its diff."

                    let! root = gitRoot cancellation authority workdir
                    let relative = Path.GetRelativePath(root, full)

                    let! tracked =
                        git cancellation root [ "ls-files"; "--cached"; "--"; literalPathspec relative ]
                        |> Result.map (String.IsNullOrWhiteSpace >> not)

                    let pendingDiff, comparison =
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

                    let! diff = pendingDiff
                    let bytes = Utf8.encode diff
                    let version = ContentDigest.compute bytes |> ContentDigest.toText

                    do! check (expected |> Option.forall ((=) version)) "Diff changed; refresh its first page."

                    let! page, ending = diffPage bytes offset maximum

                    return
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
                    let! full = resolve authority workdir path

                    let mutable parent = Path.GetDirectoryName full |> Option.ofObj

                    while parent |> Option.exists (Directory.Exists >> not) do
                        let missing = parent.Value
                        do! resolve authority workdir missing |> Result.map ignore
                        parent <- Path.GetDirectoryName missing |> Option.ofObj

                    do! check (not (File.Exists full)) "A file already exists at that path."

                    let existed = Directory.Exists full
                    Directory.CreateDirectory full |> ignore
                    return WorkspaceReply.Mkdir(full, not existed)
                | WorkspaceAction.CaptureFile _
                | WorkspaceAction.CaptureText _ -> return! captured limits store authority workdir issueCapture request

            }
        with
        // This adapter owns filesystem and Git I/O. Store failures remain fatal.
        | :? IOException as failure -> Error failure.Message
        | :? InvalidDataException as failure -> Error failure.Message
        | :? UnauthorizedAccessException as failure -> Error failure.Message
        | :? ComponentModel.Win32Exception as failure -> Error failure.Message
        | :? DecoderFallbackException as failure -> Error failure.Message
