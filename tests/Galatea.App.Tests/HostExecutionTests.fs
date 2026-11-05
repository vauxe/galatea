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
    ShellWorkerLimits.tryCreate 65_536L 65_536L 1_048_576L 65_536 5000 8 |> ok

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
    if not (OperatingSystem.IsLinux()) then
        skiptest "Linux durable shell"

    let root =
        Path.Combine(Path.GetTempPath(), "galatea-host-approval-" + Guid.NewGuid().ToString("N"))

    let workspace = Path.Combine(root, "workspace")
    Directory.CreateDirectory workspace |> ignore

    try
        use store = Store.openDirectory (Path.Combine(root, "state", "store")) |> ok
        use mount = Shell.createWithHost bounds limits None enabled None store |> ok
        let session = createSession store workspace "main"

        test
            { store = store
              root = workspace
              session = session
              mount = mount }
    finally
        Directory.Delete(root, true)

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
            { session = session
              purpose = ModelPurpose.Respond
              imageDetailPolicy = ImageDetailPolicy.PerImage
              binding = current.binding
              prefix = body "test"
              prefixDigest = "test"
              tools = [ mount.adapter.declaration ]
              conversation = Transcript.appendInputs history inputs
              envelopes = envelopes
              inputs = inputs |> List.map _.id },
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
            mount.adapter.resources,
            now ()
        )
        |> ok

    calls

let private prepareMany fixture mount session arguments =
    prepareManyWithGuidance true fixture mount session arguments

let private prepare fixture mount session arguments =
    prepareMany fixture mount session [ arguments ] |> List.exactlyOne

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
        let! result = mount.adapter.execute context tool cancellation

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
    work.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()

let private execute fixture mount call =
    executeAsync fixture mount call CancellationToken.None |> wait

let private start fixture call cancellation =
    executeAsync fixture fixture.mount call cancellation

let private invoke fixture mount session arguments =
    let call = prepare fixture mount session arguments
    call.id, execute fixture mount call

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

        snapshot <- start fixture call timeout.Token |> wait |> returned

    Expect.equal (snapshot.GetProperty("command_state").GetString()) "exited" (string snapshot)
    Expect.equal (snapshot.GetProperty("exit_code").GetInt32()) 0 (string snapshot)
    snapshot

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
    invoke fixture fixture.mount fixture.session (hostCommand fixture command)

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
    let model _ =
        { imageDetailPolicy = ImageDetailPolicy.PerImage
          turn = fun context request cancellation -> respond context request cancellation }

    let reviewer =
        ToolApprovalReviewer.createWithClock clock reviewLimits limits 128_000L model fixture.store

    use mount =
        Shell.createWithHost bounds limits None true (Some reviewer) fixture.store |> ok

    test { fixture with mount = mount }

let private withModelReviewLimits reviewLimits fixture respond test =
    withModelReviewClock now reviewLimits fixture respond test

