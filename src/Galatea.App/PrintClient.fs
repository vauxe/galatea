namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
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
            | Ok(ServerFrame.Reply(HostReply.Subscribed(_, Some session))) -> return Ok session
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
    let private continueSession send workdir =
        let eligible (snapshot: SessionSummary) =
            snapshot.parent.IsNone
            && snapshot.group_id.IsNone
            && snapshot.state <> SessionRunState.Closed
            && (WorkspaceSnapshot.directory snapshot.workspace
                |> Option.exists (fun path -> HostFilePath.resolveRealPath path = Ok workdir))

        let newer (entry: SessionListEntry) current =
            match current with
            | Some(previous: SessionListEntry) when previous.last_activity >= entry.last_activity -> current
            | _ -> Some entry

        let rec scan cursor latest =
            task {
                let query =
                    Request.Sessions(
                        CliRequest.id (),
                        { SessionsQuery.empty with
                            cursor = cursor
                            page_size = Some 100
                        }
                    )

                match! send query with
                | Ok(ServerFrame.Reply(HostReply.Sessions(_, page))) ->
                    let latest =
                        page.entries
                        |> List.filter (_.snapshot >> eligible)
                        |> List.fold (fun current entry -> newer entry current) latest

                    match page.cursor, latest with
                    | Some cursor, _ -> return! scan (Some cursor) latest
                    | None, Some entry ->
                        match! send (Request.GetSession(CliRequest.id (), entry.snapshot.session)) with
                        | Ok(ServerFrame.Reply(HostReply.SessionDetail(_, detail))) when
                            detail.session = entry.snapshot.session
                            && detail.root = detail.session
                            && eligible (SessionSummary.ofDetail detail)
                            ->
                            return Ok detail
                        | Ok(ServerFrame.Reply(HostReply.SessionDetail _)) ->
                            return Error("The selected Session is no longer open and eligible in " + workdir + ".")
                        | Ok _ -> return Error "Expected Session detail."
                        | Error detail -> return Error detail
                    | None, None -> return Error("No open Session in " + workdir + " to continue.")
                | Ok _ -> return Error "The host did not return a Session listing."
                | Error reason -> return Error reason
            }

        scan None None

    let resolveWith observe connection cancellation selection =
        let send = CliRequest.exchange connection cancellation cancellation observe

        task {
            match selection with
            | SessionSelection.New -> return Ok None
            | SessionSelection.ContinueWorkdir workdir ->
                let! latest = continueSession send workdir
                return Result.map Some latest
            | SessionSelection.Resume selector ->
                match! CliRequest.namedSession observe connection cancellation selector with
                | Error reason -> return Error reason
                | Ok session ->
                    match! send (Request.GetSession(CliRequest.id (), session)) with
                    | Ok(ServerFrame.Reply(HostReply.SessionDetail(_, detail))) when
                        detail.state <> SessionRunState.Closed
                        ->
                        return Ok(Some detail)
                    | Ok(ServerFrame.Reply(HostReply.SessionDetail _)) -> return Error "The Session is closed."
                    | Ok _ -> return Error("No open Session matches " + selector + ".")
                    | Error reason -> return Error reason
        }

    let resolve = resolveWith ignore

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
        let collected = StringBuilder()
        let emitted = StringBuilder()
        let mutable streamed = false
        let mutable endedLine = true
        let mutable session = None
        let mutable selector = None
        let mutable tokens = None

        member _.ReadsText = format <> PrintFormat.StreamJson

        member _.Target(id, selected) =
            session <- Some id
            selector <- Some selected

        member _.Tokens(total) = tokens <- Some total

        member _.Notification notification =
            if format = PrintFormat.StreamJson then
                output.WriteLine(Protocol.encode notification)
                output.Flush()

        member private _.WriteText(text: string) =
            if text.Length > 0 then
                output.Write text
                output.Flush()
                streamed <- true
                endedLine <- text.EndsWith('\n')

        member this.Delta(text: string) =
            if format = PrintFormat.Text then
                this.WriteText text
                emitted.Append text |> ignore

        member this.Commit(text: string) =
            match format with
            | PrintFormat.Json ->
                collected.Append text |> ignore
                Ok()
            | PrintFormat.Text ->
                let prefix = emitted.ToString()
                emitted.Clear() |> ignore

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
                    JsonCodec.writeString JsonCodec.compact (fun w ->
                        w.WriteStartObject()
                        w.WriteString("error", error)
                        w.WriteString("selector", Option.toObj selector)
                        w.WriteString("session_id", Option.toObj session)
                        w.WriteString("status", status)
                        w.WriteString("text", collected.ToString())
                        w.WriteNumber("tokens_charged", defaultArg tokens 0L)
                        w.WriteEndObject())
                )
            | PrintFormat.Text when streamed && not endedLine -> output.WriteLine()
            | _ -> ()

    let private belongs session notification =
        match notification with
        | ServerFrame.Event(HostEvent.TurnFinished(target, _))
        | ServerFrame.Event(HostEvent.Delta(target, _, _, _)) -> session = target
        | ServerFrame.Event(HostEvent.Session snapshot) -> session = snapshot.session
        | ServerFrame.Event(HostEvent.Message message) -> session = message.session
        | ServerFrame.Event(HostEvent.Task task) -> session = task.session
        | ServerFrame.Problem problem -> problem.session = Some session
        | _ -> false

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
                        maximumBytes = 16_384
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
                | Ok(ServerFrame.Reply(HostReply.History(_, _, HistoryReply.RecordText slice))) when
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

            let commit text =
                stepDelta <- false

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
                                    + "\nUse an interactive Session to answer questions, or use --permission-mode auto, bypass, or allow rules for permission prompts."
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

                        if stepDelta && output.ReadsText then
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

                            if not reasoning then
                                output.Delta text
                        | ServerFrame.Event(HostEvent.Message {
                                                                  id = id
                                                                  body = MessageContent.Assistant(content, _, _)
                                                              }) ->
                            stepDelta <- false

                            if output.ReadsText then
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
                match failure with
                | Some reason -> Error reason
                | None -> Ok()
        }

    let private turn
        admissionTimeout
        (connection: IClientConnection)
        (output: RunOutput)
        cancellation
        session
        target
        text
        overrides
        =
        task {
            let message =
                Request.Message
                    {
                        id = CliRequest.id ()
                        target = target
                        text = text
                        attachments = []
                        context_only = false
                        require_idle = Some true
                        idle_overrides = overrides
                    }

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
                        use admission = new CancellationTokenSource(admissionTimeout: TimeSpan)

                        use receive =
                            CancellationTokenSource.CreateLinkedTokenSource(cancellation, admission.Token)

                        match! CliRequest.exchangeTracked connection receive.Token admission.Token buffer message with
                        | Ok(ServerFrame.Reply(HostReply.Accepted(_, _, _, receipt, _)) as reply) ->
                            buffered.Follow receipt

                            if not buffered.Ended then
                                armed <- Some receipt

                            if buffered.Overflow then
                                return Error "The turn produced too much output before the host acknowledged it."
                            else
                                output.Notification reply
                                return! awaitTurn connection cancellation output session receipt buffered disarm
                        | Ok _ -> return Error "The turn produced too much output before the host acknowledged it."
                        | Error CliRequest.ExchangeError.Interrupted ->
                            let reason =
                                if cancellation.IsCancellationRequested then
                                    "The headless turn was interrupted."
                                else
                                    "The host did not acknowledge the turn."

                            return Error reason
                        | Error failure -> return Error failure.text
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

    let internal runWithAdmissionTimeout
        admissionTimeout
        (options: PrintOptions)
        text
        (output: RunOutput)
        (connection: IClientConnection)
        cancellation
        =
        task {
            match! resolve connection cancellation options.selection with
            | Error reason -> return Error reason
            | Ok(Some { group_id = Some _ }) ->
                return Error "This Session belongs to a Group. Post in the Group instead."
            | Ok(Some { state = SessionRunState.Running }) ->
                return
                    Error "Session is currently running; wait for it to finish or stop it before running -p against it."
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

                let subscription =
                    match current with
                    | Some detail -> Request.SubscribeSession(CliRequest.id (), detail.session)
                    | None -> Request.Subscribe(CliRequest.id (), Some selector)

                match! CliRequest.subscribe ignore connection cancellation subscription with
                | Error reason -> return Error reason
                | Ok session ->
                    output.Target(session, selector)
                    current |> Option.iter (fun snapshot -> output.Tokens snapshot.tokens_charged)

                    cancellation.ThrowIfCancellationRequested()

                    let target, overrides =
                        match current with
                        | Some _ ->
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

                            MessageTarget.Session session, overrides
                        | None ->
                            MessageTarget.Selector(
                                selector,
                                { SessionSetup.empty with
                                    workdir = Some options.workdir
                                    provider = options.binding.provider
                                    model = options.binding.model
                                    reasoning_effort = options.binding.reasoning_effort
                                    permission_mode = options.binding.permission_mode
                                    max_budget = options.budget
                                }
                            ),
                            None

                    return! turn admissionTimeout connection output cancellation session target text overrides
        }

    let run options text output connection cancellation =
        runWithAdmissionTimeout (TimeSpan.FromSeconds 15.) options text output connection cancellation
