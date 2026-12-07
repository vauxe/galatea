namespace Galatea.App

open System
open System.IO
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

    let private nextCommand command (path: string) =
        Console.WriteLine("Run {0} '{1}'", command, path.Replace("'", "'\\''"))

    let private status path =
        let local = ChatGptCredentials.localStatus DateTimeOffset.UtcNow path
        let text, command, _ = ChatGptCredentials.describe local.state
        local.email |> Option.iter (fun email -> Console.WriteLine("Account: " + email))
        Console.WriteLine(text)
        command |> Option.iter (fun command -> nextCommand command path)
        Console.WriteLine($"Manage usage: {usageUrl}")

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
                                Console.WriteLine(
                                    "Signed in. Choose a model with /model in galatea, or run galatea setup."
                                )

                                nextCommand "galatea auth models" path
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
                work.GetAwaiter().GetResult() |> Result.mapError _.message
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
