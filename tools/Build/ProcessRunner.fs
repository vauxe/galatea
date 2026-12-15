module internal ProcessRunner

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea

[<DllImport("libc", SetLastError = true)>]
extern int private kill(int pid, int signal)

let repo = Path.GetFullPath("../..", __SOURCE_DIRECTORY__)

let private command directory executable arguments =
    let info =
        ProcessStartInfo(executable, WorkingDirectory = directory, UseShellExecute = false)

    for argument in arguments do
        info.ArgumentList.Add argument

    info

let private start (info: ProcessStartInfo) =
    match Process.Start info with
    | null -> raise (IOException $"Could not start {info.FileName}.")
    | child -> child

let run directory executable arguments =
    use child = start (command directory executable arguments)
    child.WaitForExit()

    if child.ExitCode <> 0 then
        failwithf "Command '%s %s' failed with exit code %d." executable (String.concat " " arguments) child.ExitCode

let publish directory output options =
    let args =
        [ "publish"; "src/Galatea/Galatea.fsproj"; "-c"; "Release"; "-o"; output ]

    run directory "dotnet" (args @ options)

let executable directory execute =
    let file = FileInfo(Path.Combine(directory, "galatea"))

    if
        not file.Exists
        || not (isNull file.LinkTarget)
        || file.Length = 0L
        || File.GetUnixFileMode(file.FullName) &&& execute = enum 0
    then
        invalidOp $"Expected a regular executable at {file.FullName}."

    file

let private setsid = "/usr/bin/setsid"
let private useSetsid = OperatingSystem.IsLinux() && File.Exists setsid

let private redirected (info: ProcessStartInfo) =
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true

    if useSetsid then
        info.ArgumentList.Insert(0, info.FileName)
        info.FileName <- setsid

    start info

let private killOnly (child: Process) pid =
    // boundary: Best-effort teardown runs on timer/signal callbacks and must not mask primary errors.
    if useSetsid then
        kill (-pid, 9) |> ignore

    try
        if not child.HasExited then
            child.Kill true
    with
    | :? InvalidOperationException
    | :? ComponentModel.Win32Exception
    | :? AggregateException -> ()

let private stop (child: Process) =
    killOnly child child.Id
    child.WaitForExit 5000 |> ignore

let private bufferSize = 8192

let private drain (reader: StreamReader) (deadline: CancellationTokenSource) record =
    task {
        let buffer = Array.zeroCreate<byte> bufferSize
        let mutable reading = true

        try
            while reading do
                let! count = reader.BaseStream.ReadAsync(buffer.AsMemory(), deadline.Token)
                if count = 0 then reading <- false else record buffer count
        with error ->
            // boundary: Cancel the other pipe and process wait before joining them.
            deadline.Cancel()
            Runtime.ExceptionServices.ExceptionDispatchInfo.Throw error
    }

let runLogged executable arguments environment (timeout: TimeSpan) (log: string) =
    task {
        let info = command repo executable arguments

        for key, value in environment do
            info.Environment[key] <- value

        use file = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.Read)
        let gate = Lock()
        let tail = Array.zeroCreate<byte> bufferSize
        let mutable tailLength = 0

        let record (buffer: byte array) count =
            Sync.withLock gate (fun () ->
                let head = min count (1024 * 1024 - int file.Position)
                file.Write(buffer, 0, head)
                let extra = count - head

                if extra > 0 then
                    let keep = min tailLength (tail.Length - extra)
                    Array.Copy(tail, tailLength - keep, tail, 0, keep)
                    Array.Copy(buffer, head, tail, keep, extra)
                    tailLength <- keep + extra)

        use deadline = new CancellationTokenSource(timeout)
        use child = redirected info
        let pid = child.Id

        try
            try
                // Drain pipes before WaitForExitAsync so the unreaped zombie pins pid for setsid kills.
                use cancel = deadline.Token.Register(fun () -> killOnly child pid)
                child.StandardInput.Close()

                let! _ =
                    Task.WhenAll(drain child.StandardOutput deadline record, drain child.StandardError deadline record)

                do! child.WaitForExitAsync deadline.Token
                cancel.Dispose()
                deadline.Token.ThrowIfCancellationRequested()
                return child.ExitCode
            with :? OperationCanceledException as error ->
                return raise (TimeoutException($"Test process exceeded {timeout}.", error))
        finally
            if not child.HasExited then
                stop child

            if tailLength > 0 then
                file.Write(Encoding.UTF8.GetBytes "\n[Test output limit exceeded. Showing final output.]\n")
                file.Write(tail, 0, tailLength)
    }

let captureResult (token: CancellationToken) directory environment executable arguments =
    task {
        let info = command directory executable arguments
        info.Environment.Clear()

        for key, value in environment do
            info.Environment.Add(key, value)

        use deadline = CancellationTokenSource.CreateLinkedTokenSource token
        deadline.CancelAfter(TimeSpan.FromSeconds 90.)
        let tail (text: string) = text[max 0 (text.Length - 2600) ..]

        let read name reader =
            task {
                use bytes = new MemoryStream()

                let text () =
                    Encoding.UTF8.GetString(bytes.GetBuffer(), 0, int bytes.Length)

                do!
                    drain reader deadline (fun buffer count ->
                        bytes.Write(buffer, 0, count)

                        if bytes.Length > 4L * 1024L * 1024L then
                            invalidOp $"{executable} {name} exceeded 4 MiB: {tail (text ())}")

                return text ()
            }

        token.ThrowIfCancellationRequested()
        use child = redirected info
        let pid = child.Id

        let mutable stdout, stderr = "", ""

        try
            use cancel = deadline.Token.Register(fun () -> killOnly child pid)
            child.StandardInput.Close()

            let! streams =
                Task.WhenAll(read "stdout" child.StandardOutput, read "stderr" child.StandardError)

            do! child.WaitForExitAsync deadline.Token
            cancel.Dispose()
            deadline.Token.ThrowIfCancellationRequested()
            stdout <- streams[0]
            stderr <- streams[1]
        with error ->
            // boundary: Reap the child before propagating the original capture failure.
            if not child.HasExited then
                stop child

            Runtime.ExceptionServices.ExceptionDispatchInfo.Throw error

        if child.ExitCode = 0 then
            return Ok stdout
        else
            return Error(child.ExitCode, tail stderr, tail stdout)
    }

let capture token directory environment executable arguments =
    task {
        match! captureResult token directory environment executable arguments with
        | Ok stdout -> return stdout
        | Error(code, stderr, stdout) ->
            return failwithf "%s %s exited %d: %s %s" executable (String.concat " " arguments) code stderr stdout
    }
