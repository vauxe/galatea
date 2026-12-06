namespace Galatea.Agent

open System
open System.Diagnostics

type SessionObservation =
    {
        summary: SessionSummaryRecord
        stepping: bool
        estimatedTokens: int64
    }

type internal HostContext(store: Store, config: HostConfig, runtime: SessionCoordinator, catalog: ToolCatalog) =
    let offeredTools (adapters: Map<string, ToolAdapter>) (current: Session) =
        let member_ = store.GroupMember current.id

        HostTools.offered config current.parent.IsSome member_ adapters current.settings current.activatedTools

    let instructionKey (current: Session) (tools: ToolSpec list) =
        let offered = tools |> List.map _.name |> Set.ofList

        // Deferred schemas extend the request's tool list. They do not add instruction sections.
        let instructionTools =
            if offered.Contains BuiltInTool.ToolSearch then
                Set.difference offered current.activatedTools
            else
                offered

        InstructionKey.create current.settings instructionTools

    let currentInstructionKey current =
        instructionKey current (offeredTools (catalog.Adapters current) current)

    let cachedInstructions (current: Session) key = runtime.Instructions(current.id, key)

    let renderedInstructions =
        function
        | Some(InstructionSnapshot.Rendered rendered) -> Some rendered
        | _ -> None

    let frozenInstructions current =
        cachedInstructions current (currentInstructionKey current)
        |> renderedInstructions

    let cachedLength (current: Session) =
        function
        | Some(InstructionSnapshot.PreparedLength length) -> length
        | Some(InstructionSnapshot.Rendered rendered) -> rendered.Length
        | None ->
            current.settings.instructions
            |> Option.map String.length
            |> Option.defaultValue 0

    let freezeInstructions current (request: ModelRequest) =
        runtime.Run(fun () ->
            let key = instructionKey current request.tools

            if (cachedInstructions current key |> renderedInstructions).IsNone then
                match store.Session current.id with
                | Some latest when not latest.closed && currentInstructionKey latest = key ->
                    runtime.CacheInstructions(current.id, key, InstructionSnapshot.Rendered request.instructions)
                | _ -> ())

    let contextView id =
        runtime.Run(fun () -> runtime.ContextView id)

    let renderPrefix current (tools: ToolSpec list) frozen =
        frozen
        |> Option.defaultWith (fun () -> config.instructions (instructionKey current tools))

    let captureRequest (current: Session) adapters =
        let view = runtime.ContextView current.id
        let tools = offeredTools adapters current

        let frozen =
            cachedInstructions current (instructionKey current tools)
            |> renderedInstructions

        let assemble path =
            let rendered = renderPrefix current tools frozen

            Context.build current.settings rendered tools (Context.applyMicrocompact view.Compaction path)

        view, frozen.IsSome, assemble

    let inspectHead id =
        runtime.Run(fun () ->
            store.PreviewInputs id
            |> Option.map (fun (current, queued) ->
                let adapters = catalog.Adapters current
                current, queued, runtime.HasSuspendedTurn id, adapters, captureRequest current adapters))
        |> Option.bind (fun (current, queued, suspendedTurn, adapters, (view, frozen, assemble)) ->
            let path, audit = store.PreviewHistory current

            if current.head.IsSome && path.IsEmpty then
                None
            else
                let preview =
                    Context.preview
                        current
                        (assemble path)
                        path
                        view
                        frozen
                        queued
                        suspendedTurn
                        (config.contextWindow current.settings)
                        (config.reservedOutput current.settings)
                        audit

                Some(preview, adapters))

    let instructionLength current =
        let frozen = runtime.Run(fun () -> frozenInstructions current)

        frozen
        |> Option.map String.length
        |> Option.defaultWith (fun () ->
            (renderPrefix current (offeredTools (catalog.Adapters current) current) None).Length)

    let captureEstimate (current: Session) =
        let tools = offeredTools (catalog.Adapters current) current
        runtime.ContextView current.id, tools, cachedInstructions current (instructionKey current tools)

    let estimateContext chooseLength (current: Session) path =
        let view, tools, instructions = runtime.Run(fun () -> captureEstimate current)

        let length = chooseLength current tools instructions

        Context.estimateInput view.ReportedInputAnchor length tools (Context.applyMicrocompact view.Compaction path)

    let liveLength current tools instructions =
        (renderPrefix current tools (renderedInstructions instructions)).Length

    let tokenCost (message: Message) =
        let tokens = Context.messageTokens message

        {
            tokens = tokens
            detail =
                match message.body with
                | MessageBody.Result(callId, _) ->
                    TokenCostDetail.ClearableResult(Context.clearedResultTokens message.id callId - tokens)
                | _ ->
                    Context.reportedInput message
                    |> Option.map TokenCostDetail.ReportedInput
                    |> Option.defaultValue TokenCostDetail.Content
        }

    let emptyPath =
        {
            tokens = 0L
            anchors = Map.empty
            resultAdjustments = Map.empty
        }

    let appendCost (path: PathTokenCosts) (id, cost: MessageTokenCost) =
        let next =
            { path with
                tokens = path.tokens + cost.tokens
            }

        match cost.detail with
        | TokenCostDetail.Content -> next
        | TokenCostDetail.ReportedInput input ->
            { next with
                anchors = path.anchors.Add(id, (input, path.tokens))
            }
        | TokenCostDetail.ClearableResult delta ->
            { next with
                resultAdjustments = path.resultAdjustments.Add(id, delta)
            }

    let clearedAdjustment (plan: Microcompaction) costs =
        costs
        |> List.sumBy (fun (id, cost) ->
            match cost.detail with
            | TokenCostDetail.ClearableResult delta when plan.cleared.Contains id -> delta
            | _ -> 0L)

    let cacheablePreview (_, parts) =
        let length (text: string) = int64 text.Length
        let fileLength (FileRef file) = length file

        let partLength =
            function
            | Part.Text text -> length text
            | Part.Image(file, mediaType) -> fileLength file + length mediaType
            | Part.Saved(file, preview) -> fileLength file + length preview
            | Part.Diff(preview, file) -> length preview + (file |> Option.map fileLength |> Option.defaultValue 0L)
            | Part.TodoList items when items.Length <= 8 -> items |> List.sumBy (fun item -> length item.title)
            | Part.TodoList _ -> 1025L

        parts
        |> Option.forall (fun parts -> List.length parts <= 8 && List.sumBy partLength parts <= 1024L)

    let extendObservation
        (previous: CachedObservation option)
        (view: ContextView)
        (snapshot: SessionObservationMetadata)
        rows
        queued
        =
        let prefix, microcompacted =
            match previous with
            | Some entry when rows.extendsCachedHead -> entry.attached, entry.microcompacted
            | _ -> emptyPath, None

        let suffix = rows.suffix |> List.map (fun message -> message.id, tokenCost message)
        let attached = List.fold appendCost prefix suffix

        let adjustment =
            view.Compaction
            |> Option.map (fun plan ->
                let delta =
                    match microcompacted with
                    | Some(prior, delta) when obj.ReferenceEquals(prior, plan) -> delta + clearedAdjustment plan suffix
                    | _ ->
                        plan.cleared
                        |> Seq.sumBy (fun id -> defaultArg (attached.resultAdjustments.TryFind id) 0L)

                plan, delta)

        {
            metadata =
                {
                    head = snapshot.session.head
                    firstUserId = rows.attachedPreview
                    todos = snapshot.todos
                }
            firstUserParts = rows.preview |> Option.filter cacheablePreview
            attached = attached
            microcompacted = adjustment
            queued = Map.ofList queued
            lastUsed = Stopwatch.GetTimestamp()
        }

    let captureObservation id =
        runtime.Run(fun () ->
            let previous = runtime.Observation id
            let cached = previous |> Option.map _.metadata

            match store.ReadSessionObservation(id, cached) with
            | None ->
                runtime.InvalidateObservation id
                None
            | Some snapshot ->
                let stepping = runtime.IsStepping id
                let estimate = captureEstimate snapshot.session

                let pending =
                    if snapshot.session.closed then
                        runtime.InvalidateObservation id
                        None
                    else
                        Some(runtime.BeginObservation id)

                Some(snapshot, previous, stepping, estimate, pending))

    let readObservationMessages (snapshot: SessionObservationMetadata) previous missingQueued =
        let cachedPreview = previous |> Option.bind _.firstUserParts
        let metadata = previous |> Option.map _.metadata

        let reuse =
            metadata
            |> Option.filter (fun entry -> entry.head = snapshot.session.head && List.isEmpty missingQueued)
            |> Option.bind (fun entry ->
                let previewId = entry.firstUserId |> Option.orElse snapshot.queuedPreview
                let preview = cachedPreview |> Option.filter (fun (id, _) -> Some id = previewId)

                if previewId.IsNone || preview.IsSome then
                    Some
                        {
                            attachedPreview = entry.firstUserId
                            preview = preview
                            extendsCachedHead = true
                            suffix = []
                            queued = []
                        }
                else
                    None)

        match reuse with
        | Some rows -> true, Some rows
        | None -> false, store.ReadObservationMessages(snapshot, metadata, cachedPreview, missingQueued)

    let estimateObservation (view: ContextView) tools length entry queued =
        let costs = List.fold appendCost entry.attached queued

        let messageTokens, reportedInput =
            match entry.microcompacted with
            | Some(plan, delta) -> costs.tokens + delta + clearedAdjustment plan queued, None
            | None ->
                match view.ReportedInputAnchor |> Option.bind costs.anchors.TryFind with
                | Some(input, before) -> costs.tokens - before, Some input
                | None -> costs.tokens, None

        Context.estimateTokens (Context.fixedTokens length tools) messageTokens reportedInput

    let observeSession id liveInstructions =
        captureObservation id
        |> Option.bind (fun (snapshot, previous, stepping, (view, tools, instructions), pending) ->
            let mutable replacement = None

            try
                let queued = previous |> Option.map _.queued |> Option.defaultValue Map.empty
                let missingQueued = snapshot.queuedIds |> List.filter (queued.ContainsKey >> not)
                let warm, messages = readObservationMessages snapshot previous missingQueued

                messages
                |> Option.map (fun rows ->
                    let loaded =
                        rows.queued
                        |> List.fold (fun costs message -> Map.add message.id (tokenCost message) costs) queued

                    let queuedCosts = snapshot.queuedIds |> List.map (fun id -> id, loaded[id])
                    let entry = extendObservation previous view snapshot rows queuedCosts

                    let length =
                        if liveInstructions then
                            liveLength snapshot.session tools instructions
                        else
                            cachedLength snapshot.session instructions

                    let result =
                        {
                            summary =
                                {
                                    session = snapshot.session
                                    firstUserParts = rows.preview |> Option.bind snd
                                    lastActivityAt = snapshot.lastActivityAt
                                    unfinishedTasks = snapshot.unfinishedTasks
                                    todos = snapshot.todos
                                }
                            stepping = stepping
                            estimatedTokens = estimateObservation view tools length entry queuedCosts
                        }

                    replacement <- Some(warm, entry)
                    result)
            finally
                pending
                |> Option.iter (fun ticket ->
                    runtime.Run(fun () ->
                        let entry =
                            replacement
                            |> Option.bind (fun (warm, entry) ->
                                if
                                    warm || (store.Session id |> Option.exists (fun session -> not session.closed))
                                then
                                    Some entry
                                else
                                    None)

                        runtime.CompleteObservation(id, ticket, entry))))

    member _.OfferedTools = offeredTools
    member _.FrozenInstructions = frozenInstructions

    member _.CacheInstructions (current: Session) snapshot =
        runtime.CacheInstructions(current.id, currentInstructionKey current, snapshot)

    member _.FreezeInstructions = freezeInstructions
    member _.ContextView = contextView
    member _.RenderPrefix = renderPrefix
    member _.CaptureRequest = captureRequest
    member _.InspectHead = inspectHead
    member _.InstructionLength = instructionLength

    member _.EstimateContext prepared current path =
        estimateContext
            (fun current tools instructions ->
                prepared |> Option.defaultWith (fun () -> liveLength current tools instructions))
            current
            path

    member _.EstimateCachedContext current path =
        estimateContext (fun current _ -> cachedLength current) current path

    member _.ObserveSession = observeSession
    member _.CachedObservationCount = runtime.CachedObservationCount
