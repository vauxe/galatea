module Galatea.App.DockerSandboxTests

open System
open System.IO
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private environment () =
    let root = TestPaths.temporaryPath "galatea-docker-sandbox-test-"

    let agent = Path.Combine(root, "agent")
    let workspace = Path.Combine(root, "workspace")
    let cli = Path.Combine(root, "sbx")
    Directory.CreateDirectory agent |> ignore
    Directory.CreateDirectory workspace |> ignore
    File.WriteAllText(cli, "fake")
    root, agent, workspace, cli

let ``activation verifies one exact shell sandbox and its policy`` () =
    let root, agent, workspace, cli = environment ()

    try
        let calls = ResizeArray<string list>()

        let runner _ arguments =
            calls.Add arguments

            match arguments with
            | [ "version" ] ->
                Ok
                    { exitCode = 0
                      stdout = "v0.31.3"
                      stderr = "" }
            | [ "ls"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout =
                        "[{\"name\":\"galatea-work\",\"agent\":\"shell\",\"status\":\"stopped\",\"workspace\":"
                        + Text.Json.JsonSerializer.Serialize workspace
                        + "}]"
                      stderr = "" }
            | [ "policy"; "ls"; "galatea-work"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout = "{\"rules\":[]}"
                      stderr = "" }
            | value -> failtestf "unexpected sandbox command: %A" value

        let binding =
            DockerSandbox.activateWith
                runner
                agent
                { cli = cli
                  name = "galatea-work"
                  workspace = Path.Combine(workspace, ".") + string Path.DirectorySeparatorChar }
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
            "execution passes values as separate CLI arguments"

    finally
        Directory.Delete(root, true)

