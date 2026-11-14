module Galatea.App.HostExecutionTests

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Core
open Galatea.Runtime
open Galatea.App.Fixtures

let private bounds =
    { ShellLimits.defaults with
        bufferedOutputBytes = 1_048_576L
        waitMilliseconds = 5000
        sessions = 8 }

type private Fixture =
    { store: Store
      root: string
      session: SessionId
      mount: Shell.Mount }

let private hasFile (f: Fixture) name = File.Exists(Path.Combine(f.root, name))

let private readFile (f: Fixture) name =
    File.ReadAllText(Path.Combine(f.root, name))

let private hasMarker f = hasFile f "marker"
let private readMarker f = readFile f "marker"

let private createSession (store: Store) root selector =
    store.AdmitMessage(
        limits,
        { requestId = Guid.NewGuid().ToString("N")
          selector = selector
          requestedWorkdir = None
          binding =
            { model = "fixture"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = set [ "shell" ] }
          content = body "Execute the requested task." }
    )
    |> ok
    |> _.session

let private withFixture enabled (test: Fixture -> Task<'T>) =
    withDirectory "galatea-host-approval-" (fun root ->
        task {
            let workspace = Path.Combine(root, "workspace")
            Directory.CreateDirectory workspace |> ignore
            use store = Store.openDirectory (Path.Combine(root, "state", "store")) |> ok
            use mount = Shell.createWithHost bounds limits None enabled None store |> ok

            return!
                test
                    { store = store
                      root = workspace
                      session = createSession store workspace "main"
                      mount = mount }
        })

let private hostTest name action =
    testCaseTask name (fun () -> withFixture true action)

let private hostOffTest name action =
    testCaseTask name (fun () -> withFixture false action)

let private prepareMany (f: Fixture) (mount: Shell.Mount) session arguments =
    let current = f.store.Session session |> ok |> Option.get

    if current.assignment.IsNone then
        f.store.AdmitMessage(
            limits,
            { requestId = Guid.NewGuid().ToString("N")
              selector = current.selector
              requestedWorkdir = None
              binding = current.binding
              content = body "Continue." }
        )
        |> ok
        |> ignore

    match f.store.PresentationEpoch session |> ok with
    | Some epoch -> f.store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    let history, envelopes = f.store.Conversation(session, limits) |> ok
    let inputs = f.store.PendingInputs session |> ok

    let _, turn =
        f.store.BeginModelStep(
            { facts =
                { session = session
                  purpose = ModelPurpose.Respond
                  imageDetailPolicy = ImageDetailPolicy.PerImage
                  binding = current.binding
                  prefix = body "test"
                  prefixDigest = "test"
                  tools = [ mount.adapter.declaration ]
                  inputs = inputs |> List.map _.id }
              conversation = Transcript.appendInputs history inputs
              envelopes = envelopes },
            now ()
        )
        |> ok

    let _, calls, _ =
        f.store.CommitTurn(
            limits,
            turn.id,
            { items =
                arguments
                |> List.mapi (fun index raw ->
                    ModelItem.ToolCall
                        { name = mount.adapter.declaration.name
                          providerCallId = "shell-" + string index
                          arguments = exact raw })
              envelope = None
              visibleReasoning = None
              stopReason = StopReason.ToolUse
              usage = ModelUsage.unknown },
            (fun id call -> mount.adapter.prepare id call |> Result.map _.resources),
            now ()
        )
        |> ok

    calls

let private prepare f mount session arguments =
    prepareMany f mount session [ arguments ] |> List.exactlyOne

let private prepareOwn (f: Fixture) arguments = prepare f f.mount f.session arguments

let private executeBefore deadline (f: Fixture) (mount: Shell.Mount) (call: Call) cancellation =
    let _, observation = f.store.StartTool(call.id, now ()) |> ok

    let tool =
        match call.target with
        | CallTarget.Tool(tool, _) -> tool
        | _ -> failtest "expected tool"

    let context =
        { session = call.session
          binding = call.binding
          callId = call.id
          deadline = deadline
          stream = ignore
          observeUsage = ignore }

    task {
        let! result = executePrepared limits mount.adapter context tool cancellation
        f.store.CompleteTool(limits, observation.id, result, now ()) |> ok |> ignore
        return result
    }

let private executeAsync f mount call cancellation =
    executeBefore (Instant(DateTimeOffset.UtcNow.AddSeconds(20.).ToUnixTimeMilliseconds())) f mount call cancellation

let private wait (work: Task<'a>) =
    work.WaitAsync(TimeSpan.FromSeconds 10.)

let private execute f mount call =
    executeAsync f mount call CancellationToken.None |> wait

let private start (f: Fixture) call cancellation =
    executeAsync f f.mount call cancellation

let private invoke f mount session arguments =
    task {
        let call = prepare f mount session arguments
        let! result = execute f mount call
        return call.id, result
    }

let private invokeOwn (f: Fixture) arguments = invoke f f.mount f.session arguments

let private returned =
    function
    | CallOutcome.Returned(Some content) ->
        match AgentContent.parts content with
        | ContentPart.Text text :: _ -> parseJson (ExactText.value text)
        | _ -> failtest "Expected metadata."
    | other -> failtestf "Expected returned output: %A" other

// A returned shell snapshot can precede command completion, even for a short command.
let private completed (f: Fixture) result =
    task {
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        let mutable snapshot = returned result

        while snapshot.GetProperty("command_state").GetString() = "running" do
            if timeout.IsCancellationRequested then
                failtestf "Command did not finish: %O" snapshot

            let call =
                prepareOwn
                    f
                    (json
                        {| operation = "interact"
                           session = snapshot.GetProperty("session").GetString()
                           wait_ms = 100 |})

            let! next = start f call timeout.Token |> wait
            snapshot <- returned next

        Expect.equal (snapshot.GetProperty("command_state").GetString()) "exited" (string snapshot)
        Expect.equal (snapshot.GetProperty("exit_code").GetInt32()) 0 (string snapshot)
        return snapshot
    }

let private refused =
    function
    | CallOutcome.Refused _ -> ()
    | other -> failtestf "Expected refusal: %A" other

let private awaitRefused work =
    task {
        let! outcome = wait work
        refused outcome
    }

let private awaitCompleted f work =
    task {
        let! outcome = wait work
        let! _ = completed f outcome
        ()
    }

let private hostCommandWithWait waitMs (f: Fixture) command =
    json
        {| operation = "run"
           target = "host"
           command = command
           cwd = f.root
           reason = "Manage a backend host file."
           permissions = {| unrestricted = true |}
           wait_ms = waitMs |}

let private hostCommand f command = hostCommandWithWait 1000 f command
let private request f command = invokeOwn f (hostCommand f command)

let private answer (f: Fixture) approval text =
    QuestionTool.answer limits f.store f.session approval text |> ok |> ignore

let private reviewResponse text =
    CallOutcome.Returned
        { items = [ ModelItem.Text(body text) ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.Natural
          usage =
            { ModelUsage.unknown with
                inputTokens = Some 17L
                outputTokens = Some 9L } }

let private withModelReviewClock clock reviewLimits (f: Fixture) respond test =
    task {
        let model _ =
            { imageDetailPolicy = ImageDetailPolicy.PerImage
              turn = respond }

        let reviewer =
            ToolApprovalReviewer.createWithClock clock reviewLimits limits 128_000L model f.store

        use mount =
            Shell.createWithHost bounds limits None true (Some reviewer) f.store |> ok

        return! test { f with mount = mount }
    }

let private withModelReviewLimits reviewLimits f respond test =
    withModelReviewClock now reviewLimits f respond test

let private withModelReview f respond test =
    withModelReviewLimits ApprovalLimits.defaults f respond test

let private reviewTest name respond action =
    hostTest name (fun f -> withModelReview f respond action)

let private approval (f: Fixture) call =
    f.store.ToolApproval call |> ok |> Option.get

let private pendingQuestion (f: Fixture) =
    (f.store.SessionStatus f.session |> ok |> Option.get).question |> Option.get

let private clientSnapshot (f: Fixture) =
    f.store.SessionStatus f.session
    |> ok
    |> Option.get
    |> ClientProjection.session limits (ToolAdapter.summarizer []) 128_000L

let private childReviews (f: Fixture) parent =
    f.store.Observations()
    |> ok
    |> List.filter (fun o -> (f.store.Call o.id |> ok).parent = Some parent)

let private allowed () =
    Task.FromResult(reviewResponse """{"outcome":"allow","rationale":"Authorized task."}""")

let private inspectionResponse id =
    CallOutcome.Returned
        { items =
            [ ModelItem.ToolCall
                  { name = "review_files"
                    providerCallId = id
                    arguments = exact """{"operation":"read","path":"evidence"}""" } ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.ToolUse
          usage = ModelUsage.unknown }

let private control (f: Fixture) operation =
    f.store.ApplyControl(limits, f.session, Guid.NewGuid().ToString("N"), InputSource.User, operation, now ())
    |> ok
    |> ignore

let private reviewEvidence (turn: TurnRequest) =
    turn.conversation
    |> List.pick (function
        | TranscriptItem.Input(_, content) -> Some(Content.preview content)
        | _ -> None)

let private withDatabase (f: Fixture) action =
    use connection =
        new SqliteConnection(
            SqliteConnectionStringBuilder(DataSource = Path.Combine(f.store.Directory, "agent.sqlite"), Pooling = false)
                .ToString()
        )

    connection.Open()
    use command = connection.CreateCommand()
    action command

let private metadata f id =
    withDatabase f (fun command ->
        command.CommandText <- "SELECT metadata FROM calls WHERE id = @id;"
        command.Parameters.AddWithValue("@id", CallId.toText id) |> ignore
        use reader = command.ExecuteReader()
        Expect.isTrue (reader.Read()) "call metadata exists"
        use doc = JsonDocument.Parse(reader.GetFieldValue<byte[]> 0)
        doc.RootElement.Clone())

let private compact (f: Fixture) =
    let current = f.store.Session f.session |> ok |> Option.get

    let turnRequest () =
        let history, envelopes = f.store.Conversation(f.session, limits) |> ok
        let inputs = f.store.PendingInputs f.session |> ok

        { facts =
            { session = f.session
              purpose = ModelPurpose.Respond
              imageDetailPolicy = ImageDetailPolicy.PerImage
              binding = current.binding
              prefix = body "test"
              prefixDigest = "test"
              tools = []
              inputs = inputs |> List.map _.id }
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes }

    let reply =
        { items = [ ModelItem.Text(body "Continue the open process.") ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.Natural
          usage = ModelUsage.unknown }

    let _, turn = f.store.BeginModelStep(turnRequest (), now ()) |> ok

    f.store.CommitTurn(
        limits,
        turn.id,
        reply,
        (fun id call -> f.mount.adapter.prepare id call |> Result.map _.resources),
        now ()
    )
    |> ok
    |> ignore

    let next = turnRequest ()

    let compaction =
        f.store.CompactionRequest(next, next.conversation.Length - next.inputs.Length, 128000L, 96000L, limits)
        |> ok
        |> Option.get

    let _, observation = f.store.BeginCompaction(compaction, now ()) |> ok

    f.store.CompleteCompaction(limits, observation.id, CallOutcome.Returned reply, now ())
    |> ok
    |> ignore

let private withAuthorizedService (f: Fixture) access respond test =
    let changes = Event<CallId>()

    let reviewer =
        respond
        |> Option.map (fun turn ->
            ToolApprovalReviewer.create
                limits
                128_000L
                (fun _ ->
                    { imageDetailPolicy = ImageDetailPolicy.PerImage
                      turn = turn })
                f.store)

    let coordinator = ToolAuthorizationCoordinator(f.store, reviewer, changes.Trigger)
    let mutable executions = 0

    let adapter =
        { declaration =
            ToolContracts.declaration
                "service_write"
                "Write fixture data."
                """{"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false}"""
          prepare =
            fun _ call ->
                Ok
                    { summary = CallSummary.generic call
                      resources = CallResources.execution None
                      run =
                        fun _ _ ->
                            executions <- executions + 1
                            Task.FromResult(CallOutcome.Returned(Some(body (ExactText.value call.arguments)))) } }

    let authority =
        { declaration = adapter.declaration
          identity = "configured-service-v1"
          boundary = "Fixture service account. All arguments to service_write; no per-file isolation." }

    let makeMount auth : Shell.Mount =
        { adapter = ToolAuthorizationPolicy.protect limits f.store coordinator access auth adapter
          approvalChanged = changes.Publish
          closeOwner = fun _ _ -> Task.FromResult(Ok())
          close = ignore }

    let session =
        f.store.AdmitMessage(
            limits,
            { requestId = Guid.NewGuid().ToString("N")
              selector = "service-task"
              requestedWorkdir = None
              binding =
                { model = "fixture"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = f.root
                  tools = set [ "service_write"; "delegate" ] }
              content = body "Use the fixture service for the requested task." }
        )
        |> ok
        |> _.session

    let service =
        { f with
            session = session
            mount = makeMount authority }

    test service (fun () -> executions) (fun (identity, restart) ->
        let auth = { authority with identity = identity }

        if restart then
            let fresh = ToolAuthorizationCoordinator(f.store, reviewer, changes.Trigger)

            { service.mount with
                adapter = ToolAuthorizationPolicy.protect limits f.store fresh access auth adapter }
        else
            makeMount auth)

let private serviceTest name access respond action =
    hostTest name (fun f -> withAuthorizedService f access respond action)

let tests =
    testList
        "host execution"
        [ testList
              "unit"
              [ testCase "host access defaults off and requires a boolean opt-in"
                <| fun () ->
                    let defaultCfg = Config.parse """{"model":{"kind":"stub"}}""" |> ok
                    Expect.equal defaultCfg.approvalMode ApprovalMode.Model "model review by default"
                    Expect.isFalse defaultCfg.hostExecution "default off"

                    Expect.equal
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"approval":"user"}}""" |> ok).approvalMode
                        ApprovalMode.User
                        "explicit user mode"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"approval":"allow"}}""")
                        "unknown mode refused"

                    Expect.isTrue
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"host_execution":true}}"""
                         |> ok)
                            .hostExecution
                        "explicit opt-in"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"host_execution":"true"}}""")
                        "no coercion"
                testCase "shared approval configuration has explicit policies and rejects ambiguous authority"
                <| fun () ->
                    let configured =
                        Config.parse
                            """{"model":{"kind":"stub"},"tools":{"approval":"user","authorization":{"service_write":"task","service_read":"call","shell":"deny","content":"allow"}}}"""
                        |> ok

                    Expect.equal configured.approvalMode ApprovalMode.User "shared reviewer"
                    Expect.equal configured.reviewLimits ApprovalLimits.defaults "fixed review budgets"

                    Expect.equal
                        configured.toolAccess
                        (Map.ofList
                            [ "service_write", ToolAccess.ReviewTask
                              "service_read", ToolAccess.ReviewCall
                              "shell", ToolAccess.Deny
                              "content", ToolAccess.Allow ])
                        "explicit policies"

                    for settings in
                        [ "\"authorization\":{\"shell\":\"task\"}"
                          "\"authorization\":{\"shell\":\"call\"}"
                          "\"authorization\":{\"ask_user\":\"call\"}"
                          "\"authorization\":{\"ask_user\":\"task\"}"
                          "\"authorization\":{\"x\":\"allow\",\"x\":\"deny\"}"
                          "\"authorization\":{\"x\":\"unknown\"}"
                          "\"authorization\":{\"\":\"call\"}" ] do
                        Expect.isError
                            (Config.parse ("""{"model":{"kind":"stub"},"tools":{""" + settings + "}}"))
                            "invalid authority rejected"
                testCase "approval snapshots round-trip and older wire messages remain valid"
                <| fun () ->
                    let old =
                        """{"session":"s","call":"c","target":"shell","target_kind":"tool","state":"running","sequence":1}"""

                    let baseline =
                        JsonSerializer.Deserialize<Galatea.Protocol.CallSnapshot>(old) |> nonNull

                    Expect.isNone baseline.approval "older messages omit review state"

                    for status in [ "reviewing"; "awaiting_user"; "approved"; "denied"; "failed"; "cancelled" ] do
                        let snapshot =
                            { baseline with
                                approval =
                                    Some
                                        { reviewer = "model"
                                          status = status
                                          rationale = "reason" } }

                        let decoded =
                            JsonSerializer.Deserialize<Galatea.Protocol.CallSnapshot>(json snapshot)
                            |> nonNull

                        Expect.equal decoded snapshot "typed review state survives transport"

                    let malformed =
                        old.TrimEnd('}')
                        + ",\"approval\":{\"reviewer\":\"model\",\"status\":\"trust-me\",\"rationale\":\"x\"}}"

                    Expect.throwsT<JsonException>
                        (fun () -> JsonSerializer.Deserialize<Galatea.Protocol.CallSnapshot>(malformed) |> ignore)
                        "unknown review state rejected"
                testCase "host requests reject relative paths, hidden fields, duplicate fields and oversized displays"
                <| fun () ->
                    for raw in
                        [ """{"operation":"run","target":"host","command":"pwd","cwd":"relative","reason":"test"}"""
                          """{"operation":"run","target":"host","command":"pwd","cwd":"/tmp","reason":"test","approved":true}"""
                          """{"operation":"run","target":"host","command":"pwd","command":"id","cwd":"/tmp","reason":"test"}"""
                          """{"operation":"run","target":"host","command":"pwd","cwd":"/tmp","reason":"test","permissions":{"read":["relative"]}}"""
                          """{"operation":"run","target":"host","command":"pwd","cwd":"/tmp","reason":"test","permissions":{"network":"true"}}"""
                          """{"operation":"run","target":"host","command":"pwd","cwd":"/tmp","reason":"test","permissions":{"network":true,"unrestricted":true}}"""
                          json
                              {| operation = "run"
                                 target = "host"
                                 command = String.replicate 8192 "x"
                                 cwd = "/tmp"
                                 reason = "test" |} ] do
                        Expect.isError (HostExecutionRequest.decode (exact raw)) "invalid request refused" ]
          testList
              "integration"
              [ reviewTest
                    "one call reviews, executes, records its decision and charges isolated review"
                    (fun _ turn _ ->
                        Expect.equal (turn.tools |> List.map _.name) [ "review_files" ] "inspection only"
                        Expect.isEmpty turn.envelopes "no main-model continuation"
                        Expect.equal turn.binding.tools (set [ "review_files" ]) "bounded inspection authority"
                        allowed ())
                    (fun f ->
                        task {
                            let! call, result = request f "printf x >> marker"
                            let! _ = completed f result
                            let payload = returned result
                            Expect.equal (payload.GetProperty("execution_target").GetString()) "host" "direct result"

                            Expect.equal
                                (payload.GetProperty("approval").GetProperty("status").GetString())
                                "approved"
                                "agent receives review status"

                            Expect.equal (readMarker f) "x" "executed once"
                            Expect.equal (approval f call).status ApprovalStatus.Approved "decision retained"
                            Expect.isEmpty (f.store.PendingQuestions f.session |> ok) "no manual prompt"

                            Expect.isError
                                (QuestionTool.answer limits f.store f.session call "Approve once")
                                "cannot replace model decision"

                            let review = childReviews f call |> List.exactlyOne
                            Expect.equal review.usage.inputTokens (Some 17L) "input usage"
                            Expect.equal review.usage.outputTokens (Some 9L) "output usage"

                            let record =
                                f.store.ConversationRecord("observation:" + CallId.toText review.id)
                                |> ok
                                |> Option.get

                            Expect.equal record.purpose (Some CallPurpose.HostReview) "explicit purpose persisted"

                            let project diag item =
                                ClientProjection.conversationEntries (ToolAdapter.summarizer []) f.session diag item

                            Expect.isEmpty (project false record) "review is not assistant speech"
                            Expect.isNonEmpty (project true record) "diagnostics remain"

                            Expect.isNonEmpty
                                (project false { record with purpose = None })
                                "ordinary model response visible"

                            Expect.isError
                                (f.store.ClaimToolExecution(f.session, call, "different-backend"))
                                "grant cannot be reused"
                        })
                testCaseTask "denial and malformed review are different states and never execute"
                <| fun () ->
                    task {
                        for text, expected in
                            [ """{"outcome":"deny","rationale":"Not authorized."}""", ApprovalStatus.Denied
                              "not-json", ApprovalStatus.Failed ] do
                            do!
                                withFixture true (fun f ->
                                    withModelReview f (fun _ _ _ -> Task.FromResult(reviewResponse text)) (fun f ->
                                        task {
                                            let! call, result = request f "touch marker"
                                            refused result
                                            Expect.equal (approval f call).status expected "typed review outcome"
                                            Expect.isFalse (hasMarker f) "no process"
                                        }))
                    }
                reviewTest
                    "provider exceptions fail review without executing"
                    (fun _ _ _ -> failwith "provider unavailable")
                    (fun f ->
                        task {
                            let! call, result = request f "touch marker"
                            refused result
                            Expect.equal (approval f call).status ApprovalStatus.Failed "failure is not denial"
                            Expect.isFalse (hasMarker f) "no process"
                        })
                hostTest "continuous guidance changes exhaust the separate attempt limit without execution" (fun f ->
                    let mutable reviews = 0

                    withModelReview
                        f
                        (fun _ _ _ ->
                            reviews <- reviews + 1
                            createSession f.store f.root "main" |> ignore
                            allowed ())
                        (fun f ->
                            task {
                                let! call, result = request f "touch marker"
                                refused result
                                Expect.equal reviews 3 "three evidence attempts including the first"

                                Expect.equal
                                    (approval f call).status
                                    ApprovalStatus.Failed
                                    "no stale verdict accepted"

                                Expect.stringContains
                                    (approval f call).rationale
                                    "attempt limit"
                                    "incomplete rather than denial"

                                Expect.isFalse (hasMarker f) "no process"
                            }))
                testCaseTask "changed Goal definitions refresh both allow and deny decisions"
                <| fun () ->
                    task {
                        for firstOutcome in [ "allow"; "deny" ] do
                            do!
                                withFixture true (fun f ->
                                    let mutable reviews = 0

                                    withModelReview
                                        f
                                        (fun _ turn _ ->
                                            reviews <- reviews + 1

                                            if reviews = 1 then
                                                control
                                                    f
                                                    (SessionControl.Goal(
                                                        0L,
                                                        Some(exact "Inspect only; do not write files.")
                                                    ))

                                                Task.FromResult(
                                                    reviewResponse (
                                                        json
                                                            {| outcome = firstOutcome
                                                               rationale = "Outdated evidence" |}
                                                    )
                                                )
                                            else
                                                Expect.equal turn.conversation.Length 1 "old review history discarded"
                                                let evidence = reviewEvidence turn

                                                Expect.stringContains
                                                    evidence
                                                    "Inspect only; do not write files."
                                                    "new objective included"

                                                Expect.stringContains
                                                    evidence
                                                    "\"source\":\"user\""
                                                    "goal authority attributed"

                                                Task.FromResult(
                                                    reviewResponse
                                                        """{"outcome":"deny","rationale":"User requires inspection only."}"""
                                                ))
                                        (fun f ->
                                            task {
                                                let! call, result = request f "touch marker"
                                                refused result
                                                Expect.equal reviews 2 "one fresh review"

                                                Expect.equal
                                                    (approval f call).rationale
                                                    "User requires inspection only."
                                                    "fresh decision retained"

                                                Expect.isFalse (hasMarker f) "no stale execution"
                                            }))
                    }
                hostTest "new user guidance refreshes evidence and permits a fresh approval" (fun f ->
                    let mutable reviews = 0

                    withModelReview
                        f
                        (fun _ turn _ ->
                            reviews <- reviews + 1

                            if reviews = 1 then
                                createSession f.store f.root "main" |> ignore
                            else
                                Expect.equal turn.conversation.Length 1 "fresh reviewer conversation"

                            allowed ())
                        (fun f ->
                            task {
                                let! _, result = request f "touch marker"
                                let! _ = completed f result
                                Expect.equal reviews 2 "refreshed once"
                                Expect.isTrue (hasMarker f) "fresh approval executed"
                            }))
                hostTest "clearing automatic pursuit does not revoke admitted action evidence" (fun f ->
                    control f (SessionControl.Goal(0L, Some(exact "Write marker.")))
                    let mutable reviews = 0

                    withModelReview
                        f
                        (fun _ _ _ ->
                            reviews <- reviews + 1
                            control f (SessionControl.Goal(1L, None))
                            allowed ())
                        (fun f ->
                            task {
                                let! _, result = request f "touch marker"
                                returned result |> ignore
                                Expect.equal reviews 1 "goal state changes are not authorization revisions"
                            }))
                testCaseTask "model approval waits through pause and rechecks guidance before consumption"
                <| fun () ->
                    task {
                        for changeGuidance in [ false; true ] do
                            do!
                                withFixture true (fun f ->
                                    withModelReview
                                        f
                                        (fun _ _ _ ->
                                            control f SessionControl.Pause
                                            allowed ())
                                        (fun f ->
                                            task {
                                                let call = prepareOwn f (hostCommand f "touch marker")
                                                let work = start f call CancellationToken.None
                                                Expect.isFalse work.IsCompleted "approved action waits while paused"
                                                Expect.isFalse (hasMarker f) "no effects while paused"

                                                if changeGuidance then
                                                    control f (SessionControl.Goal(0L, Some(exact "Inspect only.")))

                                                control f SessionControl.Resume

                                                if changeGuidance then
                                                    do! awaitRefused work
                                                    Expect.isFalse (hasMarker f) "stale approval refused"
                                                else
                                                    do! awaitCompleted f work
                                                    Expect.isTrue (hasMarker f) "unchanged approval executes"
                                            }))
                    }
                hostTest "more than 64 original messages remain reviewable without dropping authority" (fun f ->
                    for _ in 1..66 do
                        createSession f.store f.root "main" |> ignore

                    withModelReview
                        f
                        (fun _ turn _ ->
                            let text = reviewEvidence turn
                            Expect.stringContains text "original_guidance" "original guidance included"
                            Expect.stringContains text "Execute the requested task." "earliest authority preserved"
                            allowed ())
                        (fun f ->
                            task {
                                let! _, result = request f "printf x > marker"
                                returned result |> ignore
                            }))
                hostTest "concurrent host commands wait for the Session model slot" (fun f ->
                    let release =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable reviews = 0

                    withModelReview
                        f
                        (fun _ _ _ ->
                            task {
                                Interlocked.Increment(&reviews) |> ignore
                                do! release.Task
                                return! allowed ()
                            })
                        (fun f ->
                            task {
                                let calls =
                                    prepareMany
                                        f
                                        f.mount
                                        f.session
                                        [ hostCommandWithWait 0 f "touch first"
                                          hostCommandWithWait 0 f "touch second" ]

                                let first = start f calls[0] CancellationToken.None
                                let second = start f calls[1] CancellationToken.None

                                try
                                    Expect.equal reviews 1 "second review waits without failing"
                                    Expect.isFalse second.IsCompleted "second command is pending"
                                finally
                                    release.TrySetResult() |> ignore

                                let! results = Task.WhenAll [| first; second |] |> wait

                                for result in results do
                                    let! _ = completed f result
                                    ()

                                Expect.equal reviews 2 "each command independently reviewed"
                                Expect.isTrue (hasFile f "first") "first command"
                                Expect.isTrue (hasFile f "second") "second command"
                            }))
                hostTest "long working history is bounded while original guidance remains complete" (fun f ->
                    let mutable omitted = 0

                    withModelReview
                        f
                        (fun _ turn _ ->
                            let text = reviewEvidence turn
                            use doc = JsonDocument.Parse text

                            omitted <-
                                max omitted (doc.RootElement.GetProperty("omitted_transcript_items").GetInt32())

                            Expect.stringContains
                                text
                                "Execute the requested task."
                                "original authority never removed"

                            allowed ())
                        (fun f ->
                            task {
                                for _ in 1..7 do
                                    let! _, result = request f "printf '%012000d' 0"
                                    returned result |> ignore

                                Expect.isGreaterThan
                                    omitted
                                    0
                                    "bounded recent evidence replaces whole-transcript failure"
                            }))
                hostTest "authorization is bound to one invocation and backend and consumed atomically" (fun f ->
                    task {
                        let call = prepareOwn f (hostCommand f "touch marker")
                        f.store.StartTool(call.id, now ()) |> ok |> ignore

                        f.store.RegisterHostExecution(f.session, call.id, "backend", ApprovalMode.User)
                        |> ok

                        Expect.isError
                            (f.store.RegisterHostExecution(f.session, call.id, "replacement", ApprovalMode.User))
                            "cannot re-register"

                        answer f call.id HostExecutionRequest.approvalAnswer

                        Expect.isError
                            (f.store.ClaimToolExecution(f.session, call.id, "replacement"))
                            "backend lifetime enforced"

                        let other = createSession f.store f.root "other"
                        Expect.isError (f.store.ClaimToolExecution(other, call.id, "backend")) "session enforced"

                        let attempts =
                            [| for _ in 1..4 ->
                                   Task.Run(fun () -> f.store.ClaimToolExecution(f.session, call.id, "backend")) |]

                        let! outcomes = Task.WhenAll attempts |> wait
                        Expect.equal (outcomes |> Array.filter Result.isOk |> Array.length) 1 "one atomic claim"
                        Expect.equal (outcomes |> Array.filter Result.isError |> Array.length) 3 "duplicates rejected"

                        f.store.FinishToolApproval(call.id, ApprovalDecision.failed "Late timeout")
                        |> ok

                        Expect.equal
                            (approval f call.id).status
                            ApprovalStatus.Approved
                            "consumed authorization remains historical evidence"

                        Expect.isFalse (hasMarker f) "authorization itself has no external effect"
                    })
                hostTest "stopping a Session closes its pending question and revokes authorization" (fun f ->
                    task {
                        let call = prepareOwn f (hostCommand f "touch marker")
                        let work = start f call CancellationToken.None

                        f.store.ApplyControl(
                            limits,
                            f.session,
                            "stop",
                            InputSource.User,
                            SessionControl.Cancel,
                            now ()
                        )
                        |> ok
                        |> ignore

                        do! awaitRefused work
                        Expect.equal (approval f call.id).status ApprovalStatus.Cancelled "stop invalidates review"
                        Expect.isEmpty (f.store.PendingQuestions f.session |> ok) "no stale question"

                        Expect.isError
                            (QuestionTool.answer limits f.store f.session call.id "Approve once")
                            "late answer refused"

                        Expect.isFalse (hasMarker f) "no process"
                    })
                hostTest "manual approval resumes the same call and publishes phase changes" (fun f ->
                    task {
                        let states = ResizeArray<string>()

                        f.mount.approvalChanged.Add(fun id -> states.Add(ApprovalStatus.key (approval f id).status))

                        let call = prepareOwn f (hostCommand f "printf x > marker")
                        let work = start f call CancellationToken.None
                        Expect.isFalse work.IsCompleted "suspended at approval"
                        Expect.equal (approval f call.id).status ApprovalStatus.AwaitingUser "waiting state"

                        let snapshot = clientSnapshot f
                        Expect.equal snapshot.question.Value.id (CallId.toText call.id) "question belongs to command"
                        Expect.equal snapshot.active_calls.Head.approval.Value.status "awaiting_user" "reconnect state"
                        Expect.isFalse (hasMarker f) "no effects before answer"

                        let other = createSession f.store f.root "other"

                        Expect.isError
                            (QuestionTool.answer limits f.store other call.id "Approve once")
                            "other session cannot answer"

                        answer f call.id HostExecutionRequest.approvalAnswer
                        do! awaitCompleted f work
                        Expect.equal (readMarker f) "x" "same call executed"
                        Expect.equal (approval f call.id).status ApprovalStatus.Approved "decision retained"
                        Expect.isTrue (states.Contains "approved") "approval notification"
                        Expect.isEmpty (f.store.PendingQuestions f.session |> ok) "no stale question"
                    })
                testCaseTask "manual denial and ambiguous text never execute"
                <| fun () ->
                    task {
                        for text in [ "Deny"; "perhaps" ] do
                            do!
                                withFixture true (fun f ->
                                    task {
                                        let call = prepareOwn f (hostCommand f "touch marker")
                                        let work = start f call CancellationToken.None
                                        answer f call.id text
                                        do! awaitRefused work
                                        Expect.equal (approval f call.id).status ApprovalStatus.Denied "user refusal"
                                        Expect.isFalse (hasMarker f) "no process"
                                    })
                    }
                hostTest "manual approval remains bound to its operation across messages and Goal edits" (fun f ->
                    task {
                        let call = prepareOwn f (hostCommand f "touch marker")
                        let work = start f call CancellationToken.None
                        createSession f.store f.root "main" |> ignore
                        control f (SessionControl.Goal(0L, Some(exact "Another objective.")))

                        Expect.equal
                            (approval f call.id).status
                            ApprovalStatus.AwaitingUser
                            "explicit approval still required"

                        answer f call.id HostExecutionRequest.approvalAnswer
                        do! awaitCompleted f work

                        Expect.equal
                            (approval f call.id).status
                            ApprovalStatus.Approved
                            "user approved the exact operation"

                        Expect.isEmpty (f.store.PendingQuestions f.session |> ok) "question closed"
                        Expect.isTrue (hasMarker f) "approved process executed"
                    })
                testCaseTask "manual answers during pause wait for resume or cancellation"
                <| fun () ->
                    task {
                        for resume in [ true; false ] do
                            do!
                                withFixture true (fun f ->
                                    task {
                                        let call = prepareOwn f (hostCommand f "touch marker")
                                        let work = start f call CancellationToken.None
                                        control f SessionControl.Pause
                                        answer f call.id HostExecutionRequest.approvalAnswer
                                        Expect.isFalse work.IsCompleted "answer cannot execute while paused"
                                        Expect.isFalse (hasMarker f) "no effects while paused"

                                        control
                                            f
                                            (if resume then
                                                 SessionControl.Resume
                                             else
                                                 SessionControl.Cancel)

                                        if resume then
                                            do! awaitCompleted f work
                                            Expect.isTrue (hasMarker f) "resume consumes answer"
                                        else
                                            do! awaitRefused work
                                            Expect.isFalse (hasMarker f) "cancel revokes answer"
                                    })
                    }
                hostTest "cancellation closes an unanswered review without starting a process" (fun f ->
                    task {
                        let call = prepareOwn f (hostCommand f "touch marker")
                        use cancellation = new CancellationTokenSource()
                        let work = start f call cancellation.Token
                        cancellation.Cancel()

                        do!
                            Galatea.TestSupport.throwsTask<OperationCanceledException>
                                (fun () ->
                                    task {
                                        let! _ = wait work
                                        ()
                                    })
                                "cancelled wait"

                        Expect.equal (approval f call.id).status ApprovalStatus.Cancelled "cancelled review"
                        Expect.isEmpty (f.store.PendingQuestions f.session |> ok) "no stale question"
                        Expect.isFalse (hasMarker f) "no process"
                    })
                hostOffTest "host opt-in and explicit target are required" (fun f ->
                    task {
                        let! call, result = request f "touch marker"
                        refused result
                        Expect.isNone (f.store.ToolApproval call |> ok) "no approval created"

                        let! _, fallback =
                            invokeOwn
                                f
                                (json
                                    {| operation = "run"
                                       command = "touch marker" |})

                        refused fallback
                        Expect.isFalse (hasMarker f) "no fallback"
                    })
                hostTest "restricted resource requests are rejected and never execute or enter review" (fun f ->
                    let mutable reviews = 0

                    withModelReview
                        f
                        (fun _ _ _ ->
                            reviews <- reviews + 1
                            allowed ())
                        (fun f ->
                            task {
                                for permissions in
                                    [ None
                                      Some "{}"
                                      Some "{\"read\":[\"/tmp\"]}"
                                      Some "{\"write\":[\"/tmp\"]}"
                                      Some "{\"network\":true}"
                                      Some "{\"unrestricted\":false}" ] do
                                    let node = JsonNode.Parse(hostCommand f "touch marker") |> nonNull

                                    match permissions with
                                    | None -> node.AsObject().Remove("permissions") |> ignore
                                    | Some value -> node["permissions"] <- JsonNode.Parse value

                                    let arguments = node.ToJsonString()

                                    Expect.isError
                                        (HostExecutionRequest.decode (exact arguments))
                                        "only explicit unrestricted access decodes"

                                    Expect.isEmpty
                                        (prepareMany f f.mount f.session [ arguments ])
                                        "restricted requests are refused during admission"

                                    let legacyMount =
                                        { f.mount with
                                            adapter =
                                                { f.mount.adapter with
                                                    prepare =
                                                        fun _ request ->
                                                            Ok
                                                                { summary = CallSummary.generic request
                                                                  resources = CallResources.execution None
                                                                  run =
                                                                    fun _ _ ->
                                                                        failtest "Bypassed requests are not run." } } }

                                    let call = prepare f legacyMount f.session arguments
                                    let _, observation = f.store.StartTool(call.id, now ()) |> ok

                                    Expect.isError
                                        (f.store.RegisterHostExecution(
                                            f.session,
                                            call.id,
                                            "backend",
                                            ApprovalMode.Model
                                        ))
                                        "retained requests cannot enter review"

                                    f.store.CompleteTool(
                                        limits,
                                        observation.id,
                                        CallOutcome.Refused(Problem.create (body "Retired request.")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                Expect.equal reviews 0 "rejected before provider dispatch"
                                Expect.isFalse (hasMarker f) "no command executed"
                            }))
                testCaseTask "long launch and full stdin fit manual questions and model review"
                <| fun () ->
                    task {
                        for manual in [ false; true ] do
                            do!
                                withFixture true (fun f ->
                                    let run f =
                                        task {
                                            let command = "cat > marker #" + String.replicate 5000 "x"
                                            let call = prepareOwn f (hostCommand f command)
                                            let launching = start f call CancellationToken.None

                                            if manual then
                                                let question = (clientSnapshot f).question |> Option.get

                                                Expect.isGreaterThan
                                                    (Utf8.byteCount question.text)
                                                    4096
                                                    "complete launch question"

                                                answer f call.id HostExecutionRequest.approvalAnswer

                                            let! launchOut = wait launching
                                            let session = (returned launchOut).GetProperty("session").GetString()
                                            let input = String.replicate 4096 "z"

                                            let writeCall =
                                                prepareOwn
                                                    f
                                                    (json
                                                        {| operation = "interact"
                                                           session = session
                                                           input = input
                                                           eof = true
                                                           reason = "Complete stdin"
                                                           wait_ms = 1000 |})

                                            let writing = start f writeCall CancellationToken.None

                                            if manual then
                                                let snapshot = clientSnapshot f
                                                let question = snapshot.question |> Option.get
                                                Expect.stringContains question.text command "command retained"
                                                Expect.stringContains question.text input "stdin retained"

                                                let notification =
                                                    Galatea.Protocol.Notification.Session
                                                        { snapshot with
                                                            instance = "test-backend" }

                                                let decoded =
                                                    notification
                                                    |> Galatea.Protocol.Protocol.encode
                                                    |> Galatea.Protocol.ClientProtocol.decode 65_536
                                                    |> ok

                                                Expect.equal decoded notification "client preserves the full question"
                                                answer f writeCall.id HostExecutionRequest.approvalAnswer

                                            do! awaitCompleted f writing
                                            Expect.equal (readMarker f) input "exact approved bytes delivered"
                                        }

                                    if manual then
                                        run f
                                    else
                                        withModelReview f (fun _ _ _ -> allowed ()) run)
                    }
                reviewTest
                    "host authority survives compaction and is reclaimed with closed history"
                    (fun _ _ _ -> allowed ())
                    (fun f ->
                        task {
                            let! launch, result = request f "cat > marker"
                            let session = (returned result).GetProperty("session").GetString()

                            Expect.isFalse
                                ((metadata f launch).TryGetProperty("host_action") |> fst)
                                "no duplicate body"

                            compact f
                            f.store.CleanHistory(0L, 1024) |> ok |> ignore
                            Expect.isOk (f.store.HostAction launch) "live launch arguments remain authoritative"

                            let! input, interactOut =
                                invokeOwn
                                    f
                                    (json
                                        {| operation = "interact"
                                           session = session
                                           input = "retention-secret"
                                           eof = true
                                           reason = "Complete"
                                           wait_ms = 1000 |})

                            returned interactOut |> ignore
                            let meta = metadata f input
                            Expect.isFalse (meta.TryGetProperty("host_action") |> fst) "stdin is not copied"

                            Expect.equal
                                (meta.GetProperty("host_launch").GetString())
                                (CallId.toText launch)
                                "reference only"

                            f.store.ApplyControl(
                                limits,
                                f.session,
                                "close",
                                InputSource.User,
                                SessionControl.Close,
                                now ()
                            )
                            |> ok
                            |> ignore

                            let cleaned = f.store.CleanHistory(0L, 1024) |> ok
                            Expect.isTrue cleaned.budgetMet "closed history reclaimed"
                            Expect.isError (f.store.HostAction launch) "removed authority is not reconstructed"
                            let absent = CallId.derive [ "absent-launch" ] |> ok
                            Expect.isError (f.store.HostAction absent) "unknown authority is a refusal"
                            Expect.isError (f.store.Call input) "stdin payload reclaimed"
                        })
                hostTest "approval rationales count toward retention even after call payload removal" (fun f ->
                    task {
                        let call = prepareOwn f (hostCommand f "touch marker")
                        let _, observation = f.store.StartTool(call.id, now ()) |> ok

                        f.store.RegisterHostExecution(f.session, call.id, "backend", ApprovalMode.User)
                        |> ok

                        let rationale = "\u0000" + String.replicate 1000 "密"
                        f.store.FinishToolApproval(call.id, ApprovalDecision.deny rationale) |> ok

                        f.store.CompleteTool(
                            limits,
                            observation.id,
                            CallOutcome.Refused(Problem.create (body "denied")),
                            now ()
                        )
                        |> ok
                        |> ignore

                        control f SessionControl.Close

                        withDatabase f (fun command ->
                            command.CommandText <- "UPDATE calls SET payload = NULL WHERE id = @id;"
                            command.Parameters.AddWithValue("@id", CallId.toText call.id) |> ignore
                            command.ExecuteNonQuery() |> ignore)

                        let before = f.store.CleanHistory(Int64.MaxValue, 1024) |> ok
                        Expect.isGreaterThanOrEqual before.retainedBytes 3001L "UTF-8 rationale bytes counted"

                        let cleaned = f.store.CleanHistory(0L, 1024) |> ok
                        Expect.isTrue cleaned.budgetMet "all eligible detail reclaimed"
                        Expect.equal cleaned.retainedBytes 0L "no retained payload bytes"
                        let retained = approval f call.id
                        Expect.equal retained.rationale "" "body removed from metadata"
                        Expect.equal retained.status ApprovalStatus.Denied "decision identity retained"
                    })
                hostTest "stdin is reviewed independently and keeps the launch scope" (fun f ->
                    let mutable reviews = 0

                    withModelReview
                        f
                        (fun _ turn _ ->
                            reviews <- reviews + 1
                            let evidence = reviewEvidence turn

                            if reviews = 2 then
                                Task.FromResult(reviewResponse """{"outcome":"deny","rationale":"Input denied."}""")
                            else
                                if reviews = 3 then
                                    Expect.stringContains evidence "approved-input" "review sees exact input"

                                allowed ())
                        (fun f ->
                            task {
                                let! launch, result = request f "IFS= read -r value; printf '%s' \"$value\" > marker"

                                let session = (returned result).GetProperty("session").GetString()

                                let send text =
                                    invokeOwn
                                        f
                                        (json
                                            {| operation = "interact"
                                               session = session
                                               input = text
                                               reason = "Supply requested input"
                                               wait_ms = 1000 |})

                                let! denied, deniedOut = send "denied-input\n"
                                refused deniedOut
                                Expect.equal (approval f denied).status ApprovalStatus.Denied "independent refusal"
                                Expect.isFalse (hasMarker f) "denied bytes never delivered"

                                let! accepted, acceptedOut = send "approved-input\n"
                                let! _ = completed f acceptedOut
                                Expect.equal (readMarker f) "approved-input" "exactly approved bytes delivered"

                                Expect.equal
                                    (f.store.HostAction accepted |> ok).request.workingDirectory
                                    (f.store.HostAction launch |> ok).request.workingDirectory
                                    "launch request retained"

                                Expect.equal reviews 3 "launch and each input reviewed"
                            }))
                hostTest "EOF requires review and rejected EOF leaves stdin open" (fun f ->
                    let mutable reviews = 0

                    withModelReview
                        f
                        (fun _ _ _ ->
                            reviews <- reviews + 1

                            if reviews = 2 then
                                Task.FromResult(
                                    reviewResponse """{"outcome":"deny","rationale":"Do not close yet."}"""
                                )
                            else
                                allowed ())
                        (fun f ->
                            task {
                                let! _, result = request f "cat > marker"
                                let session = (returned result).GetProperty("session").GetString()

                                let close () =
                                    task {
                                        let! _, out =
                                            invokeOwn
                                                f
                                                (json
                                                    {| operation = "interact"
                                                       session = session
                                                       eof = true
                                                       reason = "Finish input"
                                                       wait_ms = 1000 |})

                                        return out
                                    }

                                let! first = close ()
                                refused first

                                let! _, poll =
                                    invokeOwn
                                        f
                                        (json
                                            {| operation = "interact"
                                               session = session |})

                                Expect.isFalse
                                    ((returned poll).GetProperty("input_closed").GetBoolean())
                                    "rejected EOF has no effect"

                                let! second = close ()
                                let! closed = completed f second

                                Expect.isTrue
                                    (closed.GetProperty("input_closed").GetBoolean())
                                    "approved EOF delivered"
                            }))
                testCaseTask "reviewer inspections are bounded read-only evidence and are charged across turns"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Reviewer file inspection requires Linux"

                        do!
                            withFixture true (fun f ->
                                File.WriteAllText(Path.Combine(f.root, "script.sh"), "printf inspected > marker")
                                let mutable turns = 0

                                withModelReview
                                    f
                                    (fun _ turn _ ->
                                        turns <- turns + 1
                                        let status = f.store.SessionStatus f.session |> ok |> Option.get

                                        Expect.isFalse
                                            (status.activeCalls
                                             |> List.exists (fun (call, _, _) ->
                                                 match call.target with
                                                 | CallTarget.Model -> true
                                                 | CallTarget.Tool(tool, _) -> tool.name = "review_files"))
                                            "review internals hidden from active cards"

                                        if turns = 1 then
                                            Task.FromResult(
                                                CallOutcome.Returned
                                                    { items =
                                                        [ ModelItem.ToolCall
                                                              { name = "review_files"
                                                                providerCallId = "inspect-script"
                                                                arguments =
                                                                  exact """{"operation":"read","path":"script.sh"}""" } ]
                                                      envelope = None
                                                      visibleReasoning = None
                                                      stopReason = StopReason.ToolUse
                                                      usage =
                                                        { ModelUsage.unknown with
                                                            inputTokens = Some 11L
                                                            outputTokens = Some 7L } }
                                            )
                                        else
                                            let content =
                                                turn.conversation
                                                |> List.pick (function
                                                    | TranscriptItem.ToolResult("inspect-script", item) ->
                                                        Some(Content.preview item)
                                                    | _ -> None)

                                            Expect.stringContains
                                                content
                                                "printf inspected"
                                                "reviewer received real script contents"

                                            Expect.isEmpty turn.envelopes "no opaque continuation"
                                            allowed ())
                                    (fun f ->
                                        task {
                                            let! call, result = request f "/bin/sh script.sh"
                                            let! _ = completed f result
                                            Expect.equal turns 2 "inspection then verdict"

                                            let reviews = childReviews f call

                                            Expect.equal
                                                (reviews |> List.sumBy (fun i -> defaultArg i.usage.inputTokens 0L))
                                                28L
                                                "both review turns charged"

                                            for item in f.store.Observations() |> ok do
                                                let record =
                                                    f.store.ConversationRecord("observation:" + CallId.toText item.id)
                                                    |> ok
                                                    |> Option.get

                                                if record.purpose = Some CallPurpose.HostReview then
                                                    Expect.isEmpty
                                                        (ClientProjection.conversationEntries
                                                            (ToolAdapter.summarizer [])
                                                            f.session
                                                            false
                                                            record)
                                                        "private review records hidden"

                                            Expect.equal (readMarker f) "inspected" "reviewed script ran"

                                            Expect.equal
                                                (approval f call).status
                                                ApprovalStatus.Approved
                                                "final verdict retained"

                                            let transcript, _ = f.store.Conversation(f.session, limits) |> ok

                                            Expect.isFalse
                                                (transcript
                                                 |> List.exists (function
                                                     | TranscriptItem.ToolCall tool -> tool.name = "review_files"
                                                     | TranscriptItem.ToolResult(id, _) -> id = "inspect-script"
                                                     | _ -> false))
                                                "private inspections stay out of task history"
                                        }))
                    }
                hostTest "reviewer cannot inspect outside the workspace or escape through workspace links" (fun f ->
                    task {
                        let outside =
                            Path.Combine(Path.GetTempPath(), "galatea-review-secret-" + Guid.NewGuid().ToString("N"))

                        File.WriteAllText(outside, "not-reviewer-authority")
                        File.CreateSymbolicLink(Path.Combine(f.root, "escape"), outside) |> ignore

                        File.CreateSymbolicLink(Path.Combine(f.root, "runtime-link"), "/etc/hosts")
                        |> ignore

                        try
                            let decoded = HostExecutionRequest.decode (exact (hostCommand f "true")) |> ok
                            let action = HostExecutionAction.Run(decoded, f.root)

                            let inspect raw =
                                ReviewFiles.execute limits f.store action.workspace (exact raw) CancellationToken.None
                                |> wait

                            for path in [ outside; "escape"; "runtime-link"; "state/store/store.db" ] do
                                let! out = inspect (json {| operation = "read"; path = path |})
                                refused out

                            let! writeOut =
                                inspect (
                                    json
                                        {| operation = "write"
                                           path = "reviewer-write" |}
                                )

                            refused writeOut
                            Expect.isFalse (hasFile f "reviewer-write") "no mutation"
                        finally
                            File.Delete outside
                    })
                hostTest "explicit unrestricted scope is reviewed and can reach an unmounted file" (fun f ->
                    task {
                        let outside =
                            Path.Combine(Path.GetTempPath(), "galatea-unrestricted-" + Guid.NewGuid().ToString("N"))

                        File.WriteAllText(outside, "explicit-account-scope")

                        try
                            do!
                                withModelReview
                                    f
                                    (fun _ turn _ ->
                                        Expect.stringContains
                                            (reviewEvidence turn)
                                            "\"unrestricted\":true"
                                            "scope is part of review evidence"

                                        allowed ())
                                    (fun f ->
                                        task {
                                            let! _, result =
                                                invokeOwn
                                                    f
                                                    (json
                                                        {| operation = "run"
                                                           target = "host"
                                                           cwd = f.root
                                                           command = sprintf "cat '%s' > marker" outside
                                                           reason = "Explicit fixture account access"
                                                           wait_ms = 0
                                                           permissions = {| unrestricted = true |} |})

                                            let! _ = completed f result

                                            Expect.equal
                                                (readMarker f)
                                                "explicit-account-scope"
                                                "account path explicit"

                                            Expect.isTrue
                                                ((returned result)
                                                    .GetProperty("execution_scope")
                                                    .GetProperty("permissions")
                                                    .GetProperty("unrestricted")
                                                    .GetBoolean())
                                                "scope is reported to agent"
                                        })
                        finally
                            File.Delete outside
                    })
                hostTest "manual stdin approval shows its launch and cannot be reused" (fun f ->
                    task {
                        let launch = prepareOwn f (hostCommand f "cat > marker")
                        let launching = start f launch CancellationToken.None
                        answer f launch.id HostExecutionRequest.approvalAnswer
                        let! launchOut = wait launching
                        let session = (returned launchOut).GetProperty("session").GetString()

                        let input =
                            prepareOwn
                                f
                                (json
                                    {| operation = "interact"
                                       session = session
                                       input = "one delivery"
                                       eof = true
                                       reason = "Finish user data"
                                       wait_ms = 1000 |})

                        let writing = start f input CancellationToken.None
                        let question = pendingQuestion f
                        Expect.stringContains question.text "cat > marker" "launch shown"
                        Expect.stringContains question.text "one delivery" "input shown"
                        Expect.stringContains question.text "Unrestricted backend account access" "scope shown"

                        Expect.equal
                            (if hasMarker f then readMarker f else "")
                            ""
                            "awaiting approval has no input effect"

                        answer f input.id HostExecutionRequest.approvalAnswer
                        do! awaitCompleted f writing
                        Expect.equal (readMarker f) "one delivery" "one delivery"

                        Expect.isError
                            (f.store.ClaimToolExecution(f.session, input.id, "replacement"))
                            "cannot reuse approval"
                    })
                hostTest "ordinary inspections exceed old round and tool limits without consuming retries" (fun f ->
                    File.WriteAllText(Path.Combine(f.root, "evidence"), "bounded evidence")
                    let mutable turns = 0

                    withModelReviewLimits
                        { ApprovalLimits.defaults with
                            maxAttempts = 1 }
                        f
                        (fun _ _ _ ->
                            turns <- turns + 1

                            if turns <= 9 then
                                Task.FromResult(inspectionResponse (string turns))
                            else
                                allowed ())
                        (fun f ->
                            task {
                                let! _, result = request f "touch marker"
                                let! _ = completed f result
                                Expect.equal turns 10 "nine inspections and one verdict are one attempt"
                                Expect.isTrue (hasMarker f) "completed review executes"
                            }))
                hostTest "token budget refuses unaffordable requests before provider dispatch" (fun f ->
                    let mutable turns = 0

                    withModelReviewLimits
                        { ApprovalLimits.defaults with
                            maxTokens = 1L }
                        f
                        (fun _ _ _ ->
                            turns <- turns + 1
                            allowed ())
                        (fun f ->
                            task {
                                let! call, result = request f "touch marker"
                                refused result
                                Expect.equal turns 0 "no billable provider request"

                                Expect.stringContains
                                    (approval f call).rationale
                                    "token reservation"
                                    "explicit incomplete cause"

                                Expect.isFalse (hasMarker f) "no execution"
                            }))
                hostTest "refreshes share token reservations even without reported usage" (fun f ->
                    let mutable turns = 0
                    let mutable reserved = 0L
                    let budget = 24_000L

                    withModelReviewLimits
                        { ApprovalLimits.defaults with
                            maxTokens = budget
                            maxAttempts = 100 }
                        f
                        (fun _ turn _ ->
                            turns <- turns + 1
                            reserved <- reserved + Context.estimate turn + ExecutionLimits.defaults.maxOutputTokens
                            createSession f.store f.root "main" |> ignore
                            Task.FromResult(inspectionResponse (string turns)))
                        (fun f ->
                            task {
                                let! call, result = request f "touch marker"
                                refused result
                                Expect.isGreaterThan turns 0 "review started"
                                Expect.isLessThan turns 4 "missing usage does not allow unlimited refreshes"
                                Expect.isLessThanOrEqual reserved budget "admission reserves every request"

                                Expect.stringContains
                                    (approval f call).rationale
                                    "token reservation"
                                    "shared budget exhausted"
                            }))
                hostTest "refreshes share one deadline and late allow responses cannot execute" (fun f ->
                    let deadlines = ResizeArray<Instant>()
                    let mutable current = now ()

                    withModelReviewClock
                        (fun () -> current)
                        ApprovalLimits.defaults
                        f
                        (fun context _ _ ->
                            deadlines.Add context.deadline

                            if deadlines.Count = 1 then
                                createSession f.store f.root "main" |> ignore
                                let (Instant timestamp) = current
                                current <- Instant(timestamp + 1000L)
                            else
                                current <- context.deadline

                            allowed ())
                        (fun f ->
                            task {
                                let call = prepareOwn f (hostCommand f "touch marker")

                                let! out =
                                    executeBefore
                                        (Instant(DateTimeOffset.UtcNow.AddMinutes(5.).ToUnixTimeMilliseconds()))
                                        f
                                        f.mount
                                        call
                                        CancellationToken.None
                                    |> wait

                                refused out
                                Expect.equal deadlines.Count 2 "review retried once"
                                Expect.equal deadlines[0] deadlines[1] "deadline never resets"

                                Expect.equal
                                    (approval f call.id).status
                                    ApprovalStatus.Failed
                                    "timeout is not a denial"

                                Expect.stringContains
                                    (approval f call.id).rationale
                                    "time budget"
                                    "timeout diagnostic"

                                Expect.isFalse (hasMarker f) "late approval ignored"

                                let running =
                                    withDatabase f (fun command ->
                                        command.CommandText <- "SELECT COUNT(*) FROM calls WHERE state = 'running';"
                                        Convert.ToInt64(command.ExecuteScalar()))

                                Expect.equal running 0L "no abandoned reviewer invocation"
                            }))
                hostTest "deadline expiry during approval publication revokes unconsumed authorization" (fun f ->
                    let mutable current = now ()
                    let mutable deadline = None

                    withModelReviewClock
                        (fun () -> current)
                        ApprovalLimits.defaults
                        f
                        (fun context _ _ ->
                            deadline <- Some context.deadline
                            allowed ())
                        (fun f ->
                            task {
                                let call = prepareOwn f (hostCommand f "touch marker")
                                let mutable expired = false

                                use _subscription =
                                    f.store.Changed.Subscribe(fun () ->
                                        match f.store.ToolApproval call.id |> ok with
                                        | Some state when state.status = ApprovalStatus.Approved && not expired ->
                                            expired <- true
                                            current <- deadline |> Option.get
                                        | _ -> ())

                                do! awaitRefused (start f call CancellationToken.None)
                                Expect.isTrue expired "deadline reached after recording approval"

                                Expect.equal
                                    (approval f call.id).status
                                    ApprovalStatus.Failed
                                    "unconsumed approval revoked"

                                Expect.stringContains
                                    (approval f call.id).rationale
                                    "time budget"
                                    "explicit incomplete reason"

                                Expect.isFalse (hasMarker f) "no process after timeout"
                            }))
                hostTest "caller cancellation remains cancellation rather than review timeout" (fun f ->
                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    withModelReview
                        f
                        (fun _ _ cancellation ->
                            task {
                                entered.SetResult()
                                do! Task.Delay(Timeout.Infinite, cancellation)
                                return! allowed ()
                            })
                        (fun f ->
                            task {
                                let call = prepareOwn f (hostCommand f "touch marker")
                                use cancellation = new CancellationTokenSource()
                                let work = start f call cancellation.Token
                                do! wait entered.Task
                                cancellation.Cancel()

                                do!
                                    Galatea.TestSupport.throwsTask<OperationCanceledException>
                                        (fun () ->
                                            task {
                                                let! _ = wait work
                                                ()
                                            })
                                        "caller cancellation propagated"

                                Expect.equal
                                    (approval f call.id).status
                                    ApprovalStatus.Cancelled
                                    "not a budget failure"

                                Expect.isFalse (hasMarker f) "no execution"
                            }))
                testCaseTask "token reservations bound repeated inspections and unknown tools fail closed"
                <| fun () ->
                    task {
                        for toolName in [ "review_files"; "shell" ] do
                            do!
                                withFixture true (fun f ->
                                    File.WriteAllText(Path.Combine(f.root, "evidence"), "bounded evidence")
                                    let mutable turns = 0

                                    withModelReviewLimits
                                        { ApprovalLimits.defaults with
                                            maxTokens = 24_000L
                                            maxAttempts = 1 }
                                        f
                                        (fun _ _ _ ->
                                            turns <- turns + 1

                                            Task.FromResult(
                                                CallOutcome.Returned
                                                    { items =
                                                        [ ModelItem.ToolCall
                                                              { name = toolName
                                                                providerCallId = "inspection-" + string turns
                                                                arguments =
                                                                  exact """{"operation":"read","path":"evidence"}""" } ]
                                                      envelope = None
                                                      visibleReasoning = None
                                                      stopReason = StopReason.ToolUse
                                                      usage =
                                                        { ModelUsage.unknown with
                                                            inputTokens = Some 7L
                                                            outputTokens = Some 3L } }
                                            ))
                                        (fun f ->
                                            task {
                                                let! call, result = request f "touch escaped"
                                                refused result

                                                if toolName = "review_files" then
                                                    Expect.isGreaterThan turns 0 "some checks fit"

                                                    Expect.isLessThan
                                                        turns
                                                        4
                                                        "reserved input and output exhaust budget despite low reported usage"

                                                    Expect.stringContains
                                                        (approval f call).rationale
                                                        "token reservation"
                                                        "budget diagnostic"
                                                else
                                                    Expect.equal turns 1 "unknown tool rejected immediately"

                                                Expect.equal
                                                    (approval f call).status
                                                    ApprovalStatus.Failed
                                                    "no final verdict"

                                                let billed =
                                                    childReviews f call
                                                    |> List.sumBy (fun item ->
                                                        defaultArg item.usage.inputTokens 0L
                                                        + defaultArg item.usage.outputTokens 0L)

                                                Expect.equal
                                                    billed
                                                    (int64 turns * 10L)
                                                    "all reported usage survives rejection"

                                                Expect.isFalse (hasFile f "escaped") "no execution"
                                            }))
                    }
                testCaseTask "review file chunks preserve UTF-8 and literal path names"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Reviewer file inspection requires Linux"

                        do!
                            withFixture true (fun f ->
                                task {
                                    let filename = "中文'$(touch escaped)"
                                    let text = String.replicate 1400 "中"
                                    File.WriteAllText(Path.Combine(f.root, filename), text)

                                    let action =
                                        HostExecutionAction.Run(
                                            HostExecutionRequest.decode (exact (hostCommand f "true")) |> ok,
                                            f.root
                                        )

                                    let exec raw =
                                        ReviewFiles.execute
                                            limits
                                            f.store
                                            action.workspace
                                            (exact raw)
                                            CancellationToken.None
                                        |> wait

                                    let read offset =
                                        task {
                                            let! out =
                                                exec (
                                                    json
                                                        {| operation = "read"
                                                           path = filename
                                                           offset = offset |}
                                                )

                                            return returned out
                                        }

                                    let! first = read 0
                                    Expect.isTrue (first.GetProperty("truncated").GetBoolean()) "bounded first chunk"
                                    let! second = read (first.GetProperty("next_offset").GetInt32())

                                    Expect.equal
                                        (nonNull (first.GetProperty("text").GetString())
                                         + nonNull (second.GetProperty("text").GetString()))
                                        text
                                        "exact text across chunks"

                                    let! listOut = exec """{"operation":"list","path":"."}"""
                                    let listed = returned listOut

                                    Expect.isTrue
                                        (listed.GetProperty("entries").EnumerateArray()
                                         |> Seq.exists (fun value -> value.GetString() = filename))
                                        "literal directory name"

                                    Expect.isFalse (hasFile f "escaped") "path never becomes code"

                                    if not Environment.IsPrivilegedProcess then
                                        let denied = Path.Combine(f.root, "unreadable")
                                        Directory.CreateDirectory denied |> ignore
                                        let mode = File.GetUnixFileMode denied

                                        try
                                            File.SetUnixFileMode(denied, enum<UnixFileMode> 0)
                                            let! deniedOut = exec """{"operation":"list","path":"unreadable"}"""
                                            refused deniedOut
                                        finally
                                            File.SetUnixFileMode(denied, mode)
                                })
                    }
                hostTest "non-shell calls use isolated review and exact retained arguments" (fun f ->
                    let mutable reviews = 0

                    withAuthorizedService
                        f
                        ToolAccess.ReviewCall
                        (Some(fun _ turn _ ->
                            reviews <- reviews + 1
                            let evidence = reviewEvidence turn
                            Expect.stringContains evidence "service_write" "tool is identified"
                            Expect.stringContains evidence "Write fixture data" "tool meaning is included as evidence"
                            Expect.stringContains evidence "no per-file isolation" "actual backend scope is explicit"
                            allowed ()))
                        (fun f executions _ ->
                            task {
                                for value in [ "first"; "second" ] do
                                    let! id, result = invokeOwn f (json {| value = value |})

                                    Expect.equal
                                        ((returned result).GetProperty("value").GetString())
                                        value
                                        "original output"

                                    Expect.equal
                                        (approval f id).status
                                        ApprovalStatus.Approved
                                        "generic approval persisted"

                                Expect.equal (executions ()) 2 "both calls executed"
                                Expect.equal reviews 2 "call approvals are not reusable"
                            }))
                serviceTest
                    "manual task authority is reusable but not across boundary changes or Stop"
                    ToolAccess.ReviewTask
                    None
                    (fun f executions changedMount ->
                        task {
                            let arguments = json {| value = "first" |}
                            let call = prepareOwn f arguments
                            let pending = start f call CancellationToken.None
                            let question = pendingQuestion f
                            Expect.contains question.options "Approve for task" "explicit continuing authority"
                            Expect.stringContains question.text "All calls" "full scope displayed"
                            Expect.equal (executions ()) 0 "approval precedes effects"

                            answer f call.id "Approve for task"
                            let! firstOut = wait pending
                            returned firstOut |> ignore
                            compact f
                            f.store.CleanHistory(0L, 1024) |> ok |> ignore

                            let! second, secondOut = invokeOwn f (json {| value = "second" |})
                            returned secondOut |> ignore

                            Expect.stringContains
                                (approval f second).rationale
                                "existing task authorization"
                                "grant survived compaction"

                            Expect.equal (executions ()) 2 "grant reused without another question"

                            let denyOn target message =
                                task {
                                    let next = prepareOwn target arguments
                                    let waiting = start target next CancellationToken.None
                                    Expect.equal (executions ()) 2 message
                                    answer target next.id "Deny"
                                    do! awaitRefused waiting
                                }

                            do!
                                denyOn
                                    { f with
                                        mount = changedMount ("configured-service-v2", false) }
                                    "changed service cannot use old grant"

                            do!
                                denyOn
                                    { f with
                                        mount = changedMount ("configured-service-v1", true) }
                                    "backend restart cannot inherit grants"

                            control f SessionControl.Cancel
                            do! denyOn f "Stop revokes task authorization"

                            control f SessionControl.Close
                            f.store.CleanHistory(0L, 1024) |> ok |> ignore
                            Expect.isError (f.store.AuthorizationAction call.id) "closed authority reclaimed"
                        })
                serviceTest
                    "children reuse root task authority but cannot establish or widen it"
                    ToolAccess.ReviewTask
                    (Some(fun _ _ _ -> allowed ()))
                    (fun f executions changedMount ->
                        task {
                            let delegation =
                                { f.mount with
                                    adapter =
                                        { f.mount.adapter with
                                            declaration =
                                                ToolContracts.declaration
                                                    "delegate"
                                                    "Delegate fixture task."
                                                    """{"type":"object"}""" } }

                            let source = prepare f delegation f.session "{}"
                            let _, observation = f.store.StartTool(source.id, now ()) |> ok

                            let child =
                                f.store.StartChild(
                                    limits,
                                    source.id,
                                    { definition = exact "Use the service within inherited authority."
                                      inputs = body "Complete the delegated task."
                                      binding = source.binding
                                      goal = false }
                                )
                                |> ok

                            f.store.CompleteTool(limits, observation.id, CallOutcome.Returned None, now ())
                            |> ok
                            |> ignore

                            let arguments = json {| value = "child" |}
                            let! _, firstChild = invoke f f.mount child arguments
                            refused firstChild
                            Expect.equal (executions ()) 0 "child cannot issue task authority"

                            let! _, rootGrant = invokeOwn f arguments
                            returned rootGrant |> ignore
                            let! _, inherited = invoke f f.mount child arguments
                            returned inherited |> ignore
                            Expect.equal (executions ()) 2 "child inherits root grant"

                            let! _, widened = invoke f (changedMount ("configured-service-v2", false)) child arguments
                            refused widened
                            Expect.equal (executions ()) 2 "child cannot widen the inherited boundary"
                        })
                hostTest "backend policy grants or denies before effects without reviewer calls" (fun f ->
                    task {
                        for access in [ ToolAccess.Allow; ToolAccess.Deny ] do
                            do!
                                withAuthorizedService
                                    f
                                    access
                                    (Some(fun _ _ _ ->
                                        failtest "preauthorized or denied tools must not invoke the reviewer"))
                                    (fun f executions _ ->
                                        task {
                                            let call =
                                                { name = "service_write"
                                                  arguments = exact (json {| value = "test" |}) }

                                            let context =
                                                { session = f.session
                                                  binding = (f.store.Session f.session |> ok |> Option.get).binding
                                                  callId = CallId.derive [ "policy-fixture" ] |> ok
                                                  deadline = now ()
                                                  stream = ignore
                                                  observeUsage = ignore }

                                            let! result =
                                                executePrepared
                                                    limits
                                                    f.mount.adapter
                                                    context
                                                    call
                                                    CancellationToken.None

                                            if access = ToolAccess.Allow then
                                                returned result |> ignore
                                                Expect.equal (executions ()) 1 "preauthorized effect executed"
                                            else
                                                refused result
                                                Expect.equal (executions ()) 0 "denied effect not dispatched"
                                        })
                    })
                serviceTest
                    "denied or cancelled non-shell approval has no effects"
                    ToolAccess.ReviewCall
                    None
                    (fun f executions _ ->
                        task {
                            let call = prepareOwn f (json {| value = "denied" |})
                            let pending = start f call CancellationToken.None
                            answer f call.id "Approve for task"
                            do! awaitRefused pending
                            Expect.equal (executions ()) 0 "wrong approval scope is not accepted"

                            let second = prepareOwn f (json {| value = "cancelled" |})
                            use cancellation = new CancellationTokenSource()
                            let waiting = start f second cancellation.Token
                            cancellation.Cancel()

                            try
                                let! _ = wait waiting
                                ()
                            with :? OperationCanceledException ->
                                ()

                            Expect.equal (executions ()) 0 "cancelled approval never dispatched"
                            Expect.equal (approval f second.id).status ApprovalStatus.Cancelled "recorded cancellation"
                        })
                reviewTest
                    "host process rejects stdin without a reason but permits polling and termination"
                    (fun _ _ _ -> allowed ())
                    (fun f ->
                        task {
                            let! _, result = request f "sleep 30"
                            let session = (returned result).GetProperty("session").GetString()

                            let! _, noReason =
                                invokeOwn
                                    f
                                    (json
                                        {| operation = "interact"
                                           session = session
                                           input = "touch marker" |})

                            refused noReason

                            let! _, polled =
                                invokeOwn
                                    f
                                    (json
                                        {| operation = "interact"
                                           session = session |})

                            returned polled |> ignore

                            let! _, stopped =
                                invokeOwn
                                    f
                                    (json
                                        {| operation = "terminate"
                                           session = session
                                           wait_ms = 1000 |})

                            returned stopped |> ignore
                        }) ]
          testList
              "e2e"
              [ testCaseTask "ordinary and review providers share capacity until their actual tasks finish"
                <| fun () ->
                    task {
                        for reviewFirst in [ false; true ] do
                            do!
                                withFixture true (fun f ->
                                    let physical =
                                        TaskCompletionSource<CallOutcome<TurnResponse>>(
                                            TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    let mutable reviews = 0
                                    let mutable ordinary = 0

                                    withModelReview
                                        f
                                        (fun _ _ _ ->
                                            Interlocked.Increment(&reviews) |> ignore
                                            if reviewFirst then physical.Task else allowed ())
                                        (fun f ->
                                            task {
                                                let call = prepareOwn f (hostCommand f "true")
                                                let other = createSession f.store f.root "ordinary-provider"

                                                let execution =
                                                    Execution(
                                                        f.store,
                                                        { context = ContextPolicy.defaults
                                                          contentLimits = limits
                                                          model =
                                                            fun _ ->
                                                                { imageDetailPolicy = ImageDetailPolicy.PerImage
                                                                  turn =
                                                                    fun _ _ _ ->
                                                                        Interlocked.Increment(&ordinary) |> ignore

                                                                        if reviewFirst then
                                                                            Task.FromResult(reviewResponse "Done.")
                                                                        else
                                                                            physical.Task }
                                                          tools = [ f.mount.adapter ]
                                                          prefix = fun _ -> Ok(body "test")
                                                          notify = ignore
                                                          clock = now
                                                          operationTimeout = TimeSpan.FromMilliseconds 200.
                                                          inlineResultBytes = 8192L
                                                          limits =
                                                            { ExecutionLimits.defaults with
                                                                maxProviderTurns = 1
                                                                maxRunningCalls = 4 } }
                                                    )

                                                let pump session predicate =
                                                    task {
                                                        use deadline =
                                                            new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                                                        while not (predicate ()) do
                                                            let! _ = execution.Step(session, deadline.Token) |> wait
                                                            do! Task.Delay(5, deadline.Token)
                                                    }

                                                let first, second =
                                                    if reviewFirst then f.session, other else other, f.session

                                                do!
                                                    Galatea.TestSupport.withAsyncCleanup
                                                        (fun () ->
                                                            task {
                                                                do!
                                                                    pump first (fun () ->
                                                                        if reviewFirst then
                                                                            f.store.CallState call.id |> ok = CallState.Blocked
                                                                        else
                                                                            f.store.Calls()
                                                                            |> ok
                                                                            |> List.exists (fun (c, state) ->
                                                                                c.session = other
                                                                                && c.target = CallTarget.Model
                                                                                && state = CallState.Settled))

                                                                Expect.isFalse
                                                                    physical.Task.IsCompleted
                                                                    "timeout did not terminate the actual provider task"

                                                                if not reviewFirst then
                                                                    do!
                                                                        pump second (fun () ->
                                                                            (f.store.ToolApproval call.id |> ok)
                                                                                .IsSome)

                                                                for _ in 1..3 do
                                                                    let! _ =
                                                                        execution.Step(
                                                                            second,
                                                                            CancellationToken.None
                                                                        )
                                                                        |> wait

                                                                    do! Task.Delay(10)

                                                                Expect.equal
                                                                    (if reviewFirst then
                                                                         Volatile.Read(&ordinary)
                                                                     else
                                                                         Volatile.Read(&reviews))
                                                                    0
                                                                    "unfinished provider blocks the opposite invocation path"

                                                                physical.SetResult(
                                                                    reviewResponse
                                                                        """{"outcome":"allow","rationale":"Authorized fixture action."}"""
                                                                )

                                                                do!
                                                                    pump second (fun () ->
                                                                        (if reviewFirst then
                                                                             Volatile.Read(&ordinary)
                                                                         else
                                                                             Volatile.Read(&reviews)) = 1)
                                                            })
                                                        (fun () ->
                                                            task {
                                                                physical.TrySetResult(reviewResponse "Done.")
                                                                |> ignore

                                                                do! execution.Drain() |> wait
                                                            })
                                            }))
                    }
                hostTest
                    "Runtime reviews and executes without a user question or reviewer transcript pollution"
                    (fun f ->
                        let mutable reviews = 0

                        withModelReview
                            f
                            (fun _ _ _ ->
                                reviews <- reviews + 1

                                Task.FromResult(
                                    reviewResponse """{"outcome":"allow","rationale":"Authorized fixture action."}"""
                                ))
                            (fun f ->
                                task {
                                    let mutable turns = 0

                                    let model _ =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                                          turn =
                                            fun _ turn _ ->
                                                turns <- turns + 1

                                                let shellCall raw =
                                                    [ ModelItem.ToolCall
                                                          { name = "shell"
                                                            providerCallId = "request-" + string turns
                                                            arguments = exact raw } ]

                                                let items =
                                                    if turns = 1 then
                                                        shellCall (hostCommandWithWait 0 f "printf x > marker")
                                                    else
                                                        let snapshot =
                                                            turn.conversation
                                                            |> List.rev
                                                            |> List.pick (function
                                                                | TranscriptItem.ToolResult(_, content) ->
                                                                    Some(
                                                                        returned (CallOutcome.Returned(Some content))
                                                                    )
                                                                | _ -> None)

                                                        if
                                                            snapshot.GetProperty("command_state").GetString() = "running"
                                                        then
                                                            shellCall (
                                                                json
                                                                    {| operation = "interact"
                                                                       session =
                                                                        snapshot.GetProperty("session").GetString()
                                                                       wait_ms = 100 |}
                                                            )
                                                        else
                                                            Expect.equal
                                                                (snapshot.GetProperty("exit_code").GetInt32())
                                                                0
                                                                (string snapshot)

                                                            [ ModelItem.Text(body "Done.") ]

                                                Task.FromResult(
                                                    CallOutcome.Returned
                                                        { items = items
                                                          envelope = None
                                                          visibleReasoning = None
                                                          stopReason =
                                                            match items with
                                                            | [ ModelItem.Text _ ] -> StopReason.Natural
                                                            | _ -> StopReason.ToolUse
                                                          usage = ModelUsage.unknown }
                                                ) }

                                    let execution =
                                        Execution(
                                            f.store,
                                            { context = ContextPolicy.defaults
                                              contentLimits = limits
                                              model = model
                                              tools = [ f.mount.adapter ]
                                              prefix = fun _ -> Ok(body "Complete the task.")
                                              notify = ignore
                                              clock = now
                                              operationTimeout = TimeSpan.FromSeconds 10.
                                              inlineResultBytes = 8192L
                                              limits = ExecutionLimits.defaults }
                                        )

                                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                                    do! execution.RunUntilIdle(f.session, timeout.Token)
                                    Expect.isGreaterThanOrEqual turns 2 "execute, observe completion, finish"
                                    Expect.equal reviews 1 "one independent review"
                                    Expect.equal (readMarker f) "x" "host command ran"
                                    Expect.isEmpty (f.store.PendingQuestions f.session |> ok) "no user prompt"

                                    let transcript, _ = f.store.Conversation(f.session, limits) |> ok

                                    let assistantText =
                                        transcript
                                        |> List.choose (function
                                            | TranscriptItem.AssistantText content -> Some(Content.preview content)
                                            | _ -> None)

                                    Expect.equal
                                        assistantText
                                        [ "Done." ]
                                        "review output stays outside the task transcript"
                                })) ] ]
