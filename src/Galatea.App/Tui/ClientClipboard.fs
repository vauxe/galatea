namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading

/// Copy text through the platform clipboard helper.
module ClientClipboard =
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
            // boundary: Best-effort cleanup after a failed helper; the helper failure is already recorded.
            with _ ->
                ())

    /// One helper attempt. An external program can fail in many ways, so every failure is kept as evidence.
    let private tryHelper text (executable: string, arguments) =
        let launched = ref None

        try
            runHelper (startInfo executable arguments) text launched
            |> Result.mapError (fun reason -> executable + ": " + reason)
        // boundary: Clipboard helper process attempt stops its subprocess and returns failure evidence.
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
