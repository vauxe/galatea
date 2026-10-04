module Galatea.App.CheckTests

open System
open System.IO
open System.Text.Json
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
    { maxParts = 16
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private text value = ExactText.tryCreate 65536L value |> ok
let private body value = Content.text limits value |> ok

let private version = ContentDigest.compute (Utf8.encode "checked artifact")

let private receipt verdict =
    JsonSerializer.Serialize
        {| verdict = verdict
           version = ContentDigest.toText version |}
    |> body

let private configuration =
    Map.ofList [ "tests", CheckConfiguration.Tool("verify", text """{"suite":"fixed"}""") ]

let private native =
    { name = "check"
      providerCallId = "native"
      arguments = text """{"name":"tests"}""" }

let private call = ToolRequest.ofNative native

let private checker write policy execute =
    { declaration = BuiltinTools.declaration "verify" "Configured checker" "{}"
      isAvailable = fun session -> not write || ToolAdapter.writable session.binding
      bind = ToolAdapter.binding "checker:v1" policy (fun _ _ -> Ok(Some "fixture"))
      reconcile = None
      execute = execute }

let private fixture action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-check-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory root |> ok
        store.ConfigureChecks(set [ "tests" ])

        let binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = set [ "check"; "verify" ]
              readScope = [ root ]
              writeScope = [ root ] }

        let source =
            { principal = "owner"
              channel = "test"
              origin = InputOrigin.Principal }

        let admitted =
            store.AdmitMessage(
                limits,
                { requestId = "task"
                  selector = "main"
                  requestedWorkdir = None
                  source = source
                  binding = binding
                  content = body "Check the artifact." }
            )
            |> ok

        let context =
            { session = admitted.session
              binding = binding
              callId = CallId.derive [ "check-fixture" ] |> ok
              attemptId = AttemptId.derive [ "check-attempt" ] |> ok
              kind = AttemptKind.Execute
              deadline = Instant Int64.MaxValue
              stream = ignore
              observeUsage = ignore }

        action store source context
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private decodeResult =
    function
    | CallOutcome.Returned(Some content) -> CheckResults.decode limits content
    | outcome -> failtestf "Expected returned check content, got %A" outcome

let private result tool context =
    tool.execute context call CancellationToken.None
    |> fun task -> task.GetAwaiter().GetResult()
    |> decodeResult

