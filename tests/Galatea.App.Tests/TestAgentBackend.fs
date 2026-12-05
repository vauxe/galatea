namespace Galatea.App.Backend

open System
open System.Threading
open System.Threading.Tasks
open Galatea.App.Transport
open Galatea.TestSupport

module internal TestAgentBackend =
    let withClient factory directory exercise (cancellation: CancellationToken) =
        task {
            use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            stop.CancelAfter(TimeSpan.FromSeconds 45.)

            let listening =
                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let server =
                AgentBackend.start factory directory None ignore listening.SetResult stop.Token

            let! result =
                withAsyncCleanup
                    (fun () ->
                        task {
                            let! _ = Task.WhenAny(listening.Task, server).WaitAsync stop.Token

                            if not listening.Task.IsCompletedSuccessfully then
                                let! startup = server

                                return
                                    startup
                                    |> Result.bind (fun () -> Error "The test host exited before listening.")
                            else
                                match! SocketClientConnection.AttachRunning(directory, stop.Token) with
                                | Error detail -> return Error detail
                                | Ok connection ->
                                    return!
                                        withAsyncCleanup (fun () -> exercise connection stop.Token) (fun () ->
                                            task { do! connection.Close() })
                        })
                    (fun () ->
                        task {
                            do! stop.CancelAsync()
                            let! _ = server.WaitAsync(TimeSpan.FromSeconds 10.)
                            return ()
                        })

            return server.Result |> Result.bind (fun () -> result)
        }
