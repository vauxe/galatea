namespace Galatea.Tui

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.Protocol

module internal ClientExternalEditor =
    let private startInfo (editor: string) (path: string) =
        let bare =
            editor
            |> Seq.forall (fun c -> not (Char.IsWhiteSpace c) && "!|&;<>()$`\\\"'~*?[]{}#".IndexOf(c) = -1)

        let executable, arguments =
            if bare then
                editor, [ path ]
            else
                "/bin/sh", [ "-c"; editor + " \"$1\""; "--"; path ]

        let info = ProcessStartInfo(executable, UseShellExecute = false)

        for argument in arguments do
            info.ArgumentList.Add argument

        info

    let private configuredEditor () =
        [ "VISUAL"; "EDITOR" ]
        |> List.tryPick (fun name ->
            Environment.GetEnvironmentVariable name
            |> Option.ofObj
            |> Option.filter (String.IsNullOrWhiteSpace >> not))
        |> Option.defaultValue "vi"

    let run (initialText: string, extension: string) (cancellation: CancellationToken) =
        task {
            try
                let directory = Directory.CreateTempSubdirectory("galatea-editor-")

                try
                    let path = Path.Combine(directory.FullName, "draft" + extension)

                    do
                        use output =
                            new FileStream(
                                path,
                                FileStreamOptions(
                                    Mode = FileMode.CreateNew,
                                    Access = FileAccess.Write,
                                    UnixCreateMode = (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                )
                            )

                        output.Write(Utf8.encode initialText)

                    cancellation.ThrowIfCancellationRequested()

                    use _interrupt =
                        PosixSignalRegistration.Create(PosixSignal.SIGINT, fun context -> context.Cancel <- true)

                    use editor = new Process(StartInfo = startInfo (configuredEditor ()) path)

                    if not (editor.Start()) then
                        return Error "Could not start the external editor."
                    else
                        try
                            do! editor.WaitForExitAsync cancellation
                        with :? OperationCanceledException ->
                            if not editor.HasExited then
                                try
                                    try
                                        editor.Kill true
                                    with :? InvalidOperationException when editor.HasExited ->
                                        ()
                                with :? Win32Exception when editor.HasExited ->
                                    ()

                            do! editor.WaitForExitAsync()
                            cancellation.ThrowIfCancellationRequested()

                        if editor.ExitCode <> 0 then
                            return Error $"External editor exited with code %d{editor.ExitCode}. Draft unchanged."
                        else
                            let text =
                                BoundedIO.readUtf8File
                                    (int ClientLimits.maxMessageUtf8Bytes)
                                    "External editor draft"
                                    path

                            return Ok text
                finally
                    directory.Delete(true)
            with
            | :? DecoderFallbackException -> return Error "External editor draft is not valid UTF-8."
            | :? Win32Exception
            | :? IOException
            | :? InvalidDataException
            | :? UnauthorizedAccessException as failure -> return Error failure.Message
        }
