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
                AutomaticDecompression = System.Net.DecompressionMethods.All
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
                (match System.Reflection.Assembly.GetExecutingAssembly().GetName().Version with
                 | null -> "0"
                 | v -> string v)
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
                string Environment.OSVersion.Version
            with _ ->
                "0"
        // lower-case arch ("x64"/"arm64"), as Node (os.arch()) and codex (os_info) report — not .NET's "X64"
        let arch = (string RuntimeInformation.OSArchitecture).ToLowerInvariant()
        sprintf "galatea/%s (%s %s; %s)" ver os release arch // e.g. "galatea/1.0.0.0 (linux 6.6.0.0; x64)"

    type Tokens =
        { accessToken: string
          refreshToken: string
          accountId: string
          expiresAt: DateTimeOffset }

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
            match jwt.Split('.') with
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
                (if v.ValueKind = JsonValueKind.Number then
                     v.TryGetInt64()
                 else
                     (false, 0L))
            with
            | true, s ->
                (try
                    Some(DateTimeOffset.FromUnixTimeSeconds s)
                 with _ ->
                     None) // FromUnixTimeSeconds throws out of range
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
                      refreshToken = (let r = str "refresh_token" in if r <> "" then r else fallbackRefresh)
                      accountId = accountIdOf access
                      expiresAt = expiryOf access |> Option.defaultValue (DateTimeOffset.UtcNow.AddMinutes 55.0) }
        with _ ->
            None

    // Exchange the refresh_token for a fresh access/refresh token by POSTing to `url`. `refresh` wires the real token
    // endpoint; the `url` seam lets an integration test drive the HTTP wrapper (status gating + parse) against a fake
    // listener. Returns None on any failure — a non-2xx (incl. an unfollowed redirect), a network error, or a malformed
    // body — so the caller keeps the old token and the model call surfaces a real 401 rather than a fabricated session.
    let refreshAt (url: string) (refreshToken: string) : Task<Tokens option> =
        task {
            try
                use req = new HttpRequestMessage(HttpMethod.Post, url)
                req.Content <- new StringContent(refreshBody refreshToken, Encoding.UTF8, "application/json")
                use cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 20.0)
                use! resp = authHttp.SendAsync(req, cts.Token)

                if not resp.IsSuccessStatusCode then
                    return None
                else
                    let! txt = resp.Content.ReadAsStringAsync()
                    return parseRefreshResponse txt refreshToken
            with _ ->
                return None
        }

    // Exchange the refresh_token for a fresh access/refresh token (stateless; the same call codex makes on token expiry).
    let refresh (refreshToken: string) : Task<Tokens option> = refreshAt tokenUrl refreshToken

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
                        (try
                            JsonNode.Parse(File.ReadAllText path)
                         with _ ->
                             null)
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
                    (use fs = new FileStream(tmp, opts)
                     use w = new StreamWriter(fs)
                     w.Write json
                     w.Flush()
                     fs.Flush true) // fsync the data before the rename, so a crash can't leave a truncated credential file

                    File.Move(tmp, path, true)
                finally
                    // on a write/rename failure the temp (holding a live credential) must not be left orphaned
                    if File.Exists tmp then
                        (try
                            File.Delete tmp
                         with _ ->
                             ())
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
    let private refreshFailureCooldown = TimeSpan.FromSeconds 60.0 // don't re-hit the token endpoint within this of a failed refresh

    // Build a Source from the auth.json at `path`, with the refresh function injected. None when no ChatGPT session is
    // present (the provider then falls to the stub, like a missing key). On each call the token is refreshed if within 5
    // min of expiry — re-reading the file first (codex may have refreshed it already), else refreshing and writing back.
    // The injected `refreshFn` is the seam that lets tests drive the refresh success / rotation / failure branches without
    // a network call; `createSource` wires the real `refresh`.
    let createSourceWith
        (refreshFn: string -> Task<Tokens option>)
        (path: string)
        (originator: string)
        : Source option =
        match read path with
        | None -> None
        | Some initial ->
            let gate = obj ()
            let mutable current = initial
            let mutable lastRefreshFailure: DateTimeOffset option = None // negative cache — see refreshAndAdopt
            // A stable per-source id sent as the `session-id` header — a normal request-correlation id.
            let sessionId = Guid.NewGuid().ToString "N"

            let usable (t: Tokens) =
                t.expiresAt - DateTimeOffset.UtcNow > refreshWindow
            // Refresh with the IN-MEMORY refresh token — NEVER the on-disk one: it is always at least as new (a fresher disk
            // token would carry a usable access token and be adopted before we get here), so after a silent writeBack failure
            // we must not fall back to the already-rotated, revoked token still on disk and brick the session.
            // A failed refresh is NEGATIVE-CACHED for `refreshFailureCooldown`: a dead/revoked refresh token would otherwise
            // be re-POSTed to auth.openai.com on every subsequent 401 (an anomalous hammering pattern); instead we keep the
            // stale token so the call surfaces a real 401, and don't re-hit the token endpoint until the cooldown elapses.
            let refreshAndAdopt () =
                match lastRefreshFailure with
                | Some t when DateTimeOffset.UtcNow - t < refreshFailureCooldown -> current
                | _ ->
                    match (refreshFn current.refreshToken).Result with
                    | Some t ->
                        lastRefreshFailure <- None

                        let t =
                            { t with
                                accountId = (if t.accountId <> "" then t.accountId else current.accountId) }

                        current <- t
                        writeBack path t
                        current
                    | None ->
                        lastRefreshFailure <- Some DateTimeOffset.UtcNow
                        current // refresh failed: keep the stale token; the call surfaces the real 401
            // An EXCLUSIVE lock on a sibling .lock file so two GALATEA instances sharing this auth.json don't both spend the
            // rotating refresh token at once. NOTE: codex owns auth.json and does NOT honor this lock, so it only serializes
            // Galatea-vs-Galatea; concurrent codex+Galatea refresh can still desync the token family (documented — prefer a
            // dedicated authFile/CODEX_HOME if you run both actively). Retry ONLY a transient sharing violation; bail at once
            // on a permanent error (missing dir, read-only/denied perms) so a broken path can't stall the loop for ~30s.
            let acquireLock () : IO.FileStream option =
                let lockPath = path + ".lock"

                let rec go n =
                    try
                        Some(new IO.FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    with
                    | :? IO.DirectoryNotFoundException
                    | :? IO.FileNotFoundException -> None // permanent: the path is gone
                    | :? UnauthorizedAccessException -> None // permanent: read-only dir / denied perms
                    | :? IO.IOException ->
                        if n <= 0 then
                            None
                        else
                            (System.Threading.Thread.Sleep 100
                             go (n - 1)) // transient: peer holds it
                    | _ -> None

                go 300 // ~30s backstop under genuine contention; the holder keeps it for one refresh, so a peer normally waits ~1s
            // Adopt a usable on-disk token if codex (or a peer) already refreshed it — so we don't spend a refresh needlessly.
            let adoptFreshDisk () =
                match read path with
                | Some disk when usable disk ->
                    current <- disk
                    true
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
                    | Some disk when disk.expiresAt > current.expiresAt -> current <- disk
                    | _ ->
                        match acquireLock () with
                        | Some fl ->
                            use _lock = fl

                            match read path with
                            | Some disk when disk.expiresAt > current.expiresAt -> current <- disk
                            | _ -> refreshAndAdopt () |> ignore
                        | None -> refreshAndAdopt () |> ignore)
            // The request headers: bearer + account id + own-name originator + User-Agent + session/request ids. No
            // `OpenAI-Beta` — the ChatGPT Codex backend streams the /responses SSE without it (verified), so we don't send
            // a header we don't need.
            let headers () =
                let t = ensure ()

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
