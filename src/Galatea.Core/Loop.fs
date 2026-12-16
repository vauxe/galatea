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
        let summary, active = Context.window newest
        let window = List.skipWhile _.event.IsCompaction active
        let render = Context.render config.systemPrefix
        let estimate ctx = ports.estimate ctx specs
        let ctx = render summary window
        let before = estimate ctx

        let cuts =
            lazy
                (History.settled false (List.rev window)
                 |> List.takeWhile (fun n -> n < window.Head.seq))

        let mutable through = 0L

        let after n text =
            render (Some text) (List.takeWhile (fun e -> e.seq > n) window)

        let drop msg =
            task {
                ct.ThrowIfCancellationRequested()
                // Keep the current request intact and never separate a call from its results.
                let candidates = cuts.Value |> List.skipWhile (fun n -> n <= through)

                match candidates with
                | [] -> return Error(InferError.Other msg)
                | _ :: _ ->
                    let text = "[Earlier turns omitted to fit the context limit.]"
                    let half xs = List.skip ((List.length xs - 1) / 2) xs
                    let first = half candidates
                    let mutable n = first.Head

                    if not first.Tail.IsEmpty && estimate (after n text) > config.compactAtTokens then
                        n <- (half first.Tail).Head

                    do! append (Event.Compaction(n, text, None))
                    through <- n
                    return Ok(after n text)
            }

        let proactive = before > config.compactAtTokens && not cuts.Value.IsEmpty

        let! prepared =
            task {
                if not proactive then
                    return Ok ctx
                else
                    let n = List.last cuts.Value
                    let prefix = render summary (List.skipWhile (fun e -> e.seq > n) window)
                    let! result = ports.summarize prefix specs ct

                    match result with
                    | Error(InferError.ContextLimit msg) -> return! drop msg
                    | Error(InferError.Other msg) -> return Error(InferError.Other msg)
                    | Ok(text, usage) ->
                        Option.iter ports.recordSpend usage
                        let smaller = after n text

                        if estimate smaller < before then
                            do! append (Event.Compaction(n, text, usage))
                            through <- n
                            return Ok smaller
                        else
                            return Ok ctx
            }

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

        match! request proactive prepared with
        | Some(Error(InferError.ContextLimit msg)) ->
            let! reduced = drop msg
            return! request true reduced
        | Some(Error(InferError.Other _) | Ok _)
        | None as result -> return result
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
