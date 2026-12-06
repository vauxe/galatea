namespace Galatea.Tui

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Terminal
open ClientRuntime

module TerminalClient =
    let private runClient
        (createAvatar: Galatea.Avatar.AvatarOptions -> (unit -> unit) -> AvatarView)
        (device: ITerminalDevice)
        (attach, frameCommitted)
        (copyText: UiApp -> string -> CancellationToken -> Task<Result<ClipboardDelivery, string>>)
        runExternalEditor
        readClipboardImage
        preferencesPath
        workdir
        selector
        loadInitialSession
        setupServices
        autoSetup
        (initialConnection: IClientConnection)
        startup
        (cancellation: CancellationToken)
        =
        ClientRun(
            device,
            copyText,
            preferencesPath,
            workdir,
            selector,
            initialConnection,
            cancellation,
            createAvatar,
            ?runExternalEditor = runExternalEditor,
            ?readClipboardImage = readClipboardImage,
            ?setupServices = setupServices,
            autoSetup = autoSetup,
            loadInitialSession = loadInitialSession,
            frameCommitted = frameCommitted
        )
            .Run(attach, startup)

    let internal runWithAvatar
        createAvatar
        device
        attach
        copyText
        preferencesPath
        workdir
        selector
        connection
        cancellation
        =
        let copy _ text _ =
            Task.FromResult(copyText text |> Result.map (fun () -> ClipboardDelivery.Native))

        runClient
            createAvatar
            device
            attach
            copy
            None
            None
            preferencesPath
            workdir
            selector
            false
            None
            false
            connection
            Seq.empty
            cancellation

    let internal runWithPreferences device attach copyText preferencesPath workdir selector connection cancellation =
        runWithAvatar AvatarView.create device attach copyText preferencesPath workdir selector connection cancellation

    /// Uses the same view and event loop with an injected terminal device.
    let internal runWith (device: ITerminalDevice) attach copyText workdir selector connection cancellation =
        runWithPreferences device attach copyText None workdir selector connection cancellation

    let internal runWithEffects
        runExternalEditor
        readClipboardImage
        device
        attach
        copyText
        workdir
        selector
        connection
        cancellation
        =
        let copy _ text _ =
            Task.FromResult(copyText text |> Result.map (fun () -> ClipboardDelivery.Native))

        runClient
            AvatarView.create
            device
            attach
            copy
            runExternalEditor
            readClipboardImage
            None
            workdir
            selector
            false
            None
            false
            connection
            Seq.empty
            cancellation

    let internal runWithStartup setupServices autoSetup preferencesPath workdir connect cancellation =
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
                            runClient
                                AvatarView.create
                                device
                                (ignore, ignore)
                                (fun ui ->
                                    ClientClipboard.copyText
                                        (TerminalCapabilities.environment device None)
                                        ui.ClipboardWriter)
                                None
                                None
                                (Some preferencesPath)
                                workdir
                                selector
                                session.IsSome
                                (Some setupServices)
                                autoSetup
                                connection
                                startup
                                cancellation

                        return Ok()
                    // boundary: ClientRun releases the attached transport before reporting a terminal failure.
                    with failure ->
                        return Error failure.Message
            }
