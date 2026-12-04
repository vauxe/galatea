namespace Galatea.App.Tools

open System
open System.IO

open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<RequireQualifiedAccess>]
type internal ShellLaunch =
    | Sandboxed of ShellAccess
    | Unsandboxed

type internal CommandPlan =
    {
        program: string
        arguments: string list
        hostWorkingDirectory: string
        keepEnvironment: (string -> bool) option
        additionalEnvironment: (string * string) list
        processGroup: bool
        seccomp: byte array option
    }

module internal ExecutionEnvironment =
    let private shell () =
        [
            "/bin/bash"
            "/usr/bin/bash"
            "/usr/local/bin/bash"
            "/opt/homebrew/bin/bash"
        ]
        |> List.tryFind File.Exists
        |> Option.defaultValue "/bin/sh"

    let private developmentEnvironment =
        set
            [
                "PATH"
                "HOME"
                "USER"
                "LOGNAME"
                "SHELL"
                "TERM"
                "COLORTERM"
                "LANG"
                "LANGUAGE"
                "LC_ALL"
                "LC_COLLATE"
                "LC_CTYPE"
                "LC_MESSAGES"
                "LC_MONETARY"
                "LC_NUMERIC"
                "LC_TIME"
                "TZ"
                "TMP"
                "TEMP"
                "TMPDIR"
                "XDG_CACHE_HOME"
                "XDG_CONFIG_HOME"
                "XDG_DATA_HOME"
                "CC"
                "CXX"
                "AR"
                "AS"
                "LD"
                "NM"
                "RANLIB"
                "CFLAGS"
                "CXXFLAGS"
                "CPPFLAGS"
                "LDFLAGS"
                "MAKEFLAGS"
                "CMAKE_PREFIX_PATH"
                "PKG_CONFIG_PATH"
                "SDKROOT"
                "DEVELOPER_DIR"
                "DOTNET_ROOT"
                "DOTNET_ROOT_X64"
                "DOTNET_ROOT_ARM64"
                "DOTNET_CLI_HOME"
                "NUGET_PACKAGES"
                "JAVA_HOME"
                "GOPATH"
                "GOROOT"
                "GOCACHE"
                "GOMODCACHE"
                "CARGO_HOME"
                "RUSTUP_HOME"
                "VIRTUAL_ENV"
                "PYTHONPATH"
                "NODE_PATH"
                "SSL_CERT_FILE"
                "SSL_CERT_DIR"
            ]

    let keepEnvironment excluded passed (name: string) =
        let key = name.ToUpperInvariant()

        passed |> Set.contains name
        || (not (Set.contains key excluded) && developmentEnvironment.Contains name)

    let private shellInvocation passed invocation =
        let prefix = "GALATEA_SHELL_" + Guid.NewGuid().ToString("N") + "_"

        let environment =
            passed
            |> Set.toList
            |> List.choose (fun name ->
                Environment.GetEnvironmentVariable name
                |> Option.ofObj
                |> Option.map (fun value -> name, prefix + name, value))

        match environment with
        | [] -> invocation, []
        | _ ->
            // Deliver explicit variables after the OS sandbox starts. The launcher and sandbox
            // binary must never interpret names such as LD_PRELOAD or BASH_ENV.
            let restore =
                [
                    for name, alias, _ in environment do
                        yield sprintf "export %s=\"$%s\"" name alias
                        yield "unset " + alias
                    yield "exec \"$@\""
                ]
                |> String.concat "\n"

            [ "/bin/sh"; "-c"; restore; "galatea-shell" ] @ invocation,
            (environment |> List.map (fun (_, alias, value) -> alias, value))

    let resolveSetsid isExecutable (path: string) =
        seq {
            yield "/usr/bin/setsid"

            for directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) do
                yield Path.GetFullPath(Path.Combine(directory, "setsid"))
        }
        |> Seq.tryFind isExecutable
        |> ofOption "setsid is required for unsandboxed commands on Linux and WSL2."

    let plan sandbox launch (excluded, passed) (workingDirectory: string) tempDirectory worktrees command =
        result {
            do!
                check
                    (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory)
                    $"The working directory does not exist: %s{workingDirectory}"

            let tempVariables = [ "TMPDIR"; "TMP"; "TEMP" ]

            let basePlan =
                {
                    program = shell ()
                    arguments = [ "-c"; command ]
                    hostWorkingDirectory = workingDirectory
                    keepEnvironment = Some(keepEnvironment excluded Set.empty)
                    additionalEnvironment = tempVariables |> List.map (fun name -> name, tempDirectory)
                    processGroup = false
                    seccomp = None
                }

            match launch with
            | ShellLaunch.Sandboxed access ->
                let invocation, additional =
                    shellInvocation
                        (Set.difference passed (Set.ofList tempVariables))
                        (basePlan.program :: basePlan.arguments)

                let! program, arguments, realWorkdir, filter =
                    Sandbox.command sandbox access workingDirectory tempDirectory worktrees invocation

                return
                    { basePlan with
                        program = program
                        arguments = arguments
                        hostWorkingDirectory = realWorkdir
                        additionalEnvironment = additional @ basePlan.additionalEnvironment
                        seccomp = filter
                    }
            | ShellLaunch.Unsandboxed when OperatingSystem.IsLinux() ->
                let path =
                    Environment.GetEnvironmentVariable "PATH"
                    |> Option.ofObj
                    |> Option.defaultValue ""

                let! setsid = resolveSetsid HostFilePath.linuxExecutable path

                return
                    { basePlan with
                        program = setsid
                        arguments = "--" :: basePlan.program :: basePlan.arguments
                        processGroup = true
                    }
            | ShellLaunch.Unsandboxed when OperatingSystem.IsMacOS() -> return basePlan
            | ShellLaunch.Unsandboxed -> return! Error "Unsandboxed commands require Linux, WSL2, or macOS."
        }
