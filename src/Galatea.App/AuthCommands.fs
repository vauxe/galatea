namespace Galatea.App

open System
open System.IO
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
                match Config.parse (File.ReadAllText config) with
                | Ok config when config.model.kind = ProviderKind.ChatGpt -> config.model.authFile.Value
                | Ok _ -> ChatGptCredentials.defaultAuthPath ()
                | Error detail -> invalidOp (sprintf "Cannot select authentication file: %A" detail)

    let private status path =
        printfn "ChatGPT registration: %s" path

        match ChatGptCredentials.read path with
        | None -> printfn "Not signed in. Run galatea auth login."
        | Some registration ->
            printfn
                "Account: %s (%s)"
                (registration.email |> Option.defaultValue registration.subject)
                registration.clientId

            let enabled =
                registration.tokens
                |> Option.exists (fun credentials -> List.contains permission credentials.scopes)

            printfn "ChatGPT plan usage: %s" (if enabled then "enabled" else "disabled")
            printfn "Manage usage: %s" usageUrl

    let run action explicitPath =
        let path = selectedPath explicitPath
        use cancellation = new CancellationTokenSource(TimeSpan.FromMinutes 6.0)

        let cancel =
            ConsoleCancelEventHandler(fun _ event ->
                event.Cancel <- true
                cancellation.Cancel())

        Console.CancelKeyPress.AddHandler cancel

        try
            let work =
                task {
                    match action with
                    | "login"
                    | "consent" ->
                        let! registration = ChatGptLogin.login path (action = "consent") cancellation.Token
                        status path

                        if
                            registration.tokens
                            |> Option.exists (fun credentials -> List.contains permission credentials.scopes)
                        then
                            printfn
                                "Eligible AI requests use your ChatGPT plan. Configure model.kind as openai-chatgpt and select a model from galatea auth models."
                        else
                            printfn
                                "To enable ChatGPT plan usage, run galatea auth consent. You can also configure an API-key provider."
                    | "status" -> status path
                    | "logout" ->
                        let! confirmed = ChatGptLogin.logout path cancellation.Token
                        printfn "Signed out locally."

                        if not confirmed then
                            printfn "Remote revocation was not confirmed. Disconnect the app in ChatGPT Settings."
                    | "models" ->
                        let! models = ChatGptLogin.models path cancellation.Token

                        for slug, name in models do
                            printfn "%s\t%s" slug name
                    | _ ->
                        invalidArg "action" "Use galatea auth login|consent|status|models|logout [absolute-auth-file]."
                }

            work.GetAwaiter().GetResult()
            0
        finally
            Console.CancelKeyPress.RemoveHandler cancel
