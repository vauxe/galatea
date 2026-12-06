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
        let companion =
            JsonCodec.rawJson
            |> JsonCodec.tryMap
                (fun value ->
                    if value.ValueKind = JsonValueKind.Null then
                        Ok defaults.companion
                    else
                        CompanionOptions.tryParse value)
                CompanionOptions.toJson

        let avatar =
            JsonCodec.rawJson
            |> JsonCodec.tryMap
                (fun value ->
                    if value.ValueKind = JsonValueKind.Null then
                        Error "cannot be null"
                    else
                        AvatarOptions.tryParse value |> Result.bind (ofOption "cannot be null"))
                (Some >> AvatarOptions.toJson)

        let theme = JsonCodec.string |> JsonCodec.tryMap ClientTheme.parse _.key

        let notifications =
            JsonCodec.string |> JsonCodec.tryMap NotificationMode.parse _.key

        JsonCodec.record (fun companion avatar theme notifications backdropDim ->
            {
                companion = companion
                avatar = avatar
                theme = theme
                notifications = notifications
                backdropDim = backdropDim
            })
        |> JsonCodec.optDefault "companion" defaults.companion companion _.companion
        |> JsonCodec.opt "avatar" avatar _.avatar
        |> JsonCodec.optDefault "theme" defaults.theme theme _.theme
        |> JsonCodec.optDefault "notifications" defaults.notifications notifications _.notifications
        |> JsonCodec.optDefault "backdrop_dim" defaults.backdropDim JsonCodec.int _.backdropDim
        |> JsonCodec.objectCodec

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

    let private saveGate = Lock()

    let private saveUnlocked path (preferences: ClientPreferences) =
        result {
            do! requireAbsolute path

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
        }

    let save path preferences =
        Galatea.Sync.withLock saveGate (fun () -> saveUnlocked path preferences)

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

    let internal updateAsync path edit =
        task {
            match requireAbsolute path with
            | Error reason -> return Error reason
            | Ok() ->
                try
                    let parent = Path.GetDirectoryName path |> nonNull

                    Directory.CreateDirectory(
                        parent,
                        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                    )
                    |> ignore

                    let! held = lockPreferences (path + ".lock")

                    return
                        result {
                            use! _held = held
                            let! exists = checkWritableTarget path

                            let latest =
                                if exists then
                                    try
                                        readContents path |> Result.defaultValue defaults
                                    with :? IOException as failure when BoundedIO.isMissing failure ->
                                        defaults
                                else
                                    defaults

                            let updated = edit latest
                            do! save path updated
                            return updated
                        }
                with
                | :? IOException
                | :? ArgumentException
                | :? NotSupportedException
                | :? UnauthorizedAccessException as failure -> return Error failure.Message
        }

    let update path edit =
        (updateAsync path edit).GetAwaiter().GetResult()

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

    /// Only the UI loop submits writes. Queue their replies in the same order as their disk updates.
    type internal Writer() =
        let mutable last = Task.CompletedTask

        member _.EnqueueAsync
            (
                write: unit -> Task<Result<ClientPreferences, string>>,
                deliver: Result<ClientPreferences, string> -> Task<unit>
            ) =
            let previous = last

            last <-
                task {
                    try
                        do! previous
                    // boundary: A failed write or delivery belongs to its own enqueue receipt.
                    with _ ->
                        ()

                    let! result =
                        Task.Run<Result<ClientPreferences, string>>(fun () ->
                            task {
                                try
                                    return! write ()
                                with
                                | :? ArgumentException
                                | :? IOException
                                | :? InvalidDataException
                                | :? UnauthorizedAccessException as failure -> return Error failure.Message
                            })

                    do! deliver result
                }

            last

        member this.Enqueue(write, deliver) =
            this.EnqueueAsync((fun () -> Task.FromResult(write ())), deliver)
