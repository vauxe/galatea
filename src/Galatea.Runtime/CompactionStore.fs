namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module CompactionStore =
    let private summaryContent limits text =
        ExactText.tryCreate limits.maxInlineUtf8Bytes text
        |> Result.bind (ContentPart.Text >> List.singleton >> AgentContent.tryCreate limits)
        |> Result.mapError _.Message
        |> Result.defaultWith Dispatch.reject

    type Store with
        member this.CompactionRequest(request: TurnRequest, cutoffLimit: int, window: int64, threshold: int64, limits) =
            this.Transact(fun transaction ->
                let historyLength = request.conversation.Length - request.inputs.Length

                if
                    cutoffLimit < 0
                    || cutoffLimit > historyLength
                    || threshold <= 0L
                    || window <= transaction.limits.maxOutputTokens
                then
                    Dispatch.reject "Compaction bounds are invalid."

                let history = request.conversation |> List.take historyLength

                let latest =
                    query
                        transaction
                        "SELECT position, item_count FROM context_cuts WHERE session_id = @session AND item_count <= @length ORDER BY item_count DESC LIMIT 1;"
                        [ "@session", box (SessionId.toText request.session)
                          "@length", box cutoffLimit ]
                        (fun reader -> reader.GetInt64 0, reader.GetInt32 1)

                match List.tryHead latest with
                | None -> None
                | Some(position, count) ->
                    let header = Context.summaryHeader position
                    let headerContent = summaryContent limits header

                    // Call identities have fixed width. This placeholder measures only
                    // attribution framing; it is never stored or sent to the model.
                    let source =
                        CallId.derive [ "summary-estimate" ]
                        |> Result.mapError _.Message
                        |> Database.require
                        |> InputSource.Call

                    let requiredTokens =
                        { request with
                            conversation =
                                TranscriptItem.Input(source, headerContent)
                                :: (request.conversation |> List.skip count)
                            envelopes = SessionContext.retainedEnvelopes count historyLength 1 request.envelopes }
                        |> Context.estimate

                    let originalTokens = Context.estimate request

                    let maxInputTokens =
                        min (window - transaction.limits.maxOutputTokens) (originalTokens - 1L)

                    let targetTokens = min threshold maxInputTokens

                    if requiredTokens >= maxInputTokens then
                        Dispatch.reject
                            "Required context leaves no room for a smaller summary. Previous context remains selected."

                    let covered = history |> List.take count

                    let sources =
                        query
                            transaction
                            "SELECT ordinal, input_id, observation_id FROM session_context WHERE session_id = @session AND ordinal < @count ORDER BY ordinal;"
                            [ "@session", box (SessionId.toText request.session); "@count", box count ]
                            (fun reader ->
                                let identity =
                                    if reader.IsDBNull 1 then
                                        reader.GetString 2
                                    else
                                        reader.GetString 1

                                sprintf "item %d: %s" (reader.GetInt32 0) identity)
                        |> String.concat "\n"

                    let prefix =
                        summaryContent
                            limits
                            (Context.instruction
                             + " Preserve relevant source identities from this zero-based item index for later open(entry_id) reads.\n"
                             + sources)

                    let cut =
                        { position = position
                          itemCount = count
                          originalTokens = originalTokens
                          requiredTokens = requiredTokens
                          maxInputTokens = maxInputTokens
                          targetTokens = targetTokens }

                    let compact =
                        { request with
                            purpose = ModelPurpose.Compact cut
                            prefix = prefix
                            prefixDigest = Serialization.encode prefix |> ContentDigest.compute |> ContentDigest.toText
                            conversation = covered
                            envelopes = []
                            tools = []
                            inputs = [] }

                    if not (Context.closed covered) then
                        Dispatch.reject "The compaction boundary splits a native tool exchange."

                    if Context.estimate compact + transaction.limits.maxOutputTokens > window then
                        Dispatch.reject
                            "The eligible history prefix exceeds the summary model context window. Previous context remains selected."

                    Some compact)

        member internal this.BeginCompactionForDispatch
            (request: TurnRequest, now, ?expectedBinding: SessionBinding, ?expectedCancelPosition: int64)
            =
            this.TransactDispatch(fun transaction ->
                validateCancellation transaction request.session expectedCancelPosition
                validateBinding transaction request.session (defaultArg expectedBinding request.binding)

                SessionContext.validateRequest transaction request

                match request.purpose with
                | ModelPurpose.Compact _ -> ()
                | _ -> Dispatch.reject "Expected a compaction request."

                if hasUnobservedToolResults transaction request.session then
                    Dispatch.reject "Tools still require initial results before compaction."

                if not request.inputs.IsEmpty then
                    Dispatch.reject "Compaction cannot consume pending inputs."

                let position = nextPosition transaction

                let call =
                    { id =
                        CallId.derive [ "compact"; SessionId.toText request.session; string (position: int64) ]
                        |> Result.mapError _.Message
                        |> Database.require
                      session = request.session
                      position = position
                      parent =
                        query
                            transaction
                            "SELECT id FROM calls WHERE session_id = @session AND context_wait = 1 AND state = 'settled';"
                            [ "@session", box (SessionId.toText request.session) ]
                            (fun reader ->
                                CallId.tryParse (reader.GetString 0)
                                |> Result.mapError _.Message
                                |> Database.require)
                        |> List.tryHead
                      target = CallTarget.Model
                      binding = request.binding
                      resources = CallResources.execution None }

                call, beginModelIn transaction call request now)

        member this.BeginCompaction(request: TurnRequest, now, ?expectedBinding: SessionBinding) =
            this.BeginCompactionForDispatch(request, now, ?expectedBinding = expectedBinding)
            |> Result.mapError DispatchError.message

        member this.WaitingForContext(session) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT id FROM calls WHERE session_id = @session AND context_wait = 1 AND state = 'settled';"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader ->
                        CallId.tryParse (reader.GetString 0)
                        |> Result.mapError _.Message
                        |> Database.require)
                |> List.tryHead)

        member this.CompleteCompaction(limits, observationId, outcome: CallOutcome<TurnResponse>, now) =
            this.Transact(fun transaction ->
                let observation = observationIn transaction observationId

                let record =
                    observation.request
                    |> Option.defaultWith (fun () -> Dispatch.reject "Compaction request is missing.")

                let call, _ = callIn transaction observation.id
                let cancelled = callCancelled transaction call

                let cut =
                    match record.purpose with
                    | ModelPurpose.Compact cut -> cut
                    | _ -> Dispatch.reject "Expected a compaction CallObservation."

                let activeRequest =
                    if cancelled then
                        None
                    else
                        Some(SessionContext.compose transaction record)

                let outcome = boundedModelOutcomeIn transaction limits observationId outcome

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
                            elif
                                String.IsNullOrWhiteSpace text
                                || int64 (Utf8.byteCount (Context.summaryHeader cut.position + text)) > limits.maxInlineUtf8Bytes
                            then
                                None
                            else
                                Some text
                    | _ -> None

                let recorded =
                    match outcome with
                    | CallOutcome.Returned response -> CallOutcome.Returned(InvocationOutput.Model response)
                    | CallOutcome.Refused problem -> CallOutcome.Refused problem
                    | CallOutcome.Failed problem -> CallOutcome.Failed problem
                    | CallOutcome.Indeterminate problem -> CallOutcome.Indeterminate problem

                let _, completed =
                    completeIn transaction observationId recorded CallState.Settled now

                let fail reason =
                    saveControls
                        transaction
                        call.session
                        { controlsIn transaction call.session with
                            paused = true
                            compactRequested = false }

                    derivedInput
                        transaction
                        call.session
                        call.id
                        "compaction-failed"
                        InputKind.Notice
                        (content limits ("Compaction failed. Previous context remains selected. " + reason))
                    |> ignore

                    None, Some reason

                if not cancelled then
                    saveControls
                        transaction
                        call.session
                        { controlsIn transaction call.session with
                            compactRequested = false }

                let installed, failure =
                    match summary, activeRequest with
                    | None, Some _ -> fail "No valid bounded summary was returned. Resume after correcting the cause."
                    | Some text, Some compact ->
                        let body = content limits (Context.summaryHeader cut.position + text)

                        let estimateSummary content =
                            TranscriptItem.Input(InputSource.Call call.id, content)
                            |> Context.estimateItem record.imageDetailPolicy

                        let header = summaryContent limits (Context.summaryHeader cut.position)

                        let requiredWithSummaryTokens =
                            cut.requiredTokens + estimateSummary body - estimateSummary header

                        if requiredWithSummaryTokens > cut.maxInputTokens then
                            fail "The summarized request does not shrink within the model input allowance."
                        else
                            // Use actual summary size. Preserve a contiguous suffix of complete
                            // user messages, so an older constraint never skips a newer correction.
                            let history = List.toArray compact.conversation

                            let rec retainUsers used selected =
                                function
                                | [] -> selected, used
                                | index :: rest ->
                                    let cost = Context.estimateItem compact.imageDetailPolicy history[index]

                                    if used + cost > cut.targetTokens then
                                        selected, used
                                    else
                                        retainUsers (used + cost) (index :: selected) rest

                            let retainedUsers, rebuiltTokens =
                                SessionContext.userMessageIndices transaction call.session cut.itemCount
                                |> List.rev
                                |> retainUsers requiredWithSummaryTokens []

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
                                "UPDATE entries SET consumed_by = @call WHERE id = @id;"
                                [ "@call", box (CallId.toText call.id); "@id", box (EntryId.toText input.id) ]
                            |> ignore

                            execute
                                transaction
                                "UPDATE observations SET context_committed = 1 WHERE id = @id;"
                                [ "@id", box (CallId.toText observationId) ]
                            |> ignore

                            // Keep the selected-history boundary independently of compacted context ordinals.
                            let historyCount =
                                scalar
                                    transaction
                                    (selectedHistorySql
                                     + """
                                    SELECT COALESCE(MAX(covered), 0) FROM (
                                        SELECT h.ordinal + 1 AS covered FROM session_context x JOIN session_history h
                                          ON h.session_id = x.session_id AND (h.input_id = x.input_id OR
                                             (h.observation_id = x.observation_id AND h.item_index = x.item_index))
                                        WHERE x.session_id = @session AND x.ordinal < @cut
                                        UNION ALL
                                        SELECT json_extract(i.metadata, '$.history_count') FROM session_context x JOIN entries i ON i.id = x.input_id
                                        WHERE x.session_id = @session AND x.ordinal < @cut AND i.kind = 'summary'
                                    );
                                    """)
                                    [ "@session", box (SessionId.toText call.session); "@cut", box cut.itemCount ]
                                |> unbox<int64>

                            execute
                                transaction
                                "UPDATE entries SET metadata = CAST(json_set(metadata, '$.history_count', @count) AS BLOB) WHERE id = @input;"
                                [ "@count", box historyCount; "@input", box (EntryId.toText input.id) ]
                            |> ignore

                            SessionContext.compact transaction call.session cut retainedUsers input
                            Some(rebuiltTokens, retainedUsers), None

                    | _ -> None, None

                let diagnostics =
                    {| status =
                        if cancelled then "cancelled"
                        elif installed.IsSome then "installed"
                        else "failed"
                       failure = failure
                       summary_utf8_bytes = summary |> Option.map Utf8.byteCount
                       estimated_input_tokens_after = installed |> Option.map fst
                       retained_user_items = installed |> Option.map (snd >> List.truncate 32)
                       retained_user_items_more =
                        installed |> Option.map (snd >> List.length >> (fun count -> count > 32))
                       retained_user_count = installed |> Option.map (snd >> List.length) |}
                    |> Serialization.encode
                    |> Utf8.decode

                execute
                    transaction
                    "UPDATE observations SET metadata = CAST(json_set(metadata, '$.compaction_result', json(@details)) AS BLOB) WHERE id = @id;"
                    [ "@id", box (CallId.toText observationId); "@details", box diagnostics ]
                |> ignore

                completed)
