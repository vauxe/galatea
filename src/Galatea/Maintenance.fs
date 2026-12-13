module internal Galatea.Maintenance

open System
open System.IO
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading
open Galatea.Cli
open Galatea.Engine

let private uid () = App.Common.HostFilePath.geteuid ()

let private owned path mode =
    UnixFileStatus.pathStatus path
    |> Option.exists (fun s -> s.owner = uid () && int s.mode = mode)

let private credential (file: FileStream) =
    use stream = file

    if
        not (
            UnixFileStatus.statusHandle stream.SafeFileHandle
            |> Option.exists (fun s -> s.owner = uid () && int s.mode = 0o100600)
        )
    then
        raise (IOException "Expected a user-owned 0600 credential file.")

    (BoundedIO.readOpenFile 16384 "Credential" stream |> Utf8.decode).Trim()

let bearer home source =
    let value =
        match source with
        | TokenSource.File path -> SafeFs.openFile path |> credential
        | TokenSource.Default ->
            Environment.GetEnvironmentVariable "GALATEA_SERVER_TOKEN"
            |> Option.ofObj
            |> Option.defaultWith (fun () -> SafeFs.openUnderRoot home "server.token" |> credential)

    if
        String.IsNullOrWhiteSpace value
        || String.exists (fun c -> c < '!' || c > '~') value
    then
        invalidArg "token" "Invalid Bearer token."

    value

let auth home action file ct =
    task {
        let opts = ChatGptAuth.options home file

        let! result =
            task {
                match action with
                | Login ->
                    let! result = ChatGptAuth.login opts (fun url -> Console.Error.WriteLine url) ct
                    return result |> Result.map (fun account -> $"Signed in as {account}")
                | AuthStatus ->
                    let! result = ChatGptAuth.status opts ct

                    return
                        result
                        |> Result.map (function
                            | Some account -> $"Signed in as {account}"
                            | None -> "Signed out")
                | Logout ->
                    let! result = ChatGptAuth.logout opts ct

                    return
                        result
                        |> Result.map (fun revoked ->
                            if revoked then
                                "Signed out"
                            else
                                "Signed out locally. Remote revocation was not confirmed.")
            }

        match result with
        | Ok message ->
            Console.WriteLine message
            return 0
        | Error message -> return fail message
    }

let setup home (ct: CancellationToken) =
    task {
        Config.ensurePrivateDir home
        let path = Path.Combine(home, "config.json")

        if UnixFileStatus.pathStatus path |> Option.isSome then
            match Config.loadConfig home with
            | Error e -> return fail e
            | Ok _ ->
                if not (owned path 0o100600) then
                    return fail "Existing config.json must be user-owned with mode 0600."
                else
                    Console.WriteLine($"Using existing {path}")
                    return 0
        else
            let ask (label: string) fallback =
                task {
                    if Console.IsInputRedirected then
                        return fallback
                    else
                        Console.Error.Write($"{label} [{fallback}] ")
                        let! text = Console.In.ReadLineAsync ct

                        return
                            if String.IsNullOrWhiteSpace text then
                                fallback
                            else
                                (nonNull text).Trim()
                }

            let! provider = ask "Provider (openai or chatgpt)" "openai"
            let! model = ask "Model" "gpt-5"
            let config = Config.parseConfig "{}"B |> Result.defaultWith invalidOp

            let source =
                {
                    name = provider
                    kind =
                        match provider with
                        | "openai" -> ProviderKind.OpenAI
                        | "chatgpt" -> ProviderKind.ChatGpt
                        | _ -> invalidArg "provider" "Unknown provider."
                    apiKeyEnv = if provider = "openai" then Some "OPENAI_API_KEY" else None
                    apiKey = None
                    keyFile = None
                    authFile = None
                    baseUrl = None
                }

            Config.saveConfigAtomic
                home
                { config with
                    providers = [ source ]
                    models =
                        [
                            {
                                name = model
                                provider = provider
                                model = model
                            }
                        ]
                    defaultModel = Some model
                }

            Console.WriteLine($"Created {path}")

            Console.WriteLine(
                if provider = "openai" then
                    "Set OPENAI_API_KEY to start."
                else
                    "Run galatea auth login to start."
            )

            return 0
    }

let private git cwd args ct =
    task {
        let request =
            {
                command = "git"
                cwd = cwd
                args =
                    [
                        "--no-pager"
                        "-c"
                        "core.hooksPath=/dev/null"
                        "-c"
                        "core.fsmonitor=false"
                        "-c"
                        "core.sshCommand=false"
                    ]
                    @ args
                env = Config.currentLaunchEnv ()
                stdin = [||]
                timeoutMs = 10000
                maxOutputBytes = 65536
            }

        let! result = Process.runDirect request ct

        return
            match result with
            | Ok r when r.exitCode = 0 && not r.truncated -> Some((Utf8.decode r.stdout).TrimEnd())
            | Ok _
            | Error _ -> None
    }

