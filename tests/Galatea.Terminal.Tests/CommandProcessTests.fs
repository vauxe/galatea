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
        [
            testList
                "unit"
                [
                    testCase "a successful group signal completes cleanup without checking exit"
                    <| fun () ->
                        let stopped =
                            ProcessGroup.tryStop (fun () -> 0, 0) (fun () ->
                                failtest "A successful signal needs no exit check.")

                        Expect.isTrue stopped "the group was signaled"

                    testCase "a missing group before child exit leaves cleanup pending"
                    <| fun () ->
                        let mutable signals = 0

                        let stopped =
                            ProcessGroup.tryStop
                                (fun () ->
                                    signals <- signals + 1
                                    -1, 3)
                                (fun () -> false)

                        Expect.isFalse stopped "later lifecycle calls must retry cleanup"
                        Expect.equal signals 1 "a running child uses the process-tree fallback"

                    testCase "a group created between ESRCH and child exit is signaled again"
                    <| fun () ->
                        let calls = ResizeArray<string>()
                        let mutable descendantAlive = false

                        let stopped =
                            ProcessGroup.tryStop
                                (fun () ->
                                    calls.Add "signal"

                                    if calls.Count = 1 then
                                        descendantAlive <- true
                                        -1, 3
                                    else
                                        descendantAlive <- false
                                        0, 0)
                                (fun () ->
                                    calls.Add "exit"
                                    true)

                        Expect.isTrue stopped "cleanup completes after the retry"
                        Expect.isFalse descendantAlive "the descendant cannot survive cleanup"
                        Expect.sequenceEqual calls [ "signal"; "exit"; "signal" ] "exit precedes the retry"

                    testCase "a missing group after confirmed exit completes cleanup"
                    <| fun () ->
                        let mutable signals = 0

                        let stopped =
                            ProcessGroup.tryStop
                                (fun () ->
                                    signals <- signals + 1
                                    -1, 3)
                                (fun () -> true)

                        Expect.isTrue stopped "the group is absent after exit"
                        Expect.equal signals 2 "ESRCH is confirmed after observing child exit"

                    for failedSignal in [ 1; 2 ] do
                        testCase $"signal %d{failedSignal} preserves non-ESRCH errors"
                        <| fun () ->
                            let mutable signals = 0

                            try
                                ProcessGroup.tryStop
                                    (fun () ->
                                        signals <- signals + 1
                                        -1, (if signals = failedSignal then 1 else 3))
                                    (fun () -> true)
                                |> ignore

                                failtest "The signal error must propagate."
                            with :? ComponentModel.Win32Exception as error ->
                                Expect.equal error.NativeErrorCode 1 "the original errno is retained"
                                Expect.equal signals failedSignal "cleanup stops at the failed signal"
                ]

            testList
                "integration"
                [
                    testCaseTask "concurrent process disposal never leaks ObjectDisposedException from wait"
                    <| fun () ->
                        task {
                            for _ in 1..30 do
                                let child = CommandProcess.Start("exit 0", Path.GetTempPath())
                                let waiting = child.WaitForExitAsync CancellationToken.None
                                child.Dispose()

                                try
                                    let! code = waiting.WaitAsync(TimeSpan.FromSeconds 5.)
                                    Expect.equal code 0 "completed exit code"
                                with :? OperationCanceledException ->
                                    ()

                                try
                                    let! _ = child.WaitForExitAsync CancellationToken.None
                                    failtest "a disposed command must refuse waiting"
                                with :? OperationCanceledException ->
                                    ()
                        }

                    testCaseTask "stdin is closed and output channels have no terminal"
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
                            else
                                skiptest "Linux process/shell required"
                        }

                    testCaseTask "exit status and output remain available after exit"
                    <| fun () ->
                        task {
                            use child =
                                CommandProcess.Start(
                                    "printf 'FAST\n'; printf 'ERROR\n' >&2; exit 7",
                                    Path.GetTempPath()
                                )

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
                            else
                                skiptest "Linux process/shell required"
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
                            else
                                skiptest "Linux process/shell required"
                        }
                ]
        ]
