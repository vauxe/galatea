namespace Galatea.Tui

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text
open System.Text.Json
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

[<RequireQualifiedAccess>]
type ClientTheme =
    | Auto
    | Dark
    | Light
    | Custom of id: string

    member this.key =
        match this with
        | ClientTheme.Auto -> "auto"
        | ClientTheme.Dark -> "dark"
        | ClientTheme.Light -> "light"
        | ClientTheme.Custom id -> id

    member this.label =
        match this with
        | ClientTheme.Auto -> "Auto"
        | ClientTheme.Dark -> "Dark"
        | ClientTheme.Light -> "Light"
        | ClientTheme.Custom id -> id

module ClientTheme =
    let ordered = [ ClientTheme.Auto; ClientTheme.Dark; ClientTheme.Light ]

    let validCustomId (id: string) =
        let alnum c =
            Char.IsAsciiLetterLower c || Char.IsAsciiDigit c

        not (String.IsNullOrEmpty id)
        && id.Length <= 64
        && alnum id[0]
        && Seq.forall (fun c -> alnum c || c = '-' || c = '_' || c = '.') id
        && not (id.Contains("..", StringComparison.Ordinal))
        && not (ordered |> List.exists (fun theme -> theme.key = id))

    let parse raw =
        match raw with
        | "auto" -> Ok ClientTheme.Auto
        | "dark" -> Ok ClientTheme.Dark
        | "light" -> Ok ClientTheme.Light
        | id when validCustomId id -> Ok(ClientTheme.Custom id)
        | _ -> Error "$.theme must be auto, dark, light, or a valid theme name."

type ClientPreferences =
    {
        companion: CompanionOptions
        avatar: AvatarOptions option
        theme: ClientTheme
        notifications: NotificationMode
        backdropDim: int
    }

