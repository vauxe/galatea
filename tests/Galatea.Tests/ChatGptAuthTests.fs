module Galatea.Tests.ChatGptAuthTests

open System
open System.Buffers.Text
open System.IO
open System.Net
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Tests.EngineFixture
open Galatea.Tests.ProviderFixture

let private ct = CancellationToken.None
let private now = DateTimeOffset.FromUnixTimeSeconds 1700000000L

let private options home issuer =
    { ChatGptAuth.options home None with
        issuer = issuer
        clock = fun () -> now
    }

let private encode (b: byte[]) = Base64Url.EncodeToString b

let private json write =
    writeBytes write |> Encoding.UTF8.GetString

type private Signer(alg: string, ?rsaBits: int) =
    let rsa = RSA.Create(defaultArg rsaBits 2048)
    let ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)

    let jwk w =
        str w "kid" "key"

        if alg = "RS256" || alg = "ES256" then
            str w "alg" alg

        str w "use" "sig"

        if alg <> "ES256" then
            let p = rsa.ExportParameters false
            str w "kty" "RSA"
            str w "n" (encode (nonNull p.Modulus))
            str w "e" (encode (nonNull p.Exponent))
        else
            let p = (ec.ExportParameters false).Q
            str w "kty" "EC"
            str w "crv" "P-256"
            str w "x" (encode (nonNull p.X))
            str w "y" (encode (nonNull p.Y))

    member _.Keys = json (fun w -> objects w "keys" [ () ] (fun w () -> jwk w))

    member _.Sign(issuer, nonce, ?subject, ?audience, ?expires, ?nbf, ?azp, ?format) =
        let header =
            writeBytes (fun w ->
                str w "alg" alg
                str w "kid" "key")
            |> encode

        let claims =
            writeBytes (fun w ->
                str w "iss" issuer
                str w "sub" (defaultArg subject "person")
                strings w "aud" (defaultArg audience [ "issued" ])
                optStr w "azp" azp
                str w "nonce" nonce
                number w "iat" (now.ToUnixTimeSeconds())
                number w "exp" (defaultArg expires 1700000600L)
                Option.iter (number w "nbf") nbf)
            |> encode

        let input = header + "." + claims

        let signature =
            match alg with
            | "none" -> Array.empty
            | "HS256" -> HMACSHA256.HashData(rsa.ExportSubjectPublicKeyInfo(), bytes input)
            | "RS256" -> rsa.SignData(bytes input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            | "ES256" ->
                ec.SignData(
                    bytes input,
                    HashAlgorithmName.SHA256,
                    defaultArg format DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                )
            | _ -> failtest "unknown test algorithm"

        input + "." + encode signature

    interface IDisposable with
        member _.Dispose() =
            rsa.Dispose()
            ec.Dispose()

let private unit =
    testList
        "unit.chatgpt"
        [
            test "callback binds state and issued client, refusing duplicated and missing fields" {
                let callback = ChatGptAuth.callback "state" None
                Expect.equal (callback "?state=state&client_id=abc&code=A%2BB") (Ok("abc", "A+B")) "dynamic client"

                Expect.equal
                    (ChatGptAuth.callback "state" (Some "abc") "?state=state&code=x")
                    (Ok("abc", "x"))
                    "existing client"

                Expect.isError
                    (ChatGptAuth.callback "state" (Some "abc") "?state=state&code=x&client_id=other")
                    "swapped"

                for q in
                    [
                        "state=x&code=c&client_id=i"
                        "state=state&code=c"
                        "state=state&client_id=i"
                        "state=state&error=denied&code=c&client_id=i"
                        "state=state&code=c&client_id=dynamic_agent_client"
                        "state=state&code=c&client_id=i&%63ode=d"
                    ] do
                    Expect.isError (callback q) q
            }
            test "rejects unsigned, HMAC with an RSA public key, DER ECDSA and undersized RSA tokens" {
                let issuer = "https://issuer.test"

                let reject (key: Signer) token label =
                    let result =
                        ChatGptAuth.verifyIdentity (options "" issuer) (bytes key.Keys) "issued" (Some "abc") token

                    Expect.isError result label

                for alg in [ "none"; "HS256" ] do
                    use key = new Signer(alg)
                    reject key (key.Sign(issuer, "abc")) alg

                use ec = new Signer("ES256")
                reject ec (ec.Sign(issuer, "abc", format = DSASignatureFormat.Rfc3279DerSequence)) "DER"
                use weak = new Signer("RS256", rsaBits = 1024)
                reject weak (weak.Sign(issuer, "abc")) "1024-bit RSA"
            }
            for alg in [ "RS256"; "ES256" ] do
                testCase (
                    alg
                    + " verifies signature, issuer, audience, azp, subject, nonce and validity window"
                )
                <| fun () ->
                    use key = new Signer(alg)
                    let issuer = "https://issuer.test"

                    let verify =
                        ChatGptAuth.verifyIdentity (options "" issuer) (bytes key.Keys) "issued" (Some "abc")

                    let token = key.Sign(issuer, "abc")
                    Expect.equal (verify token) (Ok "person") "verified subject"

                    Expect.equal
                        (verify (key.Sign(issuer, "abc", audience = [ "issued"; "other" ], azp = "issued")))
                        (Ok "person")
                        "authorized party"

                    let index = token.LastIndexOf('.') + 1

                    let changed =
                        token.Remove(index, 1).Insert(index, if token[index] = 'A' then "B" else "A")

                    for bad in
                        [
                            changed
                            token + "="
                            "bad"
                            key.Sign(issuer, "abc", expires = 1699999990L)
                            key.Sign(issuer, "abc", nbf = 1700000900L)
                            key.Sign(issuer, "abc", subject = " ")
                            key.Sign(issuer, "abc", audience = [ "other" ])
                            key.Sign(issuer, "abc", azp = "other")
                            key.Sign(issuer, "abc", audience = [ "issued"; "other" ])
                            key.Sign("https://other.test", "abc")
                            key.Sign(issuer, "bad")
                        ] do
                        Expect.isError (verify bad) "bad identity"
        ]

let private response idToken =
    json (fun w ->
        str w "token_type" "Bearer"
        str w "scope" "openid chatgpt.tokens.use.direct"
        str w "access_token" "rotated"
        str w "refresh_token" "replacement"
        str w "id_token" idToken
        number w "expires_in" 3600L)

let private fieldsOf (s: string) =
    s.TrimStart('?').Split('&')
    |> Array.map (fun x ->
        let pair = x.Split('=', 2)
        pair[0], WebUtility.UrlDecode pair[1])
    |> Map.ofArray

let private truncated path =
    Config.ensurePrivateDir (Path.GetDirectoryName(path: string) |> nonNull)
    UnixFileStatus.atomicWrite path false (fun stream -> stream.Write "{\"client_id\":"B)

let private wrongIssuer path =
    credentials path "https://other.test" "untrusted" "other" 1700001000L

let private login initial prepare =
    testCaseTask $"loopback PKCE sign-in, JWKS, owner-only storage, status and revocation with {initial}"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let opts = options dir.Root (url.TrimEnd '/')
            let path = dir.Path "chatgpt/default.json"
            prepare path
            use key = new Signer("ES256")
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 12.)

            let auth =
                TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

            let login = ChatGptAuth.login opts auth.SetResult timeout.Token
            let! link = auth.Task.WaitAsync timeout.Token
            let uri = Uri link
            Expect.equal (uri.GetLeftPart UriPartial.Path) (url + "api/accounts/authorize") "SIWC authorization"
            let p = fieldsOf uri.Query
            Expect.equal p["client_id"] "dynamic_agent_client" "dynamic registration"
            Expect.equal p["resource"] "https://api.openai.com/v1" "resource"

            Expect.equal
                p["scope"]
                "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct"
                "permissions"

            Expect.equal p["code_challenge_method"] "S256" "PKCE"
            Expect.stringStarts p["ext_agent_host_id"] "urn:uuid:" "host"
            Expect.notEqual p["state"] p["nonce"] "independent"

            for name in [ "state"; "nonce" ] do
                Expect.isGreaterThanOrEqual p[name].Length 43 name

            use browser = ProviderCommon.createClient None

            let callback state =
                p["redirect_uri"] + "?client_id=issued&state=" + state + "&code=auth-code"

            use! bad = browser.GetAsync(callback "bad", timeout.Token)
            Expect.equal bad.StatusCode HttpStatusCode.BadRequest "invalid callback"
            use! good = browser.GetAsync(callback p["state"], timeout.Token)
            Expect.equal good.StatusCode HttpStatusCode.OK "good callback"

            for response in [ bad; good ] do
                Expect.isTrue (nonNull response.Headers.CacheControl).NoStore "no callback caching"

                Expect.equal
                    (response.Headers.GetValues("Referrer-Policy") |> Seq.exactlyOne)
                    "no-referrer"
                    "no referrer"

            let! token = accept listener
            Expect.equal (getPath token) "/api/accounts/oauth/token" "grant endpoint"
            let! form = readBody token
            let grant = fieldsOf form
            Expect.equal grant["grant_type"] "authorization_code" "code exchange"
            Expect.equal grant["code"] "auth-code" "code"
            Expect.equal grant["client_id"] "issued" "client"
            Expect.equal grant["resource"] p["resource"] "resource"
            Expect.equal grant["redirect_uri"] p["redirect_uri"] "redirect"
            Expect.equal (encode (SHA256.HashData(bytes grant["code_verifier"]))) p["code_challenge"] "challenge"
            token.Response.Headers.Add("Set-Cookie", "secret=bad; Path=/")
            reply token 200 "application/json" (response (key.Sign(opts.issuer, p["nonce"])))
            let! jwks = accept listener
            Expect.equal (getPath jwks) "/.well-known/jwks.json" "signing keys"
            Expect.isNull jwks.Request.Headers["Cookie"] "no cookie storage"
            reply jwks 200 "application/json" key.Keys
            let! subject = login
            Expect.equal subject (Ok "person") "login"
            Expect.equal (mode path) 0o600 "credentials"
            Expect.equal (mode (path + ".lock")) 0o600 "lock"
            Expect.equal (mode (dir.Path "chatgpt")) 0o700 "private"
            let! status = ChatGptAuth.status opts ct
            Expect.equal status (Ok(Some "person")) "signed in"
            let logout = ChatGptAuth.logout opts timeout.Token
            let! discovery = accept listener
            Expect.equal (getPath discovery) "/.well-known/openid-configuration" "discovery"

            reply
                discovery
                200
                "application/json"
                (json (fun w ->
                    str w "issuer" opts.issuer
                    str w "revocation_endpoint" (url + "revoke")))

            let! revoke = accept listener
            let! revocation = readBody revoke
            Expect.equal ((fieldsOf revocation)["token"]) "replacement" "revoked refresh"
            reply revoke 200 "application/json" "{}"
            let! cleared = logout
            Expect.equal cleared (Ok true) "confirmed"
            let! signedOut = ChatGptAuth.status opts ct
            Expect.equal signedOut (Ok None) "cleared"
            Expect.isFalse ((File.ReadAllText path).Contains("replacement", StringComparison.Ordinal)) "refresh erased"
        }

