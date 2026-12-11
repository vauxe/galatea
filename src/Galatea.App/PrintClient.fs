namespace Galatea.App

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.App.Transport
open Galatea.Protocol

module internal CliRequest =
    [<RequireQualifiedAccess>]
    type ExchangeError =
        | NotSent of string
        | Disconnected of string
        | HostProblem of ProtocolProblem
        | InvalidReply of string
        | Interrupted

        member this.text =
            match this with
            | ExchangeError.NotSent text
            | ExchangeError.Disconnected text
            | ExchangeError.InvalidReply text -> text
            | ExchangeError.HostProblem problem -> problem.text
            | ExchangeError.Interrupted -> "The request was cancelled."

    let id () = Guid.NewGuid().ToString("N")

    let private readFrame (connection: IClientConnection) cancellation =
        task {
            match! connection.Read cancellation with
            | None -> return Error(ClientReadError.Connection "The host closed the connection.")
            | Some reply -> return reply
        }

    let read connection cancellation =
        task {
            let! result = readFrame connection cancellation
            return Result.mapError (fun (error: ClientReadError) -> error.text) result
        }

    let exchangeTracked (connection: IClientConnection) cancellation sendCancellation observe request =
        task {
            use stop =
                CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

            let receiving =
                task {
                    try
                        let mutable reply = None

                        while reply.IsNone do
                            match! readFrame connection stop.Token with
                            | Error(ClientReadError.InvalidReply(id, reason)) ->
                                if id = Request.id request then
                                    reply <- Some(Error(ExchangeError.InvalidReply reason))
                            | Error(ClientReadError.Connection reason) ->
                                reply <- Some(Error(ExchangeError.Disconnected reason))
                            | Ok(ServerFrame.Problem problem) when problem.id = Some(Request.id request) ->
                                observe (ServerFrame.Problem problem)
                                reply <- Some(Error(ExchangeError.HostProblem problem))
                            | Ok notification when Response.matches request notification ->
                                reply <- Some(Ok notification)
                            | Ok notification when Response.requestId notification = Some(Request.id request) ->
                                reply <- Some(Error(ExchangeError.InvalidReply Response.mismatch))
                            | Ok notification -> observe notification

                        return reply.Value
                    with :? OperationCanceledException when stop.IsCancellationRequested ->
                        return Error ExchangeError.Interrupted
                }

            let! sent =
                task {
                    try
                        return! connection.Send(request, sendCancellation)
                    // boundary: The send owns a concurrent reader that must stop before the failure escapes.
                    with failure ->
                        stop.Cancel()
                        let! _ = receiving
                        ExceptionDispatchInfo.Throw failure
                        return raise failure
                }

            match sent with
            | Ok() -> return! receiving
            | Error problem ->
                stop.Cancel()
                let! _ = receiving
                return Error(ExchangeError.NotSent problem.text)
        }

    let exchange connection cancellation sendCancellation observe request =
        task {
            let! reply = exchangeTracked connection cancellation sendCancellation observe request
            return Result.mapError (fun (failure: ExchangeError) -> failure.text) reply
        }

    let send connection cancellation request =
        exchange connection cancellation cancellation ignore request

    let subscribe observe connection cancellation request =
        task {
            match! exchange connection cancellation cancellation observe request with
            | Ok(ServerFrame.Reply(_, HostReply.Subscribed(Some session))) -> return Ok session
            | Ok _ -> return Error "The host did not confirm the Session subscription."
            | Error reason -> return Error reason
        }

    let namedSession observe connection cancellation name =
        if SessionTarget.canonicalName name then
            Task.FromResult(Ok name)
        else
            subscribe observe connection cancellation (Request.Subscribe(id (), Some name))

    let withNamedSession name cancellation run connection =
        task {
            match! namedSession ignore connection cancellation name with
            | Ok session -> return! run session connection
            | Error reason -> return Error reason
        }

