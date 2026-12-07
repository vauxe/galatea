module Galatea.App.ClientUserShellTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Tui

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-user-shell-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

let private awaitResult (work: Task<'T>) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 10.) }

let private alive pid =
    let path = $"/proc/%d{pid}/stat"

    try
        let stat = File.ReadAllText path

        match stat.Substring(stat.LastIndexOf(')') + 2, 1) with
        | "Z"
        | "X" -> false
        | _ -> true
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> false
    | :? IOException when not (Directory.Exists(Path.GetDirectoryName path)) -> false

let tests =
    testList
        "client user shell/integration"
        [
            testCaseTask "cancellation before launch never executes the command"
            <| fun () ->
                task {
                    if OperatingSystem.IsLinux() then
                        do!
                            temporary (fun root ->
                                task {
                                    use shell =
                                        new UserShell(
                                            "printf unexpected > created.txt",
                                            root,
                                            (fun _ -> Task.FromResult())
                                        )

                                    shell.Stop()
                                    let! result = shell.Run(CancellationToken.None) |> awaitResult
                                    Expect.isTrue result.interrupted "pre-launch cancellation recorded"
                                    Expect.isFalse result.captured "no child was started"
                                    Expect.isNone result.problem "cancellation is not a launch error"

                                    return
                                        Expect.isFalse
                                            (File.Exists(Path.Combine(root, "created.txt")))
                                            "command had no side effects"
                                })
                    else
                        skiptest "Linux process/shell required"
                }
            testCaseTask "commands have EOF input, no terminal, and separate bounded output"
            <| fun () ->
                task {
                    if OperatingSystem.IsLinux() then
                        do!
                            temporary (fun root ->
                                task {
                                    use shell =
                                        new UserShell(
                                            "if test -t 0 || test -t 1 || test -t 2; then exit 9; fi; if IFS= read -r value; then exit 8; fi; printf 'EOF_OK\\n'; head -c 150000 /dev/zero | tr '\\0' a; printf 'error detail\\n' >&2",
                                            root,
                                            (fun _ -> Task.FromResult())
                                        )

                                    let! result = shell.Run(CancellationToken.None) |> awaitResult
                                    Expect.isNone result.problem "command completes"
                                    Expect.equal result.exitCode (Some 0) "stdin gives EOF and streams are pipes"
                                    Expect.stringStarts result.stdout "EOF_OK\n" "no terminal input required"
                                    Expect.equal result.stderr "error detail\n" "stderr remains independent"

                                    Expect.equal
                                        (Text.Encoding.UTF8.GetByteCount result.stdout)
                                        131072
                                        "stdout capture bounded"

                                    return Expect.isTrue result.truncated "capture limit visible"
                                })
                    else
                        skiptest "Linux process/shell required"
                }
            testCaseTask "readable progress arrives before completion and CtrlC cancellation stops the owned command"
            <| fun () ->
                task {
                    if OperatingSystem.IsLinux() then
                        do!
                            temporary (fun root ->
                                task {
                                    use ready = new ManualResetEventSlim()

                                    use shell =
                                        new UserShell(
                                            "printf '\\033[31mREADY\\033[0m\\n'; sleep 30",
                                            root,
                                            fun text ->
                                                if text.Contains "READY" then
                                                    ready.Set()

                                                Task.FromResult()
                                        )

                                    let running = shell.Run CancellationToken.None

                                    let! awaited1 =
                                        Galatea.TestSupport.TestWait.ForSignal(
                                            ready.WaitHandle,
                                            TimeSpan.FromSeconds 5.
                                        )

                                    Expect.isTrue (awaited1) "output arrives during execution"
                                    Expect.isFalse running.IsCompleted "command is still running when preview appears"
                                    shell.Interrupt()
                                    let! result = awaitResult running
                                    Expect.isTrue result.interrupted "user cancellation recorded"
                                    Expect.isNone result.problem "cancellation cleans command"
                                    Expect.equal result.stdout "READY\n" "styling cannot escape into UI"
                                    use cancellation = new CancellationTokenSource()
                                    use stopped = new UserShell("sleep 30", root, (fun _ -> Task.FromResult()))
                                    let second = stopped.Run cancellation.Token
                                    cancellation.Cancel()
                                    let! awaited3 = awaitResult second
                                    return Expect.isTrue (awaited3).interrupted "client cancellation recorded"
                                })
                    else
                        skiptest "Linux process/shell required"
                }
            testCaseTask "a cancelled preview ends capture and stops the live command"
            <| fun () ->
                temporary (fun root ->
                    task {
                        use shell =
                            new UserShell(
                                "printf 'READY\\n'; sleep 30",
                                root,
                                fun _ -> Task.FromCanceled<unit>(CancellationToken(true))
                            )

                        let! result = shell.Run CancellationToken.None |> awaitResult
                        Expect.isSome result.problem "the cancelled preview is reported"
                        Expect.isTrue result.partial "the unfinished capture is marked partial"
                        Expect.isFalse result.interrupted "the caller did not interrupt the command"
                    })

            testCaseTask "disposal stops a live run and refuses later launches"
            <| fun () ->
                temporary (fun root ->
                    task {
                        let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        use shell =
                            new UserShell(
                                "printf 'READY\\n'; sleep 30",
                                root,
                                fun _ ->
                                    ready.TrySetResult() |> ignore
                                    Task.FromResult()
                            )

                        let running = shell.Run CancellationToken.None

                        try
                            do! ready.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                        finally
                            (shell :> IDisposable).Dispose()

                        let! stopped = awaitResult running
                        Expect.isTrue stopped.interrupted "disposing the owner stops the live process"
                        Expect.isNone stopped.problem "the active stop registration stayed usable"

                        let! refused = shell.Run CancellationToken.None |> awaitResult
                        Expect.isTrue refused.interrupted "a disposed owner refuses the run"
                        Expect.isFalse refused.captured "no second process was started"
                        Expect.isNone refused.problem "the source was not used after disposal"
                    })

            testCaseTask "exit cleans descendants and capture consumer failure stops the command"
            <| fun () ->
                task {
                    if OperatingSystem.IsLinux() then
                        do!
                            temporary (fun root ->
                                task {
                                    use shell =
                                        new UserShell("sleep 30 & echo child:$!", root, (fun _ -> Task.FromResult()))

                                    let! result = shell.Run(CancellationToken.None) |> awaitResult
                                    Expect.isNone result.problem "background child cleaned"
                                    let pid = result.stdout.Trim().Substring("child:".Length) |> Int32.Parse

                                    do!
                                        Galatea.TestSupport.waitUntil
                                            (TimeSpan.FromSeconds 5.)
                                            (fun _ -> Task.FromResult(not (alive pid)))
                                            "timeout: descendant is still running"

                                    use failed =
                                        new UserShell(
                                            "echo output; sleep 30",
                                            root,
                                            fun _ -> failwith "preview failed"
                                        )

                                    let! result = failed.Run(CancellationToken.None) |> awaitResult

                                    return
                                        Expect.stringContains
                                            result.problem.Value
                                            "preview failed"
                                            "consumer error retained"
                                })
                    else
                        skiptest "Linux process/shell required"
                }
            testCaseTask "control sequences split across stderr and stdout cannot pollute the captured result"
            <| fun () ->
                task {
                    if OperatingSystem.IsLinux() then
                        do!
                            temporary (fun root ->
                                task {
                                    use shell =
                                        new UserShell(
                                            "printf '\\033]0;HIDDEN'; printf 'visible error\\n' >&2",
                                            root,
                                            (fun _ -> Task.FromResult())
                                        )

                                    let! result = shell.Run(CancellationToken.None) |> awaitResult
                                    Expect.equal result.stdout "" "incomplete control payload omitted"
                                    Expect.equal result.stderr "visible error\n" "stdout parser cannot consume stderr"
                                    Expect.isTrue result.partial "incomplete capture explicit"
                                    return Expect.isFalse (result.output.Contains '\u001b') "no raw controls"
                                })
                    else
                        skiptest "Linux process/shell required"
                }
            testCase "late shell admission removes an input row already loaded from history"
            <| fun () ->
                let initial = ClientState.create "/project" "main"
                let view = initial.conversations["main"]

                let initial =
                    { initial with
                        conversations = initial.conversations.Add("main", (view |> ConversationState.bind ("session")))
                    }

                let result =
                    {
                        command = "printf result"
                        directory = "/project"
                        stdout = "result"
                        stderr = ""
                        exitCode = Some 0
                        interrupted = false
                        truncated = false
                        captured = true
                        screenOmitted = false
                        partial = false
                        problem = None
                    }

                let sharing, _ =
                    (ClientTransition.update 0L) (ClientEvent.ShellFinished("main", "local", true, result)) initial

                let shell = sharing.conversations["main"].items["shell:local"]

                let loading, effects =
                    (ClientTransition.update 0L) (ClientEvent.Act(ClientAction.LoadHistory(None, None))) sharing

                let request =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                        | _ -> None)

                let entries =
                    [|
                        (JsonElement.Parse
                            """{"id":"input:record","kind":"user","label":"You","text":"retained shell context","sequence":20,"record":"record","state":"complete","availability":"exact"}""")
                    |]

                let loaded, _ =
                    (ClientTransition.update 0L)
                        (ClientEvent.Received(
                            HistoryResponseFixtures.notification
                                "session"
                                (request, JsonFixture.objectValue [ "entries", TestJson.element entries ])
                        ))
                        loading

                Expect.isTrue (loaded.conversations["main"].items.ContainsKey "input:record") "history arrived first"

                let accepted, _ =
                    (ClientTransition.update 0L)
                        (ClientEvent.Received(
                            ServerFrame.Reply(
                                "shell-local",
                                HostReply.Accepted(AdmissionKind.Message, "session", "record", 20L)
                            )
                        ))
                        loaded

                let view = accepted.conversations["main"]
                Expect.isFalse (view.items.ContainsKey "input:record") "raw input row is removed"

                Expect.equal
                    (List.ofSeq view.timeline.Order)
                    [ "shell:local" ]
                    "the existing shell row keeps its display slot"

                Expect.equal view.items["shell:local"].text shell.text "local output stays readable"

                Expect.equal view.items["shell:local"].shell shell.shell "output metadata stays attached"

                Expect.equal view.items["shell:local"].state ItemState.Shared "admission confirms sharing"
        ]
