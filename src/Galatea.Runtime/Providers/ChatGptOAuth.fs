namespace Galatea.App.Providers

open System
open System.Buffers
open System.Buffers.Text
open System.Collections.Generic
open System.Net.Http
open System.Security.Cryptography
open System.Text.Json
open System.Threading.Tasks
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

    let objectOf (raw: string) =
        StrictJson.parseObject "ChatGPT authentication" raw

    let optional name value =
        ProviderJson.optionalText
            name
            (fun () -> "Expected a JSON string for ChatGPT authentication field: " + name)
            value

    let required name value =
        optional name value
        |> Result.bind (
            Option.filter (String.IsNullOrWhiteSpace >> not)
            >> ofOption ("Missing ChatGPT authentication field: " + name)
        )

    let private field name value =
        ProviderJson.field name value
        |> ofOption ("Missing ChatGPT authentication field: " + name)

    let private integer name value =
        ProviderJson.tryInt64 value
        |> ofOption ("Expected an integer for ChatGPT authentication field: " + name)

    let int64Field name value =
        field name value |> Result.bind (integer name)

    let private array name value =
        ProviderJson.tryItems value
        |> ofOption ("Expected an array for ChatGPT authentication field: " + name)

    let arrayField name value =
        field name value |> Result.bind (array name)

    let strings name values =
        values
        |> traverse (
            StrictJson.text
            >> ofOption ("Expected strings in ChatGPT authentication field: " + name)
        )

    let base64 (bytes: byte array) = Base64Url.EncodeToString bytes

    let random () =
        RandomNumberGenerator.GetBytes 32 |> base64

    type Identity =
        {
            subject: string
            email: string option
        }

    type Tokens =
        {
            accessToken: string
            refreshToken: string option
            idToken: string
            expiresAt: DateTimeOffset
            scopes: string list
        }

    type ChatGptRegistration =
        {
            clientId: string
            subject: string
            email: string option
            tokens: Tokens option
        }

    type Attempt =
        {
            state: string
            nonce: string
            verifier: string
            redirectUri: string
            existing: ChatGptRegistration option
        }

    let attempt redirectUri existing =
        {
            state = random ()
            nonce = random ()
            verifier = random ()
            redirectUri = redirectUri
            existing = existing
        }

    let form pairs =
        new FormUrlEncodedContent(pairs |> List.map (fun (k, v) -> KeyValuePair(k, v)))

    let authorizationUrl host consent attempt =
        let existing = attempt.existing

        let pairs =
            [
                "client_id", existing |> Option.map _.clientId |> Option.defaultValue dynamicClient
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
                | None -> ()
            ]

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

    let private base64UrlAlphabet =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_".AsSpan())

    let private isBase64Url (value: string) =
        let characters = value.AsSpan()

        not characters.IsEmpty
        // The .NET validator accepts whitespace and padding.
        && characters.IndexOfAnyExcept(base64UrlAlphabet) < 0
        && Base64Url.IsValid characters

    let private decodeBase64Url (value: string) =
        Base64Url.DecodeFromChars(value.AsSpan())

    let private invalidToken = "Invalid ChatGPT ID token."
    let private malformedTokenOrKeys = "Invalid ChatGPT ID token or signing keys."
    let private unsupportedKey = "Unsupported ChatGPT signing algorithm or key."
    let private rejectedToken = "ChatGPT ID-token signature or claims were rejected."

    let private tokenJson encoded =
        decodeBase64Url encoded
        |> Utf8.decode
        |> StrictJson.parseObject "ChatGPT ID token"
        |> Result.mapError (fun _ -> malformedTokenOrKeys)

    let private signingKey keys kid algorithm =
        let invalidSigningKeys = "Invalid ChatGPT signing keys."

        // A caller's JsonElement can contain malformed property names that make lookups throw.
        let isValidObject (value: JsonElement) =
            value.ValueKind = JsonValueKind.Object
            && (value.EnumerateObject() |> Seq.forall StrictJson.validPropertyName)

        result {
            do! check (isValidObject keys) invalidSigningKeys

            let! entries =
                ProviderJson.field "keys" keys
                |> Option.bind ProviderJson.tryItems
                |> Option.filter (List.forall isValidObject)
                |> ofOption invalidSigningKeys

            let! key =
                match
                    entries
                    |> List.filter (fun entry -> ProviderJson.peekText "kid" entry = Some kid)
                with
                | [ key ] -> Ok key
                | _ -> Error "ChatGPT signing key was not found or was ambiguous."

            let permitsSigning =
                ProviderJson.present "use" key
                |> Option.forall (fun value -> StrictJson.text value = Some "sig")

            let permitsVerification =
                ProviderJson.present "key_ops" key
                |> Option.forall (fun value ->
                    match array "key_ops" value |> Result.bind (strings "key_ops") with
                    | Ok operations -> List.contains "verify" operations
                    | Error _ -> false)

            do! check (permitsSigning && permitsVerification) "Invalid ID-token signing key use."

            do!
                check
                    (ProviderJson.present "alg" key
                     |> Option.forall (fun value -> StrictJson.text value = Some algorithm))
                    "ID-token signing algorithm mismatch."

            return key
        }

    let private keyBytes name key =
        ProviderJson.peekText name key
        |> Option.filter isBase64Url
        |> Option.map decodeBase64Url
        |> ofOption unsupportedKey

    let private verifySignature key algorithm (data: byte array) (signature: byte array) =
        result {
            match algorithm, ProviderJson.peekText "kty" key with
            | "RS256", Some "RSA" ->
                let! modulus = keyBytes "n" key
                let! exponent = keyBytes "e" key

                // Some providers report key size rounded to the next byte.
                let minimumSize =
                    modulus.Length > 256 || (modulus.Length = 256 && modulus[0] >= 0x80uy)

                let validExponent =
                    exponent[0] <> 0uy
                    && exponent[exponent.Length - 1] &&& 1uy = 1uy
                    && (exponent.Length > 1 || exponent[0] >= 3uy)

                do! check (minimumSize && modulus[0] <> 0uy && validExponent) unsupportedKey

                use rsa = RSA.Create()
                rsa.ImportParameters(RSAParameters(Modulus = modulus, Exponent = exponent))
                do! check (rsa.KeySize >= 2048) unsupportedKey

                return!
                    check
                        (signature.Length = modulus.Length
                         && rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                        rejectedToken
            | "ES256", Some "EC" when ProviderJson.peekText "crv" key = Some "P-256" ->
                let! x = keyBytes "x" key
                let! y = keyBytes "y" key
                do! check (x.Length = 32 && y.Length = 32) unsupportedKey

                use ec =
                    ECDsa.Create(ECParameters(Curve = ECCurve.NamedCurves.nistP256, Q = ECPoint(X = x, Y = y)))

                return!
                    check
                        (signature.Length = 64
                         && ec.VerifyData(
                             data,
                             signature,
                             HashAlgorithmName.SHA256,
                             DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                         ))
                        rejectedToken
            | _ -> return! Error unsupportedKey
        }

    let private identityClaims client nonce (now: DateTimeOffset) claims =
        result {
            let! expires = int64Field "exp" claims
            let! notBefore = ProviderJson.field "nbf" claims |> traverseOption (integer "nbf")
            let! issued = int64Field "iat" claims
            let! audience = field "aud" claims

            let! audiences =
                match StrictJson.text audience with
                | Some value -> Ok [ value ]
                | None -> array "aud" audience |> Result.bind (strings "aud")

            do!
                check
                    (match ProviderJson.field "azp" claims with
                     | Some party -> StrictJson.text party = Some client
                     | None -> audiences.Length <= 1)
                    "ChatGPT ID-token authorized party did not match."

            match nonce with
            | Some expected ->
                let! actual = optional "nonce" claims
                do! check (actual = Some expected) "ChatGPT ID-token nonce did not match."
            | None -> ()

            let! subject = required "sub" claims
            let! email = optional "email" claims
            let seconds = now.ToUnixTimeSeconds()

            do!
                check
                    (ProviderJson.peekText "iss" claims = Some issuer
                     && List.contains client audiences
                     && expires > seconds - 5L
                     && (notBefore |> Option.forall (fun value -> value <= seconds + 5L))
                     && issued <= seconds + 5L)
                    rejectedToken

            return { subject = subject; email = email }
        }

    let verifyIdentity
        (keys: JsonElement)
        client
        nonce
        (now: DateTimeOffset)
        (token: string)
        : Task<Result<Identity, string>> =
        let verified =
            try
                result {
                    do! check (not (String.IsNullOrEmpty token) && token.Length <= 131_072) invalidToken

                    let! encodedHeader, encodedPayload, encodedSignature =
                        match token.Split('.', 4) with
                        | [| header; payload; signature |] when
                            isBase64Url header && isBase64Url payload && isBase64Url signature
                            ->
                            Ok(header, payload, signature)
                        | _ -> Error invalidToken

                    let! header = tokenJson encodedHeader
                    do! check (not (fst (header.TryGetProperty "crit"))) "Unsupported critical ID-token header."

                    do!
                        check
                            (not (fst (header.TryGetProperty "enc") || fst (header.TryGetProperty "zip")))
                            invalidToken

                    let! kid =
                        required "kid" header
                        |> Result.mapError (fun _ -> "Missing ChatGPT signing key ID.")

                    let! algorithm = required "alg" header |> Result.mapError (fun _ -> unsupportedKey)
                    let! key = signingKey keys kid algorithm

                    let data = Utf8.encode (encodedHeader + "." + encodedPayload)
                    do! verifySignature key algorithm data (decodeBase64Url encodedSignature)

                    let! claims = tokenJson encodedPayload
                    return! identityClaims client nonce now claims
                }
            with
            | :? ArgumentException
            | :? FormatException
            | :? JsonException
            | :? CryptographicException -> Error malformedTokenOrKeys

        Task.FromResult verified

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
                {
                    accessToken = access
                    refreshToken = refresh
                    idToken = idToken
                    expiresAt = now.AddSeconds(float lifetime)
                    scopes = granted
                }
        }

    /// GETs one JSON object. A refusal is described by `failure`; its body may echo credentials and is not read.
    let internal getJsonUsing
        (client: HttpClient)
        (headers: (string * string) list)
        (failure: string)
        (url: string)
        cancellation
        =
        task {
            try
                use request = new HttpRequestMessage(HttpMethod.Get, url)

                for name, value in headers do
                    request.Headers.Add(name, value)

                use! response =
                    client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

                if not response.IsSuccessStatusCode then
                    return Error(ProviderErrors.credentialFailure response failure)
                else
                    let! body = HttpBody.readUtf8 limit response.Content cancellation
                    return objectOf body |> Result.mapError ProviderErrors.localError
            with
            | :? HttpRequestException
            | :? System.Net.Sockets.SocketException
            | :? System.IO.IOException
            | :? System.IO.InvalidDataException
            | :? OperationCanceledException ->
                return
                    Error(ProviderErrors.notSentError (HttpRequestException "ChatGPT authentication transport failed."))
        }

    let getJsonWith headers failure url cancellation =
        getJsonUsing ProviderClient.http headers failure url cancellation

    let getJson url cancellation =
        getJsonWith [] "ChatGPT authentication discovery failed." url cancellation

    let signingKeys cancellation =
        getJson (issuer + "/.well-known/jwks.json") cancellation

    [<RequireQualifiedAccess; NoComparison>]
    type GrantFailure =
        /// The server refused the grant with this safe OAuth error code.
        | Rejected of error: Galatea.Agent.ProviderError * code: string
        /// The request failed before its form body was sent, so the server cannot have consumed the grant.
        | NotSent of Galatea.Agent.ProviderError
        | Uncertain of Galatea.Agent.ProviderError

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

    let internal grantUsing (client: HttpClient) pairs cancellation =
        task {
            let content = new SendTrackingContent(pairs)

            use request =
                new HttpRequestMessage(HttpMethod.Post, issuer + "/api/accounts/oauth/token", Content = content)

            try
                let! sent =
                    task {
                        try
                            let! response =
                                client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

                            return Ok response
                        with
                        | :? HttpRequestException
                        | :? System.Net.Sockets.SocketException
                        | :? System.IO.IOException
                        | :? OperationCanceledException as failure when not content.Started ->
                            return Error(ProviderErrors.notSentError failure)
                    }

                match sent with
                | Error failure -> return Error(GrantFailure.NotSent failure)
                | Ok response ->
                    use response = response
                    let! body = HttpBody.readUtf8 limit response.Content cancellation

                    if response.IsSuccessStatusCode then
                        return
                            objectOf body
                            |> Result.mapError (ProviderErrors.localError >> GrantFailure.Uncertain)
                    else
                        // Do not echo descriptions or response bodies: OAuth servers can echo credentials.
                        let code =
                            objectOf body
                            |> Result.toOption
                            |> Option.bind (ProviderJson.peekText "error")
                            |> Option.filter (fun c ->
                                c.Length <= 80
                                && Seq.forall (fun ch -> Char.IsAsciiLetterOrDigit ch || ch = '_') c)
                            |> Option.defaultValue "unknown_error"

                        let error = ProviderErrors.oauthError response code

                        return
                            if
                                response.StatusCode = System.Net.HttpStatusCode.RequestTimeout
                                || response.StatusCode = System.Net.HttpStatusCode.TooManyRequests
                                || int response.StatusCode >= 500
                            then
                                Error(GrantFailure.Uncertain error)
                            else
                                Error(GrantFailure.Rejected(error, code))
            with
            | :? HttpRequestException
            | :? System.Net.Sockets.SocketException
            | :? System.IO.IOException
            | :? System.IO.InvalidDataException
            | :? OperationCanceledException ->
                return
                    Error(
                        GrantFailure.Uncertain(
                            ProviderErrors.notSentError (HttpRequestException "ChatGPT token exchange did not finish.")
                        )
                    )
        }

    let grant pairs cancellation =
        grantUsing ProviderClient.http pairs cancellation
