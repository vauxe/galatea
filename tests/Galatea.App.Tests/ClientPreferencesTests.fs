module Galatea.App.ClientPreferencesTests

open Galatea.App.Fixtures
open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Tui

let private copyText text =
    let local name =
        match name with
        | "DISPLAY"
        | "WAYLAND_DISPLAY"
        | "WSL_DISTRO_NAME"
        | "WSL_INTEROP" -> Environment.GetEnvironmentVariable name |> Option.ofObj
        | _ -> None

    ClientClipboard.copyText local (fun _ _ -> failtest "Expected a local clipboard helper") text CancellationToken.None

let private integration =
    testList
        "integration"
        [
            testCase "fixed key bindings are distinct within each scope and avoid function keys"
            <| fun () ->
                for scope, actions in ClientKeys.actions |> List.groupBy _.scope do
                    let keys = actions |> List.collect _.keys
                    Expect.equal keys.Length (List.distinct keys).Length $"{scope} keys are distinct"

                let isFunctionKey (chord: string) =
                    match chord.Split('+') |> Array.last with
                    | key when key.Length > 1 && key[0] = 'F' ->
                        match Int32.TryParse(key.Substring 1) with
                        | true, number -> number >= 1 && number <= 12
                        | false, _ -> false
                    | _ -> false

                Expect.isFalse
                    (ClientKeys.actions |> List.collect _.keys |> List.exists isFunctionKey)
                    "no binding uses F1 through F12"
            testCase "notification preferences round-trip and default to Desktop for older files"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-client-preferences-" (fun root ->
                    let path = Path.Combine(root, "tui.json")
                    File.WriteAllText(path, "{}")

                    Expect.equal
                        (ClientPreferences.load path |> ok).notifications
                        NotificationMode.Desktop
                        "optional field"

                    for mode in [ NotificationMode.Bell; NotificationMode.Off; NotificationMode.Desktop ] do
                        let expected =
                            { ClientPreferences.defaults with
                                notifications = mode
                            }

                        ClientTestFixture.savePreferences path expected |> ok
                        Expect.equal (ClientPreferences.load path |> ok) expected mode.key

                    File.WriteAllText(path, """{"notifications":"invalid"}""")
                    Expect.isError (ClientPreferences.load path) "reject invalid modes")

            testCase "backdrop_dim defaults to 60, omits the default and validates integer bounds"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-client-preferences-" (fun root ->
                    let path = Path.Combine(root, "tui.json")
                    File.WriteAllText(path, "{}")
                    Expect.equal (ClientPreferences.load path |> ok).backdropDim 60 "old files use the new default"

                    for value in [ 0; 37; 60; 100 ] do
                        let preferences =
                            { ClientPreferences.defaults with
                                backdropDim = value
                            }

                        ClientTestFixture.savePreferences path preferences |> ok
                        Expect.equal (ClientPreferences.load path |> ok) preferences "round trip"
                        use json = JsonDocument.Parse(File.ReadAllText path)

                        Expect.equal
                            (fst (json.RootElement.TryGetProperty "backdrop_dim"))
                            (value <> 60)
                            "omit only the default"

                    for invalid in [ "-1"; "101"; "60.0"; "5e1"; "\"60\""; "null"; "true" ] do
                        File.WriteAllText(path, "{\"backdrop_dim\":" + invalid + "}")
                        Expect.isError (ClientPreferences.load path) ("reject " + invalid)

                    for invalid in [ -1; 101 ] do
                        Expect.isError
                            (ClientTestFixture.savePreferences
                                path
                                { ClientPreferences.defaults with
                                    backdropDim = invalid
                                })
                            "reject out-of-range writes")

            testCase "preferences reads enforce the byte limit and UTF-8"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-client-preferences-" (fun root ->
                    let path = Path.Combine(root, "preferences.json")

                    Expect.equal
                        (ClientPreferences.load path |> ok)
                        ClientPreferences.defaults
                        "a missing file uses defaults"

                    let atLimit = "{}" + String.replicate (65_536 - 2) " "
                    File.WriteAllText(path, atLimit)

                    Expect.equal
                        (ClientPreferences.load path |> ok)
                        ClientPreferences.defaults
                        "valid preferences at the byte limit load"

                    File.WriteAllText(path, atLimit + " ")

                    Expect.equal
                        (ClientPreferences.load path)
                        (Error "Preferences exceed 64 KiB.")
                        "one extra byte is refused"

                    File.WriteAllBytes(path, [| 0xFFuy |])

                    Expect.equal
                        (ClientPreferences.load path)
                        (Error "Preferences must be valid UTF-8.")
                        "malformed UTF-8 fails before JSON decoding"

                    File.WriteAllText(path, "{broken")
                    Expect.isError (ClientPreferences.load path) "invalid preferences visible"

                    let target = Path.Combine(root, "target.json")
                    File.WriteAllText(target, "{}")
                    File.Delete path
                    File.CreateSymbolicLink(path, target) |> ignore

                    for targetExists in [ true; false ] do
                        if not targetExists then
                            File.Delete target

                        Expect.equal
                            (ClientPreferences.load path)
                            (Error "Preferences file cannot be a link.")
                            "links are refused even if the target is missing")
            testCase "missing fields use defaults and removed or malformed fields are rejected"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-client-preferences-" (fun root ->
                    let path = Path.Combine(root, "preferences.json")
                    File.WriteAllText(path, "{}")

                    Expect.equal
                        (ClientPreferences.load path |> ok)
                        ClientPreferences.defaults
                        "empty file uses defaults"

                    for removed in
                        [
                            "status_fields"
                            "mouse_auto_copy"
                            "bindings"
                            "reasoning_collapsed"
                            "appearance"
                            "color_enabled"
                            "simple_symbols"
                        ] do
                        File.WriteAllText(path, "{\"" + removed + "\":null}")

                        match ClientPreferences.load path with
                        | Error reason ->
                            Expect.stringContains reason ("$." + removed + " is not a known field") removed
                        | Ok _ -> failtestf "Removed preference %s was accepted." removed

                    for raw, expected in
                        [
                            """{"extra":0,"backdrop_dim":"60"}""", ClientPreferences.backdropDimError
                            """{"second":0,"first":0,"notifications":"invalid"}""", "$.second is not a known field"
                            """{"theme":"!","notifications":"invalid"}""",
                            "$.notifications must be desktop, bell, or off."
                        ] do
                        File.WriteAllText(path, raw)
                        Expect.equal (ClientPreferences.load path) (Error expected) raw

                    let model = TestJson.text (Path.Combine(root, "character.pmx"))

                    for removed in
                        [
                            "motion"
                            "layout"
                            "toons"
                            "materials"
                            "font"
                            "graphics"
                            "glyphs"
                            "gpu"
                            "render_fps"
                            "output_fps"
                        ] do
                        let value = if removed = "motion" then "\"authored\"" else "null"
                        File.WriteAllText(path, sprintf """{"avatar":{"model":%s,"%s":%s}}""" model removed value)

                        Expect.equal
                            (ClientPreferences.load path)
                            (Error(sprintf "$.avatar.%s is not a known field" removed))
                            ("removed avatar field " + removed))
            testCase "preferences save writes atomically, round-trips avatar options, and enforces safety limits"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-client-preferences-" (fun root ->
                    let nestedDir = Path.Combine(root, "nested")
                    let nested = Path.Combine(nestedDir, "tui.json")

                    let configured: AvatarOptions =
                        {
                            Model = Path.Combine(root, "character.pmx")
                            Display = AvatarDisplay.Kitty
                            Color = StageColor.Color
                        }

                    let prefs: ClientPreferences =
                        { ClientPreferences.defaults with
                            avatar = Some configured
                        }

                    ClientTestFixture.savePreferences nested prefs |> ok
                    Expect.equal (ClientPreferences.load nested |> ok) prefs "saved avatar options round-trip"

                    let fields () =
                        use stored = JsonDocument.Parse(File.ReadAllText nested)

                        stored.RootElement.GetProperty("avatar").EnumerateObject()
                        |> Seq.map _.Name
                        |> Set.ofSeq

                    Expect.equal (fields ()) (set [ "model"; "display" ]) "two persisted fields"

                    let defaults =
                        { configured with
                            Display = AvatarDisplay.Auto
                        }

                    ClientTestFixture.savePreferences
                        nested
                        { ClientPreferences.defaults with
                            avatar = Some defaults
                        }
                    |> ok

                    Expect.equal (fields ()) (set [ "model" ]) "the default display is omitted"

                    Expect.equal
                        (ClientPreferences.load nested |> ok).avatar
                        (Some defaults)
                        "omitted values load defaults"

                    ClientTestFixture.savePreferences nested prefs |> ok

                    let leftovers = Directory.GetFiles(nestedDir, "*.tmp")

                    Expect.isEmpty leftovers "atomic replace leaves no temporary files"

                    let invalid: AvatarOptions =
                        { configured with
                            Model = "relative.pmx"
                        }

                    Expect.isError
                        (ClientTestFixture.savePreferences
                            nested
                            { ClientPreferences.defaults with
                                avatar = Some invalid
                            })
                        "invalid avatar options are rejected before writing"

                    Expect.equal
                        (ClientPreferences.load nested |> ok)
                        prefs
                        "rejected save preserves previous valid file"

                    ClientTestFixture.savePreferences nested ClientPreferences.defaults |> ok

                    Expect.equal
                        (ClientPreferences.load nested |> ok)
                        ClientPreferences.defaults
                        "saving defaults disables avatar cleanly"

                    Expect.isError
                        (ClientTestFixture.savePreferences "relative/tui.json" prefs)
                        "relative target path refused"

                    let dirPath = Path.Combine(root, "as-dir")
                    Directory.CreateDirectory dirPath |> ignore

                    Expect.equal
                        (ClientTestFixture.savePreferences dirPath prefs)
                        (Error "Preferences path is a directory.")
                        "directory target refused"

                    let oversized: AvatarOptions =
                        { configured with
                            Model = Path.Combine(root, String.replicate 70_000 "a" + ".pmx")
                        }

                    Expect.equal
                        (ClientTestFixture.savePreferences
                            nested
                            { ClientPreferences.defaults with
                                avatar = Some oversized
                            })
                        (Error "Preferences exceed 64 KiB.")
                        "oversized preferences refused"

                    let link = Path.Combine(root, "tui-link.json")
                    let target = Path.Combine(root, "real-target.json")
                    File.WriteAllText(target, "{}")
                    File.CreateSymbolicLink(link, target) |> ignore

                    for targetExists in [ true; false ] do
                        if not targetExists then
                            File.Delete target

                        Expect.equal
                            (ClientTestFixture.savePreferences link prefs)
                            (Error "Preferences file cannot be a link.")
                            "saving never follows symbolic links")
            testCase "unknown terminal background uses ANSI 16 semantic colors on the default canvas"
            <| fun () ->
                let palette = TerminalTheme.createForBackground None

                Expect.equal palette.Accent (Indexed 6uy) "accent uses terminal cyan"
                Expect.equal palette.SecondaryAccent (Indexed 5uy) "secondary accent uses terminal magenta"
                Expect.equal palette.Muted (Indexed 8uy) "muted uses terminal gray instead of white"
                Expect.equal palette.Hairline (Indexed 8uy) "hairline uses terminal gray instead of white"
                Expect.equal palette.Attention (Indexed 3uy) "attention uses terminal yellow"
                Expect.equal palette.Error (Indexed 1uy) "errors use terminal red"
                Expect.equal palette.SelectedText (Indexed 6uy) "selected text uses terminal cyan"
                Expect.equal palette.Keyword (Indexed 5uy) "keywords use terminal magenta"
                Expect.equal palette.Literal (Indexed 2uy) "literals use terminal green"
                Expect.equal palette.Comment (Indexed 8uy) "comments use terminal gray"
                Expect.equal palette.Number (Indexed 3uy) "numbers use terminal yellow"
                Expect.equal palette.TypeName (Indexed 6uy) "types use terminal cyan"
                Expect.equal palette.Function (Indexed 4uy) "functions use terminal blue"
                Expect.equal palette.Link (Indexed 6uy) "links use terminal cyan"
                Expect.equal palette.Added (Indexed 2uy) "added lines use terminal green"
                Expect.equal palette.Removed (Indexed 1uy) "removed lines use terminal red"
                Expect.equal palette.Hunk (Indexed 6uy) "diff hunks use terminal cyan"

                for color in
                    [
                        palette.Background
                        palette.Foreground
                        palette.RecessedWell
                        palette.Surface
                        palette.Selection
                        palette.Hover
                        palette.AddedBackground
                        palette.RemovedBackground
                    ] do
                    Expect.equal
                        color
                        Default
                        "unknown background keeps canvas, primary text, and surfaces on native terminal defaults"

                for depth in [ TrueColor; Palette256; Palette16 ] do
                    let selected = TerminalTheme.createForBackground None

                    Expect.equal selected palette (sprintf "semantic colors survive %O output" depth)

                let theme = TerminalTheme.theme palette
                Expect.equal theme.Selected.Foreground (Indexed 6uy) "selection uses accent foreground on native canvas"
                Expect.equal theme.Selected.Background Default "selection keeps native terminal background"

                Expect.isTrue
                    ((theme.Selected.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse))
                    "selection uses cyan reverse video"

                Expect.isTrue
                    ((theme.Attention.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                    "attention retains a non-color cue"
            testCase "reported terminal backgrounds keep native canvas and choose vivid dark or light foregrounds"
            <| fun () ->
                for label, bg in
                    [
                        "dark", (18uy, 20uy, 26uy)
                        "nord-dark", (46uy, 52uy, 64uy)
                        "light", (248uy, 249uy, 250uy)
                    ] do
                    for depth in [ TrueColor; Palette256; Palette16 ] do
                        let palette = TerminalTheme.createForBackground (Some bg)

                        Expect.equal
                            palette.Background
                            Default
                            (sprintf "%s at %O keeps native terminal canvas" label depth)

                        for role in
                            [
                                palette.Foreground
                                palette.Accent
                                palette.SecondaryAccent
                                palette.Muted
                                palette.Attention
                                palette.Error
                                palette.Keyword
                                palette.Literal
                                palette.Function
                                palette.Link
                            ] do
                            Expect.notEqual role Default (sprintf "%s at %O assigns semantic color" label depth)

                        Expect.notEqual
                            palette.Accent
                            palette.Foreground
                            (sprintf "%s at %O distinguishes accent from primary text" label depth)

                        Expect.notEqual
                            palette.Muted
                            palette.Foreground
                            (sprintf "%s at %O distinguishes muted from primary text" label depth)
            // PATH and display variables also affect other tests that launch child processes.
            testSequenced
            <| (testCaseTask "clipboard launcher may leave output pipes with its background owner"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            do!
                                Fixtures.withDirectory "galatea-clipboard-" (fun root ->
                                    task {
                                        let helper = Path.Combine(root, "wl-copy")

                                        File.WriteAllText(
                                            helper,
                                            "#!/bin/sh\nsleep 30 &\necho $! > \"$0.pid\"\ncat > \"$0.text\"\n"
                                        )

                                        File.SetUnixFileMode(
                                            helper,
                                            UnixFileMode.UserRead
                                            ||| UnixFileMode.UserWrite
                                            ||| UnixFileMode.UserExecute
                                        )

                                        let priorPath = Environment.GetEnvironmentVariable "PATH"
                                        let priorWayland = Environment.GetEnvironmentVariable "WAYLAND_DISPLAY"
                                        let priorDisplay = Environment.GetEnvironmentVariable "DISPLAY"
                                        let priorWslDistro = Environment.GetEnvironmentVariable "WSL_DISTRO_NAME"
                                        let priorWslInterop = Environment.GetEnvironmentVariable "WSL_INTEROP"

                                        try
                                            Environment.SetEnvironmentVariable(
                                                "PATH",
                                                root + string Path.PathSeparator + priorPath
                                            )

                                            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "test-only")
                                            Environment.SetEnvironmentVariable("DISPLAY", null)
                                            Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", null)
                                            Environment.SetEnvironmentVariable("WSL_INTEROP", null)
                                            let! copied = (copyText "**中文 🧪**").WaitAsync(TimeSpan.FromSeconds 5.)
                                            Expect.equal copied (Ok ClipboardDelivery.Native) "native helper completed"

                                            Expect.equal
                                                (File.ReadAllText(helper + ".text"))
                                                "**中文 🧪**"
                                                "stdin preserves exact text"

                                            File.WriteAllText(helper, "#!/bin/sh\ncat > /dev/null\nexit 7\n")

                                            let! rejected = copyText "rejected"
                                            Expect.isError rejected "nonzero launcher exit stays a failure"
                                        finally
                                            Environment.SetEnvironmentVariable("PATH", priorPath)
                                            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", priorWayland)
                                            Environment.SetEnvironmentVariable("DISPLAY", priorDisplay)
                                            Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", priorWslDistro)
                                            Environment.SetEnvironmentVariable("WSL_INTEROP", priorWslInterop)

                                            if File.Exists(helper + ".pid") then
                                                use owner =
                                                    Process.GetProcessById(
                                                        Int32.Parse(File.ReadAllText(helper + ".pid"))
                                                    )

                                                if not owner.HasExited then
                                                    owner.Kill()
                                    })
                    })
            testSequenced
            <| (testCaseTask "WSL falls back to PowerShell with UTF-8 stdin"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            do!
                                Fixtures.withDirectory "galatea-clipboard-" (fun root ->
                                    task {
                                        let helper = Path.Combine(root, "powershell.exe")

                                        File.WriteAllText(
                                            helper,
                                            "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$0.args\"\ncat > \"$0.text\"\n"
                                        )

                                        File.SetUnixFileMode(
                                            helper,
                                            UnixFileMode.UserRead
                                            ||| UnixFileMode.UserWrite
                                            ||| UnixFileMode.UserExecute
                                        )

                                        let priorPath = Environment.GetEnvironmentVariable "PATH"
                                        let priorWayland = Environment.GetEnvironmentVariable "WAYLAND_DISPLAY"
                                        let priorDisplay = Environment.GetEnvironmentVariable "DISPLAY"
                                        let priorWslDistro = Environment.GetEnvironmentVariable "WSL_DISTRO_NAME"
                                        let priorWslInterop = Environment.GetEnvironmentVariable "WSL_INTEROP"

                                        try
                                            Environment.SetEnvironmentVariable(
                                                "PATH",
                                                root + string Path.PathSeparator + priorPath
                                            )

                                            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", null)
                                            Environment.SetEnvironmentVariable("DISPLAY", null)
                                            Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", "Ubuntu")
                                            Environment.SetEnvironmentVariable("WSL_INTEROP", "test-only")

                                            let text = "复制行 🧪\r\n第二行\n"
                                            let! copied = copyText text
                                            Expect.equal copied (Ok ClipboardDelivery.Native) "native helper completed"

                                            Expect.equal
                                                (File.ReadAllText(helper + ".text"))
                                                text
                                                "UTF-8 stdin preserves Unicode and line endings"

                                            let arguments = File.ReadAllLines(helper + ".args")

                                            Expect.equal
                                                arguments.Length
                                                4
                                                "PowerShell receives the expected argument count"

                                            Expect.equal arguments[0] "-NoProfile" "PowerShell skips profiles"

                                            Expect.equal
                                                arguments[1]
                                                "-NonInteractive"
                                                "PowerShell runs without prompts"

                                            Expect.equal arguments[2] "-Command" "PowerShell receives a command"

                                            Expect.stringContains
                                                arguments[3]
                                                "Encoding]::UTF8.GetString"
                                                "stdin is decoded as UTF-8"

                                            Expect.stringContains
                                                arguments[3]
                                                "Set-Clipboard"
                                                "Windows clipboard receives the text"

                                            File.WriteAllText(helper, "#!/bin/sh\ncat > /dev/null\nexit 7\n")

                                            match! copyText "rejected" with
                                            | Error message ->
                                                Expect.stringContains
                                                    message
                                                    "exited with code 7"
                                                    "helper failure is visible"
                                            | Ok _ ->
                                                failtest "a failed Windows clipboard helper cannot report success"
                                        finally
                                            Environment.SetEnvironmentVariable("PATH", priorPath)
                                            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", priorWayland)
                                            Environment.SetEnvironmentVariable("DISPLAY", priorDisplay)
                                            Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", priorWslDistro)
                                            Environment.SetEnvironmentVariable("WSL_INTEROP", priorWslInterop)
                                    })
                    })
            testSequenced
            <| (testCaseTask "missing local clipboard executables fall back to OSC 52"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            do!
                                Fixtures.withDirectory "galatea-clipboard-empty-" (fun root ->
                                    task {
                                        let priorPath = Environment.GetEnvironmentVariable "PATH"
                                        let mutable sent = None

                                        let local name =
                                            match name with
                                            | "WAYLAND_DISPLAY" -> Some "wayland-0"
                                            | "DISPLAY" -> Some ":0"
                                            | _ -> None

                                        let terminal text _ =
                                            sent <- Some text
                                            Task.FromResult(Ok())

                                        try
                                            Environment.SetEnvironmentVariable("PATH", root)

                                            let! result =
                                                ClientClipboard.copyText
                                                    local
                                                    terminal
                                                    "fallback"
                                                    CancellationToken.None

                                            Expect.equal
                                                result
                                                (Ok ClipboardDelivery.Terminal)
                                                "missing helpers fall back to terminal copy"

                                            Expect.equal sent (Some "fallback") "terminal receives original text"
                                        finally
                                            Environment.SetEnvironmentVariable("PATH", priorPath)
                                    })
                    })
        ]