let private invalidRegistration =
    testCaseTask "logout clears corrupt or mismatched credentials locally and status requires plan permission"
    <| fun () ->
        task {
            use dir = new TempDir()
            let opts = options dir.Root "https://issuer.test"
            let file = dir.Path "chatgpt/default.json"

            for prepare in [ truncated; wrongIssuer ] do
                prepare file
                UnixFileStatus.atomicWrite (file + ".refreshing") false ignore
                let! result = ChatGptAuth.logout opts ct
                Expect.equal result (Ok false) "revocation unconfirmed"
                Expect.isFalse (File.Exists file || File.Exists(file + ".refreshing")) "cleared"

            credentials file opts.issuer "issued" "person" 1700001000L
            File.WriteAllText(file, (File.ReadAllText file).Replace("chatgpt.tokens.use.direct", "openid"))
            let! status = ChatGptAuth.status opts ct
            Expect.isError status "missing plan scope"
        }

let private cancelledLogout =
    testCaseTask "caller cancellation during logout propagates and leaves tokens intact"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let opts = options dir.Root (url.TrimEnd '/')
            let file = dir.Path "chatgpt/default.json"
            credentials file opts.issuer "issued" "person" 1700001000L
            let before = File.ReadAllBytes file
            use caller = new CancellationTokenSource()
            let pending = ChatGptAuth.logout opts caller.Token
            let! discovery = accept listener
            Expect.equal (getPath discovery) "/.well-known/openid-configuration" "revocation started"
            caller.Cancel()

            try
                let! _ = pending.WaitAsync(TimeSpan.FromSeconds 5.)
                failtest "logout swallowed cancellation"
            with :? OperationCanceledException ->
                ()

            Expect.equal (File.ReadAllBytes file) before "local tokens unchanged"
        }

