namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open Galatea.Avatar
open System.Threading

[<RequireQualifiedAccess>]
type KeyActionId =
    | ApplicationNextRegion
    | ApplicationPreviousRegion
    | ApplicationActions
    | ApplicationNew
    | ApplicationSessions
    | ApplicationSearch
    | ApplicationModel
    | ApplicationCopy
    | ApplicationSettings
    | ApplicationHelp
    | ApplicationQuit
    | ComposerSend
    | ComposerNewline
    | ComposerInterrupt
    | ComposerExit
    | ComposerStartLine
    | ComposerEndLine
    | ComposerDeleteBefore
    | ComposerDeleteAfter
    | ComposerDeleteWord
    | ComposerUndo
    | PanelAccept
    | PanelDismiss
    | PanelNextControl
    | PanelPreviousControl
    | ConversationSelect
    | ConversationClearSelection

    member this.key =
        match this with
        | KeyActionId.ApplicationNextRegion -> "application.next-region"
        | KeyActionId.ApplicationPreviousRegion -> "application.previous-region"
        | KeyActionId.ApplicationActions -> "application.actions"
        | KeyActionId.ApplicationNew -> "application.new"
        | KeyActionId.ApplicationSessions -> "application.sessions"
        | KeyActionId.ApplicationSearch -> "application.search"
        | KeyActionId.ApplicationModel -> "application.model"
        | KeyActionId.ApplicationCopy -> "application.copy"
        | KeyActionId.ApplicationSettings -> "application.settings"
        | KeyActionId.ApplicationHelp -> "application.help"
        | KeyActionId.ApplicationQuit -> "application.quit"
        | KeyActionId.ComposerSend -> "composer.send"
        | KeyActionId.ComposerNewline -> "composer.newline"
        | KeyActionId.ComposerInterrupt -> "composer.interrupt"
        | KeyActionId.ComposerExit -> "composer.exit"
        | KeyActionId.ComposerStartLine -> "composer.start-line"
        | KeyActionId.ComposerEndLine -> "composer.end-line"
        | KeyActionId.ComposerDeleteBefore -> "composer.delete-before"
        | KeyActionId.ComposerDeleteAfter -> "composer.delete-after"
        | KeyActionId.ComposerDeleteWord -> "composer.delete-word"
        | KeyActionId.ComposerUndo -> "composer.undo"
        | KeyActionId.PanelAccept -> "panel.accept"
        | KeyActionId.PanelDismiss -> "panel.dismiss"
        | KeyActionId.PanelNextControl -> "panel.next-control"
        | KeyActionId.PanelPreviousControl -> "panel.previous-control"
        | KeyActionId.ConversationSelect -> "conversation.select"
        | KeyActionId.ConversationClearSelection -> "conversation.clear-selection"

[<RequireQualifiedAccess>]
type KeyScope =
    | Application
    | Composer
    | Panel
    | Conversation

[<RequireQualifiedAccess>]
type StatusFieldKind =
    | Model
    | Reasoning
    | Context
    | Tokens
    | Budget

    member this.key =
        match this with
        | StatusFieldKind.Model -> "model"
        | StatusFieldKind.Reasoning -> "reasoning"
        | StatusFieldKind.Context -> "context"
        | StatusFieldKind.Tokens -> "tokens"
        | StatusFieldKind.Budget -> "budget"


type ClientKeyAction =
    { id: KeyActionId
      scope: KeyScope
      label: string
      defaultKeys: string list }

type ClientAppearance =
    | Auto
    | HighContrastDark
    | HighContrastLight

type ClientPreferences =
    { statusFields: StatusFieldKind list
      mouseAutoCopy: bool
      avatar: AvatarOptions option
      appearance: ClientAppearance
      colorEnabled: bool
      simpleSymbols: bool
      bindings: Map<KeyActionId, string list> }

