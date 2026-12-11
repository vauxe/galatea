namespace Galatea.App.Tools

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Threading
open Microsoft.Win32.SafeHandles
open Galatea
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<RequireQualifiedAccess>]
type internal CredentialMask =
    | Directory of string
    | File of string

type internal Credentials =
    {
        deniedPaths: string list
        masks: CredentialMask list
    }

type internal GitProtection =
    {
        existing: string list
        aliases: string list
        missing: string list
    }

module internal PathPolicy =
    let protects (directory: string) (path: string) : bool =
        ExtraDir.containsPath directory path || HostPaths.protects directory path

    let overlaps (left: string) (right: string) : bool =
        protects left right || protects right left

    let reservedMountPaths =
        if OperatingSystem.IsLinux() then
            [ "/dev"; "/proc" ]
        else
            []

    let siblingRoot (suffix: string) (data: string) : Result<string, string> =
        result {
            let! data = HostFilePath.resolveRealPath data
            let data = Path.TrimEndingDirectorySeparator data

            let path =
                match Directory.GetParent data with
                | NonNull directory when not (isNull directory.Parent) ->
                    Path.Combine(directory.FullName, Path.GetFileName data + "-" + suffix)
                | _ ->
                    let hash =
                        Encoding.UTF8.GetBytes data |> SHA256.HashData |> Convert.ToHexStringLower

                    Path.Combine(Path.GetTempPath(), $"galatea-{suffix}-{hash}")

            let! actual = HostFilePath.resolveRealPath path

            do!
                check
                    (HostFilePath.samePath actual path && not (overlaps data actual))
                    $"The managed {suffix} root must be separate from Galatea data and free of links."

            return actual
        }

    let private homePaths (home: string) names =
        if not (String.IsNullOrWhiteSpace home) && Path.IsPathFullyQualified home then
            names |> List.map (fun name -> Path.Combine(home, name))
        else
            []

    let private kind path =
        UnixFileStatus.entry path |> Option.map (fun (kind, _, _) -> kind)

    let credentials (home: string) (data: string) : Result<Credentials, string> =
        let paths =
            homePaths
                home
                [
                    ".ssh"
                    ".aws"
                    ".gnupg"
                    ".kube"
                    ".docker/config.json"
                    ".netrc"
                    ".npmrc"
                    ".pypirc"
                    ".config/gh"
                ]

        result {
            try
                let denied = ResizeArray<string>()
                let masks = ResizeArray<CredentialMask>()

                for path in data :: paths do
                    let! literal = HostFilePath.fullPath path
                    let literal = Path.TrimEndingDirectorySeparator literal
                    let! actual = HostFilePath.resolveRealPath literal

                    if HostFilePath.samePath "/dev/null" actual then
                        denied.Add literal
                    else
                        denied.Add actual

                        if literal <> actual then
                            denied.Add literal

                        match kind actual with
                        | Some 0x4000 -> masks.Add(CredentialMask.Directory actual)
                        | Some 0x8000 -> masks.Add(CredentialMask.File actual)
                        | None -> ()
                        | Some _ -> return! Error $"Unsupported protected path type: {actual}"

                // Bubblewrap cannot create mountpoints below an already sealed tmpfs.
                let covered path =
                    masks
                    |> Seq.exists (function
                        | CredentialMask.Directory parent -> parent <> path && ExtraDir.containsPath parent path
                        | CredentialMask.File _ -> false)

                return
                    {
                        deniedPaths = List.distinct (List.ofSeq denied)
                        masks =
                            List.ofSeq masks
                            |> List.distinct
                            |> List.filter (function
                                | CredentialMask.Directory path
                                | CredentialMask.File path -> not (covered path))
                    }
            with
            | :? IOException
            | :? UnauthorizedAccessException as failure -> return! Error failure.Message
        }

    let validateWorkdir (deniedPaths: string list) (tempRoot: string) (path: string) : Result<unit, string> =
        check
            (tempRoot :: deniedPaths |> List.exists (fun root -> protects root path) |> not)
            $"The shell workdir is inside a protected directory: {path}"

    let extraExclusions (data: string) (worktreeRoot: string option) (tempRoot: string) : string list =
        data :: tempRoot :: (Option.toList worktreeRoot @ reservedMountPaths)

    let validateExtra
        (deniedPaths: string list)
        (data: string)
        (worktreeRoot: string option)
        (tempRoot: string)
        (path: string)
        : Result<unit, string> =
        let reserved = extraExclusions data worktreeRoot tempRoot

        check
            (not (
                List.exists (overlaps path) reserved
                || List.exists (fun root -> protects root path) deniedPaths
            ))
            $"The extra directory overlaps a protected directory: {path}"

    let readablePaths (home: string) (deniedPaths: string list) : string list =
        let packages =
            homePaths home [ ".nuget/packages"; ".cargo/registry/src"; ".rustup"; ".dotnet" ]

        "/usr" :: "/opt" :: packages
        |> List.choose (HostFilePath.resolveRealPath >> Result.toOption)
        |> List.filter (fun path ->
            Directory.Exists path
            && not (List.exists (HostFilePath.samePath path) [ "/"; "/tmp"; "/run" ])
            && not (List.exists (overlaps path) (reservedMountPaths @ deniedPaths)))
        |> List.distinct

    let gitProtection (write: bool) (workdir: string) : Result<GitProtection, string> =
        let git = Path.Combine(workdir, ".git")
        let children = [ Path.Combine(git, "hooks"); Path.Combine(git, "config") ]

        result {
            try
                match kind git with
                | None ->
                    return
                        {
                            existing = []
                            aliases = []
                            missing = children
                        }
                | Some gitKind ->
                    let entries =
                        if gitKind = 0x4000 then
                            children |> List.map (fun path -> path, kind path)
                        else
                            [ (git, Some gitKind) ]

                    let incomplete = entries |> List.exists (snd >> Option.isNone)
                    let mounted = ResizeArray<string>()
                    let aliases = ResizeArray<string>()

                    if incomplete then
                        mounted.Add git

                    for path, entry in entries do
                        match entry with
                        | Some 0xa000 ->
                            do! check (not write) $"A protected Git path is a symbolic link: {path}"
                            let! actual = HostFilePath.resolveRealPath path
                            aliases.Add path

                            if Option.isSome (kind actual) then
                                mounted.Add actual
                            else
                                aliases.Add actual
                        | Some _ when not incomplete -> mounted.Add path
                        | _ -> ()

                    return
                        {
                            existing = List.ofSeq mounted
                            aliases = List.ofSeq aliases
                            missing = []
                        }
            with
            | :? IOException
            | :? UnauthorizedAccessException as failure -> return! Error failure.Message
        }

