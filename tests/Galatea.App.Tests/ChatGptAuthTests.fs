module Galatea.App.ChatGptAuthTests

open System
open System.IO
open System.Security.AccessControl
open System.Security.Principal
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Core
open ChatGptOAuth

let private registration (expires: DateTimeOffset) : Registration =
    { clientId = "oaiapp_test"
      subject = "subject"
      email = Some "person@example.test"
      tokens =
        Some
            { accessToken = "access"
              refreshToken = Some "refresh"
              idToken = "id"
              expiresAt = DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds())
              scopes = [ permission ] } }

let private withFile action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-siwc-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        action (Path.Combine(directory, "auth.json"))
    finally
        Directory.Delete(directory, true)

let private run (work: Task<'a>) = work.GetAwaiter().GetResult()

let private rejection action =
    Expect.throws action "invalid authorization must be rejected"

let private keys (rsa: RSA) =
    let key = rsa.ExportParameters false

    JsonSerializer.Serialize
        {| keys =
            [| {| kty = "RSA"
                  kid = "test"
                  alg = "RS256"
                  n = base64 (nonNull key.Modulus)
                  e = base64 (nonNull key.Exponent) |} |] |}
    |> objectOf

let private claims now =
    JsonSerializer.Serialize
        {| iss = issuer
           sub = "subject"
           aud = [| "oaiapp_test" |]
           nonce = "nonce"
           email = "person@example.test"
           iat = now
           exp = now + 3600L |}
    |> System.Text.Json.Nodes.JsonNode.Parse
    |> nonNull

let private sign (rsa: RSA) (body: string) =
    let header = Utf8.encode """{"alg":"RS256","kid":"test"}""" |> base64
    let payload = Utf8.encode body |> base64
    let data = header + "." + payload

    data
    + "."
    + base64 (rsa.SignData(Utf8.encode data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))

let private unitTests =
    testList
        "ChatGPT authentication"
        [ testList
              "unit"
              [ testCase "dynamic registration uses fresh PKCE, consent scopes and the issued callback client"
                <| fun () ->
                    let first = attempt "http://127.0.0.1:1455/auth/callback" None
                    let second = attempt first.redirectUri None
                    Expect.notEqual first.state second.state "fresh state"
                    Expect.notEqual first.nonce second.nonce "fresh nonce"
                    Expect.notEqual first.verifier second.verifier "fresh verifier"
                    let url = authorizationUrl "urn:uuid:test" false first |> Uri.UnescapeDataString
                    Expect.stringContains url "client_id=dynamic_agent_client" "registration entrypoint"
                    Expect.stringContains url "agent_name_hint=Galatea" "own identity"
                    Expect.stringContains url ("scope=" + scopes) "explicit plan grant"

                    Expect.stringContains
                        url
                        ("code_challenge=" + (SHA256.HashData(Utf8.encode first.verifier) |> base64))
                        "PKCE S256"

                    let client, code =
                        callback first ("?state=" + first.state + "&code=code&client_id=oaiapp_issued")

                    Expect.equal (client, code) ("oaiapp_issued", "code") "issued client is used for code exchange"

                    for query in
                        [ "?state=wrong&code=code&client_id=oaiapp_issued"
                          "?state=" + first.state + "&code=code"
                          "?state="
                          + first.state
                          + "&state="
                          + first.state
                          + "&code=code&client_id=oaiapp_x" ] do
                        rejection (fun () -> callback first query |> ignore)

                    let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                    let returning = attempt first.redirectUri (Some saved)

                    let returningUrl =
                        authorizationUrl "urn:uuid:test" false returning |> Uri.UnescapeDataString

                    Expect.stringContains returningUrl "client_id=oaiapp_test" "reuse registration"
                    Expect.isFalse (returningUrl.Contains "agent_name_hint") "name only on registration"
                    Expect.stringContains returningUrl "id_token_hint=id" "hint follows selected account"

                    Expect.equal
                        (callback returning ("?state=" + returning.state + "&code=code") |> fst)
                        saved.clientId
                        "callback may omit saved client"

                    rejection (fun () ->
                        callback returning ("?state=" + returning.state + "&code=code&client_id=other")
                        |> ignore)

                    Expect.throwsT<ConsentDenied>
                        (fun () -> callback first ("?state=" + first.state + "&error=access_denied") |> ignore)
                        "denial stops verified attempt"
                testCase "OIDC validates signature, issuer, audience, expiry, nonce and subject"
                <| fun () ->
                    use rsa = RSA.Create 2048
                    let jwks = keys rsa
                    let now = DateTimeOffset.UtcNow
                    let original = claims (now.ToUnixTimeSeconds())

                    let verify body =
                        verifyIdentity jwks "oaiapp_test" (Some "nonce") now (sign rsa body)

                    Expect.equal (verify (original.ToJsonString())).subject "subject" "verified identity"

                    for field, value in
                        [ "iss", "\"https://other.test\""
                          "aud", "[\"other\"]"
                          "exp", "1"
                          "iat", "9999999999"
                          "nonce", "\"other\""
                          "sub", "\"\"" ] do
                        let altered = original.DeepClone()
                        altered[field] <- System.Text.Json.Nodes.JsonNode.Parse value
                        rejection (fun () -> verify (altered.ToJsonString()) |> ignore)

                    use other = RSA.Create 2048

                    rejection (fun () ->
                        verifyIdentity jwks "oaiapp_test" (Some "nonce") now (sign other (original.ToJsonString()))
                        |> ignore)

                    rejection (fun () ->
                        verify (original.ToJsonString().Replace("\"sub\":", "\"sub\":\"duplicate\",\"sub\":"))
                        |> ignore)

                    rejection (fun () ->
                        verifyIdentity
                            jwks
                            "oaiapp_test"
                            (Some "nonce")
                            now
                            ("eyJhbGciOiJub25lIn0." + base64 (Utf8.encode (original.ToJsonString())) + ".")
                        |> ignore)
                testCase "missing plan consent retains identity but cannot authorize inference"
                <| fun () ->
                    withFile (fun path ->
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)

                        ChatGptCredentials.write
                            path
                            { saved with
                                tokens = saved.tokens |> Option.map (fun token -> { token with scopes = [ "openid" ] }) }

                        let source =
                            ChatGptAuth.createSourceWith (fun _ _ _ -> failtest "must not refresh") path
                            |> Option.get

                        rejection (fun () -> source.authorize CancellationToken.None |> run |> ignore)

                        Expect.equal
                            (ChatGptCredentials.read path |> Option.get).subject
                            saved.subject
                            "identity retained")
                testCase "refresh uses one lock across independent sources and saves rotation before cancellation"
                <| fun () ->
                    withFile (fun path ->
                        ChatGptCredentials.write path (registration (DateTimeOffset.UtcNow.AddMinutes -1.))
                        use cancellation = new CancellationTokenSource()

                        let entered =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let release =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable count = 0

                        let refresh _ current (_: CancellationToken) =
                            task {
                                Interlocked.Increment(&count) |> ignore
                                entered.SetResult()
                                do! release.Task

                                return
                                    ChatGptAuth.Refreshed
                                        { current with
                                            accessToken = "replacement"
                                            refreshToken = Some "rotated"
                                            expiresAt = DateTimeOffset.UtcNow.AddHours 1. }
                            }

                        let one = ChatGptAuth.createSourceWith refresh path |> Option.get
                        let two = ChatGptAuth.createSourceWith refresh path |> Option.get
                        let first = one.authorize cancellation.Token

                        entered.Task.Wait(TimeSpan.FromSeconds 5.)
                        |> fun result -> Expect.isTrue result "refresh entered"

                        let second = two.authorize CancellationToken.None
                        cancellation.Cancel()
                        release.SetResult()

                        Expect.throwsT<OperationCanceledException>
                            (fun () -> run first |> ignore)
                            "request stays cancelled"

                        let authorization = run second
                        Expect.equal count 1 "one rotating exchange"

                        Expect.equal
                            authorization.headers
                            [ "Authorization", "Bearer replacement" ]
                            "replacement shared without private headers"

                        let persisted = ChatGptCredentials.read path |> Option.get
                        Expect.equal persisted.tokens.Value.refreshToken (Some "rotated") "rotation durable"
                        Expect.isFalse (File.Exists(path + ".refreshing")) "journal cleared after persistence")
                testCase "invalid refresh clears tokens but preserves the registered account"
                <| fun () ->
                    withFile (fun path ->
                        let saved = registration (DateTimeOffset.UtcNow.AddMinutes -1.)
                        ChatGptCredentials.write path saved

                        let source =
                            ChatGptAuth.createSourceWith
                                (fun _ _ _ ->
                                    Task.FromResult(
                                        ChatGptAuth.Rejected
                                            { ProviderError.create ProviderErrorKind.Authentication with
                                                code = Some "invalid_grant" }
                                    ))
                                path
                            |> Option.get

                        rejection (fun () -> source.authorize CancellationToken.None |> run |> ignore)
                        let retained = ChatGptCredentials.read path |> Option.get
                        Expect.isNone retained.tokens "unusable tokens removed"
                        Expect.equal retained.clientId saved.clientId "registration survives")
                testCase "temporary refresh refusal preserves credentials and allows an explicit retry"
                <| fun () ->
                    withFile (fun path ->
                        let saved = registration (DateTimeOffset.UtcNow.AddMinutes -1.)
                        ChatGptCredentials.write path saved

                        let source =
                            ChatGptAuth.createSourceWith
                                (fun _ _ _ ->
                                    Task.FromResult(
                                        ChatGptAuth.Rejected(ProviderError.create ProviderErrorKind.Unavailable)
                                    ))
                                path
                            |> Option.get

                        try
                            source.authorize CancellationToken.None |> run |> ignore
                            failtest "Expected temporary refresh failure"
                        with ProviderErrors.Failure(error, execution, _) ->
                            Expect.equal
                                error.kind
                                ProviderErrorKind.Unavailable
                                "temporary errors do not become authentication failures"

                            Expect.equal execution ExecutionEvidence.NotStarted "inference was not submitted"

                        Expect.equal (ChatGptCredentials.read path) (Some saved) "credentials retained"
                        Expect.isFalse (File.Exists(path + ".refreshing")) "explicit refusal did not rotate")
                testCase "uncertain refresh cannot reuse a possibly consumed refresh token"
                <| fun () ->
                    withFile (fun path ->
                        ChatGptCredentials.write path (registration (DateTimeOffset.UtcNow.AddMinutes -1.))
                        let mutable count = 0

                        let source =
                            ChatGptAuth.createSourceWith
                                (fun _ _ _ ->
                                    count <- count + 1
                                    Task.FromException<ChatGptAuth.RefreshResult>(IOException "interrupted"))
                                path
                            |> Option.get

                        rejection (fun () -> source.authorize CancellationToken.None |> run |> ignore)
                        rejection (fun () -> source.authorize CancellationToken.None |> run |> ignore)
                        Expect.equal count 1 "uncertain rotation is fenced"

                        Expect.isSome
                            (ChatGptCredentials.read path |> Option.bind _.tokens)
                            "credentials preserved for recovery")
                testCase "running source cannot silently adopt a different account"
                <| fun () ->
                    withFile (fun path ->
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        ChatGptCredentials.write path saved

                        let source =
                            ChatGptAuth.createSourceWith (fun _ _ _ -> failtest "no refresh") path
                            |> Option.get

                        ChatGptCredentials.write path { saved with subject = "other" }
                        rejection (fun () -> source.authorize CancellationToken.None |> run |> ignore))
                testCase "credential format rejects Codex files and protects Unix permissions"
                <| fun () ->
                    withFile (fun path ->
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        ChatGptCredentials.write path saved
                        Expect.equal (ChatGptCredentials.read path).Value.clientId saved.clientId "round trip"

                        if not (OperatingSystem.IsWindows()) then
                            Expect.equal
                                (File.GetUnixFileMode path)
                                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                "owner-only file"

                        ChatGptCredentials.writeText path """{"auth_mode":"chatgpt","tokens":{}}"""
                        rejection (fun () -> ChatGptCredentials.read path |> ignore))
                testCase "Windows credentials block inherited readers and reject unsafe files and directories"
                <| fun () ->
                    if not (OperatingSystem.IsWindows()) then
                        skiptest "Windows ACL contract"

                    withFile (fun path ->
                        let parent = DirectoryInfo(Path.GetDirectoryName path |> nonNull)
                        let everyone = SecurityIdentifier(WellKnownSidType.WorldSid, null)
                        let directoryAcl = parent.GetAccessControl()

                        directoryAcl.AddAccessRule(
                            FileSystemAccessRule(
                                everyone,
                                FileSystemRights.ReadAndExecute,
                                InheritanceFlags.ObjectInherit ||| InheritanceFlags.ContainerInherit,
                                PropagationFlags.None,
                                AccessControlType.Allow
                            )
                        )

                        parent.SetAccessControl directoryAcl
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        // Both first creation and atomic replacement must ignore the parent's public read grant.
                        for access in [ "first"; "replacement" ] do
                            let value =
                                { saved with
                                    tokens =
                                        saved.tokens |> Option.map (fun token -> { token with accessToken = access }) }

                            ChatGptCredentials.write path value
                            Expect.equal (ChatGptCredentials.read path) (Some value) "private round trip"
                            let acl = FileInfo(path).GetAccessControl()
                            Expect.isTrue acl.AreAccessRulesProtected "inheritance disabled at creation"
                            use identity = WindowsIdentity.GetCurrent()

                            let rules =
                                acl.GetAccessRules(true, true, typeof<SecurityIdentifier>)
                                |> Seq.cast<FileSystemAccessRule>
                                |> Seq.toList

                            Expect.equal rules.Length 1 "only the account has a grant"

                            Expect.equal
                                rules.Head.IdentityReference
                                (identity.User |> nonNull :> IdentityReference)
                                "owner grant"

                        use held = ChatGptCredentials.acquire path CancellationToken.None |> run

                        Expect.isTrue (held.GetAccessControl().AreAccessRulesProtected) "lock created privately"

                        let exposed = FileInfo(path).GetAccessControl()

                        exposed.AddAccessRule(
                            FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Allow)
                        )

                        FileInfo(path).SetAccessControl exposed
                        rejection (fun () -> ChatGptCredentials.read path |> ignore)

                        directoryAcl.AddAccessRule(
                            FileSystemAccessRule(everyone, FileSystemRights.Write, AccessControlType.Allow)
                        )

                        parent.SetAccessControl directoryAcl
                        rejection (fun () -> ChatGptCredentials.write path saved))
                testCase "verified callback survives a failed browser reply and incomplete requests are ignored"
                <| fun () ->
                    let attempt = attempt "http://127.0.0.1:1455/auth/callback" None

                    let request =
                        "GET /auth/callback?state="
                        + attempt.state
                        + "&code=code&client_id=oaiapp_test HTTP/1.1\r\nHost: 127.0.0.1:1455\r\n\r\n"

                    let receive text ct =
                        use stream =
                            { new MemoryStream(Utf8.encode text) with
                                override _.WriteAsync(_: ReadOnlyMemory<byte>, _: CancellationToken) =
                                    ValueTask.FromException(IOException "browser disconnected") }

                        ChatGptLogin.receiveCallback
                            attempt
                            "127.0.0.1:1455"
                            "/continue/test"
                            "https://auth.openai.com"
                            stream
                            ct
                        |> run

                    Expect.equal
                        (receive request CancellationToken.None)
                        (Some(Ok("oaiapp_test", "code")))
                        "accepted code survives reply failure"

                    Expect.isNone
                        (receive (request.TrimEnd()) CancellationToken.None)
                        "EOF before complete headers is ignored"

                    use canceled = new CancellationTokenSource()
                    canceled.Cancel()

                    let canceledError =
                        Expect.throwsC (fun () -> receive request canceled.Token |> ignore) id

                    Expect.isTrue (canceledError :? OperationCanceledException) "caller cancellation still stops login"
                testCase "sign-out clears tokens after revocation failure and prevents new inference"
                <| fun () ->
                    withFile (fun path ->
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        ChatGptCredentials.write path saved

                        let source =
                            ChatGptAuth.createSourceWith (fun _ _ _ -> failtest "must not refresh after sign-out") path
                            |> Option.get

                        let mutable revocations = 0

                        let revoke registration refresh _ =
                            revocations <- revocations + 1
                            Expect.equal registration.clientId saved.clientId "revoke selected client"
                            Expect.equal refresh saved.tokens.Value.refreshToken.Value "revoke renewable session"
                            Task.FromException<bool>(IOException "offline")

                        let confirmed = ChatGptLogin.logoutWith revoke path CancellationToken.None |> run
                        Expect.isFalse confirmed "remote revocation was not confirmed"
                        Expect.equal revocations 1 "attempt before clearing local tokens"
                        let retained = ChatGptCredentials.read path |> Option.get
                        Expect.isNone retained.tokens "local tokens removed"
                        Expect.equal retained.clientId saved.clientId "registration retained for reauthorization"
                        rejection (fun () -> source.authorize CancellationToken.None |> run |> ignore))
                testCase "subscription configuration rejects private and custom endpoints"
                <| fun () ->
                    for endpoint in
                        [ "https://chatgpt.com/backend-api/codex"
                          "https://other.test/v1"
                          "http://api.openai.com/v1" ] do
                        let config =
                            JsonSerializer.Serialize
                                {| model =
                                    {| kind = "openai-chatgpt"
                                       model = "test"
                                       base_url = endpoint |} |}

                        Expect.isError (Config.parse config) "no subscription credentials sent to other endpoints" ] ]

