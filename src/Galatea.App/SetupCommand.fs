namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Common.ChatGptLocal
open Galatea.App.Providers
open Galatea.App.Transport
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Tui
open Galatea.Tui.SetupWizard

module internal SetupCommand =
    let private querySettings (connection: IClientConnection) request cancellation =
        CliRequest.send connection cancellation (Request.Settings(CliRequest.id (), request))

    let private settingsReply =
        Result.bind (function
            | ServerFrame.Reply(_, HostReply.Settings(settings)) -> Ok settings
            | _ -> Error "Expected a settings reply.")

    let private getSettings connection cancellation =
        task {
            let! reply = querySettings connection (SettingsRequest.Get None) cancellation
            return settingsReply reply
        }

    let private withSetupHost directory (cancellation: CancellationToken) refuse work =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 20.)

            match! SocketClientConnection.AttachRunning(directory, deadline.Token) with
            | Error reason -> return Error(refuse reason)
            | Ok connection ->
                use _owned =
                    { new IAsyncDisposable with
                        member _.DisposeAsync() = ValueTask(connection.Close())
                    }

                return! work connection deadline.Token
        }

    let private saveOnHost directory version sections cancellation =
        withSetupHost directory cancellation SaveFailure.Refused (fun connection cancellation ->
            task {
                let update =
                    Request.Settings(CliRequest.id (), SettingsRequest.Update(version, sections))

                match! CliRequest.exchangeTracked connection cancellation cancellation ignore update with
                | Ok(ServerFrame.Reply(_, HostReply.Settings(settings))) -> return Ok settings
                | Ok _ -> return Error(SaveFailure.Uncertain "Expected a settings reply.")
                | Error(CliRequest.ExchangeError.HostProblem problem) ->
                    match problem.code with
                    | ProblemCode.Conflict ->
                        let! refreshed = getSettings connection cancellation
                        return Error(SaveFailure.Conflict refreshed)
                    | ProblemCode.Refused
                    | ProblemCode.InvalidRequest
                    | ProblemCode.TooLarge -> return Error(SaveFailure.Refused problem.text)
                    | _ -> return Error(SaveFailure.Uncertain problem.text)
                | Error(CliRequest.ExchangeError.NotSent reason) -> return Error(SaveFailure.Refused reason)
                | Error failure -> return Error(SaveFailure.Uncertain failure.text)
            })

    let private registrationPath directory custom =
        defaultArg custom (AgentDirectory.chatGptAuthPath directory)

    let accountChanged directory path configuredPaths previous (registration: ChatGptOAuth.Registration) =
        match previous with
        | Some(old: ChatGptOAuth.Registration) ->
            (old.clientId, old.subject) <> (registration.clientId, registration.subject)
        | None ->
            configuredPaths
            |> List.exists (fun custom -> Path.GetFullPath(registrationPath directory custom) = Path.GetFullPath path)

    let loginWith
        signIn
        (onPrompt: LoginPrompt -> unit)
        directory
        path
        consent
        configuredPaths
        (cancellation: CancellationToken)
        =
        task {
            try
                let previous = ChatGptCredentials.tryRead path |> Result.toOption |> Option.flatten

                match! signIn onPrompt path consent cancellation with
                | Error(error: Galatea.Agent.ProviderError) -> return LoginOutcome.Failed error.message
                | Ok registration ->
                    let changed = accountChanged directory path configuredPaths previous registration

                    return
                        LoginOutcome.SignedIn(
                            changed
                            && (BackendDiscovery.running directory
                                |> Result.toOption
                                |> Option.flatten
                                |> Option.isSome)
                        )
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> return LoginOutcome.Cancelled
            | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return LoginOutcome.Failed "ChatGPT sign-in timed out. Please try again."
            | :? InvalidDataException
            | :? Text.DecoderFallbackException
            | :? NotSupportedException
            | :? IOException
            | :? UnauthorizedAccessException as error -> return LoginOutcome.Failed error.Message
        }

    let private discoverModels directory path source (cancellation: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 15.)

            try
                match source with
                | HostRegistration provider ->
                    match ProviderName.tryOption provider with
                    | Error reason -> return Error reason
                    | Ok provider ->
                        return!
                            withSetupHost directory deadline.Token id (fun connection cancellation ->
                                task {
                                    let! reply =
                                        querySettings
                                            connection
                                            (SettingsRequest.AvailableModels provider)
                                            cancellation

                                    return
                                        reply
                                        |> Result.bind (function
                                            | ServerFrame.Reply(_, HostReply.AvailableModels(available)) ->
                                                Ok available.models
                                            | _ -> Error "Expected a model list.")
                                })
                | LocalRegistration custom ->
                    let! models = ChatGptLogin.models (path custom) deadline.Token
                    return models |> Result.mapError _.message
                | LocalApiKey(dialect, endpoint, credential) ->
                    let key =
                        match credential with
                        | ApiDiscoveryCredential.Pasted secret -> Ok secret
                        | ApiDiscoveryCredential.Stored source -> ApiKeyStore.readSource source

                    match key with
                    | Error reason -> return Error reason
                    | Ok secret ->
                        let! result = ApiKeyModels.query dialect endpoint secret deadline.Token
                        return result |> Result.map (List.map _.available)
            with
            | :? OperationCanceledException when deadline.IsCancellationRequested ->
                return Error "Model discovery timed out or was cancelled."
            | :? IOException as error -> return Error error.Message
            | :? UnauthorizedAccessException as error -> return Error error.Message
        }

    let services directory : SetupWizard.Services =
        let prefs = Path.Combine(directory, "tui.json")
        let companions = Path.Combine(directory, "companions")

        let registration = registrationPath directory

        {
            settings = fun cancellation -> withSetupHost directory cancellation id getSettings
            writeKey = ApiKeyStore.write directory
            discardKey = ApiKeyStore.discard
            chatGptStatus = fun path -> ChatGptCredentials.localStatus DateTimeOffset.UtcNow (registration path)
            chatGptLogin =
                fun onPrompt path -> loginWith ChatGptLogin.loginInteractive onPrompt directory (registration path)
            models = discoverModels directory registration
            companionPacks = fun () -> CompanionCatalog.discover CancellationToken.None companions
            install = CompanionPackInstaller.installFromReleaseWithProgress companions
            save = saveOnHost directory
            saveCompanion =
                fun baseline edited ->
                    ClientPreferences.updateAsync prefs (fun disk ->
                        ClientPreferences.mergeEdit
                            { disk with companion = baseline }
                            { disk with companion = edited }
                            disk)
        }
