module Galatea.Runtime.GoalTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private text value = ExactText.tryCreate 4096L value |> ok
let private body value = Content.text limits value |> ok

let private owner = InputSource.User

let private definition objective = (text objective)

let private checkBinding = (fun _ _ -> Ok(CallResources.execution None))

let private goalForChecks (store: Store) session instant =
    store.ApplyControl(
        limits,
        session,
        "completion-goal",
        owner,
        SessionControl.Goal(0L, Some(definition "Finish checked output")),
        instant
    )
    |> ok
    |> ignore

    store.Goal session |> ok |> Option.get

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-goals-" + Guid.NewGuid().ToString("N"))

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private prepare (store: Store) root =

    store.AdmitMessage(
        limits,
        { requestId = "message"
          selector = "main"
          requestedWorkdir = None
          binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = Set.empty }
          content = body "Goal on this task." }
    )
    |> ok
    |> _.session

let private ready (store: Store) session =
    store.PendingInputs session
    |> ok
    |> List.filter (fun input -> input.kind = InputKind.Continuation)

let private checkCalls (store: Store) root names =
    let session = prepare store root
    let current = store.Session session |> ok |> Option.get
    let inputs = store.PendingInputs session |> ok

    let declarations =
        names
        |> List.distinct
        |> List.map (fun name ->
            { name = name
              description = name
              inputSchema = text "{}"
              contractKey = name })

    let request: TurnRequest =
        { facts =
            { session = session
              purpose = ModelPurpose.Respond
              imageDetailPolicy = ImageDetailPolicy.PerImage
              binding = current.binding
              prefix = body "instructions"
              prefixDigest = "prefix"
              tools = declarations
              inputs = inputs |> List.map _.id }
          conversation = Transcript.appendInputs [] inputs
          envelopes = [] }

    let _, observation = store.BeginModelStep(request, Instant 1L) |> ok

    let response: TurnResponse =
        { items =
            names
            |> List.mapi (fun index name ->
                ModelItem.ToolCall
                    { name = name
                      providerCallId = string index
                      arguments = text """{"name":"tests"}""" })
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.ToolUse
          usage = ModelUsage.unknown }

    let _, calls, _ =
        store.CommitTurn(limits, observation.id, response, checkBinding, Instant 2L)
        |> ok

    session, calls

