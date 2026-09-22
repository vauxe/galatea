namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module SessionStore =
    let private messageIdentity (admission: MessageAdmission) attachments =
        let session =
            SessionId.derive [ admission.source.principal; admission.source.channel; admission.selector ]
            |> Database.require

        let input =
            InputId.derive [ admission.source.principal; admission.source.channel; admission.requestId ]
            |> Database.require

        let meaning =
            Canonical.fields
                [ Serialization.encode admission.source |> Convert.ToBase64String
                  admission.selector
                  Canonical.optional admission.requestedWorkdir
                  Serialization.encode admission.content |> Convert.ToBase64String
                  Canonical.fields attachments ]
            |> Utf8.encode
            |> ContentDigest.compute Int64.MaxValue
            |> Database.require
            |> ContentDigest.toText

        session, input, meaning

    let private receiptIn transaction sessionId inputId meaning =
        query
            transaction
            "SELECT session_id, position, meaning_digest FROM inputs WHERE id = @id;"
            [ "@id", box (InputId.toText inputId) ]
            (fun reader ->
                let session = SessionId.tryParse (reader.GetString 0) |> Database.require

                if reader.GetString 2 <> meaning || session <> sessionId then
                    invalidOp "Request identity was reused for different content or a different target."

                { input = inputId
                  session = session
                  position = reader.GetInt64 1
                  duplicate = true })
        |> List.tryHead

    type Store with
        member private this.AdmitPreparedMessage(limits, admission: MessageAdmission, sessionId, inputId, meaning) =
            this.Transact(fun transaction ->
                if
                    String.IsNullOrWhiteSpace admission.requestId
                    || String.IsNullOrWhiteSpace admission.selector
                then
                    invalidOp "Request identity and Session selector are required."

                Admission.message limits admission.source (AgentContent.content admission.content)
                |> Database.require
                |> ignore

                match receiptIn transaction sessionId inputId meaning with
                | Some receipt -> receipt
                | None ->
                    let pending =
                        scalar
                            transaction
                            "SELECT COUNT(*) FROM inputs WHERE session_id = @session AND kind = 'message' AND consumed_by IS NULL AND retired = 0;"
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
                            query transaction "SELECT controls FROM sessions WHERE id = root_id;" [] (fun reader ->
                                Serialization.decode<ControlState> (reader.GetFieldValue<byte[]> 0))
                            |> List.filter (fun control -> not control.ended)

                        if active.Length >= transaction.limits.maxRootSessions then
                            invalidOp "Root Session capacity is full."

                        let session =
                            { id = sessionId
                              principal = admission.source.principal
                              channel = admission.source.channel
                              selector = admission.selector
                              binding = admission.binding
                              assignment = None }

                        execute
                            transaction
                            "INSERT INTO sessions(id, root_id, principal, channel, selector, controls, payload) VALUES (@id, @id, @principal, @channel, @selector, @controls, @payload);"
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

        member this.AdmitMessage
            (
                limits,
                admission: MessageAdmission,
                ?attachments: string list,
                ?capture: unit -> Result<AgentContent, string>
            ) =
            // Keep the usual content-lock -> database-lock order. Capture can retain
            // bytes through this Store, but runs outside any SQL transaction.
            this.WithContentLock(fun () ->
                this.WithConnection(fun _ ->
                    try
                        let attachments = defaultArg attachments []

                        if not attachments.IsEmpty && capture.IsNone then
                            invalidOp "Attachments need a content capture."

                        let sessionId, inputId, meaning = messageIdentity admission attachments

                        match
                            this.Transact(fun transaction -> receiptIn transaction sessionId inputId meaning)
                            |> Database.require
                        with
                        | Some receipt -> Ok receipt
                        | None ->
                            let content =
                                capture
                                |> Option.map (fun read -> read () |> Database.require)
                                |> Option.defaultValue admission.content

                            this.AdmitPreparedMessage(
                                limits,
                                { admission with content = content },
                                sessionId,
                                inputId,
                                meaning
                            )
                    with :? InvalidOperationException as error ->
                        Error error.Message))

        member this.Session(id) =
            this.Transact(fun transaction -> effectiveSessionIn transaction id)

        member this.Goal(id) =
            this.Transact(fun transaction -> GoalRecords.read transaction id)

        member this.Sessions() =
            this.Transact(fun transaction ->
                query transaction "SELECT id FROM sessions WHERE ended = 0 ORDER BY id;" [] (fun reader ->
                    SessionId.tryParse (reader.GetString 0) |> Database.require)
                |> List.choose (effectiveSessionIn transaction))

        member this.PauseBudget(session) =
            this.Transact(fun transaction ->
                let session = rootSessionIn transaction session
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
                          target = CallTarget.Reply(body, None)
                          binding = session.binding
                          adapterFingerprint = "reply:v1"
                          replayPolicy = ReplayPolicy.AtMostOnce
                          exclusionKey = Some("reply:" + SessionId.toText input.session) }

                    appendCall transaction reply
                    Some detail)

        member this.Controls(session) =
            this.Transact(fun transaction -> dispatchControlsIn transaction session)

        member this.SessionState(session) =
            this.Transact(fun transaction ->
                let controls = dispatchControlsIn transaction session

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

        member this.HasUsefulInput(session) =
            this.Transact(fun transaction ->
                scalar
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM inputs WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1);"
                    [ "@session", box (SessionId.toText session) ]
                |> unbox<int64>
                <> 0L)

        member this.ApplyControl
            (
                contentLimits,
                sessionId,
                requestId,
                source: InputSource,
                control,
                now,
                ?isOperator: bool,
                ?validateBinding: SessionBinding -> Result<SessionBinding, string>
            ) =
            this.Transact(fun transaction ->
                let session =
                    sessionIn transaction sessionId
                    |> Option.defaultWith (fun () -> invalidOp "Session not found.")

                Admission.source source |> Database.require |> ignore

                let parentControl =
                    match session.assignment, source.origin, control with
                    | Some assignment,
                      InputOrigin.Session parent,
                      (SessionControl.Pause | SessionControl.Resume | SessionControl.Cancel | SessionControl.Compact) when
                        assignment.parent = parent
                        && source.principal = SessionId.toText parent
                        && source.channel = session.channel
                        ->
                        true
                    | _ -> false

                if
                    not (defaultArg isOperator false)
                    && not parentControl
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
                                ended = session.assignment.IsSome
                                compactRequested = false }
                        | SessionControl.Close ->
                            { controls with
                                cancelPosition = position
                                ended = true
                                compactRequested = false }
                        | SessionControl.Budget amount ->
                            if session.assignment.IsSome then
                                invalidOp "Set the token budget on the root Session."

                            if amount < 0L || controls.budget |> Option.exists (fun prior -> amount < prior) then
                                invalidOp "Budget must be nonnegative and cannot decrease."

                            { controls with
                                budget = Some amount
                                budgetPaused = false }
                        | SessionControl.Goal _ -> controls
                        | SessionControl.Bind change ->
                            let binding = BindingChange.apply session.binding change

                            let binding =
                                validateBinding
                                |> Option.map (fun validate -> validate binding |> Database.require)
                                |> Option.defaultValue binding

                            if
                                String.IsNullOrWhiteSpace binding.model
                                || not (IO.Path.IsPathFullyQualified binding.workingDirectory)
                            then
                                invalidOp "A binding requires a model and an absolute working directory."

                            match session.assignment with
                            | Some assignment ->
                                Authority.validateChild assignment.brief.binding binding

                                Authority.validateChild
                                    (effectiveSessionIn transaction assignment.parent |> Option.get).binding
                                    binding
                            | None -> ()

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
                        cancelSessionWork transaction contentLimits sessionId now

                    let input =
                        { id = id
                          session = sessionId
                          position = position
                          source = source
                          kind = InputKind.Control
                          content = content contentLimits (sprintf "%A" control) }

                    appendInput transaction input meaning

                    match control with
                    | SessionControl.Goal definition -> GoalRecords.set transaction contentLimits input definition
                    | SessionControl.Cancel
                    | SessionControl.Close ->
                        GoalRecords.cancel transaction contentLimits sessionId "Work was cancelled."
                    | SessionControl.Resume ->
                        GoalRecords.read transaction sessionId
                        |> Option.filter Goals.isOpen
                        |> Option.iter (fun goal ->
                            GoalRecords.save transaction sessionId { goal with noProgress = 0 })
                    | _ -> ()

                    { input = id
                      session = sessionId
                      position = position
                      duplicate = false })
