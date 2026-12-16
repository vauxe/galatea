module Galatea.Core.Loop

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Galatea.Core

let sliceBatches allowParallel toolMap calls =
    let prepend (call: ToolCall) batches =
        match Map.tryFind call.name toolMap |> Option.map toolConcurrency, batches with
        | Some Parallel, (Parallel, run) :: rest when allowParallel -> (Parallel, call :: run) :: rest
        | Some Parallel, _ when allowParallel -> (Parallel, [ call ]) :: batches
        | (Some Parallel | Some Serial | None), _ -> (Serial, [ call ]) :: batches

    List.foldBack prepend calls []

let private extractText blocks =
    blocks
    |> List.choose (function
        | ContentBlock.Text text -> Some text
        | ContentBlock.Opaque _ -> None)
    |> String.concat ""

let private idle newest =
    let window = snd (Context.window newest) |> List.skipWhile _.event.IsCompaction

    match List.tryHead window |> Option.map _.event with
    | Some(Event.Input _ | Event.ToolResult _) -> None
    | Some(Event.ModelTurn(TurnContent.FinalText blocks, _)) -> Some(Outcome.Finished(extractText blocks))
    | Some(Event.ModelTurn(TurnContent.Refused reason, _)) -> Some(Outcome.Failed reason)
    | Some(Event.ModelTurn(TurnContent.Truncated _, _)) -> Some(Outcome.Failed "Response truncated.")
    | Some(Event.Compaction _ | Event.Rewind _ | Event.ModelTurn(TurnContent.ToolCalls _, _))
    | None -> Some(Outcome.Finished "")

let private track (last, count) (call: ToolCall) output =
    if output.isError then
        let key = Some(call.name, call.args, output.content)
        key, (if key = last then count + 1 else 1)
    else
        None, 0

let private execute config tools append ct streak calls =
    task {
        let emit = config.ports.emitToolEvent
        let mutable stop = None
        let mutable errors = streak
        let mutable reset = false

        for _, batch in sliceBatches config.allowParallelTools tools calls do
            use slice = CancellationTokenSource.CreateLinkedTokenSource(ct: CancellationToken)

            let invoke (call: ToolCall) =
                task {
                    if stop.IsSome || slice.IsCancellationRequested then
                        return call, None
                    else
                        let error text =
                            call, Some(ToolExecution.Replied(errorOutput text))

                        emit (ToolEvent.Started call)

                        try
                            match Map.tryFind call.name tools with
                            | None -> return error $"Unknown tool '{call.name}'"
                            | Some tool ->
                                let! reply = invokeTool tool call.id call.args slice.Token

                                match reply with
                                | ToolExecution.Replied _ -> ()
                                | ToolExecution.NeedsUser _ -> slice.Cancel()

                                return call, Some reply
                        with
                        | :? OperationCanceledException when slice.IsCancellationRequested ->
                            return error "[Interrupted]"
                        | ex ->
                            slice.Cancel()
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
                            return call, None
                }

            let! settled = batch |> List.map invoke |> Task.WhenAll

            for call, reply in settled do
                let output =
                    match reply with
                    | None -> errorOutput "[Skipped]"
                    | Some(ToolExecution.Replied output) -> output
                    | Some(ToolExecution.NeedsUser prompt) ->
                        if stop.IsNone then
                            stop <- Some(Outcome.NeedsUser prompt)

                        errorOutput $"[NeedsUser] {prompt}"

                let result = { callId = call.id; output = output }
                do! append (Event.ToolResult result)

                if reply.IsSome then
                    emit (ToolEvent.Finished result)

                errors <- track errors call output
                reset <- reset || snd errors = 3

        if ct.IsCancellationRequested then
            stop <- Some Outcome.Cancelled

        if stop.IsNone && reset then
            do! append (Event.Input(Notice, "The same tool failed three times. Change strategy before retrying.", []))

        return stop, errors
    }

