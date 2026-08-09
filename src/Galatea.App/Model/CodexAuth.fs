namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Runtime.InteropServices
open System.Security.AccessControl
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core

// Uses a ChatGPT session created by `codex login`. Galatea owns no login flow: it reads the selected auth file, refreshes
// that fixed principal when needed, and never retries a model request. The selected file must have one writer while the
// process is running; Codex does not participate in a Galatea-specific lock protocol.
module CodexAuth =

    let private clientId = "app_EMoamEEZ73f0CkXaXp7hrann"
    let private tokenUrl = "https://auth.openai.com/oauth/token"
    let private authClaim = "https://api.openai.com/auth"
    let private refreshWindow = TimeSpan.FromMinutes 5.0
    let private noExpiryRefreshInterval = TimeSpan.FromDays 8.0
    let private refreshTimeout = TimeSpan.FromSeconds 20.0
    let private strictUtf8 = UTF8Encoding(false, true)

    [<Literal>]
    let private maximumAuthFileBytes = 1024 * 1024

    let private authHttp =
        new HttpClient(
            new SocketsHttpHandler(
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                ConnectTimeout = TimeSpan.FromSeconds 10.0,
                AutomaticDecompression = Net.DecompressionMethods.All
            ),
            Timeout = Timeout.InfiniteTimeSpan
        )

    let private userAgent =
        let version =
            match Reflection.Assembly.GetExecutingAssembly().GetName().Version with
            | null -> "0"
            | value -> value.ToString()

        let os =
            if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
                "windows"
            elif RuntimeInformation.IsOSPlatform OSPlatform.OSX then
                "macos"
            elif RuntimeInformation.IsOSPlatform OSPlatform.Linux then
                "linux"
            else
                "unknown"

        sprintf "galatea/%s (%s; %s)" version os (RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant())

    type Tokens =
        { idToken: string
          accessToken: string
          refreshToken: string
          accountId: string option
          refreshAfter: DateTimeOffset option }

    type RefreshOutcome =
        | Refreshed of Tokens
        | PermanentFailure of string
        | TransientFailure of string

    type private Principal =
        { accountId: string option
          userId: string option
          workspace: bool }

    type Source =
        { authorize: ModelCommon.RequestAuthorizer
          bindingKey: string
          sessionId: string
          newSession: unit -> Source }

    let defaultAuthPath () =
        let root =
            match Environment.GetEnvironmentVariable "CODEX_HOME" with
            | null
            | "" ->
                let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

                if String.IsNullOrWhiteSpace home then
                    raise (FormatException "The user profile directory is unavailable.")

                Path.Combine(home, ".codex")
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

        Path.Combine(root, "auth.json")

    let private base64UrlDecode (value: string) =
        let isBase64Url c =
            Char.IsAsciiLetterOrDigit c || c = '-' || c = '_'

        if value.Length % 4 = 1 || value |> Seq.exists (isBase64Url >> not) then
            invalidArg (nameof value) "invalid base64url"

        let normalized = value.Replace('-', '+').Replace('_', '/')

        let padded =
            match normalized.Length % 4 with
            | 0 -> normalized
            | 2 -> normalized + "=="
            | 3 -> normalized + "="
            | _ -> invalidArg (nameof value) "invalid base64url"

        let decoded = Convert.FromBase64String padded

        let canonical =
            Convert.ToBase64String(decoded).TrimEnd('=').Replace('+', '-').Replace('/', '_')

        if canonical <> value then
            invalidArg (nameof value) "non-canonical base64url"

        decoded

    let private jwtPayload (token: string) =
        try
            match token.Split '.' with
            | [| header; payload; signature |] when header <> "" && payload <> "" && signature <> "" ->
                use document = JsonDocument.Parse(base64UrlDecode payload)

                if document.RootElement.ValueKind = JsonValueKind.Object then
                    Some(document.RootElement.Clone())
                else
                    None
            | _ -> None
        with _ ->
            None

    // Serde rejects duplicate fields in the structs Codex uses for authority-bearing JSON. Match that behavior only for
    // fields we model; unknown extension fields remain opaque and are preserved when auth.json is written back.
    let private modeledFieldsAreUnique (names: Set<string>) (owner: JsonElement) =
        owner.EnumerateObject()
        |> Seq.filter (fun property -> names.Contains property.Name)
        |> Seq.countBy _.Name
        |> Seq.forall (fun (_, count) -> count = 1)

    let private stringProperty (owner: JsonElement) (name: string) =
        if owner.ValueKind <> JsonValueKind.Object then
            None
        else
            match owner.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
            | _ -> None

    let private boolProperty (owner: JsonElement) (name: string) =
        match owner.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.True -> true
        | _ -> false

    let private optionalStringIsValid (owner: JsonElement) (name: string) =
        match owner.TryGetProperty name with
        | false, _ -> true
        | true, value -> value.ValueKind = JsonValueKind.Null || value.ValueKind = JsonValueKind.String

    let private nonBlank (value: string) = not (String.IsNullOrWhiteSpace value)

    let private headerValue (value: string) =
        nonBlank value && value |> Seq.forall (fun c -> c >= '\u0020' && c <= '\u007e')

    let expiryOf (accessToken: string) =
        jwtPayload accessToken
        |> Option.bind (fun payload ->
            match modeledFieldsAreUnique (set [ "exp" ]) payload, payload.TryGetProperty "exp" with
            | false, _ -> None
            | true, (true, value) when value.ValueKind = JsonValueKind.Number ->
                match value.TryGetInt64() with
                | true, seconds ->
                    try
                        Some(DateTimeOffset.FromUnixTimeSeconds seconds)
                    with _ ->
                        None
                | _ -> None
            | _ -> None)

    let private refreshAfterOf (accessToken: string) (lastRefresh: DateTimeOffset option) =
        match expiryOf accessToken with
        | Some expires -> Some(expires.Subtract refreshWindow)
        | None ->
            lastRefresh
            |> Option.map (fun refreshed -> refreshed.Add noExpiryRefreshInterval)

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

    let private principalOf (tokens: Tokens) =
        match jwtPayload tokens.idToken with
        | None -> None
        | Some payload ->
            let claim =
                match payload.TryGetProperty authClaim with
                | false, _ -> Some None
                | true, value when value.ValueKind = JsonValueKind.Null -> Some None
                | true, value when value.ValueKind = JsonValueKind.Object ->
                    let stringsAreValid =
                        [ "chatgpt_plan_type"; "chatgpt_user_id"; "user_id" ]
                        |> List.forall (optionalStringIsValid value)

                    let fedRampIsValid =
                        match value.TryGetProperty "chatgpt_account_is_fedramp" with
                        | false, _ -> true
                        | true, field -> field.ValueKind = JsonValueKind.True || field.ValueKind = JsonValueKind.False

                    if
                        modeledFieldsAreUnique
                            (set
                                [ "chatgpt_plan_type"
                                  "chatgpt_user_id"
                                  "user_id"
                                  "chatgpt_account_is_fedramp" ])
                            value
                        && stringsAreValid
                        && fedRampIsValid
                    then
                        Some(Some value)
                    else
                        None
                | _ -> None

            match modeledFieldsAreUnique (set [ authClaim ]) payload, claim with
            | true, Some claim ->
                let plan =
                    claim
                    |> Option.bind (fun value -> stringProperty value "chatgpt_plan_type")
                    |> Option.map (fun (value: string) -> value.ToLowerInvariant())

                let workspace = plan |> Option.exists workspacePlans.Contains

                let userId =
                    claim
                    |> Option.bind (fun value ->
                        stringProperty value "chatgpt_user_id"
                        |> Option.orElseWith (fun () -> stringProperty value "user_id"))
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)

                Some
                    { accountId = tokens.accountId
                      userId = userId
                      workspace = workspace }
            | _ -> None

    let private fedRampOf (tokens: Tokens) =
        jwtPayload tokens.idToken
        |> Option.bind (fun payload ->
            match payload.TryGetProperty authClaim with
            | true, claim when claim.ValueKind = JsonValueKind.Object -> Some claim
            | _ -> None)
        |> Option.exists (fun claim -> boolProperty claim "chatgpt_account_is_fedramp")

    let private principalKey (tokens: Tokens) (principal: Principal) =
        let segment (value: string) =
            sprintf "%d:%s" (Utf8.byteCount value) value

        [ principal.accountId |> Option.defaultValue ""
          principal.userId |> Option.defaultValue ""
          if principal.workspace then "workspace" else "personal"
          if principal.userId.IsNone then
              // An account can be shared by multiple workspace users. When Codex exposes no stable user id, bind provider
              // artifacts to this Source's initial credential snapshot; a different startup snapshot starts a new lineage.
              ModelCommon.cacheKeyOf tokens.idToken ]
        |> List.map segment
        |> String.concat ""

    let private parseTimestamp (root: JsonElement) =
        match root.TryGetProperty "last_refresh" with
        | false, _ -> None
        | true, value when value.ValueKind = JsonValueKind.String ->
            let text = value.GetString()
            let timeSeparator = max (text.IndexOf 'T') (text.IndexOf 't')

            let hasExplicitOffset =
                (text.Length > 0 && (text[text.Length - 1] = 'Z' || text[text.Length - 1] = 'z'))
                || (timeSeparator >= 0
                    && (text.LastIndexOf('+') > timeSeparator || text.LastIndexOf('-') > timeSeparator))

            match hasExplicitOffset, value.TryGetDateTimeOffset() with
            | true, (true, timestamp) -> Some timestamp
            | _ -> None
        | _ -> None

    let parse (json: string) : Tokens option =
        try
            use document = JsonDocument.Parse json
            let root = document.RootElement

            if
                root.ValueKind <> JsonValueKind.Object
                || not (
                    modeledFieldsAreUnique
                        (set
                            [ "auth_mode"
                              "OPENAI_API_KEY"
                              "tokens"
                              "last_refresh"
                              "agent_identity"
                              "personal_access_token"
                              "bedrock_api_key" ])
                        root
                )
            then
                invalidOp "Codex auth contains duplicate modeled fields"

            // Match Codex's resolved-mode precedence. An absent auth_mode is legacy managed ChatGPT only when no
            // separately selected PAT, Bedrock, or API-key credential is present. Externally supplied
            // chatgptAuthTokens are ephemeral authority owned by their host and must never be refreshed or persisted here.
            let activeModeAllowsTokens =
                match root.TryGetProperty "auth_mode" with
                | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() = "chatgpt"
                | true, value when value.ValueKind <> JsonValueKind.Null -> false
                | _ ->
                    [ "personal_access_token"; "bedrock_api_key"; "OPENAI_API_KEY" ]
                    |> List.forall (fun name ->
                        match root.TryGetProperty name with
                        | false, _ -> true
                        | true, value -> value.ValueKind = JsonValueKind.Null)

            let tokens =
                match root.TryGetProperty "tokens" with
                | true, value when
                    value.ValueKind = JsonValueKind.Object
                    && modeledFieldsAreUnique (set [ "id_token"; "access_token"; "refresh_token"; "account_id" ]) value
                    ->
                    Some value
                | _ -> None

            match activeModeAllowsTokens, tokens with
            | true, Some value ->
                let required name =
                    stringProperty value name |> Option.filter nonBlank

                let accountId =
                    match value.TryGetProperty "account_id" with
                    | false, _ -> Some None
                    | true, field when field.ValueKind = JsonValueKind.Null -> Some None
                    | true, field when field.ValueKind = JsonValueKind.String ->
                        field.GetString()
                        |> Option.ofObj
                        |> Option.filter nonBlank
                        |> Option.filter headerValue
                        |> Some
                    | _ -> None

                match
                    required "id_token",
                    required "access_token",
                    required "refresh_token",
                    accountId,
                    parseTimestamp root
                with
                | Some idToken, Some accessToken, Some refreshToken, Some accountId, Some lastRefresh when
                    headerValue accessToken
                    ->
                    let parsed =
                        { idToken = idToken
                          accessToken = accessToken
                          refreshToken = refreshToken
                          accountId = accountId
                          refreshAfter = refreshAfterOf accessToken (Some lastRefresh) }

                    if principalOf parsed |> Option.isSome then
                        Some parsed
                    else
                        None
                | _ -> None
            | _ -> None
        with _ ->
            None

    let private read path =
        try
            if File.Exists path then
                BoundedIO.readFile maximumAuthFileBytes "Codex auth file" path
                |> strictUtf8.GetString
                |> parse
            else
                None
        with _ ->
            None

    let refreshBody (refreshToken: string) =
        JsonSerializer.Serialize
            {| client_id = clientId
               grant_type = "refresh_token"
               refresh_token = refreshToken |}

    let parseRefreshResponse (json: string) (current: Tokens) =
        try
            use document = JsonDocument.Parse json
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                None
            elif not (modeledFieldsAreUnique (set [ "id_token"; "access_token"; "refresh_token" ]) root) then
                None
            else
                let optional (name: string) =
                    match root.TryGetProperty name with
                    | false, _ -> Some None
                    | true, value when value.ValueKind = JsonValueKind.Null -> Some None
                    | true, value when
                        value.ValueKind = JsonValueKind.String
                        && not (String.IsNullOrWhiteSpace(value.GetString()))
                        ->
                        Some(Some(value.GetString()))
                    | _ -> None

                match optional "id_token", optional "access_token", optional "refresh_token" with
                | Some idToken, Some accessToken, Some refreshToken ->
                    let idToken = idToken |> Option.defaultValue current.idToken
                    let accessToken = accessToken |> Option.defaultValue current.accessToken
                    let refreshToken = refreshToken |> Option.defaultValue current.refreshToken

                    if not (headerValue accessToken) then
                        None
                    else
                        let refreshed =
                            { idToken = idToken
                              accessToken = accessToken
                              refreshToken = refreshToken
                              accountId = current.accountId
                              refreshAfter = refreshAfterOf accessToken (Some DateTimeOffset.UtcNow) }

                        if principalOf refreshed |> Option.isSome then
                            Some refreshed
                        else
                            None
                | _ -> None
        with _ ->
            None

    let private refreshErrorCode (body: string) =
        try
            use document = JsonDocument.Parse body
            let root = document.RootElement

            let codeOf (value: JsonElement) =
                match value.ValueKind with
                | JsonValueKind.String -> value.GetString() |> Option.ofObj
                | JsonValueKind.Object -> stringProperty value "code"
                | _ -> None

            match root.TryGetProperty "error" with
            | true, value -> codeOf value
            | _ ->
                match root.TryGetProperty "code" with
                | true, value -> codeOf value
                | _ -> None
        with _ ->
            None

    let classifyRefreshResponse (status: int) (body: string) (current: Tokens) =
        if status >= 200 && status < 300 then
            match parseRefreshResponse body current with
            | Some tokens -> Refreshed tokens
            | None -> TransientFailure(sprintf "token endpoint returned HTTP %d with a malformed body" status)
        else
            let rejected =
                refreshErrorCode body
                |> Option.map (fun (value: string) -> value.ToLowerInvariant())
                |> Option.exists (fun code ->
                    code = "refresh_token_expired"
                    || code = "refresh_token_reused"
                    || code = "refresh_token_invalidated")

            if status = 401 || rejected then
                PermanentFailure "the ChatGPT refresh token was rejected — run `codex login`"
            else
                TransientFailure(sprintf "token endpoint returned HTTP %d" status)

    let private refresh (maxResponseBytes: int) (originator: string) (current: Tokens) (ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            try
                use request = new HttpRequestMessage(HttpMethod.Post, tokenUrl)

                let content = new ByteArrayContent(Utf8.encode (refreshBody current.refreshToken))
                content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
                request.Content <- content

                request.Headers.UserAgent.ParseAdd userAgent
                request.Headers.Add("originator", originator)

                // A refresh grant may rotate the refresh token. Once the POST starts, finish this state-changing exchange
                // under its own finite deadline so model-attempt cancellation cannot discard a successful rotation.
                use deadline = new CancellationTokenSource(refreshTimeout)
                use! response = authHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)

                if response.StatusCode = Net.HttpStatusCode.Unauthorized then
                    return PermanentFailure "the ChatGPT refresh token was rejected — run `codex login`"
                else
                    let! body = HttpBody.readUtf8 maxResponseBytes response.Content deadline.Token
                    return classifyRefreshResponse (int response.StatusCode) body current
            with
            | :? OperationCanceledException -> return TransientFailure "token endpoint timed out"
            | :? InvalidDataException as error -> return TransientFailure error.Message
            | _ -> return TransientFailure "network error contacting the token endpoint"
        }

    let private samePersistedCredentials left right =
        left.idToken = right.idToken
        && left.accessToken = right.accessToken
        && left.refreshToken = right.refreshToken
        && left.accountId = right.accountId

    // Reload and patch the selected document, then commit it without exposing a partial rotated credential. Unknown Codex
    // fields survive. The temporary file is owner-only on Unix; on Windows it inherits the selected file's ACL.
    // `refreshAfter` is derived from exp or last_refresh and is not part of the persisted credential snapshot. It can
    // legitimately differ by the time used to write last_refresh, especially for opaque access tokens without exp.
    // This is not a cross-process compare-and-swap; the selected auth file therefore has a single-writer contract.
    let private writeBackAsync (path: string) (expected: Tokens) (refreshed: Tokens) =
        task {
            try
                let originalBytes = BoundedIO.readFile maximumAuthFileBytes "Codex auth file" path

                let original = strictUtf8.GetString originalBytes

                match parse original, JsonNode.Parse original with
                | Some actual, (:? JsonObject as root) when samePersistedCredentials actual expected ->
                    match root["tokens"] with
                    | :? JsonObject as tokenObject ->
                        tokenObject["id_token"] <- JsonValue.Create refreshed.idToken
                        tokenObject["access_token"] <- JsonValue.Create refreshed.accessToken
                        tokenObject["refresh_token"] <- JsonValue.Create refreshed.refreshToken

                        tokenObject["account_id"] <-
                            match refreshed.accountId with
                            | Some accountId -> JsonValue.Create accountId
                            | None -> null

                        root["last_refresh"] <- JsonValue.Create(DateTimeOffset.UtcNow.ToString "o")

                        let temp = path + "." + Guid.NewGuid().ToString "N" + ".tmp"

                        try
                            let bytes =
                                root.ToJsonString(JsonSerializerOptions(WriteIndented = true))
                                |> strictUtf8.GetBytes

                            if bytes.Length > maximumAuthFileBytes then
                                return false
                            else
                                let stream =
                                    if OperatingSystem.IsWindows() then
                                        let security = FileSystemAclExtensions.GetAccessControl(FileInfo(path))

                                        FileSystemAclExtensions.Create(
                                            FileInfo(temp),
                                            FileMode.CreateNew,
                                            FileSystemRights.Write,
                                            FileShare.None,
                                            8192,
                                            FileOptions.Asynchronous,
                                            security
                                        )
                                    else
                                        let options: FileStreamOptions =
                                            FileStreamOptions(
                                                Mode = FileMode.CreateNew,
                                                Access = FileAccess.Write,
                                                Share = FileShare.None,
                                                Options = FileOptions.Asynchronous,
                                                UnixCreateMode = (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                            )

                                        new FileStream(temp, options)

                                // No cancellation token here: once the token endpoint has rotated a refresh token, this
                                // short local commit must finish before the model request observes cancellation.
                                do!
                                    task {
                                        use stream = stream
                                        do! stream.WriteAsync(bytes.AsMemory())
                                        do! stream.FlushAsync()
                                    }

                                if OperatingSystem.IsWindows() then
                                    File.Replace(temp, path, null, false)
                                else
                                    File.Move(temp, path, true)

                                return true
                        finally
                            if File.Exists temp then
                                try
                                    File.Delete temp
                                with _ ->
                                    ()
                    | _ -> return false
                | _ -> return false
            with _ ->
                return false
        }

    let private actionable (detail: string) =
        if String.IsNullOrWhiteSpace detail then
            "the ChatGPT credential is unavailable — run `codex login`"
        elif detail.Contains("codex login", StringComparison.OrdinalIgnoreCase) then
            detail
        else
            detail + " — run `codex login`"

    // The injected refresh function keeps the refresh state machine testable without network access.
    let createSourceWith
        (refreshFn: Tokens -> CancellationToken -> Task<RefreshOutcome>)
        (path: string)
        (originator: string)
        =
        // Atomic replacement must target the credential itself, not replace an owner-selected symlink directory entry.
        let path =
            try
                match File.ResolveLinkTarget(path, true) with
                | null -> path
                | target -> target.FullName
            with error ->
                raise (IOException("could not resolve the selected Codex auth file", error))

        match read path with
        | None -> None
        | Some initial ->
            match principalOf initial with
            | None -> None
            | Some principal ->
                let principalBindingKey = principalKey initial principal
                let gate = new SemaphoreSlim(1, 1)
                let mutable current = initial
                let mutable forceRefreshFor: string option = None
                let mutable permanentFailure: string option = None

                let usable (tokens: Tokens) =
                    tokens.refreshAfter
                    |> Option.forall (fun refreshAfter -> DateTimeOffset.UtcNow < refreshAfter)

                let modelAuthorizationChanged before after =
                    before.accessToken <> after.accessToken || fedRampOf before <> fedRampOf after

                let credential (ct: CancellationToken) : Task<Tokens> =
                    task {
                        do! gate.WaitAsync ct

                        try
                            match permanentFailure with
                            | Some detail -> return raise (ModelCommon.ProviderUnauthorized detail)
                            | None ->
                                let forced = forceRefreshFor = Some current.accessToken
                                let mustRefresh = not (usable current) || forced

                                if not mustRefresh then
                                    return current
                                else
                                    let submitted = current
                                    let! outcome = refreshFn submitted ct

                                    match outcome with
                                    | TransientFailure detail when forced ->
                                        return
                                            raise (
                                                ModelCommon.ProviderUnauthorized(
                                                    "the bearer rejected by ChatGPT could not be refreshed: " + detail
                                                )
                                            )
                                    | TransientFailure _ -> return current
                                    | PermanentFailure detail ->
                                        let detail = actionable detail
                                        permanentFailure <- Some detail
                                        return raise (ModelCommon.ProviderUnauthorized detail)
                                    | Refreshed refreshed ->
                                        if principalOf refreshed <> Some principal then
                                            let detail =
                                                "the ChatGPT refresh returned a different principal — run `codex login`"

                                            permanentFailure <- Some detail
                                            return raise (ModelCommon.ProviderUnauthorized detail)
                                        else
                                            let! persisted = writeBackAsync path submitted refreshed

                                            if not persisted then
                                                let detail =
                                                    "the ChatGPT credential changed or could not be persisted — restart after `codex login`"

                                                permanentFailure <- Some detail
                                                return raise (ModelCommon.ProviderUnauthorized detail)
                                            else
                                                current <- refreshed

                                                if forced && not (modelAuthorizationChanged submitted refreshed) then
                                                    // The OAuth exchange may still have rotated the refresh token, so its
                                                    // patch is durable, but the known-rejected model authorization remains
                                                    // fenced until a later refresh actually changes bearer or routing.
                                                    forceRefreshFor <- Some refreshed.accessToken

                                                    return
                                                        raise (
                                                            ModelCommon.ProviderUnauthorized(
                                                                "ChatGPT refresh did not replace the rejected model authorization"
                                                            )
                                                        )
                                                else
                                                    forceRefreshFor <- None
                                                    return current
                        finally
                            gate.Release() |> ignore
                    }

                let rec requestAuthorization sessionId (tokens: Tokens) : ModelCommon.RequestAuthorization =
                    { headers =
                        [ "Authorization", "Bearer " + tokens.accessToken
                          match tokens.accountId with
                          | Some accountId -> "chatgpt-account-id", accountId
                          | None -> ()
                          if fedRampOf tokens then
                              "X-OpenAI-Fedramp", "true"
                          "originator", originator
                          "User-Agent", userAgent
                          "session-id", sessionId
                          "thread-id", sessionId
                          "x-client-request-id", sessionId ]
                      onUnauthorized =
                        Some(fun action ->
                            task {
                                // Record the bearer captured for this request. HTTP may prepare a later attempt; a
                                // WebSocket handshake may also request the exact replacement authorization before any
                                // inference frame is sent. A rejected replacement is only recorded, never refreshed twice.
                                forceRefreshFor <- Some tokens.accessToken

                                match action with
                                | ModelCommon.RecordRejection -> return None
                                | ModelCommon.RecoverRejection ->
                                    try
                                        let! refreshed = credential CancellationToken.None
                                        return Some(requestAuthorization sessionId refreshed)
                                    with :? ModelCommon.ProviderUnauthorized ->
                                        // The original 401 remains the request failure. Credential state records whether
                                        // a later Runtime-owned attempt may try refresh again.
                                        return None
                            }) }

                let authorize (sessionId: string) (ct: CancellationToken) : Task<ModelCommon.RequestAuthorization> =
                    task {
                        let! tokens = credential ct
                        return requestAuthorization sessionId tokens
                    }

                let rec session sessionId =
                    { authorize = authorize sessionId
                      bindingKey = principalBindingKey
                      sessionId = sessionId
                      newSession = fun () -> session (Guid.NewGuid().ToString "N") }

                Some(session (Guid.NewGuid().ToString "N"))

    let createSource maxResponseBytes path originator =
        createSourceWith (refresh maxResponseBytes originator) path originator
