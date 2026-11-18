module Galatea.Runtime.CompactionTests

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private reply text =
    billedResponse 10L 10L [ ModelItem.Text(body text) ]

let private admitMsg store root selector id text = admitAt store root [] selector id text
let private req store session = sessionRequest store session []

let private envelopeFor (turn: TurnRequest) itemCount outTokens raw =
    Some
        { startIndex = turn.conversation.Length
          itemCount = itemCount
          outputTokens = outTokens
          dialect = turn.binding.dialect
          model = turn.binding.model
          prefixDigest = turn.prefixDigest
          predecessorsRemoved = false
          content = exact raw }

let private seedHistory nativeContent (store: Store) root =
    let mutable session = None

    for number in 1..3 do
        let receipt =
            admit store root (string number) (String.replicate 4000 (string number))

        session <- Some receipt.session
        let turn = req store receipt.session
        let _, observation = store.BeginModelStep(turn, now ()) |> ok
        let baseReply = reply (String.replicate 1000 (string number))

        let result =
            match nativeContent with
            | Some native ->
                { baseReply with
                    envelope = envelopeFor turn 1 baseReply.usage.outputTokens (native number) }
            | None -> baseReply

        store.CommitTurn(limits, observation.id, result, noTools, now ())
        |> ok
        |> ignore

    session.Value

let private seedWithEnvelopes store root =
    seedHistory (Some(fun number -> "native-" + string number)) store root

let private seed store root = seedHistory None store root

let private seedToolHistory messages (store: Store) root =
    let workDecl = declaration "work"
    let resultBody = body (String.replicate 10_000 "r")
    let mutable session = None

    for index, text in List.indexed messages do
        let receipt =
            admitAt store root [ "work"; "open" ] "tool-history" ("tool-history-" + string index) text

        session <- Some receipt.session
        let turn = sessionRequest store receipt.session [ workDecl ]
        let _, observation = store.BeginModelStep(turn, now ()) |> ok

        let output =
            { reply "" with
                items = [ toolCallArgs (string index) "work" "{}" ]
                envelope = envelopeFor turn 1 (Some 10L) "native-call" }

        let _, children, _ =
            store.CommitTurn(limits, observation.id, output, allowExec, now ()) |> ok

        let _, running = store.StartTool(children.Head.id, now ()) |> ok

        store.CompleteTool(limits, running.id, CallOutcome.Returned(Some resultBody), now ())
        |> ok
        |> ignore

        let _, nextObs = store.BeginModelStep(req store receipt.session, now ()) |> ok

        store.CommitTurn(limits, nextObs.id, reply "Result observed.", noTools, now ())
        |> ok
        |> ignore

    session.Value

let private compact (store: Store) session =
    let r = req store session

    store.CompactionRequest(r, r.conversation.Length - r.inputs.Length, 128_000L, 96_000L, limits)
    |> ok
    |> Option.get

let private completeSummary (store: Store) planned summary =
    let _, observation = store.BeginCompaction(planned, now ()) |> ok

    store.CompleteCompaction(limits, observation.id, CallOutcome.Returned(reply summary), now ())
    |> ok
    |> ignore

    observation.id

let private cutOf (r: TurnRequest) =
    match r.purpose with
    | ModelPurpose.Compact cut -> cut
    | _ -> failtest "expected compaction"

let private compactionResult (store: Store) session id =
    (store.ModelDiagnostics(session, Some id) |> ok).compaction.Value.result.Value

let private userPreviews items =
    items
    |> List.choose (function
        | TranscriptItem.Input(InputSource.User, value) -> Some(Content.preview value)
        | _ -> None)

let private settings model =
    { execSettings [] model with
        context =
            { ContextPolicy.defaults with
                windowTokens = 5_000L
                thresholdTokens = 2_500L }
        operationTimeout = TimeSpan.FromSeconds 3.
        inlineResultBytes = 16_384L
        limits =
            { ExecutionLimits.defaults with
                maxOutputTokens = 128L } }

