namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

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

        if OperatingSystem.IsMacOS() then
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

    let private stop (helper: Process) =
        try
            if not helper.HasExited then
                helper.Kill(true)
        // boundary: Best-effort cleanup after a failed helper; the helper failure is already recorded.
        with _ ->
            ()

    let internal drainOutput (stream: Stream) (cancellation: CancellationToken) =
        task {
            try
                do! stream.CopyToAsync(Stream.Null, cancellation)
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
            | :? IOException -> ()
        }

    /// Feeds text to one helper. The launcher can exit while its background owner still holds the pipes.
    let private runHelper (info: ProcessStartInfo) (text: string) (cancellation: CancellationToken) =
        task {
            use helper = new Process(StartInfo = info)

            if not (helper.Start()) then
                return Error "Could not start clipboard helper."
            else
                use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                deadline.CancelAfter(TimeSpan.FromSeconds 5.)
                use drainCancellation = new CancellationTokenSource()

                let stdout = drainOutput helper.StandardOutput.BaseStream drainCancellation.Token
                let stderr = drainOutput helper.StandardError.BaseStream drainCancellation.Token

                let! result =
                    task {
                        try
                            do! helper.StandardInput.WriteAsync(text.AsMemory(), deadline.Token)
                            do! helper.StandardInput.FlushAsync(deadline.Token)
                            helper.StandardInput.Close()
                            do! helper.WaitForExitAsync(deadline.Token)

                            if helper.ExitCode = 0 then
                                return Ok()
                            else
                                return Error("exited with code " + helper.ExitCode.ToString())
                        with
                        | :? OperationCanceledException when deadline.IsCancellationRequested ->
                            stop helper
                            return Error "Clipboard helper timed out or was cancelled."
                        // boundary: Clipboard helper process attempt stops its subprocess and returns failure evidence.
                        | failure ->
                            stop helper
                            return Error failure.Message
                    }

                drainCancellation.Cancel()
                do! Task.WhenAll(stdout :> Task, stderr :> Task)
                return result
        }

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

    let private tryHelper text cancellation (executable: string, arguments) =
        task {
            try
                let! result = runHelper (startInfo executable arguments) text cancellation
                return Result.mapError (fun reason -> executable + ": " + reason) result
            // boundary: A helper can fail to start or drain its redirected output.
            with failure ->
                return Error(executable + ": " + failure.Message)
        }

    let copyText (text: string) (cancellation: CancellationToken) =
        let rec attempt failures candidates =
            task {
                cancellation.ThrowIfCancellationRequested()

                match candidates with
                | [] -> return Error("System clipboard is unavailable: " + String.concat "; " (List.rev failures))
                | candidate :: rest ->
                    match! tryHelper text cancellation candidate with
                    | Ok() -> return Ok()
                    | Error failure -> return! attempt (failure :: failures) rest
            }

        match checkCopyText text, clipboardCandidates () with
        | Error problem, _ -> Task.FromResult(Error problem)
        | Ok(), [] -> Task.FromResult(Error "No graphical clipboard session is available.")
        | Ok(), candidates -> attempt [] candidates
