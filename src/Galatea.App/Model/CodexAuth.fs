namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks

// The ChatGPT-subscription credential source for the `openai-chatgpt` provider kind. Galatea does NOT log in: the owner
// runs `codex login` once (Sign in with ChatGPT), which writes ~/.codex/auth.json; this module only READS that session's
// tokens and refreshes them when they near expiry — the same "run whatever the owner is logged into, never log in nor
// impersonate" contract the claude / codex tool shims keep. The refreshed access token authenticates model calls to the
// ChatGPT Codex backend (https://chatgpt.com/backend-api/codex/responses); see OpenAiResponses.createWithAuth.
module CodexAuth =

    // The OAuth client id and token endpoint of the `codex login` session this module reuses. Refresh is a stateless POST
    // with the stored refresh_token — no browser, no local callback server.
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
        { accessToken: string
          refreshToken: string
          accountId: string
          expiresAt: DateTimeOffset }

    // The classified result of a token-endpoint exchange. The distinction is the whole point of the recovery policy in
    // createSourceWith — each outcome demands a different response, so a two-state success/failure would be wrong:
    //   Refreshed        → adopt the new tokens.
    //   PermanentFailure → the refresh_token ITSELF was repudiated (invalid_grant / refresh_token_expired / reused /
    //                      invalidated). Re-POSTing it can never succeed, so STOP and surface an actionable "re-login"
    //                      message; only a fresh `codex login` (or a peer writing a newer token to disk) recovers.
    //   TransientFailure → a network error / timeout / 5xx / 429 / unfollowed redirect. Retrying LATER may succeed, so
    //                      back off (exponentially) rather than hammer the endpoint or give up permanently.
    type RefreshOutcome =
        | Refreshed of Tokens
        | PermanentFailure of string
        | TransientFailure of string

    // The credential file `codex login` writes. Honor $CODEX_HOME (as codex does), else ~/.codex/auth.json.
    let defaultAuthPath () : string =
        let home =
            match Environment.GetEnvironmentVariable "CODEX_HOME" with
            | null
            | "" -> Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".codex")
            | h -> h

        Path.Combine(home, "auth.json")

    // base64url (a JWT segment) → bytes. Tolerant of missing padding and of standard base64.
    let private base64UrlDecode (s: string) : byte[] =
        let t = s.Replace('-', '+').Replace('_', '/')

        let padded =
            match t.Length % 4 with
            | 2 -> t + "=="
            | 3 -> t + "="
            | _ -> t

        Convert.FromBase64String padded

    // Parse a JWT payload (the middle segment) to a JSON OBJECT, or None if it isn't a well-formed 3-part JWT whose payload
    // is an object. Requiring an object keeps expiryOf/accountIdOf TOTAL: JsonElement.TryGetProperty throws on a non-object,
    // and a JWT segment can base64-decode to a valid non-object JSON (array/scalar) — which must degrade to "no exp / no
    // account id" (→ refresh / reject), never throw and reject an otherwise-recoverable session.
    let private jwtPayload (jwt: string) : JsonElement option =
        try
            match jwt.Split '.' with
            | [| _; payload; _ |] ->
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
        |> Option.bind (fun p -> ModelCommon.tryProp p "exp")
        |> Option.bind (fun v ->
            match
                if v.ValueKind = JsonValueKind.Number then
                    v.TryGetInt64()
                else
                    false, 0L
            with
            | true, s ->
                try
                    Some(DateTimeOffset.FromUnixTimeSeconds s)
                with _ ->
                    None // FromUnixTimeSeconds throws out of range
            | _ -> None)

    // The ChatGPT account id from the access-token JWT (auth."chatgpt_account_id"). "" when absent (tryProp/strProp guard
    // non-object claims for us, so this stays total).
    let accountIdOf (accessToken: string) : string =
        jwtPayload accessToken
        |> Option.bind (fun p -> ModelCommon.tryProp p authClaim)
        |> Option.map (fun a -> ModelCommon.strProp a "chatgpt_account_id" "")
        |> Option.defaultValue ""

    // Read the tokens from an auth.json string. None unless a ChatGPT session (tokens.access_token + tokens.refresh_token)
    // is present — an api-key-only auth.json is not a subscription credential.
    let parse (json: string) : Tokens option =
        try
            use doc = JsonDocument.Parse json

            match ModelCommon.tryProp doc.RootElement "tokens" with
            | Some tk ->
                let str name = ModelCommon.strProp tk name ""
                let access = str "access_token"
                let refresh = str "refresh_token"

                let accountId =
                    let a = str "account_id" in if a <> "" then a else accountIdOf access
                // Require access + refresh + a resolvable account id. Without the account id the request could only fail at
                // the backend (an empty `chatgpt-account-id` header), so treat an account-less file as no usable session →
                // the provider honestly falls to the stub rather than emitting a request that cannot succeed.
                if access = "" || refresh = "" || accountId = "" then
                    None
                else
                    Some
                        { accessToken = access
                          refreshToken = refresh
                          accountId = accountId
                          expiresAt = expiryOf access |> Option.defaultValue DateTimeOffset.MinValue }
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

    // The refresh request body (JSON), matching what codex sends. Exposed for a unit test of its shape.
    let refreshBody (refreshToken: string) : string =
        JsonSerializer.Serialize
            {| client_id = clientId
               grant_type = "refresh_token"
               refresh_token = refreshToken |}

    // Parse the token endpoint's refresh response. Pure (no I/O) so its branches are unit-testable: an empty/absent
    // access_token → None; a response omitting refresh_token keeps the one we sent (rotation is optional per response);
    // expiry from the new access-token JWT, or (codex's response carries no expires_in) a conservative ~55 min fallback.
    let parseRefreshResponse (json: string) (fallbackRefresh: string) : Tokens option =
        try
            use doc = JsonDocument.Parse json

            let str name =
                ModelCommon.strProp doc.RootElement name ""

            let access = str "access_token"

            if access = "" then
                None
            else
                Some
                    { accessToken = access
                      refreshToken = let r = str "refresh_token" in if r <> "" then r else fallbackRefresh
                      accountId = accountIdOf access
                      expiresAt = expiryOf access |> Option.defaultValue (DateTimeOffset.UtcNow.AddMinutes 55.0) }
        with _ ->
            None

    // Classify a token-endpoint response into the recovery-relevant outcome (see RefreshOutcome). Pure (no I/O) so its
    // branches are unit-testable. A 2xx with a parseable body → Refreshed; a 2xx that does not parse is an anomaly worth a
    // bounded retry → Transient. A 429 / 5xx / unfollowed 3xx is server- or transport-side and may clear → Transient. A 4xx
    // means the request itself was rejected — for a refresh that is the refresh_token being repudiated (invalid_grant /
    // refresh_token_expired / reused / invalidated) → Permanent, with a message naming the fix (`codex login`) when the
    // body confirms the token is dead (an atypical 4xx keeps a generic permanent message — retrying it still cannot help).
    let classifyRefreshResponse (status: int) (body: string) (fallbackRefresh: string) : RefreshOutcome =
        if status >= 200 && status < 300 then
            match parseRefreshResponse body fallbackRefresh with
            | Some t -> Refreshed t
            | None -> TransientFailure(sprintf "token endpoint returned HTTP %d with an unparseable body" status)
        elif status = 429 || status >= 500 || status >= 300 && status < 400 then
            TransientFailure(sprintf "token endpoint returned HTTP %d" status)
        else
            let b = body.ToLowerInvariant()

            let dead =
                [ "invalid_grant"
                  "refresh_token_expired"
                  "refresh_token_reused"
                  "refresh_token_invalidated" ]
                |> List.exists b.Contains

            if dead then
                PermanentFailure "the ChatGPT session's refresh token was rejected — run `codex login` to sign in again"
            else
                PermanentFailure(sprintf "the token endpoint rejected the refresh with HTTP %d" status)

    // Exchange the refresh_token for a fresh access/refresh token by POSTing to `url`, returning the CLASSIFIED outcome.
    // `refresh` wires the real token endpoint; the `url` seam lets an integration test drive the HTTP wrapper (status
    // classification + parse) against a fake listener. A network error / timeout is Transient (retryable). An unfollowed
    // redirect never forwards the refresh_token to the redirect target (authHttp disables auto-redirect), and is Transient.
    let refreshAt (url: string) (refreshToken: string) : Task<RefreshOutcome> =
        task {
            try
                use req = new HttpRequestMessage(HttpMethod.Post, url)
                req.Content <- new StringContent(refreshBody refreshToken, Encoding.UTF8, "application/json")
                use cts = new Threading.CancellationTokenSource(TimeSpan.FromSeconds 20.0)
                use! resp = authHttp.SendAsync(req, cts.Token)
                let! txt = resp.Content.ReadAsStringAsync()
                return classifyRefreshResponse (int resp.StatusCode) txt refreshToken
            with _ ->
                return TransientFailure "network error contacting the token endpoint"
        }

    // Exchange the refresh_token for a fresh access/refresh token (stateless; the same call codex makes on token expiry).
    let refresh (refreshToken: string) : Task<RefreshOutcome> = refreshAt tokenUrl refreshToken

    // Persist refreshed tokens back into auth.json, PRESERVING every other field codex wrote (auth_mode, OPENAI_API_KEY,
    // account_id, ...), so a later Galatea start or a codex reload can pick up the rotation (this does NOT guarantee codex
    // stays in sync if it refreshed concurrently — see createSourceWith). NOTE: `id_token` is intentionally left as codex
    // wrote it — Galatea does not parse the refresh response's id_token; the access_token is the bearer, so calls are
    // unaffected, though codex may display a slightly stale plan/account until its own next refresh. Best-effort; a failure is
    // swallowed (the in-memory tokens still drive this run — see createSource). The temp is created OWNER-ONLY (0600) AT
    // OPEN, so the secret is never on disk world-readable even briefly, then atomically renamed over the target; the temp
    // name is unique so a second instance sharing ~/.codex/auth.json can't corrupt the file mid-write. On Windows the mode
    // is not applied (the profile-directory ACL governs).
    let writeBack (path: string) (t: Tokens) : unit =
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
                    | :? JsonObject as o -> Some o
                    | _ -> None // present but unparseable → do not clobber
                else
                    Some(JsonObject())

            match rootOpt with
            | None -> () // leave the file as-is; the in-memory token drives this run
            | Some root ->
                let tokens =
                    match root["tokens"] with
                    | :? JsonObject as tk -> tk
                    | _ ->
                        let tk = JsonObject()
                        root["tokens"] <- tk
                        tk

                tokens["access_token"] <- JsonValue.Create t.accessToken
                tokens["refresh_token"] <- JsonValue.Create t.refreshToken

                if t.accountId <> "" then
                    tokens["account_id"] <- JsonValue.Create t.accountId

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
          onUnauthorized: unit -> unit } // called on a model-call 401: reload-then-refresh so the retry uses a fresh token

    let private refreshWindow = TimeSpan.FromMinutes 5.0

    // Per-source refresh-failure state (see refreshAndAdopt). `Clear` = no active failure. `Dead rt` = the refresh_token
    // `rt` was permanently repudiated, so it must never be POSTed again — only adopting a strictly-newer on-disk token (a
    // fresh `codex login` or a peer refresh) recovers. `Backoff (notBefore, n)` = `n` consecutive TRANSIENT failures; do
    // not retry the refresh before `notBefore`.
    type private RefreshGate =
        | Clear
        | Dead of string
        | Backoff of DateTimeOffset * int

    // Exponential backoff for consecutive transient refresh failures: 2s, 4s, 8s, … capped at 2 min (`n` is the count).
    let private transientBackoff (n: int) : TimeSpan =
        TimeSpan.FromSeconds(min 120.0 (2.0 * 2.0 ** float (max 0 (n - 1))))

    // Build a Source from the auth.json at `path`, with the refresh function injected. None when no ChatGPT session is
    // present (the provider then falls to the stub, like a missing key). On each call the token is refreshed if within 5
    // min of expiry — re-reading the file first (codex may have refreshed it already), else refreshing and writing back.
    // The injected `refreshFn` is the seam that lets tests drive the refresh success / rotation / failure branches without
    // a network call; `createSource` wires the real `refresh`.
    let createSourceWith
        (refreshFn: string -> Task<RefreshOutcome>)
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

            let usable (t: Tokens) =
                t.expiresAt - DateTimeOffset.UtcNow > refreshWindow

            let sameAccount (t: Tokens) = t.accountId = initial.accountId
            // Refresh with the IN-MEMORY refresh token — NEVER the on-disk one: it is always at least as new (a fresher disk
            // token would carry a usable access token and be adopted before we get here), so after a silent writeBack failure
            // we must not fall back to the already-rotated, revoked token still on disk and brick the session.
            //
            // The outcome drives recovery per best practice — the whole reason refreshFn returns a THREE-way RefreshOutcome:
            //   Refreshed        → adopt + persist; clear the gate.
            //   PermanentFailure → the refresh_token is repudiated. Mark it Dead so we never re-POST it (re-POSTing a revoked
            //                      token can't succeed and is an anomalous hammering pattern); keep the stale token so the
            //                      call surfaces a real 401. A newer on-disk token (a fresh `codex login`) clears the gate.
            //   TransientFailure → back off EXPONENTIALLY (2s, 4s, …) before the next attempt — retrying at once would just
            //                      re-fail, but the failure may clear, so we don't declare the session dead either.
            let refreshAndAdopt () =
                let now = DateTimeOffset.UtcNow

                let blocked =
                    match refreshGate with
                    | Dead rt -> rt = current.refreshToken // the exact token we would POST is known-dead → don't
                    | Backoff(until, _) -> now < until // still within the transient backoff window
                    | Clear -> false

                if blocked then
                    current
                else
                    match (refreshFn current.refreshToken).Result with
                    | Refreshed t ->
                        refreshGate <- Clear

                        let t =
                            { t with
                                accountId = if t.accountId <> "" then t.accountId else current.accountId }

                        current <- t
                        writeBack path t
                        current
                    | PermanentFailure _ ->
                        refreshGate <- Dead current.refreshToken // repudiated: stop POSTing it; keep the stale token
                        current
                    | TransientFailure _ ->
                        let n =
                            match refreshGate with
                            | Backoff(_, k) -> k + 1
                            | _ -> 1

                        refreshGate <- Backoff(now.Add(transientBackoff n), n)
                        current // keep the stale token; the call surfaces the real 401 until the backoff elapses
            // An EXCLUSIVE lock on a sibling .lock file so two GALATEA instances sharing this auth.json don't both spend the
            // rotating refresh token at once. NOTE: codex owns auth.json and does NOT honor this lock, so it only serializes
            // Galatea-vs-Galatea; concurrent codex+Galatea refresh can still desync the token family (documented — prefer a
            // dedicated authFile/CODEX_HOME if you run both actively). Retry ONLY a transient sharing violation; bail at once
            // on a permanent error (missing dir, read-only/denied perms) so a broken path can't stall the loop for ~30s.
            let acquireLock () : FileStream option =
                let lockPath = path + ".lock"

                let rec go n =
                    try
                        Some(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    with
                    | :? DirectoryNotFoundException
                    | :? FileNotFoundException -> None // permanent: the path is gone
                    | :? UnauthorizedAccessException -> None // permanent: read-only dir / denied perms
                    | :? IOException ->
                        if n <= 0 then
                            None
                        else
                            System.Threading.Thread.Sleep 100
                            go (n - 1) // transient: peer holds it
                    | _ -> None

                go 300 // ~30s backstop under genuine contention; the holder keeps it for one refresh, so a peer normally waits ~1s
            // Adopt a usable on-disk token for the same account if codex (or a peer) already refreshed it — so we don't
            // spend a refresh needlessly and don't mix this source's reasoning binding with another ChatGPT account.
            let adoptFreshDisk () =
                match read path with
                | Some disk when usable disk && sameAccount disk ->
                    current <- disk
                    refreshGate <- Clear
                    true // a newer credential clears any Dead/Backoff
                | _ -> false

            let ensure () : Tokens =
                // A needed refresh runs synchronously (.Result) under `gate`. This is a DELIBERATE, bounded block: it fires
                // only within 5 min of expiry (rare), serializes concurrent refreshes to exactly one (in-process via `gate`,
                // cross-process via acquireLock), and cannot deadlock (this host has no SynchronizationContext). The model
                // call cannot proceed without a valid token anyway, so the wait is inherent, not added latency.
                lock gate (fun () ->
                    if usable current then
                        current // still valid
                    elif adoptFreshDisk () then
                        current // codex refreshed the file first — no lock, no refresh needed
                    else
                        match acquireLock () with
                        | Some fl ->
                            use _lock = fl
                            // re-read UNDER the lock: a peer may have just refreshed; adopt its token rather than double-spend
                            if adoptFreshDisk () then current else refreshAndAdopt ()
                        | None -> refreshAndAdopt ()) // couldn't lock (rare) — best-effort refresh
            // Reactive recovery on a model-call 401 (the access token was revoked/rotated before its local expiry): a peer
            // or codex may have written a STRICTLY NEWER token to disk → adopt it; otherwise force a network refresh with
            // the in-memory refresh token. We adopt disk ONLY when `disk.expiresAt > current.expiresAt` — never merely
            // "different" — because writeBack is best-effort (it can silently fail, freezing disk BEHIND the in-memory
            // chain), and adopting an older on-disk token would move `current` backward onto an already-revoked refresh
            // token and brick the session. This is the same anti-brick discipline as refreshAndAdopt/adoptFreshDisk.
            let refreshNow () =
                lock gate (fun () ->
                    match read path with
                    | Some disk when sameAccount disk && disk.expiresAt > current.expiresAt ->
                        current <- disk
                        refreshGate <- Clear
                    | _ ->
                        match acquireLock () with
                        | Some fl ->
                            use _lock = fl

                            match read path with
                            | Some disk when sameAccount disk && disk.expiresAt > current.expiresAt ->
                                current <- disk
                                refreshGate <- Clear
                            | _ -> refreshAndAdopt () |> ignore
                        | None -> refreshAndAdopt () |> ignore)
            // The request headers: bearer + account id + own-name originator + User-Agent + session/request ids. No
            // `OpenAI-Beta` — the ChatGPT Codex backend streams the /responses SSE without it (verified), so we don't send
            // a header we don't need.
            let headers () =
                let t = ensure ()
                // If the refresh_token has been permanently repudiated (Dead) AND the access token is no longer usable,
                // there is no valid request left to make: surface an ACTIONABLE error rather than send a token that can only
                // 401 (which would also pointlessly hammer the backend). ensure() adopts a peer/codex re-login's newer token
                // for the same account and clears the gate, so this fires only when the session is genuinely dead — the
                // model call then rests with a message that names the fix. While the access token is still usable we keep
                // serving it (a dead refresh_token doesn't invalidate a not-yet-expired access token).
                match refreshGate with
                | Dead rt when rt = t.refreshToken && not (usable t) ->
                    raise (
                        ModelCommon.ProviderUnauthorized
                            "the ChatGPT session's refresh token was rejected — run `codex login` to sign in again"
                    )
                | _ -> ()

                [ "Authorization", "Bearer " + t.accessToken
                  "chatgpt-account-id", t.accountId
                  "originator", originator
                  "User-Agent", userAgent
                  "session-id", sessionId
                  "x-client-request-id", Guid.NewGuid().ToString "N" ]

            Some
                { headers = headers
                  bindingKey = initial.accountId
                  sessionId = sessionId
                  onUnauthorized = refreshNow }

    let createSource (path: string) (originator: string) : Source option =
        createSourceWith refresh path originator