/// Local presentation preferences, read at startup and saved atomically on edit.
/// Callers choose the exact path; this module never discovers application data on its own.
module ClientPreferences =
    let defaults: ClientPreferences =
        {
            companion = CompanionOptions.defaults
            avatar = None
            theme = ClientTheme.Auto
            notifications = NotificationMode.Desktop
            backdropDim = 60
        }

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

    let private preferencesCodec: JsonCodec.Codec<ClientPreferences> =
        let companionCodec =
            JsonCodec.rawJson
            |> JsonCodec.tryMap
                (fun value ->
                    if value.ValueKind = JsonValueKind.Null then
                        Ok defaults.companion
                    else
                        CompanionOptions.tryParse value)
                CompanionOptions.toJson

        let avatarCodec =
            JsonCodec.rawJson
            |> JsonCodec.tryMap
                (fun value ->
                    if value.ValueKind = JsonValueKind.Null then
                        Error "cannot be null"
                    else
                        AvatarOptions.tryParse value |> Result.bind (ofOption "cannot be null"))
                (Some >> AvatarOptions.toJson)

        let themeCodec = JsonCodec.string |> JsonCodec.tryMap ClientTheme.parse _.key

        let notificationsCodec =
            JsonCodec.string |> JsonCodec.tryMap NotificationMode.parse _.key

        let companionFallback =
            JsonCodec.validatedFallback companionCodec defaults.companion

        let themeFallback = JsonCodec.validatedFallback themeCodec defaults.theme

        let notificationsFallback =
            JsonCodec.validatedFallback notificationsCodec defaults.notifications

        let backdropDimFallback =
            JsonCodec.validatedFallback JsonCodec.int defaults.backdropDim

        let companionKey = JsonEncodedText.Encode "companion"
        let avatarKey = JsonEncodedText.Encode "avatar"
        let themeKey = JsonEncodedText.Encode "theme"
        let notificationsKey = JsonEncodedText.Encode "notifications"
        let backdropDimKey = JsonEncodedText.Encode "backdrop_dim"

        let write (writer: Utf8JsonWriter) (preferences: ClientPreferences) =
            writer.WriteStartObject()

            if preferences.companion <> companionFallback then
                JsonCodec.writeName writer "companion" companionKey
                JsonCodec.encode companionCodec writer preferences.companion

            match preferences.avatar with
            | Some avatar ->
                JsonCodec.writeName writer "avatar" avatarKey
                JsonCodec.encode avatarCodec writer avatar
            | None -> ()

            if preferences.theme <> themeFallback then
                JsonCodec.writeName writer "theme" themeKey
                JsonCodec.encode themeCodec writer preferences.theme

            if preferences.notifications <> notificationsFallback then
                JsonCodec.writeName writer "notifications" notificationsKey
                JsonCodec.encode notificationsCodec writer preferences.notifications

            if preferences.backdropDim <> backdropDimFallback then
                JsonCodec.writeName writer "backdrop_dim" backdropDimKey
                JsonCodec.encode JsonCodec.int writer preferences.backdropDim

            writer.WriteEndObject()

        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                JsonCodec.error path "must be an object"
            else
                let mutable companionSlot = ValueNone
                let mutable avatarSlot = ValueNone
                let mutable themeSlot = ValueNone
                let mutable notificationsSlot = ValueNone
                let mutable backdropDimSlot = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- JsonCodec.invalidPropertyName path
                    elif property.NameEquals companionKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "companion" property.Value &companionSlot
                    elif property.NameEquals avatarKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "avatar" property.Value &avatarSlot
                    elif property.NameEquals themeKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "theme" property.Value &themeSlot
                    elif property.NameEquals notificationsKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "notifications" property.Value &notificationsSlot
                    elif property.NameEquals backdropDimKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "backdrop_dim" property.Value &backdropDimSlot
                    else
                        failure <- JsonCodec.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let backdropDim =
                            JsonCodec.readDefault
                                path
                                "backdrop_dim"
                                JsonCodec.int
                                backdropDimFallback
                                backdropDimSlot
                                &failure

                        let notifications =
                            JsonCodec.readDefault
                                path
                                "notifications"
                                notificationsCodec
                                notificationsFallback
                                notificationsSlot
                                &failure

                        let theme =
                            JsonCodec.readDefault path "theme" themeCodec themeFallback themeSlot &failure

                        let avatar = JsonCodec.readOptional path "avatar" avatarCodec avatarSlot &failure

                        let companion =
                            JsonCodec.readDefault
                                path
                                "companion"
                                companionCodec
                                companionFallback
                                companionSlot
                                &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok
                                {
                                    companion = companion
                                    avatar = avatar
                                    theme = theme
                                    notifications = notifications
                                    backdropDim = backdropDim
                                }
                    | name -> JsonCodec.fieldError path name "is not a known field"

        JsonCodec.codec write read

    let private parse text =
        StrictJson.withParsedObject "Preferences" text (fun root ->
            result {
                match root.TryGetProperty "backdrop_dim" with
                | true, value when value.ValueKind <> JsonValueKind.Number || not (fst (value.TryGetInt32())) ->
                    do! Error backdropDimError
                | _ -> ()

                let! preferences =
                    JsonCodec.decode preferencesCodec root
                    |> Result.mapError (fun error ->
                        match error.path with
                        | "$.avatar" when error.message.StartsWith("$", StringComparison.Ordinal) ->
                            error.path + error.message.Substring(1)
                        | "$.avatar" when error.message <> "cannot be null" -> error.path + "." + error.message
                        | "$.companion" -> error.path + ": " + error.message
                        | "$.theme"
                        | "$.notifications" when (error.message.StartsWith(error.path, StringComparison.Ordinal)) ->
                            error.message
                        | _ -> string error)

                do! check (validBackdropDim preferences.backdropDim) backdropDimError
                return preferences
            })
        |> Result.bind id

    let private readContents path =
        try
            BoundedIO.readDirectFile 65_536 "Preferences" path |> Utf8.decode |> parse
        with
        | :? DecoderFallbackException -> Error "Preferences must be valid UTF-8."
        | :? InvalidDataException -> Error "Preferences exceed 64 KiB."

    let load path =
        result {
            do! requireAbsolute path

            try
                let attributes = File.GetAttributes path

                if attributes.HasFlag FileAttributes.ReparsePoint then
                    return! Error "Preferences file cannot be a link."
                elif attributes.HasFlag FileAttributes.Directory then
                    return defaults
                else
                    return! readContents path
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> return defaults
            | :? IOException
            | :? NotSupportedException
            | :? UnauthorizedAccessException as failure -> return! Error failure.Message
        }

    let private writeFile (path: string) directory existed (preferences: ClientPreferences) =
        result {
            let! validatedAvatar =
                match preferences.avatar with
                | None -> Ok None
                | Some options -> AvatarOptions.tryValidate options |> Result.map Some

            match preferences.theme with
            | ClientTheme.Custom id -> do! check (ClientTheme.validCustomId id) "Invalid custom theme ID."
            | _ -> ()

            let! companion = CompanionOptions.tryValidate preferences.companion

            do! check (validBackdropDim preferences.backdropDim) backdropDimError

            let validated =
                { preferences with
                    companion = companion
                    avatar = validatedAvatar
                }

            let serialized =
                JsonCodec.writeString JsonCodec.indented (fun w -> JsonCodec.encode preferencesCodec w validated)
                + "\n"

            let encoded = Utf8.encode serialized
            do! check (encoded.Length <= 65_536) "Preferences exceed 64 KiB."

            let temporary =
                Path.Combine(directory, ".tui-" + Guid.NewGuid().ToString("N") + ".tmp")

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
        }

    let private lockPreferences lockPath =
        task {
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 2.)

            try
                let! held =
                    Galatea.UnixFileStatus.acquireLockAsync lockPath (TimeSpan.FromMilliseconds 20.) deadline.Token

                return
                    held
                    |> Result.mapError (function
                        | Galatea.UnixFileStatus.FileLockError.SymbolicLink _ -> "Preferences file cannot be a link."
                        | Galatea.UnixFileStatus.FileLockError.Directory _ -> "Preferences path is a directory."
                        | failure -> (Galatea.UnixFileStatus.lockException failure).Message)
            with :? OperationCanceledException when deadline.IsCancellationRequested ->
                return Error "Cannot acquire preferences lock."
        }

    let private write path change =
        task {
            match requireAbsolute path with
            | Error reason -> return Error reason
            | Ok() ->
                try
                    let path = Path.GetFullPath path

                    match Path.GetDirectoryName path |> Option.ofObj with
                    | None -> return Error "Preferences path is a directory."
                    | Some directory ->
                        Directory.CreateDirectory(
                            directory,
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                        )
                        |> ignore

                        let! held = lockPreferences (path + ".lock")

                        return
                            result {
                                use! _held = held
                                let! exists = checkWritableTarget path
                                let updated = change exists
                                do! writeFile path directory exists updated
                                return updated
                            }
                with
                | :? IOException
                | :? NotSupportedException
                | :? UnauthorizedAccessException as failure -> return Error failure.Message
        }

    let internal updateAsync path edit =
        let change exists =
            let latest =
                if exists then
                    try
                        readContents path |> Result.defaultValue defaults
                    with :? IOException as failure when BoundedIO.isMissing failure ->
                        defaults
                else
                    defaults

            edit latest

        task {
            try
                return! write path change
            with :? ArgumentException as failure ->
                return Error failure.Message
        }

    let mergeEdit (baseline: ClientPreferences) (edited: ClientPreferences) (latest: ClientPreferences) =
        let field before after current =
            if after = before then current else after

        let before, after, current = baseline.companion, edited.companion, latest.companion

        {
            avatar = field baseline.avatar edited.avatar latest.avatar
            theme = field baseline.theme edited.theme latest.theme
            notifications = field baseline.notifications edited.notifications latest.notifications
            backdropDim = field baseline.backdropDim edited.backdropDim latest.backdropDim
            companion =
                {
                    Mode = field before.Mode after.Mode current.Mode
                    Display = field before.Display after.Display current.Display
                    Color = field before.Color after.Color current.Color
                    Emotes = field before.Emotes after.Emotes current.Emotes
                }
        }

    /// Serialize disk updates and their receipts across workspace and setup actions.
    type internal Writer() =
        let gate = AsyncResourceGate(CancellationToken.None)

        member _.Enqueue
            (
                write: unit -> Task<Result<ClientPreferences, string>>,
                deliver: Result<ClientPreferences, string> -> Task<unit>
            ) =
            gate.Run(
                CancellationToken.None,
                fun _ ->
                    Task.Run<unit>(fun () ->
                        task {
                            let! result =
                                task {
                                    try
                                        return! write ()
                                    with
                                    | :? ArgumentException
                                    | :? IOException
                                    | :? InvalidDataException
                                    | :? UnauthorizedAccessException as failure -> return Error failure.Message
                                }

                            do! deliver result
                        })
            )

        member _.Close() = gate.Close()
