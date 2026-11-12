module Galatea.Runtime.ContractTests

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

let private body text = Content.text limits text |> ok
let private exact text = ExactText.tryCreate 65536L text |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private owner = InputSource.User

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 1L
            outputTokens = Some 1L } }

let private model action =
    { imageDetailPolicy = ImageDetailPolicy.PerImage
      turn = fun _ request _ -> Task.FromResult(CallOutcome.Returned(action request)) }

let private native name =
    ModelItem.ToolCall
        { providerCallId = name
          name = name
          arguments = exact (if name = "check" then "{\"name\":\"artifact\"}" else "{}") }

let private settings adapter tools =
    { context = ContextPolicy.defaults
      contentLimits = limits
      model = fun _ -> adapter

      tools = tools
      prefix = fun _ -> body "Stable instruction."

      notify = ignore
      clock = now
      operationTimeout = TimeSpan.FromSeconds 5.
      inlineResultBytes = 16384L

      limits = ExecutionLimits.defaults }

let private tool name execute =
    { declaration =
        { name = name
          description = name
          inputSchema = exact "{}"
          contractKey = name }
      summarize = CallSummary.generic
      prepare =
        fun _ request ->
            Ok
                { resources = CallResources.execution None
                  run = fun context cancellation -> execute context request cancellation } }

let private admit (store: Store) root id names =
    store.AdmitMessage(
        limits,
        { requestId = id
          selector = "main"
          requestedWorkdir = None
          binding =
            { model = "fixture"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = Set.ofList names }
          content = body "Continue the task." }
    )
    |> ok

let private control (store: Store) session id value =
    store.ApplyControl(limits, session, id, owner, value, now ()) |> ok |> ignore

let private run store configuration session =
    task {
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        return! Execution(store, configuration).RunUntilIdle(session, timeout.Token)
    }

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-contract-" + Guid.NewGuid().ToString("N"))

        try
            use store = Store.openDirectory root |> ok
            return! action root store
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let private text (request: TurnRequest) =
    request.conversation
    |> List.choose (function
        | TranscriptItem.Input(_, value) -> Some(Content.preview value)
        | _ -> None)
    |> String.concat "\n"

let private claimOwnerTurn (store: Store) session tools =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    let current = store.Session session |> ok |> Option.get
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    store.BeginModelStep(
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
          envelopes = envelopes },
        now ()
    )
    |> ok

