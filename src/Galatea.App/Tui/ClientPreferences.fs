namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Text.Json
open Galatea.Avatar
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type ClientPreferences = { avatar: AvatarOptions option }

/// Local presentation preferences, read once at startup. Callers choose the
/// exact path; this module neither looks up application data nor writes it.
module ClientPreferences =
    let defaults: ClientPreferences = { avatar = None }

    type File = { avatar: JsonElement option }

    let private requireAbsolute path =
        check
            (not (String.IsNullOrWhiteSpace path) && Path.IsPathFullyQualified path)
            "Preferences path must be absolute."

    let private readFile (path: string) =
        try
            let attributes = File.GetAttributes path

            if attributes.HasFlag FileAttributes.ReparsePoint then
                Error "Preferences file cannot be a link."
            elif attributes.HasFlag FileAttributes.Directory then
                Ok None
            else
                BoundedIO.readDirectFile 65_536 "Preferences" path |> Utf8.decode |> Some |> Ok
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Ok None
        | :? DecoderFallbackException -> Error "Preferences must be valid UTF-8."
        | :? InvalidDataException -> Error "Preferences exceed 64 KiB."
        | :? IOException
        | :? NotSupportedException
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    let private fromFile (file: File) : Result<ClientPreferences, string> =
        result {
            let! avatar =
                match file.avatar with
                | None -> Ok None
                | Some element ->
                    AvatarOptions.tryParse element
                    |> Result.mapError (fun reason ->
                        if reason.StartsWith("$", StringComparison.Ordinal) then
                            "$.avatar" + reason.Substring 1
                        else
                            "$.avatar." + reason)

            return { avatar = avatar }
        }

    let load path =
        result {
            do! requireAbsolute path

            match! readFile path with
            | None -> return defaults
            | Some text ->
                let! file = StrictJson.decode<File> text
                return! fromFile file
        }
