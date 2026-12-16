namespace Galatea.Engine

open System
open System.IO
open Galatea
open Galatea.Engine.JsonPrimitives

[<RequireQualifiedAccess>]
type Autonomy =
    | Full
    | Auto
    | Ask

module Autonomy =
    let restrict parent child =
        match parent, child with
        | Autonomy.Ask, (Autonomy.Ask | Autonomy.Auto | Autonomy.Full)
        | (Autonomy.Auto | Autonomy.Full), Autonomy.Ask -> Autonomy.Ask
        | Autonomy.Auto, (Autonomy.Auto | Autonomy.Full)
        | Autonomy.Full, Autonomy.Auto -> Autonomy.Auto
        | Autonomy.Full, Autonomy.Full -> Autonomy.Full

[<RequireQualifiedAccess>]
type ProviderKind =
    | OpenAI
    | ChatGpt
    | OpenAICompat
    | Anthropic
    | Gemini

type ProviderConfig =
    {
        name: string
        kind: ProviderKind
        baseUrl: string option
        keyFile: string option
        apiKeyEnv: string option
        apiKey: string option
        authFile: string option
    }

[<RequireQualifiedAccess>]
type ReasoningEffort =
    | Off
    | Low
    | Medium
    | High
    | XHigh
    | Max

type ModelConfig =
    {
        name: string
        provider: string
        model: string
        contextWindow: int64 option
        maxOutputTokens: int64 option
        reasoningEffort: ReasoningEffort option
        webSearch: bool
    }

type HookRule =
    {
        matcher: string option
        command: string
        args: string list
    }

[<RequireQualifiedAccess>]
type CredentialSource =
    | Environment of name: string
    | KeyFile of path: string

[<RequireQualifiedAccess>]
type McpHeader =
    | Value of string
    | Secret of CredentialSource

[<RequireQualifiedAccess>]
type McpTransport =
    | Stdio of command: string * args: string list * env: string list
    | Http of url: string * bearer: CredentialSource option * headers: (string * McpHeader) list

type McpServerConfig =
    {
        name: string
        transport: McpTransport
        timeoutMs: int option
        required: bool
        readOnly: bool
    }

    member internal this.ToolPrefix = "mcp__" + this.name + "__"

type AppConfig =
    {
        providers: ProviderConfig list
        models: ModelConfig list
        defaultModel: string option
        reviewModel: string option
        autonomy: Autonomy
        shellPassEnv: string list
        webFetchAllowlist: string list
        preToolUseHooks: HookRule list
        postToolUseHooks: HookRule list
        mcpServers: McpServerConfig list
        maxSteps: int
        compactAtTokens: int64
        budgetTokens: int64 option
        maxConcurrentInfer: int
        reviewConcurrency: int
    }

