module Galatea.App.DockerSandboxTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.App.Fixtures
open Galatea.Core

let private withEnvironment action =
    withDirectorySync "galatea-docker-sandbox-test-" (fun root ->
        let agent = Path.Combine(root, "agent")
        let workspace = Path.Combine(root, "workspace")
        let cli = Path.Combine(root, "sbx")
        Directory.CreateDirectory agent |> ignore
        Directory.CreateDirectory workspace |> ignore
        File.WriteAllText(cli, "fake")
        action root agent workspace cli)

let private sandboxCase name action =
    testCase name (fun () -> withEnvironment action)

let private okOut stdout =
    Ok
        { exitCode = 0
          stdout = stdout
          stderr = "" }

let private fakeCli version listJson policyJson _ arguments =
    match arguments with
    | [ "version" ] -> okOut version
    | [ "ls"; "--json" ] -> okOut (listJson ())
    | [ "policy"; "ls"; "galatea-work"; "--json" ] -> okOut (policyJson ())
    | value -> failtestf "unexpected sandbox command: %A" value

let private row status workspace =
    $"""[{{"name":"galatea-work","agent":"shell","status":"{status}","workspace":{json workspace}}}]"""

let private config cli workspace =
    { cli = cli
      name = "galatea-work"
      workspace = workspace }

