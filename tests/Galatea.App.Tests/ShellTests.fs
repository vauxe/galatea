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
                            AgentContent.content result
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

                        Directory.Delete(root, true) ] ]
