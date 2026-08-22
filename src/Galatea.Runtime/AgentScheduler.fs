namespace Galatea.Runtime

open System.Threading
open System.Threading.Tasks

module AgentScheduler =

    let drain maximumConcurrent maximumSteps settings store excludedThreads cancellation =
        if maximumConcurrent < 1 then
            invalidArg (nameof maximumConcurrent) "scheduler concurrency must be positive"

        if maximumSteps < 1 then
            invalidArg (nameof maximumSteps) "scheduler batch size must be positive"

        let rec advance completed =
            task {
                let remaining = maximumSteps - completed

                if remaining = 0 then
                    return Ok completed
                else
                    let width = min maximumConcurrent remaining

                    let calls =
                        Array.init width (fun _ ->
                            AgentLoop.advanceExcludingThreads settings store (excludedThreads ()) cancellation)

                    let! results = Task.WhenAll calls

                    match
                        results
                        |> Array.tryPick (function
                            | Error failure -> Some failure
                            | Ok _ -> None)
                    with
                    | Some failure -> return Error failure
                    | None ->
                        let progressed =
                            results
                            |> Array.sumBy (function
                                | Ok AgentLoopStep.OperationProcessed -> 1
                                | Ok AgentLoopStep.Idle
                                | Ok AgentLoopStep.RetryLater
                                | Error _ -> 0)

                        if progressed = 0 then
                            return Ok completed
                        else
                            return! advance (completed + progressed)
            }

        advance 0