// Summarize only the resolved prefix. A failed estimate must never consume a pending prompt.
let private inferStep config specs append newest (ct: CancellationToken) =
    task {
        let ports = config.ports
        let original, active = Context.window newest
        let mutable summary = original
        let mutable window = List.skipWhile _.event.IsCompaction active
        let render = Context.render config.systemPrefix

        let estimate anchored summary entries =
            ports.estimate anchored summary entries specs

        let ctx = render summary window
        let before = estimate true summary window

        let cuts =
            lazy
                (History.settled false (List.rev window)
                 |> List.takeWhile (fun n -> n < window.Head.seq))

        let mutable through = 0L
        let mutable drops = 0

        let remaining n =
            List.takeWhile (fun e -> e.seq > n) window

        let prefix n =
            List.skipWhile (fun e -> e.seq > n) window

        // Charge only the resolved suffix against the recent-work budget.
        let chooseCut threshold candidates =
            let recent = List.rev candidates |> List.truncate 4
            let pending = estimate false None (remaining recent.Head)

            recent
            |> List.rev
            |> List.find (fun n -> n = recent.Head || estimate false None (remaining n) - pending <= threshold / 4L)

        let candidates () =
            cuts.Value |> List.skipWhile (fun n -> n <= through)

        let commit n text usage =
            task {
                do! append (Event.Compaction(n, text, usage))
                through <- n
                window <- remaining n
                summary <- Some text
                return Ok(render summary window)
            }

        let drop msg =
            task {
                ct.ThrowIfCancellationRequested()
                // Leave complete rounds for later retries and never consume the unresolved tail.
                match candidates () with
                | [] -> return Error(InferError.ContextLimit msg)
                | _ :: _ as available ->
                    let count = available.Length
                    let reserve = 2 - drops

                    let skip =
                        if reserve = 0 then
                            count - 1
                        else
                            min ((count - 1) / 2) (max 0 (count - 1 - reserve))

                    let n = available[skip]

                    let text =
                        History.carryNote newest n "[Earlier turns omitted to fit the context limit.]"

                    drops <- drops + 1
                    return! commit n text None
            }

        let compact threshold forced available =
            task {
                ct.ThrowIfCancellationRequested()
                let n = chooseCut threshold available
                let! result = ports.summarize (render summary (prefix n)) specs ct

                match result with
                | Error(InferError.ContextLimit msg) -> return! drop msg
                | Error(InferError.CompactAndRetry _ | InferError.Other _ as err) -> return Error err
                | Ok(text, usage) ->
                    Option.iter ports.recordSpend usage
                    let text = History.carryNote newest n text

                    if estimate false (Some text) (remaining n) < estimate false summary window then
                        return! commit n text usage
                    elif forced then
                        return! drop "Fallback summary did not shrink the context."
                    else
                        return Ok ctx
            }

        let proactive = before > config.compactAtTokens && not cuts.Value.IsEmpty

        let! prepared =
            if proactive then
                compact config.compactAtTokens false cuts.Value
            else
                Task.FromResult(Ok ctx)

        let isExhausted () =
            match ports.budgetStatus () with
            | BudgetStatus.Exhausted -> true
            | BudgetStatus.Ok
            | BudgetStatus.SoftWarning _ -> false

        let request afterCompaction prepared =
            ct.ThrowIfCancellationRequested()

            match prepared with
            | Error err -> Task.FromResult(Some(Error err))
            | Ok _ when afterCompaction && isExhausted () -> Task.FromResult None
            | Ok ready ->
                task {
                    let! result = ports.infer ready specs ct
                    return Some result
                }

        let! first = request proactive prepared
        let mutable result = first
        let mutable retry = true
        let mutable fallbackCompactions = 0

        while retry && drops < 3 do
            match result with
            | Some(Error(InferError.CompactAndRetry threshold)) when fallbackCompactions < 3 ->
                fallbackCompactions <- fallbackCompactions + 1

                match candidates () with
                | [] ->
                    // Only the pinned fallback can tell whether the unresolved input fits.
                    let! next = request false (Ok(render summary window))
                    result <- next
                | available ->
                    let! reduced = compact threshold true available
                    let! next = request true reduced
                    result <- next
            | Some(Error(InferError.ContextLimit msg)) when not (candidates ()).IsEmpty ->
                let! reduced = drop msg
                let! next = request true reduced
                result <- next
            | Some(Error(InferError.CompactAndRetry _ | InferError.ContextLimit _ | InferError.Other _) | Ok _)
            | None -> retry <- false

        return result
    }

