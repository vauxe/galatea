namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Runtime.ExceptionServices
open Galatea.Protocol

/// Relays script input to a backend connection and writes every notification as one output line.
/// One loop owns the relay state. It waits for the next notification and for its current step.
module internal ScriptClient =
    let private parseInput workdir selector plainSessionCreated line =
        line
        |> Result.mapError (fun text ->
            { id = None
              session = None
              text = text })
        |> Result.bind (fun (line: string) ->
            if line.TrimStart().StartsWith("{", StringComparison.Ordinal) then
                Protocol.decode ClientLimits.maxObjectUtf8Bytes line
                |> Result.map (fun request -> false, request)
            else
                let directory = if plainSessionCreated then None else Some workdir

                Ok(
                    true,
                    Request.Message
                        { id = Guid.NewGuid().ToString("N")
                          target = MessageTarget.Selector(selector, directory, None, None)
                          text = line
                          attachments = []
                          captures = []
                          context_only = false
                          capture = None }
                ))

    /// Responses each request still expects, by request ID.
    let private expect (request: Request) pending =
        let id = Request.id request
        let kinds = Map.tryFind id pending |> Option.defaultValue []
        Map.add id (kinds @ [ Request.responseKind request ]) pending

    /// A response settles the expectation of its kind; a problem response settles the oldest one.
    let private settle id (kind: string option) pending =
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
            pending: Map<string, string list>
            /// The plain message that waits for its receipt, and the receipt once it arrived.
            receipt: (string * bool option) option
            plainSessionCreated: bool
            quitRequested: bool
            quitConfirmed: bool
        }

    let private observe notification relay =
        let relay =
            match notification with
            | Notification.Quitting _ -> { relay with quitConfirmed = true }
            | _ -> relay

        match Response.key notification with
        | None -> relay
        | Some(id, kind) ->
            { relay with
                pending = settle id kind relay.pending
                receipt =
                    match relay.receipt with
                    | Some(expected, None) when expected = id && (kind.IsNone || kind = Some "accepted") ->
                        Some(expected, Some(kind = Some "accepted"))
                    | receipt -> receipt }

    [<RequireQualifiedAccess>]
    type private Step =
        | Reading of Task<Result<string, string> option>
        | Sending of Request * Task<Result<unit, ProtocolProblem>>
        /// A plain message waits for its receipt: the next plain line creates the Session only if this one did not.
        | AwaitingReceipt
        | Draining of deadline: Task
        | Finishing of Task<Result<unit, string>>
        /// Standalone work finished; the relay still emits notifications until the backend closes.
        | Closing of Result<unit, string>

    let private disconnected relay step =
        match step with
        | Step.Sending _ when relay.quitRequested -> "Backend disconnected before confirming agent shutdown."
        | Step.Sending _ -> "Backend disconnected."
        | _ when not relay.pending.IsEmpty || relay.receipt.IsSome -> "Backend disconnected before acknowledging input."
        | _ -> "Backend disconnected."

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
            let reader = LineReader(input, ClientLimits.maxObjectUtf8Bytes)
            let selector = Guid.NewGuid().ToString("N")
            let read () = reader.Read stop.Token
            let receive () = connection.Read stop.Token

            let acknowledgements () =
                Task.Delay(TimeSpan.FromSeconds 15., stop.Token)

            let emit notification =
                task {
                    do! output.WriteLineAsync((Protocol.encode notification).AsMemory(), stop.Token)
                    do! output.FlushAsync(stop.Token)
                }

            let mutable relay =
                { pending = Map.empty
                  receipt = None
                  plainSessionCreated = false
                  quitRequested = false
                  quitConfirmed = false }

            let mutable step = Step.Reading(read ())
            let mutable receiving = Some(receive ())
            let mutable outcome = None

            // Relay boundary: any failure is rethrown after the owned work below stops.
            let! failure =
                task {
                    try
                        while outcome.IsNone do
                            let current: Task list =
                                match step with
                                | Step.Reading work -> [ work ]
                                | Step.Sending(_, work) -> [ work ]
                                | Step.Draining deadline -> [ deadline ]
                                | Step.Finishing work -> [ work ]
                                | Step.AwaitingReceipt
                                | Step.Closing _ -> []

                            let notifications: Task list =
                                match receiving with
                                | Some work -> [ work ]
                                | None -> []

                            let! _ = Task.WhenAny(current @ notifications)
                            cancellation.ThrowIfCancellationRequested()

                            match receiving with
                            | Some work when work.IsCompleted ->
                                match! work with
                                | Some(Ok notification) ->
                                    do! emit notification
                                    relay <- observe notification relay
                                    receiving <- Some(receive ())
                                | Some(Error detail) -> outcome <- Some(Error detail)
                                | None ->
                                    receiving <- None

                                    match step with
                                    | Step.Finishing _ -> ()
                                    | Step.Closing result -> outcome <- Some result
                                    | _ when relay.quitConfirmed -> ()
                                    | _ -> outcome <- Some(Error(disconnected relay step))
                            | _ ->
                                match step with
                                | Step.Reading work when work.IsCompleted ->
                                    match! work with
                                    | None -> step <- Step.Draining(acknowledgements ())
                                    | Some line ->
                                        match parseInput workdir selector relay.plainSessionCreated line with
                                        | Error problem ->
                                            do! emit (Notification.Problem problem)
                                            step <- Step.Reading(read ())
                                        | Ok(plain, request) ->
                                            relay <-
                                                { relay with
                                                    pending = expect request relay.pending
                                                    receipt = if plain then Some(Request.id request, None) else None
                                                    quitRequested =
                                                        relay.quitRequested
                                                        || (match request with
                                                            | Request.QuitAgent _ -> true
                                                            | _ -> false) }

                                            step <- Step.Sending(request, connection.Send(request, stop.Token))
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

                                    step <-
                                        match relay.receipt with
                                        | Some _ -> Step.AwaitingReceipt
                                        | None when relay.quitRequested -> Step.Draining(acknowledgements ())
                                        | None -> Step.Reading(read ())
                                | Step.Draining deadline when deadline.IsCompleted ->
                                    outcome <- Some(Error "Input acknowledgements did not arrive within 15 seconds.")
                                | Step.Finishing work when work.IsCompleted ->
                                    let! result = work

                                    if receiving.IsNone then
                                        outcome <- Some result
                                    else
                                        step <- Step.Closing result
                                | _ -> ()

                            // Steps that wait only on the relay state.
                            match step with
                            | Step.AwaitingReceipt ->
                                match relay.receipt with
                                | Some(_, Some accepted) ->
                                    relay <-
                                        { relay with
                                            receipt = None
                                            plainSessionCreated = relay.plainSessionCreated || accepted }

                                    step <- Step.Reading(read ())
                                | _ -> ()
                            | Step.Draining _ when relay.pending.IsEmpty && outcome.IsNone ->
                                match (if relay.quitRequested then None else finishInput) with
                                | Some finish -> step <- Step.Finishing(finish stop.Token)
                                | None -> outcome <- Some(Ok())
                            | _ -> ()

                        return None
                    with failure ->
                        return Some(ExceptionDispatchInfo.Capture failure)
                }

            // A blocked send, standalone draining, and the notification read stop before the relay returns.
            // A pending input read is not joined: standard input cannot always be cancelled.
            stop.Cancel()

            let owned: Task list =
                [ match step with
                  | Step.Sending(_, work) -> yield work
                  | Step.Finishing work -> yield work
                  | _ -> ()
                  match receiving with
                  | Some work -> yield work
                  | None -> () ]

            let! _ = Task.WhenAny(Task.WhenAll owned)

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
