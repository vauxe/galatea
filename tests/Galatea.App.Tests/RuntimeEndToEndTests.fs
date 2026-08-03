module Galatea.App.RuntimeEndToEndTests

open Expecto

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport

let private authority = AuthorityRevision "e2e-authority"

let private response text calls artifact =
    ModelResponse.ofParts
        ((if text = "" then [] else [ ModelContent(Text text) ])
         @ (calls |> List.map ModelToolCall))
        artifact

let private modelBinding =
    { identity = ModelIdentity "scripted"
      provider = "scripted"
      endpoint = "local"
      credentialPrincipal = "none"
      authorityRevision = authority }

let private genesis createdAt =
    { roleIdentity = "e2e-role"
      projectIdentity = "e2e-project"
      constitutionSource = "e2e"
      constitution = "be exact"
      profileSource = None
      profile = None
      createdAt = createdAt }

let private createEnv
    (dir: string)
    (model: ModelClient)
    (tools: ToolRuntime)
    (delivered: ConcurrentQueue<SemanticSeq * string>)
    : LoopEnv =
    Store.registerAuthority dir authority "e2e-authority"
    Store.registerCatalogBindings dir tools.activation tools.catalog (ToolRegistry.bindings tools)
    let blobs = FileBlobStore.create dir

    { storeDir = dir
      model = model
      tools = tools
      output =
        { deliver =
            fun sequence text ->
                delivered.Enqueue(sequence, text)
                Task.FromResult()
          notify = fun _ -> Task.FromResult() }
      clock = clock
      admissionCapacity = { units = 16000 }
      preferredCapacity = fun () -> { units = 16000 }
      observeUsage = fun _ _ -> ()
      genesis = { constitution = [ Text "be exact" ] }
      standing = fun () -> StandingMaterial []
      providerAuthorityRevision = authority
      toolAuthorityRevision = authority
      modelTimeout = TimeSpan.FromSeconds 5.0
      reconcileTimeout = TimeSpan.FromSeconds 5.0
      maxCadenceSteps = 100
      admitContent = Oversized.admitParts blobs
      admitResponse = Oversized.admitResponse blobs
      admitOutcome = Oversized.admitOutcome blobs
      responseReservation = Oversized.reservedContent
      outcomeReservation = Oversized.reservedOutcome
      outcomeProjection = ToolOutcomeProjection.none
      report = ignore }

