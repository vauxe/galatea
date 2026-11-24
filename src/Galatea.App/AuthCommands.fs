namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading
open Galatea.App.Common
open Galatea.App.Providers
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

    let private execute action (explicitPath: string option) path =
        eprintfn "ChatGPT registration: %s" path

        if explicitPath.IsSome then
            eprintfn "Use the same absolute registration-file argument for follow-up auth commands."

        if
            (match action with
             | Login _
             | Logout -> true
             | _ -> false)
        then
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
                    | Login requestConsent ->
                        let! registration = ChatGptLogin.login path requestConsent cancellation.Token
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
                                    "Update providers and model in %s using this example. Preserve other settings."
                                    configPath
                            else
                                printfn "Create %s with:" configPath

                            printfn
                                "%s"
                                (JsonSerializer.Serialize
                                    {| providers =
                                        Map.ofList
                                            [ "chatgpt",
                                              {| kind = ProviderKind.ChatGpt.key
                                                 auth_file = path |} ]
                                       model =
                                        {| provider = "chatgpt"
                                           model = "your-model-id" |} |})

                            printfn
                                "Replace your-model-id with an identifier from auth models, then restart the backend."

                            printfn "Use /clear for a new conversation; existing Sessions retain their saved model."
                        else
                            printfn
                                "ChatGPT plan usage is not enabled. You can request consent or configure an API-key provider."
                    | Status -> do! status path cancellation.Token
                    | Logout ->
                        let! confirmed = ChatGptLogin.logout path cancellation.Token
                        printfn "Signed out locally."

                        if not confirmed then
                            printfn "Remote revocation was not confirmed. Disconnect the app in ChatGPT Settings."
                    | Models ->
                        let! models = ChatGptLogin.models path cancellation.Token

                        if List.isEmpty models then
                            eprintfn
                                "No visible models were returned for this account. Check account eligibility and plan permission with galatea auth status."
                        else
                            for slug, name in models do
                                printfn "%s\t%s" slug name
                }

            try
                work.GetAwaiter().GetResult()
                Ok()
            with :? OperationCanceledException ->
                if userCancellation.IsCancellationRequested then
                    Error "Authentication command cancelled."
                else
                    if
                        (match action with
                         | Login _ -> true
                         | _ -> false)
                    then
                        eprintfn "Use the new login URL and forwarding port; the previous login attempt has ended."

                    Error "Authentication command timed out. Retry the command with the same registration file."
        finally
            Console.CancelKeyPress.RemoveHandler cancel

    let run action explicitPath =
        result {
            let! action = parseAction action
            let! path = selectedPath explicitPath
            return! execute action explicitPath path
        }
