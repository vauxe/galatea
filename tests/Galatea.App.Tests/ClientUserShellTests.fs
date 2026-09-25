module Galatea.App.ClientUserShellTests

open System
open System.IO
open System.Threading
open Expecto
open Galatea.Tui

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-user-shell-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private run (shell: UserShell) =
    shell.Run(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds 6.).GetAwaiter().GetResult()

let tests =
    testList
        "client user shell"
        [ testCase "capture keeps the complete prefix at its byte limit"
          <| fun () ->
              if not (OperatingSystem.IsWindows()) then
                  temporary (fun root ->
                      let streamed = Text.StringBuilder()

                      use shell =
                          new UserShell("yes a | head -c 300000", root, fun chunk -> streamed.Append chunk |> ignore)

                      let result = run shell
                      Expect.isNone result.problem "command completes"
                      Expect.isTrue result.truncated "capture limit reported"

                      Expect.equal
                          (Text.Encoding.UTF8.GetByteCount result.output)
                          262144
                          "full bounded prefix retained"

                      Expect.equal (streamed.ToString()) result.output "stream and retained output agree")
          testCase "interrupt and stop end the owned command"
          <| fun () ->
              if not (OperatingSystem.IsWindows()) then
                  temporary (fun root ->
                      use interrupted = new UserShell("sleep 30", root, ignore)
                      let first = interrupted.Run CancellationToken.None
                      Thread.Sleep 150
                      interrupted.Interrupt()
                      let firstResult = first.WaitAsync(TimeSpan.FromSeconds 6.).GetAwaiter().GetResult()
                      Expect.isTrue firstResult.interrupted "interrupt is recorded"
                      Expect.isNone firstResult.problem "interrupt terminates command"
                      use stopped = new UserShell("sleep 30", root, ignore)
                      let second = stopped.Run CancellationToken.None
                      Thread.Sleep 150
                      stopped.Stop()

                      let secondResult =
                          second.WaitAsync(TimeSpan.FromSeconds 6.).GetAwaiter().GetResult()

                      Expect.isTrue secondResult.interrupted "stop is recorded"
                      Expect.isNone secondResult.problem "stop terminates command")
          testCase "exit cleans children and output failures terminate the command"
          <| fun () ->
              if not (OperatingSystem.IsWindows()) then
                  temporary (fun root ->
                      use shell = new UserShell("sleep 30 & echo child:$!", root, ignore)
                      let result = run shell
                      Expect.isNone result.problem "background child was cleaned"
                      Expect.stringContains result.output "child:" "shell output captured"

                      if OperatingSystem.IsLinux() then
                          let pid = result.output.Trim().Substring("child:".Length) |> Int32.Parse
                          let statePath = "/proc/" + pid.ToString() + "/stat"

                          if File.Exists statePath then
                              let stat = File.ReadAllText statePath
                              let state = stat.Substring(stat.LastIndexOf(')') + 2, 1)
                              Expect.equal state "Z" "owned background child cannot keep running"

                      use failing =
                          new UserShell("echo output; sleep 30", root, fun _ -> failwith "output consumer failed")

                      let failed = run failing
                      Expect.isSome failed.problem "callback failure reported"
                      Expect.stringContains failed.problem.Value "output consumer failed" "failure retained") ]