let tests =
    testList
        "compaction"
        [ testList
              "integration"
              [ storeTest
                    "context-limit stop preserves partial work and forces compaction before continuing"
                    (fun store root ->
                        task {
                            let mutable turns = 0
                            let mutable compacted = false

                            let model =
                                modelTurn (fun _ turnReq _ ->
                                    match turnReq.purpose with
                                    | ModelPurpose.Compact _ ->
                                        compacted <- true
                                        Task.FromResult(CallOutcome.Returned(reply "Earlier work."))
                                    | ModelPurpose.Respond ->
                                        turns <- turns + 1

                                        let answer =
                                            match turns with
                                            | 1 -> reply (String.replicate 3000 "a")
                                            | 2 ->
                                                { reply "Partial result before context filled." with
                                                    stopReason = StopReason.ContextLimit }
                                            | _ ->
                                                Expect.isTrue
                                                    compacted
                                                    "context stop forces compaction despite a low local estimate"

                                                Expect.isTrue
                                                    (turnReq.conversation
                                                     |> List.exists (function
                                                         | TranscriptItem.Input(_, item) ->
                                                             (Content.preview item).Contains("Earlier work.")
                                                         | _ -> false))
                                                    "the selected summary enters the continued request"

                                                reply "Finished."

                                        Task.FromResult(CallOutcome.Returned answer))

                            let execution =
                                Execution(
                                    store,
                                    { settings model with
                                        context = ContextPolicy.defaults }
                                )

                            let first = admit store root "first" (String.replicate 4000 "b")
                            do! execution.RunUntilIdle(first.session, CancellationToken.None)
                            admit store root "second" "continue" |> ignore
                            do! execution.RunUntilIdle(first.session, CancellationToken.None)
                            Expect.equal turns 3 "one partial turn and one continuation"
                            Expect.isTrue compacted "summary ran"

                            Expect.isFalse
                                (store.Controls first.session |> ok).compactRequested
                                "compaction request was fulfilled"
                        })
                testCase "a bounded prefix preserves user originals and rebased native tail after reopening" (fun () ->
                    temporarySync (fun root ->
                        let session, expected =
                            use store = Store.openDirectory root |> ok
                            let session = seedWithEnvelopes store root
                            let ordinary = req store session

                            let planned =
                                store.CompactionRequest(
                                    ordinary,
                                    ordinary.conversation.Length - 2,
                                    128_000L,
                                    96_000L,
                                    limits
                                )
                                |> ok
                                |> Option.get

                            Expect.isEmpty planned.tools "summary cannot invoke tools"
                            Expect.isEmpty planned.envelopes "portable compaction drops envelopes"
                            let cut = cutOf planned
                            let prior, native = store.Conversation(session, limits) |> ok
                            let tail = prior |> List.skip cut.itemCount
                            let retained = prior[2] :: tail

                            let retainedEnvelopes =
                                SessionContext.retainedEnvelopes cut.itemCount prior.Length 2 native

                            Expect.equal retainedEnvelopes.Length 1 "the recent native response survives"
                            Expect.equal tail.Length 2 "the latest complete exchange remains exact"
                            let obsId = completeSummary store planned "Task and decisions."

                            let history, envelopes = store.Conversation(session, limits) |> ok
                            Expect.equal history.Tail retained "retained tail is unchanged"
                            Expect.equal envelopes retainedEnvelopes "safe spans are committed with the checkpoint"

                            Expect.equal
                                history.Length
                                (1 + retained.Length)
                                "summary precedes originals and retained exchange"

                            let next = req store session
                            let result = compactionResult store session obsId

                            Expect.equal
                                (result.GetProperty("estimated_input_tokens_after").GetInt64())
                                (Context.estimate next)
                                "a bounded cutoff includes the complete retained native tail in its estimate"

                            let nextPlan =
                                store.CompactionRequest(next, next.conversation.Length, 128_000L, 96_000L, limits)
                                |> ok
                                |> Option.get

                            Expect.equal
                                (cutOf nextPlan).itemCount
                                history.Length
                                "retained cutoff is rebased with the context"

                            session, (history, envelopes)

                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.Conversation(session, limits) |> ok)
                            expected
                            "reopen uses committed summary"))
                storeCase
                    "compaction excludes native spans crossing its cut and unanchored reasoning"
                    (fun store root ->
                        let session = seedWithEnvelopes store root
                        let original = req store session
                        let envelope = original.envelopes |> List.last

                        let malformed =
                            [ { envelope with
                                  startIndex = 3
                                  itemCount = 2 }
                              { envelope with
                                  startIndex = 6
                                  itemCount = 1 }
                              { envelope with itemCount = 0 }
                              { envelope with
                                  itemCount = Int32.MaxValue } ]

                        let planned =
                            store.CompactionRequest(
                                { original with
                                    envelopes = original.envelopes @ malformed },
                                original.conversation.Length - 2,
                                128_000L,
                                96_000L,
                                limits
                            )
                            |> ok
                            |> Option.get

                        let cut = cutOf planned
                        Expect.equal cut.itemCount 4 "cut remains between complete turns"

                        Expect.isEmpty
                            (SessionContext.retainedEnvelopes
                                cut.itemCount
                                (original.conversation.Length - 2)
                                3
                                malformed)
                            "no span outside the retained history survives")
                testCase "user originals survive large tool results repeated compaction cleanup and restart" (fun () ->
                    temporarySync (fun root ->
                        let messages =
                            [ "Keep the original public API."
                              "Correction: change only the internal implementation."
                              "Continue with that constraint." ]

                        let session, selected, savedDiagnostics =
                            use store = Store.openDirectory root |> ok
                            let session = seedToolHistory messages store root
                            let before, native = store.Conversation(session, limits) |> ok
                            let planned = compact store session
                            let cut = cutOf planned
                            Expect.equal cut.itemCount before.Length "the latest complete boundary is selected"

                            let _, observation = store.BeginCompaction(planned, Instant 100L) |> ok
                            let pending = store.ModelDiagnostics(session, Some observation.id) |> ok
                            Expect.isNone pending.compaction.Value.result "an unfinished call has no success result"
                            Expect.isNone pending.elapsed_ms "an unfinished call has no duration"

                            store.CompleteCompaction(
                                limits,
                                observation.id,
                                CallOutcome.Returned(reply "Work so far."),
                                Instant 125L
                            )
                            |> ok
                            |> ignore

                            let continued = req store session

                            let originals =
                                before
                                |> List.filter (function
                                    | TranscriptItem.Input(InputSource.User, _) -> true
                                    | _ -> false)

                            Expect.equal
                                continued.conversation
                                (continued.conversation.Head :: (originals @ (before |> List.skip cut.itemCount)))
                                "originals precede the exact recent tail"

                            Expect.equal
                                continued.envelopes
                                (SessionContext.retainedEnvelopes
                                    cut.itemCount
                                    before.Length
                                    (1 + originals.Length)
                                    native)
                                "native calls move with their complete exchanges"

                            Expect.isTrue (Context.closed continued.conversation) "native pairing remains valid"
                            let diagnostics = store.ModelDiagnostics(session, Some observation.id) |> ok
                            let result = diagnostics.compaction.Value.result.Value

                            Expect.equal
                                (result.GetProperty("status").GetString())
                                "installed"
                                "installation is recorded"

                            Expect.equal
                                (result.GetProperty("estimated_input_tokens_after").GetInt64())
                                (Context.estimate continued)
                                "the saved projection matches the installed request"

                            Expect.equal diagnostics.elapsed_ms (Some 25L) "duration reuses invocation timestamps"

                            Expect.equal
                                (result.GetProperty("retained_user_count").GetInt32())
                                originals.Length
                                "retained original count"

                            Expect.isNone
                                (store.CompactionRequest(
                                    continued,
                                    continued.conversation.Length,
                                    128_000L,
                                    96_000L,
                                    limits
                                 )
                                 |> ok)
                                "unchanged summarized history cannot trigger another compaction"

                            admitMsg store root "tool-history" "after-compaction" "Keep going." |> ignore
                            let _, nextTurn = store.BeginModelStep(req store session, now ()) |> ok

                            store.CommitTurn(limits, nextTurn.id, reply (String.replicate 10000 "a"), noTools, now ())
                            |> ok
                            |> ignore

                            let nextObsId = completeSummary store (compact store session) "Updated handoff."
                            let selected = store.Conversation(session, limits) |> ok

                            Expect.equal
                                (userPreviews (fst selected))
                                (messages @ [ "Keep going." ])
                                "original user order retained"

                            store.CleanHistory(0L, 1024) |> ok |> ignore
                            session, selected, (store.ModelDiagnostics(session, Some nextObsId) |> ok)

                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.Conversation(session, limits) |> ok)
                            selected
                            "cleanup and restart preserve originals"

                        let call = CallId.tryParse savedDiagnostics.call_id |> ok
                        let diagnostics = reopened.ModelDiagnostics(session, Some call) |> ok
                        let actualRes = diagnostics.compaction.Value.result.Value
                        let savedRes = savedDiagnostics.compaction.Value.result.Value

                        Expect.equal
                            (actualRes.GetProperty("retained_user_count").GetInt32())
                            (savedRes.GetProperty("retained_user_count").GetInt32())
                            "retention diagnostics survive restart"

                        Expect.equal
                            (actualRes.GetRawText())
                            (savedRes.GetRawText())
                            "completion diagnostics survive restart"))
                testCase "actual summary size controls whole-message retention below the trigger" (fun () ->
                    for summary, retainedCount in
                        [ String.replicate 512 "s", 2
                          String.replicate 5000 "s", 1
                          String.replicate 9000 "s", 0
                          String.replicate 1800 "界", 0
                          String.replicate 600 "😀", 1 ] do
                        withStoreSync (fun store root ->
                            let session = seedWithEnvelopes store root
                            let ordinary = req store session
                            let history, _ = store.Conversation(session, limits) |> ok

                            let planned =
                                store.CompactionRequest(ordinary, history.Length, 128_000L, 2_800L, limits)
                                |> ok
                                |> Option.get

                            Expect.isFalse
                                ((Content.preview planned.prefix).Contains("UTF-8 bytes"))
                                "handoff instructions do not impose a separate summary length"

                            let obsId = completeSummary store planned summary
                            let continued = req store session

                            let originals =
                                [ 0; 2; 4 ] |> List.skip (3 - retainedCount) |> List.map (fun i -> history[i])

                            Expect.equal continued.conversation.Tail originals "newest complete originals retained"

                            Expect.isLessThanOrEqual
                                (Context.estimate continued)
                                2_800L
                                "replacement is below trigger"

                            Expect.isLessThan
                                (Context.estimate continued)
                                (Context.estimate ordinary)
                                "request shrinks"

                            let result = compactionResult store session obsId
                            Expect.equal (result.GetProperty("status").GetString()) "installed" "summary accepted"

                            Expect.equal
                                (result.GetProperty("estimated_input_tokens_after").GetInt64())
                                (Context.estimate continued)
                                "diagnostics measure the actual selection"

                            Expect.equal
                                (result.GetProperty("retained_user_count").GetInt32())
                                retainedCount
                                "installed count"))
                storeCase "user originals have no independent twenty-thousand unit ceiling" (fun store root ->
                    let messages = [ "Old constraint."; String.replicate 24000 "u" ]
                    let session = seedToolHistory messages store root
                    completeSummary store (compact store session) "Current constraints." |> ignore

                    Expect.equal
                        (userPreviews (req store session).conversation)
                        messages
                        "large user input fits request budget")
                storeCase "oversized newer user text does not retain older corrections alone" (fun store root ->
                    let session =
                        seedToolHistory [ "Old constraint."; String.replicate 24000 "u" ] store root

                    let ordinary = req store session

                    let planned =
                        store.CompactionRequest(ordinary, ordinary.conversation.Length, 128_000L, 4_000L, limits)
                        |> ok
                        |> Option.get

                    completeSummary store planned "The current constraints." |> ignore

                    Expect.isEmpty
                        (userPreviews (req store session).conversation)
                        "stops at newest message that cannot fit")
                storeCase "mandatory context and pending guidance consume the replacement budget" (fun store root ->
                    store.Configure
                        { ExecutionLimits.defaults with
                            maxOutputTokens = 128L }

                    let session = seed store root
                    let guidance = admit store root "pending" (String.replicate 1000 "g")

                    let ordinary =
                        req store session
                        |> withFacts (fun f ->
                            { f with
                                prefix = body (String.replicate 16000 "i") })

                    let historyLength = ordinary.conversation.Length - ordinary.inputs.Length

                    let planned =
                        store.CompactionRequest(ordinary, historyLength, 5_200L, 4_800L, limits)
                        |> ok
                        |> Option.get

                    Expect.isEmpty planned.inputs "the summary cannot consume new guidance"
                    completeSummary store planned "Earlier work." |> ignore

                    Expect.isTrue
                        (store.PendingInputs session
                         |> ok
                         |> List.exists (fun input -> input.id = guidance.entry))
                        "guidance remains exact and pending"

                    let continued =
                        req store session |> withFacts (fun f -> { f with prefix = ordinary.prefix })

                    Expect.isLessThanOrEqual
                        (Context.estimate continued)
                        4_800L
                        "instructions and guidance count toward target"

                    Expect.equal
                        (store.Conversation(session, limits) |> ok |> fst).Length
                        1
                        "no room for original copies")
                storeCase
                    "a fitting summary above the retention target does not restore optional originals"
                    (fun store root ->
                        let session = seed store root
                        let ordinary = req store session

                        let planned =
                            store.CompactionRequest(ordinary, ordinary.conversation.Length, 128_000L, 1_200L, limits)
                            |> ok
                            |> Option.get

                        let obsId = completeSummary store planned (String.replicate 6000 "s")
                        let continued = req store session
                        Expect.equal continued.conversation.Length 1 "only the summary is selected"

                        Expect.isLessThan
                            (Context.estimate continued)
                            (Context.estimate ordinary)
                            "the request shrinks"

                        Expect.isFalse
                            (store.Controls session |> ok).paused
                            "a soft threshold does not block a fitting summary"

                        let result = compactionResult store session obsId
                        Expect.equal (result.GetProperty("status").GetString()) "installed" "installation is recorded"

                        Expect.equal
                            (result.GetProperty("retained_user_count").GetInt32())
                            0
                            "no originals refill the request")
                storeCase "an oversized summary preserves the original tool results" (fun store root ->
                    let session = seedToolHistory [ "u1"; "u2"; "u3"; "u4"; "u5"; "u6" ] store root
                    let before = store.Conversation(session, limits) |> ok
                    let observations = store.Observations() |> ok
                    let request = req store session

                    let plan window =
                        store.CompactionRequest(request, request.conversation.Length, window, 6_000L, limits)

                    let completePrompt = plan 32_000L |> ok |> Option.get

                    Expect.equal
                        completePrompt.conversation
                        (fst before)
                        "a fitting prompt contains the original results"

                    Expect.equal
                        (plan 15_000L)
                        (Error
                            "The eligible history prefix exceeds the summary model context window. Previous context remains selected.")
                        "the narrower window refuses the complete summary prompt"

                    Expect.equal
                        (store.Conversation(session, limits) |> ok)
                        before
                        "planning refusal preserves the original context"

                    Expect.equal (store.Observations() |> ok) observations "no summary model request starts")
                storeCase "summary shrink compares both requests without the usage anchor" (fun store root ->
                    let session = (admit store root "anchor-input" (String.replicate 1_200 "u")).session
                    let prefix = body (String.replicate 8_400 "h")

                    let taskRequest () =
                        let request = req store session

                        { request with
                            facts =
                                { request.facts with
                                    prefix = prefix
                                    prefixDigest = "long-fixed-prefix" } }

                    let _, observation = store.BeginModelStep(taskRequest (), now ()) |> ok

                    store.CommitTurn(
                        limits,
                        observation.id,
                        billedResponse 1_350L 10L [ ModelItem.Text(body "ack") ],
                        noTools,
                        now ()
                    )
                    |> ok
                    |> ignore

                    let ordinary = taskRequest ()
                    let current = store.Session session |> ok |> Option.get
                    let _, _, _, _, anchor = store.RequestContext current |> ok
                    let usedAnchor, anchoredEstimate = Context.breakdownWith anchor ordinary
                    Expect.isTrue usedAnchor "ordinary dispatch can reuse the previous model usage"

                    let planned =
                        store.CompactionRequest(ordinary, ordinary.conversation.Length, 128_000L, 1_200L, limits)
                        |> ok
                        |> Option.get

                    let cut = cutOf planned
                    let before = Context.estimate ordinary

                    Expect.isLessThan
                        anchoredEstimate.total
                        cut.requiredTokens
                        "the mixed estimates would refuse this summary"

                    Expect.equal cut.originalTokens before "shrink uses the unanchored original estimate"
                    Expect.equal cut.maxInputTokens (before - 1L) "replacement must be smaller on the same basis"

                    let observationId = completeSummary store planned "Continue the recorded work."
                    let result = compactionResult store session observationId
                    let after = Context.estimate (taskRequest ())

                    Expect.equal
                        (result.GetProperty("status").GetString())
                        "installed"
                        "short summary replaces the history"

                    Expect.equal
                        (result.GetProperty("estimated_input_tokens_after").GetInt64())
                        after
                        "diagnostics match the replacement"

                    Expect.isLessThan after before "the rebuilt request is smaller"

                    let current = store.Session session |> ok |> Option.get
                    let _, _, _, _, anchorAfter = store.RequestContext current |> ok
                    Expect.isNone anchorAfter "the installed summary invalidates the previous response usage")
                storeCase
                    "compaction fits a 1 KiB inline content limit and keeps whole source identities"
                    (fun store root ->
                        let mutable session = None
                        let sources = ResizeArray<string>()

                        for index in 1..80 do
                            let receipt = admit store root (sprintf "index-%d" index) "hi"
                            session <- Some receipt.session
                            let request = req store receipt.session
                            let _, observation = store.BeginModelStep(request, now ()) |> ok

                            let input = List.exactlyOne request.inputs
                            sources.Add(sprintf "item %d: %s" sources.Count (EntryId.toText input))
                            sources.Add(sprintf "item %d: %s" sources.Count (CallId.toText observation.id))

                            store.CommitTurn(limits, observation.id, reply "yo", noTools, now ())
                            |> ok
                            |> ignore

                        let session = session.Value
                        let request = req store session

                        let inlineLimits inlineBytes =
                            { limits with
                                maxInlineUtf8Bytes = inlineBytes }

                        let plan inlineBytes =
                            store.CompactionRequest(
                                request,
                                request.conversation.Length,
                                128_000L,
                                96_000L,
                                inlineLimits inlineBytes
                            )
                            |> ok
                            |> Option.get

                        let inlineLimit = 1_024L
                        let planned = plan inlineLimit
                        let prompt = Content.preview planned.prefix

                        let retained =
                            prompt.Split('\n')
                            |> Array.filter (fun line -> line.StartsWith("item ", StringComparison.Ordinal))

                        Expect.isNonEmpty retained "the index contains source identities"
                        Expect.isLessThan retained.Length sources.Count "the byte limit removes entries"

                        let newest = sources[sources.Count - 1]

                        Expect.equal retained[retained.Length - 1] newest "the newest identity is retained"

                        Expect.isTrue
                            (retained |> Array.forall sources.Contains)
                            "each retained index line is complete"

                        Expect.isLessThanOrEqual
                            (int64 (Utf8.byteCount prompt))
                            inlineLimit
                            "the full prompt stays within the byte limit even with many sources"

                        let indexStart = prompt.IndexOf(retained[0], StringComparison.Ordinal)
                        let exactPrompt = prompt.Substring(0, indexStart) + newest

                        Expect.equal
                            (Content.preview (plan (int64 (Utf8.byteCount exactPrompt))).prefix)
                            exactPrompt
                            "the latest identity stays when the instruction and one line fit exactly"

                        let _, observation = store.BeginCompaction(planned, now ()) |> ok

                        store.CompleteCompaction(
                            inlineLimits inlineLimit,
                            observation.id,
                            CallOutcome.Returned(reply "Earlier work."),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let result = compactionResult store session observation.id
                        Expect.equal (result.GetProperty("status").GetString()) "installed" "the summary fits")
                storeCase "oversized summary instructions refuse compaction without a store failure" (fun store root ->
                    let session = seed store root
                    let ordinary = req store session
                    let before = store.Conversation(session, limits) |> ok
                    let observations = store.Observations() |> ok

                    Expect.isError
                        (store.CompactionRequest(
                            ordinary,
                            ordinary.conversation.Length,
                            128_000L,
                            96_000L,
                            { limits with
                                maxInlineUtf8Bytes = 512L }
                        ))
                        "bounded prompt construction returns an explicit refusal"

                    Expect.equal
                        (store.Conversation(session, limits) |> ok)
                        before
                        "the selected context remains intact"

                    Expect.equal (store.Observations() |> ok) observations "no summary call was admitted")
                storeCase "summary header and multibyte text must fit the content limit together" (fun store root ->
                    let session = seed store root
                    let before = store.Conversation(session, limits) |> ok

                    completeSummary store (compact store session) (String.replicate 21845 "界")
                    |> ignore

                    Expect.equal
                        (store.Conversation(session, limits) |> ok)
                        before
                        "overflow response cannot replace context"

                    Expect.isTrue
                        (store.Controls session |> ok).paused
                        "content overflow is a recoverable compaction failure")
                storeCase
                    "oversized compaction output preserves context and records a bounded failure"
                    (fun store root ->
                        let session = seed store root
                        let before = store.Conversation(session, limits) |> ok
                        let _, observation = store.BeginCompaction(compact store session, now ()) |> ok

                        let output =
                            { reply "unused" with
                                items = List.replicate 2 (ModelItem.Text(body (String.replicate 40000 "x"))) }

                        let completed =
                            store.CompleteCompaction(limits, observation.id, CallOutcome.Returned output, now ())
                            |> ok

                        Expect.equal
                            (store.Conversation(session, limits) |> ok)
                            before
                            "context references are not replaced"

                        Expect.isTrue
                            (store.Controls session |> ok).paused
                            "compaction failure requires explicit resume"

                        Expect.equal completed.usage output.usage "rejected payload still records usage"

                        match completed.outcome with
                        | Some(CallOutcome.Failed problem) ->
                            Expect.equal problem.kind ProblemKind.ContentLimit "oversize is explicit"
                        | other -> failtestf "Expected bounded output failure: %A" other

                        Expect.isLessThan
                            (Serialization.encode completed).Length
                            10000
                            "raw oversized response is not retained")
                storeCase
                    "native envelopes and compaction cuts require complete fields and round-trip exactly"
                    (fun store root ->
                        let session = seedWithEnvelopes store root
                        let envelope = (req store session).envelopes |> List.last
                        let cut = cutOf (compact store session)

                        let removeField name value =
                            let json = JsonNode.Parse(Serialization.encode value) |> nonNull
                            json.AsObject().Remove(name) |> ignore
                            Utf8.encode (json.ToJsonString())

                        for provenance in [ false; true ] do
                            let original =
                                { envelope with
                                    predecessorsRemoved = provenance }

                            Expect.equal
                                (Serialization.encode original |> Serialization.decode<NativeEnvelope>)
                                original
                                "round-trip"

                        Expect.equal
                            (Serialization.encode cut |> Serialization.decode<CompactionCut>)
                            cut
                            "cut round-trips"

                        for field in [ "predecessorsRemoved"; "outputTokens" ] do
                            Expect.throws
                                (fun () ->
                                    removeField field envelope |> Serialization.decode<NativeEnvelope> |> ignore)
                                "envelope field"

                        for field in
                            [ "itemCount"
                              "originalTokens"
                              "requiredTokens"
                              "maxInputTokens"
                              "targetTokens" ] do
                            Expect.throws
                                (fun () -> removeField field cut |> Serialization.decode<CompactionCut> |> ignore)
                                "cut field")
                storeCase "summary context replacement is atomic with its history record" (fun store root ->
                    let session = seedWithEnvelopes store root
                    let before = store.Conversation(session, limits) |> ok
                    let _, observation = store.BeginCompaction(compact store session, now ()) |> ok

                    let change sql =
                        store.Transact(fun tx -> StoreRecords.execute tx sql []) |> ok |> ignore

                    change
                        "CREATE TEMP TRIGGER refuse_summary BEFORE INSERT ON session_context WHEN NEW.input_id IN (SELECT id FROM entries WHERE kind = 'summary') BEGIN SELECT RAISE(ABORT, 'summary context failed'); END;"

                    let complete () =
                        store.CompleteCompaction(
                            limits,
                            observation.id,
                            CallOutcome.Returned(reply "Summary."),
                            now ()
                        )

                    Expect.throwsT<StoreFailure>
                        (fun () -> complete () |> ignore)
                        "summary insertion failure aborts replacement"

                    Expect.equal
                        (store.Conversation(session, limits) |> ok)
                        before
                        "prior context and native envelopes remain intact"

                    Expect.isNone
                        (store.Observations() |> ok |> List.last).outcome
                        "summary response is not falsely committed"

                    change "DROP TRIGGER refuse_summary;"
                    complete () |> ok |> ignore

                    Expect.equal
                        (store.Conversation(session, limits) |> ok |> fst |> List.length)
                        4
                        "summary and fitting originals")
                testCase "invalid summaries preserve context and suspend without an automatic retry" (fun () ->
                    for invalid in
                        [ CallOutcome.Returned
                              { reply "" with
                                  items = [ ModelItem.Invalid "broken item" ] }
                          CallOutcome.Returned(reply (String.replicate 20000 "x"))
                          CallOutcome.Failed(Problem.create (body "provider failed"))
                          CallOutcome.Refused(Problem.create (body "try again")) ] do
                        withStoreSync (fun store root ->
                            let session = seedWithEnvelopes store root
                            let before = store.Conversation(session, limits) |> ok
                            let call, observation = store.BeginCompaction(compact store session, now ()) |> ok

                            store.CompleteCompaction(limits, observation.id, invalid, now ())
                            |> ok
                            |> ignore

                            Expect.equal
                                (store.Conversation(session, limits) |> ok)
                                before
                                "transcript and envelopes survive"

                            Expect.equal
                                (store.CallState call.id |> ok)
                                CallState.Settled
                                "failed summary cannot retry itself"

                            Expect.isTrue (store.Controls session |> ok).paused "failure requires explicit resume"

                            Expect.isFalse
                                (store.Controls session |> ok).compactRequested
                                "no automatic retry request remains"

                            Expect.equal
                                (store.Observations()
                                 |> ok
                                 |> List.filter (fun item -> item.id = call.id)
                                 |> List.length)
                                1
                                "one provider request"

                            Expect.isTrue
                                (store.PendingInputs session
                                 |> ok
                                 |> List.exists (fun i ->
                                     i.kind = InputKind.Notice
                                     && (Content.preview i.content).Contains "Previous context remains selected"))
                                "failure is retained"

                            let result = compactionResult store session call.id

                            Expect.equal
                                (result.GetProperty("status").GetString())
                                "failed"
                                "failed replacements identifiable"

                            Expect.isFalse
                                (String.IsNullOrWhiteSpace(result.GetProperty("failure").GetString()))
                                "failure has reason"

                            Expect.equal
                                (result.GetProperty("estimated_input_tokens_after").ValueKind)
                                JsonValueKind.Null
                                "null estimate"))
                storeCase
                    "compaction preserves unconsumed native results and their calls outside its cut"
                    (fun store root ->
                        seed store root |> ignore
                        let receipt = admit store root "first" (String.replicate 4000 "x")
                        let turn = sessionRequest store receipt.session [ declaration "work" ]
                        let _, observation = store.BeginModelStep(turn, now ()) |> ok

                        let returned =
                            { reply "" with
                                items = [ toolCallArgs "work-1" "work" "{}" ]
                                envelope = envelopeFor turn 1 (Some 10L) "native-tool-response" }

                        let _, children, _ =
                            store.CommitTurn(limits, observation.id, returned, allowExec, now ()) |> ok

                        let _, running = store.StartTool(children.Head.id, now ()) |> ok

                        store.CompleteTool(
                            limits,
                            running.id,
                            CallOutcome.Returned(Some(body (String.replicate 4000 "result"))),
                            now ()
                        )
                        |> ok
                        |> ignore

                        let guidance = admit store root "guidance" "keep the new requirement"
                        let planned = compact store receipt.session

                        Expect.isTrue
                            (Context.closed planned.conversation)
                            "summary request contains complete native pairs"

                        Expect.isEmpty planned.inputs "summary consumes no pending observations"

                        Expect.isFalse
                            (planned.conversation
                             |> List.exists (function
                                 | TranscriptItem.ToolResult _ -> true
                                 | _ -> false))
                            "unseen results cannot be summarized"

                        let pendingBefore = store.PendingInputs receipt.session |> ok
                        completeSummary store planned "The completed tool result." |> ignore
                        let pending = store.PendingInputs receipt.session |> ok

                        Expect.equal
                            (pending |> List.map _.id)
                            (pendingBefore |> List.map _.id)
                            "tool result and steering remain exact"

                        Expect.isTrue
                            (pending |> List.exists (fun input -> input.id = guidance.entry))
                            "guidance survives"

                        let selected, native = store.Conversation(receipt.session, limits) |> ok

                        Expect.equal
                            selected.Length
                            6
                            "summary, retained user originals and pending tool round remain selected"

                        Expect.equal native.Length 1 "the native tool response remains available"
                        Expect.equal native.Head.startIndex 5 "the native span moves with its retained tool request"
                        Expect.isTrue native.Head.predecessorsRemoved "native replay sees the removed predecessor"

                        store.CleanHistory(0L, 1024) |> ok |> ignore

                        Expect.equal
                            (store.Conversation(receipt.session, limits) |> ok)
                            (selected, native)
                            "retention pins active sources"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.Conversation(receipt.session, limits) |> ok)
                            (selected, native)
                            "rebased references survive")
                storeCase "oversized mandatory guidance refuses compaction before model execution" (fun store root ->
                    store.Configure
                        { ExecutionLimits.defaults with
                            maxOutputTokens = 128L }

                    let session = seed store root
                    let before = store.Conversation(session, limits) |> ok
                    let guidance = admit store root "huge-guidance" (String.replicate 20000 "x")
                    let ordinary = req store session
                    let observations = store.Observations() |> ok

                    Expect.isError
                        (store.CompactionRequest(ordinary, (fst before).Length, 5000L, 4_872L, limits))
                        "no summary request can make the mandatory guidance fit"

                    Expect.equal (store.Conversation(session, limits) |> ok) before "context is unchanged"
                    Expect.equal (store.Observations() |> ok) observations "no model call was admitted"

                    Expect.isTrue
                        (store.PendingInputs session
                         |> ok
                         |> List.exists (fun input -> input.id = guidance.entry))
                        "guidance remains exact and pending")
                testCaseTask
                    "interrupted compaction preserves context and only starts fresh after explicit resume"
                    (fun () ->
                        temporary (fun root ->
                            task {
                                let session, call, before =
                                    use store = Store.openDirectory root |> ok
                                    let session = seed store root
                                    let before = store.Conversation(session, limits) |> ok
                                    let call, _ = store.BeginCompaction(compact store session, now ()) |> ok
                                    session, call, before

                                use reopened = Store.openDirectory root |> ok
                                let mutable summaries = 0

                                let model =
                                    modelTurn (fun _ turnReq _ ->
                                        match turnReq.purpose with
                                        | ModelPurpose.Compact _ -> summaries <- summaries + 1
                                        | _ -> ()

                                        Task.FromResult(CallOutcome.Returned(reply "Recovered summary.")))

                                let execution = Execution(reopened, settings model)
                                execution.Recover()
                                admit reopened root "after-restart" "continue" |> ignore
                                do! execution.RunUntilIdle(session, CancellationToken.None)

                                Expect.equal
                                    summaries
                                    0
                                    "recovery and new guidance do not resume interrupted compaction"

                                Expect.equal
                                    (reopened.Conversation(session, limits) |> ok)
                                    before
                                    "old context remains selected"

                                Expect.isTrue
                                    (reopened.Controls session |> ok).paused
                                    "restart suspension is explicit"

                                Expect.equal
                                    (reopened.CallState call.id |> ok)
                                    CallState.Settled
                                    "interrupted request cannot replay"

                                control reopened session "resume" SessionControl.Resume
                                do! execution.RunUntilIdle(session, CancellationToken.None)
                                Expect.equal summaries 1 "explicit resume authorizes a fresh summary"

                                Expect.equal
                                    (reopened.Observations()
                                     |> ok
                                     |> List.filter (fun o -> o.id = call.id)
                                     |> List.length)
                                    1
                                    "old operation is never retried"
                            }))
                storeCase "cancelled compaction commits usage but no summary or fallback" (fun store root ->
                    let session = seed store root
                    let before = store.Conversation(session, limits) |> ok
                    let _, observation = store.BeginCompaction(compact store session, now ()) |> ok
                    control store session "cancel" SessionControl.Cancel

                    store.CompleteCompaction(
                        limits,
                        observation.id,
                        CallOutcome.Returned(reply "must not install"),
                        now ()
                    )
                    |> ok
                    |> ignore

                    Expect.equal (store.Conversation(session, limits) |> ok) before "cancel cannot change context"
                    Expect.equal (store.BudgetUsage session |> ok) 80L "all four provider usages remain charged"
                    let result = compactionResult store session observation.id

                    Expect.equal
                        (result.GetProperty("status").GetString())
                        "cancelled"
                        "cancellation distinct from validation failure"

                    Expect.equal
                        (result.GetProperty("estimated_input_tokens_after").ValueKind)
                        JsonValueKind.Null
                        "no installed estimate") ]
          testList
              "e2e"
              [ storeTest "automatic compaction continues the task and consumes each new input once" (fun store root ->
                    task {
                        let mutable compacted = 0
                        let mutable turns = 0

                        let model =
                            modelTurn (fun _ turnReq _ ->
                                match turnReq.purpose with
                                | ModelPurpose.Compact _ ->
                                    compacted <- compacted + 1
                                    Task.FromResult(CallOutcome.Returned(reply "Earlier task context."))
                                | ModelPurpose.Respond ->
                                    turns <- turns + 1
                                    Task.FromResult(CallOutcome.Returned(reply (String.replicate 3000 "a"))))

                        let execution = Execution(store, settings model)

                        for number in 1..3 do
                            let receipt =
                                admit store root (string number) (String.replicate 4000 (string number))

                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)
                            Expect.isEmpty (store.PendingInputs receipt.session |> ok) "new input consumed"

                        Expect.equal turns 3 "one ordinary turn for each message"
                        Expect.isGreaterThan compacted 0 "context threshold invokes durable compaction"
                    })
                storeTest
                    "provider rejection shrinks context before a fresh request with unconsumed input"
                    (fun store root ->
                        task {
                            let mutable turns = 0
                            let mutable compacted = false

                            let model =
                                modelTurn (fun _ turnReq _ ->
                                    match turnReq.purpose with
                                    | ModelPurpose.Compact _ ->
                                        compacted <- true
                                        Task.FromResult(CallOutcome.Returned(reply "Earlier work."))
                                    | ModelPurpose.Respond ->
                                        turns <- turns + 1

                                        if turns = 2 then
                                            Task.FromResult(
                                                CallOutcome.Refused(
                                                    Problem.provider
                                                        (ProviderError.create ProviderErrorKind.ContextLimit)
                                                        ExecutionEvidence.NotStarted
                                                        (body "context too long")
                                                )
                                            )
                                        else
                                            if turns = 3 then
                                                Expect.isTrue
                                                    compacted
                                                    "a rejected request cannot be resent unchanged"

                                            Task.FromResult(CallOutcome.Returned(reply (String.replicate 3000 "a"))))

                            let execution =
                                Execution(
                                    store,
                                    { settings model with
                                        context = ContextPolicy.defaults }
                                )

                            let first = admit store root "first" (String.replicate 4000 "b")
                            do! execution.RunUntilIdle(first.session, CancellationToken.None)
                            admit store root "second" "continue" |> ignore
                            do! execution.RunUntilIdle(first.session, CancellationToken.None)
                            Expect.equal turns 3 "rejection plus one smaller retry"

                            let ordinary =
                                store.Observations()
                                |> ok
                                |> List.filter (fun obs ->
                                    obs.request |> Option.exists (fun r -> r.purpose = ModelPurpose.Respond))

                            Expect.equal
                                (ordinary |> List.map _.id |> List.distinct |> List.length)
                                3
                                "fresh replacement identity"

                            Expect.isEmpty (store.PendingInputs first.session |> ok) "input eventually consumed"
                        })
                storeTest "compaction and task requests share the Session model and settings" (fun store root ->
                    task {
                        let session = seed store root
                        admit store root "next" "continue" |> ignore
                        let requests = ResizeArray<TurnRequest>()
                        let calls = ResizeArray<CallId>()

                        let model =
                            modelTurn (fun context turnReq _ ->
                                Expect.equal
                                    context.binding
                                    turnReq.binding
                                    "execution uses selected Session settings"

                                Expect.equal turnReq.binding.model "test" "summary uses the task model"
                                requests.Add turnReq
                                calls.Add context.callId

                                match turnReq.purpose with
                                | ModelPurpose.Compact _ ->
                                    Expect.isEmpty turnReq.tools "summary cannot invoke tools"
                                    Task.FromResult(CallOutcome.Returned(reply "Earlier work completed."))
                                | ModelPurpose.Respond -> Task.FromResult(CallOutcome.Returned(reply "done")))

                        do! Execution(store, settings model).RunUntilIdle(session, CancellationToken.None)
                        Expect.equal requests.Count 2 "one summary then one task request"

                        Expect.notEqual
                            calls[0]
                            calls[1]
                            "compaction and task requests have distinct invocation identities"

                        Expect.equal requests[1].purpose ModelPurpose.Respond "task resumes after valid summary"
                    })
                storeTest
                    "oversized accepted message suspends without discarding it or later guidance"
                    (fun store root ->
                        task {
                            let large = admit store root "large" (String.replicate 40000 "x")
                            let small = admit store root "small" "continue with this instead"
                            let requests = ResizeArray<TurnRequest>()
                            let notices = ResizeArray<Input>()

                            let model =
                                modelTurn (fun _ turnReq _ ->
                                    requests.Add turnReq
                                    Task.FromResult(CallOutcome.Returned(reply "done")))

                            let execution =
                                Execution(
                                    store,
                                    { settings model with
                                        notify =
                                            function
                                            | RuntimeEvent.Notice input -> notices.Add input
                                            | _ -> () }
                                )

                            do! execution.RunUntilIdle(large.session, CancellationToken.None)
                            Expect.isTrue (store.Controls large.session |> ok).paused "explicit action is required"
                            Expect.isEmpty requests "later guidance cannot silently replace accepted input"
                            let notice = Seq.exactlyOne notices

                            Expect.stringContains
                                (Content.preview notice.content)
                                (EntryId.toText large.entry)
                                "identifies blocking input"

                            let pending = store.PendingInputs large.session |> ok

                            for id in [ large.entry; small.entry ] do
                                Expect.isTrue
                                    (pending |> List.exists (fun input -> input.id = id))
                                    "accepted message stays pending"

                            do! execution.RunUntilIdle(large.session, CancellationToken.None)
                            Expect.equal notices.Count 1 "suspended work does not repeatedly notice the same request"
                        })
                storeTest
                    "a batch that exceeds context is consumed across turns without refusing fitting messages"
                    (fun store root ->
                        task {
                            let first = admit store root "first" (String.replicate 11000 "a")
                            let second = admit store root "second" (String.replicate 11000 "b")
                            let handled = ResizeArray<EntryId>()

                            let model =
                                modelTurn (fun _ turnReq _ ->
                                    match turnReq.purpose with
                                    | ModelPurpose.Compact _ ->
                                        Task.FromResult(CallOutcome.Returned(reply "Earlier message was handled."))
                                    | ModelPurpose.Respond ->
                                        handled.AddRange turnReq.inputs
                                        Task.FromResult(CallOutcome.Returned(reply "done")))

                            do! Execution(store, settings model).RunUntilIdle(first.session, CancellationToken.None)

                            Expect.equal
                                (List.ofSeq handled)
                                [ first.entry; second.entry ]
                                "messages remain ordered and consumed once"

                            Expect.isFalse
                                (store.Controls first.session |> ok).paused
                                "batching fits the configured window"

                            Expect.isEmpty (store.PendingInputs first.session |> ok) "no messages were abandoned"
                        })
                storeTest
                    "manual compaction without an eligible prefix reports unchanged and keeps input usable"
                    (fun store root ->
                        task {
                            let message = admit store root "first" "hello"
                            control store message.session "compact" SessionControl.Compact
                            let requests = ResizeArray<TurnRequest>()

                            let model =
                                modelTurn (fun _ turnReq _ ->
                                    requests.Add turnReq
                                    Task.FromResult(CallOutcome.Returned(reply "done")))

                            do! Execution(store, settings model).RunUntilIdle(message.session, CancellationToken.None)
                            Expect.equal requests.Count 1 "no summary request is needed"
                            Expect.equal requests[0].purpose ModelPurpose.Respond "ordinary input proceeds"

                            Expect.isFalse
                                (store.Controls message.session |> ok).paused
                                "unchanged context is not a failure"

                            Expect.isFalse
                                (store.Controls message.session |> ok).compactRequested
                                "manual request is acknowledged"
                        })
                storeTest "instruction read failure pauses only its Session" (fun store root ->
                    task {
                        let bad = admitMsg store root "bad" "bad" "hello"
                        let good = admitMsg store root "good" "good" "hello"
                        let notices = ResizeArray<Input>()

                        let model =
                            modelTurn (fun _ _ _ -> Task.FromResult(CallOutcome.Returned(reply "ok")))

                        let configuration =
                            { settings model with
                                notify =
                                    function
                                    | RuntimeEvent.Notice input ->
                                        let retained =
                                            store.ConversationRecord(EntryId.toText input.id, session = input.session)
                                            |> ok
                                            |> Option.get

                                        Expect.equal
                                            retained.payload
                                            (ConversationPayload.Input input)
                                            "notice commits before publication"

                                        notices.Add input
                                    | RuntimeEvent.Problem _ ->
                                        failtest "a retained context notice must not also become a transient problem"
                                    | _ -> ()
                                prefix =
                                    fun session ->
                                        if session.id = bad.session then
                                            Error "instruction read failed"
                                        else
                                            Ok(body "instructions") }

                        let execution = Execution(store, configuration)
                        do! execution.RunUntilIdle(bad.session, CancellationToken.None)
                        do! execution.RunUntilIdle(good.session, CancellationToken.None)

                        Expect.isTrue (store.Controls bad.session |> ok).paused "bad Session pauses durably"
                        let notice = Seq.exactlyOne notices
                        Expect.equal notice.session bad.session "the notice belongs to the failing Session"

                        Expect.stringContains
                            (Content.preview notice.content)
                            "instruction read failed"
                            "actual failure retained"

                        Expect.isEmpty (store.PendingInputs good.session |> ok) "other Session remains usable"
                    })
                storeTest
                    "automatic compaction summarizes the original tool results when its prompt fits"
                    (fun store root ->
                        task {
                            let session = seedToolHistory [ "u1"; "u2"; "u3"; "u4"; "u5"; "u6" ] store root

                            admitAt store root [ "work"; "open" ] "tool-history" "follow-up" "continue"
                            |> ignore

                            let openTool =
                                simpleTool "open" (fun _ _ _ ->
                                    Task.FromResult(CallOutcome.Returned(Some(body "opened"))))

                            let requests = ResizeArray<TurnRequest>()

                            let model =
                                modelTurn (fun _ request _ ->
                                    requests.Add request

                                    match request.purpose with
                                    | ModelPurpose.Compact _ ->
                                        Task.FromResult(CallOutcome.Returned(reply "Earlier work."))
                                    | ModelPurpose.Respond ->
                                        Task.FromResult(CallOutcome.Returned(reply "Continued.")))

                            let execution =
                                Execution(
                                    store,
                                    { execSettings [ openTool ] model with
                                        context =
                                            { windowTokens = 32_000L
                                              thresholdTokens = 12_000L } }
                                )

                            do! execution.RunUntilIdle(session, CancellationToken.None)

                            match List.ofSeq requests with
                            | [ compact; ordinary ] when ordinary.purpose = ModelPurpose.Respond ->
                                cutOf compact |> ignore

                                let results =
                                    compact.conversation
                                    |> List.choose (function
                                        | TranscriptItem.ToolResult(_, content) -> Some(Content.preview content)
                                        | _ -> None)

                                Expect.equal
                                    results
                                    (List.replicate 6 (String.replicate 10_000 "r"))
                                    "the summary receives all six original tool results"
                            | other ->
                                failtestf
                                    "Expected one summary followed by one response, got %A"
                                    (List.map (fun (request: TurnRequest) -> request.purpose) other)
                        })
                storeTest
                    "withdrawing the sole pending input during prefix preparation preserves the context"
                    (fun store root ->
                        task {
                            let raceSession = seedToolHistory [ "r1"; "r2"; "r3"; "r4"; "r5"; "r6" ] store root

                            let raceBefore = store.Conversation(raceSession, limits) |> ok

                            let racePending =
                                admitAt store root [ "work"; "open" ] "tool-history" "race-msg" "go"

                            let prefixEntered =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let releasePrefix =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let raceCalls = ResizeArray<TurnRequest>()

                            let raceExec =
                                Execution(
                                    store,
                                    { execSettings
                                          []
                                          (modelTurn (fun _ r _ ->
                                              raceCalls.Add r
                                              Task.FromResult(CallOutcome.Returned(reply "unexpected")))) with
                                        context =
                                            { windowTokens = 25_000L
                                              thresholdTokens = 2_000L }
                                        prefix =
                                            fun _ ->
                                                prefixEntered.TrySetResult() |> ignore
                                                releasePrefix.Task.GetAwaiter().GetResult()
                                                Ok(body "instructions") }
                                )

                            let runningIdle = raceExec.RunUntilIdle(raceSession, CancellationToken.None)
                            do! prefixEntered.Task
                            control store raceSession "withdraw-async" (SessionControl.WithdrawInput racePending.entry)
                            releasePrefix.TrySetResult() |> ignore
                            do! runningIdle

                            Expect.isEmpty raceCalls "no model call runs after withdrawing the sole pending message"

                            Expect.equal
                                (store.Conversation(raceSession, limits) |> ok)
                                raceBefore
                                "withdrawing the message preserves the active context"

                        })
                storeTest "a stale summary refusal does not pause replacement input" (fun store root ->
                    task {
                        let first = admit store root "seed" "small seed"
                        let _, observation = store.BeginModelStep(req store first.session, now ()) |> ok

                        store.CommitTurn(limits, observation.id, reply "noted", noTools, now ())
                        |> ok
                        |> ignore

                        let oversized = admit store root "oversized" (String.replicate 12_000 "x")
                        let mutable replacement = None
                        let dispatched = ResizeArray<TurnRequest>()
                        let notices = ResizeArray<Input>()

                        let model =
                            modelTurn (fun _ request _ ->
                                dispatched.Add request
                                Task.FromResult(CallOutcome.Returned(reply "continued")))

                        let execution =
                            Execution(
                                store,
                                { settings model with
                                    context =
                                        { windowTokens = 1_500L
                                          thresholdTokens = 1_000L }
                                    model =
                                        fun _ ->
                                            // Request composition has already read pending inputs when it asks for image policy.
                                            if replacement.IsNone then
                                                control
                                                    store
                                                    first.session
                                                    "withdraw"
                                                    (SessionControl.WithdrawInput oversized.entry)

                                                replacement <-
                                                    Some((admit store root "replacement" "small replacement").entry)

                                            model
                                    notify =
                                        function
                                        | RuntimeEvent.Notice notice -> notices.Add notice
                                        | _ -> () }
                            )

                        do! execution.RunUntilIdle(first.session, CancellationToken.None)

                        let request = Seq.exactlyOne dispatched

                        Expect.equal
                            request.inputs
                            [ replacement.Value ]
                            "the current request dispatches without manual resume"

                        Expect.isFalse
                            (store.Controls first.session |> ok).paused
                            "the old plan does not pause the Session"

                        Expect.isEmpty notices "the old refusal does not become a retained notice"
                    })
                storeTest "automatic summary planning failure suspends dispatch" (fun store root ->
                    task {
                        let autoFailFirst = admit store root "af-1" (String.replicate 2_400 "x")
                        let afTurn1 = req store autoFailFirst.session
                        let _, afObs1 = store.BeginModelStep(afTurn1, now ()) |> ok

                        store.CommitTurn(limits, afObs1.id, reply (String.replicate 2_400 "y"), noTools, now ())
                        |> ok
                        |> ignore

                        admit store root "af-2" "next step" |> ignore
                        let dispatched = ResizeArray<TurnRequest>()
                        let notices = ResizeArray<Input>()

                        let executionSettings =
                            { settings (
                                  modelTurn (fun _ r _ ->
                                      dispatched.Add r
                                      Task.FromResult(CallOutcome.Returned(reply "should not send")))
                              ) with
                                context =
                                    { windowTokens = 1_500L
                                      thresholdTokens = 1_000L }
                                notify =
                                    function
                                    | RuntimeEvent.Notice notice -> notices.Add notice
                                    | _ -> () }

                        let ordinary = Context.estimate (req store autoFailFirst.session)

                        Expect.isTrue
                            (Context.fits
                                executionSettings.context.windowTokens
                                ordinary
                                executionSettings.limits.maxOutputTokens)
                            "the ordinary request would fit"

                        let autoFailExec = Execution(store, executionSettings)
                        do! autoFailExec.RunUntilIdle(autoFailFirst.session, CancellationToken.None)

                        Expect.isEmpty
                            dispatched
                            "failed automatic summary planning must suspend dispatch instead of sending ordinary turn"

                        Expect.isTrue
                            (store.Controls autoFailFirst.session |> ok).paused
                            "Session pauses when automatic summary planning fails with an eligible cut"

                        let notice = Seq.exactlyOne notices

                        Expect.stringContains
                            (Content.preview notice.content)
                            "exceeds the summary model context window"
                            "blocking summary planning reason is recorded"
                    }) ] ]