module internal Storage =
    open System.Runtime.InteropServices
    open Microsoft.Win32.SafeHandles

    let atFdcwd = if OperatingSystem.IsMacOS() then -2 else -100

    // A trailing slash would force directory resolution before a no-follow check.
    let directoryPath path =
        let trimmed = (Path.GetFullPath path).TrimEnd('/')
        if trimmed = "" then "/" else trimmed

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private renameat2(
        int fd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string source,
        int destFd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target,
        uint32 flags
    )

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private renameatx_np(
        int fd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string source,
        int destFd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target,
        uint32 flags
    )

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private linkat(
        int fd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string source,
        int destFd,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target,
        int flags
    )

    let private renameNew fd source target =
        let code =
            if OperatingSystem.IsMacOS() then
                renameatx_np (fd, source, fd, target, 4u) // RENAME_EXCL
            else
                renameat2 (fd, source, fd, target, 1u) // RENAME_NOREPLACE

        if code < 0 then Marshal.GetLastPInvokeError() else 0

    let publishDirectory source target =
        let error = renameNew atFdcwd source target

        if error <> 0 then
            UnixFileStatus.failIo "publish directory" error

    // Only regular files can use a hard link for atomic no-clobber publication.
    let publishNew fd source target =
        let error = renameNew fd source target

        if error <> 0 then
            // EINVAL, ENOTSUP/EOPNOTSUPP, ENOSYS
            let unsupported =
                if OperatingSystem.IsMacOS() then
                    error = 45 || error = 102 || error = 78
                else
                    error = 95 || error = 38

            if error <> 22 && not unsupported then
                UnixFileStatus.failIo "publish file" error

            if linkat (fd, source, fd, target, 0) <> 0 then
                UnixFileStatus.failIo "link file" (Marshal.GetLastPInvokeError())

            UnixFileStatus.unlinkat (fd, source, 0) |> ignore

    let openRegularHandle (path: string) access create =
        if path.Contains '\000' then
            invalidArg "path" "Invalid file path."

        let flags = UnixFileStatus.openFlags ()
        // O_RDWR | O_APPEND keeps the first post-truncation write at the new EOF.
        let append = if OperatingSystem.IsMacOS() then 0x8 else 0x400

        let mode =
            if access = FileAccess.Read then
                flags.readOnly true
            else
                flags.readOnly true ||| 2 ||| append ||| (if create then flags.create else 0)

        let fd = UnixFileStatus.openCreate path mode 0o600

        if fd < 0 then
            match Marshal.GetLastPInvokeError() with
            | 2 -> raise (FileNotFoundException("File not found.", path))
            | error -> UnixFileStatus.failIo "open file" error

        let file = new SafeFileHandle(nativeint fd, true)

        try
            if UnixFileStatus.handleType file <> 0x8000 then
                raise (IOException "Expected a regular file.")

            file
        with _ ->
            file.Dispose()
            reraise ()

    let openRegular path access create =
        let file = openRegularHandle path access create

        try
            new FileStream(file, access)
        with _ ->
            file.Dispose()
            reraise ()

    let protect action =
        try
            Ok(action ())
        with
        | :? IOException
        | :? InvalidDataException
        | :? ArgumentException
        | :? UnauthorizedAccessException as ex -> Error ex.Message

    let safeName (name: string) =
        if
            String.IsNullOrWhiteSpace name
            || name = "."
            || name = ".."
            || name.IndexOfAny([| '/'; '\\'; '\000' |]) >= 0
        then
            raise (InvalidDataException "Expected a single file name.")

        name

