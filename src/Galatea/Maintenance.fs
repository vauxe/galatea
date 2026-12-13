module internal Galatea.Maintenance

open System
open System.IO
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Galatea.Cli
open Galatea.Engine
open Galatea.ResultWorkflow

let private uid () = HostFilePath.geteuid ()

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

let setupWith
    (home: string)
    (ask: string -> string -> CancellationToken -> Task<string>)
    (ct: CancellationToken)
    : Task<Result<string, string>> =
    let save (source: ProviderConfig) model mode =
        result {
            let! autonomy = parseAutonomy mode |> ofOption "Unknown autonomy."
            let! defaults = Config.parseConfig "{}"B

            let binding =
                {
                    name = model
                    provider = source.name
                    model = model
                }

            let config =
                { defaults with
                    providers = [ source ]
                    models = [ binding ]
                    defaultModel = Some model
                    autonomy = autonomy
                }

            let bytes = Config.serializeConfig config
            do! check (bytes.Length <= 1048576) "Configuration exceeds 1 MiB."
            let! parsed = Config.parseConfig bytes
            do! check (parsed = config) "Configuration did not round-trip."
            Config.saveConfigAtomic home config

            return
                match source.apiKeyEnv with
                | Some name -> $"Set {name} to start."
                | None when source.kind = ProviderKind.ChatGpt -> "Run galatea auth login to start."
                | None -> "Run galatea to start."
        }

    task {
        let! provider =
            ask "Provider (openai, anthropic, gemini, chatgpt, openai-compat)" "openai" ct

        let configure kind defaultModel defaultKey baseUrl =
            task {
                let! model = ask "Model ID" defaultModel ct

                if String.IsNullOrWhiteSpace model then
                    return Error "Expected a model ID."
                else
                    let! key =
                        if kind = ProviderKind.ChatGpt then
                            Task.FromResult ""
                        else
                            ask "API key environment variable name (leave the secret in your environment)" defaultKey ct

                    let blank = String.IsNullOrWhiteSpace key

                    let valid =
                        if blank then
                            kind = ProviderKind.ChatGpt || kind = ProviderKind.OpenAICompat
                        else
                            String.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_') key

                    if not valid then
                        return Error "Expected an environment variable name."
                    else
                        let! mode = ask "Autonomy (auto, ask, full)" "auto" ct

                        let source =
                            {
                                name = provider
                                kind = kind
                                baseUrl = baseUrl
                                apiKeyEnv = if blank then None else Some key
                                apiKey = None
                                keyFile = None
                                authFile = None
                            }

                        return save source model mode
            }

        match provider with
        | "openai" -> return! configure ProviderKind.OpenAI "gpt-5" "OPENAI_API_KEY" None
        | "anthropic" -> return! configure ProviderKind.Anthropic "claude-sonnet-4-5" "ANTHROPIC_API_KEY" None
        | "gemini" -> return! configure ProviderKind.Gemini "gemini-2.5-pro" "GEMINI_API_KEY" None
        | "chatgpt" -> return! configure ProviderKind.ChatGpt "gpt-5" "" None
        | "openai-compat" ->
            let! url = ask "Base URL" "http://127.0.0.1:11434/v1" ct

            match Uri.TryCreate(url, UriKind.Absolute) with
            | true, NonNull uri when
                (uri.Scheme = "http" || uri.Scheme = "https")
                && uri.Host <> ""
                && uri.UserInfo = ""
                ->
                return! configure ProviderKind.OpenAICompat "llama3.2" "" (Some url)
            | _ -> return Error "Expected an absolute HTTP or HTTPS base URL without embedded credentials."
        | _ -> return Error "Unknown provider."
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
            let ask (label: string) fallback (ct: CancellationToken) =
                task {
                    if Console.IsInputRedirected then
                        return fallback
                    else
                        Console.Error.Write($"{label} [{fallback}] ")
                        let! text = Console.In.ReadLineAsync ct

                        if isNull text then
                            raise (EndOfStreamException "Setup cancelled.")

                        return
                            if String.IsNullOrWhiteSpace text then
                                fallback
                            else
                                (nonNull text).Trim()
                }

            match! setupWith home ask ct with
            | Error why -> return fail why
            | Ok next ->
                Console.WriteLine($"Created {path}")
                Console.WriteLine next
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
