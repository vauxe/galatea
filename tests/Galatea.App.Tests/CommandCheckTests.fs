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
    let mount = Shell.create bounds FileTools.limits limits authority store |> ok

    CheckTool.create
        (Some mount.adapter)
        None
        limits
        store
        []
        (Map.ofList [ "tests", CheckConfiguration.Command(text command, None) ]),
    mount

let private admit (store: Store) work (tool: ToolAdapter) =
    let message =
        store.AdmitMessage(
            limits,
            { requestId = "start"
              selector = "main"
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

    let _, turn = store.BeginModelStep(request, now ()) |> ok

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
        store.CommitTurn(limits, turn.id, response, tool.resources, now ()) |> ok

    calls |> List.exactlyOne

let private context (call: Call) (_observation: CallObservation) =
    { session = call.session
      binding = call.binding
      callId = call.id
      executionId = call.id

      deadline = Instant Int64.MaxValue
      stream = ignore
      observeUsage = ignore }

let private request (call: Call) =
    match call.target with
    | CallTarget.Tool(tool, _) -> tool
    | _ -> failtest "Expected check"

let private report =
    function
    | CallOutcome.Returned(ToolOutput.Content(Some body)) -> body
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
              [ testCase "configured commands return ordinary shell handles without receipt parsing"
                <| fun () ->
                    temporary (fun root ->
                        let work = Path.Combine(root, "work")
                        Directory.CreateDirectory work |> ignore
                        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
                        let tool, mount = adapter store work "printf 'ordinary test output'; sleep 5"
                        use _mount = mount
                        let call = admit store work tool
                        let _, observation = store.StartTool(call.id, now ()) |> ok
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let outcome =
                            tool.execute (context call observation) (request call) timeout.Token
                            |> fun pending -> pending.GetAwaiter().GetResult()

                        let content = report outcome

                        let header =
                            AgentContent.parts content
                            |> List.head
                            |> function
                                | ContentPart.Text value -> ExactText.value value
                                | _ -> failtest "Missing shell metadata"

                        use metadata = System.Text.Json.JsonDocument.Parse header

                        Expect.equal
                            (metadata.RootElement.GetProperty("command_state").GetString())
                            "running"
                            "long command returns a handle"

                        Expect.isFalse
                            (metadata.RootElement.TryGetProperty "verdict" |> fst)
                            "harness does not manufacture a verdict"

                        Expect.isNonEmpty
                            (metadata.RootElement.GetProperty("session").GetString())
                            "the model can use shell interact"

                        store.CompleteTool(limits, observation.id, outcome, now ()) |> ok |> ignore) ] ]