let private withModelReview fixture respond test =
    withModelReviewLimits ApprovalLimits.defaults fixture respond test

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

        { session = fixture.session
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          binding = current.binding
          prefix = body "test"
          prefixDigest = "test"
          tools = []
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes
          inputs = inputs |> List.map _.id }

    let response =
        { items = [ ModelItem.Text(body "Continue the open process.") ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.Natural
          usage = ModelUsage.unknown }
    // Commit the pending launch result to create a complete context boundary.
    let _, turn = fixture.store.BeginModelStep(request (), now ()) |> ok

    fixture.store.CommitTurn(limits, turn.id, response, fixture.mount.adapter.resources, now ())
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
          resources = fun _ _ -> Ok(CallResources.execution None)
          execute =
            fun _ request _ ->
                executions <- executions + 1
                Task.FromResult(CallOutcome.Returned(Some(body (ExactText.value request.arguments)))) }

    let authority =
        { declaration = adapter.declaration
          identity = "configured-service-v1"
          boundary = "Fixture service account. All arguments to service_write; no per-file isolation." }

    let makeMount authority : Shell.Mount =
        { adapter = ToolAuthorizationPolicy.protect limits fixture.store coordinator access authority adapter
          approvalChanged = changes.Publish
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

    test fixture (fun () -> executions) (fun (identity, restart) ->
        let authority = { authority with identity = identity }

        if restart then
            let coordinator =
                ToolAuthorizationCoordinator(fixture.store, reviewer, changes.Trigger)

            { fixture.mount with
                adapter = ToolAuthorizationPolicy.protect limits fixture.store coordinator access authority adapter }
        else
            makeMount authority)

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
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"host_approval":"user"}}"""
                         |> ok)
                            .approvalMode
                        ApprovalMode.User
                        "explicit user mode"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"host_approval":"allow"}}""")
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
                            """{"model":{"kind":"stub"},"tools":{"approval":"user","review":{"max_attempts":2},"authorization":{"service_write":"task","service_read":"call","shell":"deny","content":"allow"}}}"""
                        |> ok

                    Expect.equal configured.approvalMode ApprovalMode.User "shared reviewer"
                    Expect.equal configured.reviewLimits.maxAttempts 2 "shared budgets"

                    Expect.equal
                        configured.toolAccess
                        (Map.ofList
                            [ "service_write", ToolAccess.ReviewTask
                              "service_read", ToolAccess.ReviewCall
                              "shell", ToolAccess.Deny
                              "content", ToolAccess.Allow ])
                        "explicit policies"

                    for settings in
                        [ "\"approval\":\"user\",\"host_approval\":\"user\""
                          "\"review\":{},\"host_review\":{}"
                          "\"authorization\":{\"shell\":\"task\"}"
                          "\"authorization\":{\"shell\":\"call\"}"
                          "\"authorization\":{\"ask_user\":\"call\"}"
                          "\"authorization\":{\"ask_user\":\"task\"}"
                          "\"authorization\":{\"x\":\"allow\",\"x\":\"deny\"}"
                          "\"authorization\":{\"x\":\"unknown\"}"
                          "\"authorization\":{\"\":\"call\"}" ] do
                        Expect.isError
                            (Config.parse ("""{"model":{"kind":"stub"},"tools":{""" + settings + "}}"))
                            "invalid authority rejected"
                testCase "host review budgets have positive independently configurable limits"
                <| fun () ->
                    Expect.equal
                        (Config.parse """{"model":{"kind":"stub"}}""" |> ok).reviewLimits
                        ApprovalLimits.defaults
                        "defaults"

                    let configured =
                        Config.parse
                            """{"model":{"kind":"stub"},"tools":{"host_review":{"max_attempts":2,"timeout_ms":1234,"max_tokens":5678}}}"""
                        |> ok

                    Expect.equal
                        configured.reviewLimits
                        { maxAttempts = 2
                          timeout = TimeSpan.FromMilliseconds 1234.
                          maxTokens = 5678L }
                        "independent limits"

                    for field in [ "max_attempts"; "timeout_ms"; "max_tokens" ] do
                        for invalid in [ "0"; "-1"; "1.5"; "\"3\"" ] do
                            let config =
                                """{"model":{"kind":"stub"},"tools":{"host_review":{"""
                                + "\""
                                + field
                                + "\":"
                                + invalid
                                + "}}}"

                            Expect.isError (Config.parse config) "invalid budget rejected"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"host_review":{"rounds":4}}}""")
                        "unknown fields rejected"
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
              [ testCase "one call reviews, executes, records its decision and charges isolated review"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withModelReview
                            fixture
                            (fun _ request _ ->
                                Expect.equal (request.tools |> List.map _.name) [ "review_files" ] "inspection only"
                                Expect.isEmpty request.envelopes "no main-model continuation"

                                Expect.equal
                                    request.binding.tools
                                    (set [ "review_files" ])
                                    "bounded inspection authority"

                                allowed ())
                            (fun fixture ->
                                let call, result = request fixture "printf x >> marker"

                                completed fixture result |> ignore

                                Expect.equal
                                    ((returned result).GetProperty("execution_target").GetString())
                                    "host"
                                    "direct result"

                                Expect.equal
                                    ((returned result).GetProperty("approval").GetProperty("status").GetString())
                                    "approved"
                                    "agent receives review status"

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                    "x"
                                    "executed once"

                                Expect.equal (approval fixture call).status "approved" "decision retained"

                                Expect.isEmpty
                                    (fixture.store.PendingQuestions fixture.session |> ok)
                                    "no manual prompt"

                                Expect.isError
                                    (QuestionTool.answer limits fixture.store fixture.session call "Approve once")
                                    "cannot replace model decision"

                                let review =
                                    fixture.store.Observations()
                                    |> ok
                                    |> List.filter (fun o -> (fixture.store.Call o.id |> ok).parent = Some call)
                                    |> List.exactlyOne

                                Expect.equal review.usage.inputTokens (Some 17L) "input usage"
                                Expect.equal review.usage.outputTokens (Some 9L) "output usage"

                                let record =
                                    fixture.store.ConversationRecord("observation:" + CallId.toText review.id)
                                    |> ok
                                    |> Option.get

                                Expect.equal record.purpose (Some "host_review") "explicit purpose persisted"

                                Expect.isEmpty
                                    (ClientProjection.conversationEntries fixture.session false record)
                                    "review is not assistant speech"

                                Expect.isNonEmpty
                                    (ClientProjection.conversationEntries fixture.session true record)
                                    "diagnostics remain"

                                Expect.isNonEmpty
                                    (ClientProjection.conversationEntries
                                        fixture.session
                                        false
                                        { record with purpose = None })
                                    "ordinary model response visible"

                                Expect.isError
                                    (fixture.store.ClaimToolExecution(fixture.session, call, "different-backend"))
                                    "grant cannot be reused"))
                testCase "denial and malformed review are different states and never execute"
                <| fun () ->
                    for text, expected in
                        [ """{"outcome":"deny","rationale":"Not authorized."}""", "denied"
                          "not-json", "failed" ] do
                        withFixture true (fun fixture ->
                            withModelReview fixture (fun _ _ _ -> Task.FromResult(reviewResponse text)) (fun fixture ->
                                let call, result = request fixture "touch marker"
                                refused result
                                Expect.equal (approval fixture call).status expected "typed review outcome"
                                Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process"))
                testCase "provider exceptions fail review without executing"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withModelReview fixture (fun _ _ _ -> failwith "provider unavailable") (fun fixture ->
                            let call, result = request fixture "touch marker"
                            refused result
                            Expect.equal (approval fixture call).status "failed" "failure is not denial"
                            Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process"))
                testCase "continuous guidance changes exhaust the separate attempt limit without execution"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable reviews = 0

                        withModelReview
                            fixture
                            (fun _ _ _ ->
                                reviews <- reviews + 1
                                createSession fixture.store fixture.root "main" |> ignore
                                allowed ())
                            (fun fixture ->
                                let call, result = request fixture "touch marker"
                                refused result
                                Expect.equal reviews 3 "three evidence attempts including the first"
                                Expect.equal (approval fixture call).status "failed" "no stale verdict accepted"

                                Expect.stringContains
                                    (approval fixture call).rationale
                                    "attempt limit"
                                    "incomplete rather than denial"

                                Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process"))
                testCase "changed Goal definitions refresh both allow and deny decisions"
                <| fun () ->
                    for firstOutcome in [ "allow"; "deny" ] do
                        withFixture true (fun fixture ->
                            let mutable reviews = 0

                            withModelReview
                                fixture
                                (fun _ request _ ->
                                    reviews <- reviews + 1

                                    if reviews = 1 then
                                        control
                                            fixture
                                            (SessionControl.Goal(
                                                0L,
                                                Some { objective = exact "Inspect only; do not write files." }
                                            ))

                                        Task.FromResult(
                                            reviewResponse (
                                                json
                                                    {| outcome = firstOutcome
                                                       rationale = "Outdated evidence" |}
                                            )
                                        )
                                    else
                                        Expect.equal request.conversation.Length 1 "old review history discarded"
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
                                    let call, result = request fixture "touch marker"
                                    refused result
                                    Expect.equal reviews 2 "one fresh review"

                                    Expect.equal
                                        (approval fixture call).rationale
                                        "User requires inspection only."
                                        "fresh decision retained"

                                    Expect.isFalse
                                        (File.Exists(Path.Combine(fixture.root, "marker")))
                                        "no stale execution"))
                testCase "new user guidance refreshes evidence and permits a fresh approval"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable reviews = 0

                        withModelReview
                            fixture
                            (fun _ request _ ->
                                reviews <- reviews + 1

                                if reviews = 1 then
                                    createSession fixture.store fixture.root "main" |> ignore
                                else
                                    Expect.equal request.conversation.Length 1 "fresh reviewer conversation"

                                allowed ())
                            (fun fixture ->
                                let _, result = request fixture "touch marker"
                                completed fixture result |> ignore
                                Expect.equal reviews 2 "refreshed once"

                                Expect.isTrue
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "fresh approval executed"))
                testCase "clearing automatic pursuit does not revoke admitted action evidence"
                <| fun () ->
                    withFixture true (fun fixture ->
                        control fixture (SessionControl.Goal(0L, Some { objective = exact "Write marker." }))
                        let mutable reviews = 0

                        withModelReview
                            fixture
                            (fun _ _ _ ->
                                reviews <- reviews + 1
                                control fixture (SessionControl.Goal(1L, None))
                                allowed ())
                            (fun fixture ->
                                let _, result = request fixture "touch marker"
                                returned result |> ignore
                                Expect.equal reviews 1 "goal state changes are not authorization revisions"))
                testCase "model approval waits through pause and rechecks guidance before consumption"
                <| fun () ->
                    for changeGuidance in [ false; true ] do
                        withFixture true (fun fixture ->
                            withModelReview
                                fixture
                                (fun _ _ _ ->
                                    control fixture SessionControl.Pause
                                    allowed ())
                                (fun fixture ->
                                    let call =
                                        prepare
                                            fixture
                                            fixture.mount
                                            fixture.session
                                            (hostCommand fixture "touch marker")

                                    let work = start fixture call CancellationToken.None
                                    Expect.isFalse work.IsCompleted "approved action waits while paused"

                                    Expect.isFalse
                                        (File.Exists(Path.Combine(fixture.root, "marker")))
                                        "no effects while paused"

                                    if changeGuidance then
                                        control
                                            fixture
                                            (SessionControl.Goal(0L, Some { objective = exact "Inspect only." }))

                                    control fixture SessionControl.Resume

                                    if changeGuidance then
                                        wait work |> refused

                                        Expect.isFalse
                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                            "stale approval refused"
                                    else
                                        wait work |> completed fixture |> ignore

                                        Expect.isTrue
                                            (File.Exists(Path.Combine(fixture.root, "marker")))
                                            "unchanged approval executes"))
                testCase "more than 64 original messages remain reviewable without dropping authority"
                <| fun () ->
                    withFixture true (fun fixture ->
                        for _ in 1..66 do
                            createSession fixture.store fixture.root "main" |> ignore

                        withModelReview
                            fixture
                            (fun _ request _ ->
                                let text =
                                    request.conversation
                                    |> List.pick (function
                                        | TranscriptItem.Input(_, content) -> Some(Content.preview content)
                                        | _ -> None)

                                Expect.stringContains text "original_guidance" "original guidance included"

                                Expect.stringContains
                                    text
                                    "Execute the requested task."
                                    "earliest authority preserved"

                                allowed ())
                            (fun fixture -> request fixture "printf x > marker" |> snd |> returned |> ignore))
                testCase "concurrent host commands wait for the Session model slot"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let release =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable reviews = 0

                        withModelReview
                            fixture
                            (fun _ _ _ ->
                                task {
                                    Interlocked.Increment(&reviews) |> ignore
                                    do! release.Task
                                    return! allowed ()
                                })
                            (fun fixture ->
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

                                Task.WhenAll [| first; second |]
                                |> wait
                                |> Array.iter (completed fixture >> ignore)

                                Expect.equal reviews 2 "each command independently reviewed"
                                Expect.isTrue (File.Exists(Path.Combine(fixture.root, "first"))) "first command"
                                Expect.isTrue (File.Exists(Path.Combine(fixture.root, "second"))) "second command"))
                testCase "long working history is bounded while original guidance remains complete"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable omitted = 0

                        withModelReview
                            fixture
                            (fun _ request _ ->
                                let text =
                                    request.conversation
                                    |> List.pick (function
                                        | TranscriptItem.Input(_, content) -> Some(Content.preview content)
                                        | _ -> None)

                                use doc = JsonDocument.Parse text

                                omitted <-
                                    max omitted (doc.RootElement.GetProperty("omitted_transcript_items").GetInt32())

                                Expect.stringContains
                                    text
                                    "Execute the requested task."
                                    "original authority never removed"

                                allowed ())
                            (fun fixture ->
                                for _ in 1..7 do
                                    request fixture "printf '%012000d' 0" |> snd |> returned |> ignore

                                Expect.isGreaterThan
                                    omitted
                                    0
                                    "bounded recent evidence replaces whole-transcript failure"))
                testCase "authorization is bound to one invocation and backend and consumed atomically"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let call =
                            prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

                        fixture.store.StartTool(call.id, now ()) |> ok |> ignore

                        fixture.store.RegisterHostExecution(fixture.session, call.id, "backend", ApprovalMode.User)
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
                        Expect.isError (fixture.store.ClaimToolExecution(other, call.id, "backend")) "session enforced"

                        let attempts =
                            [| for _ in 1..4 ->
                                   Task.Run(fun () ->
                                       fixture.store.ClaimToolExecution(fixture.session, call.id, "backend")) |]

                        let outcomes = Task.WhenAll attempts |> wait
                        Expect.equal (outcomes |> Array.filter Result.isOk |> Array.length) 1 "one atomic claim"
                        Expect.equal (outcomes |> Array.filter Result.isError |> Array.length) 3 "duplicates rejected"

                        fixture.store.FinishToolApproval(call.id, ApprovalDecision.failed "Late timeout")
                        |> ok

                        Expect.equal
                            (approval fixture call.id).status
                            "approved"
                            "consumed authorization remains historical evidence"

                        Expect.isFalse
                            (File.Exists(Path.Combine(fixture.root, "marker")))
                            "authorization itself has no external effect")
                testCase "stopping a Session closes its pending question and revokes authorization"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let call =
                            prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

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

                        wait work |> refused
                        Expect.equal (approval fixture call.id).status "cancelled" "stop invalidates review"
                        Expect.isEmpty (fixture.store.PendingQuestions fixture.session |> ok) "no stale question"

                        Expect.isError
                            (QuestionTool.answer limits fixture.store fixture.session call.id "Approve once")
                            "late answer refused"

                        Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process")
                testCase "manual approval resumes the same call and publishes phase changes"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let states = ResizeArray<string>()
                        fixture.mount.approvalChanged.Add(fun id -> states.Add((approval fixture id).status))

                        let call =
                            prepare fixture fixture.mount fixture.session (hostCommand fixture "printf x > marker")

                        let work = start fixture call CancellationToken.None
                        Expect.isFalse work.IsCompleted "suspended at approval"
                        Expect.equal (approval fixture call.id).status "awaiting_user" "waiting state"

                        let snapshot =
                            fixture.store.SessionStatus fixture.session
                            |> ok
                            |> Option.get
                            |> ClientProjection.session limits 128_000L

                        Expect.equal snapshot.question.Value.id (CallId.toText call.id) "question belongs to command"
                        Expect.equal snapshot.active_calls.Head.approval.Value.status "awaiting_user" "reconnect state"
                        Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no effects before answer"
                        let other = createSession fixture.store fixture.root "other"

                        Expect.isError
                            (QuestionTool.answer limits fixture.store other call.id "Approve once")
                            "other session cannot answer"

                        answer fixture call.id HostExecutionRequest.approvalAnswer
                        wait work |> completed fixture |> ignore
                        Expect.equal (File.ReadAllText(Path.Combine(fixture.root, "marker"))) "x" "same call executed"
                        Expect.equal (approval fixture call.id).status "approved" "decision retained"
                        Expect.isTrue (states.Contains "approved") "approval notification"
                        Expect.isEmpty (fixture.store.PendingQuestions fixture.session |> ok) "no stale question")
                testCase "manual denial and ambiguous text never execute"
                <| fun () ->
                    for text in [ "Deny"; "perhaps" ] do
                        withFixture true (fun fixture ->
                            let call =
                                prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

                            let work = start fixture call CancellationToken.None
                            answer fixture call.id text
                            wait work |> refused
                            Expect.equal (approval fixture call.id).status "denied" "user refusal"
                            Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process")
                testCase "manual approval remains bound to its operation across messages and Goal edits"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let call =
                            prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

                        let work = start fixture call CancellationToken.None
                        createSession fixture.store fixture.root "main" |> ignore
                        control fixture (SessionControl.Goal(0L, Some { objective = exact "Another objective." }))

                        Expect.equal
                            (approval fixture call.id).status
                            "awaiting_user"
                            "explicit approval still required"

                        answer fixture call.id HostExecutionRequest.approvalAnswer
                        wait work |> completed fixture |> ignore
                        Expect.equal (approval fixture call.id).status "approved" "user approved the exact operation"
                        Expect.isEmpty (fixture.store.PendingQuestions fixture.session |> ok) "question closed"
                        Expect.isTrue (File.Exists(Path.Combine(fixture.root, "marker"))) "approved process executed")
                testCase "manual answers during pause wait for resume or cancellation"
                <| fun () ->
                    for resume in [ true; false ] do
                        withFixture true (fun fixture ->
                            let call =
                                prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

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
                                wait work |> completed fixture |> ignore

                                Expect.isTrue
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "resume consumes answer"
                            else
                                wait work |> refused

                                Expect.isFalse
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "cancel revokes answer")
                testCase "cancellation closes an unanswered review without starting a process"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let call =
                            prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

                        use cancellation = new CancellationTokenSource()
                        let work = start fixture call cancellation.Token
                        cancellation.Cancel()
                        Expect.throwsT<OperationCanceledException> (fun () -> wait work |> ignore) "cancelled wait"
                        Expect.equal (approval fixture call.id).status "cancelled" "cancelled review"
                        Expect.isEmpty (fixture.store.PendingQuestions fixture.session |> ok) "no stale question"
                        Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no process")
                testCase "host opt-in and explicit target are required"
                <| fun () ->
                    withFixture false (fun fixture ->
                        let call, result = request fixture "touch marker"
                        refused result
                        Expect.isNone (fixture.store.ToolApproval call |> ok) "no approval created"

                        invoke
                            fixture
                            fixture.mount
                            fixture.session
                            (json
                                {| operation = "run"
                                   command = "touch marker" |})
                        |> snd
                        |> refused

                        Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no fallback")
                testCase "retired resource requests remain readable but never execute or enter review"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable reviews = 0

                        withModelReview
                            fixture
                            (fun _ _ _ ->
                                reviews <- reviews + 1
                                allowed ())
                            (fun fixture ->
                                for permissions in
                                    [ None
                                      Some "{}"
                                      Some "{\"read\":[\"/tmp\"]}"
                                      Some "{\"write\":[\"/tmp\"]}"
                                      Some "{\"network\":true}" ] do
                                    let node =
                                        System.Text.Json.Nodes.JsonNode.Parse(hostCommand fixture "touch marker")
                                        |> nonNull

                                    match permissions with
                                    | None -> node.AsObject().Remove("permissions") |> ignore
                                    | Some value -> node["permissions"] <- System.Text.Json.Nodes.JsonNode.Parse value

                                    let arguments = node.ToJsonString()

                                    Expect.isOk
                                        (HostExecutionRequest.decode (exact arguments))
                                        "historical scope remains readable"

                                    Expect.isError
                                        (HostExecutionRequest.decodeForExecution (exact arguments))
                                        "no authority widening"

                                    Expect.isEmpty
                                        (prepareMany fixture fixture.mount fixture.session [ arguments ])
                                        "retired requests are refused during admission"

                                    // Simulate an old invocation admitted before resource execution was removed.
                                    let legacyMount =
                                        { fixture.mount with
                                            adapter =
                                                { fixture.mount.adapter with
                                                    resources = fun _ _ -> Ok(CallResources.execution None) } }

                                    let call = prepare fixture legacyMount fixture.session arguments
                                    let _, observation = fixture.store.StartTool(call.id, now ()) |> ok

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
                                        CallOutcome.Refused(Problem.create (body "Retired request.")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                Expect.equal reviews 0 "rejected before provider dispatch"

                                Expect.isFalse
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "no command executed"))
                testCase "long launch and full stdin fit manual questions and model review"
                <| fun () ->
                    for manual in [ false; true ] do
                        withFixture true (fun fixture ->
                            let run fixture =
                                let command = "cat > marker #" + String.replicate 5000 "x"

                                let call =
                                    prepare fixture fixture.mount fixture.session (hostCommand fixture command)

                                let launching = start fixture call CancellationToken.None

                                if manual then
                                    let snapshot =
                                        fixture.store.SessionStatus fixture.session
                                        |> ok
                                        |> Option.get
                                        |> ClientProjection.session limits 128_000L

                                    let question = snapshot.question |> Option.get
                                    Expect.isGreaterThan (Utf8.byteCount question.text) 4096 "complete launch question"
                                    answer fixture call.id HostExecutionRequest.approvalAnswer

                                let session = (wait launching |> returned).GetProperty("session").GetString()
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
                                        |> ClientProjection.session limits 128_000L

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
                                    answer fixture call.id HostExecutionRequest.approvalAnswer

                                wait writing |> completed fixture |> ignore

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                    input
                                    "exact approved bytes delivered"

                            if manual then
                                run fixture
                            else
                                withModelReview fixture (fun _ _ _ -> allowed ()) run)
                testCase "host authority survives compaction and is reclaimed with closed history"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withModelReview fixture (fun _ _ _ -> allowed ()) (fun fixture ->
                            let launch, result = request fixture "cat > marker"
                            let session = (returned result).GetProperty("session").GetString()

                            Expect.isFalse
                                ((metadata fixture launch).TryGetProperty("host_action") |> fst)
                                "no duplicate body"

                            compact fixture
                            fixture.store.CleanHistory(0L, 1024) |> ok |> ignore
                            Expect.isOk (fixture.store.HostAction launch) "live launch arguments remain authoritative"

                            let input, result =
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
                            Expect.isFalse (meta.TryGetProperty("host_action") |> fst) "stdin is not copied"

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
                            Expect.isError (fixture.store.HostAction launch) "removed authority is not reconstructed"
                            let absent = CallId.derive [ "absent-launch" ] |> ok
                            Expect.isError (fixture.store.HostAction absent) "unknown authority is a refusal"
                            Expect.isError (fixture.store.Call input) "stdin payload reclaimed"))
                testCase "approval rationales count toward retention even after call payload removal"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let call =
                            prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

                        let _, observation = fixture.store.StartTool(call.id, now ()) |> ok

                        fixture.store.RegisterHostExecution(fixture.session, call.id, "backend", ApprovalMode.User)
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
                        Expect.isGreaterThanOrEqual before.retainedBytes 3001L "UTF-8 rationale bytes counted"
                        let cleaned = fixture.store.CleanHistory(0L, 1024) |> ok
                        Expect.isTrue cleaned.budgetMet "all eligible detail reclaimed"
                        Expect.equal cleaned.retainedBytes 0L "no retained payload bytes"
                        let retained = approval fixture call.id
                        Expect.equal retained.rationale "" "body removed from metadata"
                        Expect.equal retained.status "denied" "decision identity retained")
                testCase "legacy host metadata is readable counted and reclaimed even after payload removal"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withModelReview fixture (fun _ _ _ -> allowed ()) (fun fixture ->
                            let first, result = request fixture "cat > marker"
                            let session = (returned result).GetProperty("session").GetString()

                            let second, result =
                                invoke
                                    fixture
                                    fixture.mount
                                    fixture.session
                                    (json
                                        {| operation = "interact"
                                           session = session
                                           input = "legacy-input"
                                           eof = true
                                           reason = "Complete"
                                           wait_ms = 1000 |})

                            returned result |> ignore
                            let before = (fixture.store.CleanHistory(Int64.MaxValue, 1024) |> ok).retainedBytes

                            for id in [ first; second ] do
                                let action = fixture.store.HostAction id |> ok

                                let legacy =
                                    Serialization.encode
                                        {| request = action.request
                                           workspace = action.workspace
                                           launch = action.launch
                                           input = action.input |}
                                    |> Utf8.decode

                                withDatabase fixture (fun command ->
                                    command.CommandText <-
                                        "UPDATE calls SET metadata = CAST(json_set(json_remove(metadata, '$.host_workspace', '$.host_launch'), '$.host_action', json(@legacy)) AS BLOB) WHERE id = @id;"

                                    command.Parameters.AddWithValue("@id", CallId.toText id) |> ignore
                                    command.Parameters.AddWithValue("@legacy", legacy) |> ignore
                                    command.ExecuteNonQuery() |> ignore)

                                Expect.equal
                                    (fixture.store.HostAction id |> ok)
                                    action
                                    "legacy metadata is compatible"

                            let measured = fixture.store.CleanHistory(Int64.MaxValue, 1024) |> ok

                            Expect.isGreaterThan
                                measured.retainedBytes
                                before
                                "legacy duplicate bytes count toward retention"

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

                            withDatabase fixture (fun command ->
                                command.CommandText <- "UPDATE calls SET payload = NULL WHERE id = @id;"
                                command.Parameters.AddWithValue("@id", CallId.toText second) |> ignore
                                command.ExecuteNonQuery() |> ignore)

                            Expect.isTrue
                                (fixture.store.CleanHistory(0L, 1024) |> ok).budgetMet
                                "old duplicate bodies reclaimed"

                            for id in [ first; second ] do
                                Expect.isFalse
                                    ((metadata fixture id).TryGetProperty("host_action") |> fst)
                                    "metadata cannot retain discarded body"))
                testCase "stdin is reviewed independently and keeps the launch scope"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable reviews = 0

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
                                        reviewResponse """{"outcome":"deny","rationale":"Input denied."}"""
                                    )
                                else
                                    if reviews = 3 then
                                        Expect.stringContains evidence "approved-input" "review sees exact input"

                                    allowed ())
                            (fun fixture ->
                                let launch, result =
                                    request fixture "IFS= read -r value; printf '%s' \"$value\" > marker"

                                let session = (returned result).GetProperty("session").GetString()

                                let send text =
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

                                let denied, result = send "denied-input\n"
                                refused result
                                Expect.equal (approval fixture denied).status "denied" "independent refusal"

                                Expect.isFalse
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "denied bytes never delivered"

                                let accepted, result = send "approved-input\n"
                                completed fixture result |> ignore

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                    "approved-input"
                                    "exactly approved bytes delivered"

                                Expect.equal
                                    (fixture.store.HostAction accepted |> ok).request.permissions
                                    (fixture.store.HostAction launch |> ok).request.permissions
                                    "launch permissions retained"

                                Expect.equal reviews 3 "launch and each input reviewed"))
                testCase "EOF requires review and rejected EOF leaves stdin open"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable reviews = 0

                        withModelReview
                            fixture
                            (fun _ _ _ ->
                                reviews <- reviews + 1

                                if reviews = 2 then
                                    Task.FromResult(
                                        reviewResponse """{"outcome":"deny","rationale":"Do not close yet."}"""
                                    )
                                else
                                    allowed ())
                            (fun fixture ->
                                let _, result = request fixture "cat > marker"
                                let session = (returned result).GetProperty("session").GetString()

                                let close () =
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
                                    |> snd

                                close () |> refused

                                let _, poll =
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

                                let closed = close () |> completed fixture

                                Expect.isTrue
                                    (closed.GetProperty("input_closed").GetBoolean())
                                    "approved EOF delivered"))
                testCase "reviewer inspections are bounded read-only evidence and are charged across turns"
                <| fun () ->
                    withFixture true (fun fixture ->
                        File.WriteAllText(Path.Combine(fixture.root, "script.sh"), "printf inspected > marker")
                        let mutable turns = 0

                        withModelReview
                            fixture
                            (fun _ request _ ->
                                turns <- turns + 1
                                let status = fixture.store.SessionStatus fixture.session |> ok |> Option.get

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
                                let call, result = request fixture "/bin/sh script.sh"

                                completed fixture result |> ignore

                                Expect.equal turns 2 "inspection then verdict"

                                let reviews =
                                    fixture.store.Observations()
                                    |> ok
                                    |> List.filter (fun item -> (fixture.store.Call item.id |> ok).parent = Some call)

                                Expect.equal
                                    (reviews |> List.sumBy (fun item -> defaultArg item.usage.inputTokens 0L))
                                    28L
                                    "both review turns charged"

                                for item in fixture.store.Observations() |> ok do
                                    let record =
                                        fixture.store.ConversationRecord("observation:" + CallId.toText item.id)
                                        |> ok
                                        |> Option.get

                                    if record.purpose = Some "host_review" then
                                        Expect.isEmpty
                                            (ClientProjection.conversationEntries fixture.session false record)
                                            "private review records hidden"

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                    "inspected"
                                    "reviewed script ran"

                                Expect.equal (approval fixture call).status "approved" "final verdict retained"
                                let transcript, _ = fixture.store.Conversation(fixture.session, limits) |> ok

                                Expect.isFalse
                                    (transcript
                                     |> List.exists (function
                                         | TranscriptItem.ToolCall tool -> tool.name = "review_files"
                                         | TranscriptItem.ToolResult(id, _) -> id = "inspect-script"
                                         | _ -> false))
                                    "private inspections stay out of task history"))
                testCase "reviewer cannot inspect extra requested grants or escape through workspace links"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let outside =
                            Path.Combine(Path.GetTempPath(), "galatea-review-secret-" + Guid.NewGuid().ToString("N"))

                        File.WriteAllText(outside, "not-reviewer-authority")
                        File.CreateSymbolicLink(Path.Combine(fixture.root, "escape"), outside) |> ignore

                        File.CreateSymbolicLink(Path.Combine(fixture.root, "runtime-link"), "/etc/hosts")
                        |> ignore

                        try
                            let request = HostExecutionRequest.decode (exact (hostCommand fixture "true")) |> ok

                            let action =
                                HostExecutionAction.Run(
                                    { request with
                                        permissions =
                                            { HostPermissions.restricted with
                                                read = [ outside ] } },
                                    fixture.root
                                )

                            for path in [ outside; "escape"; "runtime-link"; "state/store/store.db" ] do
                                ReviewFiles.execute
                                    limits
                                    fixture.store
                                    action.workspace
                                    (exact (json {| operation = "read"; path = path |}))
                                    CancellationToken.None
                                |> wait
                                |> refused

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
                            |> refused

                            Expect.isFalse (File.Exists(Path.Combine(fixture.root, "reviewer-write"))) "no mutation"
                        finally
                            File.Delete outside)
                testCase "explicit unrestricted scope is reviewed and can reach an unmounted file"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let outside =
                            Path.Combine(Path.GetTempPath(), "galatea-unrestricted-" + Guid.NewGuid().ToString("N"))

                        File.WriteAllText(outside, "explicit-account-scope")

                        try
                            withModelReview
                                fixture
                                (fun _ request _ ->
                                    let evidence =
                                        request.conversation
                                        |> List.pick (function
                                            | TranscriptItem.Input(_, text) -> Some(Content.preview text)
                                            | _ -> None)

                                    Expect.stringContains
                                        evidence
                                        "\"unrestricted\":true"
                                        "scope is part of review evidence"

                                    allowed ())
                                (fun fixture ->
                                    let _, result =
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

                                    completed fixture result |> ignore

                                    Expect.equal
                                        (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                        "explicit-account-scope"
                                        "account path explicit"

                                    Expect.isTrue
                                        ((returned result)
                                            .GetProperty("execution_scope")
                                            .GetProperty("permissions")
                                            .GetProperty("unrestricted")
                                            .GetBoolean())
                                        "scope is reported to agent")
                        finally
                            File.Delete outside)
                testCase "manual stdin approval shows its launch and cannot be reused"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let launch =
                            prepare fixture fixture.mount fixture.session (hostCommand fixture "cat > marker")

                        let launching = start fixture launch CancellationToken.None
                        answer fixture launch.id HostExecutionRequest.approvalAnswer
                        let session = (wait launching |> returned).GetProperty("session").GetString()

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
                        Expect.stringContains question.text "Unrestricted backend account access" "scope shown"

                        Expect.equal
                            (let marker = Path.Combine(fixture.root, "marker")
                             if File.Exists marker then File.ReadAllText marker else "")
                            ""
                            "awaiting approval has no input effect"

                        answer fixture input.id HostExecutionRequest.approvalAnswer
                        wait writing |> completed fixture |> ignore

                        Expect.equal
                            (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                            "one delivery"
                            "one delivery"

                        Expect.isError
                            (fixture.store.ClaimToolExecution(fixture.session, input.id, "replacement"))
                            "cannot reuse approval")
                testCase "ordinary inspections exceed old round and tool limits without consuming retries"
                <| fun () ->
                    withFixture true (fun fixture ->
                        File.WriteAllText(Path.Combine(fixture.root, "evidence"), "bounded evidence")
                        let mutable turns = 0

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
                                let _, result = request fixture "touch marker"
                                completed fixture result |> ignore
                                Expect.equal turns 10 "nine inspections and one verdict are one attempt"

                                Expect.isTrue
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "completed review executes"))
                testCase "token budget refuses unaffordable requests before provider dispatch"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable turns = 0

                        withModelReviewLimits
                            { ApprovalLimits.defaults with
                                maxTokens = 1L }
                            fixture
                            (fun _ _ _ ->
                                turns <- turns + 1
                                allowed ())
                            (fun fixture ->
                                let call, result = request fixture "touch marker"
                                refused result
                                Expect.equal turns 0 "no billable provider request"

                                Expect.stringContains
                                    (approval fixture call).rationale
                                    "token reservation"
                                    "explicit incomplete cause"

                                Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no execution"))
                testCase "refreshes share token reservations even without reported usage"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable turns = 0
                        let mutable reserved = 0L
                        let budget = 24_000L

                        withModelReviewLimits
                            { ApprovalLimits.defaults with
                                maxTokens = budget
                                maxAttempts = 100 }
                            fixture
                            (fun _ request _ ->
                                turns <- turns + 1

                                reserved <-
                                    reserved + Context.estimate request + ExecutionLimits.defaults.maxOutputTokens

                                createSession fixture.store fixture.root "main" |> ignore
                                Task.FromResult(inspectionResponse (string turns)))
                            (fun fixture ->
                                let call, result = request fixture "touch marker"
                                refused result
                                Expect.isGreaterThan turns 0 "review started"
                                Expect.isLessThan turns 4 "missing usage does not allow unlimited refreshes"
                                Expect.isLessThanOrEqual reserved budget "admission reserves every request"

                                Expect.stringContains
                                    (approval fixture call).rationale
                                    "token reservation"
                                    "shared budget exhausted"))
                testCase "refreshes share one deadline and late allow responses cannot execute"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let deadlines = ResizeArray<Instant>()
                        let mutable current = now ()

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
                                let call =
                                    prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")
                                // Keep the operation deadline beyond the review budget to detect a reset on retry.
                                executeBefore
                                    (Instant(DateTimeOffset.UtcNow.AddMinutes(5.).ToUnixTimeMilliseconds()))
                                    fixture
                                    fixture.mount
                                    call
                                    CancellationToken.None
                                |> wait
                                |> refused

                                Expect.equal deadlines.Count 2 "review retried once"
                                Expect.equal deadlines[0] deadlines[1] "deadline never resets"
                                Expect.equal (approval fixture call.id).status "failed" "timeout is not a denial"

                                Expect.stringContains
                                    (approval fixture call.id).rationale
                                    "time budget"
                                    "timeout diagnostic"

                                Expect.isFalse
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "late approval ignored"

                                let running =
                                    withDatabase fixture (fun command ->
                                        command.CommandText <- "SELECT COUNT(*) FROM calls WHERE state = 'running';"
                                        command.ExecuteScalar() |> unbox<int64>)

                                Expect.equal running 0L "no abandoned reviewer invocation"))
                testCase "deadline expiry during approval publication revokes unconsumed authorization"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable current = now ()
                        let mutable deadline = None

                        withModelReviewClock
                            (fun () -> current)
                            ApprovalLimits.defaults
                            fixture
                            (fun context _ _ ->
                                deadline <- Some context.deadline
                                allowed ())
                            (fun fixture ->
                                let call =
                                    prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

                                let mutable expired = false

                                use subscription =
                                    fixture.store.Changed.Subscribe(fun () ->
                                        match fixture.store.ToolApproval(call.id) |> ok with
                                        | Some approval when approval.status = "approved" && not expired ->
                                            expired <- true
                                            current <- deadline |> Option.get
                                        | _ -> ())

                                start fixture call CancellationToken.None |> wait |> refused
                                Expect.isTrue expired "deadline reached after recording approval"
                                Expect.equal (approval fixture call.id).status "failed" "unconsumed approval revoked"

                                Expect.stringContains
                                    (approval fixture call.id).rationale
                                    "time budget"
                                    "explicit incomplete reason"

                                Expect.isFalse
                                    (File.Exists(Path.Combine(fixture.root, "marker")))
                                    "no process after timeout"))
                testCase "caller cancellation remains cancellation rather than review timeout"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let entered =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        withModelReview
                            fixture
                            (fun _ _ cancellation ->
                                task {
                                    entered.SetResult()
                                    do! Task.Delay(Timeout.Infinite, cancellation)
                                    return! allowed ()
                                })
                            (fun fixture ->
                                let call =
                                    prepare fixture fixture.mount fixture.session (hostCommand fixture "touch marker")

                                use cancellation = new CancellationTokenSource()
                                let work = start fixture call cancellation.Token
                                wait entered.Task
                                cancellation.Cancel()

                                Expect.throwsT<OperationCanceledException>
                                    (fun () -> wait work |> ignore)
                                    "caller cancellation propagated"

                                Expect.equal (approval fixture call.id).status "cancelled" "not a budget failure"
                                Expect.isFalse (File.Exists(Path.Combine(fixture.root, "marker"))) "no execution"))
                testCase "token reservations bound repeated inspections and unknown tools fail closed"
                <| fun () ->
                    for toolName in [ "review_files"; "shell" ] do
                        withFixture true (fun fixture ->
                            File.WriteAllText(Path.Combine(fixture.root, "evidence"), "bounded evidence")
                            let mutable turns = 0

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
                                                        arguments = exact """{"operation":"read","path":"evidence"}""" } ]
                                              envelope = None
                                              visibleReasoning = None
                                              stopReason = StopReason.ToolUse
                                              usage =
                                                { ModelUsage.unknown with
                                                    inputTokens = Some 7L
                                                    outputTokens = Some 3L } }
                                    ))
                                (fun fixture ->
                                    let call, result = request fixture "touch escaped"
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

                                    Expect.equal (approval fixture call).status "failed" "no final verdict"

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

                                    Expect.isFalse (File.Exists(Path.Combine(fixture.root, "escaped"))) "no execution"))
                testCase "review file chunks preserve UTF-8 and literal path names"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let filename = "中文'$(touch escaped)"
                        let text = String.replicate 1400 "中"
                        File.WriteAllText(Path.Combine(fixture.root, filename), text)

                        let action =
                            HostExecutionAction.Run(
                                HostExecutionRequest.decode (exact (hostCommand fixture "true")) |> ok,
                                fixture.root
                            )

                        let read offset =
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
                            |> returned

                        let first = read 0
                        Expect.isTrue (first.GetProperty("truncated").GetBoolean()) "bounded first chunk"
                        let second = read (first.GetProperty("next_offset").GetInt32())

                        Expect.equal
                            (nonNull (first.GetProperty("text").GetString())
                             + nonNull (second.GetProperty("text").GetString()))
                            text
                            "exact text across chunks"

                        let listed =
                            ReviewFiles.execute
                                limits
                                fixture.store
                                action.workspace
                                (exact """{"operation":"list","path":"."}""")
                                CancellationToken.None
                            |> wait
                            |> returned

                        Expect.isTrue
                            (listed.GetProperty("entries").EnumerateArray()
                             |> Seq.exists (fun value -> value.GetString() = filename))
                            "literal directory name"

                        Expect.isFalse (File.Exists(Path.Combine(fixture.root, "escaped"))) "path never becomes code"
                        let denied = Path.Combine(fixture.root, "unreadable")
                        Directory.CreateDirectory denied |> ignore
                        let mode = File.GetUnixFileMode denied

                        try
                            File.SetUnixFileMode(denied, enum<UnixFileMode> 0)

                            ReviewFiles.execute
                                limits
                                fixture.store
                                action.workspace
                                (exact """{"operation":"list","path":"unreadable"}""")
                                CancellationToken.None
                            |> wait
                            |> refused
                        finally
                            File.SetUnixFileMode(denied, mode))
                testCase "non-shell calls use isolated review and exact retained arguments"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable reviews = 0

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
                                for value in [ "first"; "second" ] do
                                    let id, result =
                                        invoke fixture fixture.mount fixture.session (json {| value = value |})

                                    Expect.equal
                                        ((returned result).GetProperty("value").GetString())
                                        value
                                        "original output"

                                    Expect.equal (approval fixture id).status "approved" "generic approval persisted"

                                Expect.equal (executions ()) 2 "both calls executed"
                                Expect.equal reviews 2 "call approvals are not reusable"))
                testCase "manual task authority is reusable but not across boundary changes or Stop"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withAuthorizedService
                            fixture
                            ToolAccess.ReviewTask
                            None
                            (fun fixture executions changedMount ->
                                let arguments = json {| value = "first" |}
                                let call = prepare fixture fixture.mount fixture.session arguments
                                let pending = start fixture call CancellationToken.None

                                let question =
                                    (fixture.store.SessionStatus fixture.session |> ok |> Option.get).question
                                    |> Option.get

                                Expect.contains question.options "Approve for task" "explicit continuing authority"
                                Expect.stringContains question.text "All calls" "full scope displayed"
                                Expect.equal (executions ()) 0 "approval precedes effects"
                                answer fixture call.id "Approve for task"
                                wait pending |> returned |> ignore
                                compact fixture
                                fixture.store.CleanHistory(0L, 1024) |> ok |> ignore

                                let second, result =
                                    invoke fixture fixture.mount fixture.session (json {| value = "second" |})

                                returned result |> ignore

                                Expect.stringContains
                                    (approval fixture second).rationale
                                    "existing task authorization"
                                    "grant survived compaction"

                                Expect.equal (executions ()) 2 "grant reused without another question"

                                let changed =
                                    { fixture with
                                        mount = changedMount ("configured-service-v2", false) }

                                let third = prepare changed changed.mount changed.session arguments
                                let waiting = start changed third CancellationToken.None
                                Expect.equal (executions ()) 2 "changed service cannot use old grant"
                                answer changed third.id "Deny"
                                wait waiting |> refused

                                let restarted =
                                    { fixture with
                                        mount = changedMount ("configured-service-v1", true) }

                                let restartedCall = prepare restarted restarted.mount restarted.session arguments
                                let waiting = start restarted restartedCall CancellationToken.None
                                Expect.equal (executions ()) 2 "backend restart cannot inherit grants"
                                answer restarted restartedCall.id "Deny"
                                wait waiting |> refused
                                control fixture SessionControl.Cancel
                                let next = prepare fixture fixture.mount fixture.session arguments
                                let waiting = start fixture next CancellationToken.None
                                Expect.equal (executions ()) 2 "Stop revokes task authorization"
                                answer fixture next.id "Deny"
                                wait waiting |> refused
                                control fixture SessionControl.Close
                                fixture.store.CleanHistory(0L, 1024) |> ok |> ignore

                                Expect.isError
                                    (fixture.store.AuthorizationAction call.id)
                                    "closed authority reclaimed"))
                testCase "children reuse root task authority but cannot establish or widen it"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withAuthorizedService
                            fixture
                            ToolAccess.ReviewTask
                            (Some(fun _ _ _ -> allowed ()))
                            (fun fixture executions changedMount ->
                                let adapter =
                                    { fixture.mount.adapter with
                                        declaration =
                                            ToolContracts.declaration
                                                "delegate"
                                                "Delegate fixture task."
                                                """{"type":"object"}"""
                                        resources = fun _ _ -> Ok(CallResources.execution None) }

                                let delegation = { fixture.mount with adapter = adapter }
                                let source = prepare fixture delegation fixture.session "{}"
                                let _, observation = fixture.store.StartTool(source.id, now ()) |> ok

                                let child =
                                    fixture.store.StartChild(
                                        limits,
                                        source.id,
                                        { definition =
                                            { objective = exact "Use the service within inherited authority." }
                                          inputs = body "Complete the delegated task."
                                          binding = source.binding
                                          goal = false }
                                    )
                                    |> ok

                                fixture.store.CompleteTool(limits, observation.id, CallOutcome.Returned None, now ())
                                |> ok
                                |> ignore

                                let arguments = json {| value = "child" |}
                                invoke fixture fixture.mount child arguments |> snd |> refused
                                Expect.equal (executions ()) 0 "child cannot issue task authority"

                                invoke fixture fixture.mount fixture.session arguments
                                |> snd
                                |> returned
                                |> ignore

                                invoke fixture fixture.mount child arguments |> snd |> returned |> ignore
                                Expect.equal (executions ()) 2 "child inherits root grant"
                                let changed = changedMount ("configured-service-v2", false)
                                invoke fixture changed child arguments |> snd |> refused
                                Expect.equal (executions ()) 2 "child cannot widen the inherited boundary"))
                testCase "backend policy grants or denies before effects without reviewer calls"
                <| fun () ->
                    withFixture true (fun fixture ->
                        for access in [ ToolAccess.Allow; ToolAccess.Deny ] do
                            withAuthorizedService
                                fixture
                                access
                                (Some(fun _ _ _ ->
                                    failtest "preauthorized or denied tools must not invoke the reviewer"))
                                (fun fixture executions _ ->
                                    let request =
                                        { name = "service_write"
                                          arguments = exact (json {| value = "test" |}) }

                                    let context =
                                        { session = fixture.session
                                          binding =
                                            (fixture.store.Session fixture.session |> ok |> Option.get).binding
                                          callId = CallId.derive [ "policy-fixture" ] |> ok
                                          deadline = now ()
                                          stream = ignore
                                          observeUsage = ignore }

                                    let result =
                                        fixture.mount.adapter.execute context request CancellationToken.None |> wait

                                    if access = ToolAccess.Allow then
                                        returned result |> ignore
                                        Expect.equal (executions ()) 1 "preauthorized effect executed"
                                    else
                                        refused result
                                        Expect.equal (executions ()) 0 "denied effect not dispatched"))
                testCase "denied or cancelled non-shell approval has no effects"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withAuthorizedService fixture ToolAccess.ReviewCall None (fun fixture executions _ ->
                            let call =
                                prepare fixture fixture.mount fixture.session (json {| value = "denied" |})

                            let pending = start fixture call CancellationToken.None
                            answer fixture call.id "Approve for task"
                            wait pending |> refused
                            Expect.equal (executions ()) 0 "wrong approval scope is not accepted"

                            let call =
                                prepare fixture fixture.mount fixture.session (json {| value = "cancelled" |})

                            use cancellation = new CancellationTokenSource()
                            let pending = start fixture call cancellation.Token
                            cancellation.Cancel()

                            try
                                wait pending |> ignore
                            with :? OperationCanceledException ->
                                ()

                            Expect.equal (executions ()) 0 "cancelled approval never dispatched"
                            Expect.equal (approval fixture call.id).status "cancelled" "recorded cancellation"))
                testCase "host process rejects stdin without a reason but permits polling and termination"
                <| fun () ->
                    withFixture true (fun fixture ->
                        withModelReview fixture (fun _ _ _ -> allowed ()) (fun fixture ->
                            let _, result = request fixture "sleep 30"
                            let session = (returned result).GetProperty("session").GetString()

                            invoke
                                fixture
                                fixture.mount
                                fixture.session
                                (json
                                    {| operation = "interact"
                                       session = session
                                       input = "touch marker" |})
                            |> snd
                            |> refused

                            invoke
                                fixture
                                fixture.mount
                                fixture.session
                                (json
                                    {| operation = "interact"
                                       session = session |})
                            |> snd
                            |> returned
                            |> ignore

                            invoke
                                fixture
                                fixture.mount
                                fixture.session
                                (json
                                    {| operation = "terminate"
                                       session = session
                                       wait_ms = 1000 |})
                            |> snd
                            |> returned
                            |> ignore)) ]
          testList
              "e2e"
              [ testCase "ordinary and review providers share capacity until their actual tasks finish"
                <| fun () ->
                    for reviewFirst in [ false; true ] do
                        withFixture true (fun fixture ->
                            let physical =
                                TaskCompletionSource<CallOutcome<TurnResponse>>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let mutable reviews = 0
                            let mutable ordinary = 0

                            withModelReview
                                fixture
                                (fun _ _ _ ->
                                    Interlocked.Increment(&reviews) |> ignore
                                    if reviewFirst then physical.Task else allowed ())
                                (fun fixture ->
                                    let call =
                                        prepare fixture fixture.mount fixture.session (hostCommand fixture "true")

                                    let other = createSession fixture.store fixture.root "ordinary-provider"

                                    let execution =
                                        Execution(
                                            fixture.store,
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
                                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                                        while not (predicate ()) do
                                            execution.Step(session, deadline.Token) |> wait |> ignore
                                            Task.Delay(5, deadline.Token).GetAwaiter().GetResult()

                                    let first, second =
                                        if reviewFirst then
                                            fixture.session, other
                                        else
                                            other, fixture.session

                                    try
                                        pump first (fun () ->
                                            if reviewFirst then
                                                fixture.store.CallState call.id |> ok = CallState.Blocked
                                            else
                                                fixture.store.Calls()
                                                |> ok
                                                |> List.exists (fun (call, state) ->
                                                    call.session = other
                                                    && call.target = CallTarget.Model
                                                    && state = CallState.Settled))

                                        Expect.isFalse
                                            physical.Task.IsCompleted
                                            "timeout did not terminate the actual provider task"

                                        if not reviewFirst then
                                            pump second (fun () ->
                                                fixture.store.ToolApproval call.id |> ok |> Option.isSome)

                                        for _ in 1..3 do
                                            execution.Step(second, CancellationToken.None) |> wait |> ignore
                                            Task.Delay(10).GetAwaiter().GetResult()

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

                                        pump second (fun () ->
                                            (if reviewFirst then
                                                 Volatile.Read(&ordinary)
                                             else
                                                 Volatile.Read(&reviews)) = 1)
                                    finally
                                        physical.TrySetResult(reviewResponse "Done.") |> ignore
                                        execution.Drain() |> wait))
                testCase "Runtime reviews and executes without a user question or reviewer transcript pollution"
                <| fun () ->
                    withFixture true (fun fixture ->
                        let mutable reviews = 0

                        withModelReview
                            fixture
                            (fun _ _ _ ->
                                reviews <- reviews + 1

                                Task.FromResult(
                                    reviewResponse """{"outcome":"allow","rationale":"Authorized fixture action."}"""
                                ))
                            (fun fixture ->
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
                                                    shellCall (hostCommandWithWait 0 fixture "printf x > marker")
                                                else
                                                    let snapshot =
                                                        request.conversation
                                                        |> List.rev
                                                        |> List.pick (function
                                                            | TranscriptItem.ToolResult(_, content) ->
                                                                Some(returned (CallOutcome.Returned(Some content)))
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

                                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                                execution.RunUntilIdle(fixture.session, timeout.Token).GetAwaiter().GetResult()
                                Expect.isGreaterThanOrEqual turns 2 "execute, observe completion, finish"
                                Expect.equal reviews 1 "one independent review"

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(fixture.root, "marker")))
                                    "x"
                                    "host command ran"

                                Expect.isEmpty (fixture.store.PendingQuestions fixture.session |> ok) "no user prompt"
                                let transcript, _ = fixture.store.Conversation(fixture.session, limits) |> ok

                                let assistantText =
                                    transcript
                                    |> List.choose (function
                                        | TranscriptItem.AssistantText content -> Some(Content.preview content)
                                        | _ -> None)

                                Expect.equal
                                    assistantText
                                    [ "Done." ]
                                    "review output stays outside the task transcript")) ] ]
