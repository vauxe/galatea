namespace Galatea.App.Providers

open Galatea.App.Common
open System
open System.Buffers.Binary
open System.Collections.Generic
open System.ComponentModel
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent

/// One request's stream decoder, by dialect.
[<RequireQualifiedAccess>]
type internal Decoder =
    | Responses of ResponsesDialect.State
    | Messages of MessagesDialect.State
    | Chat of ChatDialect.State

/// A request's decoding progress: the decoder and whether generation produced output.
type internal StreamState = { decoder: Decoder; generated: bool }

module internal Exchange =
    let initial dialect =
        {
            decoder =
                match dialect with
                | ProviderDialect.Responses -> Decoder.Responses ResponsesDialect.initial
                | ProviderDialect.Messages -> Decoder.Messages MessagesDialect.initial
                | ProviderDialect.Chat -> Decoder.Chat ChatDialect.initial
            generated = false
        }

    let isTerminal =
        function
        | Decoder.Responses state -> ResponsesDialect.isTerminal state
        | Decoder.Messages state -> MessagesDialect.isTerminal state
        | Decoder.Chat state -> ChatDialect.isTerminal state

    /// Applies one event. A failed event still records whether it showed generated output.
    let step (model: RequestModel) (state: StreamState) (event: JsonElement) =
        let stepped =
            match state.decoder with
            | Decoder.Responses value ->
                ResponsesDialect.step model value event
                |> Result.map (fun (next, deltas) -> Decoder.Responses next, deltas)
            | Decoder.Messages value ->
                MessagesDialect.step model value event
                |> Result.map (fun (next, deltas) -> Decoder.Messages next, deltas)
            | Decoder.Chat value ->
                ChatDialect.step model value event
                |> Result.map (fun (next, deltas) -> Decoder.Chat next, deltas)

        let generated = state.generated || Failures.generated event

        match stepped with
        | Ok(decoder, deltas) ->
            let deltas = deltas |> List.filter (fun delta -> delta.text <> "")

            Ok(
                {
                    decoder = decoder
                    generated = generated || not deltas.IsEmpty
                },
                deltas
            )
        | Error failure -> Error({ state with generated = generated }, failure)

    let finish (model: RequestModel) =
        function
        | Decoder.Responses state -> ResponsesDialect.finish state
        | Decoder.Messages state -> MessagesDialect.finish model state
        | Decoder.Chat state -> ChatDialect.finish model state

module internal Credentials =
    let apiKeyHeaders (configuration: ProviderConfiguration) (key: string) =
        let bearer = "Authorization", "Bearer " + key

        if configuration.kind = ProviderKind.Anthropic then
            let auth =
                if configuration.isDefaultEndpoint then
                    bearer
                else
                    "x-api-key", key

            [ auth; "anthropic-version", "2026-10-21" ]
        else
            [ bearer ]

    let apiKeyError message : ProviderError =
        {
            kind = ProviderErrorKind.Authentication
            message = message
            started = false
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
            retryAfter = None
        }

module internal ImageFiles =
    /// One snapshot per file; repeated occurrences still consume their full wire share.
    let load maximum present (files: SessionId -> FileRef -> Stream) (request: ModelRequest) =
        let rec read remaining images references =
            match references with
            | [] -> Ok images
            | ((session, file) as key, copies) :: rest ->
                let loaded =
                    try
                        use input = files session file
                        let length = input.Length

                        if present && length > remaining / int64 copies then
                            Error(
                                Fault.create
                                    ProviderErrorKind.ContextLimit
                                    $"Request images exceed the {maximum}-byte limit."
                            )
                        elif present then
                            let bytes = Array.zeroCreate<byte>(int length)
                            input.ReadExactly bytes

                            if input.ReadByte() <> -1 then
                                raise (IOException "Image file changed while reading.")

                            Ok(Ok bytes, length * int64 copies)
                        else
                            Ok(Ok Array.empty, 0L)
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException as error -> Ok(Error error.Message, 0L)

                match loaded with
                | Error failure -> Error failure
                | Ok(value, used) -> read (remaining - used) (Map.add key value images) rest

        read maximum Map.empty (Blocks.references request)

/// Shares each account binding across Sessions that use the same registration file.
type internal RegistrationSources
    (createSource: string -> Result<ChatGptAuth.Source option, ProviderError * string option>) =
    let gate = obj ()
    let sources = Dictionary<string, ChatGptAuth.Source>(StringComparer.Ordinal)

    let paths = Dictionary<string, string>(StringComparer.Ordinal)

    member _.Get(path: string) =
        lock gate (fun () ->
            ChatGptCredentials.canonicalPath path
            |> Result.mapError ProviderErrors.localError
            |> Result.bind (fun canonical ->
                match paths.TryGetValue path with
                | true, original when original <> canonical ->
                    Error(
                        ProviderErrors.localError
                            "The ChatGPT registration path changed. Run /stop-host and reconnect."
                    )
                | _ ->
                    paths[path] <- canonical

                    match sources.TryGetValue canonical with
                    | true, value -> Ok(canonical, value)
                    | false, _ ->
                        match createSource canonical with
                        | Error(error, _) -> Error { error with started = false }
                        | Ok None -> Error(Credentials.missingRegistration canonical)
                        | Ok(Some value) ->
                            sources.Add(canonical, value)
                            Ok(canonical, value)))

