namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

type internal HostControlPorts =
    { config: HostConfig
      store: Store
      runtime: HostRuntime
      shutdown: CancellationTokenSource
      publishTask: TaskId -> unit
      cacheInstructions: Session -> InstructionSnapshot -> unit
      requireOpen: SessionId -> Result<Session, string>
      wake: SessionId -> unit
      startInput: StoredMessage -> unit
      syncTools: SessionId -> (Set<string> -> Set<string>) -> bool
      isStepping: SessionId -> bool
      clearClosed: SessionId list -> unit
      subtree: Session -> Session list
      openOrActive: Session -> bool
      stopClosed: SessionId -> unit
      waitForIdle: TimeSpan -> (unit -> Task array) -> Task<bool>
      cancel: CancellationTokenSource -> unit
      stopTask: TaskId -> unit
      interruptSuspended: SessionId -> (unit -> unit) list option
      isOpen: SessionId -> bool
      onBranch: SessionId -> MessageId -> bool
      prepareStopTask: TaskRecord -> bool -> (unit -> unit)
      clearContext: SessionId -> unit }

type internal HostControl(ports: HostControlPorts) =
    let now () = ports.config.clock ()
    let publish event = ports.config.publish event

    let deleting = HashSet<SessionId>()

    let refreshBinding id (previous: Settings) (next: Settings) =
        if next <> previous then
            ports.runtime.Update(HostState.invalidateReportedInput id)

        if
            next.directory <> previous.directory
            || next.tools <> previous.tools
            || next.mode <> previous.mode
            || next.instructions <> previous.instructions
        then
            ports.runtime.InstructionSnapshots.Remove id |> ignore

    member _.CreateSession
        (
            settings: Settings,
            ?title: string,
            ?id: SessionId,
            ?selector: string,
            ?preparedInstructionLength: int,
            ?budget: int64
        ) =
        ports.runtime.Run(fun () ->
            ports.store.CreateSession(settings, None, title, now (), ?id = id, ?selector = selector, ?budget = budget)
            |> Result.map (fun current ->
                preparedInstructionLength
                |> Option.iter (InstructionSnapshot.PreparedLength >> ports.cacheInstructions current)

                current))

    /// Rolls back creation while the caller still holds exclusive access to the new Session.
    member _.DiscardNewSession(id: SessionId) =
        let deleted =
            ports.runtime.Run(fun () ->
                ports.runtime.InstructionSnapshots.Remove id |> ignore
                ports.store.DeleteRows id)

        match ports.store.DeleteDirectories(if List.isEmpty deleted then [ id ] else deleted) with
        | Ok() -> ()
        | Error failure -> raise failure

    member _.Send(id, parts: Part list, ?client: ClientRequest) =
        ports.runtime.Run(fun () ->
            ports.requireOpen id
            |> Result.bind (fun _ ->
                ports.store.Queue(id, MessageBody.Input(Source.User, parts), now (), ?client = client))
            |> Result.map (fun stored ->
                if stored.queued then
                    if not (ports.runtime.IsolatedTurns.ContainsKey id) then
                        ports.runtime.Update(HostState.resetStopBlocks id)

                    ports.wake id

                stored))

    member _.SendWhenIdle(id, source, parts, client, binding, budget) =
        ports.runtime.Run(fun () ->
            let busy =
                ports.shutdown.IsCancellationRequested
                || ports.isStepping id
                || ports.runtime.Suspended.ContainsKey id
                || ports.runtime.StepPublications.ContainsKey id
                || ports.runtime.IsolatedTurns.ContainsKey id

            ports.store.QueueWhenIdle(id, MessageBody.Input(source, parts), now (), client, binding, budget, busy)
            |> Result.map (fun (stored, admitted) ->
                admitted
                |> Option.iter (fun (previous, next) ->
                    refreshBinding id previous.settings next

                    if budget.IsSome then
                        ports.runtime.BudgetChanged previous.root

                    match source with
                    | Source.Harness _ -> ()
                    | Source.User ->
                        ports.runtime.IsolatedTurns.Add(
                            id,
                            { owner = IsolatedTurnOwner.Client
                              receipt = stored.message.id
                              interrupt = None }
                        )

                        ports.runtime.Update(HostState.resetStopBlocks id)
                        ports.startInput stored
                    | _ ->
                        ports.runtime.Update(HostState.resetStopBlocks id)
                        ports.wake id)

                stored))

    member private _.CheckIsolated(id) =
        ports.requireOpen id
        |> Result.mapError IsolatedSendError.Unavailable
        |> Result.bind (fun _ ->
            if ports.shutdown.IsCancellationRequested then
                Error(IsolatedSendError.Unavailable "The host is stopping.")
            elif
                ports.isStepping id
                || ports.runtime.Suspended.ContainsKey id
                || ports.runtime.IsolatedTurns.ContainsKey id
            then
                Error IsolatedSendError.Busy
            elif ports.store.HasQueued(id, requiringStep = true) then
                Error IsolatedSendError.OrdinaryQueued
            else
                Ok())

    member this.IsolatedAdmission(id) =
        ports.runtime.Run(fun () -> this.CheckIsolated id)

    member this.WakeOrdinaryInput(id) =
        ports.runtime.Run(fun () ->
            if this.CheckIsolated id = Error IsolatedSendError.OrdinaryQueued then
                ports.wake id)

    member this.SendIsolated(id, parts: Part list, receipt) =
        ports.runtime.Run(fun () ->
            match this.CheckIsolated id with
            | Ok() ->
                let stored = ports.store.QueueIsolated(id, parts, now (), ?receipt = receipt)

                ports.runtime.IsolatedTurns.Add(
                    id,
                    { owner = IsolatedTurnOwner.Room
                      receipt = stored.message.id
                      interrupt = None }
                )

                ports.runtime.Update(HostState.resetStopBlocks id)
                ports.wake id
                Ok stored
            | Error IsolatedSendError.OrdinaryQueued ->
                ports.wake id
                Error IsolatedSendError.OrdinaryQueued
            | Error refusal -> Error refusal)

    member _.IsolatedInput(id: SessionId) =
        ports.runtime.Run(fun () ->
            match ports.runtime.IsolatedTurns.TryGetValue id with
            | true,
              { owner = IsolatedTurnOwner.Room
                receipt = input } -> Some input
            | _ -> None)

    member _.SendContext(id, source: Source, parts: Part list, ?client: ClientRequest) =
        ports.runtime.Run(fun () ->
            ports.requireOpen id
            |> Result.bind (fun _ -> ports.store.Queue(id, MessageBody.Input(source, parts), now (), ?client = client)))

    member _.Interrupt(id: SessionId, receipt: MessageId option) =
        ports.runtime.Close(fun () ->
            let pending =
                ports.runtime.Run(fun () ->
                    let scope =
                        match receipt, ports.runtime.IsolatedTurns.TryGetValue id with
                        | None, _ -> Some InterruptScope.Session
                        | Some input, (true, turn) when turn.receipt = input -> Some InterruptScope.Receipt
                        | _ -> None

                    scope
                    |> Option.map (fun scope ->
                        ports.runtime.RecordInterrupt(id, scope)

                        if scope = InterruptScope.Session then
                            ports.runtime.Update(HostState.interrupt id)

                        let token =
                            match ports.runtime.StepTokens.TryGetValue id with
                            | true, token -> Some token
                            | _ -> None

                        token, ports.interruptSuspended id))

            match pending with
            | Some(_, Some stops) ->
                stops |> List.iter (fun stop -> stop ())
                ports.wake id
            | Some(token, None) -> token |> Option.iter ports.cancel
            | None -> ())

    /// Swaps the catalog and returns a drain for work that still owns retired adapters.
    member _.ReplaceToolSnapshot(retired: ToolSpec list, replace: unit -> unit) =
        let isRetired spec =
            retired |> List.exists (fun previous -> obj.ReferenceEquals(previous, spec))

        let draining () =
            ports.runtime.Run(fun () ->
                [| for adapters, completion in ports.runtime.ActiveToolSteps.Values do
                       if adapters |> Map.exists (fun _ adapter -> isRetired adapter.spec) then
                           yield completion.Task :> Task

                   for turn in ports.runtime.Suspended.Values do
                       if
                           turn.replies
                           |> List.exists (function
                               | _, CallReply.Waiting(_, _, Some adapter) -> isRetired adapter.spec
                               | _ -> false)
                       then
                           yield turn.settled.Task :> Task

                   for spec, completion in ports.runtime.ActiveAdapterTasks.Values do
                       if isRetired spec && not completion.IsCompleted then
                           yield completion |])

        ports.runtime.Run replace

        task {
            let mutable active = draining ()

            // A step can transfer an adapter to a suspended turn or background task while it drains.
            while active.Length > 0 do
                do! Task.WhenAll active
                active <- draining ()
        }
        :> Task

    /// Synchronizes selected tools and invalidates the Session's instructions at the next safe point.
    member _.SyncTools(id: SessionId, change: Set<string> -> Set<string>) =
        ports.runtime.Run(fun () ->
            if ports.runtime.ActiveToolSteps.ContainsKey id && ports.isOpen id then
                match ports.runtime.ToolChanges.TryGetValue id with
                | true, prior -> ports.runtime.ToolChanges[id] <- prior >> change
                | _ -> ports.runtime.ToolChanges.Add(id, change)

                true
            else
                ports.syncTools id change)

    member _.Bind(id: SessionId, change: Settings -> Result<Settings, string>) =
        ports.runtime.Close(fun () ->
            ports.runtime.Run(fun () ->
                ports.requireOpen id
                |> Result.bind (fun current ->
                    change current.settings
                    |> Result.bind (fun next ->
                        let directoryChanged = next.directory <> current.settings.directory
                        let modeChanged = next.mode <> current.settings.mode

                        let enteringPlan = modeChanged && next.mode = PermissionMode.Plan

                        if enteringPlan && (ports.isStepping id || ports.runtime.Suspended.ContainsKey id) then
                            Error "Stop the current turn before entering Plan mode."
                        elif directoryChanged && ports.runtime.Suspended.ContainsKey id then
                            Error "Finish the waiting turn before changing the working directory."
                        else
                            ports.store.Bind(id, fun _ -> next)
                            |> Result.map (fun () -> refreshBinding id current.settings next)))))

    member _.Answer(id: TaskId, allow: bool, ?beforeApprove: unit -> Result<unit, string>) =
        let answer =
            ports.runtime.Close(fun () ->
                let prompt =
                    ports.runtime.Run(fun () ->
                        match ports.store.Task id with
                        | Some({ state = TaskState.WaitingForPermission directory } as task) ->
                            ports.requireOpen task.session
                            |> Result.bind (fun current ->
                                if allow && current.settings.directory <> directory then
                                    Error "The working directory changed after this permission prompt opened."
                                elif allow && not (ports.onBranch task.session task.turn) then
                                    Error "The calling turn is no longer active."
                                else
                                    Ok task)
                        | _ -> Error "No permission prompt is open for that task.")

                prompt
                |> Result.bind (fun task ->
                    let persisted =
                        if allow then
                            beforeApprove
                            |> Option.map (fun persist -> persist ())
                            |> Option.defaultValue (Ok())
                        else
                            Ok()

                    persisted
                    |> Result.map (fun () ->
                        ports.runtime.Run(fun () ->
                            let next =
                                if allow then
                                    TaskState.Approved
                                else
                                    TaskState.Done(Outcome.Denied "The user denied this call.")

                            ports.store.SetTaskState(id, next, now ()) |> ignore

                            let announced =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            ports.runtime.PromptNotifications.Add(id, announced)
                            task, announced))))

        answer
        |> Result.map (fun (task, announced) ->
            try
                ports.publishTask id
            finally
                ports.runtime.Run(fun () ->
                    ports.runtime.PromptNotifications.Remove id |> ignore

                    try
                        ports.wake task.session
                    finally
                        announced.SetResult()))

    /// Answers an open `ask_user` question and wakes its issuing turn.
    member _.Respond(id: TaskId, text: string) =
        let outcome = Outcome.Returned [ Part.Text("The user answered: " + text) ]

        ports.runtime.Run(fun () ->
            match ports.store.Task id with
            | Some({ state = TaskState.WaitingForAnswer } as task) ->
                ports.requireOpen task.session
                |> Result.map (fun _ ->
                    ports.store.SetTaskState(id, TaskState.Done outcome, now ()) |> ignore
                    ports.runtime.Update(HostState.recordToolOutcome task.session outcome)
                    task)
            | _ -> Error "No question is open for that task.")
        |> Result.map (fun task ->
            ports.publishTask id
            ports.wake task.session)

    member _.StopTask(id: TaskId) = ports.stopTask id

    member _.Close(id: SessionId) =
        ports.runtime.Close(fun () ->
            let stopping =
                ports.runtime.Run(fun () ->
                    match ports.store.Session id with
                    | Some current ->
                        let active = ports.subtree current |> List.filter ports.openOrActive

                        let closed = active |> List.filter (fun child -> not child.closed) |> List.map _.id

                        if not closed.IsEmpty then
                            ports.store.CloseSessions closed
                            ports.clearClosed closed

                        active |> List.map (fun (current: Session) -> current.id)
                    | None -> [])

            stopping |> List.iter ports.stopClosed)

    member this.Delete
        (
            id: SessionId,
            force: bool,
            ?finalizeDeletion:
                SessionId list
                    -> (unit -> Result<SessionId list, DeleteSessionError>)
                    -> Result<SessionId list, DeleteSessionError>
        ) : Task<Result<SessionId list, DeleteSessionError>> =
        let stopping =
            ports.runtime.Close(fun () ->
                let target =
                    ports.runtime.Run(fun () -> ports.store.Session id |> Option.map ports.subtree)

                match target with
                | None -> Error DeleteSessionError.NotFound
                | Some sessions when sessions |> List.exists (fun session -> deleting.Contains session.id) ->
                    Error DeleteSessionError.Stopping
                | Some sessions when not force && List.exists ports.openOrActive sessions ->
                    Error DeleteSessionError.ActiveSubtree
                | Some sessions ->
                    let ids =
                        if force then
                            this.Close id
                            // Closing can capture a child created after the initial subtree read.
                            id :: (ports.store.Descendants id |> List.map _.id)
                        else
                            sessions |> List.map _.id

                    for session in ids do
                        deleting.Add session |> ignore

                    Ok ids)

        task {
            match stopping with
            | Error refusal -> return Error refusal
            | Ok ids ->
                let activeWork session =
                    match ports.runtime.Work.TryGetValue session with
                    | true, tasks -> tasks |> Seq.filter (fun task -> not task.IsCompleted)
                    | false, _ -> Seq.empty

                let pending () =
                    ports.runtime.Run(fun () -> ids |> Seq.collect activeWork |> Seq.toArray)

                try
                    do! Task.Yield()
                    let! idle = ports.waitForIdle (TimeSpan.FromSeconds 5.) pending

                    if not idle then
                        return Error DeleteSessionError.Stopping
                    else
                        let marked = Set.ofList ids

                        let checkIdle () =
                            match ports.store.Session id with
                            | None -> Error DeleteSessionError.NotFound
                            | Some current when
                                ports.subtree current
                                |> List.exists (fun child ->
                                    not (marked.Contains child.id)
                                    || ports.openOrActive child
                                    || not (Seq.isEmpty (activeWork child.id)))
                                ->
                                Error DeleteSessionError.Stopping
                            | Some _ -> Ok()

                        let finalize action =
                            ports.runtime.Close(fun () ->
                                ports.runtime.Run(fun () -> checkIdle () |> Result.map action))

                        match finalize (fun () -> ()) with
                        | Error refusal -> return Error refusal
                        | Ok _ ->
                            match ports.store.DeleteDirectories ids with
                            | Error failure -> return Error(DeleteSessionError.StorageFailure failure.Message)
                            | Ok() ->
                                let remove () =
                                    finalize (fun () ->
                                        let deleted = ports.store.DeleteRows id
                                        ports.clearClosed deleted
                                        deleted)

                                return defaultArg finalizeDeletion (fun _ remove -> remove ()) ids remove
                finally
                    ports.runtime.Close(fun () ->
                        for session in ids do
                            deleting.Remove session |> ignore)
        }

    member _.Rewind(id: SessionId, head: MessageId option, ?expectedHead: MessageId option) =
        ports.runtime.Close(fun () ->
            ports.runtime.Run(fun () ->
                ports.requireOpen id
                |> Result.bind (fun session ->
                    if ports.isStepping id || ports.runtime.Suspended.ContainsKey id then
                        Error "Stop the Session before rewinding it."
                    elif expectedHead |> Option.exists ((<>) session.head) then
                        Error "The active conversation changed. Open rewind again."
                    else
                        ports.store.RewindInputs(id, head)
                        |> Result.map (fun (branch, detached) ->
                            let kept = Set.ofList branch

                            let abandonedChildren =
                                ports.store.DirectChildren id
                                |> List.filter (fun child ->
                                    ports.store.AgentInputs child.id
                                    |> List.exists (fun (stored, origin) ->
                                        match stored.message.body with
                                        | MessageBody.Input(Source.Agent parent, _) when parent = id ->
                                            match origin with
                                            | Some turn -> not (kept.Contains turn)
                                            | None ->
                                                invalidOp
                                                    "An input from a parent Session must have an initiating turn."
                                        | _ -> false))

                            let closed =
                                abandonedChildren
                                |> List.collect (fun child -> child :: ports.store.Descendants child.id)
                                |> List.filter (fun child -> not child.closed)
                                |> List.map _.id

                            ports.store.CloseSessions(closed, rewind = (id, head, detached))
                            ports.clearContext id
                            ports.runtime.Update(HostState.resetSessionMetrics id)
                            ports.config.onSessionCleared id
                            ports.clearClosed closed

                            let stops =
                                ports.store.UnfinishedTasks id
                                |> List.filter (fun task -> not (kept.Contains task.turn))
                                |> List.map (fun task -> ports.prepareStopTask task false)

                            closed, stops)))
            |> Result.map (fun (closed, stops) ->
                for stop in stops do
                    stop ()

                closed |> List.iter ports.stopClosed
                ports.store.TryMarkClean(id, Recovery.plan)
                publish (Event.SessionChanged id)))
