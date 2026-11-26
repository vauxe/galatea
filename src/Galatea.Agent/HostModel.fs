namespace Galatea.Agent

open System
open System.Threading
open System.Threading.Tasks

module internal HostModel =
    let private streamWith (config: HostConfig) (current: Session) emit request (cancellation: CancellationToken) =
        let model = config.model current.settings

        let rec attempt number (delays: TimeSpan list) =
            task {
                let! result = model.stream request emit cancellation

                match result, delays with
                | Error error, delay :: rest ->
                    match Loop.retryWait error delay with
                    | Some wait ->
                        config.publish (Event.Retry(current.id, number, wait, error.message))
                        do! Task.Delay(wait, cancellation)
                        return! attempt (number + 1) rest
                    | None -> return result
                | _ -> return result
            }

        attempt 1 config.retryDelays

    let stream (config: HostConfig) (current: Session) after request cancellation =
        let emit reasoning text =
            config.publish (Event.Delta(current.id, after, reasoning, text))

        streamWith config current emit request cancellation

    let compactionPrompt (config: HostConfig) (current: Session) text =
        { id = MessageId "compact"
          session = current.id
          parent = None
          at = config.clock ()
          body = MessageBody.Input(Source.Harness "compaction", [ Part.Text text ]) }

    let private summaryText (turn: AssistantTurn) =
        let text = Loop.textOf turn.parts

        if not turn.calls.IsEmpty then
            Error "The model requested tools while summarizing."
        elif turn.stop <> StopReason.Natural then
            Error "The model stopped before completing the summary."
        elif String.IsNullOrWhiteSpace text then
            Error "The model returned an empty summary."
        else
            Ok text

    let summarize config current prefixRequest summaryInput recordUsage (cancellation: CancellationToken) =
        let attempt request =
            task {
                cancellation.ThrowIfCancellationRequested()
                let! result = streamWith config current (fun _ _ -> ()) request cancellation

                result |> Result.iter (fun turn -> recordUsage turn.usage)
                cancellation.ThrowIfCancellationRequested()
                return result
            }

        let prompt = compactionPrompt config current "Write the summary now."

        let rec lean reductions messages =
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
                    let reduced =
                        match Context.selectMicrocompactCutoff messages with
                        | Some cutoff -> Some(Context.applyMicrocompact (Some cutoff) messages)
                        | None -> Context.trimForCompaction messages

                    match reduced with
                    | Some kept -> return! lean (reductions - 1) kept
                    | None -> return Error error.message
                | Error error -> return Error error.message
            }

        match prefixRequest with
        | None -> lean 2 summaryInput
        | Some request ->
            task {
                match! attempt request with
                | Ok turn ->
                    match summaryText turn with
                    | Ok text -> return Ok text
                    | Error _ -> return! lean 2 summaryInput
                | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started ->
                    return! lean 2 summaryInput
                | Error error -> return Error error.message
            }
