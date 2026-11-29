namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

type internal HostContext(store: Store, config: HostConfig, runtime: HostRuntime, catalog: ToolCatalog, depth) =
    let offeredTools (adapters: Map<string, ToolAdapter>) (current: Session) =
        Loop.offered
            config.maxDepth
            (depth current)
            HostTools.builtins
            (adapters |> Map.values |> Seq.map _.spec |> Seq.toList)
            current.settings

    let cachedInstructions (current: Session) =
        match runtime.InstructionSnapshots.TryGetValue current.id with
        | true, (directory, snapshot) when directory = current.settings.directory -> Some snapshot
        | _ -> None

    let frozenInstructions current =
        match cachedInstructions current with
        | Some(InstructionSnapshot.Rendered rendered) -> Some rendered
        | _ -> None

    let cacheInstructions (current: Session) snapshot =
        if
            runtime.InstructionSnapshots.Count >= 256
            && not (runtime.InstructionSnapshots.ContainsKey current.id)
        then
            let idle =
                runtime.InstructionSnapshots.Keys
                |> Seq.filter (fun id -> not (runtime.State.stepping.Contains id))
                |> Seq.toArray

            for id in idle do
                runtime.InstructionSnapshots.Remove id |> ignore

        runtime.InstructionSnapshots[current.id] <- current.settings.directory, snapshot

    let freezeInstructions current rendered =
        runtime.Run(fun () ->
            if (frozenInstructions current).IsNone then
                match store.Session current.id with
                | Some latest when not latest.closed && latest.settings = current.settings ->
                    cacheInstructions current (InstructionSnapshot.Rendered rendered)
                | _ -> ())

    let contextView id =
        runtime.Run(fun () -> HostState.contextView id runtime.State)

    let renderPrefix current (tools: ToolSpec list) frozen =
        frozen
        |> Option.defaultWith (fun () -> config.instructions current (tools |> List.map _.name |> Set.ofList))

    let captureRequest (current: Session) adapters =
        let view = HostState.contextView current.id runtime.State
        let frozen = frozenInstructions current
        let tools = offeredTools adapters current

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

    let estimateContext preparedInstructionLength (current: Session) path =
        let view = contextView current.id
        let messages = Context.applyMicrocompact view.Compaction path
        let tools = offeredTools (catalog.Adapters current) current

        let length =
            preparedInstructionLength
            |> Option.defaultWith (fun () ->
                (renderPrefix current tools (runtime.Run(fun () -> frozenInstructions current))).Length)

        Context.estimateInput view.ReportedInputAnchor length tools messages

    let clearContext id =
        match runtime.InstructionSnapshots.TryGetValue id with
        | true, (directory, InstructionSnapshot.Rendered rendered) ->
            runtime.InstructionSnapshots[id] <- directory, InstructionSnapshot.PreparedLength rendered.Length
        | _ -> ()

        runtime.Update(HostState.clearContext id)


    member _.OfferedTools = offeredTools
    member _.CachedInstructions = cachedInstructions
    member _.FrozenInstructions = frozenInstructions
    member _.CacheInstructions = cacheInstructions
    member _.FreezeInstructions = freezeInstructions
    member _.ContextView = contextView
    member _.RenderPrefix = renderPrefix
    member _.CaptureRequest = captureRequest
    member _.InspectHead = inspectHead
    member _.InstructionLength = instructionLength
    member _.EstimateContext = estimateContext
    member _.ClearContext = clearContext
