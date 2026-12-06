namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type internal HostModelTurnPorts =
    {
        store: Store
        config: HostConfig
        runtime: HostRuntime
        isOpen: SessionId -> bool
        append: SessionId -> MessageBody -> StoredMessage option
        captureRequest: Session -> Map<string, ToolAdapter> -> ContextView * bool * (Message list -> ModelRequest)
        freezeInstructions: Session -> ModelRequest -> unit
        contextView: SessionId -> ContextView
        frozenInstructions: Session -> string option
        compact:
            Session
                -> string option
                -> ModelRequest option
                -> Message list
                -> Microcompaction option
                -> CancellationToken
                -> Task<bool>
        attachTools:
            Map<string, ToolAdapter> -> SessionId -> AssistantTurn -> StoredMessage -> CancellationToken -> Task<bool>
    }

module internal HostModelTurn =
    let private maxStopHookBlocks = 3

    let private finishTurn
        (ports: HostModelTurnPorts)
        (current: Session)
        (turn: AssistantTurn)
        (cancellation: CancellationToken)
        =
        task {
            cancellation.ThrowIfCancellationRequested()

            let canBlock =
                ports.runtime.Run(fun () ->
                    not (ports.runtime.HasGroupTurn current.id)
                    && current.parent.IsNone
                    && ports.isOpen current.id
                    && HostState.stopBlockCount current.id ports.runtime.State < maxStopHookBlocks)

            let! outcome =
                if canBlock then
                    ports.config.stop current (Loop.textOf turn.parts) cancellation
                else
                    Task.FromResult(Ok())

            cancellation.ThrowIfCancellationRequested()

            match outcome with
            | Error reason ->
                let appended =
                    ports.append current.id (MessageBody.Input(Source.System "hook:stop", [ Part.Text reason ]))

                if appended.IsSome then
                    ports.runtime.Run(fun () ->
                        if ports.isOpen current.id && not cancellation.IsCancellationRequested then
                            ports.runtime.Update(HostState.incrementStopBlocks current.id))

                return appended.IsSome
            | Ok() ->
                ports.runtime.Run(fun () -> ports.runtime.Update(HostState.resetStopBlocks current.id))
                return false
        }

    let stepWithTools (ports: HostModelTurnPorts) adapters (current: Session) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()

            let path = ports.store.Path current.id
            let after = List.tryLast path |> Option.map _.id

            let buildRequest path =
                let view, _, assemble =
                    ports.runtime.Run(fun () -> ports.captureRequest current adapters)

                let request = assemble path
                ports.freezeInstructions current request
                view, request

            let view, request = buildRequest path
            let window = ports.config.contextWindow current.settings
            let reserved = ports.config.reservedOutput current.settings

            let! prepared =
                if Context.needsCompaction window reserved (Context.estimate view.ReportedInputAnchor request) then
                    task {
                        let candidate =
                            Context.selectMicrocompaction ports.config.retainedResult view.Compaction path

                        let candidateRequest =
                            match candidate with
                            | Some _ ->
                                { request with
                                    messages = Context.applyMicrocompact candidate path
                                }
                            | None -> request

                        let fits =
                            let input = Context.estimate None candidateRequest

                            not (Context.needsCompaction window reserved input)
                            && decimal input + decimal reserved <
                                decimal window * decimal Context.microcompactTargetPercent / 100M

                        match candidate with
                        | Some next when fits ->
                            let pinned =
                                ports.runtime.Run(fun () ->
                                    cancellation.ThrowIfCancellationRequested()

                                    if ports.isOpen current.id then
                                        ports.runtime.Update(HostState.setMicrocompaction current.id next)
                                        true
                                    else
                                        false)

                            return if pinned then Some(after, candidateRequest) else None
                        | _ ->
                            let plan = Option.orElse view.Compaction candidate

                            let! compacted =
                                ports.compact current None None candidateRequest.messages plan cancellation

                            return
                                if compacted then
                                    let path = ports.store.Path current.id
                                    Some(List.tryLast path |> Option.map _.id, snd (buildRequest path))
                                else
                                    None
                    }
                else
                    Task.FromResult(Some(after, request))

            match prepared with
            | None -> return false
            | Some(after, request) ->
                cancellation.ThrowIfCancellationRequested()

                let charge invoke =
                    ports.runtime.ChargeTurn(ports.store, current.id, cancellation, invoke)

                let groupDelta text =
                    ports.runtime.Run(fun () ->
                        match ports.runtime.FindGroupTurn current.id with
                        | true,
                          {
                              wake = wake
                              post = GroupTurnPost.Unposted
                          } ->
                            ports.store.GroupWakeHandle wake.inputId
                            |> Option.map (fun handle -> Event.GroupDelta(wake.groupId, current.id, handle, text))
                        | _ -> None)
                    |> Option.iter ports.config.publish

                let! result =
                    task {
                        match! HostModel.stream charge ports.config current after groupDelta request cancellation with
                        | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                            let plan = (ports.contextView current.id).Compaction
                            let! compacted = ports.compact current None None request.messages plan cancellation

                            if compacted then
                                let path = ports.store.Path current.id

                                return!
                                    HostModel.stream
                                        charge
                                        ports.config
                                        current
                                        (List.tryLast path |> Option.map _.id)
                                        groupDelta
                                        (snd (buildRequest path))
                                        cancellation
                            else
                                return Error error
                        | other -> return other
                    }

                match result with
                | Error error ->
                    ports.append current.id (MessageBody.Notice("The model request failed: " + error.message))
                    |> ignore

                    return false
                | Ok turn ->
                    let turn, completion = AssistantTurn.prepare turn

                    let assistant =
                        ports.runtime.Run(fun () ->
                            match ports.store.Session current.id with
                            | Some latest when not latest.closed ->
                                let now = ports.config.clock ()

                                let stored, groupPost =
                                    match completion, ports.runtime.FindGroupTurn current.id with
                                    | TurnCompletion.Natural, (true, active) when
                                        not cancellation.IsCancellationRequested
                                        ->
                                        let posted =
                                            match active.post with
                                            | GroupTurnPost.Published seq
                                            | GroupTurnPost.WaitRequested seq -> Some seq
                                            | _ -> None

                                        let committed =
                                            ports.store.AppendGroupReply(
                                                current.id,
                                                active.wake.inputId,
                                                posted,
                                                turn,
                                                now
                                            )

                                        ports.runtime.SetGroupTurn
                                            current.id
                                            { active with
                                                post = GroupTurnPost.Settled
                                            }

                                        committed
                                    | _ -> ports.store.Append(current.id, MessageBody.Assistant turn, now), None

                                if
                                    turn.usage.input > 0L
                                    && latest.settings = current.settings
                                    && (ports.frozenInstructions latest).IsSome
                                then
                                    ports.runtime.Update(HostState.recordReportedInput current.id stored.message.id)

                                Some(stored, groupPost)
                            | _ -> None)

                    match assistant with
                    | None -> return false
                    | Some(assistant, groupPost) ->
                        match completion with
                        | TurnCompletion.ToolBatch ->
                            return! ports.attachTools adapters current.id turn assistant cancellation
                        | TurnCompletion.Natural ->
                            ports.config.publish (Event.MessageAppended assistant)
                            groupPost |> Option.iter (Event.GroupMessage >> ports.config.publish)
                            return! finishTurn ports current turn cancellation
                        | TurnCompletion.Incomplete reason ->
                            ports.config.publish (Event.MessageAppended assistant)

                            ports.append current.id (MessageBody.Notice(AssistantTurn.incompleteNotice reason))
                            |> ignore

                            return false
        }