let run (config: LoopConfig) entries (ct: CancellationToken) =
    task {
        let ports = config.ports
        let specs = List.map toolSpec config.tools
        let tools = config.tools |> List.map (fun t -> (toolSpec t).name, t) |> Map.ofList

        if tools.Count <> specs.Length then
            invalidArg (nameof config) "Tool names must be unique."

        let mutable newest = History.newestFirst entries

        let append event =
            task {
                let! entry = ports.append event
                newest <- entry :: newest
            }

        let notice msg = append (Event.Input(Notice, msg, []))

        let drain mode =
            task {
                let inputs = ports.drainInputs mode

                for input in inputs do
                    do! append (Event.Input input)

                return not inputs.IsEmpty
            }

        for event in History.repairTail newest do
            do! append event

        let mutable outcome = None
        let mutable steps, truncated, warned = 0, 0, false
        let mutable streak = None, 0

        let finishIfEmpty result =
            task {
                let! arrived = drain DrainMode.FinishIfEmpty

                if not arrived then
                    outcome <- Some result
            }

        try
            while outcome.IsNone && steps < config.maxSteps do
                ct.ThrowIfCancellationRequested()
                let budget = ports.budgetStatus ()

                match budget with
                | BudgetStatus.Exhausted -> outcome <- Some Outcome.Exhausted
                | (BudgetStatus.SoftWarning _ | BudgetStatus.Ok) ->
                    let! arrived = drain DrainMode.Continue

                    if not arrived then
                        match idle newest with
                        | Some result -> do! finishIfEmpty result
                        | None -> ()

                if outcome.IsNone then
                    match budget with
                    | BudgetStatus.SoftWarning msg when not warned ->
                        warned <- true
                        do! notice msg
                    | (BudgetStatus.SoftWarning _ | BudgetStatus.Ok | BudgetStatus.Exhausted) -> ()

                    steps <- steps + 1

                    match! inferStep config specs append newest ct with
                    | None -> outcome <- Some Outcome.Exhausted
                    | Some(Error(InferError.CompactAndRetry _)) ->
                        outcome <- Some(Outcome.Failed "Fallback compaction limit exceeded.")
                    | Some(Error(InferError.ContextLimit msg | InferError.Other msg)) ->
                        outcome <- Some(Outcome.Failed msg)
                    | Some(Ok(turn, usage)) ->
                        Option.iter ports.recordSpend usage
                        let model = Event.ModelTurn(turn, usage)

                        match turn with
                        | TurnContent.ToolCalls blocks ->
                            let calls = History.calls blocks
                            let ids = HashSet<string>()

                            let invalid c =
                                String.IsNullOrWhiteSpace c.id || not (ids.Add c.id)

                            if calls.IsEmpty || List.exists invalid calls then
                                outcome <- Some(Outcome.Failed "Tool calls require nonempty, unique IDs.")
                            else
                                do! append model
                                truncated <- 0
                                let! stop, errors = execute config tools append ct streak calls
                                streak <- errors
                                outcome <- stop
                        | TurnContent.Truncated _ ->
                            do! append model
                            truncated <- truncated + 1

                            if truncated > 2 then
                                outcome <- Some(Outcome.Failed "Response truncated.")
                            else
                                do! notice "Continue from where you stopped."
                        | TurnContent.Refused reason ->
                            do! append model
                            outcome <- Some(Outcome.Failed reason)
                        | TurnContent.FinalText blocks ->
                            do! append model
                            truncated <- 0
                            streak <- None, 0
                            do! finishIfEmpty (Outcome.Finished(extractText blocks))

            return Option.defaultValue Outcome.Exhausted outcome
        with :? OperationCanceledException when ct.IsCancellationRequested ->
            return Outcome.Cancelled
    }