let ``whole wired runtime executes an inward tool then delivers the following reply`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0)
    let memory = FileMemory.create dir clock
    let calls = ref 0

    let model: ModelClient =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1

                if calls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "remember"
                                args = ToolArgs "{\"content\":\"e2e fact\"}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let tools =
        Wiring.buildTools
            { settings =
                { blobs = FileBlobStore.create dir
                  clock = clock
                  admissionCapacity = { units = 16000 }
                  contextTarget = None
                  modelTimeout = TimeSpan.FromSeconds 5.0
                  reconcileTimeout = TimeSpan.FromSeconds 5.0
                  maxCadenceSteps = 100
                  authorities =
                    { providerRevision = authority
                      providerPayload = "e2e-authority"
                      toolRevision = authority
                      toolPayload = "e2e-authority" } }
              memory = memory
              spawnModel = fun () -> new ModelRegistry.ModelSession(model, ignore)
              genesis = { constitution = [] }
              externalTools = Map.empty
              skillsDir = None
              status = None
              recall = None }

    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let committedBoundary = ref None

    let env =
        { createEnv dir model tools delivered with
            outcomeProjection =
                { previewStanding = FileMemory.previewResolvedStanding memory
                  apply =
                    fun committedAt call outcome ->
                        task {
                            let terminal = semanticRecordsAfter dir (SemanticSeq 0L) |> List.last
                            let beforeProjection = memory.readAll().Result

                            committedBoundary.Value <- Some(committedAt, outcome, terminal, beforeProjection)

                            do! FileMemory.projectResolved memory committedAt call outcome
                        } } }

    Loop.drive
        env
        [ { inputId = InputId "console:1"
            principal = Principal "tester"
            content = [ Text "remember this" ] } ]
    |> _.Result
    |> ignore

    Expect.equal calls.Value 2 "the model continues after the tool result and then rests"

    match committedBoundary.Value with
    | Some(committedAt, outcome, terminal, beforeProjection) ->
        Expect.equal terminal.timestamp committedAt "the projection uses the exact terminal commit timestamp"

        Expect.equal
            terminal.event
            (ToolResolved(ToolCallId(SemanticSeq 2L, 0), outcome))
            "ToolResolved is readable before projection begins"

        Expect.isEmpty beforeProjection "live memory has not advanced before semantic commit"
    | None -> failwith "the committed-effect projection hook was not observed"

    Expect.equal
        (memory.readAll().Result |> List.map (fun item -> Format.partsText item.content))
        [ "e2e fact" ]
        "tool effect ran"

    Expect.sequenceEqual (delivered |> Seq.map snd) [ "done" ] "only accepted reply text is delivered"

    Expect.equal
        (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event |> List.length)
        4
        "Input, calling Reply, ToolResolved, and resting Reply are semantic history"

    let rebuilt =
        semanticRecordsAfter dir (SemanticSeq 0L) |> FileMemory.current (genesis now0)

    let restarted = FileMemory.createCurrent (tmpDir ()) clock rebuilt

    Expect.equal
        (restarted.readAll().Result
         |> List.map (fun item -> item.content, item.committedAt))
        (memory.readAll().Result |> List.map (fun item -> item.content, item.committedAt))
        "a fresh live view rebuilds from genesis and semantic events alone"

let ``input arriving during a model attempt waits until the observed reply commits`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0)

    let firstStarted =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let firstReply =
        TaskCompletionSource<ModelResponse>(TaskCreationOptions.RunContinuationsAsynchronously)

    let calls = ref 0

    let model: ModelClient =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1

                if calls.Value = 1 then
                    firstStarted.TrySetResult() |> ignore
                    firstReply.Task
                else
                    Task.FromResult(response "second" [] None) }

    let tools = ToolRegistry.createWithAuthority authority Map.empty
    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered
    let inbox = Channel.CreateUnbounded<AttributedInput>()
    let running = Loop.run env inbox.Reader

    inbox.Writer.TryWrite
        { inputId = InputId "source:1"
          principal = Principal "source"
          content = [ Text "first" ] }
    |> ignore

    Expect.isTrue (firstStarted.Task.Wait(TimeSpan.FromSeconds 2.0)) "the first model attempt opened"

    inbox.Writer.TryWrite
        { inputId = InputId "source:2"
          principal = Principal "source"
          content = [ Text "second" ] }
    |> ignore

    firstReply.SetResult(response "first" [] None)

    inbox.Writer.Complete()
    Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.0)) "the loop reaches rest after the second reply"
    Expect.equal calls.Value 2 "queued input causes another model step after the first reply"

    let events = semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event

    match events with
    | [ Input _; Reply _; Input _; Reply _ ] ->
        Expect.sequenceEqual
            (modelAttemptRecords dir |> List.map _.basedOn)
            [ SemanticSeq 1L; SemanticSeq 3L ]
            "operational attempts retain exact reply lineage"
    | other -> failwithf "unexpected semantic history: %A" other

