namespace Galatea.App.Tools

open System.IO

type internal CommandPlan =
    { program: string
      arguments: string list
      hostWorkingDirectory: string
      omitEnvironment: Set<string> option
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

    let keepEnvironment excluded (name: string) =
        let key = name.ToUpperInvariant()

        not (Set.contains key excluded) && developmentEnvironment.Contains name

    let plan sandbox access excluded (workingDirectory: string) command =
        if not (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory) then
            Error $"The working directory does not exist: %s{workingDirectory}"
        else
            Sandbox.command sandbox access workingDirectory (Path.GetTempPath()) (shell ()) command
            |> Result.map (fun (program, arguments, realWorkdir, filter) ->
                { program = program
                  arguments = arguments
                  hostWorkingDirectory = realWorkdir
                  omitEnvironment = Some excluded
                  seccomp = filter })
