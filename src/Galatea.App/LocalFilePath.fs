namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core

module internal LocalFilePath =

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
            || int64 (Utf8.byteCount requested) > LocalFileLimits.maximumPathUtf8Bytes limits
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
        |> LocalAuthority.excluded
        |> List.exists (fun root -> within root path)

    let internal resolve limits authority workingDirectory requested =
        match normalized limits (LocalAuthority.root authority) workingDirectory with
        | None -> error None LocalFileFailure.InvalidPath
        | Some working when not (within (LocalAuthority.root authority) working) ->
            error (Some working) LocalFileFailure.OutsideAuthority
        | Some working when excluded authority working -> error (Some working) LocalFileFailure.Excluded
        | Some working when LocalAuthority.containsLink working -> error (Some working) LocalFileFailure.LinkNotAllowed
        | Some working when not (Directory.Exists working) -> error (Some working) LocalFileFailure.Missing
        | Some working ->
            match normalized limits working requested with
            | None -> error None LocalFileFailure.InvalidPath
            | Some path when not (within (LocalAuthority.root authority) path) ->
                error (Some path) LocalFileFailure.OutsideAuthority
            | Some path when excluded authority path -> error (Some path) LocalFileFailure.Excluded
            | Some path when LocalAuthority.containsLink path -> error (Some path) LocalFileFailure.LinkNotAllowed
            | Some path -> Ok path
