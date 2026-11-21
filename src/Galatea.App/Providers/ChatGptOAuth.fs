namespace Galatea.App.Providers

open System
open System.Collections.Generic
open System.Net.Http
open System.Security.Cryptography
open System.Text.Json
open Galatea.App.Common

/// SIWC wire contracts. Tokens are opaque except for the verified OIDC identity.
module internal ChatGptOAuth =
    let issuer = "https://auth.openai.com"
    let resource = "https://api.openai.com/v1"
    let permission = "chatgpt.tokens.use.direct"
    let scopes = "openid profile email offline_access resource.invoke " + permission
    let dynamicClient = "dynamic_agent_client"
    let usageUrl = "https://chatgpt.com/settings/usage"
    let limit = 1024 * 1024

    let fail message = raise (ProviderErrors.local message)

    let ensure condition message =
        if not condition then
            fail message

    let objectOf (raw: string) =
        StrictJson.parseObject "ChatGPT authentication" raw |> Result.defaultWith fail

    let optional name (value: JsonElement) = ProviderJson.optionalString value name

    let required name value =
        optional name value
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.defaultWith (fun () -> fail ("Missing ChatGPT authentication field: " + name))

    let base64 (bytes: byte array) =
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let random () =
        RandomNumberGenerator.GetBytes 32 |> base64

    let decode64 (value: string) =
        let padded = value.Replace('-', '+').Replace('_', '/')
        Convert.FromBase64String(padded.PadRight((padded.Length + 3) / 4 * 4, '='))

    type Identity =
        { subject: string
          email: string option }

    type Tokens =
        { accessToken: string
          refreshToken: string option
          idToken: string
          expiresAt: DateTimeOffset
          scopes: string list }

    type Registration =
        { clientId: string
          subject: string
          email: string option
          tokens: Tokens option }

    type Attempt =
        { state: string
          nonce: string
          verifier: string
          redirectUri: string
          existing: Registration option }

    let attempt redirectUri existing =
        { state = random ()
          nonce = random ()
          verifier = random ()
          redirectUri = redirectUri
          existing = existing }

    let form pairs =
        new FormUrlEncodedContent(pairs |> List.map (fun (k, v) -> KeyValuePair(k, v)))

    let authorizationUrl host consent attempt =
        let existing = attempt.existing

        let pairs =
            [ "client_id", existing |> Option.map _.clientId |> Option.defaultValue dynamicClient
              "redirect_uri", attempt.redirectUri
              "response_type", "code"
              "scope", scopes
              "resource", resource
              "state", attempt.state
              "nonce", attempt.nonce
              "code_challenge_method", "S256"
              "code_challenge", SHA256.HashData(Utf8.encode attempt.verifier) |> base64
              "ext_agent_host_id", host
              if existing.IsNone then
                  "agent_name_hint", "Galatea"
              if consent then
                  "prompt", "consent"
              match existing |> Option.bind _.tokens with
              | Some t -> "id_token_hint", t.idToken
              | None -> ()
              match existing |> Option.bind _.email with
              | Some email -> "login_hint", email
              | None -> () ]

        issuer
        + "/api/accounts/authorize?"
        + (pairs
           |> List.map (fun (key, value) -> key + "=" + Uri.EscapeDataString value)
           |> String.concat "&")

    exception ConsentDenied

    let callback attempt (query: string) =
        let fields = Dictionary<string, string>(StringComparer.Ordinal)

        let decode (value: string) =
            Uri.UnescapeDataString(value.Replace('+', ' '))

        for field in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries) do
            let pair = field.Split('=', 2)
            let value = if pair.Length = 2 then decode pair[1] else ""
            ensure (fields.TryAdd(decode pair[0], value)) "Duplicate OAuth callback field."

        let get key =
            match fields.TryGetValue key with
            | true, value -> Some value
            | _ -> None

        ensure (get "state" = Some attempt.state) "ChatGPT sign-in state did not match."

        if (get "error").IsSome then
            raise ConsentDenied

        let code =
            get "code"
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.defaultWith (fun () -> fail "ChatGPT callback omitted its code.")

        let client =
            match attempt.existing, get "client_id" with
            | Some registration, None -> registration.clientId
            | Some registration, Some client when client = registration.clientId -> client
            | None, Some client when not (String.IsNullOrWhiteSpace client) && client <> dynamicClient -> client
            | _ -> fail "ChatGPT callback did not identify the expected client registration."

        client, code

    // The BCL performs signature verification. Only these asymmetric JOSE algorithms are accepted.
    let verifyIdentity (keys: JsonElement) client nonce (now: DateTimeOffset) (token: string) =
        let parts = token.Split '.'
        ensure (parts.Length = 3 && token.Length <= 131072) "Invalid ChatGPT ID token."
        let header = parts[0] |> decode64 |> Utf8.decode |> objectOf
        let claims = parts[1] |> decode64 |> Utf8.decode |> objectOf
        let algorithm = required "alg" header
        ensure (not (fst (header.TryGetProperty "crit"))) "Unsupported critical ID-token header."
        let kid = required "kid" header

        let matches =
            keys.GetProperty("keys").EnumerateArray()
            |> Seq.filter (fun key -> optional "kid" key = Some kid)
            |> Seq.toArray

        ensure (matches.Length = 1) "ChatGPT signing key was not found or was ambiguous."
        let key = matches[0]
        ensure (optional "use" key |> Option.forall ((=) "sig")) "Invalid ID-token signing key use."
        ensure (optional "alg" key |> Option.forall ((=) algorithm)) "ID-token signing algorithm mismatch."
        let data = Utf8.encode (parts[0] + "." + parts[1])
        let signature = decode64 parts[2]

        let valid =
            match algorithm, required "kty" key with
            | "RS256", "RSA" ->
                use rsa = RSA.Create()

                rsa.ImportParameters(
                    RSAParameters(Modulus = decode64 (required "n" key), Exponent = decode64 (required "e" key))
                )

                rsa.KeySize >= 2048
                && rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            | "ES256", "EC" when required "crv" key = "P-256" ->
                use ec =
                    ECDsa.Create(
                        ECParameters(
                            Curve = ECCurve.NamedCurves.nistP256,
                            Q = ECPoint(X = decode64 (required "x" key), Y = decode64 (required "y" key))
                        )
                    )

                ec.VerifyData(
                    data,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                )
            | _ -> false

        ensure valid "ChatGPT ID-token signature was rejected."
        ensure (required "iss" claims = issuer) "ChatGPT ID-token issuer did not match."

        let audiences =
            match claims.GetProperty "aud" with
            | value when value.ValueKind = JsonValueKind.String -> [ value.GetString() |> nonNull ]
            | value when value.ValueKind = JsonValueKind.Array ->
                value.EnumerateArray()
                |> Seq.map (fun item -> item.GetString() |> nonNull)
                |> Seq.toList
            | _ -> []

        ensure (List.contains client audiences) "ChatGPT ID-token audience did not match."

        ensure
            (match optional "azp" claims with
             | Some party -> party = client
             | None -> audiences.Length <= 1)
            "ChatGPT ID-token authorized party did not match."

        let seconds = now.ToUnixTimeSeconds()

        ensure
            (claims.GetProperty("exp").GetInt64() > seconds - 5L
             && claims.GetProperty("iat").GetInt64() <= seconds + 5L)
            "ChatGPT ID token is expired or not yet valid."

        match claims.TryGetProperty "nbf" with
        | true, value -> ensure (value.GetInt64() <= seconds + 5L) "ChatGPT ID token is not yet valid."
        | _ -> ()

        nonce
        |> Option.iter (fun expected ->
            ensure (optional "nonce" claims = Some expected) "ChatGPT ID-token nonce did not match.")

        { subject = required "sub" claims
          email = optional "email" claims }

    let tokens (now: DateTimeOffset) (previous: Tokens option) root =
        ensure
            ((required "token_type" root).Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            "Unsupported ChatGPT token type."

        let lifetime = root.GetProperty("expires_in").GetInt64()
        ensure (lifetime > 0L && lifetime <= 86400L) "Invalid ChatGPT access-token lifetime."

        let idToken =
            optional "id_token" root
            |> Option.orElse (Option.map _.idToken previous)
            |> Option.defaultWith (fun () -> fail "Missing ChatGPT ID token.")

        let granted =
            optional "scope" root
            |> Option.map (fun value -> value.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
            |> Option.orElse (Option.map _.scopes previous)
            |> Option.defaultValue []

        let refresh =
            optional "refresh_token" root
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        ensure
            (previous.IsNone || refresh.IsSome)
            "ChatGPT refresh omitted its replacement refresh token. Sign in again."

        { accessToken = required "access_token" root
          refreshToken = refresh
          idToken = idToken
          expiresAt = now.AddSeconds(float lifetime)
          scopes = granted }

    let getJsonWith (headers: (string * string) list) defaultFailure (url: string) cancellation =
        task {
            use request = new HttpRequestMessage(HttpMethod.Get, url)

            for name, value in headers do
                request.Headers.Add(name, value)

            use! response = ProviderHttp.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

            if not response.IsSuccessStatusCode then
                let! body =
                    match defaultFailure with
                    | Some text -> System.Threading.Tasks.Task.FromResult text
                    | None -> HttpBody.readUtf8 limit response.Content cancellation

                raise (ProviderErrors.statusFailure response body)

            let! body = HttpBody.readUtf8 limit response.Content cancellation
            return objectOf body
        }

    let getJson url cancellation =
        getJsonWith [] (Some "ChatGPT authentication discovery failed.") url cancellation

    let signingKeys cancellation =
        getJson (issuer + "/.well-known/jwks.json") cancellation

    type GrantResult =
        | Granted of JsonElement
        | Rejected of error: Galatea.Agent.ProviderError * code: string option
        /// The request failed before its form body was sent, so the server cannot have consumed the grant.
        | NotSent of exn

    /// Records whether serialization of the request body began. Until then, no credential in the body was sent.
    type private SendTrackingContent(pairs: (string * string) list) =
        inherit FormUrlEncodedContent(pairs |> List.map (fun (k, v) -> KeyValuePair(k, v)))
        member val Started = false with get, set

        override this.SerializeToStreamAsync(stream, context) =
            this.Started <- true
            base.SerializeToStreamAsync(stream, context)

        override this.SerializeToStreamAsync(stream, context, cancellation) =
            this.Started <- true
            base.SerializeToStreamAsync(stream, context, cancellation)

        override this.SerializeToStream(stream, context, cancellation) =
            this.Started <- true
            base.SerializeToStream(stream, context, cancellation)

    let grant pairs cancellation =
        task {
            let content = new SendTrackingContent(pairs)

            use request =
                new HttpRequestMessage(HttpMethod.Post, issuer + "/api/accounts/oauth/token", Content = content)

            let! sent =
                task {
                    try
                        let! response =
                            ProviderHttp.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

                        return Ok response
                    with
                    | :? HttpRequestException
                    | :? OperationCanceledException as failure when not content.Started ->
                        return Error(ProviderErrors.notStarted failure)
                }

            match sent with
            | Error failure -> return NotSent failure
            | Ok response ->
                use response = response
                let! body = HttpBody.readUtf8 limit response.Content cancellation

                if response.IsSuccessStatusCode then
                    return Granted(objectOf body)
                else
                    // Do not echo descriptions or response bodies: OAuth servers can echo credentials.
                    let code =
                        (try
                            optional "error" (objectOf body)
                         with
                         | ProviderJson.InvalidJson _
                         | ProviderErrors.Failure _ -> None)
                        |> Option.filter (fun c ->
                            c.Length <= 80
                            && Seq.forall (fun ch -> Char.IsAsciiLetterOrDigit ch || ch = '_') c)
                        |> Option.defaultValue "unknown_error"

                    return Rejected(ProviderErrors.oauthError response code)
        }
