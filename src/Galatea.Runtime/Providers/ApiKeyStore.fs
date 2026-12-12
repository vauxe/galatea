namespace Galatea.App.Providers

open System
open System.IO
open System.Text
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module ApiKeyStore =
    let private maxBytes = 16 * 1024
    let private fileMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    let private directoryMode = fileMode ||| UnixFileMode.UserExecute

    let internal normalizePath (path: string) =
        try
            if
                not (Path.IsPathFullyQualified path)
                || path.Contains '\u0000'
                || Path.EndsInDirectorySeparator path
            then
                Error "must name an absolute file path without NUL characters."
            else
                let full = Path.GetFullPath path

                if Path.EndsInDirectorySeparator full then
                    Error "must name a file."
                else
                    Ok full
        with
        | :? ArgumentException
        | :? IOException
        | :? UnauthorizedAccessException
        | :? NotSupportedException -> Error "could not be checked as a local file path."

    let internal validatePath path =
        normalizePath path
        |> Result.bind (fun full ->
            BoundedIO.tryFile (fun () -> HostFilePath.containsLink full)
            |> Result.mapError (fun _ -> "could not be checked as a local file path.")
            |> Result.bind (fun linked ->
                if linked then
                    Error "must not traverse symbolic links or reparse points."
                else
                    Ok full))

    let private validateSecret (secret: string) =
        if String.IsNullOrWhiteSpace secret then
            Error "API key must not be blank."
        elif Seq.exists Char.IsControl secret then
            Error "API key must not contain control characters."
        else
            try
                if Utf8.byteCount secret > maxBytes then
                    Error "API key must be at most 16 KiB in UTF-8."
                else
                    Ok(secret.Trim())
            with :? EncoderFallbackException ->
                Error "API key must be valid UTF-8."

    let environmentKey name =
        Environment.GetEnvironmentVariable name
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> ResultWorkflow.ofOption ("Missing API key environment variable " + name + ".")

    let private checkedPath path =
        validatePath path |> Result.mapError (fun reason -> "API key file " + reason)

    let internal readOwnerOnlyUtf8File description path =
        result {
            let! path =
                normalizePath path |> Result.mapError (fun reason -> description + " " + reason)

            return!
                BoundedIO.tryFile (fun () ->
                    use input = BoundedIO.openDirectNoFollowPath path
                    let mode = File.GetUnixFileMode input.SafeFileHandle

                    if not (HostFilePath.isOwnedRegularFile input) then
                        Error $"{description} must be a regular file owned by the current user."
                    elif mode <> fileMode && mode <> UnixFileMode.UserRead then
                        Error $"{description} must be readable only by its owner (chmod 600 or 400)."
                    else
                        BoundedIO.readOpenFile maxBytes description input |> Utf8.decode |> Ok)
                |> Result.mapError (function
                    | failure when BoundedIO.isSymlinkLoop failure ->
                        $"{description} must not traverse symbolic links or reparse points."
                    | failure when BoundedIO.isMissing failure -> $"{description} is missing."
                    | :? DecoderFallbackException -> $"{description} must be valid UTF-8."
                    | :? InvalidDataException -> $"{description} must be at most 16 KiB."
                    | _ -> $"Could not read {description}.")
                |> Result.bind id
        }

    let read path =
        readOwnerOnlyUtf8File "API key file" path |> Result.bind validateSecret

    let check path = read path |> Result.map ignore

    let readSource =
        function
        | CredentialSource.Environment name -> environmentKey name
        | CredentialSource.File path -> read path

    let write directory provider secret =
        result {
            let! secret = validateSecret secret
            let! path = AgentDirectory.apiKeyPath directory provider
            let! path = checkedPath path
            let parent = Path.GetDirectoryName path |> nonNull

            return!
                BoundedIO.tryFile (fun () ->
                    SafeFs.ensurePrivateDirectory SafeFs.syncDirectory parent

                    if HostFilePath.containsLink parent || File.GetUnixFileMode parent <> directoryMode then
                        Error "API key directory must be private (chmod 700) and must not traverse links."
                    else
                        let temporary = Path.Combine(parent, ".key-" + Guid.NewGuid().ToString("N"))

                        try
                            do
                                use output =
                                    new FileStream(
                                        temporary,
                                        FileStreamOptions(
                                            Mode = FileMode.CreateNew,
                                            Access = FileAccess.Write,
                                            Share = FileShare.None,
                                            UnixCreateMode = Nullable fileMode
                                        )
                                    )

                                output.Write(Utf8.encode secret)
                                output.Flush true
                                File.SetUnixFileMode(output.SafeFileHandle, fileMode)

                            checkedPath path
                            |> Result.map (fun path ->
                                File.Move(temporary, path)
                                SafeFs.syncDirectory parent
                                path)
                        finally
                            if File.Exists temporary then
                                File.Delete temporary)
                |> Result.mapError (fun _ -> "Could not write API key file.")
                |> Result.bind id
        }

    let internal discard path =
        result {
            let! full = checkedPath path

            try
                File.Delete full
                return ()
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> return ()
            | :? IOException
            | :? NotSupportedException
            | :? UnauthorizedAccessException as failure -> return! Error failure.Message
        }
