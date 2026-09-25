module Galatea.App.ClientPreferencesTests

open System
open System.Diagnostics
open System.IO
open Expecto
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
        "client preferences"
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
                  [ "application.next-region"
                    "application.previous-region"
                    "application.actions" ] do
                  Expect.equal
                      (ClientPreferences.bindingsFor defaults action)
                      []
                      (action + " is reachable by visible controls and Tab")

              Expect.isFalse (defaultChords |> List.exists isFunctionKey) "no default binding uses F1 through F12"
          testCase "aliases on one action work and overlapping shortcuts fail"
          <| fun () ->
              let defaults = ClientPreferences.defaults |> ClientPreferences.validate |> ok

              let aliased =
                  { defaults with
                      bindings = defaults.bindings.Add("application.actions", [ "Ctrl+O"; "F10"; "Ctrl+P" ]) }

              ClientPreferences.validate aliased |> ok |> ignore

              let duplicate =
                  { aliased with
                      bindings = aliased.bindings.Add("application.help", [ "Ctrl+P" ]) }

              Expect.isError (ClientPreferences.validate duplicate) "application conflict"

              let scoped =
                  { defaults with
                      bindings = defaults.bindings.Add("composer.newline", [ "Enter" ]) }

              Expect.isError (ClientPreferences.validate scoped) "same composer key cannot run two actions"

              let panelEditor =
                  { defaults with
                      bindings = defaults.bindings.Add("panel.dismiss", [ "Ctrl+C" ]) }

              Expect.isError (ClientPreferences.validate panelEditor) "panel dismiss cannot replace an editor interrupt"

              let panelNavigation =
                  { defaults with
                      bindings = defaults.bindings.Add("panel.next-control", [ "Ctrl+C" ]) }

              Expect.isError
                  (ClientPreferences.validate panelNavigation)
                  "panel focus key cannot replace an editor interrupt"

              let panelAccept =
                  { defaults with
                      bindings = defaults.bindings.Add("panel.accept", [ "Ctrl+C" ]) }

              match ClientPreferences.validate panelAccept with
              | Error message ->
                  Expect.stringContains message "composer.interrupt" "conflict names the root interrupt action"
              | Ok _ -> failtest "panel activation cannot replace Ctrl+C at the application root"

              let sharedPanelEditor =
                  { defaults with
                      bindings =
                          defaults.bindings.Add("composer.newline", [ "Ctrl+P" ]).Add("panel.accept", [ "Ctrl+P" ]) }

              Expect.isError (ClientPreferences.validate sharedPanelEditor) "panel editor actions share a focus scope"

              let composerEscape =
                  { defaults with
                      bindings = defaults.bindings.Add("composer.send", [ "Esc" ]) }

              Expect.isError (ClientPreferences.validate composerEscape) "composer send cannot override dismiss"

              let rootNavigation =
                  { defaults with
                      bindings = defaults.bindings.Add("application.help", [ "Tab" ]) }

              Expect.isError
                  (ClientPreferences.validate rootNavigation)
                  "application and focus traversal share the root"

              let panelEnter =
                  { defaults with
                      bindings = defaults.bindings.Add("panel.accept", [ "Ctrl+M" ]) }

              ClientPreferences.validate panelEnter |> ok |> ignore

              let aliasedEnter =
                  { defaults with
                      bindings = defaults.bindings.Add("composer.newline", [ "Ctrl+M" ]) }

              Expect.isError (ClientPreferences.validate aliasedEnter) "Ctrl+M is the same key as Enter"

              let aliasedTab =
                  { defaults with
                      bindings = defaults.bindings.Add("application.help", [ "Ctrl+I" ]) }

              Expect.isError (ClientPreferences.validate aliasedTab) "Ctrl+I is the same key as Tab"

              let lowerAlias =
                  { defaults with
                      bindings = defaults.bindings.Add("application.help", [ "Ctrl+i" ]) }

              Expect.isError (ClientPreferences.validate lowerAlias) "lowercase Ctrl+i is also Tab"

              for enterAlias in [ "Ctrl+J"; "Ctrl+j" ] do
                  let selected =
                      { defaults with
                          bindings = defaults.bindings.Add("composer.newline", [ enterAlias ]) }

                  Expect.isError (ClientPreferences.validate selected) (enterAlias + " is Enter")

              let backspaceAlias =
                  { defaults with
                      bindings =
                          defaults.bindings.Add("panel.accept", [ "Backspace" ]).Add("panel.dismiss", [ "Ctrl+h" ]) }

              Expect.isError (ClientPreferences.validate backspaceAlias) "Ctrl+h is Backspace"

              let repeatedAlias =
                  { defaults with
                      bindings = defaults.bindings.Add("panel.accept", [ "Enter"; "Ctrl+M" ]) }

              Expect.isError (ClientPreferences.validate repeatedAlias) "aliases duplicate the same action"

              let sensibleControlKey =
                  { defaults with
                      bindings = defaults.bindings.Add("application.help", [ "Ctrl+Y" ]) }

              ClientPreferences.validate sensibleControlKey |> ok |> ignore
              Expect.isTrue (ClientPreferences.usesChord defaults "Ctrl+M") "physical Enter is already assigned"
              Expect.isFalse (ClientPreferences.usesChord defaults "Up") "unbound arrow can browse history"

              let arrowAction =
                  { defaults with
                      bindings = defaults.bindings.Add("application.help", [ "Up" ]) }

              Expect.isTrue (ClientPreferences.usesChord arrowAction "Up") "history must yield to an assigned arrow"

              let reserved =
                  { defaults with
                      bindings = defaults.bindings.Add("application.help", [ "Ctrl+Alt+Shift+F12" ]) }

              Expect.isError (ClientPreferences.validate reserved) "internal legacy-key chord stays reserved"
          testCase "save and load keep order, flags and bindings"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "preferences.json")

                  let selected =
                      { ClientPreferences.defaults with
                          statusFields = [ "budget"; "model"; "context" ]
                          reasoningCollapsed = false
                          mouseAutoCopy = false
                          bindings = ClientPreferences.defaults.bindings.Add("application.help", [ "Ctrl+H" ]) }

                  ClientPreferences.save path selected |> ok
                  let loaded = ClientPreferences.load path |> ok
                  Expect.equal loaded selected "round trip"
                  File.WriteAllText(path, "{broken")
                  Expect.isError (ClientPreferences.load path) "invalid preferences visible"

                  Expect.isError
                      (ClientPreferences.save
                          path
                          { selected with
                              statusFields = [ "model"; "model" ] })
                      "invalid edits do not overwrite")
          testCase "clipboard refuses bytes that native text tools cannot preserve"
          <| fun () -> Expect.isError (ClientPreferences.copyText "part\000part") "NUL copy is explicit failure"
          testCase "clipboard launcher may leave output pipes with its background owner"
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
                          Expect.equal (File.ReadAllText(helper + ".text")) "**中文 🧪**" "stdin preserves exact text"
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
                                  owner.Kill())
          testCase "WSL falls back to PowerShell with UTF-8 stdin"
          <| fun () ->
              if OperatingSystem.IsLinux() then
                  temporary (fun root ->
                      let helper = Path.Combine(root, "powershell.exe")
                      File.WriteAllText(helper, "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$0.args\"\ncat > \"$0.text\"\n")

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
                          Expect.stringContains arguments[3] "Encoding]::UTF8.GetString" "stdin is decoded as UTF-8"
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
                          Environment.SetEnvironmentVariable("WSL_INTEROP", priorWslInterop)) ]