let private issuer =
    testCaseTask "rejects issuer credentials, query, fragment and trailing slash before opening storage"
    <| fun () ->
        task {
            use dir = new TempDir()

            for issuer in
                [
                    "https://user@issuer.test"
                    "https://issuer.test?x"
                    "https://issuer.test#x"
                    "https://issuer.test/"
                ] do
                let! status = ChatGptAuth.status (options dir.Root issuer) ct
                Expect.isError status issuer

            Expect.isFalse (Directory.Exists(dir.Path "chatgpt")) "untouched"
        }

let private storage =
    testCaseTask "rejects swapped clients, subjects, canonical directories, links, public modes and pending journals"
    <| fun () ->
        task {
            use dir = new TempDir()
            let account = dir.Path "account/tokens"
            let alias = dir.Path "alias"

            let opts =
                { ChatGptAuth.options dir.Root (Some "alias/tokens") with
                    clock = fun () -> now
                }

            let save file client sub =
                credentials file opts.issuer client sub 1700001000L

            save account "issued" "subject"
            Directory.CreateSymbolicLink(alias, dir.Path "account") |> ignore
            let! active = ChatGptAuth.activate opts ct
            let pinned = ok active
            let! token = pinned.authorize ct
            Expect.equal token (Ok "access") "access"

            for client, subject in [ "issued", "other"; "other", "subject" ] do
                save account client subject
                let! swapped = pinned.authorize ct
                Expect.isError swapped "account change"

            save account "issued" "subject"
            File.SetUnixFileMode(account, enum<UnixFileMode> 0o644)
            let! readable = ChatGptAuth.activate opts ct
            Expect.isError readable "world-readable"
            let other = dir.Path "other/tokens"
            save other "issued" "subject"
            Directory.Delete alias
            Directory.CreateSymbolicLink(alias, dir.Path "other") |> ignore
            let! retargeted = pinned.authorize ct
            Expect.isError retargeted "parent moved"
            let! second = ChatGptAuth.activate opts ct
            Expect.notEqual (ok second).accountDigest pinned.accountDigest "different account file"
            File.Delete other
            File.SetUnixFileMode(account, enum<UnixFileMode> 0o600)
            File.CreateSymbolicLink(other, account) |> ignore
            let! linked = ChatGptAuth.activate opts ct
            Expect.isError linked "symlink"
            let! signIn = ChatGptAuth.login opts (fun _ -> failtest "unsafe login") ct
            Expect.isError signIn "login refuses a symlink"
            let! signOut = ChatGptAuth.logout opts ct
            Expect.isError signOut "logout refuses a symlink"
            File.Delete other
            save other "issued" "subject"
            File.SetUnixFileMode(dir.Path "other", enum<UnixFileMode> 0o2700)
            let! special = ChatGptAuth.status opts ct
            Expect.isError special "setgid directory"
            File.SetUnixFileMode(dir.Path "other", enum<UnixFileMode> 0o700)
            UnixFileStatus.atomicWrite (other + ".refreshing") false ignore
            let! crashed = (ok second).authorize ct

            match crashed with
            | Error why -> Expect.stringContains why "galatea auth login" "recovery guidance"
            | Ok _ -> failtest "journal ignored"
        }