let tests =
    testList
        "execution contracts"
        [ testList
              "integration"
              [ testCaseTask "conversation forks and rewinds select history without changing retained facts"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let mutable number = 0

                                            let configuration =
                                                settings
                                                    (model (fun _ ->
                                                        number <- number + 1
                                                        response [ ModelItem.Text(body ("reply-" + string number)) ]))
                                                    []

                                            let first = admit store root "first" []
                                            do! run store configuration first.session
                                            let second = admit store root "second" []
                                            do! run store configuration first.session
                                            let original, _ = store.Conversation(first.session, limits) |> ok
                                            Expect.equal original.Length 4 "two completed turns"

                                            let fork =
                                                store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "fork",
                                                    owner,
                                                    SessionControl.Fork("branch", Some second.entry),
                                                    now ()
                                                )
                                                |> ok

                                            let inherited, _ = store.Conversation(fork.session, limits) |> ok

                                            Expect.equal
                                                inherited
                                                (original |> List.take 2)
                                                "fork inherits only the selected prefix"

                                            Expect.equal
                                                (store.Conversation(first.session, limits) |> ok |> fst)
                                                original
                                                "source is unchanged"

                                            Expect.isEmpty
                                                (store.PendingInputs fork.session
                                                 |> ok
                                                 |> List.filter (fun input -> input.kind = InputKind.Message))
                                                "fork does not replay old input"

                                            let forkAgain =
                                                store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "fork",
                                                    owner,
                                                    SessionControl.Fork("branch", Some second.entry),
                                                    now ()
                                                )
                                                |> ok

                                            Expect.isTrue forkAgain.duplicate "fork retries are deduplicated"

                                            Expect.equal
                                                forkAgain.session
                                                fork.session
                                                "deduplication returns the same fork"

                                            let page =
                                                store.ConversationPage(fork.session, None, None, None, None, 32) |> ok

                                            Expect.isTrue
                                                (page.entries
                                                 |> List.exists (fun record -> record.id = EntryId.toText first.entry))
                                                "fork history includes inherited input"

                                            Expect.isFalse
                                                (page.entries
                                                 |> List.exists (fun record -> record.id = EntryId.toText second.entry))
                                                "fork excludes the suffix"

                                            let anchored =
                                                store.ConversationPage(
                                                    fork.session,
                                                    None,
                                                    Some(EntryId.toText first.entry),
                                                    None,
                                                    None,
                                                    2
                                                )
                                                |> ok

                                            Expect.isTrue
                                                (anchored.entries
                                                 |> List.exists (fun record -> record.id = EntryId.toText first.entry))
                                                "paging around inherited input uses the selected path"

                                            control store first.session "rewind" (SessionControl.Rewind second.entry)

                                            Expect.equal
                                                (store.Conversation(first.session, limits) |> ok |> fst)
                                                inherited
                                                "rewind selects the same prefix"

                                            Expect.isNonEmpty
                                                (store.RetainedEntryParts(EntryId.toText second.entry) |> ok)
                                                "removed input remains an inspectable fact"

                                            let page =
                                                store.ConversationPage(first.session, None, None, None, None, 32) |> ok

                                            Expect.isFalse
                                                (page.entries
                                                 |> List.exists (fun record -> record.id = EntryId.toText second.entry))
                                                "normal history follows the selected path"

                                            let third = admit store root "third" []
                                            do! run store configuration third.session

                                            let replies =
                                                store.Conversation(third.session, limits)
                                                |> ok
                                                |> fst
                                                |> List.choose (function
                                                    | TranscriptItem.AssistantText body -> Some(Content.preview body)
                                                    | _ -> None)

                                            Expect.equal
                                                replies
                                                [ "reply-1"; "reply-3" ]
                                                "new prompt continues from the retained reply, not the removed suffix"

                                            return
                                                Expect.equal
                                                    (store.Conversation(fork.session, limits) |> ok |> fst)
                                                    inherited
                                                    "later writes do not change the fork"
                                        }
                                })

                    }
                testCaseTask "history lookup work is independent of unrelated Sessions"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let first = admit store root "first" []

                                            do!
                                                run
                                                    store
                                                    (settings
                                                        (model (fun _ -> response [ ModelItem.Text(body "reply") ]))
                                                        [])
                                                    first.session


                                            let branch =
                                                store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "fork",
                                                    owner,
                                                    SessionControl.Fork("branch", None),
                                                    now ()
                                                )
                                                |> ok

                                            let lookupWork () =
                                                store.Transact(fun transaction ->
                                                    let mutable steps = 0

                                                    let progress =
                                                        SQLitePCL.delegate_progress (fun _ ->
                                                            steps <- steps + 1
                                                            0)

                                                    SQLitePCL.raw.sqlite3_progress_handler (
                                                        transaction.connection.Handle,
                                                        1,
                                                        progress,
                                                        null
                                                    )

                                                    try
                                                        let inputs =
                                                            StoreRecords.query
                                                                transaction
                                                                (StoreRecords.selectedHistorySql
                                                                 + "SELECT input_id FROM session_history WHERE input_id = @input;")
                                                                [ "@session", box (SessionId.toText branch.session)
                                                                  "@input", box (EntryId.toText first.entry) ]
                                                                (fun reader -> reader.GetString 0)

                                                        Expect.equal
                                                            inputs
                                                            [ EntryId.toText first.entry ]
                                                            "the inherited input remains visible"

                                                        steps
                                                    finally
                                                        SQLitePCL.raw.sqlite3_progress_handler (
                                                            transaction.connection.Handle,
                                                            0,
                                                            Unchecked.defaultof<_>,
                                                            null
                                                        ))
                                                |> ok

                                            let before = lookupWork ()
                                            let binding = (store.Session first.session |> ok |> Option.get).binding

                                            for index in 1..128 do
                                                let selector = sprintf "unrelated-%d" index

                                                let other =
                                                    store.AdmitMessage(
                                                        limits,
                                                        { requestId = selector
                                                          selector = selector
                                                          requestedWorkdir = None
                                                          binding = binding
                                                          content = body "unrelated" }
                                                    )
                                                    |> ok

                                                control store other.session (selector + "-close") SessionControl.Close

                                            let after = lookupWork ()
                                            Expect.isGreaterThan before 0 "SQLite work was observed"

                                            Expect.isLessThanOrEqual
                                                after
                                                (before + 64)
                                                "lookup must not traverse unrelated Sessions"

                                            return
                                                printfn
                                                    "Scoped history lookup: %d -> %d SQLite VM steps after adding 128 unrelated Sessions."
                                                    before
                                                    after
                                        }
                                })

                    }
                testCaseTask "rewind and fork share prefixes without rewriting earlier paths"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let configuration =
                                                settings
                                                    (model (fun _ -> response [ ModelItem.Text(body "reply") ]))
                                                    []

                                            let first = admit store root "first" []
                                            do! run store configuration first.session
                                            let second = admit store root "second" []
                                            do! run store configuration first.session
                                            let original = store.Conversation(first.session, limits) |> ok |> fst

                                            let path (store: Store) session =
                                                store.Transact(fun transaction ->
                                                    StoreRecords.query
                                                        transaction
                                                        """
                                                        SELECT p.id, p.parent_id, p.parent_count,
                                                               (SELECT COUNT(*) FROM conversation_items WHERE path_id = p.id)
                                                        FROM sessions s JOIN conversation_paths p ON p.id = s.history_path WHERE s.id = @session;
                                                        """
                                                        [ "@session", box (SessionId.toText session) ]
                                                        (fun reader ->
                                                            reader.GetInt64 0,
                                                            (if reader.IsDBNull 1 then
                                                                 None
                                                             else
                                                                 Some(reader.GetInt64 1)),
                                                            reader.GetInt64 2,
                                                            reader.GetInt64 3)
                                                    |> List.exactlyOne)
                                                |> ok

                                            let rows (store: Store) pathId =
                                                store.Transact(fun transaction ->
                                                    StoreRecords.query transaction """
                                                        SELECT ordinal, COALESCE(input_id, observation_id), COALESCE(item_index, -1), COALESCE(turn_start, -1)
                                                        FROM conversation_items WHERE path_id = @path ORDER BY ordinal;
                                                        """ [ "@path", box pathId ] (fun reader ->
                                                        reader.GetInt64 0,
                                                        reader.GetString 1,
                                                        reader.GetInt64 2,
                                                        reader.GetInt64 3))
                                                |> ok

                                            let fork session selector before =
                                                store.ApplyControl(
                                                    limits,
                                                    session,
                                                    selector,
                                                    owner,
                                                    SessionControl.Fork(selector, before),
                                                    now ()
                                                )
                                                |> ok

                                            let sourcePath, _, _, _ = path store first.session
                                            let branch = fork first.session "branch" None
                                            let branchPath, parent, inherited, own = path store branch.session

                                            Expect.equal
                                                (parent, inherited, own)
                                                (Some sourcePath, 4L, 0L)
                                                "fork references a fixed prefix without copying it"

                                            let third = admit store root "third" []
                                            do! run store configuration third.session

                                            Expect.equal
                                                (store.Conversation(branch.session, limits) |> ok |> fst)
                                                original
                                                "source append stays outside fork"

                                            let abandoned = rows store sourcePath
                                            Expect.equal abandoned.Length 6 "source still includes all three turns"

                                            control
                                                store
                                                first.session
                                                "rewind-second"
                                                (SessionControl.Rewind second.entry)

                                            let rewindPath, parent, inherited, own = path store first.session
                                            Expect.notEqual rewindPath sourcePath "rewind changes the path identity"

                                            Expect.equal
                                                (parent, inherited, own)
                                                (Some sourcePath, 2L, 0L)
                                                "rewind creates the same kind of prefix reference"

                                            Expect.equal
                                                (rows store sourcePath)
                                                abandoned
                                                "rewind preserves the abandoned route"

                                            Expect.equal
                                                (store.Conversation(branch.session, limits) |> ok |> fst)
                                                original
                                                "existing fork remains readable"

                                            let nested = fork branch.session "nested" (Some second.entry)
                                            let _, parent, inherited, own = path store nested.session

                                            Expect.equal
                                                (parent, inherited, own)
                                                (Some branchPath, 2L, 0L)
                                                "nested fork also references its source"

                                            let prefix = original |> List.take 2

                                            Expect.equal
                                                (store.Conversation(nested.session, limits) |> ok |> fst)
                                                prefix
                                                "nested ancestry resolves the exact prefix"

                                            let fourth = admit store root "fourth" []
                                            do! run store configuration fourth.session

                                            Expect.equal
                                                (rows store sourcePath)
                                                abandoned
                                                "new work appends only to the successor"

                                            Expect.equal
                                                (store.Conversation(nested.session, limits) |> ok |> fst)
                                                prefix
                                                "new work cannot modify another path"

                                            let selected = store.Conversation(first.session, limits) |> ok |> fst
                                            (store :> IDisposable).Dispose()
                                            use reopened = Store.openDirectory root |> ok

                                            Expect.equal
                                                (reopened.Conversation(first.session, limits) |> ok |> fst)
                                                selected
                                                "current path survives reopen"

                                            Expect.equal
                                                (reopened.Conversation(branch.session, limits) |> ok |> fst)
                                                original
                                                "fork survives source rewind and reopen"

                                            Expect.equal
                                                (reopened.Conversation(nested.session, limits) |> ok |> fst)
                                                prefix
                                                "nested prefix survives reopen"

                                            Expect.equal
                                                (rows reopened sourcePath)
                                                abandoned
                                                "abandoned route remains stored"

                                            control
                                                reopened
                                                first.session
                                                "rewind-first"
                                                (SessionControl.Rewind first.entry)

                                            let _, parent, inherited, own = path reopened first.session

                                            Expect.equal
                                                (parent, inherited, own)
                                                (None, 0L, 0L)
                                                "empty rewind has no inherited prefix"

                                            Expect.isEmpty
                                                (reopened.Conversation(first.session, limits) |> ok |> fst)
                                                "first-turn rewind selects empty history"

                                            return
                                                Expect.equal
                                                    (reopened.Conversation(branch.session, limits) |> ok |> fst)
                                                    original
                                                    "empty rewind preserves other paths"
                                        }
                                })

                    }
                testCaseTask
                    "historical selection discards later summaries and rejects unavailable source records atomically"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let configuration =
                                                settings
                                                    (model (fun request ->
                                                        match request.purpose with
                                                        | ModelPurpose.Compact _ ->
                                                            response
                                                                [ ModelItem.Text(
                                                                      body "SUMMARY INCLUDING THE LATER TURN"
                                                                  ) ]
                                                        | ModelPurpose.Respond ->
                                                            response
                                                                [ ModelItem.Text(
                                                                      body (String.replicate 800 "answer ")
                                                                  ) ]))
                                                    []

                                            let first = admit store root "first" []
                                            do! run store configuration first.session
                                            let prefix, _ = store.Conversation(first.session, limits) |> ok
                                            let second = admit store root "second" []
                                            do! run store configuration second.session
                                            control store first.session "compact" SessionControl.Compact
                                            do! run store configuration first.session
                                            let compacted, _ = store.Conversation(first.session, limits) |> ok

                                            Expect.isTrue
                                                (compacted
                                                 |> List.exists (function
                                                     | TranscriptItem.Input(_, value) ->
                                                         (Content.preview value).Contains "SUMMARY INCLUDING"
                                                     | _ -> false))
                                                "fixture installed a later summary"

                                            let branch =
                                                store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "branch",
                                                    owner,
                                                    SessionControl.Fork("branch", Some second.entry),
                                                    now ()
                                                )
                                                |> ok

                                            Expect.equal
                                                (store.Conversation(branch.session, limits) |> ok |> fst)
                                                prefix
                                                "historical fork restores originals instead of the later summary"

                                            control store branch.session "close" SessionControl.Close
                                            store.CleanHistory(0L, 1024) |> ok |> ignore

                                            let current =
                                                store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "current",
                                                    owner,
                                                    SessionControl.Fork("current", None),
                                                    now ()
                                                )
                                                |> ok

                                            Expect.equal
                                                (store.Conversation(current.session, limits) |> ok |> fst)
                                                compacted
                                                "current fork reuses a valid summary after original payload retention"

                                            let pathState () =
                                                store.Transact(fun transaction ->
                                                    StoreRecords.query
                                                        transaction
                                                        "SELECT history_path, (SELECT COUNT(*) FROM conversation_paths) FROM sessions WHERE id = @session;"
                                                        [ "@session", box (SessionId.toText first.session) ]
                                                        (fun reader -> reader.GetInt64 0, reader.GetInt64 1)
                                                    |> List.exactlyOne)
                                                |> ok

                                            let beforeFailure = pathState ()

                                            let failed =
                                                store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "missing",
                                                    owner,
                                                    SessionControl.Fork("missing", Some second.entry),
                                                    now ()
                                                )

                                            Expect.isError failed "missing retained response cannot be guessed"

                                            Expect.isNone
                                                (store.Session(SessionId.ofSelector "missing" |> ok) |> ok)
                                                "failed fork does not leave a new Session"

                                            let controls = store.Controls first.session |> ok

                                            Expect.isError
                                                (store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "missing-rewind",
                                                    owner,
                                                    SessionControl.Rewind second.entry,
                                                    now ()
                                                ))
                                                "rewind also requires available originals"

                                            Expect.equal
                                                (store.Controls first.session |> ok)
                                                controls
                                                "failed rewind does not stop the Session"

                                            Expect.equal
                                                (store.Conversation(first.session, limits) |> ok |> fst)
                                                compacted
                                                "failed selection preserves the current working context"

                                            return
                                                Expect.equal
                                                    (pathState ())
                                                    beforeFailure
                                                    "failed selections preserve the pointer and leave no successor paths"
                                        }
                                })

                    }
                testCaseTask "shared native envelopes are scoped independently in each fork"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let configuration =
                                                settings
                                                    (model (fun request ->
                                                        { response [ ModelItem.Text(body "native reply") ] with
                                                            envelope =
                                                                Some
                                                                    { startIndex = request.conversation.Length
                                                                      itemCount = 1
                                                                      outputTokens = None
                                                                      dialect = "test"
                                                                      model = "fixture"
                                                                      prefixDigest = request.prefixDigest
                                                                      predecessorsRemoved = false
                                                                      content = exact "native bytes" } }))
                                                    []

                                            let first = admit store root "first" []
                                            do! run store configuration first.session
                                            let second = admit store root "second" []
                                            do! run store configuration first.session

                                            let branch =
                                                store.ApplyControl(
                                                    limits,
                                                    first.session,
                                                    "branch",
                                                    owner,
                                                    SessionControl.Fork("branch", Some second.entry),
                                                    now ()
                                                )
                                                |> ok

                                            let sourceBefore = store.Conversation(first.session, limits) |> ok
                                            let selected, envelopes = store.Conversation(branch.session, limits) |> ok
                                            Expect.equal selected.Length 2 "one complete inherited response"
                                            Expect.equal envelopes.Length 1 "fork has its own native span"
                                            Expect.equal envelopes[0].startIndex 1 "span matches selected prefix"

                                            control
                                                store
                                                branch.session
                                                "rewind-first"
                                                (SessionControl.Rewind first.entry)

                                            Expect.isEmpty
                                                (store.Conversation(branch.session, limits) |> ok |> snd)
                                                "fork envelope removed"

                                            return
                                                Expect.equal
                                                    (store.Conversation(first.session, limits) |> ok)
                                                    sourceBefore
                                                    "source native data is untouched"
                                        }
                                })

                    }
                testCaseTask "rewind fences late tools and preserves external changes"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let first = admit store root "first" [ "write" ]

                                            let declaration =
                                                (tool "write" (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None)))
                                                    .declaration

                                            let _, observation = claimOwnerTurn store first.session [ declaration ]

                                            let _, calls, _ =
                                                store.CommitTurn(
                                                    limits,
                                                    observation.id,
                                                    response [ native "write" ],
                                                    (fun _ _ -> Ok(CallResources.execution None)),
                                                    now ()
                                                )
                                                |> ok

                                            let call, started =
                                                store.StartTool((List.exactlyOne calls).id, now ()) |> ok

                                            let path = Path.Combine(root, "effect.txt")
                                            File.WriteAllText(path, "already changed")
                                            control store first.session "rewind" (SessionControl.Rewind first.entry)

                                            let _, delivered =
                                                store.CompleteTool(
                                                    limits,
                                                    started.id,
                                                    CallOutcome.Returned(Some(body "late tool result")),
                                                    now ()
                                                )
                                                |> ok

                                            Expect.equal
                                                (File.ReadAllText path)
                                                "already changed"
                                                "conversation changes never undo files"

                                            Expect.isTrue (store.CallCancelled call.id |> ok) "old call is fenced"
                                            Expect.isSome delivered "late result remains recorded"

                                            Expect.isFalse
                                                (store.PendingInputs first.session
                                                 |> ok
                                                 |> List.exists (fun input -> input.source = InputSource.Call call.id))
                                                "late result cannot enter the new path"

                                            let next = admit store root "next" [ "write" ]
                                            let captured = ResizeArray<TurnRequest>()

                                            do!
                                                run
                                                    store
                                                    (settings
                                                        (model (fun request ->
                                                            captured.Add request
                                                            response [ ModelItem.Text(body "new") ]))
                                                        [])
                                                    next.session


                                            return
                                                Expect.isFalse
                                                    ((text captured[0]).Contains "late tool result")
                                                    "new model request excludes the old result"
                                        }
                                })

                    }
                testCaseTask "mid-turn guidance is not an independent rewind boundary"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let first = admit store root "first" []
                                    let _, observation = claimOwnerTurn store first.session []
                                    let steer = admit store root "steer" []

                                    store.CommitTurn(
                                        limits,
                                        observation.id,
                                        response [ ModelItem.Text(body "partial") ],
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let _, next = claimOwnerTurn store first.session []

                                    store.CommitTurn(
                                        limits,
                                        next.id,
                                        response [ ModelItem.Text(body "finished") ],
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let before = store.Controls first.session |> ok

                                    let rejected =
                                        store.ApplyControl(
                                            limits,
                                            first.session,
                                            "bad-rewind",
                                            owner,
                                            SessionControl.Rewind steer.entry,
                                            now ()
                                        )

                                    Expect.isError rejected "steer belongs to the initial user turn"

                                    Expect.equal
                                        (store.Controls first.session |> ok)
                                        before
                                        "failed selection leaves execution controls unchanged"

                                    control store first.session "rewind" (SessionControl.Rewind first.entry)

                                    return
                                        Expect.isEmpty
                                            (store.Conversation(first.session, limits) |> ok |> fst)
                                            "whole turn can be removed"
                                })

                    }
                testCaseTask "controls that finish idle work establish a new rewind boundary"
                <| fun () ->
                    task {
                        for clearGoal in [ true; false ] do
                            do!
                                temporary (fun root store ->
                                    task {
                                        let first = admit store root "first" []

                                        if clearGoal then
                                            control
                                                store
                                                first.session
                                                "goal"
                                                (SessionControl.Goal(0L, Some(exact "Finish")))

                                        let _, observation = claimOwnerTurn store first.session []

                                        let pending =
                                            if clearGoal then
                                                None
                                            else
                                                Some(admit store root "steer" [])

                                        store.CommitTurn(
                                            limits,
                                            observation.id,
                                            response [ ModelItem.Text(body "first reply") ],
                                            (fun _ _ -> Ok(CallResources.execution None)),
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let operation =
                                            match pending with
                                            | Some input -> SessionControl.WithdrawInput input.entry
                                            | None -> SessionControl.Goal(1L, None)

                                        control store first.session "finish" operation

                                        Expect.equal
                                            (store.SessionState first.session |> ok)
                                            SessionState.Idle
                                            "control finishes pending work"

                                        let second = admit store root "second" []
                                        let _, next = claimOwnerTurn store first.session []

                                        store.CommitTurn(
                                            limits,
                                            next.id,
                                            response [ ModelItem.Text(body "second reply") ],
                                            (fun _ _ -> Ok(CallResources.execution None)),
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let page =
                                            store.ConversationPage(first.session, None, None, None, None, 32) |> ok

                                        let entry =
                                            page.entries
                                            |> List.find (fun entry -> entry.id = EntryId.toText second.entry)

                                        Expect.isTrue entry.startsTurn "new message starts a separately editable turn"

                                        control
                                            store
                                            first.session
                                            "rewind-second"
                                            (SessionControl.Rewind second.entry)

                                        let history, _ = store.Conversation(first.session, limits) |> ok

                                        return
                                            Expect.equal
                                                (history
                                                 |> List.filter (function
                                                     | TranscriptItem.Input(InputSource.User, _) -> true
                                                     | _ -> false)
                                                 |> List.length)
                                                1
                                                "rewind preserves the first user turn"
                                    })

                    }
                testCaseTask "dispatch requires both admitted and current tool authority"
                <| fun () ->
                    task {
                        for admitted, current in [ false, true; true, false; true, true ] do
                            do!
                                temporary (fun root store ->
                                    task {
                                        return!
                                            task {
                                                let receipt = admit store root "authority" [ "write" ]

                                                let selected allowed =
                                                    if allowed then set [ "write" ] else Set.empty

                                                let bind id allowed =
                                                    control
                                                        store
                                                        receipt.session
                                                        id
                                                        (SessionControl.Bind
                                                            { BindingChange.empty with
                                                                tools = Some(selected allowed) })

                                                bind "initial" admitted
                                                let mutable executions = 0

                                                let writer =
                                                    tool "write" (fun _ _ _ ->
                                                        executions <- executions + 1
                                                        Task.FromResult(CallOutcome.Returned None))

                                                let _, turn =
                                                    claimOwnerTurn store receipt.session [ writer.declaration ]

                                                let _, calls, _ =
                                                    store.CommitTurn(
                                                        limits,
                                                        turn.id,
                                                        response [ native "write" ],
                                                        (fun _ _ -> Ok(CallResources.execution None)),
                                                        now ()
                                                    )
                                                    |> ok

                                                bind "current" current

                                                do!
                                                    run
                                                        store
                                                        (settings (model (fun _ -> response [])) [ writer ])
                                                        receipt.session


                                                Expect.equal
                                                    executions
                                                    (if admitted && current then 1 else 0)
                                                    "the common Runtime gate refuses revocation and retrospective widening"

                                                let observation =
                                                    store.Observations()
                                                    |> ok
                                                    |> List.find (fun item -> item.id = calls.Head.id)

                                                match admitted && current, observation.outcome with
                                                | true, Some(CallOutcome.Returned _) -> return ()
                                                | false, Some(CallOutcome.Refused _) -> return ()
                                                | _, outcome ->
                                                    return failtestf "Unexpected authority outcome: %A" outcome
                                            }
                                    })

                    }
                testCaseTask "completion routes reject mismatched targets and preserve the invocation"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let receipt = admit store root "completion" [ "work" ]
                                    let declaration = ToolDeclaration.create "work" "work" (exact "{}")
                                    let _, observation = claimOwnerTurn store receipt.session [ declaration ]
                                    let before = store.Observations() |> ok
                                    let usage = store.BudgetUsage receipt.session |> ok

                                    Expect.isError
                                        (store.CompleteTool(limits, observation.id, CallOutcome.Returned None, now ()))
                                        "a model cannot receive a tool result"

                                    Expect.isError
                                        (store.FailTurn(observation.id, CallOutcome.Returned(response []), now ()))
                                        "success cannot bypass turn admission"

                                    Expect.equal
                                        (store.Observations() |> ok)
                                        before
                                        "refusals leave observations unchanged"

                                    Expect.equal
                                        (store.BudgetUsage receipt.session |> ok)
                                        usage
                                        "reservations remain unchanged"

                                    Expect.isFalse
                                        (store.Controls receipt.session |> ok).paused
                                        "invalid completion does not pause work"

                                    let _, calls, _ =
                                        store.CommitTurn(
                                            limits,
                                            observation.id,
                                            response [ native "work" ],
                                            (fun _ _ -> Ok(CallResources.execution None)),
                                            now ()
                                        )
                                        |> ok

                                    let call, running = store.StartTool(calls.Head.id, now ()) |> ok

                                    Expect.isError
                                        (store.FailTurn(
                                            running.id,
                                            CallOutcome.Failed(Problem.create (body "failure")),
                                            now ()
                                        ))
                                        "a tool cannot enter model failure handling"

                                    Expect.isError
                                        (store.Transact(fun transaction ->
                                            StoreRecords.completeIn
                                                transaction
                                                running.id
                                                (CallOutcome.Returned(InvocationOutput.Model(response [])))
                                                CallState.Settled
                                                (now ())))
                                        "the shared commit boundary also checks output kind"

                                    Expect.equal
                                        (store.CallState call.id |> ok)
                                        CallState.Running
                                        "tool remains completable"

                                    return
                                        store.CompleteTool(limits, running.id, CallOutcome.Returned None, now ())
                                        |> ok
                                        |> ignore
                                })

                    }
                testCaseTask "pending user input withdrawal preserves history and rejects dispatched input"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let first = admit store root "first" []
                                    control store first.session "pause" SessionControl.Pause
                                    control store first.session "withdraw" (SessionControl.WithdrawInput first.entry)

                                    control
                                        store
                                        first.session
                                        "withdraw-again"
                                        (SessionControl.WithdrawInput first.entry)

                                    Expect.isEmpty
                                        (store.PendingInputs first.session |> ok)
                                        "withdrawn input leaves the pending context"

                                    let retained =
                                        store.ConversationRecord(EntryId.toText first.entry, session = first.session)
                                        |> ok
                                        |> Option.get

                                    Expect.equal
                                        retained.inputState
                                        (Some "withdrawn")
                                        "retained history records withdrawal"

                                    match retained.payload with
                                    | ConversationPayload.Input input ->
                                        Expect.equal
                                            (Content.preview input.content)
                                            "Continue the task."
                                            "original bytes remain"
                                    | _ -> failtest "Original message must remain readable."

                                    let replacement = admit store root "replacement" []
                                    control store first.session "resume" SessionControl.Resume
                                    claimOwnerTurn store first.session [] |> ignore

                                    Expect.isError
                                        (store.ApplyControl(
                                            limits,
                                            first.session,
                                            "too-late",
                                            owner,
                                            SessionControl.WithdrawInput replacement.entry,
                                            now ()
                                        ))
                                        "dispatch wins the withdrawal race"

                                    let another = admit store root "during-model" []

                                    control
                                        store
                                        first.session
                                        "withdraw-new"
                                        (SessionControl.WithdrawInput another.entry)

                                    return
                                        Expect.isTrue
                                            (store.PendingInputs first.session
                                             |> ok
                                             |> List.exists (fun input -> input.id = replacement.entry))
                                            "withdrawal never removes input from the request in flight"
                                })

                    }
                testCaseTask "shutdown suspension rolls back with its history and refuses queued tools on success"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let receipt = admit store root "first" [ "record" ]

                                    control
                                        store
                                        receipt.session
                                        "goal"
                                        (SessionControl.Goal(0L, Some(exact "Finish the work.")))

                                    let declaration =
                                        (tool "record" (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None)))
                                            .declaration

                                    let _, observation = claimOwnerTurn store receipt.session [ declaration ]

                                    store.CommitTurn(
                                        limits,
                                        observation.id,
                                        response [ native "record" ],
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let queued = store.ReadyTools receipt.session |> ok |> List.exactlyOne
                                    let goal = store.Goal receipt.session |> ok
                                    let before = store.Controls receipt.session |> ok

                                    store.Transact(fun transaction ->
                                        Database.execute
                                            transaction.connection
                                            transaction.transaction
                                            "CREATE TEMP TRIGGER fail_shutdown BEFORE INSERT ON entries WHEN NEW.meaning_digest = 'shutdown' BEGIN SELECT RAISE(ABORT, 'injected shutdown failure'); END;"
                                            []
                                        |> ignore)
                                    |> ok

                                    Expect.throws
                                        (fun () -> store.SuspendExecution(limits, now ()) |> ignore)
                                        "storage failure stays visible"

                                    Expect.equal (store.Controls receipt.session |> ok) before "suspension rolled back"
                                    Expect.equal (store.CallCancelled queued.id |> ok) false "cancellation rolled back"

                                    store.Transact(fun transaction ->
                                        Database.execute
                                            transaction.connection
                                            transaction.transaction
                                            "DROP TRIGGER fail_shutdown;"
                                            []
                                        |> ignore)
                                    |> ok

                                    store.SuspendExecution(limits, now ()) |> ok
                                    Expect.isTrue (store.Controls receipt.session |> ok).paused "suspension committed"
                                    Expect.equal (store.Goal receipt.session |> ok) goal "Goal decision is unchanged"

                                    Expect.isEmpty
                                        (store.ReadyTools receipt.session |> ok)
                                        "no queued dispatch after shutdown"

                                    let observation =
                                        store.Observations()
                                        |> ok
                                        |> List.find (fun observed -> observed.id = queued.id)

                                    Expect.isNone observation.startedAt "queued tool never started"

                                    match observation.outcome with
                                    | Some(CallOutcome.Refused _) -> return ()
                                    | other -> return failtestf "Expected refusal, got %A" other
                                })

                    }
                testCaseTask "host stop refuses late capture and dispatch while retaining observations and Goals"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let first = admit store root "first" [ "record" ]

                                            control
                                                store
                                                first.session
                                                "goal"
                                                (SessionControl.Goal(0L, Some(exact "Finish later.")))

                                            let goal = store.Goal first.session |> ok
                                            let _, observation = claimOwnerTurn store first.session []
                                            let inputs = store.PendingInputs first.session |> ok
                                            let binding = (store.Session first.session |> ok |> Option.get).binding
                                            use capturing = new ManualResetEventSlim()
                                            use release = new ManualResetEventSlim()

                                            let late =
                                                Task.Run(fun () ->
                                                    store.AdmitMessage(
                                                        limits,
                                                        { requestId = "late"
                                                          selector = "main"
                                                          requestedWorkdir = None
                                                          binding = binding
                                                          content = body "late" },
                                                        capture =
                                                            (fun () ->
                                                                capturing.Set()

                                                                if not (release.Wait(TimeSpan.FromSeconds 5.)) then
                                                                    failtest "capture was not released"

                                                                Ok(body "captured"))
                                                    ))

                                            do!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            let! awaited1 =
                                                                Galatea.TestSupport.TestWait.ForSignal(
                                                                    capturing.WaitHandle,
                                                                    TimeSpan.FromSeconds 5.
                                                                )

                                                            Expect.isTrue
                                                                (awaited1)
                                                                "capture started before host stop"

                                                            store.StopAdmission()
                                                            Expect.isTrue store.IsStopping "admission is closed"
                                                            release.Set()
                                                            let! awaited17 = late
                                                            Expect.isError (awaited17) "late capture cannot commit"

                                                            Expect.isError
                                                                (store.SetSessionTitle(first.session, "late"))
                                                                "new mutation is refused"

                                                            Expect.isError
                                                                (store.ApplyControl(
                                                                    limits,
                                                                    first.session,
                                                                    "resume",
                                                                    owner,
                                                                    SessionControl.Resume,
                                                                    now ()
                                                                ))
                                                                "resume cannot reopen this host"

                                                            let observed, tools, _ =
                                                                store.CommitTurn(
                                                                    limits,
                                                                    observation.id,
                                                                    response [ native "record" ],
                                                                    (fun _ _ -> Ok(CallResources.execution None)),
                                                                    now ()
                                                                )
                                                                |> ok

                                                            Expect.isSome
                                                                observed.outcome
                                                                "late model observation is retained"

                                                            Expect.isEmpty tools "late response cannot admit tools"

                                                            Expect.equal
                                                                (store.PendingInputs first.session |> ok)
                                                                inputs
                                                                "guidance stays unread"

                                                            Expect.equal
                                                                (store.Goal first.session |> ok)
                                                                goal
                                                                "host stop does not decide the Goal"

                                                            Expect.throws
                                                                (fun () ->
                                                                    claimOwnerTurn store first.session [] |> ignore)
                                                                "new model dispatch is refused"

                                                            store.SuspendExecution(limits, now ()) |> ok

                                                            return
                                                                Expect.isTrue
                                                                    (store.Controls first.session |> ok).paused
                                                                    "cleanup can still save suspension"
                                                        })
                                                    (fun () ->
                                                        task {
                                                            release.Set()

                                                            let! _ =
                                                                Galatea.TestSupport.TestWait.ForTask(
                                                                    late,
                                                                    TimeSpan.FromSeconds 5.
                                                                )

                                                            return ()
                                                        }))
                                        }
                                })

                    }
                testCaseTask "Session snapshots capture active operations and history in one projection"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let first = admit store root "first" [ "record"; "later" ]

                                    let declarations =
                                        [ "record"; "later" ]
                                        |> List.map (fun name ->
                                            (tool name (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None)))
                                                .declaration)

                                    let _, model = claimOwnerTurn store first.session declarations

                                    store.CommitTurn(
                                        limits,
                                        model.id,
                                        response [ native "record"; native "later" ],
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let queued = store.ReadyTools first.session |> ok

                                    Expect.equal
                                        (store.SessionState first.session |> ok)
                                        SessionState.Runnable
                                        "admitted tools await dispatch"

                                    let _, observation = store.StartTool(queued[0].id, now ()) |> ok
                                    let snapshot = store.SessionStatus first.session |> ok |> Option.get

                                    Expect.equal
                                        snapshot.activeCalls.Length
                                        2
                                        "queued and running operations are present"

                                    Expect.equal snapshot.runningCalls 1 "count and operation details agree"

                                    Expect.equal
                                        snapshot.state
                                        SessionState.Running
                                        "tool execution is running Session work"

                                    let listed =
                                        store.ListSessions(false, None, None, Some SessionState.Running, None, 10)
                                        |> ok

                                    Expect.equal
                                        (listed.sessions |> List.map _.session.id)
                                        [ first.session ]
                                        "running filter includes tools"

                                    Expect.stringStarts
                                        listed.sessions.Head.activity
                                        "Running "
                                        "activity agrees with state"

                                    control store first.session "pause-running" SessionControl.Pause
                                    let paused = store.SessionStatus first.session |> ok |> Option.get

                                    Expect.equal
                                        paused.state
                                        SessionState.Paused
                                        "pause takes precedence over an already started tool"

                                    Expect.equal paused.runningCalls 1 "pause does not erase physical work"
                                    control store first.session "resume-running" SessionControl.Resume

                                    let _, observed, state =
                                        snapshot.activeCalls |> List.find (fun (call, _, _) -> call.id = queued[0].id)

                                    Expect.equal state CallState.Running "running state is captured"

                                    Expect.equal
                                        (observed |> Option.map _.id)
                                        (Some observation.id)
                                        "current invocation identity is captured"

                                    Expect.isTrue
                                        (snapshot.historyPosition >= observation.position)
                                        "history boundary follows the captured start"

                                    store.CompleteTool(limits, observation.id, CallOutcome.Returned None, now ())
                                    |> ok
                                    |> ignore

                                    let finished = store.SessionStatus first.session |> ok |> Option.get

                                    Expect.equal
                                        finished.state
                                        SessionState.Runnable
                                        "remaining admitted work is not idle"

                                    Expect.equal
                                        (finished.activeCalls |> List.map (fun (call, _, _) -> call.id))
                                        [ queued[1].id ]
                                        "finished operation leaves the active projection"

                                    Expect.isGreaterThan
                                        finished.historyPosition
                                        snapshot.historyPosition
                                        "completion advances retained history"

                                    let _, uncertain = store.StartTool(queued[1].id, now ()) |> ok

                                    store.CompleteTool(
                                        limits,
                                        uncertain.id,
                                        CallOutcome.Indeterminate(Problem.create (body "Unknown external effect.")),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let attention =
                                        store.ListSessions(
                                            false,
                                            None,
                                            None,
                                            Some SessionState.Runnable,
                                            None,
                                            10,
                                            attentionOnly = true
                                        )
                                        |> ok

                                    Expect.equal
                                        (attention.sessions |> List.map _.session.id)
                                        [ first.session ]
                                        "an observed unknown outcome preserves attention while allowing continuation"

                                    return
                                        Expect.stringContains
                                            attention.sessions.Head.activity
                                            "unknown outcome: later"
                                            "the unknown tool remains discoverable"
                                })

                    }
                testCaseTask "host stop refuses queued tools and still records a running tool result"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let first = admit store root "first" [ "record"; "later" ]

                                    let declarations =
                                        [ "record"; "later" ]
                                        |> List.map (fun name ->
                                            (tool name (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None)))
                                                .declaration)

                                    let _, observation = claimOwnerTurn store first.session declarations

                                    store.CommitTurn(
                                        limits,
                                        observation.id,
                                        response [ native "record"; native "later" ],
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    let queued = store.ReadyTools first.session |> ok
                                    let _, running = store.StartTool(queued[0].id, now ()) |> ok
                                    store.StopAdmission()

                                    Expect.isError
                                        (store.StartTool(queued[1].id, now ()))
                                        "queued execution cannot start"

                                    store.CompleteTool(limits, running.id, CallOutcome.Returned None, now ())
                                    |> ok
                                    |> ignore

                                    let saved =
                                        store.Observations() |> ok |> List.find (fun item -> item.id = running.id)

                                    return
                                        Expect.isSome
                                            saved.outcome
                                            "tool observation survives shutdown admission fence"
                                })

                    }
                testCaseTask "controls have typed history and receipts without entering the inbox"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxPendingInputs = 1 }

                                    let original = admit store root "original" []
                                    let pending = store.PendingInputs original.session |> ok

                                    let pause () =
                                        store.ApplyControl(
                                            limits,
                                            original.session,
                                            "pause",
                                            owner,
                                            SessionControl.Pause,
                                            now ()
                                        )
                                        |> ok

                                    let first = pause ()
                                    Expect.isTrue (pause ()).duplicate "controls deduplicate outside the inbox"

                                    Expect.equal
                                        (store.PendingInputs original.session |> ok)
                                        pending
                                        "full inbox does not block controls or receive them"

                                    Expect.isError
                                        (store.ApplyControl(
                                            limits,
                                            original.session,
                                            "original",
                                            owner,
                                            SessionControl.Resume,
                                            now ()
                                        ))
                                        "message identity cannot become a control"

                                    Expect.isError
                                        (store.AdmitMessage(
                                            limits,
                                            { requestId = "pause"
                                              selector = "main"
                                              requestedWorkdir = None
                                              binding = (store.Session original.session |> ok |> Option.get).binding
                                              content = body "different" }
                                        ))
                                        "control identity cannot become a message"

                                    let history =
                                        store.ConversationRecord(
                                            EntryId.toText first.entry,
                                            session = original.session
                                        )
                                        |> ok
                                        |> Option.get

                                    match history.payload with
                                    | ConversationPayload.Control record ->
                                        Expect.equal
                                            record.operation
                                            SessionControl.Pause
                                            "history retains the structured command"

                                        Expect.equal record.source owner "source is retained"

                                        Expect.equal
                                            record.position
                                            first.position
                                            "receipt names the committed history entry"
                                    | other -> failtestf "Expected control history: %A" other

                                    let page =
                                        store.ConversationPage(original.session, None, None, None, None, 32) |> ok

                                    Expect.equal
                                        (page.entries
                                         |> List.filter (fun entry -> entry.kind = ConversationKind.Control)
                                         |> List.length)
                                        1
                                        "controls retain their own history kind"

                                    control store original.session "resume" SessionControl.Resume
                                    let _, observation = claimOwnerTurn store original.session []

                                    Expect.isFalse
                                        (observation.request.Value.inputs |> List.contains first.entry)
                                        "model input does not consume commands"

                                    return
                                        Expect.throwsT<StoreFailure>
                                            (fun () ->
                                                store.Transact(fun transaction ->
                                                    StoreRecords.execute
                                                        transaction
                                                        "UPDATE entries SET retired = 0 WHERE id = @id;"
                                                        [ "@id", box (EntryId.toText first.entry) ]
                                                    |> ignore)
                                                |> ignore)
                                            "schema excludes controls from the inbox"
                                })

                    }
                testCaseTask "a failed control history write rolls back its state change"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let receipt = admit store root "first" []

                                    store.Transact(fun transaction ->
                                        StoreRecords.execute
                                            transaction
                                            "CREATE TRIGGER fail_control BEFORE INSERT ON entries WHEN NEW.kind = 'control' BEGIN SELECT RAISE(ABORT, 'control history failure'); END;"
                                            []
                                        |> ignore)
                                    |> ok

                                    Expect.throwsT<StoreFailure>
                                        (fun () ->
                                            store.ApplyControl(
                                                limits,
                                                receipt.session,
                                                "cancel",
                                                owner,
                                                SessionControl.Cancel,
                                                now ()
                                            )
                                            |> ignore)
                                        "state and command history commit together"

                                    Expect.isFalse (store.Controls receipt.session |> ok).stopped "stop rolled back"

                                    Expect.equal
                                        (store.PendingInputs receipt.session |> ok |> List.map _.id)
                                        [ receipt.entry ]
                                        "guidance survives the failed control"

                                    store.Transact(fun transaction ->
                                        StoreRecords.execute transaction "DROP TRIGGER fail_control;" [] |> ignore)
                                    |> ok

                                    let accepted =
                                        store.ApplyControl(
                                            limits,
                                            receipt.session,
                                            "cancel",
                                            owner,
                                            SessionControl.Cancel,
                                            now ()
                                        )
                                        |> ok

                                    return Expect.isFalse accepted.duplicate "failed admission created no receipt"
                                })

                    }
                testCaseTask "Call owner observation retains Stop after Resume"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let admitted = admit store root "owner" []
                                    let call, observation = claimOwnerTurn store admitted.session []

                                    store.CommitTurn(
                                        limits,
                                        observation.id,
                                        response [],
                                        (fun _ _ -> Error "No tools"),
                                        now ()
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.CallOwnerStopped call.id)
                                        (Ok false)
                                        "the live owner stays open"

                                    control store admitted.session "cancel-owner" SessionControl.Cancel

                                    Expect.equal
                                        (store.CallOwnerStopped call.id)
                                        (Ok true)
                                        "Stop invalidates a settled launch"

                                    control store admitted.session "resume-owner" SessionControl.Resume

                                    Expect.isFalse
                                        (store.Controls admitted.session |> ok).ended
                                        "the Session remains open"

                                    Expect.equal
                                        (store.CallOwnerStopped call.id)
                                        (Ok true)
                                        "Resume cannot revive the old launch"

                                    store.Transact(fun transaction ->
                                        StoreRecords.execute
                                            transaction
                                            "UPDATE calls SET payload = NULL WHERE id = @id;"
                                            [ "@id", box (CallId.toText call.id) ]
                                        |> ignore)
                                    |> ok

                                    Expect.equal
                                        (store.CallOwnerStopped call.id)
                                        (Ok true)
                                        "retained columns preserve cancellation after payload removal"

                                    control store admitted.session "close-owner" SessionControl.Close

                                    return
                                        Expect.equal
                                            (store.CallOwnerStopped call.id)
                                            (Ok true)
                                            "root close ends the owner"
                                })

                    }
                testCaseTask "Call owner observation follows child completion and inherited end boundaries"
                <| fun () ->
                    task {
                        for ending in [ "complete"; "parent-cancel"; "parent-close"; "delegation-cancel" ] do
                            do!
                                temporary (fun root store ->
                                    task {
                                        let admitted = admit store root "owner" [ "delegate" ]

                                        let declaration =
                                            (tool "delegate" (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None)))
                                                .declaration

                                        let _, parentObservation =
                                            claimOwnerTurn store admitted.session [ declaration ]

                                        let _, calls, _ =
                                            store.CommitTurn(
                                                limits,
                                                parentObservation.id,
                                                response [ native "delegate" ],
                                                (fun _ _ -> Ok(CallResources.execution None)),
                                                now ()
                                            )
                                            |> ok

                                        let source = List.exactlyOne calls
                                        let _, sourceObservation = store.StartTool(source.id, now ()) |> ok

                                        let child =
                                            store.StartChild(
                                                limits,
                                                source.id,
                                                { definition = (exact "Finish child work.")
                                                  inputs = body "Selected context."
                                                  binding = source.binding
                                                  goal = false }
                                            )
                                            |> ok

                                        store.CompleteTool(
                                            limits,
                                            sourceObservation.id,
                                            CallOutcome.Returned None,
                                            now ()
                                        )
                                        |> ok
                                        |> ignore

                                        let call, childObservation = claimOwnerTurn store child []

                                        Expect.equal
                                            (store.CallOwnerStopped call.id)
                                            (Ok false)
                                            "the child starts open"

                                        match ending with
                                        | "complete" ->
                                            store.CommitTurn(
                                                limits,
                                                childObservation.id,
                                                response [],
                                                (fun _ _ -> Error "No tools"),
                                                now ()
                                            )
                                            |> ok
                                            |> ignore

                                            store.AdvanceChildren(limits, now ()) |> ok |> ignore

                                            Expect.isFalse
                                                (store.Controls child |> ok).ended
                                                "normal reporting keeps the Session open"
                                        | "parent-cancel" ->
                                            control store admitted.session ending SessionControl.Cancel
                                        | "parent-close" -> control store admitted.session ending SessionControl.Close
                                        | "delegation-cancel" ->
                                            store.Transact(fun transaction ->
                                                StoreRecords.cancelCalls
                                                    transaction
                                                    limits
                                                    admitted.session
                                                    (now ())
                                                    None)
                                            |> ok
                                        | _ -> failtest "Unknown fixture ending."

                                        if ending <> "complete" then
                                            Expect.isFalse
                                                (store.Transact(fun transaction ->
                                                    StoreRecords.controlsIn transaction child)
                                                 |> ok)
                                                    .ended
                                                "the observer must follow inherited controls"

                                        return Expect.equal (store.CallOwnerStopped call.id) (Ok true) ending
                                    })

                    }
                testCaseTask "Call owner observation fails explicitly for missing storage or ownership"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let missing = CallId.derive [ "missing-owner" ] |> ok

                                    Expect.isError
                                        (store.CallOwnerStopped missing)
                                        "a missing Call is not an open owner"

                                    let admitted = admit store root "owner" []
                                    let call, _ = claimOwnerTurn store admitted.session []

                                    store.WithConnection(fun connection ->
                                        use command = connection.CreateCommand()
                                        command.CommandText <- "PRAGMA foreign_keys = OFF; DELETE FROM sessions;"
                                        command.ExecuteNonQuery() |> ignore)

                                    return
                                        Expect.isError
                                            (store.CallOwnerStopped call.id)
                                            "a missing Session is not an open owner"
                                })

                    }
                testCaseTask "cancelled source preparation cannot claim a turn with newer guidance"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    let first = admit store root "first" []
                                    let beforeCancel = (store.Controls first.session |> ok).cancelPosition
                                    control store first.session "cancel" SessionControl.Cancel
                                    let fresh = admit store root "fresh" []
                                    let session = store.Session first.session |> ok |> Option.get
                                    let epoch = store.PresentationEpoch session.id |> ok |> Option.get
                                    let afterCancel = (store.Controls session.id |> ok).cancelPosition

                                    Expect.equal
                                        (store.RecordPresentation(
                                            limits,
                                            session.id,
                                            epoch,
                                            expectedBinding = session.binding,
                                            expectedCancelPosition = beforeCancel
                                        ))
                                        (Error DispatchError.StaleRequest)
                                        "an old source generation cannot publish its presentation"

                                    let inputs = store.PendingInputs session.id |> ok

                                    Expect.isFalse
                                        (inputs |> List.exists (fun input -> input.kind = InputKind.Presentation))
                                        "the rejected presentation leaves no record"

                                    let request =
                                        { facts =
                                            { session = session.id
                                              binding = session.binding
                                              prefix = body "Prepared before cancellation."
                                              purpose = ModelPurpose.Respond
                                              imageDetailPolicy = ImageDetailPolicy.PerImage
                                              prefixDigest = "old-prefix"
                                              tools = []
                                              inputs = inputs |> List.map _.id }
                                          conversation = Transcript.appendInputs [] inputs
                                          envelopes = [] }

                                    Expect.contains
                                        request.inputs
                                        fresh.entry
                                        "the request contains ready post-cancel guidance"

                                    Expect.equal
                                        (store.BeginModelStep(request, now (), expectedCancelPosition = beforeCancel))
                                        (Error DispatchError.StaleRequest)
                                        "ready new input does not authorize reusing pre-cancel sources"

                                    Expect.isEmpty (store.Calls() |> ok) "the stale claim leaves no admitted Call"

                                    Expect.isEmpty
                                        (store.Observations() |> ok)
                                        "the stale claim leaves no CallObservation or reservation"

                                    let current =
                                        { request with
                                            facts =
                                                { request.facts with
                                                    prefix = body "Prepared after cancellation."
                                                    prefixDigest = "current-prefix" } }

                                    let _, observation =
                                        store.BeginModelStep(current, now (), expectedCancelPosition = afterCancel)
                                        |> ok

                                    return
                                        Expect.equal
                                            observation.request
                                            (Some(ModelRequestRecord.ofRequest current))
                                            "fresh preparation claims the current guidance"
                                })

                    } ]
          testList
              "e2e"
              [ testCaseTask "cancel holds pending guidance until a fresh user action and preserves independent pause"
                <| fun () ->
                    task {
                        for restartWith in [ "message"; "resume"; "goal"; "paused-message" ] do
                            do!
                                temporary (fun root store ->
                                    task {
                                        return!
                                            task {
                                                let first = admit store root "first" []
                                                let second = admit store root "second" []

                                                control
                                                    store
                                                    first.session
                                                    "goal"
                                                    (SessionControl.Goal(0L, Some(exact "Old goal")))

                                                if restartWith = "paused-message" then
                                                    control store first.session "pause" SessionControl.Pause

                                                control store first.session "stop" SessionControl.Cancel
                                                let stopped = store.Controls first.session |> ok
                                                Expect.isTrue stopped.stopped "cancellation holds queued work"
                                                let pending = store.PendingInputs first.session |> ok |> List.map _.id
                                                Expect.contains pending first.entry "first message is held"
                                                Expect.contains pending second.entry "second message is held"
                                                let mutable requests = []

                                                let configuration =
                                                    settings
                                                        (model (fun request ->
                                                            requests <- request :: requests
                                                            response []))
                                                        []

                                                do! run store configuration first.session

                                                Expect.isEmpty
                                                    requests
                                                    "old queued messages cannot restart the stopped run"

                                                match restartWith with
                                                | "resume" ->
                                                    control store first.session "resume" SessionControl.Resume
                                                | "goal" ->
                                                    let revision =
                                                        (store.Goal first.session |> ok |> Option.get).revision

                                                    control
                                                        store
                                                        first.session
                                                        "new-goal"
                                                        (SessionControl.Goal(revision, Some(exact "New goal")))
                                                | _ -> admit store root "after-stop" [] |> ignore

                                                if restartWith = "paused-message" then
                                                    do! run store configuration first.session
                                                    Expect.isEmpty requests "new input cannot bypass explicit pause"
                                                    control store first.session "resume" SessionControl.Resume

                                                let single =
                                                    settings
                                                        (model (fun request ->
                                                            requests <- request :: requests

                                                            control
                                                                store
                                                                first.session
                                                                "pause-after-dispatch"
                                                                SessionControl.Pause

                                                            response []))
                                                        []

                                                do! run store single first.session
                                                let resumed = List.exactlyOne requests

                                                Expect.contains
                                                    resumed.inputs
                                                    first.entry
                                                    "the resumed request includes retained guidance"

                                                Expect.contains
                                                    resumed.inputs
                                                    second.entry
                                                    "all earlier guidance remains available"

                                                Expect.stringContains
                                                    (text resumed)
                                                    ("Execution stopped at history position "
                                                     + string stopped.cancelPosition)
                                                    "stop boundary comes from owning state"

                                                let goal = store.Goal first.session |> ok |> Option.get

                                                Expect.equal
                                                    goal.state
                                                    (if restartWith = "goal" then
                                                         GoalState.Active
                                                     else
                                                         GoalState.Cancelled)
                                                    "ordinary resume does not reactivate a cancelled goal"

                                                if restartWith <> "goal" then
                                                    return
                                                        Expect.stringContains
                                                            (text resumed)
                                                            "does not authorize automatic continuation"
                                                            "terminal Goal state replaces the old authorization"
                                            }
                                    })

                    }
                testCaseTask "output overflow pauses the loop and explicit resume uses the retained guidance"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "original" [ "record" ]
                                            let mutable turns = 0
                                            let mutable executed = 0
                                            let mutable resumed = []

                                            let adapter =
                                                model (fun request ->
                                                    turns <- turns + 1

                                                    if turns = 1 then
                                                        response
                                                            [ native "record"
                                                              ModelItem.Text(body (String.replicate 40000 "a"))
                                                              ModelItem.Text(body (String.replicate 40000 "b")) ]
                                                    else
                                                        resumed <- request.inputs

                                                        response
                                                            [ ModelItem.Text(body "Finished after explicit resume.") ])

                                            let record =
                                                tool "record" (fun _ _ _ ->
                                                    executed <- executed + 1
                                                    Task.FromResult(CallOutcome.Returned None))

                                            let configuration = settings adapter [ record ]
                                            do! run store configuration receipt.session
                                            Expect.equal turns 1 "overflow does not auto-retry"
                                            Expect.equal executed 0 "no tool in the rejected response executes"

                                            Expect.isTrue
                                                (store.Controls receipt.session |> ok).paused
                                                "the loop suspends"

                                            let guidance = admit store root "guidance" [ "record" ]
                                            do! run store configuration receipt.session
                                            Expect.equal turns 1 "new input does not bypass suspension"
                                            control store receipt.session "resume" SessionControl.Resume
                                            do! run store configuration receipt.session
                                            Expect.equal turns 2 "resume prepares a fresh request"
                                            Expect.contains resumed receipt.entry "original input remains available"

                                            Expect.contains
                                                resumed
                                                guidance.entry
                                                "new guidance joins the resumed request"

                                            Expect.equal executed 0 "discarded tool calls are never replayed"

                                            return
                                                Expect.isFalse
                                                    (store.Controls receipt.session |> ok).paused
                                                    "the valid response completes normally"
                                        }
                                })

                    }
                testCaseTask "host shutdown bounds uncooperative adapters and preserves the Goal and guidance"
                <| fun () ->
                    task {
                        for mode in [ "async"; "sync"; "callback" ] do
                            let mutable lateContext: OperationContext option = None

                            do!
                                temporary (fun root store ->
                                    task {
                                        return!
                                            task {
                                                let receipt = admit store root "first" [ "record" ]

                                                control
                                                    store
                                                    receipt.session
                                                    "goal"
                                                    (SessionControl.Goal(0L, Some(exact "Finish the work.")))

                                                let originalGoal = store.Goal receipt.session |> ok
                                                use entered = new ManualResetEventSlim(false)
                                                use release = new ManualResetEventSlim(false)
                                                use callbackEntered = new ManualResetEventSlim(false)
                                                use callbackExited = new ManualResetEventSlim(false)
                                                use adapterExited = new ManualResetEventSlim(false)

                                                let pending =
                                                    TaskCompletionSource<CallOutcome<TurnResponse>>(
                                                        TaskCreationOptions.RunContinuationsAsynchronously
                                                    )

                                                let mutable events = 0

                                                let adapter =
                                                    { imageDetailPolicy = ImageDetailPolicy.PerImage
                                                      turn =
                                                        fun context _ token ->
                                                            lateContext <- Some context

                                                            context.observeUsage
                                                                { ModelUsage.unknown with
                                                                    inputTokens = Some 17L }

                                                            if mode = "callback" then
                                                                token.Register(fun () ->
                                                                    callbackEntered.Set()
                                                                    release.Wait()
                                                                    callbackExited.Set())
                                                                |> ignore

                                                            entered.Set()

                                                            if mode = "sync" then
                                                                release.Wait()
                                                                adapterExited.Set()

                                                                Task.FromResult(
                                                                    CallOutcome.Returned(response [ native "record" ])
                                                                )
                                                            else
                                                                task {
                                                                    let! result = pending.Task
                                                                    adapterExited.Set()
                                                                    return result
                                                                } }

                                                let configuration =
                                                    { settings adapter [] with
                                                        notify = fun _ -> Interlocked.Increment(&events) |> ignore }

                                                let execution =
                                                    Execution(
                                                        store,
                                                        configuration,
                                                        shutdownTimeout = TimeSpan.FromMilliseconds 150.
                                                    )

                                                use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                                                let running = execution.Run stop.Token

                                                do!
                                                    (Galatea.TestSupport.withAsyncCleanup
                                                        (fun () ->
                                                            task {
                                                                let! awaited3 =
                                                                    Galatea.TestSupport.TestWait.ForSignal(
                                                                        entered.WaitHandle,
                                                                        TimeSpan.FromSeconds 3.
                                                                    )

                                                                Expect.isTrue (awaited3) "model entered"
                                                                let guidance = admit store root "later" [ "record" ]
                                                                let timer = Diagnostics.Stopwatch.StartNew()
                                                                stop.Cancel()

                                                                Expect.isLessThan
                                                                    timer.Elapsed
                                                                    (TimeSpan.FromSeconds 1.)
                                                                    "signal handler does not run adapter callbacks"

                                                                let mutable failure = ""

                                                                try
                                                                    do! running.WaitAsync(TimeSpan.FromSeconds 3.)

                                                                with error ->
                                                                    failure <- error.ToString()

                                                                Expect.stringContains
                                                                    failure
                                                                    "Shutdown cleanup exceeded its wait limit"
                                                                    mode

                                                                Expect.isTrue
                                                                    (store.Controls receipt.session |> ok).paused
                                                                    "shutdown persists suspension"

                                                                Expect.equal
                                                                    (store.Goal receipt.session |> ok)
                                                                    originalGoal
                                                                    "host exit is not a Goal decision"

                                                                let retained =
                                                                    store.PendingInputs receipt.session
                                                                    |> ok
                                                                    |> List.map _.id

                                                                Expect.contains
                                                                    retained
                                                                    receipt.entry
                                                                    "original guidance remains"

                                                                Expect.contains
                                                                    retained
                                                                    guidance.entry
                                                                    "later guidance remains"

                                                                let observation =
                                                                    store.Observations() |> ok |> List.exactlyOne

                                                                Expect.equal
                                                                    observation.usage.inputTokens
                                                                    (Some 17L)
                                                                    "observed usage survives"

                                                                match observation.outcome with
                                                                | Some(CallOutcome.Indeterminate _) -> ()
                                                                | other ->
                                                                    failtestf
                                                                        "Expected unknown shutdown outcome, got %A"
                                                                        other

                                                                let count = Volatile.Read(&events)
                                                                let context = lateContext.Value

                                                                context.observeUsage
                                                                    { ModelUsage.unknown with
                                                                        inputTokens = Some 999L }

                                                                context.stream
                                                                    { session = context.session
                                                                      turn = context.callId
                                                                      reasoning = false
                                                                      text = "late" }

                                                                Expect.equal
                                                                    (store.Observations() |> ok |> List.exactlyOne)
                                                                    observation
                                                                    "late usage cannot access retired execution"

                                                                Expect.equal
                                                                    (Volatile.Read(&events))
                                                                    count
                                                                    "late stream is closed"

                                                                do!
                                                                    (Galatea.TestSupport.throwsTask<exn>
                                                                        (fun () ->
                                                                            task {
                                                                                let! _ =
                                                                                    execution.Step(
                                                                                        receipt.session,
                                                                                        CancellationToken.None
                                                                                    )

                                                                                return ()
                                                                            })
                                                                        "shutdown execution cannot restart")

                                                                if mode = "callback" then
                                                                    return
                                                                        Expect.isTrue
                                                                            callbackEntered.IsSet
                                                                            "blocked callback participated in cleanup"
                                                            })
                                                        (fun () ->
                                                            task {
                                                                stop.Cancel()
                                                                release.Set()

                                                                pending.TrySetResult(
                                                                    CallOutcome.Returned(response [ native "record" ])
                                                                )
                                                                |> ignore

                                                                let! awaited4 =
                                                                    Galatea.TestSupport.TestWait.ForSignal(
                                                                        adapterExited.WaitHandle,
                                                                        TimeSpan.FromSeconds 3.
                                                                    )

                                                                Expect.isTrue (awaited4) "release controlled adapter"

                                                                if mode = "callback" then
                                                                    let! awaited5 =
                                                                        Galatea.TestSupport.TestWait.ForSignal(
                                                                            callbackExited.WaitHandle,
                                                                            TimeSpan.FromSeconds 3.
                                                                        )

                                                                    Expect.isTrue
                                                                        (awaited5)
                                                                        "release controlled callback"

                                                                try
                                                                    return! running
                                                                with _ ->
                                                                    return ()
                                                            }))

                                                return
                                                    Expect.equal
                                                        (store.Calls() |> ok |> List.length)
                                                        1
                                                        "late tool proposal is never admitted"
                                            }
                                    })


                            lateContext.Value.observeUsage
                                { ModelUsage.unknown with
                                    inputTokens = Some 1000L }
                    }
                testCaseTask "host shutdown bounds preparation without losing its pending message"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []
                                            use entered = new ManualResetEventSlim(false)
                                            use release = new ManualResetEventSlim(false)
                                            use finished = new ManualResetEventSlim(false)
                                            let mutable turns = 0

                                            let adapter =
                                                model (fun _ ->
                                                    Interlocked.Increment(&turns) |> ignore
                                                    response [])

                                            let configuration =
                                                { settings adapter [] with
                                                    prefix =
                                                        fun _ ->
                                                            entered.Set()

                                                            try
                                                                release.Wait()
                                                                body "Prepared instructions."
                                                            finally
                                                                finished.Set() }

                                            let execution =
                                                Execution(
                                                    store,
                                                    configuration,
                                                    shutdownTimeout = TimeSpan.FromMilliseconds 100.
                                                )

                                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                                            let running = execution.Run stop.Token

                                            do!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            let! awaited6 =
                                                                Galatea.TestSupport.TestWait.ForSignal(
                                                                    entered.WaitHandle,
                                                                    TimeSpan.FromSeconds 3.
                                                                )

                                                            Expect.isTrue (awaited6) "preparation entered"
                                                            stop.Cancel()
                                                            let mutable failure = ""

                                                            try
                                                                do! running.WaitAsync(TimeSpan.FromSeconds 3.)

                                                            with error ->
                                                                failure <- error.ToString()

                                                            Expect.stringContains
                                                                failure
                                                                "Shutdown cleanup exceeded its wait limit"
                                                                "bounded source preparation"

                                                            Expect.isTrue
                                                                (store.Controls receipt.session |> ok).paused
                                                                "input is suspended"

                                                            Expect.isEmpty
                                                                (store.Observations() |> ok)
                                                                "no model request was dispatched"

                                                            return
                                                                Expect.contains
                                                                    (store.PendingInputs receipt.session
                                                                     |> ok
                                                                     |> List.map _.id)
                                                                    receipt.entry
                                                                    "message remains pending"
                                                        })
                                                    (fun () ->
                                                        task {
                                                            stop.Cancel()
                                                            release.Set()

                                                            let! awaited7 =
                                                                Galatea.TestSupport.TestWait.ForSignal(
                                                                    finished.WaitHandle,
                                                                    TimeSpan.FromSeconds 3.
                                                                )

                                                            Expect.isTrue (awaited7) "source callback released"

                                                            try
                                                                return! running
                                                            with _ ->
                                                                return ()
                                                        }))

                                            Expect.equal turns 0 "late preparation cannot run a model"
                                            control store receipt.session "resume" SessionControl.Resume
                                            do! run store (settings adapter []) receipt.session

                                            return
                                                Expect.equal turns 1 "a fresh execution can resume the saved guidance"
                                        }
                                })

                    }
                testCaseTask "drain waits for source preparation when an adapter cancellation callback fails"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let active = admit store root "active" []
                                            let binding = (store.Session active.session |> ok |> Option.get).binding

                                            let preparing =
                                                store.AdmitMessage(
                                                    limits,
                                                    { requestId = "preparing"
                                                      selector = "preparing"
                                                      requestedWorkdir = None
                                                      binding = binding
                                                      content = body "Prepare another request." }
                                                )
                                                |> ok

                                            use modelEntered = new ManualResetEventSlim(false)
                                            use prefixEntered = new ManualResetEventSlim(false)
                                            use releasePrefix = new ManualResetEventSlim(false)
                                            use prefixFinished = new ManualResetEventSlim(false)
                                            use cancellationEntered = new ManualResetEventSlim(false)

                                            let pending =
                                                TaskCompletionSource<CallOutcome<TurnResponse>>(
                                                    TaskCreationOptions.RunContinuationsAsynchronously
                                                )

                                            let adapter =
                                                { imageDetailPolicy = ImageDetailPolicy.PerImage
                                                  turn =
                                                    fun _ _ cancellation ->
                                                        cancellation.Register(fun () ->
                                                            cancellationEntered.Set()
                                                            invalidOp "Controlled cancellation callback failure.")
                                                        |> ignore

                                                        modelEntered.Set()
                                                        pending.Task }

                                            let configuration =
                                                { settings adapter [] with
                                                    operationTimeout = TimeSpan.FromSeconds 30.
                                                    prefix =
                                                        fun session ->
                                                            if session.id = preparing.session then
                                                                prefixEntered.Set()

                                                                try
                                                                    releasePrefix.Wait()
                                                                finally
                                                                    prefixFinished.Set()

                                                            body "Prepared instructions." }

                                            let execution = Execution(store, configuration)

                                            let untilEntered session (entered: ManualResetEventSlim) =
                                                task {
                                                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                                                    while not entered.IsSet do
                                                        let! awaited30 = execution.Step(session, timeout.Token)
                                                        awaited30 |> ignore
                                                        do! Task.Delay(5, timeout.Token)

                                                    return ()
                                                }

                                            return!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            do! untilEntered active.session modelEntered

                                                            do! untilEntered preparing.session prefixEntered

                                                            let draining = execution.Drain()

                                                            let! awaited8 =
                                                                Galatea.TestSupport.TestWait.ForSignal(
                                                                    cancellationEntered.WaitHandle,
                                                                    TimeSpan.FromSeconds 2.
                                                                )

                                                            Expect.isTrue
                                                                (awaited8)
                                                                "Drain requests cancellation of active IO"

                                                            Expect.isFalse
                                                                draining.IsCompleted
                                                                "callback failure cannot bypass unfinished preparation"

                                                            releasePrefix.Set()
                                                            let mutable failure = ""

                                                            try
                                                                do! draining.WaitAsync(TimeSpan.FromSeconds 5.)

                                                            with error ->
                                                                failure <- error.ToString()

                                                            Expect.isTrue
                                                                prefixFinished.IsSet
                                                                "the source callback exits before Drain returns"

                                                            return
                                                                Expect.stringContains
                                                                    failure
                                                                    "Controlled cancellation callback failure."
                                                                    "Drain preserves the cancellation error after waiting for all work"
                                                        })
                                                    (fun () ->
                                                        task {
                                                            releasePrefix.Set()

                                                            pending.TrySetResult(CallOutcome.Returned(response []))
                                                            |> ignore

                                                            try
                                                                return! execution.Drain()
                                                            with _ ->
                                                                return ()
                                                        }))
                                        }
                                })

                    }
                testCaseTask "drain retries a rolled back completion without repeating provider IO"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" [ "record" ]

                                            let changeTrigger sql =
                                                store.Transact(fun transaction ->
                                                    use command = transaction.connection.CreateCommand()
                                                    command.Transaction <- transaction.transaction
                                                    command.CommandText <- sql
                                                    command.ExecuteNonQuery() |> ignore)
                                                |> ok

                                            changeTrigger
                                                "CREATE TEMP TRIGGER refuse_completion BEFORE UPDATE OF completed ON observations WHEN NEW.completed = 1 BEGIN SELECT RAISE(ABORT, 'injected completion failure'); END;"

                                            let mutable providerCalls = 0

                                            let adapter =
                                                model (fun _ ->
                                                    Interlocked.Increment(&providerCalls) |> ignore
                                                    response [ native "record" ])

                                            let record =
                                                tool "record" (fun _ _ _ -> Task.FromResult(CallOutcome.Returned None))

                                            let execution = Execution(store, settings adapter [ record ])
                                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                                            return!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            let mutable failure = None

                                                            while failure.IsNone do
                                                                try
                                                                    let! awaited36 =
                                                                        execution.Step(receipt.session, timeout.Token)

                                                                    awaited36 |> ignore
                                                                with error ->
                                                                    failure <- Some(error.ToString())

                                                                if failure.IsNone then
                                                                    do! Task.Delay(5, timeout.Token)

                                                            Expect.stringContains
                                                                failure.Value
                                                                "injected completion failure"
                                                                "the coordinator reports the failed completion transaction"

                                                            let original =
                                                                store.Observations() |> ok |> List.exactlyOne

                                                            Expect.isNone
                                                                original.completedAt
                                                                "the failed completion rolls back"

                                                            Expect.equal
                                                                (store.CallState original.id |> ok)
                                                                CallState.Running
                                                                "the durable claim is retained"

                                                            Expect.isTrue
                                                                execution.HasPendingWork
                                                                "an uncommitted result still needs coordination"

                                                            Expect.equal
                                                                (store.Calls() |> ok |> List.length)
                                                                1
                                                                "rollback admits no result actions"

                                                            Expect.throws
                                                                (fun () -> execution.Recover())
                                                                "startup recovery cannot overwrite a result still owned by the coordinator"

                                                            Expect.equal
                                                                (store.Observations() |> ok |> List.exactlyOne)
                                                                original
                                                                "rejected recovery leaves the pending CallObservation unchanged"

                                                            changeTrigger "DROP TRIGGER refuse_completion;"

                                                            Expect.isNone
                                                                (store.Observations() |> ok |> List.exactlyOne)
                                                                    .completedAt
                                                                "restoring persistence does not commit the retained result without a coordinator"

                                                            do! execution.Drain()
                                                            do! execution.Drain()

                                                            let completed =
                                                                store.Observations() |> ok |> List.exactlyOne

                                                            Expect.equal
                                                                completed.id
                                                                original.id
                                                                "Drain commits the original CallObservation"

                                                            Expect.isSome
                                                                completed.completedAt
                                                                "Drain retries the retained completion result"

                                                            Expect.equal
                                                                (Volatile.Read(&providerCalls))
                                                                1
                                                                "retrying persistence never repeats provider IO"

                                                            let children =
                                                                store.Calls()
                                                                |> ok
                                                                |> List.filter (fun (call, _) ->
                                                                    call.parent = Some original.id)

                                                            return
                                                                Expect.equal
                                                                    children.Length
                                                                    1
                                                                    "the returned tool Call is admitted exactly once"
                                                        })
                                                    (fun () ->
                                                        task {
                                                            changeTrigger "DROP TRIGGER IF EXISTS refuse_completion;"
                                                            return! execution.Drain()
                                                        }))
                                        }
                                })

                    }
                testCaseTask "large tool results use references through the loop even when retention fails"
                <| fun () ->
                    task {
                        for name in [ "large"; "check" ] do
                            for unavailable in [ false; true ] do
                                do!
                                    temporary (fun root store ->
                                        task {
                                            return!
                                                task {
                                                    let receipt = admit store root "first" [ name ]

                                                    if unavailable then
                                                        File.WriteAllText(
                                                            Path.Combine(root, "content"),
                                                            "cannot create directory"
                                                        )

                                                    let returned = String.replicate 40000 "x"
                                                    let mutable executed = 0
                                                    let mutable turns = 0
                                                    let references = ResizeArray<ExactContentRef>()

                                                    let adapter =
                                                        model (fun request ->
                                                            turns <- turns + 1

                                                            for item in request.conversation do
                                                                match item with
                                                                | TranscriptItem.ToolResult(_, value)
                                                                | TranscriptItem.Input(InputSource.Call _, value) ->
                                                                    AgentContent.references value
                                                                    |> List.iter references.Add

                                                                    Expect.isLessThan
                                                                        (int64 (Content.preview value).Length)
                                                                        16384L
                                                                        "bounded model result"
                                                                | _ -> ()

                                                            response (if turns = 1 then [ native name ] else []))

                                                    let action =
                                                        tool name (fun _ _ _ ->
                                                            executed <- executed + 1

                                                            Task.FromResult(CallOutcome.Returned(Some(body returned))))

                                                    do! run store (settings adapter [ action ]) receipt.session


                                                    Expect.equal
                                                        executed
                                                        1
                                                        "retention failure never repeats the action"

                                                    Expect.isNonEmpty
                                                        references
                                                        "the model actually receives a reference"

                                                    let reference = references[0]

                                                    Expect.equal
                                                        (ExactContentRef.byteLength reference)
                                                        (int64 returned.Length)
                                                        "exact size"

                                                    Expect.equal
                                                        (ExactContentRef.digest reference)
                                                        (ContentDigest.compute (Utf8.encode returned))
                                                        "exact identity"

                                                    if unavailable then
                                                        Expect.isError
                                                            (store.ReadContent(reference, 0L, 40000, 65536))
                                                            "unavailable is explicit"
                                                    else
                                                        Expect.equal
                                                            (store.ReadContent(reference, 0L, 40000, 65536)
                                                             |> ok
                                                             |> Utf8.decode)
                                                            returned
                                                            "readable bytes"

                                                    let observation =
                                                        store.Observations()
                                                        |> ok
                                                        |> List.find (fun observation ->
                                                            match observation.outcome with
                                                            | Some(CallOutcome.Returned(InvocationOutput.Tool(Some value))) ->
                                                                not (AgentContent.references value).IsEmpty
                                                            | _ -> false)

                                                    return
                                                        Expect.isSome
                                                            observation.outcome
                                                            "returned outcome committed with reference"
                                                }
                                        })

                    }

                testCaseTask "a binding change during composition is applied before the next dispatch"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []
                                            let dispatched = ResizeArray<string>()

                                            let adapter =
                                                model (fun request ->
                                                    dispatched.Add request.binding.model
                                                    response [])

                                            let mutable changed = false

                                            let prefix (_: Session) =
                                                if not changed then
                                                    changed <- true

                                                    control
                                                        store
                                                        receipt.session
                                                        "bind"
                                                        (SessionControl.Bind
                                                            { BindingChange.empty with
                                                                model = Some "new-model" })

                                                body "Stable instruction."

                                            do!
                                                run
                                                    store
                                                    { settings adapter [] with
                                                        prefix = prefix }
                                                    receipt.session


                                            Expect.equal
                                                (List.ofSeq dispatched)
                                                [ "new-model" ]
                                                "stale request never reaches an adapter"

                                            return
                                                Expect.equal
                                                    (store.Calls()
                                                     |> ok
                                                     |> List.filter (fun (call, _) -> call.target = CallTarget.Model)
                                                     |> List.length)
                                                    1
                                                    "stale claim rolls back"
                                        }
                                })

                    }
                testCaseTask "state prepared from an old binding cannot claim the current presentation epoch"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []

                                            let oldBinding =
                                                (store.Session receipt.session |> ok |> Option.get).binding

                                            control
                                                store
                                                receipt.session
                                                "switch"
                                                (SessionControl.Bind
                                                    { BindingChange.empty with
                                                        model = Some "model-b" })

                                            let epoch = store.PresentationEpoch receipt.session |> ok |> Option.get

                                            Expect.isError
                                                (store.RecordPresentation(
                                                    limits,
                                                    receipt.session,
                                                    epoch,
                                                    expectedBinding = oldBinding
                                                ))
                                                "a new epoch cannot stamp content prepared under an old scope"

                                            let mutable received = ""

                                            let configuration =
                                                { settings
                                                      (model (fun request ->
                                                          received <- Content.preview request.prefix
                                                          response []))
                                                      [] with
                                                    prefix =
                                                        fun session ->
                                                            body ("Instructions for " + session.binding.model) }

                                            do! run store configuration receipt.session

                                            Expect.stringContains
                                                received
                                                "Instructions for model-b"
                                                "current instructions are rebuilt"

                                            return
                                                Expect.isFalse
                                                    (received.Contains "model-a")
                                                    "stale instructions never enter the request"
                                        }
                                })

                    }
                testCaseTask "returning to a prior binding prepares current instructions"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []
                                            let requests = ResizeArray<TurnRequest>()

                                            let configuration =
                                                { settings
                                                      (model (fun request ->
                                                          requests.Add request
                                                          response []))
                                                      [] with
                                                    prefix =
                                                        fun session ->
                                                            body ("Instructions for " + session.binding.model) }

                                            do! run store configuration receipt.session

                                            for id, selected in [ "to-b", "model-b"; "to-a", "fixture" ] do
                                                control
                                                    store
                                                    receipt.session
                                                    id
                                                    (SessionControl.Bind
                                                        { BindingChange.empty with
                                                            model = Some selected })

                                                admit store root ("message-" + id) [] |> ignore
                                                do! run store configuration receipt.session

                                            Expect.equal
                                                (requests |> Seq.map _.binding.model |> Seq.toList)
                                                [ "fixture"; "model-b"; "fixture" ]
                                                "each selected binding dispatches"

                                            Expect.isFalse
                                                (store.Controls receipt.session |> ok).paused
                                                "no identity collision"

                                            Expect.equal
                                                (requests
                                                 |> Seq.map (fun request -> Content.preview request.prefix)
                                                 |> Seq.toList)
                                                [ "Instructions for fixture"
                                                  "Instructions for model-b"
                                                  "Instructions for fixture" ]
                                                "each binding has freshly prepared instructions"

                                            let consumed = requests |> Seq.collect _.inputs |> Seq.toList

                                            Expect.equal
                                                (List.distinct consumed |> List.length)
                                                consumed.Length
                                                "distinct occurrences"

                                            (store :> IDisposable).Dispose()
                                            use reopened = Store.openDirectory root |> ok
                                            admit reopened root "after-restart" [] |> ignore
                                            do! run reopened configuration receipt.session

                                            return
                                                Expect.equal
                                                    requests.Count
                                                    4
                                                    "current instructions survive reopening without collision"
                                        }
                                })

                    }
                testCaseTask "explicit resume after restart uses the current model and a fresh request"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []
                                            let dispatched = ResizeArray<string>()

                                            let family (binding: SessionBinding) =
                                                { imageDetailPolicy = ImageDetailPolicy.PerImage
                                                  turn =
                                                    fun context request _ ->
                                                        Expect.equal
                                                            request.binding
                                                            binding
                                                            "selected provider uses the requested settings"

                                                        Expect.equal
                                                            context.binding
                                                            request.binding
                                                            "execution context uses current settings"

                                                        dispatched.Add request.binding.model

                                                        if dispatched.Count = 1 then
                                                            Task.FromResult(
                                                                CallOutcome.Refused(
                                                                    Problem.create (body "Provider unavailable.")
                                                                )
                                                            )
                                                        else
                                                            Task.FromResult(CallOutcome.Returned(response [])) }

                                            let configuration =
                                                { settings (model (fun _ -> response [])) [] with
                                                    model = family }

                                            do! run store configuration receipt.session

                                            Expect.equal
                                                dispatched.Count
                                                1
                                                "provider retry suggestion pauses after one request"

                                            control
                                                store
                                                receipt.session
                                                "switch"
                                                (SessionControl.Bind
                                                    { BindingChange.empty with
                                                        model = Some "model-b" })

                                            (store :> IDisposable).Dispose()
                                            use reopened = Store.openDirectory root |> ok
                                            let execution = Execution(reopened, configuration)
                                            execution.Recover()

                                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)


                                            Expect.equal
                                                dispatched.Count
                                                1
                                                "restart does not replay the old model request"

                                            control reopened receipt.session "resume" SessionControl.Resume

                                            do! execution.RunUntilIdle(receipt.session, CancellationToken.None)


                                            Expect.equal
                                                (Seq.toList dispatched)
                                                [ "fixture"; "model-b" ]
                                                "new request uses the current model"

                                            let observations = reopened.Observations() |> ok

                                            Expect.equal
                                                (observations |> List.map _.id |> Set.ofList |> Set.count)
                                                2
                                                "requests have distinct identities"

                                            return
                                                Expect.isTrue
                                                    (observations
                                                     |> List.groupBy _.id
                                                     |> List.forall (fun (_, records) -> records.Length = 1))
                                                    "no repeated operation"
                                        }
                                })

                    }
                testCaseTask "large catalogs remain directly callable and goal decisions follow goal state"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let invoked = ResizeArray<string>()

                                            let actions =
                                                [ 1..40 ]
                                                |> List.map (fun index ->
                                                    let name = "tool_" + string index

                                                    tool name (fun _ _ _ ->
                                                        invoked.Add name
                                                        Task.FromResult(CallOutcome.Returned(Some(body "done")))))

                                            let names = actions |> List.map _.declaration.name
                                            let receipt = admit store root "first" names

                                            control
                                                store
                                                receipt.session
                                                "goal"
                                                (SessionControl.Goal(0L, Some(exact "Wait for user input")))

                                            let mutable turns = 0

                                            let adapter =
                                                model (fun request ->
                                                    turns <- turns + 1
                                                    let openGoal = turns < 3

                                                    Expect.equal
                                                        (request.tools |> List.map _.name |> Set.ofList)
                                                        (set (names @ (if openGoal then [ "goal_decide" ] else [])))
                                                        "all authorized tools are published without discovery"

                                                    Expect.isFalse
                                                        (Set.contains "goal_decide" request.binding.tools)
                                                        "goal publication does not require a configured tool grant"

                                                    match turns with
                                                    | 1 -> response [ native "tool_40" ]
                                                    | 2 ->
                                                        response
                                                            [ ModelItem.ToolCall
                                                                  { name = "goal_decide"
                                                                    providerCallId = "wait"
                                                                    arguments =
                                                                      exact
                                                                          """{"action":"wait","reason":"Need input","observations":[]}""" } ]
                                                    | 3 -> response []
                                                    | _ -> failtest "Tool publication caused an extra model request")

                                            let configuration = settings adapter actions
                                            do! run store configuration receipt.session

                                            Expect.equal
                                                (Seq.toList invoked)
                                                [ "tool_40" ]
                                                "large catalogs allow direct execution"

                                            Expect.equal
                                                (store.Goal receipt.session |> ok |> Option.get).state
                                                GoalState.Waiting
                                                "the goal decision remains executable"

                                            control store receipt.session "clear" (SessionControl.Goal(1L, None))
                                            admit store root "after-clear" names |> ignore
                                            do! run store configuration receipt.session

                                            return
                                                Expect.equal
                                                    turns
                                                    3
                                                    "cleared goals no longer publish the decision tool"
                                        }
                                })

                    }
                testCaseTask "explicitly resumed goal requests use the current model and retain inputs"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []

                                            control
                                                store
                                                receipt.session
                                                "goal"
                                                (SessionControl.Goal(0L, Some(exact "Need user guidance")))

                                            let requests = ResizeArray<TurnRequest>()
                                            let mutable usefulInputs = Set.empty

                                            let family (binding: SessionBinding) =
                                                { imageDetailPolicy = ImageDetailPolicy.PerImage
                                                  turn =
                                                    fun context request _ ->
                                                        Expect.equal
                                                            request.binding
                                                            binding
                                                            "selected provider uses the requested settings"

                                                        Expect.equal
                                                            context.binding
                                                            request.binding
                                                            "context uses this observation binding"

                                                        Expect.equal
                                                            request.purpose
                                                            ModelPurpose.Respond
                                                            "retry remains an ordinary response"

                                                        Expect.contains
                                                            (request.tools |> List.map _.name)
                                                            "goal_decide"
                                                            "decision tool remains published"

                                                        if requests.Count = 0 then
                                                            usefulInputs <-
                                                                store.Transact(fun transaction ->
                                                                    StoreRecords.query
                                                                        transaction
                                                                        "SELECT id FROM entries WHERE session_id = @session AND consumed_by IS NULL AND retired = 0 AND useful = 1;"
                                                                        [ "@session",
                                                                          box (SessionId.toText receipt.session) ]
                                                                        (fun reader ->
                                                                            EntryId.tryParse (reader.GetString 0)
                                                                            |> ok)
                                                                    |> Set.ofList)
                                                                |> ok

                                                        requests.Add request

                                                        if requests.Count < 3 then
                                                            Task.FromResult(
                                                                CallOutcome.Refused(
                                                                    Problem.create (body "Retry later.")
                                                                )
                                                            )
                                                        else
                                                            Task.FromResult(
                                                                CallOutcome.Returned(
                                                                    response
                                                                        [ ModelItem.ToolCall
                                                                              { name = "goal_decide"
                                                                                providerCallId = "wait"
                                                                                arguments =
                                                                                  exact
                                                                                      """{"action":"wait","reason":"Need input","observations":[]}""" } ]
                                                                )
                                                            ) }

                                            let configuration =
                                                { settings (model (fun _ -> response [])) [] with
                                                    model = family }

                                            do! run store configuration receipt.session
                                            Expect.equal requests.Count 1 "first failure pauses the Session"

                                            control
                                                store
                                                receipt.session
                                                "switch"
                                                (SessionControl.Bind
                                                    { BindingChange.empty with
                                                        model = Some "model-b" })

                                            for index in 1..2 do
                                                control
                                                    store
                                                    receipt.session
                                                    ("resume-" + string index)
                                                    SessionControl.Resume

                                                do! run store configuration receipt.session

                                            Expect.equal
                                                (requests |> Seq.map _.binding.model |> Seq.toList)
                                                [ "fixture"; "model-b"; "model-b" ]
                                                "current model"

                                            Expect.isNonEmpty
                                                usefulInputs
                                                "the first request contains authorized useful work"

                                            Expect.isTrue
                                                (requests
                                                 |> Seq.forall (fun request ->
                                                     Set.isSubset usefulInputs (Set.ofList request.inputs)))
                                                "retry retains unconsumed inputs while refreshing presentation for the new binding"

                                            let observations =
                                                store.Observations()
                                                |> ok
                                                |> List.filter (fun observation -> observation.request.IsSome)

                                            Expect.equal
                                                (observations |> List.map _.id |> List.distinct |> List.length)
                                                3
                                                "each explicit resume composes a fresh model request"

                                            Expect.equal
                                                observations.Length
                                                3
                                                "two failed requests and one committed response"

                                            return
                                                Expect.equal
                                                    (store.Goal receipt.session |> ok |> Option.get).state
                                                    GoalState.Waiting
                                                    "decision commits"
                                        }
                                })

                    }
                testCaseTask "new guidance wakes a waiting goal and natural stops share the continuation limit"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []

                                            control
                                                store
                                                receipt.session
                                                "goal"
                                                (SessionControl.Goal(
                                                    0L,
                                                    Some(exact "Finish after the user supplies guidance")
                                                ))

                                            let mutable turns = 0

                                            let adapter =
                                                model (fun _ ->
                                                    turns <- turns + 1

                                                    if turns = 1 then
                                                        response
                                                            [ ModelItem.ToolCall
                                                                  { name = "goal_decide"
                                                                    providerCallId = "wait"
                                                                    arguments =
                                                                      exact
                                                                          """{"action":"wait","reason":"Need guidance","observations":[]}""" } ]
                                                    else
                                                        response
                                                            [ ModelItem.Text(
                                                                  body
                                                                      "I read the new guidance but omitted the decision."
                                                              ) ])

                                            let configuration =
                                                { settings adapter [] with
                                                    limits =
                                                        { ExecutionLimits.defaults with
                                                            maxGoalContinuations = 2 } }

                                            do! run store configuration receipt.session

                                            Expect.equal
                                                turns
                                                1
                                                "the successful wait receipt does not wake another turn"

                                            Expect.equal
                                                (store.Goal receipt.session |> ok |> Option.get).state
                                                GoalState.Waiting
                                                "the goal waits for guidance"

                                            admit store root "guidance" [] |> ignore
                                            do! run store configuration receipt.session
                                            let goal = store.Goal receipt.session |> ok |> Option.get

                                            Expect.equal
                                                goal.state
                                                GoalState.Active
                                                "consuming guidance leaves the old wait"

                                            Expect.equal
                                                turns
                                                3
                                                "guidance and one continuation each receive an ordinary response"

                                            Expect.equal
                                                goal.continuations
                                                2
                                                "natural stops consume the continuation allowance"

                                            Expect.equal
                                                (store.SessionState receipt.session |> ok)
                                                SessionState.Paused
                                                "the second natural stop pauses pursuit"

                                            let continuations =
                                                store.PendingInputs receipt.session
                                                |> ok
                                                |> List.filter (fun input -> input.kind = InputKind.Continuation)

                                            Expect.equal
                                                continuations.Length
                                                1
                                                "one ready continuation remains for resume"

                                            do! run store configuration receipt.session

                                            return
                                                Expect.equal
                                                    turns
                                                    3
                                                    "another scheduler instance does not bypass the pause or duplicate work"
                                        }
                                })

                    }
                testCaseTask "goal revision refreshes its presentation and compaction rebuilds exact goal inputs"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root store ->
                                task {
                                    return!
                                        task {
                                            let receipt = admit store root "first" []
                                            let requests = ResizeArray<TurnRequest>()

                                            let adapter =
                                                model (fun request ->
                                                    match request.purpose with
                                                    | ModelPurpose.Respond ->
                                                        requests.Add request

                                                        response
                                                            [ ModelItem.Text(body (String.replicate 2000 "wait "))
                                                              ModelItem.ToolCall
                                                                  { name = "goal_decide"
                                                                    providerCallId = "wait"
                                                                    arguments =
                                                                      exact
                                                                          """{"action":"wait","reason":"Need input","observations":[]}""" } ]
                                                    | ModelPurpose.Compact _ ->
                                                        response [ ModelItem.Text(body "Earlier discussion.") ])

                                            let set id objective =
                                                control
                                                    store
                                                    receipt.session
                                                    id
                                                    (SessionControl.Goal(
                                                        (store.Goal receipt.session
                                                         |> ok
                                                         |> Option.map _.revision
                                                         |> Option.defaultValue 0L),
                                                        Some(exact objective)
                                                    ))

                                            let mutable admitted = false

                                            let prefix (_: Session) =
                                                if not admitted then
                                                    admitted <- true
                                                    set "goal-a" "Objective A"

                                                body "Stable instruction."

                                            let configuration =
                                                { settings adapter [] with
                                                    prefix = prefix }

                                            do! run store configuration receipt.session

                                            Expect.stringContains
                                                (text requests[0])
                                                "Objective A"
                                                "goal admitted during composition is presented before dispatch"

                                            set "goal-b" "Objective B"
                                            do! run store configuration receipt.session
                                            let goal = store.Goal receipt.session |> ok |> Option.get
                                            control store receipt.session "compact" SessionControl.Compact
                                            admit store root "after" [] |> ignore
                                            do! run store configuration receipt.session

                                            Expect.isGreaterThanOrEqual
                                                requests.Count
                                                3
                                                "requests before and after revision and compaction"

                                            Expect.equal
                                                (Content.preview requests[0].prefix)
                                                "Stable instruction."
                                                "the goal uses its sourced presentation"

                                            Expect.equal
                                                requests[0].prefixDigest
                                                requests[1].prefixDigest
                                                "goal revisions preserve the unchanged instruction and tool prefix"

                                            Expect.equal
                                                requests[1].prefixDigest
                                                requests[requests.Count - 1].prefixDigest
                                                "compaction preserves the instruction and tool prefix"

                                            let last = requests[requests.Count - 1]
                                            Expect.stringContains (text last) "Objective B" "current objective rebuilt"

                                            Expect.stringContains
                                                (text last)
                                                (EntryId.toText goal.source)
                                                "authorization source rebuilt"

                                            return
                                                Expect.equal
                                                    (Content.preview last.prefix)
                                                    "Stable instruction."
                                                    "exact goal details stay in the rebuilt presentation"
                                        }
                                })

                    } ] ]
