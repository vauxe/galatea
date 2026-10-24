module Galatea.App.CheckTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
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

let private receipt verdict =
    JsonSerializer.Serialize {| verdict = verdict |} |> body

let private configuration =
    Map.ofList [ "tests", CheckConfiguration.Tool("verify", text """{"suite":"fixed"}""") ]

let private native =
    { name = "check"
      providerCallId = "native"
      arguments = text """{"name":"tests"}""" }

let private call = ToolRequest.ofNative native

let private checker write execute =
    { declaration = ToolContracts.declaration "verify" "Configured checker" "{}"
      isAvailable = fun session -> not write || ToolAdapter.writable session.binding
      resourceKey = (fun _ _ -> Ok(Some "fixture"))

      execute = execute }

let private fixture action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-check-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory root |> ok

        let binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = set [ "check"; "verify" ]
              readScope = [ root ]
              writeScope = [ root ] }

        let source = InputSource.User

        let admitted =
            store.AdmitMessage(
                limits,
                { requestId = "task"
                  selector = "main"
                  requestedWorkdir = None
                  binding = binding
                  content = body "Check the artifact." }
            )
            |> ok

        let context =
            { session = admitted.session
              binding = binding
              callId = CallId.derive [ "check-fixture" ] |> ok


              deadline = Instant Int64.MaxValue
              stream = ignore
              observeUsage = ignore }

        action store source context
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private decodeResult =
    function
    | CallOutcome.Returned(ToolOutput.Content body) -> body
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
              [ testCase "configured checks select their resource and refuse argument replacement"
                <| fun () ->
                    fixture (fun store _ context ->
                        let firstCheck = checker false (fun _ _ _ -> failtest "binding does not execute")

                        let otherCheck =
                            { firstCheck with
                                declaration = ToolContracts.declaration "publish-test" "test" "{}"
                                resourceKey = (fun _ _ -> Ok(Some "other-resource")) }

                        let config =
                            configuration
                            |> Map.add "other" (CheckConfiguration.Tool("publish-test", text "{}"))

                        let tool = CheckTool.create None None limits store [ firstCheck; otherCheck ] config
                        let key = tool.resourceKey context.callId call |> ok

                        Expect.equal key (Some "fixture") "selected resource"

                        let key =
                            tool.resourceKey
                                context.callId
                                { call with
                                    arguments = text """{"name":"other"}""" }
                            |> ok

                        Expect.equal key (Some "other-resource") "other check has independent conditions"

                        Expect.isError
                            (tool.resourceKey
                                context.callId
                                { call with
                                    arguments = text """{"name":"tests","arguments":{}}""" })
                            "caller cannot alter configured command"

                        Expect.isError
                            (tool.resourceKey
                                context.callId
                                { call with
                                    arguments = text """{"name":"missing"}""" })
                            "unknown requirement refused")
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
                              Some multiple
                              Some(body """{"verdict":"pass","verdict":"fail"}""") ] do
                            let adapter =
                                checker false (fun _ _ _ ->
                                    Task.FromResult(CallOutcome.Returned(ToolOutput.Content returned)))

                            let observed =
                                result (CheckTool.create None None limits store [ adapter ] configuration) context

                            Expect.equal observed returned "configured aliases preserve the underlying observation")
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
                            checker false (fun _ _ _ ->
                                Task.FromResult(CallOutcome.Returned(ToolOutput.Content(Some returned))))

                        let report =
                            result (CheckTool.create None None limits store [ adapter ] configuration) context


                        Expect.isTrue
                            (AgentContent.references report.Value |> List.contains reference)
                            "original evidence remains protected by the receipt"

                        Expect.equal
                            report.Value
                            returned
                            "the adapter preserves exact details for Runtime presentation")
                testCase "a check cannot bypass current or admitted tool and write authority"
                <| fun () ->
                    fixture (fun store source context ->
                        let adapter = checker true (fun _ _ _ -> failtest "unauthorized checker executed")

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
                        | _ -> failtest "current authority ignored") ]
          testList
              "e2e"
              [ testCase "a native check commits its exact evidence and returns to the model"
                <| fun () ->
                    fixture (fun store _ context ->
                        let adapter =
                            checker false (fun actual request _ ->
                                Expect.equal request.arguments (text """{"suite":"fixed"}""") "fixed arguments"

                                Expect.isTrue
                                    (store.Calls()
                                     |> ok
                                     |> List.exists (fun (call, state) ->
                                         call.id = actual.callId && state = "running"))
                                    "intent precedes execution"

                                Task.FromResult(CallOutcome.Returned(ToolOutput.Content(Some(receipt "pass")))))

                        let tool = CheckTool.create None None limits store [ adapter ] configuration
                        let mutable turns = 0

                        let model =
                            { turn =
                                fun _ request _ ->
                                    turns <- turns + 1

                                    if turns = 2 then
                                        Expect.isTrue
                                            (request.conversation
                                             |> List.exists (function
                                                 | TranscriptItem.ToolResult("native", content) ->
                                                     try
                                                         match AgentContent.parts content with
                                                         | ContentPart.Text header :: _ ->
                                                             use parsed = JsonDocument.Parse(ExactText.value header)
                                                             parsed.RootElement.GetProperty("verdict").GetString() = "pass"
                                                         | _ -> false
                                                     with _ ->
                                                         false
                                                 | TranscriptItem.Input(_, content) ->
                                                     try
                                                         match AgentContent.parts content with
                                                         | ContentPart.Text header :: _ ->
                                                             use parsed = JsonDocument.Parse(ExactText.value header)
                                                             parsed.RootElement.GetProperty("verdict").GetString() = "pass"
                                                         | _ -> false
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

                                  tools = [ tool; adapter ]
                                  toolPublication = ToolContracts.publication
                                  prefix = fun _ -> body "instructions"

                                  notify = ignore
                                  clock = fun () -> Instant 1000L
                                  operationTimeout = TimeSpan.FromSeconds 3.
                                  inlineResultBytes = 4096L

                                  limits = ExecutionLimits.defaults }
                            )

                        execution.RunUntilIdle(context.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal turns 2 "one check and one result turn"

                        let recorded =
                            store.Calls()
                            |> ok
                            |> List.map fst
                            |> List.find (fun recorded -> recorded.target = CallTarget.nativeTool native)

                        let saved =
                            store.Observations()
                            |> ok
                            |> List.find (fun observation -> observation.id = recorded.id)

                        match saved.outcome with
                        | Some(CallOutcome.Returned(InvocationOutput.Tool(ToolOutput.Content(Some body)))) ->
                            Expect.equal body (receipt "pass") "ordinary stored content retains the check receipt"
                        | other -> failtestf "Missing check content: %A" other) ] ]
