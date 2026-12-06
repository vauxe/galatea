module internal AotTerminal

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.RegularExpressions
open System.Threading
open Galatea.Terminal
open Galatea.Tests
open AotProcess

type Terminal(executable, args, work, env: Map<string, string>, token: CancellationToken) =
    let master, slave = UnixPty.openPty ()

    let pid =
        try
            try
                let mutable size =
                    WindowSize(Rows = 40us, Columns = 120us, PixelWidth = 960us, PixelHeight = 640us)

                if Libc.ioctl (slave, 0x5414un, &size) <> 0 then
                    nativeError "TIOCSWINSZ"

                UnixPty.spawn
                    master
                    slave
                    [ 0..2 ]
                    (Some work)
                    false
                    (Path.Combine(env["PATH"], "setsid") :: "--ctty" :: executable :: args)
                    env
            finally
                Libc.close slave |> ignore
        with _ ->
            Libc.close master |> ignore
            reraise ()

    let mutable exited = false
    let buffer = Array.zeroCreate<byte> 65536
    let output = new MemoryStream()
    let poll = [| PollDescriptor(Descriptor = master, Events = 1s) |]

    let status () =
        match waitPid pid 1 with
        | Some(0, _) -> None
        | Some(_, status) ->
            exited <- true
            Some status
        | None -> invalidOp $"Lost PTY child {pid}"

    member _.Pid = pid
    member _.Text = Encoding.UTF8.GetString(output.GetBuffer(), 0, int output.Length)
    member this.Plain = Regex.Replace(this.Text, @"\x1b\[[0-?]*[ -/]*[@-~]", "")

    member _.Send(text: string) =
        let bytes = Encoding.UTF8.GetBytes text

        require
            (UnixPty.retryInterrupted (fun () -> Libc.writeBytes (master, bytes, unativeint bytes.Length)) =
                nativeint bytes.Length)
            "Short PTY write"

    member _.Pump() =
        match Libc.poll (poll, 50) with
        | -1 when Marshal.GetLastPInvokeError() = 4 -> ()
        | -1 -> nativeError "poll"
        | 0 -> ()
        | _ ->
            let count =
                UnixPty.retryInterrupted (fun () -> Libc.read (master, buffer, unativeint buffer.Length))

            if count >= 0n then
                require (output.Length + int64 count <= 32L * 1024L * 1024L) "Excess terminal output"
                output.Write(buffer, 0, int count)
            elif Marshal.GetLastPInvokeError() <> 5 then
                nativeError "read PTY"

    member this.Expect(pattern, seconds) =
        task {
            try
                return!
                    until token seconds $"PTY did not show {pattern}" (fun () ->
                        this.Pump()

                        match status () with
                        | Some code -> failwithf "PTY exited with wait status %d" code
                        | None when Regex.IsMatch(this.Plain, pattern, RegexOptions.IgnoreCase) -> Some()
                        | None -> None)
            with error ->
                // boundary: Attach the terminal's diagnostic output to a failed interaction.
                let plain = this.Plain
                raise (IOException($"{error.Message}: {plain[max 0 (plain.Length - 2200) ..]}", error))
        }

    member this.Finish() =
        task {
            let! code =
                until token 10. "PTY did not exit" (fun () ->
                    this.Pump()
                    status ())

            if code <> 0 then
                let plain = this.Plain
                failwithf "PTY exited with wait status %d: %s" code plain[max 0 (plain.Length - 1800) ..]
        }

    interface IDisposable with
        member _.Dispose() =
            try
                if not exited then
                    kill pid

                kill -pid

                if not exited then
                    waitPid pid 0 |> ignore

                while (waitPid -pid 0).IsSome do
                    ()
            finally
                Libc.close master |> ignore
                output.Dispose()

[<DllImport("libc", SetLastError = true)>]
extern nativeint private ptrace(int request, int pid, nativeint address, nativeint data)

let finishWithWorker (token: CancellationToken) (term: Terminal) worker =
    task {
        let trace request signal =
            if ptrace (request, worker, 0n, nativeint signal) = -1n then
                nativeError "ptrace"

        // Observe the real grandchild's exit before its TUI parent reaps it.
        trace 0x4206 0 // PTRACE_SEIZE
        term.Send "\u0003"

        // ptrace operations must stay on the OS thread that seized the worker.
        let timer = Stopwatch.StartNew()
        let mutable exited = false

        while not exited do
            token.ThrowIfCancellationRequested()
            term.Pump()

            match waitPid worker 1 with
            | Some(0, _) -> ()
            | Some(_, status) when status &&& 0xff = 0x7f -> trace 7 ((status >>> 8) &&& 0xff) // PTRACE_CONT with original signal
            | Some(_, status) ->
                require (status = 0) $"Avatar worker wait status {status}"
                exited <- true
            | None -> invalidOp "Lost traced avatar worker"

            if not exited && timer.Elapsed.TotalSeconds >= 12. then
                raise (TimeoutException "Avatar worker did not exit")

        return! term.Finish()
    }
