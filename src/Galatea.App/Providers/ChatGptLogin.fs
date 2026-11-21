namespace Galatea.App.Providers

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open ChatGptOAuth

module internal ChatGptLogin =
    // A local handoff keeps retained ID-token hints out of terminal output and logs.
    // Only the random handoff URL is displayed; the browser receives the authorization URL.
    type Services =
        { hostId: CancellationToken -> Task<string>
          openBrowser: string -> unit
          grant: (string * string) list -> CancellationToken -> Task<GrantResult>
          signingKeys: CancellationToken -> Task<System.Text.Json.JsonElement> }

    let internal receiveCallback
        attempt
        authority
        handoff
        authorization
        (stream: Stream)
        (cancellation: CancellationToken)
        =
        task {
            let mutable result = None

            try
                use connectionDeadline =
                    CancellationTokenSource.CreateLinkedTokenSource cancellation

                connectionDeadline.CancelAfter(TimeSpan.FromSeconds 5.0)
                let ct = connectionDeadline.Token
                let buffer = Array.zeroCreate<byte> 1
                let builder = StringBuilder()
                let mutable eof = false

                while not eof
                      && builder.Length < 16384
                      && not (builder.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) do
                    let! count = stream.ReadAsync(buffer.AsMemory(), ct)

                    if count = 0 then
                        eof <- true
                    else
                        builder.Append(if buffer[0] < 128uy then char buffer[0] else '?') |> ignore

                let raw = builder.ToString()
                let lines = raw.Split("\r\n", StringSplitOptions.None)
                let start = lines[0].Split ' '

                let validHost =
                    lines
                    |> Array.filter (fun line -> line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))

                let status, extra, message =
                    if
                        not (raw.EndsWith("\r\n\r\n", StringComparison.Ordinal))
                        || start.Length <> 3
                        || start[0] <> "GET"
                        || validHost.Length <> 1
                        || validHost[0].Substring(5).Trim() <> authority
                    then
                        "400 Bad Request", "", "Invalid sign-in request."
                    elif start[1] = handoff then
                        "302 Found", $"Location: %s{authorization}\r\n", "Continue with ChatGPT."
                    elif start[1].StartsWith("/auth/callback?", StringComparison.Ordinal) then
                        try
                            let clientId, code = callback attempt (start[1].Substring "/auth/callback".Length)
                            result <- Some(Ok(clientId, code))
                            "200 OK", "", "Authorization received. Return to Galatea to check the sign-in result."
                        with
                        | ConsentDenied ->
                            result <- Some(Error())
                            "400 Bad Request", "", "ChatGPT sign-in was declined or failed."
                        | ProviderErrors.Failure _ ->
                            // Wrong state cannot terminate the pending attempt or redeem a code.
                            "400 Bad Request",
                            "",
                            "Sign-in callback was rejected. Return to Galatea or try signing in again."
                    else
                        "404 Not Found", "", "Not found."

                let body = Utf8.encode message

                let headers =
                    $"HTTP/1.1 %s{status}\r\n%s{extra}Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\nContent-Length: %d{body.Length}\r\n\r\n"

                do! stream.WriteAsync((Utf8.encode headers).AsMemory(), ct)
                do! stream.WriteAsync(body.AsMemory(), ct)
            with
            | :? OperationCanceledException when not cancellation.IsCancellationRequested -> ()
            | :? IOException -> ()
            | :? SocketException -> ()

            cancellation.ThrowIfCancellationRequested()
            return result
        }

    let loginWith services path consent (cancellation: CancellationToken) =
        task {
            let! host = services.hostId cancellation
            use! _held = ChatGptCredentials.acquire path cancellation
            let pendingPath = path + ".pending-client"
            let registered = ChatGptCredentials.read path

            let existing =
                registered
                |> Option.orElseWith (fun () ->
                    if not (File.Exists pendingPath) then
                        None
                    else
                        let pending = ChatGptCredentials.readText pendingPath

                        ensure
                            (not (String.IsNullOrWhiteSpace pending)
                             && pending <> dynamicClient
                             && pending.Length <= 256)
                            "Invalid pending ChatGPT client registration."

                        Some
                            { clientId = pending
                              subject = ""
                              email = None
                              tokens = None })

            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromMinutes 5.0)
            use listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start 8
            let authority = $"127.0.0.1:%d{(listener.LocalEndpoint :?> IPEndPoint).Port}"
            let origin = "http://" + authority
            let attempt = attempt (origin + "/auth/callback") existing
            let authorization = authorizationUrl host consent attempt
            let handoff = "/continue/" + random ()
            services.openBrowser (origin + handoff)

            let mutable result = None

            while result.IsNone do
                use! client = listener.AcceptTcpClientAsync deadline.Token
                use stream = client.GetStream()
                let! received = receiveCallback attempt authority handoff authorization stream deadline.Token
                result <- received

            listener.Stop()

            let clientId, code =
                match result.Value with
                | Ok authorized -> authorized
                | Error() -> fail "ChatGPT sign-in was declined or failed."

            if registered.IsNone then
                ChatGptCredentials.writeText pendingPath clientId

            // Finish a started code exchange independently of cancellation, including durable credential storage.
            use exchangeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)

            match!
                services.grant
                    [ "grant_type", "authorization_code"
                      "client_id", clientId
                      "code", code
                      "code_verifier", attempt.verifier
                      "redirect_uri", attempt.redirectUri
                      "resource", resource ]
                    exchangeDeadline.Token
            with
            | Rejected(error, code) ->
                return
                    raise (
                        ProviderErrors.Failure(
                            { error with
                                started = false
                                message = "ChatGPT sign-in was rejected. " + error.message },
                            code
                        )
                    )
            | NotSent failure -> return raise failure
            | Granted root ->
                let credentials = tokens DateTimeOffset.UtcNow None root
                let! keys = services.signingKeys exchangeDeadline.Token

                let identity =
                    verifyIdentity keys clientId (Some attempt.nonce) DateTimeOffset.UtcNow credentials.idToken

                ensure
                    (registered
                     |> Option.forall (fun saved -> saved.subject = identity.subject && saved.clientId = clientId))
                    "ChatGPT returned a different account. Use a separate authentication file."

                let registration =
                    { clientId = clientId
                      subject = identity.subject
                      email = identity.email
                      tokens = Some credentials }

                ChatGptCredentials.write path registration
                File.Delete pendingPath
                File.Delete(path + ".refreshing")
                return registration
        }

    let login path consent cancellation =
        let openBrowser url =
            eprintfn "Continue with ChatGPT: %s" url
            eprintfn "This login expires in five minutes. Keep this terminal open."

            let manualLogin () =
                let port = Uri(url).Port

                [ "For a remote server, use the computer with your browser:"
                  "1. Open another terminal and run:"
                  $"   ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:%d{port}:127.0.0.1:%d{port} user@server"
                  "   Replace user@server with your SSH destination. Keep the SSH connection open."
                  "2. Open the complete URL above in that computer's browser."
                  "3. After login completes here, press Ctrl+C in the forwarding terminal."
                  "If Galatea runs on your own computer, open the URL directly in its browser."
                  "If login expires, rerun the login command and use its new port and URL." ]
                |> List.iter (eprintfn "%s")

            let hasEnv name =
                not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable name))

            if
                List.exists hasEnv [ "SSH_CONNECTION"; "SSH_CLIENT"; "SSH_TTY" ]
                || (OperatingSystem.IsLinux() && not (hasEnv "DISPLAY" || hasEnv "WAYLAND_DISPLAY"))
            then
                manualLogin ()
            else
                try
                    use _browser = Process.Start(ProcessStartInfo(url, UseShellExecute = true))
                    ()
                // boundary: Opening a browser is best effort; the user can sign in manually.
                with _ ->
                    eprintfn "The browser could not be opened automatically."
                    manualLogin ()

        loginWith
            { hostId = ChatGptCredentials.hostId
              openBrowser = openBrowser
              grant = grant
              signingKeys = signingKeys }
            path
            consent
            cancellation

    let private revoke (registration: Registration) refresh (cancellation: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 20.0)
            let mutable confirmed = false
            let mutable retry = true
            let mutable attempts = 0

            while retry && attempts < 3 && not deadline.IsCancellationRequested do
                attempts <- attempts + 1

                try
                    let! discovery = getJson (issuer + "/.well-known/openid-configuration") deadline.Token
                    ensure (required "issuer" discovery = issuer) "ChatGPT discovery issuer did not match."
                    let endpoint = Uri(required "revocation_endpoint" discovery)

                    ensure
                        (endpoint.Scheme = "https"
                         && endpoint.Host = "auth.openai.com"
                         && endpoint.UserInfo = ""
                         && endpoint.Query = ""
                         && endpoint.Fragment = "")
                        "Invalid ChatGPT revocation endpoint."

                    use request =
                        new HttpRequestMessage(
                            HttpMethod.Post,
                            endpoint,
                            Content =
                                form
                                    [ "token", refresh
                                      "token_type_hint", "refresh_token"
                                      "client_id", registration.clientId ]
                        )

                    use! response =
                        ProviderHttp.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)

                    confirmed <- response.StatusCode = HttpStatusCode.OK
                    retry <- int response.StatusCode >= 500
                with
                | :? HttpRequestException
                | :? IOException -> retry <- true
                // boundary: Non-transient discovery or endpoint validation failure stops revocation retries cleanly.
                | _ -> retry <- false

                if retry && attempts < 3 then
                    do! Task.Delay(attempts * 250)

            return confirmed
        }

    let logoutWith revoke path cancellation =
        task {
            use! _held = ChatGptCredentials.acquire path cancellation

            match ChatGptCredentials.read path with
            | None -> return true
            | Some registration ->
                let mutable confirmed = registration.tokens.IsNone

                match registration.tokens |> Option.bind _.refreshToken with
                | None -> ()
                | Some refresh ->
                    try
                        let! revoked = revoke registration refresh cancellation
                        confirmed <- revoked
                    // boundary: Revocation is best effort; local credentials are cleared either way.
                    with _ ->
                        ()

                ChatGptCredentials.write path { registration with tokens = None }
                File.Delete(path + ".refreshing")
                return confirmed
        }

    let logout path cancellation = logoutWith revoke path cancellation

    let models path cancellation =
        task {
            let source =
                ChatGptAuth.createSource path
                |> Option.defaultWith (fun () -> fail "Run galatea auth login first.")

            let! headers = source.authorize cancellation
            let! root = getJsonWith headers None (resource + "/models") cancellation

            return
                root.GetProperty("models").EnumerateArray()
                |> Seq.filter (fun model -> optional "visibility" model = Some "list")
                |> Seq.map (fun model -> required "slug" model, required "display_name" model)
                |> Seq.toList
        }
