module Galatea.App.ClientPreferencesTests

open System
open System.Diagnostics
open System.IO
open Expecto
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
          testCase "save and load keep appearance flags"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "preferences.json")

                  let selected =
                      { ClientPreferences.defaults with
                          appearance = HighContrastLight
                          colorEnabled = false
                          simpleSymbols = true }

                  ClientPreferences.save path selected |> ok
                  let loaded = ClientPreferences.load path |> ok
                  Expect.equal loaded selected "round trip"

                  File.WriteAllText(path, "{broken")
                  Expect.isError (ClientPreferences.load path) "invalid preferences visible")
          testCase "missing fields use defaults and removed or malformed fields are rejected"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "preferences.json")
                  File.WriteAllText(path, "{}")

                  Expect.equal
                      (ClientPreferences.load path |> ok)
                      ClientPreferences.defaults
                      "empty file uses defaults"

                  for removed in [ "status_fields"; "mouse_auto_copy"; "bindings"; "reasoning_collapsed" ] do
                      File.WriteAllText(path, "{\"" + removed + "\":null}")

                      match ClientPreferences.load path with
                      | Error reason -> Expect.stringContains reason ("$." + removed + " is not a known field") removed
                      | Ok _ -> failtestf "Removed preference %s was accepted." removed

                  for invalid in [ "null"; "42"; "\"dark\""; "{}" ] do
                      File.WriteAllText(path, "{\"appearance\":" + invalid + "}")
                      Expect.isError (ClientPreferences.load path) ("appearance rejects " + invalid)

                  for key in [ "color_enabled"; "simple_symbols" ] do
                      for invalid in [ "null"; "0"; "\"false\"" ] do
                          File.WriteAllText(path, "{\"" + key + "\":" + invalid + "}")
                          Expect.isError (ClientPreferences.load path) (key + " rejects " + invalid))
          testCase "Auto without a background uses terminal semantic colors on the default canvas"
          <| fun () ->
              let palette =
                  TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

              Expect.equal palette.Accent (Indexed 6uy) "accent uses terminal cyan"
              Expect.equal palette.Attention (Indexed 3uy) "attention uses terminal yellow"
              Expect.equal palette.Error (Indexed 1uy) "errors use terminal red"
              Expect.equal palette.Link (Indexed 6uy) "links use terminal cyan"

              for color in
                  [ palette.Background
                    palette.Foreground
                    palette.Surface
                    palette.Hairline
                    palette.Muted
                    palette.Selection
                    palette.SelectedText
                    palette.Hover
                    palette.Keyword
                    palette.Literal
                    palette.Comment
                    palette.Number
                    palette.TypeName
                    palette.Function
                    palette.Added
                    palette.Removed
                    palette.AddedBackground
                    palette.RemovedBackground
                    palette.Hunk ] do
                  Expect.equal
                      color
                      Default
                      "unknown background keeps ordinary content and surfaces on terminal defaults"

              for depth in [ TrueColor; Palette256; Palette16 ] do
                  let selected =
                      TerminalTheme.createForPreferences ClientPreferences.defaults depth None

                  Expect.equal selected palette (sprintf "Auto semantics survive %A output" depth)

              let theme = TerminalTheme.theme false palette
              Expect.isTrue (theme.Selected.Attributes.HasFlag TextAttributes.Reverse) "selection uses reverse video"
              Expect.isTrue (theme.FocusedBorder.Attributes.HasFlag TextAttributes.Bold) "focus remains visible"
              Expect.isTrue (theme.Attention.Attributes.HasFlag TextAttributes.Bold) "attention retains a non-color cue"
              Expect.isTrue (theme.Error.Attributes.HasFlag TextAttributes.Bold) "error retains a non-color cue"
          testCase "explicit appearances use paired colors independent of terminal reports"
          <| fun () ->
              let reduce depth =
                  function
                  | Rgb(r, g, b) ->
                      match depth with
                      | TrueColor -> Rgb(r, g, b)
                      | Palette256 -> Indexed(ColorPalette.to256 (r, g, b))
                      | Palette16 -> Indexed(ColorPalette.to16 (r, g, b))
                  | color -> color

              let readable depth foreground background =
                  TerminalTheme.contrast (reduce depth foreground) (reduce depth background)
                  >= 4.5

              for appearance in [ HighContrastDark; HighContrastLight ] do
                  for depth in [ TrueColor; Palette256; Palette16 ] do
                      let palette =
                          TerminalTheme.createForPreferences
                              { ClientPreferences.defaults with
                                  appearance = appearance }
                              depth
                              None

                      Expect.equal
                          palette
                          (TerminalTheme.createForPreferences
                              { ClientPreferences.defaults with
                                  appearance = appearance }
                              depth
                              (Some(117uy, 94uy, 81uy)))
                          "explicit appearance ignores reported terminal changes"

                      Expect.notEqual palette.Background Default "explicit canvas has a known background"
                      Expect.notEqual palette.Surface Default "input and code surfaces are painted"

                      for surface in [ palette.Background; palette.Surface ] do
                          for color in
                              [ palette.Foreground
                                palette.Muted
                                palette.Accent
                                palette.Attention
                                palette.Error
                                palette.Keyword
                                palette.Literal
                                palette.Comment
                                palette.Number
                                palette.TypeName
                                palette.Function
                                palette.Link ] do
                              Expect.isTrue
                                  (readable depth color surface)
                                  (sprintf "%A text on %A at %A" color surface depth)

                      for color, surface in
                          [ palette.Added, palette.AddedBackground
                            palette.Removed, palette.RemovedBackground
                            palette.SelectedText, palette.Selection ] do
                          Expect.isTrue
                              (readable depth color surface)
                              (sprintf "%A text on %A at %A" color surface depth)

                      Expect.isTrue
                          (TerminalTheme.contrast (reduce depth palette.Selection) (reduce depth palette.Background)
                           >= 3.)
                          "selection remains distinct after palette reduction"

                      Expect.isTrue
                          (TerminalTheme.contrast (reduce depth palette.Accent) (reduce depth palette.Surface)
                           >= 3.)
                          "focused border remains distinct after palette reduction"
          testCase "color Off preserves non-color state cues"
          <| fun () ->
              let preferences =
                  { ClientPreferences.defaults with
                      appearance = HighContrastDark
                      colorEnabled = false }

              let palette =
                  TerminalTheme.createForPreferences preferences Palette16 (Some(240uy, 240uy, 240uy))

              let unknownAuto =
                  TerminalTheme.createForPreferences { preferences with appearance = Auto } Palette16 None

              Expect.equal unknownAuto palette "Off suppresses named semantic colors on an unknown canvas"

              for color in
                  [ palette.Background
                    palette.Foreground
                    palette.Surface
                    palette.Accent
                    palette.Hairline
                    palette.Muted
                    palette.Attention
                    palette.Error
                    palette.Selection
                    palette.SelectedText
                    palette.Hover
                    palette.Keyword
                    palette.Literal
                    palette.Comment
                    palette.Number
                    palette.TypeName
                    palette.Function
                    palette.Link
                    palette.Added
                    palette.Removed
                    palette.AddedBackground
                    palette.RemovedBackground
                    palette.Hunk ] do
                  Expect.equal color Default "Off never emits an application color"

              let theme = TerminalTheme.theme false palette
              Expect.isTrue (theme.Selected.Attributes.HasFlag TextAttributes.Reverse) "selection stays visible"
              Expect.isTrue (theme.Error.Attributes.HasFlag TextAttributes.Bold) "errors keep a non-color cue"
              Expect.isTrue (theme.FocusedBorder.Attributes.HasFlag TextAttributes.Bold) "focus stays visible"
          testCase "new palette checks contrast at the selected output depth"
          <| fun () ->
              let reduce depth =
                  function
                  | Rgb(r, g, b) ->
                      match depth with
                      | TrueColor -> Rgb(r, g, b)
                      | Palette256 -> Indexed(ColorPalette.to256 (r, g, b))
                      | Palette16 -> Indexed(ColorPalette.to16 (r, g, b))
                  | color -> color

              for appearance in [ HighContrastDark; HighContrastLight ] do
                  for depth in [ TrueColor; Palette256; Palette16 ] do
                      let preferences =
                          { ClientPreferences.defaults with
                              appearance = appearance }

                      let palette = TerminalTheme.createForPreferences preferences depth None

                      for surface in [ palette.Background; palette.Surface ] do
                          for role in
                              [ palette.Foreground
                                palette.Muted
                                palette.Accent
                                palette.Attention
                                palette.Error ] do
                              Expect.isTrue
                                  (TerminalTheme.contrast (reduce depth role) (reduce depth surface) >= 4.5)
                                  (sprintf "%A on %A at %A" role surface depth)

                      for role, surface in
                          [ palette.Added, palette.AddedBackground
                            palette.Removed, palette.RemovedBackground
                            palette.SelectedText, palette.Selection ] do
                          Expect.isTrue
                              (TerminalTheme.contrast (reduce depth role) (reduce depth surface) >= 4.5)
                              (sprintf "%A on %A at %A" role surface depth)

                      Expect.isTrue
                          (TerminalTheme.contrast (reduce depth palette.Accent) (reduce depth palette.Surface)
                           >= 3.)
                          "focus remains distinct at the output depth"
          testCase "clipboard refuses bytes that native text tools cannot preserve"
          <| fun () -> Expect.isError (ClientPreferences.copyText "part\000part") "NUL copy is explicit failure"
          // PATH and display variables also affect other tests that launch child processes.
          testSequenced
          <| (testCase "clipboard launcher may leave output pipes with its background owner"
              <| fun () ->
                  if OperatingSystem.IsLinux() then
                      temporary (fun root ->
                          let helper = Path.Combine(root, "wl-copy")
                          File.WriteAllText(helper, "#!/bin/sh\nsleep 30 &\necho $! > \"$0.pid\"\ncat > \"$0.text\"\n")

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
                              Environment.SetEnvironmentVariable("PATH", root + string Path.PathSeparator + priorPath)
                              Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "test-only")
                              Environment.SetEnvironmentVariable("DISPLAY", null)
                              Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", null)
                              Environment.SetEnvironmentVariable("WSL_INTEROP", null)
                              ClientPreferences.copyText "**中文 🧪**" |> ok

                              Expect.equal
                                  (File.ReadAllText(helper + ".text"))
                                  "**中文 🧪**"
                                  "stdin preserves exact text"

                              File.WriteAllText(helper, "#!/bin/sh\ncat > /dev/null\nexit 7\n")

                              Expect.isError
                                  (ClientPreferences.copyText "rejected")
                                  "nonzero launcher exit stays a failure"
                          finally
                              Environment.SetEnvironmentVariable("PATH", priorPath)
                              Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", priorWayland)
                              Environment.SetEnvironmentVariable("DISPLAY", priorDisplay)
                              Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", priorWslDistro)
                              Environment.SetEnvironmentVariable("WSL_INTEROP", priorWslInterop)

                              if File.Exists(helper + ".pid") then
                                  use owner = Process.GetProcessById(Int32.Parse(File.ReadAllText(helper + ".pid")))

                                  if not owner.HasExited then
                                      owner.Kill()))
          testSequenced
          <| (testCase "WSL falls back to PowerShell with UTF-8 stdin"
              <| fun () ->
                  if OperatingSystem.IsLinux() then
                      temporary (fun root ->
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
                              Environment.SetEnvironmentVariable("PATH", root + string Path.PathSeparator + priorPath)
                              Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", null)
                              Environment.SetEnvironmentVariable("DISPLAY", null)
                              Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", "Ubuntu")
                              Environment.SetEnvironmentVariable("WSL_INTEROP", "test-only")

                              let text = "复制行 🧪\r\n第二行\n"
                              ClientPreferences.copyText text |> ok

                              Expect.equal
                                  (File.ReadAllText(helper + ".text"))
                                  text
                                  "UTF-8 stdin preserves Unicode and line endings"

                              let arguments = File.ReadAllLines(helper + ".args")
                              Expect.equal arguments.Length 4 "PowerShell receives the expected argument count"
                              Expect.equal arguments[0] "-NoProfile" "PowerShell skips profiles"
                              Expect.equal arguments[1] "-NonInteractive" "PowerShell runs without prompts"
                              Expect.equal arguments[2] "-Command" "PowerShell receives a command"

                              Expect.stringContains
                                  arguments[3]
                                  "Encoding]::UTF8.GetString"
                                  "stdin is decoded as UTF-8"

                              Expect.stringContains arguments[3] "Set-Clipboard" "Windows clipboard receives the text"

                              File.WriteAllText(helper, "#!/bin/sh\ncat > /dev/null\nexit 7\n")

                              match ClientPreferences.copyText "rejected" with
                              | Error message ->
                                  Expect.stringContains message "exited with code 7" "helper failure is visible"
                              | Ok _ -> failtest "a failed Windows clipboard helper cannot report success"
                          finally
                              Environment.SetEnvironmentVariable("PATH", priorPath)
                              Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", priorWayland)
                              Environment.SetEnvironmentVariable("DISPLAY", priorDisplay)
                              Environment.SetEnvironmentVariable("WSL_DISTRO_NAME", priorWslDistro)
                              Environment.SetEnvironmentVariable("WSL_INTEROP", priorWslInterop))) ]
