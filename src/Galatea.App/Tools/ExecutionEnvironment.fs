namespace Galatea.App.Tools

open System
open System.IO

type internal CommandPlan =
    { program: string
      arguments: string list
      hostWorkingDirectory: string
      keepEnvironment: (string -> bool) option
      additionalEnvironment: (string * string) list
      seccomp: byte array option }

module internal ExecutionEnvironment =
    let private shell () =
        [ "/bin/bash"
          "/usr/bin/bash"
          "/usr/local/bin/bash"
          "/opt/homebrew/bin/bash" ]
        |> List.tryFind File.Exists
        |> Option.defaultValue "/bin/sh"

    let private developmentEnvironment =
        set
            [ "PATH"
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
              "SSL_CERT_DIR" ]

    let keepEnvironment excluded passed (name: string) =
        let key = name.ToUpperInvariant()

        passed |> Set.contains name
        || (not (Set.contains key excluded) && developmentEnvironment.Contains name)

    let private shellInvocation passed command =
        let invocation = [ shell (); "-c"; command ]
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
                [ for name, alias, _ in environment do
                      yield sprintf "export %s=\"$%s\"" name alias
                      yield "unset " + alias
                  yield "exec \"$@\"" ]
                |> String.concat "\n"

            [ "/bin/sh"; "-c"; restore; "galatea-shell" ] @ invocation,
            (environment |> List.map (fun (_, alias, value) -> alias, value))

    let plan sandbox access (excluded, passed) (workingDirectory: string) tempDirectory command =
        if not (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory) then
            Error $"The working directory does not exist: %s{workingDirectory}"
        else
            let tempVariables = [ "TMPDIR"; "TMP"; "TEMP" ]

            let invocation, additional =
                shellInvocation (Set.difference passed (Set.ofList tempVariables)) command

            Sandbox.command sandbox access workingDirectory tempDirectory invocation
            |> Result.map (fun (program, arguments, realWorkdir, filter) ->
                { program = program
                  arguments = arguments
                  hostWorkingDirectory = realWorkdir
                  keepEnvironment = Some(keepEnvironment excluded Set.empty)
                  additionalEnvironment = additional @ (tempVariables |> List.map (fun name -> name, tempDirectory))
                  seccomp = filter })
