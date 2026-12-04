namespace Galatea.App.Providers

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open ChatGptOAuth

/// One protected registration per file. A stable sidecar locks the complete read/exchange/write transaction.
module internal ChatGptCredentials =
    open ResultWorkflow

    let private fail message = raise (ProviderErrors.local message)

    let private ensure condition message =
        if not condition then
            fail message

    let defaultAuthPath = AgentDirectory.defaultChatGptAuthPath

    let canonicalPath path =
        HostFilePath.fullPath path
        |> Result.bind (fun path ->
            match Path.GetDirectoryName path, Path.GetFileName path with
            | NonNull parent, file when file <> "" ->
                HostFilePath.resolveRealPath parent
                |> Result.map (fun parent -> Path.Combine(parent, file))
            | _ -> Error "ChatGPT registration must name a file.")

    let private mode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

    let private plainFile (path: string) =
        ensure
            (File.GetAttributes path &&& FileAttributes.ReparsePoint = enum 0)
            "ChatGPT credential paths must not be symbolic links."

    let private directory (path: string) =
        let parent = Path.GetDirectoryName(Path.GetFullPath path) |> nonNull

        SafeFs.ensurePrivateDirectory SafeFs.syncDirectory parent

        ensure
            (File.GetUnixFileMode parent
             &&& (UnixFileMode.GroupWrite ||| UnixFileMode.OtherWrite)
                =
                enum 0)
            "Store ChatGPT credentials in a directory writable only by its owner."

    let private openFile path fileMode share =
        new FileStream(
            path,
            FileStreamOptions(
                Mode = fileMode,
                Access = FileAccess.ReadWrite,
                Share = share,
                UnixCreateMode = Nullable mode
            )
        )

    let readText path =
        let regularFileError =
            "ChatGPT credentials must be a regular file owned by the current user."

        use input =
            try
                BoundedIO.openDirectFile path
            with :? NotSupportedException ->
                fail regularFileError

        ensure (HostFilePath.isOwnedRegularFile input) regularFileError

        let otherAccess =
            UnixFileMode.GroupRead
            ||| UnixFileMode.GroupWrite
            ||| UnixFileMode.GroupExecute
            ||| UnixFileMode.OtherRead
            ||| UnixFileMode.OtherWrite
            ||| UnixFileMode.OtherExecute

        ensure
            (File.GetUnixFileMode input.SafeFileHandle &&& otherAccess = enum 0)
            "ChatGPT credential file must be private (chmod 600)."

        try
            let bytes = BoundedIO.readOpenFile limit "ChatGPT credential file" input
            let bom = Text.Encoding.UTF8.Preamble
            let offset = if bytes.AsSpan().StartsWith bom then bom.Length else 0
            Utf8.decodeSpan (ReadOnlySpan(bytes, offset, bytes.Length - offset))
        with
        | :? Text.DecoderFallbackException -> fail "ChatGPT credential file must be valid UTF-8."
        | :? InvalidDataException -> fail "ChatGPT credential file exceeds size limit."

    let private parse raw =
        result {
            let! root = objectOf raw
            let! issuerField = optional "issuer" root

            do!
                check
                    (issuerField = Some issuer && not (fst (root.TryGetProperty "auth_mode")))
                    "This is not a Galatea ChatGPT registration. Run galatea auth login with a new file; Codex auth.json is not supported."

            let! client = required "client_id" root
            do! check (client <> dynamicClient) "ChatGPT registration has no issued client ID."
            let! subject = required "subject" root
            let! email = optional "email" root
            let! access = optional "access_token" root

            let! credentials =
                access
                |> traverseOption (fun access ->
                    result {
                        let! refresh = optional "refresh_token" root
                        let! id = required "id_token" root
                        let! expires = int64Field "expires_at" root

                        do!
                            check
                                (expires >= DateTimeOffset.MinValue.ToUnixTimeSeconds()
                                 && expires <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                                "Invalid ChatGPT credential expiry."

                        let! scopes = arrayField "scopes" root |> Result.bind (strings "scopes")

                        return
                            {
                                accessToken = access
                                refreshToken = refresh
                                idToken = id
                                expiresAt = DateTimeOffset.FromUnixTimeSeconds expires
                                scopes = scopes
                            }
                    })

            return
                {
                    clientId = client
                    subject = subject
                    email = email
                    tokens = credentials
                }
        }

    let tryRead (path: string) =
        try
            File.GetAttributes path |> ignore
            readText path |> parse |> Result.map Some |> Result.mapError localError
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Ok None
        | ProviderErrors.Failure(error, code) -> Error(error, code)
        | :? IOException
        | :? InvalidDataException
        | :? Text.DecoderFallbackException
        | :? NotSupportedException
        | :? UnauthorizedAccessException -> Error(localError "ChatGPT credentials could not be read.")

    [<RequireQualifiedAccess>]
    type LocalState =
        | Unregistered
        | SignedOut
        | ConsentRequired
        | Refreshable
        | Expired
        | RefreshPending
        | Invalid
        | Ready

    type LocalStatus =
        {
            state: LocalState
            email: string option
        }

    let localStatus now path =
        match tryRead path with
        | Error _ ->
            {
                state = LocalState.Invalid
                email = None
            }
        | Ok None ->
            {
                state = LocalState.Unregistered
                email = None
            }
        | Ok(Some registration) ->
            let state =
                if File.Exists(path + ".refreshing") then
                    LocalState.RefreshPending
                else
                    match registration.tokens with
                    | None -> LocalState.SignedOut
                    | Some tokens when not (List.contains permission tokens.scopes) -> LocalState.ConsentRequired
                    | Some tokens when tokens.expiresAt > now -> LocalState.Ready
                    | Some tokens when tokens.refreshToken.IsSome -> LocalState.Refreshable
                    | Some _ -> LocalState.Expired

            let email =
                registration.email
                |> Option.map (Seq.filter (Char.IsControl >> not) >> Seq.truncate 320 >> Seq.toArray >> String)
                |> Option.filter (String.IsNullOrWhiteSpace >> not)

            { state = state; email = email }

    let describe =
        function
        | LocalState.Unregistered -> "ChatGPT registration not found.", Some "galatea auth login", false
        | LocalState.SignedOut -> "Signed out. The ChatGPT registration is retained.", Some "galatea auth login", false
        | LocalState.ConsentRequired -> "ChatGPT plan permission is missing.", Some "galatea auth consent", false
        | LocalState.Refreshable -> "ChatGPT access expired and can be renewed.", None, true
        | LocalState.Expired -> "ChatGPT access expired and cannot be renewed.", Some "galatea auth login", false
        | LocalState.RefreshPending -> "ChatGPT refresh is in progress or did not finish.", None, false
        | LocalState.Invalid -> "ChatGPT credential file is invalid or inaccessible.", Some "galatea auth login", false
        | LocalState.Ready -> "ChatGPT credentials are ready locally.", None, true

    let read path = tryRead path |> orRaise

    let writeText path value =
        directory path

        if File.Exists path then
            plainFile path

        SafeFs.writePrivate path (Utf8.encode value)

    let write path (registration: Registration) =
        let tokens = registration.tokens

        JsonCodec.writeString JsonCodec.compact (fun w ->
            w.WriteStartObject()
            w.WriteString("access_token", tokens |> Option.map _.accessToken |> Option.toObj)
            w.WriteString("client_id", registration.clientId)
            w.WriteString("email", Option.toObj registration.email)

            w.WriteNumber(
                "expires_at",
                tokens
                |> Option.map (fun t -> t.expiresAt.ToUnixTimeSeconds())
                |> Option.defaultValue 0L
            )

            w.WriteString("id_token", tokens |> Option.map _.idToken |> Option.toObj)
            w.WriteString("issuer", issuer)
            w.WriteString("refresh_token", tokens |> Option.bind _.refreshToken |> Option.toObj)
            w.WritePropertyName "scopes"

            JsonCodec.encode
                (JsonCodec.list JsonCodec.string)
                w
                (tokens |> Option.map _.scopes |> Option.defaultValue [])

            w.WriteString("subject", registration.subject)
            w.WriteEndObject())
        |> writeText path

    // FileStream reports the native flock EWOULDBLOCK errno as the IOException HResult on Unix.
    let private lockContention = if OperatingSystem.IsMacOS() then 35 else 11

    let tryAcquire path (cancellation: CancellationToken) =
        task {
            let lockPath = path + ".lock"
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 30.0)
            let mutable acquired = None

            try
                directory path

                while acquired.IsNone do
                    deadline.Token.ThrowIfCancellationRequested()

                    if File.Exists lockPath then
                        plainFile lockPath

                    try
                        acquired <- Some(openFile lockPath FileMode.OpenOrCreate FileShare.None)
                    with :? IOException as error when error.HResult = lockContention ->
                        do! Task.Delay(50, deadline.Token)

                return Ok acquired.Value
            with
            | :? IOException
            | :? UnauthorizedAccessException ->
                return Error(localError "ChatGPT credential storage could not be locked.")
            | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error(localError "ChatGPT authentication is busy. Retry after login or refresh completes.")
        }

    let acquire path cancellation =
        task {
            let! outcome = tryAcquire path cancellation
            return orRaise outcome
        }

    let hostId cancellation =
        task {
            let path = Path.Combine(AgentDirectory.defaultPath (), "chatgpt", "host-id")
            use! _held = acquire path cancellation

            if File.Exists path then
                let value = readText path

                ensure
                    (value.StartsWith("urn:uuid:", StringComparison.Ordinal)
                     && fst (Guid.TryParse(value.Substring 9)))
                    "Invalid ChatGPT host identifier."

                return value
            else
                let value = "urn:uuid:" + Guid.NewGuid().ToString()
                writeText path value
                return value
        }