let private browserLogin validIdentity idleConnection =
    withFile (fun path ->
        use rsa = RSA.Create 2048
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

        use handler =
            new System.Net.Http.HttpClientHandler(AllowAutoRedirect = false, UseProxy = false)

        use http = new System.Net.Http.HttpClient(handler)
        let mutable browserWork = Task.CompletedTask
        let mutable parameters = Map.empty<string, string>
        let mutable exchanges = 0
        let mutable acceptIdentity = validIdentity

        let services: ChatGptLogin.Services =
            { hostId = fun _ -> Task.FromResult "urn:uuid:fixture"
              signingKeys = fun _ -> Task.FromResult(keys rsa)
              openBrowser =
                fun localUrl ->
                    Expect.isTrue
                        (localUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))
                        "browser handoff is local"

                    Expect.isFalse (localUrl.Contains "id_token") "no credentials in displayed URL"

                    browserWork <-
                        task {
                            if idleConnection then
                                let local = Uri localUrl
                                use idle = new System.Net.Sockets.TcpClient()
                                do! idle.ConnectAsync(local.Host, local.Port, deadline.Token)
                                let buffer = Array.zeroCreate<byte> 1
                                let! count = idle.GetStream().ReadAsync(buffer.AsMemory(), deadline.Token)
                                Expect.equal count 0 "idle connection is closed without aborting login"

                            use! response = http.GetAsync(localUrl, deadline.Token)
                            Expect.equal (int response.StatusCode) 302 "local handoff redirects to issuer"
                            let location = response.Headers.Location |> nonNull
                            Expect.equal location.Host "auth.openai.com" "trusted issuer"

                            parameters <-
                                location.Query.TrimStart('?').Split('&')
                                |> Array.map (fun pair ->
                                    let values = pair.Split('=', 2) in values[0], Uri.UnescapeDataString values[1])
                                |> Map.ofArray

                            let callbackUrl = parameters["redirect_uri"]

                            use! invalid =
                                http.GetAsync(
                                    callbackUrl + "?state=wrong&code=never-redeem&client_id=oaiapp_test",
                                    deadline.Token
                                )

                            Expect.equal (int invalid.StatusCode) 400 "wrong state rejected without stopping listener"

                            use! completed =
                                http.GetAsync(
                                    callbackUrl
                                    + "?state="
                                    + parameters["state"]
                                    + "&code=fixture-code&client_id=oaiapp_test",
                                    deadline.Token
                                )

                            Expect.equal (int completed.StatusCode) 200 "verified callback accepted"
                        }
              grant =
                fun fields _ ->
                    exchanges <- exchanges + 1
                    let fields = Map.ofList fields
                    Expect.equal fields["client_id"] "oaiapp_test" "issued client, never dynamic entrypoint"
                    Expect.equal fields["code"] "fixture-code" "unverified code was not exchanged"
                    Expect.equal fields["redirect_uri"] parameters["redirect_uri"] "exact redirect reused"

                    Expect.equal
                        (SHA256.HashData(Utf8.encode fields["code_verifier"]) |> base64)
                        parameters["code_challenge"]
                        "verifier belongs to this attempt"

                    let identity = claims (DateTimeOffset.UtcNow.ToUnixTimeSeconds())

                    identity["nonce"] <-
                        System.Text.Json.Nodes.JsonValue.Create(
                            if acceptIdentity then parameters["nonce"] else "wrong"
                        )

                    let token = sign rsa (identity.ToJsonString())

                    Task.FromResult(
                        Granted(
                            objectOf (
                                JsonSerializer.Serialize
                                    {| access_token = "new-access"
                                       refresh_token = "new-refresh"
                                       id_token = token
                                       token_type = "Bearer"
                                       expires_in = 3600
                                       scope = scopes |}
                            )
                        )
                    ) }

        let login = ChatGptLogin.loginWith services path false deadline.Token

        if validIdentity then
            let saved = run login
            Expect.equal saved.subject "subject" "verified account"

            Expect.equal
                (ChatGptCredentials.read path |> Option.get).tokens.Value.accessToken
                "new-access"
                "saved only after verification"

            Expect.isFalse (File.Exists(path + ".pending-client")) "pending registration committed"
        else
            rejection (fun () -> run login |> ignore)
            Expect.isNone (ChatGptCredentials.read path) "invalid identity cannot create credentials"

            Expect.equal
                (File.ReadAllText(path + ".pending-client"))
                "oaiapp_test"
                "issued registration retained for reauthorization"

        browserWork.GetAwaiter().GetResult()
        Expect.equal exchanges 1 "exactly one verified code exchange"

        if not validIdentity then
            acceptIdentity <- true
            let recovered = ChatGptLogin.loginWith services path false deadline.Token |> run
            browserWork.GetAwaiter().GetResult()
            Expect.equal parameters["client_id"] "oaiapp_test" "retry reuses issued client"
            Expect.isFalse (parameters.ContainsKey "agent_name_hint") "retry is not a new registration"
            Expect.equal recovered.subject "subject" "retry validates identity before commit"
            Expect.equal exchanges 2 "one exchange per attempt")

let tests =
    testList
        "subscription"
        [ unitTests
          testList
              "integration"
              [ testCase "SIWC loopback login exchanges the verified code and saves the verified identity" (fun () ->
                    browserLogin true false)
                testCase "SIWC login cannot save credentials when the returned nonce does not match" (fun () ->
                    browserLogin false false)
                testCase "SIWC loopback login survives an idle connection timeout" (fun () -> browserLogin true true) ] ]
