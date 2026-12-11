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
    | ReviewWorktree
    | Workspace of NetworkAccess
    | ChildWorkspace

type SandboxPolicy =
    {
        workdir: string
        tempDirectory: string
        dataDirectory: string
        worktreeRoot: string option
        allowedReadWorktrees: string list
        readOnlyPaths: string list
        access: ShellAccess
    }

type Sandbox =
    private
    | Bubblewrap of program: string * dataDirectory: string
    | Seatbelt of dataDirectory: string

module Sandbox =
    let internal offline access =
        access <> ShellAccess.Workspace NetworkAccess.Online

    let internal protectedPaths dataDirectory workdir =
        let git = Path.Combine(workdir, ".git")
        let protectedGit = if File.Exists git then git else Path.Combine(git, "hooks")

        traverse HostFilePath.resolveRealPath [ dataDirectory; protectedGit ]
        |> Result.map List.distinct

    let internal policy access dataDirectory workdir tempDirectory (worktreeRoot, allowedReadWorktrees) =
        result {
            let requested = workdir
            let! workdir = HostFilePath.resolveRealPath requested
            let! dataDirectory = HostFilePath.resolveRealPath dataDirectory
            let! tempDirectory = HostFilePath.resolveRealPath tempDirectory
            let! protectedRoots = protectedPaths dataDirectory workdir

            do!
                check
                    (not (
                        HostFilePath.within dataDirectory workdir
                        || HostFilePath.within dataDirectory tempDirectory
                    ))
                    "The shell workdir and temporary directory must be outside Galatea data."

            do!
                check
                    ((access <> ShellAccess.ChildWorkspace && access <> ShellAccess.ReviewWorktree)
                     || HostFilePath.samePath requested workdir)
                    "The confined workdir no longer resolves to its bound path."

            return
                {
                    workdir = workdir
                    tempDirectory = tempDirectory
                    dataDirectory = dataDirectory
                    worktreeRoot = worktreeRoot
                    allowedReadWorktrees = allowedReadWorktrees
                    readOnlyPaths = List.filter ((<>) dataDirectory) protectedRoots
                    access = access
                }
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

        policy.dataDirectory
        :: (Option.toList policy.worktreeRoot @ policy.readOnlyPaths)
        |> List.collect ancestors
        |> List.distinct
        |> List.sort

    let internal bubblewrapArguments (policy: SandboxPolicy) invocation =
        let root = policy.worktreeRoot |> Option.filter Directory.Exists

        let managed =
            root |> Option.exists (fun path -> HostFilePath.within path policy.workdir)

        let writable =
            match policy.access with
            | ShellAccess.ChildWorkspace
            | ShellAccess.Workspace _ -> true
            | _ -> false

        [
            if policy.access = ShellAccess.ReviewWorktree then
                for path in [ "/usr"; "/bin"; "/sbin"; "/lib"; "/lib64" ] do
                    yield! [ "--ro-bind-try"; path; path ]

                if not managed then
                    yield! [ "--ro-bind"; policy.workdir; policy.workdir ]
            else
                yield! [ "--ro-bind"; "/"; "/" ]

            if writable then
                if not managed then
                    yield! [ "--bind"; policy.workdir; policy.workdir ]

                yield! [ "--bind"; policy.tempDirectory; policy.tempDirectory ]

                for path in protectedAncestors policy do
                    yield! [ "--bind"; path; path ]

            match root with
            | Some root ->
                yield! [ "--tmpfs"; root ]

                for path in policy.allowedReadWorktrees do
                    if managed && writable && HostFilePath.samePath path policy.workdir then
                        yield! [ "--bind"; path; path ]
                    else
                        yield! [ "--ro-bind-try"; path; path ]

                yield! [ "--remount-ro"; root ]
            | None -> ()

            yield! [ "--dev"; "/dev"; "--proc"; "/proc" ]

            if offline policy.access then
                yield! [ "--unshare-net"; "--unshare-ipc"; "--seccomp"; "3" ]
        ]
        @ (policy.readOnlyPaths
           |> List.collect (fun path -> [ "--ro-bind-try"; path; path ]))
        @ [ "--tmpfs"; policy.dataDirectory; "--remount-ro"; policy.dataDirectory ]
        @ [
            if hidesRun policy then
                yield! [ "--tmpfs"; "/run"; "--remount-ro"; "/run" ]

            if policy.access = ShellAccess.ReviewWorktree then
                yield! [ "--remount-ro"; "/" ]

            yield!
                [
                    "--chdir"
                    policy.workdir
                    "--new-session"
                    "--die-with-parent"
                    "--unshare-pid"
                    "--"
                ]
        ]
        @ invocation

    type private FilterInstruction =
        | Label of string
        | Statement of uint16 * uint32
        | Branch of code: uint16 * value: uint32 * yes: string * no: string

    let private assembleFilter instructions =
        let labels = Collections.Generic.Dictionary<string, int>(StringComparer.Ordinal)
        let mutable position = 0

        for instruction in instructions do
            match instruction with
            | Label name -> labels.Add(name, position)
            | _ -> position <- position + 1

        let bytes = Array.zeroCreate<byte>(position * 8)
        let count = position
        position <- 0

        let jump target =
            let destination = labels[target]
            let distance = destination - position - 1

            if destination >= count || distance < 0 || distance > int Byte.MaxValue then
                invalidOp $"Invalid seccomp jump to %s{target}."

            byte distance

        for instruction in instructions do
            match instruction with
            | Label _ -> ()
            | _ ->
                let code, yes, no, value =
                    match instruction with
                    | Statement(code, value) -> code, 0uy, 0uy, value
                    | Branch(code, value, yes, no) -> code, jump yes, jump no, value
                    | Label _ -> invalidOp "Labels do not emit instructions."

                let offset = position * 8
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), code)
                bytes[offset + 2] <- yes
                bytes[offset + 3] <- no
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), value)
                position <- position + 1

        bytes

    let private offlineFilter () =
        // seccomp_data supplies the audit architecture and syscall number before the syscall runs.
        let abi =
            match RuntimeInformation.ProcessArchitecture with
            | Architecture.X64 -> Ok(0xC000003Eu, 41u)
            | Architecture.Arm64 -> Ok(0xC00000B7u, 198u)
            | arch -> Error $"Offline bubblewrap is unsupported on {arch}."

        abi
        |> Result.map (fun (architecture, socket) ->
            let loadWord = 0x20us
            let jumpEqual = 0x15us
            let jumpAtLeast = 0x35us
            let ret = 0x06us
            let denied = 0x00050001u
            let allowed = 0x7FFF0000u

            assembleFilter
                [
                    Statement(loadWord, 4u)
                    Branch(jumpEqual, architecture, "syscall", "deny")
                    Label "syscall"
                    Statement(loadWord, 0u)
                    Branch(jumpAtLeast, 0x40000000u, "deny", "uringSetup")
                    Label "uringSetup"
                    Branch(jumpEqual, 425u, "deny", "uringEnter")
                    Label "uringEnter"
                    Branch(jumpEqual, 426u, "deny", "uringRegister")
                    Label "uringRegister"
                    Branch(jumpEqual, 427u, "deny", "socket")
                    Label "socket"
                    Branch(jumpEqual, socket, "family", "allow")
                    // Only allow socket families and protocols confined to the private network namespace.
                    Label "family"
                    Statement(loadWord, 16u)
                    Branch(jumpEqual, 2u, "allow", "inet6")
                    Label "inet6"
                    Branch(jumpEqual, 10u, "allow", "netlink")
                    Label "netlink"
                    Branch(jumpEqual, 16u, "protocol", "deny")
                    Label "protocol"
                    Statement(loadWord, 32u)
                    Branch(jumpEqual, 0u, "allow", "deny")
                    Label "allow"
                    Statement(ret, allowed)
                    Label "deny"
                    Statement(ret, denied)
                ])

    let internal seatbeltProfile (policy: SandboxPolicy) =
        let pathFilter kind (path: string) =
            let escaped = path.Replace("\\", "\\\\").Replace("\"", "\\\"")
            $"""(%s{kind} "%s{escaped}")"""

        let subpath = pathFilter "subpath"
        let literal = pathFilter "literal"
        let temp = subpath policy.tempDirectory
        let data = subpath policy.dataDirectory
        let root = policy.worktreeRoot
        let worktrees = policy.workdir :: policy.allowedReadWorktrees

        let rec ancestors (path: string) =
            match Path.GetDirectoryName path with
            | null
            | "/" -> []
            | parent -> parent :: ancestors parent

        [
            "(version 1)"
            "(allow default)"
            "(deny file-write*)"
            if policy.access = ShellAccess.ReviewWorktree then
                "(deny file-read*)"

                for path in [ "/System"; "/usr"; "/bin"; "/sbin"; "/Library/Apple"; "/dev"; policy.workdir ] do
                    $"(allow file-read* %s{subpath path})"

                """(allow file-read* (literal "/") (literal "/private/var/select/sh"))"""
                """(allow file-read-metadata (literal "/var") (literal "/private") (literal "/private/var") (literal "/private/var/select"))"""
            if offline policy.access then
                "(deny network*)"
                """(allow network-bind (local ip "localhost:*"))"""
                """(allow network-inbound (local ip "localhost:*"))"""
                """(allow network-outbound (remote ip "localhost:*"))"""
                "(allow system-socket (socket-domain AF_UNIX))"
                $"(allow network-bind (local unix-socket %s{temp}))"
                $"(allow network-outbound (remote unix-socket %s{temp}))"
            match policy.access with
            | ShellAccess.ReadOnly
            | ShellAccess.ReviewWorktree -> """(allow file-write-data (literal "/dev/null"))"""
            | ShellAccess.Workspace _
            | ShellAccess.ChildWorkspace ->
                $"""(allow file-write* %s{subpath policy.workdir} %s{temp} (literal "/dev/null"))"""
            match root with
            | Some root ->
                $"(deny file-read* file-write* %s{subpath root})"

                if worktrees |> List.exists (HostFilePath.within root) then
                    $"(allow file-read-metadata %s{literal root})"

                for path in policy.allowedReadWorktrees do
                    match policy.access with
                    | ShellAccess.ChildWorkspace
                    | ShellAccess.Workspace _ when HostFilePath.samePath path policy.workdir ->
                        $"(allow file-read* file-write* %s{subpath path})"
                    | _ -> $"(allow file-read* %s{subpath path})"
            | None -> ()
            if policy.access = ShellAccess.ReviewWorktree then
                // getcwd needs each parent, including intermediate directories inside the masked root.
                for path in worktrees |> List.collect ancestors |> List.distinct do
                    if Some path <> root then
                        $"(allow file-read-metadata %s{literal path})"
            for path in policy.readOnlyPaths do
                $"(deny file-write* %s{subpath path})"
            $"(deny file-read* file-write* %s{data})"
            $"(deny network-outbound (remote unix-socket %s{data}))"

            for path in protectedAncestors policy do
                $"(deny file-write-unlink (require-all (vnode-type DIRECTORY) %s{literal path}))"
        ]
        |> String.concat "\n"

    let private executable path =
        File.Exists path
        && (File.GetUnixFileMode path
            &&& (UnixFileMode.UserExecute
                 ||| UnixFileMode.GroupExecute
                 ||| UnixFileMode.OtherExecute))
           <> enum<UnixFileMode> 0

    [<DllImport("libc", ExactSpelling = true)>]
    extern nativeint private realpath([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, nativeint buffer)

    [<DllImport("libc")>]
    extern void private free(nativeint buffer)

    let internal trustedLinuxExecutable path =
        let buffer = realpath (path, 0n)

        if buffer = 0n then
            None
        else
            try
                let resolved = Marshal.PtrToStringUTF8 buffer |> nonNull

                let user = HostFilePath.geteuid ()

                let rec protectedPath path =
                    Galatea.UnixFileStatus.tryPathPermissions path
                    |> Option.exists (fun status ->
                        (status.owner = 0u || status.owner = user) && status.mode &&& 0o022us = 0us)
                    && (match Path.GetDirectoryName path with
                        | null -> true
                        | parent -> protectedPath parent)

                if HostFilePath.linuxExecutable resolved && protectedPath resolved then
                    Some resolved
                else
                    None
            finally
                free buffer

    let internal requireLinux resolveExecutable dataDirectory =
        [ "/usr/bin/bwrap"; "/bin/bwrap" ]
        |> List.tryPick resolveExecutable
        |> Option.map (fun program -> Bubblewrap(program, dataDirectory))
        |> ofOption
            "bubblewrap (bwrap) is required on Linux and WSL2. Install it (for example: sudo apt install bubblewrap) and restart Galatea."

    let require dataDirectory =
        if OperatingSystem.IsLinux() then
            requireLinux trustedLinuxExecutable dataDirectory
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

    let internal command sandbox access workdir tempDirectory worktrees invocation =
        match sandbox with
        | Bubblewrap(program, dataDirectory) ->
            result {
                let! policy = policy access dataDirectory workdir tempDirectory worktrees

                let! filter =
                    if offline access then
                        offlineFilter () |> Result.map Some
                    else
                        Ok None

                // An attempted bind below the .git file of a worktree fails with ENOTDIR.
                let! readOnlyPaths =
                    traverse
                        (fun path -> exists path |> Result.map (fun present -> if present then Some path else None))
                        policy.readOnlyPaths

                let policy =
                    { policy with
                        readOnlyPaths = List.choose id readOnlyPaths
                    }

                return program, bubblewrapArguments policy invocation, policy.workdir, filter
            }
        | Seatbelt dataDirectory ->
            policy access dataDirectory workdir tempDirectory worktrees
            |> Result.map (fun policy ->
                "/usr/bin/sandbox-exec", [ "-p"; seatbeltProfile policy ] @ invocation, policy.workdir, None)