let private updateCorruptPreferences =
    testCase "updates replace corrupt preferences and refuse links"
    <| fun () ->
        Fixtures.withDirectorySync "galatea-client-preferences-" (fun root ->
            let path = Path.Combine(root, "tui.json")

            let edit (prefs: ClientPreferences) =
                { prefs with
                    notifications = NotificationMode.Bell
                }

            let expected = edit ClientPreferences.defaults

            for bytes in
                [
                    Text.Encoding.UTF8.GetBytes "{broken"
                    Text.Encoding.UTF8.GetBytes """{"notifications":"invalid"}"""
                    [| 0xffuy |]
                    Array.zeroCreate 65_537
                ] do
                File.WriteAllBytes(path, bytes)
                Expect.isError (ClientPreferences.load path) "startup reports the corrupt file"

                Expect.equal (ClientTestFixture.updatePreferences path edit) (Ok expected) "edit starts from defaults"

                Expect.equal (ClientPreferences.load path) (Ok expected) "saved edit loads cleanly"

            let target = Path.Combine(root, "target.json")
            File.Move(path, target)
            File.CreateSymbolicLink(path, target) |> ignore

            Expect.equal
                (ClientTestFixture.updatePreferences path (fun _ -> failtest "edit received a link"))
                (Error "Preferences file cannot be a link.")
                "refuse the link before applying the edit"

            Expect.isTrue
                (((File.GetAttributes path) &&& FileAttributes.ReparsePoint = FileAttributes.ReparsePoint))
                "link remains in place"

            Expect.equal (ClientPreferences.load target) (Ok expected) "link target is intact")

