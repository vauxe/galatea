namespace Galatea

open System
open System.IO

module internal HostPaths =
    let comparison =
        if OperatingSystem.IsMacOS() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let private withinSpelling (directory: string) (path: string) =
        let separator = Path.DirectorySeparatorChar
        let directory = (Path.GetFullPath directory).AsSpan().TrimEnd(separator)
        let path = (Path.GetFullPath path).AsSpan().TrimEnd(separator)

        path.StartsWith(directory, StringComparison.Ordinal)
        && (path.Length = directory.Length || path[directory.Length] = separator)

    // Case aliases require identity evidence at each differently spelled component.
    // Equal missing components can extend an existing common ancestor.
    let rec private matchesPath protectMissing (left: string) (right: string) =
        if left = right then
            true
        elif not (String.Equals(left, right, StringComparison.OrdinalIgnoreCase)) then
            false
        else
            match Path.GetDirectoryName left, Path.GetDirectoryName right with
            | NonNull parent, NonNull other ->
                matchesPath protectMissing parent other
                && (Path.GetFileName left = Path.GetFileName right
                    || (match UnixFileStatus.entry left, UnixFileStatus.entry right with
                        | Some a, Some b -> a = b
                        | _ -> protectMissing))
            | _ -> false

    let samePath left right = matchesPath false left right

    /// The absolute form of `path`, or the reason it has none.
    let fullPathFrom (baseDirectory: string) (path: string) =
        try
            Ok(Path.GetFullPath(path, baseDirectory))
        with
        | :? ArgumentException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? PathTooLongException as failure -> Error failure.Message

    let fullPath (path: string) =
        fullPathFrom (Directory.GetCurrentDirectory()) path

    let projectDirectoryFromGitCommon (path: string) =
        let path = Path.TrimEndingDirectorySeparator path

        match Path.GetFileName path, Path.GetDirectoryName path with
        | ".git", NonNull parent -> parent
        | _ -> path

    /// Resolves links in every existing component and keeps the unresolved suffix of a new path.
    let resolveRealPath path =
        let rec resolve remaining (path: string) =
            match Path.GetDirectoryName path with
            | null -> Ok(path, remaining)
            | parent ->
                resolve remaining parent
                |> Result.bind (fun (parent, remaining) ->
                    let candidate = Path.Combine(parent, Path.GetFileName path)

                    match FileInfo(candidate).LinkTarget with
                    | null -> Ok(candidate, remaining)
                    | target when remaining > 0 -> fullPathFrom parent target |> Result.bind (resolve (remaining - 1))
                    | _ -> Error $"Too many symbolic links while resolving %s{path}.")

        try
            fullPath path
            |> Result.bind (Path.TrimEndingDirectorySeparator >> resolve 40)
            |> Result.map fst
        with
        | :? IOException
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    let private containsPath protectMissing directory path =
        let resolve path =
            resolveRealPath path
            |> Result.defaultWith (fun reason -> raise (IOException reason))

        let root = resolve directory
        let candidate = resolve path

        if withinSpelling root candidate then
            true
        else
            let identity = UnixFileStatus.entry root

            let rec ancestor (path: string) =
                (match identity with
                 | Some owner ->
                     match UnixFileStatus.entry path with
                     | Some candidate -> owner = candidate
                     | None -> protectMissing && matchesPath true root path
                 | None -> matchesPath protectMissing root path)
                || (match Path.GetDirectoryName path with
                    | null -> false
                    | parent -> ancestor parent)

            ancestor candidate

    let within directory path = containsPath false directory path

    // Missing components have no identity to prove a different spelling is safe to edit.
    let protects directory path = containsPath true directory path

    let hasDatabase directory =
        if File.Exists(Path.Combine(directory, "galatea.sqlite")) then
            true
        elif
            [ "agent.sqlite"; "channels.sqlite" ]
            |> List.exists (fun name -> File.Exists(Path.Combine(directory, name)))
        then
            raise (
                InvalidDataException
                    "Incompatible legacy store. Back up or migrate the old data directory, or use a fresh data directory."
            )
        else
            false
