namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module RecoveryStore =
    type Store with
        member this.AbandonRunning(contentLimits, now) =
            this.Transact(fun transaction ->
                let attempts =
                    query
                        transaction
                        "SELECT payload FROM attempts WHERE completed = 0 ORDER BY position;"
                        []
                        (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))

                for attempt in attempts do
                    let call, _ = callIn transaction attempt.call
                    let controls = dispatchControlsIn transaction call.session
                    let cancelled = call.position < controls.cancelPosition || controls.ended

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

        member this.ClaimReconciliation(id, fingerprint, now) =
            this.Transact(fun transaction ->
                let call, state = callIn transaction id

                if state <> "blocked" || call.adapterFingerprint <> fingerprint then
                    invalidOp "Call cannot be reconciled with this binding."

                let prior =
                    query
                        transaction
                        "SELECT payload FROM attempts WHERE call_id = @id ORDER BY number DESC;"
                        [ "@id", box (CallId.toText id) ]
                        (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))

                if
                    prior
                    |> List.tryHead
                    |> Option.exists (fun attempt ->
                        attempt.kind = AttemptKind.Reconcile
                        && attempt.completedAt.IsSome
                        && (match attempt.outcome with
                            | Some(CallOutcome.Indeterminate problem) when
                                Problem.kind problem = ProblemKind.Interrupted
                                ->
                                false
                            | _ -> true))
                then
                    invalidOp "Reconciliation already returned an unknown result; new evidence is required."

                let interruptedChecks =
                    prior
                    |> List.takeWhile (fun attempt -> attempt.kind = AttemptKind.Reconcile)
                    |> List.length

                if interruptedChecks >= transaction.limits.maxAttempts then
                    invalidOp "Reconciliation was repeatedly interrupted; new evidence is required."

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
                      "@payload", Database.blob attempt ]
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
                    |> Option.defaultWith (fun () -> invalidOp "Call not found.")

                let session =
                    sessionIn transaction sessionId
                    |> Option.defaultWith (fun () -> invalidOp "Session not found.")

                Admission.source source |> Database.require |> ignore

                if
                    not (defaultArg isOperator false)
                    && (source.channel <> session.channel || source.principal <> session.principal)
                then
                    invalidOp "Source cannot resolve this Call."

                let inputId =
                    InputId.derive [ source.principal; source.channel; requestId ]
                    |> Database.require

                let meaning =
                    Serialization.encode (id, source, resolution)
                    |> ContentDigest.compute System.Int64.MaxValue
                    |> Database.require
                    |> ContentDigest.toText

                let existing =
                    query
                        transaction
                        "SELECT id, session_id, position, meaning_digest FROM inputs WHERE id = @id;"
                        [ "@id", box (InputId.toText inputId) ]
                        (fun reader ->
                            {| id = InputId.tryParse (reader.GetString 0) |> Database.require
                               session = SessionId.tryParse (reader.GetString 1) |> Database.require
                               position = reader.GetInt64 2 |},
                            reader.GetString 3)
                    |> List.tryHead

                match existing with
                | Some(input, digest) ->
                    if digest <> meaning then
                        invalidOp "Request identity was reused for different evidence."

                    { input = input.id
                      session = input.session
                      position = input.position
                      duplicate = true }
                | None ->
                    let call, state = callIn transaction id

                    if state <> "blocked" then
                        invalidOp "Only a blocked Call accepts resolution."

                    let evidence =
                        match resolution with
                        | BlockedCallResolution.Retry problem
                        | BlockedCallResolution.Failed problem -> Problem.detail problem
                        | BlockedCallResolution.Returned value ->
                            value
                            |> Option.defaultWith (fun () -> invalidOp "Resolution requires result evidence.")

                    Admission.message contentLimits source (AgentContent.content evidence)
                    |> Database.require
                    |> ignore

                    if
                        AgentContent.content evidence
                        |> List.forall (function
                            | ContentPart.Text text -> System.String.IsNullOrWhiteSpace(ExactText.value text)
                            | _ -> false)
                    then
                        invalidOp "Resolution requires nonempty evidence."

                    if call.target = CallTarget.Model then
                        match resolution with
                        | BlockedCallResolution.Returned _ -> invalidOp "A model Call cannot be resolved as Returned."
                        | _ -> ()

                    let prior =
                        query
                            transaction
                            "SELECT payload FROM attempts WHERE call_id = @id ORDER BY number DESC;"
                            [ "@id", box (CallId.toText id) ]
                            (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))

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
                            CallOutcome.Returned(AttemptOutput.Content value), "settled"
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
                          "@payload", Database.blob attempt ]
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
                        | CallTarget.Tool(_, Some providerCallId) ->
                            let initial =
                                scalar
                                    transaction
                                    "SELECT initial_result FROM calls WHERE id = @id;"
                                    [ "@id", box (CallId.toText id) ]
                                |> unbox<int64>

                            let kind, suffix =
                                if initial = 0L then
                                    InputKind.ToolResult providerCallId, "initial"
                                else
                                    InputKind.Completion, "resolution:" + string (number: int64)

                            derivedInput transaction call.session id suffix kind evidence |> ignore

                            execute
                                transaction
                                "UPDATE calls SET initial_result = 1 WHERE id = @id;"
                                [ "@id", box (CallId.toText id) ]
                            |> ignore
                        | CallTarget.Tool(_, None)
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
                    && call.position >= controls.cancelPosition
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
                            (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))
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
