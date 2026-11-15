namespace Galatea.Tui

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Terminal
open TerminalClientRuntime
open TerminalClientView

module TerminalClient =
    let internal eventHandler = TerminalClientRuntime.eventHandler

    let internal runWithAvatar
        (createAvatar: Galatea.Avatar.AvatarOptions -> (unit -> unit) -> AvatarView)
        (device: ITerminalDevice)
        (attach: UiApp -> unit)
        (copyText: string -> Result<unit, string>)
        preferencesPath
        workdir
        selector
        (initialConnection: IClientConnection)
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
                    (fun value ->
                        match preferencesPath with
                        | Some path -> ClientPreferences.save path value
                        | None -> Ok()),
                    preferencesPath,
                    workdir,
                    selector,
                    initialConnection,
                    lifetime,
                    reconnect,
                    pendingChanged
                )

            run.Start()
            let avatar = run.CreateAvatar createAvatar

            use _avatarLifetime =
                { new IDisposable with
                    member _.Dispose() =
                        avatar |> Option.iter (fun value -> (value :> IDisposable).Dispose()) }

            run.EnableAvatar()
            run.LoadConfiguration()
            let receive = run.Receive()

            let ui =
                run.CreateUi(fun () -> run.PrepareFrame(fun snapshot -> PreparedFrame(run, snapshot).Render()))

            run.Attach(ui, attach)
            use _gitClock = run.CreateGitClock()
            run.CreatePulseClock()
            do! run.Run(ui, receive)
        }

    let internal runWithPreferences device attach copyText preferencesPath workdir selector connection cancellation =
        runWithAvatar AvatarView.create device attach copyText preferencesPath workdir selector connection cancellation

    /// Uses the same view and event loop with an injected terminal device.
    let runWith (device: ITerminalDevice) attach copyText workdir selector connection cancellation =
        runWithPreferences device attach copyText None workdir selector connection cancellation

    let run preferencesPath workdir selector connection cancellation =
        match TerminalDevice.console () with
        | Error problem -> Task.FromResult(Error problem)
        | Ok device ->
            task {
                do!
                    runWithPreferences
                        device
                        ignore
                        ClientPreferences.copyText
                        (Some preferencesPath)
                        workdir
                        selector
                        connection
                        cancellation

                return Ok()
            }
