namespace Galatea.App.Tools

open Galatea.Core
open System
open System.IO
open System.Buffers.Binary
open System.Runtime.InteropServices
open Galatea.Agent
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

type internal SandboxPolicy =
    {
        workdir: string
        tempRoot: string
        tempDirectory: string option
        credentials: Credentials
        readablePaths: string list
        worktreeRoot: string option
        allowedReadWorktrees: string list
        extraReadOnlyDirs: string list
        extraReadWriteDirs: string list
        readOnlyPaths: string list
        readOnlyAliases: string list
        access: ShellAccess
    }

type Sandbox =
    private
    | Bubblewrap of program: string * home: string * dataDirectory: string
    | Seatbelt of home: string * dataDirectory: string

module Sandbox =
    let internal offline access =
        access <> ShellAccess.Workspace NetworkAccess.Online

    let private writable =
        function
        | ShellAccess.Workspace _
        | ShellAccess.ChildWorkspace -> true
        | ShellAccess.ReadOnly
        | ShellAccess.ReviewWorktree -> false

    let private hidesRun access workdir extras =
        offline access
        && not (
            HostFilePath.within "/run" workdir
            || List.exists (HostFilePath.samePath "/run") extras
        )

    let private privateTmp (policy: SandboxPolicy) =
        policy.workdir :: policy.extraReadOnlyDirs @ policy.extraReadWriteDirs
        |> List.exists (HostFilePath.samePath "/tmp")
        |> not

    let internal policy
        home
        access
        dataDirectory
        workdir
        sessionId
        (worktreeRoot, allowedReadWorktrees)
        (extraDirs: ExtraDir list)
        =
        result {
            let requested = workdir
            let! workdir = HostFilePath.resolveRealPath requested
            let! credentials = PathPolicy.credentials home dataDirectory
            let! dataDirectory = HostFilePath.resolveRealPath dataDirectory
            let! tempRoot = SessionTemp.root dataDirectory
            do! PathPolicy.validateWorkdir credentials.deniedPaths tempRoot workdir

            do!
                check
                    ((access <> ShellAccess.ChildWorkspace && access <> ShellAccess.ReviewWorktree)
                     || HostFilePath.samePath requested workdir)
                    "The confined workdir no longer resolves to its bound path."

            let! extraDirs =
                extraDirs
                |> traverse (fun (extra: ExtraDir) ->
                    result {
                        let! path = HostFilePath.resolveRealPath extra.path

                        do!
                            check
                                (HostFilePath.samePath path extra.path && Directory.Exists path)
                                $"The extra directory is unavailable at its bound path: %s{extra.path}"

                        do! PathPolicy.validateExtra credentials.deniedPaths dataDirectory worktreeRoot tempRoot path
                        return { extra with path = path }
                    })

            let paths = List.map (fun (extra: ExtraDir) -> extra.path)
            let explicitReadOnly = ExtraDir.readOnlyPaths extraDirs

            let canWrite path =
                writable access
                && not (List.exists (fun root -> PathPolicy.protects root path) explicitReadOnly)

            let extraReadWriteDirs, extraReadOnlyDirs =
                extraDirs
                |> List.partition (fun extra -> extra.access = WorkspaceAccess.ReadWrite && canWrite extra.path)

            let! git =
                traverse
                    (fun (write, path) -> PathPolicy.gitProtection write path)
                    [
                        canWrite workdir, workdir
                        for extra in extraReadWriteDirs do
                            true, extra.path
                        for extra in extraReadOnlyDirs do
                            false, extra.path
                    ]

            let mounted = git |> List.collect _.existing |> List.distinct
            let aliases = git |> List.collect _.aliases
            let missing = git |> List.collect _.missing
            let gitPaths = mounted @ aliases

            let overlapsMask reopened root git =
                PathPolicy.overlaps root git
                && (PathPolicy.protects git root
                    || not (
                        reopened
                        |> List.exists (fun path -> HostFilePath.within root path && HostFilePath.within path git)
                    ))

            let protectedMounts =
                [
                    for root in tempRoot :: credentials.deniedPaths @ PathPolicy.reservedMountPaths do
                        root, []
                    for root in Option.toList worktreeRoot do
                        root, allowedReadWorktrees |> List.filter (HostFilePath.samePath workdir)
                    if OperatingSystem.IsLinux() && hidesRun access workdir (paths extraDirs) then
                        "/run", paths extraDirs
                ]

            do!
                check
                    (gitPaths
                     |> List.forall (fun git ->
                         protectedMounts
                         |> List.exists (fun (root, opened) -> overlapsMask opened root git)
                         |> not))
                    "A protected Git path overlaps a sandbox mount."

            do!
                check
                    (extraDirs
                     |> List.forall (fun extra ->
                         gitPaths |> List.forall (fun git -> not (PathPolicy.protects git extra.path))))
                    "An extra directory is inside protected Git metadata."

            let readablePaths =
                if access = ShellAccess.ReviewWorktree then
                    []
                else
                    PathPolicy.readablePaths home (tempRoot :: Option.toList worktreeRoot @ credentials.deniedPaths)

            let! tempDirectory =
                if writable access then
                    result {
                        do!
                            check
                                (credentials.deniedPaths |> List.exists (PathPolicy.overlaps tempRoot) |> not)
                                "The session temporary directory overlaps a protected directory."

                        return! SessionTemp.prepare tempRoot sessionId |> Result.map Some
                    }
                else
                    Ok None

            return
                {
                    workdir = workdir
                    tempRoot = tempRoot
                    tempDirectory = tempDirectory
                    credentials = credentials
                    readablePaths = readablePaths
                    worktreeRoot = worktreeRoot
                    allowedReadWorktrees = allowedReadWorktrees
                    extraReadOnlyDirs = paths extraReadOnlyDirs
                    extraReadWriteDirs = paths extraReadWriteDirs
                    readOnlyPaths = mounted
                    readOnlyAliases = aliases @ missing |> List.distinct
                    access = access
                }
        }

    let private writeRoots (policy: SandboxPolicy) =
        if writable policy.access then
            policy.workdir :: policy.extraReadWriteDirs
            |> List.filter (fun path ->
                not (List.exists (fun root -> PathPolicy.protects root path) policy.extraReadOnlyDirs))
        else
            []

    let private protectedAncestors (policy: SandboxPolicy) =
        let roots = writeRoots policy

        let rec ancestors path =
            match Path.GetDirectoryName(path: string) with
            | null -> []
            | parent when
                roots
                |> List.exists (fun root -> not (HostFilePath.samePath root parent) && HostFilePath.within root parent)
                ->
                parent :: ancestors parent
            | _ -> []

        [
            yield!
                policy.credentials.deniedPaths @ policy.readOnlyAliases
                |> List.collect ancestors
                |> List.filter (fun path -> Directory.Exists path && not (HostFilePath.containsLink path))
            for path in
                policy.tempRoot :: Option.toList policy.worktreeRoot
                @ policy.readOnlyPaths
                @ policy.extraReadOnlyDirs do
                yield! ancestors path
        ]
        |> List.filter (fun path ->
            not (List.exists (fun root -> PathPolicy.protects root path) policy.extraReadOnlyDirs))
        |> List.distinct
        |> List.sort

    let internal bubblewrapArguments (policy: SandboxPolicy) invocation =
        let root = policy.worktreeRoot |> Option.filter Directory.Exists

        let managed =
            root |> Option.exists (fun path -> HostFilePath.within path policy.workdir)

        let extras = policy.extraReadOnlyDirs @ policy.extraReadWriteDirs
        let maskRun = hidesRun policy.access policy.workdir extras
        let maskTmp = privateTmp policy
        let review = policy.access = ShellAccess.ReviewWorktree
        let reviewPaths = [ "/usr"; "/bin"; "/sbin"; "/lib"; "/lib64" ]
        let grants = policy.workdir :: extras @ policy.allowedReadWorktrees
        let within = ExtraDir.containsPath

        // A private mount already hides the host tree. Only a deliberately reopened subtree
        // may need nested masks or binds, otherwise even empty mountpoints persist in /tmp.
        let visibleBeforeWorktrees path =
            let exposed parent =
                not (within parent path)
                || List.exists (fun grant -> within parent grant && within grant path) grants

            (not maskTmp || exposed "/tmp")
            && (not maskRun || exposed "/run")
            && (not review
                || List.exists (fun grant -> within grant path) (reviewPaths @ grants))

        let visible path =
            visibleBeforeWorktrees path
            && (not (Option.exists (fun root -> within root path) root)
                || List.exists (fun grant -> within grant path) policy.allowedReadWorktrees)

        let inManagedWorkdir path = managed && within policy.workdir path

        let ancestors =
            protectedAncestors policy |> List.filter visible |> List.sortBy String.length

        let writeMounts =
            writeRoots policy @ ancestors |> List.distinct |> List.sortBy String.length

        let readOnlyGrants =
            [
                if
                    not managed
                    && (review
                        || (not (writable policy.access) && maskTmp && within "/tmp" policy.workdir))
                then
                    policy.workdir
                yield! policy.extraReadOnlyDirs
            ]
            |> List.sortBy String.length

        [
            if review then
                for path in reviewPaths do
                    yield! [ "--ro-bind-try"; path; path ]
            elif List.contains "/" writeMounts then
                yield! [ "--bind"; "/"; "/" ]
            else
                yield! [ "--ro-bind"; "/"; "/" ]

            if maskTmp then
                match policy.tempDirectory with
                | Some temp -> yield! [ "--bind"; temp; "/tmp" ]
                | None -> yield! [ "--tmpfs"; "/tmp" ]

            if maskRun then
                yield! [ "--tmpfs"; "/run" ]

            // Restore package sources hidden by /tmp or /run before any nested writable grant.
            for path in policy.readablePaths |> List.sortBy String.length do
                if not (visibleBeforeWorktrees path) then
                    yield! [ "--ro-bind"; path; path ]

            for path in writeMounts do
                if path <> "/" && not (inManagedWorkdir path) then
                    yield! [ "--bind"; path; path ]

            for path in readOnlyGrants do
                yield! [ "--ro-bind"; path; path ]

            match root with
            | Some root when visibleBeforeWorktrees root || not policy.allowedReadWorktrees.IsEmpty ->
                yield! [ "--tmpfs"; root ]

                for path in policy.allowedReadWorktrees do
                    if managed && writable policy.access && HostFilePath.samePath path policy.workdir then
                        yield! [ "--bind"; path; path ]
                    else
                        yield! [ "--ro-bind-try"; path; path ]

                for path in ancestors do
                    if inManagedWorkdir path then
                        yield! [ "--bind"; path; path ]

                yield! [ "--remount-ro"; root ]
            | _ -> ()

            yield! [ "--dev"; "/dev"; "--proc"; "/proc" ]

            if offline policy.access then
                yield! [ "--unshare-net"; "--unshare-ipc"; "--seccomp"; "3" ]

            if writable policy.access then
                for path in policy.readOnlyPaths |> List.filter visible |> List.sortBy String.length do
                    yield! [ "--ro-bind"; path; path ]

            if
                Directory.Exists policy.tempRoot
                && (visible policy.tempRoot || (not maskTmp && policy.tempDirectory.IsSome))
            then
                yield! [ "--tmpfs"; policy.tempRoot ]

                if not maskTmp then
                    for temp in Option.toList policy.tempDirectory do
                        yield! [ "--bind"; temp; temp ]

                yield! [ "--remount-ro"; policy.tempRoot ]

            for mask in policy.credentials.masks do
                match mask with
                | CredentialMask.Directory path ->
                    if visible path then
                        yield! [ "--tmpfs"; path; "--remount-ro"; path ]
                | CredentialMask.File path ->
                    if visible path then
                        yield! [ "--ro-bind"; "/dev/null"; path ]

            if maskRun then
                yield! [ "--remount-ro"; "/run" ]

            if maskTmp && policy.tempDirectory.IsNone then
                yield! [ "--remount-ro"; "/tmp" ]

            if review then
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

                for temp in Option.toList policy.tempDirectory do
                    $"(allow network-bind (local unix-socket %s{subpath temp}))"
                    $"(allow network-outbound (remote unix-socket %s{subpath temp}))"
            match policy.access with
            | ShellAccess.ReadOnly
            | ShellAccess.ReviewWorktree -> """(allow file-write-data (literal "/dev/null"))"""
            | ShellAccess.Workspace _
            | ShellAccess.ChildWorkspace ->
                let filters =
                    List.map subpath (writeRoots policy) @ [ literal "/dev/null" ]
                    |> String.concat " "

                $"(allow file-write* %s{filters})"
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
            $"(deny file-read* file-write* %s{subpath policy.tempRoot})"
            for temp in Option.toList policy.tempDirectory do
                $"(allow file-read-metadata %s{literal policy.tempRoot})"
                $"(allow file-read* file-write* %s{subpath temp})"
            for path in policy.extraReadOnlyDirs do
                $"(deny file-write* %s{subpath path})"
            for path in policy.readOnlyPaths @ policy.readOnlyAliases do
                $"(deny file-write* %s{subpath path})"
                $"(deny file-write-unlink %s{literal path})"
            for path in policy.credentials.deniedPaths do
                $"(deny file-read* file-write* %s{subpath path})"
                $"(deny network-outbound (remote unix-socket %s{subpath path}))"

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

    let internal requireLinux resolveExecutable home dataDirectory =
        [ "/usr/bin/bwrap"; "/bin/bwrap" ]
        |> List.tryPick resolveExecutable
        |> Option.map (fun program -> Bubblewrap(program, home, dataDirectory))
        |> ofOption
            "bubblewrap (bwrap) is required on Linux and WSL2. Install it (for example: sudo apt install bubblewrap) and restart Galatea."

    let internal requireWithHome home dataDirectory =
        if OperatingSystem.IsLinux() then
            requireLinux trustedLinuxExecutable home dataDirectory
        elif OperatingSystem.IsMacOS() then
            if executable "/usr/bin/sandbox-exec" then
                Ok(Seatbelt(home, dataDirectory))
            else
                Error "/usr/bin/sandbox-exec is required on macOS."
        else
            Error "The workspace sandbox requires Linux, WSL2, or macOS."

    let require dataDirectory =
        requireWithHome (Environment.GetFolderPath Environment.SpecialFolder.UserProfile) dataDirectory

    let internal command sandbox access workdir sessionId worktrees extraDirs invocation =
        result {
            let home, dataDirectory =
                match sandbox with
                | Bubblewrap(_, home, dataDirectory)
                | Seatbelt(home, dataDirectory) -> home, dataDirectory

            let! policy = policy home access dataDirectory workdir sessionId worktrees extraDirs
            let temp = Option.defaultValue "/tmp" policy.tempDirectory

            match sandbox with
            | Bubblewrap(program, _, _) ->
                let! filter =
                    if offline access then
                        offlineFilter () |> Result.map Some
                    else
                        Ok None

                let temp = if privateTmp policy then "/tmp" else temp
                return program, bubblewrapArguments policy invocation, policy.workdir, temp, filter
            | Seatbelt _ ->
                return
                    "/usr/bin/sandbox-exec", [ "-p"; seatbeltProfile policy ] @ invocation, policy.workdir, temp, None
        }
