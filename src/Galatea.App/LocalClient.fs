namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Tui

module internal LocalClient =
    let relay (connection: Connection) (input: Stream) (output: TextWriter) (cancellation: CancellationToken) =
        task {
            use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            use outputGate = new SemaphoreSlim(1, 1)
            let pendingGate = obj ()
            let pending = Dictionary<string, int>()
            let selector = Guid.NewGuid().ToString("N")

            let addPending id =
                lock pendingGate (fun () ->
                    let count =
                        match pending.TryGetValue id with
                        | true, count -> count
                        | _ -> 0

                    pending[id] <- count + 1)

            let acknowledge id =
                lock pendingGate (fun () ->
                    match pending.TryGetValue id with
                    | true, count when count > 1 -> pending[id] <- count - 1
                    | true, _ -> pending.Remove id |> ignore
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
                            | Notification.Accepted(id, _, _, _)
                            | Notification.Query(_, id, _) -> acknowledge id
                            | Notification.Problem problem -> problem.id |> Option.iter acknowledge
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
                        let request =
                            line
                            |> Result.mapError (fun text -> { id = None; text = text })
                            |> Result.bind (fun line ->
                                if line.TrimStart().StartsWith("{", StringComparison.Ordinal) then
                                    Protocol.decode 1_048_576 line
                                else
                                    Ok(
                                        Request.Message
                                            { id = Guid.NewGuid().ToString("N")
                                              session = Some selector
                                              session_id = None
                                              text = line
                                              workdir = None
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
                            addPending id
                            let! sent = connection.Send(request, stop.Token)

                            match sent with
                            | Ok() -> ()
                            | Error problem ->
                                acknowledge id
                                do! emit (Notification.Problem problem)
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
