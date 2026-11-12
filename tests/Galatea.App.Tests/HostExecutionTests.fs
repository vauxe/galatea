module Galatea.App.HostExecutionTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let private bounds =
    { ShellLimits.defaults with
        bufferedOutputBytes = 1_048_576L
        waitMilliseconds = 5000
        sessions = 8 }

let private exact text = ExactText.tryCreate 65_536L text |> ok
let private body text = Content.text limits text |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private json value = JsonSerializer.Serialize value

type private Fixture =
    { store: Store
      root: string
      session: SessionId
      mount: Shell.Mount }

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

let private withFixture enabled test =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-host-approval-" + Guid.NewGuid().ToString("N"))

        let workspace = Path.Combine(root, "workspace")
        Directory.CreateDirectory workspace |> ignore

        try
            use store = Store.openDirectory (Path.Combine(root, "state", "store")) |> ok
            use mount = Shell.createWithHost bounds limits None enabled None store |> ok
            let session = createSession store workspace "main"

            return!
                test
                    { store = store
                      root = workspace
                      session = session
                      mount = mount }
        finally
            Directory.Delete(root, true)
    }

let private prepareManyWithGuidance wake fixture (mount: Shell.Mount) session arguments =
    let store = fixture.store
    let current = store.Session session |> ok |> Option.get

    if wake && current.assignment.IsNone then
        store.AdmitMessage(
            limits,
            { requestId = Guid.NewGuid().ToString("N")
              selector = current.selector
              requestedWorkdir = None
              binding = current.binding
              content = body "Continue." }
        )
        |> ok
        |> ignore

    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    let _, turn =
        store.BeginModelStep(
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
        store.CommitTurn(
            limits,
            turn.id,
            { items =
                arguments
                |> List.mapi (fun index arguments ->
                    ModelItem.ToolCall
                        { name = mount.adapter.declaration.name
                          providerCallId = "shell-" + string index
                          arguments = exact arguments })
              envelope = None
              visibleReasoning = None
              stopReason = StopReason.ToolUse
              usage = ModelUsage.unknown },
            (fun id call -> mount.adapter.prepare id call |> Result.map _.resources),
            now ()
        )
        |> ok

    calls

let private prepareMany fixture mount session arguments =
    prepareManyWithGuidance true fixture mount session arguments

let private prepare fixture mount session arguments =
    prepareMany fixture mount session [ arguments ] |> List.exactlyOne

let private executePrepared (adapter: ToolAdapter) (context: OperationContext) request cancellation =
    match adapter.prepare context.callId request with
    | Ok prepared -> prepared.run context cancellation
    | Error reason -> Task.FromResult(CallOutcome.Refused(Problem.create (Content.text limits reason |> ok)))

let private executeBefore deadline fixture (mount: Shell.Mount) (call: Call) cancellation =
    let _, observation = fixture.store.StartTool(call.id, now ()) |> ok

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
        let! result = executePrepared mount.adapter context tool cancellation

        fixture.store.CompleteTool(limits, observation.id, result, now ())
        |> ok
        |> ignore

        return result
    }

let private executeAsync fixture mount call cancellation =
    executeBefore
        (Instant(DateTimeOffset.UtcNow.AddSeconds(20.).ToUnixTimeMilliseconds()))
        fixture
        mount
        call
        cancellation

