namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Tools
open Galatea.App.Transport
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tui.SetupWizard

module internal SetupCommand =
    let private io refuse action =
        try
            action ()
        with
        | :? InvalidDataException
        | :? IOException
        | :? UnauthorizedAccessException as failure -> Error(refuse failure.Message)

    let private querySettings (connection: IClientConnection) request cancellation =
        CliRequest.send connection cancellation (Request.Settings(CliRequest.id (), request))

    let private settingsReply =
        Result.bind (function
            | ServerFrame.Reply(HostReply.Settings(_, settings)) -> Ok settings
            | _ -> Error "Expected a settings reply.")

    let private getSettings connection cancellation =
        task {
            let! reply = querySettings connection (SettingsRequest.Get None) cancellation
            return settingsReply reply
        }

    let private offlineSettings directory =
        io id (fun () ->
            if
                Galatea.HostPaths.hasDatabase (Config.storeDirectory directory)
                || File.Exists(Config.configurationPath directory)
            then
                Config.load directory
                |> Result.bind (fun config -> ClientSettings.State(directory, config).Get(None, []))
            else
                ClientSettings.initial directory)

    let private withRunning directory (cancellation: CancellationToken) work =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 20.)

            match! SocketClientConnection.AttachRunning(directory, deadline.Token) with
            | Error reason -> return Error reason
            | Ok connection ->
                use _owned =
                    { new IAsyncDisposable with
                        member _.DisposeAsync() = ValueTask(connection.Close())
                    }

                return! work connection deadline.Token
        }

    let private classifySave refresh =
        function
        | Error SettingsWriteError.Conflict -> Error(SaveFailure.Conflict(refresh ()))
        | Error(SettingsWriteError.Refused reason) -> Error(SaveFailure.Refused reason)
        | Ok settings -> Ok settings

    let private saveOnHost directory version sections cancellation =
        task {
            let! result =
                withRunning directory cancellation (fun connection cancellation ->
                    task {
                        let request =
                            Request.Settings(CliRequest.id (), SettingsRequest.Update(version, sections))

                        match! CliRequest.exchangeTracked connection cancellation cancellation ignore request with
                        | Ok(ServerFrame.Reply(HostReply.Settings(_, settings))) -> return Ok(Ok settings)
                        | Ok _ -> return Ok(Error(SaveFailure.Uncertain "Expected a settings reply."))
                        | Error(CliRequest.ExchangeError.HostProblem problem) when problem.code = ProblemCode.Conflict ->
                            let! refreshed = getSettings connection cancellation
                            return Ok(Error(SaveFailure.Conflict refreshed))
                        | Error(CliRequest.ExchangeError.HostProblem {
                                                                         code = ProblemCode.Refused | ProblemCode.InvalidRequest | ProblemCode.TooLarge
                                                                         text = reason
                                                                     })
                        | Error(CliRequest.ExchangeError.NotSent reason) ->
                            return Ok(Error(SaveFailure.Refused reason))
                        | Error failure -> return Ok(Error(SaveFailure.Uncertain failure.text))
                    })

            return result |> Result.mapError SaveFailure.Refused |> Result.bind id
        }

    let saveOfflineOrHost directory version sections (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            match BackendDiscovery.claimSupervisor directory with
            | Error reason when reason = BackendDiscovery.supervisorBusy ->
                return! saveOnHost directory version sections cancellation
            | Error reason -> return Error(SaveFailure.Refused reason)
            | Ok claim ->
                use _claim = claim

                let outcome =
                    io SettingsWriteError.Refused (fun () ->
                        AgentDirectory.initialize directory

                        Config.load directory
                        |> Result.mapError SettingsWriteError.Refused
                        |> Result.bind (fun config ->
                            ClientSettings.State(directory, config).Update(version, sections, [])))

                return classifySave (fun () -> offlineSettings directory) outcome
        }

    let private read directory attached cancellation =
        if attached then
            withRunning directory cancellation getSettings
        else
            Task.FromResult(offlineSettings directory)

    let private chatGptStatus path =
        let status = ChatGptCredentials.localStatus DateTimeOffset.UtcNow path

        let state, description =
            match status.state with
            | ChatGptCredentials.LocalState.Unregistered -> Unregistered, "Signed out"
            | ChatGptCredentials.LocalState.SignedOut -> SignedOut, "Signed out"
            | ChatGptCredentials.LocalState.ConsentRequired -> ConsentRequired, "Plan access needed"
            | ChatGptCredentials.LocalState.Refreshable -> Refreshable, "Signed in"
            | ChatGptCredentials.LocalState.Expired -> Expired, "Sign-in expired"
            | ChatGptCredentials.LocalState.RefreshPending -> RefreshPending, "Account refresh pending"
            | ChatGptCredentials.LocalState.Invalid -> Invalid, "Couldn’t read saved sign-in"
            | ChatGptCredentials.LocalState.Ready -> Ready, "Signed in"

        {
            state = state
            description = description
            email = status.email
        }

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
        (onPrompt: ChatGptLogin.LoginPrompt -> unit)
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
                | Error((error: Galatea.Agent.ProviderError), _) -> return LoginOutcome.Failed error.message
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

            let queryApi query kind endpoint credential =
                let key =
                    match credential with
                    | ApiDiscoveryCredential.Pasted secret -> Ok secret
                    | ApiDiscoveryCredential.KeyFile path -> ApiKeyStore.read path
                    | ApiDiscoveryCredential.Environment name -> ApiKeyStore.environmentKey name

                match key with
                | Error reason -> Task.FromResult(Error reason)
                | Ok secret -> query (ProviderKinds.apiBase kind endpoint) secret deadline.Token

            try
                match source with
                | HostRegistration provider ->
                    match ProviderName.tryOption provider with
                    | Error reason -> return Error reason
                    | Ok provider ->
                        return!
                            withRunning directory deadline.Token (fun connection cancellation ->
                                task {
                                    let! reply =
                                        querySettings
                                            connection
                                            (SettingsRequest.AvailableModels provider)
                                            cancellation

                                    return
                                        reply
                                        |> Result.bind (function
                                            | ServerFrame.Reply(HostReply.AvailableModels(_, available)) ->
                                                Ok available.models
                                            | _ -> Error "Expected a model list.")
                                })
                | LocalRegistration custom ->
                    let! models = ChatGptLogin.models (path custom) deadline.Token
                    return models |> Result.mapError (fun (error, _) -> error.message)
                | AnthropicApi(endpoint, credential) ->
                    return! queryApi AnthropicModels.queryModels ProviderKind.Anthropic endpoint credential
                | OpenAiApi(kind, endpoint, credential) ->
                    return! queryApi OpenAiModels.queryModels kind endpoint credential
            with
            | :? OperationCanceledException when deadline.IsCancellationRequested ->
                return Error "Model discovery timed out or was cancelled."
            | :? IOException as error -> return Error error.Message
            | :? UnauthorizedAccessException as error -> return Error error.Message
        }

    let services directory attached : SetupWizard.Services =
        let prefs = Path.Combine(directory, "tui.json")
        let companions = Path.Combine(directory, "companions")

        let registration = registrationPath directory

        {
            settings = read directory attached
            writeKey = ApiKeyStore.write directory
            discardKey = ApiKeyStore.discard
            chatGptStatus = registration >> chatGptStatus
            chatGptLogin =
                fun onPrompt path ->
                    let show (prompt: ChatGptLogin.LoginPrompt) =
                        onPrompt
                            {
                                url = prompt.url
                                sshCommand = prompt.sshCommand
                                browserOpened = prompt.browserOpened
                            }

                    loginWith ChatGptLogin.loginInteractive show directory (registration path)
            models = discoverModels directory registration
            companionPacks = fun () -> CompanionCatalog.discover CancellationToken.None companions
            install = CompanionPackInstaller.installFromReleaseWithProgress companions
            save =
                if attached then
                    saveOnHost directory
                else
                    saveOfflineOrHost directory
            saveCompanion =
                fun baseline edited ->
                    ClientPreferences.updateAsync prefs (fun disk ->
                        ClientPreferences.mergeEdit
                            { disk with companion = baseline }
                            { disk with companion = edited }
                            disk)
            sandboxHint =
                fun () ->
                    if attached then
                        None
                    else
                        Sandbox.require directory
                        |> Result.toOption
                        |> Option.isNone
                        |> function
                            | true when OperatingSystem.IsLinux() ->
                                Some "Install bubblewrap (bwrap) before opening the workspace."
                            | true when OperatingSystem.IsMacOS() -> Some "The workspace needs /usr/bin/sandbox-exec."
                            | _ -> None
        }

    let standaloneServices directory =
        BackendDiscovery.running directory
        |> Result.map (fun running ->
            { services directory running.IsSome with
                save = saveOfflineOrHost directory
            })

    let run cancellation =
        if Console.IsInputRedirected || Console.IsOutputRedirected then
            Task.FromResult(Error "galatea setup requires interactive stdin and stdout.")
        else
            match TerminalDevice.console () with
            | Error reason -> Task.FromResult(Error reason)
            | Ok device ->
                task {
                    use _device = device :?> IDisposable
                    let directory = AgentDirectory.defaultPath ()
                    let preferences = ClientPreferences.load (Path.Combine(directory, "tui.json"))

                    match standaloneServices directory with
                    | Error reason -> return Error reason
                    | Ok setup ->
                        let! result =
                            SetupWizardRunner.run
                                device
                                setup
                                (Some(Path.Combine(directory, "tui.json")))
                                (Result.defaultValue ClientPreferences.defaults preferences)
                                cancellation

                        return
                            result
                            |> Result.map (Option.iter Console.WriteLine)
                            |> Result.mapError _.Message
                }
