namespace Galatea.Runtime

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Microsoft.Data.Sqlite

module internal Diagnostics =

    let private fallback maximumBytes =
        let length = int (min 7L maximumBytes)
        String('x', length)

    let bound maximumBytes value =
        let source = if String.IsNullOrWhiteSpace value then "failure" else value

        match ExactText.tryCreate maximumBytes source with
        | Ok diagnostic when ExactText.utf8ByteLength diagnostic > 0L -> diagnostic
        | _ ->
            let truncated =
                try
                    let bytes = Utf8.encode source
                    let initial = min bytes.Length (int (min maximumBytes (int64 Int32.MaxValue)))

                    let rec decodePrefix length =
                        if length <= 0 then
                            fallback maximumBytes
                        else
                            try
                                Utf8.decode bytes[0 .. length - 1]
                            with :? Text.DecoderFallbackException ->
                                decodePrefix (length - 1)

                    decodePrefix initial
                with :? Text.EncoderFallbackException ->
                    fallback maximumBytes

            ExactText.tryCreate maximumBytes truncated
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not bound a runtime diagnostic: %A" failure))

    let fromException maximumBytes (failure: exn) =
        let message =
            if String.IsNullOrWhiteSpace failure.Message then
                failure.GetType().Name
            else
                failure.Message

        bound maximumBytes message

    let isAttemptTimeout (caller: CancellationToken) (attempt: CancellationToken) =
        not caller.IsCancellationRequested && attempt.IsCancellationRequested

