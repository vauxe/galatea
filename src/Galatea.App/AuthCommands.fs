namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading
open ChatGptOAuth

module internal AuthCommands =
    let private selectedPath (explicitPath: string option) =
        match explicitPath with
        | Some path ->
            if not (Path.IsPathFullyQualified path) then
                invalidArg "auth_file" "Authentication file must be absolute."

            path
        | None ->
            let config = Path.Combine(AgentDirectory.defaultPath (), "config.json")

            if not (File.Exists config) then
                ChatGptCredentials.defaultAuthPath ()
            else
                match Config.load (AgentDirectory.defaultPath ()) with
                | Ok config when config.model.kind = ProviderKind.ChatGpt -> config.model.authFile.Value
                | Ok _ -> ChatGptCredentials.defaultAuthPath ()
                | Error detail -> invalidOp detail

    let private nextCommand action path =
        printfn "Run galatea auth %s with this absolute registration-file path: %s" action path

    let private status path cancellation =
        task {
            use! _held = ChatGptCredentials.acquire path cancellation

            match ChatGptCredentials.read path with
            | None ->
                printfn "Not signed in."
                nextCommand "login" path
            | Some registration ->
                printfn
                    "Account: %s (%s)"
                    (registration.email |> Option.defaultValue registration.subject)
                    registration.clientId

                match registration.tokens with
                | None ->
                    printfn "Signed out; the account registration is retained."
                    nextCommand "login" path
                | Some tokens ->
                    if File.Exists(path + ".refreshing") then
                        printfn "A credential refresh was interrupted. Sign in again to recover."
                        nextCommand "login" path
                    elif tokens.expiresAt <= DateTimeOffset.UtcNow then
                        if tokens.refreshToken.IsSome then
                            printfn "The access token has expired; Galatea will try to refresh it when used."
                        else
                            printfn "The sign-in has expired and cannot be renewed."
                            nextCommand "login" path

                    let enabled = List.contains permission tokens.scopes
                    printfn "Saved ChatGPT plan permission: %s" (if enabled then "enabled" else "disabled")

                    if not enabled then
                        nextCommand "consent" path

                    printfn "Manage usage: %s" usageUrl
        }

    let run action explicitPath =
        if not (List.contains action [ "login"; "consent"; "status"; "models"; "logout" ]) then
            invalidArg "action" "Unknown authentication action. Run galatea auth --help for available commands."

        let path = selectedPath explicitPath
        eprintfn "ChatGPT registration: %s" path

        if explicitPath.IsSome then
            eprintfn "Use the same absolute registration-file argument for follow-up auth commands."

        if List.contains action [ "login"; "consent"; "logout" ] then
            eprintfn "Stop running Galatea backends before changing this registration."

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
                    | "login"
                    | "consent" ->
                        let! registration = ChatGptLogin.login path (action = "consent") cancellation.Token
                        do! status path cancellation.Token

                        if
                            registration.tokens
                            |> Option.exists (fun credentials -> List.contains permission credentials.scopes)
                        then
                            printfn "Eligible AI requests use your ChatGPT plan and its limits."
                            nextCommand "models" path

                            let configPath = Path.Combine(AgentDirectory.defaultPath (), "config.json")

                            if File.Exists configPath then
                                printfn
                                    "Update the model section in %s using this example; preserve other settings:"
                                    configPath
                            else
                                printfn "Create %s with:" configPath

                            printfn
                                "%s"
                                (JsonSerializer.Serialize
                                    {| model =
                                        {| kind = "openai-chatgpt"
                                           model = "your-model-id"
                                           auth_file = path |} |})

                            printfn
                                "Replace your-model-id with an identifier from auth models, then restart the backend."

                            printfn "Use /clear for a new conversation; existing Sessions retain their saved model."
                        else
                            printfn
                                "ChatGPT plan usage is not enabled. You can request consent or configure an API-key provider."
                    | "status" -> do! status path cancellation.Token
                    | "logout" ->
                        let! confirmed = ChatGptLogin.logout path cancellation.Token
                        printfn "Signed out locally."

                        if not confirmed then
                            printfn "Remote revocation was not confirmed. Disconnect the app in ChatGPT Settings."
                    | "models" ->
                        let! models = ChatGptLogin.models path cancellation.Token

                        if List.isEmpty models then
                            eprintfn
                                "No visible models were returned for this account. Check account eligibility and plan permission with galatea auth status."
                        else
                            for slug, name in models do
                                printfn "%s\t%s" slug name
                    | _ -> invalidOp "Authentication action was not validated."
                }

            try
                work.GetAwaiter().GetResult()
                0
            with :? OperationCanceledException ->
                if userCancellation.IsCancellationRequested then
                    eprintfn "Authentication command cancelled."
                else
                    eprintfn "Authentication command timed out. Retry the command with the same registration file."

                    if action = "login" || action = "consent" then
                        eprintfn "Use the new login URL and forwarding port; the previous login attempt has ended."

                2
        finally
            Console.CancelKeyPress.RemoveHandler cancel
