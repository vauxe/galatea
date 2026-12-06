namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Transport
open Galatea.Protocol
open ChatGptOAuth
open ResultWorkflow

module internal AuthCommands =
    type private Action =
        | Login of requestConsent: bool
        | Status
        | Models
        | Logout

    let private parseAction =
        function
        | "login" -> Ok(Login false)
        | "consent" -> Ok(Login true)
        | "status" -> Ok Status
        | "models" -> Ok Models
        | "logout" -> Ok Logout
        | _ -> Error "Unknown authentication action. Run galatea auth --help for available commands."

    let private selectedPath (explicitPath: string option) =
        match explicitPath with
        | Some path ->
            if Path.IsPathFullyQualified path then
                Ok path
            else
                Error "Authentication file must be absolute."
        | None ->
            let directory = AgentDirectory.defaultPath ()
            let config = Path.Combine(directory, "config.json")

            if not (File.Exists config) then
                Ok(ChatGptCredentials.defaultAuthPath ())
            else
                Config.load directory
                |> Result.map (fun config ->
                    config.model
                    |> Option.bind _.authFile
                    |> Option.defaultWith ChatGptCredentials.defaultAuthPath)

    let private nextCommand command (path: string) =
        Console.WriteLine("Run {0} '{1}'", command, path.Replace("'", "'\\''"))

    let private status path =
        let local = ChatGptCredentials.localStatus DateTimeOffset.UtcNow path
        let text, command, _ = ChatGptCredentials.describe local.state
        local.email |> Option.iter (fun email -> Console.WriteLine("Account: " + email))
        Console.WriteLine(text)
        command |> Option.iter (fun command -> nextCommand command path)
        Console.WriteLine($"Manage usage: {usageUrl}")

    let internal modelSections path slug (config: HostConfiguration) =
        let existing = defaultArg config.document.providers Map.empty

        let rec unused index =
            let name = if index = 1 then "chatgpt" else $"chatgpt-%d{index}"

            if existing.ContainsKey name then
                unused (index + 1)
            else
                name

        let reusable =
            config.providers
            |> Map.toSeq
            |> Seq.tryPick (fun (name, provider) ->
                match provider.auth with
                | ProviderAuth.ChatGptAuthFile file when ChatGptCredentials.canonicalPath file = Ok path -> Some name
                | _ -> None)

        let name = reusable |> Option.defaultWith (fun () -> unused 1)

        let providers =
            match reusable with
            | Some _ -> existing
            | None ->
                existing.Add(
                    name,
                    {
                        kind = ProviderKind.ChatGpt.key
                        base_url = None
                        key_env = None
                        key_file = None
                        auth_file = Some path
                    }
                )

        let model =
            config.document.model
            |> Option.filter (fun binding -> binding.provider = name && reusable.IsSome)
            |> Option.map (fun binding -> { binding with model = slug })
            |> Option.defaultValue
                {
                    provider = name
                    model = slug
                    context_window = None
                    max_tokens = None
                    reasoning_effort = None
                    reasoning_summary = None
                }

        Config.validate
            { config.document with
                providers = Some providers
                model = Some model
            }
        |> Result.map (fun _ ->
            [
                ConfigurationSection.Providers(Some providers)
                ConfigurationSection.Model(Some model)
            ])

    let private configBaseline directory =
        if
            File.Exists(Config.configurationPath directory)
            || File.Exists(Path.Combine(Config.storeDirectory directory, "galatea.sqlite"))
        then
            Config.read directory |> Result.map Some
        else
            Ok None

    let internal configureModel directory path slug (baseline: (HostConfiguration * string) option) cancellation =
        task {
            let changes config version =
                modelSections path slug config |> Result.map (fun sections -> version, sections)

            match BackendDiscovery.claimSupervisor directory with
            | Ok claim ->
                use _held = claim

                if baseline.IsNone && File.Exists(Config.configurationPath directory) then
                    return Error "Configuration changed during model selection."
                else
                    AgentDirectory.initialize directory

                    return
                        result {
                            let! config, version = Config.read directory
                            let expected = baseline |> Option.map snd |> Option.defaultValue version
                            let! expected, sections = changes config expected
                            let state = ClientSettings.State(directory, config)
                            let! _ = state.Update(expected, sections) |> Result.mapError _.text
                            return ()
                        }
            | Error detail when detail = BackendDiscovery.supervisorBusy ->
                match baseline with
                | None -> return Error "A host started during model selection. Open /config to apply your selection."
                | Some(config, version) ->
                    match changes config version with
                    | Error reason -> return Error reason
                    | Ok(expected, sections) ->
                        match! SocketClientConnection.AttachRunning(directory, cancellation) with
                        | Error detail -> return Error detail
                        | Ok connection ->
                            use _connection =
                                { new IAsyncDisposable with
                                    member _.DisposeAsync() = ValueTask(connection.Close())
                                }

                            let! outcome =
                                CliRequest.exchange
                                    connection
                                    cancellation
                                    cancellation
                                    ignore
                                    (Request.Settings(CliRequest.id (), SettingsRequest.Update(expected, sections)))

                            return outcome |> Result.map ignore
            | Error detail -> return Error detail
        }

    let internal chooseModel
        interactive
        (readLine: unit -> string option)
        write
        query
        configure
        (cancellation: CancellationToken)
        =
        task {
            if not interactive then
                return "Login saved. Model selection requires an interactive terminal."
            else
                use queryDeadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                queryDeadline.CancelAfter(TimeSpan.FromSeconds 15.)

                try
                    match! query queryDeadline.Token with
                    | Error detail -> return "Login saved. Model discovery failed: " + detail
                    | Ok [] -> return "Login saved. ChatGPT returned no visible models."
                    | Ok models ->
                        for index, (slug, name) in List.indexed models do
                            write $"%d{index + 1}. %s{name} (%s{slug})"

                        write "Choose a model number or press Enter to skip."

                        match
                            readLine ()
                            |> Option.bind (fun value ->
                                match Int32.TryParse(value, CultureInfo.InvariantCulture) with
                                | true, i -> Some i
                                | _ -> None)
                        with
                        | Some number when number > 0 && number <= models.Length ->
                            let slug, name = models[number - 1]
                            write $"Save %s{name} (%s{slug}) as the default model? [y/N]"

                            if
                                readLine ()
                                |> Option.exists (fun value -> value.Equals("y", StringComparison.OrdinalIgnoreCase))
                            then
                                use saveDeadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                                saveDeadline.CancelAfter(TimeSpan.FromSeconds 15.)

                                match! configure slug saveDeadline.Token with
                                | Ok() ->
                                    return
                                        $"Login saved. Default model set to %s{slug}. Use /clear to start a new Session with this model."
                                | Error detail -> return "Login saved. Configuration update failed: " + detail
                            else
                                return "Login saved. Model selection skipped."
                        | _ -> return "Login saved. Model selection skipped."
                with
                | :? OperationCanceledException -> return "Login saved. Model setup was interrupted or timed out."
                | :? IOException
                | :? UnauthorizedAccessException as failure ->
                    return "Login saved. Model setup failed: " + failure.Message
        }

    let private afterLogin path cancellation =
        task {
            let directory = AgentDirectory.defaultPath ()
            let interactive = not (Console.IsInputRedirected || Console.IsOutputRedirected)
            let baseline = lazy (configBaseline directory)

            let query token =
                task {
                    let _ = baseline.Value

                    let! models = ChatGptLogin.models path token
                    token.ThrowIfCancellationRequested()

                    return
                        models
                        |> Result.map (List.map (fun model -> model.slug, model.display_name))
                        |> Result.mapError (fun (error, _) -> error.message)
                }

            let configure slug token =
                match baseline.Value, ChatGptCredentials.canonicalPath path with
                | Ok baseline, Ok path -> configureModel directory path slug baseline token
                | Error detail, _
                | _, Error detail -> Task.FromResult(Error detail)

            let! detail =
                chooseModel
                    interactive
                    (Console.ReadLine >> Option.ofObj)
                    Console.WriteLine
                    query
                    configure
                    cancellation

            Console.WriteLine(detail)
            nextCommand "galatea auth models" path
            Console.WriteLine("Open /config to choose or change the default model.")
        }

    let private execute action (explicitPath: string option) path =
        Console.Error.WriteLine($"ChatGPT registration: {path}")

        if explicitPath.IsSome then
            Console.Error.WriteLine("Use the same absolute registration-file argument for follow-up auth commands.")

        use userCancellation = new CancellationTokenSource()

        use cancellation =
            CancellationTokenSource.CreateLinkedTokenSource userCancellation.Token

        cancellation.CancelAfter(TimeSpan.FromMinutes 6.0)

        let cancel =
            ConsoleCancelEventHandler(fun _ event ->
                event.Cancel <- true
                userCancellation.Cancel())

        Console.CancelKeyPress.AddHandler cancel

        try
            let work =
                task {
                    match action with
                    | Login requestConsent ->
                        let before = ChatGptCredentials.tryRead path |> Result.toOption |> Option.flatten

                        match! ChatGptLogin.login path requestConsent cancellation.Token with
                        | Error error -> return Error error
                        | Ok registration ->
                            status path

                            if
                                before
                                |> Option.exists (fun previous ->
                                    (previous.clientId, previous.subject)
                                    <> (registration.clientId, registration.subject))
                            then
                                Console.WriteLine(
                                    "If the running host had already used this registration, run /stop-host and reconnect to switch accounts."
                                )

                            if
                                registration.tokens
                                |> Option.exists (fun tokens -> List.contains permission tokens.scopes)
                            then
                                do! afterLogin path userCancellation.Token
                            else
                                Console.WriteLine("Login saved. Run galatea auth consent to enable ChatGPT plan usage.")

                            return Ok()
                    | Status ->
                        status path
                        return Ok()
                    | Logout ->
                        let! outcome = ChatGptLogin.logout path cancellation.Token

                        return
                            outcome
                            |> Result.map (fun confirmed ->
                                Console.WriteLine("Signed out locally.")

                                if not confirmed then
                                    Console.WriteLine(
                                        "Remote revocation was not confirmed. Disconnect the app in ChatGPT Settings."
                                    ))
                    | Models ->
                        let! outcome = ChatGptLogin.models path cancellation.Token

                        return
                            outcome
                            |> Result.map (fun models ->
                                if List.isEmpty models then
                                    Console.Error.WriteLine(
                                        "No visible models were returned for this account. Check account eligibility and plan permission with galatea auth status."
                                    )
                                else
                                    for model in models do
                                        Console.WriteLine($"{model.slug}\t{model.display_name}"))
                }

            try
                work.GetAwaiter().GetResult()
                |> Result.mapError (fun (error, _) -> error.message)
            with :? OperationCanceledException ->
                if userCancellation.IsCancellationRequested then
                    Error "Authentication command cancelled."
                else
                    if
                        (match action with
                         | Login _ -> true
                         | _ -> false)
                    then
                        Console.Error.WriteLine(
                            "Use the new login URL and forwarding port; the previous login attempt has ended."
                        )

                    Error "Authentication command timed out. Retry the command with the same registration file."
        finally
            Console.CancelKeyPress.RemoveHandler cancel

    let run action explicitPath =
        result {
            let! action = parseAction action
            let! path = selectedPath explicitPath
            return! execute action explicitPath path
        }
