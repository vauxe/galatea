namespace Galatea.Tui

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Runtime.ExceptionServices
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea

[<RequireQualifiedAccess>]
type internal ImageClipboard =
    | Wayland
    | X11
    | MacOS
    | Wsl

[<RequireQualifiedAccess>]
type ClipboardDelivery =
    | Native
    | Terminal

[<RequireQualifiedAccess>]
type internal ClipboardHelperAttempt =
    | Copied
    | Missing of string
    | Failed of string

/// Read images and route text copies for the current terminal client.
module ClientClipboard =
    let private powerShellArguments =
        [
            "-NoProfile"
            "-NonInteractive"
            "-Command"
            "$ErrorActionPreference = 'Stop'; try { $stdinStream = [Console]::OpenStandardInput(); $memory = New-Object System.IO.MemoryStream; $stdinStream.CopyTo($memory); $value = [System.Text.Encoding]::UTF8.GetString($memory.ToArray()); Set-Clipboard -Value $value; exit 0 } catch { [Console]::Error.WriteLine($_.ToString()); exit 1 }"
        ]

    let private isSet (variable: string) =
        not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable variable))

    let private clipboardCandidates isMacOS isSet =
        let isWsl = [ "WSL_DISTRO_NAME"; "WSL_INTEROP" ] |> List.exists isSet

        if isMacOS then
            [ "pbcopy", [] ]
        else
            [
                if isSet "WAYLAND_DISPLAY" then
                    "wl-copy", []
                if isSet "DISPLAY" then
                    "xclip", [ "-selection"; "clipboard"; "-i" ]
                if isWsl then
                    "powershell.exe", powerShellArguments
            ]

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
                match! runHelper (startInfo executable arguments) text cancellation with
                | Ok() -> return ClipboardHelperAttempt.Copied
                | Error reason -> return ClipboardHelperAttempt.Failed(executable + ": " + reason)
            with
            | :? Win32Exception as failure when failure.NativeErrorCode = 2 ->
                return ClipboardHelperAttempt.Missing(executable + ": " + failure.Message)
            // boundary: A helper can fail to start or drain its redirected output.
            | failure -> return ClipboardHelperAttempt.Failed(executable + ": " + failure.Message)
        }

    let internal copyTextWith
        environment
        isMacOS
        helper
        writeTerminal
        (text: string)
        (cancellation: CancellationToken)
        =
        let isSet name =
            environment name |> Option.exists (String.IsNullOrWhiteSpace >> not)

        let remote =
            [ "SSH_TTY"; "SSH_CONNECTION"; "SSH_CLIENT"; "MOSH_IP" ] |> List.exists isSet

        let writeViaTerminal () =
            task {
                let! result = writeTerminal text cancellation
                return Result.map (fun () -> ClipboardDelivery.Terminal) result
            }

        let rec attempt failures allMissing candidates =
            task {
                cancellation.ThrowIfCancellationRequested()

                match candidates with
                | [] when allMissing -> return! writeViaTerminal ()
                | [] -> return Error("System clipboard is unavailable: " + String.concat "; " (List.rev failures))
                | candidate :: rest ->
                    match! helper text cancellation candidate with
                    | ClipboardHelperAttempt.Copied -> return Ok ClipboardDelivery.Native
                    | ClipboardHelperAttempt.Missing failure -> return! attempt (failure :: failures) allMissing rest
                    | ClipboardHelperAttempt.Failed failure -> return! attempt (failure :: failures) false rest
            }

        match (if remote then [] else clipboardCandidates isMacOS isSet) with
        | [] -> writeViaTerminal ()
        | candidates ->
            match checkCopyText text with
            | Error problem -> Task.FromResult(Error problem)
            | Ok() -> attempt [] true candidates

    let internal copyText environment writeTerminal =
        copyTextWith environment (OperatingSystem.IsMacOS()) tryHelper writeTerminal

    let internal maximumImageBytes = 20 * 1024 * 1024
    let private imageLimit = "Clipboard image exceeds 20 MiB."
    let private maximumMetadataBytes = 16_384
    let private metadataLimit = "Clipboard metadata exceeds limit."
    let private privateFile = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

    module private Native =
        [<DllImport("libc")>]
        extern uint32 geteuid()

    let private createPrivateFile path =
        new FileStream(
            path,
            FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = privateFile)
        )

    let private imageExtension =
        function
        | "image/png" -> ".png"
        | "image/jpeg" -> ".jpg"
        | "image/gif" -> ".gif"
        | "image/webp" -> ".webp"
        | media -> invalidArg (nameof media) "Expected a supported image media type."

    let private stagingPrefix () =
        "galatea-clip-" + string<uint32>(Native.geteuid ()) + "-"

    let internal deleteStaged path =
        let normalize (path: string) =
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        try
            if File.Exists path then
                File.Delete path

            let parent = Directory.GetParent(path) |> nonNull
            let temporaryRoot = normalize (Path.GetTempPath())

            if
                parent.Name.StartsWith(stagingPrefix (), StringComparison.Ordinal)
                && HostPaths.samePath (normalize (parent.Parent |> nonNull).FullName) temporaryRoot
                && parent.Exists
                && (parent.EnumerateFileSystemInfos() |> Seq.isEmpty)
            then
                parent.Delete()
        with :? DirectoryNotFoundException ->
            ()

    let private stage expectedMedia (bytes: byte array) =
        let header = ReadOnlySpan bytes

        let media =
            if header.StartsWith [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |] then
                Some "image/png"
            elif header.StartsWith [| 255uy; 216uy; 255uy |] then
                Some "image/jpeg"
            elif header.StartsWith "GIF87a"B || header.StartsWith "GIF89a"B then
                Some "image/gif"
            elif
                header.Length >= 12
                && header.StartsWith "RIFF"B
                && header.Slice(8, 4).SequenceEqual "WEBP"B
            then
                Some "image/webp"
            else
                None

        match media with
        | _ when bytes.Length > maximumImageBytes -> Error imageLimit
        | None -> Error "Clipboard data does not have a PNG, JPEG, GIF, or WebP signature."
        | Some media when expectedMedia |> Option.exists ((<>) media) ->
            Error "Clipboard image does not match its file extension."
        | Some media ->
            let extension = imageExtension media
            let directory = Directory.CreateTempSubdirectory(stagingPrefix ())
            let stem = Guid.NewGuid().ToString("N")
            let path = Path.Combine(directory.FullName, stem + extension)
            let mutable completed = false

            try
                do
                    use file = createPrivateFile path
                    file.Write bytes

                completed <- true
                Ok(Some(path, "clip-" + stem.Substring(0, 8) + extension))
            finally
                if not completed then
                    directory.Delete(true)

    let private stageFile (path: string) =
        let media =
            match Path.GetExtension(path).ToLowerInvariant() with
            | ".png" -> Some "image/png"
            | ".jpg"
            | ".jpeg" -> Some "image/jpeg"
            | ".gif" -> Some "image/gif"
            | ".webp" -> Some "image/webp"
            | _ -> None

        match media with
        | Some _ when File.Exists path ->
            use file = SafeFs.openFile path

            if file.Length > int64 maximumImageBytes then
                Error imageLimit
            else
                BoundedIO.readOpenFile maximumImageBytes "Clipboard image" file |> stage media
        | _ -> Ok None

    let private stageTextPath (text: string) =
        let path = text.Trim()

        let path =
            if
                path.Length >= 2
                && (path[0] = '"' || path[0] = '\'')
                && path[0] = path[path.Length - 1]
            then
                path[1 .. path.Length - 2]
            else
                path

        if
            not (Path.IsPathFullyQualified path)
            || path.StartsWith("//", StringComparison.Ordinal)
            || path.AsSpan().IndexOfAny('\r', '\n', '\000') >= 0
        then
            Ok None
        else
            stageFile path

    let private stageUriList gnome (text: string) =
        let lines =
            text.Split('\n', StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun line -> not (line.StartsWith('#')))
            |> Array.toList

        let files =
            match gnome, lines with
            | true, ("copy" | "cut") :: files -> files
            | false, files -> files
            | _ -> []

        match files with
        | [ file ] ->
            match Uri.TryCreate(file, UriKind.Absolute) with
            | true, uri ->
                let uri = nonNull uri

                if
                    uri.IsFile
                    && (uri.Host.Length = 0
                        || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                then
                    stageFile uri.LocalPath
                else
                    Ok None
            | _ -> Ok None
        | _ -> Ok None

    let private imagePowerShell =
        """$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$stdout = [Console]::OpenStandardOutput()
$image = [Windows.Forms.Clipboard]::GetImage()
if ($null -ne $image) {
    $buffer = New-Object System.IO.MemoryStream
    try {
        $image.Save($buffer, [Drawing.Imaging.ImageFormat]::Png)
        if ($buffer.Length -gt 20971520) { throw 'Clipboard image exceeds 20 MiB.' }
        $stdout.WriteByte(0)
        $buffer.WriteTo($stdout)
    } finally { $buffer.Dispose(); $image.Dispose() }
    exit
}
$files = [Windows.Forms.Clipboard]::GetFileDropList()
if ($files.Count -gt 1) { exit }
if ($files.Count -eq 1) {
    $path = $files[0]
} else {
    $path = [Windows.Forms.Clipboard]::GetText().Trim()
    if ($path.Length -ge 2 -and ($path[0] -eq '"' -or $path[0] -eq "'") -and $path[0] -eq $path[$path.Length - 1]) {
        $path = $path.Substring(1, $path.Length - 2)
    }
    if ($path -match '[\r\n\x00]') { exit }
    if ($path.StartsWith('/') -and -not $path.StartsWith('//')) {
        $text = [Text.Encoding]::UTF8.GetBytes($path)
        if ($text.Length -le 16384) {
            $stdout.WriteByte(5)
            $stdout.Write($text, 0, $text.Length)
        }
        exit
    }
}
if ($path -notmatch '^(?:[a-z]:[\\/]|\\\\(?:wsl\$|wsl\.localhost)\\)' -or -not [IO.File]::Exists($path)) { exit }
$format = switch -Regex ([IO.Path]::GetExtension($path)) {
    '^\.png$' { 1 }
    '^\.jpe?g$' { 2 }
    '^\.gif$' { 3 }
    '^\.webp$' { 4 }
    default { 0 }
}
if ($format -eq 0) { exit }
$file = [IO.File]::OpenRead($path)
try {
    if ($file.Length -gt 20971520) { throw 'Clipboard image exceeds 20 MiB.' }
    $stdout.WriteByte($format)
    $file.CopyTo($stdout)
} finally { $file.Dispose() }"""

    let private stageWindows (bytes: byte array) =
        if bytes.Length = 0 then
            Ok None
        else
            let payload = bytes[1..]

            match bytes[0] with
            | 0uy -> stage None payload
            | 1uy -> stage (Some "image/png") payload
            | 2uy -> stage (Some "image/jpeg") payload
            | 3uy -> stage (Some "image/gif") payload
            | 4uy -> stage (Some "image/webp") payload
            | 5uy -> Encoding.UTF8.GetString payload |> stageFile
            | _ -> Error "Windows clipboard helper returned an unknown format."

    let private imageAppleScript =
        """use framework "AppKit"
use scripting additions

on available(imageInfo)
    if imageInfo is {} then return false
    if (item 2 of item 1 of imageInfo) > 20971520 then error "Clipboard image exceeds 20 MiB."
    return true
end available

on run argv
    if my available(clipboard info for «class PNGf») then
        set imageData to the clipboard as «class PNGf»
    else if my available(clipboard info for «class JPEG») then
        set imageData to the clipboard as «class JPEG»
    else if my available(clipboard info for «class GIFf») then
        set imageData to the clipboard as «class GIFf»
    else if (clipboard info for «class furl») is not {} then
        set itemsOnPasteboard to (current application's NSPasteboard's generalPasteboard()'s pasteboardItems())
        if (itemsOnPasteboard's |count|()) is not 1 then return "empty"
        return "file" & linefeed & (POSIX path of (the clipboard as «class furl»))
    else
        set textInfo to clipboard info for «class utf8»
        if textInfo is {} then return "empty"
        if (item 2 of item 1 of textInfo) > 16384 then return "empty"
        return "text" & linefeed & (the clipboard as «class utf8»)
    end if
    set destination to open for access (POSIX file (item 1 of argv)) with write permission
    try
        write imageData to destination
    on error reason number code
        close access destination
        error reason number code
    end try
    close access destination
    return "image"
end run"""

    let internal runImageHelper limit overflowMessage (executable, arguments) (cancellation: CancellationToken) =
        task {
            use helper = new Process(StartInfo = startInfo executable arguments)

            if not (helper.Start()) then
                raise (IOException "Clipboard helper failed to start.")

            helper.StandardInput.Close()
            use _cancel = cancellation.Register(fun () -> stop helper)

            use streamCancel = CancellationTokenSource.CreateLinkedTokenSource cancellation

            let read maximum message stream =
                task {
                    try
                        return!
                            BoundedIO.readStreamUsing maximum (fun () -> InvalidDataException message) (fun buffer ->
                                (stream: Stream).ReadAsync(buffer, streamCancel.Token))
                    with
                    | :? InvalidDataException
                    | :? IOException as failure ->
                        streamCancel.Cancel()
                        stop helper
                        ExceptionDispatchInfo.Throw failure
                        return raise failure
                }

            let stdout = read (int64 limit) overflowMessage helper.StandardOutput.BaseStream

            let stderr =
                read 8192L "Clipboard helper diagnostics exceed their byte limit." helper.StandardError.BaseStream

            let! output = Task.WhenAll(stdout, stderr)
            do! helper.WaitForExitAsync cancellation
            return helper.ExitCode, output[0], Encoding.UTF8.GetString output[1]
        }

    let internal readImageWith
        (run: int -> string -> (string * string list) -> CancellationToken -> Task<int * byte array * string>)
        backend
        x11Available
        (cancellation: CancellationToken)
        =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 5.)

            let run limit overflowMessage executable arguments =
                run limit overflowMessage (executable, arguments) deadline.Token

            let failure executable code (error: string) =
                if String.IsNullOrWhiteSpace error then
                    Error $"%s{executable} exited with code %d{code}."
                else
                    Error(executable + ": " + error.Trim())

            let fromSelection executable listArgs targetArgs (empty: string -> bool) =
                task {
                    match! run maximumMetadataBytes metadataLimit executable listArgs with
                    | 0, types, _ ->
                        let targets =
                            Encoding.UTF8
                                .GetString(types)
                                .Split(
                                    [| '\n'; '\r' |],
                                    StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries
                                )
                            |> Set.ofArray

                        let supported =
                            [
                                "image/png"
                                "image/webp"
                                "image/jpeg"
                                "image/gif"
                                "text/uri-list"
                                "x-special/gnome-copied-files"
                                "text/plain;charset=utf-8"
                                "text/plain; charset=utf-8"
                                "text/plain"
                                "UTF8_STRING"
                            ]

                        match List.tryFind targets.Contains supported with
                        | None -> return Ok None
                        | Some mime ->
                            let image = mime.StartsWith("image/", StringComparison.Ordinal)

                            let limit, overflow =
                                if image then
                                    maximumImageBytes, imageLimit
                                else
                                    maximumMetadataBytes, metadataLimit

                            try
                                match! run limit overflow executable (targetArgs mime) with
                                | 0, bytes, _ when image -> return stage None bytes
                                | 0, bytes, _ ->
                                    let text = Encoding.UTF8.GetString bytes

                                    return
                                        match mime with
                                        | "text/uri-list" -> stageUriList false text
                                        | "x-special/gnome-copied-files" -> stageUriList true text
                                        | _ -> stageTextPath text
                                | code, _, error -> return failure executable code error
                            with :? InvalidDataException as error when not image && error.Message = metadataLimit ->
                                return Ok None
                    | _, _, error when empty error -> return Ok None
                    | code, _, error -> return failure executable code error
                }

            let x11 () =
                let arguments mime =
                    [ "-selection"; "clipboard"; "-t"; mime; "-o" ]

                fromSelection "xclip" (arguments "TARGETS") arguments (fun error ->
                    error.Contains("no owner", StringComparison.OrdinalIgnoreCase)
                    || error.Contains("target TARGETS not available", StringComparison.OrdinalIgnoreCase))

            try
                match backend with
                | ImageClipboard.Wayland ->
                    try
                        return!
                            fromSelection
                                "wl-paste"
                                [ "--list-types" ]
                                (fun mime -> [ "--no-newline"; "--type"; mime ])
                                (fun error -> error.Contains("Nothing is copied", StringComparison.Ordinal))
                    with :? Win32Exception when x11Available ->
                        return! x11 ()
                | ImageClipboard.X11 -> return! x11 ()
                | ImageClipboard.Wsl ->
                    let executable = "powershell.exe"

                    match!
                        run
                            (maximumImageBytes + 1)
                            imageLimit
                            executable
                            [ "-NoProfile"; "-NonInteractive"; "-STA"; "-Command"; imagePowerShell ]
                    with
                    | 0, bytes, _ -> return stageWindows bytes
                    | code, _, error -> return failure executable code error
                | ImageClipboard.MacOS ->
                    let directory = Directory.CreateTempSubdirectory(stagingPrefix ())

                    try
                        let path = Path.Combine(directory.FullName, "paste")

                        do
                            use _file = createPrivateFile path
                            ()

                        match!
                            run (maximumMetadataBytes + 6) metadataLimit "osascript" [ "-e"; imageAppleScript; path ]
                        with
                        | 0, bytes, _ ->
                            let reply = Encoding.UTF8.GetString bytes

                            let reply =
                                if reply.EndsWith('\n') then
                                    reply[.. reply.Length - 2]
                                else
                                    reply

                            return
                                match reply with
                                | "empty" -> Ok None
                                | "image" ->
                                    BoundedIO.readDirectFile maximumImageBytes "Clipboard image" path |> stage None
                                | value when value.StartsWith("file\n", StringComparison.Ordinal) ->
                                    stageFile value[5..]
                                | value when value.StartsWith("text\n", StringComparison.Ordinal) ->
                                    stageTextPath value[5..]
                                | _ -> Error "macOS clipboard helper returned an unknown format."
                        | code, _, error -> return failure "osascript" code error
                    finally
                        directory.Delete(true)
            with
            | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error "Clipboard image helper timed out."
            | :? Win32Exception
            | :? IOException
            | :? InvalidDataException
            | :? NotSupportedException
            | :? UnauthorizedAccessException as error -> return Error error.Message
        }

    let readImage (cancellation: CancellationToken) =
        let backend =
            if OperatingSystem.IsMacOS() then
                Some ImageClipboard.MacOS
            elif isSet "WSL_DISTRO_NAME" || isSet "WSL_INTEROP" then
                Some ImageClipboard.Wsl
            elif isSet "WAYLAND_DISPLAY" then
                Some ImageClipboard.Wayland
            elif isSet "DISPLAY" then
                Some ImageClipboard.X11
            else
                None

        match backend with
        | Some backend -> readImageWith runImageHelper backend (isSet "DISPLAY") cancellation
        | None -> Task.FromResult(Error "No graphical clipboard session is available.")

    let internal readText (cancellation: CancellationToken) =
        task {
            use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
            timeout.CancelAfter(TimeSpan.FromSeconds 5.)

            let command =
                if OperatingSystem.IsMacOS() then
                    "pbpaste", []
                elif isSet "WSL_DISTRO_NAME" || isSet "WSL_INTEROP" then
                    "powershell.exe",
                    [
                        "-NoProfile"
                        "-NonInteractive"
                        "-Command"
                        "[Console]::OutputEncoding=[Text.Encoding]::UTF8; [Console]::Write((Get-Clipboard -Raw))"
                    ]
                elif isSet "WAYLAND_DISPLAY" then
                    "wl-paste", [ "--no-newline"; "--type"; "text" ]
                else
                    "xclip", [ "-selection"; "clipboard"; "-o" ]

            let! code, bytes, error =
                runImageHelper 1048576 "Clipboard text exceeds 1 MiB." command timeout.Token

            return if code = 0 then Ok(Utf8.decode bytes) else Error error
        }