let tests =
    testList
        "checks"
        [ testList
              "unit"
              [ testCase "configuration fixes checker arguments and rejects ambiguous entries"
                <| fun () ->
                    let config =
                        Config.parse
                            """{"model":{"kind":"stub"},"tools":{"checks":{"tests":{"tool":"ci_verify","arguments":{"suite":"unit"}}}}}"""
                        |> ok

                    match config.checks["tests"] with
                    | CheckConfiguration.Tool(name, _) -> Expect.equal name "ci_verify" "configured target"
                    | _ -> failtest "Expected tool check"

                    for entry in
                        [ """{"tool":"ci_verify"}"""
                          """{"tool":"ci_verify","arguments":[]}"""
                          """{"tool":"ci_verify","arguments":{},"verdict":"pass"}""" ] do
                        Expect.isError
                            (Config.parse (
                                "{\"model\":{\"kind\":\"stub\"},\"tools\":{\"checks\":{\"tests\":"
                                + entry
                                + "}}}"
                            ))
                            "invalid check refused" ]
          testList
              "integration"
              [ testCase "selection freezes each checker policy and refuses argument replacement"
                <| fun () ->
                    fixture (fun store _ context ->
                        let repeatable =
                            checker false ReplayPolicy.Repeatable (fun _ _ _ -> failtest "binding does not execute")

                        let oneShot =
                            { repeatable with
                                declaration = BuiltinTools.declaration "publish-test" "test" "{}"
                                bind =
                                    ToolAdapter.binding "other" ReplayPolicy.AtMostOnce (fun _ _ ->
                                        Ok(Some "other-resource")) }

                        let config =
                            configuration
                            |> Map.add "other" (CheckConfiguration.Tool("publish-test", text "{}"))

                        let tool = CheckTool.create None None limits store [ repeatable; oneShot ] config
                        let _, policy, key = tool.bind context.callId call |> ok

                        Expect.equal
                            (policy, key)
                            (ReplayPolicy.Repeatable, Some "fixture")
                            "selected policy and resource"

                        let _, policy, key =
                            tool.bind
                                context.callId
                                { call with
                                    arguments = text """{"name":"other"}""" }
                            |> ok

                        Expect.equal
                            (policy, key)
                            (ReplayPolicy.AtMostOnce, Some "other-resource")
                            "other check has independent conditions"

                        Expect.isError
                            (tool.bind
                                context.callId
                                { call with
                                    arguments = text """{"name":"tests","arguments":{}}""" })
                            "caller cannot alter configured command"

                        Expect.isError
                            (tool.bind
                                context.callId
                                { call with
                                    arguments = text """{"name":"missing"}""" })
                            "unknown requirement refused"

                        let changed =
                            CheckTool.create
                                None
                                None
                                limits
                                store
                                [ repeatable ]
                                (configuration |> Map.add "tests" (CheckConfiguration.Tool("verify", text "{}")))

                        Expect.notEqual
                            (changed.bind context.callId call)
                            (tool.bind context.callId call)
                            "configuration change invalidates old binding")
                testCase "invalid missing and ambiguous receipts remain unknown"
                <| fun () ->
                    fixture (fun store _ context ->
                        let multiple =
                            AgentContent.tryCreate
                                limits
                                [ ContentPart.Text(text (Content.preview (receipt "pass")))
                                  ContentPart.Text(text (Content.preview (receipt "fail"))) ]
                            |> ok

                        for returned in
                            [ None
                              Some(body "completed")
                              Some(body """{"verdict":"pass"}""")
                              Some multiple
                              Some(body """{"verdict":"pass","verdict":"fail"}""") ] do
                            let adapter =
                                checker false ReplayPolicy.Repeatable (fun _ _ _ ->
                                    Task.FromResult(CallOutcome.Returned returned))

                            let report =
                                result (CheckTool.create None None limits store [ adapter ] configuration) context

                            Expect.equal report.verdict CheckVerdict.Unknown "no invented pass"
                            Expect.isNone report.version "no invented input version")
                testCase "equivalent MCP text and structured receipts describe one observation"
                <| fun () ->
                    fixture (fun store _ context ->
                        let parts = AgentContent.parts (receipt "pass")
                        let returned = AgentContent.tryCreate limits (parts @ parts) |> ok

                        let adapter =
                            checker false ReplayPolicy.Repeatable (fun _ _ _ ->
                                Task.FromResult(CallOutcome.Returned(Some returned)))

                        let report =
                            result (CheckTool.create None None limits store [ adapter ] configuration) context

                        Expect.equal report.verdict CheckVerdict.Pass "equivalent representations are unambiguous"
                        Expect.equal report.version (Some version) "same checked version")
                testCase "large check details retain exact bytes and referenced evidence"
                <| fun () ->
                    fixture (fun store _ context ->
                        let reference =
                            store.RetainContent(4096L, "text/plain", None, Utf8.encode "evidence file")
                            |> ok

                        let detail = text (String('x', 65400))

                        let returned =
                            AgentContent.tryCreate
                                limits
                                [ ContentPart.Text(text (Content.preview (receipt "pass")))
                                  ContentPart.Text detail
                                  ContentPart.Reference reference ]
                            |> ok

                        let adapter =
                            checker false ReplayPolicy.Repeatable (fun _ _ _ ->
                                Task.FromResult(CallOutcome.Returned(Some returned)))

                        let report =
                            result (CheckTool.create None None limits store [ adapter ] configuration) context

                        Expect.equal report.verdict CheckVerdict.Pass "large details do not erase a valid check"

                        Expect.isTrue
                            (AgentContent.references report.details |> List.contains reference)
                            "original evidence remains protected by the receipt"

                        let packed =
                            AgentContent.references report.details
                            |> List.find (fun item -> item <> reference)

                        let bytes =
                            store.ReadContent(packed, 0L, int (ExactContentRef.byteLength packed), 1048576)
                            |> ok

                        Expect.equal (Utf8.decode bytes) (Json.serialize returned) "exact original content retained")
                testCase "a check cannot bypass current or admitted tool and write authority"
                <| fun () ->
                    fixture (fun store source context ->
                        let adapter =
                            checker true ReplayPolicy.AtMostOnce (fun _ _ _ ->
                                failtest "unauthorized checker executed")

                        let tool = CheckTool.create None None limits store [ adapter ] configuration

                        for binding in
                            [ { context.binding with
                                  tools = set [ "check" ] }
                              { context.binding with writeScope = [] } ] do
                            let outcome =
                                tool.execute { context with binding = binding } call CancellationToken.None
                                |> fun task -> task.GetAwaiter().GetResult()

                            match outcome with
                            | CallOutcome.Refused _ -> ()
                            | _ -> failtest "admitted authority ignored"

                        store.ApplyControl(
                            limits,
                            context.session,
                            "narrow",
                            source,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    writeScope = Some [] },
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        let outcome =
                            tool.execute context call CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()

                        match outcome with
                        | CallOutcome.Refused _ -> ()
                        | _ -> failtest "current authority ignored")
                testCase "reconciliation preserves the original check identity and does not repeat execution"
                <| fun () ->
                    fixture (fun store _ context ->
                        let adapter =
                            { checker false ReplayPolicy.AtMostOnce (fun _ _ _ -> failtest "action executed again") with
                                reconcile =
                                    Some(fun actual request _ ->
                                        Expect.equal actual.callId context.callId "same action identity"
                                        Expect.equal request.name "verify" "selected checker"

                                        Expect.equal
                                            request.arguments
                                            (text """{"suite":"fixed"}""")
                                            "same configured arguments"

                                        Task.FromResult(CallOutcome.Returned(Some(receipt "pass")))) }

                        let tool = CheckTool.create None None limits store [ adapter ] configuration
                        let reconcile = tool.reconcile |> Option.get

                        let result =
                            reconcile
                                { context with
                                    kind = AttemptKind.Reconcile }
                                call
                                CancellationToken.None
                            |> fun task -> task.GetAwaiter().GetResult()
                            |> decodeResult

                        Expect.equal result.verdict CheckVerdict.Pass "confirmed result") ]
          testList
              "e2e"
              [ testCase "a native check commits its exact evidence and returns to the model"
                <| fun () ->
                    fixture (fun store _ context ->
                        let adapter =
                            checker false ReplayPolicy.Repeatable (fun actual request _ ->
                                Expect.equal request.arguments (text """{"suite":"fixed"}""") "fixed arguments"

                                Expect.isTrue
                                    (store.Calls()
                                     |> ok
                                     |> List.exists (fun (call, state) ->
                                         call.id = actual.callId && state = "running"))
                                    "intent precedes execution"

                                Task.FromResult(CallOutcome.Returned(Some(receipt "pass"))))

                        let tool = CheckTool.create None None limits store [ adapter ] configuration
                        let mutable turns = 0

                        let model =
                            { adapter = "test"
                              turn =
                                fun _ request _ ->
                                    turns <- turns + 1

                                    if turns = 2 then
                                        Expect.isTrue
                                            (request.conversation
                                             |> List.exists (function
                                                 | TranscriptItem.ToolResult("native", content) ->
                                                     try
                                                         (CheckResults.decode limits content).verdict = CheckVerdict.Pass
                                                     with _ ->
                                                         false
                                                 | TranscriptItem.Input(_, content) ->
                                                     try
                                                         (CheckResults.decode limits content).verdict = CheckVerdict.Pass
                                                     with _ ->
                                                         false
                                                 | _ -> false))
                                            "native result reaches the next model request"

                                    Task.FromResult(
                                        CallOutcome.Returned
                                            { items = if turns = 1 then [ ModelItem.ToolCall native ] else []
                                              visibleReasoning = None
                                              stopReason = if turns = 1 then StopReason.ToolUse else StopReason.Natural
                                              envelope = None
                                              usage = ModelUsage.unknown }
                                    ) }

                        let execution =
                            Execution(
                                store,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model = fun _ -> model
                                  compactionModel = None
                                  tools = [ tool; adapter ]
                                  toolPublication = BuiltinTools.publication
                                  prefix = fun _ -> body "instructions"
                                  presentation = fun _ -> None
                                  reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
                                  notify = ignore
                                  clock = fun () -> Instant 1000L
                                  attemptTimeout = TimeSpan.FromSeconds 3.
                                  inlineResultBytes = 4096L
                                  resultWindow = TimeSpan.Zero
                                  limits = ExecutionLimits.defaults }
                            )

                        execution.RunUntilIdle(context.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal turns 2 "one check and one result turn"

                        let recorded =
                            store.Calls()
                            |> ok
                            |> List.map fst
                            |> List.find (fun recorded -> recorded.target = CallTarget.nativeTool native)

                        let evidence =
                            store.GoalDecisionContext(context.session, tool.bind) |> ok |> List.exactlyOne

                        Expect.equal evidence.call recorded.id "evidence belongs to the committed check"
                        Expect.equal evidence.verdict CheckVerdict.Pass "only exact version passes"
                        Expect.equal evidence.version (Some version) "the checker records its exact input version") ] ]
