namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core

module internal LocalFilePatch =

    open LocalFilePath

    // Project configuration and Git metadata are never model-writable. Git hooks and configuration
    // would execute on the host the next time the user runs Git in this workspace.
    let private protectedNames = [ ".galatea"; ".git" ]

    let resolveWritable limits authority workingDirectory requested =
        resolve limits authority workingDirectory requested
        |> Result.bind (fun path ->
            // Reserve these names on every filesystem. Separately granted application notes remain writable.
            let isProtected name =
                protectedNames
                |> List.exists (fun reserved -> String.Equals(name, reserved, StringComparison.OrdinalIgnoreCase))

            let root = LocalAuthority.root authority
            let rootName = Path.GetFileName root |> Option.ofObj |> Option.defaultValue ""
            let relative = Path.GetRelativePath(root, path)

            if
                isProtected rootName
                || relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   |> Array.exists isProtected
            then
                error (Some path) LocalFileFailure.Excluded
            else
                Ok path)

    [<RequireQualifiedAccess>]
    type private PreparedPatchKind =
        | Create
        | Update
        | Delete

    type private PreparedPatch =
        { path: string
          kind: PreparedPatchKind
          expected: byte[] option
          intended: byte[] option
          intendedDigest: ContentDigest option
          unixMode: UnixFileMode option
          mutable stagingPath: string option }

    exception private PatchFailure of LocalFileError


    let private directAttributes (path: string) =
        try
            let attributes = File.GetAttributes path

            if attributes.HasFlag FileAttributes.ReparsePoint then
                error (Some path) LocalFileFailure.LinkNotAllowed
            elif
                attributes.HasFlag FileAttributes.Directory
                || attributes.HasFlag FileAttributes.Device
            then
                error (Some path) LocalFileFailure.NotRegularFile
            else
                Ok attributes
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> error (Some path) LocalFileFailure.Missing
        | :? IOException as failure -> error (Some path) (LocalFileFailure.IoFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error (Some path) (LocalFileFailure.IoFailure failure.Message)

    let private readPatchSource limits (path: string) =
        match directAttributes path with
        | Error failure -> Error failure
        | Ok _ ->
            try
                let bytes =
                    BoundedIO.readDirectFile
                        (int (LocalFileLimits.maximumPatchUtf8Bytes limits))
                        "local patch source"
                        path

                try
                    Utf8.decode bytes |> ignore
                    Ok bytes
                with :? DecoderFallbackException ->
                    error (Some path) LocalFileFailure.InvalidUtf8
            with
            | :? InvalidDataException -> error (Some path) LocalFileFailure.LimitExceeded
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> error (Some path) LocalFileFailure.Missing
            | :? IOException as failure -> error (Some path) (LocalFileFailure.IoFailure failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error (Some path) (LocalFileFailure.IoFailure failure.Message)

    let private unixMode (path: string) =
        if OperatingSystem.IsWindows() then
            None
        else
            try
                Some(File.GetUnixFileMode path)
            with
            | :? IOException
            | :? UnauthorizedAccessException
            | :? PlatformNotSupportedException -> None

    let private applyHunks limits (path: string) (source: byte[]) (hunks: LocalPatchHunk list) =
        if List.isEmpty hunks then
            error (Some path) LocalFileFailure.InvalidRequest
        else
            try
                use output = new MemoryStream()
                let mutable sourceOffset = 0
                let mutable priorHunkOffset = -1L
                let mutable failure = None

                for hunk in hunks do
                    if Option.isNone failure then
                        let oldBytes = Utf8.encode hunk.oldText
                        let newBytes = Utf8.encode hunk.newText

                        if
                            hunk.offset < 0L
                            || hunk.offset > int64 source.Length
                            || hunk.offset < int64 sourceOffset
                            || hunk.offset <= priorHunkOffset
                            || int64 oldBytes.Length > int64 source.Length - hunk.offset
                        then
                            failure <- Some LocalFileFailure.InvalidRequest
                        else
                            let offset = int hunk.offset

                            if not (source.AsSpan(offset, oldBytes.Length).SequenceEqual(oldBytes.AsSpan())) then
                                failure <- Some LocalFileFailure.SnapshotChanged
                            else
                                output.Write(source, sourceOffset, offset - sourceOffset)
                                output.Write(newBytes, 0, newBytes.Length)
                                sourceOffset <- offset + oldBytes.Length
                                priorHunkOffset <- hunk.offset

                match failure with
                | Some reason -> error (Some path) reason
                | None ->
                    output.Write(source, sourceOffset, source.Length - sourceOffset)

                    if output.Length > LocalFileLimits.maximumPatchUtf8Bytes limits then
                        error (Some path) LocalFileFailure.LimitExceeded
                    else
                        let intended = output.ToArray()

                        try
                            Utf8.decode intended |> ignore
                            Ok intended
                        with :? DecoderFallbackException ->
                            error (Some path) LocalFileFailure.InvalidUtf8
            with :? EncoderFallbackException ->
                error (Some path) LocalFileFailure.InvalidUtf8

    let private preparePatch limits resolvePath (request: LocalPatchRequest) =
        if
            List.isEmpty request.changes
            || request.changes.Length > LocalFileLimits.maximumPatchFiles limits
        then
            error None LocalFileFailure.InvalidRequest
        else
            let totalHunks =
                request.changes
                |> List.sumBy (function
                    | LocalPatchChange.Update(_, _, hunks) -> hunks.Length
                    | _ -> 0)

            if totalHunks > LocalFileLimits.maximumPatchHunks limits then
                error None LocalFileFailure.LimitExceeded
            else
                let comparer =
                    if OperatingSystem.IsWindows() then
                        StringComparer.OrdinalIgnoreCase
                    else
                        StringComparer.Ordinal

                let targets = Collections.Generic.HashSet<string>(comparer)
                let prepared = ResizeArray<PreparedPatch>()
                let mutable totalBytes = 0L
                let mutable failure = None

                let addBytes amount =
                    if
                        amount < 0L
                        || amount > LocalFileLimits.maximumPatchUtf8Bytes limits
                        || totalBytes > LocalFileLimits.maximumPatchUtf8Bytes limits - amount
                    then
                        false
                    else
                        totalBytes <- totalBytes + amount
                        true

                for change in request.changes do
                    if Option.isNone failure then
                        let requested =
                            match change with
                            | LocalPatchChange.Create(path, _)
                            | LocalPatchChange.Update(path, _, _)
                            | LocalPatchChange.Delete(path, _) -> path

                        match resolvePath requested with
                        | Error localFailure -> failure <- Some localFailure
                        | Ok path when not (targets.Add path) ->
                            failure <-
                                Some
                                    { path = Some path
                                      reason = LocalFileFailure.InvalidRequest }
                        | Ok path ->
                            match change with
                            | LocalPatchChange.Create(_, content) ->
                                try
                                    let bytes = Utf8.encode content
                                    let parent = Path.GetDirectoryName path |> Option.ofObj

                                    if
                                        bytes.LongLength > LocalFileLimits.maximumPatchUtf8Bytes limits
                                        || not (addBytes bytes.LongLength)
                                    then
                                        failure <-
                                            Some
                                                { path = Some path
                                                  reason = LocalFileFailure.LimitExceeded }
                                    elif File.Exists path || Directory.Exists path then
                                        failure <-
                                            Some
                                                { path = Some path
                                                  reason = LocalFileFailure.SnapshotChanged }
                                    elif parent |> Option.exists Directory.Exists |> not then
                                        failure <-
                                            Some
                                                { path = Some path
                                                  reason = LocalFileFailure.Missing }
                                    else
                                        let intendedDigest = ContentDigest.compute bytes

                                        prepared.Add
                                            { path = path
                                              kind = PreparedPatchKind.Create
                                              expected = None
                                              intended = Some bytes
                                              intendedDigest = Some intendedDigest
                                              unixMode = None
                                              stagingPath = None }
                                with :? EncoderFallbackException ->
                                    failure <-
                                        Some
                                            { path = Some path
                                              reason = LocalFileFailure.InvalidUtf8 }
                            | LocalPatchChange.Update(_, expectedDigest, hunks) ->
                                match readPatchSource limits path with
                                | Error localFailure -> failure <- Some localFailure
                                | Ok source when ContentDigest.compute source <> expectedDigest ->
                                    failure <-
                                        Some
                                            { path = Some path
                                              reason = LocalFileFailure.SnapshotChanged }
                                | Ok source ->
                                    match applyHunks limits path source hunks with
                                    | Error localFailure -> failure <- Some localFailure
                                    | Ok intended when not (addBytes source.LongLength && addBytes intended.LongLength) ->
                                        failure <-
                                            Some
                                                { path = Some path
                                                  reason = LocalFileFailure.LimitExceeded }
                                    | Ok intended ->
                                        prepared.Add
                                            { path = path
                                              kind = PreparedPatchKind.Update
                                              expected = Some source
                                              intended = Some intended
                                              intendedDigest = Some(ContentDigest.compute intended)
                                              unixMode = unixMode path
                                              stagingPath = None }
                            | LocalPatchChange.Delete(_, expectedDigest) ->
                                match readPatchSource limits path with
                                | Error localFailure -> failure <- Some localFailure
                                | Ok source when ContentDigest.compute source <> expectedDigest ->
                                    failure <-
                                        Some
                                            { path = Some path
                                              reason = LocalFileFailure.SnapshotChanged }
                                | Ok source when not (addBytes source.LongLength) ->
                                    failure <-
                                        Some
                                            { path = Some path
                                              reason = LocalFileFailure.LimitExceeded }
                                | Ok source ->
                                    prepared.Add
                                        { path = path
                                          kind = PreparedPatchKind.Delete
                                          expected = Some source
                                          intended = None
                                          intendedDigest = None
                                          unixMode = unixMode path
                                          stagingPath = None }

                match failure with
                | Some localFailure -> Error localFailure
                | None -> Ok(List.ofSeq prepared)

    let private stagingPath (target: string) =
        let requiredPathPart label value =
            value
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp (sprintf "target has no %s: %s" label target))

        let directory = requiredPathPart "parent directory" (Path.GetDirectoryName target)
        let name = requiredPathPart "file name" (Path.GetFileName target)
        Path.Combine(directory, "." + name + "." + Guid.NewGuid().ToString("N") + ".tmp")

    let private stage (prepared: PreparedPatch list) =
        try
            for change in prepared do
                match change.intended with
                | None -> ()
                | Some bytes ->
                    let staging = stagingPath change.path

                    let writeStaging () =
                        use stream =
                            new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                        change.stagingPath <- Some staging
                        stream.Write(bytes, 0, bytes.Length)
                        stream.Flush true

                    writeStaging ()

                    change.unixMode
                    |> Option.iter (fun mode ->
                        if not (OperatingSystem.IsWindows()) then
                            File.SetUnixFileMode(staging, mode))

            Ok()
        with
        | :? IOException as failure -> error None (LocalFileFailure.IoFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error None (LocalFileFailure.IoFailure failure.Message)

    let private currentMatches limits (change: PreparedPatch) =
        match change.kind, change.expected with
        | PreparedPatchKind.Create, None ->
            if File.Exists change.path || Directory.Exists change.path then
                error (Some change.path) LocalFileFailure.SnapshotChanged
            else
                Ok()
        | (PreparedPatchKind.Update | PreparedPatchKind.Delete), Some expected ->
            match readPatchSource limits change.path with
            | Error failure -> Error failure
            | Ok current when current.AsSpan().SequenceEqual(expected.AsSpan()) -> Ok()
            | Ok _ -> error (Some change.path) LocalFileFailure.SnapshotChanged
        | _ -> invalidOp "prepared local patch is inconsistent"

    let private intendedMatches limits (change: PreparedPatch) =
        match change.intended with
        | Some intended ->
            match readPatchSource limits change.path with
            | Ok current when current.AsSpan().SequenceEqual(intended.AsSpan()) -> Ok()
            | Ok _ -> error (Some change.path) LocalFileFailure.SnapshotChanged
            | Error failure -> Error failure
        | None ->
            if File.Exists change.path || Directory.Exists change.path then
                error (Some change.path) LocalFileFailure.SnapshotChanged
            else
                Ok()

    let private report prepared confirmed unresolved failure =
        { confirmedPathValues = confirmed
          unresolvedPathValues = unresolved
          intendedDigestValues = prepared |> List.map (fun change -> change.path, change.intendedDigest)
          failureValue = failure }

    let applyPatchUsing hooks limits resolvePath request =
        match preparePatch limits resolvePath request with
        | Error failure -> LocalPatchOutcome.Refused failure
        | Ok prepared ->
            try
                match stage prepared with
                | Error failure -> LocalPatchOutcome.Refused failure
                | Ok() ->
                    let confirmed = ResizeArray<string>()
                    let mutable currentPath = None
                    let mutable writeStarted = false

                    try
                        prepared
                        |> List.iteri (fun index change ->
                            currentPath <- Some change.path
                            hooks.beforeCommit index

                            match currentMatches limits change with
                            | Error failure -> raise (PatchFailure failure)
                            | Ok() -> ()

                            writeStarted <- true

                            match change.kind, change.stagingPath with
                            | PreparedPatchKind.Create, Some staging -> File.Move(staging, change.path, false)
                            | PreparedPatchKind.Update, Some staging -> File.Move(staging, change.path, true)
                            | PreparedPatchKind.Delete, None -> File.Delete change.path
                            | _ -> invalidOp "staged local patch is inconsistent"

                            match intendedMatches limits change with
                            | Error failure -> raise (PatchFailure failure)
                            | Ok() -> confirmed.Add change.path)

                        LocalPatchOutcome.Applied(report prepared (List.ofSeq confirmed) [] None)
                    with failure ->
                        let localFailure =
                            match failure with
                            | PatchFailure value -> value
                            | :? IOException as ioFailure ->
                                { path = currentPath
                                  reason = LocalFileFailure.IoFailure ioFailure.Message }
                            | :? UnauthorizedAccessException as accessFailure ->
                                { path = currentPath
                                  reason = LocalFileFailure.IoFailure accessFailure.Message }
                            | other ->
                                { path = currentPath
                                  reason = LocalFileFailure.IoFailure other.Message }

                        if not writeStarted && confirmed.Count = 0 then
                            LocalPatchOutcome.Refused localFailure
                        else
                            let confirmedPaths = List.ofSeq confirmed

                            let unresolved =
                                prepared
                                |> List.map _.path
                                |> List.filter (fun path -> not (confirmedPaths |> List.contains path))

                            LocalPatchOutcome.Indeterminate(
                                report prepared confirmedPaths unresolved (Some(Failures.describe localFailure.reason))
                            )
            finally
                for change in prepared do
                    change.stagingPath
                    |> Option.iter (fun path ->
                        try
                            if File.Exists path then
                                File.Delete path
                        with _ ->
                            ())

    let applyPatchWith hooks limits authority workingDirectory request =
        applyPatchUsing hooks limits (resolveWritable limits authority workingDirectory) request

    let applyPatch limits authority workingDirectory request =
        applyPatchWith { beforeCommit = ignore } limits authority workingDirectory request

    let private tryReconstructOriginal limits (current: byte[]) hunks =
        if List.isEmpty hunks then
            None
        else
            try
                let replacements = ResizeArray<int * byte[] * byte[]>()
                let mutable priorOffset = -1L
                let mutable priorOriginalEnd = 0M
                let mutable delta = 0M
                let mutable valid = true

                for hunk in hunks do
                    if valid then
                        let oldBytes = Utf8.encode hunk.oldText
                        let newBytes = Utf8.encode hunk.newText
                        let originalOffset = decimal hunk.offset
                        let originalEnd = originalOffset + decimal oldBytes.Length
                        let intendedOffset = originalOffset + delta
                        let intendedEnd = intendedOffset + decimal newBytes.Length

                        if
                            hunk.offset < 0L
                            || hunk.offset <= priorOffset
                            || originalOffset < priorOriginalEnd
                            || intendedOffset < 0M
                            || intendedEnd > decimal current.Length
                        then
                            valid <- false
                        else
                            let offset = int intendedOffset

                            if not (current.AsSpan(offset, newBytes.Length).SequenceEqual(newBytes.AsSpan())) then
                                valid <- false
                            else
                                replacements.Add(offset, newBytes, oldBytes)
                                priorOffset <- hunk.offset
                                priorOriginalEnd <- originalEnd
                                delta <- delta + decimal newBytes.Length - decimal oldBytes.Length

                if not valid then
                    None
                else
                    use original = new MemoryStream()
                    let mutable sourceOffset = 0

                    for offset, newBytes, oldBytes in replacements do
                        original.Write(current, sourceOffset, offset - sourceOffset)
                        original.Write(oldBytes, 0, oldBytes.Length)
                        sourceOffset <- offset + newBytes.Length

                    original.Write(current, sourceOffset, current.Length - sourceOffset)

                    if original.Length > LocalFileLimits.maximumPatchUtf8Bytes limits then
                        None
                    else
                        Some(original.ToArray())
            with :? EncoderFallbackException ->
                None

    let inspectPatch limits authority workingDirectory (request: LocalPatchRequest) =
        if
            List.isEmpty request.changes
            || request.changes.Length > LocalFileLimits.maximumPatchFiles limits
        then
            error None LocalFileFailure.InvalidRequest
        else
            let observed = ResizeArray<string * LocalPatchObservedState>()
            let mutable failure = None

            for change in request.changes do
                if Option.isNone failure then
                    let requested =
                        match change with
                        | LocalPatchChange.Create(path, _)
                        | LocalPatchChange.Update(path, _, _)
                        | LocalPatchChange.Delete(path, _) -> path

                    match resolveWritable limits authority workingDirectory requested with
                    | Error localFailure -> failure <- Some localFailure
                    | Ok path ->
                        match change with
                        | LocalPatchChange.Create(_, content) ->
                            try
                                let intended = Utf8.encode content

                                if not (File.Exists path) && not (Directory.Exists path) then
                                    observed.Add(path, LocalPatchObservedState.Original)
                                else
                                    match readPatchSource limits path with
                                    | Ok current when current.AsSpan().SequenceEqual(intended.AsSpan()) ->
                                        observed.Add(path, LocalPatchObservedState.Intended)
                                    | Ok _ -> observed.Add(path, LocalPatchObservedState.Changed)
                                    | Error localFailure -> failure <- Some localFailure
                            with :? EncoderFallbackException ->
                                failure <-
                                    Some
                                        { path = Some path
                                          reason = LocalFileFailure.InvalidUtf8 }
                        | LocalPatchChange.Update(_, expectedDigest, hunks) ->
                            match readPatchSource limits path with
                            | Ok current when ContentDigest.compute current = expectedDigest ->
                                observed.Add(path, LocalPatchObservedState.Original)
                            | Ok current ->
                                match tryReconstructOriginal limits current hunks with
                                | Some original when ContentDigest.compute original = expectedDigest ->
                                    observed.Add(path, LocalPatchObservedState.Intended)
                                | _ -> observed.Add(path, LocalPatchObservedState.Changed)
                            | Error { reason = LocalFileFailure.Missing } ->
                                observed.Add(path, LocalPatchObservedState.Changed)
                            | Error localFailure -> failure <- Some localFailure
                        | LocalPatchChange.Delete(_, expectedDigest) ->
                            if not (File.Exists path) && not (Directory.Exists path) then
                                observed.Add(path, LocalPatchObservedState.Intended)
                            else
                                match readPatchSource limits path with
                                | Ok current when ContentDigest.compute current = expectedDigest ->
                                    observed.Add(path, LocalPatchObservedState.Original)
                                | Ok _ -> observed.Add(path, LocalPatchObservedState.Changed)
                                | Error localFailure -> failure <- Some localFailure

            match failure with
            | Some localFailure -> Error localFailure
            | None ->
                let items = List.ofSeq observed
                let states = items |> List.map snd |> Set.ofList

                let state =
                    if states = Set.singleton LocalPatchObservedState.Original then
                        "original"
                    elif states = Set.singleton LocalPatchObservedState.Intended then
                        "intended"
                    elif
                        states
                        |> Set.forall (fun value ->
                            value = LocalPatchObservedState.Original
                            || value = LocalPatchObservedState.Intended)
                    then
                        "mixed"
                    else
                        "changed"

                Ok
                    { itemValues = items
                      stateValue = state }