let private clipboardRoutes =
    testCaseTask "text clipboard selects one delivery route from the client environment"
    <| fun () ->
        task {
            let desktop =
                [
                    "WAYLAND_DISPLAY", "wayland-0"
                    "DISPLAY", ":0"
                    "WSL_DISTRO_NAME", "Ubuntu"
                    "WSL_INTEROP", "socket"
                ]

            let routeWith outcome mac variables =
                let calls = ResizeArray<string>()

                let helper _ _ (name, _) =
                    calls.Add name
                    Task.FromResult(outcome name)

                let terminal _ _ =
                    calls.Add "terminal"
                    Task.FromResult(Ok())

                task {
                    let! result =
                        ClientClipboard.copyTextWith
                            (Map.ofList variables).TryFind
                            mac
                            helper
                            terminal
                            "text"
                            CancellationToken.None

                    return result, List.ofSeq calls
                }

            let route =
                routeWith (fun name -> ClipboardHelperAttempt.Failed(name + " exited with code 7"))

            for marker in [ "SSH_TTY"; "SSH_CONNECTION"; "SSH_CLIENT"; "MOSH_IP" ] do
                for mac in [ false; true ] do
                    let! result = route mac ((marker, "remote") :: desktop)

                    Expect.equal
                        result
                        (Ok ClipboardDelivery.Terminal, [ "terminal" ])
                        "remote machines never launch helpers"

            let! fallback = route false [ "DISPLAY", " "; "SSH_TTY", " " ]
            Expect.equal fallback (Ok ClipboardDelivery.Terminal, [ "terminal" ]) "headless local session uses OSC 52"

            let! missingFallback =
                routeWith (fun name -> ClipboardHelperAttempt.Missing(name + ": not found")) false desktop

            Expect.equal
                missingFallback
                (Ok ClipboardDelivery.Terminal, [ "wl-copy"; "xclip"; "powershell.exe"; "terminal" ])
                "missing local executables fall back to OSC 52"

            let! mixedFailure, mixedCalls =
                routeWith
                    (fun name ->
                        if name = "wl-copy" then
                            ClipboardHelperAttempt.Missing(name + ": not found")
                        else
                            ClipboardHelperAttempt.Failed(name + " exited with code 7"))
                    false
                    [ "WAYLAND_DISPLAY", "wayland-0"; "DISPLAY", ":0" ]

            Expect.equal mixedCalls [ "wl-copy"; "xclip" ] "installed failure stops OSC 52 fallback"
            Expect.isError mixedFailure "installed helper failure reaches the caller"

            for mac, expected in [ true, [ "pbcopy" ]; false, [ "wl-copy"; "xclip"; "powershell.exe" ] ] do
                let! result, calls = route mac (("SSH_CLIENT", "  ") :: desktop)
                Expect.equal calls expected "local attempts retain helper order"
                Expect.isError result "native failures reach the caller"
        }

