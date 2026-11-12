namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open Galatea.Avatar
open Galatea.App.ResultWorkflow
open Galatea.Runtime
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
    let defaults: ClientPreferences =
        { avatar = None
          appearance = Auto
          colorEnabled = true
          simpleSymbols = false }


    /// Wire shape of `tui.json`. Field names are the JSON member names.
    /// `avatar` stays a `JsonElement` because `AvatarOptions.tryParse` owns its shape and accepts null.
    type File =
        { avatar: JsonElement
          appearance: string option
          color_enabled: bool option
          simple_symbols: bool option }

    let private appearanceName =
        function
        | Auto -> "auto"
        | HighContrastDark -> "high_contrast_dark"
        | HighContrastLight -> "high_contrast_light"

    let private parseAppearance (value: string option) =
        match value with
        | None -> Ok defaults.appearance
        | Some "auto" -> Ok Auto
        | Some "high_contrast_dark" -> Ok HighContrastDark
        | Some "high_contrast_light" -> Ok HighContrastLight
        | Some _ -> Error "$.appearance must be auto, high_contrast_dark, or high_contrast_light."

    let validate (preferences: ClientPreferences) =
        match preferences.avatar with
        | None -> Ok preferences
        | Some avatar ->
            AvatarOptions.tryValidate avatar
            |> Result.map (fun _ -> preferences)
            |> Result.mapError (fun reason -> "$.avatar." + reason)

    let private requireAbsolute path =
        check
            (not (String.IsNullOrWhiteSpace path) && Path.IsPathFullyQualified path)
            "Preferences path must be absolute."

    let private maximumBytes = 65_536L

    let private strictUtf8 = UTF8Encoding(false, true)

    /// The text of the preferences file, or None when no file exists. Only platform I/O failures are caught.
    let private readFile path =
        try
            if not (File.Exists path) then
                Ok None
            elif (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then
                Error "Preferences file cannot be a link."
            else
                use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

                if input.Length > maximumBytes then
                    Error "Preferences exceed 64 KiB."
                else
                    let bytes = Array.zeroCreate<byte> (int input.Length)
                    input.ReadExactly bytes

                    if input.Length <> bytes.LongLength then
                        Error "Preferences changed while reading."
                    else
                        try
                            Ok(Some(strictUtf8.GetString bytes))
                        with :? DecoderFallbackException ->
                            Error "Preferences must be valid UTF-8."
        with
        | :? IOException as failure -> Error failure.Message
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    let private fromFile (file: File) : Result<ClientPreferences, string> =
        result {
            let! avatar =
                AvatarOptions.tryParse file.avatar
                |> Result.mapError (fun reason -> "$.avatar: " + reason)

            let! appearance = parseAppearance file.appearance

            return
                { avatar = avatar
                  appearance = appearance
                  colorEnabled = file.color_enabled |> Option.defaultValue defaults.colorEnabled
                  simpleSymbols = file.simple_symbols |> Option.defaultValue defaults.simpleSymbols }
        }

    let load path =
        result {
            do! requireAbsolute path

            match! readFile path with
            | None -> return defaults
            | Some text ->
                let! file = StrictJson.decode<File> text
                let! preferences = fromFile file
                return! validate preferences
        }

    /// Writes the temporary file beside the target, then replaces the target. Only platform I/O failures are caught.
    let private write parent path (bytes: byte[]) =
        try
            if
                File.Exists path
                && (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint
            then
                Error "Preferences file cannot be a link."
            else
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
        with
        | :? IOException as failure -> Error failure.Message
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    let save path (preferences: ClientPreferences) =
        result {
            do! requireAbsolute path
            let! valid = validate preferences

            let! parent =
                Path.GetDirectoryName path
                |> Option.ofObj
                |> Option.filter Directory.Exists
                |> ofOption "Preferences directory does not exist."

            let bytes =
                JsonSerializer.SerializeToUtf8Bytes
                    {| avatar = AvatarOptions.toJson valid.avatar
                       appearance = appearanceName valid.appearance
                       color_enabled = valid.colorEnabled
                       simple_symbols = valid.simpleSymbols |}

            do! check (int64 bytes.Length <= maximumBytes) "Preferences exceed 64 KiB."
            return! write parent path bytes
        }

    let private powerShellArguments =
        [ "-NoProfile"
          "-NonInteractive"
          "-Command"
          "$ErrorActionPreference = 'Stop'; try { $stdinStream = [Console]::OpenStandardInput(); $memory = New-Object System.IO.MemoryStream; $stdinStream.CopyTo($memory); $value = [System.Text.Encoding]::UTF8.GetString($memory.ToArray()); Set-Clipboard -Value $value; exit 0 } catch { [Console]::Error.WriteLine($_.ToString()); exit 1 }" ]

    let private isSet (variable: string) =
        not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable variable))

    let private clipboardCandidates () =
        let isWsl = [ "WSL_DISTRO_NAME"; "WSL_INTEROP" ] |> List.exists isSet

        if OperatingSystem.IsWindows() then
            [ "powershell.exe", powerShellArguments ]
        elif OperatingSystem.IsMacOS() then
            [ "pbcopy", [] ]
        else
            [ if isSet "WAYLAND_DISPLAY" then
                  "wl-copy", []
              if isSet "DISPLAY" then
                  "xclip", [ "-selection"; "clipboard"; "-i" ]
              if isWsl then
                  "powershell.exe", powerShellArguments ]

    let private checkCopyText (text: string) =
        if text.Contains('\000') then
            Error "Text containing NUL cannot be copied reliably."
        elif Encoding.UTF8.GetByteCount text > 1_048_576 then
            Error "Copy text exceeds 1 MiB."
        else
            Ok()

    /// Feeds `text` to one helper. Ok means the helper exited with code 0.
    let private runHelper (info: ProcessStartInfo) (text: string) (launched: Process option ref) =
        use helper = new Process(StartInfo = info)

        if not (helper.Start()) then
            Error "Could not start clipboard helper."
        else
            launched.Value <- Some helper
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
                    Error "Clipboard helper timed out."
                // wl-copy and xclip may leave a background clipboard owner
                // holding these pipes. The launcher exit reports success;
                // discarded output need not reach EOF.
                elif helper.ExitCode = 0 then
                    Ok()
                else
                    Error("exited with code " + helper.ExitCode.ToString())
            finally
                drainCancellation.Cancel()

    let private startInfo (executable: string) arguments =
        let info = ProcessStartInfo(executable, UseShellExecute = false)
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info.CreateNoWindow <- true
        info.StandardInputEncoding <- UTF8Encoding(false)

        for argument in arguments do
            info.ArgumentList.Add argument

        info

    let private stop (launched: Process option ref) =
        launched.Value
        |> Option.iter (fun helper ->
            try
                if not helper.HasExited then
                    helper.Kill(true)
            with _ ->
                // Best-effort cleanup after a failed helper; the helper failure is already recorded.
                ())

    /// One helper attempt. An external program can fail in many ways, so every failure is kept as evidence.
    let private tryHelper text (executable: string, arguments) =
        let launched = ref None

        try
            runHelper (startInfo executable arguments) text launched
            |> Result.mapError (fun reason -> executable + ": " + reason)
        with failure ->
            stop launched
            Error(executable + ": " + failure.Message)

    /// Native clipboard helpers use stdin; copied text never enters a shell
    /// command. A failed helper is an explicit failure, not a reported copy.
    let copyText (text: string) =
        match checkCopyText text, clipboardCandidates () with
        | Error problem, _ -> Error problem
        | Ok(), [] -> Error "No graphical clipboard session is available."
        | Ok(), candidates ->
            let rec attempt failures =
                function
                | [] -> Error("System clipboard is unavailable: " + String.concat "; " (List.rev failures))
                | candidate :: rest ->
                    match tryHelper text candidate with
                    | Ok() -> Ok()
                    | Error failure -> attempt (failure :: failures) rest

            attempt [] candidates
