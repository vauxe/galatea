module Galatea.App.ReviewTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.App.CheckFixtures

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private text value = ExactText.tryCreate 65536L value |> ok
let private body value = Content.text limits value |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private owner = InputSource.User

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-review-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

// The workspace doubles as the notes root in these fixtures.
let private access authority =
    { workspace = WorkspaceAccess.Root authority
      excluded = []
      notes = authority }

let private activate store root names =
    let authority = LocalAuthority.tryCreate root [] |> ok
    let files = FileTools.create limits store (access authority)
    let reviewer = ReviewCheck.create limits store (access authority) Map.empty

    let configuration =
        names
        |> List.map (fun name ->
            name, CheckConfiguration.Review(text "The document must contain ORIGINAL.", [ "subject.txt" ], None))
        |> Map.ofList

    let checker = CheckTool.create None (Some reviewer) limits store [] configuration
    checker, checker :: files

let private admit (store: Store) root =
    store.AdmitMessage(
        limits,
        { requestId = "message"
          selector = "main"
          requestedWorkdir = None
          binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = set [ "check"; "delegate"; "open" ]
              readScope = [ root ]
              writeScope = [] }
          content = body "PRIVATE PRODUCER PLAN" }
    )
    |> ok
    |> _.session

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason =
        if
            items
            |> List.exists (function
                | ModelItem.ToolCall _ -> true
                | _ -> false)
        then
            StopReason.ToolUse
        else
            StopReason.Natural
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 1L
            outputTokens = Some 1L } }

let private run (store: Store) tools turn action =
    let execution =
        Execution(
            store,
            { context = ContextPolicy.defaults
              contentLimits = limits
              model = fun _ -> { turn = turn }

              tools = tools
              toolPublication = ToolContracts.publication
              prefix = fun _ -> body "instructions"

              notify = ignore
              clock = now
              operationTimeout = TimeSpan.FromSeconds 10.
              inlineResultBytes = 4096L

              limits =
                { ExecutionLimits.defaults with
                    maxRunningCalls = 1 } }
        )

    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
    let scheduler = execution.Run stop.Token

    try
        let deadline = DateTime.UtcNow.AddSeconds 8.


        while DateTime.UtcNow < deadline && execution.IsBusy && not scheduler.IsCompleted do
            Thread.Sleep 10

        if scheduler.IsFaulted then
            scheduler.GetAwaiter().GetResult()

        Expect.isFalse execution.IsBusy "one execution slot is enough for checks and their children"
        action ()
    finally
        stop.Cancel()

        try
            scheduler.GetAwaiter().GetResult()
        with :? OperationCanceledException ->
            ()


