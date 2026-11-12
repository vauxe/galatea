namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open Galatea.Avatar
open System.Threading

type ClientAppearance =
    | Auto
    | HighContrastDark
    | HighContrastLight

type ClientPreferences =
    { avatar: AvatarOptions option
      appearance: ClientAppearance
      colorEnabled: bool
      simpleSymbols: bool }

/// Local presentation preferences. Callers choose the exact path; this module
/// neither looks up application data nor changes backend configuration.
module ClientPreferences =
    let defaults =
        { avatar = None
          appearance = Auto
          colorEnabled = true
          simpleSymbols = false }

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

    let validate preferences =
        try
            preferences.avatar |> Option.iter (AvatarOptions.validate >> ignore)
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

                    if not (List.contains field.Name [ "avatar"; "appearance"; "color_enabled"; "simple_symbols" ]) then
                        invalidOp ("Unknown preference: " + field.Name)

                let field name =
                    match root.TryGetProperty(name: string) with
                    | true, value -> Some value
                    | _ -> None

                { avatar = field "avatar" |> Option.bind AvatarOptions.parse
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
                    |> Option.defaultValue defaults.simpleSymbols }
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

            let bytes =
                JsonSerializer.SerializeToUtf8Bytes
                    {| avatar = AvatarOptions.toJson preferences.avatar
                       appearance = appearanceName preferences.appearance
                       color_enabled = preferences.colorEnabled
                       simple_symbols = preferences.simpleSymbols |}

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
