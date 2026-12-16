namespace Galatea.Tui

open System
open System.IO
open System.Text.Json
open Galatea
open Galatea.ResultWorkflow
open Galatea.Engine
open Galatea.Avatar

[<RequireQualifiedAccess>]
type internal AvatarMode =
    | Off
    | Companion
    | Model3D

type internal TuiPreferences =
    {
        theme: ClientTheme
        avatarMode: AvatarMode
        avatarPack: string option
        avatarModelPath: string option
        avatarDisplay: AvatarDisplay option
        shareShellOutput: bool
    }

module internal TuiPreferences =
    let defaults =
        {
            theme = ClientTheme.Auto
            avatarMode = AvatarMode.Off
            avatarPack = None
            avatarModelPath = None
            avatarDisplay = None
            shareShellOutput = false
        }

    let themes home =
        let found, errors = VsCodeTheme.discover (Some(Path.Combine(home, "themes")))
        VsCodeTheme.catalog found, errors

    let displayName =
        function
        | AvatarDisplay.Cell _ -> "cells"
        | AvatarDisplay.Auto -> "auto"
        | AvatarDisplay.Sixel -> "sixel"
        | AvatarDisplay.Kitty -> "kitty"

    let parseDisplay =
        function
        | "cells" -> Ok(AvatarDisplay.Cell CellDisplay.Chars)
        | "auto" -> Ok AvatarDisplay.Auto
        | "kitty" -> Ok AvatarDisplay.Kitty
        | "sixel" -> Ok AvatarDisplay.Sixel
        | _ -> Error "Expected auto, cells, sixel or kitty."

    let modeName =
        function
        | AvatarMode.Off -> "off"
        | AvatarMode.Companion -> "companion"
        | AvatarMode.Model3D -> "3d"

    let private parse json =
        result {
            let! root = StrictJson.parseObject "tui.json" json

            let optional (name: string) =
                match root.TryGetProperty name with
                | false, _ -> Ok None
                | true, value when value.ValueKind = JsonValueKind.Null -> Ok None
                | true, value ->
                    StrictJson.text value
                    |> ofOption $"Expected a string for {name}."
                    |> Result.map Some

            let! theme = optional "theme"
            let! theme = ClientTheme.parse (defaultArg theme "auto")
            let! mode = optional "avatarMode"

            let! mode =
                match defaultArg mode "off" with
                | "off" -> Ok AvatarMode.Off
                | "companion" -> Ok AvatarMode.Companion
                | "3d" -> Ok AvatarMode.Model3D
                | _ -> Error "Expected off, companion or 3d."

            let! display = optional "avatarDisplay"
            let! display = traverseOption parseDisplay display
            let! model = optional "avatarModelPath"
            let! pack = optional "avatarPack"

            let! share =
                match root.TryGetProperty "shareShellOutput" with
                | false, _ -> Ok false
                | true, v when v.ValueKind = JsonValueKind.True || v.ValueKind = JsonValueKind.False ->
                    Ok(v.GetBoolean())
                | _ -> Error "Expected a boolean for shareShellOutput."

            return
                {
                    theme = theme
                    avatarMode = mode
                    avatarModelPath = model
                    avatarPack = pack
                    avatarDisplay = display
                    shareShellOutput = share
                }
        }

    let load (home: string) : Result<TuiPreferences, string> =
        let path = Path.Combine(home, "tui.json")

        if UnixFileStatus.pathStatus path |> Option.isNone then
            Ok defaults
        else
            match BoundedIO.tryReadUtf8File 65536 "TUI preferences" path with
            | Ok text -> parse text
            | Error e -> Error e.Message

    let save (home: string) (prefs: TuiPreferences) : unit =
        let json =
            StrictJson.write (fun w ->
                let optional (key: string) value =
                    Option.iter (fun (s: string) -> w.WriteString(key, s)) value

                w.WriteString("theme", prefs.theme.key)
                w.WriteString("avatarMode", modeName prefs.avatarMode)
                optional "avatarPack" prefs.avatarPack
                optional "avatarModelPath" prefs.avatarModelPath
                optional "avatarDisplay" (Option.map displayName prefs.avatarDisplay)
                w.WriteBoolean("shareShellOutput", prefs.shareShellOutput))

        Config.ensurePrivateDir home
        SafeFs.replaceFile (Path.Combine(home, "tui.json")) (Utf8.encode json)

    let model3D prefs =
        {
            Model = defaultArg prefs.avatarModelPath ""
            Color = StageColor.Color
            Display = defaultArg prefs.avatarDisplay AvatarDisplay.Auto
        }
        |> AvatarOptions.tryValidate

    let companion home model prefs ct =
        match prefs.avatarPack with
        | Some path when Path.IsPathFullyQualified path -> CompanionPack.load ct path
        | id ->
            let packs, errors = CompanionCatalog.discover ct (Path.Combine(home, "companions"))

            let mode =
                id
                |> Option.map CompanionMode.Character
                |> Option.defaultValue CompanionMode.Auto

            CompanionCatalog.resolve mode (Some model) None None packs
            |> ofOption (
                List.tryHead errors
                |> Option.defaultValue "No companion pack found in companions/."
            )
