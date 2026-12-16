module Galatea.Tests.Fixtures

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core

let property name assertion =
    testCase name
    <| fun () ->
        let config =
            FsCheck.Config.QuickThrowOnFailure.WithMaxTest(200).WithQuietOnSuccess(true)

        FsCheck.Check.One(config, assertion)

let entries events =
    List.mapi (fun i event -> { seq = int64 i + 1L; event = event }) events

let input text = Event.Input(User, text, [])
let model turn = Event.ModelTurn(turn, None)

let final text =
    TurnContent.FinalText [ ContentBlock.Text text ]

let answer = model (final "done")
let call name id = { id = id; name = name; args = "{}" }
let read = call "read"

let calls requests =
    TurnContent.ToolCalls(List.map TurnBlock.Call requests)

let output content =
    {
        content = content
        images = []
        isError = false
        spillId = None
    }

let result id = { callId = id; output = output id }
let reply id = Event.ToolResult(result id)

let usage =
    {
        input = 11L
        cachedInput = 6L
        cacheWrite = 0L
        output = 2L
    }

let media =
    {
        fileId = "image"
        mimeType = "image/png"
        bytes = 20L
    }

let opaque =
    ContentBlock.Opaque(
        {
            provider = "p"
            model = "m"
            accountDigest = "a"
            prefixDigest = None
        },
        "private"
    )

let tool name mode invoke =
    bind
        {
            spec =
                {
                    name = name
                    description = name
                    schema = "{}"
                }
            concurrency = mode
            decode = Ok
        }
        (Some invoke)
    |> Option.get

let replied content =
    Task.FromResult(ToolExecution.Replied(output content))

let timeout = TimeSpan.FromSeconds 5.0

let expectFailed outcome =
    match outcome with
    | Outcome.Failed msg -> Expect.isNotEmpty msg "reason"
    | Outcome.Cancelled
    | Outcome.Exhausted
    | Outcome.NeedsUser _
    | Outcome.Finished _ -> failtest "Expected failure"

type Scenario(initial: Event list, turns: TurnContent list) =
    let history = entries initial
    let log = ResizeArray<Entry>()
    let requests = ResizeArray<Context>()
    let spend = ResizeArray<Usage>()
    let lifecycle = ResizeArray<ToolEvent>()
    let queue = Queue<TurnContent>(turns)
    let inbox = ResizeArray<InputSource * string * MediaRef list>()

    let ports =
        {
            infer =
                fun ctx _ _ ->
                    requests.Add ctx

                    if queue.Count = 0 then
                        failtest "Unexpected inference"

                    Task.FromResult(Ok(queue.Dequeue(), None))
            summarize = fun _ _ _ -> failtest "Unexpected summary"
            estimate = fun _ _ window _ -> int64 window.Length
            append =
                fun event ->
                    let entry =
                        {
                            seq = int64 (history.Length + log.Count + 1)
                            event = event
                        }

                    log.Add entry
                    Task.FromResult entry
            drainInputs =
                fun _ ->
                    let pending = List.ofSeq inbox
                    inbox.Clear()
                    pending
            budgetStatus = fun () -> BudgetStatus.Ok
            recordSpend = spend.Add
            emitToolEvent = lifecycle.Add
        }

    member _.Ports = ports
    member _.Inbox = inbox
    member _.Events = log |> List.ofSeq |> List.map _.event
    member _.Requests = List.ofSeq requests
    member _.Spend = List.ofSeq spend
    member _.Lifecycle = List.ofSeq lifecycle

    member this.Results =
        this.Events
        |> List.choose (function
            | Event.ToolResult r -> Some r
            | Event.Input _
            | Event.Compaction _
            | Event.Rewind _
            | Event.ModelTurn _ -> None)

    member this.Notices =
        this.Events
        |> List.choose (function
            | Event.Input(Notice, text, _) -> Some text
            | Event.Input(User, _, _)
            | Event.Compaction _
            | Event.Rewind _
            | Event.ModelTurn _
            | Event.ToolResult _ -> None)

    member _.Run(?overridePorts, ?tools, ?maxSteps, ?threshold, ?ct, ?allowParallel) =
        let config =
            {
                systemPrefix = "system"
                compactAtTokens = defaultArg threshold Int64.MaxValue
                allowParallelTools = defaultArg allowParallel true
                maxSteps = defaultArg maxSteps 12
                ports = defaultArg overridePorts ports
                tools = defaultArg tools []
            }

        (Loop.run config history (defaultArg ct CancellationToken.None)).WaitAsync timeout
