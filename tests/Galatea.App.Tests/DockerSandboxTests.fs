module Galatea.App.DockerSandboxTests

open System
open System.IO
open Expecto
open Galatea.App
open Galatea.Core

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private environment () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-docker-sandbox-test-" + Guid.NewGuid().ToString("N"))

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
                  workspace = workspace }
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

        Expect.isFalse
            (String.IsNullOrWhiteSpace(
                binding
                |> DockerSandbox.fingerprint
                |> CapabilityFingerprint.digest
                |> ContentDigest.toText
            ))
            "the verified binding has one frozen fingerprint"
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

        Expect.isError
            (DockerSandbox.activateWith changed agent overlapping)
            "the agent directory cannot enter the model-selected workspace"
    finally
        Directory.Delete(root, true)

let ``policy object order does not change sandbox identity`` () =
    let root, agent, workspace, cli = environment ()

    try
        let activate policy =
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
            |> DockerSandbox.fingerprint

        Expect.equal
            (activate "{\"network\":{\"allow\":true},\"rules\":[]}")
            (activate "{\"rules\":[],\"network\":{\"allow\":true}}")
            "JSON property order is not sandbox authority"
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

        let authority =
            LocalAuthority.tryCreate workspace []
            |> requireOk "local authority"
            |> ShellAuthority.tryCreateDocker binding
            |> requireOk "shell authority"

        ShellAuthority.plan workspace "printf ok" authority
        |> requireOk "unchanged shell plan"
        |> ignore

        policy <- "{\"rules\":[{\"decision\":\"allow\"}]}"

        Expect.equal
            (DockerSandbox.validatePolicy binding)
            (Error DockerSandboxFailure.BindingMismatch)
            "a later command cannot use a different policy under the activated fingerprint"

        Expect.isError
            (ShellAuthority.plan workspace "printf denied" authority)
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

let tests =
    testList
        "Galatea.App.DockerSandboxTests"
        [ testList
              "unit"
              [ testCase
                    "activation verifies one exact shell sandbox and its policy"
                    ``activation verifies one exact shell sandbox and its policy``
                testCase
                    "activation recognizes the Windows UNC form of its WSL workspace"
                    ``activation recognizes the Windows UNC form of its WSL workspace``
                testCase
                    "activation fails closed on overlap or a changed binding"
                    ``activation fails closed on overlap or a changed binding``
                testCase
                    "policy object order does not change sandbox identity"
                    ``policy object order does not change sandbox identity``
                testCase
                    "policy drift invalidates an activated sandbox"
                    ``policy drift invalidates an activated sandbox``
                testCase
                    "activation rejects malformed sandbox list output"
                    ``activation rejects malformed sandbox list output`` ] ]