let private nativeLimits =
    testCaseTask "native text helpers enforce the UTF-8 byte limit and reject NUL"
    <| fun () ->
        task {
            let local _ = None

            let copy =
                ClientClipboard.copyTextWith
                    local
                    true
                    (fun _ _ _ -> Task.FromResult ClipboardHelperAttempt.Copied)
                    (fun _ _ -> failtest "Unexpected OSC 52 fallback")

            let maximum = String('中', 349525) + "x"
            let! accepted = copy maximum CancellationToken.None
            Expect.equal accepted (Ok ClipboardDelivery.Native) "native helper accepts 1 MiB"

            for text in [ maximum + "x"; "part\000part" ] do
                let! refused = copy text CancellationToken.None
                Expect.isError refused "native helper rejects invalid input"
        }

let private cancelledClipboardWaiter =
    testCaseTask "cancelling a queued copy never admits a later copy during the active write"
    <| fun () ->
        task {
            use middleCancellation = new CancellationTokenSource()

            let firstStarted =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let releaseFirst =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let thirdStarted =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let thirdAdmitted =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let deadline = TimeSpan.FromSeconds 5.

            let writer =
                new ClientClipboard.ClipboardWriter(
                    (fun text _ ->
                        task {
                            match text with
                            | "first" ->
                                firstStarted.SetResult()
                                do! releaseFirst.Task
                            | "third" -> thirdStarted.SetResult()
                            | _ -> failtest "The cancelled copy must never start."

                            return Ok ClipboardDelivery.Native
                        }),
                    CancellationToken.None
                )

            let copy text token = writer.Write(text, token)
            let first = copy "first" CancellationToken.None
            do! firstStarted.Task.WaitAsync deadline
            let middle = copy "middle" middleCancellation.Token
            middleCancellation.Cancel()

            let third =
                task {
                    try
                        let! _ = middle.WaitAsync deadline
                        failtest "The middle receipt should be cancelled."
                    with :? OperationCanceledException ->
                        ()

                    let work = copy "third" CancellationToken.None
                    thirdAdmitted.SetResult()
                    return! work
                }

            let mutable closing = Task.CompletedTask

            try
                do! thirdAdmitted.Task.WaitAsync deadline

                try
                    do! thirdStarted.Task.WaitAsync(TimeSpan.FromMilliseconds 100.)
                    failtest "The third copy entered while the first still held the writer."
                with :? TimeoutException ->
                    ()

                closing <- writer.Close()
                Expect.isFalse closing.IsCompleted "close waits for admitted writes"

                do!
                    Galatea.TestSupport.throwsTask<OperationCanceledException>
                        (fun () -> task { let! _ = copy "late" CancellationToken.None in return () })
                        "close refuses new clipboard writes"
            finally
                releaseFirst.SetResult()

            let! firstResult = first.WaitAsync deadline
            let! thirdResult = third.WaitAsync deadline
            do! closing.WaitAsync deadline
            Expect.equal firstResult (Ok ClipboardDelivery.Native) "first copy finishes"
            Expect.equal thirdResult (Ok ClipboardDelivery.Native) "third copy finishes after the first"
        }

