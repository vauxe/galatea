module Galatea.App.InteractionContractTests

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

let private ok =
    function
    | Ok value -> value
    | Error detail -> failtestf "%A" detail

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 4096L }

let private body text = Content.text limits text |> ok
let private exact text = ExactText.tryCreate 65536L text |> ok

let private json text =
    use doc = JsonDocument.Parse(text: string)
    doc.RootElement.Clone()

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-questions-" + Guid.NewGuid().ToString("N"))

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let private binding root =
    { model = "fixture"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = root
      tools = set [ "ask_user" ] }

let private admit (store: Store) root selector =
    store.AdmitMessage(
        limits,
        { requestId = selector
          selector = selector
          requestedWorkdir = None
          binding = binding root
          content = body "Ask about the implementation." }
    )
    |> ok

let private ask (store: Store) session =
    task {
        let tool = QuestionTool.create limits store
        let mutable turns = 0
        let mutable captured = None

        let execution =
            Execution(
                store,
                { context = ContextPolicy.defaults
                  contentLimits = limits
                  model =
                    fun _ ->
                        { imageDetailPolicy = ImageDetailPolicy.PerImage
                          turn =
                            fun context request _ ->
                                task {
                                    turns <- turns + 1

                                    if captured.IsNone then
                                        captured <- Some(Context.breakdown request)

                                    if turns = 2 then
                                        let notices =
                                            request.conversation
                                            |> List.choose (function
                                                | TranscriptItem.Input(InputSource.Runtime "context", content) ->
                                                    Some(Content.preview content)
                                                | _ -> None)
                                            |> String.concat "\n"

                                        Expect.stringContains
                                            notices
                                            "Which implementation?"
                                            "Runtime supplies question content without a status call"

                                        Expect.isFalse
                                            (request.tools |> List.exists (fun tool -> tool.name = "status"))
                                            "status is not needed for recovery"

                                    context.observeUsage
                                        { ModelUsage.unknown with
                                            inputTokens = Some 17L }

                                    return
                                        CallOutcome.Returned
                                            { items =
                                                if turns = 1 then
                                                    [ ModelItem.ToolCall
                                                          { name = "ask_user"
                                                            providerCallId = "question"
                                                            arguments =
                                                              exact
                                                                  """{"question":"Which implementation?","options":["Small","Full"]}""" } ]
                                                else
                                                    [ ModelItem.Text(body "Waiting for your answer.") ]
                                              envelope = None
                                              visibleReasoning = None
                                              stopReason = if turns = 1 then StopReason.ToolUse else StopReason.Natural
                                              usage =
                                                { ModelUsage.unknown with
                                                    inputTokens = Some 17L
                                                    outputTokens = Some 3L } }
                                } }
                  tools = [ tool ]
                  prefix = fun _ -> body "Ask and wait."
                  notify = ignore
                  clock = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                  operationTimeout = TimeSpan.FromSeconds 5.
                  inlineResultBytes = 4096L
                  limits = ExecutionLimits.defaults }
            )

        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        do! execution.RunUntilIdle(session, timeout.Token)
        Expect.equal turns 2 "question returns once and the model can end its turn"
        let question = store.PendingQuestions session |> ok |> List.exactlyOne
        return CallId.tryParse question.question_id |> ok, Option.get captured
    }

let private control (store: Store) session action =
    store.ApplyControl(limits, session, string action, InputSource.User, action, Instant 100L)
    |> ok
    |> ignore

