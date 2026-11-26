module Galatea.App.ClientPreferencesTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Tui

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-client-preferences-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private copyText text =
    ClientClipboard.copyText text CancellationToken.None

let tests =
    testList
        "client preferences/integration"
        [ testCase "fixed key bindings are distinct within each scope and avoid function keys"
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
              temporary (fun root ->
                  let path = Path.Combine(root, "tui.json")
                  File.WriteAllText(path, "{}")

                  Expect.equal
                      (ClientPreferences.load path |> ok).notifications
                      NotificationMode.Desktop
                      "optional field"

                  for mode in [ NotificationMode.Bell; NotificationMode.Off; NotificationMode.Desktop ] do
                      let expected =
                          { ClientPreferences.defaults with
                              notifications = mode }

                      ClientPreferences.save path expected |> ok
                      Expect.equal (ClientPreferences.load path |> ok) expected mode.key

                  File.WriteAllText(path, """{"notifications":"invalid"}""")
                  Expect.isError (ClientPreferences.load path) "reject invalid modes")

          testCase "preferences reads enforce the byte limit and UTF-8"
          <| fun () ->
              temporary (fun root ->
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
              temporary (fun root ->
                  let path = Path.Combine(root, "preferences.json")
                  File.WriteAllText(path, "{}")

                  Expect.equal
                      (ClientPreferences.load path |> ok)
                      ClientPreferences.defaults
                      "empty file uses defaults"

                  for removed in
                      [ "status_fields"
                        "mouse_auto_copy"
                        "bindings"
                        "reasoning_collapsed"
                        "appearance"
                        "color_enabled"
                        "simple_symbols" ] do
                      File.WriteAllText(path, "{\"" + removed + "\":null}")

                      match ClientPreferences.load path with
                      | Error reason -> Expect.stringContains reason ("$." + removed + " is not a known field") removed
                      | Ok _ -> failtestf "Removed preference %s was accepted." removed

                  let model = JsonSerializer.Serialize(Path.Combine(root, "character.pmx"))

                  for removed in
                      [ "motion"
                        "layout"
                        "toons"
                        "materials"
                        "font"
                        "graphics"
                        "glyphs"
                        "gpu"
                        "render_fps"
                        "output_fps" ] do
                      let value = if removed = "motion" then "\"authored\"" else "null"
                      File.WriteAllText(path, sprintf """{"avatar":{"model":%s,"%s":%s}}""" model removed value)

                      Expect.equal
                          (ClientPreferences.load path)
                          (Error(sprintf "$.avatar.%s is not a known field" removed))
                          ("removed avatar field " + removed))
          testCase "preferences save writes atomically, round-trips avatar options, and enforces safety limits"
          <| fun () ->
              temporary (fun root ->
                  let nestedDir = Path.Combine(root, "nested")
                  let nested = Path.Combine(nestedDir, "tui.json")

                  let configured: AvatarOptions =
                      { Model = Path.Combine(root, "character.pmx")
                        Display = AvatarDisplay.Kitty }

                  let prefs: ClientPreferences =
                      { ClientPreferences.defaults with
                          avatar = Some configured }

                  ClientPreferences.save nested prefs |> ok
                  Expect.equal (ClientPreferences.load nested |> ok) prefs "saved avatar options round-trip"

                  let fields () =
                      use stored = JsonDocument.Parse(File.ReadAllText nested)

                      stored.RootElement.GetProperty("avatar").EnumerateObject()
                      |> Seq.map _.Name
                      |> Set.ofSeq

                  Expect.equal (fields ()) (set [ "model"; "display" ]) "two persisted fields"

                  let defaults =
                      { configured with
                          Display = AvatarDisplay.Auto }

                  ClientPreferences.save
                      nested
                      { ClientPreferences.defaults with
                          avatar = Some defaults }
                  |> ok

                  Expect.equal (fields ()) (set [ "model" ]) "the default display is omitted"

                  Expect.equal
                      (ClientPreferences.load nested |> ok).avatar
                      (Some defaults)
                      "omitted values load defaults"

                  ClientPreferences.save nested prefs |> ok

                  let leftovers = Directory.GetFiles(nestedDir, "*.tmp")

                  Expect.isEmpty leftovers "atomic replace leaves no temporary files"

                  let invalid: AvatarOptions =
                      { configured with
                          Model = "relative.pmx" }

                  Expect.isError
                      (ClientPreferences.save
                          nested
                          { ClientPreferences.defaults with
                              avatar = Some invalid })
                      "invalid avatar options are rejected before writing"

                  Expect.equal
                      (ClientPreferences.load nested |> ok)
                      prefs
                      "rejected save preserves previous valid file"

                  ClientPreferences.save nested ClientPreferences.defaults |> ok

                  Expect.equal
                      (ClientPreferences.load nested |> ok)
                      ClientPreferences.defaults
                      "saving defaults disables avatar cleanly"

                  Expect.isError (ClientPreferences.save "relative/tui.json" prefs) "relative target path refused"

                  let dirPath = Path.Combine(root, "as-dir")
                  Directory.CreateDirectory dirPath |> ignore

                  Expect.equal
                      (ClientPreferences.save dirPath prefs)
                      (Error "Preferences path is a directory.")
                      "directory target refused"

                  let oversized: AvatarOptions =
                      { configured with
                          Model = Path.Combine(root, String.replicate 70_000 "a" + ".pmx") }

                  Expect.equal
                      (ClientPreferences.save
                          nested
                          { ClientPreferences.defaults with
                              avatar = Some oversized })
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
                          (ClientPreferences.save link prefs)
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
                  [ palette.Background
                    palette.Foreground
                    palette.RecessedWell
                    palette.Surface
                    palette.FloatingSurface
                    palette.Selection
                    palette.Hover
                    palette.AddedBackground
                    palette.RemovedBackground ] do
                  Expect.equal
                      color
                      Default
                      "unknown background keeps canvas, primary text, and surfaces on native terminal defaults"

              for depth in [ TrueColor; Palette256; Palette16 ] do
                  let selected = TerminalTheme.createForBackground None

                  Expect.equal selected palette (sprintf "semantic colors survive %A output" depth)

              let theme = TerminalTheme.theme palette
              Expect.equal theme.Selected.Foreground (Indexed 6uy) "selection uses accent foreground on native canvas"
              Expect.equal theme.Selected.Background Default "selection keeps native terminal background"

              Expect.isTrue
                  (theme.Selected.Attributes.HasFlag TextAttributes.Reverse)
                  "selection uses cyan reverse video"

              Expect.isTrue (theme.FocusedBorder.Attributes.HasFlag TextAttributes.Bold) "focus remains visible"
              Expect.isTrue (theme.Attention.Attributes.HasFlag TextAttributes.Bold) "attention retains a non-color cue"
              Expect.isTrue (theme.Error.Attributes.HasFlag TextAttributes.Bold) "error retains a non-color cue"
          testCase "reported terminal backgrounds keep native canvas and choose vivid dark or light foregrounds"
          <| fun () ->
              for label, bg in
                  [ "dark", (18uy, 20uy, 26uy)
                    "nord-dark", (46uy, 52uy, 64uy)
                    "light", (248uy, 249uy, 250uy) ] do
                  for depth in [ TrueColor; Palette256; Palette16 ] do
                      let palette = TerminalTheme.createForBackground (Some bg)

                      Expect.equal
                          palette.Background
                          Default
                          (sprintf "%s at %A keeps native terminal canvas" label depth)

                      for role in
                          [ palette.Foreground
                            palette.Accent
                            palette.SecondaryAccent
                            palette.Muted
                            palette.Attention
                            palette.Error
                            palette.Keyword
                            palette.Literal
                            palette.Function
                            palette.Link ] do
                          Expect.notEqual role Default (sprintf "%s at %A assigns semantic color" label depth)

                      Expect.notEqual
                          palette.Accent
                          palette.Foreground
                          (sprintf "%s at %A distinguishes accent from primary text" label depth)

                      Expect.notEqual
                          palette.Muted
                          palette.Foreground
                          (sprintf "%s at %A distinguishes muted from primary text" label depth)
          testCaseTask "clipboard refuses bytes that native text tools cannot preserve"
          <| fun () ->
              task {
                  let! result = copyText "part\000part"
                  Expect.isError result "NUL copy is explicit failure"
              }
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
                                          UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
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
                                          copied |> ok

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
                                          UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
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
                                          copied |> ok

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
                                          Expect.equal arguments[1] "-NonInteractive" "PowerShell runs without prompts"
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
                                          | Ok _ -> failtest "a failed Windows clipboard helper cannot report success"
                                      finally
                                          Environment.SetEnvironmentVariable("PATH", priorPath)
                                          Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", priorWayland)
                                          Environment.SetEnvironmentVariable("DISPLAY", priorDisplay)
                                          Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", priorWslDistro)
                                          Environment.SetEnvironmentVariable("WSL_INTEROP", priorWslInterop)
                                  })
                  }) ]
