namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open ChatGptOAuth

module internal ChatGptAuth =
    type Source =
        { authorize: ProviderHttp.RequestAuthorizer }

    type RefreshResult =
        | Refreshed of Tokens
        | Rejected of ProviderError

    let private invalidGrant error =
        error.code
        |> Option.exists (fun code ->
            List.contains
                code
                [ "invalid_grant"
                  "invalid_refresh_token"
                  "token_expired"
                  "refresh_token_expired"
                  "refresh_token_invalidated"
                  "refresh_token_reused" ])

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
            | ChatGptOAuth.Rejected error -> return Rejected error
            | Granted root ->
                let next = tokens DateTimeOffset.UtcNow (Some current) root

                if next.idToken <> current.idToken then
                    let! keys = signingKeys cancellation

                    let identity =
                        verifyIdentity keys registration.clientId None DateTimeOffset.UtcNow next.idToken

                    if identity.subject <> registration.subject then
                        fail "ChatGPT refresh changed identity. Sign in again."

                return Refreshed next
        }

    let createSourceWith refreshFn path =
        // The binding cannot silently switch to another account while a host is running.
        let initial = ChatGptCredentials.read path

        initial
        |> Option.map (fun pinned ->
            let authorize (cancellation: CancellationToken) =
                task {
                    use! _held = ChatGptCredentials.acquire path cancellation

                    let registration =
                        ChatGptCredentials.read path
                        |> Option.defaultWith (fun () ->
                            fail "ChatGPT credentials are missing. Run galatea auth login.")

                    if
                        (registration.clientId, registration.subject)
                        <> (pinned.clientId, pinned.subject)
                    then
                        fail "The selected ChatGPT account changed. Restart Galatea."

                    let marker = path + ".refreshing"

                    if File.Exists marker then
                        fail "A ChatGPT refresh did not finish saving. Run galatea auth login to recover."

                    let mutable current =
                        registration.tokens
                        |> Option.defaultWith (fun () -> fail "ChatGPT is signed out. Run galatea auth login.")

                    if not (List.contains permission current.scopes) then
                        fail
                            "ChatGPT plan usage is disabled. Run galatea auth consent or configure an API-key provider."

                    if current.expiresAt <= DateTimeOffset.UtcNow.AddSeconds 30.0 then
                        if current.refreshToken.IsNone then
                            fail "ChatGPT sign-in expired. Run galatea auth login."

                        cancellation.ThrowIfCancellationRequested()
                        // A rotating grant can succeed after caller cancellation. Finish and persist under this lock.
                        // The journal prevents another process from reusing an uncertain grant after a crash/save failure.
                        ChatGptCredentials.writeText marker "Refresh in progress; sign in again if this file remains."
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
                        let! result = refreshFn registration current deadline.Token

                        match result with
                        | Refreshed next ->
                            ChatGptCredentials.write path { registration with tokens = Some next }
                            File.Delete marker
                            current <- next
                        | Rejected error ->
                            if invalidGrant error then
                                ChatGptCredentials.write path { registration with tokens = None }

                            File.Delete marker

                            let detail =
                                if invalidGrant error then
                                    "ChatGPT sign-in was revoked or expired. Run galatea auth login."
                                else
                                    "ChatGPT token refresh was rejected."

                            raise (ProviderErrors.Failure(error, ExecutionEvidence.NotStarted, detail))

                    cancellation.ThrowIfCancellationRequested()

                    if not (List.contains permission current.scopes) then
                        fail "ChatGPT plan permission is no longer granted. Run galatea auth consent."

                    return
                        ({ headers = [ "Authorization", "Bearer " + current.accessToken ]
                           onUnauthorized = None }
                        : ProviderHttp.RequestAuthorization)
                }

            { authorize = authorize })

    let createSource path = createSourceWith refresh path
