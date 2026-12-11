namespace Galatea.App

open System
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Protocol

/// Scripted client transport for interaction tests. Each connection owns its queues.
type ClientConnectionFixture
    (?reconnect: CancellationToken -> Task<Result<IClientConnection, string>>, ?exposeSubscriptions: bool) =
    let requests = Channel.CreateUnbounded<Request>()
    let notifications = Channel.CreateUnbounded<ServerFrame>()

    let details =
        System.Collections.Concurrent.ConcurrentDictionary<string, SessionDetail>()

    let history = System.Collections.Concurrent.ConcurrentDictionary<string, string>()

    let disconnect () =
        requests.Writer.TryComplete() |> ignore
        notifications.Writer.TryComplete() |> ignore

    member _.HistorySession id = history[id]

    member _.PendingRequests = requests.Reader.Count

    member _.ReadRequest(cancellation: CancellationToken) =
        requests.Reader.ReadAsync(cancellation).AsTask()

    member _.DetailReply(id, target) =
        match details.TryGetValue target with
        | true, detail -> ServerFrame.Reply(id, HostReply.SessionDetail(detail))
        | _ ->
            ServerFrame.Problem
                {
                    owner = ProblemOwner.Request id
                    code = ProblemCode.NotFound
                    text = "Session not found."
                }

    member _.Notify(notification, cancellation: CancellationToken) =
        match notification with
        | ServerFrame.Event(HostEvent.Session detail) -> details[detail.session] <- detail
        | _ -> ()

        notifications.Writer.WriteAsync(notification, cancellation).AsTask()

    member this.NotifyQuery(kind, id, json: string, cancellation, ?historySession) =
        task {
            use document = JsonDocument.Parse json
            let data = document.RootElement

            let reply =
                match kind with
                | "settings" when not (fst (data.TryGetProperty "entries")) ->
                    ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.snapshot data))
                | "history" ->
                    let session =
                        historySession |> Option.defaultWith (fun () -> this.HistorySession id)

                    HistoryResponseFixtures.notification session (id, data)
                | _ -> QueryResponseFixtures.notification (kind, id, data)

            return! this.Notify(reply, cancellation)
        }

    member _.Disconnect() = disconnect ()
    member this.Connection = this :> IClientConnection

    interface IClientConnection with
        member _.Read cancellation =
            task {
                let! available = notifications.Reader.WaitToReadAsync cancellation

                if available then
                    let! notification = notifications.Reader.ReadAsync cancellation
                    return Some(Ok notification)
                else
                    return None
            }

        member _.Send(request, cancellation) =
            task {
                try
                    match request with
                    | Request.SessionSubscription(id, session) when not (defaultArg exposeSubscriptions false) ->
                        do!
                            notifications.Writer.WriteAsync(
                                ServerFrame.Reply(id, HostReply.Subscribed(session)),
                                cancellation
                            )
                    | Request.ReadHistory(id, read) ->
                        history[id] <- read.session
                        do! requests.Writer.WriteAsync(request, cancellation)
                    | _ -> do! requests.Writer.WriteAsync(request, cancellation)

                    return Ok()
                with :? ChannelClosedException ->
                    return
                        Error
                            {
                                owner = ProblemOwner.Request(Request.id request)
                                code = ProblemCode.Refused
                                text = "Connection closed."
                            }
            }

        member _.Reconnect cancellation =
            match reconnect with
            | Some connect -> connect cancellation
            | None -> Task.FromResult(Error "No reconnect was scripted.")

        member _.Close() =
            disconnect ()
            Task.CompletedTask

    interface IDisposable with
        member _.Dispose() = disconnect ()

/// Runs the production client loop against an injected terminal device and synchronous clipboard.
module internal TestTerminalClient =
    open Galatea.Terminal
    open Galatea.Tui

    let private run
        createAvatar
        runExternalEditor
        readClipboardImage
        (device: ITerminalDevice)
        (attach, frameCommitted)
        copyText
        preferencesPath
        workdir
        selector
        connection
        cancellation
        =
        let copy _ text _ =
            Task.FromResult(copyText text |> Result.map (fun () -> ClipboardDelivery.Native))

        ClientRuntime
            .ClientRun(
                device,
                copy,
                preferencesPath,
                workdir,
                selector,
                connection,
                cancellation,
                createAvatar,
                ?runExternalEditor = runExternalEditor,
                ?readClipboardImage = readClipboardImage,
                setupLaunch = SetupLaunch.Manual,
                loadInitialSession = false,
                frameCommitted = frameCommitted
            )
            .Run(attach, Seq.empty)

    let runWithAvatar createAvatar device attach copyText preferencesPath workdir selector connection cancellation =
        run createAvatar None None device attach copyText preferencesPath workdir selector connection cancellation

    let runWithPreferences device attach copyText preferencesPath workdir selector connection cancellation =
        runWithAvatar AvatarView.create device attach copyText preferencesPath workdir selector connection cancellation

    let runWith device attach copyText workdir selector connection cancellation =
        runWithPreferences device attach copyText None workdir selector connection cancellation

    let runIn (presentation: TerminalTestFixture.TestPresentation) workdir selector connection cancellation =
        runWith presentation.Device presentation.Attachments (fun _ -> Ok()) workdir selector connection cancellation

    let runWithEffects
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
        run
            AvatarView.create
            runExternalEditor
            readClipboardImage
            device
            attach
            copyText
            None
            workdir
            selector
            connection
            cancellation
