namespace Galatea.Tui

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea

module internal ClientExternalEditor =
    let private bareCommand (editor: string) =
        editor
        |> Seq.forall (fun c -> not (Char.IsWhiteSpace c) && "!|&;<>()$`\\\"'~*?[]{}#".IndexOf(c) = -1)

    let private startInfo (editor: string) (path: string) =
        let executable, arguments =
            if bareCommand editor then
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

    let private executableAvailable (name: string) =
        if name.Contains(Path.DirectorySeparatorChar) then
            App.Common.HostFilePath.linuxExecutable name
        else
            let path =
                Environment.GetEnvironmentVariable "PATH"
                |> Option.ofObj
                |> Option.defaultValue ""

            path.Split Path.PathSeparator
            |> Array.exists (fun directory -> App.Common.HostFilePath.linuxExecutable (Path.Combine(directory, name)))

    let canLaunch (editor: string) =
        if bareCommand editor then
            executableAvailable editor
        else
            let first = editor.Split([| ' '; '\t' |], 2, StringSplitOptions.RemoveEmptyEntries)

            // Shell assignments, control syntax, quoted names, and expansions resolve when launched.
            let simple =
                first.Length > 0
                && bareCommand first[0]
                && not (first[0].Contains '=')
                && first[0] <> "exec"
                && first[0] <> "command"
                && editor.IndexOfAny([| '!'; '|'; '&'; ';'; '<'; '>'; '('; ')'; '\r'; '\n' |]) = -1

            App.Common.HostFilePath.linuxExecutable "/bin/sh"
            && (not simple || executableAvailable first[0])

    let available () = configuredEditor () |> canLaunch

    let private edit
        readOutput
        subject
        unchanged
        (initialText: string, extension: string)
        (cancellation: CancellationToken)
        =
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
                            return Error $"External editor exited with code %d{editor.ExitCode}. {unchanged}"
                        else
                            return Ok(readOutput path)
                finally
                    directory.Delete(true)
            with
            | :? DecoderFallbackException -> return Error $"{subject} is not valid UTF-8."
            | :? Win32Exception
            | :? IOException
            | :? InvalidDataException
            | :? UnauthorizedAccessException as failure -> return Error failure.Message
        }

    let run =
        let subject = "External editor draft"
        edit (BoundedIO.readUtf8File (1024 * 1024) subject) subject "Draft unchanged."
