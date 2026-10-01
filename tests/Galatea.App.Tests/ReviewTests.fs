module Galatea.App.ReviewTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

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

let private owner =
    { principal = "owner"
      channel = "test"
      origin = InputOrigin.Principal }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-review-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private activate store root names =
    let authority = LocalAuthority.tryCreate root [] |> ok
    let files = FileTools.create limits store [ authority ] None
    let reviewer = ReviewCheck.create limits store [ authority ] None Map.empty

    let configuration =
        names
        |> List.map (fun name ->
            name, CheckConfiguration.Review(text "The document must contain ORIGINAL.", [ "subject.txt" ], None))
        |> Map.ofList

    store.ConfigureChecks(Set.ofList names)
    let checker = CheckTool.create None (Some reviewer) limits store [] configuration
    checker, checker :: files

let private admit (store: Store) root =
    store.AdmitMessage(
        limits,
        { requestId = "message"
          selector = "main"
          source = owner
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
              model = fun _ -> { adapter = "model"; turn = turn }
              compactionModel = None
              tools = tools
              toolPublication = BuiltinTools.publication
              prefix = fun _ -> body "instructions"
              presentation = (fun _ -> None)
              reply = (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
              notify = ignore
              clock = now
              attemptTimeout = TimeSpan.FromSeconds 10.
              inlineResultBytes = 4096L
              resultWindow = TimeSpan.Zero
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

        execution.Drain().GetAwaiter().GetResult()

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
                        { isolated = false
                          model = Some "review-model"
                          reasoningEffort = Some "high"
                          tools = Some [ "open" ]
                          workingDirectory = None
                          readScope = Some []
                          writeScope = Some [] }

                    for name in [ "model"; "isolated"; "workdir"; "read"; "write"; "tool" ] do
                        temporary (fun root ->
                            File.WriteAllText(Path.Combine(root, "subject.txt"), "ORIGINAL")
                            use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                            let session = admit store root
                            let authority = LocalAuthority.tryCreate root [] |> ok

                            let preset =
                                match name with
                                | "isolated" -> { selected with isolated = true }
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
                                ReviewCheck.create limits store [ authority ] None (Map.ofList [ "review", preset ])

                            let checks =
                                Map.ofList
                                    [ "quality",
                                      CheckConfiguration.Review(
                                          text "Check ORIGINAL.",
                                          [ "subject.txt" ],
                                          Some "review"
                                      ) ]

                            store.ConfigureChecks(set [ "quality" ])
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

                            let _, model = store.ClaimTurn(request, "model", now ()) |> ok

                            let _, calls =
                                store.CommitTurn(
                                    limits,
                                    model.id,
                                    response
                                        [ ModelItem.ToolCall
                                              { name = "check"
                                                providerCallId = "review"
                                                arguments = text """{"name":"quality"}""" } ],
                                    checker.bind,
                                    now ()
                                )
                                |> ok

                            let call = List.exactlyOne calls
                            let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok

                            let context: AttemptContext =
                                { session = session
                                  binding = call.binding
                                  callId = call.id
                                  attemptId = attempt.id
                                  kind = attempt.kind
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
                            store.CompleteCall(limits, attempt.id, outcome, now ()) |> ok |> ignore

                            if name = "model" then
                                match outcome with
                                | CallOutcome.Returned _ -> ()
                                | other -> failtestf "Valid review preset was refused: %A" other

                                let child = Option.get child
                                let assignment = (store.Session child |> ok |> Option.get).assignment.Value

                                Expect.equal
                                    assignment.brief.binding.model
                                    "review-model"
                                    "preset selects the reviewer model"

                                Expect.equal
                                    assignment.brief.binding.reasoningEffort
                                    (Some "high")
                                    "reasoning setting survives"

                                Expect.equal
                                    assignment.brief.binding.tools
                                    (set [ "open" ])
                                    "read-only tool subset survives"

                                Expect.isEmpty
                                    assignment.brief.binding.readScope
                                    "review has no live workspace read scope"

                                Expect.isEmpty assignment.brief.binding.writeScope "review has no write scope"

                                let snapshot = AgentContent.references assignment.brief.inputs |> List.exactlyOne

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
                testCase "native required reviews release capacity and return evidence to the main model"
                <| fun () ->
                    temporary (fun root ->
                        File.WriteAllText(Path.Combine(root, "subject.txt"), "ORIGINAL")
                        use store = Store.openDirectory (Path.Combine(root, "data")) |> ok
                        let checker, tools = activate store root [ "correctness"; "quality" ]
                        let session = admit store root

                        store.ApplyControl(
                            limits,
                            session,
                            "goal",
                            owner,
                            SessionControl.Goal(
                                Some
                                    { objective = text "Produce reviewed output"
                                      requiredChecks = set [ "correctness"; "quality" ]
                                      deadline = None }
                            ),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let mutable ordinary = 0
                        let mutable completed = 0
                        let mutable checksRequested = false
                        let mutable reviewed = 0
                        let opened = Collections.Generic.HashSet<SessionId>()

                        let turn (context: AttemptContext) request _ =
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
                                            AgentContent.references assignment.brief.inputs |> List.exactlyOne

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
                                            "main model reads review evidence"

                                        if not checksRequested then
                                            checksRequested <- true

                                            [ for name in [ "correctness"; "quality" ] do
                                                  yield
                                                      ModelItem.ToolCall
                                                          { name = "check"
                                                            providerCallId = name
                                                            arguments =
                                                              text (
                                                                  System.Text.Json.JsonSerializer.Serialize
                                                                      {| name = name |}
                                                              ) } ]
                                        else
                                            let evidence =
                                                store.Transact(fun transaction ->
                                                    GoalSnapshots.evidence transaction session checker.bind)
                                                |> ok

                                            let decision =
                                                if
                                                    evidence.Length = 2
                                                    && (evidence
                                                        |> List.forall (fun item -> item.verdict = CheckVerdict.Pass))
                                                then
                                                    completed <- completed + 1

                                                    Expect.stringContains
                                                        (sprintf "%A" request.conversation)
                                                        "pass"
                                                        "review receipts reach the main model"

                                                    System.Text.Json.JsonSerializer.Serialize
                                                        {| action = "complete"
                                                           reason = "Both snapshots passed."
                                                           versions =
                                                            evidence
                                                            |> List.map (fun item ->
                                                                item.requirement,
                                                                ContentDigest.toText item.version.Value)
                                                            |> Map.ofList
                                                           evidence =
                                                            evidence |> List.map (fun item -> CallId.toText item.call)
                                                           progress =
                                                            evidence |> List.map (fun item -> CallId.toText item.call)
                                                           relevant = ([]: string list) |}
                                                else
                                                    let pending =
                                                        store.Calls()
                                                        |> ok
                                                        |> List.choose (fun (call, state) ->
                                                            match call.target with
                                                            | CallTarget.Tool(tool, _) when
                                                                call.session = session && tool.name = "check"
                                                                ->
                                                                let deferred =
                                                                    store.DeferredResults session
                                                                    |> ok
                                                                    |> List.exists (fun item ->
                                                                        item.call = CallId.toText call.id)

                                                                if state <> "settled" || deferred then
                                                                    Some(CallId.toText call.id)
                                                                else
                                                                    None
                                                            | _ -> None)

                                                    Expect.isNonEmpty pending "incomplete reviews remain pending"

                                                    System.Text.Json.JsonSerializer.Serialize
                                                        {| action = "wait"
                                                           reason = "Review children are still working."
                                                           next = "Both final review receipts."
                                                           progress = ([]: string list)
                                                           relevant = pending |}

                                            [ ModelItem.ToolCall
                                                  { name = "goal_decide"
                                                    providerCallId = "review-decision"
                                                    arguments = text decision } ]

                                return CallOutcome.Returned(response items)
                            }

                        run store tools turn (fun () ->
                            Expect.isGreaterThanOrEqual
                                ordinary
                                2
                                "main model requests checks and reads their results"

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

                            Expect.equal checks.Length 2 "each required review is requested once"

                            Expect.equal
                                (store.Goal session |> ok |> Option.get).state
                                GoalState.Completed
                                "deferred evidence completes the goal"

                            Expect.isEmpty (store.DeferredResults session |> ok) "all review reports delivered"))
                testCase "native review survives restart on its original snapshot and rejects malformed verdicts"
                <| fun () ->
                    for verdict, expected in
                        [ """{"verdict":"pass","reason":"Original is present."}""", CheckVerdict.Pass
                          "looks good", CheckVerdict.Unknown ] do
                        temporary (fun root ->
                            let subject = Path.Combine(root, "subject.txt")
                            File.WriteAllText(subject, "ORIGINAL")
                            let directory = Path.Combine(root, "data")

                            let session, call, child, version =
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

                                let _, attempt = store.ClaimTurn(request, "model", now ()) |> ok

                                let _, calls =
                                    store.CommitTurn(
                                        limits,
                                        attempt.id,
                                        response
                                            [ ModelItem.ToolCall
                                                  { name = "check"
                                                    providerCallId = "native-review"
                                                    arguments = text """{"name":"quality"}""" } ],
                                        checker.bind,
                                        now ()
                                    )
                                    |> ok

                                let call = List.exactlyOne calls
                                let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok

                                let context =
                                    { session = session
                                      binding = call.binding
                                      callId = call.id
                                      attemptId = attempt.id
                                      kind = attempt.kind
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
                                store.CompleteCall(limits, attempt.id, first, now ()) |> ok |> ignore
                                let assignment = (store.Session child |> ok |> Option.get).assignment.Value
                                session, call, child, assignment.review.Value.version

                            use store = Store.openDirectory directory |> ok
                            let _, tools = activate store root [ "quality" ]
                            let mutable reviewerTurns = 0
                            let mutable completionTurns = 0

                            let turn (context: AttemptContext) _ _ =
                                task {
                                    if context.session = child then
                                        reviewerTurns <- reviewerTurns + 1
                                        let assignment = (store.Session child |> ok |> Option.get).assignment.Value

                                        let reference =
                                            AgentContent.references assignment.brief.inputs |> List.exactlyOne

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
                                Expect.equal reviewerTurns 1 "one review child"
                                Expect.equal completionTurns 1 "native deferred completion wakes the producer once"

                                let evidence =
                                    store.CheckEvidence(session, call.adapterFingerprint, version)
                                    |> ok
                                    |> List.exactlyOne

                                Expect.equal evidence.verdict expected "final verdict supersedes the initial unknown"
                                Expect.equal evidence.call call.id "deferred observation belongs to the original Call"
                                Expect.isEmpty (store.DeferredResults session |> ok) "report no longer owed")) ] ]
