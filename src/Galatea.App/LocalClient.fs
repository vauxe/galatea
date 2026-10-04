namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol

module internal LocalClient =
    let relay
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
            let mutable plainReceipt: (string * TaskCompletionSource<bool>) option = None

            let responseKind =
                function
                | Request.Message _
                | Request.Control _ -> "accepted"
                | Request.Sessions _ -> "sessions"
                | Request.Recall _ -> "recall"
                | Request.Workspace _ -> "workspace"
                | Request.Settings _ -> "settings"
                | Request.Rename _ -> "renamed"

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

                    kinds.Add(responseKind request))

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
                            | Notification.Accepted(id, _, _, _) -> acknowledge id (Some "accepted")
                            | Notification.Query(kind, id, _) -> acknowledge id (Some kind)
                            | Notification.Problem problem -> problem.id |> Option.iter (fun id -> acknowledge id None)
                            | _ -> ()
                }

            try
                let reader = LineReader(input, 1_048_576)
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
                            |> Result.mapError (fun text -> { id = None; text = text })
                            |> Result.bind (fun line ->
                                if line.TrimStart().StartsWith("{", StringComparison.Ordinal) then
                                    Protocol.decode 1_048_576 line
                                else
                                    plain <- true
                                    let directory = if plainSessionCreated then None else Some workdir

                                    Ok(
                                        Request.Message
                                            { id = Guid.NewGuid().ToString("N")
                                              session = Some selector
                                              session_id = None
                                              text = line
                                              workdir = directory
                                              attachments = []
                                              captures = []
                                              model = None
                                              reasoning_effort = None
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

                            addPending request
                            let sending = connection.Send(request, stop.Token)
                            let! _ = Task.WhenAny(sending :> Task, receive :> Task)

                            if receive.IsCompleted then
                                // A failed consumer cannot drain a backpressured send.
                                stop.Cancel()

                                try
                                    let! _ = sending
                                    ()
                                with _ ->
                                    ()

                                do! receive
                                raise (IOException "Backend disconnected.")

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
                                acknowledge id (Some(responseKind request))
                                do! emit (Notification.Problem problem)

                            if plain then
                                lock pendingGate (fun () -> plainReceipt <- None)
                // EOF closes this client after its receipts, not after the agent's task.
                let acknowledged =
                    task {
                        while hasPending () do
                            if receive.IsCompleted then
                                do! receive

                            do! Task.Delay(10, stop.Token)
                    }

                do! acknowledged.WaitAsync(TimeSpan.FromSeconds 15., stop.Token)

                if receive.IsCompleted then
                    do! receive
            finally
                stop.Cancel()

            try
                do! receive
            with :? OperationCanceledException ->
                ()
        }