module Config =
    let galateaHome () : string =
        let path =
            match Environment.GetEnvironmentVariable "GALATEA_HOME" with
            | null
            | "" -> Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".galatea")
            | value -> value

        HostPaths.resolveRealPath path |> Result.defaultWith (IOException >> raise)

    let ensurePrivateDir (path: string) : unit =
        let path = Storage.directoryPath path
        let mode = enum<UnixFileMode> 0o700
        Directory.CreateDirectory(path, mode) |> ignore

        match UnixFileStatus.pathStatus path with
        | Some status when int status.mode &&& 0xf000 = 0x4000 ->
            if int status.mode &&& 0o7777 <> 0o700 then
                File.SetUnixFileMode(path, mode)
        | _ -> raise (IOException $"Expected a private directory at '{path}'.")

    let private launchKeys =
        """PATH HOME USER LOGNAME SHELL TERM COLORTERM NO_COLOR FORCE_COLOR LANG TZ TMPDIR VIRTUAL_ENV
           LC_ALL LC_CTYPE LC_NUMERIC LC_TIME LC_COLLATE LC_MONETARY LC_MESSAGES LC_PAPER LC_NAME
           LC_ADDRESS LC_TELEPHONE LC_MEASUREMENT LC_IDENTIFICATION
           DOTNET_ROOT DOTNET_CLI_HOME DOTNET_CLI_TELEMETRY_OPTOUT CARGO_HOME RUSTUP_HOME GOPATH GOROOT
           PYENV_ROOT NVM_DIR XDG_CACHE_HOME XDG_CONFIG_HOME XDG_DATA_HOME XDG_STATE_HOME XDG_RUNTIME_DIR"""
            .Split([| ' '; '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
        |> Set.ofArray

    let filterLaunchEnv (env: Map<string, string>) : Map<string, string> =
        env |> Map.filter (fun name _ -> launchKeys.Contains name)

    let currentLaunchEnv () : Map<string, string> =
        Environment.GetEnvironmentVariables()
        |> Seq.cast<Collections.DictionaryEntry>
        |> Seq.map (fun e -> unbox<string> e.Key, unbox<string> e.Value)
        |> Map.ofSeq
        |> filterLaunchEnv

    let autonomyName =
        function
        | Autonomy.Auto -> "auto"
        | Autonomy.Full -> "full"
        | Autonomy.Ask -> "ask"

    let parseAutonomy =
        function
        | "auto" -> Autonomy.Auto
        | "full" -> Autonomy.Full
        | "ask" -> Autonomy.Ask
        | _ -> invalid "Unknown autonomy."

    let internal kindName =
        function
        | ProviderKind.OpenAI -> "openai"
        | ProviderKind.ChatGpt -> "chatgpt"
        | ProviderKind.OpenAICompat -> "openai-compat"
        | ProviderKind.Anthropic -> "anthropic"
        | ProviderKind.Gemini -> "gemini"

    let private parseProvider item =
        let kind = getString "kind" item

        let kinds =
            [
                ProviderKind.OpenAI
                ProviderKind.ChatGpt
                ProviderKind.OpenAICompat
                ProviderKind.Anthropic
                ProviderKind.Gemini
            ]

        {
            name = getString "name" item
            kind =
                kinds
                |> List.tryFind (fun k -> kindName k = kind)
                |> Option.defaultWith (fun () -> invalid "Unknown provider.")
            baseUrl = tryGetString "baseUrl" item
            keyFile = tryGetString "key_file" item
            apiKeyEnv = tryGetString "apiKeyEnv" item
            apiKey = tryGetString "apiKey" item
            authFile = tryGetString "auth_file" item
        }

    let private positive name n =
        if n <= 0L then
            invalid $"'{name}' must be positive."

        n

    let internal effortName =
        function
        | ReasoningEffort.Off -> "off"
        | ReasoningEffort.Low -> "low"
        | ReasoningEffort.Medium -> "medium"
        | ReasoningEffort.High -> "high"
        | ReasoningEffort.XHigh -> "xhigh"
        | ReasoningEffort.Max -> "max"

    let parseModel item =
        let effort name =
            [
                ReasoningEffort.Off
                ReasoningEffort.Low
                ReasoningEffort.Medium
                ReasoningEffort.High
                ReasoningEffort.XHigh
                ReasoningEffort.Max
            ]
            |> List.tryFind (fun e -> effortName e = name)
            |> Option.defaultWith (fun () -> invalid "Unknown reasoningEffort.")

        let limit name =
            tryGetInt64 name item |> Option.map (positive name)

        {
            name = getString "name" item
            provider = getString "provider" item
            model = getString "model" item
            contextWindow = limit "contextWindow"
            maxOutputTokens = limit "maxOutputTokens"
            webSearch = tryGetBool "webSearch" item |> Option.defaultValue false
            reasoningEffort = tryGetString "reasoningEffort" item |> Option.map effort
        }

    let writeModel w (m: ModelConfig) =
        str w "name" m.name
        str w "provider" m.provider
        str w "model" m.model
        Option.iter (number w "contextWindow") m.contextWindow
        Option.iter (number w "maxOutputTokens") m.maxOutputTokens
        flag w "webSearch" m.webSearch
        optStr w "reasoningEffort" (Option.map effortName m.reasoningEffort)

    let internal compactThreshold config model =
        match config.models |> List.tryFind (fun m -> m.name = model) with
        | Some {
                   contextWindow = Some window
                   maxOutputTokens = output
               } ->
            let reserve = defaultArg output (min 16384L (window / 5L))
            max 1L (window - window / 10L - reserve)
        | Some _
        | None -> config.compactAtTokens

    let private parseHook item =
        {
            matcher = tryGetString "matcher" item
            command = getString "command" item
            args = listOrEmpty "args" asString item
        }

    let internal validMcpName (name: string) =
        not (String.IsNullOrEmpty name)
        && String.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_' || c = '-') name

    let private blockedStdioVariables =
        """BASH_ENV ENV IFS PROMPT_COMMAND SHELLOPTS BASHOPTS CDPATH ZDOTDIR GCONV_PATH GLIBC_TUNABLES
           PYTHONPATH PYTHONHOME PYTHONSTARTUP NODE_OPTIONS NODE_PATH RUBYOPT PERL5OPT PERL5LIB
           JAVA_TOOL_OPTIONS _JAVA_OPTIONS DOTNET_STARTUP_HOOKS"""
            .Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Set.ofArray

    let internal validStdioVariable (name: string) =
        let key = name.ToUpperInvariant()

        name.Length > 0
        && not (Char.IsAsciiDigit name[0])
        && String.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_') name
        && not (
            key.StartsWith("LD_", StringComparison.Ordinal)
            || key.StartsWith("DYLD_", StringComparison.Ordinal)
            || blockedStdioVariables.Contains key
        )

    let private reservedHeaders =
        """host authorization cookie connection transfer-encoding proxy-authorization upgrade te trailer
           content-type content-length content-encoding accept mcp-session-id mcp-protocol-version"""
            .Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

    let internal validHeaderValue (value: string) =
        value.Length > 0
        && value.Length <= 16384
        && String.forall (fun c -> c >= ' ' && c <= '~') value

    let private validTransport =
        function
        | McpTransport.Stdio(_, _, env) -> List.forall validStdioVariable env
        | McpTransport.Http(_, _, headers) ->
            let names = Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)

            headers.Length <= 32
            && headers
               |> List.forall (fun (key, source) ->
                   names.Add key
                   && key.Length > 0
                   && key.Length <= 128
                   && String.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_') key
                   && not (Array.contains (key.ToLowerInvariant()) reservedHeaders)
                   && match source with
                      | McpHeader.Value value -> validHeaderValue value
                      | McpHeader.Secret _ -> true)

    let internal validMcpServers (servers: McpServerConfig list) =
        let names = Collections.Generic.HashSet<string>(StringComparer.Ordinal)

        servers
        |> List.forall (fun s ->
            validMcpName s.name
            && not (s.name.Contains "__" || s.name.EndsWith("_", StringComparison.Ordinal))
            && names.Add s.name
            && Option.forall (fun timeout -> timeout > 0) s.timeoutMs
            && validTransport s.transport)

    let internal mcpServerForTool (servers: McpServerConfig list) (qualified: string) =
        if
            qualified.Length > 64
            || not (qualified.StartsWith("mcp__", StringComparison.Ordinal))
        then
            None
        else
            match qualified.IndexOf("__", 5, StringComparison.Ordinal) with
            | i when i > 5 && validMcpName qualified[i + 2 ..] ->
                let name = qualified[5 .. i - 1]
                servers |> List.tryFind (fun s -> s.name = name)
            | _ -> None

    let private parseServer item =
        let transport =
            match getString "transport" item with
            | "stdio" ->
                McpTransport.Stdio(
                    getString "command" item,
                    listOrEmpty "args" asString item,
                    listOrEmpty "env" asString item
                )
            | "http" ->
                if (tryGetProperty "env" item).IsSome then
                    invalid "MCP env is stdio only."

                let secret field =
                    match tryGetString "env" field, tryGetString "key_file" field, tryGetString "value" field with
                    | Some name, None, None -> CredentialSource.Environment name
                    | None, Some path, None -> CredentialSource.KeyFile path
                    | _ -> invalid "Expected exactly one MCP credential env or key_file."

                let header h =
                    let source =
                        match tryGetString "value" h with
                        | Some value when (tryGetProperty "env" h).IsNone && (tryGetProperty "key_file" h).IsNone ->
                            McpHeader.Value value
                        | _ -> McpHeader.Secret(secret h)

                    getString "name" h, source

                McpTransport.Http(
                    getString "url" item,
                    tryGetProperty "bearer" item |> Option.map secret,
                    listOrEmpty "headers" header item
                )
            | _ -> invalid "Unknown MCP transport."

        {
            name = getString "name" item
            transport = transport
            timeoutMs = tryGetProperty "timeout_ms" item |> Option.map _.GetInt32()
            required = defaultArg (tryGetBool "required" item) false
            readOnly = tryGetBool "read_only" item |> Option.defaultValue false
        }

    let parseConfig (bytes: byte[]) : Result<AppConfig, string> =
        parseObject (ReadOnlyMemory bytes) (fun root ->
            let limit name fallback =
                let n = tryGetInt64 name root |> Option.defaultValue fallback |> positive name

                if n > int64 Int32.MaxValue then
                    invalid $"'{name}' is too large."

                int n

            let servers = listOrEmpty "mcpServers" parseServer root

            if not (validMcpServers servers) then
                invalid "Invalid MCP server name, timeout, environment or headers."

            {
                providers = listOrEmpty "providers" parseProvider root
                models = listOrEmpty "models" parseModel root
                defaultModel = tryGetString "defaultModel" root
                reviewModel = tryGetString "reviewModel" root
                autonomy =
                    tryGetString "autonomy" root
                    |> Option.map parseAutonomy
                    |> Option.defaultValue Autonomy.Auto
                shellPassEnv = listOrEmpty "shellPassEnv" asString root
                webFetchAllowlist = listOrEmpty "webFetchAllowlist" asString root
                preToolUseHooks = listOrEmpty "pre_tool_use" parseHook root
                postToolUseHooks = listOrEmpty "post_tool_use" parseHook root
                mcpServers = servers
                maxSteps = limit "maxSteps" 100L
                compactAtTokens =
                    tryGetInt64 "compactAtTokens" root
                    |> Option.defaultValue 100000L
                    |> positive "compactAtTokens"
                budgetTokens = tryGetInt64 "budgetTokens" root |> Option.map (positive "budgetTokens")
                maxConcurrentInfer = limit "maxConcurrentInfer" 64L
                reviewConcurrency = limit "reviewConcurrency" 16L
            })

    let serializeConfig (config: AppConfig) : byte[] =
        let writeHook w (hook: HookRule) =
            optStr w "matcher" hook.matcher
            str w "command" hook.command
            strings w "args" hook.args

        writeBytes (fun w ->
            objects w "providers" config.providers (fun w p ->
                str w "name" p.name
                str w "kind" (kindName p.kind)
                optStr w "baseUrl" p.baseUrl
                optStr w "key_file" p.keyFile
                optStr w "apiKeyEnv" p.apiKeyEnv
                optStr w "apiKey" p.apiKey
                optStr w "auth_file" p.authFile)

            objects w "models" config.models writeModel

            optStr w "defaultModel" config.defaultModel
            optStr w "reviewModel" config.reviewModel
            str w "autonomy" (autonomyName config.autonomy)
            strings w "shellPassEnv" config.shellPassEnv
            strings w "webFetchAllowlist" config.webFetchAllowlist
            objects w "pre_tool_use" config.preToolUseHooks writeHook
            objects w "post_tool_use" config.postToolUseHooks writeHook

            objects w "mcpServers" config.mcpServers (fun w server ->
                str w "name" server.name
                flag w "read_only" server.readOnly

                flag w "required" server.required
                server.timeoutMs |> Option.iter (int64 >> number w "timeout_ms")

                match server.transport with
                | McpTransport.Http(url, bearer, headers) ->
                    let writeSource w source =
                        match source with
                        | CredentialSource.Environment name -> str w "env" name
                        | CredentialSource.KeyFile path -> str w "key_file" path

                    str w "transport" "http"
                    str w "url" url

                    bearer
                    |> Option.iter (fun source -> fields w "bearer" (fun w -> writeSource w source))

                    objects w "headers" headers (fun w (name, source) ->
                        str w "name" name

                        match source with
                        | McpHeader.Value value -> str w "value" value
                        | McpHeader.Secret secret -> writeSource w secret)
                | McpTransport.Stdio(command, args, env) ->
                    strings w "env" env
                    str w "transport" "stdio"
                    str w "command" command
                    strings w "args" args)

            number w "maxSteps" (int64 config.maxSteps)
            number w "compactAtTokens" config.compactAtTokens
            Option.iter (number w "budgetTokens") config.budgetTokens
            number w "maxConcurrentInfer" (int64 config.maxConcurrentInfer)
            number w "reviewConcurrency" (int64 config.reviewConcurrency))

    let loadConfig (home: string) : Result<AppConfig, string> =
        Storage.protect (fun () ->
            UnixFileStatus.readOwned (Path.Combine(home, "config.json")) 1048576 false
            |> Option.defaultValue "{}"B)
        |> Result.bind parseConfig

    let saveConfigAtomic (home: string) (config: AppConfig) : unit =
        let bytes = serializeConfig config

        if bytes.Length > 1048576 then
            invalidArg "config" "Configuration exceeds 1 MiB."

        ensurePrivateDir home
        UnixFileStatus.atomicWrite (Path.Combine(home, "config.json")) false (fun stream -> stream.Write bytes)
