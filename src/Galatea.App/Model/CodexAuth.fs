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
        { idToken: string option
          accessToken: string
          refreshToken: string
          accountId: string
          expiresAt: DateTimeOffset }

    // Permanent token rejection stops retries; transport/server failures back off; success adopts rotated credentials.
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

    // base64url (a JWT segment) → bytes. Tolerant of missing padding and of standard base64.
    let private base64UrlDecode (segment: string) : byte[] =
        let normalized = segment.Replace('-', '+').Replace('_', '/')

        let padded =
            match normalized.Length % 4 with
            | 2 -> normalized + "=="
            | 3 -> normalized + "="
            | _ -> normalized

        Convert.FromBase64String padded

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

                if root.ValueKind = JsonValueKind.Object then
                    Some(root.Clone())
                else
                    None
            | _ -> None
        with _ ->
            None

    // The access-token JWT's `exp` (unix seconds) as an absolute time. None when absent/unparseable/out-of-range → treated
    // as expired (so a garbage exp forces a refresh, never throws — FromUnixTimeSeconds throws outside its valid range).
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

    // The ChatGPT account id from the access-token JWT (auth."chatgpt_account_id"). "" when absent (tryProp/strProp guard
    // non-object claims for us, so this stays total).
    let accountIdOf (accessToken: string) : string =
        jwtPayload accessToken
        |> Option.bind (fun payload -> ModelCommon.tryProp payload authClaim)
        |> Option.map (fun claim -> ModelCommon.strProp claim "chatgpt_account_id" "")
        |> Option.defaultValue ""

    // Read the tokens from an auth.json string. None unless a ChatGPT session (tokens.access_token + tokens.refresh_token)
    // is present — an api-key-only auth.json is not a subscription credential.
    let parse (json: string) : Tokens option =
        try
            use doc = JsonDocument.Parse json

            match ModelCommon.tryProp doc.RootElement "tokens" with
            | Some tokenObject ->
                let stringProperty name = ModelCommon.strProp tokenObject name ""
                let idToken = stringProperty "id_token"
                let accessToken = stringProperty "access_token"
                let refreshToken = stringProperty "refresh_token"

                let accountId =
                    let storedAccountId = stringProperty "account_id"

                    if storedAccountId <> "" then
                        storedAccountId
                    else
                        accountIdOf accessToken
                // Require access + refresh + a resolvable account id. Without the account id the request could only fail at
                // the backend (an empty `chatgpt-account-id` header), so treat an account-less file as no usable session;
                // an explicit provider selection then rejects startup rather than emitting a request that cannot succeed.
                if accessToken = "" || refreshToken = "" || accountId = "" then
                    None
                else
                    Some
                        { idToken = if idToken = "" then None else Some idToken
                          accessToken = accessToken
                          refreshToken = refreshToken
                          accountId = accountId
                          expiresAt = expiryOf accessToken |> Option.defaultValue DateTimeOffset.MinValue }
            | None -> None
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
    // with no token fields is not a usable rotation. Expiry comes from a new access-token JWT, or (the response carries no
    // expires_in) a conservative ~55 min fallback; when access_token is omitted, its existing expiry is preserved.
    let parseRefreshResponse (json: string) (current: Tokens) : Tokens option =
        try
            use doc = JsonDocument.Parse json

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
                let idToken = rotatedIdToken |> Option.orElse current.idToken
                let accessToken = rotatedAccessToken |> Option.defaultValue current.accessToken
                let refreshToken = rotatedRefreshToken |> Option.defaultValue current.refreshToken
                let accessAccountId = accountIdOf accessToken
                let identityAccountId = idToken |> Option.map accountIdOf |> Option.defaultValue ""

                if rotatedIdToken |> Option.exists (jwtPayload >> Option.isNone) then
                    None
                elif
                    (rotatedIdToken.IsSome || rotatedAccessToken.IsSome)
                    && accessAccountId <> ""
                    && identityAccountId <> ""
                    && accessAccountId <> identityAccountId
                then
                    None
                else
                    Some
                        { idToken = idToken
                          accessToken = accessToken
                          refreshToken = refreshToken
                          accountId =
                            if accessAccountId <> "" then accessAccountId
                            elif identityAccountId <> "" then identityAccountId
                            else current.accountId
                          expiresAt =
                            match rotatedAccessToken with
                            | Some _ ->
                                expiryOf accessToken
                                |> Option.defaultValue (DateTimeOffset.UtcNow.AddMinutes 55.0)
                            | None -> current.expiresAt }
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

    // Persist refreshed tokens back into auth.json, PRESERVING every other field codex wrote (auth_mode, OPENAI_API_KEY,
    // account_id, ...), so a later Galatea start or a codex reload can pick up the complete rotation (this does NOT guarantee
    // codex stays in sync if it refreshed concurrently — see createSourceWith). Best-effort; a failure is swallowed (the
    // in-memory tokens still drive this run — see createSource). The temp is created OWNER-ONLY (0600) AT
    // OPEN, so the secret is never on disk world-readable even briefly, then atomically renamed over the target; the temp
    // name is unique so a second instance sharing ~/.codex/auth.json can't corrupt the file mid-write. On Windows the mode
    // is not applied (the profile-directory ACL governs).
    let writeBack (path: string) (refreshed: Tokens) : unit =
        try
            // Start from the CURRENT file so codex's other fields survive. If the file exists but does not parse as a JSON
            // object (a transient partial read, or codex mid-write), ABORT rather than overwrite it with a stripped-down
            // object — dropping auth_mode / OPENAI_API_KEY / id_token would break codex. Only a genuinely absent file
            // starts from an empty object.
            let rootOpt =
                if File.Exists path then
                    match
                        try
                            JsonNode.Parse(File.ReadAllText path)
                        with _ ->
                            null
                    with
                    | :? JsonObject as root -> Some root
                    | _ -> None // present but unparseable → do not clobber
                else
                    Some(JsonObject())

            match rootOpt with
            | None -> () // leave the file as-is; the in-memory token drives this run
            | Some root ->
                let tokens =
                    match root["tokens"] with
                    | :? JsonObject as tokenObject -> tokenObject
                    | _ ->
                        let tokenObject = JsonObject()
                        root["tokens"] <- tokenObject
                        tokenObject

                tokens["access_token"] <- JsonValue.Create refreshed.accessToken
                tokens["refresh_token"] <- JsonValue.Create refreshed.refreshToken

                match refreshed.idToken with
                | Some idToken when idToken <> "" -> tokens["id_token"] <- JsonValue.Create idToken
                | _ -> ()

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
                    AtomicFile.replace tmp path
                finally
                    // on a write/rename failure the temp (holding a live credential) must not be left orphaned
                    if File.Exists tmp then
                        try
                            File.Delete tmp
                        with _ ->
                            ()
        with _ ->
            ()

    // A refreshing header source for the openai-chatgpt provider: `headers` is evaluated per model call, `bindingKey` is
    // the STABLE account id (so reasoning replay is not invalidated by a rotating access token).
    type Source =
        { headers: unit -> (string * string) list
          bindingKey: string
          sessionId: string // the per-source id sent as `session-id`; also used as the prompt_cache_key routing key
          onUnauthorized: unit -> unit } // a model-call 401 prepares credentials for a later Runtime-owned attempt

    let private refreshWindow = TimeSpan.FromMinutes 5.0

    // Per-source refresh-failure state (see refreshAndAdopt). `Clear` = no active failure. `Rejected` binds a terminal
    // authentication error to the refresh token that caused it, so that token is never POSTed again and no request can
    // cross the source's immutable account principal. A same-account token written by a fresh `codex login` or peer
    // refresh clears it. `Backoff (notBefore, n)` = `n` consecutive transient failures; do not retry before `notBefore`.
    type private RefreshGate =
        | Clear
        | Rejected of refreshToken: string * detail: string
        | Backoff of DateTimeOffset * int

    // Exponential backoff for consecutive transient refresh failures: 2s, 4s, 8s, … capped at 2 min (`n` is the count).
    let private transientBackoff (n: int) : TimeSpan =
        TimeSpan.FromSeconds(min 120.0 (2.0 * 2.0 ** float (max 0 (n - 1))))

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
            let mutable current = initial
            let mutable refreshGate = Clear // failure-recovery state — see RefreshGate / refreshAndAdopt
            // A stable per-source id sent as the `session-id` header — a normal request-correlation id.
            let sessionId = Guid.NewGuid().ToString "N"

            let usable (tokens: Tokens) =
                tokens.expiresAt - DateTimeOffset.UtcNow > refreshWindow

            let sameAccount (tokens: Tokens) = tokens.accountId = initial.accountId
            // Refresh only the current in-memory token. Falling back to an older disk token after a failed writeBack can
            // reuse a revoked rotation; a newer same-account disk credential is adopted before this path instead.
            let refreshAndAdopt () =
                let now = DateTimeOffset.UtcNow

                let blocked =
                    match refreshGate with
                    | Rejected(rt, _) -> rt = current.refreshToken
                    | Backoff(until, _) -> now < until // still within the transient backoff window
                    | Clear -> false

                if blocked then
                    current
                else
                    match (refreshFn current).Result with
                    | Refreshed refreshed ->
                        let accountId =
                            if refreshed.accountId = "" then
                                current.accountId
                            else
                                refreshed.accountId

                        if accountId <> initial.accountId then
                            refreshGate <-
                                Rejected(
                                    current.refreshToken,
                                    "the ChatGPT token refresh returned credentials for a different account; refusing to cross the model binding — run `codex login` to sign in again"
                                )

                            current
                        else
                            refreshGate <- Clear

                            let accepted = { refreshed with accountId = accountId }

                            current <- accepted
                            writeBack path accepted
                            current
                    | PermanentFailure detail ->
                        let actionable =
                            if detail.IndexOf("codex login", StringComparison.OrdinalIgnoreCase) >= 0 then
                                detail
                            elif String.IsNullOrWhiteSpace detail then
                                "the ChatGPT session's refresh token was rejected — run `codex login` to sign in again"
                            else
                                detail + " — run `codex login` to sign in again"

                        refreshGate <- Rejected(current.refreshToken, actionable)
                        current
                    | TransientFailure _ ->
                        let failureCount =
                            match refreshGate with
                            | Backoff(_, previousCount) -> previousCount + 1
                            | _ -> 1

                        refreshGate <- Backoff(now.Add(transientBackoff failureCount), failureCount)
                        current // keep the stale token; the call surfaces the real 401 until the backoff elapses
            // The sibling lock serializes Galatea instances only; codex does not honor it. Retry lock contention, but fail
            // immediately for missing or inaccessible paths.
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
            // Adopt a usable on-disk token for the same account if codex (or a peer) already refreshed it — so we don't
            // spend a refresh needlessly and don't mix this source's reasoning binding with another ChatGPT account.
            let adoptFreshDisk () =
                match read path with
                | Some disk when usable disk && sameAccount disk ->
                    current <- disk
                    refreshGate <- Clear
                    true // a newer same-account credential clears any Rejected/Backoff
                | _ -> false

            let adoptNewerDisk () =
                match read path with
                | Some disk when sameAccount disk && disk.expiresAt > current.expiresAt ->
                    current <- disk
                    refreshGate <- Clear
                    true
                | _ -> false

            let ensure () : Tokens =
                // Refresh is synchronously serialized because a model call cannot proceed without a valid credential.
                lock gate (fun () ->
                    let refreshIfNeeded () =
                        if usable current then
                            current
                        elif adoptFreshDisk () then
                            current
                        else
                            match acquireLock () with
                            | Some lockFile ->
                                use _lock = lockFile
                                // Re-read under the lock: a peer may have just refreshed; adopt instead of double-spending.
                                if adoptFreshDisk () then current else refreshAndAdopt ()
                            | None -> refreshAndAdopt ()

                    match refreshGate with
                    | Rejected _ when adoptNewerDisk () -> refreshIfNeeded ()
                    | Rejected _ -> current
                    | Clear
                    | Backoff _ -> refreshIfNeeded ())
            // On 401, adopt only a strictly newer same-account disk credential; otherwise refresh the in-memory token.
            // This keeps credential rotation monotonic when writeBack has left disk behind.
            let refreshNow () =
                lock gate (fun () ->
                    if not (adoptNewerDisk ()) then
                        match acquireLock () with
                        | Some lockFile ->
                            use _lock = lockFile

                            if not (adoptNewerDisk ()) then
                                refreshAndAdopt () |> ignore
                        | None -> refreshAndAdopt () |> ignore)
            // The request headers: bearer + account id + own-name originator + User-Agent + session/request ids. No
            // `OpenAI-Beta` — the ChatGPT Codex backend streams the /responses SSE without it (verified), so we don't send
            // a header we don't need.
            let headers () =
                let tokens = ensure ()
                // A terminal refresh rejection means there is no credential we may honestly dispatch: either the refresh
                // token was repudiated or the response changed account principal. A same-account peer/codex login is
                // adopted by ensure() and clears the gate before this check.
                match refreshGate with
                | Rejected(rejectedToken, detail) when rejectedToken = tokens.refreshToken ->
                    raise (ModelCommon.ProviderUnauthorized detail)
                | _ -> ()

                [ "Authorization", "Bearer " + tokens.accessToken
                  "chatgpt-account-id", tokens.accountId
                  "originator", originator
                  "User-Agent", userAgent
                  "session-id", sessionId
                  "x-client-request-id", Guid.NewGuid().ToString "N" ]

            Some
                { headers = headers
                  bindingKey = initial.accountId
                  sessionId = sessionId
                  onUnauthorized = refreshNow }

    let createSource (maxResponseBytes: int) (path: string) (originator: string) : Source option =
        createSourceWith (refresh maxResponseBytes) path originator
