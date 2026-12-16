namespace Galatea.Engine

open System
open System.Globalization
open System.IO
open System.Text
open Galatea

type internal SandboxScope =
    {
        workspace: string
        addDirs: (string * bool) list
        home: string
        shared: string
        writable: string
    }

[<RequireQualifiedAccess>]
type internal SandboxPolicy =
    | ReadOnly of SandboxScope
    | WorkspaceWritable of SandboxScope

[<RequireQualifiedAccess>]
type ExecutionPlan =
    internal
    | Direct
    | Confined of SandboxPolicy

[<RequireQualifiedAccess>]
type SandboxAvailability =
    | Available
    | Unavailable of reason: string

module internal Sandbox =
    let private real path =
        HostPaths.resolveRealPath path |> Result.defaultWith (IOException >> raise)

    let userHome () =
        match Environment.GetEnvironmentVariable "HOME" with
        | null
        | "" -> Environment.GetFolderPath Environment.SpecialFolder.UserProfile
        | value -> value
        |> Storage.directoryPath

    let configHome () =
        match Environment.GetEnvironmentVariable "XDG_CONFIG_HOME" with
        | null
        | "" -> Path.Combine(userHome (), ".config")
        | value -> value

    let private homeSecrets user =
        [
            for name in
                """.ssh .aws .gnupg .kube .docker .netrc .npmrc .pypirc .codex .claude .git-credentials
                   .azure .bashrc .zshrc .profile .bash_profile .bash_login .zprofile .zshenv .zlogin
                   .config/systemd/user Library/LaunchAgents"""
                    .Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries) do
                Path.Combine(user, name)
        ]

    let hostSecrets () =
        [
            yield! homeSecrets (userHome ())
            for name in [ "gh"; "gcloud"; "systemd/user" ] do
                Path.Combine(configHome (), name)
        ]

    let private secretNames =
        "KEY SECRET TOKEN PASSWORD PASSWD CREDENTIAL AUTH PRIVATE COOKIE SESSION BEARER PASSPHRASE".Split ' '

    let private injectionNames =
        """GLOBIGNORE PS4 FPATH GIT_SSH_COMMAND GIT_EXEC_PATH GIT_ASKPASS SSH_ASKPASS GIT_EXTERNAL_DIFF
           GIT_CONFIG_PARAMETERS GIT_CONFIG_COUNT RUBYLIB PERL5DB OPENSSL_CONF OPENSSL_ENGINES OPENSSL_MODULES
           CORECLR_ENABLE_PROFILING DOTNET_ENABLE_PROFILING"""
            .Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Set.ofArray

    // Resolve only explicitly configured host variables. Never trust a client-provided extension.
    let shellEnvironment (lookup: string -> string | null) (config: AppConfig option) =
        let credentials =
            Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)

        let credential =
            function
            | CredentialSource.Environment name -> credentials.Add name |> ignore
            | CredentialSource.KeyFile _ -> ()

        let pass =
            match config with
            | None -> []
            | Some cfg ->
                for provider in cfg.providers do
                    provider.apiKeyEnv |> Option.iter (CredentialSource.Environment >> credential)

                for server in cfg.mcpServers do
                    match server.transport with
                    | McpTransport.Stdio(_, _, names) -> credentials.UnionWith names
                    | McpTransport.Http(_, bearer, headers) ->
                        Option.iter credential bearer

                        for _, header in headers do
                            match header with
                            | McpHeader.Secret source -> credential source
                            | McpHeader.Value _ -> ()

                cfg.shellPassEnv

        let allowed (name: string) =
            let key = name.ToUpperInvariant()

            Config.validStdioVariable name
            && not (
                credentials.Contains name
                || key.StartsWith("GALATEA_", StringComparison.Ordinal)
                || key.StartsWith("CORECLR_PROFILER", StringComparison.Ordinal)
                || injectionNames.Contains key
                || Array.exists (fun (part: string) -> key.Contains part) secretNames
            )

        let extra = pass |> List.filter allowed

        fun env ->
            let mutable vars =
                Config.filterLaunchEnv env
                |> Map.filter (fun k _ -> not (credentials.Contains k))

            for key in extra do
                match lookup key with
                | null -> ()
                | value -> vars <- vars.Add(key, value)

            for key in [ "GALATEA_SHARED"; "GALATEA_SHARED_DIR" ] do
                match Map.tryFind key env with
                | None -> ()
                | Some path -> vars <- vars.Add(key, path)

            vars

    let ptySafe (read: string -> string option) =
        let caps =
            read "/proc/self/status"
            |> Option.bind (fun status ->
                status.Split '\n'
                |> Array.tryFind (fun line -> line.StartsWith("CapEff:", StringComparison.Ordinal)))

        match read "/proc/sys/dev/tty/legacy_tiocsti", caps with
        | Some legacy, Some line when legacy.Trim() = "0" ->
            match UInt64.TryParse(line[7..].Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) with
            | true, bits -> bits &&& (1UL <<< 21) = 0UL
            | false, _ -> false
        | _ -> false

    let checkPty () =
        not (OperatingSystem.IsLinux())
        || ptySafe (fun path -> Storage.protect (fun () -> File.ReadAllText path) |> Result.toOption)

    let binaryRoots = [ "/usr"; "/bin"; "/sbin"; "/lib"; "/lib64"; "/opt"; "/nix" ]
    let systemRoots = "/etc" :: binaryRoots

    let private linuxArgs pty =
        [
            "--unshare-net"
            "--unshare-pid"
            "--die-with-parent"
            if not pty then
                "--new-session"
            "--tmpfs"
            "/tmp"
            "--proc"
            "/proc"
            "--dev"
            "/dev"
            for root in systemRoots do
                if Directory.Exists root then
                    "--ro-bind"
                    root
                    root
        ]

    let private under (root: string) (path: string) =
        path.Equals(root, HostPaths.comparison)
        || path.StartsWith(root.TrimEnd('/') + "/", HostPaths.comparison)

    let private overlaps a b = under a b || under b a

    let private reject () =
        raise (IOException "Unsafe or changed sandbox mount.")

    let private kind path =
        UnixFileStatus.pathStatus path
        |> Option.map (fun status -> int status.mode &&& 0xf000)

    let private directory path =
        if real path <> path || kind path <> Some 0x4000 then
            reject ()

    // A gitfile is untrusted. Only import external metadata with a matching worktree
    // backlink or a modules directory belonging to a verified enclosing repository.
    let private gitPaths forbidden root =
        let read path =
            use stream = Storage.openRegular path FileAccess.Read false
            Encoding.UTF8.GetString(UnixFileStatus.readBounded stream 4096).TrimEnd('\r', '\n')

        let checkedDir path =
            if forbidden path then
                reject ()

            directory path
            path

        let pointer dir name =
            real (Path.Combine(dir, read (Path.Combine(dir, name))))

        let head dir =
            if kind (Path.Combine(dir, "HEAD")) <> Some 0x8000 then
                reject ()

        let rec metadata repo =
            let marker = Path.Combine(repo, ".git")

            match kind marker with
            | Some 0x4000 ->
                let git = checkedDir marker
                git, git, marker
            | Some 0x8000 ->
                let line = read marker

                if not (line.StartsWith("gitdir: ", StringComparison.Ordinal)) then
                    reject ()

                let git = real (Path.Combine(repo, line[8..])) |> checkedDir

                match kind (Path.Combine(git, "commondir")) with
                | Some 0x8000 ->
                    if not (HostPaths.samePath (pointer git "gitdir") marker) then
                        reject ()

                    let common = pointer git "commondir" |> checkedDir

                    if HostPaths.samePath common git || not (HostPaths.within common git) then
                        reject ()

                    head common
                    git, common, marker
                | None ->
                    head git

                    if not (HostPaths.within root git) then
                        let parent = Path.GetDirectoryName repo |> Option.ofObj |> Option.defaultWith reject

                        match Workspace.gitAncestors parent with
                        | [] -> reject ()
                        | ancestor :: _ ->
                            let ancestorGit, _, _ = metadata ancestor
                            let modules = Path.Combine(ancestorGit, "modules")
                            directory modules

                            if HostPaths.samePath modules git || not (HostPaths.within modules git) then
                                reject ()

                    git, git, marker
                | Some _ -> reject ()
            | _ -> reject ()

        match Workspace.gitAncestors root with
        | [] -> []
        | repo :: _ ->
            let git, common, marker = metadata repo

            if under git repo || under common repo then
                reject ()

            [ marker; common; git ] |> List.distinct

    let private aliases paths =
        paths |> List.collect (fun path -> [ path; real path ]) |> List.distinct

    let reservedMount () =
        let system =
            aliases ("/private/etc" :: "/proc" :: "/dev" :: "/System" :: systemRoots)

        let temp = aliases [ "/tmp"; "/private/tmp" ]

        fun metadata path ->
            List.exists (overlaps path) system
            || (if metadata then
                    List.exists (fun p -> under p path) temp
                else
                    List.exists (HostPaths.samePath path) temp)

    let private windowsDriveMount (path: string) =
        path = "/mnt"
        || (path.StartsWith("/mnt/", StringComparison.Ordinal)
            && path.Length >= 6
            && Char.IsAsciiLetter path[5]
            && (path.Length = 6 || path[6] = '/'))

    let private unescapeMount (value: string) =
        value
            .Replace("\\040", " ", StringComparison.Ordinal)
            .Replace("\\011", "\t", StringComparison.Ordinal)
            .Replace("\\012", "\n", StringComparison.Ordinal)
            .Replace("\\134", "\\", StringComparison.Ordinal)

    let private hasDrvfsOption (options: string) =
        options.Split ','
        |> Array.exists (fun opt -> opt = "aname=drvfs" || opt.StartsWith("aname=drvfs;", StringComparison.Ordinal))

    let internal parseHostInteropMounts (lines: seq<string>) =
        [
            for line in lines do
                let fields = line.Split ' '

                if
                    fields.Length >= 4
                    && (fields[2] = "drvfs" || (fields[2] = "9p" && hasDrvfsOption fields[3]))
                then
                    let raw = unescapeMount fields[1]

                    if Path.IsPathFullyQualified raw then
                        match Storage.protect (fun () -> Storage.directoryPath raw) with
                        | Ok mount when mount <> "/" && not (List.exists (fun root -> under root mount) systemRoots) ->
                            yield mount
                        | Ok _
                        | Error _ -> ()
        ]
        |> List.distinct

    let private hostInteropMounts =
        lazy
            (if OperatingSystem.IsLinux() then
                 Storage.protect (fun () -> File.ReadLines "/proc/mounts" |> parseHostInteropMounts)
                 |> Result.defaultValue []
             else
                 [])

    let private isHostInteropPath (path: string) =
        OperatingSystem.IsLinux()
        && (windowsDriveMount path || List.exists (overlaps path) hostInteropMounts.Value)

    let private layout policy (env: Map<string, string>) =
        let scope, ro =
            match policy with
            | SandboxPolicy.ReadOnly scope -> scope, true
            | SandboxPolicy.WorkspaceWritable scope -> scope, false

        let reserved = reservedMount ()

        let home = real scope.home
        let shared, own = scope.shared, scope.writable
        let skills = Path.Combine(home, "skills")
        let user = real (userHome ())

        let launchHome =
            Map.tryFind "HOME" env
            |> Option.filter Path.IsPathFullyQualified
            |> Option.defaultValue user
            |> real

        let defaultHome = real (Path.Combine(user, ".galatea"))

        let secrets =
            [
                if defaultHome <> home then
                    defaultHome
                yield! hostSecrets ()
                if launchHome <> user then
                    yield! homeSecrets launchHome
            ]
            |> aliases

        let managed = Path.Combine(home, "worktrees")
        let roots = (scope.workspace, false) :: scope.addDirs
        let mounts = ResizeArray<string * bool>()
        let git = ResizeArray<string>()

        if
            home <> scope.home
            || Path.GetDirectoryName own <> shared
            || reserved false home
            || reserved false user
        then
            reject ()

        let validate path =
            if reserved false path || List.exists (overlaps path) secrets then
                reject ()

            directory path

        let privateData path =
            under path home
            || under path user
            || (under home path && not (under managed path))

        let forbiddenGit path =
            privateData path || reserved true path || List.exists (overlaps path) secrets

        validate shared
        validate own

        for path, readOnly in roots do
            validate path

            if privateData path then
                reject ()

            mounts.Add(path, ro || readOnly)
            git.AddRange(gitPaths forbiddenGit path)

        if Directory.Exists skills then
            validate skills
            mounts.Add(skills, true)

        mounts.Add(shared, true)
        mounts.Add(own, ro)

        // Ignore unusable search entries. Only add grants disjoint from protected
        // locations and explicit mounts, even when a PATH entry is a symlink.
        let toolchains = Collections.Generic.HashSet<string>()

        let safe path =
            not (
                reserved false path
                || isHostInteropPath path
                || under path user
                || under path launchHome
                || overlaps home path
                || List.exists (overlaps path) secrets
                || mounts.Exists(fun (p, _) -> overlaps path p)
            )

        let inExplicitMount path =
            mounts.Exists(fun (p, _) -> under p path)

        let resolveToolPath (path: string) =
            if not (Path.IsPathFullyQualified path) then
                Some path
            else
                let normalized =
                    Storage.protect (fun () -> Storage.directoryPath path)
                    |> Result.defaultValue path

                if isHostInteropPath normalized then
                    if inExplicitMount normalized then
                        match HostPaths.resolveRealPath normalized with
                        | Ok resolved when inExplicitMount resolved -> Some resolved
                        | Ok _
                        | Error _ -> None
                    else
                        None
                elif
                    safe normalized
                    && (Directory.Exists normalized
                        || Storage.protect (fun () -> not (isNull (FileInfo(normalized).LinkTarget))) = Ok true)
                then
                    match HostPaths.resolveRealPath normalized with
                    | Ok resolved when isHostInteropPath resolved ->
                        if inExplicitMount resolved then Some resolved else None
                    | Ok resolved when
                        safe resolved
                        && Directory.Exists resolved
                        && Storage.protect (fun () -> kind resolved) = Ok(Some 0x4000)
                        ->
                        toolchains.Add resolved |> ignore
                        Some resolved
                    | Ok _
                    | Error _ -> Some path
                else
                    Some path

        let toolPath (path: string) =
            resolveToolPath path |> Option.defaultValue path

        let sanitizePath (value: string) =
            let seenRaw = Collections.Generic.HashSet<string>()
            let seenOut = Collections.Generic.HashSet<string>()
            let kept = ResizeArray<string>()

            for entry in value.Split ':' do
                if not (String.IsNullOrEmpty entry) && seenRaw.Add entry then
                    match resolveToolPath entry with
                    | Some resolved when seenOut.Add resolved -> kept.Add resolved
                    | Some _
                    | None -> ()

            String.Join(":", kept)

        let env =
            env
            |> Map.map (fun name value ->
                match name with
                | "PATH" -> sanitizePath value
                | "DOTNET_ROOT" -> toolPath value
                | _ -> value)
        // Parent binds precede overlays. A nested writable grant cannot undo a read-only root.
        let ordered = mounts |> Seq.sortBy (fun (p, r) -> p.Length, r) |> List.ofSeq

        let bindings =
            [
                for path, readOnly in ordered do
                    let denied = ordered |> List.exists (fun (p, r) -> r && p <> shared && under p path)
                    path, readOnly || denied
                for path in git do
                    path, true
            ]

        home, env, (toolchains |> Seq.sortBy _.Length |> List.ofSeq), bindings

    let private quote (path: string) =
        if String.exists Char.IsControl path then
            raise (IOException "Invalid Seatbelt path.")

        "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""

    let private rule op path = $"({op} (subpath {quote path}))"

    let private baseline =
        [
            "(version 1)"
            "(deny default)"
            "(allow process-fork process-exec sysctl-read file-read-metadata)"
            "(allow signal (target same-sandbox))"
            "(allow process-info* (target same-sandbox))"
            "(allow file-ioctl (literal \"/dev/tty\"))"
            "(deny network*)"
            for root in "/System" :: "/Library" :: binaryRoots do
                rule "allow file-read* file-map-executable" root
            for root in [ "/private/etc"; "/dev" ] do
                rule "allow file-read*" root
            "(allow file-write-data (literal \"/dev/null\") (literal \"/dev/tty\"))"
        ]
        |> String.concat "\n"

    let macProbe = "/usr/bin/sandbox-exec", [ "-p"; baseline; "/bin/sh"; "-c"; "true" ]

    let probeCommand () =
        if OperatingSystem.IsLinux() then
            Some("/usr/bin/bwrap", [ yield! linuxArgs false; "/bin/sh"; "-c"; "true" ])
        elif OperatingSystem.IsMacOS() then
            Some macProbe
        else
            None

    let seatbelt policy temp env =
        let home, env, toolchains, mounts = layout policy env

        let profile =
            [
                baseline
                rule "deny file-read* file-write*" home
                for root in toolchains do
                    rule "allow file-read* file-map-executable" root
                for path, ro in mounts do
                    rule "allow file-read*" path
                    rule (if ro then "deny file-write*" else "allow file-write*") path
                rule "allow file-read* file-write*" temp
                for path in hostSecrets () do
                    rule "deny file-read* file-write*" (real path)
            ]
            |> String.concat "\n"

        profile, env

    let cleanupTemp (dir: DirectoryInfo) =
        let rec restore parent name =
            match UnixFileStatus.statusAt parent name with
            | Some status when int status.mode &&& 0xf000 = 0x4000 ->
                if int status.mode &&& 0o400 = 0 then
                    UnixFileStatus.restoreUnreadableDirectoryAt parent name

                match UnixFileStatus.tryOpenAt parent name name with
                | None -> ()
                | Some handle ->
                    use folder = handle

                    UnixFileStatus.withDescriptor folder (fun fd ->
                        if UnixFileStatus.descriptorType fd = 0x4000 then
                            UnixFileStatus.restoreOwnerPermissions fd
                            UnixFileStatus.eachName fd name (restore fd))
            | _ -> ()

        restore Storage.atFdcwd dir.FullName
        dir.Delete true

    let prepare plan pty cwd cmd env =
        let shell = [ "-c"; cmd ]

        match plan with
        | ExecutionPlan.Direct -> "/bin/sh", shell, env, ignore
        | ExecutionPlan.Confined policy ->
            let privateEnv tmp env =
                let home = Path.Combine(tmp, "home")

                env
                |> Map.add "HOME" home
                |> Map.add "TMPDIR" tmp
                |> Map.add "XDG_CACHE_HOME" (Path.Combine(tmp, "cache"))
                |> Map.add "XDG_CONFIG_HOME" (Path.Combine(home, ".config"))
                |> Map.add "DOTNET_CLI_HOME" home

            if OperatingSystem.IsLinux() then
                if pty && not (checkPty ()) then
                    raise (IOException "Unsafe sandbox PTY. Use a non-PTY command.")

                let tmp = "/tmp/galatea-" + Guid.NewGuid().ToString("N")

                let _, env, toolchains, mounts = layout policy env

                let args =
                    [
                        yield! linuxArgs pty
                        "--dir"
                        tmp + "/home"
                        "--dir"
                        tmp + "/cache"
                        for root in toolchains do
                            "--ro-bind"
                            root
                            root
                        for path, ro in mounts do
                            (if ro then "--ro-bind" else "--bind")
                            path
                            path
                        "--chdir"
                        real cwd
                        "--"
                        "/bin/sh"
                        yield! shell
                    ]

                "/usr/bin/bwrap", args, (privateEnv tmp env |> Map.add "GIT_DISCOVERY_ACROSS_FILESYSTEM" "1"), ignore
            elif OperatingSystem.IsMacOS() then
                let dir = Directory.CreateTempSubdirectory "galatea-"
                let cleanup () = cleanupTemp dir

                try
                    let temp = real dir.FullName

                    for name in [ "home"; "cache" ] do
                        dir.CreateSubdirectory name |> ignore

                    let profile, env = seatbelt policy temp env
                    "/usr/bin/sandbox-exec", [ "-p"; profile; "/bin/sh"; yield! shell ], privateEnv temp env, cleanup
                with _ ->
                    cleanup ()
                    reraise ()
            else
                raise (IOException "Unsupported sandbox platform.")
