module Galatea.App.ChatGptAuthTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Backend
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Transport
open Galatea.Protocol
open Expecto
open ChatGptOAuth

let private registration (expires: DateTimeOffset) : Registration =
    {
        clientId = "oaiapp_test"
        subject = "subject"
        email = Some "person@example.test"
        tokens =
            Some
                {
                    accessToken = "access"
                    refreshToken = Some "refresh"
                    idToken = "id"
                    expiresAt = DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds())
                    scopes = [ permission ]
                }
    }

let private withFileAsync action =
    task {
        let directory =
            Path.Combine(Path.GetTempPath(), "galatea-siwc-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory(
            directory,
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )
        |> ignore

        try
            return! action (Path.Combine(directory, "auth.json"))
        finally
            Directory.Delete(directory, true)

    }

let private run (work: Task<'a>) = task { return! work }

let private rejection action =
    Expect.throws action "invalid authorization must be rejected"

let private canListDirectory path =
    try
        Directory.GetFiles path |> ignore
        true
    with :? UnauthorizedAccessException ->
        false

let private rejectionAsync action =
    Expect.throwsAsync (fun () -> action () |> Async.AwaitTask) "invalid authorization must be rejected"
    |> Async.StartAsTask

let private valid outcome =
    outcome
    |> Result.defaultWith (fun reason -> failtestf "unexpected error: %O" reason)

let private objectOf raw = ChatGptOAuth.objectOf raw |> valid

let private createSourceWith refresh path =
    ChatGptAuth.createSourceWith refresh path |> orRaise

let private authorize (source: ChatGptAuth.Source) cancellation =
    task {
        let! outcome = source.authorize cancellation
        return orRaise outcome
    }

let private keys (rsa: RSA) =
    let key = rsa.ExportParameters false

    TestJson.text (
        TestJson.objectValue
            [
                "keys",
                box (
                    [|
                        (TestJson.objectValue
                            [
                                "kty", box ("RSA")
                                "kid", box ("test")
                                "alg", box ("RS256")
                                "n", box (base64 (nonNull key.Modulus))
                                "e", box (base64 (nonNull key.Exponent))
                            ])
                    |]
                )
            ]
    )
    |> objectOf

let private claims now =
    TestJson.text (
        TestJson.objectValue
            [
                "iss", box (issuer)
                "sub", box ("subject")
                "aud", box ([| "oaiapp_test" |])
                "nonce", box ("nonce")
                "email", box ("person@example.test")
                "iat", box (now)
                "exp", box (now + 3600L)
            ]
    )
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
        [
            testList
                "unit"
                [
                    testCaseTask "OAuth transport failures distinguish unsent and uncertain rotating grants"
                    <| fun () ->
                        task {
                            for sent in [ false; true ] do
                                use handler =
                                    { new HttpMessageHandler() with
                                        override _.SendAsync(request, _) =
                                            task {
                                                if sent && not (isNull request.Content) then
                                                    do! (request.Content |> nonNull).CopyToAsync(Stream.Null)

                                                return
                                                    raise (
                                                        Net.Sockets.SocketException(
                                                            int Net.Sockets.SocketError.ConnectionReset
                                                        )
                                                    )
                                            }
                                    }

                                use client = new HttpClient(handler)

                                let! outcome =
                                    ChatGptOAuth.grantUsing client [ "refresh_token", "secret" ] CancellationToken.None

                                match sent, outcome with
                                | false, ChatGptOAuth.NotSent _
                                | true, ChatGptOAuth.Uncertain _ -> ()
                                | _ -> failtestf "Unexpected grant classification: %O" outcome

                                let! discovery =
                                    ChatGptOAuth.getJsonUsing
                                        client
                                        []
                                        None
                                        "https://example.test/keys"
                                        CancellationToken.None

                                Expect.isError discovery "discovery transport failure is a Result"
                        }

                    testCaseTask "OAuth response read failures leave a rotating grant uncertain"
                    <| fun () ->
                        task {
                            use handler =
                                { new HttpMessageHandler() with
                                    override _.SendAsync(request, _) =
                                        task {
                                            do! (request.Content |> nonNull).CopyToAsync(Stream.Null)

                                            let content =
                                                { new HttpContent() with
                                                    override _.SerializeToStreamAsync(_, _) =
                                                        Task.FromException(IOException "read failed")

                                                    override _.TryComputeLength(length) =
                                                        length <- 0L
                                                        false
                                                }

                                            return new HttpResponseMessage(HttpStatusCode.OK, Content = content)
                                        }
                                }

                            use client = new HttpClient(handler)

                            let! outcome =
                                ChatGptOAuth.grantUsing client [ "refresh_token", "secret" ] CancellationToken.None

                            match outcome with
                            | ChatGptOAuth.Uncertain error ->
                                Expect.isFalse (error.message.Contains "secret") "no credential disclosure"
                            | other -> failtestf "Expected uncertain grant, got %O" other
                        }

                    testCaseTask "refresh cannot send until its journal has been published"
                    <| fun () ->
                        withFileAsync (fun path ->
                            task {
                                let expired = registration (DateTimeOffset.UtcNow.AddHours -1.)
                                ChatGptCredentials.write path expired

                                let source =
                                    createSourceWith
                                        (fun _ _ _ -> failtest "refresh started before journal publication")
                                        path
                                    |> Option.get

                                Directory.CreateDirectory(path + ".refreshing") |> ignore
                                let! result = source.authorize CancellationToken.None
                                Expect.isError result "failed journal publication"
                                Expect.equal (ChatGptCredentials.read path) (Some expired) "stored grant intact"

                                Expect.isEmpty
                                    (Directory.GetFiles(Path.GetDirectoryName path |> nonNull, "*.galatea.tmp"))
                                    "failed publication cleaned up"
                            })

                    testCaseTask "a permanent credential lock I/O failure returns immediately"
                    <| fun () ->
                        withFileAsync (fun path ->
                            task {
                                // The registration fits NAME_MAX, but the lock suffix does not.
                                let longPath = Path.Combine(Path.GetDirectoryName path |> nonNull, String('a', 254))
                                use watchdog = new CancellationTokenSource(TimeSpan.FromSeconds 2.)
                                let! result = ChatGptCredentials.tryAcquire longPath watchdog.Token

                                match result with
                                | Error(error, _) -> Expect.stringContains error.message "storage" "storage failure"
                                | Ok held ->
                                    held.Dispose()
                                    failtest "invalid lock path accepted"
                            })

                    testCaseTask "revocation cancellation interrupts retry backoff and clears local tokens"
                    <| fun () ->
                        withFileAsync (fun path ->
                            task {
                                let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                                ChatGptCredentials.write path saved
                                use cancellation = new CancellationTokenSource()

                                let discovery _ _ =
                                    Task.FromResult(
                                        Ok(
                                            TestJson.element (
                                                TestJson.objectValue
                                                    [
                                                        "issuer", box (issuer)
                                                        "revocation_endpoint", box (issuer + "/revoke")
                                                    ]
                                            )
                                        )
                                    )

                                let send _ _ =
                                    cancellation.Cancel()
                                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))

                                let mutable interrupted = false

                                let revoke registration refresh token =
                                    task {
                                        try
                                            return! ChatGptLogin.revokeWith discovery send registration refresh token
                                        with :? OperationCanceledException ->
                                            interrupted <- true
                                            return false
                                    }

                                let! confirmed = ChatGptLogin.logoutWith revoke path cancellation.Token
                                Expect.isTrue interrupted "the backoff observes cancellation"
                                Expect.isFalse confirmed "remote revocation unconfirmed"
                                Expect.isNone (ChatGptCredentials.read path).Value.tokens "local credentials cleared"
                            })

                    testCaseTask "credential and lock creation stay private and require a readable sync directory"
                    <| fun () ->
                        withFileAsync (fun path ->
                            task {
                                let parent = Path.Combine(Path.GetDirectoryName(path) |> nonNull, "one", "two")
                                let file = Path.Combine(parent, "registration.json")
                                use! held = ChatGptCredentials.acquire file CancellationToken.None
                                ChatGptCredentials.writeText file "first"
                                Expect.equal (int (File.GetUnixFileMode file)) 0o600 "registration mode"
                                Expect.equal (int (File.GetUnixFileMode held.SafeFileHandle)) 0o600 "lock mode"
                                File.SetUnixFileMode(parent, enum 0o300)

                                try
                                    if not (canListDirectory parent) then
                                        Expect.throwsT<UnauthorizedAccessException>
                                            (fun () -> ChatGptCredentials.writeText file "second")
                                            "strict replacement requires directory sync"

                                        Expect.equal (File.ReadAllText file) "first" "previous credentials remain"
                                finally
                                    File.SetUnixFileMode(parent, enum 0o700)
                            })

                    testCase "credential write retries sync the new directory entry in a write-only ancestor"
                    <| fun () ->
                        Fixtures.withDirectorySync "credential-retry" (fun root ->
                            let drop = Directory.CreateDirectory(Path.Combine(root, "drop")).FullName
                            let parent = Path.Combine(drop, "private")
                            let path = Path.Combine(parent, "auth.json")
                            File.SetUnixFileMode(drop, enum 0o300)

                            try
                                if not (canListDirectory drop) then
                                    for attempt in 1..2 do
                                        Expect.throwsT<UnauthorizedAccessException>
                                            (fun () -> ChatGptCredentials.writeText path "value")
                                            $"credential write {attempt} must fail"

                                    Expect.isFalse (Directory.Exists parent) "the unsynced directory was removed"
                            finally
                                File.SetUnixFileMode(drop, enum 0o700)

                            ChatGptCredentials.writeText path "value"
                            Expect.equal (ChatGptCredentials.readText path) "value" "retry after restoring read access")

                    testCaseTask "unsafe ChatGPT lock files return an authorization refusal"
                    <| fun () ->
                        withFileAsync (fun path ->
                            task {
                                ChatGptCredentials.write path (registration (DateTimeOffset.UtcNow.AddHours 1.))

                                let source =
                                    createSourceWith (fun _ _ _ -> failtest "no refresh") path |> Option.get

                                File.CreateSymbolicLink(path + ".lock", path) |> ignore
                                let! result = source.authorize CancellationToken.None
                                Expect.isError result "credential boundary failure is returned"
                            })

                    testCase "command validation returns refusals before authentication starts"
                    <| fun () ->
                        Expect.equal
                            (AuthCommands.run "unknown" None)
                            (Error "Unknown authentication action. Run galatea auth --help for available commands.")
                            "unknown action is an expected input error"

                        Expect.equal
                            (AuthCommands.run "status" (Some "relative-auth.json"))
                            (Error "Authentication file must be absolute.")
                            "a relative registration path cannot start authentication"
                    testCase "dynamic registration uses fresh PKCE, consent scopes and the issued callback client"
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
                            |> valid

                        Expect.equal (client, code) ("oaiapp_issued", "code") "issued client is used for code exchange"

                        for query in
                            [
                                "?state=wrong&code=code&client_id=oaiapp_issued"
                                "?state=" + first.state + "&code=code"
                                "?state="
                                + first.state
                                + "&state="
                                + first.state
                                + "&code=code&client_id=oaiapp_x"
                            ] do
                            Expect.isError (callback first query) "invalid callback"

                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        let returning = attempt first.redirectUri (Some saved)

                        let returningUrl =
                            authorizationUrl "urn:uuid:test" false returning |> Uri.UnescapeDataString

                        Expect.stringContains returningUrl "client_id=oaiapp_test" "reuse registration"
                        Expect.isFalse (returningUrl.Contains "agent_name_hint") "name only on registration"
                        Expect.stringContains returningUrl "id_token_hint=id" "hint follows selected account"

                        Expect.equal
                            (callback returning ("?state=" + returning.state + "&code=code") |> valid |> fst)
                            saved.clientId
                            "callback may omit saved client"

                        Expect.isError
                            (callback returning ("?state=" + returning.state + "&code=code&client_id=other"))
                            "callback cannot switch registration"

                        Expect.equal
                            (callback first ("?state=" + first.state + "&error=access_denied"))
                            (Error ConsentDenied)
                            "denial stops verified attempt"
                    testCaseTask "OIDC validates signature, issuer, audience, lifetime, nonce and subject"
                    <| fun () ->
                        task {
                            use rsa = RSA.Create 2048
                            let jwks = keys rsa
                            let now = DateTimeOffset.UtcNow
                            let seconds = now.ToUnixTimeSeconds()
                            let original = claims seconds

                            let verify body =
                                verifyIdentity jwks "oaiapp_test" (Some "nonce") now (sign rsa body)

                            let! verified = verify (original.ToJsonString())
                            Expect.equal (valid verified).subject "subject" "verified identity"

                            for field, value in
                                [
                                    "iss", "\"https://other.test\""
                                    "aud", "[\"other\"]"
                                    "aud", "[false]"
                                    "aud", "[\"oaiapp_test\",\"other\"]"
                                    "aud", "\"oaiapp_test/\""
                                    "azp", "\"other\""
                                    "exp", string (seconds - 5L)
                                    "exp", "\"not a timestamp\""
                                    "iat", string (seconds + 6L)
                                    "nbf", string (seconds + 6L)
                                    "nonce", "\"other\""
                                    "sub", "\"\""
                                ] do
                                let altered = original.DeepClone()
                                altered[field] <- System.Text.Json.Nodes.JsonNode.Parse value
                                let! invalid = verify (altered.ToJsonString())
                                Expect.isError invalid ("invalid " + field)

                            use other = RSA.Create 2048
                            let body = original.ToJsonString()
                            let! wrongSignature = verifyIdentity jwks "oaiapp_test" None now (sign other body)
                            Expect.isError wrongSignature "wrong signing key"

                            let! duplicated = verify (body.Replace("\"sub\":", "\"sub\":\"duplicate\",\"sub\":"))
                            Expect.isError duplicated "duplicate claim"

                            let! unsigned =
                                verifyIdentity
                                    jwks
                                    "oaiapp_test"
                                    None
                                    now
                                    ("eyJhbGciOiJub25lIn0." + base64 (Utf8.encode body) + ".")

                            Expect.isError unsigned "unsigned token"
                        }
                    testCaseTask "OIDC accepts ES256 and rejects ambiguous or ineligible signing keys"
                    <| fun () ->
                        task {
                            use ec = ECDsa.Create ECCurve.NamedCurves.nistP256
                            let point = ec.ExportParameters(false).Q

                            let key =
                                (TestJson.objectValue
                                    [
                                        "kty", box ("EC")
                                        "kid", box ("ec")
                                        "alg", box ("ES256")
                                        "use", box ("sig")
                                        "crv", box ("P-256")
                                        "x", box (base64 (nonNull point.X))
                                        "y", box (base64 (nonNull point.Y))
                                    ])

                            let keySet values =
                                TestJson.text (TestJson.objectValue [ "keys", box (values) ]) |> objectOf

                            let now = DateTimeOffset.UtcNow

                            let payload =
                                claims (now.ToUnixTimeSeconds()) |> _.ToJsonString() |> Utf8.encode |> base64

                            let verify jwks header =
                                let input = base64 (Utf8.encode header) + "." + payload
                                let signature = ec.SignData(Utf8.encode input, HashAlgorithmName.SHA256)
                                verifyIdentity jwks "oaiapp_test" (Some "nonce") now (input + "." + base64 signature)

                            let header = """{"alg":"ES256","kid":"ec"}"""
                            let! verified = verify (keySet [ key ]) header
                            Expect.isOk verified "P-256 verifies an ES256 signature"
                            let! ambiguous = verify (keySet [ key; key ]) header
                            Expect.isError ambiguous "duplicate key IDs are ambiguous"
                            let! critical = verify (keySet [ key ]) """{"alg":"ES256","kid":"ec","crit":null}"""
                            Expect.isError critical "any crit member is unsupported"

                            let! misuse =
                                verify (keySet [ (TestJson.overlay key [ "use", box ("enc") ]) ]) header

                            Expect.isError misuse "an encryption key cannot sign"

                            let! mismatch =
                                verify (keySet [ (TestJson.overlay key [ "alg", box ("ES384") ]) ]) header

                            Expect.isError mismatch "the key algorithm must match the token"
                            let! malformed = verify (objectOf """{"keys":[false]}""") header
                            Expect.isError malformed "malformed JWKS returns a refusal"

                            use small = RSA.Create 1024

                            let! weak =
                                verifyIdentity
                                    (keys small)
                                    "oaiapp_test"
                                    None
                                    now
                                    (sign small ((claims (now.ToUnixTimeSeconds())).ToJsonString()))

                            Expect.isError weak "RSA keys must be at least 2,048 bits"
                        }
                    testCaseTask "missing plan consent retains identity but cannot authorize inference"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)

                                        ChatGptCredentials.write
                                            path
                                            { saved with
                                                tokens =
                                                    saved.tokens
                                                    |> Option.map (fun token -> { token with scopes = [ "openid" ] })
                                            }

                                        let source =
                                            createSourceWith (fun _ _ _ -> failtest "must not refresh") path
                                            |> Option.get

                                        do!
                                            rejectionAsync (fun () ->
                                                task {
                                                    let! _ = authorize source CancellationToken.None
                                                    return ()
                                                })


                                        return
                                            Expect.equal
                                                (ChatGptCredentials.read path |> Option.get).subject
                                                saved.subject
                                                "identity retained"
                                    })

                        }
                    testCaseTask
                        "model discovery stops waiting while the rotating refresh still holds the lock and saves"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        ChatGptCredentials.write
                                            path
                                            (registration (DateTimeOffset.UtcNow.AddMinutes -1.))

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
                                                do! release.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                                return
                                                    ChatGptAuth.Refreshed
                                                        { current with
                                                            accessToken = "replacement"
                                                            refreshToken = Some "rotated"
                                                            expiresAt = DateTimeOffset.UtcNow.AddHours 1.
                                                        }
                                            }

                                        let lifetime = ChatGptAuth.AuthorizationLifetime()

                                        let create () =
                                            ChatGptAuth.createTrackedSourceWith lifetime refresh path
                                            |> orRaise
                                            |> Option.get

                                        let one = create ()
                                        let two = create ()

                                        let first =
                                            ChatGptLogin.queryModelsWith
                                                (fun _ _ _ _ -> failtest "cancelled discovery never sends GET")
                                                one
                                                cancellation.Token

                                        let! awaited1 =
                                            Galatea.TestSupport.TestWait.ForTask(entered.Task, TimeSpan.FromSeconds 5.)

                                        awaited1 |> fun result -> Expect.isTrue result "refresh entered"
                                        cancellation.Cancel()
                                        let draining = lifetime.Drain()
                                        let second = authorize two CancellationToken.None

                                        try
                                            do!
                                                Galatea.TestSupport.throwsTask<OperationCanceledException>
                                                    (fun () ->
                                                        task {
                                                            let! _ = first.WaitAsync(TimeSpan.FromSeconds 2.)
                                                            return ()
                                                        })
                                                    "discovery cancels before refresh is released"

                                            Expect.isTrue
                                                (File.Exists(path + ".refreshing"))
                                                "refresh still in progress"

                                            Expect.isFalse
                                                second.IsCompleted
                                                "a second caller still waits for the lock"

                                            Expect.isFalse
                                                draining.IsCompleted
                                                "Host shutdown still waits for the transaction"
                                        finally
                                            release.SetResult()

                                        let! authorization = second.WaitAsync(TimeSpan.FromSeconds 5.)
                                        do! draining.WaitAsync(TimeSpan.FromSeconds 5.)
                                        Expect.equal count 1 "one rotating exchange"

                                        Expect.equal
                                            authorization
                                            [ "Authorization", "Bearer replacement" ]
                                            "replacement shared without private headers"

                                        let persisted = ChatGptCredentials.read path |> Option.get

                                        Expect.equal
                                            persisted.tokens.Value.refreshToken
                                            (Some "rotated")
                                            "rotation durable"

                                        return
                                            Expect.isFalse
                                                (File.Exists(path + ".refreshing"))
                                                "journal cleared after persistence"
                                    })

                        }
                    testCaseTask "invalid refresh clears tokens but preserves the registered account"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        let saved = registration (DateTimeOffset.UtcNow.AddMinutes -1.)
                                        ChatGptCredentials.write path saved

                                        let source =
                                            createSourceWith
                                                (fun _ _ _ ->
                                                    Task.FromResult(
                                                        ChatGptAuth.Rejected(
                                                            {
                                                                kind = Galatea.Agent.ProviderErrorKind.Authentication
                                                                message = "refused"
                                                                started = false
                                                                retryAfter = None
                                                            },
                                                            Some "invalid_grant"
                                                        )
                                                    ))
                                                path
                                            |> Option.get

                                        do!
                                            rejectionAsync (fun () ->
                                                task {
                                                    let! _ = authorize source CancellationToken.None
                                                    return ()
                                                })

                                        let retained = ChatGptCredentials.read path |> Option.get
                                        Expect.isNone retained.tokens "unusable tokens removed"
                                        return Expect.equal retained.clientId saved.clientId "registration survives"
                                    })

                        }
                    testCaseTask "uncertain HTTP refresh statuses preserve the rotating-token safety marker"
                    <| fun () ->
                        task {
                            for status in
                                [
                                    HttpStatusCode.RequestTimeout
                                    HttpStatusCode.TooManyRequests
                                    HttpStatusCode.InternalServerError
                                    HttpStatusCode.ServiceUnavailable
                                    HttpStatusCode.BadRequest
                                    HttpStatusCode.Unauthorized
                                    HttpStatusCode.Forbidden
                                ] do
                                do!
                                    withFileAsync (fun path ->
                                        task {
                                            ChatGptCredentials.write
                                                path
                                                (registration (DateTimeOffset.UtcNow.AddMinutes -1.))

                                            use handler =
                                                { new HttpMessageHandler() with
                                                    override _.SendAsync(request, _) =
                                                        task {
                                                            do! (request.Content |> nonNull).CopyToAsync(Stream.Null)

                                                            return
                                                                new HttpResponseMessage(
                                                                    status,
                                                                    Content =
                                                                        new StringContent(
                                                                            "{\"error\":\"invalid_grant\"}"
                                                                        )
                                                                )
                                                        }
                                                }

                                            use client = new HttpClient(handler)
                                            let mutable attempts = 0

                                            let refresh _ _ token =
                                                task {
                                                    attempts <- attempts + 1

                                                    match!
                                                        ChatGptOAuth.grantUsing
                                                            client
                                                            [ "refresh_token", "secret" ]
                                                            token
                                                    with
                                                    | ChatGptOAuth.Uncertain error ->
                                                        return ChatGptAuth.Uncertain(error, None)
                                                    | ChatGptOAuth.Rejected(error, code) ->
                                                        return ChatGptAuth.Rejected(error, code)
                                                    | other -> return failtestf "Unexpected grant: %O" other
                                                }

                                            let source = createSourceWith refresh path |> Option.get
                                            let! authorization = source.authorize CancellationToken.None
                                            Expect.isError authorization "failed refresh returns an error"

                                            let uncertain =
                                                status = HttpStatusCode.RequestTimeout
                                                || status = HttpStatusCode.TooManyRequests
                                                || int status >= 500

                                            Expect.equal
                                                (File.Exists(path + ".refreshing"))
                                                uncertain
                                                "only uncertain grants retain the safety fence"

                                            if uncertain then
                                                let! second = source.authorize CancellationToken.None

                                                Expect.isError
                                                    second
                                                    "a possibly consumed refresh token cannot be reused"

                                                Expect.equal attempts 1 "safety marker prevents a second grant"
                                        })
                        }

                    testCaseTask "temporary refresh refusal preserves credentials and allows an explicit retry"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        let saved = registration (DateTimeOffset.UtcNow.AddMinutes -1.)
                                        ChatGptCredentials.write path saved

                                        let source =
                                            createSourceWith
                                                (fun _ _ _ ->
                                                    Task.FromResult(
                                                        ChatGptAuth.Rejected(
                                                            {
                                                                kind = Galatea.Agent.ProviderErrorKind.Unavailable
                                                                message = "unavailable"
                                                                started = false
                                                                retryAfter = None
                                                            },
                                                            None
                                                        )
                                                    ))
                                                path
                                            |> Option.get

                                        try
                                            let! awaited6 = authorize source CancellationToken.None |> run
                                            awaited6 |> ignore
                                            failtest "Expected temporary refresh failure"
                                        with ProviderErrors.Failure(error, _) ->
                                            Expect.equal
                                                error.kind
                                                Galatea.Agent.ProviderErrorKind.Unavailable
                                                "temporary errors do not become authentication failures"

                                            Expect.isFalse error.started "inference was not submitted"

                                        Expect.equal (ChatGptCredentials.read path) (Some saved) "credentials retained"

                                        return
                                            Expect.isFalse
                                                (File.Exists(path + ".refreshing"))
                                                "explicit refusal did not rotate"
                                    })

                        }
                    testCaseTask "uncertain refresh cannot reuse a possibly consumed refresh token"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        ChatGptCredentials.write
                                            path
                                            (registration (DateTimeOffset.UtcNow.AddMinutes -1.))

                                        let mutable count = 0

                                        let source =
                                            createSourceWith
                                                (fun _ _ _ ->
                                                    count <- count + 1

                                                    Task.FromException<ChatGptAuth.RefreshResult>(
                                                        IOException "interrupted"
                                                    ))
                                                path
                                            |> Option.get

                                        do!
                                            rejectionAsync (fun () ->
                                                task {
                                                    let! _ = authorize source CancellationToken.None
                                                    return ()
                                                })


                                        do!
                                            rejectionAsync (fun () ->
                                                task {
                                                    let! _ = authorize source CancellationToken.None
                                                    return ()
                                                })

                                        Expect.equal count 1 "uncertain rotation is fenced"

                                        return
                                            Expect.isSome
                                                (ChatGptCredentials.read path |> Option.bind _.tokens)
                                                "credentials preserved for recovery"
                                    })

                        }
                    testCaseTask "refresh that fails before sending clears the marker and permits a retry"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        let saved = registration (DateTimeOffset.UtcNow.AddMinutes -1.)
                                        ChatGptCredentials.write path saved
                                        let mutable count = 0

                                        let source =
                                            createSourceWith
                                                (fun _ _ _ ->
                                                    count <- count + 1

                                                    Task.FromResult(
                                                        ChatGptAuth.NotSent(
                                                            ProviderErrors.notSentError (
                                                                Net.Http.HttpRequestException "name resolution failed"
                                                            )
                                                        )
                                                    ))
                                                path
                                            |> Option.get

                                        for _ in 1..2 do
                                            try
                                                let! awaited = authorize source CancellationToken.None |> run
                                                awaited |> ignore
                                                failtest "Expected refresh transport failure"
                                            with ProviderErrors.Failure(error, _) ->
                                                Expect.equal
                                                    error.kind
                                                    Galatea.Agent.ProviderErrorKind.Unavailable
                                                    "transport failure"

                                                Expect.isFalse error.started "inference not submitted"

                                            Expect.isFalse (File.Exists(path + ".refreshing")) "no uncertain grant"

                                        Expect.equal count 2 "the unsent grant can be retried"

                                        return
                                            Expect.equal
                                                (ChatGptCredentials.read path)
                                                (Some saved)
                                                "credentials retained"
                                    })
                        }
                    testCaseTask "a token grant cancelled before sending reports that it was not sent"
                    <| fun () ->
                        task {
                            use cancelled = new CancellationTokenSource()
                            cancelled.Cancel()

                            match!
                                grant [ "grant_type", "refresh_token"; "refresh_token", "secret" ] cancelled.Token
                            with
                            | NotSent error when not error.started -> ()
                            | other -> failtestf "Expected an unsent grant, got %O" other
                        }
                    testCaseTask "running source cannot silently adopt a different account"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                                        ChatGptCredentials.write path saved

                                        let source =
                                            createSourceWith (fun _ _ _ -> failtest "no refresh") path |> Option.get

                                        ChatGptCredentials.write path { saved with subject = "other" }

                                        return!
                                            rejectionAsync (fun () ->
                                                task {
                                                    let! _ = authorize source CancellationToken.None
                                                    return ()
                                                })

                                    })

                        }
                    testCaseTask "credential format rejects Codex files and protects Unix permissions"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                                        ChatGptCredentials.write path saved

                                        Expect.equal
                                            (ChatGptCredentials.read path).Value.clientId
                                            saved.clientId
                                            "round trip"

                                        Expect.equal
                                            (File.GetUnixFileMode path)
                                            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                            "owner-only file"

                                        ChatGptCredentials.writeText path """{"auth_mode":"chatgpt","tokens":{}}"""
                                        return rejection (fun () -> ChatGptCredentials.read path |> ignore)
                                    })

                        }
                    testCaseTask "verified callback survives a failed browser reply and incomplete requests are ignored"
                    <| fun () ->
                        task {
                            let attempt = attempt "http://127.0.0.1:1455/auth/callback" None

                            let request =
                                "GET /auth/callback?state="
                                + attempt.state
                                + "&code=code&client_id=oaiapp_test HTTP/1.1\r\nHost: 127.0.0.1:1455\r\n\r\n"

                            let receive maxRead text ct =
                                task {
                                    use stream =
                                        { new MemoryStream(Utf8.encode text) with
                                            override this.ReadAsync
                                                (buffer: Memory<byte>, cancellation: CancellationToken)
                                                =
                                                base.ReadAsync(buffer.Slice(0, min maxRead buffer.Length), cancellation)

                                            override _.WriteAsync(_: ReadOnlyMemory<byte>, _: CancellationToken) =
                                                ValueTask.FromException(IOException "browser disconnected")
                                        }

                                    return!
                                        ChatGptLogin.receiveCallback
                                            attempt
                                            "127.0.0.1:1455"
                                            "/continue/test"
                                            "https://auth.openai.com"
                                            stream
                                            ct
                                        |> run

                                }

                            let! awaited17 = receive (request.Length - 1) request CancellationToken.None

                            Expect.equal
                                (awaited17)
                                (Some(Ok("oaiapp_test", "code")))
                                "a split header terminator is recognized and accepted code survives reply failure"

                            let! awaited18 = receive Int32.MaxValue (request.TrimEnd()) CancellationToken.None
                            Expect.isNone (awaited18) "EOF before complete headers is ignored"

                            let padding = request.Substring(0, request.Length - 2) + "X-Padding: "
                            let fill = String('a', 16 * 1024 - padding.Length - 4)
                            let exact = padding + fill + "\r\n\r\n"
                            let! limit = receive Int32.MaxValue (exact + "extra bytes") CancellationToken.None
                            Expect.equal limit (Some(Ok("oaiapp_test", "code"))) "accepts headers ending at 16 KiB"

                            let! tooLarge =
                                receive Int32.MaxValue (padding + fill + "a\r\n\r\n") CancellationToken.None

                            Expect.isNone tooLarge "rejects headers ending beyond 16 KiB"

                            use canceled = new CancellationTokenSource()
                            canceled.Cancel()

                            do!
                                (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                    (fun () ->
                                        task {
                                            let! _ = receive Int32.MaxValue request canceled.Token
                                            return ()
                                        })
                                    "caller cancellation still stops login")
                        }
                    testCase "OAuth refusals share provider diagnostics and retry delays"
                    <| fun () ->
                        use response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        response.Headers.Add("x-request-id", "oauth_request")
                        response.Headers.Add("Retry-After", "5")
                        response.Headers.Add("retry-after-ms", "1250")

                        let error, code = ProviderErrors.oauthError response "slow_down"
                        Expect.equal code (Some "slow_down") "OAuth code"
                        Expect.equal error.kind Galatea.Agent.ProviderErrorKind.RateLimit "rate limit"

                        Expect.equal
                            error.retryAfter
                            (Some(TimeSpan.FromMilliseconds 1250.))
                            "milliseconds take precedence"

                        Expect.stringContains error.message "request_id=oauth_request" "header request ID"
                        Expect.stringContains error.message "code=slow_down" "safe native code"
                        Expect.isFalse error.started "grant was refused"

                    testCaseTask "sign-out clears tokens after revocation failure and prevents new inference"
                    <| fun () ->
                        task {
                            do!
                                withFileAsync (fun path ->
                                    task {
                                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                                        ChatGptCredentials.write path saved

                                        let source =
                                            createSourceWith
                                                (fun _ _ _ -> failtest "must not refresh after sign-out")
                                                path
                                            |> Option.get

                                        let mutable revocations = 0

                                        let revoke registration refresh _ =
                                            revocations <- revocations + 1
                                            Expect.equal registration.clientId saved.clientId "revoke selected client"

                                            Expect.equal
                                                refresh
                                                saved.tokens.Value.refreshToken.Value
                                                "revoke renewable session"

                                            Task.FromException<bool>(IOException "offline")

                                        let! confirmed =
                                            ChatGptLogin.logoutWith revoke path CancellationToken.None |> run

                                        Expect.isFalse confirmed "remote revocation was not confirmed"
                                        Expect.equal revocations 1 "attempt before clearing local tokens"
                                        let retained = ChatGptCredentials.read path |> Option.get
                                        Expect.isNone retained.tokens "local tokens removed"

                                        Expect.equal
                                            retained.clientId
                                            saved.clientId
                                            "registration retained for reauthorization"

                                        return!
                                            rejectionAsync (fun () ->
                                                task {
                                                    let! _ = authorize source CancellationToken.None
                                                    return ()
                                                })

                                    })

                        }
                    testCase "subscription configuration rejects private and custom endpoints"
                    <| fun () ->
                        let parse endpoint =
                            TestJson.text (
                                TestJson.objectValue
                                    [
                                        "providers",
                                        box (
                                            Map.ofList
                                                [
                                                    "plan",
                                                    (TestJson.objectValue
                                                        [ "kind", box ("chatgpt"); "base_url", box (endpoint) ])
                                                ]
                                        )
                                        "model",
                                        box ((TestJson.objectValue [ "provider", box ("plan"); "model", box ("test") ]))
                                    ]
                            )
                            |> Config.parse

                        for endpoint in
                            [
                                "https://chatgpt.com/backend-api/codex"
                                "https://other.test/v1"
                                "http://api.openai.com/v1"
                            ] do
                            match parse endpoint with
                            | Error detail -> Expect.stringContains detail "must be https://api.openai.com/v1" endpoint
                            | Ok _ -> failtestf "Accepted subscription endpoint %s" endpoint

                        let official = parse " https://API.OPENAI.COM:443/v1/ " |> valid

                        Expect.equal
                            official.model.Value.baseUrl
                            "https://api.openai.com/v1"
                            "official endpoint accepted"
                ]
        ]

