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
    | ChildWorkspace

type SandboxPolicy =
    { workdir: string
      tempDirectory: string
      dataDirectory: string
      readOnlyPaths: string list
      hiddenSockets: string list
      access: ShellAccess }

type Sandbox =
    private
    | Bubblewrap of program: string * dataDirectory: string
    | Seatbelt of dataDirectory: string

module Sandbox =
    let internal offline access =
        access <> ShellAccess.Workspace NetworkAccess.Online

    let internal protectedPaths dataDirectory workdir =
        traverse HostFilePath.resolveRealPath [ dataDirectory; Path.Combine(workdir, ".git", "hooks") ]
        |> Result.map List.distinct

    let internal policy access dataDirectory workdir tempDirectory =
        result {
            let requested = workdir
            let! workdir = HostFilePath.resolveRealPath requested
            let! dataDirectory = HostFilePath.resolveRealPath dataDirectory
            let! tempDirectory = HostFilePath.resolveRealPath tempDirectory
            let! hooks = HostFilePath.resolveRealPath (Path.Combine(workdir, ".git", "hooks"))

            do!
                check
                    (not (
                        HostFilePath.within dataDirectory workdir
                        || HostFilePath.within dataDirectory tempDirectory
                    ))
                    "The shell workdir and temporary directory must be outside Galatea data."

            do!
                check
                    (access <> ShellAccess.ChildWorkspace || HostFilePath.samePath requested workdir)
                    "The writable child workdir no longer resolves to its bound path."

            return
                { workdir = workdir
                  tempDirectory = tempDirectory
                  dataDirectory = dataDirectory
                  readOnlyPaths = [ hooks ]
                  hiddenSockets = []
                  access = access }
        }

    let private hidesRun policy =
        offline policy.access
        && not (
            HostFilePath.within "/run" policy.workdir
            || HostFilePath.within "/run" policy.tempDirectory
        )

    let private protectedAncestors (policy: SandboxPolicy) =
        let rec ancestors path =
            match Path.GetDirectoryName(path: string) with
            | null -> []
            | parent when parent <> policy.workdir && HostFilePath.within policy.workdir parent ->
                parent :: ancestors parent
            | _ -> []

        policy.dataDirectory :: (policy.readOnlyPaths @ policy.hiddenSockets)
        |> List.collect ancestors
        |> List.distinct
        |> List.sort

    let internal bubblewrapArguments (policy: SandboxPolicy) invocation =
        [ "--ro-bind"
          "/"
          "/"
          match policy.access with
          | ShellAccess.ReadOnly -> ()
          | ShellAccess.Workspace _
          | ShellAccess.ChildWorkspace ->
              yield!
                  [ "--bind"
                    policy.workdir
                    policy.workdir
                    "--bind"
                    policy.tempDirectory
                    policy.tempDirectory ]

              // A mount point cannot be renamed from inside the namespace.
              for path in protectedAncestors policy do
                  yield! [ "--bind"; path; path ]

          yield! [ "--dev"; "/dev"; "--proc"; "/proc" ]

          if offline policy.access then
              yield! [ "--unshare-net"; "--unshare-ipc"; "--seccomp"; "3" ] ]
        @ (policy.readOnlyPaths
           |> List.collect (fun path -> [ "--ro-bind-try"; path; path ]))
        @ (policy.hiddenSockets
           |> List.collect (fun path -> [ "--ro-bind"; "/dev/null"; path ]))
        @ [ "--tmpfs"; policy.dataDirectory; "--remount-ro"; policy.dataDirectory ]
        @ [ if hidesRun policy then
                yield! [ "--tmpfs"; "/run"; "--remount-ro"; "/run" ]

            yield!
                [ "--chdir"
                  policy.workdir
                  "--new-session"
                  "--die-with-parent"
                  "--unshare-pid"
                  "--" ] ]
        @ invocation

    let private offlineFilter () =
        // seccomp_data supplies the audit architecture and syscall number before the syscall runs.
        let abi =
            match RuntimeInformation.ProcessArchitecture with
            | Architecture.X64 -> Ok(0xC000003Eu, 41u)
            | Architecture.Arm64 -> Ok(0xC00000B7u, 198u)
            | arch -> Error $"Offline bubblewrap is unsupported on %O{arch}."

        abi
        |> Result.map (fun (architecture, socket) ->
            let loadWord = 0x20us
            let jumpEqual = 0x15us
            let jumpAtLeast = 0x35us
            let ret = 0x06us
            let denied = 0x00050001u
            let allowed = 0x7FFF0000u

            let instructions =
                [| loadWord, 0uy, 0uy, 4u
                   jumpEqual, 0uy, 14uy, architecture
                   loadWord, 0uy, 0uy, 0u
                   jumpAtLeast, 12uy, 0uy, 0x40000000u
                   jumpEqual, 11uy, 0uy, 425u // io_uring_setup
                   jumpEqual, 10uy, 0uy, 426u // io_uring_enter
                   jumpEqual, 9uy, 0uy, 427u // io_uring_register
                   jumpEqual, 0uy, 7uy, socket
                   // Only families that use the private network namespace or local socket paths.
                   loadWord, 0uy, 0uy, 16u
                   jumpEqual, 5uy, 0uy, 1u // AF_UNIX
                   jumpEqual, 4uy, 0uy, 2u // AF_INET
                   jumpEqual, 3uy, 0uy, 10u // AF_INET6
                   jumpEqual, 0uy, 3uy, 16u // AF_NETLINK
                   loadWord, 0uy, 0uy, 32u
                   jumpEqual, 0uy, 1uy, 0u // NETLINK_ROUTE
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
        let pathFilter kind (path: string) =
            let escaped = path.Replace("\\", "\\\\").Replace("\"", "\\\"")
            $"""(%s{kind} "%s{escaped}")"""

        let subpath = pathFilter "subpath"
        let literal = pathFilter "literal"
        let temp = subpath policy.tempDirectory
        let data = subpath policy.dataDirectory

        [ "(version 1)"
          "(allow default)"
          "(deny file-write*)"
          if offline policy.access then
              "(deny network*)"
              """(allow network-bind (local ip "localhost:*"))"""
              """(allow network-inbound (local ip "localhost:*"))"""
              """(allow network-outbound (remote ip "localhost:*"))"""
              "(allow system-socket (socket-domain AF_UNIX))"
              $"(allow network-bind (local unix-socket %s{temp}))"
              $"(allow network-outbound (remote unix-socket %s{temp}))"
          match policy.access with
          | ShellAccess.ReadOnly -> ()
          | ShellAccess.Workspace _
          | ShellAccess.ChildWorkspace ->
              $"""(allow file-write* %s{subpath policy.workdir} %s{temp} (literal "/dev/null"))"""
          for path in policy.readOnlyPaths do
              $"(deny file-write* %s{subpath path})"
          $"(deny file-read* file-write* %s{data})"
          $"(deny network-outbound (remote unix-socket %s{data}))"

          for path in protectedAncestors policy do
              $"(deny file-write-unlink (require-all (vnode-type DIRECTORY) %s{literal path}))" ]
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
            Ok true
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Ok false
        | :? IOException
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    [<DllImport("libc", EntryPoint = "realpath", SetLastError = true)>]
    extern nativeint private realPath([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, nativeint buffer)

    [<DllImport("libc", EntryPoint = "free")>]
    extern void private free(nativeint buffer)

    let internal socketPathError error =
        match error with
        | 2
        | 13
        | 20 -> Ok None // ENOENT, EACCES, ENOTDIR
        | 36
        | 40 when OperatingSystem.IsLinux() -> Ok None // ENAMETOOLONG, ELOOP
        | 62
        | 63 when OperatingSystem.IsMacOS() -> Ok None // ELOOP, ENAMETOOLONG
        | _ -> Error(System.ComponentModel.Win32Exception(error).Message)

    let internal hostSockets lines (policy: SandboxPolicy) =
        // Pathname Unix sockets can cross Linux network namespaces even on read-only mounts.
        let masked path =
            HostFilePath.within policy.dataDirectory path
            || (hidesRun policy && HostFilePath.within "/run" path)

        let resolve socket =
            let resolved = realPath (socket, 0n)

            if resolved = 0n then
                let error = Marshal.GetLastPInvokeError()

                if masked socket && not (Array.contains ".." (socket.Split('/'))) then
                    Ok None
                else
                    socketPathError error
                    |> Result.mapError (fun reason -> $"Cannot resolve host socket %s{socket}: %s{reason}")
            else
                try
                    let path = Marshal.PtrToStringUTF8 resolved |> nonNull
                    Ok(if masked path then None else Some path)
                finally
                    free resolved

        let sockets =
            lines
            |> Seq.choose (fun (line: string) ->
                let fields = line.Split(' ', 8, StringSplitOptions.RemoveEmptyEntries)

                if fields.Length = 8 && Path.IsPathFullyQualified fields[7] then
                    Some fields[7]
                else
                    None)
            |> Seq.distinct
            |> Seq.choose (fun socket ->
                match resolve socket with
                | Ok None -> None
                | Ok(Some path) -> Some(Ok path)
                | Error reason -> Some(Error reason))
            |> Seq.distinct
            |> Seq.truncate 4097
            |> List.ofSeq

        if sockets.Length > 4096 then
            Error "Too many host Unix socket paths to mask."
        else
            traverse id sockets

    let internal command sandbox access workdir tempDirectory invocation =
        match sandbox with
        | Bubblewrap(program, dataDirectory) ->
            result {
                let! policy = policy access dataDirectory workdir tempDirectory

                let! filter, hiddenSockets =
                    if offline access then
                        result {
                            let! filter = offlineFilter ()
                            let! sockets = hostSockets (File.ReadLines "/proc/net/unix") policy
                            return Some filter, sockets
                        }
                    else
                        Ok(None, [])

                // An attempted bind below the .git file of a worktree fails with ENOTDIR.
                let! readOnlyPaths =
                    traverse
                        (fun path -> exists path |> Result.map (fun present -> if present then Some path else None))
                        policy.readOnlyPaths

                let policy =
                    { policy with
                        readOnlyPaths = List.choose id readOnlyPaths
                        hiddenSockets = hiddenSockets }

                return program, bubblewrapArguments policy invocation, policy.workdir, filter
            }
        | Seatbelt dataDirectory ->
            policy access dataDirectory workdir tempDirectory
            |> Result.map (fun policy ->
                "/usr/bin/sandbox-exec", [ "-p"; seatbeltProfile policy ] @ invocation, policy.workdir, None)
