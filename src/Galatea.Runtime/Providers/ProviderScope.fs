namespace Galatea.App.Providers

open Galatea.App.Common
open System
open System.Runtime.ExceptionServices
open System.Buffers.Binary
open System.Collections.Generic
open System.ComponentModel
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Agent

module internal Credentials =
    let apiKeyError message : ProviderError =
        {
            kind = ProviderErrorKind.Authentication
            message = message
            started = false
            retryOverride = None
            retryAfter = None
        }

    let missingKey (name: string) =
        apiKeyError
            $"Credential environment variable is not set: %s{name}. Set it in the environment that starts the backend, then restart the backend. Galatea does not load .env files automatically."

    let missingRegistration (path: string) : ProviderError =
        {
            kind = ProviderErrorKind.Authentication
            message =
                $"ChatGPT registration is unavailable: %s{path}. Run galatea auth login with this absolute file path, then restart Galatea."
            started = false
            retryOverride = None
            retryAfter = None
        }

module internal ImageFiles =
    /// One snapshot per file; repeated occurrences still consume their full wire share.
    let load maximum imageInput (files: SessionId -> FileRef -> Stream) (request: ModelRequest) =
        let rec read remaining images references =
            match references with
            | [] -> Ok images
            | ((session, file) as key, copies) :: rest ->
                let loaded =
                    try
                        use input = files session file
                        let length = input.Length

                        if length > remaining / int64 copies then
                            Error(
                                Fault.create
                                    ProviderErrorKind.ContextLimit
                                    $"Request images exceed the {maximum}-byte limit."
                            )
                        else
                            let bytes = Array.zeroCreate<byte>(int length)
                            input.ReadExactly bytes

                            if input.ReadByte() <> -1 then
                                raise (IOException "Image file changed while reading.")

                            Ok(Ok bytes, length * int64 copies)
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException as error -> Ok(Error error.Message, 0L)

                match loaded with
                | Error failure -> Error failure
                | Ok(value, used) -> read (remaining - used) (Map.add key value images) rest

        match imageInput with
        | ImageInput.TextOnly -> Ok Map.empty
        | ImageInput.Supported _ -> read maximum Map.empty (Blocks.references request)

/// Shares each account binding across Sessions that use the same registration file.
type internal RegistrationSources(createSource: string -> Result<ChatGptAuth.Source option, ProviderError>) =
    let gate = Lock()

    let sources =
        Dictionary<string, Lazy<Result<ChatGptAuth.Source, ProviderError>>>(StringComparer.Ordinal)

    let paths = Dictionary<string, string>(StringComparer.Ordinal)

    member _.Get(path: string) =
        ChatGptCredentials.canonicalPath path
        |> Result.mapError ProviderErrors.localError
        |> Result.bind (fun canonical ->
            let source =
                Galatea.Sync.withLock gate (fun () ->
                    match paths.TryGetValue path with
                    | true, original when original <> canonical ->
                        Error(
                            ProviderErrors.localError
                                "The ChatGPT registration path changed. Run /stop-host and reconnect."
                        )
                    | _ ->
                        paths[path] <- canonical

                        match sources.TryGetValue canonical with
                        | true, value -> Ok value
                        | false, _ ->
                            let value =
                                lazy
                                    (match createSource canonical with
                                     | Error error -> Error { error with started = false }
                                     | Ok None -> Error(Credentials.missingRegistration canonical)
                                     | Ok(Some source) -> Ok source)

                            sources.Add(canonical, value)
                            Ok value)

            source
            |> Result.bind (fun value ->
                match value.Value with
                | Ok source -> Ok(canonical, source)
                | Error error ->
                    Galatea.Sync.withLock gate (fun () ->
                        match sources.TryGetValue canonical with
                        | true, current when Object.ReferenceEquals(current, value) ->
                            sources.Remove canonical |> ignore
                        | _ -> ())

                    Error error))

