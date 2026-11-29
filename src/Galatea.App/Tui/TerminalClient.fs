namespace Galatea.Tui

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Terminal
open TerminalClientRuntime

module TerminalClient =
    let internal eventHandler = TerminalClientRuntime.eventHandler

    let private runClient
        (createAvatar: Galatea.Avatar.AvatarOptions -> (unit -> unit) -> AvatarView)
        (device: ITerminalDevice)
        (attach: UiApp -> unit)
        (copyText: UiApp -> string -> CancellationToken -> Task<Result<ClipboardDelivery, string>>)
        runExternalEditor
        readClipboardImage
        preferencesPath
        workdir
        selector
        loadInitialSession
        (initialConnection: IClientConnection)
        startup
        (cancellation: CancellationToken)
        =
        task {
            use lifetime = CancellationTokenSource.CreateLinkedTokenSource cancellation
            use reconnect = new SemaphoreSlim(0, 1)
            use pendingChanged = new SemaphoreSlim(0, 1)

            let run =
                ClientRun(
                    device,
                    copyText,
                    preferencesPath,
                    workdir,
                    selector,
                    initialConnection,
                    lifetime,
                    reconnect,
                    pendingChanged,
                    createAvatar,
                    ?runExternalEditor = runExternalEditor,
                    ?readClipboardImage = readClipboardImage
                )

            run.Start()

            for packet in startup do
                run.LoadStartup packet

            run.LoadPreferences()

            if loadInitialSession then
                run.LoadInitialSession()

            run.LoadConfiguration()
            let receive = run.Receive()

            let ui = run.CreateUi TerminalClientView.prepare

            run.Attach(ui, attach)
            use _gitClock = run.CreateGitClock()
            run.CreatePulseClock()
            do! run.Run(ui, receive)
        }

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
            connection
            Seq.empty
            cancellation

    let internal runWithPreferences device attach copyText preferencesPath workdir selector connection cancellation =
        runWithAvatar AvatarView.create device attach copyText preferencesPath workdir selector connection cancellation

    /// Uses the same view and event loop with an injected terminal device.
    let runWith (device: ITerminalDevice) attach copyText workdir selector connection cancellation =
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
            connection
            Seq.empty
            cancellation

    let internal runWithStartup startup preferencesPath workdir (session: string option) connection cancellation =
        let selector =
            session
            |> Option.defaultWith (fun () -> "session-" + Guid.NewGuid().ToString("N"))

        match TerminalDevice.console () with
        | Error problem -> Task.FromResult(Error problem)
        | Ok device ->
            task {
                use _device = device :?> IDisposable

                do!
                    runClient
                        AvatarView.create
                        device
                        ignore
                        (fun ui ->
                            ClientClipboard.copyText (TerminalCapabilities.environment device None) ui.ClipboardWriter)
                        None
                        None
                        (Some preferencesPath)
                        workdir
                        selector
                        session.IsSome
                        connection
                        startup
                        cancellation

                return Ok()
            }


    let run preferencesPath workdir session connection cancellation =
        runWithStartup Seq.empty preferencesPath workdir session connection cancellation
