namespace Galatea.Agent

open System
open System.Threading
open System.Threading.Tasks

module internal HostModel =
    let private streamWith
        charge
        (config: HostConfig)
        (current: Session)
        emit
        onRetry
        request
        (cancellation: CancellationToken)
        =
        let model = config.model current.settings

        let rec attempt number (delays: TimeSpan list) =
            task {
                let! result = charge (fun () -> model.stream request emit cancellation)

                match result, delays with
                | Error({ retryAfter = Some wait } as error), _ when
                    wait > Loop.retryBudget
                    && not error.started
                    && (error.kind = ProviderErrorKind.RateLimit
                        || error.kind = ProviderErrorKind.Unavailable)
                    ->
                    return
                        Error
                            { error with
                                message = $"%s{error.message} Automatic retry stopped. Retry after %s{wait.ToString()}."
                            }
                | Error error, delay :: rest ->
                    match Loop.jitteredRetryWait (Random.Shared.NextDouble()) error delay with
                    | Some wait ->
                        onRetry number wait error.message
                        do! Task.Delay(wait, cancellation)
                        return! attempt (number + 1) rest
                    | None -> return result
                | _ -> return result
            }

        attempt 1 config.retryDelays

    let private publishRetry (config: HostConfig) id number wait message =
        config.publish (Event.Retry(id, number, wait, message))

    let stream charge (config: HostConfig) (current: Session) after groupDelta request cancellation =
        let emit reasoning text =
            config.publish (Event.Delta(current.id, after, reasoning, text))

            if not reasoning then
                groupDelta text

        streamWith charge config current emit (publishRetry config current.id) request cancellation

    let compactionPrompt (config: HostConfig) (current: Session) text =
        {
            id = MessageId "compact"
            session = current.id
            parent = None
            at = config.clock ()
            body = MessageBody.Input(Source.System "compaction", [ Part.Text text ])
        }

    let private summaryText (turn: AssistantTurn) =
        let text = Loop.textOf turn.parts

        if not turn.calls.IsEmpty then
            Error "The model requested tools while summarizing."
        elif AssistantTurn.completion turn <> TurnCompletion.Natural then
            Error "The model stopped before completing the summary."
        elif String.IsNullOrWhiteSpace text then
            Error "The model returned an empty summary."
        else
            Ok text

    let withFocus focus prompt =
        focus
        |> Option.map (fun text -> prompt + "\n\nSummary focus: " + text)
        |> Option.defaultValue prompt

    let summarize charge config current focus prefixRequest summaryInput plan (cancellation: CancellationToken) =
        let attempt request =
            task {
                cancellation.ThrowIfCancellationRequested()

                let! result =
                    streamWith
                        charge
                        config
                        current
                        (fun _ _ -> ())
                        (publishRetry config current.id)
                        request
                        cancellation

                cancellation.ThrowIfCancellationRequested()
                return result
            }

        let prompt =
            compactionPrompt config current (withFocus focus "Write the summary now.")

        let rec lean reductions messages plan =
            task {
                let request =
                    Context.build current.settings Loop.compactionInstructions [] (messages @ [ prompt ])

                match! attempt request with
                | Ok turn -> return summaryText turn
                | Error error when
                    error.kind = ProviderErrorKind.ContextLimit
                    && not error.started
                    && reductions > 0
                    ->
                    match Context.selectMicrocompaction config.retainedResult plan messages with
                    | Some next ->
                        let kept = Context.applyMicrocompact (Some next) messages
                        return! lean (reductions - 1) kept (Some next)
                    | None ->
                        match Context.trimForCompaction messages with
                        | Some kept -> return! lean (reductions - 1) kept plan
                        | None -> return Error error.message
                | Error error -> return Error error.message
            }

        match prefixRequest with
        | None -> lean 2 summaryInput plan
        | Some request ->
            task {
                match! attempt request with
                | Ok turn ->
                    match summaryText turn with
                    | Ok text -> return Ok text
                    | Error _ -> return! lean 2 summaryInput plan
                | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                    return! lean 2 summaryInput plan
                | Error error -> return Error error.message
            }

    let sideQuestion
        charge
        (config: HostConfig)
        (current: Session)
        question
        view
        request
        (cancellation: CancellationToken)
        =
        task {
            let input =
                {
                    id = MessageId(Guid.NewGuid().ToString("N"))
                    session = current.id
                    parent = current.head
                    at = config.clock ()
                    body =
                        MessageBody.Input(
                            Source.User,
                            [
                                Part.Text(question + "\n\nAnswer this side question in text only. Do not call tools.")
                            ]
                        )
                }

            let request =
                { request with
                    messages = request.messages @ [ input ]
                }

            if
                Context.needsCompaction
                    (config.contextWindow current.settings)
                    (config.reservedOutput current.settings)
                    (Context.estimate view request)
            then
                return Error "The side question exceeds the Session context window."
            else
                let! reply =
                    streamWith charge config current (fun _ _ -> ()) (fun _ _ _ -> ()) request cancellation

                match reply with
                | Error error -> return Error error.message
                | Ok turn ->
                    cancellation.ThrowIfCancellationRequested()
                    let text = Loop.textOf turn.parts

                    if not turn.calls.IsEmpty then
                        return Error "The model requested tools for a text-only side question."
                    elif
                        AssistantTurn.completion turn <> TurnCompletion.Natural
                        || String.IsNullOrWhiteSpace text
                    then
                        return Error "The model returned an incomplete or empty side answer."
                    else
                        return Ok text
        }