module internal SessionTemp =
    let root (data: string) : Result<string, string> = PathPolicy.siblingRoot "tmp" data

    let private cacheName = ".galatea-cache"

    let cacheEnvironment (tempPath: string) : (string * string) list =
        [
            "XDG_CACHE_HOME", "xdg-cache"
            "XDG_STATE_HOME", "xdg-state"
            "DOTNET_CLI_HOME", "dotnet"
            "NUGET_SCRATCH", "nuget-scratch"
            "NUGET_HTTP_CACHE_PATH", "nuget-http"
            "NPM_CONFIG_CACHE", "npm"
            "PIP_CACHE_DIR", "pip"
            "UV_CACHE_DIR", "uv"
            "GOCACHE", "go"
        ]
        |> List.map (fun (key, name) -> key, Path.Combine(tempPath, cacheName, name))

    let private sessionName (SessionId id) =
        if not (StoreSessions.validSessionId id) then
            raise (IOException "A Session ID must be a plain file name.")

        id

    let private requirePrivate fd path =
        match UnixFileStatus.statusAt fd "" with
        | Some status when status.owner = HostFilePath.geteuid () && status.mode &&& 0o777us = 0o700us -> ()
        | _ -> raise (IOException $"Expected an owner-only (0700) temporary directory: {path}")

    let private ownsRoot initialize fd path =
        requirePrivate fd path
        let marker = ".galatea-session-temp"

        let marked () =
            match UnixFileStatus.statusAt fd marker with
            | None -> false
            | Some status when status.mode &&& 0xf000us = 0x8000us && status.owner = HostFilePath.geteuid () -> true
            | Some _ -> raise (IOException $"Invalid Session temporary directory marker in {path}.")

        if marked () then
            true
        else
            // A pre-existing sibling can contain unrelated directories with valid Session names.
            let empty = not (UnixFileStatus.existsName fd path (fun _ -> true))

            if empty && initialize then
                let flags = UnixFileStatus.openFlags ()

                let mode =
                    flags.create
                    ||| flags.exclusive
                    ||| flags.closeOnExec
                    ||| flags.noFollow
                    ||| flags.writeOnly

                let created = UnixFileStatus.openAtCreate fd marker mode 0o600

                if created >= 0 then
                    use handle = new SafeFileHandle(nativeint created, true)
                    ()
                elif Marshal.GetLastPInvokeError() <> 17 then
                    UnixFileStatus.failIo "mark the Session temporary directory" (Marshal.GetLastPInvokeError())

            // A concurrent first launch may have marked the directory while it was being enumerated.
            if marked () then
                true
            elif empty && not initialize then
                false
            else
                raise (IOException $"Refusing to use an unmarked Session temporary directory: {path}")

    let prepare (root: string) (session: SessionId) : Result<string, string> =
        BoundedIO.tryFile (fun () ->
            let path = Path.Combine(root, sessionName session)
            SafeFs.withPrivateFileParent path 1 (fun fd _ -> ownsRoot true fd root |> ignore)
            SafeFs.withPrivateFileParent (Path.Combine(path, cacheName)) 1 (fun fd _ -> requirePrivate fd path)

            for _, cache in cacheEnvironment path do
                // Traverse the cache directory itself with O_NOFOLLOW. No file is created at the leaf.
                SafeFs.withPrivateFileParent (Path.Combine(cache, "_")) 2 (fun _ _ -> ())

            path)
        |> Result.mapError _.Message

    let private withDirectory parent name action =
        let flags = UnixFileStatus.openFlags ()

        let fd =
            UnixFileStatus.openat (parent, name, flags.openDirectory ||| flags.noFollow)

        use handle =
            new SafeFileHandle(nativeint (UnixFileStatus.checkOpenDescriptor fd), true)

        UnixFileStatus.withDescriptor handle action

    let rec private removeEntry (ct: CancellationToken) parent name =
        ct.ThrowIfCancellationRequested()

        match UnixFileStatus.statusAt parent name with
        | None -> ()
        | Some status ->
            let flags =
                if status.mode &&& 0xf000us = 0x4000us then
                    withDirectory parent name (fun fd ->
                        if status.mode &&& 0o700us <> 0o700us && status.owner = HostFilePath.geteuid () then
                            if not (UnixFileStatus.matchesAt fd "" status) then
                                raise (IOException $"Session temporary directory changed while opening '{name}'.")

                            UnixFileStatus.restoreOwnerPermissions fd

                        UnixFileStatus.eachName fd name (removeEntry ct fd))

                    if OperatingSystem.IsMacOS() then 0x80 else 0x200
                else
                    0

            if
                UnixFileStatus.matchesAt parent name status
                && UnixFileStatus.unlinkat (parent, name, flags) <> 0
            then
                let error = Marshal.GetLastPInvokeError()

                if error <> 2 then
                    UnixFileStatus.failIo "remove Session temporary entry" error

    let private withRoot data action =
        let path =
            root data |> Result.defaultWith (fun reason -> raise (IOException reason))

        SafeFs.withFileParent path (fun parent name ->
            if Option.isSome (UnixFileStatus.statusAt parent name) then
                withDirectory parent name (fun fd ->
                    if ownsRoot false fd path then
                        Some(action fd path)
                    else
                        None)
            else
                None)

    let ownedRoot (data: string) : Result<string option, string> =
        BoundedIO.tryFile (fun () -> withRoot data (fun _ path -> path))
        |> Result.mapError _.Message

    let remove (data: string) (session: SessionId) : unit =
        let id = sessionName session
        withRoot data (fun fd _ -> removeEntry CancellationToken.None fd id) |> ignore

    let clearCache (data: string) (session: SessionId) : unit =
        let id = sessionName session

        withRoot data (fun fd _ ->
            if Option.isSome (UnixFileStatus.statusAt fd id) then
                withDirectory fd id (fun session -> removeEntry CancellationToken.None session cacheName))
        |> ignore

    let sweep (data: string) (isOpen: SessionId -> bool) (ct: CancellationToken) : string list =
        let notices = ResizeArray<string>()

        let clean fd id =
            ct.ThrowIfCancellationRequested()

            if StoreSessions.validSessionId id && not (isOpen (SessionId id)) then
                match UnixFileStatus.statusAt fd id with
                | Some status when status.mode &&& 0xf000us = 0x4000us ->
                    match BoundedIO.tryFile (fun () -> removeEntry ct fd id) with
                    | Error error -> notices.Add $"Could not remove temporary directory '{id}': {error.Message}"
                    | Ok() -> ()
                | _ -> ()

        match
            BoundedIO.tryFile (fun () -> withRoot data (fun fd path -> UnixFileStatus.eachName fd path (clean fd)))
        with
        | Error error -> notices.Add $"Could not sweep Session temporary directories: {error.Message}"
        | Ok _ -> ()

        List.ofSeq notices
