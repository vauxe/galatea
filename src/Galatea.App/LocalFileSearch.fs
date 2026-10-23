namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open Galatea.Core

module internal LocalFileSearch =

    open LocalFilePath

    type private SearchEntry =
        { fullPath: string
          relativePath: string
          kind: LocalSearchHitKind
          isLink: bool
          length: int64
          lastWriteTicks: int64 }

    type private SearchSnapshot =
        { hits: LocalSearchHit list
          fingerprint: string
          skippedExcluded: int
          skippedLinks: int
          skippedBinary: int
          skippedOversized: int }

    type private SearchEnumeration =
        { entries: SearchEntry list
          excludedPaths: string list }

    let private digestBytes (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexString |> _.ToLowerInvariant()

    let private digestText value = value |> Utf8.encode |> digestBytes

    let private signature path mode query =
        let modeText =
            match mode with
            | LocalSearchMode.Paths -> "paths"
            | LocalSearchMode.Text -> "text"

        [ path; modeText; query ]
        |> List.map (fun value -> (Utf8.byteCount value).ToString(CultureInfo.InvariantCulture) + ":" + value)
        |> String.concat "|"
        |> digestText

    let private base64UrlEncode bytes =
        (Convert.ToBase64String bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let private base64UrlDecode (value: string) =
        try
            let normalized = value.Replace('-', '+').Replace('_', '/')

            let padded =
                match normalized.Length % 4 with
                | 0 -> normalized
                | 2 -> normalized + "=="
                | 3 -> normalized + "="
                | _ -> raise (FormatException "invalid base64url length")

            Some(Convert.FromBase64String padded)
        with :? FormatException ->
            None

    let private encodeCursor (signature: string) (fingerprint: string) (after: int) =
        String.concat "\n" [ signature; fingerprint; after.ToString(CultureInfo.InvariantCulture) ]
        |> Utf8.encode
        |> base64UrlEncode

    let private decodeCursor expectedSignature value =
        if String.IsNullOrWhiteSpace value || Utf8.byteCount value > 4096 then
            None
        else
            value
            |> base64UrlDecode
            |> Option.bind (fun bytes ->
                try
                    let fields = Utf8.decode bytes |> fun text -> text.Split('\n')

                    match fields with
                    | [| signature; fingerprint; after |] when
                        String.Equals(signature, expectedSignature, StringComparison.Ordinal)
                        && fingerprint.Length = 64
                        && fingerprint |> Seq.forall Uri.IsHexDigit
                        ->
                        match Int32.TryParse after with
                        | true, parsed when parsed > 0 -> Some(fingerprint.ToLowerInvariant(), parsed)
                        | _ -> None
                    | _ -> None
                with :? DecoderFallbackException ->
                    None)

    let private relativePath root path =
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')

    // Search bounds its work, and the caller's token stops it between directories and files.
    let private enumerate (cancellation: CancellationToken) limits authority root =
        let pending = Collections.Generic.Stack<string>()
        let entries = ResizeArray<SearchEntry>()
        let excludedPaths = ResizeArray<string>()
        pending.Push root
        let mutable observedCount = 0
        let mutable failure = None

        while pending.Count > 0 && Option.isNone failure do
            cancellation.ThrowIfCancellationRequested()
            let directory = pending.Pop()

            let children =
                try
                    let remaining = LocalFileLimits.maximumSearchEntries limits - observedCount

                    use enumerator = (Directory.EnumerateFileSystemEntries directory).GetEnumerator()

                    let bounded = ResizeArray<string>()
                    let mutable hasNext = enumerator.MoveNext()

                    while hasNext && bounded.Count < remaining do
                        bounded.Add enumerator.Current
                        hasNext <- enumerator.MoveNext()

                    if hasNext then
                        failure <- Some LocalFileFailure.LimitExceeded
                        []
                    else
                        bounded
                        |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
                        |> List.ofSeq
                with
                | :? DirectoryNotFoundException
                | :? FileNotFoundException ->
                    failure <- Some LocalFileFailure.SnapshotChanged
                    []
                | :? IOException as ioFailure ->
                    failure <- Some(LocalFileFailure.IoFailure ioFailure.Message)
                    []
                | :? UnauthorizedAccessException as accessFailure ->
                    failure <- Some(LocalFileFailure.IoFailure accessFailure.Message)
                    []

            for path in children do
                if Option.isNone failure then
                    if observedCount >= LocalFileLimits.maximumSearchEntries limits then
                        failure <- Some LocalFileFailure.LimitExceeded
                    elif int64 (Utf8.byteCount path) > LocalFileLimits.maximumPathUtf8Bytes limits then
                        failure <- Some LocalFileFailure.LimitExceeded
                    elif excluded authority path then
                        observedCount <- observedCount + 1
                        excludedPaths.Add(relativePath root path)
                    else
                        observedCount <- observedCount + 1

                        try
                            let attributes = File.GetAttributes path
                            let link = attributes.HasFlag FileAttributes.ReparsePoint
                            let directory = attributes.HasFlag FileAttributes.Directory
                            let info = FileInfo path

                            let kind =
                                if directory then
                                    LocalSearchHitKind.Directory
                                else
                                    LocalSearchHitKind.File

                            entries.Add
                                { fullPath = path
                                  relativePath = relativePath root path
                                  kind = kind
                                  isLink = link
                                  length = if directory then 0L else info.Length
                                  lastWriteTicks = info.LastWriteTimeUtc.Ticks }

                            if directory && not link then
                                pending.Push path
                        with
                        | :? FileNotFoundException
                        | :? DirectoryNotFoundException -> failure <- Some LocalFileFailure.SnapshotChanged
                        | :? IOException as ioFailure -> failure <- Some(LocalFileFailure.IoFailure ioFailure.Message)
                        | :? UnauthorizedAccessException as accessFailure ->
                            failure <- Some(LocalFileFailure.IoFailure accessFailure.Message)

        match failure with
        | Some reason -> error (Some root) reason
        | None ->
            Ok
                { entries = entries |> Seq.sortBy (fun entry -> entry.relativePath) |> List.ofSeq
                  excludedPaths = excludedPaths |> Seq.sort |> List.ofSeq }

    let private preview maximum value =
        if int64 (Utf8.byteCount value) <= maximum then
            value, false
        else
            UnicodeText.prefixUtf8Bytes maximum value, true

    let private kindText =
        function
        | LocalSearchHitKind.File -> "file"
        | LocalSearchHitKind.Directory -> "directory"
        | LocalSearchHitKind.Text -> "text"

    let private pathSnapshot (query: string) enumeration =
        let hits =
            enumeration.entries
            |> List.choose (fun entry ->
                if entry.isLink || entry.relativePath.IndexOf(query, StringComparison.Ordinal) < 0 then
                    None
                else
                    Some
                        { pathValue = entry.relativePath
                          kindValue = entry.kind
                          lineValue = None
                          byteColumnValue = None
                          previewValue = None
                          previewTruncatedValue = false })

        let material =
            enumeration.entries
            |> List.map (fun entry ->
                String.concat
                    "|"
                    [ entry.relativePath
                      kindText entry.kind
                      if entry.isLink then "link" else "direct" ])

        let excludedMaterial =
            enumeration.excludedPaths |> List.map (fun path -> path + "|excluded")

        { hits = hits
          fingerprint = List.append material excludedMaterial |> String.concat "\n" |> digestText
          skippedExcluded = enumeration.excludedPaths.Length
          skippedLinks = enumeration.entries |> List.filter _.isLink |> List.length
          skippedBinary = 0
          skippedOversized = 0 }

    let private textSnapshot (cancellation: CancellationToken) limits (query: string) enumeration =
        let hits = ResizeArray<LocalSearchHit>()
        let fingerprint = ResizeArray<string>()
        let mutable skippedLinks = 0
        let mutable skippedBinary = 0
        let mutable skippedOversized = 0
        let mutable readBytes = 0L
        let mutable failure = None

        enumeration.excludedPaths
        |> List.iter (fun path -> fingerprint.Add(path + "|excluded"))

        for entry in enumeration.entries do
            cancellation.ThrowIfCancellationRequested()

            if Option.isNone failure then
                if entry.isLink then
                    skippedLinks <- skippedLinks + 1
                    fingerprint.Add(entry.relativePath + "|link")
                elif entry.kind = LocalSearchHitKind.Directory then
                    fingerprint.Add(entry.relativePath + "|directory")
                elif entry.length > int64 (LocalFileLimits.maximumOpenBytes limits) then
                    skippedOversized <- skippedOversized + 1

                    fingerprint.Add(
                        entry.relativePath
                        + "|oversized|"
                        + entry.length.ToString(CultureInfo.InvariantCulture)
                        + "|"
                        + entry.lastWriteTicks.ToString(CultureInfo.InvariantCulture)
                    )
                elif readBytes > LocalFileLimits.maximumSearchUtf8Bytes limits - entry.length then
                    failure <- Some LocalFileFailure.LimitExceeded
                else
                    try
                        let bytes =
                            BoundedIO.readDirectFile
                                (LocalFileLimits.maximumOpenBytes limits)
                                "local search value"
                                entry.fullPath

                        if bytes.LongLength > LocalFileLimits.maximumSearchUtf8Bytes limits - readBytes then
                            failure <- Some LocalFileFailure.LimitExceeded
                        else
                            readBytes <- readBytes + bytes.LongLength
                            let digest = digestBytes bytes
                            fingerprint.Add(entry.relativePath + "|file|" + digest)

                            try
                                let text = Utf8.decode bytes
                                let mutable start = 0
                                let mutable lineNumber = 0

                                while start < text.Length && failure.IsNone do
                                    let newline = text.IndexOf('\n', start)
                                    let ending = if newline < 0 then text.Length else newline
                                    let length = ending - start

                                    let length =
                                        if length > 0 && text[ending - 1] = '\r' then
                                            length - 1
                                        else
                                            length

                                    let line = text.Substring(start, length)
                                    start <- ending + 1
                                    lineNumber <- lineNumber + 1

                                    let found = line.IndexOf(query, StringComparison.Ordinal)

                                    if found >= 0 && hits.Count = LocalFileLimits.maximumSearchHits limits then
                                        failure <- Some LocalFileFailure.LimitExceeded
                                    elif found >= 0 then
                                        let value, truncated =
                                            preview (LocalFileLimits.maximumPreviewUtf8Bytes limits) line

                                        let prefix = if found = 0 then "" else line.Substring(0, found)

                                        hits.Add
                                            { pathValue = entry.relativePath
                                              kindValue = LocalSearchHitKind.Text
                                              lineValue = Some lineNumber
                                              byteColumnValue = Some(int64 (Utf8.byteCount prefix) + 1L)
                                              previewValue = Some value
                                              previewTruncatedValue = truncated }
                            with :? DecoderFallbackException ->
                                skippedBinary <- skippedBinary + 1
                    with
                    | :? InvalidDataException -> failure <- Some LocalFileFailure.SnapshotChanged
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> failure <- Some LocalFileFailure.SnapshotChanged
                    | :? IOException as ioFailure -> failure <- Some(LocalFileFailure.IoFailure ioFailure.Message)
                    | :? UnauthorizedAccessException as accessFailure ->
                        failure <- Some(LocalFileFailure.IoFailure accessFailure.Message)

        match failure with
        | Some reason -> Error reason
        | None ->
            Ok
                { hits = List.ofSeq hits
                  fingerprint = fingerprint |> String.concat "\n" |> digestText
                  skippedExcluded = enumeration.excludedPaths.Length
                  skippedLinks = skippedLinks
                  skippedBinary = skippedBinary
                  skippedOversized = skippedOversized }

    let search limits authority workingDirectory (request: LocalSearchRequest) cancellation =
        if
            request.pageSize < 1
            || request.pageSize > LocalFileLimits.maximumSearchPageSize limits
            || String.IsNullOrWhiteSpace request.query
            || int64 (Utf8.byteCount request.query) > LocalFileLimits.maximumPathUtf8Bytes limits
        then
            error None LocalFileFailure.InvalidRequest
        else
            match resolve limits authority workingDirectory request.path with
            | Error failure -> Error failure
            | Ok root when not (Directory.Exists root) -> error (Some root) LocalFileFailure.Missing
            | Ok root ->
                match enumerate cancellation limits authority root with
                | Error failure -> Error failure
                | Ok enumeration ->
                    let snapshot =
                        match request.mode with
                        | LocalSearchMode.Paths -> Ok(pathSnapshot request.query enumeration)
                        | LocalSearchMode.Text -> textSnapshot cancellation limits request.query enumeration

                    match snapshot with
                    | Error reason -> error (Some root) reason
                    | Ok snapshot when snapshot.hits.Length > LocalFileLimits.maximumSearchHits limits ->
                        error (Some root) LocalFileFailure.LimitExceeded
                    | Ok snapshot ->
                        let filterSignature = signature root request.mode request.query

                        let after =
                            match request.continuation with
                            | None -> Ok 0
                            | Some cursor ->
                                match decodeCursor filterSignature cursor with
                                | Some(fingerprint, after) when
                                    String.Equals(fingerprint, snapshot.fingerprint, StringComparison.Ordinal)
                                    && after < snapshot.hits.Length
                                    ->
                                    Ok after
                                | Some _ -> error (Some root) LocalFileFailure.SnapshotChanged
                                | None -> error (Some root) LocalFileFailure.InvalidRequest

                        match after with
                        | Error failure -> Error failure
                        | Ok after ->
                            let page = snapshot.hits |> List.skip after |> List.truncate request.pageSize
                            let next = after + page.Length

                            let continuation =
                                if next < snapshot.hits.Length then
                                    Some(encodeCursor filterSignature snapshot.fingerprint next)
                                else
                                    None

                            Ok
                                { hitValues = page
                                  continuationValue = continuation
                                  completeValue =
                                    snapshot.skippedExcluded = 0
                                    && snapshot.skippedLinks = 0
                                    && snapshot.skippedBinary = 0
                                    && snapshot.skippedOversized = 0
                                  skippedExcludedValue = snapshot.skippedExcluded
                                  skippedLinksValue = snapshot.skippedLinks
                                  skippedBinaryValue = snapshot.skippedBinary
                                  skippedOversizedValue = snapshot.skippedOversized }