let private refresh =
    testCaseTask "cancelled caller releases its wait while rotation and JWKS commit hold the flock"
    <| fun () ->
        task {
            use dir = new TempDir()
            use key = new Signer("RS256")
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let opts = options dir.Root (url.TrimEnd '/')
            let path = dir.Path "chatgpt/default.json"
            credentials path opts.issuer "issued" "person" 1700000000L
            let! session = ChatGptAuth.activate opts ct
            let! sibling = ChatGptAuth.activate opts ct
            use caller = new CancellationTokenSource()
            let awaiting = (ok session).authorize caller.Token
            let! token = accept listener
            let! grant = readBody token
            let fields = fieldsOf grant
            Expect.equal fields["grant_type"] "refresh_token" "grant"
            Expect.equal fields["refresh_token"] "single-use" "refresh"
            Expect.equal fields["client_id"] "issued" "client"
            Expect.equal fields["resource"] ChatGptAuth.resource "resource"
            Expect.equal (mode (path + ".refreshing")) 0o600 "pre-send journal"
            caller.Cancel()

            try
                let! _ = awaiting.WaitAsync(TimeSpan.FromSeconds 1.)
                failtest "caller waited"
            with :? OperationCanceledException ->
                ()

            let other = (ok sibling).authorize ct
            Expect.isFalse other.IsCompleted "waiting on sidecar"
            reply token 200 "application/json" (response (key.Sign(opts.issuer, "new")))
            let! jwks = accept listener
            Expect.equal (getPath jwks) "/.well-known/jwks.json" "verified under lock"
            Expect.isTrue (File.Exists(path + ".refreshing")) "not committed yet"
            reply jwks 200 "application/json" key.Keys
            let! result = other.WaitAsync(TimeSpan.FromSeconds 5.)
            Expect.equal result (Ok "rotated") "new access"
            Expect.isFalse (File.Exists(path + ".refreshing")) "journal cleared"
            Expect.equal (mode path) 0o600 "private replacement"
            Expect.stringContains (File.ReadAllText path) "replacement" "new token durable"
        }

