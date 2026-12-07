namespace Galatea.Tui

open System
open System.Threading.Tasks
open Galatea.Terminal
open ClientRuntime

module TerminalClient =
    let internal runWithStartup setupServices setupLaunch preferencesPath workdir connect cancellation =
        match TerminalDevice.console () with
        | Error problem -> Task.FromResult(Error problem)
        | Ok device ->
            task {
                use _device = device :?> IDisposable

                match! connect () with
                | Error problem -> return Error problem
                | Ok(connection, startup, session: string option) ->
                    let selector =
                        session
                        |> Option.defaultWith (fun () -> "session-" + Guid.NewGuid().ToString("N"))

                    try
                        do!
                            ClientRun(
                                device,
                                (fun ui ->
                                    ClientClipboard.copyText
                                        (TerminalCapabilities.environment device None)
                                        ui.ClipboardWriter),
                                Some preferencesPath,
                                workdir,
                                selector,
                                connection,
                                cancellation,
                                AvatarView.create,
                                setupServices = setupServices,
                                setupLaunch = setupLaunch,
                                loadInitialSession = session.IsSome
                            )
                                .Run(ignore, startup)

                        return Ok()
                    // boundary: ClientRun releases the attached transport before reporting a terminal failure.
                    with failure ->
                        return Error failure.Message
            }