let private browserLogin validIdentity idleConnection =
    task {
        return!
            withFileAsync (fun path ->
                task {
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
                        {
                            hostId = fun _ -> Task.FromResult "urn:uuid:fixture"
                            signingKeys = fun _ -> Task.FromResult(Ok(keys rsa))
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

                                                let! count =
                                                    idle.GetStream().ReadAsync(buffer.AsMemory(), deadline.Token)

                                                Expect.equal count 0 "idle connection is closed without aborting login"

                                            use! response = http.GetAsync(localUrl, deadline.Token)

                                            Expect.equal
                                                (int response.StatusCode)
                                                302
                                                "local handoff redirects to issuer"

                                            let location = response.Headers.Location |> nonNull
                                            Expect.equal location.Host "auth.openai.com" "trusted issuer"

                                            parameters <-
                                                location.Query.TrimStart('?').Split('&')
                                                |> Array.map (fun pair ->
                                                    let values = pair.Split('=', 2) in
                                                    values[0], Uri.UnescapeDataString values[1])
                                                |> Map.ofArray

                                            let callbackUrl = parameters["redirect_uri"]

                                            use! invalid =
                                                http.GetAsync(
                                                    callbackUrl
                                                    + "?state=wrong&code=never-redeem&client_id=oaiapp_test",
                                                    deadline.Token
                                                )

                                            Expect.equal
                                                (int invalid.StatusCode)
                                                400
                                                "wrong state rejected without stopping listener"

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

                                    Expect.equal
                                        fields["client_id"]
                                        "oaiapp_test"
                                        "issued client, never dynamic entrypoint"

                                    Expect.equal fields["code"] "fixture-code" "unverified code was not exchanged"

                                    Expect.equal
                                        fields["redirect_uri"]
                                        parameters["redirect_uri"]
                                        "exact redirect reused"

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
                                                TestJson.text (
                                                    TestJson.objectValue
                                                        [
                                                            "access_token", box ("new-access")
                                                            "refresh_token", box ("new-refresh")
                                                            "id_token", box (token)
                                                            "token_type", box ("Bearer")
                                                            "expires_in", box (3600)
                                                            "scope", box (scopes)
                                                        ]
                                                )
                                            )
                                        )
                                    )
                        }

                    let login = ChatGptLogin.loginWith services path false deadline.Token

                    if validIdentity then
                        let! saved = run login
                        Expect.equal saved.subject "subject" "verified account"

                        Expect.equal
                            (ChatGptCredentials.read path |> Option.get).tokens.Value.accessToken
                            "new-access"
                            "saved only after verification"

                        Expect.isFalse (File.Exists(path + ".pending-client")) "pending registration committed"
                    else
                        do!
                            rejectionAsync (fun () ->
                                task {
                                    let! _ = run login
                                    return ()
                                })

                        Expect.isNone (ChatGptCredentials.read path) "invalid identity cannot create credentials"

                        Expect.equal
                            (File.ReadAllText(path + ".pending-client"))
                            "oaiapp_test"
                            "issued registration retained for reauthorization"

                    do! browserWork
                    Expect.equal exchanges 1 "exactly one verified code exchange"

                    if not validIdentity then
                        acceptIdentity <- true
                        let! recovered = ChatGptLogin.loginWith services path false deadline.Token |> run
                        do! browserWork
                        Expect.equal parameters["client_id"] "oaiapp_test" "retry reuses issued client"
                        Expect.isFalse (parameters.ContainsKey "agent_name_hint") "retry is not a new registration"
                        Expect.equal recovered.subject "subject" "retry validates identity before commit"
                        return Expect.equal exchanges 2 "one exchange per attempt"
                })

    }

