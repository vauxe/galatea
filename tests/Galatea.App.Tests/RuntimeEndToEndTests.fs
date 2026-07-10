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
        ((if text = "" then [] else [ ModelText text ])
         @ (calls |> List.map ModelToolCall))
        artifact

let private modelBinding () =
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
      constitutionDigest = Digest "e2e-constitution"
      profileSource = None
      profile = None
      profileDigest = None
      createdAt = createdAt }

let private createEnv
    (dir: string)
    (model: ModelClient)
    (tools: ToolRuntime)
    (delivered: ConcurrentQueue<SemanticSeq * string>)
    : LoopEnv =
    Store.registerAuthority dir authority "e2e-authority"
    Store.registerCatalogBindings dir (tools.catalog ()) (ToolRegistry.bindings tools)
    let blobs = FileBlobStore.create dir

    { storeDir = dir
      model = model
      tools = tools
      output =
        { deliver =
            fun sequence text ->
                delivered.Enqueue(sequence, text)
                Task.FromResult()
          stream = ignore
          notify = fun _ -> Task.FromResult() }
      clock = clock
      budget = fun () -> { chars = 16000 }
      genesis =
        fun () ->
            { constitution = [ Text "be exact" ]
              pinned = [] }
      authorityRevision = authority
      modelTimeout = TimeSpan.FromSeconds 5.0
      toolTimeout = TimeSpan.FromSeconds 5.0
      admitContent = Oversized.admitParts blobs
      admitResponse = Oversized.admitResponse blobs
      admitOutcome = Oversized.admitOutcome blobs
      outcomeReservation = Oversized.reservedOutcome
      outcomeProjection = ToolOutcomeProjection.none
      report = ignore }

let ``whole wired runtime executes an inward tool then delivers the following reply`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0) State.initial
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
            { blobs = FileBlobStore.create dir
              memory = memory
              spawnModel = model
              clock = clock
              armWake = Store.armWake dir
              budget = fun () -> { chars = 16000 }
              frameForPinned = fun pinned -> { constitution = []; pinned = pinned }
              modelTimeout = TimeSpan.FromSeconds 5.0
              toolTimeout = TimeSpan.FromSeconds 5.0
              authorityRevision = authority
              authorityPayload = "e2e-authority"
              externalTools = Map.empty
              toolAccess = []
              skillsDir = ""
              status = None
              recall = None }

    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let committedBoundary = ref None

    let env =
        { createEnv dir model tools delivered with
            outcomeProjection =
                { previewGenesis =
                    FileMemory.previewResolvedGenesis memory (fun pinned ->
                        { constitution = [ Text "be exact" ]
                          pinned = pinned })
                  apply =
                    fun committedAt attempt outcome ->
                        task {
                            let terminal = Store.readSemanticAfter dir (SemanticSeq 0L) |> List.last
                            let beforeProjection = memory.readAll().Result

                            committedBoundary.Value <-
                                Some(committedAt, attempt.callId, outcome, terminal, beforeProjection)

                            do! FileMemory.projectResolved memory committedAt attempt outcome
                        } } }

    Loop.drive
        env
        State.initial
        (SemanticSeq 0L)
        [ Input(InputId "console:1", Principal "tester", [ Text "remember this" ]) ]
    |> _.Result
    |> ignore

    Expect.equal calls.Value 2 "the model continues after the tool result and then rests"

    match committedBoundary.Value with
    | Some(committedAt, callId, outcome, terminal, beforeProjection) ->
        Expect.equal terminal.timestamp committedAt "the projection uses the exact terminal commit timestamp"
        Expect.equal terminal.event (ToolResolved(callId, outcome)) "ToolResolved is readable before projection begins"
        Expect.isEmpty beforeProjection "live memory has not advanced before semantic commit"
    | None -> failwith "the committed-effect projection hook was not observed"

    Expect.equal
        (memory.readAll().Result |> List.map (fun item -> Format.partsText item.content))
        [ "e2e fact" ]
        "tool effect ran"

    Expect.sequenceEqual (delivered |> Seq.map snd) [ "done" ] "only accepted reply text is delivered"

    Expect.equal
        (Store.readSemanticAfter dir (SemanticSeq 0L) |> List.map _.event |> List.length)
        4
        "Input, calling Reply, ToolResolved, and resting Reply are semantic history"

    let rebuilt =
        Store.readSemanticAfter dir (SemanticSeq 0L)
        |> List.map (fun record -> record.timestamp, record.event)
        |> FileMemory.current (genesis now0)

    let restarted = FileMemory.createCurrent (tmpDir ()) clock rebuilt

    Expect.equal
        (restarted.readAll().Result
         |> List.map (fun item -> item.content, item.createdAt))
        (memory.readAll().Result |> List.map (fun item -> item.content, item.createdAt))
        "a fresh live view rebuilds from genesis and semantic events alone"

let ``input committed during a model attempt stays unseen and keeps the next model step due`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0) State.initial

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

    let tools = ToolRegistry.create Map.empty
    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered
    let inbox = Channel.CreateUnbounded<AuthenticatedInput>()
    let running = Loop.run env inbox.Reader State.initial (SemanticSeq 0L)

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

    waitUntil (fun () -> Store.readSemanticAfter dir (SemanticSeq 0L) |> List.length = 2)

    Expect.equal
        (Store.readSemanticAfter dir (SemanticSeq 0L) |> List.length)
        2
        "the second ingress commits while the first model attempt remains open"

    firstReply.SetResult(response "first" [] None)

    inbox.Writer.Complete()
    Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.0)) "the loop reaches rest after the second reply"
    Expect.equal calls.Value 2 "input newer than the first attempt frontier causes another model step"

    let events = Store.readSemanticAfter dir (SemanticSeq 0L) |> List.map _.event

    match events with
    | [ Input _; Input _; Reply(firstTurn, _); Reply(secondTurn, _) ] ->
        Expect.equal firstTurn.basedOn (SemanticSeq 1L) "the first reply records only the input it observed"
        Expect.equal secondTurn.basedOn (SemanticSeq 3L) "the next reply observes the newer input and prior reply"
    | other -> failwithf "unexpected semantic history: %A" other

