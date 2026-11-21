namespace Galatea.App.Providers

open System
open System.IO
open System.Threading
open ChatGptOAuth

module internal ChatGptAuth =
    type Source =
        { authorize: ProviderHttp.RequestAuthorizer }

    type RefreshResult =
        | Refreshed of Tokens
        | Rejected of error: Galatea.Agent.ProviderError * code: string option
        /// The refresh token never left this process, so the server cannot have consumed the grant.
        | NotSent of exn

    let private refresh (registration: Registration) (current: Tokens) cancellation =
        task {
            let refreshToken =
                current.refreshToken
                |> Option.defaultWith (fun () -> fail "ChatGPT sign-in cannot be renewed. Run galatea auth login.")

            let! result =
                grant
                    [ "grant_type", "refresh_token"
                      "client_id", registration.clientId
                      "refresh_token", refreshToken
                      "resource", resource ]
                    cancellation

            match result with
            | ChatGptOAuth.Rejected(error, code) -> return Rejected(error, code)
            | ChatGptOAuth.NotSent failure -> return NotSent failure
            | Granted root ->
                let next = tokens DateTimeOffset.UtcNow (Some current) root

                if next.idToken <> current.idToken then
                    let! keys = signingKeys cancellation

                    let identity =
                        verifyIdentity keys registration.clientId None DateTimeOffset.UtcNow next.idToken

                    ensure (identity.subject = registration.subject) "ChatGPT refresh changed identity. Sign in again."

                return Refreshed next
        }

    let createSourceWith refreshFn path =
        // The binding cannot silently switch to another account while a host is running.
        ChatGptCredentials.read path
        |> Option.map (fun pinned ->
            { authorize =
                fun (cancellation: CancellationToken) ->
                    task {
                        use! _held = ChatGptCredentials.acquire path cancellation

                        let registration =
                            ChatGptCredentials.read path
                            |> Option.defaultWith (fun () ->
                                fail "ChatGPT credentials are missing. Run galatea auth login.")

                        ensure
                            ((registration.clientId, registration.subject) = (pinned.clientId, pinned.subject))
                            "The selected ChatGPT account changed. Restart Galatea."

                        let marker = path + ".refreshing"

                        ensure
                            (not (File.Exists marker))
                            "A ChatGPT refresh did not finish saving. Run galatea auth login to recover."

                        let mutable current =
                            registration.tokens
                            |> Option.defaultWith (fun () -> fail "ChatGPT is signed out. Run galatea auth login.")

                        ensure
                            (List.contains permission current.scopes)
                            "ChatGPT plan usage is disabled. Run galatea auth consent or configure an API-key provider."

                        if current.expiresAt <= DateTimeOffset.UtcNow.AddSeconds 30.0 then
                            ensure current.refreshToken.IsSome "ChatGPT sign-in expired. Run galatea auth login."
                            cancellation.ThrowIfCancellationRequested()
                            // A rotating grant can succeed after caller cancellation. Finish and persist under this lock.
                            // The marker prevents reuse of a grant whose outcome is uncertain after a crash or failure.
                            // It is removed when the outcome is known, including a failure before the request was sent.
                            ChatGptCredentials.writeText
                                marker
                                "Refresh in progress; sign in again if this file remains."

                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)

                            match! refreshFn registration current deadline.Token with
                            | Refreshed next ->
                                ChatGptCredentials.write path { registration with tokens = Some next }
                                File.Delete marker
                                current <- next
                            | Rejected(error, code) ->
                                let revoked = Option.exists ProviderErrors.isInvalidGrant code

                                if revoked then
                                    ChatGptCredentials.write path { registration with tokens = None }

                                File.Delete marker

                                let detail =
                                    if revoked then
                                        "ChatGPT sign-in was revoked or expired. Run galatea auth login."
                                    else
                                        "ChatGPT token refresh was rejected."

                                raise (
                                    ProviderErrors.Failure(
                                        { error with
                                            started = false
                                            message = detail + " " + error.message },
                                        code
                                    )
                                )
                            | NotSent failure ->
                                File.Delete marker
                                raise failure

                        cancellation.ThrowIfCancellationRequested()

                        ensure
                            (List.contains permission current.scopes)
                            "ChatGPT plan permission is no longer granted. Run galatea auth consent."

                        return [ "Authorization", "Bearer " + current.accessToken ]
                    } })

    let createSource path = createSourceWith refresh path
