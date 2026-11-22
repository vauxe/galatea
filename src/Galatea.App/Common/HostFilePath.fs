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

    let internal comparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let internal samePath left right = String.Equals(left, right, comparison)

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

            candidate.StartsWith(prefix, comparison)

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
