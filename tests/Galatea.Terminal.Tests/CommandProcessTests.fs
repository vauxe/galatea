module Galatea.Terminal.CommandProcessTests

open System
open System.IO
open System.Text
open System.Threading
open Expecto
open Galatea.Terminal

let private readAll (stream: Stream) (cancellation: CancellationToken) =
    task {
        use output = new MemoryStream()
        do! stream.CopyToAsync(output, cancellation)
        return Encoding.UTF8.GetString(output.ToArray())
    }

let private readUntil (stream: Stream) (expected: string) (cancellation: CancellationToken) =
    task {
        use output = new MemoryStream()
        let buffer = Array.zeroCreate<byte> 256
        let mutable text = ""

        while not (text.Contains(expected, StringComparison.Ordinal)) do
            let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)

            if count = 0 then
                failwith ("Command output closed before: " + expected)

            output.Write(buffer, 0, count)
            text <- Encoding.UTF8.GetString(output.ToArray())

        return text
    }

let tests =
    testList
        "command process"
        [ testList
              "integration"
              [ testCase "stdin is closed and output channels have no terminal"
                <| fun () ->
                    if OperatingSystem.IsLinux() then
                        let command =
                            "if test -t 0; then printf 'IN=yes '; else printf 'IN=no '; fi; "
                            + "if test -t 1; then printf 'OUT=yes '; else printf 'OUT=no '; fi; "
                            + "if test -t 2; then printf 'ERR=yes '; else printf 'ERR=no '; fi; "
                            + "if (: 2>/dev/null </dev/tty); then printf 'CTL=yes '; else printf 'CTL=no '; fi; "
                            + "if IFS= read -r line; then printf 'EOF=no\n'; else printf 'EOF=yes\n'; fi; "
                            + "printf 'ONLY_STDERR\n' >&2"

                        use child = UnixCommandProcess.Start(command, Path.GetTempPath())
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let stdoutTask = readAll child.StandardOutput timeout.Token
                        let stderrTask = readAll child.StandardError timeout.Token
                        let code = child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult()
                        let stdout = stdoutTask.GetAwaiter().GetResult()
                        let stderr = stderrTask.GetAwaiter().GetResult()
                        Expect.equal code 0 "the command exits successfully"

                        Expect.stringContains
                            stdout
                            "IN=no OUT=no ERR=no CTL=no EOF=yes"
                            "the command has no terminal and stdin is EOF"

                        Expect.isFalse
                            (stdout.Contains("ONLY_STDERR", StringComparison.Ordinal))
                            "stderr stays separate"

                        Expect.stringContains stderr "ONLY_STDERR" "stderr is captured in its own channel"

                testCase "exit status and output remain available after exit"
                <| fun () ->
                    if OperatingSystem.IsLinux() then
                        use child =
                            UnixCommandProcess.Start(
                                "printf 'FAST\n'; printf 'ERROR\n' >&2; exit 7",
                                Path.GetTempPath()
                            )

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let code = child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult()

                        let stdout =
                            readAll child.StandardOutput timeout.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                        let stderr =
                            readAll child.StandardError timeout.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                        Expect.equal code 7 "the shell exit code is retained"
                        Expect.equal stdout "FAST\n" "stdout remains readable after child exit"
                        Expect.equal stderr "ERROR\n" "stderr remains readable after child exit"

                testCase "pending output reads cancel and Stop reaps the command"
                <| fun () ->
                    if OperatingSystem.IsLinux() then
                        use child = UnixCommandProcess.Start("sleep 30", Path.GetTempPath())
                        use cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds 100.)
                        let buffer = Array.zeroCreate<byte> 32
                        let mutable canceled = false

                        try
                            child.StandardOutput
                                .ReadAsync(buffer.AsMemory(), cancellation.Token)
                                .AsTask()
                                .GetAwaiter()
                                .GetResult()
                            |> ignore
                        with :? OperationCanceledException ->
                            canceled <- true

                        Expect.isTrue canceled "a pending pipe read honors cancellation"
                        child.Stop()
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let code = child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult()
                        Expect.equal code 137 "stopping a command reports SIGKILL"

                testCase "Stop kills descendants that hold the output pipe"
                <| fun () ->
                    if OperatingSystem.IsLinux() then
                        use child =
                            UnixCommandProcess.Start("sleep 30 & printf 'READY\n'; wait", Path.GetTempPath())

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let output = readUntil child.StandardOutput "READY" timeout.Token
                        let prefix = output.GetAwaiter().GetResult()
                        Expect.stringContains prefix "READY" "the descendant is running"
                        child.Stop()
                        let code = child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult()

                        let remaining =
                            readAll child.StandardOutput timeout.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                        Expect.equal code 137 "the shell is killed"
                        Expect.equal remaining "" "the descendant releases the output pipe" ] ]
