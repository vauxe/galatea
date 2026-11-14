module Galatea.RuntimeFixture

// Store, message, request, and execution fixtures shared by Runtime and Core tests.

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let body text = Content.text limits text |> ok
let exact text = ExactText.tryCreate 65536L text |> ok

let now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let owner = InputSource.User

let temporarySync (action: string -> 'T) =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let temporary (action: string -> Task<'T>) =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-test-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let withStore (run: Store -> string -> Task<'T>) =
    temporary (fun root ->
        task {
            use store = Store.openDirectory root |> ok
            return! run store root
        })

let withStoreSync (run: Store -> string -> 'T) =
    temporarySync (fun root ->
        use store = Store.openDirectory root |> ok
        run store root)

let storeTest name (run: Store -> string -> Task<unit>) =
    testCaseTask name (fun () -> withStore run)

let storeCase name (run: Store -> string -> unit) =
    testCase name (fun () -> withStoreSync run)

let declaration name =
    { name = name
      description = name
      inputSchema = exact "{}"
      contractKey = name }

let binding directory tools =
    { model = "test"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = directory
      tools = Set.ofSeq tools }

let admitContent (store: Store) sessionBinding selector id content =
    store.AdmitMessage(
        limits,
        { requestId = id
          selector = selector
          requestedWorkdir = None
          binding = sessionBinding
          content = content }
    )
    |> ok

let admitAt (store: Store) directory tools selector id text =
    admitContent store (binding directory tools) selector id (body text)

let admit (store: Store) directory id text =
    admitAt store directory [] "main" id text

let controlAt (store: Store) session id instant value =
    store.ApplyControl(limits, session, id, owner, value, instant) |> ok

let control (store: Store) session id value =
    controlAt store session id (now ()) value |> ignore

let sessionRequest (store: Store) session tools =
    let current = store.Session session |> ok |> Option.get
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    { facts =
        { session = session
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          binding = current.binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = tools
          inputs = inputs |> List.map _.id }
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes }

let withFacts update (request: TurnRequest) =
    { request with
        facts = update request.facts }

let response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let billedResponse inTokens outTokens items =
    { response items with
        usage =
            { ModelUsage.unknown with
                inputTokens = Some inTokens
                outputTokens = Some outTokens } }

let toolCallArgs id name raw =
    ModelItem.ToolCall
        { providerCallId = id
          name = name
          arguments = exact raw }

let toolCall name = toolCallArgs name name "{}"

let noTools _ _ = Error "No tools"
let allowExec _ _ = Ok(CallResources.execution None)

let modelTurn turn =
    { imageDetailPolicy = ImageDetailPolicy.PerImage
      turn = turn }

let toolAdapter decl bind run =
    { declaration = decl
      prepare =
        fun id request ->
            bind id request
            |> Result.map (fun resources ->
                { summary = CallSummary.generic request
                  resources = resources
                  run = fun context cancellation -> run context request cancellation }) }

let simpleTool name run =
    toolAdapter (declaration name) allowExec run

let execSettings tools model =
    { context = ContextPolicy.defaults
      contentLimits = limits
      model = fun _ -> model
      tools = tools
      prefix = fun _ -> Ok(body "instructions")
      notify = ignore
      clock = now
      operationTimeout = TimeSpan.FromSeconds 5.
      inlineResultBytes = 4096L
      limits = ExecutionLimits.defaults }

let runIdle (execution: Execution) session timeout =
    task {
        use deadline = new CancellationTokenSource(timeout: TimeSpan)
        return! execution.RunUntilIdle(session, deadline.Token)
    }
