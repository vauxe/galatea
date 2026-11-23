namespace Galatea.App.Tools

open System
open System.IO
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type SandboxPolicy =
    { workdir: string
      tempDirectory: string
      readOnlyPaths: string list }

type Sandbox =
    private
    | Bubblewrap of program: string * dataDirectory: string
    | Seatbelt of dataDirectory: string

module Sandbox =
    let internal protectedPaths dataDirectory workdir =
        traverse HostFilePath.resolveRealPath [ dataDirectory; Path.Combine(workdir, ".git", "hooks") ]
        |> Result.map List.distinct

    let internal policy dataDirectory workdir tempDirectory =
        result {
            let! workdir = HostFilePath.resolveRealPath workdir
            let! tempDirectory = HostFilePath.resolveRealPath tempDirectory
            let! readOnlyPaths = protectedPaths dataDirectory workdir

            return
                { workdir = workdir
                  tempDirectory = tempDirectory
                  readOnlyPaths = readOnlyPaths }
        }

    let internal bubblewrapArguments (policy: SandboxPolicy) shell command =
        [ "--ro-bind"
          "/"
          "/"
          "--dev"
          "/dev"
          "--proc"
          "/proc"
          "--bind"
          policy.workdir
          policy.workdir
          "--bind"
          policy.tempDirectory
          policy.tempDirectory ]
        @ (policy.readOnlyPaths
           |> List.collect (fun path -> [ "--ro-bind-try"; path; path ]))
        @ [ "--chdir"
            policy.workdir
            "--die-with-parent"
            "--unshare-pid"
            "--"
            shell
            "-c"
            command ]

    let internal seatbeltProfile (policy: SandboxPolicy) =
        let subpath (path: string) =
            let escaped = path.Replace("\\", "\\\\").Replace("\"", "\\\"")
            $"""(subpath "%s{escaped}")"""

        let writable =
            [ policy.workdir; "/tmp"; "/private/tmp"; policy.tempDirectory ]
            |> List.distinct
            |> List.map subpath
            |> String.concat " "

        [ "(version 1)"
          "(allow default)"
          "(deny file-write*)"
          $"""(allow file-write* %s{writable} (literal "/dev/null"))"""
          for path in policy.readOnlyPaths do
              $"(deny file-write* %s{subpath path})" ]
        |> String.concat "\n"

    let private executable path =
        File.Exists path
        && (File.GetUnixFileMode path
            &&& (UnixFileMode.UserExecute
                 ||| UnixFileMode.GroupExecute
                 ||| UnixFileMode.OtherExecute))
           <> enum<UnixFileMode> 0

    let internal requireLinux (isExecutable: string -> bool) (path: string) dataDirectory =
        [ for directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) do
              Path.GetFullPath(Path.Combine(directory, "bwrap"))
          "/usr/bin/bwrap" ]
        |> List.tryFind isExecutable
        |> Option.map (fun program -> Bubblewrap(program, dataDirectory))
        |> ofOption
            "bubblewrap (bwrap) is required on Linux and WSL2. Install it (for example: sudo apt install bubblewrap) and restart Galatea."

    let require dataDirectory =
        if OperatingSystem.IsLinux() then
            let path =
                Environment.GetEnvironmentVariable "PATH"
                |> Option.ofObj
                |> Option.defaultValue ""

            requireLinux executable path dataDirectory
        elif OperatingSystem.IsMacOS() then
            if executable "/usr/bin/sandbox-exec" then
                Ok(Seatbelt dataDirectory)
            else
                Error "/usr/bin/sandbox-exec is required on macOS."
        else
            Error "The workspace sandbox requires Linux, WSL2, or macOS."

    let private exists (path: string) =
        try
            File.GetAttributes path |> ignore
            true
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    let internal command sandbox workdir tempDirectory shell command =
        match sandbox with
        | Bubblewrap(program, dataDirectory) ->
            policy dataDirectory workdir tempDirectory
            |> Result.map (fun policy ->
                // An attempted bind below the .git file of a worktree fails with ENOTDIR.
                let policy =
                    { policy with
                        readOnlyPaths = List.filter exists policy.readOnlyPaths }

                program, bubblewrapArguments policy shell command, policy.workdir)
        | Seatbelt dataDirectory ->
            policy dataDirectory workdir tempDirectory
            |> Result.map (fun policy ->
                "/usr/bin/sandbox-exec", [ "-p"; seatbeltProfile policy; shell; "-c"; command ], policy.workdir)
