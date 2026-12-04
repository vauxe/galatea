namespace Galatea.Tui

open System
open System.IO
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

    let private gate = obj ()

    type File =
        {
            companion: JsonElement option
            avatar: JsonElement option
            theme: string option
            notifications: string option
            backdrop_dim: int option
        }

    let private preferencesFile: JsonCodec.Codec<File> =
        JsonCodec.record (fun companion avatar theme notifications backdrop_dim ->
            {
                companion = companion
                avatar = avatar
                theme = theme
                notifications = notifications
                backdrop_dim = backdrop_dim
            })
        |> JsonCodec.opt "companion" JsonCodec.rawJson _.companion
        |> JsonCodec.opt "avatar" JsonCodec.rawJson _.avatar
        |> JsonCodec.opt "theme" JsonCodec.string _.theme
        |> JsonCodec.opt "notifications" JsonCodec.string _.notifications
        |> JsonCodec.opt "backdrop_dim" JsonCodec.int _.backdrop_dim
        |> JsonCodec.objectCodec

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
                | Some element ->
                    CompanionOptions.tryParse element
                    |> Result.mapError (fun reason -> "$.companion: " + reason)

            let! mode =
                file.notifications
                |> Option.defaultValue defaults.notifications.key
                |> NotificationMode.parse

            let! theme =
                file.theme |> Option.defaultValue defaults.theme.key |> ClientTheme.parse

            let dim = defaultArg file.backdrop_dim defaults.backdropDim
            do! check (validBackdropDim dim) backdropDimError

            return
                {
                    companion = companion
                    avatar = avatar
                    theme = theme
                    notifications = mode
                    backdropDim = dim
                }
        }

    let private parse text =
        StrictJson.withParsedObject "Preferences" text (fun root ->
            result {
                match root.TryGetProperty "backdrop_dim" with
                | true, value when value.ValueKind <> JsonValueKind.Number || not (fst (value.TryGetInt32())) ->
                    do! Error backdropDimError
                | _ -> ()

                let! file = JsonCodec.decode preferencesFile root |> Result.mapError string
                // Older files use null for the default companion. Other optional fields require omission.
                let file =
                    { file with
                        companion =
                            file.companion
                            |> Option.filter (fun value -> value.ValueKind <> JsonValueKind.Null)
                    }

                do!
                    check
                        (file.avatar
                         |> Option.forall (fun value -> value.ValueKind <> JsonValueKind.Null))
                        "$.avatar cannot be null"

                return! fromFile file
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

    let save path (preferences: ClientPreferences) =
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

            let serialized =
                let file: File =
                    {
                        companion =
                            if companion = defaults.companion then
                                None
                            else
                                Some(CompanionOptions.toJson companion)
                        avatar = validatedAvatar |> Option.map (Some >> AvatarOptions.toJson)
                        theme =
                            if preferences.theme = ClientTheme.Auto then
                                None
                            else
                                Some preferences.theme.key
                        notifications =
                            if preferences.notifications = defaults.notifications then
                                None
                            else
                                Some preferences.notifications.key
                        backdrop_dim =
                            if preferences.backdropDim = defaults.backdropDim then
                                None
                            else
                                Some preferences.backdropDim
                    }

                JsonCodec.writeString JsonCodec.indented (fun w -> JsonCodec.encode preferencesFile w file)
                + "\n"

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

    let private lockPreferences path =
        let elapsed = Diagnostics.Stopwatch.StartNew()

        let rec acquire () =
            result {
                let! _ = checkWritableTarget path

                try
                    return
                        new FileStream(
                            path,
                            FileStreamOptions(
                                Mode = FileMode.OpenOrCreate,
                                Access = FileAccess.ReadWrite,
                                Share = FileShare.None,
                                UnixCreateMode = Nullable(UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                            )
                        )
                with :? IOException as failure ->
                    // FileShare.None reports EAGAIN on contention (or a sharing violation).
                    match failure.HResult &&& 0xffff with
                    | (11 | 35 | 32) when elapsed.Elapsed < TimeSpan.FromSeconds 2. ->
                        Threading.Thread.Sleep 20
                        return! acquire ()
                    | _ -> return! Error failure.Message
            }

        acquire ()

    let update path edit =
        result {
            do! requireAbsolute path

            try
                let parent = Path.GetDirectoryName path |> nonNull

                Directory.CreateDirectory(
                    parent,
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )
                |> ignore

                use! _held = lockPreferences (path + ".lock")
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
            with
            | :? IOException
            | :? ArgumentException
            | :? NotSupportedException
            | :? UnauthorizedAccessException as failure -> return! Error failure.Message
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

    /// Only the UI loop submits writes. Queue their replies in the same order as their disk updates.
    type internal Writer() =
        let mutable last = Task.CompletedTask

        member _.Enqueue
            (write: unit -> Result<ClientPreferences, string>, deliver: Result<ClientPreferences, string> -> Task<unit>)
            =
            let previous = last

            last <-
                task {
                    do! previous

                    let! result =
                        Task.Run(fun () ->
                            try
                                write ()
                            with
                            | :? ArgumentException
                            | :? IOException
                            | :? InvalidDataException
                            | :? UnauthorizedAccessException as failure -> Error failure.Message)

                    do! deliver result
                }

            last
