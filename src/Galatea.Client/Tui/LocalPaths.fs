namespace Galatea.Tui

open Galatea.Core
open System
open System.IO
open System.Threading
open Galatea.App.Common
open Galatea.Protocol

/// Local path completion for `@` references. The client and its host share the user's machine, so the client lists
/// the working directory itself; the agent later reads the referenced file with its own tools and permissions.
module internal LocalPaths =
    /// Directories that rarely hold files a user wants to reference.
    let private skipped =
        set [ ".git"; "node_modules"; "bin"; "obj"; "artifacts"; ".galatea" ]

    let private maximumVisited = 5_000
    let private maximumResults = 50

    /// Relative paths under `directory` that contain `query` (case-insensitive), breadth-first and bounded.
    /// An unreadable directory contributes nothing.
    let internal findUnder enumerate (directory: string) (query: string) (cancellation: CancellationToken) =
        let results = ResizeArray<string>()
        let pending = Collections.Generic.Queue<string>()
        let mutable visited = 0
        pending.Enqueue directory

        let relative (path: string) =
            Path.GetRelativePath(directory, path).Replace('\\', '/')

        while pending.Count > 0 && visited < maximumVisited && results.Count < maximumResults do
            cancellation.ThrowIfCancellationRequested()
            let current = pending.Dequeue()

            let entries =
                try
                    enumerate current
                    |> Seq.truncate (maximumVisited - visited)
                    |> Seq.map (fun entry ->
                        cancellation.ThrowIfCancellationRequested()
                        visited <- visited + 1
                        entry)
                    |> Seq.toArray
                    |> Array.sort
                with
                | :? IOException
                | :? UnauthorizedAccessException -> [||]

            for entry in entries do
                if results.Count < maximumResults then
                    cancellation.ThrowIfCancellationRequested()
                    let name = Path.GetFileName entry
                    let isDirectory = Directory.Exists entry
                    let path = relative entry + (if isDirectory then "/" else "")

                    if path.Contains(query, StringComparison.OrdinalIgnoreCase) then
                        results.Add path

                    if isDirectory && not (skipped.Contains name) && not (name.StartsWith('.')) then
                        pending.Enqueue entry

        List.ofSeq results

    let find (directory: string) query cancellation =
        if
            String.IsNullOrWhiteSpace directory
            || not (Path.IsPathFullyQualified directory)
            || not (Directory.Exists directory)
        then
            []
        else
            findUnder Directory.EnumerateFileSystemEntries directory query cancellation

    let resolveExtraDirectory workdir (path: string) access =
        let absolute =
            if path.StartsWith("~/", StringComparison.Ordinal) then
                HostFilePath.fullPathFrom
                    (Environment.GetFolderPath Environment.SpecialFolder.UserProfile)
                    (path.Substring 2)
            elif Path.IsPathFullyQualified path then
                HostFilePath.fullPath path
            else
                HostFilePath.fullPathFrom workdir path

        absolute
        |> Result.bind HostFilePath.resolveRealPath
        |> Result.bind (fun path ->
            if isNull (Path.GetDirectoryName path) then
                Error "Choose an extra directory below the filesystem root."
            elif Directory.Exists path then
                AbsolutePath.tryCreate path
                |> Result.map (fun path -> ({ path = path.value; access = access }: ExtraDir))
            else
                Error $"Extra directory does not exist · {path}")

