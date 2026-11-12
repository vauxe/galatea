module Galatea.Runtime.TaskRecoveryTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private turnResponse items =
    let hasTool =
        items
        |> List.exists (function
            | ModelItem.ToolCall _ -> true
            | _ -> false)

    { billedResponse 10L 10L items with
        stopReason = if hasTool then StopReason.ToolUse else StopReason.Natural }

let private request (store: Store) session =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    sessionRequest store session ([ "scan"; "delegate"; "write"; "merge" ] |> List.map declaration)
    |> withFacts (fun f -> { f with prefixDigest = "instructions" })

let private commit (store: Store) session items =
    let _, observation = store.BeginModelStep(request store session, now ()) |> ok

    store.CommitTurn(limits, observation.id, turnResponse items, allowExec, now ())
    |> ok
    |> fun (_, calls, _) -> calls

let private settings model tools =
    { execSettings tools model with
        operationTimeout = TimeSpan.FromSeconds 10. }

let tests =
    testList
        "task recovery"
        [ testList
              "e2e"
              [ testCaseTask
                    "parallel artifacts and retained input survive interrupted compaction before verified completion"
                <| fun () ->
                    temporary (fun root ->
                        task {
                            let! parent, children, reference, compactCall, interruptedObservation =
                                task {
                                    use store = Store.openDirectory root |> ok

                                    let receipt =
                                        admitAt
                                            store
                                            root
                                            [ "scan"; "delegate"; "write"; "merge"; "check" ]
                                            "main"
                                            "start"
                                            "Combine independent artifacts with the retained input and verify the total."

                                    control
                                        store
                                        receipt.session
                                        "goal"
                                        (SessionControl.Goal(
                                            0L,
                                            Some(exact "Produce total.txt with the verified total.")
                                        ))

                                    let scan = commit store receipt.session [ toolCall "scan" ] |> List.exactlyOne
                                    let _, observation = store.StartTool(scan.id, now ()) |> ok
                                    let bytes = Utf8.encode (String.replicate 20000 "0\n" + "12\n")

                                    let reference =
                                        store.RetainContent(
                                            limits.maxReferencedBytes,
                                            "text/plain",
                                            Some(exact "Large input; read the retained bytes."),
                                            bytes
                                        )
                                        |> ok

                                    let refContent =
                                        AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok

                                    store.CompleteTool(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(Some refContent),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let calls =
                                        commit
                                            store
                                            receipt.session
                                            [ toolCallArgs "left" "delegate" "{}"
                                              toolCallArgs "right" "delegate" "{}" ]

                                    let children =
                                        calls
                                        |> List.mapi (fun index call ->
                                            let _, obs = store.StartTool(call.id, now ()) |> ok

                                            let child =
                                                store.StartChild(
                                                    limits,
                                                    call.id,
                                                    { definition = exact (string ((index + 1) * 10))
                                                      inputs = body "Write your integer to a private artifact."
                                                      binding =
                                                        { call.binding with
                                                            tools = set [ "write" ] }
                                                      goal = false }
                                                )
                                                |> ok

                                            store.CompleteTool(
                                                limits,
                                                obs.id,
                                                CallOutcome.Returned(Some(body "Child is pending.")),
                                                now ()
                                            )
                                            |> ok
                                            |> ignore

                                            child)

                                    let barrier =
                                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                    let gate = obj ()
                                    let mutable started = 0

                                    let writer =
                                        simpleTool "write" (fun context _ cancellation ->
                                            task {
                                                lock gate (fun () ->
                                                    started <- started + 1

                                                    if started = 2 then
                                                        barrier.TrySetResult() |> ignore)

                                                do! barrier.Task.WaitAsync(cancellation)
                                                let child = store.Session context.session |> ok |> Option.get
                                                let value = child.assignment.Value.definition |> ExactText.value

                                                File.WriteAllText(
                                                    Path.Combine(root, SessionId.toText child.id + ".txt"),
                                                    value
                                                )

                                                return CallOutcome.Returned(Some(body "Artifact written."))
                                            })

                                    let childModel =
                                        modelTurn (fun context req _ ->
                                            Expect.equal
                                                req.purpose
                                                ModelPurpose.Respond
                                                "ordinary children need no goal policy"

                                            let exists =
                                                File.Exists(
                                                    Path.Combine(root, SessionId.toText context.session + ".txt")
                                                )

                                            let items =
                                                if exists then
                                                    [ ModelItem.Text(body "Artifact ready.") ]
                                                else
                                                    [ toolCall "write" ]

                                            Task.FromResult(CallOutcome.Returned(turnResponse items)))

                                    let execution = Execution(store, settings childModel [ writer ])
                                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                                    let mutable active = true

                                    while active do
                                        for child in children do
                                            let! _ = execution.Step(child, timeout.Token)
                                            ()

                                        active <-
                                            children
                                            |> List.exists (fun child ->
                                                let state = store.SessionState child |> ok

                                                state = SessionState.Runnable
                                                || state = SessionState.Running
                                                || (store.ActiveCalls(session = child)
                                                    |> ok
                                                    |> List.exists (fun (_, s) ->
                                                        s = CallState.Admitted || s = CallState.Running)))

                                        if active then
                                            do! Task.Delay(5, timeout.Token)

                                    Expect.equal started 2 "both artifact writes overlap and execute once"
                                    store.AdvanceChildren(limits, now ()) |> ok |> ignore
                                    let current = request store receipt.session

                                    let compact =
                                        store.CompactionRequest(
                                            current,
                                            current.conversation.Length - current.inputs.Length,
                                            128000L,
                                            96_000L,
                                            limits
                                        )
                                        |> ok
                                        |> Option.get

                                    let call, obs = store.BeginCompaction(compact, now ()) |> ok
                                    return receipt.session, children, reference, call.id, obs.id
                                }

                            use store = Store.openDirectory root |> ok
                            let totalPath = Path.Combine(root, "total.txt")

                            let merge =
                                simpleTool "merge" (fun context _ _ ->
                                    Expect.equal context.session parent "only the parent integrates"

                                    let original =
                                        (store.ReadContent(reference, 0L, 50000, 65536) |> ok |> Utf8.decode)
                                            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                        |> Array.sumBy int

                                    let parts =
                                        children
                                        |> List.sumBy (fun child ->
                                            File.ReadAllText(Path.Combine(root, SessionId.toText child + ".txt"))
                                            |> int)

                                    File.WriteAllText(totalPath, string (original + parts))
                                    Task.FromResult(CallOutcome.Returned(Some(body "Combined artifact written."))))

                            let check =
                                simpleTool "check" (fun _ _ _ ->
                                    let verdict = if File.ReadAllText totalPath = "42" then "pass" else "fail"

                                    Task.FromResult(
                                        CallOutcome.Returned(Some(body ("{\"verdict\":\"" + verdict + "\"}")))
                                    ))

                            let mutable summaries = 0

                            let model =
                                modelTurn (fun _ req _ ->
                                    let items =
                                        match req.purpose with
                                        | ModelPurpose.Compact _ ->
                                            summaries <- summaries + 1

                                            [ ModelItem.Text(
                                                  body
                                                      "The scan retained the original numeric input. Two children wrote independent artifacts; combine them and run the total check."
                                              ) ]
                                        | ModelPurpose.Respond ->
                                            Expect.isGreaterThan
                                                summaries
                                                0
                                                "explicitly resumed compaction finishes before task work"

                                            let checkedPass =
                                                req.conversation
                                                |> List.exists (function
                                                    | TranscriptItem.ToolResult(_, r) ->
                                                        Content.preview r = "{\"verdict\":\"pass\"}"
                                                    | _ -> false)

                                            if not (File.Exists totalPath) then
                                                [ toolCall "merge" ]
                                            elif not checkedPass then
                                                [ toolCallArgs "check-total" "check" "{\"name\":\"total\"}" ]
                                            else
                                                [ toolCallArgs
                                                      "complete"
                                                      "goal_decide"
                                                      """{"action":"complete","reason":"The final artifact is ready."}""" ]

                                    Task.FromResult(CallOutcome.Returned(turnResponse items)))

                            let execution = Execution(store, settings model [ merge; check ])
                            execution.Recover()

                            Expect.isTrue
                                (store.Controls parent |> ok).paused
                                "interrupted compaction requires explicit resume"

                            control store parent "resume-after-restart" SessionControl.Resume
                            control store parent "compact-after-restart" SessionControl.Compact
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            do! execution.RunUntilIdle(parent, timeout.Token)

                            Expect.equal
                                (File.ReadAllText totalPath)
                                "42"
                                "real artifacts include the retained input and both child results"

                            Expect.equal
                                (store.Goal parent |> ok |> Option.get).state
                                GoalState.Completed
                                "only checked work succeeds"

                            Expect.equal summaries 1 "one successful summary after interruption"

                            let observations =
                                store.Observations() |> ok |> List.filter (fun o -> o.id = compactCall)

                            Expect.equal observations.Length 1 "the interrupted summary request is never replayed"

                            Expect.equal
                                observations.Head.id
                                interruptedObservation
                                "the abandoned CallObservation remains evidence"

                            for child in children do
                                Expect.equal
                                    (store.SessionState child |> ok)
                                    SessionState.Idle
                                    "children are not restarted"

                            Expect.isEmpty (store.PendingChildren parent |> ok) "reports are delivered once"
                            execution.Recover()
                            do! execution.RunUntilIdle(parent, timeout.Token)
                            Expect.equal summaries 1 "repeated recovery cannot duplicate completed work"
                        }) ] ]
