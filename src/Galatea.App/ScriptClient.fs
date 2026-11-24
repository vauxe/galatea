namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Runtime.ExceptionServices
open Galatea.Protocol
open Galatea.App.Common

/// Relays script input to a backend connection and writes every notification as one output line.
/// One loop owns the relay state. It waits for the next notification and for its current step.
module internal ScriptClient =
    type private Input =
        | Plain of string
        | Structured of Request

    let private decodeInput line =
        line
        |> Result.mapError (fun text ->
            { id = None
              session = None
              code = ProblemCode.InvalidRequest
              text = text })
        |> Result.bind (fun (line: string) ->
            if line.TrimStart().StartsWith("{", StringComparison.Ordinal) then
                Protocol.decode ClientLimits.maxObjectUtf8Bytes line |> Result.map Structured
            else
                Ok(Plain line))

    let private requestFor workdir selector plainSessionCreated =
        function
        | Structured request -> false, request
        | Plain line ->
            let directory = if plainSessionCreated then None else Some workdir

            true,
            Request.Message
                { id = Guid.NewGuid().ToString("N")
                  target =
                    MessageTarget.Selector(
                        selector,
                        { SessionSetup.empty with
                            workdir = directory }
                    )
                  text = line
                  attachments = []
                  context_only = false }

    let private readInput (reader: BoundedLineReader) cancellation =
        task {
            let! packet = reader.Read cancellation
            return packet |> Option.map decodeInput
        }

    let private emit (output: TextWriter) cancellation notification =
        task {
            do! output.WriteLineAsync((Protocol.encode notification).AsMemory(), cancellation)
            do! output.FlushAsync(cancellation)
        }

    /// Responses each request still expects, by request ID.
    let private expect (request: Request) pending =
        let id = Request.id request
        let kinds = Map.tryFind id pending |> Option.defaultValue []
        Map.add id (kinds @ [ Request.responseKind request ]) pending

    /// A response settles the expectation of its kind; a problem response settles the oldest one.
    let private settle id (kind: ResponseKind option) pending =
        match Map.tryFind id pending with
        | None -> pending
        | Some kinds ->
            let remaining =
                match kind with
                | None -> List.tail kinds
                | Some kind ->
                    match List.tryFindIndex ((=) kind) kinds with
                    | Some index -> List.removeAt index kinds
                    | None -> kinds

            if remaining.IsEmpty then
                Map.remove id pending
            else
                Map.add id remaining pending

    type private Relay =
        {
            pending: Map<string, ResponseKind list>
            /// The plain message that waits for its receipt, and the receipt once it arrived.
            receipt: (string * bool option) option
            plainSessionCreated: bool
            quitRequested: string option
            quitConfirmed: bool
        }

    let private observe notification relay =
        let relay =
            match notification with
            | Notification.Quitting id when relay.quitRequested = Some id -> { relay with quitConfirmed = true }
            | _ -> relay

        match Response.key notification with
        | None -> relay
        | Some(id, kind) ->
            { relay with
                pending = settle id kind relay.pending
                receipt =
                    match relay.receipt with
                    | Some(expected, None) when expected = id && (kind.IsNone || kind = Some ResponseKind.Accepted) ->
                        Some(expected, Some(kind = Some ResponseKind.Accepted))
                    | receipt -> receipt }

    let private admit plain request relay =
        { relay with
            pending = expect request relay.pending
            receipt =
                if plain then
                    Some(Request.id request, None)
                else
                    relay.receipt
            quitRequested =
                match request with
                | Request.QuitAgent id -> Some id
                | _ -> relay.quitRequested }

    [<RequireQualifiedAccess>]
    type private Step =
        | Reading of Task<Result<Input, ProtocolProblem> option>
        | Sending of Request * Task<Result<unit, ProtocolProblem>>
        /// A plain message waits for its receipt: the next plain line creates the Session only if this one did not.
        | AwaitingReceipt
        | Draining of deadline: Task
        | Finishing of Task<Result<unit, string>>
        /// Standalone work finished; the relay still emits notifications until the backend closes.
        | Closing of Result<unit, string>

    let private disconnected relay step =
        match step with
        | _ when relay.quitRequested.IsSome -> "Backend disconnected before confirming agent shutdown."
        | Step.Sending _ -> "Backend disconnected."
        | _ when not relay.pending.IsEmpty || relay.receipt.IsSome -> "Backend disconnected before acknowledging input."
        | _ -> "Backend disconnected."

    let private waitForWork
        step
        (receiving: Task<_> option)
        (lookahead: Task<_> option)
        (urgent: Task<_> option)
        deadline
        =
        let work: Task list =
            [ match step with
              | Step.Reading work -> yield work
              | Step.Sending(_, work) -> yield work
              | Step.Draining deadline -> yield deadline
              | Step.Finishing work -> yield work
              | Step.AwaitingReceipt
              | Step.Closing _ -> ()
              yield! receiving |> Option.map (fun work -> work :> Task) |> Option.toList
              yield! lookahead |> Option.map (fun work -> work :> Task) |> Option.toList
              yield! urgent |> Option.map (fun work -> work :> Task) |> Option.toList
              yield! deadline |> Option.toList ]

        Task.WhenAny work

    let private joinOwned step (urgent: Task<_> option) (receiving: Task<_> option) =
        // Standard input cannot always be cancelled, so a pending input read is not joined.
        let work: Task list =
            [ match step with
              | Step.Sending(_, work) -> yield work
              | Step.Finishing work -> yield work
              | _ -> ()
              yield! urgent |> Option.map (fun work -> work :> Task) |> Option.toList
              yield! receiving |> Option.map (fun work -> work :> Task) |> Option.toList ]

        // Wait for physical completion without replacing the original outcome with cancellation.
        Task.WhenAny(Task.WhenAll work)

    let private relayCore
        (finishInput: (CancellationToken -> Task<Result<unit, string>>) option)
        workdir
        (connection: IClientConnection)
        (input: Stream)
        (output: TextWriter)
        (cancellation: CancellationToken)
        =
        task {
            use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let reader = BoundedLineReader(input, ClientLimits.maxObjectUtf8Bytes)
            let selector = Guid.NewGuid().ToString("N")
            let read () = readInput reader stop.Token
            let receive () = connection.Read stop.Token

            let acknowledgements () =
                Task.Delay(TimeSpan.FromSeconds 15., stop.Token)

            let emit = emit output stop.Token

            let mutable relay =
                { pending = Map.empty
                  receipt = None
                  plainSessionCreated = false
                  quitRequested = None
                  quitConfirmed = false }

            let mutable plainSubscription = None

            let mutable step = Step.Reading(read ())
            // One decoded lookahead packet bounds input while an ordinary send or receipt waits.
            // Plain input gets its Session binding only when its predecessor has been acknowledged.
            let mutable lookahead = None
            let mutable inspected = false
            let mutable urgent = None
            let mutable quitDeadline = None
            let mutable receiving = Some(receive ())
            let mutable outcome = None

            let mutable failure = None

            // Relay boundary: any failure is rethrown after the owned work below stops.
            try
                while outcome.IsNone do
                    let nextInput =
                        if inspected || relay.quitRequested.IsSome then
                            None
                        else
                            lookahead

                    let! _ = waitForWork step receiving nextInput urgent quitDeadline
                    cancellation.ThrowIfCancellationRequested()

                    match receiving with
                    | Some work when work.IsCompleted ->
                        match! work with
                        | Some(Ok notification) ->
                            do! emit notification
                            relay <- observe notification relay
                            receiving <- Some(receive ())

                            match notification with
                            | Notification.Problem problem when
                                problem.id.IsSome
                                && (problem.id = relay.quitRequested || problem.id = plainSubscription)
                                ->
                                outcome <- Some(Error problem.text)
                            | _ -> ()
                        | Some(Error detail) -> outcome <- Some(Error detail)
                        | None ->
                            receiving <- None

                            match step with
                            | Step.Finishing _ -> ()
                            | Step.Closing result -> outcome <- Some result
                            | _ when relay.quitConfirmed -> ()
                            | _ -> outcome <- Some(Error(disconnected relay step))
                    | _ -> ()

                    if relay.quitConfirmed then
                        outcome <-
                            Some(
                                if relay.pending.IsEmpty then
                                    Ok()
                                else
                                    Error "Agent shutdown was confirmed, but earlier input remains unacknowledged."
                            )

                    // A ready event stream cannot starve input, send completion, or deadlines.
                    if outcome.IsNone then
                        match step with
                        | Step.Reading work when work.IsCompleted ->
                            match! work with
                            | None -> step <- Step.Draining(acknowledgements ())
                            | Some line ->
                                match line with
                                | Error problem ->
                                    do! emit (Notification.Problem problem)
                                    step <- Step.Reading(read ())
                                | Ok input ->
                                    let plain, request = requestFor workdir selector relay.plainSessionCreated input

                                    let sending =
                                        if plain && plainSubscription.IsNone then
                                            let id = Guid.NewGuid().ToString("N")
                                            let subscribe = Request.Subscribe(id, Some selector)
                                            plainSubscription <- Some id
                                            relay <- admit false subscribe relay

                                            task {
                                                match! connection.Send(subscribe, stop.Token) with
                                                | Ok() -> return! connection.Send(request, stop.Token)
                                                | Error problem -> return Error { problem with id = Some id }
                                            }
                                        else
                                            connection.Send(request, stop.Token)

                                    relay <- admit plain request relay
                                    step <- Step.Sending(request, sending)

                                    if relay.quitRequested.IsNone then
                                        lookahead <- Some(read ())
                                        inspected <- false
                                    else
                                        quitDeadline <- Some(acknowledgements ())
                        | Step.Sending(request, work) when work.IsCompleted ->
                            match! work with
                            | Ok() -> ()
                            | Error problem ->
                                relay <-
                                    { relay with
                                        pending =
                                            settle
                                                (Request.id request)
                                                (Some(Request.responseKind request))
                                                relay.pending
                                        receipt = None }

                                do! emit (Notification.Problem problem)

                                match request with
                                | Request.QuitAgent _ -> outcome <- Some(Error problem.text)
                                | _ when problem.id.IsSome && problem.id = plainSubscription ->
                                    outcome <- Some(Error problem.text)
                                | _ -> ()

                            step <-
                                match relay.receipt with
                                | Some _ -> Step.AwaitingReceipt
                                | None when relay.quitRequested.IsSome -> Step.Draining(acknowledgements ())
                                | None -> Step.Reading(lookahead |> Option.defaultWith read)

                            match step with
                            | Step.Reading _ -> lookahead <- None
                            | _ -> ()
                        | Step.Draining deadline when deadline.IsCompletedSuccessfully ->
                            outcome <- Some(Error "Input acknowledgements did not arrive within 15 seconds.")
                        | Step.Finishing work when work.IsCompleted ->
                            let! result = work

                            if receiving.IsNone then
                                outcome <- Some result
                            else
                                step <- Step.Closing result
                        | _ -> ()

                    // Only the next packet may bypass an ordinary request; unread input stays ordered.
                    if outcome.IsNone && relay.quitRequested.IsNone then
                        match lookahead with
                        | Some work when work.IsCompleted && not inspected ->
                            inspected <- true

                            match! work with
                            | Some(Ok(Structured(Request.QuitAgent _ as request))) ->
                                relay <- admit false request relay
                                lookahead <- None
                                urgent <- Some(connection.Send(request, stop.Token))
                                quitDeadline <- Some(acknowledgements ())
                            | _ -> ()
                        | _ -> ()

                    if outcome.IsNone then
                        match urgent with
                        | Some work when work.IsCompleted ->
                            match! work with
                            | Ok() -> ()
                            | Error problem ->
                                do! emit (Notification.Problem problem)
                                outcome <- Some(Error problem.text)

                            urgent <- None
                        | _ -> ()

                        match quitDeadline with
                        | Some deadline when deadline.IsCompletedSuccessfully ->
                            outcome <- Some(Error "Agent shutdown was not confirmed within 15 seconds.")
                        | _ -> ()

                    // Steps that wait only on the relay state.
                    if outcome.IsNone then
                        match step with
                        | Step.AwaitingReceipt ->
                            match relay.receipt with
                            | Some(_, Some accepted) ->
                                relay <-
                                    { relay with
                                        receipt = None
                                        plainSessionCreated = relay.plainSessionCreated || accepted }

                                step <-
                                    if relay.quitRequested.IsSome then
                                        Step.Draining(acknowledgements ())
                                    else
                                        Step.Reading(lookahead |> Option.defaultWith read)

                                lookahead <- None
                            | _ -> ()
                        | Step.Draining _ when relay.pending.IsEmpty && relay.quitRequested.IsNone ->
                            match finishInput with
                            | Some finish -> step <- Step.Finishing(finish stop.Token)
                            | None -> outcome <- Some(Ok())
                        | _ -> ()
            // boundary: Script relay captures primary failure so owned tasks cancel and join before rethrowing.
            with error ->
                failure <- Some(ExceptionDispatchInfo.Capture error)

            stop.Cancel()
            let! _ = joinOwned step urgent receiving

            match failure, outcome with
            | Some failure, _ ->
                failure.Throw()
                return Ok()
            | None, Some result -> return result
            | None, None -> return Ok()
        }

    let relay workdir connection input output cancellation =
        relayCore None workdir connection input output cancellation

    let relayAndDrain finishInput workdir connection input output cancellation =
        relayCore (Some finishInput) workdir connection input output cancellation
