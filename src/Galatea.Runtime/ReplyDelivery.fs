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

module ReplyDispatcher =

    type private DispatchStart =
        | Send of DispatcherOwner * int64
        | Pending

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
            let actionId = parseIdentity ActionId.tryParse "action" (reader.GetString(0))
            let threadId = parseIdentity ThreadId.tryParse "thread" (reader.GetString(1))
            let contentId = reader.GetString(2)

            let sequence =
                HistoryPosition.tryCreate (reader.GetInt64(3))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid reply sequence: %A" failure))

            if HistoryPosition.toInt64 sequence <= 0L then
                invalidOp "a reply sequence must be positive"

            let adapter = reader.GetString(4)
            let channel = reader.GetString(5)

            let principal =
                if reader.IsDBNull(6) then
                    None
                else
                    Some(reader.GetString(6))

            let assurance =
                if reader.IsDBNull(7) then
                    None
                else
                    Some(reader.GetString(7))

            if reader.Read() then
                invalidOp "reply dispatch selected more than one action"

            reader.Close()

            let authenticated =
                match principal, assurance with
                | None, None -> None
                | Some identity, Some proof ->
                    AuthenticatedPrincipal.tryCreate identity proof
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored reply principal: %A" failure))
                    |> Some
                | _ -> invalidOp "stored reply principal is incomplete"

            let destination =
                EventSource.tryCreate adapter channel authenticated
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored reply destination: %A" failure))

            let content =
                Rows.loadContent connection transaction (limits |> LoopLimits.state |> StateLimits.content) contentId
                |> StateContent.tryCreate (limits |> LoopLimits.state |> StateLimits.content)
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored reply content: %A" failure))

            transaction.Commit()
            Some(ReplyDelivery.create actionId threadId sequence destination content)

    let private markUncertainInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        completedAt
        actionId
        diagnostic
        =
        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE reply_delivery_attempts SET status = 'uncertain', completed_at = @completed_at, diagnostic = @diagnostic, diagnostic_utf8_bytes = @diagnostic_bytes WHERE action_id = @action_id AND status = 'authorized';"
                [ "@completed_at", box completedAt
                  "@diagnostic", box (ExactText.value diagnostic)
                  "@diagnostic_bytes", box (ExactText.utf8ByteLength diagnostic)
                  "@action_id", box actionId ]

        if updated <> 1 then
            invalidOp "authorized reply delivery uncertainty could not be recorded"

        let actionUpdated =
            Rows.execute
                connection
                transaction
                "UPDATE actions SET status = 'open' WHERE action_id = @action_id AND intent_kind = 'reply' AND status = 'authorized';"
                [ "@action_id", box actionId ]

        if actionUpdated <> 1 then
            invalidOp "uncertain reply action could not be kept open"

    let private authorize limits now dispatcher delivery =
        use authorizationLease =
            Dispatcher.beginAuthorization dispatcher
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "reply authorization was fenced: %A" failure.reason))

        let agent = Dispatcher.agent dispatcher

        use connection =
            Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

        use transaction = connection.BeginTransaction(false)
        let actionId = delivery |> ReplyDelivery.id |> ActionId.toText

        if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
            invalidOp "reply authorization lost the current dispatcher"

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT a.status, r.dispatcher_generation, r.dispatcher_owner, r.status FROM actions a LEFT JOIN reply_delivery_attempts r ON r.action_id = a.action_id WHERE a.action_id = @action_id AND a.intent_kind = 'reply';"

        Rows.parameter command "@action_id" actionId
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "reply action is missing"

        let actionStatus = reader.GetString(0)

        let attempt =
            if reader.IsDBNull(1) then
                None
            else
                let owner =
                    DispatcherOwner.tryCreate (reader.GetString(2))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "stored reply dispatcher owner is invalid: %A" failure))

                Some(reader.GetInt64(1), owner, reader.GetString(3))

        if reader.Read() then
            invalidOp "reply dispatch selected more than one action"

        reader.Close()

        match actionStatus, attempt with
        | "recorded", None ->
            let owner = Dispatcher.owner dispatcher
            let generation = Dispatcher.generation dispatcher
            let (Instant authorizedAt) = now

            Rows.execute
                connection
                transaction
                "INSERT INTO reply_delivery_attempts(action_id, dispatcher_generation, dispatcher_owner, authorized_at, status, completed_at, diagnostic, diagnostic_utf8_bytes) VALUES (@action_id, @dispatcher_generation, @dispatcher_owner, @authorized_at, 'authorized', NULL, NULL, NULL);"
                [ "@action_id", box actionId
                  "@dispatcher_generation", box generation
                  "@dispatcher_owner", box (DispatcherOwner.text owner)
                  "@authorized_at", box authorizedAt ]
            |> ignore

            let actionUpdated =
                Rows.execute
                    connection
                    transaction
                    "UPDATE actions SET status = 'authorized' WHERE action_id = @action_id AND intent_kind = 'reply' AND status = 'recorded';"
                    [ "@action_id", box actionId ]

            if actionUpdated <> 1 then
                invalidOp "reply action could not be authorized"

            transaction.Commit()
            Send(owner, generation)
        | "authorized", Some(_, _, "authorized") ->
            let (Instant completedAt) = now

            let diagnostic =
                Diagnostics.bound
                    (LoopLimits.maximumDiagnosticBytes limits)
                    "authorized reply delivery recovered without an observation"

            markUncertainInTransaction connection transaction completedAt actionId diagnostic
            transaction.Commit()
            Pending
        | "open", Some(_, _, "uncertain") ->
            transaction.Commit()
            Pending
        | _ -> invalidOp "stored reply action and delivery attempt are inconsistent"

    let private complete now agent delivery =
        use connection =
            Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

        use transaction = connection.BeginTransaction(false)
        let actionId = delivery |> ReplyDelivery.id |> ActionId.toText
        let (Instant completedAt) = now

        let attemptUpdated =
            Rows.execute
                connection
                transaction
                "UPDATE reply_delivery_attempts SET status = 'delivered', completed_at = @completed_at WHERE action_id = @action_id AND status = 'authorized';"
                [ "@completed_at", box completedAt; "@action_id", box actionId ]

        if attemptUpdated <> 1 then
            invalidOp "authorized reply delivery attempt could not be completed"

        let actionUpdated =
            Rows.execute
                connection
                transaction
                "UPDATE actions SET status = 'delivered' WHERE action_id = @action_id AND intent_kind = 'reply' AND status = 'authorized';"
                [ "@action_id", box actionId ]

        if actionUpdated <> 1 then
            invalidOp "delivered reply action could not be completed"

        CurrentInputs.removeOpenOperationInTransaction connection transaction (ReplyDelivery.id delivery)

        transaction.Commit()

    let private markUncertain now agent delivery diagnostic =
        use connection =
            Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

        use transaction = connection.BeginTransaction(false)
        let actionId = delivery |> ReplyDelivery.id |> ActionId.toText
        let (Instant completedAt) = now

        markUncertainInTransaction connection transaction completedAt actionId diagnostic
        transaction.Commit()

    let private dispatch limits clock dispatcher output cancellation delivery =
        task {
            let agent = Dispatcher.agent dispatcher

            match authorize limits (clock ()) dispatcher delivery with
            | Pending -> return ReplyDispatch.Pending(ReplyDelivery.id delivery)
            | Send(owner, generation) ->
                match Dispatcher.beginBoundSend dispatcher owner generation with
                | Error failure ->
                    let diagnostic =
                        Diagnostics.bound
                            (LoopLimits.maximumDiagnosticBytes limits)
                            (sprintf "reply send rejected by dispatcher: %A" failure.reason)

                    markUncertain (clock ()) agent delivery diagnostic
                    return ReplyDispatch.Pending(ReplyDelivery.id delivery)
                | Ok sendLease ->
                    use _sendLease = sendLease

                    try
                        do! OutputAdapter.deliver delivery cancellation output
                        complete (clock ()) agent delivery
                        return ReplyDispatch.Delivered(ReplyDelivery.id delivery)
                    with failure ->
                        let diagnostic =
                            Diagnostics.fromException (LoopLimits.maximumDiagnosticBytes limits) failure

                        markUncertain (clock ()) agent delivery diagnostic
                        return ReplyDispatch.Pending(ReplyDelivery.id delivery)
        }

    let deliverAction limits clock dispatcher output actionId cancellation : Task<ReplyDispatch> =
        task {
            let agent = Dispatcher.agent dispatcher

            match load limits agent actionId with
            | None -> return ReplyDispatch.NoReply
            | Some delivery -> return! dispatch limits clock dispatcher output cancellation delivery
        }
