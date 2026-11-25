namespace Galatea.App.Common

open System
open System.IO

/// Lexical path helpers shared by host file, sandbox, and attachment boundaries.
module internal HostFilePath =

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

    let internal samePath left right =
        String.Equals(left, right, StringComparison.Ordinal)

    /// Whether the full path `candidate` is `parent` or lies beneath it.
    let internal within parent candidate =
        if samePath parent candidate then
            true
        else
            let prefix =
                if Path.EndsInDirectorySeparator parent then
                    parent
                else
                    parent + Path.DirectorySeparatorChar.ToString()

            candidate.StartsWith(prefix, StringComparison.Ordinal)

    let internal isLink (path: string) =
        try
            File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    /// Whether `path` or any of its ancestors is a link or other reparse point.
    let rec internal containsLink (path: string) =
        isLink path
        || (match Path.GetDirectoryName path with
            | null
            | "" -> false
            | parent -> containsLink parent)

    /// Resolves links in every existing component and keeps the unresolved suffix of a new path.
    let resolveRealPath path =
        let rec resolve remaining (path: string) =
            match Path.GetDirectoryName path with
            | null -> Ok(path, remaining)
            | parent ->
                resolve remaining parent
                |> Result.bind (fun (parent, remaining) ->
                    let candidate = Path.Combine(parent, Path.GetFileName path |> nonNull)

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

    let childDirectory dataDirectory parent supplied =
        let openDirectory (path: string) =
            if Directory.Exists path then
                Ok path
            else
                Error "agent workdir must be an existing directory."

        let directory =
            fullPath parent
            |> Result.bind (fun parentPath ->
                resolveRealPath parentPath
                |> Result.bind (fun realParent ->
                    fullPathFrom parentPath supplied
                    |> Result.map (fun path ->
                        let path = Path.TrimEndingDirectorySeparator path

                        let candidate =
                            if within parentPath path then
                                Path.GetFullPath(Path.GetRelativePath(parentPath, path), realParent)
                                |> Path.TrimEndingDirectorySeparator
                            else
                                path

                        realParent, candidate)))

        directory
        |> Result.bind (fun (parent, path) ->
            if samePath parent path || not (within parent path) then
                Error "agent workdir must be strictly inside the parent Session's directory."
            else
                openDirectory path
                |> Result.bind resolveRealPath
                |> Result.bind (fun realPath ->
                    if not (samePath path realPath) then
                        Error "agent workdir must not traverse symbolic links."
                    else
                        let components =
                            Path.GetRelativePath(parent, path).Split Path.DirectorySeparatorChar

                        resolveRealPath dataDirectory
                        |> Result.bind (fun data ->
                            if
                                within data path
                                || Array.exists
                                    (fun part -> String.Equals(part, ".git", StringComparison.OrdinalIgnoreCase))
                                    components
                            then
                                Error "agent workdir must be outside Galatea data and Git metadata."
                            else
                                Ok path)))
