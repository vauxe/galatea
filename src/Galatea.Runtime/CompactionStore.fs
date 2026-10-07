namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module CompactionStore =
    type Store with
        member this.CompactionRequest
            (request: TurnRequest, historyLength: int, window: int64, keepRecent: int, limits)
            =
            this.Transact(fun transaction ->
                if
                    historyLength < 0
                    || historyLength > request.conversation.Length
                    || keepRecent < 0
                then
                    Dispatch.reject "Compaction bounds are invalid."

                let history = request.conversation |> List.take historyLength

                let results =
                    request.inputs
                    |> List.choose (fun id ->
                        query
                            transaction
                            "SELECT payload FROM inputs WHERE id = @id AND consumed_by IS NULL AND retired = 0;"
                            [ "@id", box (InputId.toText id) ]
                            (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                        |> List.tryHead)
                    |> List.filter (fun input ->
                        match input.kind with
                        | InputKind.ToolResult _
                        | InputKind.PendingResult _ -> true
                        | _ -> false)
                    |> List.sortBy _.position

                let closedHistory = Transcript.appendInputs history results

                let candidates =
                    query
                        transaction
                        "SELECT position, item_count FROM context_cuts WHERE session_id = @session AND item_count <= @length ORDER BY item_count DESC;"
                        [ "@session", box (SessionId.toText request.session)
                          "@length", box historyLength ]
                        (fun reader -> reader.GetInt64 0, reader.GetInt32 1)

                let candidates =
                    if not results.IsEmpty && Context.closed closedHistory then
                        ((results |> List.maxBy _.position).position, closedHistory.Length)
                        :: candidates
                    else
                        candidates

                let preferred, recent =
                    candidates |> List.splitAt (min keepRecent candidates.Length)

                let choices = recent @ List.rev preferred

                choices
                |> List.tryPick (fun (position, count) ->
                    let consumesResults = count > historyLength
                    let history = if consumesResults then closedHistory else history
                    let covered, retained = history |> List.splitAt count
                    let prefix = content limits Context.instruction

                    let retainedEnvelopes =
                        request.envelopes
                        |> List.choose (fun envelope ->
                            if
                                envelope.startIndex >= count
                                && envelope.startIndex <= history.Length
                                && envelope.itemCount > 0
                                && envelope.itemCount <= history.Length - envelope.startIndex
                            then
                                Some
                                    { envelope with
                                        startIndex = envelope.startIndex - count + 1
                                        predecessorsRemoved = count > 0 || envelope.predecessorsRemoved }
                            else
                                None)

                    // Prefix, declarations and Inputs outside the cut do not change.
                    // Compare the affected conversation under the same estimate as
                    // model dispatch, including replay that compaction discards.
                    let originalTokens =
                        Context.estimate
                            { request with
                                prefix = prefix
                                tools = []
                                conversation = history
                                inputs = [] }

                    let cut =
                        { position = position
                          itemCount = count
                          retained = retained
                          retainedEnvelopes = retainedEnvelopes
                          sourceModel = request.binding.model
                          originalTokens = originalTokens
                          retainedTurns =
                            candidates |> List.filter (fun (_, boundary) -> boundary > count) |> List.length }

                    let compact =
                        { request with
                            purpose = ModelPurpose.Compact cut
                            prefix = prefix
                            prefixDigest =
                                Serialization.encode prefix |> ContentDigest.compute |> ContentDigest.toText
                            conversation = covered
                            envelopes = []
                            tools = []
                            inputs = if consumesResults then results |> List.map _.id else [] }

                    if
                        Context.closed covered
                        && Context.estimate compact + transaction.limits.maxOutputTokens <= window
                    then
                        Some compact
                    else
                        None))

        member internal this.ClaimCompactionForDispatch
            (request: TurnRequest, fingerprint, now, ?expectedBinding: SessionBinding, ?expectedCancelPosition: int64)
            =
            this.TransactDispatch(fun transaction ->
                validateCancellation transaction request.session expectedCancelPosition
                validateBinding transaction request.session (defaultArg expectedBinding request.binding)

                match request.purpose with
                | ModelPurpose.Compact _ -> ()
                | _ -> Dispatch.reject "Expected a compaction request."

                if not request.inputs.IsEmpty then
                    validateTurnInputs transaction request

                let active =
                    scalar
                        transaction
                        "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state <> 'settled' AND context_wait = 0;"
                        [ "@session", box (SessionId.toText request.session) ]
                    |> unbox<int64>

                if active <> 0L then
                    Dispatch.reject "Session already has model work."

                let identity =
                    Serialization.encode request |> ContentDigest.compute |> ContentDigest.toText

                let call =
                    { id =
                        CallId.derive [ "compact"; SessionId.toText request.session; identity ]
                        |> Database.require
                      session = request.session
                      position = nextPosition transaction
                      parent =
                        query
                            transaction
                            "SELECT id FROM calls WHERE session_id = @session AND context_wait = 1 AND state = 'admitted';"
                            [ "@session", box (SessionId.toText request.session) ]
                            (fun reader -> CallId.tryParse (reader.GetString 0) |> Database.require)
                        |> List.tryHead
                      target = CallTarget.Model
                      binding = request.binding
                      adapterFingerprint = fingerprint
                      replayPolicy = ReplayPolicy.Repeatable
                      exclusionKey = Some("model:" + SessionId.toText request.session) }

                appendCall transaction call
                call, claimIn transaction call (Some request) now)

        member this.ClaimCompaction(request: TurnRequest, fingerprint, now, ?expectedBinding: SessionBinding) =
            this.ClaimCompactionForDispatch(request, fingerprint, now, ?expectedBinding = expectedBinding)
            |> Result.mapError DispatchError.message

        member this.LatestRequest(call) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM attempts WHERE call_id = @call AND purpose IS NOT NULL ORDER BY number DESC LIMIT 1;"
                    [ "@call", box (CallId.toText call) ]
                    (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
                |> List.tryPick _.request)

        member this.WaitingForContext(session) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT id FROM calls WHERE session_id = @session AND context_wait = 1 AND state = 'admitted';"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader -> CallId.tryParse (reader.GetString 0) |> Database.require)
                |> List.tryHead)

        member this.WaitForContext(call) =
            this.Transact(fun transaction ->
                execute
                    transaction
                    "UPDATE calls SET context_wait = 1 WHERE id = @id AND kind = 'model' AND state = 'admitted';"
                    [ "@id", box (CallId.toText call) ]
                |> ignore)

        member this.CompleteCompaction
            (limits, summaryBytes: int64, attemptId, outcome: CallOutcome<TurnResponse>, now)
            =
            this.Transact(fun transaction ->
                let attempt = attemptIn transaction attemptId

                let request =
                    attempt.request
                    |> Option.defaultWith (fun () -> Dispatch.reject "Compaction request is missing.")

                let cut =
                    match request.purpose with
                    | ModelPurpose.Compact cut -> cut
                    | _ -> Dispatch.reject "Expected a compaction Attempt."

                let call, _ = callIn transaction attempt.call
                let cancelled = callCancelled transaction call

                let summary =
                    match outcome with
                    | CallOutcome.Returned response when response.stopReason = StopReason.Natural ->
                        let texts =
                            response.items
                            |> List.choose (function
                                | ModelItem.Text body -> Some body
                                | _ -> None)

                        let parts = texts |> List.collect AgentContent.parts

                        if texts.Length <> response.items.Length || parts.IsEmpty then
                            None
                        else
                            let text =
                                parts
                                |> List.choose (function
                                    | ContentPart.Text text -> Some(ExactText.value text)
                                    | _ -> None)
                                |> String.concat "\n"

                            if
                                parts
                                |> List.exists (function
                                    | ContentPart.Text _ -> false
                                    | _ -> true)
                            then
                                None
                            elif String.IsNullOrWhiteSpace text || int64 (Utf8.byteCount text) > summaryBytes then
                                None
                            else
                                Some text
                    | _ -> None

                let exhausted = executionCount transaction call.id >= transaction.limits.maxAttempts

                let tooLarge =
                    match outcome with
                    | CallOutcome.Refused problem -> problem.kind = ProblemKind.TooLarge
                    | _ -> false

                let terminal = cancelled || summary.IsSome || exhausted || tooLarge

                let recorded =
                    match outcome with
                    | CallOutcome.Returned response -> CallOutcome.Returned(AttemptOutput.Model response)
                    | CallOutcome.Refused problem -> CallOutcome.Refused problem
                    | CallOutcome.Failed problem -> CallOutcome.Failed problem
                    | CallOutcome.Indeterminate problem -> CallOutcome.Indeterminate problem
                    | CallOutcome.RetryAt(at, problem) -> CallOutcome.RetryAt(at, problem)

                let _, completed =
                    completeIn transaction attemptId recorded (if terminal then "settled" else "admitted") now

                match outcome with
                | CallOutcome.RetryAt(Instant due, _) when not terminal ->
                    execute
                        transaction
                        "UPDATE calls SET eligible_at = @due WHERE id = @id;"
                        [ "@due", box due; "@id", box (CallId.toText call.id) ]
                    |> ignore
                | _ -> ()

                if terminal && not cancelled then
                    saveControls
                        transaction
                        call.session
                        { controlsIn transaction call.session with
                            compactRequested = false }

                    let header =
                        $"Conversation summary through position %d{cut.position}. Kept %d{cut.retainedTurns} recent turns. Earlier records remain available through recall; this summary may omit details.\n"

                    let text =
                        summary
                        |> Option.defaultValue
                            "Model summary unavailable. Use recall for the covered conversation. No decisions or outcomes have been reconstructed. Pending work and new inputs remain in the runtime records."

                    let body = content limits (header + text)

                    let source =
                        { principal = "runtime"
                          channel = "context"
                          origin = InputOrigin.Call call.id }

                    let rebuilt = TranscriptItem.Input(source, body) :: cut.retained

                    let rebuiltTokens =
                        Context.estimate
                            { request with
                                binding =
                                    { request.binding with
                                        model = cut.sourceModel }
                                conversation = rebuilt
                                envelopes = cut.retainedEnvelopes
                                inputs = [] }

                    if rebuiltTokens >= cut.originalTokens then
                        execute
                            transaction
                            "UPDATE calls SET state = 'blocked' WHERE id = @id;"
                            [ "@id", box (CallId.toText call.id) ]
                        |> ignore
                    else
                        let mutable consumedUseful = false

                        for id in request.inputs do
                            consumedUseful <-
                                consumedUseful
                                || (scalar
                                        transaction
                                        "SELECT useful FROM inputs WHERE id = @id;"
                                        [ "@id", box (InputId.toText id) ]
                                    |> unbox<int64> = 1L)

                            let changed =
                                execute
                                    transaction
                                    "UPDATE inputs SET consumed_by = @call WHERE id = @id AND consumed_by IS NULL AND retired = 0;"
                                    [ "@call", box (CallId.toText call.id); "@id", box (InputId.toText id) ]

                            if changed <> 1 then
                                Dispatch.reject "Compaction result Input is no longer ready."

                        call.parent
                        |> Option.iter (fun parent ->
                            execute
                                transaction
                                "UPDATE calls SET context_wait = 0 WHERE id = @id;"
                                [ "@id", box (CallId.toText parent) ]
                            |> ignore)

                        let input =
                            derivedInput
                                transaction
                                call.session
                                call.id
                                "summary"
                                (InputKind.Summary cut.position)
                                body

                        execute
                            transaction
                            "UPDATE inputs SET consumed_by = @call WHERE id = @id;"
                            [ "@call", box (CallId.toText call.id); "@id", box (InputId.toText input.id) ]
                        |> ignore

                        if consumedUseful then
                            let useful =
                                scalar
                                    transaction
                                    "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1;"
                                    [ "@session", box (SessionId.toText call.session) ]
                                |> unbox<int64>

                            if useful = 0L then
                                derivedInput
                                    transaction
                                    call.session
                                    call.id
                                    "continue"
                                    InputKind.Continuation
                                    (content
                                        limits
                                        "The previous tool round is now covered by the summary. Continue the task.")
                                |> ignore

                        execute
                            transaction
                            "UPDATE attempts SET context_committed = 1 WHERE id = @id;"
                            [ "@id", box (AttemptId.toText attemptId) ]
                        |> ignore
                        // This table is a projection of retained round boundaries. Rebuild it
                        // after the cut; the ledger and old requests remain unchanged.
                        let retainedCuts =
                            query
                                transaction
                                "SELECT position, item_count FROM context_cuts WHERE session_id = @session AND item_count > @cut;"
                                [ "@session", box (SessionId.toText call.session); "@cut", box cut.itemCount ]
                                (fun reader -> reader.GetInt64 0, reader.GetInt32 1)

                        execute
                            transaction
                            "DELETE FROM context_cuts WHERE session_id = @session;"
                            [ "@session", box (SessionId.toText call.session) ]
                        |> ignore

                        for position, count in retainedCuts do
                            execute
                                transaction
                                "INSERT INTO context_cuts(session_id, position, item_count) VALUES (@session, @position, @count);"
                                [ "@session", box (SessionId.toText call.session)
                                  "@position", box position
                                  "@count", box (count - cut.itemCount + 1) ]
                            |> ignore

                completed)
