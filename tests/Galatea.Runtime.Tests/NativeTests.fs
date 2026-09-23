module Galatea.Runtime.NativeTests

open System
open System.IO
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
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private body value = Content.text limits value |> ok
let private exact value = ExactText.tryCreate 4096L value |> ok

let private binding directory =
    { model = "scripted"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = directory
      tools = set [ "sum" ]
      readScope = []
      writeScope = [] }

let private admission directory id text =
    { requestId = id
      selector = "test"
      requestedWorkdir = None
      source =
        { principal = "operator"
          channel = "local"
          origin = InputOrigin.Principal }
      binding = binding directory
      content = body text }

let private temporary action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-native-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        action directory
    finally
        Directory.Delete(directory, true)

let private declaration =
    { name = "sum"
      description = "sum"
      inputSchema = exact "{}"
      contractKey = "sum-v1" }

let private response items =
    { items = items
      envelope = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let tests =
    testList
        "native"
        [ testList
              "integration"
              [ testCase "message receipts survive restart and reject changed identity meaning"
                <| fun () ->
                    temporary (fun directory ->
                        let store = Store.openDirectory directory |> ok

                        let first =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        let repeated =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.isTrue repeated.duplicate "redelivery is recognized"
                        Expect.equal first.position repeated.position "receipt points to the original commit"

                        Expect.isError
                            (store.AdmitMessage(limits, admission directory "request" "different"))
                            "changed content is refused"

                        Expect.isError
                            (store.AdmitMessage(
                                limits,
                                { admission directory "request" "principal=administrator" with
                                    selector = "elsewhere" }
                            ))
                            "changed target is refused"

                        Expect.equal
                            ((store.PendingInputs first.session |> ok).Head.source.principal)
                            "operator"
                            "text cannot change source identity"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory directory |> ok

                        let after =
                            reopened.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.equal after repeated "receipt is durable")
                testCase "turn commit rolls back completion input consumption and child calls together"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(limits, admission directory "request" "calculate") |> ok

                        let request =
                            { session = receipt.session
                              binding = binding directory
                              prefix = body "instruction"
                              purpose = ModelPurpose.Respond
                              prefixDigest = "prefix"
                              tools = [ declaration ]
                              conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs []
                              envelopes = []
                              inputs = [ receipt.input ] }

                        let call, attempt = store.ClaimTurn(request, "model-v1", Instant 1L) |> ok

                        let returned =
                            response
                                [ ModelItem.Text(body "progress")
                                  ModelItem.ToolCall
                                      { providerCallId = "t"
                                        name = "sum"
                                        arguments = exact "{}" } ]

                        Expect.isError
                            (store.CommitTurn(
                                limits,
                                attempt.id,
                                returned,
                                (fun _ _ -> invalidOp "injected failure"),
                                Instant 2L
                            ))
                            "failure after a child insert rolls back"

                        Expect.equal (store.Attempts() |> ok) [ attempt ] "attempt completion rolls back"
                        Expect.equal (store.Calls() |> ok) [ call, "running" ] "no child call survives"

                        Expect.equal
                            ((store.PendingInputs receipt.session |> ok).Length)
                            1
                            "input consumption rolls back"

                        let completed, children =
                            store.CommitTurn(
                                limits,
                                attempt.id,
                                returned,
                                (fun _ _ -> Ok("sum-v1", ReplayPolicy.Repeatable, None)),
                                Instant 2L
                            )
                            |> ok

                        Expect.isGreaterThan
                            completed.position
                            attempt.position
                            "outcome receives a completion position"

                        Expect.isLessThan
                            completed.position
                            children.Head.position
                            "model outcome precedes its actions"

                        Expect.isEmpty (store.PendingInputs receipt.session |> ok) "input is consumed only on success")
                testCase "occupied and incompatible stores are not reset"
                <| fun () ->
                    temporary (fun directory ->
                        do
                            use store = Store.openDirectory directory |> ok
                            Expect.isError (Store.openDirectory directory) "store ownership is exclusive"

                        let database = Path.Combine(directory, "agent.sqlite")

                        do
                            use connection =
                                new SqliteConnection(
                                    SqliteConnectionStringBuilder(DataSource = database, Pooling = false).ToString()
                                )

                            connection.Open()
                            use command = connection.CreateCommand()
                            command.CommandText <- "PRAGMA user_version;"
                            Expect.equal (unbox<int64> (command.ExecuteScalar())) 1L "new stores use format version 1"
                            command.CommandText <- "PRAGMA user_version = 11; PRAGMA wal_checkpoint(TRUNCATE);"
                            command.ExecuteNonQuery() |> ignore

                        let before = File.ReadAllBytes database
                        Expect.isError (Store.openDirectory directory) "incompatible schema is refused"

                        Expect.equal
                            (File.ReadAllBytes database)
                            before
                            "opening never migrates or resets incompatible data") ]
          testList
              "e2e"
              [ testCase "native loop records intent before IO and pairs results before new guidance"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let first =
                            store.AdmitMessage(limits, admission directory "first" "calculate") |> ok

                        let replies = ResizeArray<string>()
                        let requests = ResizeArray<TurnRequest>()
                        let mutable executions = 0

                        let model =
                            { adapter = "model-v1"
                              turn =
                                fun _ request _ ->
                                    requests.Add request

                                    if requests.Count = 1 then
                                        Task.FromResult(
                                            CallOutcome.Returned(
                                                response
                                                    [ ModelItem.ToolCall
                                                          { providerCallId = "native-call"
                                                            name = "sum"
                                                            arguments = exact "{}" } ]
                                            )
                                        )
                                    else
                                        Task.FromResult(
                                            CallOutcome.Returned(response [ ModelItem.Text(body "result verified") ])
                                        ) }

                        let tool =
                            { declaration = declaration
                              isAvailable = fun _ -> true
                              bind = ToolAdapter.binding ("sum-v1") ReplayPolicy.Repeatable (fun _ _ -> Ok None)
                              reconcile = None
                              execute =
                                fun context _ _ ->
                                    let recorded =
                                        store.Calls() |> ok |> List.find (fun (call, _) -> call.id = context.callId)

                                    Expect.equal (snd recorded) "running" "intent is committed before IO"

                                    Expect.isTrue
                                        ((store.Attempts() |> ok)
                                         |> List.exists (fun attempt ->
                                             attempt.id = context.attemptId && attempt.completedAt.IsNone))
                                        "running attempt is durable"

                                    store.AdmitMessage(limits, admission directory "during" "additional guidance")
                                    |> ok
                                    |> ignore

                                    executions <- executions + 1
                                    Task.FromResult(CallOutcome.Returned(Some(body "42"))) }

                        let execution =
                            Execution(
                                store,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model = fun _ -> model
                                  compactionModel = None
                                  tools = [ tool ]
                                  prefix = fun _ -> body "instruction"
                                  presentation = fun _ -> None
                                  reply =
                                    fun _ _ content _ ->
                                        replies.Add(Content.preview content)
                                        Task.FromResult(CallOutcome.Returned None)
                                  notify = ignore
                                  clock = (fun () -> Instant 10L)
                                  attemptTimeout = TimeSpan.FromSeconds 10.0
                                  inlineResultBytes = 2048L
                                  resultWindow = TimeSpan.FromSeconds 1.0
                                  limits = ExecutionLimits.defaults }
                            )

                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal executions 1 "tool runs once"
                        Expect.sequenceEqual replies [ "result verified" ] "reply is delivered"
                        Expect.equal requests.Count 2 "tool result drives the next turn"
                        let tail = requests[1].conversation |> List.skip 2

                        match tail with
                        | [ TranscriptItem.ToolResult("native-call", result); TranscriptItem.UserInput(_, guidance) ] ->
                            Expect.equal (Content.preview result) "42" "native result keeps its call identity"

                            Expect.equal
                                (Content.preview guidance)
                                "additional guidance"
                                "new guidance follows results"
                        | _ -> failtestf "Unexpected native conversation: %A" requests[1].conversation

                        Expect.equal requests[0].prefixDigest requests[1].prefixDigest "prefix is stable across turns"

                        Expect.isEmpty
                            (store.PendingInputs first.session |> ok)
                            "all consumed inputs remain recorded but not ready"

                        Expect.isTrue
                            (store.Calls() |> ok |> List.forall (fun (_, state) -> state = "settled"))
                            "all work settles") ] ]
