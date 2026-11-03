namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module CompactionStore =
    type Store with
        member this.CompactionRequest
            (request: TurnRequest, historyLength: int, window: int64, summaryBytes: int64, limits)
            =
            this.Transact(fun transaction ->
                if
                    historyLength < 0
                    || historyLength > request.conversation.Length
                    || summaryBytes <= 0L
                then
                    Dispatch.reject "Compaction bounds are invalid."

                let history = request.conversation |> List.take historyLength

                let candidates =
                    query
                        transaction
                        "SELECT position, item_count FROM context_cuts WHERE session_id = @session AND item_count <= @length ORDER BY item_count DESC;"
                        [ "@session", box (SessionId.toText request.session)
                          "@length", box historyLength ]
                        (fun reader -> reader.GetInt64 0, reader.GetInt32 1)

                candidates
                |> List.tryHead
                |> Option.map (fun (position, count) ->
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
                        content
                            limits
                            (Context.instruction
                             + $" Keep the summary within %d{summaryBytes} UTF-8 bytes."
                             + " Preserve relevant source identities from this zero-based item index for later open(entry_id) reads.\n"
                             + sources)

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
                          originalTokens = originalTokens
                          remainingTokens = Context.estimate request - originalTokens
                          windowTokens = window }

                    let compact =
                        { request with
                            purpose = ModelPurpose.Compact cut
                            prefix = prefix
                            prefixDigest =
                                Serialization.encode prefix |> ContentDigest.compute |> ContentDigest.toText
                            conversation = covered
                            envelopes = []
                            tools = []
                            inputs = [] }

                    if not (Context.closed covered) then
                        Dispatch.reject "The compaction boundary splits a native tool exchange."

                    if Context.estimate compact + transaction.limits.maxOutputTokens > window then
                        Dispatch.reject
                            "The eligible history prefix exceeds the summary model context window. Previous context remains selected."

                    compact))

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

        member this.CompleteCompaction
            (limits, summaryBytes: int64, observationId, outcome: CallOutcome<TurnResponse>, now)
            =
            this.Transact(fun transaction ->
                let observation = observationIn transaction observationId

                let record =
                    observation.request
                    |> Option.defaultWith (fun () -> Dispatch.reject "Compaction request is missing.")

                let call, _ = callIn transaction observation.id
                let cancelled = callCancelled transaction call

                let request =
                    if cancelled then
                        ModelRequestRecord.compose record [] []
                    else
                        SessionContext.compose transaction record

                let cut =
                    match request.purpose with
                    | ModelPurpose.Compact cut -> cut
                    | _ -> Dispatch.reject "Expected a compaction CallObservation."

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
                            elif String.IsNullOrWhiteSpace text || int64 (Utf8.byteCount text) > summaryBytes then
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

                if not cancelled then
                    saveControls
                        transaction
                        call.session
                        { controlsIn transaction call.session with
                            compactRequested = false }

                match summary with
                | None when not cancelled ->
                    fail "No valid bounded summary was returned. Resume after correcting the cause."
                | Some text when not cancelled ->
                    let header =
                        $"Conversation summary through position %d{cut.position}. This summary may omit details. Read available files and retained content when necessary.\n"

                    let body = content limits (header + text)

                    let source = InputSource.Call call.id

                    let history, envelopes = SessionContext.read transaction call.session
                    let retained = history |> List.skip cut.itemCount

                    let retainedEnvelopes =
                        SessionContext.retainedEnvelopes cut.itemCount history.Length envelopes

                    let rebuilt = TranscriptItem.Input(source, body) :: retained

                    let rebuiltTokens =
                        Context.estimate
                            { request with
                                conversation = rebuilt
                                envelopes = retainedEnvelopes
                                inputs = [] }

                    if rebuiltTokens >= cut.originalTokens then
                        fail "The summary does not reduce the request."
                    elif
                        rebuiltTokens + cut.remainingTokens + transaction.limits.maxOutputTokens > cut.windowTokens
                    then
                        fail "The summarized request still exceeds the context window."
                    else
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

                        SessionContext.compact transaction call.session cut.itemCount input
                        // Rebuild current boundaries without rewriting original history.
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

                | _ -> ()

                completed)