let private changedIdentity =
    testCaseTask "refresh with a valid signature for another subject leaves the journal and blocks reuse"
    <| fun () ->
        task {
            use dir = new TempDir()
            use key = new Signer("ES256")
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let opts = options dir.Root (url.TrimEnd '/')
            let file = dir.Path "chatgpt/default.json"
            credentials file opts.issuer "issued" "person" 1699999999L
            let before = File.ReadAllBytes file
            let! session = ChatGptAuth.activate opts ct
            let active = ok session
            let pending = active.authorize ct
            let! token = accept listener
            let! _ = readBody token
            reply token 200 "application/json" (response (key.Sign(opts.issuer, "refresh", subject = "someone else")))
            let! jwks = accept listener
            reply jwks 200 "application/json" key.Keys
            let! result = pending.WaitAsync(TimeSpan.FromSeconds 5.)
            Expect.isError result "changed subject"
            Expect.equal (File.ReadAllBytes file) before "no token replacement"
            Expect.isTrue (File.Exists(file + ".refreshing")) "uncertain exchange"
            let! blocked = (active.authorize ct).WaitAsync(TimeSpan.FromSeconds 1.)
            Expect.isError blocked "no second exchange"
        }

let tests =
    testList
        "chatgpt"
        [
            unit
            testList
                "integration.chatgpt"
                [
                    login "no registration" ignore
                    login "truncated registration" truncated
                    login "mismatched issuer" wrongIssuer
                    issuer
                    invalidRegistration
                    cancelledLogout
                    storage
                    refresh
                    changedIdentity
                ]
        ]
