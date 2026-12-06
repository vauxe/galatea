namespace Galatea.App.Providers

open System
open Galatea.App.Common
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common.ResultWorkflow
open ChatGptOAuth

module internal ChatGptAuth =
    [<NoEquality; NoComparison>]
    type Source =
        {
            clientId: string
            subject: string
            authorize: CancellationToken -> Task<Result<(string * string) list, ProviderError * string option>>
        }

    type RefreshResult =
        | Refreshed of Tokens
        | Rejected of error: ProviderError * code: string option
        | Uncertain of error: ProviderError * code: string option
        /// The refresh token never left this process, so the server cannot have consumed the grant.
        | NotSent of ProviderError

    let private refresh (registration: Registration) (current: Tokens) cancellation =
        task {
            let! response =
                grant
                    [
                        "grant_type", "refresh_token"
                        "client_id", registration.clientId
                        "refresh_token", current.refreshToken.Value
                        "resource", resource
                    ]
                    cancellation

            match response with
            | ChatGptOAuth.Rejected(error, code) -> return Rejected(error, code)
            | ChatGptOAuth.NotSent failure -> return NotSent failure
            | ChatGptOAuth.Uncertain failure -> return Uncertain(failure, None)
            | InvalidReply reason -> return Uncertain(localError reason)
            | Granted root ->
                match tokens DateTimeOffset.UtcNow (Some current) root with
                | Error reason -> return Uncertain(localError reason)
                | Ok next when next.idToken = current.idToken -> return Refreshed next
                | Ok next ->
                    let! keys = signingKeys cancellation

                    match keys with
                    | Error error -> return Uncertain error
                    | Ok keys ->
                        let! verified =
                            verifyIdentity keys registration.clientId None DateTimeOffset.UtcNow next.idToken

                        return
                            match verified with
                            | Ok identity when identity.subject = registration.subject -> Refreshed next
                            | Ok _ -> Uncertain(localError "ChatGPT refresh changed identity. Sign in again.")
                            | Error reason -> Uncertain(localError reason)
        }

    let private currentRegistration path marker (pinned: Registration) =
        result {
            let! registration =
                ChatGptCredentials.tryRead path
                |> Result.bind (ofOption (localError "ChatGPT credentials are missing. Run galatea auth login."))

            do!
                check
                    ((registration.clientId, registration.subject) = (pinned.clientId, pinned.subject))
                    (localError "The selected ChatGPT account changed. Run /stop-host and reconnect.")

            do!
                check
                    (not (File.Exists marker))
                    (localError "A ChatGPT refresh did not finish saving. Run galatea auth login to recover.")

            let! current =
                registration.tokens
                |> ofOption (localError "ChatGPT is signed out. Run galatea auth login.")

            do!
                check
                    (List.contains permission current.scopes)
                    (localError
                        "ChatGPT plan usage is disabled. Run galatea auth consent or configure an API-key provider.")

            return registration, current
        }

    let private renew refreshFn path marker registration current (cancellation: CancellationToken) =
        task {
            if current.refreshToken.IsNone then
                return Error(localError "ChatGPT sign-in expired. Run galatea auth login.")
            else
                cancellation.ThrowIfCancellationRequested()
                // A rotating grant and its save finish under the lock, even after the caller stops waiting.
                match
                    ChatGptCredentials.writeText marker "Refresh in progress; sign in again if this file remains."
                with
                | Error error -> return Error error
                | Ok() ->
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)

                    let! refreshed = refreshFn registration current deadline.Token

                    return
                        result {
                            match refreshed with
                            | Refreshed next ->
                                do! ChatGptCredentials.write path { registration with tokens = Some next }
                                SafeFs.delete marker

                                cancellation.ThrowIfCancellationRequested()

                                do!
                                    check
                                        (List.contains permission next.scopes)
                                        (localError
                                            "ChatGPT plan permission is no longer granted. Run galatea auth consent.")

                                return next
                            | Rejected(error, code) ->
                                let revoked = Option.exists ProviderErrors.isInvalidGrant code

                                if revoked then
                                    do! ChatGptCredentials.write path { registration with tokens = None }

                                SafeFs.delete marker

                                let detail =
                                    if revoked then
                                        "ChatGPT sign-in was revoked or expired. Run galatea auth login."
                                    else
                                        "ChatGPT token refresh was rejected."

                                return!
                                    Error(
                                        { error with
                                            started = false
                                            message = detail + " " + error.message
                                        },
                                        code
                                    )
                            | Uncertain(error, code) -> return! Error(error, code)
                            | NotSent error ->
                                SafeFs.delete marker
                                return! Error(error, None)
                        }
        }

    let private authorize refreshFn path pinned cancellation =
        task {
            try
                match! ChatGptCredentials.tryAcquire path cancellation with
                | Error error -> return Error error
                | Ok held ->
                    use _held = held
                    let marker = path + ".refreshing"

                    match currentRegistration path marker pinned with
                    | Error error -> return Error error
                    | Ok(registration, current) ->
                        let! tokens =
                            if current.expiresAt <= DateTimeOffset.UtcNow.AddSeconds 30.0 then
                                renew refreshFn path marker registration current cancellation
                            else
                                Task.FromResult(Ok current)

                        return
                            tokens
                            |> Result.map (fun current ->
                                cancellation.ThrowIfCancellationRequested()
                                [ "Authorization", "Bearer " + current.accessToken ])
            with
            | :? IOException
            | :? UnauthorizedAccessException ->
                return Error(localError "ChatGPT credentials could not be read or saved.")
        }

    type AuthorizationLifetime() =
        let active = ConcurrentDictionary<Task, byte>()

        member _.Wait(pending: Task<'a>, cancellation: CancellationToken) =
            if not pending.IsCompleted && active.TryAdd(pending, 0uy) then
                pending.ContinueWith(
                    (fun (settled: Task) ->
                        if settled.IsFaulted then
                            settled.Exception |> ignore

                        active.TryRemove settled |> ignore),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                )
                |> ignore

            pending.WaitAsync cancellation

        member _.Drain() =
            task { do! Task.WhenAll(active.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing) }

        interface IAsyncDisposable with
            member this.DisposeAsync() = ValueTask(this.Drain())

    let createTrackedSourceWith (lifetime: AuthorizationLifetime) refreshFn path =
        ChatGptCredentials.tryRead path
        |> Result.map (
            Option.map (fun pinned ->
                {
                    clientId = pinned.clientId
                    subject = pinned.subject
                    authorize =
                        fun cancellation -> lifetime.Wait(authorize refreshFn path pinned cancellation, cancellation)
                })
        )

    let createSourceWith refreshFn path =
        createTrackedSourceWith (AuthorizationLifetime()) refreshFn path

    let createTrackedSource lifetime path =
        createTrackedSourceWith lifetime refresh path

    let createSource path = createSourceWith refresh path
