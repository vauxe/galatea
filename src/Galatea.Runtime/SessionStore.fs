namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module SessionStore =
    type Store with
        member this.AdmitMessage(limits, admission: MessageAdmission) =
            this.Transact(fun transaction ->
                if
                    String.IsNullOrWhiteSpace admission.requestId
                    || String.IsNullOrWhiteSpace admission.selector
                then
                    invalidOp "Request identity and Session selector are required."

                Admission.message limits admission.source (AgentContent.content admission.content)
                |> Database.require
                |> ignore

                let sessionId =
                    SessionId.derive [ admission.source.principal; admission.source.channel; admission.selector ]
                    |> Database.require

                let inputId =
                    InputId.derive [ admission.source.principal; admission.source.channel; admission.requestId ]
                    |> Database.require

                let meaning =
                    Canonical.fields
                        [ Serialization.encode admission.source |> Convert.ToBase64String
                          admission.selector
                          Canonical.optional admission.requestedWorkdir
                          Serialization.encode admission.content |> Convert.ToBase64String ]
                    |> Utf8.encode
                    |> ContentDigest.compute Int64.MaxValue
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
                | Some(input, savedMeaning) ->
                    if savedMeaning <> meaning || input.session <> sessionId then
                        invalidOp "Request identity was reused for different content or a different target."

                    { input = input.id
                      session = input.session
                      position = input.position
                      duplicate = true }
                | None ->
                    let pending =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0;"
                            [ "@session", box (SessionId.toText sessionId) ]
                        |> unbox<int64>

                    if pending >= int64 transaction.limits.maxPendingInputs then
                        invalidOp "Pending Input capacity is full."

                    match sessionIn transaction sessionId with
                    | Some _ when (controlsIn transaction sessionId).ended -> invalidOp "Session has ended."
                    | Some _ when admission.requestedWorkdir.IsSome ->
                        invalidOp "workdir is accepted only when creating a Session."
                    | Some _ -> ()
                    | None ->
                        let active =
                            query transaction "SELECT controls FROM sessions;" [] (fun reader ->
                                Serialization.decode<ControlState> (reader.GetFieldValue<byte[]> 0))
                            |> List.filter (fun control -> not control.ended)

                        if active.Length >= transaction.limits.maxRootSessions then
                            invalidOp "Root Session capacity is full."

                        let session =
                            { id = sessionId
                              principal = admission.source.principal
                              channel = admission.source.channel
                              selector = admission.selector
                              binding = admission.binding }

                        execute
                            transaction
                            "INSERT INTO sessions(id, principal, channel, selector, controls, payload) VALUES (@id, @principal, @channel, @selector, @controls, @payload);"
                            [ "@id", box (SessionId.toText sessionId)
                              "@principal", box session.principal
                              "@channel", box session.channel
                              "@selector", box session.selector
                              "@controls", Database.blob ControlState.initial
                              "@payload", Database.blob session ]
                        |> ignore

                    let input =
                        { id = inputId
                          session = sessionId
                          position = nextPosition transaction
                          source = admission.source
                          kind = InputKind.Message
                          content = admission.content }

                    appendInput transaction input meaning

                    { input = input.id
                      session = input.session
                      position = input.position
                      duplicate = false })

        member this.Session(id) =
            this.Transact(fun transaction -> sessionIn transaction id)

        member this.Sessions() =
            this.Transact(fun transaction ->
                query transaction "SELECT payload FROM sessions WHERE ended = 0 ORDER BY id;" [] (fun reader ->
                    Serialization.decode<Session> (reader.GetFieldValue<byte[]> 0)))

        member this.PauseBudget(session) =
            this.Transact(fun transaction ->
                let controls = controlsIn transaction session
                saveControls transaction session { controls with budgetPaused = true })

        member this.PauseContext(limits, session, detail) =
            this.Transact(fun transaction ->
                let controls = controlsIn transaction session
                saveControls transaction session { controls with paused = true }
                let position = nextPosition transaction
                let body = content limits detail

                let input =
                    { id =
                        InputId.derive [ "context-problem"; SessionId.toText session; string position ]
                        |> Database.require
                      session = session
                      position = position
                      source =
                        { principal = "runtime"
                          channel = "context"
                          origin = InputOrigin.Runtime "context" }
                      kind = InputKind.Control
                      content = body }

                appendInput transaction input "runtime")

        member this.RefuseContextInput(limits, inputId) =
            this.Transact(fun transaction ->
                let input =
                    query
                        transaction
                        "SELECT payload FROM inputs WHERE id = @id AND consumed_by IS NULL AND retired = 0;"
                        [ "@id", box (InputId.toText inputId) ]
                        (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                    |> List.tryHead

                match input with
                | None -> None
                | Some input ->
                    if input.kind <> InputKind.Message then
                        invalidOp "Only an ordinary message can be refused for context size."

                    let session = sessionIn transaction input.session |> Option.get

                    let detail =
                        "Input "
                        + InputId.toText input.id
                        + " was refused because it cannot fit the context window. Shorten the message, put large text in a file, or increase the configured window."

                    let body = content limits detail

                    execute
                        transaction
                        "UPDATE inputs SET retired = 1 WHERE id = @id;"
                        [ "@id", box (InputId.toText input.id) ]
                    |> ignore

                    let notice =
                        { input with
                            id =
                                InputId.derive [ "context-refusal"; InputId.toText input.id ]
                                |> Database.require
                            position = nextPosition transaction
                            source =
                                { input.source with
                                    origin = InputOrigin.Runtime "context" }
                            kind = InputKind.Control
                            content = body }

                    appendInput transaction notice "context-refusal"
                    // The refusal is delivered to its source and remains recallable.
                    // It does not fill the next model request with administrative text.
                    execute
                        transaction
                        "UPDATE inputs SET retired = 1 WHERE id = @id;"
                        [ "@id", box (InputId.toText notice.id) ]
                    |> ignore

                    let reply =
                        { id = CallId.derive [ "context-refusal"; InputId.toText input.id ] |> Database.require
                          session = input.session
                          position = nextPosition transaction
                          parent = None
                          target = CallTarget.Reply body
                          binding = session.binding
                          adapterFingerprint = "reply:v1"
                          replayPolicy = ReplayPolicy.AtMostOnce
                          exclusionKey = Some("reply:" + SessionId.toText input.session) }

                    appendCall transaction reply
                    Some detail)

        member this.Controls(session) =
            this.Transact(fun transaction -> controlsIn transaction session)

        member this.SessionState(session) =
            this.Transact(fun transaction ->
                let controls = controlsIn transaction session

                let states =
                    query
                        transaction
                        "SELECT kind, state FROM calls WHERE session_id = @session AND state <> 'settled';"
                        [ "@session", box (SessionId.toText session) ]
                        (fun reader -> reader.GetString 0, reader.GetString 1)

                if controls.ended then
                    "ended"
                elif List.contains ("model", "blocked") states then
                    "blocked"
                elif controls.paused || controls.budgetPaused then
                    "paused"
                elif List.contains ("model", "running") states then
                    "running"
                else
                    let pending =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1;"
                            [ "@session", box (SessionId.toText session) ]
                        |> unbox<int64>

                    if pending > 0L || controls.compactRequested then
                        "runnable"
                    else
                        "idle")

        member this.PendingInputs(session) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 ORDER BY position;"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0)))

        member this.ApplyControl
            (contentLimits, sessionId, requestId, source: InputSource, control, now, ?isOperator: bool)
            =
            this.Transact(fun transaction ->
                let session =
                    sessionIn transaction sessionId
                    |> Option.defaultWith (fun () -> invalidOp "Session not found.")

                Admission.source source |> Database.require |> ignore

                if
                    not (defaultArg isOperator false)
                    && (source.channel <> session.channel || source.principal <> session.principal)
                then
                    invalidOp "Control source does not own this Session."

                let id =
                    InputId.derive [ source.principal; source.channel; requestId ]
                    |> Database.require

                let meaning =
                    Serialization.encode (sessionId, source, control)
                    |> ContentDigest.compute System.Int64.MaxValue
                    |> Database.require
                    |> ContentDigest.toText

                let existing =
                    query
                        transaction
                        "SELECT id, session_id, position, meaning_digest FROM inputs WHERE id = @id;"
                        [ "@id", box (InputId.toText id) ]
                        (fun reader ->
                            {| id = InputId.tryParse (reader.GetString 0) |> Database.require
                               session = SessionId.tryParse (reader.GetString 1) |> Database.require
                               position = reader.GetInt64 2 |},
                            reader.GetString 3)
                    |> List.tryHead

                match existing with
                | Some(input, digest) ->
                    if digest <> meaning then
                        invalidOp "Request identity was reused for a different control."

                    { input = input.id
                      session = input.session
                      position = input.position
                      duplicate = true }
                | None ->
                    let controls = controlsIn transaction sessionId

                    if controls.ended then
                        invalidOp "Session has ended."

                    let position = nextPosition transaction

                    let updated =
                        match control with
                        | SessionControl.Compact ->
                            { controls with
                                compactRequested = true }
                        | SessionControl.Pause -> { controls with paused = true }
                        | SessionControl.Resume ->
                            { controls with
                                paused = false
                                outputRepairs = 0 }
                        | SessionControl.Cancel ->
                            { controls with
                                cancelPosition = position
                                compactRequested = false }
                        | SessionControl.Close ->
                            { controls with
                                cancelPosition = position
                                ended = true
                                compactRequested = false }
                        | SessionControl.Budget amount ->
                            if amount < 0L || controls.budget |> Option.exists (fun prior -> amount < prior) then
                                invalidOp "Budget must be nonnegative and cannot decrease."

                            { controls with
                                budget = Some amount
                                budgetPaused = false }
                        | SessionControl.Bind binding ->
                            let active =
                                scalar
                                    transaction
                                    "SELECT COUNT(*) FROM calls WHERE session_id = @session AND kind = 'model' AND state = 'running';"
                                    [ "@session", box (SessionId.toText sessionId) ]
                                |> unbox<int64>

                            if active <> 0L then
                                invalidOp "Binding can change only between turns."

                            execute
                                transaction
                                "UPDATE sessions SET payload = @payload WHERE id = @id;"
                                [ "@id", box (SessionId.toText sessionId)
                                  "@payload", Database.blob { session with binding = binding } ]
                            |> ignore

                            controls

                    saveControls transaction sessionId updated

                    if updated.cancelPosition = position then
                        execute
                            transaction
                            "UPDATE deferred_results SET state = 'cancelled', payload = NULL WHERE session_id = @session AND state = 'pending';"
                            [ "@session", box (SessionId.toText sessionId) ]
                        |> ignore

                        execute
                            transaction
                            "DELETE FROM record_content WHERE record_kind = 'deferred' AND record_id IN (SELECT call_id FROM deferred_results WHERE session_id = @session AND state = 'cancelled');"
                            [ "@session", box (SessionId.toText sessionId) ]
                        |> ignore

                        execute
                            transaction
                            "UPDATE inputs SET retired = 1 WHERE session_id = @session AND consumed_by IS NULL;"
                            [ "@session", box (SessionId.toText sessionId) ]
                        |> ignore

                        let unstarted =
                            query
                                transaction
                                "SELECT payload, state FROM calls WHERE session_id = @session AND state IN ('admitted', 'blocked');"
                                [ "@session", box (SessionId.toText sessionId) ]
                                (fun reader ->
                                    Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1)

                        for call, state in unstarted do
                            if state = "admitted" then
                                let number =
                                    scalar
                                        transaction
                                        "SELECT COALESCE(MAX(number), 0) + 1 FROM attempts WHERE call_id = @id;"
                                        [ "@id", box (CallId.toText call.id) ]
                                    |> unbox<int64>

                                let attempt =
                                    { id =
                                        AttemptId.derive [ CallId.toText call.id; string (number: int64) ]
                                        |> Database.require
                                      call = call.id
                                      number = number
                                      position = nextPosition transaction
                                      kind = AttemptKind.Execute
                                      startedAt = now
                                      completedAt = Some now
                                      request = None
                                      usage = ModelUsage.unknown
                                      outcome =
                                        Some(
                                            CallOutcome.Refused(
                                                Problem.create (content contentLimits "Cancelled before dispatch.")
                                            )
                                        ) }

                                execute
                                    transaction
                                    "INSERT INTO attempts(id, call_id, number, position, completed, metadata, payload) VALUES (@id, @call, @number, @position, 1, @metadata, @payload);"
                                    [ "@id", box (AttemptId.toText attempt.id)
                                      "@call", box (CallId.toText call.id)
                                      "@number", box number
                                      "@position", box attempt.position
                                      "@metadata", attemptMetadata transaction attempt
                                      "@payload", Database.blob attempt ]
                                |> ignore

                                rememberAttemptContent transaction attempt

                            execute
                                transaction
                                "UPDATE calls SET state = 'settled' WHERE id = @id;"
                                [ "@id", box (CallId.toText call.id) ]
                            |> ignore

                    let input =
                        { id = id
                          session = sessionId
                          position = position
                          source = source
                          kind = InputKind.Control
                          content = content contentLimits (sprintf "%A" control) }

                    appendInput transaction input meaning

                    { input = id
                      session = sessionId
                      position = position
                      duplicate = false })
