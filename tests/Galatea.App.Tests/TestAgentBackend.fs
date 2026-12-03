namespace Galatea.App.Backend

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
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
            let groupWakes () =
                service.Host.ListGroups()
                |> List.exists (fun g -> not (service.Host.GroupPendingWakes g.id).IsEmpty)

            let mutable idle = admitted.IsEmpty && not (groupWakes ())

            while not idle do
                cancellation.ThrowIfCancellationRequested()
                let! settled = service.Host.WhenStepsIdle(TimeSpan.FromSeconds 1.)
                idle <- settled && not (groupWakes ())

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

    let standalone factory directory create cancellation =
        AgentBackend.run
            directory
            factory
            None
            ignore
            create
            (fun service transport ->
                match transport with
                | :? InProcessTransport.TestTransport as direct ->
                    direct.WaitForCompletion <- waitForCompletion service
                | _ -> ())
            cancellation
