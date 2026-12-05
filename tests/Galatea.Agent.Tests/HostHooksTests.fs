module internal Galatea.Agent.HostHooksTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let hookTests =
    [
        testCaseTask "Stop hooks pause completion up to three times and a tool turn resets the count"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            stop = fun _ text _ -> Task.FromResult(Error("revise " + text))
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "before tools" [])
                f.model.Reply(fun _ -> turn "" [ call "probe" "probe" "read" ])

                for n in 1..4 do
                    f.model.Reply(fun _ -> turn (string n) [])

                send f s.id "work"
                do! settle f

                let reasons =
                    f.Bodies s.id
                    |> List.choose (function
                        | MessageBody.Input(Source.System "hook:stop", [ Part.Text text ]) -> Some text
                        | _ -> None)

                Expect.equal
                    reasons
                    [ "revise before tools"; "revise 1"; "revise 2"; "revise 3" ]
                    "each block feeds another request until the cap"

                Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the fourth natural turn ends"
            }

        testCaseTask "incomplete turns store partial output without replaying or executing tool calls"
        <| fun () ->
            task {
                let calls = [ call "discard" "probe" "{}" ]

                for stop, calls, reason in
                    [
                        StopReason.OutputLimit, calls, "output limit"
                        StopReason.ContextLimit, calls, "context limit"
                        StopReason.Other "content_filter", calls, "content_filter"
                        StopReason.Natural, calls, "natural stop with tool calls"
                        StopReason.ToolUse, [], "tool use without calls"
                    ] do
                    let mutable hooks = 0

                    use f =
                        fixture (fun config ->
                            { config with
                                stop =
                                    fun _ _ _ ->
                                        hooks <- hooks + 1
                                        Task.FromResult(Ok())
                            })

                    let session = createdIn f (settings PermissionMode.Ask)

                    let partial =
                        { turn "partial answer" calls with
                            reasoning = Some "partial reasoning"
                            native = Some """{"replay":"may contain a tool call"}"""
                            stop = stop
                        }

                    f.model.Reply(fun _ -> partial)
                    send f session.id "work"
                    do! settle f
                    Expect.equal hooks 0 "incomplete turns do not run Stop hooks"
                    Expect.isEmpty (f.store.Tasks session.id) "no task was admitted"
                    Expect.equal (f.host.State session.id) (Some SessionState.Idle) "the step ends cleanly"

                    match f.Bodies session.id with
                    | [ MessageBody.Input _; MessageBody.Assistant stored; MessageBody.Notice notice ] ->
                        let expectedStop =
                            if stop = StopReason.Natural then
                                StopReason.Other "the model reported a natural stop with tool calls"
                            else
                                stop

                        Expect.equal
                            stored
                            { partial with
                                calls = []
                                native = None
                                stop = expectedStop
                            }
                            "only replay data and a contradictory natural stop change"

                        Expect.stringContains notice reason "visible incomplete-stop reason"

                        match Loop.childOutcome (Some(MessageBody.Assistant stored)) with
                        | Outcome.Failed text ->
                            Expect.stringContains text reason "child fails with the stop reason"
                            Expect.stringContains text "partial answer" "child keeps useful partial text"
                        | outcome -> failtestf "Expected failed child outcome, got %O" outcome
                    | bodies -> failtestf "Expected a partial assistant and notice, got %O" bodies

                    Expect.isTrue (Loop.completeToolHistory (f.store.Path session.id)) "the history is replayable"

                    f.model.Reply(fun request ->
                        Expect.isTrue
                            (Loop.completeToolHistory request.messages)
                            "the next model receives paired history"

                        turn "recovered" [])

                    send f session.id "retry"
                    do! settle f

                    Expect.equal
                        (List.last (f.Bodies session.id))
                        (MessageBody.Assistant(turn "recovered" []))
                        "can continue"
            }

        testCaseTask "a user message queued during a Stop hook resets the block count for its turn"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let resume =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun c ->
                        { c with
                            stop =
                                fun _ text cancellation ->
                                    task {
                                        match text with
                                        | "pause" ->
                                            entered.TrySetResult() |> ignore
                                            do! resume.Task.WaitAsync cancellation
                                            return Error "last block on the old input"
                                        | _ -> return Error "revise"
                                    }
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "first" [])
                f.model.Reply(fun _ -> turn "pause" [])

                for n in 1..4 do
                    f.model.Reply(fun _ -> turn (string n) [])

                send f s.id "initial input"
                do! entered.Task.WaitAsync within
                send f s.id "new input"
                resume.SetResult()
                do! settle f

                Expect.equal f.model.Requests.Length 6 "the new input gets its own three blocks"

                Expect.equal
                    (f.model.Requests[2].messages |> List.last |> _.body)
                    (MessageBody.Input(Source.User, [ Part.Text "new input" ]))
                    "queued input starts the next request"
            }

        testCaseTask "interrupt cancels a pending Stop hook without adding its feedback"
        <| fun () ->
            task {
                let entered =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun c ->
                        { c with
                            stop =
                                fun _ text cancellation ->
                                    task {
                                        match text with
                                        | "wait" ->
                                            entered.TrySetResult() |> ignore
                                            do! Task.Delay(Timeout.InfiniteTimeSpan, cancellation)
                                            return Error "too late"
                                        | _ -> return Error "revise"
                                    }
                        })

                let s = createdIn f (settings PermissionMode.Ask)
                f.model.Reply(fun _ -> turn "first" [])
                f.model.Reply(fun _ -> turn "wait" [])
                send f s.id "work"
                do! entered.Task.WaitAsync within
                f.host.Interrupt s.id
                do! settle f

                Expect.equal
                    (List.last (f.Bodies s.id))
                    (MessageBody.Notice "Interrupted.")
                    "the interrupt ends the loop"

                Expect.equal f.model.Requests.Length 2 "no extra request after interruption"

                let state =
                    HostState.empty
                    |> HostState.incrementStopBlocks s.id
                    |> HostState.interrupt s.id

                Expect.equal (HostState.stopBlockCount s.id state) 0 "interrupt resets the counter"
            }
    ]