let private wait (work: Task<'a>) =
    task { return! work.WaitAsync(TimeSpan.FromSeconds 10.) }

let private execute fixture mount call =
    task { return! executeAsync fixture mount call CancellationToken.None |> wait }

let private start fixture call cancellation =
    executeAsync fixture fixture.mount call cancellation

let private invoke fixture mount session arguments =
    task {
        let call = prepare fixture mount session arguments
        let! result = execute fixture mount call
        return call.id, result
    }

let private returned result =
    match result with
    | CallOutcome.Returned(Some content) ->
        match AgentContent.parts content with
        | ContentPart.Text text :: _ ->
            use doc = JsonDocument.Parse(ExactText.value text)
            doc.RootElement.Clone()
        | _ -> failtest "Expected metadata."
    | other -> failtestf "Expected returned output: %A" other

// A returned shell snapshot can precede command completion, even for a short command.
let private completed fixture result =
    task {
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        let mutable snapshot = returned result

        while snapshot.GetProperty("command_state").GetString() = "running" do
            if timeout.IsCancellationRequested then
                failtestf "Command did not finish: %O" snapshot

            let call =
                prepare
                    fixture
                    fixture.mount
                    fixture.session
                    (json
                        {| operation = "interact"
                           session = snapshot.GetProperty("session").GetString()
                           wait_ms = 100 |})

            let! awaited2 = start fixture call timeout.Token |> wait
            snapshot <- awaited2 |> returned

        Expect.equal (snapshot.GetProperty("command_state").GetString()) "exited" (string snapshot)
        Expect.equal (snapshot.GetProperty("exit_code").GetInt32()) 0 (string snapshot)
        return snapshot
    }

let private refused result =
    match result with
    | CallOutcome.Refused _ -> ()
    | other -> failtestf "Expected refusal: %A" other

let private hostCommandWithWait waitMs fixture command =
    json
        {| operation = "run"
           target = "host"
           command = command
           cwd = fixture.root
           reason = "Manage a backend host file."
           permissions = {| unrestricted = true |}
           wait_ms = waitMs |}

let private hostCommand fixture command =
    hostCommandWithWait 1000 fixture command

let private request fixture command =
    task { return! invoke fixture fixture.mount fixture.session (hostCommand fixture command) }

let private answer fixture approval text =
    QuestionTool.answer limits fixture.store fixture.session approval text
    |> ok
    |> ignore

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

let private withModelReviewClock clock reviewLimits fixture respond test =
    task {
        let model _ =
            { imageDetailPolicy = ImageDetailPolicy.PerImage
              turn = fun context request cancellation -> respond context request cancellation }

        let reviewer =
            ToolApprovalReviewer.createWithClock clock reviewLimits limits 128_000L model fixture.store

        use mount =
            Shell.createWithHost bounds limits None true (Some reviewer) fixture.store |> ok

        return! test { fixture with mount = mount }

    }

let private withModelReviewLimits reviewLimits fixture respond test =
    task { return! withModelReviewClock now reviewLimits fixture respond test }

let private withModelReview fixture respond test =
    task { return! withModelReviewLimits ApprovalLimits.defaults fixture respond test }

let private approval fixture call =
    fixture.store.ToolApproval call |> ok |> Option.get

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

let private control fixture operation =
    fixture.store.ApplyControl(
        limits,
        fixture.session,
        Guid.NewGuid().ToString("N"),
        InputSource.User,
        operation,
        now ()
    )
    |> ok
    |> ignore

let private reviewEvidence (request: TurnRequest) =
    match request.conversation.Head with
    | TranscriptItem.Input(_, content) -> Content.preview content
    | _ -> failtest "Expected review evidence."

let private withDatabase fixture action =
    use connection =
        new SqliteConnection(
            SqliteConnectionStringBuilder(
                DataSource = Path.Combine(fixture.store.Directory, "agent.sqlite"),
                Pooling = false
            )
                .ToString()
        )

    connection.Open()
    use command = connection.CreateCommand()
    action command

let private metadata fixture id =
    withDatabase fixture (fun command ->
        command.CommandText <- "SELECT metadata FROM calls WHERE id = @id;"
        command.Parameters.AddWithValue("@id", CallId.toText id) |> ignore
        use document = JsonDocument.Parse(unbox<byte[]> (command.ExecuteScalar()))
        document.RootElement.Clone())

let private compact fixture =
    let current = fixture.store.Session fixture.session |> ok |> Option.get

    let request () =
        let history, envelopes = fixture.store.Conversation(fixture.session, limits) |> ok
        let inputs = fixture.store.PendingInputs fixture.session |> ok

        { facts =
            { session = fixture.session
              purpose = ModelPurpose.Respond
              imageDetailPolicy = ImageDetailPolicy.PerImage
              binding = current.binding
              prefix = body "test"
              prefixDigest = "test"
              tools = []
              inputs = inputs |> List.map _.id }
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes }

    let response =
        { items = [ ModelItem.Text(body "Continue the open process.") ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.Natural
          usage = ModelUsage.unknown }
    // Commit the pending launch result to create a complete context boundary.
    let _, turn = fixture.store.BeginModelStep(request (), now ()) |> ok

    fixture.store.CommitTurn(
        limits,
        turn.id,
        response,
        (fun id call -> fixture.mount.adapter.prepare id call |> Result.map _.resources),
        now ()
    )
    |> ok
    |> ignore

    let request = request ()

    let compact =
        fixture.store.CompactionRequest(
            request,
            request.conversation.Length - request.inputs.Length,
            128000L,
            96000L,
            limits
        )
        |> ok
        |> Option.get

    let _, observation = fixture.store.BeginCompaction(compact, now ()) |> ok

    fixture.store.CompleteCompaction(limits, observation.id, CallOutcome.Returned response, now ())
    |> ok
    |> ignore

let private withAuthorizedService fixture access respond test =
    task {
        let changes = Event<CallId>()

        let reviewer =
            respond
            |> Option.map (fun respond ->
                ToolApprovalReviewer.create
                    limits
                    128_000L
                    (fun _ ->
                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                          turn = respond })
                    fixture.store)

        let coordinator =
            ToolAuthorizationCoordinator(fixture.store, reviewer, changes.Trigger)

        let mutable executions = 0

        let adapter =
            { declaration =
                ToolContracts.declaration
                    "service_write"
                    "Write fixture data."
                    """{"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false}"""
              summarize = CallSummary.generic
              prepare =
                fun _ request ->
                    Ok
                        { resources = CallResources.execution None
                          run =
                            fun _ _ ->
                                executions <- executions + 1
                                Task.FromResult(CallOutcome.Returned(Some(body (ExactText.value request.arguments)))) } }

        let authority =
            { declaration = adapter.declaration
              identity = "configured-service-v1"
              boundary = "Fixture service account. All arguments to service_write; no per-file isolation." }

        let makeMount authority : Shell.Mount =
            { adapter = ToolAuthorizationPolicy.protect limits fixture.store coordinator access authority adapter
              approvalChanged = changes.Publish
              closeOwner = fun _ _ -> Task.FromResult(Ok())
              close = ignore }

        let session =
            fixture.store.AdmitMessage(
                limits,
                { requestId = Guid.NewGuid().ToString("N")
                  selector = "service-task"
                  requestedWorkdir = None
                  binding =
                    { model = "fixture"
                      dialect = "test"
                      reasoningEffort = None
                      workingDirectory = fixture.root
                      tools = set [ "service_write"; "delegate" ] }
                  content = body "Use the fixture service for the requested task." }
            )
            |> ok
            |> _.session

        let fixture =
            { fixture with
                session = session
                mount = makeMount authority }

        return!
            test fixture (fun () -> executions) (fun (identity, restart) ->
                let authority = { authority with identity = identity }

                if restart then
                    let coordinator =
                        ToolAuthorizationCoordinator(fixture.store, reviewer, changes.Trigger)

                    { fixture.mount with
                        adapter =
                            ToolAuthorizationPolicy.protect limits fixture.store coordinator access authority adapter }
                else
                    makeMount authority)

    }

let tests =
    testList
        "host execution"
        [ testList
              "unit"
              [ testCase "host access defaults off and requires a boolean opt-in"
                <| fun () ->
                    Expect.equal
                        (Config.parse """{"model":{"kind":"stub"}}""" |> ok).approvalMode
                        ApprovalMode.Model
                        "model review by default"

                    Expect.equal
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"approval":"user"}}""" |> ok).approvalMode
                        ApprovalMode.User
                        "explicit user mode"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"approval":"allow"}}""")
                        "unknown mode refused"

                    Expect.isFalse (Config.parse """{"model":{"kind":"stub"}}""" |> ok).hostExecution "default off"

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
                            JsonSerializer.Deserialize<Galatea.Protocol.CallSnapshot>(JsonSerializer.Serialize snapshot)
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
              [ testCaseTask "one call reviews, executes, records its decision and charges isolated review"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ request _ ->
                                                Expect.equal
                                                    (request.tools |> List.map _.name)
                                                    [ "review_files" ]
                                                    "inspection only"

                                                Expect.isEmpty request.envelopes "no main-model continuation"

                                                Expect.equal
                                                    request.binding.tools
                                                    (set [ "review_files" ])
                                                    "bounded inspection authority"

                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! call, result = request fixture "printf x >> marker"
                                                    let! awaited7 = completed fixture result
                                                    awaited7 |> ignore

                                                    Expect.equal
                                                        ((returned result).GetProperty("execution_target").GetString())
                                                        "host"
                                                        "direct result"

                                                    Expect.equal
                                                        ((returned result)
                                                            .GetProperty("approval")
                                                            .GetProperty("status")
                                                            .GetString())
                                                        "approved"
                                                        "agent receives review status"

                                                    Expect.equal
                                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                                        "x"
                                                        "executed once"

                                                    Expect.equal
                                                        (approval fixture call).status
                                                        ApprovalStatus.Approved
                                                        "decision retained"

                                                    Expect.isEmpty
                                                        (fixture.store.PendingQuestions fixture.session |> ok)
                                                        "no manual prompt"

                                                    Expect.isError
                                                        (QuestionTool.answer
                                                            limits
                                                            fixture.store
                                                            fixture.session
                                                            call
                                                            "Approve once")
                                                        "cannot replace model decision"

                                                    let review =
                                                        fixture.store.Observations()
                                                        |> ok
                                                        |> List.filter (fun o ->
                                                            (fixture.store.Call o.id |> ok).parent = Some call)
                                                        |> List.exactlyOne

                                                    Expect.equal review.usage.inputTokens (Some 17L) "input usage"
                                                    Expect.equal review.usage.outputTokens (Some 9L) "output usage"

                                                    let record =
                                                        fixture.store.ConversationRecord(
                                                            "observation:" + CallId.toText review.id
                                                        )
                                                        |> ok
                                                        |> Option.get

                                                    Expect.equal
                                                        record.purpose
                                                        (Some CallPurpose.HostReview)
                                                        "explicit purpose persisted"

                                                    Expect.isEmpty
                                                        (ClientProjection.conversationEntries
                                                            CallSummary.generic
                                                            fixture.session
                                                            false
                                                            record)
                                                        "review is not assistant speech"

                                                    Expect.isNonEmpty
                                                        (ClientProjection.conversationEntries
                                                            CallSummary.generic
                                                            fixture.session
                                                            true
                                                            record)
                                                        "diagnostics remain"

                                                    Expect.isNonEmpty
                                                        (ClientProjection.conversationEntries
                                                            CallSummary.generic
                                                            fixture.session
                                                            false
                                                            { record with purpose = None })
                                                        "ordinary model response visible"

                                                    return
                                                        Expect.isError
                                                            (fixture.store.ClaimToolExecution(
                                                                fixture.session,
                                                                call,
                                                                "different-backend"
                                                            ))
                                                            "grant cannot be reused"
                                                })

                                })

                    }
                testCaseTask "denial and malformed review are different states and never execute"
                <| fun () ->
                    task {
                        for text, expected in
                            [ """{"outcome":"deny","rationale":"Not authorized."}""", ApprovalStatus.Denied
                              "not-json", ApprovalStatus.Failed ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        return!
                                            withModelReview
                                                fixture
                                                (fun _ _ _ -> Task.FromResult(reviewResponse text))
                                                (fun fixture ->
                                                    task {
                                                        let! call, result = request fixture "touch marker"
                                                        refused result

                                                        Expect.equal
                                                            (approval fixture call).status
                                                            expected
                                                            "typed review outcome"

                                                        return
                                                            Expect.isFalse
                                                                (File.Exists(Path.Combine(fixture.root, "marker")))
                                                                "no process"
                                                    })

                                    })

                    }
                testCaseTask "provider exceptions fail review without executing"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ _ -> failwith "provider unavailable")
                                            (fun fixture ->
                                                task {
                                                    let! call, result = request fixture "touch marker"
                                                    refused result

                                                    Expect.equal
                                                        (approval fixture call).status
                                                        ApprovalStatus.Failed
                                                        "failure is not denial"

                                                    return
                                                        Expect.isFalse
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "no process"
                                                })

                                })

                    }
                testCaseTask "continuous guidance changes exhaust the separate attempt limit without execution"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ _ ->
                                                reviews <- reviews + 1
                                                createSession fixture.store fixture.root "main" |> ignore
                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! call, result = request fixture "touch marker"
                                                    refused result

                                                    Expect.equal
                                                        reviews
                                                        3
                                                        "three evidence attempts including the first"

                                                    Expect.equal
                                                        (approval fixture call).status
                                                        ApprovalStatus.Failed
                                                        "no stale verdict accepted"

                                                    Expect.stringContains
                                                        (approval fixture call).rationale
                                                        "attempt limit"
                                                        "incomplete rather than denial"

                                                    return
                                                        Expect.isFalse
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "no process"
                                                })

                                })

                    }
                testCaseTask "changed Goal definitions refresh both allow and deny decisions"
                <| fun () ->
                    task {
                        for firstOutcome in [ "allow"; "deny" ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        let mutable reviews = 0

                                        return!
                                            withModelReview
                                                fixture
                                                (fun _ request _ ->
                                                    reviews <- reviews + 1

                                                    if reviews = 1 then
                                                        control
                                                            fixture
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
                                                        Expect.equal
                                                            request.conversation.Length
                                                            1
                                                            "old review history discarded"

                                                        let evidence = reviewEvidence request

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
                                                (fun fixture ->
                                                    task {
                                                        let! call, result = request fixture "touch marker"
                                                        refused result
                                                        Expect.equal reviews 2 "one fresh review"

                                                        Expect.equal
                                                            (approval fixture call).rationale
                                                            "User requires inspection only."
                                                            "fresh decision retained"

                                                        return
                                                            Expect.isFalse
                                                                (File.Exists(Path.Combine(fixture.root, "marker")))
                                                                "no stale execution"
                                                    })

                                    })

                    }
                testCaseTask "new user guidance refreshes evidence and permits a fresh approval"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ request _ ->
                                                reviews <- reviews + 1

                                                if reviews = 1 then
                                                    createSession fixture.store fixture.root "main" |> ignore
                                                else
                                                    Expect.equal
                                                        request.conversation.Length
                                                        1
                                                        "fresh reviewer conversation"

                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! _, result = request fixture "touch marker"
                                                    let! awaited23 = completed fixture result
                                                    awaited23 |> ignore
                                                    Expect.equal reviews 2 "refreshed once"

                                                    return
                                                        Expect.isTrue
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "fresh approval executed"
                                                })

                                })

                    }
                testCaseTask "clearing automatic pursuit does not revoke admitted action evidence"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    control fixture (SessionControl.Goal(0L, Some(exact "Write marker.")))
                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ _ ->
                                                reviews <- reviews + 1
                                                control fixture (SessionControl.Goal(1L, None))
                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! _, result = request fixture "touch marker"
                                                    returned result |> ignore

                                                    return
                                                        Expect.equal
                                                            reviews
                                                            1
                                                            "goal state changes are not authorization revisions"
                                                })

                                })

                    }
                testCaseTask "model approval waits through pause and rechecks guidance before consumption"
                <| fun () ->
                    task {
                        for changeGuidance in [ false; true ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        return!
                                            withModelReview
                                                fixture
                                                (fun _ _ _ ->
                                                    control fixture SessionControl.Pause
                                                    allowed ())
                                                (fun fixture ->
                                                    task {
                                                        let call =
                                                            prepare
                                                                fixture
                                                                fixture.mount
                                                                fixture.session
                                                                (hostCommand fixture "touch marker")

                                                        let work = start fixture call CancellationToken.None

                                                        Expect.isFalse
                                                            work.IsCompleted
                                                            "approved action waits while paused"

                                                        Expect.isFalse
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "no effects while paused"

                                                        if changeGuidance then
                                                            control
                                                                fixture
                                                                (SessionControl.Goal(0L, Some(exact "Inspect only.")))

                                                        control fixture SessionControl.Resume

                                                        if changeGuidance then
                                                            let! awaited2 = wait work
                                                            awaited2 |> refused

                                                            return
                                                                Expect.isFalse
                                                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                                                    "stale approval refused"
                                                        else
                                                            let! awaited3 = wait work
                                                            let! awaited1 = awaited3 |> completed fixture
                                                            awaited1 |> ignore

                                                            return
                                                                Expect.isTrue
                                                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                                                    "unchanged approval executes"
                                                    })

                                    })

                    }
                testCaseTask "more than 64 original messages remain reviewable without dropping authority"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    for _ in 1..66 do
                                        createSession fixture.store fixture.root "main" |> ignore

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ request _ ->
                                                let text =
                                                    request.conversation
                                                    |> List.pick (function
                                                        | TranscriptItem.Input(_, content) ->
                                                            Some(Content.preview content)
                                                        | _ -> None)

                                                Expect.stringContains
                                                    text
                                                    "original_guidance"
                                                    "original guidance included"

                                                Expect.stringContains
                                                    text
                                                    "Execute the requested task."
                                                    "earliest authority preserved"

                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! awaited31 = request fixture "printf x > marker"
                                                    return awaited31 |> snd |> returned |> ignore
                                                })

                                })

                    }
                testCaseTask "concurrent host commands wait for the Session model slot"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let release =
                                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ _ ->
                                                task {
                                                    Interlocked.Increment(&reviews) |> ignore
                                                    do! release.Task
                                                    return! allowed ()
                                                })
                                            (fun fixture ->
                                                task {
                                                    let calls =
                                                        prepareMany
                                                            fixture
                                                            fixture.mount
                                                            fixture.session
                                                            [ hostCommandWithWait 0 fixture "touch first"
                                                              hostCommandWithWait 0 fixture "touch second" ]

                                                    let first = start fixture calls[0] CancellationToken.None
                                                    let second = start fixture calls[1] CancellationToken.None

                                                    try
                                                        Expect.equal reviews 1 "second review waits without failing"
                                                        Expect.isFalse second.IsCompleted "second command is pending"
                                                    finally
                                                        release.TrySetResult() |> ignore

                                                    let! results = Task.WhenAll [| first; second |] |> wait

                                                    for result in results do
                                                        let! _ = completed fixture result
                                                        ()

                                                    Expect.equal reviews 2 "each command independently reviewed"

                                                    Expect.isTrue
                                                        (File.Exists(Path.Combine(fixture.root, "first")))
                                                        "first command"

                                                    return
                                                        Expect.isTrue
                                                            (File.Exists(Path.Combine(fixture.root, "second")))
                                                            "second command"
                                                })

                                })

                    }
                testCaseTask "long working history is bounded while original guidance remains complete"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable omitted = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ request _ ->
                                                let text =
                                                    request.conversation
                                                    |> List.pick (function
                                                        | TranscriptItem.Input(_, content) ->
                                                            Some(Content.preview content)
                                                        | _ -> None)

                                                use doc = JsonDocument.Parse text

                                                omitted <-
                                                    max
                                                        omitted
                                                        (doc.RootElement
                                                            .GetProperty("omitted_transcript_items")
                                                            .GetInt32())

                                                Expect.stringContains
                                                    text
                                                    "Execute the requested task."
                                                    "original authority never removed"

                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    for _ in 1..7 do
                                                        let! awaited37 = request fixture "printf '%012000d' 0"
                                                        awaited37 |> snd |> returned |> ignore

                                                    return
                                                        Expect.isGreaterThan
                                                            omitted
                                                            0
                                                            "bounded recent evidence replaces whole-transcript failure"
                                                })

                                })

                    }
                testCaseTask "authorization is bound to one invocation and backend and consumed atomically"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let call =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "touch marker")

                                    fixture.store.StartTool(call.id, now ()) |> ok |> ignore

                                    fixture.store.RegisterHostExecution(
                                        fixture.session,
                                        call.id,
                                        "backend",
                                        ApprovalMode.User
                                    )
                                    |> ok

                                    Expect.isError
                                        (fixture.store.RegisterHostExecution(
                                            fixture.session,
                                            call.id,
                                            "replacement",
                                            ApprovalMode.User
                                        ))
                                        "cannot re-register"

                                    answer fixture call.id HostExecutionRequest.approvalAnswer

                                    Expect.isError
                                        (fixture.store.ClaimToolExecution(fixture.session, call.id, "replacement"))
                                        "backend lifetime enforced"

                                    let other = createSession fixture.store fixture.root "other"

                                    Expect.isError
                                        (fixture.store.ClaimToolExecution(other, call.id, "backend"))
                                        "session enforced"

                                    let attempts =
                                        [| for _ in 1..4 ->
                                               Task.Run(fun () ->
                                                   fixture.store.ClaimToolExecution(
                                                       fixture.session,
                                                       call.id,
                                                       "backend"
                                                   )) |]

                                    let! outcomes = Task.WhenAll attempts |> wait

                                    Expect.equal
                                        (outcomes |> Array.filter Result.isOk |> Array.length)
                                        1
                                        "one atomic claim"

                                    Expect.equal
                                        (outcomes |> Array.filter Result.isError |> Array.length)
                                        3
                                        "duplicates rejected"

                                    fixture.store.FinishToolApproval(call.id, ApprovalDecision.failed "Late timeout")
                                    |> ok

                                    Expect.equal
                                        (approval fixture call.id).status
                                        ApprovalStatus.Approved
                                        "consumed authorization remains historical evidence"

                                    return
                                        Expect.isFalse
                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                            "authorization itself has no external effect"
                                })

                    }
                testCaseTask "stopping a Session closes its pending question and revokes authorization"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let call =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "touch marker")

                                    let work = start fixture call CancellationToken.None

                                    fixture.store.ApplyControl(
                                        limits,
                                        fixture.session,
                                        "stop",
                                        InputSource.User,
                                        SessionControl.Cancel,
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let! awaited4 = wait work
                                    awaited4 |> refused

                                    Expect.equal
                                        (approval fixture call.id).status
                                        ApprovalStatus.Cancelled
                                        "stop invalidates review"

                                    Expect.isEmpty
                                        (fixture.store.PendingQuestions fixture.session |> ok)
                                        "no stale question"

                                    Expect.isError
                                        (QuestionTool.answer
                                            limits
                                            fixture.store
                                            fixture.session
                                            call.id
                                            "Approve once")
                                        "late answer refused"

                                    return
                                        Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process"
                                })

                    }
                testCaseTask "manual approval resumes the same call and publishes phase changes"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let states = ResizeArray<string>()

                                    fixture.mount.approvalChanged.Add(fun id ->
                                        states.Add(ApprovalStatus.key (approval fixture id).status))

                                    let call =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "printf x > marker")

                                    let work = start fixture call CancellationToken.None
                                    Expect.isFalse work.IsCompleted "suspended at approval"

                                    Expect.equal
                                        (approval fixture call.id).status
                                        ApprovalStatus.AwaitingUser
                                        "waiting state"

                                    let snapshot =
                                        fixture.store.SessionStatus fixture.session
                                        |> ok
                                        |> Option.get
                                        |> ClientProjection.session limits CallSummary.generic 128_000L

                                    Expect.equal
                                        snapshot.question.Value.id
                                        (CallId.toText call.id)
                                        "question belongs to command"

                                    Expect.equal
                                        snapshot.active_calls.Head.approval.Value.status
                                        "awaiting_user"
                                        "reconnect state"

                                    Expect.isFalse
                                        (File.Exists(Path.Combine(fixture.root, "marker")))
                                        "no effects before answer"

                                    let other = createSession fixture.store fixture.root "other"

                                    Expect.isError
                                        (QuestionTool.answer limits fixture.store other call.id "Approve once")
                                        "other session cannot answer"

                                    answer fixture call.id HostExecutionRequest.approvalAnswer
                                    let! awaited5 = wait work
                                    let! awaited2 = awaited5 |> completed fixture
                                    awaited2 |> ignore

                                    Expect.equal
                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                        "x"
                                        "same call executed"

                                    Expect.equal
                                        (approval fixture call.id).status
                                        ApprovalStatus.Approved
                                        "decision retained"

                                    Expect.isTrue (states.Contains "approved") "approval notification"

                                    return
                                        Expect.isEmpty
                                            (fixture.store.PendingQuestions fixture.session |> ok)
                                            "no stale question"
                                })

                    }
                testCaseTask "manual denial and ambiguous text never execute"
                <| fun () ->
                    task {
                        for text in [ "Deny"; "perhaps" ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        let call =
                                            prepare
                                                fixture
                                                fixture.mount
                                                fixture.session
                                                (hostCommand fixture "touch marker")

                                        let work = start fixture call CancellationToken.None
                                        answer fixture call.id text
                                        let! awaited6 = wait work
                                        awaited6 |> refused

                                        Expect.equal
                                            (approval fixture call.id).status
                                            ApprovalStatus.Denied
                                            "user refusal"

                                        return
                                            Expect.isFalse
                                                (File.Exists(Path.Combine(fixture.root, "marker")))
                                                "no process"
                                    })

                    }
                testCaseTask "manual approval remains bound to its operation across messages and Goal edits"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let call =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "touch marker")

                                    let work = start fixture call CancellationToken.None
                                    createSession fixture.store fixture.root "main" |> ignore
                                    control fixture (SessionControl.Goal(0L, Some(exact "Another objective.")))

                                    Expect.equal
                                        (approval fixture call.id).status
                                        ApprovalStatus.AwaitingUser
                                        "explicit approval still required"

                                    answer fixture call.id HostExecutionRequest.approvalAnswer
                                    let! awaited7 = wait work
                                    let! awaited3 = awaited7 |> completed fixture
                                    awaited3 |> ignore

                                    Expect.equal
                                        (approval fixture call.id).status
                                        ApprovalStatus.Approved
                                        "user approved the exact operation"

                                    Expect.isEmpty
                                        (fixture.store.PendingQuestions fixture.session |> ok)
                                        "question closed"

                                    return
                                        Expect.isTrue
                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                            "approved process executed"
                                })

                    }
                testCaseTask "manual answers during pause wait for resume or cancellation"
                <| fun () ->
                    task {
                        for resume in [ true; false ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        let call =
                                            prepare
                                                fixture
                                                fixture.mount
                                                fixture.session
                                                (hostCommand fixture "touch marker")

                                        let work = start fixture call CancellationToken.None
                                        control fixture SessionControl.Pause
                                        answer fixture call.id HostExecutionRequest.approvalAnswer
                                        Expect.isFalse work.IsCompleted "answer cannot execute while paused"

                                        Expect.isFalse
                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                            "no effects while paused"

                                        control
                                            fixture
                                            (if resume then
                                                 SessionControl.Resume
                                             else
                                                 SessionControl.Cancel)

                                        if resume then
                                            let! awaited8 = wait work
                                            let! awaited4 = awaited8 |> completed fixture
                                            awaited4 |> ignore

                                            return
                                                Expect.isTrue
                                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                                    "resume consumes answer"
                                        else
                                            let! awaited9 = wait work
                                            awaited9 |> refused

                                            return
                                                Expect.isFalse
                                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                                    "cancel revokes answer"
                                    })

                    }
                testCaseTask "cancellation closes an unanswered review without starting a process"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let call =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "touch marker")

                                    use cancellation = new CancellationTokenSource()
                                    let work = start fixture call cancellation.Token
                                    cancellation.Cancel()

                                    do!
                                        (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                            (fun () ->
                                                task {
                                                    let! _ = wait work
                                                    return ()
                                                })
                                            "cancelled wait")

                                    Expect.equal
                                        (approval fixture call.id).status
                                        ApprovalStatus.Cancelled
                                        "cancelled review"

                                    Expect.isEmpty
                                        (fixture.store.PendingQuestions fixture.session |> ok)
                                        "no stale question"

                                    return
                                        Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process"
                                })

                    }
                testCaseTask "host opt-in and explicit target are required"
                <| fun () ->
                    task {
                        do!
                            withFixture false (fun fixture ->
                                task {
                                    let! call, result = request fixture "touch marker"
                                    refused result
                                    Expect.isNone (fixture.store.ToolApproval call |> ok) "no approval created"

                                    let! awaited49 =
                                        invoke
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (json
                                                {| operation = "run"
                                                   command = "touch marker" |})

                                    awaited49 |> snd |> refused

                                    return
                                        Expect.isFalse
                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                            "no fallback"
                                })

                    }
                testCaseTask "restricted resource requests are rejected and never execute or enter review"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ _ ->
                                                reviews <- reviews + 1
                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    for permissions in
                                                        [ None
                                                          Some "{}"
                                                          Some "{\"read\":[\"/tmp\"]}"
                                                          Some "{\"write\":[\"/tmp\"]}"
                                                          Some "{\"network\":true}"
                                                          Some "{\"unrestricted\":false}" ] do
                                                        let node =
                                                            System.Text.Json.Nodes.JsonNode.Parse(
                                                                hostCommand fixture "touch marker"
                                                            )
                                                            |> nonNull

                                                        match permissions with
                                                        | None -> node.AsObject().Remove("permissions") |> ignore
                                                        | Some value ->
                                                            node["permissions"] <-
                                                                System.Text.Json.Nodes.JsonNode.Parse value

                                                        let arguments = node.ToJsonString()

                                                        Expect.isError
                                                            (HostExecutionRequest.decode (exact arguments))
                                                            "only explicit unrestricted access decodes"

                                                        Expect.isEmpty
                                                            (prepareMany
                                                                fixture
                                                                fixture.mount
                                                                fixture.session
                                                                [ arguments ])
                                                            "restricted requests are refused during admission"

                                                        let legacyMount =
                                                            { fixture.mount with
                                                                adapter =
                                                                    { fixture.mount.adapter with
                                                                        summarize = CallSummary.generic
                                                                        prepare =
                                                                            fun _ _ ->
                                                                                Ok
                                                                                    { resources =
                                                                                        CallResources.execution None
                                                                                      run =
                                                                                        fun _ _ ->
                                                                                            failtest
                                                                                                "Bypassed requests are not run." } } }

                                                        let call =
                                                            prepare fixture legacyMount fixture.session arguments

                                                        let _, observation =
                                                            fixture.store.StartTool(call.id, now ()) |> ok

                                                        Expect.isError
                                                            (fixture.store.RegisterHostExecution(
                                                                fixture.session,
                                                                call.id,
                                                                "backend",
                                                                ApprovalMode.Model
                                                            ))
                                                            "retained requests cannot enter review"

                                                        fixture.store.CompleteTool(
                                                            limits,
                                                            observation.id,
                                                            CallOutcome.Refused(
                                                                Problem.create (body "Retired request.")
                                                            ),
                                                            now ()
                                                        )
                                                        |> ok
                                                        |> ignore

                                                    Expect.equal reviews 0 "rejected before provider dispatch"

                                                    return
                                                        Expect.isFalse
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "no command executed"
                                                })

                                })

                    }
                testCaseTask "long launch and full stdin fit manual questions and model review"
                <| fun () ->
                    task {
                        for manual in [ false; true ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        let run fixture =
                                            task {
                                                let command = "cat > marker #" + String.replicate 5000 "x"

                                                let call =
                                                    prepare
                                                        fixture
                                                        fixture.mount
                                                        fixture.session
                                                        (hostCommand fixture command)

                                                let launching = start fixture call CancellationToken.None

                                                if manual then
                                                    let snapshot =
                                                        fixture.store.SessionStatus fixture.session
                                                        |> ok
                                                        |> Option.get
                                                        |> ClientProjection.session limits CallSummary.generic 128_000L

                                                    let question = snapshot.question |> Option.get

                                                    Expect.isGreaterThan
                                                        (Utf8.byteCount question.text)
                                                        4096
                                                        "complete launch question"

                                                    answer fixture call.id HostExecutionRequest.approvalAnswer

                                                let! awaited11 = wait launching

                                                let session =
                                                    (awaited11 |> returned).GetProperty("session").GetString()

                                                let input = String.replicate 4096 "z"

                                                let call =
                                                    prepare
                                                        fixture
                                                        fixture.mount
                                                        fixture.session
                                                        (json
                                                            {| operation = "interact"
                                                               session = session
                                                               input = input
                                                               eof = true
                                                               reason = "Complete stdin"
                                                               wait_ms = 1000 |})

                                                let writing = start fixture call CancellationToken.None

                                                if manual then
                                                    let snapshot =
                                                        fixture.store.SessionStatus fixture.session
                                                        |> ok
                                                        |> Option.get
                                                        |> ClientProjection.session limits CallSummary.generic 128_000L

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

                                                    Expect.equal
                                                        decoded
                                                        notification
                                                        "client preserves the full question"

                                                    answer fixture call.id HostExecutionRequest.approvalAnswer

                                                let! awaited12 = wait writing
                                                let! awaited5 = awaited12 |> completed fixture
                                                awaited5 |> ignore

                                                return
                                                    Expect.equal
                                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                                        input
                                                        "exact approved bytes delivered"
                                            }

                                        if manual then
                                            return! run fixture
                                        else
                                            return! withModelReview fixture (fun _ _ _ -> allowed ()) run
                                    })

                    }
                testCaseTask "host authority survives compaction and is reclaimed with closed history"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    return!
                                        withModelReview fixture (fun _ _ _ -> allowed ()) (fun fixture ->
                                            task {
                                                let! launch, result = request fixture "cat > marker"
                                                let session = (returned result).GetProperty("session").GetString()

                                                Expect.isFalse
                                                    ((metadata fixture launch).TryGetProperty("host_action") |> fst)
                                                    "no duplicate body"

                                                compact fixture
                                                fixture.store.CleanHistory(0L, 1024) |> ok |> ignore

                                                Expect.isOk
                                                    (fixture.store.HostAction launch)
                                                    "live launch arguments remain authoritative"

                                                let! input, result =
                                                    invoke
                                                        fixture
                                                        fixture.mount
                                                        fixture.session
                                                        (json
                                                            {| operation = "interact"
                                                               session = session
                                                               input = "retention-secret"
                                                               eof = true
                                                               reason = "Complete"
                                                               wait_ms = 1000 |})

                                                returned result |> ignore
                                                let meta = metadata fixture input

                                                Expect.isFalse
                                                    (meta.TryGetProperty("host_action") |> fst)
                                                    "stdin is not copied"

                                                Expect.equal
                                                    (meta.GetProperty("host_launch").GetString())
                                                    (CallId.toText launch)
                                                    "reference only"

                                                fixture.store.ApplyControl(
                                                    limits,
                                                    fixture.session,
                                                    "close",
                                                    InputSource.User,
                                                    SessionControl.Close,
                                                    now ()
                                                )
                                                |> ok
                                                |> ignore

                                                let cleaned = fixture.store.CleanHistory(0L, 1024) |> ok
                                                Expect.isTrue cleaned.budgetMet "closed history reclaimed"

                                                Expect.isError
                                                    (fixture.store.HostAction launch)
                                                    "removed authority is not reconstructed"

                                                let absent = CallId.derive [ "absent-launch" ] |> ok

                                                Expect.isError
                                                    (fixture.store.HostAction absent)
                                                    "unknown authority is a refusal"

                                                return
                                                    Expect.isError
                                                        (fixture.store.Call input)
                                                        "stdin payload reclaimed"
                                            })

                                })

                    }
                testCaseTask "approval rationales count toward retention even after call payload removal"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let call =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "touch marker")

                                    let _, observation = fixture.store.StartTool(call.id, now ()) |> ok

                                    fixture.store.RegisterHostExecution(
                                        fixture.session,
                                        call.id,
                                        "backend",
                                        ApprovalMode.User
                                    )
                                    |> ok

                                    let rationale = "\u0000" + String.replicate 1000 "密"
                                    fixture.store.FinishToolApproval(call.id, ApprovalDecision.deny rationale) |> ok

                                    fixture.store.CompleteTool(
                                        limits,
                                        observation.id,
                                        CallOutcome.Refused(Problem.create (body "denied")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    control fixture SessionControl.Close

                                    withDatabase fixture (fun command ->
                                        command.CommandText <- "UPDATE calls SET payload = NULL WHERE id = @id;"
                                        command.Parameters.AddWithValue("@id", CallId.toText call.id) |> ignore
                                        command.ExecuteNonQuery() |> ignore)

                                    let before = fixture.store.CleanHistory(Int64.MaxValue, 1024) |> ok

                                    Expect.isGreaterThanOrEqual
                                        before.retainedBytes
                                        3001L
                                        "UTF-8 rationale bytes counted"

                                    let cleaned = fixture.store.CleanHistory(0L, 1024) |> ok
                                    Expect.isTrue cleaned.budgetMet "all eligible detail reclaimed"
                                    Expect.equal cleaned.retainedBytes 0L "no retained payload bytes"
                                    let retained = approval fixture call.id
                                    Expect.equal retained.rationale "" "body removed from metadata"

                                    return
                                        Expect.equal retained.status ApprovalStatus.Denied "decision identity retained"
                                })

                    }
                testCaseTask "stdin is reviewed independently and keeps the launch scope"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ request _ ->
                                                reviews <- reviews + 1

                                                let evidence =
                                                    request.conversation
                                                    |> List.pick (function
                                                        | TranscriptItem.Input(_, text) -> Some(Content.preview text)
                                                        | _ -> None)

                                                if reviews = 2 then
                                                    Task.FromResult(
                                                        reviewResponse
                                                            """{"outcome":"deny","rationale":"Input denied."}"""
                                                    )
                                                else
                                                    if reviews = 3 then
                                                        Expect.stringContains
                                                            evidence
                                                            "approved-input"
                                                            "review sees exact input"

                                                    allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! launch, result =
                                                        request
                                                            fixture
                                                            "IFS= read -r value; printf '%s' \"$value\" > marker"

                                                    let session = (returned result).GetProperty("session").GetString()

                                                    let send text =
                                                        task {
                                                            return!
                                                                invoke
                                                                    fixture
                                                                    fixture.mount
                                                                    fixture.session
                                                                    (json
                                                                        {| operation = "interact"
                                                                           session = session
                                                                           input = text
                                                                           reason = "Supply requested input"
                                                                           wait_ms = 1000 |})

                                                        }

                                                    let! denied, result = send "denied-input\n"
                                                    refused result

                                                    Expect.equal
                                                        (approval fixture denied).status
                                                        ApprovalStatus.Denied
                                                        "independent refusal"

                                                    Expect.isFalse
                                                        (File.Exists(Path.Combine(fixture.root, "marker")))
                                                        "denied bytes never delivered"

                                                    let! accepted, result = send "approved-input\n"
                                                    let! awaited64 = completed fixture result
                                                    awaited64 |> ignore

                                                    Expect.equal
                                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                                        "approved-input"
                                                        "exactly approved bytes delivered"

                                                    Expect.equal
                                                        (fixture.store.HostAction accepted |> ok)
                                                            .request.workingDirectory
                                                        (fixture.store.HostAction launch |> ok)
                                                            .request.workingDirectory
                                                        "launch request retained"

                                                    return Expect.equal reviews 3 "launch and each input reviewed"
                                                })

                                })

                    }
                testCaseTask "EOF requires review and rejected EOF leaves stdin open"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ _ ->
                                                reviews <- reviews + 1

                                                if reviews = 2 then
                                                    Task.FromResult(
                                                        reviewResponse
                                                            """{"outcome":"deny","rationale":"Do not close yet."}"""
                                                    )
                                                else
                                                    allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! _, result = request fixture "cat > marker"
                                                    let session = (returned result).GetProperty("session").GetString()

                                                    let close () =
                                                        task {
                                                            let! awaited68 =
                                                                invoke
                                                                    fixture
                                                                    fixture.mount
                                                                    fixture.session
                                                                    (json
                                                                        {| operation = "interact"
                                                                           session = session
                                                                           eof = true
                                                                           reason = "Finish input"
                                                                           wait_ms = 1000 |})

                                                            return awaited68 |> snd
                                                        }

                                                    let! awaited69 = close ()
                                                    awaited69 |> refused

                                                    let! _, poll =
                                                        invoke
                                                            fixture
                                                            fixture.mount
                                                            fixture.session
                                                            (json
                                                                {| operation = "interact"
                                                                   session = session |})


                                                    Expect.isFalse
                                                        ((returned poll).GetProperty("input_closed").GetBoolean())
                                                        "rejected EOF has no effect"

                                                    let! awaited71 = close ()
                                                    let! closed = awaited71 |> completed fixture

                                                    return
                                                        Expect.isTrue
                                                            (closed.GetProperty("input_closed").GetBoolean())
                                                            "approved EOF delivered"
                                                })

                                })

                    }
                testCaseTask "reviewer inspections are bounded read-only evidence and are charged across turns"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Reviewer file inspection requires Linux"

                        do!
                            withFixture true (fun fixture ->
                                task {
                                    File.WriteAllText(
                                        Path.Combine(fixture.root, "script.sh"),
                                        "printf inspected > marker"
                                    )

                                    let mutable turns = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ request _ ->
                                                turns <- turns + 1

                                                let status =
                                                    fixture.store.SessionStatus fixture.session |> ok |> Option.get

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
                                                                          exact
                                                                              """{"operation":"read","path":"script.sh"}""" } ]
                                                              envelope = None
                                                              visibleReasoning = None
                                                              stopReason = StopReason.ToolUse
                                                              usage =
                                                                { ModelUsage.unknown with
                                                                    inputTokens = Some 11L
                                                                    outputTokens = Some 7L } }
                                                    )
                                                else
                                                    let result =
                                                        request.conversation
                                                        |> List.pick (function
                                                            | TranscriptItem.ToolResult("inspect-script", content) ->
                                                                Some(Content.preview content)
                                                            | _ -> None)

                                                    Expect.stringContains
                                                        result
                                                        "printf inspected"
                                                        "reviewer received real script contents"

                                                    Expect.isEmpty request.envelopes "no opaque continuation"
                                                    allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! call, result = request fixture "/bin/sh script.sh"
                                                    let! awaited75 = completed fixture result
                                                    awaited75 |> ignore
                                                    Expect.equal turns 2 "inspection then verdict"

                                                    let reviews =
                                                        fixture.store.Observations()
                                                        |> ok
                                                        |> List.filter (fun item ->
                                                            (fixture.store.Call item.id |> ok).parent = Some call)

                                                    Expect.equal
                                                        (reviews
                                                         |> List.sumBy (fun item ->
                                                             defaultArg item.usage.inputTokens 0L))
                                                        28L
                                                        "both review turns charged"

                                                    for item in fixture.store.Observations() |> ok do
                                                        let record =
                                                            fixture.store.ConversationRecord(
                                                                "observation:" + CallId.toText item.id
                                                            )
                                                            |> ok
                                                            |> Option.get

                                                        if record.purpose = Some CallPurpose.HostReview then
                                                            Expect.isEmpty
                                                                (ClientProjection.conversationEntries
                                                                    CallSummary.generic
                                                                    fixture.session
                                                                    false
                                                                    record)
                                                                "private review records hidden"

                                                    Expect.equal
                                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                                        "inspected"
                                                        "reviewed script ran"

                                                    Expect.equal
                                                        (approval fixture call).status
                                                        ApprovalStatus.Approved
                                                        "final verdict retained"

                                                    let transcript, _ =
                                                        fixture.store.Conversation(fixture.session, limits) |> ok

                                                    return
                                                        Expect.isFalse
                                                            (transcript
                                                             |> List.exists (function
                                                                 | TranscriptItem.ToolCall tool ->
                                                                     tool.name = "review_files"
                                                                 | TranscriptItem.ToolResult(id, _) ->
                                                                     id = "inspect-script"
                                                                 | _ -> false))
                                                            "private inspections stay out of task history"
                                                })

                                })

                    }
                testCaseTask "reviewer cannot inspect outside the workspace or escape through workspace links"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let outside =
                                        Path.Combine(
                                            Path.GetTempPath(),
                                            "galatea-review-secret-" + Guid.NewGuid().ToString("N")
                                        )

                                    File.WriteAllText(outside, "not-reviewer-authority")
                                    File.CreateSymbolicLink(Path.Combine(fixture.root, "escape"), outside) |> ignore

                                    File.CreateSymbolicLink(Path.Combine(fixture.root, "runtime-link"), "/etc/hosts")
                                    |> ignore

                                    try
                                        let request =
                                            HostExecutionRequest.decode (exact (hostCommand fixture "true")) |> ok

                                        let action = HostExecutionAction.Run(request, fixture.root)

                                        for path in [ outside; "escape"; "runtime-link"; "state/store/store.db" ] do
                                            let! awaited78 =
                                                ReviewFiles.execute
                                                    limits
                                                    fixture.store
                                                    action.workspace
                                                    (exact (json {| operation = "read"; path = path |}))
                                                    CancellationToken.None
                                                |> wait

                                            awaited78 |> refused

                                        let! awaited79 =
                                            ReviewFiles.execute
                                                limits
                                                fixture.store
                                                action.workspace
                                                (exact (
                                                    json
                                                        {| operation = "write"
                                                           path = "reviewer-write" |}
                                                ))
                                                CancellationToken.None
                                            |> wait

                                        awaited79 |> refused

                                        return
                                            Expect.isFalse
                                                (File.Exists(Path.Combine(fixture.root, "reviewer-write")))
                                                "no mutation"
                                    finally
                                        File.Delete outside
                                })

                    }
                testCaseTask "explicit unrestricted scope is reviewed and can reach an unmounted file"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let outside =
                                        Path.Combine(
                                            Path.GetTempPath(),
                                            "galatea-unrestricted-" + Guid.NewGuid().ToString("N")
                                        )

                                    File.WriteAllText(outside, "explicit-account-scope")

                                    try
                                        return!
                                            withModelReview
                                                fixture
                                                (fun _ request _ ->
                                                    let evidence =
                                                        request.conversation
                                                        |> List.pick (function
                                                            | TranscriptItem.Input(_, text) ->
                                                                Some(Content.preview text)
                                                            | _ -> None)

                                                    Expect.stringContains
                                                        evidence
                                                        "\"unrestricted\":true"
                                                        "scope is part of review evidence"

                                                    allowed ())
                                                (fun fixture ->
                                                    task {
                                                        let! _, result =
                                                            invoke
                                                                fixture
                                                                fixture.mount
                                                                fixture.session
                                                                (json
                                                                    {| operation = "run"
                                                                       target = "host"
                                                                       cwd = fixture.root
                                                                       command = sprintf "cat '%s' > marker" outside
                                                                       reason = "Explicit fixture account access"
                                                                       wait_ms = 0
                                                                       permissions = {| unrestricted = true |} |})

                                                        let! awaited82 = completed fixture result
                                                        awaited82 |> ignore

                                                        Expect.equal
                                                            (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                                            "explicit-account-scope"
                                                            "account path explicit"

                                                        return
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

                    }
                testCaseTask "manual stdin approval shows its launch and cannot be reused"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let launch =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "cat > marker")

                                    let launching = start fixture launch CancellationToken.None
                                    answer fixture launch.id HostExecutionRequest.approvalAnswer
                                    let! awaited14 = wait launching
                                    let session = (awaited14 |> returned).GetProperty("session").GetString()

                                    let input =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (json
                                                {| operation = "interact"
                                                   session = session
                                                   input = "one delivery"
                                                   eof = true
                                                   reason = "Finish user data"
                                                   wait_ms = 1000 |})

                                    let writing = start fixture input CancellationToken.None

                                    let question =
                                        (fixture.store.SessionStatus fixture.session |> ok |> Option.get).question
                                        |> Option.get

                                    Expect.stringContains question.text "cat > marker" "launch shown"
                                    Expect.stringContains question.text "one delivery" "input shown"

                                    Expect.stringContains
                                        question.text
                                        "Unrestricted backend account access"
                                        "scope shown"

                                    Expect.equal
                                        (let marker = Path.Combine(fixture.root, "marker")
                                         if File.Exists marker then File.ReadAllText marker else "")
                                        ""
                                        "awaiting approval has no input effect"

                                    answer fixture input.id HostExecutionRequest.approvalAnswer
                                    let! awaited15 = wait writing
                                    let! awaited7 = awaited15 |> completed fixture
                                    awaited7 |> ignore

                                    Expect.equal
                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                        "one delivery"
                                        "one delivery"

                                    return
                                        Expect.isError
                                            (fixture.store.ClaimToolExecution(fixture.session, input.id, "replacement"))
                                            "cannot reuse approval"
                                })

                    }
                testCaseTask "ordinary inspections exceed old round and tool limits without consuming retries"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    File.WriteAllText(Path.Combine(fixture.root, "evidence"), "bounded evidence")
                                    let mutable turns = 0

                                    return!
                                        withModelReviewLimits
                                            { ApprovalLimits.defaults with
                                                maxAttempts = 1 }
                                            fixture
                                            (fun _ _ _ ->
                                                turns <- turns + 1

                                                if turns <= 9 then
                                                    Task.FromResult(inspectionResponse (string turns))
                                                else
                                                    allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! _, result = request fixture "touch marker"
                                                    let! awaited87 = completed fixture result
                                                    awaited87 |> ignore

                                                    Expect.equal
                                                        turns
                                                        10
                                                        "nine inspections and one verdict are one attempt"

                                                    return
                                                        Expect.isTrue
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "completed review executes"
                                                })

                                })

                    }
                testCaseTask "token budget refuses unaffordable requests before provider dispatch"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable turns = 0

                                    return!
                                        withModelReviewLimits
                                            { ApprovalLimits.defaults with
                                                maxTokens = 1L }
                                            fixture
                                            (fun _ _ _ ->
                                                turns <- turns + 1
                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let! call, result = request fixture "touch marker"
                                                    refused result
                                                    Expect.equal turns 0 "no billable provider request"

                                                    Expect.stringContains
                                                        (approval fixture call).rationale
                                                        "token reservation"
                                                        "explicit incomplete cause"

                                                    return
                                                        Expect.isFalse
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "no execution"
                                                })

                                })

                    }
                testCaseTask "refreshes share token reservations even without reported usage"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable turns = 0
                                    let mutable reserved = 0L
                                    let budget = 24_000L

                                    return!
                                        withModelReviewLimits
                                            { ApprovalLimits.defaults with
                                                maxTokens = budget
                                                maxAttempts = 100 }
                                            fixture
                                            (fun _ request _ ->
                                                turns <- turns + 1

                                                reserved <-
                                                    reserved
                                                    + Context.estimate request
                                                    + ExecutionLimits.defaults.maxOutputTokens

                                                createSession fixture.store fixture.root "main" |> ignore
                                                Task.FromResult(inspectionResponse (string turns)))
                                            (fun fixture ->
                                                task {
                                                    let! call, result = request fixture "touch marker"
                                                    refused result
                                                    Expect.isGreaterThan turns 0 "review started"

                                                    Expect.isLessThan
                                                        turns
                                                        4
                                                        "missing usage does not allow unlimited refreshes"

                                                    Expect.isLessThanOrEqual
                                                        reserved
                                                        budget
                                                        "admission reserves every request"

                                                    return
                                                        Expect.stringContains
                                                            (approval fixture call).rationale
                                                            "token reservation"
                                                            "shared budget exhausted"
                                                })

                                })

                    }
                testCaseTask "refreshes share one deadline and late allow responses cannot execute"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let deadlines = ResizeArray<Instant>()
                                    let mutable current = now ()

                                    return!
                                        withModelReviewClock
                                            (fun () -> current)
                                            ApprovalLimits.defaults
                                            fixture
                                            (fun context _ _ ->
                                                deadlines.Add context.deadline

                                                if deadlines.Count = 1 then
                                                    createSession fixture.store fixture.root "main" |> ignore
                                                    let (Instant timestamp) = current
                                                    current <- Instant(timestamp + 1000L)
                                                else
                                                    current <- context.deadline

                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let call =
                                                        prepare
                                                            fixture
                                                            fixture.mount
                                                            fixture.session
                                                            (hostCommand fixture "touch marker")

                                                    let! awaited96 =
                                                        executeBefore
                                                            (Instant(
                                                                DateTimeOffset.UtcNow
                                                                    .AddMinutes(5.)
                                                                    .ToUnixTimeMilliseconds()
                                                            ))
                                                            fixture
                                                            fixture.mount
                                                            call
                                                            CancellationToken.None
                                                        |> wait

                                                    awaited96 |> refused
                                                    Expect.equal deadlines.Count 2 "review retried once"
                                                    Expect.equal deadlines[0] deadlines[1] "deadline never resets"

                                                    Expect.equal
                                                        (approval fixture call.id).status
                                                        ApprovalStatus.Failed
                                                        "timeout is not a denial"

                                                    Expect.stringContains
                                                        (approval fixture call.id).rationale
                                                        "time budget"
                                                        "timeout diagnostic"

                                                    Expect.isFalse
                                                        (File.Exists(Path.Combine(fixture.root, "marker")))
                                                        "late approval ignored"

                                                    let running =
                                                        withDatabase fixture (fun command ->
                                                            command.CommandText <-
                                                                "SELECT COUNT(*) FROM calls WHERE state = 'running';"

                                                            command.ExecuteScalar() |> unbox<int64>)

                                                    return Expect.equal running 0L "no abandoned reviewer invocation"
                                                })

                                })

                    }
                testCaseTask "deadline expiry during approval publication revokes unconsumed authorization"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable current = now ()
                                    let mutable deadline = None

                                    return!
                                        withModelReviewClock
                                            (fun () -> current)
                                            ApprovalLimits.defaults
                                            fixture
                                            (fun context _ _ ->
                                                deadline <- Some context.deadline
                                                allowed ())
                                            (fun fixture ->
                                                task {
                                                    let call =
                                                        prepare
                                                            fixture
                                                            fixture.mount
                                                            fixture.session
                                                            (hostCommand fixture "touch marker")

                                                    let mutable expired = false

                                                    use _subscription =
                                                        fixture.store.Changed.Subscribe(fun () ->
                                                            match fixture.store.ToolApproval(call.id) |> ok with
                                                            | Some approval when
                                                                approval.status = ApprovalStatus.Approved
                                                                && not expired
                                                                ->
                                                                expired <- true
                                                                current <- deadline |> Option.get
                                                            | _ -> ())

                                                    let! awaited99 = start fixture call CancellationToken.None |> wait
                                                    awaited99 |> refused
                                                    Expect.isTrue expired "deadline reached after recording approval"

                                                    Expect.equal
                                                        (approval fixture call.id).status
                                                        ApprovalStatus.Failed
                                                        "unconsumed approval revoked"

                                                    Expect.stringContains
                                                        (approval fixture call.id).rationale
                                                        "time budget"
                                                        "explicit incomplete reason"

                                                    return
                                                        Expect.isFalse
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "no process after timeout"
                                                })

                                })

                    }
                testCaseTask "caller cancellation remains cancellation rather than review timeout"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let entered =
                                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ cancellation ->
                                                task {
                                                    entered.SetResult()
                                                    do! Task.Delay(Timeout.Infinite, cancellation)
                                                    return! allowed ()
                                                })
                                            (fun fixture ->
                                                task {
                                                    let call =
                                                        prepare
                                                            fixture
                                                            fixture.mount
                                                            fixture.session
                                                            (hostCommand fixture "touch marker")

                                                    use cancellation = new CancellationTokenSource()
                                                    let work = start fixture call cancellation.Token
                                                    do! wait entered.Task
                                                    cancellation.Cancel()

                                                    do!
                                                        (Galatea.TestSupport.throwsTask<OperationCanceledException>
                                                            (fun () ->
                                                                task {
                                                                    let! _ = wait work
                                                                    return ()
                                                                })
                                                            "caller cancellation propagated")

                                                    Expect.equal
                                                        (approval fixture call.id).status
                                                        ApprovalStatus.Cancelled
                                                        "not a budget failure"

                                                    return
                                                        Expect.isFalse
                                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                                            "no execution"
                                                })

                                })

                    }
                testCaseTask "token reservations bound repeated inspections and unknown tools fail closed"
                <| fun () ->
                    task {
                        for toolName in [ "review_files"; "shell" ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        File.WriteAllText(Path.Combine(fixture.root, "evidence"), "bounded evidence")
                                        let mutable turns = 0

                                        return!
                                            withModelReviewLimits
                                                { ApprovalLimits.defaults with
                                                    maxTokens = 24_000L
                                                    maxAttempts = 1 }
                                                fixture
                                                (fun _ _ _ ->
                                                    turns <- turns + 1

                                                    Task.FromResult(
                                                        CallOutcome.Returned
                                                            { items =
                                                                [ ModelItem.ToolCall
                                                                      { name = toolName
                                                                        providerCallId = "inspection-" + string turns
                                                                        arguments =
                                                                          exact
                                                                              """{"operation":"read","path":"evidence"}""" } ]
                                                              envelope = None
                                                              visibleReasoning = None
                                                              stopReason = StopReason.ToolUse
                                                              usage =
                                                                { ModelUsage.unknown with
                                                                    inputTokens = Some 7L
                                                                    outputTokens = Some 3L } }
                                                    ))
                                                (fun fixture ->
                                                    task {
                                                        let! call, result = request fixture "touch escaped"
                                                        refused result

                                                        if toolName = "review_files" then
                                                            Expect.isGreaterThan turns 0 "some checks fit"

                                                            Expect.isLessThan
                                                                turns
                                                                4
                                                                "reserved input and output exhaust budget despite low reported usage"

                                                            Expect.stringContains
                                                                (approval fixture call).rationale
                                                                "token reservation"
                                                                "budget diagnostic"
                                                        else
                                                            Expect.equal turns 1 "unknown tool rejected immediately"

                                                        Expect.equal
                                                            (approval fixture call).status
                                                            ApprovalStatus.Failed
                                                            "no final verdict"

                                                        let reviews =
                                                            fixture.store.Observations()
                                                            |> ok
                                                            |> List.filter (fun item ->
                                                                (fixture.store.Call item.id |> ok).parent = Some call)

                                                        Expect.equal
                                                            (reviews
                                                             |> List.sumBy (fun item ->
                                                                 defaultArg item.usage.inputTokens 0L
                                                                 + defaultArg item.usage.outputTokens 0L))
                                                            (int64 turns * 10L)
                                                            "all reported usage survives rejection"

                                                        return
                                                            Expect.isFalse
                                                                (File.Exists(Path.Combine(fixture.root, "escaped")))
                                                                "no execution"
                                                    })

                                    })

                    }
                testCaseTask "review file chunks preserve UTF-8 and literal path names"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Reviewer file inspection requires Linux"

                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let filename = "中文'$(touch escaped)"
                                    let text = String.replicate 1400 "中"
                                    File.WriteAllText(Path.Combine(fixture.root, filename), text)

                                    let action =
                                        HostExecutionAction.Run(
                                            HostExecutionRequest.decode (exact (hostCommand fixture "true")) |> ok,
                                            fixture.root
                                        )

                                    let read offset =
                                        task {
                                            let! awaited107 =
                                                ReviewFiles.execute
                                                    limits
                                                    fixture.store
                                                    action.workspace
                                                    (exact (
                                                        json
                                                            {| operation = "read"
                                                               path = filename
                                                               offset = offset |}
                                                    ))
                                                    CancellationToken.None
                                                |> wait

                                            return awaited107 |> returned
                                        }

                                    let! first = read 0
                                    Expect.isTrue (first.GetProperty("truncated").GetBoolean()) "bounded first chunk"
                                    let! second = read (first.GetProperty("next_offset").GetInt32())

                                    Expect.equal
                                        (nonNull (first.GetProperty("text").GetString())
                                         + nonNull (second.GetProperty("text").GetString()))
                                        text
                                        "exact text across chunks"

                                    let! awaited110 =
                                        ReviewFiles.execute
                                            limits
                                            fixture.store
                                            action.workspace
                                            (exact """{"operation":"list","path":"."}""")
                                            CancellationToken.None
                                        |> wait

                                    let listed = awaited110 |> returned

                                    Expect.isTrue
                                        (listed.GetProperty("entries").EnumerateArray()
                                         |> Seq.exists (fun value -> value.GetString() = filename))
                                        "literal directory name"

                                    Expect.isFalse
                                        (File.Exists(Path.Combine(fixture.root, "escaped")))
                                        "path never becomes code"

                                    if not Environment.IsPrivilegedProcess then
                                        let denied = Path.Combine(fixture.root, "unreadable")
                                        Directory.CreateDirectory denied |> ignore
                                        let mode = File.GetUnixFileMode denied

                                        try
                                            File.SetUnixFileMode(denied, enum<UnixFileMode> 0)

                                            let! awaited111 =
                                                ReviewFiles.execute
                                                    limits
                                                    fixture.store
                                                    action.workspace
                                                    (exact """{"operation":"list","path":"unreadable"}""")
                                                    CancellationToken.None
                                                |> wait

                                            return awaited111 |> refused
                                        finally
                                            File.SetUnixFileMode(denied, mode)
                                })

                    }
                testCaseTask "non-shell calls use isolated review and exact retained arguments"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable reviews = 0

                                    return!
                                        withAuthorizedService
                                            fixture
                                            ToolAccess.ReviewCall
                                            (Some(fun _ request _ ->
                                                reviews <- reviews + 1
                                                let evidence = reviewEvidence request

                                                Expect.stringContains evidence "service_write" "tool is identified"

                                                Expect.stringContains
                                                    evidence
                                                    "Write fixture data"
                                                    "tool meaning is included as evidence"

                                                Expect.stringContains
                                                    evidence
                                                    "no per-file isolation"
                                                    "actual backend scope is explicit"

                                                allowed ()))
                                            (fun fixture executions _ ->
                                                task {
                                                    return!
                                                        task {
                                                            for value in [ "first"; "second" ] do
                                                                let! id, result =
                                                                    invoke
                                                                        fixture
                                                                        fixture.mount
                                                                        fixture.session
                                                                        (json {| value = value |})


                                                                Expect.equal
                                                                    ((returned result)
                                                                        .GetProperty("value")
                                                                        .GetString())
                                                                    value
                                                                    "original output"

                                                                Expect.equal
                                                                    (approval fixture id).status
                                                                    ApprovalStatus.Approved
                                                                    "generic approval persisted"

                                                            Expect.equal (executions ()) 2 "both calls executed"

                                                            return
                                                                Expect.equal
                                                                    reviews
                                                                    2
                                                                    "call approvals are not reusable"
                                                        }
                                                })

                                })

                    }
                testCaseTask "manual task authority is reusable but not across boundary changes or Stop"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    return!
                                        withAuthorizedService
                                            fixture
                                            ToolAccess.ReviewTask
                                            None
                                            (fun fixture executions changedMount ->
                                                task {
                                                    return!
                                                        task {
                                                            let arguments = json {| value = "first" |}

                                                            let call =
                                                                prepare
                                                                    fixture
                                                                    fixture.mount
                                                                    fixture.session
                                                                    arguments

                                                            let pending = start fixture call CancellationToken.None

                                                            let question =
                                                                (fixture.store.SessionStatus fixture.session
                                                                 |> ok
                                                                 |> Option.get)
                                                                    .question
                                                                |> Option.get

                                                            Expect.contains
                                                                question.options
                                                                "Approve for task"
                                                                "explicit continuing authority"

                                                            Expect.stringContains
                                                                question.text
                                                                "All calls"
                                                                "full scope displayed"

                                                            Expect.equal (executions ()) 0 "approval precedes effects"
                                                            answer fixture call.id "Approve for task"
                                                            let! awaited18 = wait pending
                                                            awaited18 |> returned |> ignore
                                                            compact fixture
                                                            fixture.store.CleanHistory(0L, 1024) |> ok |> ignore

                                                            let! second, result =
                                                                invoke
                                                                    fixture
                                                                    fixture.mount
                                                                    fixture.session
                                                                    (json {| value = "second" |})

                                                            returned result |> ignore

                                                            Expect.stringContains
                                                                (approval fixture second).rationale
                                                                "existing task authorization"
                                                                "grant survived compaction"

                                                            Expect.equal
                                                                (executions ())
                                                                2
                                                                "grant reused without another question"

                                                            let changed =
                                                                { fixture with
                                                                    mount =
                                                                        changedMount ("configured-service-v2", false) }

                                                            let third =
                                                                prepare
                                                                    changed
                                                                    changed.mount
                                                                    changed.session
                                                                    arguments

                                                            let waiting = start changed third CancellationToken.None

                                                            Expect.equal
                                                                (executions ())
                                                                2
                                                                "changed service cannot use old grant"

                                                            answer changed third.id "Deny"
                                                            let! awaited19 = wait waiting
                                                            awaited19 |> refused

                                                            let restarted =
                                                                { fixture with
                                                                    mount =
                                                                        changedMount ("configured-service-v1", true) }

                                                            let restartedCall =
                                                                prepare
                                                                    restarted
                                                                    restarted.mount
                                                                    restarted.session
                                                                    arguments

                                                            let waiting =
                                                                start restarted restartedCall CancellationToken.None

                                                            Expect.equal
                                                                (executions ())
                                                                2
                                                                "backend restart cannot inherit grants"

                                                            answer restarted restartedCall.id "Deny"
                                                            let! awaited20 = wait waiting
                                                            awaited20 |> refused
                                                            control fixture SessionControl.Cancel

                                                            let next =
                                                                prepare
                                                                    fixture
                                                                    fixture.mount
                                                                    fixture.session
                                                                    arguments

                                                            let waiting = start fixture next CancellationToken.None

                                                            Expect.equal
                                                                (executions ())
                                                                2
                                                                "Stop revokes task authorization"

                                                            answer fixture next.id "Deny"
                                                            let! awaited21 = wait waiting
                                                            awaited21 |> refused
                                                            control fixture SessionControl.Close
                                                            fixture.store.CleanHistory(0L, 1024) |> ok |> ignore

                                                            return
                                                                Expect.isError
                                                                    (fixture.store.AuthorizationAction call.id)
                                                                    "closed authority reclaimed"
                                                        }
                                                })

                                })

                    }
                testCaseTask "children reuse root task authority but cannot establish or widen it"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    return!
                                        withAuthorizedService
                                            fixture
                                            ToolAccess.ReviewTask
                                            (Some(fun _ _ _ -> allowed ()))
                                            (fun fixture executions changedMount ->
                                                task {
                                                    return!
                                                        task {
                                                            let adapter =
                                                                { fixture.mount.adapter with
                                                                    declaration =
                                                                        ToolContracts.declaration
                                                                            "delegate"
                                                                            "Delegate fixture task."
                                                                            """{"type":"object"}""" }

                                                            let delegation = { fixture.mount with adapter = adapter }

                                                            let source =
                                                                prepare fixture delegation fixture.session "{}"

                                                            let _, observation =
                                                                fixture.store.StartTool(source.id, now ()) |> ok

                                                            let child =
                                                                fixture.store.StartChild(
                                                                    limits,
                                                                    source.id,
                                                                    { definition =
                                                                        (exact
                                                                            "Use the service within inherited authority.")
                                                                      inputs = body "Complete the delegated task."
                                                                      binding = source.binding
                                                                      goal = false }
                                                                )
                                                                |> ok

                                                            fixture.store.CompleteTool(
                                                                limits,
                                                                observation.id,
                                                                CallOutcome.Returned None,
                                                                now ()
                                                            )
                                                            |> ok
                                                            |> ignore

                                                            let arguments = json {| value = "child" |}

                                                            let! awaited117 =
                                                                invoke fixture fixture.mount child arguments

                                                            awaited117 |> snd |> refused

                                                            Expect.equal
                                                                (executions ())
                                                                0
                                                                "child cannot issue task authority"

                                                            let! awaited118 =
                                                                invoke fixture fixture.mount fixture.session arguments

                                                            awaited118 |> snd |> returned |> ignore

                                                            let! awaited119 =
                                                                invoke fixture fixture.mount child arguments

                                                            awaited119 |> snd |> returned |> ignore
                                                            Expect.equal (executions ()) 2 "child inherits root grant"

                                                            let changed =
                                                                changedMount ("configured-service-v2", false)

                                                            let! awaited120 = invoke fixture changed child arguments
                                                            awaited120 |> snd |> refused

                                                            return
                                                                Expect.equal
                                                                    (executions ())
                                                                    2
                                                                    "child cannot widen the inherited boundary"
                                                        }
                                                })

                                })

                    }
                testCaseTask "backend policy grants or denies before effects without reviewer calls"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    for access in [ ToolAccess.Allow; ToolAccess.Deny ] do
                                        do!
                                            withAuthorizedService
                                                fixture
                                                access
                                                (Some(fun _ _ _ ->
                                                    failtest
                                                        "preauthorized or denied tools must not invoke the reviewer"))
                                                (fun fixture executions _ ->
                                                    task {
                                                        return!
                                                            task {
                                                                let request =
                                                                    { name = "service_write"
                                                                      arguments = exact (json {| value = "test" |}) }

                                                                let context =
                                                                    { session = fixture.session
                                                                      binding =
                                                                        (fixture.store.Session fixture.session
                                                                         |> ok
                                                                         |> Option.get)
                                                                            .binding
                                                                      callId =
                                                                        CallId.derive [ "policy-fixture" ] |> ok
                                                                      deadline = now ()
                                                                      stream = ignore
                                                                      observeUsage = ignore }

                                                                let! result =
                                                                    executePrepared
                                                                        fixture.mount.adapter
                                                                        context
                                                                        request
                                                                        CancellationToken.None


                                                                if access = ToolAccess.Allow then
                                                                    returned result |> ignore

                                                                    return
                                                                        Expect.equal
                                                                            (executions ())
                                                                            1
                                                                            "preauthorized effect executed"
                                                                else
                                                                    refused result

                                                                    return
                                                                        Expect.equal
                                                                            (executions ())
                                                                            0
                                                                            "denied effect not dispatched"
                                                            }
                                                    })


                                    return ()
                                })

                    }
                testCaseTask "denied or cancelled non-shell approval has no effects"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    return!
                                        withAuthorizedService
                                            fixture
                                            ToolAccess.ReviewCall
                                            None
                                            (fun fixture executions _ ->
                                                task {
                                                    return!
                                                        task {
                                                            let call =
                                                                prepare
                                                                    fixture
                                                                    fixture.mount
                                                                    fixture.session
                                                                    (json {| value = "denied" |})

                                                            let pending = start fixture call CancellationToken.None
                                                            answer fixture call.id "Approve for task"
                                                            let! awaited22 = wait pending
                                                            awaited22 |> refused

                                                            Expect.equal
                                                                (executions ())
                                                                0
                                                                "wrong approval scope is not accepted"

                                                            let call =
                                                                prepare
                                                                    fixture
                                                                    fixture.mount
                                                                    fixture.session
                                                                    (json {| value = "cancelled" |})

                                                            use cancellation = new CancellationTokenSource()
                                                            let pending = start fixture call cancellation.Token
                                                            cancellation.Cancel()

                                                            try
                                                                let! awaited23 = wait pending
                                                                awaited23 |> ignore
                                                            with :? OperationCanceledException ->
                                                                ()

                                                            Expect.equal
                                                                (executions ())
                                                                0
                                                                "cancelled approval never dispatched"

                                                            return
                                                                Expect.equal
                                                                    (approval fixture call.id).status
                                                                    ApprovalStatus.Cancelled
                                                                    "recorded cancellation"
                                                        }
                                                })

                                })

                    }
                testCaseTask "host process rejects stdin without a reason but permits polling and termination"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    return!
                                        withModelReview fixture (fun _ _ _ -> allowed ()) (fun fixture ->
                                            task {
                                                let! _, result = request fixture "sleep 30"
                                                let session = (returned result).GetProperty("session").GetString()

                                                let! awaited127 =
                                                    invoke
                                                        fixture
                                                        fixture.mount
                                                        fixture.session
                                                        (json
                                                            {| operation = "interact"
                                                               session = session
                                                               input = "touch marker" |})

                                                awaited127 |> snd |> refused

                                                let! awaited128 =
                                                    invoke
                                                        fixture
                                                        fixture.mount
                                                        fixture.session
                                                        (json
                                                            {| operation = "interact"
                                                               session = session |})

                                                awaited128 |> snd |> returned |> ignore

                                                let! awaited129 =
                                                    invoke
                                                        fixture
                                                        fixture.mount
                                                        fixture.session
                                                        (json
                                                            {| operation = "terminate"
                                                               session = session
                                                               wait_ms = 1000 |})

                                                return awaited129 |> snd |> returned |> ignore
                                            })

                                })

                    } ]
          testList
              "e2e"
              [ testCaseTask "ordinary and review providers share capacity until their actual tasks finish"
                <| fun () ->
                    task {
                        for reviewFirst in [ false; true ] do
                            do!
                                withFixture true (fun fixture ->
                                    task {
                                        let physical =
                                            TaskCompletionSource<CallOutcome<TurnResponse>>(
                                                TaskCreationOptions.RunContinuationsAsynchronously
                                            )

                                        let mutable reviews = 0
                                        let mutable ordinary = 0

                                        return!
                                            withModelReview
                                                fixture
                                                (fun _ _ _ ->
                                                    Interlocked.Increment(&reviews) |> ignore
                                                    if reviewFirst then physical.Task else allowed ())
                                                (fun fixture ->
                                                    task {
                                                        let call =
                                                            prepare
                                                                fixture
                                                                fixture.mount
                                                                fixture.session
                                                                (hostCommand fixture "true")

                                                        let other =
                                                            createSession
                                                                fixture.store
                                                                fixture.root
                                                                "ordinary-provider"

                                                        let execution =
                                                            Execution(
                                                                fixture.store,
                                                                { context = ContextPolicy.defaults
                                                                  contentLimits = limits
                                                                  model =
                                                                    fun _ ->
                                                                        { imageDetailPolicy =
                                                                            ImageDetailPolicy.PerImage
                                                                          turn =
                                                                            fun _ _ _ ->
                                                                                Interlocked.Increment(&ordinary)
                                                                                |> ignore

                                                                                if reviewFirst then
                                                                                    Task.FromResult(
                                                                                        reviewResponse "Done."
                                                                                    )
                                                                                else
                                                                                    physical.Task }
                                                                  tools = [ fixture.mount.adapter ]
                                                                  prefix = fun _ -> body "test"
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
                                                                    new CancellationTokenSource(
                                                                        TimeSpan.FromSeconds 5.
                                                                    )

                                                                while not (predicate ()) do
                                                                    let! awaited132 =
                                                                        execution.Step(session, deadline.Token)
                                                                        |> wait

                                                                    awaited132 |> ignore
                                                                    do! Task.Delay(5, deadline.Token)

                                                                return ()
                                                            }

                                                        let first, second =
                                                            if reviewFirst then
                                                                fixture.session, other
                                                            else
                                                                other, fixture.session

                                                        do!
                                                            (Galatea.TestSupport.withAsyncCleanup
                                                                (fun () ->
                                                                    task {
                                                                        do!
                                                                            pump first (fun () ->
                                                                                if reviewFirst then
                                                                                    fixture.store.CallState call.id
                                                                                    |> ok = CallState.Blocked
                                                                                else
                                                                                    fixture.store.Calls()
                                                                                    |> ok
                                                                                    |> List.exists
                                                                                        (fun (call, state) ->
                                                                                            call.session = other
                                                                                            && call.target = CallTarget.Model
                                                                                            && state = CallState.Settled))


                                                                        Expect.isFalse
                                                                            physical.Task.IsCompleted
                                                                            "timeout did not terminate the actual provider task"

                                                                        if not reviewFirst then
                                                                            do!
                                                                                pump second (fun () ->
                                                                                    fixture.store.ToolApproval
                                                                                        call.id
                                                                                    |> ok
                                                                                    |> Option.isSome)


                                                                        for _ in 1..3 do
                                                                            let! awaited133 =
                                                                                execution.Step(
                                                                                    second,
                                                                                    CancellationToken.None
                                                                                )
                                                                                |> wait

                                                                            awaited133 |> ignore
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

                                                                        return!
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

                                                                        return! execution.Drain() |> wait
                                                                    }))
                                                    })

                                    })

                    }
                testCaseTask "Runtime reviews and executes without a user question or reviewer transcript pollution"
                <| fun () ->
                    task {
                        do!
                            withFixture true (fun fixture ->
                                task {
                                    let mutable reviews = 0

                                    return!
                                        withModelReview
                                            fixture
                                            (fun _ _ _ ->
                                                reviews <- reviews + 1

                                                Task.FromResult(
                                                    reviewResponse
                                                        """{"outcome":"allow","rationale":"Authorized fixture action."}"""
                                                ))
                                            (fun fixture ->
                                                task {
                                                    let mutable turns = 0

                                                    let model _ =
                                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                                                          turn =
                                                            fun _ request _ ->
                                                                turns <- turns + 1

                                                                let shellCall arguments =
                                                                    [ ModelItem.ToolCall
                                                                          { name = "shell"
                                                                            providerCallId = "request-" + string turns
                                                                            arguments = exact arguments } ]

                                                                let items =
                                                                    if turns = 1 then
                                                                        shellCall (
                                                                            hostCommandWithWait
                                                                                0
                                                                                fixture
                                                                                "printf x > marker"
                                                                        )
                                                                    else
                                                                        let snapshot =
                                                                            request.conversation
                                                                            |> List.rev
                                                                            |> List.pick (function
                                                                                | TranscriptItem.ToolResult(_, content) ->
                                                                                    Some(
                                                                                        returned (
                                                                                            CallOutcome.Returned(
                                                                                                Some content
                                                                                            )
                                                                                        )
                                                                                    )
                                                                                | _ -> None)

                                                                        if
                                                                            snapshot
                                                                                .GetProperty("command_state")
                                                                                .GetString() = "running"
                                                                        then
                                                                            shellCall (
                                                                                json
                                                                                    {| operation = "interact"
                                                                                       session =
                                                                                        snapshot
                                                                                            .GetProperty("session")
                                                                                            .GetString()
                                                                                       wait_ms = 100 |}
                                                                            )
                                                                        else
                                                                            Expect.equal
                                                                                (snapshot
                                                                                    .GetProperty("exit_code")
                                                                                    .GetInt32())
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
                                                                            | [ ModelItem.Text _ ] ->
                                                                                StopReason.Natural
                                                                            | _ -> StopReason.ToolUse
                                                                          usage = ModelUsage.unknown }
                                                                ) }

                                                    let execution =
                                                        Execution(
                                                            fixture.store,
                                                            { context = ContextPolicy.defaults
                                                              contentLimits = limits
                                                              model = model
                                                              tools = [ fixture.mount.adapter ]
                                                              prefix = fun _ -> body "Complete the task."
                                                              notify = ignore
                                                              clock = now
                                                              operationTimeout = TimeSpan.FromSeconds 10.
                                                              inlineResultBytes = 8192L
                                                              limits = ExecutionLimits.defaults }
                                                        )

                                                    use timeout =
                                                        new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                                                    do! execution.RunUntilIdle(fixture.session, timeout.Token)


                                                    Expect.isGreaterThanOrEqual
                                                        turns
                                                        2
                                                        "execute, observe completion, finish"

                                                    Expect.equal reviews 1 "one independent review"

                                                    Expect.equal
                                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                                        "x"
                                                        "host command ran"

                                                    Expect.isEmpty
                                                        (fixture.store.PendingQuestions fixture.session |> ok)
                                                        "no user prompt"

                                                    let transcript, _ =
                                                        fixture.store.Conversation(fixture.session, limits) |> ok

                                                    let assistantText =
                                                        transcript
                                                        |> List.choose (function
                                                            | TranscriptItem.AssistantText content ->
                                                                Some(Content.preview content)
                                                            | _ -> None)

                                                    return
                                                        Expect.equal
                                                            assistantText
                                                            [ "Done." ]
                                                            "review output stays outside the task transcript"
                                                })

                                })

                    } ] ]
