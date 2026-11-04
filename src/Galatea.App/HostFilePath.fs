namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core

module internal HostFilePath =

    let fullPath (path: string) =
        try
            Ok(Path.GetFullPath path)
        with
        | :? ArgumentException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? PathTooLongException as failure -> Error failure.Message

    let internal error path reason = Error { path = path; reason = reason }

    let internal comparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let internal samePath left right = String.Equals(left, right, comparison)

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

    let internal normalized limits baseDirectory requested =
        if
            String.IsNullOrWhiteSpace requested
            || int64 (Utf8.byteCount requested) > HostFileLimits.maximumPathUtf8Bytes limits
        then
            None
        else
            try
                Some(Path.GetFullPath(requested, baseDirectory))
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> None

    let internal excluded authority path =
        authority
        |> HostFileAuthority.excluded
        |> List.exists (fun root -> within root path)

    let internal resolve limits authority workingDirectory requested =
        match normalized limits (HostFileAuthority.root authority) workingDirectory with
        | None -> error None HostFileFailure.InvalidPath
        | Some working when not (within (HostFileAuthority.root authority) working) ->
            error (Some working) HostFileFailure.OutsideAuthority
        | Some working when excluded authority working -> error (Some working) HostFileFailure.Excluded
        | Some working when HostFileAuthority.containsLink working ->
            error (Some working) HostFileFailure.LinkNotAllowed
        | Some working when not (Directory.Exists working) -> error (Some working) HostFileFailure.Missing
        | Some working ->
            match normalized limits working requested with
            | None -> error None HostFileFailure.InvalidPath
            | Some path when not (within (HostFileAuthority.root authority) path) ->
                error (Some path) HostFileFailure.OutsideAuthority
            | Some path when excluded authority path -> error (Some path) HostFileFailure.Excluded
            | Some path when HostFileAuthority.containsLink path -> error (Some path) HostFileFailure.LinkNotAllowed
            | Some path -> Ok path