/// Local presentation preferences. Callers choose the exact path; this module
/// neither looks up application data nor changes backend configuration.
module ClientPreferences =
    [<RequireQualifiedAccess>]
    type private KeyContext =
        | Composer
        | PanelEditor
        | PanelControl
        | Panel
        | Conversation

    let statusOptions =
        [ StatusFieldKind.Model
          StatusFieldKind.Reasoning
          StatusFieldKind.Context
          StatusFieldKind.Tokens
          StatusFieldKind.Budget ]

    let actions =
        [ { id = KeyActionId.ApplicationNextRegion
            scope = KeyScope.Application
            label = "Next region"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationPreviousRegion
            scope = KeyScope.Application
            label = "Previous region"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationActions
            scope = KeyScope.Application
            label = "Actions for focused item"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationNew
            scope = KeyScope.Application
            label = "New conversation"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationSessions
            scope = KeyScope.Application
            label = "Sessions"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationSearch
            scope = KeyScope.Application
            label = "Search conversation"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationModel
            scope = KeyScope.Application
            label = "Choose model"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationCopy
            scope = KeyScope.Application
            label = "Copy latest reply"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationSettings
            scope = KeyScope.Application
            label = "Settings"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationHelp
            scope = KeyScope.Application
            label = "Help"
            defaultKeys = [] }
          { id = KeyActionId.ApplicationQuit
            scope = KeyScope.Application
            label = "Quit client"
            defaultKeys = [] }
          { id = KeyActionId.ComposerSend
            scope = KeyScope.Composer
            label = "Send or execute"
            defaultKeys = [ "Enter" ] }
          { id = KeyActionId.ComposerNewline
            scope = KeyScope.Composer
            label = "Insert newline"
            defaultKeys = [ "Alt+Enter" ] }
          { id = KeyActionId.ComposerInterrupt
            scope = KeyScope.Composer
            label = "Interrupt, clear input, or quit"
            defaultKeys = [ "Ctrl+C" ] }
          { id = KeyActionId.ComposerExit
            scope = KeyScope.Composer
            label = "Exit or delete forward"
            defaultKeys = [ "Ctrl+D" ] }
          { id = KeyActionId.ComposerStartLine
            scope = KeyScope.Composer
            label = "Start of line"
            defaultKeys = [ "Ctrl+A" ] }
          { id = KeyActionId.ComposerEndLine
            scope = KeyScope.Composer
            label = "End of line"
            defaultKeys = [ "Ctrl+E" ] }
          { id = KeyActionId.ComposerDeleteBefore
            scope = KeyScope.Composer
            label = "Delete before cursor"
            defaultKeys = [ "Ctrl+U" ] }
          { id = KeyActionId.ComposerDeleteAfter
            scope = KeyScope.Composer
            label = "Delete after cursor"
            defaultKeys = [ "Ctrl+K" ] }
          { id = KeyActionId.ComposerDeleteWord
            scope = KeyScope.Composer
            label = "Delete previous word"
            defaultKeys = [ "Ctrl+W" ] }
          { id = KeyActionId.ComposerUndo
            scope = KeyScope.Composer
            label = "Undo editor change"
            defaultKeys = [ "Ctrl+_" ] }
          { id = KeyActionId.PanelAccept
            scope = KeyScope.Panel
            label = "Apply focused action"
            defaultKeys = [ "Enter" ] }
          { id = KeyActionId.PanelDismiss
            scope = KeyScope.Panel
            label = "Dismiss panel"
            defaultKeys = [ "Esc" ] }
          { id = KeyActionId.PanelNextControl
            scope = KeyScope.Panel
            label = "Next control"
            defaultKeys = [ "Tab" ] }
          { id = KeyActionId.PanelPreviousControl
            scope = KeyScope.Panel
            label = "Previous control"
            defaultKeys = [ "Shift+Tab" ] }
          { id = KeyActionId.ConversationSelect
            scope = KeyScope.Conversation
            label = "Start or finish selection"
            defaultKeys = [ "Space" ] }
          { id = KeyActionId.ConversationClearSelection
            scope = KeyScope.Conversation
            label = "Clear selection"
            defaultKeys = [ "Esc" ] } ]

    let defaults =
        { statusFields = [ StatusFieldKind.Model; StatusFieldKind.Reasoning; StatusFieldKind.Context ]
          mouseAutoCopy = true
          avatar = None
          appearance = Auto
          colorEnabled = true
          simpleSymbols = false
          bindings = actions |> List.map (fun action -> action.id, action.defaultKeys) |> Map.ofList }

    let private appearanceName =
        function
        | Auto -> "auto"
        | HighContrastDark -> "high_contrast_dark"
        | HighContrastLight -> "high_contrast_light"

    let private parseAppearance (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String then
            invalidOp "Appearance must be text."

        match value.GetString() with
        | "auto" -> Auto
        | "high_contrast_dark" -> HighContrastDark
        | "high_contrast_light" -> HighContrastLight
        | _ -> invalidOp "Unknown appearance."

    let bindingsFor preferences action =
        preferences.bindings |> Map.tryFind action |> Option.defaultValue []

    let private canonicalChord (value: string) =
        if String.IsNullOrWhiteSpace value || value.Length > 64 then
            invalidOp "A key binding must contain 1 to 64 characters."

        let physical = TerminalInput.mapChord value

        let sections = physical.Split('+') |> Array.toList
        let key = List.last sections
        let modifiers = sections |> List.take (sections.Length - 1)
        let allowedModifiers = [ "Ctrl"; "Alt"; "Shift" ]

        if
            modifiers
            |> List.exists (fun modifier -> not (List.contains modifier allowedModifiers))
        then
            invalidOp "Unknown key modifier."

        if modifiers.Length <> (modifiers |> List.distinct |> List.length) then
            invalidOp "A key modifier is repeated."

        let named =
            [ "Enter"
              "Backspace"
              "Esc"
              "Tab"
              "Space"
              "Up"
              "Down"
              "Left"
              "Right"
              "Home"
              "End"
              "PageUp"
              "PageDown" ]

        let functionKey =
            key.StartsWith("F", StringComparison.Ordinal)
            && (match Int32.TryParse(key.Substring(1)) with
                | true, number -> number >= 1 && number <= 12
                | _ -> false)

        if
            not (
                List.contains key named
                || functionKey
                || key.Length = 1 && (Char.IsAsciiLetterOrDigit key[0] || key[0] = '_')
            )
        then
            invalidOp "Unknown key name."

        let ordered =
            allowedModifiers
            |> List.filter (fun modifier -> List.contains modifier modifiers)

        String.concat "+" (ordered @ [ key.ToUpperInvariant() ])

    /// Whether an effective physical key is claimed by any preference action.
    /// Use this before installing optional local shortcuts such as history.
    let usesChord preferences chord =
        let physical = canonicalChord chord

        preferences.bindings
        |> Map.exists (fun _ keys -> keys |> List.exists (fun key -> canonicalChord key = physical))

    let validate preferences =
        try
            preferences.avatar |> Option.iter (AvatarOptions.validate >> ignore)

            if
                preferences.statusFields.Length
                <> (preferences.statusFields |> List.distinct |> List.length)
            then
                invalidOp "Status fields must not repeat."

            let actionMap = actions |> List.map (fun action -> action.id, action) |> Map.ofList
            let occupied = Dictionary<KeyContext * string, KeyActionId>()

            // Root handlers see keys from every focused region. Composer
            // editing is also installed in panel editors, and panel dismiss
            // bubbles from controls to the panel container.
            let allContexts =
                [ KeyContext.Composer
                  KeyContext.PanelEditor
                  KeyContext.PanelControl
                  KeyContext.Panel
                  KeyContext.Conversation ]

            let contexts action =
                if
                    action.scope = KeyScope.Application
                    || List.contains
                        action.id
                        [ KeyActionId.ComposerInterrupt
                          KeyActionId.PanelNextControl
                          KeyActionId.PanelPreviousControl ]
                then
                    allContexts
                else
                    match action.id with
                    | KeyActionId.ComposerSend -> [ KeyContext.Composer ]
                    | KeyActionId.PanelAccept -> [ KeyContext.PanelEditor; KeyContext.PanelControl ]
                    | KeyActionId.PanelDismiss ->
                        [ KeyContext.Composer
                          KeyContext.PanelEditor
                          KeyContext.PanelControl
                          KeyContext.Panel ]
                    | _ ->
                        match action.scope with
                        | KeyScope.Composer -> [ KeyContext.Composer; KeyContext.PanelEditor ]
                        | KeyScope.Conversation -> [ KeyContext.Conversation ]
                        | KeyScope.Panel -> [ KeyContext.Panel ]
                        | KeyScope.Application -> allContexts

            for KeyValue(actionId, keys) in preferences.bindings do
                let action =
                    actionMap
                    |> Map.tryFind actionId
                    |> Option.defaultWith (fun () -> invalidOp "Unknown key action.")

                if keys.Length > 8 then
                    invalidOp "An action may have at most eight shortcuts."

                let normalized = keys |> List.map canonicalChord

                if normalized.Length <> (normalized |> List.distinct |> List.length) then
                    invalidOp "An action repeats the same shortcut."

                for chord in normalized do
                    for scope in contexts action do
                        let key = scope, chord

                        match occupied.TryGetValue key with
                        | true, prior when prior <> actionId ->
                            invalidOp ("Shortcut " + chord + " conflicts with " + prior.key + ".")
                        | _ -> occupied[key] <- actionId

            for essential in [ KeyActionId.ComposerSend; KeyActionId.ComposerInterrupt ] do
                if bindingsFor preferences essential |> List.isEmpty then
                    invalidOp (essential.key + " needs a shortcut.")

            Ok preferences
        with failure ->
            Error failure.Message

    let private requireAbsolute path =
        if String.IsNullOrWhiteSpace path || not (Path.IsPathFullyQualified path) then
            invalidOp "Preferences path must be absolute."

    let load path =
        try
            requireAbsolute path

            if not (File.Exists path) then
                Ok defaults
            else
                if (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then
                    invalidOp "Preferences file cannot be a link."

                use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

                if input.Length > 65_536L then
                    invalidOp "Preferences exceed 64 KiB."

                let bytes = Array.zeroCreate<byte> (int input.Length)
                input.ReadExactly bytes

                if input.Length <> bytes.LongLength then
                    invalidOp "Preferences changed while reading."

                use document = JsonDocument.Parse bytes
                let root = document.RootElement

                if root.ValueKind <> JsonValueKind.Object then
                    invalidOp "Preferences must be a JSON object."

                let seen = HashSet<string>(StringComparer.Ordinal)

                for field in root.EnumerateObject() do
                    if not (seen.Add field.Name) then
                        invalidOp ("Duplicate preference: " + field.Name)

                    if
                        not (
                            List.contains
                                field.Name
                                [ "status_fields"
                                  "reasoning_collapsed"
                                  "mouse_auto_copy"
                                  "avatar"
                                  "appearance"
                                  "color_enabled"
                                  "simple_symbols"
                                  "bindings" ]
                        )
                    then
                        invalidOp ("Unknown preference: " + field.Name)

                let field name =
                    match root.TryGetProperty(name: string) with
                    | true, value -> Some value
                    | _ -> None

                let strings (value: JsonElement) =
                    if value.ValueKind <> JsonValueKind.Array then
                        invalidOp "Key and status lists must be arrays."

                    value.EnumerateArray()
                    |> Seq.map (fun item ->
                        if item.ValueKind <> JsonValueKind.String then
                            invalidOp "Key and status entries must be text."

                        item.GetString()
                        |> Option.ofObj
                        |> Option.defaultWith (fun () -> invalidOp "Text cannot be null."))
                    |> Seq.toList

                let bindings =
                    match field "bindings" with
                    | None -> defaults.bindings
                    | Some value ->
                        if value.ValueKind <> JsonValueKind.Object then
                            invalidOp "Bindings must be an object."

                        let seenActions = HashSet<string>(StringComparer.Ordinal)

                        value.EnumerateObject()
                        |> Seq.fold
                            (fun state entry ->
                                if not (seenActions.Add entry.Name) then
                                    invalidOp ("Duplicate key action: " + entry.Name)

                                let action =
                                    actions
                                    |> List.tryFind (fun action -> action.id.key = entry.Name)
                                    |> Option.defaultWith (fun () -> invalidOp "Unknown key action.")

                                state |> Map.add action.id (strings entry.Value))
                            defaults.bindings

                { statusFields =
                    field "status_fields"
                    |> Option.map (
                        strings
                        >> List.map (fun name ->
                            statusOptions
                            |> List.tryFind (fun field -> field.key = name)
                            |> Option.defaultWith (fun () -> invalidOp "Unknown status field."))
                    )
                    |> Option.defaultValue defaults.statusFields
                  mouseAutoCopy =
                    field "mouse_auto_copy"
                    |> Option.map _.GetBoolean()
                    |> Option.defaultValue defaults.mouseAutoCopy
                  avatar = field "avatar" |> Option.bind AvatarOptions.parse
                  appearance =
                    field "appearance"
                    |> Option.map parseAppearance
                    |> Option.defaultValue defaults.appearance
                  colorEnabled =
                    field "color_enabled"
                    |> Option.map _.GetBoolean()
                    |> Option.defaultValue defaults.colorEnabled
                  simpleSymbols =
                    field "simple_symbols"
                    |> Option.map _.GetBoolean()
                    |> Option.defaultValue defaults.simpleSymbols
                  bindings = bindings }
                |> validate
        with failure ->
            Error failure.Message

    let save path preferences =
        try
            requireAbsolute path
            validate preferences |> Result.defaultWith invalidOp |> ignore

            let parent =
                Path.GetDirectoryName path
                |> Option.ofObj
                |> Option.filter Directory.Exists
                |> Option.defaultWith (fun () -> invalidOp "Preferences directory does not exist.")

            if
                File.Exists path
                && (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint
            then
                invalidOp "Preferences file cannot be a link."

            let bindingValues = Dictionary<string, string array>()

            for KeyValue(action, keys) in preferences.bindings do
                bindingValues[action.key] <- List.toArray keys

            let bytes =
                JsonSerializer.SerializeToUtf8Bytes
                    {| status_fields = preferences.statusFields |> List.map _.key
                       mouse_auto_copy = preferences.mouseAutoCopy
                       avatar = AvatarOptions.toJson preferences.avatar
                       appearance = appearanceName preferences.appearance
                       color_enabled = preferences.colorEnabled
                       simple_symbols = preferences.simpleSymbols
                       bindings = bindingValues |}

            if bytes.Length > 65_536 then
                invalidOp "Preferences exceed 64 KiB."

            let temporary =
                Path.Combine(parent, ".preferences-" + Guid.NewGuid().ToString("N") + ".tmp")

            try
                do
                    use output =
                        new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                    output.Write bytes
                    output.Flush(true)

                if not (OperatingSystem.IsWindows()) then
                    let mode =
                        if File.Exists path then
                            File.GetUnixFileMode path
                        else
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite

                    File.SetUnixFileMode(temporary, mode)

                File.Move(temporary, path, true)
                Ok()
            finally
                if File.Exists temporary then
                    File.Delete temporary
        with failure ->
            Error failure.Message

    /// Native clipboard helpers use stdin; copied text never enters a shell
    /// command. A failed helper is an explicit failure, not a reported copy.
    let copyText (text: string) =
        try
            if text.Contains('\000') then
                invalidOp "Text containing NUL cannot be copied reliably."

            if Encoding.UTF8.GetByteCount text > 1_048_576 then
                invalidOp "Copy text exceeds 1 MiB."

            let powerShellArguments =
                [ "-NoProfile"
                  "-NonInteractive"
                  "-Command"
                  "$ErrorActionPreference = 'Stop'; try { $stdinStream = [Console]::OpenStandardInput(); $memory = New-Object System.IO.MemoryStream; $stdinStream.CopyTo($memory); $value = [System.Text.Encoding]::UTF8.GetString($memory.ToArray()); Set-Clipboard -Value $value; exit 0 } catch { [Console]::Error.WriteLine($_.ToString()); exit 1 }" ]

            let isWsl =
                [ "WSL_DISTRO_NAME"; "WSL_INTEROP" ]
                |> List.exists (fun variable ->
                    not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable variable)))

            let candidates =
                if OperatingSystem.IsWindows() then
                    [ "powershell.exe", powerShellArguments ]
                elif OperatingSystem.IsMacOS() then
                    [ "pbcopy", [] ]
                else
                    [ if not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable "WAYLAND_DISPLAY")) then
                          "wl-copy", []
                      if not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable "DISPLAY")) then
                          "xclip", [ "-selection"; "clipboard"; "-i" ]
                      if isWsl then
                          "powershell.exe", powerShellArguments ]

            if candidates.IsEmpty then
                invalidOp "No graphical clipboard session is available."

            let failures = ResizeArray<string>()
            let mutable copied = false

            for executable, arguments in candidates do
                if not copied then
                    let mutable launched: Process option = None

                    try
                        let info = ProcessStartInfo(executable, UseShellExecute = false)
                        info.RedirectStandardInput <- true
                        info.RedirectStandardOutput <- true
                        info.RedirectStandardError <- true
                        info.CreateNoWindow <- true

                        info.StandardInputEncoding <- UTF8Encoding(false)

                        for argument in arguments do
                            info.ArgumentList.Add argument

                        use helper = new Process(StartInfo = info)

                        if not (helper.Start()) then
                            invalidOp "Could not start clipboard helper."

                        launched <- Some helper
                        use drainCancellation = new CancellationTokenSource()

                        let drain (stream: Stream) =
                            stream.CopyToAsync(Stream.Null, drainCancellation.Token) |> ignore

                        drain helper.StandardOutput.BaseStream
                        drain helper.StandardError.BaseStream

                        let transfer =
                            task {
                                do! helper.StandardInput.WriteAsync text
                                helper.StandardInput.Close()
                                do! helper.WaitForExitAsync()
                            }

                        try
                            if not (transfer.Wait 5000) then
                                helper.Kill(true)
                                invalidOp "Clipboard helper timed out."

                            // wl-copy and xclip may leave a background clipboard owner
                            // holding these pipes. The launcher exit reports success;
                            // discarded output need not reach EOF.
                            if helper.ExitCode = 0 then
                                copied <- true
                            else
                                failures.Add(executable + " exited with code " + helper.ExitCode.ToString())
                        finally
                            drainCancellation.Cancel()
                    with failure ->
                        launched
                        |> Option.iter (fun helper ->
                            try
                                if not helper.HasExited then
                                    helper.Kill(true)
                            with _ ->
                                ())

                        failures.Add(executable + ": " + failure.Message)

            if copied then
                Ok()
            else
                Error("System clipboard is unavailable: " + String.concat "; " failures)
        with failure ->
            Error failure.Message
