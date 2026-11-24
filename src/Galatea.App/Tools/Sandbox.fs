namespace Galatea.App.Tools

open System
open System.IO
open System.Buffers.Binary
open System.Runtime.InteropServices
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<RequireQualifiedAccess>]
type NetworkAccess =
    | Offline
    | Online

[<RequireQualifiedAccess>]
type ShellAccess =
    | ReadOnly
    | Workspace of NetworkAccess

type SandboxPolicy =
    { workdir: string
      tempDirectory: string
      readOnlyPaths: string list
      access: ShellAccess }

type Sandbox =
    private
    | Bubblewrap of program: string * dataDirectory: string
    | Seatbelt of dataDirectory: string

module Sandbox =
    let internal protectedPaths dataDirectory workdir =
        traverse HostFilePath.resolveRealPath [ dataDirectory; Path.Combine(workdir, ".git", "hooks") ]
        |> Result.map List.distinct

    let internal policy access dataDirectory workdir tempDirectory =
        result {
            let! workdir = HostFilePath.resolveRealPath workdir
            let! tempDirectory = HostFilePath.resolveRealPath tempDirectory
            let! readOnlyPaths = protectedPaths dataDirectory workdir

            return
                { workdir = workdir
                  tempDirectory = tempDirectory
                  readOnlyPaths = readOnlyPaths
                  access = access }
        }

    let internal bubblewrapArguments (policy: SandboxPolicy) shell command =
        [ "--ro-bind"
          "/"
          "/"
          "--dev"
          "/dev"
          "--proc"
          "/proc"
          match policy.access with
          | ShellAccess.ReadOnly -> ()
          | ShellAccess.Workspace _ ->
              yield!
                  [ "--bind"
                    policy.workdir
                    policy.workdir
                    "--bind"
                    policy.tempDirectory
                    policy.tempDirectory ]
          if policy.access <> ShellAccess.Workspace NetworkAccess.Online then
              yield! [ "--unshare-net"; "--unshare-ipc"; "--seccomp"; "3" ] ]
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

    let private offlineFilter () =
        // seccomp_data supplies the audit architecture and syscall number before the syscall runs.
        let abi =
            match RuntimeInformation.ProcessArchitecture with
            | Architecture.X64 -> Ok(0xC000003Eu, 41u, 42u)
            | Architecture.Arm64 -> Ok(0xC00000B7u, 198u, 203u)
            | arch -> Error $"Offline bubblewrap is unsupported on %O{arch}."

        abi
        |> Result.map (fun (architecture, socket, connect) ->
            let loadWord = 0x20us
            let jumpEqual = 0x15us
            let jumpAtLeast = 0x35us
            let ret = 0x06us
            let denied = 0x00050001u
            let allowed = 0x7FFF0000u

            let instructions =
                [| loadWord, 0uy, 0uy, 4u
                   jumpEqual, 0uy, 6uy, architecture
                   loadWord, 0uy, 0uy, 0u
                   // Reject alternate syscall encodings and async socket operations.
                   jumpAtLeast, 4uy, 0uy, 0x40000000u
                   jumpEqual, 3uy, 0uy, socket
                   jumpEqual, 2uy, 0uy, connect
                   jumpEqual, 1uy, 0uy, 425u
                   ret, 0uy, 0uy, allowed
                   ret, 0uy, 0uy, denied |]

            let bytes = Array.zeroCreate<byte> (instructions.Length * 8)

            for index, (code, yes, no, value) in Array.indexed instructions do
                let offset = index * 8
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), code)
                bytes[offset + 2] <- yes
                bytes[offset + 3] <- no
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), value)

            bytes)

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
          if policy.access <> ShellAccess.Workspace NetworkAccess.Online then
              "(deny network*)"
          match policy.access with
          | ShellAccess.ReadOnly -> ()
          | ShellAccess.Workspace _ -> $"""(allow file-write* %s{writable} (literal "/dev/null"))"""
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

    let internal command sandbox access workdir tempDirectory shell command =
        match sandbox with
        | Bubblewrap(program, dataDirectory) ->
            result {
                let! policy = policy access dataDirectory workdir tempDirectory

                let! filter =
                    match access with
                    | ShellAccess.Workspace NetworkAccess.Online -> Ok None
                    | _ -> offlineFilter () |> Result.map Some

                // An attempted bind below the .git file of a worktree fails with ENOTDIR.
                let policy =
                    { policy with
                        readOnlyPaths = List.filter exists policy.readOnlyPaths }

                return program, bubblewrapArguments policy shell command, policy.workdir, filter
            }
        | Seatbelt dataDirectory ->
            policy access dataDirectory workdir tempDirectory
            |> Result.map (fun policy ->
                "/usr/bin/sandbox-exec", [ "-p"; seatbeltProfile policy; shell; "-c"; command ], policy.workdir, None)
