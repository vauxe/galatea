namespace Galatea.Agent

open System
open System.Threading
open System.Threading.Tasks

module internal HostModel =
    let stream (config: HostConfig) (current: Session) after request (cancellation: CancellationToken) =
        let model = config.model current.settings

        let rec attempt number (delays: TimeSpan list) =
            task {
                let! result =
                    model.stream
                        request
                        (fun reasoning text -> config.publish (Event.Delta(current.id, after, reasoning, text)))
                        cancellation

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

    let summarize
        config
        (current: Session)
        after
        cutoff
        (summaryInput: Message list)
        (cancellation: CancellationToken)
        =
        let prompt =
            { id = MessageId "compact"
              session = current.id
              parent = None
              at = config.clock ()
              body = MessageBody.Input(Source.Harness "compaction", [ Part.Text "Write the summary now." ]) }

        let rec summarize retries cutoff messages =
            task {
                cancellation.ThrowIfCancellationRequested()

                let request =
                    Context.build current.settings Loop.compactionInstructions [] (messages @ [ prompt ])

                match! stream config current after request cancellation with
                | Error error when error.kind = ProviderErrorKind.ContextLimit && not error.started && retries > 0 ->
                    match cutoff with
                    | Some _ -> return! summarize (retries - 1) None (Context.applyMicrocompact cutoff messages)
                    | None ->
                        match Context.trimForCompaction messages with
                        | Some kept -> return! summarize (retries - 1) None kept
                        | None -> return Error error
                | result -> return result
            }

        summarize 2 cutoff summaryInput
