namespace Galatea.Engine

open System
open System.Buffers.Text
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Engine.JsonPrimitives
open Galatea.Engine.ProviderCommon

[<NoEquality; NoComparison>]
type ChatGptAuthOptions =
    {
        home: string
        authFile: string option
        issuer: string
        handler: HttpMessageHandler option
        clock: unit -> DateTimeOffset
    }

[<NoEquality; NoComparison>]
type ChatGptAuthSession =
    {
        authorize: CancellationToken -> Task<Result<string, string>>
        accountDigest: string
    }

module ChatGptAuth =
    let resource = "https://api.openai.com/v1"
    let private permission = "chatgpt.tokens.use.direct"
    let private dynamicClient = "dynamic_agent_client"

    let private scopes =
        "openid profile email offline_access resource.invoke " + permission

    let private recover =
        "ChatGPT refresh was interrupted. Run galatea auth login to recover."

    let options home authFile =
        {
            home = home
            authFile = authFile
            issuer = "https://auth.openai.com"
            handler = None
            clock = fun () -> DateTimeOffset.UtcNow
        }

    let private encode (bytes: byte[]) = Base64Url.EncodeToString bytes

    let private random () =
        RandomNumberGenerator.GetBytes 32 |> encode

    let private decode (s: string) =
        if
            String.IsNullOrEmpty s
            || not (String.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_') s)
        then
            invalid "Invalid base64url."

        let b = Base64Url.DecodeFromChars(s.AsSpan())

        if encode b <> s then
            invalid "Non-canonical base64url."

        b

    let private json (bytes: byte[]) read =
        parseObject (ReadOnlyMemory bytes) read |> Result.defaultWith invalid

    let private requiredText name root =
        let s = getString name root

        if String.IsNullOrWhiteSpace s then
            invalid $"Empty {name}."

        s

    let private signed alg key (data: byte[]) (signature: byte[]) =
        let bytes field = getString field key |> decode
        let sha = HashAlgorithmName.SHA256

        match alg, getString "kty" key with
        | "RS256", "RSA" ->
            let n, e = bytes "n", bytes "e"

            if
                n.Length < 256
                || n.Length > 1024
                || n[0] = 0uy
                || e.Length > 8
                || e[0] = 0uy
                || e[e.Length - 1] % 2uy = 0uy
                || (e.Length = 1 && e[0] < 3uy)
            then
                invalid "Invalid RSA parameters."

            use rsa = RSA.Create(RSAParameters(Modulus = n, Exponent = e))

            rsa.KeySize >= 2048
            && rsa.VerifyData(data, signature, sha, RSASignaturePadding.Pkcs1)
        | "ES256", "EC" when getString "crv" key = "P-256" && signature.Length = 64 ->
            let x, y = bytes "x", bytes "y"

            if x.Length <> 32 || y.Length <> 32 then
                invalid "Invalid EC coordinates."

            use ec =
                ECDsa.Create(ECParameters(Curve = ECCurve.NamedCurves.nistP256, Q = ECPoint(X = x, Y = y)))

            ec.VerifyData(data, signature, sha, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
        | _ -> false

    let verifyIdentity opts keys client nonce (token: string) =
        try
            if token.Length > 131072 then
                invalid "Oversized token."

            match token.Split('.', 4) with
            | [| header; payload; signature |] ->
                let kid, alg =
                    json (decode header) (fun h ->
                        for name in [ "crit"; "enc"; "zip" ] do
                            if fst (h.TryGetProperty name) then
                                invalid "Unsupported JOSE header."

                        requiredText "kid" h, getString "alg" h)

                let valid =
                    json keys (fun jwks ->
                        match getList "keys" id jwks |> List.filter (fun j -> tryGetString "kid" j = Some kid) with
                        | [ key ] ->
                            let allows (field: string) expected =
                                match key.TryGetProperty field with
                                | true, v -> asString v = expected
                                | _ -> true

                            allows "alg" alg
                            && allows "use" "sig"
                            && (not (fst (key.TryGetProperty "key_ops"))
                                || List.contains "verify" (getList "key_ops" asString key))
                            && signed alg key (Encoding.ASCII.GetBytes(header + "." + payload)) (decode signature)
                        | _ -> false)

                if not valid then
                    invalid "Invalid signature."

                json (decode payload) (fun c ->
                    let aud = property "aud" c

                    let audiences =
                        if aud.ValueKind = JsonValueKind.String then
                            [ asString aud ]
                        else
                            items asString aud

                    let party =
                        match c.TryGetProperty "azp" with
                        | true, v -> asString v = client
                        | _ -> audiences.Length = 1

                    let now = opts.clock().ToUnixTimeSeconds()

                    if
                        getString "iss" c <> opts.issuer
                        || not (party && List.contains client audiences)
                        || getInt64 "exp" c <= now
                        || (tryGetInt64 "nbf" c |> Option.exists (fun t -> t > now + 5L))
                        || (tryGetInt64 "iat" c |> Option.exists (fun t -> t > now + 5L))
                        || (nonce |> Option.exists (fun n -> tryGetString "nonce" c <> Some n))
                    then
                        invalid "Invalid claims."

                    requiredText "sub" c)
                |> Ok
            | _ -> Error "Invalid ChatGPT ID token."
        with
        | :? JsonException
        | :? FormatException
        | :? ArgumentException
        | :? CryptographicException -> Error "ChatGPT ID-token signature, signing key or claims rejected."

    type internal CallbackError =
        | Denied
        | InvalidCallback

    let internal callback state client (query: string) =
        let fields = Dictionary<string, string>(StringComparer.Ordinal)

        let decodeField (s: string) =
            Uri.UnescapeDataString(s.Replace('+', ' '))

        let mutable duplicate = false

        for field in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries) do
            let pair = field.Split('=', 2)

            if not (fields.TryAdd(decodeField pair[0], if pair.Length = 2 then decodeField pair[1] else "")) then
                duplicate <- true

        let get name =
            match fields.TryGetValue name with
            | true, s -> Some s
            | _ -> None

        if duplicate || get "state" <> Some state then
            Error InvalidCallback
        elif fields.ContainsKey "error" then
            Error Denied
        else
            match get "client_id" |> Option.orElse client, get "code" with
            | Some id, Some code when
                not (String.IsNullOrWhiteSpace code || String.IsNullOrWhiteSpace id)
                && id <> dynamicClient
                && Option.forall ((=) id) client
                ->
                Ok(id, code)
            | _ -> Error InvalidCallback

    type private Tokens =
        {
            access: string
            refresh: string option
            idToken: string
            expires: int64
            scopes: string list
        }

    type private Registration =
        {
            client: string
            subject: string
            tokens: Tokens option
        }

    type private RegistrationState =
        | Missing
        | InvalidRegistration
        | Registered of Registration

    let private path opts =
        let file =
            Path.GetFullPath(defaultArg opts.authFile "chatgpt/default.json", Path.GetFullPath opts.home)

        let dir =
            HostPaths.resolveRealPath (Path.GetDirectoryName file |> nonNull)
            |> Result.defaultWith (IOException >> raise)

        Path.Combine(dir, Storage.safeName (Path.GetFileName file))

    let private readFile file =
        use input = Storage.openRegular file FileAccess.Read false
        checkPrivate input.SafeFileHandle
        UnixFileStatus.readBounded input 1048576

    let private read opts file =
        match UnixFileStatus.pathStatus file with
        | None -> Missing
        | Some _ ->
            try
                json (readFile file) (fun r ->
                    let client = requiredText "client_id" r

                    if getString "issuer" r <> opts.issuer || client = dynamicClient then
                        invalid "Invalid registration."

                    {
                        client = client
                        subject = requiredText "subject" r
                        tokens =
                            tryGetString "access_token" r
                            |> Option.map (fun access ->
                                {
                                    access = access
                                    refresh = tryGetString "refresh_token" r
                                    idToken = requiredText "id_token" r
                                    expires = getInt64 "expires_at" r
                                    scopes = getList "scopes" asString r
                                })
                    })
                |> Registered
            with
            | :? JsonException
            | :? InvalidDataException -> InvalidRegistration

    let private atomic file (bytes: byte[]) =
        if bytes.Length > 1048576 then
            raise (InvalidDataException "Credential data exceeds 1 MiB.")

        UnixFileStatus.atomicWrite file true (fun s -> s.Write bytes)

        UnixFileStatus.syncDirectory (Path.GetDirectoryName file |> nonNull)

    let private clearJournal file =
        File.Delete(file + ".refreshing")
        UnixFileStatus.syncDirectory (Path.GetDirectoryName file |> nonNull)

    let private save opts file reg =
        writeBytes (fun w ->
            str w "issuer" opts.issuer
            str w "client_id" reg.client
            str w "subject" reg.subject

            reg.tokens
            |> Option.iter (fun t ->
                str w "access_token" t.access
                optStr w "refresh_token" t.refresh
                str w "id_token" t.idToken
                number w "expires_at" t.expires
                strings w "scopes" t.scopes))
        |> atomic file

        clearJournal file

    let private locked opts (ct: CancellationToken) action =
        task {
            try
                let uri = Uri opts.issuer

                if
                    (uri.Scheme <> "https" && not (uri.Scheme = "http" && uri.IsLoopback))
                    || uri.UserInfo <> ""
                    || uri.Query <> ""
                    || uri.Fragment <> ""
                    || opts.issuer.EndsWith("/", StringComparison.Ordinal)
                then
                    invalid "Invalid issuer."

                let file = path opts
                let dir = Path.GetDirectoryName file |> nonNull
                Directory.CreateDirectory(dir, enum<UnixFileMode> 0o700) |> ignore

                match UnixFileStatus.pathStatus dir with
                | Some s when
                    s.owner = UnixFileStatus.geteuid ()
                    && int s.mode &&& 0xf000 = 0x4000
                    && int s.mode &&& 0o7777 = 0o700
                    ->
                    ()
                | _ -> raise (IOException "ChatGPT credentials require a private 0700 directory.")

                use wait = CancellationTokenSource.CreateLinkedTokenSource ct
                wait.CancelAfter(TimeSpan.FromSeconds 30.)

                let! held =
                    UnixFileStatus.acquireLockAsync (file + ".lock") (TimeSpan.FromMilliseconds 25.) wait.Token

                use lease = held |> Result.defaultWith (UnixFileStatus.lockException >> raise)
                checkPrivate lease.Handle
                let marker = file + ".refreshing"
                let pending = (UnixFileStatus.pathStatus marker).IsSome

                if pending then
                    readFile marker |> ignore

                ct.ThrowIfCancellationRequested()
                return! action file pending (read opts file)
            with
            | :? OperationCanceledException when not ct.IsCancellationRequested ->
                return Error "ChatGPT operation timed out."
            | :? IOException
            | :? UnauthorizedAccessException
            | :? InvalidDataException as ex -> return Error ex.Message
            | :? JsonException
            | :? FormatException
            | :? ArgumentException
            | :? HttpRequestException
            | :? HttpListenerException
            | :? SocketException ->
                return Error "ChatGPT authentication failed. Check registration or run galatea auth login."
        }

    let private form pairs =
        new FormUrlEncodedContent(List.map (fun (k, v) -> KeyValuePair(k, v)) pairs)

    let private fetch (http: HttpClient) (request: HttpRequestMessage) ct =
        task {
            use message = request
            use! response = http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct)

            if not response.IsSuccessStatusCode then
                raise (
                    IOException
                        $"ChatGPT authentication failed (HTTP {int response.StatusCode}). Run galatea auth login."
                )

            do! response.Content.LoadIntoBufferAsync(1048576L, ct)
            return! response.Content.ReadAsByteArrayAsync ct
        }

    let private exchange opts file client nonce previous pairs =
        task {
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
            use http = createClient opts.handler
            let ct = deadline.Token

            let post =
                new HttpRequestMessage(
                    HttpMethod.Post,
                    opts.issuer + "/api/accounts/oauth/token",
                    Content = form (("client_id", client) :: ("resource", resource) :: pairs)
                )

            let! body = fetch http post ct
            let old = previous |> Option.bind _.tokens

            let next =
                json body (fun r ->
                    let lifetime = getInt64 "expires_in" r

                    if
                        not ((getString "token_type" r).Equals("Bearer", StringComparison.OrdinalIgnoreCase))
                        || lifetime <= 0L
                        || lifetime > 86400L
                    then
                        invalid "Invalid token type or lifetime."

                    let refresh =
                        tryGetString "refresh_token" r
                        |> Option.filter (String.IsNullOrWhiteSpace >> not)

                    if old.IsSome && refresh.IsNone then
                        invalid "Missing rotated refresh token."

                    {
                        access = requiredText "access_token" r
                        refresh = refresh
                        idToken =
                            tryGetString "id_token" r
                            |> Option.orElse (Option.map _.idToken old)
                            |> required "id_token"
                        expires = opts.clock().ToUnixTimeSeconds() + lifetime
                        scopes =
                            match tryGetString "scope" r with
                            | Some s -> s.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.toList
                            | None -> old |> Option.map _.scopes |> Option.defaultValue []
                    })

            let! verified =
                task {
                    match previous with
                    | Some reg when old |> Option.exists (fun t -> t.idToken = next.idToken) -> return Ok reg.subject
                    | _ ->
                        let! keys =
                            fetch
                                http
                                (new HttpRequestMessage(HttpMethod.Get, opts.issuer + "/.well-known/jwks.json"))
                                ct

                        return verifyIdentity opts keys client nonce next.idToken
                }

            match verified with
            | Error msg -> return Error msg
            | Ok sub when previous |> Option.exists (fun r -> r.subject <> sub) ->
                return Error "ChatGPT refresh changed identity. Run galatea auth login."
            | Ok sub ->
                save
                    opts
                    file
                    {
                        client = client
                        subject = sub
                        tokens = Some next
                    }

                if List.contains permission next.scopes then
                    return Ok(sub, next.access)
                else
                    return Error "Missing chatgpt.tokens.use.direct permission. Run galatea auth login."
        }

    let private current pending reg =
        match reg with
        | _ when pending -> Error recover
        | Registered r ->
            match r.tokens with
            | Some t when List.contains permission t.scopes && not (String.IsNullOrWhiteSpace t.access) -> Ok(r, t)
            | Some _
            | None -> Error "ChatGPT plan permission missing. Run galatea auth login."
        | Missing -> Error "No ChatGPT registration. Run galatea auth login."
        | InvalidRegistration -> Error "Invalid ChatGPT registration. Run galatea auth login."

    let activate opts ct =
        locked opts ct (fun file pending reg ->
            current pending reg
            |> Result.map (fun (pin, _) ->
                let authorize (caller: CancellationToken) =
                    let work =
                        locked opts caller (fun actual interrupted registration ->
                            task {
                                match current interrupted registration with
                                | Error msg -> return Error msg
                                | Ok(r, t) ->
                                    if actual <> file || (r.client, r.subject) <> (pin.client, pin.subject) then
                                        return Error "Pinned ChatGPT account changed. Restart the host."
                                    elif t.expires > opts.clock().ToUnixTimeSeconds() + 60L then
                                        return Ok t.access
                                    else
                                        match t.refresh with
                                        | None -> return Error "Expired ChatGPT token. Run galatea auth login."
                                        | Some token ->
                                            caller.ThrowIfCancellationRequested()
                                            atomic (file + ".refreshing") "{}"B

                                            let! fresh =
                                                exchange
                                                    opts
                                                    file
                                                    r.client
                                                    None
                                                    (Some r)
                                                    [ "grant_type", "refresh_token"; "refresh_token", token ]

                                            return Result.map snd fresh
                            })
                    // The caller can leave, but the work owns the flock through the durable rename.
                    Sync.observeFault work
                    work.WaitAsync caller

                {
                    authorize = authorize
                    accountDigest = digest (String.concat "\000" [ file; opts.issuer; pin.client; pin.subject ])
                })
            |> Task.FromResult)

    let status opts ct =
        locked opts ct (fun _ pending reg ->
            Task.FromResult(
                match reg with
                | Missing
                | Registered { tokens = None } -> if pending then Error recover else Ok None
                | InvalidRegistration
                | Registered { tokens = Some _ } -> current pending reg |> Result.map (fun (r, _) -> Some r.subject)
            ))


    let private hostId opts ct =
        task {
            let dir = Path.Combine(opts.home, "chatgpt")
            Config.ensurePrivateDir dir
            let file = Path.Combine(dir, "host-id")

            let! held =
                UnixFileStatus.acquireLockAsync (file + ".lock") (TimeSpan.FromMilliseconds 25.) ct

            use lease = held |> Result.defaultWith (UnixFileStatus.lockException >> raise)
            checkPrivate lease.Handle

            if (UnixFileStatus.pathStatus file).IsNone then
                atomic file (Encoding.UTF8.GetBytes("urn:uuid:" + Guid.NewGuid().ToString()))

            let id = Encoding.UTF8.GetString(readFile file)

            if
                not (
                    id.StartsWith("urn:uuid:", StringComparison.Ordinal)
                    && fst (Guid.TryParse(id.AsSpan 9))
                )
            then
                invalid "Invalid host identifier."

            return id
        }

    let private listen () =
        let addressInUse =
            SocketException(int SocketError.AddressAlreadyInUse).NativeErrorCode

        let rec bind retries =
            use probe = new TcpListener(IPAddress.Loopback, 0)
            probe.Start()
            let port = (probe.LocalEndpoint :?> IPEndPoint).Port
            probe.Stop()
            let listener = new HttpListener()

            try
                listener.Prefixes.Add $"http://127.0.0.1:{port}/"
                listener.Start()
                listener, port
            with
            | :? HttpListenerException as ex when
                retries > 0
                && (ex.ErrorCode = addressInUse || ex.ErrorCode = 400 || ex.ErrorCode = 183)
                ->
                listener.Close()
                bind (retries - 1)
            | _ ->
                listener.Close()
                reraise ()

        bind 5

    let login opts showUrl ct =
        locked opts ct (fun file _ existing ->
            task {
                use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
                timeout.CancelAfter(TimeSpan.FromMinutes 5.)
                let! host = hostId opts timeout.Token
                let server, port = listen ()
                use listener = server
                let redirect = $"http://127.0.0.1:{port}/auth/callback"
                let state, nonce, verifier = random (), random (), random ()

                let client =
                    match existing with
                    | Registered r -> Some r.client
                    | Missing
                    | InvalidRegistration -> None

                let query =
                    [
                        "client_id", defaultArg client dynamicClient
                        "redirect_uri", redirect
                        "response_type", "code"
                        "scope", scopes
                        "resource", resource
                        "state", state
                        "nonce", nonce
                        "code_challenge_method", "S256"
                        "code_challenge", encode (SHA256.HashData(Encoding.UTF8.GetBytes verifier))
                        "ext_agent_host_id", host
                        if client.IsNone then
                            "agent_name_hint", "Galatea"
                    ]
                    |> List.map (fun (k, v) -> k + "=" + Uri.EscapeDataString v)
                    |> String.concat "&"

                showUrl (opts.issuer + "/api/accounts/authorize?" + query)
                let mutable result = None

                while result.IsNone do
                    let waiting = listener.GetContextAsync()
                    Sync.observeFault waiting
                    let! ctx = waiting.WaitAsync(timeout.Token)
                    let req = ctx.Request
                    let url = nonNull req.Url
                    let reply = callback state client url.Query

                    if
                        req.HttpMethod = "GET"
                        && url.AbsolutePath = "/auth/callback"
                        && req.Headers["Host"] = $"127.0.0.1:{port}"
                        && reply <> Error InvalidCallback
                    then
                        result <- Some reply

                    try
                        ctx.Response.StatusCode <- if result.IsSome then 200 else 400
                        ctx.Response.Headers["Cache-Control"] <- "no-store"
                        ctx.Response.Headers["Referrer-Policy"] <- "no-referrer"
                        ctx.Response.Close()
                    with
                    | :? HttpListenerException
                    | :? IOException -> ()

                listener.Stop()

                match result.Value with
                | Error Denied -> return Error "ChatGPT sign-in denied."
                | Error InvalidCallback -> return Error "Invalid ChatGPT callback."
                | Ok(id, code) ->
                    let! tokens =
                        exchange
                            opts
                            file
                            id
                            (Some nonce)
                            None
                            [
                                "grant_type", "authorization_code"
                                "code", code
                                "code_verifier", verifier
                                "redirect_uri", redirect
                            ]

                    return Result.map fst tokens
            })

    let logout opts ct =
        locked opts ct (fun file pending reg ->
            task {
                match reg with
                | Missing ->
                    if pending then
                        clearJournal file

                    return Ok(not pending)
                | InvalidRegistration ->
                    // Never send tokens from an untrusted registration to the configured issuer.
                    ct.ThrowIfCancellationRequested()
                    File.Delete file
                    clearJournal file
                    return Ok false
                | Registered r ->
                    let mutable confirmed = not pending

                    match r.tokens |> Option.bind _.refresh with
                    | Some token when not pending ->
                        use http = createClient opts.handler
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
                        deadline.CancelAfter(TimeSpan.FromSeconds 10.)

                        try
                            let! doc =
                                fetch
                                    http
                                    (new HttpRequestMessage(
                                        HttpMethod.Get,
                                        opts.issuer + "/.well-known/openid-configuration"
                                    ))
                                    deadline.Token

                            let endpoint =
                                json doc (fun d ->
                                    let uri = Uri(getString "revocation_endpoint" d)

                                    if
                                        getString "issuer" d <> opts.issuer
                                        || uri.GetLeftPart(UriPartial.Authority) <> opts.issuer
                                        || uri.UserInfo <> ""
                                    then
                                        invalid "Invalid revocation endpoint."

                                    uri)

                            use message =
                                new HttpRequestMessage(
                                    HttpMethod.Post,
                                    endpoint,
                                    Content =
                                        form
                                            [
                                                "client_id", r.client
                                                "token", token
                                                "token_type_hint", "refresh_token"
                                            ]
                                )

                            use! response =
                                http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token)

                            confirmed <- response.StatusCode = HttpStatusCode.OK
                        with
                        | :? JsonException
                        | :? FormatException
                        | :? HttpRequestException
                        | :? IOException -> confirmed <- false
                        | :? OperationCanceledException when not ct.IsCancellationRequested -> confirmed <- false
                    | Some _
                    | None -> ()

                    ct.ThrowIfCancellationRequested()
                    save opts file { r with tokens = None }
                    return Ok confirmed
            })
