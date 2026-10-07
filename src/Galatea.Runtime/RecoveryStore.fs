namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module RecoveryStore =
    let private reconciliationAttempts transaction id =
        query
            transaction
            "SELECT payload FROM attempts WHERE call_id = @id ORDER BY number DESC;"
            [ "@id", box (CallId.toText id) ]
            (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
        |> fun prior ->
            if
                prior
                |> List.tryHead
                |> Option.exists (fun attempt ->
                    attempt.kind = AttemptKind.Reconcile
                    && attempt.completedAt.IsSome
                    && (match attempt.outcome with
                        | Some(CallOutcome.Indeterminate problem) when problem.kind = ProblemKind.Interrupted -> false
                        | _ -> true))
            then
                Error "Reconciliation already returned an unknown result; new evidence is required."
            elif
                prior
                |> List.takeWhile (fun attempt -> attempt.kind = AttemptKind.Reconcile)
                |> List.length
                >= transaction.limits.maxAttempts
            then
                Error "Reconciliation was repeatedly interrupted; new evidence is required."
            else
                Ok prior

    type Store with
        member this.AbandonRunning(contentLimits, now) =
            this.Transact(fun transaction ->
                let attempts =
                    query
                        transaction
                        "SELECT payload FROM attempts WHERE completed = 0 ORDER BY position;"
                        []
                        (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))

                for attempt in attempts do
                    let call, _ = callIn transaction attempt.call

                    let cancelled = callCancelled transaction call

                    let state =
                        if cancelled && call.target = CallTarget.Model then
                            "settled"
                        else
                            "blocked"

                    completeIn
                        transaction
                        attempt.id
                        (CallOutcome.Indeterminate(
                            Problem.interrupted (
                                content contentLimits "Process stopped before the outcome was committed."
                            )
                        ))
                        state
                        now
                    |> ignore)

        member this.ReconciliationCalls(?session: SessionId) =
            this.Transact(fun transaction ->
                query
                    transaction
                    ("SELECT payload FROM calls WHERE state = 'blocked' AND kind = 'tool'"
                     + (if session.IsSome then " AND session_id = @session" else "")
                     + " ORDER BY position;")
                    (session
                     |> Option.map (fun id -> [ "@session", box (SessionId.toText id) ])
                     |> Option.defaultValue [])
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0))
                |> List.filter (fun call -> reconciliationAttempts transaction call.id |> Result.isOk))

        member this.ClaimReconciliation(id, fingerprint, now) =
            this.Transact(fun transaction ->
                let call, state = callIn transaction id

                if state <> "blocked" || call.adapterFingerprint <> fingerprint then
                    Dispatch.reject "Call cannot be reconciled with this binding."

                let prior =
                    reconciliationAttempts transaction id |> Result.defaultWith Dispatch.reject

                let number =
                    prior
                    |> List.tryHead
                    |> Option.map (fun attempt -> attempt.number + 1L)
                    |> Option.defaultValue 1L

                let attempt =
                    { id =
                        AttemptId.derive [ CallId.toText id; string (number: int64) ]
                        |> Database.require
                      call = id
                      number = number
                      position = nextPosition transaction
                      kind = AttemptKind.Reconcile
                      startedAt = now
                      completedAt = None
                      request = None
                      outcome = None
                      usage = ModelUsage.unknown }

                execute
                    transaction
                    "INSERT INTO attempts(id, call_id, number, position, completed, metadata, payload) VALUES (@id, @call, @number, @position, 0, @metadata, @payload);"
                    [ "@id", box (AttemptId.toText attempt.id)
                      "@call", box (CallId.toText id)
                      "@number", box number
                      "@position", box attempt.position
                      "@metadata", attemptMetadata transaction attempt
                      "@payload", encodeAttempt transaction attempt ]
                |> ignore

                recordAttemptEvidence transaction attempt

                execute
                    transaction
                    "UPDATE calls SET state = 'running' WHERE id = @id;"
                    [ "@id", box (CallId.toText id) ]
                |> ignore

                call, attempt)

        member this.Resolve(contentLimits, id, requestId, source: InputSource, resolution, now, ?isOperator: bool) =
            this.Transact(fun transaction ->
                let sessionId =
                    query
                        transaction
                        "SELECT session_id FROM calls WHERE id = @id;"
                        [ "@id", box (CallId.toText id) ]
                        (fun reader -> SessionId.tryParse (reader.GetString 0) |> Database.require)
                    |> List.tryHead
                    |> Option.defaultWith (fun () -> Dispatch.reject "Call not found.")

                let session =
                    sessionIn transaction sessionId
                    |> Option.defaultWith (fun () -> Dispatch.reject "Session not found.")

                Admission.source source |> Dispatch.require |> ignore

                if
                    not (defaultArg isOperator false)
                    && (source.channel <> session.channel || source.principal <> session.principal)
                then
                    Dispatch.reject "Source cannot resolve this Call."

                let inputId =
                    InputId.derive [ source.principal; source.channel; requestId ]
                    |> Database.require

                let meaning =
                    Serialization.encode (id, source, resolution)
                    |> ContentDigest.compute
                    |> ContentDigest.toText

                match
                    MessageReceipt.duplicateIn
                        transaction
                        inputId
                        meaning
                        None
                        "Request identity was reused for different evidence."
                with
                | Some receipt -> receipt
                | None ->
                    let call, state = callIn transaction id

                    if state <> "blocked" then
                        Dispatch.reject "Only a blocked Call accepts resolution."

                    let evidence =
                        match resolution with
                        | BlockedCallResolution.Retry problem
                        | BlockedCallResolution.Failed problem -> problem.detail
                        | BlockedCallResolution.Returned(ToolOutput.Content value) ->
                            value
                            |> Option.defaultWith (fun () -> Dispatch.reject "Resolution requires result evidence.")
                        | BlockedCallResolution.Returned(ToolOutput.Check report) ->
                            CheckResults.content (Some call.id) report

                    Admission.message contentLimits source (AgentContent.parts evidence)
                    |> Dispatch.require
                    |> ignore

                    if
                        AgentContent.parts evidence
                        |> List.forall (function
                            | ContentPart.Text text -> System.String.IsNullOrWhiteSpace(ExactText.value text)
                            | _ -> false)
                    then
                        Dispatch.reject "Resolution requires nonempty evidence."

                    if call.target = CallTarget.Model then
                        match resolution with
                        | BlockedCallResolution.Returned _ ->
                            Dispatch.reject "A model Call cannot be resolved as Returned."
                        | _ -> ()

                    let prior =
                        query
                            transaction
                            "SELECT payload FROM attempts WHERE call_id = @id ORDER BY number DESC;"
                            [ "@id", box (CallId.toText id) ]
                            (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))

                    let number =
                        prior
                        |> List.tryHead
                        |> Option.map (fun attempt -> attempt.number + 1L)
                        |> Option.defaultValue 1L

                    let input =
                        { id = inputId
                          session = call.session
                          position = nextPosition transaction
                          source = source
                          kind = InputKind.Control
                          content = evidence }

                    appendInput transaction input meaning

                    let outcome, state =
                        match resolution with
                        | BlockedCallResolution.Retry reason -> CallOutcome.RetryAt(now, reason), "admitted"
                        | BlockedCallResolution.Returned value ->
                            let output =
                                match value with
                                | ToolOutput.Content body -> AttemptOutput.Content body
                                | ToolOutput.Check report -> AttemptOutput.Check report

                            CallOutcome.Returned output, "settled"
                        | BlockedCallResolution.Failed reason -> CallOutcome.Failed reason, "settled"

                    let attempt =
                        { id =
                            AttemptId.derive [ CallId.toText id; string (number: int64) ]
                            |> Database.require
                          call = id
                          number = number
                          position = nextPosition transaction
                          kind = AttemptKind.Reconcile
                          startedAt = now
                          completedAt = Some now
                          request = None
                          outcome = Some outcome
                          usage = ModelUsage.unknown }

                    execute
                        transaction
                        "INSERT INTO attempts(id, call_id, number, position, completed, metadata, payload) VALUES (@id, @call, @number, @position, 1, @metadata, @payload);"
                        [ "@id", box (AttemptId.toText attempt.id)
                          "@call", box (CallId.toText id)
                          "@number", box number
                          "@position", box attempt.position
                          "@metadata", attemptMetadata transaction attempt
                          "@payload", encodeAttempt transaction attempt ]
                    |> ignore

                    recordAttemptEvidence transaction attempt

                    execute
                        transaction
                        "UPDATE calls SET state = @state, eligible_at = 0 WHERE id = @id;"
                        [ "@id", box (CallId.toText id); "@state", box state ]
                    |> ignore

                    if state = "settled" then
                        match call.target with
                        | CallTarget.Model ->
                            for request in prior |> List.choose _.request do
                                for input in request.inputs do
                                    execute
                                        transaction
                                        "UPDATE inputs SET consumed_by = CASE WHEN kind IN ('result', 'pending', 'presentation') THEN NULL ELSE @call END, useful = 0 WHERE id = @id AND consumed_by IS NULL;"
                                        [ "@call", box (CallId.toText id); "@id", box (InputId.toText input) ]
                                    |> ignore

                            derivedInput
                                transaction
                                call.session
                                id
                                ("resolution:" + string (number: int64))
                                InputKind.Continuation
                                evidence
                            |> ignore
                        | CallTarget.Tool _ ->
                            deliverToolResult
                                transaction
                                call
                                outcome
                                ("resolution:" + string (number: int64))
                                (match outcome with
                                 | CallOutcome.Returned(AttemptOutput.Check report) ->
                                     CheckResults.content (Some call.id) report
                                 | _ -> evidence)
                            |> ignore
                        | CallTarget.Reply _ -> ()

                    { input = input.id
                      session = input.session
                      position = input.position
                      duplicate = false })

        member this.ReopenRepeatable(id, fingerprint) =
            this.Transact(fun transaction ->
                let call, state = callIn transaction id

                let controls = dispatchControlsIn transaction call.session

                if
                    not controls.ended
                    && not (callCancelled transaction call)
                    && state = "blocked"
                    && call.replayPolicy = ReplayPolicy.Repeatable
                    && call.adapterFingerprint = fingerprint
                then
                    let attempts =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM attempts WHERE call_id = @id;"
                            [ "@id", box (CallId.toText id) ]
                        |> unbox<int64>

                    let latest =
                        query
                            transaction
                            "SELECT payload FROM attempts WHERE call_id = @id ORDER BY number DESC LIMIT 1;"
                            [ "@id", box (CallId.toText id) ]
                            (fun reader -> decodeAttempt transaction (reader.GetFieldValue<byte[]> 0))
                        |> List.tryHead

                    let unknown =
                        latest
                        |> Option.exists (fun attempt ->
                            match attempt.outcome with
                            | Some(CallOutcome.Indeterminate _)
                            | Some(CallOutcome.RetryAt _) -> true
                            | _ -> false)

                    if
                        unknown
                        && attempts > 0L
                        && executionCount transaction id < transaction.limits.maxAttempts
                    then
                        execute
                            transaction
                            "UPDATE calls SET state = 'admitted' WHERE id = @id;"
                            [ "@id", box (CallId.toText id) ]
                        |> ignore)