let private discoveryTests =
    testList
        "ChatGPT local status and model discovery/unit"
        [
            testCaseTask "local status covers registration, permission, expiry, refresh and invalid files"
            <| fun () ->
                withFileAsync (fun path ->
                    task {
                        let now = DateTimeOffset.UtcNow

                        let saved =
                            { registration (now.AddHours 1.) with
                                email = Some "person\n@example.test"
                            }

                        let current () = ChatGptCredentials.localStatus now path

                        let check state =
                            Expect.equal (current ()).state state "local state"

                        check ChatGptCredentials.LocalState.Unregistered

                        ChatGptCredentials.write path { saved with tokens = None }
                        check ChatGptCredentials.LocalState.SignedOut
                        let tokens = saved.tokens.Value

                        ChatGptCredentials.write
                            path
                            { saved with
                                tokens = Some { tokens with scopes = [] }
                            }

                        check ChatGptCredentials.LocalState.ConsentRequired

                        let expired =
                            { tokens with
                                expiresAt = now.AddHours(-1.)
                            }

                        ChatGptCredentials.write path { saved with tokens = Some expired }
                        check ChatGptCredentials.LocalState.Refreshable

                        ChatGptCredentials.write
                            path
                            { saved with
                                tokens = Some { expired with refreshToken = None }
                            }

                        check ChatGptCredentials.LocalState.Expired
                        ChatGptCredentials.write path saved
                        check ChatGptCredentials.LocalState.Ready
                        Expect.equal (current ()).email (Some "person@example.test") "control characters stripped"

                        use! _held = ChatGptCredentials.acquire path CancellationToken.None
                        ChatGptCredentials.writeText (path + ".refreshing") "pending"
                        check ChatGptCredentials.LocalState.RefreshPending
                        File.Delete(path + ".refreshing")
                        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.GroupRead)
                        check ChatGptCredentials.LocalState.Invalid
                        File.Delete path
                        File.CreateSymbolicLink(path, "missing") |> ignore
                        check ChatGptCredentials.LocalState.Invalid
                    })

            testCaseTask "discovered ChatGPT windows follow the registration, exact slug and provider revision"
            <| fun () ->
                withFileAsync (fun path ->
                    task {
                        let directory = Path.GetDirectoryName path |> nonNull
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        ChatGptCredentials.write path saved

                        let config =
                            """{"providers":{"sub":{"kind":"chatgpt","auth_file":PATH}},"model":{"provider":"sub","model":"gpt-6.1-terra"}}"""
                                .Replace("PATH", TestJson.text path)

                        let file = Config.configurationPath directory
                        File.WriteAllText(file, config)
                        let startup = Config.parse config |> valid
                        let state = ClientSettings.State(directory, startup)
                        let provider = startup.providers["sub"]
                        let learn = state.BeginModelDiscovery provider

                        let identity =
                            ClientSettings.DiscoveryIdentity.ChatGpt(saved.clientId, saved.subject)

                        let model =
                            {
                                slug = "gpt-6.1-terra"
                                display_name = "Terra"
                                reasoning_levels = None
                                default_reasoning_level = None
                                context_window = Some 780000L
                            }

                        let window () =
                            (state.Get None |> valid).saved.Value.context_window

                        Expect.equal (window ()) 500000L "offline product limit"
                        learn identity [ model ] |> ignore
                        Expect.equal (window ()) 780000L "advertised total wins"
                        Expect.isNone (state.LookupWindow provider "GPT-6.1-TERRA") "exact slug required"

                        ChatGptCredentials.write
                            path
                            { saved with
                                subject = "second-account"
                            }

                        Expect.equal (window ()) 500000L "replacement account has no cached window"
                        ChatGptCredentials.write path saved
                        File.WriteAllText(file, config.Replace("sub", "renamed"))
                        state.Reload() |> valid |> ignore
                        learn identity [ model ] |> ignore

                        Expect.equal
                            (window ())
                            500000L
                            "an outstanding discovery cannot repopulate after a provider edit"
                    })

            testCaseTask "default ChatGPT readiness exposes status without registration secrets"
            <| fun () ->
                withFileAsync (fun path ->
                    task {
                        let directory = Path.GetDirectoryName path |> nonNull
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)

                        let tokens =
                            { saved.tokens.Value with
                                accessToken = "token-sentinel"
                                refreshToken = Some "refresh-sentinel"
                                idToken = "id-sentinel"
                            }

                        ChatGptCredentials.write
                            (AgentDirectory.chatGptAuthPath directory)
                            { saved with tokens = Some tokens }

                        File.WriteAllText(Config.configurationPath directory, "{}")
                        let configuration = Config.load directory |> valid
                        let state = ClientSettings.State(directory, configuration)
                        let view = state.Get None |> valid

                        Expect.isTrue
                            view.default_chatgpt.Value.can_query
                            "default ready without provider configuration"

                        let raw = TestJson.text view

                        for secret in
                            [
                                "token-sentinel"
                                "refresh-sentinel"
                                "id-sentinel"
                                "client_id"
                                saved.clientId
                                "\"subject\""
                            ] do
                            Expect.isFalse (raw.Contains secret) "secret excluded from settings wire"
                    })

            testCaseTask "model query shares pinned accounts and preserves visible service order"
            <| fun () ->
                withFileAsync (fun path ->
                    task {
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        let sources = RegistrationSources ChatGptAuth.createSource
                        Expect.isError (sources.Get "/") "a registration path must name a file"
                        Expect.isError (sources.Get path) "no registration before first login"

                        ChatGptCredentials.write
                            path
                            { saved with
                                tokens = Some { saved.tokens.Value with scopes = [] }
                            }

                        let _, source = sources.Get path |> valid

                        let get headers _ url _ =
                            Expect.equal url (resource + "/models") "canonical model URL"
                            Expect.contains headers ("Authorization", "Bearer access") "authorized GET"

                            Task.FromResult(
                                Ok(
                                    objectOf
                                        """{"models":[{"slug":"z","display_name":"Zed","visibility":"list"},{"slug":"hidden","visibility":"hidden"},{"slug":"a","display_name":"A","visibility":"list"}]}"""
                                )
                            )

                        let query () =
                            ChatGptLogin.queryModelsWith get source CancellationToken.None

                        let! refused = query ()
                        Expect.isError refused "plan scope required"
                        ChatGptCredentials.write path saved
                        let! granted = query ()

                        Expect.equal
                            (granted |> Result.map (List.map (fun model -> model.slug, model.display_name)))
                            (Ok [ "z", "Zed"; "a", "A" ])
                            "consent usable in same host"

                        ChatGptCredentials.write path { saved with subject = "other" }

                        match! query () with
                        | Error(error, _) ->
                            Expect.stringContains error.message "/stop-host" "pinned account requires restart"
                        | Ok value -> failtestf "Changed credentials used: %O" value
                    })

            testCaseTask "registration source refuses a configured parent symlink retargeted to another account"
            <| fun () ->
                withFileAsync (fun path ->
                    task {
                        let directory = Path.GetDirectoryName path |> nonNull
                        let first = Path.Combine(directory, "first")
                        let second = Path.Combine(directory, "second")
                        let alias = Path.Combine(directory, "selected")
                        let registrationPath home = Path.Combine(home, "auth.json")
                        let saved = registration (DateTimeOffset.UtcNow.AddHours 1.)
                        ChatGptCredentials.write (registrationPath first) saved

                        ChatGptCredentials.write
                            (registrationPath second)
                            { saved with
                                subject = "second-account"
                            }

                        Directory.CreateSymbolicLink(alias, first) |> ignore

                        let sources = RegistrationSources ChatGptAuth.createSource
                        let pinned, source = sources.Get(registrationPath alias) |> valid
                        Expect.equal pinned (registrationPath first) "initial target"
                        Expect.equal source.subject saved.subject "initial account"

                        Expect.equal
                            (sources.Get(registrationPath first) |> valid |> snd).subject
                            saved.subject
                            "canonical alias shares the source"

                        Directory.Delete alias
                        Directory.CreateSymbolicLink(alias, second) |> ignore

                        match sources.Get(registrationPath alias) with
                        | Error error ->
                            Expect.stringContains error.message "/stop-host" "requires restart to adopt the new target"
                            Expect.isFalse error.started "refuses before sending credentials"
                        | Ok(_, source) -> failtestf "Retargeted registration adopted %s" source.subject

                        let _, fresh =
                            RegistrationSources(ChatGptAuth.createSource).Get(registrationPath alias)
                            |> valid

                        Expect.equal fresh.subject "second-account" "a new host can select the new target"
                    })

            testCaseTask "model discovery rejects HTTP redirection without leaking the response body"
            <| fun () ->
                task {
                    let mutable sent = 0

                    use client =
                        new HttpClient(
                            { new HttpMessageHandler() with
                                override _.SendAsync(request, _) =
                                    sent <- sent + 1
                                    Expect.equal request.Method HttpMethod.Get "non-inference endpoint"
                                    let response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                                    response.Headers.Location <- Uri("https://other.invalid/models")
                                    response.Content <- new StringContent("credential-sentinel")
                                    Task.FromResult response
                            }
                        )

                    let source: ChatGptAuth.Source =
                        {
                            clientId = "fixture"
                            subject = "fixture"
                            authorize = fun _ -> Task.FromResult(Ok [ "Authorization", "Bearer credential-sentinel" ])
                        }

                    match! ChatGptLogin.queryModelsWith (getJsonUsing client) source CancellationToken.None with
                    | Ok value -> failtestf "Redirect became model listing: %O" value
                    | Error(error, _) ->
                        Expect.isFalse (error.message.Contains "credential-sentinel") "response body omitted"

                    Expect.equal sent 1 "a redirect is a refusal"
                }

            testCaseTask
                "post-login defaults require an interactive confirmation and leave login saved on every failure"
            <| fun () ->
                task {
                    for interactive, query, inputs, expectedCalls, notice in
                        [
                            false, Ok [ "x", "X" ], [], 0, "interactive"
                            true, Error "redirect refused", [], 1, "redirect refused"
                            true, Ok [], [], 1, "no visible"
                            true, Ok [ "x", "X" ], [ "" ], 1, "skipped"
                            true, Ok [ "x", "X" ], [ "1"; "n" ], 1, "skipped"
                            true, Ok [ "x", "X" ], [ "1"; "y" ], 2, "conflict"
                        ] do
                        let input = Collections.Generic.Queue<string>(inputs)
                        let mutable calls = 0

                        let! text =
                            AuthCommands.chooseModel
                                interactive
                                (fun () -> Some(input.Dequeue()))
                                ignore
                                (fun _ ->
                                    calls <- calls + 1
                                    Task.FromResult query)
                                (fun model _ ->
                                    calls <- calls + 1
                                    Expect.equal model "x" "confirmed model only"
                                    Task.FromResult(Error "conflict"))
                                CancellationToken.None

                        Expect.stringContains text "Login saved" "auth survives"
                        Expect.stringContains text notice "actionable outcome"
                        Expect.equal calls expectedCalls "once and only confirmed settings update"
                }

            testCaseTask "post-login atomic settings update preserves sections and refuses a stale version"
            <| fun () ->
                withFileAsync (fun path ->
                    task {
                        let directory = Path.GetDirectoryName path |> nonNull
                        let configPath = Config.configurationPath directory

                        let raw =
                            """{"providers":{"chatgpt":{"kind":"openai","key_env":"TEST_KEY"}},"shell":{"pass_env":["TEST_PASS"]},"permissions":{"mode":"ask"}}"""

                        File.WriteAllText(configPath, raw)
                        let before = Config.read directory |> valid

                        let apply slug baseline =
                            AuthCommands.configureModel directory path slug (Some baseline) CancellationToken.None

                        let! saved = apply "first" before
                        Expect.isOk saved "save without starting a host"
                        let config, version = Config.read directory |> valid
                        Expect.equal config.document.shell (fst before).document.shell "shell preserved"

                        Expect.equal
                            config.document.permissions
                            (fst before).document.permissions
                            "permissions preserved"

                        Expect.equal config.model.Value.provider "chatgpt-2" "occupied provider name preserved"
                        Expect.equal config.model.Value.model "first" "selected model"

                        Expect.isFalse
                            (File.Exists(Path.Combine(directory, "host.sock")))
                            "offline write opens no host"

                        let! conflict = apply "stale" before
                        Expect.isError conflict "stale config rejected"
                        let! updated = apply "second" (config, version)
                        Expect.isOk updated "fresh settings update"
                        let latest = Config.load directory |> valid
                        Expect.equal latest.model.Value.provider "chatgpt-2" "same registration provider reused"
                        Expect.equal latest.providers.Count 2 "no duplicate ChatGPT provider"
                    })
        ]