let tests =
    testList
        "Galatea.App.DockerSandboxTests"
        [ testList
              "integration"
              [ testCaseTask "activation command deadline includes inherited output pipes"
                <| fun () ->
                    task {
                        if OperatingSystem.IsWindows() then
                            skiptest "The fixture uses a Unix shell."

                        do!
                            withDirectory "galatea-docker-sandbox-test-" (fun root ->
                                task {
                                    let cli = Path.Combine(root, "sbx")
                                    let pidFile = Path.Combine(root, "child")
                                    let parentFile = Path.Combine(root, "parent")

                                    let alive pid =
                                        try
                                            use child = Process.GetProcessById pid
                                            not child.HasExited
                                        with :? ArgumentException ->
                                            false

                                    let quote (text: string) =
                                        "'" + text.Replace("'", "'\"'\"'") + "'"

                                    for redirect in [ "2>/dev/null"; ">/dev/null" ] do
                                        File.Delete pidFile
                                        File.Delete parentFile

                                        File.WriteAllText(
                                            cli,
                                            $"#!/bin/sh\nprintf '%%s' $$ > {quote parentFile}\nsleep 30 {redirect} &\nprintf '%%s' $! > {quote pidFile}\nexit 0\n"
                                        )

                                        File.SetUnixFileMode(
                                            cli,
                                            UnixFileMode.UserRead
                                            ||| UnixFileMode.UserWrite
                                            ||| UnixFileMode.UserExecute
                                        )

                                        use deadline = new CancellationTokenSource()

                                        let pending =
                                            Task.Run(fun () -> DockerSandbox.runProcess deadline.Token cli [])

                                        do!
                                            Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let! exited =
                                                            Galatea.TestSupport.TestWait.Until(
                                                                (fun () ->
                                                                    File.Exists parentFile
                                                                    && File.Exists pidFile
                                                                    && (Int32.TryParse(File.ReadAllText parentFile)
                                                                        |> fst)
                                                                    && (Int32.TryParse(File.ReadAllText pidFile)
                                                                        |> fst)
                                                                    && not (
                                                                        alive (int (File.ReadAllText parentFile))
                                                                    )),
                                                                TimeSpan.FromSeconds 5.
                                                            )

                                                        Expect.isTrue
                                                            exited
                                                            "the command exits while its child retains output"

                                                        Expect.isFalse pending.IsCompleted "output is still pending"
                                                        deadline.Cancel()
                                                        let! result = pending.WaitAsync(TimeSpan.FromSeconds 2.)

                                                        Expect.equal
                                                            result
                                                            (Error "process timed out")
                                                            "the deadline includes output EOF"
                                                    })
                                                (fun () ->
                                                    task {
                                                        deadline.Cancel()

                                                        if File.Exists pidFile then
                                                            match Int32.TryParse(File.ReadAllText pidFile) with
                                                            | true, pid ->
                                                                try
                                                                    use child = Process.GetProcessById pid

                                                                    if not child.HasExited then
                                                                        child.Kill true
                                                                with :? ArgumentException ->
                                                                    ()
                                                            | _ -> ()

                                                        let! _ = pending.WaitAsync(TimeSpan.FromSeconds 5.)
                                                        return ()
                                                    })
                                })
                    } ]
          testList
              "unit"
              [ sandboxCase "sandbox working directories do not depend on host path checks" (fun root _ workspace _ ->
                    let sandboxOnly = Path.Combine(root, "sandbox-only")
                    Expect.isFalse (Directory.Exists sandboxOnly) "path is absent on the host"

                    Expect.equal
                        (ExecutionEnvironment.workingDirectory workspace (Some sandboxOnly))
                        (Ok sandboxOnly)
                        "the sandbox resolves existence and access"

                    Expect.equal
                        (ExecutionEnvironment.workingDirectory workspace (Some "child"))
                        (Ok(Path.Combine(workspace, "child")))
                        "relative cwd uses the Session working directory"

                    Expect.isError
                        (ExecutionEnvironment.workingDirectory workspace (Some "bad\000path"))
                        "invalid arguments are refused")
                sandboxCase "activation verifies one exact shell sandbox and its policy" (fun _ agent workspace cli ->
                    let calls = ResizeArray<string list>()

                    let runner cmd arguments =
                        calls.Add arguments

                        fakeCli
                            "v0.31.3"
                            (fun () -> row "stopped" workspace)
                            (fun () -> "{\"rules\":[]}")
                            cmd
                            arguments

                    let binding =
                        DockerSandbox.activateWith
                            runner
                            agent
                            (config cli (Path.Combine(workspace, ".") + string Path.DirectorySeparatorChar))
                        |> requireOk "sandbox activation"

                    Expect.sequenceEqual
                        calls
                        [ [ "version" ]
                          [ "ls"; "--json" ]
                          [ "policy"; "ls"; "galatea-work"; "--json" ] ]
                        "activation verifies the CLI, binding, and effective policy before use"

                    Expect.equal (DockerSandbox.workspace binding) workspace "the exact workspace is frozen"

                    Expect.sequenceEqual
                        (DockerSandbox.execArguments binding workspace "printf ok")
                        [ "exec"
                          "-i"
                          "--workdir"
                          workspace
                          "galatea-work"
                          "/bin/sh"
                          "-c"
                          "printf ok" ]
                        "execution passes values as separate CLI arguments")
                // WSL_DISTRO_NAME is process-wide and is read by other sandbox and clipboard tests.
                testSequenced (
                    sandboxCase
                        "activation recognizes the Windows UNC form of its WSL workspace"
                        (fun _ agent workspace cli ->
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "WSL path equivalence applies to the Linux host adapter"

                            let variable = "WSL_DISTRO_NAME"
                            let previous = Environment.GetEnvironmentVariable variable

                            try
                                Environment.SetEnvironmentVariable(variable, "Ubuntu")

                                let mounted distro =
                                    $"\\\\wsl.localhost\\{distro}" + workspace.Replace('/', '\\')

                                let runner distro =
                                    fakeCli
                                        "v0.39.0"
                                        (fun () -> $"""{{"sandboxes":{row "stopped" (mounted distro)}}}""")
                                        (fun () -> "{\"rules\":[]}")

                                let binding =
                                    DockerSandbox.activateWith (runner "Ubuntu") agent (config cli workspace)
                                    |> requireOk "WSL sandbox activation"

                                Expect.equal
                                    (DockerSandbox.workspace binding)
                                    workspace
                                    "the binding keeps the host's canonical Linux workspace"

                                Expect.isError
                                    (DockerSandbox.activateWith (runner "Debian") agent (config cli workspace))
                                    "a workspace from another WSL distribution is not the configured authority"
                            finally
                                Environment.SetEnvironmentVariable(variable, previous))
                )
                sandboxCase "activation fails closed on overlap or a changed binding" (fun _ agent workspace cli ->
                    let changed _ =
                        function
                        | [ "version" ] -> okOut "v0.31.3"
                        | [ "ls"; "--json" ] -> okOut (row "running" "/different")
                        | _ -> okOut "{}"

                    let cfg = config cli workspace

                    Expect.isError
                        (DockerSandbox.activateWith changed agent cfg)
                        "a changed workspace rejects activation"

                    Expect.equal
                        (DockerSandbox.activateWith changed agent { cfg with workspace = agent }
                         |> Result.map ignore)
                        (Error DockerSandboxFailure.AgentDirectoryOverlap)
                        "the agent directory cannot enter the model-selected workspace")
                sandboxCase
                    "activation rejects directory aliases before invoking the sandbox CLI"
                    (fun root agent workspace cli ->
                        if OperatingSystem.IsWindows() then
                            skiptest "directory symlink fixtures require Unix"

                        let alias = Path.Combine(root, "alias")

                        for target in [ agent; root; workspace ] do
                            Directory.CreateSymbolicLink(alias, target) |> ignore

                            try
                                let directories =
                                    if target = root then
                                        [ agent, Path.Combine(alias, "agent")
                                          Path.Combine(alias, "agent"), workspace
                                          agent, Path.Combine(alias, "workspace") ]
                                    else
                                        [ agent, alias
                                          alias, workspace
                                          agent, Path.Combine(alias, "..", "workspace") ]

                                for data, mounted in directories do
                                    let result =
                                        DockerSandbox.activateWith
                                            (fun _ _ ->
                                                failtest "invalid paths must be rejected before running the CLI")
                                            data
                                            (config cli mounted)

                                    Expect.equal
                                        (result |> Result.map ignore)
                                        (Error DockerSandboxFailure.InvalidWorkspace)
                                        "links in either directory or its ancestors cannot hide application data overlap"
                            finally
                                Directory.Delete alias)
                sandboxCase "policy object order does not change sandbox identity" (fun _ agent workspace cli ->
                    let mutable policy = """{"network":{"allow":true},"rules":[]}"""

                    let runner =
                        fakeCli "v0.31.3" (fun () -> row "running" workspace) (fun () -> policy)

                    let binding =
                        DockerSandbox.activateWith runner agent (config cli workspace)
                        |> requireOk "sandbox activation"

                    policy <- """{"rules":[],"network":{"allow":true}}"""

                    Expect.isOk
                        (DockerSandbox.validatePolicy binding)
                        "JSON property order does not change effective authority")
                sandboxCase "policy drift invalidates an activated sandbox" (fun _ agent workspace cli ->
                    let mutable policy = "{\"rules\":[]}"

                    let runner =
                        fakeCli "v0.31.3" (fun () -> row "running" workspace) (fun () -> policy)

                    let binding =
                        DockerSandbox.activateWith runner agent (config cli workspace)
                        |> requireOk "sandbox activation"

                    DockerSandbox.validatePolicy binding |> requireOk "unchanged policy"
                    let authority = ExecutionEnvironment.createDocker binding

                    ExecutionEnvironment.plan workspace "printf ok" authority
                    |> requireOk "unchanged shell plan"
                    |> ignore

                    policy <- "{\"rules\":[{\"decision\":\"allow\"}]}"

                    Expect.equal
                        (DockerSandbox.validatePolicy binding)
                        (Error DockerSandboxFailure.BindingMismatch)
                        "a later command cannot use a different policy under the activated policy"

                    Expect.isError
                        (ExecutionEnvironment.plan workspace "printf denied" authority)
                        "the shell rejects drift before creating a command plan")
                sandboxCase "activation rejects malformed sandbox list output" (fun _ agent workspace cli ->
                    let malformed =
                        fakeCli
                            "v0.31.3"
                            (fun () ->
                                $"""[{{"name":1}},{{"name":"galatea-work","agent":"shell","status":"stopped","workspace":{json workspace}}}]""")
                            (fun () -> "{\"rules\":[]}")

                    Expect.isError
                        (DockerSandbox.activateWith malformed agent (config cli workspace))
                        "a malformed CLI row cannot be silently discarded"

                    let duplicateWrapper =
                        fakeCli
                            "v0.31.3"
                            (fun () -> $"""{{"sandboxes":[],"sandboxes":{row "stopped" workspace}}}""")
                            (fun () -> "{\"rules\":[]}")

                    Expect.isError
                        (DockerSandbox.activateWith duplicateWrapper agent (config cli workspace))
                        "duplicate wrapper fields cannot select authority by parser precedence") ] ]