module ProviderScope =
    let private keyLength = 32
    let private keyMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    let private processKey = lazy (RandomNumberGenerator.GetBytes keyLength)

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

    let private loadKeyUsing publish sync directory =
        HostFilePath.resolveRealPath directory
        |> Result.bind (fun path ->
            loadMaterial publish sync path
            |> Result.map (fun material -> HMACSHA256.HashData(material, Encoding.UTF8.GetBytes path)))

    let internal loadKeyWith publish =
        loadKeyUsing publish SafeFs.syncDirectory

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

            Credentials.apiKeyHeaders configuration key, identity

        let authorize
            (cancellation: CancellationToken)
            : Task<Result<(string * string) list * string list option, ProviderError>> =
            match configuration.auth with
            | ProviderAuth.ChatGptAuthFile path ->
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
                                    ])
                            |> Result.mapError (fun (error, _) -> { error with started = false })
                    }
            | ProviderAuth.ApiKeyEnv name ->
                match Environment.GetEnvironmentVariable name with
                | NonNull key when not (String.IsNullOrWhiteSpace key) ->
                    Task.FromResult(Ok(apiKey "api-key-env" name key))
                | _ -> Task.FromResult(Error(Credentials.missingKey name))
            | ProviderAuth.ApiKeyFile path ->
                ApiKeyStore.read path
                |> Result.map (apiKey "api-key-file" path)
                |> Result.mapError Credentials.apiKeyError
                |> Task.FromResult

        /// The imperative shell of one request: credentials, image files, transport, and delta delivery.
        let native
            dialect
            settings
            (request: ModelRequest)
            (onDelta: bool -> string -> unit)
            (cancellation: CancellationToken)
            =
            task {
                // Owned by this request: the decoder state the transport's events advance.
                let state = ref (Exchange.initial dialect)

                let onEvent model event =
                    match Exchange.step model state.Value event with
                    | Ok(next, deltas) ->
                        state.Value <- next

                        for delta in deltas do
                            onDelta delta.reasoning delta.text

                        if Exchange.isTerminal next.decoder then
                            Next.Stop
                        else
                            Next.Continue
                    | Error(next, failure) ->
                        state.Value <- next
                        Next.Fail failure

                try
                    cancellation.ThrowIfCancellationRequested()

                    match! authorize cancellation with
                    | Error error -> return Error error
                    | Ok(headers, identity) ->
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
                                        RequestModel.effectiveModel configuration settings
                                        configuration.provider
                                        url
                                    ]
                                    @ fields
                                )

                        let model =
                            { RequestModel.resolve configuration settings scope with
                                suppressThinking = suppressThinking
                            }

                        let render =
                            let present =
                                ModelCapabilities.imageDetail configuration model.model |> Option.isSome

                            ImageFiles.load ContentMedia.maximumAttachmentBytes present files request
                            |> Result.bind (fun images ->
                                let body =
                                    match dialect with
                                    | ProviderDialect.Responses -> ResponsesDialect.render model images request |> Ok
                                    | ProviderDialect.Messages -> MessagesDialect.render model images request
                                    | ProviderDialect.Chat -> ChatDialect.render model images request |> Ok

                                body
                                |> Result.map (fun json ->
                                    {
                                        json = json
                                        hasImages = present && not images.IsEmpty
                                    }))

                        match render with
                        | Error failure -> return Error(Fault.toProviderError false failure)
                        | Ok body ->
                            let! transported = transport model url headers body (onEvent model) cancellation

                            return
                                transported
                                |> Result.bind (fun () -> Exchange.finish model state.Value.decoder)
                                |> Result.mapError (Fault.toProviderError state.Value.generated)
                with
                | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                    return raise (OperationCanceledException cancellation)
                | ProviderErrors.Failure(error, _) ->
                    return
                        Error
                            { error with
                                started = state.Value.generated && error.kind <> ProviderErrorKind.ContextLimit
                            }
                | TransportFailure.Recognized failure ->
                    return Error(Fault.toProviderError state.Value.generated failure)
            }

        let stream
            (settings: Settings)
            (request: ModelRequest)
            (onDelta: bool -> string -> unit)
            (cancellation: CancellationToken)
            =
            native (ProviderKinds.dialect configuration.kind) settings request onDelta cancellation

        fun settings -> { stream = stream settings }

    let internal createWithKeyAndTransport key transport configuration files sources =
        createAdapter (fun () -> Some key) false transport configuration files sources

    let internal createWithTransport transport configuration files sources =
        createWithKeyAndTransport processKey.Value transport configuration files sources

    let internal createWithScopeKey key suppressThinking configuration files sources =
        createAdapter key suppressThinking ProviderHttpStream.read configuration files sources

    let internal createWithSource configuration files createSource =
        createWithTransport ProviderHttpStream.read configuration files (RegistrationSources createSource)

    let create configuration files =
        let openFile session file =
            new MemoryStream((files session file: byte array), false) :> Stream

        createWithSource configuration openFile ChatGptAuth.createSource
