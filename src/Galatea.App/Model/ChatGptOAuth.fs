namespace Galatea.App

open System
open System.Collections.Generic
open System.Net.Http
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Runtime

/// SIWC wire contracts. Tokens are opaque except for the verified OIDC identity.
module internal ChatGptOAuth =
    let issuer = "https://auth.openai.com"
    let resource = "https://api.openai.com/v1"
    let permission = "chatgpt.tokens.use.direct"
    let scopes = "openid profile email offline_access resource.invoke " + permission
    let dynamicClient = "dynamic_agent_client"
    let usageUrl = "https://chatgpt.com/settings/usage"
    let limit = 1024 * 1024

    let fail message =
        raise (ProviderErrors.local ProviderErrorKind.Authentication message)

    let objectOf (raw: string) =
        use document = JsonDocument.Parse raw
        let root = document.RootElement

        if root.ValueKind <> JsonValueKind.Object then
            fail "Invalid ChatGPT authentication object."

        let rec unique (value: JsonElement) =
            if value.ValueKind = JsonValueKind.Object then
                let names = HashSet<string>(StringComparer.Ordinal)

                for property in value.EnumerateObject() do
                    if not (names.Add property.Name) then
                        fail "Duplicate ChatGPT authentication field."

                    unique property.Value
            elif value.ValueKind = JsonValueKind.Array then
                for item in value.EnumerateArray() do
                    unique item

        unique root
        root.Clone()

    let optional name (value: JsonElement) = JsonValue.optionalString value name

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
        new FormUrlEncodedContent(pairs |> List.map (fun (key, value) -> KeyValuePair(key, value)))

    let authorizationUrl host consent attempt =
        let pairs =
            [ "client_id", attempt.existing |> Option.map _.clientId |> Option.defaultValue dynamicClient
              "redirect_uri", attempt.redirectUri
              "response_type", "code"
              "scope", scopes
              "resource", resource
              "state", attempt.state
              "nonce", attempt.nonce
              "code_challenge_method", "S256"
              "code_challenge", SHA256.HashData(Utf8.encode attempt.verifier) |> base64
              "ext_agent_host_id", host
              if attempt.existing.IsNone then
                  "agent_name_hint", "Galatea"
              if consent then
                  "prompt", "consent"
              match attempt.existing |> Option.bind _.tokens with
              | Some tokens -> "id_token_hint", tokens.idToken
              | None -> ()
              match attempt.existing |> Option.bind _.email with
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

        for field in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries) do
            let pair = field.Split('=', 2)

            let decode (value: string) =
                Uri.UnescapeDataString(value.Replace('+', ' '))

            let key = decode pair[0]
            let value = if pair.Length = 2 then decode pair[1] else ""

            if not (fields.TryAdd(key, value)) then
                fail "Duplicate OAuth callback field."

        let get key =
            match fields.TryGetValue key with
            | true, value -> Some value
            | _ -> None

        if get "state" <> Some attempt.state then
            fail "ChatGPT sign-in state did not match."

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
        let parts = token.Split('.')

        if parts.Length <> 3 || token.Length > 131072 then
            fail "Invalid ChatGPT ID token."

        let header = parts[0] |> decode64 |> Utf8.decode |> objectOf
        let claims = parts[1] |> decode64 |> Utf8.decode |> objectOf
        let algorithm = required "alg" header

        if header.TryGetProperty("crit") |> fst then
            fail "Unsupported critical ID-token header."

        let kid = required "kid" header

        let matches =
            keys.GetProperty("keys").EnumerateArray()
            |> Seq.filter (fun key -> optional "kid" key = Some kid)
            |> Seq.toArray

        if matches.Length <> 1 then
            fail "ChatGPT signing key was not found or was ambiguous."

        let key = matches[0]

        if optional "use" key |> Option.exists ((<>) "sig") then
            fail "Invalid ID-token signing key use."

        if optional "alg" key |> Option.exists ((<>) algorithm) then
            fail "ID-token signing algorithm mismatch."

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

        if not valid then
            fail "ChatGPT ID-token signature was rejected."

        if required "iss" claims <> issuer then
            fail "ChatGPT ID-token issuer did not match."

        let audiences =
            match claims.GetProperty("aud") with
            | value when value.ValueKind = JsonValueKind.String -> [ value.GetString() |> nonNull ]
            | value when value.ValueKind = JsonValueKind.Array ->
                value.EnumerateArray()
                |> Seq.map (fun item -> item.GetString() |> nonNull)
                |> Seq.toList
            | _ -> []

        if not (List.contains client audiences) then
            fail "ChatGPT ID-token audience did not match."

        if
            (audiences.Length > 1 && optional "azp" claims <> Some client)
            || (optional "azp" claims |> Option.exists ((<>) client))
        then
            fail "ChatGPT ID-token authorized party did not match."

        let seconds = now.ToUnixTimeSeconds()

        if
            claims.GetProperty("exp").GetInt64() <= seconds - 5L
            || claims.GetProperty("iat").GetInt64() > seconds + 5L
        then
            fail "ChatGPT ID token is expired or not yet valid."

        match claims.TryGetProperty "nbf" with
        | true, value when value.GetInt64() > seconds + 5L -> fail "ChatGPT ID token is not yet valid."
        | _ -> ()

        nonce
        |> Option.iter (fun expected ->
            if optional "nonce" claims <> Some expected then
                fail "ChatGPT ID-token nonce did not match.")

        { subject = required "sub" claims
          email = optional "email" claims }

    let tokens (now: DateTimeOffset) (previous: Tokens option) root =
        if not ((required "token_type" root).Equals("Bearer", StringComparison.OrdinalIgnoreCase)) then
            fail "Unsupported ChatGPT token type."

        let lifetime = root.GetProperty("expires_in").GetInt64()

        if lifetime <= 0L || lifetime > 86400L then
            fail "Invalid ChatGPT access-token lifetime."

        let idToken =
            optional "id_token" root
            |> Option.orElseWith (fun () -> previous |> Option.map _.idToken)
            |> Option.defaultWith (fun () -> fail "Missing ChatGPT ID token.")

        let granted =
            optional "scope" root
            |> Option.map (fun value -> value.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
            |> Option.orElseWith (fun () -> previous |> Option.map _.scopes)
            |> Option.defaultValue []

        let refresh =
            optional "refresh_token" root
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        if previous.IsSome && refresh.IsNone then
            fail "ChatGPT refresh omitted its replacement refresh token. Sign in again."

        { accessToken = required "access_token" root
          refreshToken = refresh
          idToken = idToken
          expiresAt = now.AddSeconds(float lifetime)
          scopes = granted }

    let getJson (url: string) cancellation =
        task {
            use request = new HttpRequestMessage(HttpMethod.Get, url)
            use! response = ProviderHttp.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

            if not response.IsSuccessStatusCode then
                raise (ProviderErrors.statusFailure response "ChatGPT authentication discovery failed.")

            let! body = HttpBody.readUtf8 limit response.Content cancellation
            return objectOf body
        }

    let signingKeys cancellation =
        getJson (issuer + "/.well-known/jwks.json") cancellation

    type GrantResult =
        | Granted of JsonElement
        | Rejected of ProviderError

    let grant pairs cancellation =
        task {
            use request =
                new HttpRequestMessage(HttpMethod.Post, issuer + "/api/accounts/oauth/token")

            request.Content <- form pairs
            use! response = ProviderHttp.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
            let! body = HttpBody.readUtf8 limit response.Content cancellation

            if response.IsSuccessStatusCode then
                return Granted(objectOf body)
            else
                // Do not echo descriptions or response bodies: OAuth servers can echo credentials.
                let code =
                    try
                        optional "error" (objectOf body) |> Option.defaultValue "unknown_error"
                    // An unparseable or malformed error body is reported only as unknown_error.
                    with
                    | :? JsonException
                    | JsonValue.InvalidJson _
                    | ProviderErrors.Failure _ -> "unknown_error"

                let safe =
                    if
                        code.Length <= 80
                        && code |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_')
                    then
                        code
                    else
                        "unknown_error"

                return Rejected(ProviderErrors.oauthError response safe)
        }
