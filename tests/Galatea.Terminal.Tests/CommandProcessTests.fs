module Galatea.Terminal.CommandProcessTests

open System
open System.IO
open System.Text
open System.Threading
open Galatea.App.Common
open Expecto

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
              [ testCaseTask "stdin is closed and output channels have no terminal"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            let command =
                                "if test -t 0; then printf 'IN=yes '; else printf 'IN=no '; fi; "
                                + "if test -t 1; then printf 'OUT=yes '; else printf 'OUT=no '; fi; "
                                + "if test -t 2; then printf 'ERR=yes '; else printf 'ERR=no '; fi; "
                                + "if IFS= read -r line; then printf 'EOF=no\n'; else printf 'EOF=yes\n'; fi; "
                                + "printf 'ONLY_STDERR\n' >&2"

                            use child = CommandProcess.Start(command, Path.GetTempPath())
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let stdoutTask = readAll child.StandardOutput timeout.Token
                            let stderrTask = readAll child.StandardError timeout.Token
                            let! code = child.WaitForExitAsync(timeout.Token)
                            let! stdout = stdoutTask
                            let! stderr = stderrTask
                            Expect.equal code 0 "the command exits successfully"

                            Expect.stringContains
                                stdout
                                "IN=no OUT=no ERR=no EOF=yes"
                                "the standard streams are pipes and stdin is EOF"

                            Expect.isFalse
                                (stdout.Contains("ONLY_STDERR", StringComparison.Ordinal))
                                "stderr stays separate"

                            Expect.stringContains stderr "ONLY_STDERR" "stderr is captured in its own channel"
                    }

                testCaseTask "exit status and output remain available after exit"
                <| fun () ->
                    task {
                        use child =
                            CommandProcess.Start("printf 'FAST\n'; printf 'ERROR\n' >&2; exit 7", Path.GetTempPath())

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let! code = child.WaitForExitAsync(timeout.Token)
                        let! stdout = (readAll child.StandardOutput timeout.Token)
                        let! stderr = (readAll child.StandardError timeout.Token)
                        Expect.equal code 7 "the shell exit code is retained"
                        Expect.equal stdout "FAST\n" "stdout remains readable after child exit"
                        Expect.equal stderr "ERROR\n" "stderr remains readable after child exit"
                    }

                testCaseTask "pending output reads cancel and Stop reaps the command"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            use child = CommandProcess.Start("sleep 30", Path.GetTempPath())
                            use cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds 100.)
                            let buffer = Array.zeroCreate<byte> 32
                            let mutable canceled = false

                            try
                                let! awaited7 =
                                    child.StandardOutput.ReadAsync(buffer.AsMemory(), cancellation.Token).AsTask()

                                awaited7 |> ignore
                            with :? OperationCanceledException ->
                                canceled <- true

                            Expect.isTrue canceled "a pending pipe read honors cancellation"
                            child.Stop()
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let! code = child.WaitForExitAsync(timeout.Token)
                            Expect.equal code 137 "stopping a command reports SIGKILL"
                            child.Dispose()
                    }

                testCaseTask "Stop kills descendants that hold the output pipe"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            use child =
                                CommandProcess.Start("sleep 30 & printf 'READY\n'; wait", Path.GetTempPath())

                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let output = readUntil child.StandardOutput "READY" timeout.Token
                            let! prefix = output
                            Expect.stringContains prefix "READY" "the descendant is running"
                            child.Stop()
                            let! code = child.WaitForExitAsync(timeout.Token)
                            let! remaining = (readAll child.StandardOutput timeout.Token)
                            Expect.equal code 137 "the shell is killed"
                            Expect.equal remaining "" "the descendant releases the output pipe"
                    } ] ]
