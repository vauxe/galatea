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
            | null -> Ok path
            | parent ->
                resolve remaining parent
                |> Result.bind (fun parent ->
                    let candidate = Path.Combine(parent, Path.GetFileName path |> nonNull)

                    match FileInfo(candidate).LinkTarget with
                    | null -> Ok candidate
                    | target when remaining > 0 -> fullPathFrom parent target |> Result.bind (resolve (remaining - 1))
                    | _ -> Error $"Too many symbolic links while resolving %s{path}.")

        try
            fullPath path |> Result.bind (Path.TrimEndingDirectorySeparator >> resolve 40)
        with
        | :? IOException
        | :? UnauthorizedAccessException as failure -> Error failure.Message
