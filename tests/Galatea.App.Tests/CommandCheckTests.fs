module Galatea.App.CommandCheckTests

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
    { maxParts = 16
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private bounds =
    ShellWorkerLimits.tryCreate 65536L 65536L 1048576L 65536 100 8 |> ok

let private text value = ExactText.tryCreate 65536L value |> ok
let private body value = Content.text limits value |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private version = ContentDigest.compute (Utf8.encode "subject")

let private receipt verdict =
    System.Text.Json.JsonSerializer.Serialize
        {| verdict = verdict
           version = ContentDigest.toText version |}

let private temporary action =
    if not (OperatingSystem.IsLinux()) then
        skiptest "Linux shell worker test"

    let root =
        Path.Combine(Path.GetTempPath(), "galatea-command-check-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private adapter (store: Store) work command =
    let local = LocalAuthority.tryCreate work [] |> ok
    let authority = ShellAuthority.createHostForTests "/bin/sh" [ "-c" ] local
    let _, checker = Shell.create bounds FileTools.limits limits authority store |> ok
    store.ConfigureChecks(set [ "tests" ])

    CheckTool.create
        (Some checker)
        None
        limits
        store
        []
        (Map.ofList [ "tests", CheckConfiguration.Command(text command, None) ])

let private admit (store: Store) work (tool: ToolAdapter) =
    let message =
        store.AdmitMessage(
            limits,
            { requestId = "start"
              selector = "main"
              source =
                { principal = "owner"
                  channel = "test"
                  origin = InputOrigin.Principal }
              requestedWorkdir = None
              binding =
                { model = "test"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = work
                  tools = set [ "check"; "shell" ]
                  readScope = [ work ]
                  writeScope = [ work ] }
              content = body "Check the task." }
        )
        |> ok

    let inputs = store.PendingInputs message.session |> ok

    let request: TurnRequest =
        { session = message.session
          purpose = ModelPurpose.Respond
          binding = (store.Session message.session |> ok |> Option.get).binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = [ tool.declaration ]
          envelopes = []
          inputs = inputs |> List.map (fun (input: Input) -> input.id)
          conversation = Transcript.appendInputs [] inputs }

    let _, turn = store.ClaimTurn(request, "model", now ()) |> ok

    let response: TurnResponse =
        { items =
            [ ModelItem.ToolCall
                  { providerCallId = "check"
                    name = "check"
                    arguments = text """{"name":"tests"}""" } ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.ToolUse
          usage = ModelUsage.unknown }

    let _, calls, _ =
        store.CommitTurn(limits, turn.id, response, tool.bind, now ()) |> ok

    calls |> List.exactlyOne

let private context (call: Call) (attempt: Attempt) =
    { session = call.session
      binding = call.binding
      callId = call.id
      attemptId = attempt.id
      kind = attempt.kind
      deadline = Instant Int64.MaxValue
      stream = ignore
      observeUsage = ignore }

let private request (call: Call) =
    match call.target with
    | CallTarget.Tool(tool, _) -> tool
    | _ -> failtest "Expected check"

let private report =
    function
    | CallOutcome.Returned(ToolOutput.Check report) -> report
    | other -> failtestf "Expected check result: %A" other

let tests =
    testList
        "command checks"
        [ testList
              "unit"
              [ testCase "command configuration keeps fixed arguments and rejects mixed check kinds"
                <| fun () ->
                    let configuration =
                        Config.parse
                            """{"model":{"kind":"stub"},"tools":{"checks":{"tests":{"command":"./verify","workdir":"subdir"}}}}"""
                        |> ok

                    Expect.equal
                        configuration.checks["tests"]
                        (CheckConfiguration.Command(text "./verify", Some "subdir"))
                        "fixed command and directory"

                    Expect.isError
                        (Config.parse
                            """{"model":{"kind":"stub"},"tools":{"checks":{"tests":{"command":"./verify","tool":"verify","arguments":{}}}}}""")
                        "cannot mix command and tool check" ]
          testList
              "integration"
              [ testCase "command result retention propagates a fatal ledger failure after execution"
                <| fun () ->
                    temporary (fun root ->
                        let work = Path.Combine(root, "work")
                        Directory.CreateDirectory work |> ignore
                        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                        let tool = adapter store work "printf executed > marker; printf receipt"
                        let call = admit store work tool
                        let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok

                        store.WithConnection(fun connection ->
                            use command = connection.CreateCommand()

                            command.CommandText <-
                                "CREATE TRIGGER reject_content BEFORE INSERT ON content_objects BEGIN SELECT RAISE(ABORT, 'injected content failure'); END;"

                            command.ExecuteNonQuery() |> ignore)

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        Expect.throwsT<StoreFailure>
                            (fun () ->
                                tool.execute (context call attempt) (request call) timeout.Token
                                |> fun pending -> pending.GetAwaiter().GetResult() |> ignore)
                            "a completed command cannot hide ledger failure as an unknown external effect"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(work, "marker")))
                            "executed"
                            "command executed before the ledger fault")
                testCase "command receipts retain logs and ambiguous or contradictory output stays unknown"
                <| fun () ->
                    for suffix, expected in
                        [ "", CheckVerdict.Pass
                          "printf '%s\\n' '{\"verdict\":\"fail\"}';", CheckVerdict.Unknown
                          "printf '%s\\n' '{bad json}';", CheckVerdict.Unknown
                          "exit 1;", CheckVerdict.Unknown ] do
                        temporary (fun root ->
                            let work = Path.Combine(root, "work")
                            Directory.CreateDirectory work |> ignore
                            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                            let command = "printf '%s\\n' 'test log' '" + receipt "pass" + "'; " + suffix
                            let tool = adapter store work command
                            let call = admit store work tool
                            let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                            let outcome =
                                tool.execute (context call attempt) (request call) timeout.Token
                                |> fun work -> work.GetAwaiter().GetResult()

                            let report = report outcome
                            Expect.equal report.verdict expected "only complete consistent output can pass"
                            let reference = AgentContent.references report.details |> List.exactlyOne
                            let log = store.ReadContent(reference, 0L, 16384, 16384) |> ok |> Utf8.decode
                            Expect.stringContains log "test log\n" "diagnostic output is retained with the receipt"
                            Expect.stringContains log (receipt "pass") "receipt bytes remain inspectable"
                            store.CompleteCall(limits, attempt.id, outcome, now ()) |> ok |> ignore)
                testCase "interrupted command check reconciles the same process and complete output"
                <| fun () ->
                    temporary (fun root ->
                        let work = Path.Combine(root, "work")
                        Directory.CreateDirectory work |> ignore
                        let data = Path.Combine(root, "store")
                        let marker = Path.Combine(work, "launches")

                        let command =
                            "printf x >> launches; printf 'started\\n'; n=0; while [ ! -f release ] && [ $n -lt 500 ]; do n=$((n+1)); sleep 0.01; done; printf '%s\\n' '"
                            + receipt "pass"
                            + "'"

                        let call =
                            use store = Store.openDirectory data |> ok
                            let tool = adapter store work command
                            let call = admit store work tool
                            let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok
                            use cancellation = new CancellationTokenSource()
                            let running = tool.execute (context call attempt) (request call) cancellation.Token
                            let deadline = DateTime.UtcNow.AddSeconds 5.

                            while not (File.Exists marker) && DateTime.UtcNow < deadline do
                                Thread.Sleep 10

                            Expect.isTrue (File.Exists marker) "command started before interruption"
                            cancellation.Cancel()
                            let outcome = running.GetAwaiter().GetResult()

                            match outcome with
                            | CallOutcome.Indeterminate _ -> ()
                            | _ -> failtest "interruption must remain unknown"

                            store.CompleteCall(limits, attempt.id, outcome, now ()) |> ok |> ignore
                            call

                        File.WriteAllText(Path.Combine(work, "release"), "continue")
                        use store = Store.openDirectory data |> ok
                        let tool = adapter store work command

                        store.ApplyControl(
                            limits,
                            call.session,
                            "narrow-before-reconcile",
                            { principal = "owner"
                              channel = "test"
                              origin = InputOrigin.Principal },
                            SessionControl.Bind
                                { BindingChange.empty with
                                    workingDirectory = Some(Path.Combine(root, "removed-workdir"))
                                    writeScope = Some [] },
                            now ()
                        )
                        |> ok
                        |> ignore

                        let _, attempt =
                            store.ClaimReconciliation(call.id, call.adapterFingerprint, now ()) |> ok

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let outcome =
                            tool.reconcile.Value (context call attempt) (request call) timeout.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                        let report = report outcome
                        Expect.equal report.verdict CheckVerdict.Pass "known result after reconnect"
                        store.CompleteCall(limits, attempt.id, outcome, now ()) |> ok |> ignore
                        Expect.equal (File.ReadAllText marker) "x" "no duplicate launch"

                        let shellDirectory =
                            Path.Combine(data, "shell-sessions", ShellWorker.deriveSession call.id)

                        ShellWorker.reconcileConsumption store shellDirectory

                        Expect.equal
                            (ShellWorkerStore.readConsumed shellDirectory)
                            (ShellWorkerStore.readState shellDirectory).capturedBytes
                            "committed check output is fully collected for backup"

                        let evidence =
                            store.Transact(fun transaction ->
                                GoalSnapshots.evidence transaction call.session tool.bind)
                            |> ok

                        Expect.equal evidence.Length 1 "confirmed observation supersedes prior unknown for this Call"
                        Expect.equal evidence.Head.verdict CheckVerdict.Pass "goal policy sees the confirmed version")
                testCase "a command check with missing worker evidence cannot relaunch or enter a portable backup"
                <| fun () ->
                    temporary (fun root ->
                        AgentDirectory.installDefaults root
                        let work = Path.Combine(root, "work")
                        Directory.CreateDirectory work |> ignore
                        let data = Path.Combine(root, "store")
                        let command = "printf x >> launches"
                        let marker = Path.Combine(work, "launches")

                        do
                            use store = Store.openDirectory data |> ok
                            let tool = adapter store work command
                            let call = admit store work tool
                            let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                            let outcome =
                                tool.execute (context call attempt) (request call) timeout.Token
                                |> fun running -> running.GetAwaiter().GetResult()

                            Expect.equal
                                (report outcome).verdict
                                CheckVerdict.Unknown
                                "execution returned without a receipt"

                            Expect.equal (File.ReadAllText marker) "x" "the command executed once"

                            // Lose the worker evidence after external completion and before the outcome commits.
                            Directory.Delete(
                                Path.Combine(data, "shell-sessions", ShellWorker.deriveSession call.id),
                                true
                            )

                            store.AbandonRunning(limits, now ()) |> ok

                            let _, attempt =
                                store.ClaimReconciliation(call.id, call.adapterFingerprint, now ()) |> ok

                            let outcome =
                                tool.reconcile.Value (context call attempt) (request call) timeout.Token
                                |> fun running -> running.GetAwaiter().GetResult()

                            match outcome with
                            | CallOutcome.Indeterminate _ -> ()
                            | other -> failtestf "Missing evidence must stay unknown: %A" other

                            store.CompleteCall(limits, attempt.id, outcome, now ()) |> ok |> ignore
                            Expect.equal (File.ReadAllText marker) "x" "reconciliation does not rerun the checker"

                            Expect.equal
                                (store.CallState call.id |> ok)
                                "blocked"
                                "the principal must resolve the effect"

                        Expect.isError
                            (Maintenance.backup root (Path.Combine(root, "archive")))
                            "the saved shell exclusion key protects checks even without worker records or current check configuration") ] ]
