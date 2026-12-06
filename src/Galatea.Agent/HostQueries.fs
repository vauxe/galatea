namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type internal HostQueriesPorts =
    {
        config: HostConfig
        store: Store
        runtime: HostRuntime
        shutdown: CancellationTokenSource
        catalog: ToolCatalog
        requireOpen: SessionId -> Result<Session, string>
        wake: SessionId -> unit
        isStepping: SessionId -> bool
        isOpen: SessionId -> bool
        track: SessionId -> Task -> unit
        publishStepRelease: SessionId -> (unit -> unit) -> unit
        budgetSpent: Session -> bool
        captureRequest: Session -> Map<string, ToolAdapter> -> ContextView * bool * (Message list -> ModelRequest)
        finishStep: SessionId -> OperationCancellation -> bool -> unit
        freezeInstructions: Session -> ModelRequest -> unit
        compact:
            Session
                -> string option
                -> ModelRequest option
                -> Message list
                -> Microcompaction option
                -> CancellationToken
                -> Task<bool>
        append: SessionId -> MessageBody -> StoredMessage option
    }

type internal HostQueries(ports: HostQueriesPorts) =
    let config = ports.config
    let store = ports.store
    let runtime = ports.runtime
    let shutdown = ports.shutdown
    let catalog = ports.catalog
    let requireOpen = ports.requireOpen
    let wake = ports.wake
    let isStepping = ports.isStepping
    let isOpen = ports.isOpen
    let track = ports.track
    let publishStepRelease = ports.publishStepRelease
    let budgetSpent = ports.budgetSpent
    let captureRequest = ports.captureRequest
    let finishStep = ports.finishStep
    let freezeInstructions = ports.freezeInstructions
    let compact = ports.compact
    let append = ports.append

    member _.SideQuestion(id: SessionId, question: string, cancellation: CancellationToken) =
        let run (current: Session) view assemble path (token: OperationCancellation) =
            token.Run(
                (fun () ->
                    task {
                        try
                            try
                                token.Token.ThrowIfCancellationRequested()

                                let charge invoke =
                                    runtime.ChargeTurn(store, id, token.Token, invoke)

                                return!
                                    HostModel.sideQuestion
                                        charge
                                        config
                                        current
                                        question
                                        view
                                        (assemble path)
                                        token.Token
                            with :? OperationCanceledException when token.IsCancellationRequested ->
                                return Error "The side question was cancelled or timed out."
                        finally
                            publishStepRelease id (fun () ->
                                let again = runtime.Transition(HostState.loopEnded id)

                                if again && not shutdown.IsCancellationRequested && isOpen id then
                                    wake id)
                    }),
                preserveCancelledResult = Result.isError
            )

        runtime.Admit(
            Task.FromResult(Error "The host is stopping."),
            fun () ->
                let admitted =
                    requireOpen id
                    |> Result.bind (fun current ->
                        if shutdown.IsCancellationRequested then
                            Error "The host is stopping."
                        elif (store.GroupOf id).IsSome then
                            Error "This Session belongs to a Group; post in the Group instead."
                        elif budgetSpent current then
                            Error "The Session budget is spent."
                        elif
                            isStepping id
                            || runtime.HasSuspendedTurn id
                            || runtime.HasStepPublication id
                            || runtime.HasClientTurn id
                            || store.HasQueued id
                            || not (store.UnfinishedTasks id).IsEmpty
                        then
                            Error "Side questions require an idle Session."
                        else
                            let path = store.Path id

                            let pendingInput =
                                match List.tryLast path with
                                | Some { body = MessageBody.Input _ } -> true
                                | _ -> false

                            if pendingInput || not (Loop.completeToolHistory path) then
                                Error "The Session has unfinished main work."
                            else
                                let view, _, assemble = captureRequest current (catalog.Adapters current)

                                let source =
                                    CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellation)

                                source.CancelAfter(TimeSpan.FromSeconds 60.)
                                let token = OperationCancellation source
                                runtime.Transition(HostState.tryBegin id) |> ignore
                                runtime.AddStepToken(id, token)

                                let worker =
                                    Task.Run<Result<string, string>>(fun () ->
                                        run current view.ReportedInputAnchor assemble path token)

                                track id worker
                                Ok worker)

                match admitted with
                | Ok worker -> worker
                | Error reason -> Task.FromResult(Error reason)
        )

    /// Summarizes the active path now, as the loop does near the context limit. It occupies the Session
    /// like a step, so Interrupt stops it and input waits for it; a busy Session is refused.
    member _.Compact(id: SessionId, ?focus: string) =
        runtime.Admit(fun () ->
            match requireOpen id with
            | Error message -> Error message
            | Ok current when budgetSpent current -> Error "The Session budget is spent."
            | Ok _ when
                runtime.HasSuspendedTurn id
                || runtime.HasStepPublication id
                || not (runtime.Transition(HostState.tryBegin id))
                ->
                Error "The Session is busy; interrupt it or wait before compacting."
            | Ok current ->
                let token =
                    OperationCancellation(CancellationTokenSource.CreateLinkedTokenSource shutdown.Token)

                runtime.SetStepToken id token

                let run () =
                    token.Run(fun () ->
                        task {
                            try
                                try
                                    token.Token.ThrowIfCancellationRequested()

                                    match store.Path id with
                                    | [] -> ()
                                    | path ->
                                        let view, _, assemble =
                                            runtime.Run(fun () -> captureRequest current (catalog.Adapters current))

                                        let request = assemble path

                                        let prompt =
                                            HostModel.compactionPrompt
                                                config
                                                current
                                                (HostModel.withFocus focus Loop.compactionInstructions)

                                        let candidate =
                                            { request with
                                                messages = request.messages @ [ prompt ]
                                            }

                                        let window = config.contextWindow current.settings
                                        let reserved = config.reservedOutput current.settings

                                        let prefixRequest =
                                            if
                                                Context.needsCompaction
                                                    window
                                                    reserved
                                                    (Context.estimate view.ReportedInputAnchor candidate)
                                            then
                                                None
                                            else
                                                token.Token.ThrowIfCancellationRequested()
                                                freezeInstructions current request
                                                Some candidate

                                        let! _ =
                                            compact
                                                current
                                                focus
                                                prefixRequest
                                                request.messages
                                                view.Compaction
                                                token.Token

                                        ()
                                with
                                | :? OperationCanceledException when token.IsCancellationRequested ->
                                    if not shutdown.IsCancellationRequested then
                                        append id (MessageBody.Notice "Compaction interrupted.") |> ignore
                                // boundary: A failed compaction stops with a visible notice; other Sessions continue.
                                | failure ->
                                    append id (MessageBody.Notice("Compaction failed: " + failure.Message))
                                    |> ignore
                            finally
                                finishStep id token false
                        })

                track id (Task.Run(fun () -> run () :> Task))
                Ok())
