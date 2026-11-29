namespace Galatea.App.Backend

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Agent
open Galatea.App
open Galatea.App.Common
open Galatea.App.Transport

module internal Completion =
    /// Accepted work is incomplete while a Session of an accepted root waits for the user.
    let check (roots: Set<SessionId>) (sessions: (Session * SessionState) list) =
        let waiting =
            sessions
            |> List.exists (fun (session, state) ->
                roots.Contains session.root
                && match state with
                   | SessionState.WaitingForUser _ -> true
                   | _ -> false)

        ResultWorkflow.check
            (not waiting)
            "Accepted work is incomplete: a permission prompt is still waiting for an answer."

module internal TestAgentBackend =
    /// Waits until the host is idle, then reports accepted work that still needs the user.
    let waitForCompletion (service: AgentService) (admitted: string list) (cancellation: CancellationToken) =
        task {
            let mutable idle = admitted.IsEmpty && not service.ChannelWorkReady

            while not idle do
                cancellation.ThrowIfCancellationRequested()
                let! settled = service.Host.WhenStepsIdle(TimeSpan.FromSeconds 1.)
                idle <- settled && not service.ChannelWorkReady

                if settled && not idle then
                    do! Task.Delay(10, cancellation)

            let roots =
                admitted
                |> List.choose (service.Resolve >> Result.toOption)
                |> List.map _.root
                |> Set.ofList

            return
                service.Store.OpenRootSessions()
                |> List.filter (fun session -> roots.Contains session.id)
                |> List.collect (fun session -> session :: service.Store.Descendants session.id)
                |> List.map (fun session -> session, service.State session.id)
                |> Completion.check roots
        }

    let standalone (factory: ServiceFactory) directory create (cancellation: CancellationToken) =
        task {
            try
                match BackendDiscovery.claimSupervisor directory with
                | Error detail -> return Error detail
                | Ok claim ->
                    use _claim = claim
                    AgentDirectory.initialize directory

                    match Config.load directory with
                    | Error detail -> return Error detail
                    | Ok config ->
                        let configuration = ClientSettings.State(directory, config)

                        match! factory directory configuration cancellation with
                        | Error detail -> return Error detail
                        | Ok services ->
                            use _services =
                                { new System.IAsyncDisposable with
                                    member _.DisposeAsync() = ValueTask(services.close ()) }

                            use store = Store.Open(Config.storeDirectory directory)
                            use transport: ClientTransport = create config
                            use shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

                            let routingFailure = TaskCompletionSource<exn>()

                            use service =
                                new AgentService(
                                    directory,
                                    configuration,
                                    store,
                                    transport,
                                    services,
                                    (fun failure ->
                                        routingFailure.TrySetResult failure |> ignore
                                        shutdown.Cancel())
                                )

                            let handlers =
                                { request = ClientHandlers.respond (AgentRequests.handle service)
                                  failed = fun _ -> shutdown.Cancel()
                                  stop = shutdown.Cancel
                                  snapshots = AgentRequests.snapshots service transport.Mode }

                            match transport with
                            | :? InProcessTransport.TestTransport as direct ->
                                direct.WaitForCompletion <- waitForCompletion service
                            | _ -> ()

                            let! outcome =
                                task {
                                    try
                                        return! transport.Run(handlers, shutdown.Token)
                                    with :? OperationCanceledException when shutdown.IsCancellationRequested ->
                                        return Ok()
                                }

                            do! transport.Complete()

                            if routingFailure.Task.IsCompletedSuccessfully then
                                return Error routingFailure.Task.Result.Message
                            else
                                return outcome
            with
            // A stop signal during startup (for example while MCP servers start) is an ordinary shutdown.
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> return Ok()
            // boundary: Entry point of the backend; every fault becomes the text that Program reports.
            | failure -> return Error failure.Message
        }
