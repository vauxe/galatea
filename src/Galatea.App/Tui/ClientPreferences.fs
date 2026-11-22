namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Avatar
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type ClientPreferences = { avatar: AvatarOptions option }

/// Local presentation preferences, read at startup and saved atomically on edit.
/// Callers choose the exact path; this module never discovers application data on its own.
module ClientPreferences =
    let defaults: ClientPreferences = { avatar = None }

    let private gate = obj ()

    let private writeOptions =
        let value = JsonSerializerOptions(WriteIndented = true)
        value.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingNull
        value.MakeReadOnly true
        value

    type File = { avatar: JsonElement option }

    let private requireAbsolute path =
        check
            (not (String.IsNullOrWhiteSpace path) && Path.IsPathFullyQualified path)
            "Preferences path must be absolute."

    let private checkWritableTarget (path: string) =
        try
            let attributes = File.GetAttributes path

            if attributes.HasFlag FileAttributes.ReparsePoint then
                Error "Preferences file cannot be a link."
            elif attributes.HasFlag FileAttributes.Directory then
                Error "Preferences path is a directory."
            else
                Ok true
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Ok false
        | :? IOException
        | :? NotSupportedException
        | :? UnauthorizedAccessException as failure -> Error failure.Message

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

    let save path (preferences: ClientPreferences) =
        result {
            do! requireAbsolute path

            let! validatedAvatar =
                match preferences.avatar with
                | None -> Ok None
                | Some options -> AvatarOptions.tryValidate options |> Result.map Some

            let serialized =
                match validatedAvatar with
                | None -> "{}\n"
                | Some options ->
                    let file: File = { avatar = Some(AvatarOptions.toJson (Some options)) }
                    JsonSerializer.Serialize(file, writeOptions) + "\n"

            let encoded = Utf8.encode serialized
            do! check (encoded.Length <= 65_536) "Preferences exceed 64 KiB."

            return!
                lock gate (fun () ->
                    result {
                        let! existed = checkWritableTarget path

                        try
                            let directory =
                                Path.GetDirectoryName path
                                |> Option.ofObj
                                |> Option.filter (String.IsNullOrEmpty >> not)

                            match directory with
                            | Some dir when not (Directory.Exists dir) ->
                                if OperatingSystem.IsWindows() then
                                    Directory.CreateDirectory dir |> ignore
                                else
                                    Directory.CreateDirectory(
                                        dir,
                                        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                                    )
                                    |> ignore
                            | _ -> ()

                            let tempDir = directory |> Option.defaultWith Path.GetTempPath

                            let temporary =
                                Path.Combine(tempDir, ".tui-" + Guid.NewGuid().ToString("N") + ".tmp")

                            try
                                do
                                    use output =
                                        new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                                    output.Write encoded
                                    output.Flush(true)

                                if not (OperatingSystem.IsWindows()) then
                                    let mode =
                                        if existed then
                                            File.GetUnixFileMode path
                                        else
                                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite

                                    File.SetUnixFileMode(temporary, mode)

                                do! checkWritableTarget path |> Result.map ignore
                                File.Move(temporary, path, true)
                                return ()
                            finally
                                if File.Exists temporary then
                                    File.Delete temporary
                        with
                        | :? IOException
                        | :? NotSupportedException
                        | :? UnauthorizedAccessException as failure -> return! Error failure.Message
                    })
        }
