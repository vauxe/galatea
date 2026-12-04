namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Diagnostics

[<RequireQualifiedAccess>]
type internal InstructionSnapshot =
    | PreparedLength of int
    | Rendered of string

type SessionObservation =
    {
        summary: SessionSummaryRecord
        stepping: bool
        estimatedTokens: int64
    }

[<RequireQualifiedAccess>]
type private TokenCostDetail =
    | Content
    | ReportedInput of int64
    | ClearableResult of adjustment: int64

type private MessageTokenCost =
    {
        tokens: int64
        detail: TokenCostDetail
    }

type private PathTokenCosts =
    {
        tokens: int64
        // Reported input covers the prefix before the assistant turn.
        anchors: Map<MessageId, int64 * int64>
        resultAdjustments: Map<MessageId, int64>
    }

type private CachedObservation =
    {
        metadata: AttachedObservation
        firstUserParts: (MessageId * Part list option) option
        attached: PathTokenCosts
        microcompacted: (Microcompaction * int64) option
        queued: Map<MessageId, MessageTokenCost>
        lastUsed: int64
    }

type internal HostContext(store: Store, config: HostConfig, runtime: HostRuntime, catalog: ToolCatalog) =
    let instructionSnapshots =
        Dictionary<SessionId, Workspace * bool * InstructionSnapshot>()

    let observations = Dictionary<SessionId, CachedObservation>()
    let pendingObservations = Dictionary<SessionId, obj>()
    let observationLimit = 256

    let offeredTools (adapters: Map<string, ToolAdapter>) (current: Session) =
        let member_ = store.GroupMember current.id

        HostTools.offered config current.parent.IsSome member_ adapters current.settings current.activatedTools

    let cachedInstructions (current: Session) searchOffered =
        match instructionSnapshots.TryGetValue current.id with
        | true, (directory, search, snapshot) when directory = current.settings.workspace && search = searchOffered ->
            Some snapshot
        | _ -> None

    let renderedInstructions =
        function
        | Some(InstructionSnapshot.Rendered rendered) -> Some rendered
        | _ -> None

    let searchOffered (tools: ToolSpec list) =
        tools |> List.exists (fun spec -> spec.name = BuiltInTool.ToolSearch)

    let shouldOfferSearch (current: Session) =
        ToolSearch.deferred config.deferredMcpThreshold (catalog.Adapters current) current.settings
        |> Option.isSome

    let frozenInstructions current =
        cachedInstructions current (shouldOfferSearch current) |> renderedInstructions

    let cachedLength (current: Session) =
        function
        | Some(InstructionSnapshot.PreparedLength length) -> length
        | Some(InstructionSnapshot.Rendered rendered) -> rendered.Length
        | None ->
            current.settings.instructions
            |> Option.map String.length
            |> Option.defaultValue 0

    let forgetInstructions id =
        instructionSnapshots.Remove id |> ignore

    let cacheInstructions (current: Session) search snapshot =
        if
            instructionSnapshots.Count >= 256
            && not (instructionSnapshots.ContainsKey current.id)
        then
            let idle =
                instructionSnapshots.Keys
                |> Seq.filter (fun id -> not (runtime.State.stepping.Contains id))
                |> Seq.toArray

            for id in idle do
                forgetInstructions id

        instructionSnapshots[current.id] <- current.settings.workspace, search, snapshot

    let freezeInstructions current (request: ModelRequest) =
        runtime.Run(fun () ->
            let search = shouldOfferSearch current

            if (cachedInstructions current search |> renderedInstructions).IsNone then
                match store.Session current.id with
                | Some latest when not latest.closed && latest.settings = current.settings ->
                    // Rendering runs outside the gate. A roster edit may have invalidated this prefix meanwhile.
                    let member_ = store.GroupMember current.id
                    let offered = request.tools |> List.map _.name |> Set.ofList

                    if
                        offered.Contains BuiltInTool.ToolSearch = search
                        && ([ BuiltInTool.GroupRead; BuiltInTool.GroupPost ]
                            |> List.forall (fun name -> offered.Contains name = HostTools.available member_ name))
                    then
                        cacheInstructions current search (InstructionSnapshot.Rendered request.instructions)
                | _ -> ())

    let contextView id =
        runtime.Run(fun () -> HostState.contextView id runtime.State)

    let renderPrefix current (tools: ToolSpec list) frozen =
        frozen
        |> Option.defaultWith (fun () -> config.instructions current (tools |> List.map _.name |> Set.ofList))

    let captureRequest (current: Session) adapters =
        let view = HostState.contextView current.id runtime.State
        let tools = offeredTools adapters current

        let frozen =
            cachedInstructions current (searchOffered tools) |> renderedInstructions

        let assemble path =
            let rendered = renderPrefix current tools frozen

            Context.build current.settings rendered tools (Context.applyMicrocompact view.Compaction path)

        view, frozen.IsSome, assemble

    let inspectHead id =
        runtime.Run(fun () ->
            store.PreviewInputs id
            |> Option.map (fun (current, queued) ->
                let adapters = catalog.Adapters current
                current, queued, runtime.Suspended.ContainsKey id, adapters, captureRequest current adapters))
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
        HostState.contextView current.id runtime.State, tools, cachedInstructions current (searchOffered tools)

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

    let remember id entry =
        if observations.Count = observationLimit && not (observations.ContainsKey id) then
            let oldest = observations |> Seq.minBy (fun item -> item.Value.lastUsed)
            observations.Remove oldest.Key |> ignore

        observations[id] <- entry

    let invalidateObservation id =
        observations.Remove id |> ignore
        pendingObservations.Remove id |> ignore

    let captureObservation id =
        runtime.Run(fun () ->
            let previous =
                match observations.TryGetValue id with
                | true, entry -> Some entry
                | _ -> None

            let cached = previous |> Option.map _.metadata

            match store.ReadSessionObservation(id, cached) with
            | None ->
                invalidateObservation id
                None
            | Some snapshot ->
                let stepping = runtime.State.stepping.Contains id
                let estimate = captureEstimate snapshot.session

                let pending =
                    if snapshot.session.closed then
                        invalidateObservation id
                        None
                    else
                        // Only the latest capture can publish. Clearing a Session removes its ticket.
                        let ticket = obj ()
                        pendingObservations[id] <- ticket
                        Some ticket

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
                        match pendingObservations.TryGetValue id with
                        | true, latest when obj.ReferenceEquals(latest, ticket) ->
                            pendingObservations.Remove id |> ignore

                            match replacement with
                            | Some(warm, entry) when
                                warm || (store.Session id |> Option.exists (fun session -> not session.closed))
                                ->
                                remember id entry
                            | _ -> ()
                        | _ -> ())))

    let forgetSession id =
        forgetInstructions id
        invalidateObservation id

    let clearContext id =
        match instructionSnapshots.TryGetValue id with
        | true, (directory, search, InstructionSnapshot.Rendered rendered) ->
            instructionSnapshots[id] <- directory, search, InstructionSnapshot.PreparedLength rendered.Length
        | _ -> ()

        invalidateObservation id
        runtime.Update(HostState.clearContext id)


    member _.OfferedTools = offeredTools
    member _.FrozenInstructions = frozenInstructions

    member _.CacheInstructions current snapshot =
        cacheInstructions current (shouldOfferSearch current) snapshot

    member _.ForgetInstructions = forgetInstructions
    member _.ForgetSession = forgetSession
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
    member _.CachedObservationCount = runtime.Run(fun () -> observations.Count)
    member _.ClearContext = clearContext