let ``queued input joins the next clean frontier within a tool cadence`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0)

    let firstStarted =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let firstReply =
        TaskCompletionSource<ModelResponse>(TaskCreationOptions.RunContinuationsAsynchronously)

    let definition =
        ToolDefinition.create (ToolName "continue") "continue the model cadence" None

    let handler: ToolRegistry.Handler =
        fun _ -> Task.FromResult(ToolOutcome.returned [ Text "continued" ])

    let tools =
        ToolRegistry.createWithAuthority authority (Map.ofList [ "continue", immediateEntry definition handler ])

    let calls = ref 0

    let model: ModelClient =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1

                if calls.Value = 1 then
                    firstStarted.TrySetResult() |> ignore
                    firstReply.Task
                else
                    Task.FromResult(response "done" [] None) }

    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered
    let inbox = Channel.CreateUnbounded<AttributedInput>()
    let running = Loop.run env inbox.Reader

    inbox.Writer.TryWrite
        { inputId = InputId "source:1"
          principal = Principal "source"
          content = [ Text "first" ] }
    |> ignore

    Expect.isTrue (firstStarted.Task.Wait(TimeSpan.FromSeconds 2.0)) "the first model attempt opened"

    inbox.Writer.TryWrite
        { inputId = InputId "source:2"
          principal = Principal "source"
          content = [ Text "steer the continuation" ] }
    |> ignore

    firstReply.SetResult(
        response
            ""
            [ { tool = ToolName "continue"
                args = ToolArgs "{}" } ]
            None
    )

    inbox.Writer.Complete()
    Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.0)) "the steered tool cadence reaches rest"
    Expect.equal calls.Value 2 "queued steering is observed by the already-due continuation"

    match semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event with
    | [ Input _; Reply _; ToolResolved _; Input _; Reply _ ] ->
        Expect.sequenceEqual
            (modelAttemptRecords dir |> List.map _.basedOn)
            [ SemanticSeq 1L; SemanticSeq 4L ]
            "the continuation dispatch follows the admitted steering input"
    | other -> failwithf "unexpected semantic history: %A" other

let ``prequeued input joins the clean model frontier before dispatch`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0)
    let calls = ref 0

    let model: ModelClient =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1
                Task.FromResult(response (sprintf "reply-%d" calls.Value) [] None) }

    let tools = ToolRegistry.createWithAuthority authority Map.empty
    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered
    let inbox = Channel.CreateUnbounded<AttributedInput>()

    for index in 1..2 do
        inbox.Writer.TryWrite
            { inputId = InputId(sprintf "source:%d" index)
              principal = Principal "source"
              content = [ Text(sprintf "input-%d" index) ] }
        |> ignore

    inbox.Writer.Complete()
    Loop.run env inbox.Reader |> _.GetAwaiter().GetResult() |> ignore

    Expect.equal calls.Value 1 "one physical model attempt observes both already queued inputs"

    match semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event with
    | [ Input _; Input _; Reply _ ] ->
        Expect.sequenceEqual
            (modelAttemptRecords dir |> List.map _.basedOn)
            [ SemanticSeq 2L ]
            "dispatch is based on the frontier after queued input admission"
    | other -> failwithf "unexpected semantic history: %A" other

let ``an oversized model reply is committed only as a lossless view that fits the actual frame`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0)
    let full = String.replicate 50000 "x"

    let model: ModelClient =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response full [] None) }

    let tools = ToolRegistry.createWithAuthority authority Map.empty
    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered

    let live =
        Loop.drive
            env
            [ { inputId = InputId "large:1"
                principal = Principal "tester"
                content = [ Text "answer fully" ] } ]
        |> _.Result

    Expect.equal
        live.block
        OperationalBlock.Ready
        "the loop admits a recoverable view instead of pausing on a guessed threshold"

    let projected = delivered |> Seq.exactlyOne |> snd
    Expect.stringContains projected "exact content" "the delivered semantic reply is explicit about projection"
    let marker = "blob "
    let start = projected.IndexOf(marker, StringComparison.Ordinal)
    let hash = projected.Substring(start + marker.Length, 64)

    match (FileBlobStore.create dir).find hash |> _.Result with
    | Some(reference, bytes) ->
        Expect.equal
            reference.mediaType
            "application/vnd.galatea.model-response+json"
            "the complete ordered response is typed"

        Expect.equal
            (Json.deserialize<ModelResponsePart list> (Text.Encoding.UTF8.GetString bytes))
            [ ModelContent(Text full) ]
            "the complete ordered response is recoverable"
    | None -> failwith "the projected reply must name its durable full content"

    let events = semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event

    match Assemble.assemble env.admissionCapacity env.genesis (env.standing ()) tools.catalog events with
    | Fit _ -> ()
    | Overflow overflow -> failwithf "an admitted semantic frontier must assemble: %A" overflow

let ``an identical oversized input retry is deduplicated by its raw payload before context-sensitive admission`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0)
    let calls = ref 0

    let model: ModelClient =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1
                Task.FromResult(response "ack" [] None) }

    let tools = ToolRegistry.createWithAuthority authority Map.empty
    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered

    let input =
        { inputId = InputId "large-retry"
          principal = Principal "tester"
          content = [ Text(String.replicate 50000 "x") ] }

    let first = Loop.drive env [ input ] |> _.Result
    let before = semanticRecordsAfter dir (SemanticSeq 0L) |> List.length

    let second = Loop.drive env [ input ] |> _.Result

    let after = semanticRecordsAfter dir (SemanticSeq 0L) |> List.length

    Expect.equal after before "the duplicate adds no differently projected semantic event"
    Expect.equal calls.Value 1 "the duplicate does not create another model cadence"
    Expect.equal second.semanticState.head first.semanticState.head "the duplicate does not move the semantic frontier"

