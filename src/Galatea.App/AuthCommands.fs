namespace Galatea.App

open System
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Galatea.App.Common
open Galatea.App.Providers
open ChatGptOAuth

module internal ShutdownSignals =
    let register (shutdown: CancellationTokenSource) signals =
        let gate = Lock()
        let mutable disposed = false

        let requestShutdown () =
            Galatea.Sync.withLock gate (fun () ->
                if not disposed then
                    shutdown.Cancel())

        let cancel =
            ConsoleCancelEventHandler(fun _ event ->
                event.Cancel <- true
                requestShutdown ())

        let rec registerAll registrations =
            function
            | [] -> registrations
            | signal :: rest ->
                let registration =
                    PosixSignalRegistration.Create(
                        signal,
                        fun context ->
                            context.Cancel <- true
                            requestShutdown ()
                    )

                try
                    registerAll (registration :: registrations) rest
                with _ ->
                    registration.Dispose()
                    reraise ()

        let registrations = registerAll [] signals
        let disposeSignals () = registrations |> List.iter _.Dispose()

        try
            Console.CancelKeyPress.AddHandler cancel
        with _ ->
            disposeSignals ()
            reraise ()

        { new IDisposable with
            member _.Dispose() =
                Galatea.Sync.withLock gate (fun () -> disposed <- true)
                Console.CancelKeyPress.RemoveHandler cancel
                disposeSignals ()
        }

module internal AuthCommands =
    let private selectedPath (explicitPath: string option) =
        match explicitPath with
        | Some path -> Ok path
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

        use _handlers = ShutdownSignals.register userCancellation []

        let work =
            task {
                match action with
                | AuthAction.Login requestConsent ->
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
                            Console.WriteLine("Signed in. Choose a model with /model in galatea, or run galatea setup.")

                            nextCommand "galatea auth models" path
                        else
                            Console.WriteLine("Login saved. Run galatea auth consent to enable ChatGPT plan usage.")

                        return Ok()
                | AuthAction.Status ->
                    status path
                    return Ok()
                | AuthAction.Logout ->
                    let! outcome = ChatGptLogin.logout path cancellation.Token

                    return
                        outcome
                        |> Result.map (fun confirmed ->
                            Console.WriteLine("Signed out locally.")

                            if not confirmed then
                                Console.WriteLine(
                                    "Remote revocation was not confirmed. Disconnect the app in ChatGPT Settings."
                                ))
                | AuthAction.Models ->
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
                     | AuthAction.Login _ -> true
                     | _ -> false)
                then
                    Console.Error.WriteLine(
                        "Use the new login URL and forwarding port; the previous login attempt has ended."
                    )

                Error "Authentication command timed out. Retry the command with the same registration file."

    let run action explicitPath =
        selectedPath explicitPath |> Result.bind (execute action explicitPath)