let ``activation recognizes the Windows UNC form of its WSL workspace`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "WSL path equivalence applies to the Linux host adapter"

    let root, agent, workspace, cli = environment ()
    let variable = "WSL_DISTRO_NAME"
    let previous = Environment.GetEnvironmentVariable variable

    try
        Environment.SetEnvironmentVariable(variable, "Ubuntu")

        let mounted = "\\\\wsl.localhost\\Ubuntu" + workspace.Replace('/', '\\')

        let runner mounted _ arguments =
            match arguments with
            | [ "version" ] ->
                Ok
                    { exitCode = 0
                      stdout = "v0.39.0"
                      stderr = "" }
            | [ "ls"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout =
                        "{\"sandboxes\":[{\"name\":\"galatea-work\",\"agent\":\"shell\",\"status\":\"stopped\",\"workspace\":"
                        + Text.Json.JsonSerializer.Serialize mounted
                        + "}]}"
                      stderr = "" }
            | [ "policy"; "ls"; "galatea-work"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout = "{\"rules\":[]}"
                      stderr = "" }
            | value -> failtestf "unexpected sandbox command: %A" value

        let binding =
            DockerSandbox.activateWith
                (runner mounted)
                agent
                { cli = cli
                  name = "galatea-work"
                  workspace = workspace }
            |> requireOk "WSL sandbox activation"

        Expect.equal
            (DockerSandbox.workspace binding)
            workspace
            "the binding keeps the host's canonical Linux workspace"

        let otherDistribution = "\\\\wsl.localhost\\Debian" + workspace.Replace('/', '\\')

        Expect.isError
            (DockerSandbox.activateWith
                (runner otherDistribution)
                agent
                { cli = cli
                  name = "galatea-work"
                  workspace = workspace })
            "a workspace from another WSL distribution is not the configured authority"
    finally
        Environment.SetEnvironmentVariable(variable, previous)
        Directory.Delete(root, true)

let ``activation fails closed on overlap or a changed binding`` () =
    let root, agent, workspace, cli = environment ()

    try
        let config =
            { cli = cli
              name = "galatea-work"
              workspace = workspace }

        let changed _ arguments =
            match arguments with
            | [ "version" ] ->
                Ok
                    { exitCode = 0
                      stdout = "v0.31.3"
                      stderr = "" }
            | [ "ls"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout =
                        "[{\"name\":\"galatea-work\",\"agent\":\"shell\",\"status\":\"running\",\"workspace\":\"/different\"}]"
                      stderr = "" }
            | _ ->
                Ok
                    { exitCode = 0
                      stdout = "{}"
                      stderr = "" }

        Expect.isError (DockerSandbox.activateWith changed agent config) "a changed workspace rejects activation"

        let overlapping = { config with workspace = agent }

        Expect.equal
            (DockerSandbox.activateWith changed agent overlapping |> Result.map ignore)
            (Error DockerSandboxFailure.AgentDirectoryOverlap)
            "the agent directory cannot enter the model-selected workspace"
    finally
        Directory.Delete(root, true)

let ``activation rejects directory aliases before invoking the sandbox CLI`` () =
    if OperatingSystem.IsWindows() then
        skiptest "directory symlink fixtures require Unix"

    let root, agent, workspace, cli = environment ()
    let alias = Path.Combine(root, "alias")

    try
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
                            (fun _ _ -> failtest "invalid paths must be rejected before running the CLI")
                            data
                            { cli = cli
                              name = "galatea-work"
                              workspace = mounted }

                    Expect.equal
                        (result |> Result.map ignore)
                        (Error DockerSandboxFailure.InvalidWorkspace)
                        "links in either directory or its ancestors cannot hide application data overlap"
            finally
                Directory.Delete alias
    finally
        Directory.Delete(root, true)

let ``policy object order does not change sandbox identity`` () =
    let root, agent, workspace, cli = environment ()

    try
        let mutable policy = """{"network":{"allow":true},"rules":[]}"""

        let activate () =
            let runner _ arguments =
                match arguments with
                | [ "version" ] ->
                    Ok
                        { exitCode = 0
                          stdout = "v0.31.3"
                          stderr = "" }
                | [ "ls"; "--json" ] ->
                    Ok
                        { exitCode = 0
                          stdout =
                            "[{\"name\":\"galatea-work\",\"agent\":\"shell\",\"status\":\"running\",\"workspace\":"
                            + Text.Json.JsonSerializer.Serialize workspace
                            + "}]"
                          stderr = "" }
                | [ "policy"; "ls"; "galatea-work"; "--json" ] ->
                    Ok
                        { exitCode = 0
                          stdout = policy
                          stderr = "" }
                | value -> failtestf "unexpected sandbox command: %A" value

            DockerSandbox.activateWith
                runner
                agent
                { cli = cli
                  name = "galatea-work"
                  workspace = workspace }
            |> requireOk "sandbox activation"

        let binding = activate ()
        policy <- """{"rules":[],"network":{"allow":true}}"""
        Expect.isOk (DockerSandbox.validatePolicy binding) "JSON property order does not change effective authority"
    finally
        Directory.Delete(root, true)

let ``policy drift invalidates an activated sandbox`` () =
    let root, agent, workspace, cli = environment ()

    try
        let mutable policy = "{\"rules\":[]}"

        let runner _ arguments =
            match arguments with
            | [ "version" ] ->
                Ok
                    { exitCode = 0
                      stdout = "v0.31.3"
                      stderr = "" }
            | [ "ls"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout =
                        "[{\"name\":\"galatea-work\",\"agent\":\"shell\",\"status\":\"running\",\"workspace\":"
                        + Text.Json.JsonSerializer.Serialize workspace
                        + "}]"
                      stderr = "" }
            | [ "policy"; "ls"; "galatea-work"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout = policy
                      stderr = "" }
            | value -> failtestf "unexpected sandbox command: %A" value

        let binding =
            DockerSandbox.activateWith
                runner
                agent
                { cli = cli
                  name = "galatea-work"
                  workspace = workspace }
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
            "the shell rejects drift before creating a command plan"
    finally
        Directory.Delete(root, true)

let ``activation rejects malformed sandbox list output`` () =
    let root, agent, workspace, cli = environment ()

    try
        let runner _ arguments =
            match arguments with
            | [ "version" ] ->
                Ok
                    { exitCode = 0
                      stdout = "v0.31.3"
                      stderr = "" }
            | [ "ls"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout =
                        "[{\"name\":1},{\"name\":\"galatea-work\",\"agent\":\"shell\",\"status\":\"stopped\",\"workspace\":"
                        + Text.Json.JsonSerializer.Serialize workspace
                        + "}]"
                      stderr = "" }
            | [ "policy"; "ls"; "galatea-work"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout = "{\"rules\":[]}"
                      stderr = "" }
            | value -> failtestf "unexpected sandbox command: %A" value

        Expect.isError
            (DockerSandbox.activateWith
                runner
                agent
                { cli = cli
                  name = "galatea-work"
                  workspace = workspace })
            "a malformed CLI row cannot be silently discarded"

        let duplicateWrapper _ arguments =
            match arguments with
            | [ "version" ] ->
                Ok
                    { exitCode = 0
                      stdout = "v0.31.3"
                      stderr = "" }
            | [ "ls"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout =
                        "{\"sandboxes\":[],\"sandboxes\":[{\"name\":\"galatea-work\",\"agent\":\"shell\",\"status\":\"stopped\",\"workspace\":"
                        + Text.Json.JsonSerializer.Serialize workspace
                        + "}]}"
                      stderr = "" }
            | [ "policy"; "ls"; "galatea-work"; "--json" ] ->
                Ok
                    { exitCode = 0
                      stdout = "{\"rules\":[]}"
                      stderr = "" }
            | value -> failtestf "unexpected sandbox command: %A" value

        Expect.isError
            (DockerSandbox.activateWith
                duplicateWrapper
                agent
                { cli = cli
                  name = "galatea-work"
                  workspace = workspace })
            "duplicate wrapper fields cannot select authority by parser precedence"
    finally
        Directory.Delete(root, true)

let ``sandbox working directories do not depend on host path checks`` () =
    let root, _, workspace, _ = environment ()

    try
        let binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = workspace
              tools = set [ "shell" ] }

        let sandboxOnly = Path.Combine(root, "sandbox-only")
        Expect.isFalse (Directory.Exists sandboxOnly) "path is absent on the host"

        Expect.equal
            (ExecutionEnvironment.workingDirectory binding.workingDirectory (Some sandboxOnly))
            (Ok sandboxOnly)
            "the sandbox resolves existence and access"

        Expect.equal
            (ExecutionEnvironment.workingDirectory binding.workingDirectory (Some "child"))
            (Ok(Path.Combine(workspace, "child")))
            "relative cwd uses the Session working directory"

        Expect.isError
            (ExecutionEnvironment.workingDirectory binding.workingDirectory (Some "bad\000path"))
            "invalid arguments are refused"
    finally
        Directory.Delete(root, true)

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

                        let root, _, _, cli = environment ()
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

                        try
                            for redirect in [ "2>/dev/null"; ">/dev/null" ] do
                                File.Delete pidFile
                                File.Delete parentFile

                                File.WriteAllText(
                                    cli,
                                    "#!/bin/sh\nprintf '%s' $$ > "
                                    + quote parentFile
                                    + "\nsleep 30 "
                                    + redirect
                                    + " &\nprintf '%s' $! > "
                                    + quote pidFile
                                    + "\nexit 0\n"
                                )

                                File.SetUnixFileMode(
                                    cli,
                                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                                )

                                use deadline = new CancellationTokenSource()
                                let pending = Task.Run(fun () -> DockerSandbox.runProcess deadline.Token cli [])

                                do!
                                    (Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                let! awaited1 =
                                                    Galatea.TestSupport.TestWait.Until(
                                                        (fun () ->
                                                            File.Exists parentFile
                                                            && File.Exists pidFile
                                                            && (Int32.TryParse(File.ReadAllText parentFile) |> fst)
                                                            && (Int32.TryParse(File.ReadAllText pidFile) |> fst)
                                                            && not (alive (int (File.ReadAllText parentFile)))),
                                                        TimeSpan.FromSeconds 5.
                                                    )

                                                Expect.isTrue
                                                    (awaited1)
                                                    "the command exits while its child retains output"

                                                Expect.isFalse pending.IsCompleted "output is still pending"
                                                deadline.Cancel()
                                                let! result = pending.WaitAsync(TimeSpan.FromSeconds 2.)

                                                return
                                                    Expect.equal
                                                        result
                                                        (Error "process timed out")
                                                        "the deadline includes output EOF"
                                            })
                                        (fun () ->
                                            task {
                                                deadline.Cancel()

                                                if File.Exists pidFile then
                                                    let parsed, pid = Int32.TryParse(File.ReadAllText pidFile)

                                                    if parsed then
                                                        try
                                                            use child = Process.GetProcessById pid

                                                            if not child.HasExited then
                                                                child.Kill true
                                                        with :? ArgumentException ->
                                                            ()

                                                let! _ = pending.WaitAsync(TimeSpan.FromSeconds 5.)
                                                return ()
                                            }))
                        finally
                            Directory.Delete(root, true)
                    } ]

          testList
              "unit"
              [ testCase
                    "sandbox working directories do not depend on host path checks"
                    ``sandbox working directories do not depend on host path checks``
                testCase
                    "activation verifies one exact shell sandbox and its policy"
                    ``activation verifies one exact shell sandbox and its policy``
                // WSL_DISTRO_NAME is process-wide and is read by other sandbox and clipboard tests.
                testSequenced (
                    testCase
                        "activation recognizes the Windows UNC form of its WSL workspace"
                        ``activation recognizes the Windows UNC form of its WSL workspace``
                )
                testCase
                    "activation fails closed on overlap or a changed binding"
                    ``activation fails closed on overlap or a changed binding``
                testCase
                    "activation rejects directory aliases before invoking the sandbox CLI"
                    ``activation rejects directory aliases before invoking the sandbox CLI``
                testCase
                    "policy object order does not change sandbox identity"
                    ``policy object order does not change sandbox identity``
                testCase
                    "policy drift invalidates an activated sandbox"
                    ``policy drift invalidates an activated sandbox``
                testCase
                    "activation rejects malformed sandbox list output"
                    ``activation rejects malformed sandbox list output`` ] ]