let private runningHostSettings () =
    withFileAsync (fun path ->
        task {
            let directory = Path.GetDirectoryName path |> nonNull

            File.WriteAllText(
                Config.configurationPath directory,
                """{"providers":{"chatgpt":{"kind":"openai","key_env":"TEST_KEY"}},"shell":{"pass_env":["TEST_PASS"]}}"""
            )

            let config, version = Config.read directory |> valid
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

            let exercise connection _ cancellation =
                task {
                    let apply slug =
                        let sections = AuthCommands.modelSections path slug config |> valid

                        CliRequest.send
                            connection
                            cancellation
                            (Request.Settings(CliRequest.id (), SettingsRequest.Update(version, sections)))

                    let! saved = apply "first"

                    match valid saved with
                    | ServerFrame.Reply(HostReply.Settings(_, settings)) ->
                        Expect.notEqual settings.version version "running Host accepted the new version"
                        Expect.equal settings.saved.Value.model "first" "running Host publishes the selected model"
                        Expect.equal settings.config.shell config.document.shell "unrelated settings preserved"
                    | other -> failtestf "Expected updated Host settings, got %O" other

                    match! apply "stale" with
                    | Error detail -> Expect.stringContains detail "Configuration changed" "Host rejects stale version"
                    | Ok _ -> failtest "Host accepted a stale expected_version."

                    let! reply =
                        CliRequest.send
                            connection
                            cancellation
                            (Request.Settings(CliRequest.id (), SettingsRequest.Get None))

                    match valid reply with
                    | ServerFrame.Reply(HostReply.Settings(_, settings)) ->
                        Expect.equal
                            settings.saved.Value.model
                            "first"
                            "stale update cannot overwrite in-memory settings"
                    | other -> failtestf "Expected current Host settings, got %O" other

                    return Ok()
                }

            let! result =
                TestAgentBackend.standalone
                    Composition.services
                    directory
                    (fun _ -> InProcessTransport.create exercise)
                    deadline.Token

            Expect.isOk result "running Host finished cleanly"
            let saved = Config.load directory |> valid
            Expect.equal saved.model.Value.model "first" "accepted update is persisted"
        })

let tests =
    testList
        "subscription"
        [
            unitTests
            discoveryTests
            testList
                "integration"
                [
                    testCaseTask
                        "post-login settings update reaches the running Host and rejects a stale expected version"
                        runningHostSettings
                    testCaseTask
                        "SIWC loopback login exchanges the verified code and saves the verified identity"
                        (fun () -> task { return! browserLogin true false })
                    testCaseTask "SIWC login cannot save credentials when the returned nonce does not match" (fun () ->
                        task { return! browserLogin false false })
                    testCaseTask "SIWC loopback login survives an idle connection timeout" (fun () ->
                        task { return! browserLogin true true })
                ]
        ]