module internal PrintClient =
    let rec private resolveSelection observe headlessFork connection cancellation selection =
        let send = CliRequest.exchange connection cancellation cancellation observe

        let read session =
            task {
                match! send (Request.GetSession(CliRequest.id (), session)) with
                | Ok(ServerFrame.Reply(_, HostReply.SessionDetail detail)) when detail.state <> SessionRunState.Closed ->
                    return Ok(Some detail)
                | Ok(ServerFrame.Reply(_, HostReply.SessionDetail _)) -> return Error "The Session is closed."
                | Ok _ -> return Error Response.mismatch
                | Error reason -> return Error reason
            }

        task {
            match selection with
            | SessionSelection.New -> return Ok None
            | SessionSelection.ContinueWorkdir workdir ->
                match! send (Request.ContinueSession(CliRequest.id (), workdir)) with
                | Ok(ServerFrame.Reply(_, HostReply.SessionDetail(detail))) ->
                    return SessionDetail.verifyContinuation workdir.value (Some detail) |> Result.map Some
                | Ok _ -> return Error "The host did not return the selected Session."
                | Error reason -> return Error reason
            | SessionSelection.Resume selector ->
                match! CliRequest.namedSession observe connection cancellation selector with
                | Error reason -> return Error reason
                | Ok session -> return! read session
            | SessionSelection.Fork(source, title) ->
                match! resolveSelection observe headlessFork connection cancellation source with
                | Error reason -> return Error reason
                | Ok None -> return Error "Select a Session to fork."
                | Ok(Some detail) ->
                    let selector = "fork-" + CliRequest.id ()

                    let request =
                        Request.Control(CliRequest.id (), ControlRequest.Fork(detail.session, selector, None))

                    let! created =
                        task {
                            match headlessFork with
                            | None -> return! send request
                            | Some(timeout, _) ->
                                use receipt = new CancellationTokenSource()

                                // Give an in-flight fork time to return its identity after interruption.
                                use _interruption =
                                    cancellation.Register(fun () -> receipt.CancelAfter(timeout: TimeSpan))

                                cancellation.ThrowIfCancellationRequested()
                                return! CliRequest.exchange connection receipt.Token receipt.Token observe request
                        }

                    match created with
                    | Ok(ServerFrame.Reply(_, HostReply.Accepted(AdmissionKind.Control, fork, _, _))) ->
                        headlessFork |> Option.iter (fun (_, onFork) -> onFork fork)

                        match title with
                        | None -> return! read fork
                        | Some title ->
                            match! send (Request.Rename(CliRequest.id (), { session_id = fork; title = title })) with
                            | Ok(ServerFrame.Reply(_, HostReply.Renamed _)) -> return! read fork
                            | Ok _ -> return Error Response.mismatch
                            | Error reason -> return Error $"Could not name fork {fork}. {reason}"
                    | Ok _ -> return Error Response.mismatch
                    | Error reason -> return Error reason
        }

    let resolveWith observe connection cancellation selection =
        resolveSelection observe None connection cancellation selection

    let readPrompt (input: Stream option) positional cancellation =
        task {
            try
                let! stdin =
                    match input with
                    | None -> Task.FromResult ""
                    | Some stream ->
                        BoundedIO.readStreamWith
                            ClientLimits.maxMessageUtf8Bytes
                            (fun () -> InvalidDataException "Standard input exceeds the message limit.")
                            cancellation
                            stream
                            (fun bytes -> Utf8.decode (bytes.ToArray()))

                let prompt = defaultArg positional ""

                let text =
                    if String.IsNullOrWhiteSpace stdin then
                        prompt
                    elif String.IsNullOrWhiteSpace prompt then
                        stdin
                    else
                        stdin + (if stdin.EndsWith('\n') then "\n" else "\n\n") + prompt

                if String.IsNullOrWhiteSpace text then
                    return Error "Provide a prompt or pipe UTF-8 text on standard input."
                elif int64 (Utf8.byteCount text) > ClientLimits.maxMessageUtf8Bytes then
                    return Error "Combined prompt and standard input exceed the message limit."
                else
                    return Ok text
            with
            | :? DecoderFallbackException -> return Error "Standard input must be UTF-8."
            | :? EncoderFallbackException -> return Error "The prompt must be valid Unicode."
            | :? InvalidDataException as failure -> return Error failure.Message
            | :? IOException as failure -> return Error failure.Message
        }

    type RunOutput(format: PrintFormat, output: TextWriter) =
        let textBuffer = StringBuilder()
        let mutable needsNewline = false
        let mutable target: (string * string) option = None
        let mutable tokens = 0L
        let mutable structuredOutput: JsonElement option = None

        member _.ReadsText = format <> PrintFormat.StreamJson

        member _.Target(id, selected) = target <- Some(id, selected)

        member _.Tokens(total) = tokens <- total

        member _.StructuredOutput(value) = structuredOutput <- Some value

        member _.Notification notification =
            if format = PrintFormat.StreamJson then
                output.WriteLine(Protocol.encode notification)
                output.Flush()

        member private _.WriteText(text: string) =
            if text.Length > 0 then
                output.Write text
                output.Flush()
                needsNewline <- not (text.EndsWith('\n'))

        member this.Delta(text: string) =
            if format = PrintFormat.Text then
                this.WriteText text
                textBuffer.Append text |> ignore

        member this.Commit(text: string) =
            match format with
            | PrintFormat.Json ->
                textBuffer.Append text |> ignore
                Ok()
            | PrintFormat.Text ->
                let prefix = textBuffer.ToString()
                textBuffer.Clear() |> ignore

                if text.StartsWith(prefix, StringComparison.Ordinal) then
                    this.WriteText(text.Substring prefix.Length)
                    Ok()
                else
                    Error "The streamed reply diverged from the committed reply."
            | PrintFormat.StreamJson -> Ok()

        member _.Finish(outcome: Result<unit, string>) =
            match format with
            | PrintFormat.Json ->
                let status, error =
                    match outcome with
                    | Ok() -> "ok", null
                    | Error reason -> "error", (reason: string | null)

                output.WriteLine(
                    // The validated JSON value can use the full document depth inside this envelope.
                    JsonCodec.writeString (JsonWriterOptions()) (fun w ->
                        w.WriteStartObject()
                        w.WriteString("error", error)
                        w.WriteString("selector", target |> Option.map snd |> Option.toObj)
                        w.WriteString("session_id", target |> Option.map fst |> Option.toObj)
                        w.WriteString("status", status)
                        w.WriteString("text", textBuffer.ToString())
                        w.WriteNumber("tokens_charged", tokens)

                        match outcome, structuredOutput with
                        | Ok(), Some value ->
                            w.WritePropertyName "structured_output"
                            value.WriteTo w
                        | _ -> ()

                        w.WriteEndObject())
                )
            | PrintFormat.Text when needsNewline -> output.WriteLine()
            | _ -> ()

    let private belongs session notification =
        NotificationRouting.detailSession notification = Some session

    let private endsTurn session receipt notification =
        match notification with
        | ServerFrame.Event(HostEvent.TurnFinished(target, input)) -> target = session && input = receipt
        | ServerFrame.Event(HostEvent.Session snapshot) ->
            snapshot.session = session && snapshot.state = SessionRunState.Closed
        | _ -> false

    type private TurnBuffer(session) =
        let queued = Queue<ServerFrame * int64>()
        let mutable bytes = 0L
        let mutable overflow = false
        let mutable receipt = None
        let mutable ended = false

        member _.Overflow = overflow
        member _.Ended = ended

        member _.Follow(input) =
            receipt <- Some input
            ended <- queued |> Seq.exists (fst >> endsTurn session input)

            if ended then
                overflow <- false

        member _.Add notification =
            if not ended && belongs session notification then
                ended <- receipt |> Option.exists (fun input -> endsTurn session input notification)

                if not overflow then
                    let size = int64 (Utf8.byteCount (Protocol.encode notification))

                    if bytes + size <= 8L * int64 ClientLimits.maxObjectUtf8Bytes then
                        queued.Enqueue(notification, size)
                        bytes <- bytes + size
                    else
                        overflow <- true

        member _.Read(connection, cancellation) =
            match queued.TryDequeue() with
            | true, (notification, size) ->
                bytes <- bytes - size
                Task.FromResult(Ok notification)
            | _ -> CliRequest.read connection cancellation

    let private retainedText connection cancellation session id observe (buffer: TurnBuffer) =
        let record = RecordId.create id
        let text = StringBuilder()

        let rec read offset total =
            task {
                let range =
                    {
                        offset = offset
                        maximumBytes = HistoryRange.maxBytes
                    }

                let request =
                    Request.ReadHistory(
                        CliRequest.id (),
                        {
                            session = session
                            view = HistoryReadView.RecordText(record, RecordField.Text, range)
                        }
                    )

                match! CliRequest.exchangeTracked connection cancellation cancellation observe request with
                | Error(CliRequest.ExchangeError.Disconnected _ as failure) -> return Error failure
                | _ when buffer.Overflow ->
                    return
                        Error(
                            CliRequest.ExchangeError.InvalidReply
                                "Too much output arrived while reading the committed reply."
                        )
                | Ok(ServerFrame.Reply(_, HostReply.History(_, HistoryReply.RecordText slice))) when
                    slice.record = record
                    && slice.field = RecordField.Text
                    && ClientProtocol.matchesTextRange range total slice
                    ->
                    text.Append slice.text |> ignore

                    if slice.complete then
                        return Ok(text.ToString())
                    else
                        return! read slice.range_end (Some slice.total_bytes)
                | Ok _ ->
                    return
                        Error(
                            CliRequest.ExchangeError.InvalidReply "The host returned an invalid committed reply range."
                        )
                | Error failure -> return Error failure
            }

        read 0L None

    let private awaitTurn
        (connection: IClientConnection)
        (cancellation: CancellationToken)
        (output: RunOutput)
        (schema: string option)
        session
        receipt
        (buffer: TurnBuffer)
        disarm
        =
        task {
            let mutable attached = false
            let mutable stepDelta = false
            let mutable failure = None
            let mutable settled = false
            let mutable finalAssistantText = None

            let commit text =
                stepDelta <- false

                if schema.IsSome then
                    finalAssistantText <- Some text
                else
                    match output.Commit text with
                    | Ok() -> ()
                    | Error reason ->
                        failure <- Some reason
                        settled <- true

            let recordPending notification =
                buffer.Add notification

                if buffer.Ended then
                    disarm ()

            while not settled do
                cancellation.ThrowIfCancellationRequested()

                match! buffer.Read(connection, cancellation) with
                | Error reason ->
                    failure <- Some reason
                    settled <- true
                    disarm ()
                | Ok notification when belongs session notification ->
                    match notification with
                    | ServerFrame.Event(HostEvent.Session snapshot) ->
                        output.Tokens snapshot.tokens_charged

                        if
                            attached
                            || snapshot.state = SessionRunState.Waiting
                            || snapshot.state = SessionRunState.Closed
                        then
                            output.Notification notification

                        match snapshot.state with
                        | SessionRunState.Waiting when attached ->
                            failure <-
                                Some(
                                    "The headless turn needs an interactive answer. "
                                    + (snapshot.question |> Option.map _.text |> Option.defaultValue "")
                                    + "\nUse an interactive Session to answer the pending question."
                                )

                            settled <- true
                        | SessionRunState.Closed ->
                            failure <- Some "The Session closed during the headless turn."
                            settled <- true
                            disarm ()
                        | _ -> ()
                    | ServerFrame.Event(HostEvent.TurnFinished(_, input)) when input = receipt ->
                        disarm ()
                        output.Notification notification

                        if stepDelta && (output.ReadsText || schema.IsSome) then
                            failure <- Some "The Session settled after streaming without a committed reply."

                        settled <- true
                    | ServerFrame.Event(HostEvent.TurnFinished _) -> ()
                    | ServerFrame.Event(HostEvent.Message {
                                                              id = id
                                                              body = MessageContent.Input(_, _, false)
                                                          }) when id = receipt && not attached ->
                        attached <- true
                        output.Notification notification
                    | _ when attached ->
                        output.Notification notification

                        match notification with
                        | ServerFrame.Event(HostEvent.Delta(_, _, reasoning, text)) when text.Length > 0 ->
                            stepDelta <- true

                            if not reasoning && schema.IsNone then
                                output.Delta text
                        | ServerFrame.Event(HostEvent.Message {
                                                                  id = id
                                                                  body = MessageContent.Assistant(content, _, calls)
                                                              }) ->
                            stepDelta <- false
                            finalAssistantText <- None

                            if (schema.IsNone && output.ReadsText) || (schema.IsSome && calls.IsEmpty) then
                                if content.complete then
                                    content.parts
                                    |> List.choose (function
                                        | HistoryPart.Text text
                                        | HistoryPart.Saved(_, text, _) -> Some text
                                        | HistoryPart.Image _ -> None)
                                    |> String.concat ""
                                    |> commit
                                else
                                    match! retainedText connection cancellation session id recordPending buffer with
                                    | Ok text -> commit text
                                    | Error reason ->
                                        failure <- Some reason.text
                                        settled <- true

                                        match reason with
                                        | CliRequest.ExchangeError.Disconnected _ -> disarm ()
                                        | _ -> ()
                        | ServerFrame.Event(HostEvent.Message { body = MessageContent.Notice notice }) ->
                            stepDelta <- false
                            failure <- Some notice.text
                        | _ -> ()
                    | _ -> ()
                | Ok _ -> ()

            return
                match failure, schema, finalAssistantText with
                | Some reason, _, _ -> Error reason
                | None, None, _ -> Ok()
                | None, Some _, None -> Error "No final assistant reply was committed for JSON schema validation."
                | None, Some schema, Some text ->
                    result {
                        let! value =
                            Galatea.Agent.JsonSchema.validateOutput schema text
                            |> Result.mapError (fun reason ->
                                "The final assistant reply failed JSON schema validation: " + reason)

                        do! output.Commit text
                        output.StructuredOutput value
                    }
        }

    let private turn admit connection (output: RunOutput) schema cancellation session message =
        task {
            let buffered = TurnBuffer(session)

            let buffer notification =
                match notification with
                | ServerFrame.Problem problem when problem.id = Some(Request.id message) ->
                    output.Notification notification
                | _ -> buffered.Add notification

            let mutable armed = None
            let disarm () = armed <- None

            let! outcome =
                task {
                    try
                        match! admit buffer message with
                        | Ok(reply, _, receipt) ->
                            buffered.Follow receipt

                            if not buffered.Ended then
                                armed <- Some receipt

                            if buffered.Overflow then
                                return Error "The turn produced too much output before the host acknowledged it."
                            else
                                output.Notification reply
                                return! awaitTurn connection cancellation output schema session receipt buffered disarm
                        | Error reason -> return Error reason
                    with
                    | :? OperationCanceledException -> return Error "The headless turn was interrupted."
                    | :? IOException as failure ->
                        disarm ()
                        return Error failure.Message
                }

            match outcome, armed with
            | Error reason, Some receipt ->
                use cleanup = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                let cancel =
                    Request.Control(CliRequest.id (), ControlRequest.Cancel(session, Some receipt))

                let! stopped =
                    task {
                        try
                            return! CliRequest.send connection cleanup.Token cancel
                        with
                        | :? OperationCanceledException -> return Error "Cancellation timed out."
                        | :? IOException as failure -> return Error failure.Message
                    }

                return
                    match stopped with
                    | Ok _ -> Error reason
                    | Error detail -> Error(reason + "\nCould not confirm cancellation: " + detail)
            | _ -> return outcome
        }

    let private resolveTarget connection cancellation headlessFork selection =
        task {
            match! resolveSelection ignore (Some headlessFork) connection cancellation selection with
            | Error reason -> return Error reason
            | Ok(Some { group_id = Some _ }) ->
                return Error "This Session belongs to a Group. Post in the Group instead."
            | Ok(Some { state = SessionRunState.Running }) ->
                return Error "Session is currently running. Wait for it to finish or stop it before submitting input."
            | Ok(Some {
                          state = SessionRunState.Waiting
                          question = question
                      }) ->
                let detail =
                    question
                    |> Option.map (fun prompt -> " " + prompt.text)
                    |> Option.defaultValue ""

                return Error("Session is waiting for an interactive answer or approval." + detail)
            | Ok current ->
                let selector =
                    current
                    |> Option.map _.selector
                    |> Option.defaultWith (fun () -> "session-" + CliRequest.id ())

                return Ok(current, selector)
        }

    let private message (options: PrintOptions) (current: SessionDetail option) selector text =
        let target, overrides =
            match current with
            | Some detail ->
                let binding = Some options.binding |> Option.filter ((<>) BindingRequest.empty)

                let overrides =
                    if binding.IsSome || options.budget.IsSome then
                        Some
                            {
                                binding = binding
                                max_budget = options.budget
                            }
                    else
                        None

                MessageTarget.Session detail.session, overrides
            | None ->
                MessageTarget.Selector(
                    selector,
                    { options.creation with
                        workdir = Some options.workdir
                        provider = options.binding.provider
                        model = options.binding.model
                        reasoning_effort = options.binding.reasoning_effort
                        permission_mode = options.binding.permission_mode
                        escalation = options.binding.escalation
                        tools = options.binding.tools
                        max_budget = options.budget
                    }
                ),
                None

        Request.Message
            {
                id = CliRequest.id ()
                target = target
                text = text
                attachments = []
                context_only = false
                admission = MessageAdmission.RequireIdle overrides
                non_interactive = true
                json_schema = options.jsonSchema
            }

    let private admissionTimeout = TimeSpan.FromSeconds 15.

    type private PendingFork =
        | Unsubmitted of session: string
        | CheckHead of session: string * initialHead: string option

    let private withTarget timeout connection (cancellation: CancellationToken) selection submit =
        task {
            let mutable pendingFork = None

            let onFork session =
                pendingFork <- Some(Unsubmitted session)

            let admit (current: SessionDetail option) observe request =
                task {
                    use admission = new CancellationTokenSource(timeout: TimeSpan)
                    let unsubmitted = pendingFork

                    // Once sent, a fork's message can commit even if the foreground is interrupted.
                    let wait =
                        if unsubmitted.IsSome then
                            CancellationToken.None
                        else
                            cancellation

                    use receive = CancellationTokenSource.CreateLinkedTokenSource(wait, admission.Token)

                    cancellation.ThrowIfCancellationRequested()

                    match unsubmitted, current with
                    | Some(Unsubmitted session), Some detail -> pendingFork <- Some(CheckHead(session, detail.head))
                    | _ -> ()

                    match! CliRequest.exchangeTracked connection receive.Token admission.Token observe request with
                    | Ok(ServerFrame.Reply(_, HostReply.Accepted(AdmissionKind.Message, session, input, _)) as reply) ->
                        pendingFork <- None
                        return Ok(reply, session, input)
                    | Ok _ -> return Error Response.mismatch
                    | Error(CliRequest.ExchangeError.NotSent _ as failure)
                    | Error(CliRequest.ExchangeError.HostProblem { code = ProblemCode.Refused } as failure) ->
                        pendingFork <- unsubmitted
                        return Error failure.text
                    | Error(CliRequest.ExchangeError.Disconnected reason) ->
                        pendingFork <- None
                        return Error reason
                    | Error CliRequest.ExchangeError.Interrupted ->
                        if cancellation.IsCancellationRequested then
                            return Error "The headless turn was interrupted."
                        else
                            return Error "The host did not acknowledge the turn."
                    | Error failure -> return Error failure.text
                }

            let discardFork () =
                task {
                    match pendingFork with
                    | None -> ()
                    | Some pending ->
                        use cleanup = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        let send = CliRequest.send connection cleanup.Token

                        let remove session =
                            task {
                                match! send (Request.DeleteSession(CliRequest.id (), session, true)) with
                                | Ok _ -> ()
                                | Error reason -> Trace.TraceWarning($"Could not remove fork {session}. {reason}")
                            }

                        try
                            match pending with
                            | Unsubmitted session -> do! remove session
                            | CheckHead(session, initialHead) ->
                                // This read follows Message on the same connection. Isolated admission attaches its input.
                                match! send (Request.GetSession(CliRequest.id (), session)) with
                                | Ok(ServerFrame.Reply(_, HostReply.SessionDetail detail)) when
                                    detail.head = initialHead
                                    ->
                                    do! remove session
                                | Error reason ->
                                    Trace.TraceWarning($"Could not check admission for fork {session}. {reason}")
                                | Ok _ -> ()
                        // boundary: Best-effort cleanup must preserve the headless launch failure.
                        with failure ->
                            Trace.TraceWarning($"Could not clean up the headless fork. {failure.Message}")
                }

            let! outcome =
                task {
                    try
                        match! resolveTarget connection cancellation (timeout, onFork) selection with
                        | Error reason -> return Error reason
                        | Ok(current, selector) -> return! submit current selector (admit current)
                    with
                    | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                        return Error "The headless turn was interrupted."
                    // boundary: Release the unadmitted fork before propagating an unexpected failure.
                    | failure ->
                        do! discardFork ()
                        ExceptionDispatchInfo.Throw failure
                        return raise failure
                }

            do! discardFork ()
            return outcome
        }

    let internal runWithAdmissionTimeout
        admissionTimeout
        (options: PrintOptions)
        text
        (output: RunOutput)
        connection
        cancellation
        =
        withTarget admissionTimeout connection cancellation options.selection (fun current selector admit ->
            task {
                let subscription =
                    match current with
                    | Some detail -> Request.SubscribeSession(CliRequest.id (), detail.session)
                    | None -> Request.Subscribe(CliRequest.id (), Some selector)

                match! CliRequest.subscribe ignore connection cancellation subscription with
                | Error reason -> return Error reason
                | Ok session ->
                    output.Target(session, selector)
                    current |> Option.iter (fun snapshot -> output.Tokens snapshot.tokens_charged)

                    let request = message options current selector text
                    return! turn admit connection output options.jsonSchema cancellation session request
            })

    let run options text output connection cancellation =
        runWithAdmissionTimeout admissionTimeout options text output connection cancellation