module ReplyDispatcher =

    let private parseIdentity parse label value =
        parse value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored %s identity: %A" label failure))

    let private load limits agent actionId =
        use connection = Store.openConnection SqliteOpenMode.ReadOnly (agent |> Agent.store)
        use transaction = connection.BeginTransaction(true)
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT action_id, thread_id, content_id, history_position, destination_adapter, destination_channel, destination_principal, destination_assurance FROM actions WHERE action_id = @action_id AND intent_kind = 'reply' AND status IN ('recorded', 'authorized', 'open');"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            reader.Close()
            transaction.Commit()
            None
        else
            let storedAction = parseIdentity ActionId.tryParse "action" (reader.GetString(0))
            let thread = parseIdentity ThreadId.tryParse "thread" (reader.GetString(1))
            let contentId = reader.GetString(2)

            let sequence =
                HistoryPosition.tryCreate (reader.GetInt64(3))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid reply sequence: %A" failure))

            let principal =
                if reader.IsDBNull(6) then
                    None
                else
                    AuthenticatedPrincipal.tryCreate (reader.GetString(6)) (reader.GetString(7))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored reply principal: %A" failure))
                    |> Some

            let destination =
                EventSource.tryCreate (reader.GetString(4)) (reader.GetString(5)) principal
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored reply destination: %A" failure))

            if reader.Read() then
                invalidOp "reply dispatch selected more than one action"

            reader.Close()

            let contentLimits = limits |> LoopLimits.state |> StateLimits.content

            let content =
                Rows.loadContent connection transaction contentLimits contentId
                |> StateContent.tryCreate contentLimits
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored reply content: %A" failure))

            transaction.Commit()
            Some(ReplyDelivery.create storedAction thread sequence destination content)

    let private diagnosticContent limits value =
        let contentLimits = limits |> LoopLimits.state |> StateLimits.content

        [ AgentContent.Text(Diagnostics.bound (LoopLimits.maximumDiagnosticBytes limits) value) ]
        |> StateContent.tryCreate contentLimits
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid reply diagnostic content: %A" failure))

    let private deliveredContent limits =
        diagnosticContent limits "reply delivered"

    let private uncertain limits clock agent attempt message =
        let observation =
            InvocationObservation.tryCreate
                InvocationOutcome.Uncertain
                EffectSettlement.MayStillRun
                (diagnosticContent limits message)
                None
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid reply uncertainty: %A" failure))

        Operations.recordSilentInvocation
            (limits |> LoopLimits.state |> StateLimits.content)
            agent
            attempt
            observation
            None
            false
            (clock ())
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "reply uncertainty could not be recorded: %A" failure))

    let private delivered limits clock agent attempt =
        let observation =
            InvocationObservation.tryCreate
                InvocationOutcome.Returned
                EffectSettlement.ProvenStopped
                (deliveredContent limits)
                None
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid reply completion: %A" failure))

        Operations.recordSilentInvocation
            (limits |> LoopLimits.state |> StateLimits.content)
            agent
            attempt
            observation
            (Some ResourceUsage.zero)
            true
            (clock ())
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "reply completion could not be recorded: %A" failure))

    let private dispatch
        limits
        clock
        dispatcher
        (output: OutputAdapter)
        (cancellation: CancellationToken)
        delivery
        (attempt: ActionAttempt)
        =
        task {
            let agent = Dispatcher.agent dispatcher

            match Dispatcher.beginSend dispatcher (ActionAttempt.authorization attempt) with
            | Error failure ->
                uncertain limits clock agent attempt (sprintf "reply send rejected by dispatcher: %A" failure.reason)
                return ReplyDispatch.Uncertain(ReplyDelivery.id delivery)
            | Ok sendLease ->
                use _sendLease = sendLease

                use attemptCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource cancellation

                let maximumMilliseconds =
                    attempt
                    |> ActionAttempt.spec
                    |> _.resources
                    |> ActionResourceLimits.maximumAttemptMilliseconds

                let timeout = TimeSpan.FromMilliseconds(float maximumMilliseconds)
                attemptCancellation.CancelAfter timeout

                try
                    let deliveryTask =
                        OutputAdapter.deliver (OutputRequest.create attempt delivery) attemptCancellation.Token output

                    do! deliveryTask.WaitAsync(attemptCancellation.Token)

                    delivered limits clock agent attempt
                    return ReplyDispatch.Delivered(ReplyDelivery.id delivery)
                with failure ->
                    let message =
                        if Diagnostics.isAttemptTimeout cancellation attemptCancellation.Token then
                            "reply delivery exceeded its time limit"
                        else
                            ExactText.value (
                                Diagnostics.fromException (LoopLimits.maximumDiagnosticBytes limits) failure
                            )

                    uncertain limits clock agent attempt message
                    return ReplyDispatch.Uncertain(ReplyDelivery.id delivery)
        }

    let private start limits clock dispatcher output cancellation delivery =
        task {
            let agent = Dispatcher.agent dispatcher
            let actionId = ReplyDelivery.id delivery
            let contentLimits = limits |> LoopLimits.state |> StateLimits.content

            let state =
                Operations.openState contentLimits agent actionId
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "reply state could not be opened: %A" failure))

            match ActionState.latestAttempt state, ActionState.invocation state with
            | Some _, Some _ -> return ReplyDispatch.Uncertain actionId
            | Some attempt, None ->
                uncertain limits clock agent attempt "authorized reply delivery recovered without an observation"
                return ReplyDispatch.Uncertain actionId
            | None, _ ->
                let policy = OutputAdapter.policy output
                let binding = OutputPolicy.binding policy

                if
                    not (
                        String.Equals(
                            ActionBinding.adapter binding,
                            delivery |> ReplyDelivery.destination |> EventSource.adapter,
                            StringComparison.Ordinal
                        )
                    )
                then
                    return ReplyDispatch.Unsent actionId
                else
                    match
                        AuthorityGate.authorizeAction
                            contentLimits
                            dispatcher
                            actionId
                            (OutputPolicy.attemptSpec (clock ()) policy)
                    with
                    | Error _ -> return ReplyDispatch.Unsent actionId
                    | Ok record ->
                        return!
                            dispatch
                                limits
                                clock
                                dispatcher
                                output
                                cancellation
                                delivery
                                (ActionAttemptRecord.attempt record)
        }

    let deliverAction limits clock dispatcher output actionId cancellation : Task<ReplyDispatch> =
        task {
            match load limits (Dispatcher.agent dispatcher) actionId with
            | None -> return ReplyDispatch.NoReply
            | Some delivery -> return! start limits clock dispatcher output cancellation delivery
        }