module ProviderScope =
    let private keyLength = 32
    let private keyMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

    [<DllImport("libc", SetLastError = true)>]
    extern int private link(string source, string target)

    let private loadMaterial publish sync directory =
        let path = Path.Combine(directory, "provider-scope.key")

        let attributes () =
            try
                Some(File.GetAttributes path)
            with :? FileNotFoundException ->
                None

        let read attributes =
            if
                (attributes &&& (FileAttributes.Directory ||| FileAttributes.ReparsePoint))
                <> enum 0
            then
                Error "Provider scope key must be a regular file without symbolic links."
            else
                use input = BoundedIO.openDirectFile path
                let mode = File.GetUnixFileMode input.SafeFileHandle

                if not (HostFilePath.isOwnedRegularFile input) then
                    Error "Provider scope key must be a regular file owned by the current user."
                elif (mode &&& ~~~keyMode) <> enum 0 || not (mode.HasFlag UnixFileMode.UserRead) then
                    Error "Provider scope key must be private (chmod 600)."
                elif input.Length <> int64 keyLength then
                    Error "Provider scope key must contain exactly 32 bytes."
                else
                    let key = Array.zeroCreate<byte> keyLength
                    input.ReadExactly key

                    if input.ReadByte() = -1 then
                        Ok key
                    else
                        Error "Provider scope key must contain exactly 32 bytes."

        try
            SafeFs.ensurePrivateDirectory sync directory

            if
                (File.GetUnixFileMode directory
                 &&& (UnixFileMode.GroupWrite ||| UnixFileMode.OtherWrite))
                <> enum 0
            then
                Error "Store the provider scope key in a directory writable only by its owner."
            else
                match attributes () with
                | Some found -> read found
                | None ->
                    let key = RandomNumberGenerator.GetBytes keyLength
                    let temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp"

                    try
                        do
                            use output =
                                new FileStream(
                                    temporary,
                                    FileStreamOptions(
                                        Mode = FileMode.CreateNew,
                                        Access = FileAccess.Write,
                                        Share = FileShare.None,
                                        UnixCreateMode = Nullable keyMode
                                    )
                                )

                            File.SetUnixFileMode(output.SafeFileHandle, keyMode)
                            output.Write key
                            output.Flush true

                        // Publish without replacing a key another process installed first.
                        if publish (temporary, path) = 0 then
                            sync directory
                            Ok key
                        else
                            let error = Marshal.GetLastPInvokeError()

                            match attributes () with
                            | Some found -> read found
                            | None ->
                                raise (IOException("Could not publish the provider scope key.", Win32Exception error))
                    finally
                        File.Delete temporary
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? NotSupportedException as error -> Error("Could not load the provider scope key: " + error.Message)

    let internal loadKeyUsing publish sync directory =
        HostFilePath.resolveRealPath directory
        |> Result.bind (fun path ->
            loadMaterial publish sync path
            |> Result.map (fun material -> HMACSHA256.HashData(material, Encoding.UTF8.GetBytes path)))

    let internal loadKeyWithSync sync = loadKeyUsing link sync

    let internal loadKey directory =
        loadKeyWithSync SafeFs.syncDirectory directory

    let private hashScope (fields: string list) =
        use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
        let length = Array.zeroCreate<byte> 4

        for field in fields do
            let bytes = Encoding.UTF8.GetBytes field
            BinaryPrimitives.WriteInt32LittleEndian(length.AsSpan(), bytes.Length)
            hash.AppendData length
            hash.AppendData bytes

        Convert.ToHexStringLower(hash.GetHashAndReset())

    let internal createAdapter
        (lookupModel: DiscoveryIdentity -> string -> DiscoveredModel option)
        (keyMaterial: unit -> byte array option)
        suppressThinking
        transport
        (configuration: ProviderConfiguration)
        (files: SessionId -> FileRef -> Stream)
        (sources: RegistrationSources)
        =
        let apiKey scope reference (key: string) =
            let identity =
                keyMaterial ()
                |> Option.map (fun material ->
                    let digest = HMACSHA256.HashData(material, Encoding.UTF8.GetBytes key)
                    [ scope; reference; Convert.ToHexStringLower digest ])

            ProviderKinds.apiKeyHeaders configuration.kind configuration.baseUrl key,
            identity,
            DiscoveryIdentity.ofApiKey key

        let authorize (cancellation: CancellationToken) =
            match configuration.definition with
            | ProviderDefinition.ChatGpt(_, path) ->
                match sources.Get path with
                | Error error -> Task.FromResult(Error error)
                | Ok(path, source) ->
                    task {
                        let! headers = source.authorize cancellation

                        return
                            headers
                            |> Result.map (fun headers ->
                                headers,
                                Some
                                    [
                                        "chatgpt-registration"
                                        path
                                        ChatGptOAuth.issuer
                                        source.clientId
                                        source.subject
                                    ],
                                DiscoveryIdentity.ChatGpt(source.clientId, source.subject))
                            |> Result.mapError (fun error -> { error with started = false })
                    }
            | ProviderDefinition.ApiKey(_, _, CredentialSource.Environment name) ->
                match Environment.GetEnvironmentVariable name with
                | NonNull key when not (String.IsNullOrWhiteSpace key) ->
                    Task.FromResult(Ok(apiKey "api-key-env" name key))
                | _ -> Task.FromResult(Error(Credentials.missingKey name))
            | ProviderDefinition.ApiKey(_, _, CredentialSource.File path) ->
                ApiKeyStore.read path
                |> Result.map (apiKey "api-key-file" path)
                |> Result.mapError Credentials.apiKeyError
                |> Task.FromResult

        let dialect = ProviderKinds.dialect configuration.kind

        let run
            prepare
            initial
            step
            isTerminal
            finish
            settings
            (request: ModelRequest)
            (onDelta: bool -> string -> unit)
            (cancellation: CancellationToken)
            =
            task {
                let mutable state = initial
                let mutable generated = false

                let onEvent model event =
                    let decoded = step model state event
                    generated <- generated || Failures.generated event

                    match decoded with
                    | Ok(next, deltas: Delta list) ->
                        state <- next

                        for delta in deltas do
                            if delta.text <> "" then
                                generated <- true
                                onDelta delta.reasoning delta.text

                        if isTerminal next then Next.Stop else Next.Continue
                    | Error failure -> Next.Fail failure

                try
                    cancellation.ThrowIfCancellationRequested()

                    let slug = RequestModel.effectiveModel configuration settings

                    let invalid message =
                        Fault.create ProviderErrorKind.InvalidRequest message
                        |> Fault.toProviderError false

                    let! prepared =
                        match
                            ModelRegistry.bindRequest
                                configuration.kind
                                configuration.baseUrl
                                slug
                                settings.effort
                                (not request.tools.IsEmpty)
                        with
                        | Error message -> Task.FromResult(Error(invalid message))
                        | Ok resolve ->
                            task {
                                let! authorization = authorize cancellation

                                return
                                    authorization
                                    |> Result.bind (fun (headers, identity, owner) ->
                                        let live = lookupModel owner slug

                                        resolve
                                            (live |> Option.bind (fun item -> item.available.reasoning_levels))
                                            (live |> Option.bind _.supportsImages)
                                        |> Result.map (fun inputs -> inputs, headers, identity)
                                        |> Result.mapError invalid)
                            }

                    match prepared with
                    | Error error -> return Error error
                    | Ok(inputs, headers, identity) ->
                        let url = RequestModel.endpoint configuration (ProviderDialect.path dialect)

                        let scope =
                            match identity with
                            | None -> ""
                            | Some fields ->
                                hashScope (
                                    [
                                        "galatea-native-v1"
                                        configuration.kind.key
                                        ProviderDialect.key dialect
                                        slug
                                        configuration.provider
                                        url
                                    ]
                                    @ fields
                                )

                        let model =
                            { RequestModel.resolve inputs configuration slug scope with
                                suppressThinking = suppressThinking
                            }

                        let preparedRequest =
                            ImageFiles.load ContentMedia.maximumAttachmentBytes model.imageInput files request
                            |> Result.bind (fun images -> prepare model images request)

                        match preparedRequest with
                        | Error failure -> return Error(Fault.toProviderError false failure)
                        | Ok(model, extraHeaders, body) ->
                            let! transported =
                                transport model url (headers @ extraHeaders) body (onEvent model) cancellation

                            return
                                transported
                                |> Result.bind (fun ending -> finish model ending state)
                                |> Result.mapError (Fault.toProviderError generated)
                with
                | :? OperationCanceledException as failure when cancellation.IsCancellationRequested ->
                    ExceptionDispatchInfo.Throw failure
                    return raise failure
                | TransportFailure.Recognized failure -> return Error(Fault.toProviderError generated failure)
            }

        let prepare render model images request =
            Ok(model, [], render model images request)

        let stream =
            match dialect with
            | ProviderDialect.Responses ->
                run
                    (prepare ResponsesDialect.render)
                    ResponsesDialect.initial
                    ResponsesDialect.step
                    ResponsesDialect.isTerminal
                    (fun _ _ -> ResponsesDialect.finish)
            | ProviderDialect.Messages ->
                run
                    MessagesDialect.prepare
                    MessagesDialect.initial
                    MessagesDialect.step
                    MessagesDialect.isTerminal
                    (fun model _ -> MessagesDialect.finish model)
            | ProviderDialect.Chat ->
                run
                    (prepare ChatDialect.render)
                    ChatDialect.initial
                    ChatDialect.step
                    ChatDialect.isTerminal
                    ChatDialect.finish

        fun settings -> { stream = stream settings }