module internal PathPickerIO =
    let private home () =
        Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    let private attempt action =
        try
            Ok(action ())
        with
        | :? IOException as problem -> Error problem.Message
        | :? UnauthorizedAccessException as problem -> Error problem.Message
        | :? ArgumentException as problem -> Error problem.Message
        | :? NotSupportedException as problem -> Error problem.Message

    let private linkTargetExists path (attributes: FileAttributes) =
        if attributes.HasFlag FileAttributes.ReparsePoint then
            let target =
                if attributes.HasFlag FileAttributes.Directory then
                    Directory.ResolveLinkTarget(path, true)
                else
                    File.ResolveLinkTarget(path, true)

            target |> Option.ofObj |> Option.forall _.Exists
        else
            true

    let private list directory highlighted (cancellation: CancellationToken) =
        attempt (fun () ->
            cancellation.ThrowIfCancellationRequested()
            use entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator()
            let found = ResizeArray<PathEntry>()
            let mutable visited = 0

            let readEntry (path: string) =
                try
                    let attributes = File.GetAttributes path

                    if linkTargetExists path attributes then
                        let name = Path.GetFileName(path.AsSpan()).ToString()

                        let kind =
                            if not (attributes.HasFlag FileAttributes.Directory) then
                                PathEntryKind.File
                            elif attributes.HasFlag FileAttributes.ReparsePoint then
                                PathEntryKind.LinkedDirectory
                            else
                                PathEntryKind.Directory

                        Some
                            {
                                path = path
                                name = name
                                kind = kind
                                hidden = name.StartsWith('.') || attributes.HasFlag FileAttributes.Hidden
                            }
                    else
                        None
                with
                | :? IOException
                | :? UnauthorizedAccessException -> None

            let moveNext () =
                cancellation.ThrowIfCancellationRequested()
                entries.MoveNext()

            while visited <= PathPicker.maximumEntries && moveNext () do
                visited <- visited + 1

                if visited <= PathPicker.maximumEntries then
                    readEntry entries.Current |> Option.iter found.Add

            let highlighted =
                highlighted
                |> Option.bind (fun preferred ->
                    cancellation.ThrowIfCancellationRequested()

                    let comparison =
                        if OperatingSystem.IsLinux() then
                            StringComparison.Ordinal
                        else
                            StringComparison.OrdinalIgnoreCase

                    let existing =
                        found |> Seq.tryFind (fun entry -> entry.path.Equals(preferred, comparison))

                    existing
                    |> Option.orElseWith (fun () ->
                        readEntry preferred
                        |> Option.map (fun entry ->
                            if found.Count = PathPicker.maximumEntries then
                                found.RemoveAt(found.Count - 1)

                            found.Add entry
                            entry))
                    |> Option.map _.path)

            let sort (entry: PathEntry) =
                (if entry.kind = PathEntryKind.File then 1 else 0), entry.name.ToUpperInvariant(), entry.name

            let listing =
                {
                    directory = directory
                    entries = List.ofSeq found |> List.sortBy sort
                    truncated = visited > PathPicker.maximumEntries
                }

            PathPickerReadResult.Directory(listing, highlighted))

    let private normalize (input: string) =
        if Path.IsPathFullyQualified input then
            Some(Path.TrimEndingDirectorySeparator(Path.GetFullPath input))
        elif PathPicker.isPath input then
            let root = home ()

            if Path.IsPathFullyQualified root then
                let path =
                    if input.Length <= 2 then
                        Path.GetFullPath root
                    else
                        Path.GetFullPath(input.Substring 2, root)

                Some(Path.TrimEndingDirectorySeparator path)
            else
                None
        else
            None

    let read request (cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()

        let openDirectory path highlight =
            match attempt (fun () -> normalize path) with
            | Ok(Some directory) when Path.IsPathFullyQualified directory -> list directory highlight cancellation
            | Error problem -> Error problem
            | _ -> Error "Enter an absolute path or a path beginning with ~/."

        match request with
        | PathPickerRead.List directory -> openDirectory directory None
        | PathPickerRead.Home -> openDirectory "~" None
        | PathPickerRead.ChooseFolder directory ->
            if Directory.Exists directory then
                Ok(PathPickerReadResult.Selected directory)
            else
                Error "Choose an existing folder."
        | PathPickerRead.Start(kind, current, workdir) ->
            let parent (path: string) =
                if Path.IsPathFullyQualified path then
                    attempt (fun () -> Path.GetDirectoryName(Path.GetFullPath path))
                    |> Result.toOption
                    |> Option.bind Option.ofObj
                else
                    None

            let candidates =
                [
                    if Path.IsPathFullyQualified current then
                        match kind with
                        | PathPickerKind.Folder -> yield current, None
                        | PathPickerKind.File _ ->
                            for directory in Option.toList (parent current) do
                                let highlighted = attempt (fun () -> Path.GetFullPath current) |> Result.toOption
                                yield directory, highlighted

                    yield workdir, None
                    yield "~", None
                ]

            let rec start =
                function
                | [] -> Error "No starting folder is readable. Enter an absolute path to browse."
                | (directory, highlight) :: rest ->
                    match openDirectory directory highlight with
                    | Ok _ as result -> result
                    | Error _ -> start rest

            start candidates
        | PathPickerRead.Resolve(input, target) ->
            match attempt (fun () -> normalize input) with
            | Ok(Some path) when Path.IsPathFullyQualified path ->
                match
                    attempt (fun () ->
                        let attributes = File.GetAttributes path
                        attributes, linkTargetExists path attributes)
                with
                | Ok(_, false) -> Error "The path no longer exists."
                | Ok(attributes, true) when attributes.HasFlag FileAttributes.Directory -> list path None cancellation
                | Ok _ when not (File.Exists path) -> Error "The file no longer exists."
                | Ok _ when PathPicker.matchesFile target path -> Ok(PathPickerReadResult.Selected path)
                | Ok _ ->
                    match target with
                    | PathPickerKind.Folder -> Error "Choose a folder."
                    | PathPickerKind.File extensions ->
                        Error("Choose a file ending in " + String.concat " or " extensions + ".")
                | Error problem -> Error problem
            | Error problem -> Error problem
            | _ -> Error "Enter an absolute path or a path beginning with ~/."
