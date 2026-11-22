namespace Galatea.App.Providers

open System
open System.Collections.Generic
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Galatea.App.Common

/// SIWC wire contracts. Tokens are opaque except for the verified OIDC identity.
module internal ChatGptOAuth =
    open ResultWorkflow

    let issuer = "https://auth.openai.com"
    let resource = "https://api.openai.com/v1"
    let permission = "chatgpt.tokens.use.direct"
    let scopes = "openid profile email offline_access resource.invoke " + permission
    let dynamicClient = "dynamic_agent_client"
    let usageUrl = "https://chatgpt.com/settings/usage"
    let limit = 1024 * 1024

    let localError message = ProviderErrors.localError message, None

    let orRaise outcome =
        outcome
        |> Result.defaultWith (fun (error, code) -> raise (ProviderErrors.Failure(error, code)))

    let objectOf (raw: string) =
        StrictJson.parseObject "ChatGPT authentication" raw

    let optional name (value: JsonElement) =
        match ProviderJson.field name value with
        | None -> Ok None
        | Some field when field.ValueKind = JsonValueKind.Null -> Ok None
        | Some field ->
            StrictJson.text field
            |> Option.map Some
            |> ofOption ("Expected a JSON string for ChatGPT authentication field: " + name)

    let required name value =
        optional name value
        |> Result.bind (
            Option.filter (String.IsNullOrWhiteSpace >> not)
            >> ofOption ("Missing ChatGPT authentication field: " + name)
        )

    let private field name value =
        ProviderJson.field name value
        |> ofOption ("Missing ChatGPT authentication field: " + name)

    let private integer name (value: JsonElement) =
        match value.ValueKind, value with
        | JsonValueKind.Number, value ->
            match value.TryGetInt64() with
            | true, number -> Ok number
            | _ -> Error("Expected an integer for ChatGPT authentication field: " + name)
        | _ -> Error("Expected an integer for ChatGPT authentication field: " + name)

    let int64Field name value =
        field name value |> Result.bind (integer name)

    let private array name (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Array then
            Ok(value.EnumerateArray() |> Seq.toList)
        else
            Error("Expected an array for ChatGPT authentication field: " + name)

    let arrayField name value =
        field name value |> Result.bind (array name)

    let strings name values =
        values
        |> traverse (
            StrictJson.text
            >> ofOption ("Expected strings in ChatGPT authentication field: " + name)
        )

    let base64 (bytes: byte array) =
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let random () =
        RandomNumberGenerator.GetBytes 32 |> base64

    let private decode64 (value: string) =
        let padded = value.Replace('-', '+').Replace('_', '/')
        let padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=')
        let output = Array.zeroCreate<byte> (padded.Length / 4 * 3)

        match Convert.TryFromBase64String(padded, output.AsSpan()) with
        | true, count -> Ok(Array.truncate count output)
        | _ -> Error "Invalid base64 in ChatGPT signing data."

    let private tokenObject value =
        decode64 value
        |> Result.bind (fun bytes ->
            try
                Utf8.decode bytes |> objectOf
            with :? DecoderFallbackException ->
                Error "Invalid UTF-8 in ChatGPT ID token.")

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

    type CallbackFailure =
        | ConsentDenied
        | InvalidCallback of string

    let callback attempt (query: string) =
        let fields = Dictionary<string, string>(StringComparer.Ordinal)
        let invalid reason = Error(InvalidCallback reason)

        let decode (value: string) =
            Uri.UnescapeDataString(value.Replace('+', ' '))

        let get key =
            match fields.TryGetValue key with
            | true, value -> Some value
            | _ -> None

        result {
            for field in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries) do
                let pair = field.Split('=', 2)
                let value = if pair.Length = 2 then decode pair[1] else ""

                if not (fields.TryAdd(decode pair[0], value)) then
                    return! invalid "Duplicate OAuth callback field."

            if get "state" <> Some attempt.state then
                return! invalid "ChatGPT sign-in state did not match."

            if (get "error").IsSome then
                return! Error ConsentDenied

            let! code =
                get "code"
                |> Option.filter (String.IsNullOrWhiteSpace >> not)
                |> ofOption (InvalidCallback "ChatGPT callback omitted its code.")

            let! client =
                match attempt.existing, get "client_id" with
                | Some registration, None -> Ok registration.clientId
                | Some registration, Some client when client = registration.clientId -> Ok client
                | None, Some client when not (String.IsNullOrWhiteSpace client) && client <> dynamicClient -> Ok client
                | _ -> invalid "ChatGPT callback did not identify the expected client registration."

            return client, code
        }

    let private verifySignature algorithm key (data: byte array) (signature: byte array) =
        let parameter name =
            required name key |> Result.bind decode64

        result {
            let! keyType = required "kty" key

            // The BCL verifies the signature and rejects keys with invalid parameters.
            try
                match algorithm, keyType with
                | "RS256", "RSA" ->
                    let! modulus = parameter "n"
                    let! exponent = parameter "e"
                    use rsa = RSA.Create()
                    rsa.ImportParameters(RSAParameters(Modulus = modulus, Exponent = exponent))

                    return
                        rsa.KeySize >= 2048
                        && rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                | "ES256", "EC" ->
                    let! curve = required "crv" key
                    do! check (curve = "P-256") "Invalid ChatGPT signing key curve."
                    let! x = parameter "x"
                    let! y = parameter "y"

                    use ec =
                        ECDsa.Create(ECParameters(Curve = ECCurve.NamedCurves.nistP256, Q = ECPoint(X = x, Y = y)))

                    return
                        ec.VerifyData(
                            data,
                            signature,
                            HashAlgorithmName.SHA256,
                            DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                        )
                | _ -> return false
            with
            | :? CryptographicException
            | :? ArgumentException -> return! Error "Invalid ChatGPT signing key or signature."
        }

    let verifyIdentity keys client nonce (now: DateTimeOffset) (token: string) =
        result {
            let parts = token.Split '.'
            do! check (parts.Length = 3 && token.Length <= 131072) "Invalid ChatGPT ID token."
            let! header = tokenObject parts[0]
            let! claims = tokenObject parts[1]
            let! algorithm = required "alg" header
            do! check (not (fst (header.TryGetProperty "crit"))) "Unsupported critical ID-token header."
            let! kid = required "kid" header
            let! keys = arrayField "keys" keys

            let! matches =
                keys
                |> traverse (fun key -> optional "kid" key |> Result.map (fun id -> id, key))
                |> Result.map (List.choose (fun (id, key) -> if id = Some kid then Some key else None))

            let! key =
                match matches with
                | [ key ] -> Ok key
                | _ -> Error "ChatGPT signing key was not found or was ambiguous."

            let! keyUse = optional "use" key
            do! check (Option.forall ((=) "sig") keyUse) "Invalid ID-token signing key use."
            let! keyAlgorithm = optional "alg" key
            do! check (Option.forall ((=) algorithm) keyAlgorithm) "ID-token signing algorithm mismatch."
            let data = Utf8.encode (parts[0] + "." + parts[1])
            let! signature = decode64 parts[2]
            let! valid = verifySignature algorithm key data signature
            do! check valid "ChatGPT ID-token signature was rejected."
            let! tokenIssuer = required "iss" claims
            do! check (tokenIssuer = issuer) "ChatGPT ID-token issuer did not match."

            let! audience = field "aud" claims

            let! audiences =
                match StrictJson.text audience with
                | Some value -> Ok [ value ]
                | None -> array "aud" audience |> Result.bind (strings "aud")

            do! check (List.contains client audiences) "ChatGPT ID-token audience did not match."
            let! party = optional "azp" claims

            do!
                check
                    (party |> Option.map ((=) client) |> Option.defaultValue (audiences.Length <= 1))
                    "ChatGPT ID-token authorized party did not match."

            let seconds = now.ToUnixTimeSeconds()
            let! expires = int64Field "exp" claims
            let! issued = int64Field "iat" claims
            do! check (expires > seconds - 5L && issued <= seconds + 5L) "ChatGPT ID token is expired or not yet valid."
            let! notBefore = ProviderJson.field "nbf" claims |> traverseOption (integer "nbf")

            do!
                check
                    (Option.forall (fun value -> value <= seconds + 5L) notBefore)
                    "ChatGPT ID token is not yet valid."

            match nonce with
            | Some expected ->
                let! actual = optional "nonce" claims
                do! check (actual = Some expected) "ChatGPT ID-token nonce did not match."
            | None -> ()

            let! subject = required "sub" claims
            let! email = optional "email" claims
            return { subject = subject; email = email }
        }

    let tokens (now: DateTimeOffset) (previous: Tokens option) root =
        result {
            let! tokenType = required "token_type" root
            do! check (tokenType.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) "Unsupported ChatGPT token type."
            let! lifetime = int64Field "expires_in" root
            do! check (lifetime > 0L && lifetime <= 86400L) "Invalid ChatGPT access-token lifetime."

            let! id = optional "id_token" root

            let! idToken =
                id
                |> Option.orElse (Option.map _.idToken previous)
                |> ofOption "Missing ChatGPT ID token."

            let! scope = optional "scope" root

            let granted =
                scope
                |> Option.map (fun value -> value.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
                |> Option.orElse (Option.map _.scopes previous)
                |> Option.defaultValue []

            let! refresh = optional "refresh_token" root
            let refresh = refresh |> Option.filter (String.IsNullOrWhiteSpace >> not)

            do!
                check
                    (previous.IsNone || refresh.IsSome)
                    "ChatGPT refresh omitted its replacement refresh token. Sign in again."

            let! access = required "access_token" root

            return
                { accessToken = access
                  refreshToken = refresh
                  idToken = idToken
                  expiresAt = now.AddSeconds(float lifetime)
                  scopes = granted }
        }

    let getJsonWith (headers: (string * string) list) defaultFailure (url: string) cancellation =
        task {
            use request = new HttpRequestMessage(HttpMethod.Get, url)

            for name, value in headers do
                request.Headers.Add(name, value)

            use! response =
                ProviderClient.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

            if not response.IsSuccessStatusCode then
                let! body =
                    match defaultFailure with
                    | Some text -> System.Threading.Tasks.Task.FromResult text
                    | None -> HttpBody.readUtf8 limit response.Content cancellation

                return Error(ProviderErrors.credentialFailure response body)
            else
                let! body = HttpBody.readUtf8 limit response.Content cancellation
                return objectOf body |> Result.mapError localError
        }

    let getJson url cancellation =
        getJsonWith [] (Some "ChatGPT authentication discovery failed.") url cancellation

    let signingKeys cancellation =
        getJson (issuer + "/.well-known/jwks.json") cancellation

    type GrantResult =
        | Granted of JsonElement
        | InvalidReply of string
        | Rejected of error: Galatea.Agent.ProviderError * code: string option
        /// The request failed before its form body was sent, so the server cannot have consumed the grant.
        | NotSent of Galatea.Agent.ProviderError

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
                            ProviderClient.http.SendAsync(
                                request,
                                HttpCompletionOption.ResponseHeadersRead,
                                cancellation
                            )

                        return Ok response
                    with
                    | :? HttpRequestException
                    | :? OperationCanceledException as failure when not content.Started ->
                        return Error(ProviderErrors.notSentError failure)
                }

            match sent with
            | Error failure -> return NotSent failure
            | Ok response ->
                use response = response
                let! body = HttpBody.readUtf8 limit response.Content cancellation

                if response.IsSuccessStatusCode then
                    return
                        match objectOf body with
                        | Ok root -> Granted root
                        | Error reason -> InvalidReply reason
                else
                    // Do not echo descriptions or response bodies: OAuth servers can echo credentials.
                    let code =
                        StrictJson.parseObject "ChatGPT authentication" body
                        |> Result.toOption
                        |> Option.bind (ProviderJson.peekText "error")
                        |> Option.filter (fun c ->
                            c.Length <= 80
                            && Seq.forall (fun ch -> Char.IsAsciiLetterOrDigit ch || ch = '_') c)
                        |> Option.defaultValue "unknown_error"

                    return Rejected(ProviderErrors.oauthError response code)
        }