let tests =
    testList
        "goals"
        [ testList
              "integration"
              [ testCase "goal updates reject stale revisions and preserve duplicate receipts"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        let change id revision value =
                            store.ApplyControl(
                                limits,
                                session,
                                id,
                                owner,
                                SessionControl.Goal(revision, value),
                                Instant 1L
                            )

                        let first = change "create" 0L (Some(definition "original")) |> ok
                        change "other" 1L (Some(definition "newer")) |> ok |> ignore
                        let before = store.PendingInputs session |> ok

                        Expect.isError
                            (change "stale" 1L (Some(definition "stale draft")))
                            "unseen concurrent edit is rejected"

                        Expect.equal
                            (store.PendingInputs session |> ok)
                            before
                            "conflict admits no input or continuation"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).definition
                            (text "newer")
                            "newer definition survives"

                        let duplicate = change "create" 0L (Some(definition "original")) |> ok
                        Expect.equal duplicate.entry first.entry "redelivery keeps its receipt after revision changes"
                        Expect.isTrue duplicate.duplicate "revision guard runs after deduplication"

                        Expect.isError
                            (change "create" 1L (Some(definition "original")))
                            "precondition belongs to request identity"

                        Expect.isError (change "clear-stale" 1L None) "stale clear cannot cancel newer work"
                        change "clear" 2L None |> ok |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).revision
                            3L
                            "clearing invalidates old drafts"

                        Expect.isError
                            (change "after-clear" 2L (Some(definition "stale")))
                            "cleared goal cannot be revived by an old draft"

                        change "fresh" 3L (Some(definition "fresh")) |> ok |> ignore

                        store.ApplyControl(limits, session, "cancel", owner, SessionControl.Cancel, Instant 2L)
                        |> ok
                        |> ignore

                        Expect.isError
                            (change "after-cancel" 4L (Some(definition "stale")))
                            "cancelled goal cannot be revived by an old draft")
                testCase "cancelling a goal revision stops only its work and retains late outcomes"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root
                        let binding = (store.Session session |> ok |> Option.get).binding

                        let tool identity =
                            store.Transact(fun transaction ->
                                let call =
                                    { id = CallId.derive [ identity ] |> ok
                                      session = session
                                      position = StoreRecords.nextPosition transaction
                                      parent = None
                                      target = CallTarget.Tool({ name = "work"; arguments = text "{}" }, None)
                                      binding = binding
                                      resources = CallResources.execution None }

                                StoreRecords.enqueueTool transaction call
                                call)
                            |> ok

                        let unrelated = tool "ordinary"

                        store.ApplyControl(
                            limits,
                            session,
                            "goal1",
                            owner,
                            SessionControl.Goal(0L, Some(definition "First objective")),
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        let queued = tool "queued"
                        let active = tool "running"
                        let _, effect = store.StartTool(active.id, Instant 2L) |> ok
                        let inputs = store.PendingInputs session |> ok

                        let request: TurnRequest =
                            { facts =
                                { session = session
                                  purpose = ModelPurpose.Respond
                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                  binding = binding
                                  prefix = body "instructions"
                                  prefixDigest = "instructions"
                                  tools = []
                                  inputs = inputs |> List.map _.id }
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = [] }

                        let model, observation = store.BeginModelStep(request, Instant 3L) |> ok

                        store.ApplyControl(
                            limits,
                            session,
                            "goal2",
                            owner,
                            SessionControl.Goal(1L, Some(definition "New objective")),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        let newer = tool "new-goal"
                        let ready = store.PendingInputs session |> ok |> List.map _.id

                        store.Transact(fun transaction ->
                            StoreRecords.cancelCalls transaction limits session (Instant 5L) (Some 1L))
                        |> ok
                        |> ignore

                        Expect.isTrue (store.CallCancelled model.id |> ok) "old running model is signalled"

                        Expect.isFalse
                            (store.CallCancelled unrelated.id |> ok)
                            "ordinary earlier work remains authorized"

                        Expect.isFalse (store.CallCancelled newer.id |> ok) "new revision remains authorized"

                        Expect.equal
                            (store.PendingInputs session |> ok |> List.map _.id)
                            ready
                            "new guidance and continuation survive"

                        let response =
                            { items = [ ModelItem.Text(body "Late old reply") ]
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.Natural
                              usage =
                                { ModelUsage.unknown with
                                    inputTokens = Some 5L
                                    outputTokens = Some 6L } }

                        let completed, actions, replies =
                            store.CommitTurn(
                                limits,
                                observation.id,
                                response,
                                (fun _ _ -> failtest "cancelled model admitted an action"),
                                Instant 6L
                            )
                            |> ok

                        Expect.isEmpty actions "a late old response cannot create task actions"
                        Expect.isEmpty replies "old goal text is not published"
                        Expect.equal completed.usage.outputTokens (Some 6L) "known usage is retained"

                        store.CompleteTool(
                            limits,
                            effect.id,
                            CallOutcome.Returned(Some(body "known effect")),
                            Instant 7L
                        )
                        |> ok
                        |> ignore

                        let outcomes = store.Observations() |> ok

                        Expect.isTrue
                            (outcomes
                             |> List.exists (fun item ->
                                 item.id = active.id
                                 && item.outcome = Some(
                                     CallOutcome.Returned(InvocationOutput.Tool(Some(body "known effect")))
                                 )))
                            "known tool effect is not erased"

                        Expect.isTrue
                            (outcomes
                             |> List.exists (fun item ->
                                 item.id = queued.id
                                 && match item.outcome with
                                    | Some(CallOutcome.Refused _) -> true
                                    | _ -> false))
                            "unstarted work is conclusively refused"

                        Expect.equal
                            (store.ReadyTools(session) |> ok |> List.map _.id |> Set.ofList)
                            (set [ unrelated.id; newer.id ])
                            "only unaffected work remains eligible"

                        let pending = store.PendingInputs session |> ok

                        let next =
                            { request with
                                facts =
                                    { request.facts with
                                        inputs = pending |> List.map _.id }
                                conversation = Transcript.appendInputs [] pending }

                        let replacement, _ = store.BeginModelStep(next, Instant 9L) |> ok

                        Expect.notEqual
                            replacement.id
                            model.id
                            "new goal continuation gives the replacement request a new identity")
                testCase "goal creation revision and redelivery commit one ready continuation"
                <| fun () ->
                    temporary (fun root ->
                        let session, source =
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root

                            let first =
                                store.ApplyControl(
                                    limits,
                                    session,
                                    "goal1",
                                    owner,
                                    SessionControl.Goal(0L, Some(definition "Original task")),
                                    Instant 1L
                                )
                                |> ok

                            let repeated =
                                store.ApplyControl(
                                    limits,
                                    session,
                                    "goal1",
                                    owner,
                                    SessionControl.Goal(0L, Some(definition "Original task")),
                                    Instant 2L
                                )
                                |> ok

                            Expect.isTrue repeated.duplicate "redelivery acknowledged"
                            Expect.equal repeated.entry first.entry "same authorization"
                            Expect.equal (ready store session).Length 1 "one initial continuation"

                            store.RecordPresentation(
                                limits,
                                session,
                                store.PresentationEpoch session |> ok |> Option.get
                            )
                            |> ok

                            Expect.isError
                                (store.ApplyControl(
                                    limits,
                                    session,
                                    "goal1",
                                    owner,
                                    SessionControl.Goal(0L, Some(definition "Changed meaning")),
                                    Instant 3L
                                ))
                                "request identity cannot change its goal"

                            let revised =
                                store.ApplyControl(
                                    limits,
                                    session,
                                    "goal2",
                                    owner,
                                    SessionControl.Goal(1L, Some(definition "Revised task")),
                                    Instant 4L
                                )
                                |> ok

                            let current = store.Goal session |> ok |> Option.get
                            Expect.equal current.revision 2L "revision advances once"
                            Expect.equal current.source revised.entry "records its authorizing Input"
                            Expect.equal (ready store session).Length 1 "old continuation retired atomically"

                            store.RecordPresentation(
                                limits,
                                session,
                                store.PresentationEpoch session |> ok |> Option.get
                            )
                            |> ok

                            let presented =
                                store.PendingInputs session
                                |> ok
                                |> List.filter (fun input -> input.kind = InputKind.Presentation)
                                |> List.map (fun input -> Content.preview input.content)
                                |> String.concat "\n"

                            Expect.stringContains
                                presented
                                "Revised task"
                                "presentation supplies the current direction"

                            Expect.isFalse
                                (presented.Contains("Original task", StringComparison.Ordinal))
                                "revision retires the old unconsumed presentation"

                            session, revised.entry

                        use restored = Store.openDirectory root |> ok
                        let current = restored.Goal session |> ok |> Option.get
                        Expect.equal current.source source "authorization survives restart"
                        Expect.equal current.state GoalState.Active "restart preserves the goal"
                        Expect.equal (ready restored session).Length 1 "restart creates no duplicate continuation")
                testCase "actions from an in-flight turn retain their admitted goal revision"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        store.ApplyControl(
                            limits,
                            session,
                            "goal1",
                            owner,
                            SessionControl.Goal(0L, Some(definition "First task")),
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        let inputs = store.PendingInputs session |> ok

                        let declaration: ToolDeclaration =
                            { name = "check"
                              description = "check"
                              inputSchema = text "{}"
                              contractKey = "check-v1" }

                        let request: TurnRequest =
                            { facts =
                                { session = session
                                  purpose = ModelPurpose.Respond
                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                  binding = (store.Session session |> ok |> Option.get).binding
                                  prefix = body "instructions"
                                  prefixDigest = "prefix"
                                  tools = [ declaration ]
                                  inputs = inputs |> List.map _.id }
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = [] }

                        let call, observation = store.BeginModelStep(request, Instant 2L) |> ok

                        store.ApplyControl(
                            limits,
                            session,
                            "goal2",
                            owner,
                            SessionControl.Goal(1L, Some(definition "Revised task")),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        let response: TurnResponse =
                            { items =
                                [ ModelItem.ToolCall
                                      { name = "check"
                                        providerCallId = "check"
                                        arguments = text """{"name":"tests"}""" } ]
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.ToolUse
                              usage = ModelUsage.unknown }

                        let _, children, _ =
                            store.CommitTurn(
                                limits,
                                observation.id,
                                response,
                                (fun _ _ -> Ok(CallResources.execution None)),
                                Instant 4L
                            )
                            |> ok

                        for recorded in call :: children do
                            let revision =
                                store.Transact(fun transaction ->
                                    StoreRecords.scalar
                                        transaction
                                        "SELECT goal_revision FROM calls WHERE id = @id;"
                                        [ "@id", box (CallId.toText recorded.id) ]
                                    |> unbox<int64>)
                                |> ok

                            Expect.equal revision 1L "old work is not relabelled as the new goal revision"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).revision
                            2L
                            "current direction is independent"

                        Expect.equal (ready store session).Length 1 "the new revision still has its continuation")
                testCase "empty objectives and unauthorized goal controls have no partial effects"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        let unknown = definition " "

                        Expect.isError
                            (store.ApplyControl(
                                limits,
                                session,
                                "invalid",
                                owner,
                                SessionControl.Goal(0L, Some unknown),
                                Instant 1L
                            ))
                            "empty objective refused"

                        Expect.isError
                            (store.ApplyControl(
                                limits,
                                session,
                                "foreign",
                                InputSource.Session(SessionId.ofSelector "another" |> ok),
                                SessionControl.Goal(0L, Some(definition "Goal")),
                                Instant 2L
                            ))
                            "source cannot grant a goal"

                        Expect.isNone (store.Goal session |> ok) "nothing persisted"
                        Expect.isEmpty (ready store session) "no orphan continuation"

                        store.ApplyControl(
                            limits,
                            session,
                            "invalid",
                            owner,
                            SessionControl.Goal(0L, Some(definition "Valid now")),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).revision
                            1L
                            "a refused request did not reserve the identity")
                testCase "clearing a goal leaves ordinary guidance and cancel cannot revive it"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        store.ApplyControl(
                            limits,
                            session,
                            "goal",
                            owner,
                            SessionControl.Goal(0L, Some(definition "Goal")),
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, session, "clear", owner, SessionControl.Goal(1L, None), Instant 2L)
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Cancelled
                            "cleared pursuit is recorded"

                        Expect.isEmpty (ready store session) "queued automatic continuation retired"

                        Expect.isTrue
                            (store.PendingInputs session
                             |> ok
                             |> List.exists (fun input -> input.kind = InputKind.Message))
                            "ordinary guidance remains"

                        store.ApplyControl(
                            limits,
                            session,
                            "next",
                            owner,
                            SessionControl.Goal(2L, Some(definition "Another task")),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, session, "cancel", owner, SessionControl.Cancel, Instant 4L)
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, session, "resume", owner, SessionControl.Resume, Instant 5L)
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Cancelled
                            "resume does not recreate cancelled goals"

                        Expect.isEmpty (ready store session) "old goal stays stopped")
                testCase "ordinary check output remains sourced evidence and cannot complete a Goal"
                <| fun () ->
                    temporary (fun root ->
                        let session, calls =
                            use store = Store.openDirectory root |> ok
                            let session, calls = checkCalls store root [ "check"; "echo" ]
                            goalForChecks store session (Instant 3L) |> ignore

                            for index in 0..1 do
                                let _, observation = store.StartTool(calls[index].id, Instant 4L) |> ok

                                let observed =
                                    body (
                                        if index = 0 then
                                            "{\"verdict\":\"pass\"}"
                                        else
                                            "{\"verdict\":\"fail\"}"
                                    )

                                store.CompleteTool(
                                    limits,
                                    observation.id,
                                    CallOutcome.Returned(Some observed),
                                    Instant 5L
                                )
                                |> ok
                                |> ignore

                            Expect.equal
                                (store.Goal session |> ok |> Option.get).state
                                GoalState.Active
                                "verdict text cannot end the Goal"

                            let inputs =
                                store.PendingInputs session
                                |> ok
                                |> List.filter (fun input ->
                                    match input.kind with
                                    | InputKind.ToolResult _ -> true
                                    | _ -> false)

                            Expect.equal inputs.Length 2 "both observations are retained"

                            Expect.equal
                                (inputs |> List.map _.source |> Set.ofList)
                                (calls |> List.map (fun call -> InputSource.Call call.id) |> Set.ofList)
                                "each observation retains its actual tool source"

                            session, calls

                        use store = Store.openDirectory root |> ok
                        let inputs = store.PendingInputs session |> ok

                        for call in calls do
                            Expect.isTrue
                                (inputs |> List.exists (fun input -> input.source = InputSource.Call call.id))
                                "source survives reopening"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "reopening does not interpret pass or fail text")
                testCase "an objective that cannot be presented is rejected and a maximal one is presented"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root

                        let large size =
                            ExactText.tryCreate 65536L (String.replicate size "x") |> ok

                        let set id objective =
                            store.ApplyControl(
                                limits,
                                session,
                                id,
                                owner,
                                SessionControl.Goal(0L, Some objective),
                                Instant 1L
                            )

                        Expect.isError
                            (set "full" (large 65536))
                            "an objective at the content limit leaves no room for the heading"

                        Expect.isError (set "near" (large 65500)) "the heading is counted"
                        Expect.isNone (store.Goal session |> ok) "rejection leaves no goal"
                        set "maximal" (large 65300) |> ok |> ignore
                        Expect.isSome (store.Goal session |> ok) "a presentable objective is accepted"

                        match store.PresentationEpoch session |> ok with
                        | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
                        | None -> ()

                        store.Conversation(session, limits) |> ok |> ignore)
                testCase "notices keep fitting text and shorten oversized text on character boundaries"
                <| fun () ->
                    let small =
                        { limits with
                            maxInlineUtf8Bytes = 256L }

                    let textOf content = Content.preview content

                    Expect.equal
                        (textOf (
                            StoreRecords.notice
                                { small with
                                    maxPreviewUtf8Bytes = 1024L }
                                "short"
                        ))
                        "short"
                        "fitting text is unchanged"

                    for unit in [ "x"; "\u00e9"; "\u754c"; "\U0001F600" ] do
                        for size in [ 100; 257; 5000 ] do
                            let notice =
                                StoreRecords.notice
                                    { small with
                                        maxPreviewUtf8Bytes = 1024L }
                                    (String.replicate size unit)
                                |> textOf

                            Expect.isLessThanOrEqual (Utf8.byteCount notice) 256 "bounded"
                            Expect.isFalse (notice.Contains "\uFFFD") "no split character"

                            if Utf8.byteCount (String.replicate size unit) > 256 then
                                Expect.stringContains notice "bytes]" "omission is stated"
                                Expect.stringContains notice "[omitted " "omission is stated"

                    for size in [ 3; 300 ] do
                        let unpaired = String.replicate size "a" + "\ud800"

                        let notice =
                            StoreRecords.notice
                                { small with
                                    maxPreviewUtf8Bytes = 1024L }
                                unpaired
                            |> textOf

                        Expect.isLessThanOrEqual (Utf8.byteCount notice) 256 "a lone surrogate never fails the notice" ] ]