let private preferenceWriterRecovers =
    testCaseTask "a failed delivery leaves the next preference save available"
    <| fun () ->
        task {
            let writer = ClientPreferences.Writer()
            let rejected = InvalidOperationException("injected delivery failure")

            let expected =
                { ClientPreferences.defaults with
                    theme = ClientTheme.Dark
                }

            let mutable confirmed = None

            let first =
                writer.Enqueue(
                    (fun () -> Task.FromResult(Ok ClientPreferences.defaults)),
                    (fun _ -> Task.FromException<unit> rejected)
                )

            let second =
                writer.Enqueue(
                    (fun () -> Task.FromResult(Ok expected)),
                    (fun receipt ->
                        confirmed <- Some receipt
                        Task.FromResult())
                )

            try
                do! first
                failtest "The original caller must receive the delivery failure."
            with :? InvalidOperationException as failure ->
                Expect.equal failure rejected "the first receipt preserves the failure"

            do! writer.Close()
            do! second
            Expect.equal confirmed (Some(Ok expected)) "the next write and its delivery both run"
        }

let tests =
    testList
        "client preferences"
        [
            testList
                "unit"
                [
                    clipboardRoutes
                    nativeLimits
                    updateCorruptPreferences
                    cancelledClipboardWaiter
                    preferenceWriterRecovers
                ]
            integration
        ]
