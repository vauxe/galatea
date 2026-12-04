namespace Galatea.App.Providers

open System
open System.Collections.Generic
open System.Net.Http
open System.Security.Cryptography
open System.Text.Json
open Galatea.App.Common
open Microsoft.IdentityModel.JsonWebTokens
open Microsoft.IdentityModel.Tokens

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

    type Registration =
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
            existing: Registration option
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

    let private tokenJson (encoded: string) =
        // IdentityModel accepts repeated members and coerces some claim types.
        use document =
            JsonDocument.Parse(
                ReadOnlyMemory(Base64UrlEncoder.DecodeBytes encoded),
                JsonDocumentOptions(AllowDuplicateProperties = false)
            )

        document.RootElement.Clone()

    let verifyIdentity (keys: JsonElement) client nonce (now: DateTimeOffset) (token: string) =
        task {
            let handler = JsonWebTokenHandler(MaximumTokenSizeInBytes = 131_072)

            let parsed =
                try
                    result {
                        do! check (token.Length <= 131_072 && handler.CanReadToken token) "Invalid ChatGPT ID token."
                        let jwt = handler.ReadJsonWebToken token
                        do! check (not jwt.IsEncrypted) "Invalid ChatGPT ID token."
                        let header = tokenJson jwt.EncodedHeader
                        do! check (not (fst (header.TryGetProperty "crit"))) "Unsupported critical ID-token header."
                        do! check (not (String.IsNullOrWhiteSpace jwt.Kid)) "Missing ChatGPT signing key ID."

                        do! check (keys.ValueKind = JsonValueKind.Object) "Invalid ChatGPT signing keys."
                        let jwks = JsonWebKeySet(keys.GetRawText())

                        let! key =
                            match jwks.Keys |> Seq.filter (fun key -> key.Kid = jwt.Kid) |> Seq.toList with
                            | [ key ] -> Ok key
                            | _ -> Error "ChatGPT signing key was not found or was ambiguous."

                        do! check (isNull key.Use || key.Use = "sig") "Invalid ID-token signing key use."
                        do! check (isNull key.Alg || key.Alg = jwt.Alg) "ID-token signing algorithm mismatch."

                        do!
                            check
                                (match jwt.Alg, key.Kty with
                                 | "RS256", "RSA" -> key.KeySize >= 2048
                                 | "ES256", "EC" -> key.Crv = "P-256"
                                 | _ -> false)
                                "Unsupported ChatGPT signing algorithm or key."

                        let claims = tokenJson jwt.EncodedPayload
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

                        let parameters =
                            TokenValidationParameters(
                                ValidateIssuer = true,
                                ValidIssuer = issuer,
                                ValidateAudience = true,
                                ValidAudience = client,
                                IgnoreTrailingSlashWhenValidatingAudience = false,
                                ValidateIssuerSigningKey = true,
                                IssuerSigningKey = key,
                                TryAllIssuerSigningKeys = false,
                                RequireSignedTokens = true,
                                RequireExpirationTime = true,
                                ValidateLifetime = true,
                                LifetimeValidator =
                                    LifetimeValidator(fun _ _ _ _ ->
                                        expires > seconds - 5L
                                        && (notBefore |> Option.forall (fun value -> value <= seconds + 5L))
                                        && issued <= seconds + 5L)
                            )

                        return jwt, parameters, { subject = subject; email = email }
                    }
                with
                | :? ArgumentException
                | :? FormatException
                | :? JsonException
                | :? SecurityTokenException -> Error "Invalid ChatGPT ID token or signing keys."

            match parsed with
            | Error reason -> return Error reason
            | Ok(jwt, parameters, identity) ->
                let! validated = handler.ValidateTokenAsync(jwt, parameters)

                return
                    if validated.IsValid then
                        Ok identity
                    else
                        Error "ChatGPT ID-token signature or claims were rejected."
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
                {
                    accessToken = access
                    refreshToken = refresh
                    idToken = idToken
                    expiresAt = now.AddSeconds(float lifetime)
                    scopes = granted
                }
        }

    let internal getJsonUsing
        (client: HttpClient)
        (headers: (string * string) list)
        defaultFailure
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
                    let! body =
                        match defaultFailure with
                        | Some text -> System.Threading.Tasks.Task.FromResult text
                        | None -> HttpBody.readUtf8 limit response.Content cancellation

                    return Error(ProviderErrors.credentialFailure response body)
                else
                    let! body = HttpBody.readUtf8 limit response.Content cancellation
                    return objectOf body |> Result.mapError localError
            with
            | :? HttpRequestException
            | :? System.Net.Sockets.SocketException
            | :? System.IO.IOException
            | :? System.IO.InvalidDataException
            | :? OperationCanceledException ->
                return
                    Error(
                        ProviderErrors.notSentError (HttpRequestException "ChatGPT authentication transport failed."),
                        None
                    )
        }

    let getJsonWith headers defaultFailure url cancellation =
        getJsonUsing ProviderClient.http headers defaultFailure url cancellation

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

                        let error = ProviderErrors.oauthError response code

                        return
                            if
                                response.StatusCode = System.Net.HttpStatusCode.RequestTimeout
                                || response.StatusCode = System.Net.HttpStatusCode.TooManyRequests
                                || int response.StatusCode >= 500
                            then
                                Uncertain(fst error)
                            else
                                Rejected error
            with
            | :? HttpRequestException
            | :? System.Net.Sockets.SocketException
            | :? System.IO.IOException
            | :? System.IO.InvalidDataException
            | :? OperationCanceledException ->
                return
                    Uncertain(
                        ProviderErrors.notSentError (HttpRequestException "ChatGPT token exchange did not finish.")
                    )
        }

    let grant pairs cancellation =
        grantUsing ProviderClient.http pairs cancellation