let private library name (symbol: string) =
    if not RuntimeFeature.IsDynamicCodeSupported then
        true
    else
        let ext = if OperatingSystem.IsMacOS() then "dylib" else "so"

        match NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, $"lib{name}.{ext}")) with
        | true, handle ->
            try
                NativeLibrary.TryGetExport(handle, symbol) |> fst
            finally
                NativeLibrary.Free handle
        | _ -> false

let private configured home (p: ProviderConfig) ct =
    task {
        match p.kind with
        | ProviderKind.ChatGpt ->
            let! status = ChatGptAuth.status (ChatGptAuth.options home p.authFile) ct
            return Result.exists Option.isSome status
        | ProviderKind.OpenAI
        | ProviderKind.OpenAICompat
        | ProviderKind.Anthropic
        | ProviderKind.Gemini -> return Providers.checkProviderCredential home p
    }

let doctor home ct =
    task {
        let mutable valid = true

        let report label available required =
            let state =
                if available then "ok"
                elif required then "failed"
                else "unavailable"

            Console.WriteLine($"{label}  {state}")

            if required && not available then
                valid <- false

        report $"GALATEA_HOME {home} (0700)" (owned home 0o40700) true

        match Config.loadConfig home with
        | Error why ->
            report "config.json" false true
            Console.Error.WriteLine why
        | Ok config ->
            report "config.json (0600)" (owned (Path.Combine(home, "config.json")) 0o100600) true
            report "models" (not config.models.IsEmpty) false

            for p in config.providers do
                let! ok = configured home p ct
                report $"provider {p.name} credentials" ok true

        try
            let! active = LocalServer.health home ct
            report "server.sock" active.IsSome false
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? Net.Http.HttpRequestException -> report "server.sock" false true

        report "C spawn shim" (library "galatea_spawn" "galatea_spawn") true
        let! version = git Environment.CurrentDirectory [ "--version" ] ct
        report "git" version.IsSome true

        let studio =
            typeof<Avatar.AvatarOptions>.Assembly.GetManifestResourceNames()
            |> Array.contains "avatar/shaders/studio.bin"

        report
            "Avatar native renderer"
            (studio && library "galatea-avatar-gpu" "avatar_gpu_create_from_assets_v2")
            false

        return if valid then 0 else 1
    }

let private pruneStages home =
    let root = Path.Combine(home, "sessions")
    let mutable count = 0

    if Directory.Exists root && HostPaths.resolveRealPath root = Ok root then
        for dir in Directory.EnumerateDirectories(root, ".staging-*") do
            if owned dir 0o40700 then
                let path = Path.Combine(dir, "lock")
                let stale = Directory.GetLastWriteTimeUtc dir < DateTime.UtcNow.AddHours(-1.)

                if File.Exists path || stale then
                    match UnixFileStatus.tryAcquireLock path with
                    | Ok lock ->
                        use _lease = lock
                        Directory.Delete(dir, true)
                        count <- count + 1
                    | Error _ -> ()

    count

let pruneBefore cutoff home all ct =
    task {
        let mutable count = pruneStages home
        let root = Path.Combine(home, "worktrees")

        if Directory.Exists root && HostPaths.resolveRealPath root = Ok root then
            let sessions =
                Journal.listSessions home false |> Result.defaultWith (IOException >> raise)

            let env = Config.currentLaunchEnv ()

            for path in Directory.EnumerateDirectories root do
                let id = Path.GetFileName path

                if
                    (Guid.TryParseExact(id, "N") |> fst)
                    && HostPaths.resolveRealPath path = Ok path
                    && File.Exists(Path.Combine(path, ".git"))
                then
                    let owners =
                        sessions
                        |> List.filter (fun m -> m.cwd = path || m.worktree |> Option.exists (fun t -> t.path = path))

                    let removeIfClean () =
                        task {
                            let! clean = git path [ "status"; "--porcelain"; "--ignored" ] ct

                            if clean = Some "" then
                                // Never force a checkout removal or delete its recovery branch.
                                let! removed = git path [ "worktree"; "remove"; "--"; path ] ct

                                if removed.IsSome then
                                    count <- count + 1
                        }

                    match owners with
                    // A checkout is visible before its new session metadata is published.
                    | [] when Directory.GetLastWriteTimeUtc path < cutoff ->
                        let! branch = git path [ "branch"; "--show-current" ] ct

                        if
                            branch
                            |> Option.exists (fun b ->
                                b.StartsWith("galatea/", StringComparison.Ordinal)
                                && b.EndsWith("-" + id[..7], StringComparison.Ordinal))
                        then
                            do! removeIfClean ()
                    | [ m ] when all ->
                        match m.worktree with
                        | Some tree when tree.path = path ->
                            match UnixFileStatus.tryAcquireLock (Path.Combine(home, "sessions", m.id, "lock")) with
                            | Error _ -> ()
                            | Ok lease ->
                                use _lease = lease
                                let! clean = Agents.isWorktreeClean tree env ct

                                if clean then
                                    do! removeIfClean ()
                        | _ -> ()
                    | _ -> ()

        Console.WriteLine($"Removed {count} stale or clean directories.")
        return 0
    }

let prune home all ct =
    pruneBefore (DateTime.UtcNow.AddHours -1.) home all ct
