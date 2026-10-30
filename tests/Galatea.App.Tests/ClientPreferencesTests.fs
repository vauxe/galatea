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
        [ testCase "basic application actions need no shortcut"
          <| fun () ->
              let isFunctionKey (chord: string) =
                  match chord.Split('+') |> Array.last with
                  | key when key.Length > 1 && key[0] = 'F' ->
                      match Int32.TryParse(key.Substring 1) with
                      | true, number -> number >= 1 && number <= 12
                      | false, _ -> false
                  | _ -> false

              let defaults = ClientPreferences.defaults |> ClientPreferences.validate |> ok
              let defaultChords = defaults.bindings |> Map.toList |> List.collect snd

              for action in
                  [ KeyActionId.ApplicationNextRegion
                    KeyActionId.ApplicationPreviousRegion
                    KeyActionId.ApplicationActions ] do
                  Expect.equal
                      (ClientPreferences.bindingsFor defaults action)
                      []
                      (action.key + " is reachable by visible controls and Tab")

              Expect.isFalse (defaultChords |> List.exists isFunctionKey) "no default binding uses F1 through F12"
          testCase "aliases on one action work and overlapping shortcuts fail"
          <| fun () ->
              let defaults = ClientPreferences.defaults |> ClientPreferences.validate |> ok

              let aliased =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ApplicationActions, [ "Ctrl+O"; "F10"; "Ctrl+P" ]) }

              ClientPreferences.validate aliased |> ok |> ignore

              let duplicate =
                  { aliased with
                      bindings = aliased.bindings.Add(KeyActionId.ApplicationHelp, [ "Ctrl+P" ]) }

              Expect.isError (ClientPreferences.validate duplicate) "application conflict"

              let scoped =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ComposerNewline, [ "Enter" ]) }

              Expect.isError (ClientPreferences.validate scoped) "same composer key cannot run two actions"

              let panelEditor =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.PanelDismiss, [ "Ctrl+C" ]) }

              Expect.isError (ClientPreferences.validate panelEditor) "panel dismiss cannot replace an editor interrupt"

              let panelNavigation =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.PanelNextControl, [ "Ctrl+C" ]) }

              Expect.isError
                  (ClientPreferences.validate panelNavigation)
                  "panel focus key cannot replace an editor interrupt"

              let panelAccept =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.PanelAccept, [ "Ctrl+C" ]) }

              match ClientPreferences.validate panelAccept with
              | Error message ->
                  Expect.stringContains
                      message
                      KeyActionId.ComposerInterrupt.key
                      "conflict names the root interrupt action"
              | Ok _ -> failtest "panel activation cannot replace Ctrl+C at the application root"

              let sharedPanelEditor =
                  { defaults with
                      bindings =
                          defaults.bindings
                              .Add(KeyActionId.ComposerNewline, [ "Ctrl+P" ])
                              .Add(KeyActionId.PanelAccept, [ "Ctrl+P" ]) }

              Expect.isError (ClientPreferences.validate sharedPanelEditor) "panel editor actions share a focus scope"

              let composerEscape =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ComposerSend, [ "Esc" ]) }

              Expect.isError (ClientPreferences.validate composerEscape) "composer send cannot override dismiss"

              let rootNavigation =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Tab" ]) }

              Expect.isError
                  (ClientPreferences.validate rootNavigation)
                  "application and focus traversal share the root"

              let panelEnter =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.PanelAccept, [ "Ctrl+M" ]) }

              ClientPreferences.validate panelEnter |> ok |> ignore

              let aliasedEnter =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ComposerNewline, [ "Ctrl+M" ]) }

              Expect.isError (ClientPreferences.validate aliasedEnter) "Ctrl+M is the same key as Enter"

              let aliasedTab =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Ctrl+I" ]) }

              Expect.isError (ClientPreferences.validate aliasedTab) "Ctrl+I is the same key as Tab"

              let lowerAlias =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Ctrl+i" ]) }

              Expect.isError (ClientPreferences.validate lowerAlias) "lowercase Ctrl+i is also Tab"

              for enterAlias in [ "Ctrl+J"; "Ctrl+j" ] do
                  let selected =
                      { defaults with
                          bindings = defaults.bindings.Add(KeyActionId.ComposerNewline, [ enterAlias ]) }

                  Expect.isError (ClientPreferences.validate selected) (enterAlias + " is Enter")

              let backspaceAlias =
                  { defaults with
                      bindings =
                          defaults.bindings
                              .Add(KeyActionId.PanelAccept, [ "Backspace" ])
                              .Add(KeyActionId.PanelDismiss, [ "Ctrl+h" ]) }

              Expect.isError (ClientPreferences.validate backspaceAlias) "Ctrl+h is Backspace"

              let repeatedAlias =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.PanelAccept, [ "Enter"; "Ctrl+M" ]) }

              Expect.isError (ClientPreferences.validate repeatedAlias) "aliases duplicate the same action"

              let sensibleControlKey =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Ctrl+Y" ]) }

              ClientPreferences.validate sensibleControlKey |> ok |> ignore
              Expect.isTrue (ClientPreferences.usesChord defaults "Ctrl+M") "physical Enter is already assigned"
              Expect.isFalse (ClientPreferences.usesChord defaults "Up") "unbound arrow can browse history"

              let arrowAction =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Up" ]) }

              Expect.isTrue (ClientPreferences.usesChord arrowAction "Up") "history must yield to an assigned arrow"

              // Ctrl+_ is decoded directly, so no chord is reserved to carry it.
              let formerlyReserved =
                  { defaults with
                      bindings = defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Ctrl+Alt+Shift+F12" ]) }

              Expect.isOk (ClientPreferences.validate formerlyReserved) "every modified function key is available"
          testCase "save and load keep order, flags and bindings"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "preferences.json")

                  let selected =
                      { ClientPreferences.defaults with
                          statusFields = [ StatusFieldKind.Budget; StatusFieldKind.Model; StatusFieldKind.Context ]
                          mouseAutoCopy = false
                          appearance = HighContrastLight
                          colorEnabled = false
                          simpleSymbols = true
                          bindings = ClientPreferences.defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Ctrl+H" ]) }

                  ClientPreferences.save path selected |> ok
                  let loaded = ClientPreferences.load path |> ok
                  Expect.equal loaded selected "round trip"
                  use json = System.Text.Json.JsonDocument.Parse(File.ReadAllText path)

                  Expect.equal
                      (json.RootElement.GetProperty("status_fields").[0].GetString())
                      "budget"
                      "saved field names remain compatible"

                  Expect.equal
                      (json.RootElement.GetProperty("bindings").GetProperty("application.help").[0].GetString())
                      "Ctrl+H"
                      "saved action names remain compatible"

                  Expect.isFalse
                      (File.ReadAllText(path).Contains("reasoning_collapsed", StringComparison.Ordinal))
                      "retired reasoning preference is not saved"

                  File.WriteAllText(path, "{broken")
                  Expect.isError (ClientPreferences.load path) "invalid preferences visible"

                  Expect.isError
                      (ClientPreferences.save
                          path
                          { selected with
                              statusFields = [ StatusFieldKind.Model; StatusFieldKind.Model ] })
                      "invalid edits do not overwrite")
          testCase "appearance defaults for old files and rejects malformed values"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "preferences.json")
                  File.WriteAllText(path, "{\"status_fields\":[\"model\"]}")
                  let loaded = ClientPreferences.load path |> ok
                  Expect.equal loaded.statusFields [ StatusFieldKind.Model ] "saved field choices stay explicit"
                  Expect.equal loaded.appearance Auto "old preference files use Auto"
                  Expect.isTrue loaded.colorEnabled "old preference files use color"
                  Expect.isFalse loaded.simpleSymbols "old preference files use Unicode symbols"

                  File.WriteAllText(path, "{\"reasoning_collapsed\":false}")

                  Expect.equal
                      (ClientPreferences.load path |> ok)
                      ClientPreferences.defaults
                      "old reasoning preference is accepted but ignored"

                  File.WriteAllText(path, "{}")
                  let withoutSelection = ClientPreferences.load path |> ok

                  Expect.equal
                      withoutSelection.statusFields
                      [ StatusFieldKind.Model; StatusFieldKind.Reasoning; StatusFieldKind.Context ]
                      "new defaults apply only when status fields were never saved"

                  for invalid in [ "null"; "42"; "\"dark\""; "{}" ] do
                      File.WriteAllText(path, "{\"appearance\":" + invalid + "}")
                      Expect.isError (ClientPreferences.load path) ("appearance rejects " + invalid)

                  for key in [ "color_enabled"; "simple_symbols" ] do
                      for invalid in [ "null"; "0"; "\"false\"" ] do
                          File.WriteAllText(path, "{\"" + key + "\":" + invalid + "}")
                          Expect.isError (ClientPreferences.load path) (key + " rejects " + invalid))
          testCase "Auto without a background uses terminal semantic colors on the default canvas"
          <| fun () ->
              let palette = TerminalTheme.createWithAppearance Auto None

              Expect.equal palette.Accent (Indexed 6uy) "accent uses terminal cyan"
              Expect.equal palette.Attention (Indexed 3uy) "attention uses terminal yellow"
              Expect.equal palette.Error (Indexed 1uy) "errors use terminal red"
              Expect.equal palette.Link (Indexed 6uy) "links use terminal cyan"

              for color in
                  [ palette.Background
                    palette.Foreground
                    palette.Surface
                    palette.Outline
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

              let theme = TerminalTheme.theme palette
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
                  let palette = TerminalTheme.createWithAppearance appearance None

                  Expect.equal
                      palette
                      (TerminalTheme.createWithAppearance appearance (Some(117uy, 94uy, 81uy)))
                      "explicit appearance ignores reported terminal changes"

                  Expect.notEqual palette.Background Default "explicit canvas has a known background"
                  Expect.notEqual palette.Surface Default "input and code surfaces are painted"

                  for depth in [ TrueColor; Palette256; Palette16 ] do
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
                    palette.Outline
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

              let theme = TerminalTheme.theme palette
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