let ``a many-part tool result crosses the full loop through one bounded lossless handle`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0)
    let calls = ref 0

    let original =
        [ for index in 1..1000 -> Text(sprintf "%d:%s" index (String.replicate 100 "x")) ]

    let definition =
        ToolDefinition.create (ToolName "many_parts") "return many parts" None

    let handler: ToolRegistry.Handler =
        fun _ -> Task.FromResult(ToolOutcome.returned original)

    let tools =
        ToolRegistry.createWithAuthority authority (Map.ofList [ "many_parts", immediateEntry definition handler ])

    let model: ModelClient =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1

                if calls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "many_parts"
                                args = ToolArgs "{}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered

    let live =
        Loop.drive
            env
            [ { inputId = InputId "many:1"
                principal = Principal "tester"
                content = [ Text "call it" ] } ]
        |> _.Result

    Expect.equal calls.Value 2 "the bounded terminal result leaves the next model cadence schedulable"

    Expect.sequenceEqual (delivered |> Seq.map snd) [ "done" ] "the loop reaches its call-free reply"

    let outcome =
        semanticRecordsAfter dir (SemanticSeq 0L)
        |> List.choose (fun entry ->
            match entry.event with
            | ToolResolved(_, value) -> Some value
            | _ -> None)
        |> List.exactlyOne

    let hash =
        match outcome with
        | Returned { content = [ Referenced reference ] } -> reference.blob.hash
        | other -> failwithf "expected one composite result handle, got %A" other

    match (FileBlobStore.create dir).find hash |> _.Result with
    | Some(reference, bytes) ->
        Expect.equal reference.mediaType "application/vnd.galatea.content+json" "the complete result is typed"

        Expect.equal
            (Json.deserialize<ContentPart list> (Text.Encoding.UTF8.GetString bytes))
            original
            "the result is exact"
    | None -> failwith "the semantic handle must resolve to the complete result"

    match
        Assemble.assemble
            env.admissionCapacity
            env.genesis
            (env.standing ())
            tools.catalog
            (semanticRecordsAfter dir (SemanticSeq 0L) |> List.map _.event)
    with
    | Fit _ -> ()
    | Overflow overflow -> failwithf "the committed frontier must remain schedulable: %A" overflow

    Expect.equal live.block OperationalBlock.Ready "the loop did not need a guessed step or message limit"

let tests =
    testList
        "Galatea.App.RuntimeEndToEndTests"
        [ testList
              "e2e"
              [ testCase
                    "whole wired runtime executes an inward tool then delivers the following reply"
                    ``whole wired runtime executes an inward tool then delivers the following reply``
                testCase
                    "input arriving during a model attempt waits until the observed reply commits"
                    ``input arriving during a model attempt waits until the observed reply commits``
                testCase
                    "queued input joins the next clean frontier within a tool cadence"
                    ``queued input joins the next clean frontier within a tool cadence``
                testCase
                    "prequeued input joins the clean model frontier before dispatch"
                    ``prequeued input joins the clean model frontier before dispatch``
                testCase
                    "an oversized model reply is committed only as a lossless view that fits the actual frame"
                    ``an oversized model reply is committed only as a lossless view that fits the actual frame``
                testCase
                    "an identical oversized input retry is deduplicated by its raw payload before context-sensitive admission"
                    ``an identical oversized input retry is deduplicated by its raw payload before context-sensitive admission``
                testCase
                    "a many-part tool result crosses the full loop through one bounded lossless handle"
                    ``a many-part tool result crosses the full loop through one bounded lossless handle`` ]
          ConfigExampleTests.tests ]