let private compact (store: Store) session =
    let current = store.Session session |> ok |> Option.get
    let history, envelopes = store.Conversation(session, limits) |> ok

    let request =
        { facts =
            { session = session
              purpose = ModelPurpose.Respond
              imageDetailPolicy = ImageDetailPolicy.PerImage
              binding = current.binding
              prefix = body "instructions"
              prefixDigest = "summary-prefix"
              tools = [ (QuestionTool.create limits store).declaration ]
              inputs = [] }
          conversation = history
          envelopes = envelopes }

    let request =
        store.CompactionRequest(request, history.Length, 128000L, 96_000L, limits)
        |> ok
        |> Option.get

    let _, observation = store.BeginCompaction(request, Instant 50L) |> ok

    store.CompleteCompaction(
        limits,
        observation.id,
        CallOutcome.Returned
            { items = [ ModelItem.Text(body "The implementation question remains unanswered.") ]
              envelope = None
              visibleReasoning = None
              stopReason = StopReason.Natural
              usage = ModelUsage.unknown },
        Instant 51L
    )
    |> ok
    |> ignore

let private isOption (field: Reflection.PropertyInfo) =
    field.PropertyType.IsGenericType
    && field.PropertyType.GetGenericTypeDefinition() = typedefof<option<_>>

let private recordFields (record: Type) =
    Microsoft.FSharp.Reflection.FSharpType.GetRecordFields record

/// The argument record must list the same members as the published operation.
let private operationDrift tool (operation: ToolContracts.Operation, record: Type) =
    let names = recordFields record |> Array.map _.Name |> Array.sort |> Array.toList

    Expect.equal
        names
        ("operation" :: operation.required @ operation.optional |> List.sort)
        (tool + " " + operation.name + " fields match its operation")

    let required =
        recordFields record
        |> Array.filter (isOption >> not)
        |> Array.map _.Name
        |> Array.sort
        |> Array.toList

    Expect.equal
        required
        ("operation" :: operation.required |> List.sort)
        (tool + " " + operation.name + " required members match its operation")

/// The argument record must list the same members as the declared schema.
let private schemaDrift (declaration: ToolDeclaration) (record: Type) =
    let schema = json (ExactText.value declaration.inputSchema)

    let properties =
        schema.GetProperty("properties").EnumerateObject()
        |> Seq.map _.Name
        |> Seq.sort
        |> Seq.toList

    let required =
        match schema.TryGetProperty "required" with
        | true, items ->
            items.EnumerateArray()
            |> Seq.map (fun item -> item.GetString() |> nonNull)
            |> Seq.sort
            |> Seq.toList
        | _ -> []

    let fields = recordFields record

    Expect.equal
        (fields |> Array.map _.Name |> Array.sort |> Array.toList)
        properties
        (declaration.name + " fields match its schema properties")

    Expect.equal
        (fields
         |> Array.filter (isOption >> not)
         |> Array.map _.Name
         |> Array.sort
         |> Array.toList)
        required
        (declaration.name + " required members match its schema")

let private expectPath (reason: string) (expected: string) =
    Expect.stringContains reason expected "refusal names the JSON path"


let private executePrepared (adapter: ToolAdapter) (context: OperationContext) request cancellation =
    match adapter.prepare context.callId request with
    | Ok prepared -> prepared.run context cancellation
    | Error reason ->
        System.Threading.Tasks.Task.FromResult(CallOutcome.Refused(Problem.create (Content.text limits reason |> ok)))