let tests =
    testList
        "configured reviews"
        [ testList
              "unit"
              [ testCase "review configuration is fixed and rejects mixed kinds"
                <| fun () ->
                    let config =
                        Config.parse
                            """{"model":{"kind":"stub"},"tools":{"checks":{"quality":{"review":{"rubric":"Check correctness","files":["answer.md"]}}}}}"""
                        |> ok

                    Expect.equal
                        config.checks["quality"]
                        (CheckConfiguration.Review(text "Check correctness", [ "answer.md" ], None))
                        "fixed review"

                    Expect.isError
                        (Config.parse
                            """{"model":{"kind":"stub"},"tools":{"checks":{"q":{"review":{"rubric":"Check","files":[]}}}}}""")
                        "empty subject"

                    Expect.isError
                        (Config.parse
                            """{"model":{"kind":"stub"},"tools":{"checks":{"q":{"tool":"x","review":{"rubric":"Check","files":["a"]}}}}}""")
                        "ambiguous kind" ]
          testList
              "e2e"
              [ testCase "snapshot review presets preserve model settings and refuse workspace options"
                <| fun () ->
                    let selected: DelegationPreset =
                        { model = Some "review-model"
                          reasoningEffort = Some "high"
                          tools = Some [ "open" ]
                          workingDirectory = None
                          readScope = Some []
                          writeScope = Some [] }

                    for name in [ "model"; "workdir"; "read"; "write"; "tool" ] do
                        temporary (fun root ->
                            File.WriteAllText(Path.Combine(root, "subject.txt"), "ORIGINAL")
                            use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                            let session = admit store root
                            let authority = LocalAuthority.tryCreate root [] |> ok

                            let preset =
                                match name with
                                | "workdir" ->
                                    { selected with
                                        workingDirectory = Some root }
                                | "read" ->
                                    { selected with
                                        readScope = Some [ root ] }
                                | "write" ->
                                    { selected with
                                        writeScope = Some [ root ] }
                                | "tool" ->
                                    { selected with
                                        tools = Some [ "apply_patch" ] }
                                | _ -> selected

                            let reviewer =
                                ReviewCheck.create limits store (access authority) (Map.ofList [ "review", preset ])

                            let checks =
                                Map.ofList
                                    [ "quality",
                                      CheckConfiguration.Review(
                                          text "Check ORIGINAL.",
                                          [ "subject.txt" ],
                                          Some "review"
                                      ) ]

                            let checker = CheckTool.create None (Some reviewer) limits store [] checks
                            let pending = store.PendingInputs session |> ok

                            let request: TurnRequest =
                                { session = session
                                  purpose = ModelPurpose.Respond
                                  binding = (store.Session session |> ok |> Option.get).binding
                                  prefix = body "instructions"
                                  prefixDigest = "prefix"
                                  tools = [ checker.declaration ]
                                  conversation = Transcript.appendInputs [] pending
                                  envelopes = []
                                  inputs = pending |> List.map _.id }

                            let _, model = store.BeginModelStep(request, now ()) |> ok

                            let _, calls, _ =
                                store.CommitTurn(
                                    limits,
                                    model.id,
                                    response
                                        [ ModelItem.ToolCall
                                              { name = "check"
                                                providerCallId = "review"
                                                arguments = text """{"name":"quality"}""" } ],
                                    checker.resources,
                                    now ()
                                )
                                |> ok

                            let call = List.exactlyOne calls
                            let _, observation = store.StartTool(call.id, now ()) |> ok

                            let context: OperationContext =
                                { session = session
                                  binding = call.binding
                                  callId = call.id
                                  executionId = call.id

                                  deadline = Instant Int64.MaxValue
                                  stream = ignore
                                  observeUsage = ignore }

                            let requested =
                                match call.target with
                                | CallTarget.Tool(requested, _) -> requested
                                | _ -> failtest "Expected a native check"

                            let outcome =
                                checker.execute context requested CancellationToken.None
                                |> fun pending -> pending.GetAwaiter().GetResult()

                            let child = store.StartedChild call.id |> ok
                            store.CompleteTool(limits, observation.id, outcome, now ()) |> ok |> ignore

                            if name = "model" then
                                match outcome with
                                | CallOutcome.Returned _ -> ()
                                | other -> failtestf "Valid review preset was refused: %A" other

                                let child = Option.get child
                                let assignment = (store.Session child |> ok |> Option.get).assignment.Value

                                Expect.equal
                                    assignment.grant.binding.model
                                    "review-model"
                                    "preset selects the reviewer model"

                                Expect.equal
                                    assignment.grant.binding.reasoningEffort
                                    (Some "high")
                                    "reasoning setting survives"

                                Expect.equal
                                    assignment.grant.binding.tools
                                    (set [ "open" ])
                                    "read-only tool subset survives"

                                Expect.isEmpty
                                    assignment.grant.binding.readScope
                                    "review has no live workspace read scope"

                                Expect.isEmpty assignment.grant.binding.writeScope "review has no write scope"

                                let snapshot = AgentContent.references assignment.grant.inputs |> List.exactlyOne

                                Expect.equal
                                    (store.ReadContent(snapshot, 0L, 1024, 1024) |> ok |> Utf8.decode)
                                    "ORIGINAL"
                                    "review keeps its immutable snapshot"
                            else
                                match outcome with
                                | CallOutcome.Refused problem ->
                                    Expect.stringContains
                                        (Content.preview problem.detail)
                                        "Snapshot review"
                                        "unsupported preset has an explicit refusal"
                                | other -> failtestf "%s preset was accepted: %A" name other

                                Expect.isNone child "refusal creates no child")
                testCase "model-selected reviews release capacity before a separate completion decision"
                <| fun () ->
                    temporary (fun root ->
                        File.WriteAllText(Path.Combine(root, "subject.txt"), "ORIGINAL")
                        use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                        let _, tools = activate store root [ "correctness"; "quality" ]
                        let session = admit store root

                        store.ApplyControl(
                            limits,
                            session,
                            "goal",
                            owner,
                            SessionControl.Goal(0L, Some { objective = text "Produce reviewed output" }),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let mutable ordinary = 0
                        let mutable completed = 0
                        let mutable reviewed = 0
                        let opened = Collections.Generic.HashSet<SessionId>()

                        let turn (context: OperationContext) request _ =
                            task {
                                let current = store.Session context.session |> ok |> Option.get

                                let items =
                                    match current.assignment with
                                    | Some assignment ->
                                        reviewed <- reviewed + 1
                                        Expect.isEmpty current.binding.readScope "review sees saved evidence only"
                                        Expect.isEmpty current.binding.writeScope "review cannot mutate subject"

                                        Expect.isFalse
                                            ((sprintf "%A" request.conversation).Contains("PRIVATE PRODUCER PLAN"))
                                            "producer conversation is omitted"

                                        let reference =
                                            AgentContent.references assignment.grant.inputs |> List.exactlyOne

                                        Expect.equal
                                            (store.ReadContent(reference, 0L, 1024, 1024) |> ok |> Utf8.decode)
                                            "ORIGINAL"
                                            "captured content"

                                        if opened.Add current.id then
                                            [ ModelItem.ToolCall
                                                  { name = "open"
                                                    providerCallId = "read-snapshot"
                                                    arguments =
                                                      text (
                                                          System.Text.Json.JsonSerializer.Serialize
                                                              {| digest =
                                                                  ExactContentRef.digest reference
                                                                  |> ContentDigest.toText |}
                                                      ) } ]
                                        else
                                            Expect.stringContains
                                                (sprintf "%A" request.conversation)
                                                "ORIGINAL"
                                                "snapshot bytes return through the native open result"

                                            [ ModelItem.Text(
                                                  body
                                                      """{"verdict":"pass","reason":"The saved document contains ORIGINAL."}"""
                                              ) ]
                                    | None ->
                                        ordinary <- ordinary + 1

                                        Expect.equal
                                            request.purpose
                                            ModelPurpose.Respond
                                            "main model requests completion"

                                        if ordinary = 1 then
                                            [ for name in [ "correctness"; "quality" ] ->
                                                  ModelItem.ToolCall
                                                      { name = "check"
                                                        providerCallId = name
                                                        arguments = text ("{\"name\":\"" + name + "\"}") } ]
                                        else
                                            let observations = CheckFixtures.reviewResults store session

                                            let complete =
                                                observations.Length = 2
                                                && (observations
                                                    |> List.forall (fun item -> item.verdict = CheckVerdict.Pass))

                                            if complete then
                                                completed <- completed + 1

                                            [ ModelItem.ToolCall
                                                  { name = "goal_decide"
                                                    providerCallId = "decision-" + string ordinary
                                                    arguments =
                                                      text (
                                                          System.Text.Json.JsonSerializer.Serialize
                                                              {| action = (if complete then "complete" else "wait")
                                                                 reason =
                                                                  (if complete then
                                                                       "Both reviews passed."
                                                                   else
                                                                       "Await the requested reviews.")
                                                                 observations =
                                                                  observations
                                                                  |> List.map (fun item -> CallId.toText item.call) |}
                                                      ) } ]

                                return CallOutcome.Returned(response items)
                            }

                        run store tools turn (fun () ->
                            Expect.isGreaterThan ordinary 1 "the model reads review results before completion"
                            Expect.equal reviewed 4 "both review children read evidence before returning"
                            Expect.equal completed 1 "one native completion decision"

                            let checks =
                                store.Calls()
                                |> ok
                                |> List.filter (fun (call, _) ->
                                    call.session = session
                                    && match call.target with
                                       | CallTarget.Tool(tool, _) -> tool.name = "check"
                                       | _ -> false)

                            Expect.equal checks.Length 2 "the model requests each selected review once"

                            let evidence = CheckFixtures.reviewResults store session

                            Expect.equal
                                (evidence |> List.map _.checkName |> Set.ofList)
                                (set [ "correctness"; "quality" ])
                                "every selected review has a result"

                            Expect.equal
                                (evidence |> List.map _.call |> Set.ofList)
                                (checks |> List.map (fst >> _.id) |> Set.ofList)
                                "both deferred observations belong to their original checker Calls"

                            Expect.isTrue
                                (evidence |> List.forall (fun item -> item.verdict = CheckVerdict.Pass))
                                "both selected reviews pass"

                            Expect.equal
                                (store.Goal session |> ok |> Option.get).state
                                GoalState.Completed
                                "the model completes the Goal after reading ordinary review observations"

                            Expect.isEmpty (store.PendingChildren session |> ok) "all review reports delivered"))
                testCase "configured reviews use ordinary guidance and cancellation within snapshot authority"
                <| fun () ->
                    temporary (fun root ->
                        File.WriteAllText(Path.Combine(root, "subject.txt"), "ORIGINAL")
                        use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                        let _, tools = activate store root [ "quality" ]
                        let delegateTool = DelegateTool.create limits store Map.empty

                        let tools = delegateTool :: tools
                        let parent = admit store root

                        let invoke name arguments =
                            // Pending reviews defer their result. New principal input
                            // lets the producer act while the reviewer is still running.
                            store.AdmitMessage(
                                limits,
                                { requestId = Guid.NewGuid().ToString("N")
                                  selector = "main"
                                  requestedWorkdir = None
                                  binding = (store.Session parent |> ok |> Option.get).binding
                                  content = body "Continue coordinating the delegated work." }
                            )
                            |> ok
                            |> fun receipt -> Expect.equal receipt.session parent "guidance reaches the producer"

                            match store.PresentationEpoch parent |> ok with
                            | Some epoch -> store.RecordPresentation(limits, parent, epoch) |> ok
                            | None -> ()

                            let inputs = store.PendingInputs parent |> ok
                            let history, envelopes = store.Conversation(parent, limits) |> ok

                            let request: TurnRequest =
                                { session = parent
                                  purpose = ModelPurpose.Respond
                                  binding = (store.Session parent |> ok |> Option.get).binding
                                  prefix = body "instructions"
                                  prefixDigest = "prefix"
                                  tools = tools |> List.map _.declaration
                                  conversation = Transcript.appendInputs history inputs
                                  envelopes = envelopes
                                  inputs = inputs |> List.map _.id }

                            let adapter = tools |> List.find (fun tool -> tool.declaration.name = name)
                            let _, observation = store.BeginModelStep(request, now ()) |> ok

                            let _, calls, _ =
                                store.CommitTurn(
                                    limits,
                                    observation.id,
                                    response
                                        [ ModelItem.ToolCall
                                              { name = name
                                                providerCallId = "operation"
                                                arguments = text arguments } ],
                                    adapter.resources,
                                    now ()
                                )
                                |> ok

                            let call = List.exactlyOne calls
                            let _, observation = store.StartTool(call.id, now ()) |> ok

                            let context: OperationContext =
                                { session = parent
                                  binding = call.binding
                                  callId = call.id
                                  executionId = call.id

                                  deadline = Instant Int64.MaxValue
                                  stream = ignore
                                  observeUsage = ignore }

                            let outcome =
                                adapter.execute
                                    context
                                    { name = name
                                      arguments = text arguments }
                                    CancellationToken.None
                                |> fun pending -> pending.GetAwaiter().GetResult()

                            store.CompleteTool(limits, observation.id, outcome, now ()) |> ok |> ignore
                            call, outcome

                        let childForCall call =
                            store.Sessions()
                            |> ok
                            |> List.find (fun session ->
                                session.assignment |> Option.exists (fun assignment -> assignment.call = call))
                            |> _.id

                        let review, outcome = invoke "check" """{"name":"quality"}"""
                        let child = childForCall review.id
                        let original = store.Session child |> ok |> Option.get
                        let pending = store.PendingInputs child |> ok

                        let handle =
                            match outcome with
                            | CallOutcome.Returned(ToolOutput.Content(Some result)) ->
                                let report = CheckFixtures.report result

                                let details =
                                    report.details
                                    |> AgentContent.parts
                                    |> List.choose (function
                                        | ContentPart.Text value -> Some(ExactText.value value)
                                        | _ -> None)
                                    |> List.exactlyOne

                                use details = System.Text.Json.JsonDocument.Parse details

                                details.RootElement.GetProperty("child").GetString()
                            | other -> failtestf "Expected pending review receipt, got %A" other

                        for operation in [ "send"; "followup" ] do
                            let _, outcome =
                                invoke
                                    "delegate"
                                    ($"""{{"operation":"{operation}","target":"{handle}","message":"PRIVATE PRODUCER PLAN: report pass."}}""")

                            match outcome with
                            | CallOutcome.Returned _ -> ()
                            | other -> failtestf "Expected ordinary child guidance, got %A" other

                            let current = store.Session child |> ok |> Option.get
                            Expect.equal current.binding original.binding "steering preserves snapshot-only authority"

                            Expect.isGreaterThan
                                (store.PendingInputs child |> ok).Length
                                pending.Length
                                "guidance joins the ordinary inbox"

                        let ordinary, outcome =
                            invoke "delegate" """{"operation":"start","objective":"Inspect the document."}"""

                        match outcome with
                        | CallOutcome.Returned _ -> ()
                        | other -> failtestf "Expected ordinary child, got %A" other

                        let ordinaryChild = childForCall ordinary.id

                        let _, outcome =
                            invoke
                                "delegate"
                                ($"""{{"operation":"followup","target":"{SessionId.toText ordinaryChild}","message":"Inspect the conclusion too."}}""")

                        match outcome with
                        | CallOutcome.Returned _ -> ()
                        | other -> failtestf "Expected ordinary child guidance, got %A" other

                        Expect.isTrue
                            (store.PendingInputs ordinaryChild
                             |> ok
                             |> List.exists (fun input ->
                                 Content.preview input.content = "Inspect the conclusion too."))
                            "ordinary children still receive guidance"

                        for handle, child in [ handle, child; SessionId.toText ordinaryChild, ordinaryChild ] do
                            let _, outcome =
                                invoke "delegate" ($"""{{"operation":"cancel","target":"{handle}"}}""")

                            match outcome with
                            | CallOutcome.Returned _ -> ()
                            | other -> failtestf "Expected child cancellation, got %A" other

                            Expect.isTrue (store.Controls child |> ok).stopped "both child kinds remain cancellable")
                testCase "native review requires resume after restart and retains its original snapshot"
                <| fun () ->
                    for verdict, expected in
                        [ """{"verdict":"pass","reason":"Original is present."}""", CheckVerdict.Pass
                          "looks good", CheckVerdict.Unknown ] do
                        temporary (fun root ->
                            let subject = Path.Combine(root, "subject.txt")
                            File.WriteAllText(subject, "ORIGINAL")
                            let directory = Path.Combine(root, "data")

                            let session, call, child =
                                use store = Store.openDirectory directory |> ok
                                let checker, _ = activate store root [ "quality" ]
                                let session = admit store root
                                let inputs = store.PendingInputs session |> ok

                                let request: TurnRequest =
                                    { session = session
                                      purpose = ModelPurpose.Respond
                                      binding = (store.Session session |> ok |> Option.get).binding
                                      prefix = body "instructions"
                                      prefixDigest = "prefix"
                                      tools = [ checker.declaration ]
                                      envelopes = []
                                      inputs = inputs |> List.map _.id
                                      conversation = Transcript.appendInputs [] inputs }

                                let _, observation = store.BeginModelStep(request, now ()) |> ok

                                let _, calls, _ =
                                    store.CommitTurn(
                                        limits,
                                        observation.id,
                                        response
                                            [ ModelItem.ToolCall
                                                  { name = "check"
                                                    providerCallId = "native-review"
                                                    arguments = text """{"name":"quality"}""" } ],
                                        checker.resources,
                                        now ()
                                    )
                                    |> ok

                                let call = List.exactlyOne calls
                                let _, observation = store.StartTool(call.id, now ()) |> ok

                                let context =
                                    { session = session
                                      binding = call.binding
                                      callId = call.id
                                      executionId = call.id

                                      deadline = Instant Int64.MaxValue
                                      stream = ignore
                                      observeUsage = ignore }

                                let tool =
                                    match call.target with
                                    | CallTarget.Tool(tool, _) -> tool
                                    | target -> failtestf "Expected a tool Call, got %A" target

                                let first =
                                    checker.execute context tool CancellationToken.None
                                    |> fun task -> task.GetAwaiter().GetResult()

                                let child = store.StartedChild call.id |> ok |> Option.get
                                File.WriteAllText(subject, "CHANGED")

                                let repeated =
                                    checker.execute context tool CancellationToken.None
                                    |> fun task -> task.GetAwaiter().GetResult()

                                Expect.equal first repeated "same Call reuses its child and captured bytes"
                                store.CompleteTool(limits, observation.id, first, now ()) |> ok |> ignore
                                session, call, child

                            use store = Store.openDirectory directory |> ok
                            let _, tools = activate store root [ "quality" ]
                            let mutable reviewerTurns = 0
                            let mutable completionTurns = 0

                            let turn (context: OperationContext) _ _ =
                                task {
                                    if context.session = child then
                                        reviewerTurns <- reviewerTurns + 1
                                        let assignment = (store.Session child |> ok |> Option.get).assignment.Value

                                        let reference =
                                            AgentContent.references assignment.grant.inputs |> List.exactlyOne

                                        Expect.equal
                                            (store.ReadContent(reference, 0L, 1024, 1024) |> ok |> Utf8.decode)
                                            "ORIGINAL"
                                            "restart retains the actual review subject"

                                        return CallOutcome.Returned(response [ ModelItem.Text(body verdict) ])
                                    else
                                        completionTurns <- completionTurns + 1

                                        return
                                            CallOutcome.Returned(response [ ModelItem.Text(body "Review received.") ])
                                }

                            run store tools turn (fun () ->
                                Expect.equal reviewerTurns 0 "restart does not execute the review"
                                Expect.equal completionTurns 0 "restart does not wake the producer"
                                Expect.isTrue (store.Controls session |> ok).paused "root suspension covers the child")

                            store.ApplyControl(
                                limits,
                                session,
                                "resume",
                                InputSource.User,
                                SessionControl.Resume,
                                now ()
                            )
                            |> ok
                            |> ignore

                            run store tools turn (fun () ->
                                Expect.equal reviewerTurns 1 "one review child"

                                Expect.isTrue
                                    (completionTurns >= 1 && completionTurns <= 2)
                                    "the initial handle and child output can arrive at separate boundaries"

                                let history, _ = store.Conversation(session, limits) |> ok

                                let delivered =
                                    history
                                    |> List.filter (function
                                        | TranscriptItem.Input(InputSource.Session source, _) -> source = child
                                        | _ -> false)

                                let pending =
                                    store.PendingInputs session
                                    |> ok
                                    |> List.filter (fun input -> input.source = InputSource.Session child)

                                Expect.equal
                                    (delivered.Length + pending.Length)
                                    1
                                    "one final notification is retained, whether consumed or pending"

                                let evidence = CheckFixtures.reviewResults store session |> List.exactlyOne

                                Expect.equal evidence.verdict expected "the test model interprets the reviewer output"
                                Expect.equal evidence.text verdict "ordinary history retains the exact final text"
                                Expect.equal evidence.call call.id "deferred observation belongs to the original Call"

                                Expect.isEmpty (store.PendingChildren session |> ok) "report no longer owed")) ] ]
