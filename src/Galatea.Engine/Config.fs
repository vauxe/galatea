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

type ModelConfig =
    {
        name: string
        provider: string
        model: string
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
type McpTransport =
    | Stdio of command: string * args: string list
    | Http of url: string
    | AuthenticatedHttp of url: string * bearer: CredentialSource option * headers: (string * CredentialSource) list

type McpServerConfig =
    {
        name: string
        transport: McpTransport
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
        safeCommands: string list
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

    let createPrivateFile (path: string) =
        let options =
            FileStreamOptions(
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = enum<UnixFileMode> 0o600
            )

        new FileStream(path, options)

    let deleteTemp path =
        try
            File.Delete path
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

    let atomicWrite (path: string) write =
        let temp =
            Path.Combine(Path.GetDirectoryName path |> nonNull, Path.GetRandomFileName())

        use stream = createPrivateFile temp

        try
            write stream
            stream.Flush()
            File.Move(temp, path, true)
        with _ ->
            deleteTemp temp
            reraise ()

    let openRegular (path: string) access =
        if path.Contains '\000' then
            invalidArg "path" "Invalid file path."

        let flags = UnixFileStatus.openFlags ()
        // O_RDWR | O_APPEND keeps the first post-truncation write at the new EOF.
        let append = if OperatingSystem.IsMacOS() then 0x8 else 0x400

        let mode =
            if access = FileAccess.Read then
                flags.readOnly true
            else
                flags.readOnly true ||| flags.create ||| 2 ||| append

        let fd = UnixFileStatus.openCreate path mode 0o600

        if fd < 0 then
            match Marshal.GetLastPInvokeError() with
            | 2 -> raise (FileNotFoundException("File not found.", path))
            | error -> UnixFileStatus.failIo "open file" error

        let file = new SafeFileHandle(nativeint fd, true)

        try
            if UnixFileStatus.handleType file <> 0x8000 then
                raise (IOException "Expected a regular file.")

            new FileStream(file, access)
        with _ ->
            file.Dispose()
            reraise ()

    let readBounded (stream: FileStream) maxBytes =
        let length = stream.Length

        if length > int64 maxBytes then
            raise (InvalidDataException $"File exceeds {maxBytes} bytes.")

        let bytes = Array.zeroCreate<byte>(int length)
        stream.ReadExactly bytes
        bytes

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

    let internal autonomyName =
        function
        | Autonomy.Auto -> "auto"
        | Autonomy.Full -> "full"
        | Autonomy.Ask -> "ask"

    let internal parseAutonomy =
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
            keyFile = tryGetString "key_file" item |> Option.orElse (tryGetString "keyFile" item)
            apiKeyEnv = tryGetString "apiKeyEnv" item
            apiKey = tryGetString "apiKey" item
            authFile = tryGetString "auth_file" item
        }

    let private parseModel item =
        {
            name = getString "name" item
            provider = getString "provider" item
            model = getString "model" item
        }

    let private parseHook item =
        {
            matcher = tryGetString "matcher" item
            command = getString "command" item
            args = listOrEmpty "args" asString item
        }

    let internal validMcpName (name: string) =
        not (String.IsNullOrEmpty name)
        && String.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_' || c = '-') name

    let internal validMcpServers (servers: McpServerConfig list) =
        let names = Collections.Generic.HashSet<string>(StringComparer.Ordinal)

        servers
        |> List.forall (fun s ->
            validMcpName s.name
            && not (s.name.Contains "__" || s.name.EndsWith("_", StringComparison.Ordinal))
            && names.Add s.name)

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
            | "stdio" -> McpTransport.Stdio(getString "command" item, listOrEmpty "args" asString item)
            | "http" ->
                let source field =
                    match tryGetString "env" field, tryGetString "key_file" field with
                    | Some name, None -> CredentialSource.Environment name
                    | None, Some path -> CredentialSource.KeyFile path
                    | _ -> invalid "Expected exactly one MCP credential env or key_file."

                let url = getString "url" item
                let bearer = tryGetProperty "bearer" item |> Option.map source
                let headers = listOrEmpty "headers" (fun h -> getString "name" h, source h) item

                match bearer, headers with
                | None, [] -> McpTransport.Http url
                | _ -> McpTransport.AuthenticatedHttp(url, bearer, headers)
            | _ -> invalid "Unknown MCP transport."

        {
            name = getString "name" item
            transport = transport
            readOnly = tryGetBool "read_only" item |> Option.defaultValue false
        }

    let parseConfig (bytes: byte[]) : Result<AppConfig, string> =
        parseObject (ReadOnlyMemory bytes) (fun root ->
            let positive name n =
                if n <= 0L then
                    invalid $"'{name}' must be positive."

                n

            let limit name fallback =
                let n = tryGetInt64 name root |> Option.defaultValue fallback |> positive name

                if n > int64 Int32.MaxValue then
                    invalid $"'{name}' is too large."

                int n

            let servers = listOrEmpty "mcpServers" parseServer root

            if not (validMcpServers servers) then
                invalid "Invalid or duplicate MCP server name."

            {
                providers = listOrEmpty "providers" parseProvider root
                models = listOrEmpty "models" parseModel root
                defaultModel = tryGetString "defaultModel" root
                reviewModel = tryGetString "reviewModel" root
                autonomy =
                    tryGetString "autonomy" root
                    |> Option.map parseAutonomy
                    |> Option.defaultValue Autonomy.Auto
                safeCommands = listOrEmpty "safeCommands" asString root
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

            objects w "models" config.models (fun w m ->
                str w "name" m.name
                str w "provider" m.provider
                str w "model" m.model)

            optStr w "defaultModel" config.defaultModel
            optStr w "reviewModel" config.reviewModel
            str w "autonomy" (autonomyName config.autonomy)
            strings w "safeCommands" config.safeCommands
            strings w "webFetchAllowlist" config.webFetchAllowlist
            objects w "pre_tool_use" config.preToolUseHooks writeHook
            objects w "post_tool_use" config.postToolUseHooks writeHook

            objects w "mcpServers" config.mcpServers (fun w server ->
                str w "name" server.name
                flag w "read_only" server.readOnly

                match server.transport with
                | McpTransport.AuthenticatedHttp(url, bearer, headers) ->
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
                        writeSource w source)
                | McpTransport.Http url ->
                    str w "transport" "http"
                    str w "url" url
                | McpTransport.Stdio(command, args) ->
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
            try
                use stream = Storage.openRegular (Path.Combine(home, "config.json")) FileAccess.Read
                Storage.readBounded stream 1048576
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> "{}"B)
        |> Result.bind parseConfig

    let saveConfigAtomic (home: string) (config: AppConfig) : unit =
        let bytes = serializeConfig config

        if bytes.Length > 1048576 then
            invalidArg "config" "Configuration exceeds 1 MiB."

        ensurePrivateDir home
        Storage.atomicWrite (Path.Combine(home, "config.json")) (fun stream -> stream.Write bytes)