let tests =
    testList
        "interaction contracts"
        [ testList
              "unit"
              [ testCase "argument records list the members of their declared schemas"
                <| fun () ->
                    let operations tool (items: ToolContracts.Operation list) (records: Type list) =
                        List.zip items records |> List.iter (operationDrift tool)

                    operations
                        "shell"
                        Shell.operations
                        [ typeof<ShellArguments.Run>
                          typeof<ShellArguments.Interact>
                          typeof<ShellArguments.Terminate> ]

                    operations
                        "delegate"
                        DelegateTool.operations
                        [ typeof<DelegateArguments.Start>
                          typeof<DelegateArguments.Message>
                          typeof<DelegateArguments.Followup>
                          typeof<DelegateArguments.Target>
                          typeof<DelegateArguments.Wait>
                          typeof<DelegateArguments.Target> ]

                    operations
                        "skill"
                        Skills.operations
                        [ typeof<SkillArguments.Catalog>
                          typeof<SkillArguments.Load>
                          typeof<SkillArguments.Resource> ]

                    schemaDrift UserQuestions.declaration typeof<UserQuestions.QuestionArguments>
                    schemaDrift GoalTool.declaration typeof<GoalToolArguments.Decision>
                    schemaDrift ContentTool.declaration typeof<ContentArguments.Open>
                    schemaDrift ViewImageTool.declaration typeof<ViewImageArguments.ViewImage>
                    schemaDrift ReviewFiles.declaration typeof<ReviewFilesArguments.ReviewFiles>
                testCase "question arguments name the JSON path of structural and semantic failures"
                <| fun () ->
                    let id = CallId.derive [ "question" ] |> ok

                    for raw, expected in
                        [ """{"options":["A"]}""", "$.question is required"
                          """{"question":"Which?","extra":1}""", "$.extra is not a known field"
                          """{"question":"Which?","options":null}""", "$.options cannot be null"
                          """{"question":"Which?","options":["A",7]}""", "$.options[1] has the wrong value type"
                          """{"question":" "}""", "$.question must be nonempty"
                          """{"question":"Which?","options":["A"," "]}""", "$.options[1] must be nonempty"
                          """{"question":"Which?","options":["A","A"]}""", "$.options must contain" ] do
                        match UserQuestions.decode id (exact raw) with
                        | Error reason -> expectPath reason expected
                        | Ok value -> failtestf "Expected refusal for %s: %A" raw value

                    Expect.isOk
                        (UserQuestions.decode id (exact """{"question":"Which?","options":["A","B"]}"""))
                        "valid question survives"
                testCase "operation schema selects the permitted fields of each operation"
                <| fun () ->
                    let operations: ToolContracts.Operation list =
                        [ { name = "read"
                            required = [ "path" ]
                            optional = [] }
                          { name = "list"
                            required = []
                            optional = [ "offset" ] } ]

                    let declaration =
                        ToolContracts.operationDeclaration
                            "fixture"
                            "fixture"
                            """{"type":"object","properties":{"operation":{"type":"string"},"path":{"type":"string"},"offset":{"type":"integer","minimum":0}},"required":["operation"],"additionalProperties":false}"""
                            operations

                    let schema = json (ExactText.value declaration.inputSchema)
                    let read = schema.GetProperty("oneOf").[0]
                    Expect.equal (read.GetProperty("required").GetArrayLength()) 2 "read requires path"

                    Expect.isFalse
                        (fst (read.GetProperty("properties").TryGetProperty "offset"))
                        "list field is excluded"

                    for dialect in [ ProviderDialect.Responses; ProviderDialect.Messages ] do
                        Expect.isFalse
                            (ProviderJson.supportsStrict dialect (JsonNode.Parse(schema.GetRawText())))
                            "unsupported strict schema stays non-strict"
                testCase "questions and diagnostics round trip through the client protocol"
                <| fun () ->
                    for request in
                        [ Request.Diagnostics("d", "session", None)
                          Request.Diagnostics("d", "session", Some "call")
                          Request.Answer("a", "session", "question", "自由选择") ] do
                        Expect.equal
                            (ClientProtocol.encode request |> Protocol.decode 65536 |> ok)
                            request
                            "request retains explicit identities"

                    let reply = Notification.Diagnostics("d", json """{"dispatch_estimate":null}""")

                    match Protocol.encode reply |> ClientProtocol.decode 65536 |> ok with
                    | Notification.Diagnostics(id, data) ->
                        Expect.equal id "d" "response identity"

                        Expect.equal
                            (data.GetProperty("dispatch_estimate").ValueKind)
                            JsonValueKind.Null
                            "a free-form payload keeps its null"
                    | other -> failtestf "Unexpected reply: %A" other

                    Expect.isError
                        (Protocol.decode
                            65536
                            """{"kind":"answer","id":"a","session_id":"s","question_id":"q","text":" "}""")
                        "empty answer rejected"

                    Expect.isFalse
                        (Response.matches
                            (Request.Answer("a", "session", "question", "Full"))
                            (Notification.Accepted("a", "other", "input", 1L)))
                        "an answer receipt cannot acknowledge another Session"

                    Expect.isFalse
                        (Response.matches
                            (Request.Diagnostics("d", "session", Some "call"))
                            (Notification.Diagnostics("d", json """{"session_id":"session","call_id":"other"}""")))
                        "diagnostic replies must identify the selected call" ]
          testList
              "integration"
              [ testCaseTask "shell and delegate arguments name the JSON path of structural and semantic failures"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok

                                    use mount =
                                        Shell.createWithHost ShellLimits.defaults limits None false None store |> ok

                                    let delegateTool = DelegateTool.create limits store Map.empty
                                    let callId = CallId.derive [ "arguments" ] |> ok

                                    let reason (adapter: ToolAdapter) (tool: string) (raw: string) =
                                        match adapter.prepare callId { name = tool; arguments = exact raw } with
                                        | Error diagnostic -> JsonValue.stringField (json diagnostic) "reason"
                                        | Ok _ -> failtestf "Expected argument rejection: %s" raw

                                    for raw, expected in
                                        [ """{"command":"true"}""", "$.operation is required"
                                          """{"operation":"run"}""", "$.command is required"
                                          """{"operation":"run","command":"true","extra":1}""",
                                          "$.extra is not a known field"
                                          """{"operation":"run","command":"true","cwd":null}""", "$.cwd cannot be null"
                                          """{"operation":"run","command":"true","wait_ms":60001}""",
                                          "$.wait_ms must be"
                                          """{"operation":"run","command":"true","reason":"why"}""",
                                          "$.reason and $.permissions"
                                          """{"operation":"run","command":"true","target":"cloud"}""",
                                          "$.target must be"
                                          """{"operation":"interact"}""", "$.session is required"
                                          """{"operation":"interact","session":"x","input":"\ud800"}""", "$.input"
                                          """{"operation":"terminate","session":"not-a-handle"}""",
                                          "$.session is not a shell"
                                          """{"operation":"other"}""", "$.operation must be one of" ] do
                                        expectPath (reason mount.adapter "shell" raw) expected

                                    for raw, expected in
                                        [ """{"operation":"send","target":"main"}""", "$.message is required"
                                          """{"operation":"start","objective":"Review","extra":1}""",
                                          "$.extra is not a known field"
                                          """{"operation":"start","objective":"Review","inputs":null}""",
                                          "$.inputs cannot be null"
                                          """{"operation":"start","objective":"Review","inputs":{"unknown":true}}""",
                                          "$.inputs.unknown is not a known field"
                                          """{"operation":"wait","timeout_ms":0}""", "$.timeout_ms must be between"
                                          """{"operation":"status","target":"missing"}""", "$.target"
                                          """{"operation":"followup","target":"main","message":"m","goal_change":{"action":"clear"}}""",
                                          "$.goal_change.expected_revision is required" ] do
                                        let target =
                                            JsonSerializer.Serialize(
                                                SessionId.toText (SessionId.ofSelector "main" |> ok)
                                            )

                                        expectPath
                                            (reason delegateTool "delegate" (raw.Replace("\"main\"", target)))
                                            expected

                                    return ()
                                })

                    }
                testCaseTask "delegate validates operation arguments before dispatch and preserves cancellation"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let tool = DelegateTool.create limits store Map.empty

                                    let context =
                                        { session = SessionId.ofSelector "main" |> ok
                                          binding = binding root
                                          callId = CallId.derive [ "delegate" ] |> ok
                                          deadline = Instant Int64.MaxValue
                                          stream = ignore
                                          observeUsage = ignore }

                                    let request raw =
                                        { name = "delegate"
                                          arguments = exact raw }

                                    for raw in
                                        [ """{"operation":"start","objective":"Review","goal":"yes"}"""
                                          """{"operation":"start","objective":"Review","inputs":{"references":["invalid"]}}"""
                                          """{"operation":"start","objective":"Review","inputs":{"unknown":true}}"""
                                          """{"operation":"start","objective":"Review","tools":[false]}"""
                                          """{"operation":"send","target":"main","message":7}"""
                                          """{"operation":"followup","target":"main","message":"Review","goal_change":{"action":"clear","expected_revision":-1}}"""
                                          """{"operation":"followup","target":"main","message":"Review","goal_change":{"action":"clear","expected_revision":0,"objective":"Extra"}}"""
                                          """{"operation":"wait","timeout_ms":0}"""
                                          """{"operation":"wait","timeout_ms":60001}"""
                                          """{"operation":"wait","timeout_ms":1.5}""" ] do
                                        let call =
                                            request (
                                                raw.Replace(
                                                    "\"main\"",
                                                    JsonSerializer.Serialize(SessionId.toText context.session)
                                                )
                                            )

                                        let reason =
                                            match tool.prepare context.callId call with
                                            | Error diagnostic -> JsonValue.stringField (json diagnostic) "reason"
                                            | Ok _ -> failtestf "Expected argument rejection: %s" raw

                                        let! awaited2 = (executePrepared tool context call CancellationToken.None)

                                        match awaited2 with
                                        | CallOutcome.Refused problem ->
                                            Expect.equal
                                                (JsonValue.stringField (json (Content.preview problem.detail)) "reason")
                                                reason
                                                "execution must report the argument error before invocation lookup"
                                        | other -> failtestf "Expected argument refusal for %s: %A" raw other

                                    let wait = request """{"operation":"wait","timeout_ms":1}"""

                                    Expect.equal
                                        (tool.prepare context.callId wait |> ok).resources
                                        CallResources.subscription
                                        "wait uses subscription capacity"

                                    use cancellation = new CancellationTokenSource()
                                    cancellation.Cancel()

                                    do!

                                        Galatea.TestSupport.throwsTask<OperationCanceledException>

                                            (fun () ->
                                                task {
                                                    let! _ = executePrepared tool context wait cancellation.Token
                                                    return ()
                                                })

                                            "cancellation must not become a tool refusal"
                                })

                    } ]
          testList
              "e2e"
              [ testCaseTask "standalone completion includes unanswered questions only in accepted Sessions"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let receipt = admit store root "main"
                                    let! question, _ = ask store receipt.session

                                    let status () =
                                        store.SessionStatus receipt.session |> ok |> Option.get

                                    let accepted = Set.singleton (SessionId.toText receipt.session)
                                    Expect.equal (status ()).state SessionState.Idle "model ended without a Goal"
                                    Expect.isNone (status ()).goal "question alone requires user input"

                                    Expect.isTrue
                                        (AgentHost.acceptedWorkIncomplete accepted [ status () ])
                                        "EOF must report incomplete"

                                    Expect.isFalse
                                        (AgentHost.acceptedWorkIncomplete (Set.singleton "unrelated") [ status () ])
                                        "unrelated questions do not block this script"

                                    QuestionTool.answer limits store receipt.session question "Full" |> ok |> ignore

                                    return
                                        Expect.isFalse
                                            (AgentHost.acceptedWorkIncomplete accepted [ status () ])
                                            "answered questions no longer hold the completion guard"
                                })

                    }
                testCaseTask "invalid question fields refuse before execution"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let tool = QuestionTool.create limits store

                                    let context =
                                        { session = SessionId.ofSelector "main" |> ok
                                          binding = binding root
                                          callId = CallId.derive [ "question" ] |> ok
                                          deadline = Instant Int64.MaxValue
                                          stream = ignore
                                          observeUsage = ignore }

                                    for raw in
                                        [ "{}"
                                          "[]"
                                          """{"question":"Q","question":"Other"}"""
                                          """{"question":"Q","options":null}"""
                                          """{"question":"Q","options":[null]}"""
                                          """{"question":7}"""
                                          """{"question":"Q","options":true}"""
                                          """{"question":"Q","options":["same","same"]}"""
                                          """{"question":"Q","timeout":1}""" ] do
                                        let request =
                                            { name = "ask_user"
                                              arguments = exact raw }

                                        let resource = tool.prepare context.callId request
                                        Expect.isError resource "invalid input does not dispatch"
                                        let! awaited5 = (executePrepared tool context request CancellationToken.None)

                                        match awaited5 with
                                        | CallOutcome.Refused problem ->
                                            Expect.stringContains
                                                (Content.preview problem.detail)
                                                "invalid_arguments"
                                                "failure is actionable"
                                        | other -> failtestf "Expected refusal: %A" other

                                    return ()
                                })

                    }
                testCaseTask "questions survive restart and accept exactly one explicit answer while paused"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let! session, question =
                                        task {
                                            use store = Store.openDirectory root |> ok
                                            let receipt = admit store root "main"
                                            let! question, _ = ask store receipt.session
                                            compact store receipt.session
                                            store.CleanHistory(0L, 100) |> ok |> ignore

                                            Expect.hasLength
                                                (store.PendingQuestions receipt.session |> ok)
                                                1
                                                "history cleanup protects an unanswered question"

                                            control store receipt.session SessionControl.Pause
                                            return receipt.session, question
                                        }

                                    use store = Store.openDirectory root |> ok

                                    Expect.hasLength
                                        (store.PendingQuestions session |> ok)
                                        1
                                        "restart retains question"

                                    let visible =
                                        (store.SessionStatus session |> ok |> Option.get).question |> Option.get

                                    Expect.equal visible.id question "snapshot preserves question identity"
                                    Expect.equal visible.text "Which implementation?" "snapshot restores full question"

                                    Expect.equal
                                        visible.options
                                        [ "Small"; "Full" ]
                                        "snapshot restores selectable options"

                                    let other = admit store root "other"

                                    Expect.isError
                                        (QuestionTool.answer limits store other.session question "Full")
                                        "other Session cannot answer"

                                    Expect.isError
                                        (QuestionTool.answer limits store session question " ")
                                        "no implicit answer"

                                    let answer =
                                        QuestionTool.answer limits store session question "Custom implementation" |> ok

                                    let duplicate =
                                        QuestionTool.answer limits store session question "Custom implementation" |> ok

                                    Expect.equal duplicate.entry answer.entry "redelivery shares the input identity"

                                    Expect.isError
                                        (QuestionTool.answer limits store session question "Different")
                                        "conflicting redelivery refused"

                                    Expect.isEmpty
                                        (store.PendingQuestions session |> ok)
                                        "explicit answer resolves question"

                                    Expect.isNone
                                        (store.SessionStatus session |> ok |> Option.get).question
                                        "snapshot retires the resolved question"

                                    Expect.isTrue (store.Controls session |> ok).paused "answer does not bypass pause"
                                    let inputs = store.PendingInputs session |> ok
                                    Expect.hasLength inputs 1 "one answer admitted"

                                    return
                                        Expect.stringContains
                                            (Content.preview inputs.Head.content)
                                            (CallId.toText question)
                                            "model receives explicit question identity"
                                })

                    }
                testCaseTask "question summaries refresh after compaction and resolution without repeated notices"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let receipt = admit store root "main"
                                    let! question, _ = ask store receipt.session

                                    Expect.isNone
                                        (store.PresentationEpoch receipt.session |> ok)
                                        "unchanged questions do not create another notice"

                                    let refresh () =
                                        let epoch = store.PresentationEpoch receipt.session |> ok |> Option.get
                                        store.RecordPresentation(limits, receipt.session, epoch) |> ok

                                        store.PendingInputs receipt.session
                                        |> ok
                                        |> List.choose (fun input ->
                                            let text = Content.preview input.content

                                            if
                                                input.kind = InputKind.Presentation
                                                && text.Contains "\"unanswered_questions\""
                                            then
                                                Some(json (text.Substring(text.IndexOf('\n') + 1)))
                                            else
                                                None)
                                        |> List.last

                                    compact store receipt.session
                                    let pending = (refresh ()).GetProperty("unanswered_questions")

                                    Expect.equal
                                        (pending.[0].GetProperty("question_id").GetString())
                                        (CallId.toText question)
                                        "compaction keeps the actionable identity"

                                    Expect.equal
                                        (pending.[0].GetProperty("question").GetString())
                                        "Which implementation?"
                                        "compaction restores question content"

                                    QuestionTool.answer limits store receipt.session question "Full" |> ok |> ignore

                                    Expect.equal
                                        ((refresh ()).GetProperty("unanswered_questions").GetArrayLength())
                                        0
                                        "resolution explicitly clears the old question list"

                                    return
                                        Expect.isNone
                                            (store.PresentationEpoch receipt.session |> ok)
                                            "empty snapshot is not repeated"
                                })

                    }
                testCaseTask "stop invalidates outstanding questions"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let receipt = admit store root "main"
                                    let! question, _ = ask store receipt.session
                                    control store receipt.session SessionControl.Cancel

                                    Expect.isEmpty
                                        (store.PendingQuestions receipt.session |> ok)
                                        "stopped question disappears"

                                    return
                                        Expect.isError
                                            (QuestionTool.answer limits store receipt.session question "Full")
                                            "stale answer cannot restart stopped work"
                                })

                    }
                testCaseTask "dispatch diagnostics survive usage updates completion and restart"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let! session, call, saved =
                                        task {
                                            use store = Store.openDirectory root |> ok
                                            let receipt = admit store root "main"
                                            let! _, estimate = ask store receipt.session

                                            let calls =
                                                store.Calls()
                                                |> ok
                                                |> List.map fst
                                                |> List.filter (fun call ->
                                                    match call.target with
                                                    | CallTarget.Model -> true
                                                    | _ -> false)

                                            let call = calls.Head.id
                                            let view = store.ModelDiagnostics(receipt.session, Some call) |> ok
                                            let saved = Option.get view.dispatch_estimate

                                            Expect.equal
                                                (saved.GetProperty("input").GetProperty("total").GetInt64())
                                                estimate.total
                                                "dispatch estimate matches the actual request"

                                            Expect.equal
                                                (Option.get view.usage).inputTokens
                                                (Some 17L)
                                                "reported usage retained"

                                            Expect.isFalse
                                                view.exact_request_available
                                                "does not claim to reconstruct the wire request"

                                            let other = admit store root "other"

                                            Expect.isError
                                                (store.ModelDiagnostics(other.session, Some call))
                                                "diagnostic lookup is Session scoped"

                                            return receipt.session, call, saved.GetRawText()
                                        }

                                    use store = Store.openDirectory root |> ok
                                    let view = store.ModelDiagnostics(session, Some call) |> ok

                                    Expect.equal
                                        ((Option.get view.dispatch_estimate).GetRawText())
                                        saved
                                        "restart preserves original estimate"

                                    store.Transact(fun tx ->
                                        StoreRecords.execute
                                            tx
                                            "UPDATE observations SET metadata = CAST(json_set(metadata, '$.request_diagnostics', NULL) AS BLOB) WHERE id = @id;"
                                            [ "@id", box (CallId.toText call) ]
                                        |> ignore)
                                    |> ok

                                    return
                                        Expect.isNone
                                            (store.ModelDiagnostics(session, Some call) |> ok).dispatch_estimate
                                            "older records report unavailable"
                                })

                    } ] ]
