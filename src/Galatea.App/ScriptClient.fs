namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol

module internal ScriptClient =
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
            use outputGate = new SemaphoreSlim(1, 1)
            let pendingGate = obj ()
            let pending = Dictionary<string, ResizeArray<string>>()
            let selector = Guid.NewGuid().ToString("N")
            let mutable plainSessionCreated = false
            let mutable quitRequested = false
            let mutable quitConfirmed = false
            let mutable plainReceipt: (string * TaskCompletionSource<bool>) option = None

            let addPending request =
                lock pendingGate (fun () ->
                    let id = Request.id request

                    let kinds =
                        match pending.TryGetValue id with
                        | true, kinds -> kinds
                        | _ ->
                            let kinds = ResizeArray()
                            pending[id] <- kinds
                            kinds

                    kinds.Add(Request.responseKind request))

            let acknowledge id (kind: string option) =
                lock pendingGate (fun () ->
                    match plainReceipt with
                    | Some(expected, receipt) when expected = id && (kind.IsNone || kind = Some "accepted") ->
                        receipt.TrySetResult((kind = Some "accepted")) |> ignore
                    | _ -> ()

                    match pending.TryGetValue id with
                    | true, kinds ->
                        let index =
                            match kind with
                            | Some kind -> kinds.IndexOf kind
                            | None -> 0

                        if index >= 0 then
                            kinds.RemoveAt index

                            if kinds.Count = 0 then
                                pending.Remove id |> ignore
                    | _ -> ())

            let hasPending () =
                lock pendingGate (fun () -> pending.Count > 0)

            let emit notification =
                task {
                    do! outputGate.WaitAsync stop.Token

                    try
                        do! output.WriteLineAsync((Protocol.encode notification).AsMemory(), stop.Token)
                        do! output.FlushAsync(stop.Token)
                    finally
                        outputGate.Release() |> ignore
                }

            let receive =
                task {
                    let mutable reading = true

                    while reading do
                        let! packet = connection.Read stop.Token

                        match packet with
                        | None ->
                            reading <- false

                            if hasPending () then
                                invalidOp "Backend disconnected before acknowledging input."
                        | Some(Error detail) -> invalidOp detail
                        | Some(Ok notification) ->
                            do! emit notification

                            match notification with
                            | Notification.Quitting _ -> lock pendingGate (fun () -> quitConfirmed <- true)
                            | _ -> ()

                            match Response.key notification with
                            | Some(id, kind) -> acknowledge id kind
                            | None -> ()
                }

            try
                let reader = LineReader(input, ClientLimits.maxObjectUtf8Bytes)
                let mutable reading = true

                while reading do
                    let next = reader.Read stop.Token
                    let! _ = Task.WhenAny(next :> Task, receive :> Task)

                    if receive.IsCompleted then
                        do! receive
                        raise (IOException "Backend disconnected.")

                    let! packet = next

                    match packet with
                    | None -> reading <- false
                    | Some line ->
                        let mutable plain = false

                        let request =
                            line
                            |> Result.mapError (fun text ->
                                { id = None
                                  session = None
                                  text = text })
                            |> Result.bind (fun line ->
                                if line.TrimStart().StartsWith("{", StringComparison.Ordinal) then
                                    Protocol.decode ClientLimits.maxObjectUtf8Bytes line
                                else
                                    plain <- true
                                    let directory = if plainSessionCreated then None else Some workdir

                                    Ok(
                                        Request.Message
                                            { id = Guid.NewGuid().ToString("N")
                                              target = MessageTarget.Selector(selector, directory, None, None)
                                              text = line
                                              attachments = []
                                              captures = []
                                              context_only = false
                                              capture = None }
                                    ))

                        match request with
                        | Error problem -> do! emit (Notification.Problem problem)
                        | Ok request ->
                            let id = Request.id request

                            let receipt =
                                TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                            if plain then
                                lock pendingGate (fun () -> plainReceipt <- Some(id, receipt))

                            match request with
                            | Request.QuitAgent _ ->
                                quitRequested <- true
                                reading <- false
                            | _ -> ()

                            addPending request
                            let sending = connection.Send(request, stop.Token)
                            let! _ = Task.WhenAny(sending :> Task, receive :> Task)

                            if receive.IsCompleted then
                                // A failed consumer cannot drain a backpressured send.
                                if not (lock pendingGate (fun () -> quitConfirmed)) then
                                    stop.Cancel()

                                try
                                    let! _ = sending
                                    ()
                                // The transport reports a failed send; draining only needs the send to finish.
                                with _ ->
                                    ()

                                do! receive

                                if not (lock pendingGate (fun () -> quitConfirmed)) then
                                    raise (
                                        IOException(
                                            if quitRequested then
                                                "Backend disconnected before confirming agent shutdown."
                                            else
                                                "Backend disconnected."
                                        )
                                    )

                            let! sent = sending

                            match sent with
                            | Ok() when plain ->
                                let! _ = Task.WhenAny(receipt.Task :> Task, receive :> Task)

                                if not receipt.Task.IsCompleted then
                                    do! receive
                                    raise (IOException "Backend disconnected before acknowledging input.")

                                let! accepted = receipt.Task
                                plainSessionCreated <- plainSessionCreated || accepted
                            | Ok() -> ()
                            | Error problem ->
                                acknowledge id (Some(Request.responseKind request))
                                do! emit (Notification.Problem problem)

                            if plain then
                                lock pendingGate (fun () -> plainReceipt <- None)
                // Both launch modes finish receipts before applying their EOF policy.
                let acknowledged =
                    task {
                        while hasPending () do
                            if receive.IsCompleted then
                                do! receive

                            do! Task.Delay(10, stop.Token)
                    }

                do! acknowledged.WaitAsync(TimeSpan.FromSeconds 15., stop.Token)

                match (if quitRequested then None else finishInput) with
                | Some finish ->
                    let finishing = finish stop.Token
                    let! _ = Task.WhenAny(finishing :> Task, receive :> Task)

                    if receive.IsFaulted || receive.IsCanceled then
                        stop.Cancel()

                        try
                            let! _ = finishing
                            ()
                        with :? OperationCanceledException ->
                            ()

                        do! receive

                    let! outcome = finishing
                    do! receive

                    match outcome with
                    | Ok() -> ()
                    | Error detail -> invalidOp detail
                | None -> ()

                if receive.IsCompleted then
                    do! receive
            finally
                stop.Cancel()

            try
                do! receive
            with :? OperationCanceledException ->
                ()
        }

    let relay workdir connection input output cancellation =
        relayCore None workdir connection input output cancellation

    let relayAndDrain finishInput workdir connection input output cancellation =
        relayCore (Some finishInput) workdir connection input output cancellation
