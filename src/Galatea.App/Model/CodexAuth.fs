namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks

// Reuses the owner's `codex login` session for the `openai-chatgpt` provider. Galatea never logs in or impersonates
// another client; it reads and refreshes the existing credential.
module CodexAuth =

    // Refresh is a stateless token exchange; it never opens a browser or callback server.
    let private clientId = "app_EMoamEEZ73f0CkXaXp7hrann"
    let private tokenUrl = "https://auth.openai.com/oauth/token"

    // A dedicated client for the token endpoint with redirects DISABLED: the refresh_token rides the POST body, and .NET
    // would re-send that body on a 307/308 — so a redirect must be treated as a failed refresh, never a chance to forward
    // the credential to the redirect target. (A token endpoint never legitimately redirects.)
    let private authHttp =
        new HttpClient(
            new SocketsHttpHandler(
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                ConnectTimeout = TimeSpan.FromSeconds 10.0,
                AutomaticDecompression = Net.DecompressionMethods.All
            ),
            Timeout = TimeSpan.FromSeconds 30.0
        )

    // The JWT claim namespace carrying the ChatGPT account id (sent as the `chatgpt-account-id` request header).
    let private authClaim = "https://api.openai.com/auth"

    // An honest `name/version (os; arch)` User-Agent. A UA-less request to the ChatGPT backend would be a clear fingerprint
    // anomaly, so we always send one — under our own name (galatea), never another client's.
    let private userAgent =
        let ver =
            try
                match Reflection.Assembly.GetExecutingAssembly().GetName().Version with
                | null -> "0"
                | v -> v.ToString()
            with _ ->
                "0"

        let os =
            if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
                "windows"
            elif RuntimeInformation.IsOSPlatform OSPlatform.OSX then
                "macos"
            elif RuntimeInformation.IsOSPlatform OSPlatform.Linux then
                "linux"
            else
                "unknown"

        let release =
            try
                Environment.OSVersion.Version.ToString()
            with _ ->
                "0"
        // lower-case arch ("x64"/"arm64"), as Node (os.arch()) and codex (os_info) report — not .NET's "X64"
        let arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()
        sprintf "galatea/%s (%s %s; %s)" ver os release arch // e.g. "galatea/1.0.0.0 (linux 6.6.0.0; x64)"

    type Tokens =
        { idToken: string
          accessToken: string
          refreshToken: string
          accountId: string
          refreshAfter: DateTimeOffset option }

    // Permanent token rejection stops retries; transport/server failures retain current auth; success adopts rotations.
    type RefreshOutcome =
        | Refreshed of Tokens
        | PermanentFailure of string
        | TransientFailure of string

    // The credential file `codex login` writes. Honor $CODEX_HOME (as codex does), else ~/.codex/auth.json.
    let defaultAuthPath () : string =
        let home =
            match Environment.GetEnvironmentVariable "CODEX_HOME" with
            | null
            | "" -> Path.Combine(Layout.expandHome "~", ".codex")
            | value when not (Path.IsPathFullyQualified value) ->
                raise (FormatException "CODEX_HOME must be an absolute path when set.")
            | value ->
                try
                    Path.GetFullPath value
                with
                | :? ArgumentException
                | :? NotSupportedException
                | :? PathTooLongException ->
                    raise (FormatException "CODEX_HOME must be a valid absolute path when set.")

        Path.Combine(home, "auth.json")

    // This is deliberately stricter than Serde's modeled-field duplicate check: an unknown auth/JWT extension may become
    // authority-bearing after a schema update, so no duplicate name is allowed to acquire parser-dependent meaning.
    let private hasUniqueProperties (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            false
        else
            let names = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
            value.EnumerateObject() |> Seq.forall (fun property -> names.Add property.Name)

    // Decode exactly the URL_SAFE_NO_PAD form used by Codex. Reject padding, standard-base64 characters, ignored
    // whitespace, and non-canonical trailing bits before any JWT claim can become credential authority.
    let private base64UrlDecode (segment: string) : byte[] =
        let isAlphabet value =
            (value >= 'A' && value <= 'Z')
            || (value >= 'a' && value <= 'z')
            || (value >= '0' && value <= '9')
            || value = '-'
            || value = '_'

        if segment.Length % 4 = 1 || segment |> Seq.exists (isAlphabet >> not) then
            invalidArg (nameof segment) "JWT segments must use canonical base64url without padding."

        let normalized = segment.Replace('-', '+').Replace('_', '/')

        let padded =
            match normalized.Length % 4 with
            | 2 -> normalized + "=="
            | 3 -> normalized + "="
            | _ -> normalized

        let decoded = Convert.FromBase64String padded

        let canonical =
            Convert.ToBase64String(decoded).TrimEnd('=').Replace('+', '-').Replace('/', '_')

        if canonical <> segment then
            invalidArg (nameof segment) "JWT segments must use canonical base64url without padding."

        decoded

    // Parse a JWT payload (the middle segment) to a JSON OBJECT, or None if it isn't a well-formed 3-part JWT whose payload
    // is an object. Requiring an object keeps expiryOf/accountIdOf TOTAL: JsonElement.TryGetProperty throws on a non-object,
    // and a JWT segment can base64-decode to a valid non-object JSON (array/scalar) — which must degrade to "no exp / no
    // account id" (→ refresh / reject), never throw and reject an otherwise-recoverable session.
    let private jwtPayload (jwt: string) : JsonElement option =
        try
            match jwt.Split '.' with
            | [| header; payload; signature |] when header <> "" && payload <> "" && signature <> "" ->
                use doc = JsonDocument.Parse(base64UrlDecode payload)
                let root = doc.RootElement

                if root.ValueKind = JsonValueKind.Object && hasUniqueProperties root then
                    Some(root.Clone())
                else
                    None
            | _ -> None
        with _ ->
            None

    // The access-token JWT's `exp` (unix seconds) as an absolute time. None when absent/unparseable/out-of-range; callers
    // then use Codex's persisted last_refresh fallback. FromUnixTimeSeconds errors never escape this boundary.
    let expiryOf (accessToken: string) : DateTimeOffset option =
        jwtPayload accessToken
        |> Option.bind (fun payload -> ModelCommon.tryProp payload "exp")
        |> Option.bind (fun value ->
            match
                if value.ValueKind = JsonValueKind.Number then
                    value.TryGetInt64()
                else
                    false, 0L
            with
            | true, seconds ->
                try
                    Some(DateTimeOffset.FromUnixTimeSeconds seconds)
                with _ ->
                    None // FromUnixTimeSeconds throws out of range
            | _ -> None)

    let private refreshWindow = TimeSpan.FromMinutes 5.0
    let private noExpiryRefreshInterval = TimeSpan.FromDays 8.0

    let private timestamp (value: JsonElement option) =
        value
        |> Option.bind (fun item ->
            if item.ValueKind <> JsonValueKind.String then
                None
            else
                let text = item.GetString()

                let hasTime = text.Length >= 20 && (text[10] = 'T' || text[10] = 't')

                let hasOffset =
                    text.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
                    || (text.Length >= 25
                        && (text[text.Length - 6] = '+' || text[text.Length - 6] = '-')
                        && text[text.Length - 3] = ':')

                match hasTime && hasOffset, item.TryGetDateTimeOffset() with
                | true, (true, parsed) -> Some parsed
                | _ -> None)

    // Codex refreshes five minutes before a JWT exp. If exp is unavailable, it uses the persisted last_refresh and an
    // eight-day interval. Managed ChatGPT credentials without last_refresh are rejected by parse, as Codex cannot expose
    // their bearer through get_token_data either.
    let private refreshAfterOf accessToken (lastRefresh: DateTimeOffset option) =
        match expiryOf accessToken with
        | Some expires -> Some(expires.Subtract refreshWindow)
        | None ->
            lastRefresh
            |> Option.map (fun refreshed -> refreshed.Add noExpiryRefreshInterval)

    // The ChatGPT account id from a token JWT (auth."chatgpt_account_id"). "" when absent (tryProp/strProp guard
    // non-object claims for us, so this stays total).
    let accountIdOf (token: string) : string =
        jwtPayload token
        |> Option.bind (fun payload -> ModelCommon.tryProp payload authClaim)
        |> Option.filter hasUniqueProperties
        |> Option.map (fun claim -> ModelCommon.strProp claim "chatgpt_account_id" "")
        |> Option.defaultValue ""

    // The outer option reports whether the JSON type is valid; the inner option is the nullable/missing field. This mirrors
    // serde's Option<T> boundary in Codex: absence and null are None, while a present value of the wrong type rejects the JWT.
    let private optionalString (owner: JsonElement) field : string option option =
        match ModelCommon.tryProp owner field with
        | None -> Some None
        | Some value when value.ValueKind = JsonValueKind.Null -> Some None
        | Some value when value.ValueKind = JsonValueKind.String -> Some(value.GetString() |> Option.ofObj)
        | Some _ -> None

    let private optionalObject (owner: JsonElement) field : JsonElement option option =
        match ModelCommon.tryProp owner field with
        | None -> Some None
        | Some value when value.ValueKind = JsonValueKind.Null -> Some None
        | Some value when value.ValueKind = JsonValueKind.Object -> Some(Some value)
        | Some _ -> None

    let private defaultFalseBool (owner: JsonElement) field : bool option =
        match ModelCommon.tryProp owner field with
        | None -> Some false
        | Some value when value.ValueKind = JsonValueKind.True -> Some true
        | Some value when value.ValueKind = JsonValueKind.False -> Some false
        | Some _ -> None

    let private requiredString (owner: JsonElement) field =
        match optionalString owner field with
        | Some(Some _) -> true
        | _ -> false

    let private requiredBool (owner: JsonElement) field =
        match ModelCommon.tryProp owner field with
        | Some value when value.ValueKind = JsonValueKind.True || value.ValueKind = JsonValueKind.False -> true
        | _ -> false

    let private optionalObjectMatches (owner: JsonElement) field predicate =
        match ModelCommon.tryProp owner field with
        | None -> true
        | Some value when value.ValueKind = JsonValueKind.Null -> true
        | Some value when value.ValueKind = JsonValueKind.Object -> predicate value
        | Some _ -> false

    let private tokenObjectShapeIsValid (tokens: JsonElement) =
        hasUniqueProperties tokens
        && requiredString tokens "id_token"
        && requiredString tokens "access_token"
        && requiredString tokens "refresh_token"
        && (optionalString tokens "account_id" |> Option.isSome)

    let private bedrockShapeIsValid (bedrock: JsonElement) =
        hasUniqueProperties bedrock
        && requiredString bedrock "api_key"
        && requiredString bedrock "region"

    let private agentIdentityRecordShapeIsValid (record: JsonElement) =
        hasUniqueProperties record
        && requiredString record "agent_runtime_id"
        && requiredString record "agent_private_key"
        && requiredString record "account_id"
        && requiredString record "chatgpt_user_id"
        && (optionalString record "email" |> Option.isSome)
        && requiredString record "plan_type"
        && requiredBool record "chatgpt_account_is_fedramp"
        && (optionalString record "task_id" |> Option.isSome)

    let private authModes =
        set
            [ "apikey"
              "chatgpt"
              "chatgptAuthTokens"
              "headers"
              "agentIdentity"
              "personalAccessToken"
              "bedrockApiKey" ]

    let private authJsonShapeIsValid (root: JsonElement) =
        let authModeIsValid =
            match optionalString root "auth_mode" with
            | Some None -> true
            | Some(Some mode) -> authModes.Contains mode
            | None -> false

        let lastRefreshIsValid =
            match ModelCommon.tryProp root "last_refresh" with
            | None -> true
            | Some value when value.ValueKind = JsonValueKind.Null -> true
            | Some value -> timestamp (Some value) |> Option.isSome

        let agentIdentityIsValid =
            match ModelCommon.tryProp root "agent_identity" with
            | None -> true
            | Some value when value.ValueKind = JsonValueKind.Null || value.ValueKind = JsonValueKind.String -> true
            | Some value when value.ValueKind = JsonValueKind.Object -> agentIdentityRecordShapeIsValid value
            | Some _ -> false

        hasUniqueProperties root
        && authModeIsValid
        && (optionalString root "OPENAI_API_KEY" |> Option.isSome)
        && optionalObjectMatches root "tokens" tokenObjectShapeIsValid
        && lastRefreshIsValid
        && agentIdentityIsValid
        && (optionalString root "personal_access_token" |> Option.isSome)
        && optionalObjectMatches root "bedrock_api_key" bedrockShapeIsValid

    let private workspacePlans =
        set
            [ "team"
              "self_serve_business_usage_based"
              "business"
              "enterprise_cbp_usage_based"
              "enterprise"
              "hc"
              "education"
              "edu" ]

    type private ChatGptIdentity =
        { userId: string option
          isWorkspace: bool
          isFedRamp: bool }

    let private identityOf (idToken: string) : ChatGptIdentity option =
        jwtPayload idToken
        |> Option.bind (fun payload ->
            match
                optionalString payload "email",
                optionalObject payload "https://api.openai.com/profile",
                optionalObject payload authClaim
            with
            | Some _, Some profile, Some auth ->
                let profileIsValid =
                    profile
                    |> Option.forall (fun value ->
                        hasUniqueProperties value && (optionalString value "email" |> Option.isSome))

                match profileIsValid, auth with
                | false, _ -> None
                | true, None ->
                    Some
                        { userId = None
                          isWorkspace = false
                          isFedRamp = false }
                | true, Some claim when hasUniqueProperties claim ->
                    match
                        optionalString claim "chatgpt_plan_type",
                        optionalString claim "chatgpt_user_id",
                        optionalString claim "user_id",
                        optionalString claim "chatgpt_account_id",
                        defaultFalseBool claim "chatgpt_account_is_fedramp"
                    with
                    | Some plan, Some chatGptUser, Some fallbackUser, Some _, Some isFedRamp ->
                        Some
                            { userId = chatGptUser |> Option.orElse fallbackUser
                              isWorkspace =
                                plan |> Option.map _.ToLowerInvariant() |> Option.exists workspacePlans.Contains
                              isFedRamp = isFedRamp }
                    | _ -> None
                | true, Some _ -> None
            | _ -> None)

    type private ChatGptPrincipal =
        { accountId: string
          userId: string option
          isWorkspace: bool }

    let private principalOf (tokens: Tokens) : ChatGptPrincipal option =
        identityOf tokens.idToken
        |> Option.bind (fun identity ->
            if
                String.IsNullOrWhiteSpace tokens.accountId
                || (identity.isWorkspace
                    && (identity.userId |> Option.forall String.IsNullOrWhiteSpace))
            then
                None
            else
                Some
                    { accountId = tokens.accountId
                      userId = identity.userId
                      isWorkspace = identity.isWorkspace })

    let private isFedRampAccount (tokens: Tokens) : bool =
        identityOf tokens.idToken |> Option.exists _.isFedRamp

    let private principalKey (principal: ChatGptPrincipal) =
        JsonSerializer.Serialize
            {| account_id = principal.accountId
               chatgpt_user_id = principal.userId |> Option.defaultValue ""
               is_workspace = principal.isWorkspace |}

    // Match Codex AuthDotJson.resolved_mode for the one file-backed mode Galatea can safely refresh. An explicit mode wins;
    // without one, the newer credential forms and OPENAI_API_KEY take precedence over any residual OAuth tokens.
    let private isManagedChatGpt (root: JsonElement) =
        let present name =
            ModelCommon.tryProp root name
            |> Option.exists (fun value -> value.ValueKind <> JsonValueKind.Null)

        let inferred () =
            not (
                present "personal_access_token"
                || present "bedrock_api_key"
                || present "OPENAI_API_KEY"
            )

        match ModelCommon.tryProp root "auth_mode" with
        | None -> inferred ()
        | Some value when value.ValueKind = JsonValueKind.Null -> inferred ()
        | Some value when value.ValueKind = JsonValueKind.String -> value.GetString() = "chatgpt"
        | Some _ -> false

    // Read the tokens from an auth.json string. None unless a complete managed ChatGPT session is present — an api-key-only
    // auth.json and incomplete token snapshots are not subscription credentials.
    let parse (json: string) : Tokens option =
        try
            use doc = JsonDocument.Parse json
            let lastRefresh = ModelCommon.tryProp doc.RootElement "last_refresh" |> timestamp

            match
                authJsonShapeIsValid doc.RootElement,
                isManagedChatGpt doc.RootElement,
                lastRefresh,
                ModelCommon.tryProp doc.RootElement "tokens"
            with
            | true, true, Some lastRefresh, Some tokenObject ->
                match
                    optionalString tokenObject "id_token",
                    optionalString tokenObject "access_token",
                    optionalString tokenObject "refresh_token",
                    optionalString tokenObject "account_id"
                with
                | Some(Some idToken), Some(Some accessToken), Some(Some refreshToken), Some storedAccount ->
                    let accountIds =
                        [ storedAccount |> Option.filter (String.IsNullOrWhiteSpace >> not)
                          accountIdOf accessToken
                          |> Option.ofObj
                          |> Option.filter (String.IsNullOrWhiteSpace >> not)
                          accountIdOf idToken
                          |> Option.ofObj
                          |> Option.filter (String.IsNullOrWhiteSpace >> not) ]
                        |> List.choose id
                        |> List.distinct

                    match accountIds with
                    | [ accountId ] ->
                        let tokens =
                            { idToken = idToken
                              accessToken = accessToken
                              refreshToken = refreshToken
                              accountId = accountId
                              refreshAfter = refreshAfterOf accessToken (Some lastRefresh) }
                        // Current Codex managed credentials require last_refresh plus a valid identity token. A workspace credential
                        // without a user id cannot define the account + user binding needed to isolate reasoning and refresh authority.
                        if
                            String.IsNullOrWhiteSpace accessToken
                            || String.IsNullOrWhiteSpace refreshToken
                            || principalOf tokens |> Option.isNone
                        then
                            None
                        else
                            Some tokens
                    | _ -> None
                | _ -> None
            | _ -> None
        with _ ->
            None

    let read (path: string) : Tokens option =
        try
            if File.Exists path then
                parse (File.ReadAllText path)
            else
                None
        with _ ->
            None

    // Is a usable ChatGPT subscription credential present at `path`? (the gate for the openai-chatgpt provider kind)
    let available (path: string) : bool = (read path).IsSome

    let refreshBody (refreshToken: string) : string =
        JsonSerializer.Serialize
            {| client_id = clientId
               grant_type = "refresh_token"
               refresh_token = refreshToken |}

    // Parse the token endpoint's refresh response. Codex models all three returned tokens as optional and persists only
    // the fields the authority rotated, so merge a non-empty patch over the current credential. This matters most for a
    // refresh-token-only response: discarding that rotation would cause the next attempt to reuse the old token. A body
    // with no token fields is not a usable rotation. A successful refresh resets Codex's last_refresh fallback; an access
    // token exp still takes precedence when present.
    let parseRefreshResponse (json: string) (current: Tokens) : Tokens option =
        try
            use doc = JsonDocument.Parse json

            if not (hasUniqueProperties doc.RootElement) then
                invalidOp "token endpoint returned duplicate fields"

            let optionalString name =
                match ModelCommon.tryProp doc.RootElement name with
                | None -> None
                | Some value when value.ValueKind = JsonValueKind.Null -> None
                | Some value when value.ValueKind = JsonValueKind.String ->
                    let text = value.GetString()

                    if String.IsNullOrWhiteSpace text then
                        invalidOp ("token endpoint returned a blank " + name)
                    else
                        Some text
                | Some _ -> invalidOp ("token endpoint returned a malformed " + name)

            let rotatedIdToken = optionalString "id_token"
            let rotatedAccessToken = optionalString "access_token"
            let rotatedRefreshToken = optionalString "refresh_token"

            if
                [ rotatedIdToken; rotatedAccessToken; rotatedRefreshToken ]
                |> List.forall Option.isNone
            then
                None
            else
                let idToken = rotatedIdToken |> Option.defaultValue current.idToken
                let accessToken = rotatedAccessToken |> Option.defaultValue current.accessToken
                let refreshToken = rotatedRefreshToken |> Option.defaultValue current.refreshToken
                let accessAccountId = accountIdOf accessToken
                let identityAccountId = accountIdOf idToken

                if identityOf idToken |> Option.isNone then
                    None
                elif
                    (rotatedIdToken.IsSome || rotatedAccessToken.IsSome)
                    && accessAccountId <> ""
                    && identityAccountId <> ""
                    && accessAccountId <> identityAccountId
                then
                    None
                else
                    let refreshedAt = DateTimeOffset.UtcNow

                    Some
                        { idToken = idToken
                          accessToken = accessToken
                          refreshToken = refreshToken
                          accountId =
                            if accessAccountId <> "" then accessAccountId
                            elif identityAccountId <> "" then identityAccountId
                            else current.accountId
                          refreshAfter = refreshAfterOf accessToken (Some refreshedAt) }
        with _ ->
            None

    let private refreshErrorCode (body: string) : string option =
        try
            use doc = JsonDocument.Parse body

            let codeFrom (value: JsonElement) =
                match value.ValueKind with
                | JsonValueKind.Object ->
                    ModelCommon.tryProp value "code"
                    |> Option.bind (fun code ->
                        if code.ValueKind = JsonValueKind.String then
                            code.GetString() |> Option.ofObj
                        else
                            None)
                | JsonValueKind.String -> value.GetString() |> Option.ofObj
                | _ -> None

            ModelCommon.tryProp doc.RootElement "error"
            |> Option.bind codeFrom
            |> Option.orElseWith (fun () -> ModelCommon.tryProp doc.RootElement "code" |> Option.bind codeFrom)
        with _ ->
            None

    // Pure response classification keeps the refresh recovery policy directly testable. Match Codex's authority boundary:
    // only an explicit refresh-token repudiation (or a 401) fences the credential; every unknown failure remains retryable.
    let classifyRefreshResponse (status: int) (body: string) (current: Tokens) : RefreshOutcome =
        if status >= 200 && status < 300 then
            match parseRefreshResponse body current with
            | Some tokens -> Refreshed tokens
            | None -> TransientFailure(sprintf "token endpoint returned HTTP %d with an unparseable body" status)
        else
            let tokenWasRejected =
                [ "refresh_token_expired"; "refresh_token_reused"; "refresh_token_invalidated" ]
                |> List.contains (refreshErrorCode body |> Option.defaultValue "" |> _.ToLowerInvariant())

            if status = 401 || tokenWasRejected then
                PermanentFailure "the ChatGPT session's refresh token was rejected — run `codex login` to sign in again"
            else
                TransientFailure(sprintf "token endpoint returned HTTP %d" status)

    // Network failures and rejected redirects are transient; authHttp never forwards the refresh token through a redirect.
    let refresh (maxResponseBytes: int) (current: Tokens) : Task<RefreshOutcome> =
        task {
            try
                use req = new HttpRequestMessage(HttpMethod.Post, tokenUrl)
                req.Content <- new StringContent(refreshBody current.refreshToken, Encoding.UTF8, "application/json")
                use cts = new Threading.CancellationTokenSource(TimeSpan.FromSeconds 20.0)
                use! resp = authHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                let! txt = HttpBody.readUtf8 maxResponseBytes resp.Content cts.Token
                return classifyRefreshResponse (int resp.StatusCode) txt current
            with
            | :? InvalidDataException as error -> return TransientFailure error.Message
            | _ -> return TransientFailure "network error contacting the token endpoint"
        }

    // Persist a refresh only if auth.json still contains the credential that authorized it. Changes observed before the
    // final compare are rejected and every unrelated Codex field is preserved. The temp is owner-only (0600) from open and
    // atomically replaces the target after that check. Codex does not share Galatea's lock, so compare + replace cannot be a
    // cross-process CAS; the remaining interval is documented with the provider-authority contract.
    let writeBack (path: string) (expected: Tokens) (refreshed: Tokens) : bool =
        try
            let original = File.ReadAllText path

            match parse original, JsonNode.Parse original with
            | Some actual, (:? JsonObject as root) when actual = expected ->
                let tokens =
                    match root["tokens"] with
                    | :? JsonObject as tokenObject -> tokenObject
                    | _ -> invalidOp "auth.json tokens changed before refresh persistence"

                tokens["access_token"] <- JsonValue.Create refreshed.accessToken
                tokens["refresh_token"] <- JsonValue.Create refreshed.refreshToken
                tokens["id_token"] <- JsonValue.Create refreshed.idToken

                if refreshed.accountId <> "" then
                    tokens["account_id"] <- JsonValue.Create refreshed.accountId

                root["last_refresh"] <- JsonValue.Create(DateTimeOffset.UtcNow.ToString "o")
                let json = root.ToJsonString(JsonSerializerOptions(WriteIndented = true))
                let tmp = path + "." + Guid.NewGuid().ToString "N" + ".tmp"
                let opts = FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write)

                if not (OperatingSystem.IsWindows()) then
                    opts.UnixCreateMode <- UnixFileMode.UserRead ||| UnixFileMode.UserWrite

                try
                    let writeTemp () =
                        use fs = new FileStream(tmp, opts)
                        use w = new StreamWriter(fs)
                        w.Write json
                        w.Flush()
                        fs.Flush true // fsync the data before the rename, so a crash can't leave a truncated credential file

                    writeTemp ()
                    // Codex does not share Galatea's sibling lock. This last portable conflict check narrows, but cannot
                    // eliminate, the non-cooperative interval before replace.
                    if File.ReadAllText(path) = original then
                        AtomicFile.replace tmp path
                        true
                    else
                        false
                finally
                    // on a write/rename failure the temp (holding a live credential) must not be left orphaned
                    if File.Exists tmp then
                        try
                            File.Delete tmp
                        with _ ->
                            ()
            | _ -> false
        with _ ->
            false

    // A refreshing authorization source for the openai-chatgpt provider: `authorize` is evaluated per model call, while
    // `bindingKey` fixes the account + user + workspace class (so rotations preserve reasoning but login switches do not).
    type Source =
        { authorize: unit -> ModelCommon.RequestAuthorization
          bindingKey: string
          sessionId: string } // the per-source id sent as `session-id`; also used as the prompt_cache_key routing key

    // refreshFn keeps refresh success, rotation, and failure testable without network IO.
    let createSourceWith
        (refreshFn: Tokens -> Task<RefreshOutcome>)
        (path: string)
        (originator: string)
        : Source option =
        match read path with
        | None -> None
        | Some initial ->
            let gate = obj ()
            let principal = principalOf initial |> Option.get
            let mutable permanentFailure: (Tokens * string) option = None
            let mutable forceRefresh: Tokens option = None
            // A stable per-source id sent as the `session-id` header — a normal request-correlation id.
            let sessionId = Guid.NewGuid().ToString "N"

            let usable (tokens: Tokens) =
                tokens.refreshAfter
                |> Option.forall (fun refreshAfter -> DateTimeOffset.UtcNow < refreshAfter)

            let samePrincipal tokens = principalOf tokens = Some principal

            let principalChanged =
                "the ChatGPT credential principal changed; rebuild the model binding before dispatching another request"

            let credentialUnavailable =
                "the ChatGPT credential is no longer available; run `codex login` and rebuild the model binding"

            let readBound () =
                match read path with
                | Some disk when samePrincipal disk -> Ok disk
                | Some _ -> Error principalChanged
                | None -> Error credentialUnavailable

            let followDisk disk =
                match permanentFailure with
                | Some(rejected, _) when rejected <> disk -> permanentFailure <- None
                | _ -> ()

                match forceRefresh with
                | Some rejected when rejected <> disk -> forceRefresh <- None
                | _ -> ()

                disk

            let failureFor disk =
                match permanentFailure with
                | Some(rejected, detail) when rejected = disk -> Some detail
                | _ -> None

            // The sibling lock coordinates Galatea instances. A strict single-writer deployment gives Galatea a dedicated
            // CODEX_HOME; an ordinary Codex process does not honor this lock (see the provider-authority documentation).
            let acquireLock () : FileStream option =
                let lockPath = path + ".lock"

                let rec tryAcquire attemptsRemaining =
                    try
                        Some(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    with
                    | :? DirectoryNotFoundException
                    | :? FileNotFoundException -> None // permanent: the path is gone
                    | :? UnauthorizedAccessException -> None // permanent: read-only dir / denied perms
                    | :? IOException ->
                        if attemptsRemaining <= 0 then
                            None
                        else
                            System.Threading.Thread.Sleep 100
                            tryAcquire (attemptsRemaining - 1) // transient: peer holds it
                    | _ -> None

                tryAcquire 300 // ~30s backstop under genuine contention; the holder keeps it for one refresh, so a peer normally waits ~1s

            let concurrentRefreshChanged =
                "the ChatGPT credential changed while refresh was in flight; retry with the owner-selected credential"

            let persistenceFailed =
                "the refreshed ChatGPT credential could not be persisted safely; run `codex login` and rebuild the model binding"

            let actionable detail =
                if String.IsNullOrWhiteSpace detail then
                    "the ChatGPT session's refresh token was rejected — run `codex login` to sign in again"
                elif detail.IndexOf("codex login", StringComparison.OrdinalIgnoreCase) >= 0 then
                    detail
                else
                    detail + " — run `codex login` to sign in again"

            let reject submitted detail =
                let message = actionable detail
                permanentFailure <- Some(submitted, message)
                Error message

            let followConcurrent latest =
                let selected = followDisk latest

                if usable selected then
                    Ok selected
                else
                    Error concurrentRefreshChanged

            // The caller holds both the source gate and the Galatea file lock. Any file change observed after the exchange
            // wins. A successful response is usable only after it is durably persisted for the next process/session.
            let refreshAndPersist (expected: Tokens) =
                let outcome = (refreshFn expected).Result

                match readBound () with
                | Error detail -> Error detail
                | Ok latest when latest <> expected -> followConcurrent latest
                | Ok _ ->
                    match outcome with
                    | Refreshed refreshed ->
                        let accountId =
                            if refreshed.accountId = "" then
                                expected.accountId
                            else
                                refreshed.accountId

                        let accepted = { refreshed with accountId = accountId }

                        if not (samePrincipal accepted) then
                            reject
                                expected
                                "the ChatGPT token refresh returned credentials for a different principal; refusing to cross the model binding"
                        elif writeBack path expected accepted then
                            match readBound () with
                            | Error detail -> Error detail
                            | Ok persisted ->
                                permanentFailure <- None
                                forceRefresh <- None
                                Ok(followDisk persisted)
                        else
                            match readBound () with
                            | Error detail -> Error detail
                            | Ok latest when latest <> expected -> followConcurrent latest
                            | Ok _ -> reject expected persistenceFailed
                    | PermanentFailure detail -> reject expected detail
                    | TransientFailure _ -> Ok expected // match Codex: retain the current auth and let the model call decide

            let dispatchCredential () : Result<Tokens, string> =
                lock gate (fun () ->
                    let selected =
                        match readBound () with
                        | Error detail -> Error detail
                        | Ok disk ->
                            let disk = followDisk disk

                            match failureFor disk with
                            | Some detail -> Error detail
                            | None when usable disk && forceRefresh <> Some disk -> Ok disk
                            | None ->
                                match acquireLock () with
                                | None -> Error credentialUnavailable
                                | Some lockFile ->
                                    use _lock = lockFile

                                    match readBound () with
                                    | Error detail -> Error detail
                                    | Ok latest ->
                                        let latest = followDisk latest

                                        match failureFor latest with
                                        | Some detail -> Error detail
                                        | None when usable latest && forceRefresh <> Some latest -> Ok latest
                                        | None -> refreshAndPersist latest

                    selected)
            // On 401, a peer/owner rotation wins. Otherwise refresh exactly the credential that produced the rejection.
            let recover rejected () =
                lock gate (fun () ->
                    match readBound () with
                    | Ok disk when followDisk disk = rejected ->
                        forceRefresh <- Some rejected

                        match acquireLock () with
                        | None -> ()
                        | Some lockFile ->
                            use _lock = lockFile

                            match readBound () with
                            | Ok latest when followDisk latest = rejected && (failureFor latest |> Option.isNone) ->
                                refreshAndPersist latest |> ignore
                            | _ -> ()
                    | _ -> ())
            // The request headers: bearer + account id + own-name originator + User-Agent + session/request ids. No
            // `OpenAI-Beta` — the ChatGPT Codex backend streams the /responses SSE without it (verified), so we don't send
            // a header we don't need.
            let authorize () =
                let tokens =
                    match dispatchCredential () with
                    | Ok tokens -> tokens
                    | Error detail -> raise (ModelCommon.ProviderUnauthorized detail)

                let authorization: ModelCommon.RequestAuthorization =
                    { headers =
                        [ "Authorization", "Bearer " + tokens.accessToken
                          "chatgpt-account-id", tokens.accountId
                          if isFedRampAccount tokens then
                              "X-OpenAI-Fedramp", "true"
                          "originator", originator
                          "User-Agent", userAgent
                          "session-id", sessionId
                          "x-client-request-id", Guid.NewGuid().ToString "N" ]
                      onUnauthorized = Some(recover tokens) }

                authorization

            Some
                { authorize = authorize
                  bindingKey = principalKey principal
                  sessionId = sessionId }

    let createSource (maxResponseBytes: int) (path: string) (originator: string) : Source option =
        createSourceWith (refresh maxResponseBytes) path originator
