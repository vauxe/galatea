module Galatea.App.ShellTests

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
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let private workerLimits =
    ShellWorkerLimits.tryCreate 65_536L 65_536L 1_048_576L 65_536 5000 8 |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private exact text = ExactText.tryCreate 65_536L text |> ok
let private body text = Content.text limits text |> ok

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let tests =
    testList
        "durable shell"
        [ testList
              "e2e"
              [ testCase "a new runtime reconnects and sends each interaction once"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux worker ownership test"

                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-shell-new-" + Guid.NewGuid().ToString("N"))

                    let work = Path.Combine(root, "work")
                    let data = Path.Combine(root, "store")
                    Directory.CreateDirectory work |> ignore
                    let local = LocalAuthority.tryCreate work [] |> ok
                    let authority = ShellAuthority.createHostForTests "/bin/sh" [ "-c" ] local

                    let binding =
                        { model = "fixture"
                          dialect = "test"
                          reasoningEffort = None
                          workingDirectory = work
                          tools = set [ "shell" ]
                          readScope = [ work ]
                          writeScope = [ work ] }

                    let mutable handle = None

                    let run requestId arguments =
                        use store = Store.openDirectory data |> ok

                        let adapter =
                            Shell.create workerLimits FileTools.limits limits authority store |> ok |> fst

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                { requestId = requestId
                                  selector = "main"
                                  requestedWorkdir = None
                                  source =
                                    { principal = "owner"
                                      channel = "test"
                                      origin = InputOrigin.Principal }
                                  binding = binding
                                  content = body "continue" }
                            )
                            |> ok

                        let mutable turns = 0

                        let model =
                            { adapter = "shell-fixture"
                              turn =
                                fun _ _ _ ->
                                    turns <- turns + 1

                                    Task.FromResult(
                                        CallOutcome.Returned(
                                            response (
                                                if turns = 1 then
                                                    [ ModelItem.ToolCall
                                                          { providerCallId = "native-shell"
                                                            name = "shell"
                                                            arguments = exact arguments } ]
                                                else
                                                    [ ModelItem.Text(body "observed") ]
                                            )
                                        )
                                    ) }

                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.0)

                        let execution =
                            Execution(
                                store,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model = fun _ -> model
                                  compactionModel = None
                                  tools = [ adapter ]
                                  prefix = (fun _ -> body "test")
                                  presentation = fun _ -> None
                                  reply = (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                  notify = ignore
                                  clock = now
                                  attemptTimeout = TimeSpan.FromSeconds 10.0
                                  inlineResultBytes = 8192L
                                  resultWindow = TimeSpan.FromSeconds 5.0
                                  limits = ExecutionLimits.defaults }
                            )

                        execution.Recover()
                        execution.RunUntilIdle(receipt.session, deadline.Token).GetAwaiter().GetResult()

                        let result =
                            store.Attempts()
                            |> ok
                            |> List.choose (fun attempt ->
                                match attempt.outcome with
                                | Some(CallOutcome.Returned(AttemptOutput.Content(Some content))) -> Some content
                                | _ -> None)
                            |> List.last

                        let metadata =
                            AgentContent.parts result
                            |> List.head
                            |> function
                                | ContentPart.Text text -> ExactText.value text
                                | _ -> failtest "missing shell metadata"

                        use parsed = JsonDocument.Parse metadata

                        parsed.RootElement.GetProperty("session").GetString()
                        |> Option.ofObj
                        |> Option.get

                    try
                        let started =
                            run
                                "start"
                                (JsonSerializer.Serialize
                                    {| operation = "run"
                                       command =
                                        "printf 'launched\\n' >> launches; while IFS= read -r line; do printf '%s\\n' \"$line\" >> inputs; printf '%s\\n' \"$line\"; done"
                                       wait_ms = 200 |})

                        handle <- Some started

                        let continued =
                            run
                                "interact"
                                (JsonSerializer.Serialize
                                    {| operation = "interact"
                                       session = started
                                       input = "once\n"
                                       wait_ms = 1000 |})

                        Expect.equal continued started "restart reconnects to the original process"

                        Expect.equal
                            (File.ReadAllLines(Path.Combine(work, "launches")))
                            [| "launched" |]
                            "command launches exactly once"

                        Expect.equal
                            (File.ReadAllLines(Path.Combine(work, "inputs")))
                            [| "once" |]
                            "interaction is delivered once"
                    finally
                        match handle with
                        | Some session ->
                            use store = Store.openDirectory data |> ok

                            let backend =
                                ShellWorker.Backend(
                                    Path.Combine(data, "shell-sessions"),
                                    "/bin/sh",
                                    [ "-c" ],
                                    workerLimits,
                                    store
                                )

                            backend
                                .TerminateAsync(
                                    CallId.derive [ "cleanup" ] |> ok,
                                    session,
                                    3000,
                                    CancellationToken.None
                                )
                                .GetAwaiter()
                                .GetResult()
                            |> ignore
                        | None -> ()

                        Directory.Delete(root, true)
                testCase "portable backup refuses an uncommitted zero-output effect and paused restore never repeats it"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux shell worker test"

                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-shell-backup-" + Guid.NewGuid().ToString("N"))

                    try
                        let source = Path.Combine(root, "source")
                        let work = Path.Combine(root, "work")
                        Directory.CreateDirectory work |> ignore
                        AgentDirectory.installDefaults source
                        Directory.CreateDirectory(Path.Combine(source, "notes")) |> ignore
                        let data = Path.Combine(source, "store")
                        let local = LocalAuthority.tryCreate work [] |> ok
                        let authority = ShellAuthority.createHostForTests "/bin/sh" [ "-c" ] local

                        let create store =
                            Shell.create workerLimits FileTools.limits limits authority store |> ok |> fst

                        let binding =
                            { model = "fixture"
                              dialect = "test"
                              reasoningEffort = None
                              workingDirectory = work
                              tools = set [ "shell" ]
                              readScope = [ work ]
                              writeScope = [ work ] }

                        let context (call: Call) (attempt: Attempt) =
                            { session = call.session
                              binding = call.binding
                              callId = call.id
                              attemptId = attempt.id
                              kind = attempt.kind
                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let request =
                            { name = "shell"
                              providerCallId = "once"
                              arguments =
                                exact """{"operation":"run","command":"printf x >> launches","wait_ms":5000}""" }

                        let archive = Path.Combine(root, "runtime-snapshot")

                        let call =
                            use store = Store.openDirectory data |> ok
                            let adapter = create store

                            let admitted =
                                store.AdmitMessage(
                                    limits,
                                    { requestId = "start"
                                      selector = "main"
                                      requestedWorkdir = None
                                      source =
                                        { principal = "owner"
                                          channel = "test"
                                          origin = InputOrigin.Principal }
                                      binding = binding
                                      content = body "Run once." }
                                )
                                |> ok

                            let inputs = store.PendingInputs admitted.session |> ok

                            let turn: TurnRequest =
                                { session = admitted.session
                                  purpose = ModelPurpose.Respond
                                  binding = binding
                                  prefix = body "test"
                                  prefixDigest = "test"
                                  tools = [ adapter.declaration ]
                                  conversation = Transcript.appendInputs [] inputs
                                  envelopes = []
                                  inputs = inputs |> List.map _.id }

                            let _, attempt = store.ClaimTurn(turn, "fixture", now ()) |> ok

                            let _, calls =
                                store.CommitTurn(
                                    limits,
                                    attempt.id,
                                    response [ ModelItem.ToolCall request ],
                                    adapter.bind,
                                    now ()
                                )
                                |> ok

                            let call = calls |> List.exactlyOne
                            let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok

                            let outcome =
                                adapter.execute
                                    (context call attempt)
                                    (ToolRequest.ofNative request)
                                    CancellationToken.None
                                |> fun running -> running.GetAwaiter().GetResult()

                            match outcome with
                            | CallOutcome.Returned _ -> ()
                            | other -> failtestf "Initial execution failed: %A" other

                            let shellDirectory =
                                Path.Combine(data, "shell-sessions", ShellWorker.deriveSession call.id)

                            let state = ShellWorkerStore.readState shellDirectory
                            Expect.equal state.status "exited" "external command has finished"
                            Expect.isTrue state.ownershipComplete "worker has completed process ownership"
                            Expect.equal state.capturedBytes 0L "no output can mask the uncommitted effect"

                            // Simulate interruption after external completion but before its Attempt commits.
                            // The low-level Runtime snapshot has no App shell preflight or worker records.
                            Backup.create store (Path.Combine(source, "notes")) archive |> ok
                            call

                        let marker = Path.Combine(work, "launches")
                        Expect.equal (File.ReadAllText marker) "x" "initial launch runs once"

                        Expect.isError
                            (Maintenance.backup source (Path.Combine(root, "unconfirmed-backup")))
                            "portable backup requires the Runtime outcome even with no output"

                        do
                            use store = Store.openDirectory data |> ok
                            store.AbandonRunning(limits, now ()) |> ok

                            store.ApplyControl(
                                limits,
                                call.session,
                                "narrow-before-reconcile",
                                { principal = "owner"
                                  channel = "test"
                                  origin = InputOrigin.Principal },
                                SessionControl.Bind
                                    { BindingChange.empty with
                                        writeScope = Some [] },
                                now ()
                            )
                            |> ok
                            |> ignore

                            Expect.isEmpty
                                (store.Session call.session |> ok |> Option.get).binding.writeScope
                                "the current Session no longer permits shell execution"

                        Expect.isError
                            (Maintenance.backup source (Path.Combine(root, "blocked-backup")))
                            "blocked effects also prevent a portable backup"

                        do
                            use store = Store.openDirectory data |> ok
                            let adapter = create store

                            let _, attempt =
                                store.ClaimReconciliation(call.id, call.adapterFingerprint, now ()) |> ok

                            let outcome =
                                adapter.reconcile.Value
                                    (context call attempt)
                                    (ToolRequest.ofNative request)
                                    CancellationToken.None
                                |> fun running -> running.GetAwaiter().GetResult()

                            match outcome with
                            | CallOutcome.Returned _ -> ()
                            | other ->
                                failtestf "The original shell result must reconcile after scope narrows: %A" other

                            store.CompleteCall(limits, attempt.id, outcome, now ()) |> ok |> ignore

                        Maintenance.backup source (Path.Combine(root, "confirmed-backup")) |> ok
                        let destination = Path.Combine(root, "restored")
                        Backup.restore limits archive destination |> ok

                        use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok
                        let adapter = create restored
                        Expect.isTrue (restored.Controls call.session |> ok).paused "restore starts paused"

                        let model =
                            { adapter = "fixture"
                              turn = fun _ _ _ -> failtest "Paused recovery must not request a model turn." }

                        let execution =
                            new Execution(
                                restored,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model = fun _ -> model
                                  compactionModel = None
                                  tools = [ adapter ]
                                  prefix = fun _ -> body "test"
                                  presentation = fun _ -> None
                                  reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
                                  notify = ignore
                                  clock = now
                                  attemptTimeout = TimeSpan.FromSeconds 10.
                                  inlineResultBytes = 8192L
                                  resultWindow = TimeSpan.Zero
                                  limits = ExecutionLimits.defaults }
                            )

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        execution.Recover()
                        execution.RunUntilIdle(call.session, timeout.Token).GetAwaiter().GetResult()

                        Expect.equal
                            (File.ReadAllText marker)
                            "x"
                            "missing worker evidence never authorizes another launch"

                        Expect.equal (restored.CallState call.id |> ok) "blocked" "unknown result requires evidence"

                        Expect.isFalse
                            (Directory.Exists(
                                Path.Combine(destination, "store", "shell-sessions", ShellWorker.deriveSession call.id)
                            ))
                            "reconciliation does not recreate a missing worker"
                    finally
                        if Directory.Exists root then
                            Directory.Delete(root, true) ] ]
