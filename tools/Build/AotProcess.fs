module internal AotProcess

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Galatea.Tests

let require condition message =
    if not condition then
        invalidOp message

let until (token: CancellationToken) seconds description probe =
    let timer = Stopwatch.StartNew()

    let rec loop () =
        token.ThrowIfCancellationRequested()

        match probe () with
        | Some value -> value
        | None when timer.Elapsed.TotalSeconds >= seconds -> raise (TimeoutException description)
        | None ->
            Thread.Sleep 20
            loop ()

    loop ()

let capture (token: CancellationToken) directory environment executable arguments =
    let info =
        ProcessStartInfo(
            executable,
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        )

    info.Environment.Clear()

    for KeyValue(key, value) in environment do
        info.Environment.Add(key, value)

    for arg in arguments do
        info.ArgumentList.Add arg

    use child = new Process(StartInfo = info)
    require (child.Start()) $"Could not start {executable}"

    try
        child.StandardInput.Close()
        use deadline = CancellationTokenSource.CreateLinkedTokenSource(token)
        deadline.CancelAfter(TimeSpan.FromSeconds 90.)
        let limit = 4 * 1024 * 1024
        let tailLength = 2600

        let drain name (reader: StreamReader) =
            task {
                use bytes = new MemoryStream()
                let buffer = Array.zeroCreate<byte> 8192
                let mutable reading = true

                while reading do
                    let! count = reader.BaseStream.ReadAsync(buffer.AsMemory(), deadline.Token)
                    bytes.Write(buffer, 0, count)

                    if bytes.Length > int64 limit then
                        deadline.Cancel()

                        let tail =
                            reader.CurrentEncoding.GetString(
                                bytes.GetBuffer(),
                                int bytes.Length - tailLength,
                                tailLength
                            )

                        invalidOp $"{executable} {name} exceeded {limit} bytes: {tail}"

                    reading <- count <> 0

                bytes.Position <- 0L
                use text = new StreamReader(bytes, reader.CurrentEncoding)
                return text.ReadToEnd()
            }

        let streams =
            Task
                .WhenAll(drain "stdout" child.StandardOutput, drain "stderr" child.StandardError)
                .GetAwaiter()
                .GetResult()

        child.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult()
        let output, error = streams[0], streams[1]

        if child.ExitCode <> 0 then
            failwithf
                "%s %s exited %d: %s %s"
                executable
                (String.concat " " arguments)
                child.ExitCode
                error[max 0 (error.Length - tailLength) ..]
                output[max 0 (output.Length - tailLength) ..]

        output
    finally
        if not child.HasExited then
            child.Kill(true)
            child.WaitForExit()

[<DllImport("libc", SetLastError = true)>]
extern int private prctl(int option, nativeint value, nativeint a, nativeint b, nativeint c)

[<DllImport("libc", SetLastError = true)>]
extern int private getpgid(int pid)

let nativeError operation =
    let code = Marshal.GetLastPInvokeError()
    raise (Win32Exception(code, $"{operation} failed (errno {code})"))

let children pid =
    Directory.GetDirectories($"/proc/{pid}/task")
    |> Seq.map (fun task -> Path.Combine(task, "children"))
    |> Seq.collect (fun file ->
        try
            File.ReadAllText(file).Split(' ', StringSplitOptions.RemoveEmptyEntries)
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> [||])
    |> Seq.map int
    |> Seq.distinct
    |> Seq.toArray

let rec waitPid pid flags =
    let mutable status = 0

    match UnixPty.waitpid (pid, &status, flags) with
    | -1 when Marshal.GetLastPInvokeError() = 4 -> waitPid pid flags
    | -1 when Marshal.GetLastPInvokeError() = 10 -> None // ECHILD
    | -1 -> nativeError "waitpid"
    | result -> Some(result, status)

let kill pid =
    if UnixPty.kill (pid, 9) < 0 && Marshal.GetLastPInvokeError() <> 3 then
        nativeError "kill"

let gone token pids =
    until token 3. $"Processes survived their owner: {pids}" (fun () ->
        for pid in pids do
            waitPid pid 1 |> ignore

        if pids |> List.exists (fun pid -> Directory.Exists $"/proc/{pid}") then
            None
        else
            Some())

let noChildren () =
    require (waitPid -1 1 = None) "Children remained after host shutdown."

let private cleanup () =
    let rec sweep () =
        match waitPid -1 1 with
        | None -> Some()
        | Some(0, _) ->
            for pid in children Environment.ProcessId do
                let group = getpgid pid

                if group > 0 then
                    kill (if group = getpgid 0 then pid else -group)
                elif Marshal.GetLastPInvokeError() <> 3 then
                    nativeError "getpgid"

            None
        | Some _ -> sweep ()

    until CancellationToken.None 10. "Could not reap smoke descendants" sweep

let withDescendants action =
    use cancel = new CancellationTokenSource()

    let handle (context: PosixSignalContext) =
        context.Cancel <- true
        cancel.Cancel()

    use interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, handle)
    use terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, handle)
    use hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, handle)

    if prctl (36, 1n, 0n, 0n, 0n) <> 0 then
        nativeError "PR_SET_CHILD_SUBREAPER"

    try
        let root = Directory.CreateTempSubdirectory("ga-aot-")

        try
            action cancel.Token root.FullName
        finally
            cleanup ()
            root.Delete true
    finally
        if prctl (36, 0n, 0n, 0n, 0n) <> 0 then
            nativeError "PR_SET_CHILD_SUBREAPER"
