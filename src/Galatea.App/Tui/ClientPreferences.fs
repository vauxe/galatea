namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Avatar
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<RequireQualifiedAccess>]
type NotificationMode =
    | Desktop
    | Bell
    | Off

    member this.key =
        match this with
        | NotificationMode.Desktop -> "desktop"
        | NotificationMode.Bell -> "bell"
        | NotificationMode.Off -> "off"

module NotificationMode =
    let parse =
        function
        | "desktop" -> Ok NotificationMode.Desktop
        | "bell" -> Ok NotificationMode.Bell
        | "off" -> Ok NotificationMode.Off
        | _ -> Error "$.notifications must be desktop, bell, or off."

type ClientPreferences =
    { companion: CompanionOptions
      avatar: AvatarOptions option
      notifications: NotificationMode
      backdropDim: int }

/// Local presentation preferences, read at startup and saved atomically on edit.
/// Callers choose the exact path; this module never discovers application data on its own.
module ClientPreferences =
    let defaults: ClientPreferences =
        { companion = CompanionOptions.defaults
          avatar = None
          notifications = NotificationMode.Desktop
          backdropDim = 60 }

    let private gate = obj ()

    let private writeOptions =
        let value = JsonSerializerOptions(WriteIndented = true)
        value.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingNull
        value.MakeReadOnly true
        value

    type File =
        { companion: JsonElement option
          avatar: JsonElement option
          notifications: string option
          backdrop_dim: int option }

    let validBackdropDim value = value >= 0 && value <= 100

    let backdropDimError = "Backdrop dim must be an integer from 0 to 100."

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

            let! companion =
                match file.companion with
                | None -> Ok CompanionOptions.defaults
                | Some element when element.ValueKind = JsonValueKind.Null -> Ok CompanionOptions.defaults
                | Some element ->
                    CompanionOptions.tryParse element
                    |> Result.mapError (fun reason -> "$.companion: " + reason)

            let! mode =
                file.notifications
                |> Option.defaultValue defaults.notifications.key
                |> NotificationMode.parse

            let dim = defaultArg file.backdrop_dim defaults.backdropDim
            do! check (validBackdropDim dim) backdropDimError

            return
                { companion = companion
                  avatar = avatar
                  notifications = mode
                  backdropDim = dim }
        }

    let load path =
        result {
            do! requireAbsolute path

            match! readFile path with
            | None -> return defaults
            | Some text ->
                let! root = StrictJson.parseObject "Preferences" text

                match root.TryGetProperty "backdrop_dim" with
                | true, value when value.ValueKind <> JsonValueKind.Number || not (fst (value.TryGetInt32())) ->
                    do! Error backdropDimError
                | _ -> ()

                use normalized = new MemoryStream()
                use writer = new Utf8JsonWriter(normalized)
                writer.WriteStartObject()

                for property in root.EnumerateObject() do
                    writer.WritePropertyName property.Name

                    if property.Name = "companion" && property.Value.ValueKind = JsonValueKind.Null then
                        writer.WriteStartObject()
                        writer.WriteEndObject()
                    else
                        property.Value.WriteTo writer

                writer.WriteEndObject()
                writer.Flush()
                let! file = normalized.ToArray() |> Utf8.decode |> StrictJson.decode<File>
                return! fromFile file
        }

    let save path (preferences: ClientPreferences) =
        result {
            do! requireAbsolute path

            let! validatedAvatar =
                match preferences.avatar with
                | None -> Ok None
                | Some options -> AvatarOptions.tryValidate options |> Result.map Some

            let! companion = CompanionOptions.toJson preferences.companion |> CompanionOptions.tryParse

            do! check (validBackdropDim preferences.backdropDim) backdropDimError

            let serialized =
                let file: File =
                    { companion =
                        if companion = defaults.companion then
                            None
                        else
                            Some(CompanionOptions.toJson companion)
                      avatar = validatedAvatar |> Option.map (Some >> AvatarOptions.toJson)
                      notifications =
                        if preferences.notifications = defaults.notifications then
                            None
                        else
                            Some preferences.notifications.key
                      backdrop_dim =
                        if preferences.backdropDim = defaults.backdropDim then
                            None
                        else
                            Some preferences.backdropDim }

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