let ``an oversized model reply is committed only as a lossless view that fits the actual frame`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0) State.initial
    let full = String.replicate 50000 "x"

    let model: ModelClient =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response full [] None) }

    let tools = ToolRegistry.create Map.empty
    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered

    let live =
        Loop.drive
            env
            State.initial
            (SemanticSeq 0L)
            [ Input(InputId "large:1", Principal "tester", [ Text "answer fully" ]) ]
        |> _.Result

    Expect.isFalse live.modelPaused "the loop admits a recoverable view instead of pausing on a guessed threshold"
    let projected = delivered |> Seq.exactlyOne |> snd
    Expect.stringContains projected "response text preview" "the delivered semantic reply is explicit about projection"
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
            [ ModelText full ]
            "the complete ordered response is recoverable"
    | None -> failwith "the projected reply must name its durable full content"

    let events = Store.readSemanticAfter dir (SemanticSeq 0L) |> List.map _.event

    match Assemble.assemble (env.budget ()) (env.genesis ()) (tools.catalog ()) events with
    | Fit _ -> ()
    | Overflow overflow -> failwithf "an admitted semantic frontier must assemble: %A" overflow

let ``an identical oversized input retry is deduplicated by its raw payload before context-sensitive admission`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0) State.initial
    let calls = ref 0

    let model: ModelClient =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1
                Task.FromResult(response "ack" [] None) }

    let tools = ToolRegistry.create Map.empty
    let delivered = ConcurrentQueue<SemanticSeq * string>()
    let env = createEnv dir model tools delivered

    let input =
        Input(InputId "large-retry", Principal "tester", [ Text(String.replicate 50000 "x") ])

    let first = Loop.drive env State.initial (SemanticSeq 0L) [ input ] |> _.Result
    let before = Store.readSemanticAfter dir (SemanticSeq 0L) |> List.length

    let second =
        Loop.drive env first.semanticState first.watermark [ input ] |> _.Result

    let after = Store.readSemanticAfter dir (SemanticSeq 0L) |> List.length

    Expect.equal after before "the duplicate adds no differently projected semantic event"
    Expect.equal calls.Value 1 "the duplicate does not create another model cadence"
    Expect.equal second.watermark first.watermark "the duplicate does not move the semantic frontier"

let ``a many-part tool result crosses the full loop through one bounded lossless handle`` () =
    let dir = tmpDir ()
    Store.init dir
    Store.createGenesis dir (genesis now0) State.initial
    let calls = ref 0

    let original =
        [ for index in 1..1000 -> Text(sprintf "%d:%s" index (String.replicate 100 "x")) ]

    let definition =
        ToolDefinition.create (ToolName "many_parts") "return many parts" None

    let handler: ToolRegistry.Handler = fun _ -> Task.FromResult(Returned original)

    let tools = ToolRegistry.create (Map.ofList [ "many_parts", (definition, handler) ])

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
            State.initial
            (SemanticSeq 0L)
            [ Input(InputId "many:1", Principal "tester", [ Text "call it" ]) ]
        |> _.Result

    Expect.equal calls.Value 2 "the bounded terminal result leaves the next model cadence schedulable"
    Expect.sequenceEqual (delivered |> Seq.map snd) [ "done" ] "the loop reaches its call-free reply"

    let outcome =
        Store.readSemanticAfter dir (SemanticSeq 0L)
        |> List.choose (fun entry ->
            match entry.event with
            | ToolResolved(_, value) -> Some value
            | _ -> None)
        |> List.exactlyOne

    let hash =
        match outcome with
        | Returned [ Text marker ] ->
            let prefix = "blob "
            let start = marker.IndexOf(prefix, StringComparison.Ordinal)
            marker.Substring(start + prefix.Length, 64)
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
            (env.budget ())
            (env.genesis ())
            (tools.catalog ())
            (Store.readSemanticAfter dir (SemanticSeq 0L) |> List.map _.event)
    with
    | Fit _ -> ()
    | Overflow overflow -> failwithf "the committed frontier must remain schedulable: %A" overflow

    Expect.isFalse live.modelPaused "the loop did not need a guessed step or message limit"

let tests =
    testList
        "Galatea.App.RuntimeEndToEndTests"
        [ testList
              "e2e"
              [ testCase
                    "whole wired runtime executes an inward tool then delivers the following reply"
                    ``whole wired runtime executes an inward tool then delivers the following reply``
                testCase
                    "input committed during a model attempt stays unseen and keeps the next model step due"
                    ``input committed during a model attempt stays unseen and keeps the next model step due``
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
