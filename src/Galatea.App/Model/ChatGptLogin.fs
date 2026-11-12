namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Core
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
                let bytes = ResizeArray<byte>()
                let buffer = Array.zeroCreate<byte> 1
                let mutable reading = true

                while reading && bytes.Count < 16384 do
                    let! count = stream.ReadAsync(buffer.AsMemory(), ct)

                    if count = 0 then
                        reading <- false
                    else
                        bytes.Add buffer[0]
                        let n = bytes.Count

                        if
                            n >= 4
                            && bytes[n - 4] = 13uy
                            && bytes[n - 3] = 10uy
                            && bytes[n - 2] = 13uy
                            && bytes[n - 1] = 10uy
                        then
                            reading <- false

                let raw = Encoding.ASCII.GetString(bytes.ToArray())
                let lines = raw.Split("\r\n", StringSplitOptions.None)
                let start = lines[0].Split(' ')

                let validHost =
                    lines
                    |> Array.filter (fun line -> line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))

                let mutable status = "400 Bad Request"
                let mutable extra = ""
                let mutable message = "Invalid sign-in request."

                if
                    raw.EndsWith("\r\n\r\n", StringComparison.Ordinal)
                    && start.Length = 3
                    && start[0] = "GET"
                    && validHost.Length = 1
                    && validHost[0].Substring(5).Trim() = authority
                then
                    let target = start[1]

                    if target = handoff then
                        status <- "302 Found"
                        extra <- "Location: " + authorization + "\r\n"
                        message <- "Continue with ChatGPT."
                    elif target.StartsWith("/auth/callback?", StringComparison.Ordinal) then
                        try
                            let clientId, code = callback attempt (target.Substring("/auth/callback".Length))
                            result <- Some(Ok(clientId, code))
                            status <- "200 OK"
                            message <- "Authorization received. Return to Galatea to check the sign-in result."
                        with
                        | ConsentDenied ->
                            result <- Some(Error())
                            message <- "ChatGPT sign-in was declined or failed."
                        | ProviderErrors.Failure _ ->
                            // Wrong state cannot terminate the pending attempt or redeem a code.
                            message <- "Sign-in callback was rejected. Return to Galatea or try signing in again."
                    else
                        status <- "404 Not Found"
                        message <- "Not found."

                let body = Utf8.encode message

                let headers =
                    sprintf
                        "HTTP/1.1 %s\r\n%sContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\nContent-Length: %d\r\n\r\n"
                        status
                        extra
                        body.Length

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
                    if File.Exists pendingPath then
                        let pending = ChatGptCredentials.readText pendingPath

                        if
                            String.IsNullOrWhiteSpace pending
                            || pending = dynamicClient
                            || pending.Length > 256
                        then
                            fail "Invalid pending ChatGPT client registration."

                        Some
                            { clientId = pending
                              subject = ""
                              email = None
                              tokens = None }
                    else
                        None)

            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromMinutes 5.0)
            use listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start(8)
            let port = (listener.LocalEndpoint :?> IPEndPoint).Port
            let origin = sprintf "http://127.0.0.1:%d" port
            let attempt = attempt (origin + "/auth/callback") existing
            let authorization = authorizationUrl host consent attempt
            let handoff = "/continue/" + random ()
            let localUrl = origin + handoff
            services.openBrowser localUrl

            let mutable result = None

            while result.IsNone do
                use! client = listener.AcceptTcpClientAsync(deadline.Token)

                use stream = client.GetStream()

                let! received =
                    receiveCallback attempt (sprintf "127.0.0.1:%d" port) handoff authorization stream deadline.Token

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

            let! exchanged =
                services.grant
                    [ "grant_type", "authorization_code"
                      "client_id", clientId
                      "code", code
                      "code_verifier", attempt.verifier
                      "redirect_uri", attempt.redirectUri
                      "resource", resource ]
                    exchangeDeadline.Token

            match exchanged with
            | Rejected error ->
                return
                    raise (
                        ProviderErrors.Failure(
                            error,
                            Galatea.Core.ExecutionEvidence.NotStarted,
                            "ChatGPT sign-in was rejected."
                        )
                    )
            | Granted root ->
                let credentials = tokens DateTimeOffset.UtcNow None root
                let! keys = services.signingKeys exchangeDeadline.Token

                let identity =
                    verifyIdentity keys clientId (Some attempt.nonce) DateTimeOffset.UtcNow credentials.idToken

                if
                    registered
                    |> Option.exists (fun saved -> saved.subject <> identity.subject || saved.clientId <> clientId)
                then
                    fail "ChatGPT returned a different account. Use a separate authentication file."

                let registration =
                    { clientId = clientId
                      subject = identity.subject
                      email = identity.email
                      tokens = Some credentials }

                ChatGptCredentials.write path registration

                if File.Exists pendingPath then
                    File.Delete pendingPath

                if File.Exists(path + ".refreshing") then
                    File.Delete(path + ".refreshing")

                return registration
        }

    let login path consent cancellation =
        let openBrowser url =
            eprintfn "Continue with ChatGPT: %s" url
            eprintfn "This login expires in five minutes. Keep this terminal open."

            let manualLogin () =
                let port = Uri(url).Port
                eprintfn "For a remote server, use the computer with your browser:"
                eprintfn "1. Open another terminal and run:"

                eprintfn "   ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:%d:127.0.0.1:%d user@server" port port

                eprintfn "   Replace user@server with your SSH destination. Keep the SSH connection open."
                eprintfn "2. Open the complete URL above in that computer's browser."
                eprintfn "3. After login completes here, press Ctrl+C in the forwarding terminal."
                eprintfn "If Galatea runs on your own computer, open the URL directly in its browser."
                eprintfn "If login expires, rerun the login command and use its new port and URL."

            let hasEnvironment name =
                not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable name))

            let remote =
                [ "SSH_CONNECTION"; "SSH_CLIENT"; "SSH_TTY" ] |> List.exists hasEnvironment

            let headless =
                OperatingSystem.IsLinux()
                && not (hasEnvironment "DISPLAY" || hasEnvironment "WAYLAND_DISPLAY")

            if remote || headless then
                manualLogin ()
            else
                try
                    use _browser = Process.Start(ProcessStartInfo(url, UseShellExecute = true))
                    ()
                // Opening a browser is best effort; the user can sign in manually.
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

                    if required "issuer" discovery <> issuer then
                        fail "ChatGPT discovery issuer did not match."

                    let endpoint = Uri(required "revocation_endpoint" discovery)

                    if
                        endpoint.Scheme <> "https"
                        || endpoint.Host <> "auth.openai.com"
                        || endpoint.UserInfo <> ""
                        || endpoint.Query <> ""
                        || endpoint.Fragment <> ""
                    then
                        fail "Invalid ChatGPT revocation endpoint."

                    use request = new HttpRequestMessage(HttpMethod.Post, endpoint)

                    request.Content <-
                        form
                            [ "token", refresh
                              "token_type_hint", "refresh_token"
                              "client_id", registration.clientId ]

                    use! response =
                        ProviderHttp.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)

                    confirmed <- response.StatusCode = HttpStatusCode.OK
                    retry <- int response.StatusCode >= 500
                with
                | :? HttpRequestException
                | :? IOException -> retry <- true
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
                    // Revocation is best effort; local credentials are cleared either way.
                    with _ ->
                        ()

                ChatGptCredentials.write path { registration with tokens = None }

                if File.Exists(path + ".refreshing") then
                    File.Delete(path + ".refreshing")

                return confirmed
        }

    let logout path cancellation = logoutWith revoke path cancellation

    let models path cancellation =
        task {
            let source =
                ChatGptAuth.createSource path
                |> Option.defaultWith (fun () -> fail "Run galatea auth login first.")

            let! authorization = source.authorize cancellation
            use request = new HttpRequestMessage(HttpMethod.Get, resource + "/models")

            for name, value in authorization.headers do
                request.Headers.Add(name, value)

            use! response = ProviderHttp.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
            let! body = HttpBody.readUtf8 limit response.Content cancellation

            if not response.IsSuccessStatusCode then
                raise (ProviderErrors.statusFailure response body)

            let root = objectOf body

            return
                root.GetProperty("models").EnumerateArray()
                |> Seq.filter (fun model -> optional "visibility" model = Some "list")
                |> Seq.map (fun model -> required "slug" model, required "display_name" model)
                |> Seq.toList
        }
