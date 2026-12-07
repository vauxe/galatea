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
open Galatea.Agent
open Galatea.App.Common.ResultWorkflow
open System.Text.Json
open ChatGptOAuth

module internal ChatGptLogin =
    // A local handoff keeps retained ID-token hints out of terminal output and logs.
    // Only the random handoff URL is displayed; the browser receives the authorization URL.
    [<NoEquality; NoComparison>]
    type Services =
        {
            hostId: CancellationToken -> Task<Result<string, ProviderError * string option>>
            openBrowser: string -> CancellationToken -> Task
            grant: (string * string) list -> CancellationToken -> Task<Result<JsonElement, GrantFailure>>
            signingKeys:
                CancellationToken
                    -> Task<Result<System.Text.Json.JsonElement, Galatea.Agent.ProviderError * string option>>
        }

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
                let buffer = Array.zeroCreate<byte>(16 * 1024)
                let terminator = "\r\n\r\n"B
                let mutable length = 0
                let mutable headerEnd = -1
                let mutable eof = false

                while not eof && headerEnd < 0 && length < buffer.Length do
                    let! count = stream.ReadAsync(buffer.AsMemory(length), ct)
                    eof <- count = 0

                    if not eof then
                        let start = max 0 (length - (terminator.Length - 1))
                        length <- length + count
                        let offset = buffer.AsSpan(start, length - start).IndexOf(terminator.AsSpan())

                        if offset >= 0 then
                            headerEnd <- start + offset

                let raw = Encoding.ASCII.GetString(buffer, 0, max 0 headerEnd)
                let lines = raw.Split("\r\n", StringSplitOptions.None)
                let start = lines[0].Split ' '

                let validHost =
                    lines
                    |> Array.filter (fun line -> line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))

                let status, extra, message =
                    if
                        headerEnd < 0
                        || start.Length <> 3
                        || start[0] <> "GET"
                        || validHost.Length <> 1
                        || validHost[0].Substring(5).Trim() <> authority
                    then
                        "400 Bad Request", "", "Invalid sign-in request."
                    elif start[1] = handoff then
                        "302 Found", $"Location: %s{authorization}\r\n", "Continue with ChatGPT."
                    elif start[1].StartsWith("/auth/callback?", StringComparison.Ordinal) then
                        match callback attempt (start[1].Substring "/auth/callback".Length) with
                        | Ok(clientId, code) ->
                            result <- Some(Ok(clientId, code))
                            "200 OK", "", "Authorization received. Return to Galatea to check the sign-in result."
                        | Error ConsentDenied ->
                            result <- Some(Error())
                            "400 Bad Request", "", "ChatGPT sign-in was declined or failed."
                        | Error(InvalidCallback _) ->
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

    let private previousRegistration pendingPath registered =
        match registered with
        | Some _ -> Ok registered
        | None when not (File.Exists pendingPath) -> Ok None
        | None ->
            result {
                let! pending = ChatGptCredentials.readText pendingPath

                do!
                    check
                        (not (String.IsNullOrWhiteSpace pending)
                         && pending <> dynamicClient
                         && pending.Length <= 256)
                        (localError "Invalid pending ChatGPT client registration.")

                return
                    Some
                        {
                            clientId = pending
                            subject = ""
                            email = None
                            tokens = None
                        }
            }

    let private receiveAuthorization services host consent existing cancellation =
        task {
            use deadline =
                CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

            deadline.CancelAfter(TimeSpan.FromMinutes 5.0)
            use listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start 8
            let authority = $"127.0.0.1:%d{(listener.LocalEndpoint :?> IPEndPoint).Port}"
            let origin = "http://" + authority
            let attempt = attempt (origin + "/auth/callback") existing
            let authorization = authorizationUrl host consent attempt
            let handoff = "/continue/" + random ()
            do! services.openBrowser (origin + handoff) deadline.Token

            let mutable received = None

            while received.IsNone do
                use! client = listener.AcceptTcpClientAsync deadline.Token
                use stream = client.GetStream()

                let! callback =
                    receiveCallback attempt authority handoff authorization stream deadline.Token

                received <- callback

            return
                match received.Value with
                | Ok(clientId, code) -> Ok(attempt, clientId, code)
                | Error() -> Error(localError "ChatGPT sign-in was declined or failed.")
        }

    let private redeem services (attempt: Attempt) clientId code =
        task {
            // Finish a started code exchange independently of cancellation, including durable credential storage.
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)

            match!
                services.grant
                    [
                        "grant_type", "authorization_code"
                        "client_id", clientId
                        "code", code
                        "code_verifier", attempt.verifier
                        "redirect_uri", attempt.redirectUri
                        "resource", resource
                    ]
                    deadline.Token
            with
            | Error(GrantFailure.Rejected(error, code)) ->
                return
                    Error(
                        { error with
                            started = false
                            message = "ChatGPT sign-in was rejected. " + error.message
                        },
                        code
                    )
            | Error(GrantFailure.NotSent error) -> return Error(error, None)
            | Error(GrantFailure.Uncertain(error, code)) -> return Error(error, code)
            | Ok root ->
                match tokens DateTimeOffset.UtcNow None root with
                | Error reason -> return Error(localError reason)
                | Ok credentials ->
                    let! keys = services.signingKeys deadline.Token

                    match keys with
                    | Error error -> return Error error
                    | Ok keys ->
                        let! verified =
                            verifyIdentity keys clientId (Some attempt.nonce) DateTimeOffset.UtcNow credentials.idToken

                        return
                            verified
                            |> Result.mapError localError
                            |> Result.map (fun identity ->
                                {
                                    clientId = clientId
                                    subject = identity.subject
                                    email = identity.email
                                    tokens = Some credentials
                                })
        }

    let private signIn services host path consent cancellation =
        task {
            let pendingPath = path + ".pending-client"

            let registrations =
                result {
                    let! registered = ChatGptCredentials.tryRead path
                    let! existing = previousRegistration pendingPath registered
                    return registered, existing
                }

            match registrations with
            | Error error -> return Error error
            | Ok(registered, existing) ->
                match! receiveAuthorization services host consent existing cancellation with
                | Error error -> return Error error
                | Ok(attempt, clientId, code) ->
                    let pending =
                        if registered.IsNone then
                            ChatGptCredentials.writeText pendingPath clientId
                        else
                            Ok()

                    match pending with
                    | Error error -> return Error error
                    | Ok() ->
                        let! redeemed = redeem services attempt clientId code

                        return
                            result {
                                let! registration = redeemed

                                do!
                                    check
                                        (registered
                                         |> Option.forall (fun saved ->
                                             saved.subject = registration.subject && saved.clientId = clientId))
                                        (localError
                                            "ChatGPT returned a different account. Use a separate authentication file.")

                                do! ChatGptCredentials.write path registration
                                File.Delete pendingPath
                                SafeFs.delete (path + ".refreshing")
                                return registration
                            }
        }

    let loginWith services path consent (cancellation: CancellationToken) =
        task {
            match! services.hostId cancellation with
            | Error error -> return Error error
            | Ok host ->
                match! ChatGptCredentials.tryAcquire path cancellation with
                | Error error -> return Error error
                | Ok held ->
                    use _held = held
                    return! signIn services host path consent cancellation
        }

    let login path consent cancellation =
        let openBrowser url (ct: CancellationToken) =
            ct.ThrowIfCancellationRequested()
            Console.Error.WriteLine($"Continue with ChatGPT: {url}")
            Console.Error.WriteLine("This login expires in five minutes. Keep this terminal open.")

            let manualLogin () =
                let port = Uri(url).Port

                [
                    "For a remote server, use the computer with your browser:"
                    "1. Open another terminal and run:"
                    $"   ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:%d{port}:127.0.0.1:%d{port} user@server"
                    "   Replace user@server with your SSH destination. Keep the SSH connection open."
                    "2. Open the complete URL above in that computer's browser."
                    "3. After login completes here, press Ctrl+C in the forwarding terminal."
                    "If Galatea runs on your own computer, open the URL directly in its browser."
                    "If login expires, rerun the login command and use its new port and URL."
                ]
                |> List.iter Console.Error.WriteLine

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
                    Console.Error.WriteLine("The browser could not be opened automatically.")
                    manualLogin ()

            Task.CompletedTask

        loginWith
            {
                hostId = ChatGptCredentials.hostId
                openBrowser = openBrowser
                grant = grant
                signingKeys = signingKeys
            }
            path
            consent
            cancellation

    type internal LoginPrompt =
        {
            url: string
            sshCommand: string option
            browserOpened: bool
        }

    let private resolveOpener () =
        if OperatingSystem.IsLinux() then
            Environment.GetEnvironmentVariable "PATH"
            |> Option.ofObj
            |> Option.bind (fun path ->
                path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                |> Array.map (fun directory -> Path.GetFullPath(Path.Combine(directory, "xdg-open")))
                |> Array.tryFind HostFilePath.linuxExecutable)
        elif OperatingSystem.IsMacOS() && File.Exists "/usr/bin/open" then
            Some "/usr/bin/open"
        else
            None

    let openBrowserInteractiveWith
        remote
        resolve
        (start: ProcessStartInfo -> Process | null)
        (url: string)
        (ct: CancellationToken)
        =
        task {
            ct.ThrowIfCancellationRequested()

            if remote then
                let port = Uri(url).Port

                return
                    {
                        url = url
                        sshCommand =
                            Some
                                $"ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:%d{port}:127.0.0.1:%d{port} user@server"
                        browserOpened = false
                    }
            else
                let! opened =
                    task {
                        try
                            if OperatingSystem.IsWindows() then
                                use browser = start (ProcessStartInfo(url, UseShellExecute = true))
                                return not (isNull browser)
                            else
                                match resolve () with
                                | None -> return false
                                | Some opener ->
                                    let info =
                                        ProcessStartInfo(
                                            "/bin/sh",
                                            UseShellExecute = false,
                                            RedirectStandardInput = true,
                                            RedirectStandardOutput = true,
                                            RedirectStandardError = true
                                        )

                                    for arg in
                                        [ "-c"; """exec "$1" "$2" </dev/null >/dev/null 2>&1"""; "_"; opener; url ] do
                                        info.ArgumentList.Add arg

                                    match start info with
                                    | null -> return false
                                    | browser ->
                                        use browser = browser
                                        browser.StandardInput.Close()
                                        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
                                        deadline.CancelAfter(TimeSpan.FromSeconds 2.)

                                        let drain (reader: StreamReader) =
                                            reader.BaseStream.CopyToAsync(Stream.Null, deadline.Token)

                                        do! Task.WhenAll(drain browser.StandardOutput, drain browser.StandardError)

                                        // Some openers stay alive with the browser after detaching their streams.
                                        deadline.CancelAfter(TimeSpan.FromMilliseconds 300.)

                                        try
                                            do! browser.WaitForExitAsync deadline.Token
                                            return browser.ExitCode = 0
                                        with :? OperationCanceledException when not ct.IsCancellationRequested ->
                                            return true
                        with
                        | :? ComponentModel.Win32Exception
                        | :? IOException
                        | :? UnauthorizedAccessException -> return false
                        | :? OperationCanceledException when not ct.IsCancellationRequested -> return false
                    }

                return
                    {
                        url = url
                        sshCommand = None
                        browserOpened = opened
                    }
        }

    let loginInteractive (onPrompt: LoginPrompt -> unit) path consent cancellation =
        let hasEnv name =
            not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable name))

        let remote =
            List.exists hasEnv [ "SSH_CONNECTION"; "SSH_CLIENT"; "SSH_TTY" ]
            || (OperatingSystem.IsLinux() && not (hasEnv "DISPLAY" || hasEnv "WAYLAND_DISPLAY"))

        let openBrowser url cancellation =
            task {
                let! prompt =
                    openBrowserInteractiveWith remote resolveOpener Process.Start url cancellation

                onPrompt prompt
            }
            :> Task

        loginWith
            {
                hostId = ChatGptCredentials.hostId
                openBrowser = openBrowser
                grant = grant
                signingKeys = signingKeys
            }
            path
            consent
            cancellation

    let private revocationEndpoint discovery =
        result {
            let! actual = required "issuer" discovery
            do! check (actual = issuer) "ChatGPT discovery issuer did not match."
            let! raw = required "revocation_endpoint" discovery

            match Uri.TryCreate(raw, UriKind.Absolute) with
            | true, NonNull endpoint when
                endpoint.Scheme = "https"
                && endpoint.Host = "auth.openai.com"
                && endpoint.UserInfo = ""
                && endpoint.Query = ""
                && endpoint.Fragment = ""
                ->
                return endpoint
            | _ -> return! Error "Invalid ChatGPT revocation endpoint."
        }

    let internal revokeWith getDiscovery send (registration: Registration) refresh (cancellation: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 20.0)
            let mutable confirmed = false
            let mutable retry = true
            let mutable attempts = 0

            while retry && attempts < 3 && not deadline.IsCancellationRequested do
                attempts <- attempts + 1

                try
                    let! discovery =
                        getDiscovery (issuer + "/.well-known/openid-configuration") deadline.Token

                    match discovery |> Result.bind (revocationEndpoint >> Result.mapError localError) with
                    | Error _ -> retry <- false
                    | Ok endpoint ->
                        use request =
                            new HttpRequestMessage(
                                HttpMethod.Post,
                                endpoint,
                                Content =
                                    form
                                        [
                                            "token", refresh
                                            "token_type_hint", "refresh_token"
                                            "client_id", registration.clientId
                                        ]
                            )

                        use! (response: HttpResponseMessage) = send request deadline.Token

                        confirmed <- response.StatusCode = HttpStatusCode.OK
                        retry <- int response.StatusCode >= 500
                with
                | :? HttpRequestException
                | :? IOException -> retry <- true
                | :? InvalidDataException
                | :? OperationCanceledException -> retry <- false

                if retry && attempts < 3 then
                    do! Task.Delay(attempts * 250, deadline.Token)

            return confirmed
        }

    let logoutWith revoke path cancellation =
        task {
            match! ChatGptCredentials.tryAcquire path cancellation with
            | Error error -> return Error error
            | Ok held ->
                use _held = held

                match ChatGptCredentials.tryRead path with
                | Error error -> return Error error
                | Ok None -> return Ok true
                | Ok(Some registration) ->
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

                    return
                        result {
                            do! ChatGptCredentials.write path { registration with tokens = None }
                            SafeFs.delete (path + ".refreshing")
                            return confirmed
                        }
        }

    let logout path cancellation =
        let send request ct =
            ProviderClient.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)

        logoutWith (revokeWith getJson send) path cancellation

    let visibleModels root =
        result {
            let! models = arrayField "models" root

            let! visible =
                models
                |> traverse (fun model ->
                    result {
                        let! visibility = optional "visibility" model

                        if visibility = Some "list" then
                            let! slug = required "slug" model
                            let! name = required "display_name" model

                            return
                                Some
                                    {
                                        slug = slug
                                        display_name = name
                                        reasoning_levels = ProviderJson.advertisedLevels model
                                        context_window = ProviderJson.totalWindow model
                                        default_reasoning_level = ProviderJson.defaultLevel model
                                    }
                        else
                            return None
                    })

            return List.choose id visible |> AvailableModel.bounded
        }

    let queryModelsWith getJson (source: ChatGptAuth.Source) cancellation =
        task {
            match! source.authorize cancellation with
            | Error error -> return Error error
            | Ok headers ->
                let! root =
                    getJson headers (Some "ChatGPT model discovery request failed.") (resource + "/models") cancellation

                return root |> Result.bind (visibleModels >> Result.mapError localError)
        }

    let queryModels = queryModelsWith getJsonWith

    let models path cancellation =
        task {
            use authorization = new ChatGptAuth.AuthorizationLifetime()

            let source =
                ChatGptAuth.createTrackedSource authorization path
                |> Result.bind (ofOption (localError "Run galatea auth login first."))

            match source with
            | Error error -> return Error error
            | Ok source -> return! queryModels source cancellation
        }
