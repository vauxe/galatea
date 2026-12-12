module Galatea.App.AgentBackendTests

open Galatea.Core
open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Protocol
open Galatea.App.Common
open Galatea.Tui
open Galatea.Agent
open Galatea.TestSupport
open Galatea.App.Backend
open Galatea.App.Tools
open Galatea.App.Transport

let private cursorTag = BackendProjection.historyCursorTag ()

let private within = TimeSpan.FromSeconds 10.

let private tcs<'T> () =
    TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)

let private call id name arguments : ToolCall =
    {
        id = id
        name = name
        arguments = arguments
    }

let private toolText text = Outcome.Returned [ Part.Text text ]

let private withStore name body =
    Fixtures.withDirectory name (fun directory ->
        task {
            use store = Store.Open directory
            return! body directory store
        })

let private properties =
    Config.QuickThrowOnFailure.WithMaxTest(200).WithEndSize(40).WithQuietOnSuccess(true)

// Pure projection fixtures.

let private at = DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero)

let private settings =
    ModelFixture.settings "fake" [ "probe"; "run" ] PermissionMode.Default

let private instructionsFor data work tools raw instructions =
    { settings with
        workspace = Workspace.Dir(work, WorkspaceAccess.ReadWrite)
        rawPrompt = raw
        instructions = instructions
    }
    |> fun settings -> InstructionKey.create settings tools
    |> AgentInstructions.buildKey data

let private session =
    {
        id = SessionId "s1"
        lineage = SessionLineage.Root None
        title = None
        head = None
        settings = settings
        spent = Usage.zero
        budget = None
        closed = false
        activatedTools = Set.empty
        autoClose = false
        createdAt = at
    }

let private taskRec id turn (call: ToolCall) state output startedAt finishedAt : TaskRecord<_> =
    {
        id = TaskId id
        session = session.id
        turn = MessageId turn
        callId = call.id
        name = call.name
        arguments = call.arguments
        state = state
        output = FileRef output
        facts = None
        startedAt = startedAt
        finishedAt = finishedAt
    }

let private context: ProjectionContext =
    {
        group = None
        instance = "instance"
        inlineToolFacts = fun _ _ -> None
        isExternal = fun _ -> false
        suggest = fun _ _ _ -> None
        providerName = fun _ -> None
        contextWindow = fun _ -> 1000L
        worktree = None
    }

let private turn text calls =
    MessageBody.Assistant
        { ModelFixture.turn "fake" text calls Usage.zero with
            stop = StopReason.Natural
        }

type private SessionView =
    {
        session: Session
        chain: StoredMessage list
        tasks: TaskRecord list
    }

/// A linear log of bodies with sequences 1..n, its head at the last message.
let private linear (bodies: MessageBody list) =
    let log =
        bodies
        |> List.mapi (fun index body ->
            {
                sequence = int64 (index + 1)
                nonInteractive = false
                queued = false
                message =
                    {
                        id = MessageId("m" + string<int> index)
                        session = session.id
                        parent =
                            if index = 0 then
                                None
                            else
                                Some(MessageId("m" + string<int>(index - 1)))
                        at = at
                        body = body
                    }
            })

    let head = log |> List.tryLast |> Option.map _.message.id

    {
        session = { session with head = head }
        chain = log
        tasks = []
    }

let private activePath (session: Session) (log: StoredMessage list) =
    let queued, attached = List.partition _.queued log

    let messages =
        attached
        |> List.map (fun stored -> stored.message.id, stored.message)
        |> Map.ofList

    // From the head back to the latest Summary, oldest first.
    let rec walk current acc =
        match current |> Option.bind (fun id -> Map.tryFind id messages) with
        | None -> acc
        | Some message ->
            match message.body with
            | MessageBody.Summary _ -> message :: acc
            | _ -> walk message.parent (message :: acc)

    walk session.head [] @ List.map _.message queued

let private observe stepping (view: SessionView) =
    {
        summary =
            {
                session = view.session
                firstUserParts =
                    view.chain
                    |> List.tryPick (fun stored ->
                        match stored.message.body with
                        | MessageBody.Input(Source.User, parts) -> Some parts
                        | _ -> None)
                lastActivityAt = view.session.createdAt
                unfinishedTasks = List.choose TaskRecord.tryActive view.tasks
                todos = None
            }
        estimatedTokens =
            Context.estimate None (Context.build view.session.settings "" [] (activePath view.session view.chain))
        stepping = stepping
    }

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private conversation pageSize =
    { ConversationQuery.empty with
        pageSize = pageSize
    }

let private project context fileLength (view: SessionView) (query: ConversationQuery) =
    let position =
        query.cursor
        |> Option.map (
            BackendProjection.decodeCursor System.Security.Cryptography.SHA256.HashData
            >> Result.defaultWith (snd >> failtest)
            >> fst
            >> _.position
        )

    let watermark =
        position
        |> Option.map _.watermark
        |> Option.defaultWith (fun () -> view.chain |> List.fold (fun seq stored -> max seq stored.sequence) 0L)

    let newestFirst =
        view.chain
        |> List.filter (fun stored -> stored.sequence <= watermark && stored.sequence > defaultArg query.after 0L)
        |> List.rev
        |> fun messages ->
            match position with
            | None -> messages
            | Some cursor ->
                messages
                |> List.skipWhile (fun stored -> stored.message.id <> cursor.before.message)
                |> List.tail
        |> List.truncate (query.pageSize + 1)

    let tasks (messages: StoredMessage list) =
        view.tasks
        |> List.filter (fun task ->
            messages
            |> List.exists (fun stored ->
                match stored.message.body with
                | MessageBody.Assistant _ -> stored.message.id = task.turn
                | MessageBody.Result(_, TaskReply.Started(id, _)) -> task.id = id
                | _ -> false))

    BackendProjection.projectPage
        System.Security.Cryptography.SHA256.HashData
        context
        fileLength
        view.session.id
        query
        {
            tip = position |> Option.map _.tip |> Option.defaultValue view.session.head
            watermark = watermark
            afterOnTip = false
            continuation = None
            newestFirst = newestFirst |> List.map (fun message -> message, None)
        }
        tasks
    |> Result.mapError snd

/// Every page from the newest backwards, following cursors.
let private allPages (view: SessionView) (query: ConversationQuery) =
    let rec go cursor acc guard =
        match project context (fun _ -> None) view { query with cursor = cursor } with
        | Error reason -> failtest reason
        | Ok page ->
            let acc = page.messages :: acc

            match page.cursor with
            | Some next when guard > 0 -> go (Some next) acc (guard - 1)
            | Some _ -> failtest "paging did not end"
            | None -> List.concat acc

    go None [] 1000

let private bodyGen =
    Gen.oneof
        [
            Gen.elements [ "a"; "hello"; "ünïcode"; "" ] |> Gen.map user
            Gen.elements [ "answer"; "more" ] |> Gen.map (fun text -> turn text [])
            Gen.constant (MessageBody.Notice "Interrupted.")
        ]

/// The same Session as protocol records, for the client-side projection.
let private records (view: SessionView) =
    view.chain |> List.map (BackendProjection.messageRecord context (fun _ -> None)),
    view.tasks |> List.map BackendProjection.taskRecord

let private projectionTests =
    testList
        "agent backend projection/unit"
        [
            testCase "assistant body completeness is independent of reasoning and arguments"
            <| fun () ->
                let large = String.replicate 7_000 "界"

                let call = call "call" "shell" large

                let project body =
                    let view = linear [ body ]
                    BackendProjection.messageRecord context (fun _ -> None) (List.head view.chain)

                let make text =
                    match turn text [ call ] with
                    | MessageBody.Assistant assistant ->
                        project (
                            MessageBody.Assistant
                                { assistant with
                                    reasoning = Some large
                                }
                        )
                    | _ -> failwith "Expected assistant"

                match (make "short").body with
                | MessageContent.Assistant(content, Some reasoning, [ call ]) ->
                    Expect.isTrue content.complete "only the body determines its completeness"
                    Expect.isFalse call.arguments_complete "arguments remain bounded"
                    Expect.isLessThan reasoning.Length large.Length "reasoning remains bounded"
                | other -> failtestf "Unexpected projection %O" other

                match (make large).body with
                | MessageContent.Assistant(content, _, _) ->
                    Expect.isFalse content.complete "a capped body can be read in slices"
                    Expect.equal content.parts [ HistoryPart.Text(String.replicate 1_365 "界") ] "4 KiB UTF-8 preview"
                | other -> failtestf "Unexpected projection %O" other

            testCase "call subjects extract common targets in priority order"
            <| fun () ->
                for key in [ "query"; "skill"; "name"; "title"; "role"; "selector"; "session"; "group_id" ] do
                    let arguments = "{\"command\":\" \",\"path\":null,\"" + key + "\":\"target\"}"
                    Expect.equal (CallArguments.displaySubject arguments) (Some "target") key

                Expect.equal
                    (CallArguments.displaySubject """{"query":"lookup","path":"./file"}""")
                    (Some "./file")
                    "existing target priority is preserved"

            testCase "tool summaries keep successful output compact and preserve the first error line"
            <| fun () ->
                let call = call "call" "probe" "{}"

                let reason = "\r\n \t\r\nPermission check failed.\r\nExtra diagnostics."

                let cases =
                    [
                        toolText "Nothing changed.", "Nothing changed."
                        toolText "let a = 1\r\nlet b = 2\r\n", "2 lines"
                        toolText (String.replicate 100 "x"), "100 chars"
                        toolText """[{"file":"a.fs"},{"file":"b.fs"}]""", "2 items"
                        toolText """{"payload":{"secret":"value"},"status":"ready"}""", "ready"
                        toolText """{"content":"a","bytes":1}""", "2 fields"
                        toolText ("{\"payload\":\"" + String.replicate 9_000 "x" + "\"}"), "JSON object (partial)"
                        Outcome.Returned [ Part.Saved(FileRef "results/output", "first\nsecond") ], "2 lines (partial)"
                        Outcome.Failed reason, "Permission check failed."
                        Outcome.Denied reason, "Permission check failed."
                        Outcome.Unknown reason, "Permission check failed."
                        Outcome.Cancelled, "Cancelled before it started."
                        Outcome.Returned [ Part.TodoList [] ], "Cleared"
                    ]

                for outcome, expected in cases do
                    let view =
                        linear [ turn "" [ call ]; MessageBody.Result(call.id, TaskReply.Finished outcome) ]

                    let messages, tasks = records view

                    let item =
                        RecordProjection.items messages tasks
                        |> List.find (fun item -> item.kind = ItemKind.Tool)

                    Expect.equal (item.summary |> Option.bind _.outcome) (Some expected) expected

            testCaseTask "foreground and background shell summaries use the issuing task's exit and timeout facts"
            <| fun () ->
                withStore "shell-summary" (fun _ store ->
                    task {
                        let session =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let context =
                            { context with
                                inlineToolFacts = fun stored call -> store.InlineToolFacts(stored, call)
                            }

                        let call = call "call" "shell" """{"command":"check"}"""

                        let other =
                            { call with
                                id = "other"
                                name = "probe"
                            }

                        let outcome = toolText "first\nsecond"
                        let append body = store.Append(session.id, body, at)

                        let latest () =
                            BackendProjection.readPage
                                cursorTag
                                store
                                context
                                (fun _ -> None)
                                session.id
                                (conversation 1)
                            |> Result.defaultWith (snd >> failtest)

                        for code, timeout, expected in
                            [
                                Some 0, false, "exit 0"
                                Some 1, true, "exit 1 · timed out"
                                None, true, "timed out"
                            ] do
                            for foreground in [ true; false ] do
                                let issuing = append (turn "" [ other; call ])

                                let started =
                                    store.CreateTask(
                                        session.id,
                                        call,
                                        TaskState.Active ActiveTaskState.Running,
                                        turn = issuing.message.id
                                    )

                                store.SetTaskState(
                                    started.id,
                                    TaskState.Done outcome,
                                    at,
                                    facts = TaskFacts.Shell(code, timeout)
                                )
                                |> ignore

                                append (MessageBody.Result(other.id, TaskReply.Finished(Outcome.Returned [])))
                                |> ignore

                                let reply =
                                    if foreground then
                                        TaskReply.Finished outcome
                                    else
                                        TaskReply.Started(started.id, started.output)

                                let result = append (MessageBody.Result(call.id, reply))
                                let page = latest ()
                                let live = BackendProjection.messageRecord context (fun _ -> None) result

                                Expect.equal
                                    page.messages
                                    [ live ]
                                    "live and paged results agree across the batch boundary"

                                let assistant = BackendProjection.messageRecord context (fun _ -> None) issuing

                                let item =
                                    RecordProjection.items [ assistant; live ] page.tasks
                                    |> List.find (fun item -> item.kind = ItemKind.Tool && item.label = "shell")

                                Expect.equal (item.summary |> Option.bind _.outcome) (Some expected) expected

                        append (turn "" [ call ]) |> ignore
                        append (MessageBody.Result(call.id, TaskReply.Finished outcome)) |> ignore

                        match (latest ()).messages.Head.body with
                        | MessageContent.Result(_, ToolReply.Finished result) ->
                            Expect.equal
                                result.summary
                                (Some "2 lines")
                                "reused call IDs do not inherit earlier task facts"
                        | other -> failtestf "Expected an inline result, got %O" other

                        Expect.equal
                            (RecordProjection.factRows (TaskFactsSnapshot.Shell(Some 0, false)))
                            [ "exit_code", "0"; "timed_out", "false" ]
                            "inspectors retain separate structured facts"
                    })

            testCase "capability search matches every field before pagination and bounds UTF-8 descriptions"
            <| fun () ->
                let spec name description source =
                    name,
                    ({
                        name = name
                        description = description
                        schema = "{}"
                     },
                     source)

                let catalog =
                    [
                        spec "a-LOOK" "unrelated" "Galatea"
                        spec "b-description" ("Look " + String.replicate 600 "界") "MCP (files)"
                        spec "c-source" "unrelated" "MCP (look)"
                        spec "d-unrelated" "unrelated" "Galatea"
                        spec "e-exact" (String.replicate 1024 "x") "Galatea"
                    ]
                    |> Map.ofList

                let query =
                    {
                        session_id = None
                        profile = None
                        query = "lOoK"
                        cursor = None
                        page_size = 1
                    }

                let selected = Set.ofList [ "b-description"; "d-unrelated" ]

                let page query =
                    Capabilities.page catalog selected (CapabilityQuery.create query |> Result.defaultWith failtest)
                    |> Result.defaultWith failtest

                let first = page query

                Expect.sequenceEqual
                    (List.map (fun (entry: CapabilityEntry) -> entry.name) first.entries)
                    [ "a-LOOK" ]
                    "name match"

                Expect.isNone first.inherited_tools "filtered pages omit the full selection"
                let second = page { query with cursor = first.cursor }
                let tool = List.exactlyOne second.entries
                Expect.equal tool.name "b-description" "description match"
                Expect.isTrue tool.selected "selection belongs to the inherited set"
                Expect.equal tool.description_truncated (Some true) "the host marks truncation"
                Expect.equal (Galatea.App.Common.Utf8.encode tool.description).Length 1022 "complete CJK characters fit"
                let last = page { query with cursor = second.cursor }

                Expect.sequenceEqual
                    (List.map (fun (entry: CapabilityEntry) -> entry.name) last.entries)
                    [ "c-source" ]
                    "source match"

                Expect.isNone last.cursor "all filtered entries are accounted for"
                let unfiltered = page { query with query = ""; page_size = 5 }
                Expect.equal unfiltered.inherited_tools (Some(Set.toList selected)) "full baseline on the first page"
                Expect.isNone (List.last unfiltered.entries).description_truncated "exactly 1,024 bytes are complete"

            testCase "oversized inherited selections are omitted while the catalog remains available"
            <| fun () ->
                let spec =
                    {
                        name = "read"
                        description = ""
                        schema = "{}"
                    }

                let catalog = Map.ofList [ "read", (spec, "Galatea") ]

                let query =
                    {
                        session_id = None
                        profile = None
                        query = ""
                        cursor = None
                        page_size = 30
                    }

                let names count suffix =
                    [ for i in 1..count -> string<int> i + suffix ] |> Set.ofList

                let page tools =
                    Capabilities.page
                        catalog
                        (Set.add "read" tools)
                        (CapabilityQuery.create query |> Result.defaultWith failtest)
                    |> Result.defaultWith failtest

                Expect.equal (page (names 4095 "")).inherited_tools.Value.Length 4096 "the count boundary is inclusive"

                for selection in
                    [
                        names 4096 ""
                        names 4095 (String.replicate 250 "x")
                        Set.singleton (String.replicate 257 "x")
                    ] do
                    let result = page selection
                    Expect.isNone result.inherited_tools "oversized count, line, or identity omits the baseline"
                    Expect.equal (List.exactlyOne result.entries).name "read" "the page remains usable"

            testCase "inline tool diffs are capped at a UTF-8 boundary and remain pageable"
            <| fun () ->
                let patch = "+" + String.replicate 1_500 "😀"
                let outcome = Outcome.Returned [ Part.Diff(patch, None) ]

                let call = call "write" "write" "{}"

                let view =
                    linear [ turn "" [ call ]; MessageBody.Result(call.id, TaskReply.Finished outcome) ]

                let assistant, result =
                    match view.chain with
                    | [ assistant; result ] -> assistant, result
                    | _ -> failtest "expected a tool call and result"

                match (BackendProjection.messageRecord context (fun _ -> None) result).body with
                | MessageContent.Result(_, ToolReply.Finished { diff = Some preview }) ->
                    Expect.equal preview.text ("+" + String.replicate 1_023 "😀") "preserves complete UTF-8 characters"
                    Expect.isFalse preview.complete "more bytes can be read"
                | other -> failtestf "expected a tool diff preview, got %O" other

                Expect.equal
                    (BackendProjection.fieldText (Some(assistant, Some outcome)) (Some call.id) RecordField.Diff)
                    (Ok(FieldText.Inline patch))
                    "the diff field still resolves to the full patch"

            testCase "saved tool outcome previews are incomplete for paired and background results"
            <| fun () ->
                let outcome =
                    Outcome.Returned [ Part.Text "prefix"; Part.Saved(FileRef "results/output.txt", "preview") ]

                let call = call "saved" "probe" "{}"

                let view =
                    linear [ turn "" [ call ]; MessageBody.Result("saved", TaskReply.Finished outcome) ]

                match (BackendProjection.messageRecord context (fun _ -> None) (List.last view.chain)).body with
                | MessageContent.Result(_, ToolReply.Finished result) ->
                    Expect.isFalse result.complete "saved preview is not full text"
                | other -> failtestf "Expected result: %O" other

                let task =
                    taskRec "background" "m0" call (TaskState.Done outcome) "tasks/output" (Some at) (Some at)

                match (BackendProjection.taskRecord task).state with
                | TaskRunState.Done result ->
                    Expect.isFalse result.complete "background saved preview is also incomplete"
                | other -> failtestf "Expected done task: %O" other

            testCase "conversation pages associate repeated call IDs with their issuing assistant turn"
            <| fun () ->
                let call = call "reused" "probe" "{}"

                let task id turn =
                    taskRec id turn call (TaskState.Active ActiveTaskState.Running) "tasks/output" (Some at) None

                let first = task "first" "m0"
                let second = task "second" "m2"

                let view =
                    { linear
                          [
                              turn "" [ call ]
                              MessageBody.Result(call.id, TaskReply.Started(first.id, first.output))
                              turn "" [ call ]
                          ] with
                        tasks = [ first; second ]
                    }

                let page =
                    project context (fun _ -> None) view (conversation 1)
                    |> Result.defaultWith failtest

                Expect.equal
                    (page.tasks |> List.map _.id)
                    [ "second" ]
                    "latest assistant cannot pull tasks from the earlier turn"

                let page =
                    project
                        context
                        (fun _ -> None)
                        { view with
                            chain = view.chain |> List.take 2
                        }
                        (conversation 1)
                    |> Result.defaultWith failtest

                Expect.equal
                    (page.tasks |> List.map _.id)
                    [ "first" ]
                    "a background result still resolves its explicit task ID"

            testCase "background tool completion projects the saved patch reference and size"
            <| fun () ->
                let reference = FileRef "files/diff.patch"
                let preview = "+preview\n"

                let view =
                    linear
                        [
                            MessageBody.Input(Source.Task(TaskId "task"), [ Part.Diff(preview, Some reference) ])
                        ]

                let stored = List.exactlyOne view.chain

                let record =
                    BackendProjection.messageRecord
                        context
                        (fun file -> if file = reference then Some 123L else None)
                        stored

                match record.body with
                | MessageContent.Input(InputSource.Task "task", parts, _) ->
                    Expect.equal
                        parts.parts
                        [ HistoryPart.Saved("files/diff.patch", preview, Some 123L) ]
                        "retains patch reference"
                | other -> failtestf "expected a background task input, got %O" other

                Expect.equal
                    (BackendProjection.fieldText (Some(stored, None)) None (RecordField.part 0))
                    (Ok(FieldText.Stored reference))
                    "paging reads the same stored file"

            testCase "the client derives items and Calls from the host's records of storage"
            <| fun () ->
                let commandCall id name =
                    call id name ("{\"command\":\"" + id + "\"}")

                let assistant =
                    MessageBody.Assistant
                        {
                            model = "fake"
                            parts = [ Part.Text "working" ]
                            calls = [ commandCall "c1" "run"; commandCall "c2" "probe"; commandCall "c3" "run" ]
                            reasoning = Some "thinking"
                            native = None
                            usage = Usage.zero
                            stop = StopReason.ToolUse
                        }

                let view =
                    linear
                        [
                            user "start"
                            MessageBody.Input(Source.System "user-shell", [ Part.Text "$ ls" ])
                            MessageBody.Input(
                                Source.Peer(PeerOrigin.Session(SessionId "child")),
                                [ Part.Text "from child" ]
                            )
                            assistant
                            MessageBody.Result("c1", TaskReply.Finished(toolText "ok"))
                            MessageBody.Result("c2", TaskReply.Started(TaskId "t2", FileRef "tasks/t2.out"))
                            MessageBody.Result("c3", TaskReply.Finished(Outcome.Denied "no"))
                            MessageBody.Input(Source.Task(TaskId "t2"), [ Part.Text "t2 finished" ])
                            MessageBody.Summary "earlier work"
                            MessageBody.Notice "Stopped."
                            turn "done" []
                        ]

                let task =
                    taskRec
                        "t2"
                        "m3"
                        (call "c2" "probe" "{}")
                        (TaskState.Done(Outcome.Failed "broke"))
                        "tasks/t2.out"
                        (Some at)
                        None

                let view = { view with tasks = [ task ] }

                let messages, tasks = records view
                let items = Galatea.Tui.RecordProjection.items messages tasks

                Expect.equal
                    (items |> List.map (fun item -> item.kind, item.id))
                    [
                        ItemKind.User, "input:m0"
                        ItemKind.Context, "input:m1"
                        ItemKind.Message, "input:m2"
                        ItemKind.Reasoning, "stream:m2:reasoning"
                        ItemKind.Assistant, "stream:m2"
                        ItemKind.Tool, "call:m3/c1"
                        ItemKind.Tool, "call:m3/c2"
                        ItemKind.Tool, "call:m3/c3"
                        ItemKind.Summary, "stream:m7"
                        ItemKind.Notice, "input:m9"
                        ItemKind.Assistant, "stream:m9"
                    ]
                    "one item per visible fact; results and task notifications fold into their call"

                let state id =
                    items |> List.find (fun item -> item.id = id) |> _.state

                Expect.equal (state "call:m3/c1") ItemState.Returned "a finished result"
                Expect.equal (state "call:m3/c2") ItemState.Failed "a started task's outcome"
                Expect.equal (state "call:m3/c3") ItemState.Refused "a denied call"

                let call =
                    let records = SessionRecords.addMessages messages SessionRecords.empty
                    SessionRecords.call records (BackendProjection.taskRecord view.tasks.Head)

                Expect.equal call.call "m3/c2" "a task's Call is keyed by the turn that issued it"
                Expect.equal call.state CallRunState.Settled "a done task settles its Call"

                Expect.equal
                    (BackendProjection.questionId view.tasks.Head)
                    call.call
                    "permission prompts name the same key"

            testCase "a page reads attachment lengths only for projected message parts"
            <| fun () ->
                let image = FileRef "files/image.png"
                let saved = FileRef "results/saved.txt"
                let missing = FileRef "results/missing.txt"

                let call = call "c1" "probe" "{}"
                let state = TaskState.Done(Outcome.Returned [ Part.Saved(missing, "missing") ])

                let view =
                    { linear
                          [
                              MessageBody.Input(Source.User, [ Part.Image(image, "image/png") ])
                              turn "" [ call ]
                              MessageBody.Result(
                                  "c1",
                                  TaskReply.Finished(Outcome.Returned [ Part.Saved(saved, "peek") ])
                              )
                          ] with
                        tasks = [ taskRec "t1" "m1" call state "tasks/t1.out" (Some at) (Some at) ]
                    }

                let requested = ResizeArray<FileRef>()

                let length file =
                    requested.Add file

                    if file = missing then None else Some 42L

                let newer =
                    project context length view (conversation 2) |> Result.defaultWith failtest

                Expect.isEmpty requested "result and task previews do not read file lengths"

                requested.Clear()

                let older =
                    project
                        context
                        length
                        view
                        { conversation 2 with
                            cursor = newer.cursor
                        }
                    |> Result.defaultWith failtest

                Expect.sequenceEqual requested [ image ] "the older image is resolved only when read"

                match older.messages[0].body with
                | MessageContent.Input(_, content, _) ->
                    Expect.equal
                        content.parts
                        [ HistoryPart.Image("files/image.png", "image/png", Some 42L) ]
                        "message bytes"
                | body -> failtestf "Expected input, got %O" body

            testCase "history paging covers the active chain's messages exactly once in order"
            <| fun () ->
                let arbitrary =
                    gen {
                        let! bodies = Gen.listOf bodyGen
                        let! size = Gen.choose (1, 32)
                        return bodies, size
                    }
                    |> Arb.fromGen

                Check.One(
                    properties,
                    Prop.forAll arbitrary (fun (bodies, size) ->
                        let view = linear bodies

                        let expected =
                            view.chain |> List.map (_.message.id >> BackendProjection.messageText)

                        let paged = allPages view (conversation size) |> List.map _.id
                        paged = expected)
                )

            testCase "catch-up paging returns exactly the messages after the known position"
            <| fun () ->
                let arbitrary =
                    gen {
                        let! bodies = Gen.nonEmptyListOf bodyGen
                        let! after = Gen.choose (0, bodies.Length)
                        let! size = Gen.choose (1, 8)
                        return bodies, after, size
                    }
                    |> Arb.fromGen

                Check.One(
                    properties,
                    Prop.forAll arbitrary (fun (bodies, after, size) ->
                        let view = linear bodies

                        let expected =
                            view.chain
                            |> List.filter (fun stored -> stored.sequence > int64 after)
                            |> List.map (_.message.id >> BackendProjection.messageText)

                        let query =
                            { conversation size with
                                after = Some(int64 after)
                            }

                        allPages view query |> List.map _.id = expected)
                )

            testCase "saved attachment preview keeps a UTF-16 pair whole"
            <| fun () ->
                let prefix = String('a', 1_999)
                let text = prefix + "😀" + String('b', 30_000)

                let content =
                    {
                        name = "large.txt"
                        media = "text/plain"
                        bytes = Text.Encoding.UTF8.GetBytes text
                    }

                match BackendContent.part (FileRef "large.txt") (AttachmentPlan.Text(content, text)) with
                | Part.Saved(_, preview) ->
                    Expect.equal preview ("Attachment large.txt (saved in full):\n" + prefix) "ends before the pair"
                    let strict = Text.UTF8Encoding(false, true)
                    Expect.equal (strict.GetString(strict.GetBytes preview)) preview "valid UTF-16 encodes strictly"
                | other -> failtestf "Expected saved attachment, got %O" other

            testCase "record text slices reassemble the full text on character boundaries"
            <| fun () ->
                let arbitrary =
                    gen {
                        let! text = Gen.elements [ ""; "plain"; "ünïcödé"; "日本語のテキスト"; "😀 emoji 😀" ]
                        let! repeat = Gen.choose (1, 40)
                        let! window = Gen.choose (4, 16)
                        return String.replicate repeat text, window
                    }
                    |> Arb.fromGen

                let slice (text: string) offset window =
                    let bytes = Text.Encoding.UTF8.GetBytes text
                    let start = int offset

                    BackendProjection.validTextRange offset window
                    |> Result.bind (fun () ->
                        BackendProjection.sliceWindow
                            (RecordId.create "e")
                            RecordField.Text
                            offset
                            window
                            (int64 bytes.Length)
                            bytes
                            start
                            (bytes.Length - start))

                Check.One(
                    properties,
                    Prop.forAll arbitrary (fun (text, window) ->
                        let rec collect offset acc =
                            match slice text offset window with
                            | Error reason -> failtest reason
                            | Ok slice ->
                                Expect.isTrue
                                    (ClientProtocol.matchesTextRange
                                        {
                                            offset = offset
                                            maximumBytes = window
                                        }
                                        None
                                        slice)
                                    "each slice is accepted by the actual client"

                                if slice.complete then
                                    List.rev (slice.text :: acc)
                                else
                                    collect slice.range_end (slice.text :: acc)

                        String.concat "" (collect 0L []) = text)
                )

            testCase "assistant turns, tool calls, and results project to client items"
            <| fun () ->
                let call = call "c1" "probe" "/work/a"

                let view =
                    linear
                        [
                            user "look"
                            turn "probing" [ call ]
                            MessageBody.Result("c1", TaskReply.Finished(toolText "found"))
                            MessageBody.Summary "short"
                            MessageBody.Notice "Interrupted."
                        ]

                let messages, tasks = records view
                let items = Galatea.Tui.RecordProjection.items messages tasks

                Expect.equal
                    (items |> List.map (fun item -> item.kind, item.id))
                    [
                        ItemKind.User, "input:m0"
                        ItemKind.Assistant, "stream:m0"
                        ItemKind.Tool, "call:m1/c1"
                        ItemKind.Summary, "stream:m2"
                        ItemKind.Notice, "input:m4"
                    ]
                    "one item per visible fact; results fold into their call"

                let tool = items |> List.find (fun item -> item.kind = ItemKind.Tool)
                Expect.equal tool.state ItemState.Returned "the call shows its outcome"
                Expect.equal tool.text "found" "the result text"
                Expect.equal tool.recordPosition (Some 3L) "a settled call takes its result's sequence"

                let summary = items |> List.find (fun item -> item.kind = ItemKind.Summary)
                Expect.equal summary.recordPosition (Some 4L) "the seam position is retained as a number"

                match BackendProjection.fieldText (Some(view.chain[3], None)) None RecordField.Text with
                | Ok(FieldText.Inline text) ->
                    Expect.equal summary.text text "the preview and full read use the same source coordinates"
                | other -> failtestf "Expected inline summary text, got %O" other

            testCase "a Plan MCP approval offers only one-time approval"
            <| fun () ->
                let call = call "approval" "mcp__fixture__echo" "{}"
                let state = ActiveTaskState.WaitingForPermission(Some "/reviewed")
                let task = taskRec "waiting" "issuing-turn" call state "tasks/waiting.txt" None None

                let projection =
                    { context with
                        isExternal = fun _ -> true
                        suggest = fun _ name _ -> Some [ name ]
                    }

                let question mode =
                    BackendProjection.question
                        projection
                        { session with
                            settings = { session.settings with mode = mode }
                        }
                        task
                    |> Option.get

                let planning = question PermissionMode.Plan

                Expect.equal
                    planning.options
                    [ QuestionSnapshot.denyAnswer; QuestionSnapshot.approveAnswer ]
                    "Plan allows this prompt once"

                Expect.isFalse (planning.text.Contains "Always allow") "Plan omits the rule suggestion"

                let planningSession =
                    { session with
                        settings =
                            { session.settings with
                                mode = PermissionMode.Plan
                            }
                    }

                Expect.isError
                    (Answers.decide projection planningSession [ task ] planning.id "Always allow")
                    "a raw client cannot persist an allow rule in Plan"

                Expect.equal
                    (Answers.decide projection planningSession [ task ] planning.id "Approve once")
                    (Ok(task.id, Approval.Once))
                    "one-time approval remains available"

                Expect.contains
                    (question PermissionMode.Default).options
                    QuestionSnapshot.alwaysAnswer
                    "Ask still offers a persistent rule"

            testCase "host shell warnings survive long arguments, live delivery and reattachment"
            <| fun () ->
                let arguments =
                    """{"command":"echo """
                    + String.replicate 26_000 "x"
                    + """","description":"inspect the host","unsandboxed":true}"""

                let call = call "approval" "shell" arguments
                let state = ActiveTaskState.WaitingForPermission(Some "/reviewed")
                let task = taskRec "waiting" "issuing-turn" call state "tasks/waiting.txt" None None

                let projection =
                    { context with
                        suggest = fun _ _ _ -> failtest "host commands cannot persist rules"
                    }

                let observed =
                    { linear [] with
                        tasks = [ TaskRecord.toTask task ]
                    }
                    |> observe false

                let attached = (BackendProjection.snapshot projection observed).question.Value

                let live, _ =
                    Presentation.event
                        projection
                        (fun _ -> None)
                        (Event.TaskChanged(TaskRecord.toTask task))
                        (Some observed)
                        Presentation.empty

                let delivered =
                    live
                    |> List.pick (function
                        | ServerFrame.Event(HostEvent.Session snapshot) -> snapshot.question
                        | _ -> None)

                Expect.equal delivered attached "reattachment shows the original warning"

                Expect.isTrue
                    (attached.text.StartsWith("UNSANDBOXED SHELL — run as the host user?", StringComparison.Ordinal))
                    "scope is visible first"

                for detail in
                    [
                        "host files"
                        "Galatea data"
                        "host.sock"
                        "network"
                        "Working directory: /reviewed"
                        "Command: echo "
                        "[…]"
                        "Justification: inspect the host"
                    ] do
                    Expect.stringContains attached.text detail detail

                Expect.isLessThanOrEqual
                    (System.Text.Encoding.UTF8.GetByteCount attached.text)
                    ClientLimits.maxQuestionUtf8Bytes
                    "wire cap"

                Expect.equal attached.options [ "Deny"; "Approve once" ] "single-use approval"

                Expect.isError
                    (Answers.decide projection session [ task ] attached.id "Always allow")
                    "a hand-crafted persistent answer is refused"

            testCase "permission snapshots with long allow rules fit the client question limit"
            <| fun () ->
                let arguments = "{\"command\":\"" + String.replicate 12_000 "界" + "\"}"

                let call = call "approval" "run" arguments
                let state = TaskState.Active(ActiveTaskState.WaitingForPermission(Some "/reviewed"))
                let task = taskRec "waiting" "issuing-turn" call state "tasks/waiting.txt" None None

                let view = { linear [] with tasks = [ task ] }

                let projection =
                    { context with
                        suggest =
                            fun (_, directory) _ _ -> Some [ "run(" + defaultArg directory "" + " " + arguments + ")" ]
                    }

                let snapshot = view |> observe false |> BackendProjection.snapshot projection

                let question = snapshot.question.Value

                Expect.isLessThanOrEqual
                    (System.Text.Encoding.UTF8.GetByteCount question.text)
                    ClientLimits.maxQuestionUtf8Bytes
                    "the full authorization prompt fits in a notification"

                Expect.stringContains
                    question.text
                    "Working directory: /reviewed"
                    "the prompt shows the recorded directory"

                Expect.stringContains
                    question.text
                    "Always allow adds: run(/reviewed "
                    "the rule uses the same directory"

                let notification = ServerFrame.Event(HostEvent.Session snapshot)

                let decoded =
                    Protocol.encode notification
                    |> ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes

                Expect.equal decoded (Ok notification) "a projected question is readable over HTTP"

            testCase "truncated arguments and outcomes keep their own completeness flags"
            <| fun () ->
                let longText = String.replicate 2_000 "界"

                let call: ToolCall = call "call" "run" longText

                let assistant =
                    MessageBody.Assistant
                        {
                            model = "fake"
                            parts = [ Part.Text "answer" ]
                            calls = [ call ]
                            reasoning = Some "thought"
                            native = None
                            usage = Usage.zero
                            stop = StopReason.ToolUse
                        }

                let view =
                    linear
                        [
                            assistant
                            MessageBody.Result(call.id, TaskReply.Finished(Outcome.Failed longText))
                        ]

                let messages, _ = records view

                match messages[0].body, messages[1].body with
                | MessageContent.Assistant(content, _, [ call ]), MessageContent.Result(_, ToolReply.Finished outcome) ->
                    Expect.isFalse call.arguments_complete "the call preview was cut"
                    Expect.isTrue content.complete "the separate call preview leaves the body complete"
                    Expect.isFalse outcome.complete "the outcome preview was cut"
                | bodies -> failtestf "Expected an assistant and its result, got %O" bodies

                let stored = Some(view.chain[0], None)

                Expect.equal
                    (BackendProjection.fieldText stored None RecordField.Reasoning)
                    (Ok(FieldText.Inline "thought"))
                    "reasoning is a distinct retained field"

                Expect.equal
                    (BackendProjection.fieldText stored None RecordField.Text)
                    (Ok(FieldText.Inline "answer"))
                    "ordinary text has its own field"

            testCase "a bind changes mode and escalation and the snapshot reports both"
            <| fun () ->
                let applyBinding =
                    Controls.bind
                        settings.tools
                        { BindingRequest.empty with
                            permission_mode = Some PermissionMode.Default
                            escalation = Some EscalationPolicy.Ask
                        }
                        None
                        None
                    |> Result.defaultWith failtest

                let latest =
                    { settings with
                        model = "new model"
                        mode = PermissionMode.Plan
                    }

                let changed = applyBinding latest

                Expect.equal
                    (changed.mode, changed.escalation)
                    (PermissionMode.Default, EscalationPolicy.Ask)
                    "both choices change"

                Expect.equal
                    changed.model
                    latest.model
                    "the bind preserves the latest value of fields it does not change"

                let view = linear [ user "hi" ]

                let bound =
                    { view with
                        session = { view.session with settings = changed }
                    }

                let snapshot = bound |> observe false |> BackendProjection.snapshot context

                Expect.equal
                    (snapshot.binding.permission_mode, snapshot.binding.escalation)
                    (PermissionMode.Default, EscalationPolicy.Ask)
                    "snapshot permissions"

            testCaseTask "history cursors keep a frozen tip across appends and refuse immediate or repeated rewinds"
            <| fun () ->
                withStore "history-cursor" (fun _ store ->
                    task {
                        let root =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let append text = store.Append(root.id, user text, at)
                        let first = append "one"
                        let second = append "two"
                        let tip = append "three"

                        let read query =
                            BackendProjection.readPage cursorTag store context (fun _ -> None) root.id query

                        let newest () =
                            read (conversation 1) |> Result.defaultWith (snd >> failtest)

                        let following (snapshot: ConversationPage) =
                            { conversation 1 with
                                cursor = snapshot.cursor
                            }

                        let expectRefused query =
                            match read query with
                            | Error(ProblemCode.Refused, reason) ->
                                Expect.stringContains reason "refresh" "actionable refusal"
                            | other -> failtestf "Expected cursor refusal, got %O" other

                        let frozen = newest ()
                        append "four" |> ignore
                        let older = read (following frozen) |> Result.defaultWith (snd >> failtest)
                        Expect.equal older.snapshot frozen.snapshot "appending preserves the snapshot"

                        Expect.equal
                            (older.messages |> List.map _.id)
                            [ BackendProjection.messageText second.message.id ]
                            "continues before the same ID"

                        let latest = newest ()
                        store.MoveHead(root.id, Some tip.message.id)
                        expectRefused (following latest)
                        append "new branch" |> ignore
                        expectRefused (following latest)

                        store.MoveHead(root.id, Some second.message.id)
                        expectRefused (following frozen)
                        store.MoveHead(root.id, Some first.message.id)
                        append "second rewind" |> ignore
                        expectRefused (following frozen)

                        expectRefused
                            { conversation 1 with
                                after = Some tip.sequence
                            }

                        match
                            read
                                { conversation 1 with
                                    cursor = Some "malformed"
                                }
                        with
                        | Error(ProblemCode.InvalidRequest, _) -> ()
                        | other -> failtestf "Expected invalid cursor syntax, got %O" other
                    })

            testCaseTask "conversation pages center on a record and carry the issuing turn on result searches"
            <| fun () ->
                withStore "history-search" (fun _ store ->
                    task {
                        let root =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let append body = store.Append(root.id, body, at)
                        let first = append (user "older")

                        let call = call "call" "probe" "{}"

                        let issuer = append (turn "working" [ call ])

                        let result =
                            append (MessageBody.Result(call.id, TaskReply.Finished(toolText "matched output")))

                        let newest = append (turn "newer" [])

                        let read query =
                            BackendProjection.readPage cursorTag store context (fun _ -> None) root.id query

                        let ids (page: ConversationPage) = page.messages |> List.map _.id

                        let id (stored: StoredMessage) =
                            BackendProjection.messageText stored.message.id

                        let centered =
                            read
                                { conversation 2 with
                                    around = Some(RecordId.create (id issuer))
                                }
                            |> Result.defaultWith (snd >> failtest)

                        Expect.equal
                            (ids centered)
                            [ id issuer; id result ]
                            "the centered window includes a newer neighbor"

                        Expect.isSome centered.cursor "older ancestor remains"

                        Expect.equal
                            (ids (
                                read
                                    { conversation 2 with
                                        cursor = centered.cursor
                                    }
                                |> Result.defaultWith (snd >> failtest)
                            ))
                            [ id first ]
                            "cursor follows the emitted ancestor"

                        let search =
                            { conversation 1 with
                                query = Some "MaTcHeD"
                            }

                        let matched = read search |> Result.defaultWith (snd >> failtest)
                        Expect.equal (ids matched) [ id result ] "matched tool result"
                        append (turn "not in snapshot" []) |> ignore
                        let continuation = { search with cursor = matched.cursor }

                        Expect.equal
                            (ids (read continuation |> Result.defaultWith (snd >> failtest)))
                            [ id issuer ]
                            "its issuing turn is included in the frozen search"

                        Expect.isError
                            (read
                                { continuation with
                                    query = Some "newer"
                                })
                            "cursor is scoped to its search"

                        store.MoveHead(root.id, Some result.message.id)
                        Expect.isError (read continuation) "search cannot continue after its original tip was rewound"

                        Expect.isFalse
                            (store.IsOnBranch(root.id, newest.message.id))
                            "original tip has left the branch"
                    })

            testCase "filtered byte-limited pages resume at the checkpoint of the last returned record"
            <| fun () ->
                Fixtures.withDirectorySync "checkpoint-bytes" (fun directory ->
                    use store = Store.Open directory

                    let root =
                        store.CreateSession(settings, SessionLineage.Root None, None, at)
                        |> Result.defaultWith failtest

                    let append body = store.Append(root.id, body, at)

                    let call = call "same" "probe" "{}"

                    let issuer = append (turn "issuer" [ call ])
                    let large = Part.Text(String.replicate 4096 "X")
                    let parts = List.replicate 20 large

                    let inputs = [ for _ in 1..24 -> append (MessageBody.Input(Source.User, parts)) ]

                    let result = append (MessageBody.Result(call.id, TaskReply.Finished(toolText "X")))

                    let expected =
                        issuer :: inputs @ [ result ]
                        |> List.map (_.message.id >> BackendProjection.messageText)

                    let query =
                        { conversation 32 with
                            query = Some "X"
                        }

                    let read source query =
                        BackendProjection.readPage
                            (if obj.ReferenceEquals(store, source) then
                                 cursorTag
                             else
                                 BackendProjection.historyCursorTag ())
                            source
                            context
                            (fun _ -> None)
                            root.id
                            query
                        |> Result.defaultWith (snd >> failtest)

                    let first = read store query
                    Expect.isSome first.cursor "byte budget shortened the page"

                    let cursor = first.cursor.Value
                    let decode = BackendProjection.decodeCursor cursorTag
                    Expect.isError (decode (cursor.Split('.', 2)[0])) "cursor requires a tag"
                    let decoded, _ = decode cursor |> Result.defaultWith (snd >> failtest)

                    Expect.equal
                        (decoded.position.checkpoint |> Option.map _.message)
                        (Some result.message.id)
                        "lookahead already passed the issuer, but the returned page still owes the call"

                    use reopened = Store.Open directory

                    let rec collect (page: ConversationPage) acc =
                        let items = (page.messages |> List.map _.id) @ acc

                        match page.cursor with
                        | Some cursor -> collect (read reopened { query with cursor = Some cursor }) items
                        | None -> items

                    Expect.equal (collect first []) expected "every match and its issuer survives reopening")

            testCaseTask "conversation snapshots deliver isolated input after attachment"
            <| fun () ->
                withStore "history-isolated" (fun _ store ->
                    task {
                        let root =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let first = store.Append(root.id, user "visible", at)

                        let gid = GroupId "test"

                        store.CreateGroup(
                            gid,
                            "test",
                            [
                                Galatea.Agent.GroupMemberEdit.Add(GroupMemberSession.Existing root.id, "member", false)
                            ],
                            at
                        )
                        |> Result.defaultWith failtest
                        |> ignore

                        store.PostGroupMessage(gid, "wake", Galatea.Agent.GroupDispatch.All, at)
                        |> Result.defaultWith failtest
                        |> ignore

                        let read query =
                            BackendProjection.readPage cursorTag store context (fun _ -> None) root.id query
                            |> Result.defaultWith (snd >> failtest)

                        let page = read (conversation 1)
                        Expect.equal page.snapshot (Some 1L) "snapshot excludes hidden arrival 2"

                        Expect.equal
                            (page.messages |> List.map _.id)
                            [ BackendProjection.messageText first.message.id ]
                            "hidden input is absent"

                        let _, isolated =
                            ((store.GroupWakeCandidate(root.id)
                              |> Option.bind (fun candidate ->
                                  store.ClaimGroupWake(candidate, candidate.trees |> Seq.map _.id |> Set.ofSeq, at))))
                                .Value

                        let incremental =
                            read
                                { conversation 1 with
                                    after = page.snapshot
                                }

                        Expect.equal
                            (incremental.messages |> List.map _.id)
                            [ BackendProjection.messageText isolated.message.id ]
                            "after 1 delivers newly attached arrival 2"
                    })

            testCase "later filtered history pages visit bounded rows without outstanding calls"
            <| fun () ->
                Fixtures.withDirectorySync "checkpoint-work" (fun directory ->
                    use store = Store.Open directory

                    let root =
                        store.CreateSession(settings, SessionLineage.Root None, None, at)
                        |> Result.defaultWith failtest

                    let after = store.Append(root.id, user "anchor", at).sequence

                    for _ in 1..420 do
                        store.Append(root.id, user "match", at) |> ignore

                    let read cursor =
                        let db = store.ConnectionHandles[1]
                        let mutable work = 0

                        SQLitePCL.raw.sqlite3_progress_handler (
                            db,
                            20,
                            SQLitePCL.delegate_progress (fun _ ->
                                work <- work + 1
                                0),
                            (null: objnull)
                        )

                        try
                            let page =
                                BackendProjection.readPage
                                    cursorTag
                                    store
                                    context
                                    (fun _ -> None)
                                    root.id
                                    { conversation 8 with
                                        query = Some "match"
                                        after = Some after
                                        cursor = cursor
                                    }
                                |> Result.defaultWith (snd >> failtest)

                            page, work
                        finally
                            SQLitePCL.raw.sqlite3_progress_handler (
                                db,
                                0,
                                Unchecked.defaultof<SQLitePCL.delegate_progress>,
                                (null: objnull)
                            )

                    let first, _ = read None
                    let second, early = read first.cursor
                    let mutable cursor = second.cursor

                    for _ in 1..39 do
                        cursor <- (read cursor |> fst).cursor

                    let later, cost = read cursor
                    Expect.hasLength later.messages 8 "deep page is full"
                    Expect.isLessThanOrEqual cost (early + 5) "SQLite work stays flat after 320 more returned records")

            testCaseTask "conversation search batches preserve substring matches, issuers, and page bounds"
            <| fun () ->
                withStore "history-search-batches" (fun directory store ->
                    task {
                        let root =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let append body = store.Append(root.id, body, at)

                        for _ in 1..600 do
                            append (user "older history") |> ignore

                        let call = call "reused" "probe" "{}"

                        let result text =
                            append (MessageBody.Result(call.id, TaskReply.Finished(toolText text)))

                        let firstIssuer = append (turn "first issuer" [ call ])
                        let firstResult = result "prefix MiXeDneedle suffix"

                        for _ in 1..40 do
                            append (user "between results") |> ignore

                        let unrelated = append (turn "unmatched reused call" [ call ])
                        result "unrelated output" |> ignore
                        let secondIssuer = append (turn "second issuer" [ call ])
                        append (MessageBody.Summary "checkpoint between call and result") |> ignore
                        let secondResult = result "prefix MIXEDneedle suffix"

                        let notification =
                            append (
                                MessageBody.Input(Source.Task(TaskId "completed"), [ Part.Text "mixedNEEDLE report" ])
                            )

                        let id (stored: StoredMessage) =
                            BackendProjection.messageText stored.message.id

                        let ids (page: ConversationPage) = page.messages |> List.map _.id

                        let read query =
                            BackendProjection.readPage cursorTag store context (fun _ -> None) root.id query
                            |> Result.defaultWith (snd >> failtest)

                        let search =
                            { conversation 2 with
                                query = Some "xEdNeEd"
                            }

                        let newest = read search

                        Expect.equal
                            (ids newest)
                            [ id secondResult; id notification ]
                            "case-insensitive substring matches"

                        Expect.isSome newest.cursor "another matching page remains"
                        let middle = read { search with cursor = newest.cursor }

                        Expect.equal
                            (ids middle)
                            [ id firstResult; id secondIssuer ]
                            "issuer survives a batch boundary"

                        let oldest = read { search with cursor = middle.cursor }
                        Expect.equal (ids oldest) [ id firstIssuer ] "only the correct older issuer is included"
                        Expect.isNone oldest.cursor "search is exhausted"

                        let centered =
                            read
                                { search with
                                    around = Some(RecordId.create (id firstResult))
                                }

                        Expect.equal (ids centered) (ids middle) "around centers within the filtered ordering"

                        let missing =
                            read
                                { search with
                                    around = Some(RecordId.create (id unrelated))
                                }

                        Expect.equal (ids missing) (ids newest) "an unselected target uses the first search page"

                        let incremental =
                            read
                                { search with
                                    after = Some firstResult.sequence
                                    pageSize = 8
                                }

                        Expect.equal
                            (ids incremental)
                            [ id secondIssuer; id secondResult; id notification ]
                            "after bounds both matches and their issuing turns"

                        let withoutIssuer =
                            read
                                { search with
                                    after = Some secondIssuer.sequence
                                    pageSize = 8
                                }

                        Expect.equal
                            (ids withoutIssuer)
                            [ id secondResult; id notification ]
                            "issuer before after is excluded"

                        let database = Path.Combine(directory, "galatea.sqlite")

                        use connection =
                            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False")

                        connection.Open()
                        use command = connection.CreateCommand()
                        command.CommandText <- "UPDATE messages SET body = 'invalid JSON' WHERE seq < @first;"
                        command.Parameters.AddWithValue("@first", firstIssuer.sequence) |> ignore
                        Expect.equal (command.ExecuteNonQuery()) 600 "the older history cannot be decoded"
                        let bounded = read search
                        Expect.equal (ids bounded) (ids newest) "recent search does not decode the older history"
                        Expect.equal bounded.cursor newest.cursor "bounded search preserves the exact cursor"
                    })

            testCaseTask "conversation search resumes a tool match across the scan boundary"
            <| fun () ->
                withStore "history-search-scan-boundary" (fun _ store ->
                    task {
                        let root =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let append body = store.Append(root.id, body, at)

                        let call = call "tool" "probe" "{}"

                        let issuer = append (turn "issuing turn" [ call ])

                        let matched =
                            append (MessageBody.Result(call.id, TaskReply.Finished(toolText "needle")))

                        for _ in 1..4095 do
                            append (user "later") |> ignore

                        let search =
                            { conversation 8 with
                                query = Some "needle"
                            }

                        let read query =
                            BackendProjection.readPage cursorTag store context (fun _ -> None) root.id query
                            |> Result.defaultWith (snd >> failtest)

                        let first = read search

                        Expect.equal
                            (first.messages |> List.map _.id)
                            [ BackendProjection.messageText matched.message.id ]
                            "first match"

                        Expect.isSome first.cursor "the issuing turn is older than the scan boundary"

                        let second = read { search with cursor = first.cursor }

                        Expect.equal
                            (second.messages |> List.map _.id)
                            [ BackendProjection.messageText issuer.message.id ]
                            "older issuer"

                        Expect.isNone second.cursor "the continuation finished"
                    })

            testCase "stream publications forward the core anchor and the committed turn"
            <| fun () ->
                let view = linear [ user "hi" ]

                let observed = Some(observe true view)

                let first, state =
                    Presentation.event
                        context
                        (fun _ -> None)
                        (Event.Delta(session.id, Some(MessageId "m0"), false, "he"))
                        None
                        Presentation.empty

                Expect.equal
                    (Presentation.sessionOf (Event.Delta(session.id, None, false, "x")))
                    (ValueSome(struct (session.id, false)))
                    "deltas read no store state"

                let second, state =
                    Presentation.event
                        context
                        (fun _ -> None)
                        (Event.Delta(session.id, Some(MessageId "m0"), false, "llo"))
                        None
                        state

                let afters notifications =
                    notifications
                    |> List.choose (function
                        | ServerFrame.Event(HostEvent.Delta(_, after, _, text)) -> Some(after, text)
                        | _ -> None)

                Expect.equal (afters first) [ Some "m0", "he" ] "the first delta follows the head"
                Expect.equal (afters second) [ Some "m0", "llo" ] "later deltas keep the step"

                let message =
                    {
                        id = MessageId "m1"
                        session = session.id
                        parent = Some(MessageId "m0")
                        at = at
                        body = turn "hello" []
                    }

                let entry =
                    {
                        sequence = 42L
                        nonInteractive = false
                        queued = false
                        message = message
                    }

                let stored, _ =
                    Presentation.event context (fun _ -> None) (Event.MessageAppended entry) observed state

                Expect.isTrue
                    (stored
                     |> List.exists (function
                         | ServerFrame.Event(HostEvent.Message record) ->
                             record.id = "m1"
                             && (match record.body with
                                 | MessageContent.Assistant _ -> true
                                 | _ -> false)
                             && record.sequence = entry.sequence
                         | _ -> false))
                    "the stored turn is sent as a record"

            testCase "unchanged snapshots are not published twice"
            <| fun () ->
                let observed = linear [ user "hi" ] |> observe false

                let first, state = Presentation.session context observed Presentation.empty
                let second, _ = Presentation.session context observed state
                Expect.hasLength first 2 "first detail and first summary"
                Expect.isEmpty second "unchanged"
        ]

// End-to-end fixtures: the backend behind the in-process transport.

type private FakeModel() =
    inherit ModelFixture.FakeModel("streamed")

    member model.Reply(text: string, calls: ToolCall list) =
        model.Reply(fun _ ->
            ModelFixture.turn
                "fake"
                text
                calls
                { Usage.zero with
                    input = 10L
                    output = 5L
                })

let private fakeServices (config: HostConfiguration) adapters model : Services =
    {
        model = model
        availableModels = fun _ _ -> Task.FromResult(Ok [])
        tools = Fixtures.fixedToolCatalog { adapters = adapters; shell = None }
        stop = HookRunner.stop config.hooks
        close = fun () -> Task.CompletedTask
    }

let private openService directory config store transport services =
    AgentService.Open(
        directory,
        ClientSettings.State(directory, config),
        store,
        transport,
        services,
        CancellationToken.None
    )

let private withService directory config services body =
    task {
        use store = Store.Open(Config.storeDirectory directory)

        use transport =
            SocketInput.create directory HostLimits.maxClients ignore CancellationToken.None

        use! service = openService directory config store transport services
        return! body store service
    }

let private tool name kind (target: string -> Target) =
    {
        spec =
            {
                name = name
                description = name
                schema = "{}"
            }
        source = ToolSource.Local "Test adapter"
        effect = kind
        requiresWorkspace = true
        inlineWait = fun _ -> ToolInlineWait.milliseconds 5000u
        target = fun _ arguments -> Ok(target arguments)
        run = fun _ arguments _ -> Task.FromResult(ToolResult.ofOutcome (toolText (name + " " + arguments)))
    }

type private Client(connection: IClientConnection) =
    let received = ConcurrentQueue<ServerFrame>()

    do
        task {
            let mutable reading = true

            while reading do
                match! connection.Read CancellationToken.None with
                | Some(Ok notification) -> received.Enqueue notification
                | _ -> reading <- false
        }
        |> ignore

    member _.Received = List.ofSeq received

    member this.WaitFor
        (pick: ServerFrame -> 'T option, message: string, ?after: int, ?cancellation: CancellationToken)
        =
        task {
            let mutable found = None

            do!
                waitUntil
                    within
                    (fun _ ->
                        (defaultArg cancellation CancellationToken.None).ThrowIfCancellationRequested()
                        found <- this.Received |> List.skip (defaultArg after 0) |> List.tryPick pick
                        Task.FromResult found.IsSome)
                    message

            return found.Value
        }

    /// Sends a request and returns its response.
    member this.Ask(request: Request, ?cancellation) =
        task {
            let after = received.Count
            let! sent = connection.Send(request, defaultArg cancellation CancellationToken.None)
            Expect.isOk sent "request sent"

            return!
                this.WaitFor(
                    (fun n -> if Response.matches request n then Some n else None),
                    "response",
                    after,
                    ?cancellation = cancellation
                )
        }

    member this.AskWith(request, pick: HostReply -> 'T option, expected, ?cancellation) =
        task {
            let! reply = this.Ask(request, ?cancellation = cancellation)

            let selected =
                match reply with
                | ServerFrame.Reply(_, value) -> pick value
                | _ -> None

            return selected |> Option.defaultWith (fun () -> failtestf "%s %O" expected reply)
        }

    member this.Subscribe(target) =
        this.AskWith(
            Request.Subscribe(Guid.NewGuid().ToString("N"), target),
            (function
            | HostReply.Subscribed session -> Some session
            | _ -> None),
            "expected subscription acknowledgement, got"
        )

    /// Waits for an idle snapshot of a Session after it stored a message at `position` or later.
    member this.Idle(session: string, position: int64) =
        this.WaitFor(
            (fun _ ->
                this.Received
                |> List.skipWhile (function
                    | ServerFrame.Event(HostEvent.Message message) ->
                        not (message.session = session && message.sequence >= position)
                    | _ -> position > 0L)
                |> List.tryPick (function
                    | ServerFrame.Event(HostEvent.Session s) when s.session = session && s.state = SessionRunState.Idle ->
                        Some s
                    | _ -> None)),
            "Session became idle"
        )

let private message id selector workdir text =
    Request.Message
        {
            id = id
            target =
                MessageTarget.Selector(
                    selector,
                    { SessionSetup.empty with
                        workdir = Some(AbsolutePath.create workdir)
                    }
                )
            text = text
            attachments = []
            admission = MessageAdmission.Default
            non_interactive = false
            context_only = false
            json_schema = None
            command = None
        }

let private toSession id session text =
    Request.Message
        {
            id = id
            target = MessageTarget.Session session
            text = text
            attachments = []
            admission = MessageAdmission.Default
            non_interactive = false
            context_only = false
            json_schema = None
            command = None
        }

let private acceptedOf =
    function
    | ServerFrame.Reply(_, HostReply.Accepted(_, session, input, sequence)) -> session, input, sequence
    | other -> failtestf "expected accepted, got %O" other

let private problemOf =
    function
    | ServerFrame.Problem problem -> problem.text
    | other -> failtestf "expected a problem, got %O" other

let private conversationRequest id session =
    Request.ReadHistory(
        id,
        {
            session = session
            view = HistoryReadView.Conversation ConversationQuery.empty
        }
    )

let private askConversation (client: Client) id session token =
    client.AskWith(
        conversationRequest id session,
        (function
        | HostReply.History(_, HistoryReply.Conversation page) -> Some page
        | _ -> None),
        "expected history, got",
        cancellation = token
    )

let private readHistory client id session token =
    task {
        let! page = askConversation client id session token
        return Galatea.Tui.RecordProjection.items page.messages page.tasks
    }

let private historyOf client id session =
    readHistory client id session CancellationToken.None

let private recordTextRequest id session record field offset maximumBytes =
    Request.ReadHistory(
        id,
        {
            session = session
            view =
                HistoryReadView.RecordText(
                    record,
                    field,
                    {
                        offset = offset
                        maximumBytes = maximumBytes
                    }
                )
        }
    )

let private askRecordText (client: Client) request expected =
    client.AskWith(
        request,
        (function
        | HostReply.History(_, HistoryReply.RecordText slice) -> Some slice
        | _ -> None),
        expected
    )

let private askSettings (client: Client) id operation =
    client.AskWith(
        Request.Settings(id, operation),
        (function
        | HostReply.Settings view -> Some view
        | _ -> None),
        "Expected settings, got"
    )

/// Runs one backend on `directory` with `body` as its client.
let private backendWithWorkspace configure directory workdir (model: FakeModel) (body: Client -> string -> Task<unit>) =
    task {
        Directory.CreateDirectory workdir |> ignore

        let tools =
            [
                tool "probe" ToolEffect.ReadOnly (fun arguments -> Target.Path(Path.Combine(workdir, arguments)))
                { tool "run" ToolEffect.HostOrExternal (fun _ -> Target.Nothing) with
                    source = ToolSource.External("fixture", "Test adapter")
                }
            ]

        let factory: ServiceFactory =
            fun _ configuration _ ->
                fakeServices configuration.Current tools (fun _ _ -> model.Adapter)
                |> configure
                |> Ok
                |> Task.FromResult

        let! outcome =
            TestAgentBackend.withClient
                factory
                directory
                (fun connection _ ->
                    task {
                        do! body (Client connection) workdir
                        return Ok()
                    })
                CancellationToken.None

        Expect.equal outcome (Ok()) "backend run"
    }

let private backendWith configure directory model body =
    Fixtures.withDirectory "agent-work" (fun workdir -> backendWithWorkspace configure directory workdir model body)

let private backend = backendWith id

let private withBackend (model: FakeModel) body =
    Fixtures.withDirectory "agent-backend" (fun directory -> backend directory model body)

let private todoJourney =
    testCaseTask "todo live projection follows compaction, fork, rewind, clear and reconnect"
    <| fun () ->
        Fixtures.withDirectory "todo-journey" (fun directory ->
            task {
                let model = FakeModel()

                let a: TodoItem list =
                    [
                        {
                            title = "Store state"
                            status = TodoStatus.Done
                        }
                        {
                            title = "Show progress"
                            status = TodoStatus.InProgress
                        }
                    ]

                let b: TodoItem list =
                    [
                        {
                            title = "Verify restart"
                            status = TodoStatus.Pending
                        }
                    ]

                let update id (items: TodoItem list) =
                    model.Reply(
                        "",
                        [
                            {
                                id = id
                                name = "todo"
                                arguments =
                                    JsonOutput.objectText
                                        [
                                            "items",
                                            items
                                            |> JsonOutput.items (fun item ->
                                                JsonOutput.todoItem item.title item.status.key)
                                        ]
                            }
                        ]
                    )

                    model.Reply("saved", [])

                let snapshot (client: Client) session after predicate =
                    client.WaitFor(
                        (function
                        | ServerFrame.Event(HostEvent.Session s) when
                            s.session = session && s.state = SessionRunState.Idle && predicate s
                            ->
                            Some s
                        | _ -> None),
                        "idle checklist snapshot",
                        after = after
                    )

                let assertOmitted row =
                    let wire = Protocol.encode (ServerFrame.Event(HostEvent.Session row))

                    Expect.isFalse
                        (wire.Contains(Json.write "todos", StringComparison.Ordinal))
                        "empty checklist is omitted on the wire"

                let mutable ids = None

                do!
                    backend directory model (fun client workdir ->
                        task {
                            let! _ = client.Subscribe(Some "main")
                            update "first-todo" a
                            let! first = client.Ask(message "start-todo" "main" workdir "start")
                            let session, _, _ = acceptedOf first
                            let! firstSnapshot = snapshot client session 0 (fun s -> s.todos = Some a)

                            Expect.contains
                                firstSnapshot.binding.tools
                                "todo"
                                "new Sessions select the built-in by default"

                            Expect.exists
                                model.Requests.Head.tools
                                (fun tool -> tool.name = "todo")
                                "todo is offered in the first request"

                            Expect.stringContains
                                model.Requests.Head.instructions
                                "Use `todo` for the current phase of work with 3–12 concrete steps"
                                "the tool's instructions are offered"

                            let after = client.Received.Length
                            update "next-todo" b
                            let! later = client.Ask(toSession "update-todo" session "continue")
                            let _, before, _ = acceptedOf later
                            let! _ = snapshot client session after (fun s -> s.todos = Some b)

                            let after = client.Received.Length
                            model.Reply("continuation", [])

                            let! compacted =
                                client.Ask(Request.Control("compact-todo", ControlRequest.Compact(session, None)))

                            acceptedOf compacted |> ignore

                            let! result =
                                client.WaitFor(
                                    (function
                                    | ServerFrame.Event(HostEvent.Message {
                                                                              session = owner
                                                                              sequence = sequence
                                                                              body = MessageContent.Summary summary
                                                                          }) when owner = session ->
                                        Some(sequence, summary.text)
                                    | _ -> None),
                                    "stored summary",
                                    after = after
                                )

                            Expect.stringContains (snd result) "Current todo list:" "summary retains the checklist"
                            let! compactSnapshot = client.Idle(session, fst result)
                            Expect.equal compactSnapshot.todos (Some b) "first idle snapshot after compaction"

                            let after = client.Received.Length

                            let! forked =
                                client.Ask(
                                    Request.Control("fork-todo", ControlRequest.Fork(session, "checklist-copy", None))
                                )

                            let fork, _, _ = acceptedOf forked
                            let! _ = client.Subscribe(Some fork)
                            let! _ = snapshot client fork after (fun s -> s.todos = Some b)
                            let! history = historyOf client "fork-history" fork

                            let todo =
                                history
                                |> List.find (fun item ->
                                    item.call
                                    |> Option.exists (fun id -> id.EndsWith("/next-todo", StringComparison.Ordinal)))

                            Expect.equal
                                (todo.summary |> Option.bind _.outcome)
                                (Some "0/1 · Verify restart")
                                "the copied result provides the transcript summary"

                            Expect.equal todo.text "Todo list updated." "expanded result keeps its confirmation"

                            let after = client.Received.Length

                            let! _ = client.Subscribe(Some session)

                            let! rewound =
                                client.Ask(Request.Control("rewind-todo", ControlRequest.Rewind(session, before)))

                            acceptedOf rewound |> ignore
                            let! _ = snapshot client session after (fun s -> s.todos = Some a)

                            let after = client.Received.Length
                            update "clear-todo" []
                            let! cleared = client.Ask(toSession "clear" session "clear it")
                            let _, _, sequence = acceptedOf cleared
                            let! idle = client.Idle(session, sequence + 1L)
                            Expect.isNone idle.todos "client sees the clear"
                            assertOmitted idle
                            let! _ = snapshot client session after (fun row -> row.todos.IsNone)
                            ids <- Some(session, fork)
                        })

                let session, fork = ids.Value
                let restarted = FakeModel()

                do!
                    backend directory restarted (fun client _ ->
                        task {
                            let! _ = client.Subscribe(Some session)
                            let! source = snapshot client session 0 (fun _ -> true)
                            let! _ = client.Subscribe(Some fork)
                            let! copy = snapshot client fork 0 (fun _ -> true)
                            assertOmitted source
                            Expect.equal copy.todos (Some b) "reconnect handshake includes the forked checklist"
                            Expect.notEqual source.instance "fixture" "snapshots are from a real restarted host"
                            Expect.isEmpty restarted.Requests "the restart did not rerun any tool"
                        })
            })

let private e2eTests =
    testList
        "agent backend/e2e"
        [
            todoJourney
            testCaseTask "two summaries and a fork retain the latest exchange and original named Skill loads"
            <| fun () ->
                let model = FakeModel()

                Fixtures.withDirectory "summary-fork" (fun directory ->
                    backend directory model (fun client workdir ->
                        task {
                            model.Reply("initial answer", [])
                            let! _ = client.Subscribe(Some "main")
                            let! created = client.Ask(message "first" "main" workdir "start")
                            let session, _, sequence = acceptedOf created
                            let! _ = client.Idle(session, sequence + 1L)
                            use store = Store.Open(Config.storeDirectory directory)

                            let append body =
                                store.Append(SessionId session, body, at).message

                            let load callId args parts =
                                append (turn "loading" [ call callId "skill" args ]) |> ignore

                                append (MessageBody.Result(callId, TaskReply.Finished(Outcome.Returned parts)))
                                |> ignore

                            let abandoned = append (user "abandoned branch")
                            load "oversized" """{"name":"large"}""" [ Part.Text "abandoned Skill" ]
                            let (MessageId beforeAbandoned) = abandoned.id

                            let! rewound =
                                client.Ask(
                                    Request.Control("abandon", ControlRequest.Rewind(session, beforeAbandoned))
                                )

                            acceptedOf rewound |> ignore

                            load "archive" """{"name":"archive"}""" [ Part.Text "older distinct Skill" ]
                            load "old" """{"name":"guide"}""" [ Part.Text "stale content" ]
                            load "list" "{}" [ Part.Text "catalog contents" ]
                            load "latest" """{"name":"guide"}""" [ Part.Text "original dynamic content" ]
                            load "oversized" """{"name":"large"}""" [ Part.Text(String('x', 1_000_000)) ]
                            let relative = "results/output.txt"
                            let results = Path.Combine(store.SessionDirectory(SessionId session), "results")
                            Directory.CreateDirectory results |> ignore
                            File.WriteAllText(Path.Combine(results, "output.txt"), "original saved Skill")

                            load
                                "saved"
                                """{"name":"saved"}"""
                                [ Part.Saved(FileRef "results/output.txt", "preview") ]

                            let image = "uploads/figure.png"
                            let files = store.SessionDirectory(SessionId session)
                            Directory.CreateDirectory(Path.Combine(files, "uploads")) |> ignore
                            File.WriteAllBytes(Path.Combine(files, image), [| 0uy |])

                            append (MessageBody.Input(Source.User, [ Part.Image(FileRef image, "image/png") ]))
                            |> ignore

                            append (MessageBody.Input(Source.User, [ Part.Saved(FileRef relative, "saved preview") ]))
                            |> ignore

                            for i in 1..129 do
                                let id = $"tool-{i}"

                                append (turn "" [ call id "probe" "{}" ]) |> ignore

                                append (MessageBody.Result(id, TaskReply.Finished(toolText "noise"))) |> ignore

                            append (turn "verbatim answer" []) |> ignore

                            let trailing =
                                append (MessageBody.Input(Source.User, [ Part.Text "pending input" ]))

                            let compact session id focus =
                                task {
                                    model.Reply("model summary", [])
                                    let after = client.Received.Length

                                    let! result =
                                        client.Ask(Request.Control(id, ControlRequest.Compact(session, focus)))

                                    acceptedOf result |> ignore

                                    let! index, summary =
                                        client.WaitFor(
                                            (function
                                            | ServerFrame.Event(HostEvent.Message {
                                                                                      session = s
                                                                                      sequence = n
                                                                                      body = MessageContent.Summary text
                                                                                  }) when s = session -> Some(n, text)
                                            | _ -> None),
                                            "new summary",
                                            after = after
                                        )

                                    let! _ = client.Idle(session, index)
                                    return summary
                                }

                            let checkSummary text =
                                for retained in
                                    [
                                        "User: [Image image/png: uploads/figure.png]"
                                        "User: [Saved text: results/output.txt] saved preview"
                                        "Assistant: verbatim answer"
                                        "original dynamic content"
                                        "older distinct Skill"
                                        "results/output.txt"
                                        "large: Use session_query"
                                        "json_extract(m.body, '$.Result[0]') = 'oversized'"
                                        "sessions.head_id through messages.parent_id"
                                    ] do
                                    Expect.stringContains text retained "retained content or durable pointer"

                                for omitted in
                                    [ "pending input"; "stale content"; "catalog contents"; "abandoned Skill" ] do
                                    Expect.isFalse
                                        (text.Contains(omitted, StringComparison.Ordinal))
                                        "only latest named results and completed exchange"

                            let! _ = client.Subscribe(Some session)
                            let! first = compact session "c1" (Some "decisions")
                            checkSummary first.text
                            let! second = compact session "c2" None
                            checkSummary second.text

                            let lookup target =
                                let sql =
                                    """WITH RECURSIVE branch(id) AS (
                                               SELECT head_id FROM sessions WHERE id = $session_id
                                               UNION ALL SELECT m.parent_id FROM messages m JOIN branch b ON m.id = b.id
                                           ) SELECT substr(m.body, 1, 200) FROM messages m JOIN branch b ON m.id = b.id
                                             WHERE m.kind = 'result' AND json_extract(m.body, '$.Result[0]') = 'oversized'"""

                                let current = store.Session(SessionId target).Value

                                let result =
                                    store.QueryHistory(current, sql, 30000, CancellationToken.None)
                                    |> Result.defaultWith failtest
                                    |> JsonElement.Parse

                                let rows = result.GetProperty("rows")
                                Expect.equal (rows.GetArrayLength()) 1 "only the active result matches"

                                Expect.stringContains
                                    (rows[0].[0].GetString() |> nonNull)
                                    (String('x', 20))
                                    "active Skill content"

                            lookup session

                            let! forked =
                                client.Ask(Request.Control("fork", ControlRequest.Fork(session, "branch", None)))

                            let fork, _, _ = acceptedOf forked
                            let forkPath = store.Path(SessionId fork)

                            Expect.equal
                                (List.map _.body forkPath)
                                (List.map _.body (store.Path(SessionId session)))
                                "fork keeps summary and pending input"

                            lookup fork

                            Expect.equal
                                (File.ReadAllText(Path.Combine(store.SessionDirectory(SessionId fork), relative)))
                                "original saved Skill"
                                "saved pointer resolves inside fork"

                            let (MessageId copied) = (List.last forkPath).id

                            let! rewound =
                                client.Ask(Request.Control("rewind", ControlRequest.Rewind(fork, copied)))

                            acceptedOf rewound |> ignore
                            checkSummary (Transcript.formatBody (store.Path(SessionId fork)).Head.body)
                            let! _ = client.Subscribe(Some fork)
                            let! forkSummary = compact fork "fork-compact" None
                            checkSummary forkSummary.text

                            Expect.equal
                                (List.last (store.Path(SessionId session))).body
                                trailing.body
                                "source pending input survives"
                        }))

            testCaseTask "saved tool outcomes page full mixed text across files and UTF-8 boundaries"
            <| fun () ->
                let model = FakeModel()
                model.Reply("ready", [])

                Fixtures.withDirectory "saved-outcome" (fun directory ->
                    backend directory model (fun client workdir ->
                        task {
                            let! _ = client.Subscribe(Some "saved")
                            let! accepted = client.Ask(message "start-saved" "saved" workdir "start")
                            let sid, _, sequence = acceptedOf accepted
                            let! _ = client.Idle(sid, sequence + 1L)
                            use store = Store.Open(Config.storeDirectory directory)
                            let folder = Path.Combine(store.SessionDirectory(SessionId sid), "results")
                            Directory.CreateDirectory folder |> ignore
                            let one = String.replicate 1100 "😀middle"
                            let two = "終わり"
                            File.WriteAllText(Path.Combine(folder, "one.txt"), one)
                            File.WriteAllText(Path.Combine(folder, "two.txt"), two)

                            let call = call "saved-call" "probe" "{}"

                            let assistant = store.Append(SessionId sid, turn "" [ call ], at)

                            let outcome =
                                Outcome.Returned
                                    [
                                        Part.Text "prefix:"
                                        Part.Saved(FileRef "results/one.txt", "peek")
                                        Part.Text ":between:"
                                        Part.Saved(FileRef "results/two.txt", "end peek")
                                        Part.Text ":suffix"
                                    ]

                            store.Append(SessionId sid, MessageBody.Result(call.id, TaskReply.Finished outcome), at)
                            |> ignore

                            let record =
                                RecordId.create (BackendProjection.callKey assistant.message.id call.id)

                            let assembled = Text.StringBuilder()
                            let mutable offset = 0L
                            let mutable complete = false

                            while not complete do
                                let request =
                                    recordTextRequest
                                        ("saved-page-" + string offset)
                                        sid
                                        record
                                        RecordField.Text
                                        offset
                                        31

                                let! slice = askRecordText client request "Expected saved outcome page:"
                                Expect.isGreaterThan slice.range_end offset "each byte window advances"
                                assembled.Append(slice.text) |> ignore
                                offset <- slice.range_end
                                complete <- slice.complete

                            Expect.equal
                                (assembled.ToString())
                                ("prefix:" + one + ":between:" + two + ":suffix")
                                "paging returns actual saved files in part order"
                        }))

            testCaseTask "saved diff survives SQLite projection and pages through RecordText"
            <| fun () ->
                let model = FakeModel()
                let header = "--- /dev/null\n+++ b/new.txt\n@@ -0,0 +1,1200 @@\n"
                let expected = header + String.replicate 1_200 "+😀 new line\n"

                let adapter =
                    { tool "fixture_diff" ToolEffect.ReadOnly (fun _ -> Target.Nothing) with
                        run =
                            fun context _ _ ->
                                let saved = context.save "diff.patch" (Text.Encoding.UTF8.GetBytes expected)

                                Task.FromResult(
                                    ToolResult.ofOutcome (Outcome.Returned [ Part.Diff(header, Some saved) ])
                                )
                    }

                model.Reply("", [ call "diff" adapter.spec.name "{}" ])

                model.Reply("done", [])

                Fixtures.withDirectory "agent-diff" (fun directory ->
                    Fixtures.withDirectory "agent-diff-work" (fun workdir ->
                        backendWith
                            (fun services ->
                                { services with
                                    tools =
                                        Fixtures.fixedToolCatalog
                                            { services.tools.snapshot () with
                                                adapters = adapter :: (services.tools.snapshot ()).adapters
                                            }
                                })
                            directory
                            model
                            (fun client _ ->
                                task {
                                    let! _ = client.Subscribe(Some "diff")
                                    let! accepted = client.Ask(message "send-diff" "diff" workdir "write new.txt")
                                    let session, _, sequence = acceptedOf accepted
                                    let! _ = client.Idle(session, sequence + 1L)
                                    let! entries = historyOf client "history-diff" session

                                    let item =
                                        entries
                                        |> List.find (fun entry ->
                                            entry.toolIdentity = Some(ToolIdentity.ofName adapter.spec.name))

                                    let preview =
                                        item.diff
                                        |> Option.defaultWith (fun () -> failtest "diff preview is missing")

                                    Expect.isFalse preview.complete "projection identifies a saved diff"

                                    let assembled = Text.StringBuilder()
                                    let mutable offset = 0L
                                    let mutable complete = false

                                    while not complete do
                                        let request =
                                            recordTextRequest
                                                ("diff-page-" + string<int64> offset)
                                                session
                                                item.record.Value
                                                RecordField.Diff
                                                offset
                                                4_093

                                        let! slice = askRecordText client request "Expected a diff page, got"
                                        Expect.equal slice.field RecordField.Diff "wire field resolves the patch"

                                        Expect.isGreaterThan
                                            slice.range_end
                                            offset
                                            "each page advances the byte offset"

                                        assembled.Append(slice.text) |> ignore
                                        offset <- slice.range_end
                                        complete <- slice.complete

                                    let patch = assembled.ToString()

                                    Expect.stringStarts
                                        patch
                                        preview.text
                                        "paged content starts with the stored preview"

                                    Expect.stringEnds patch "+😀 new line\n" "patch leads through file end"

                                    Expect.equal patch expected "all UTF-8 bytes survive paging"
                                })))

            testCaseTask "saved record text reads a UTF-8 window and advances over a wide scalar"
            <| fun () ->
                let model = FakeModel()
                model.Reply("ok", [])

                withBackend model (fun client workdir ->
                    task {
                        let path = Path.Combine(workdir, "large.txt")
                        let prefix = String('a', 1_048_576)
                        let utf8 = Text.Encoding.UTF8
                        let text = prefix + "é😀界end"
                        File.WriteAllText(path, text)

                        let request =
                            match message "send" "saved" workdir "read this" with
                            | Request.Message input -> Request.Message { input with attachments = [ path ] }
                            | _ -> failtest "Expected a message request."

                        let! accepted = client.Ask request
                        let sid, input, _ = acceptedOf accepted

                        let request offset maximumBytes =
                            recordTextRequest
                                ("page-" + string<int64> offset)
                                sid
                                (RecordId.create input)
                                (RecordField.part 1)
                                offset
                                maximumBytes

                        let read offset maximumBytes =
                            askRecordText client (request offset maximumBytes) "Expected saved text slice, got"

                        let at = int64 prefix.Length
                        let! slice = read at 4
                        Expect.equal slice.text "é" "page ends before the four-byte scalar"
                        Expect.equal slice.range_end (at + 2L) "UTF-8 byte offset"
                        Expect.equal slice.total_bytes (int64 (utf8.GetByteCount text)) "total is the file size"
                        Expect.isFalse slice.complete "more data is available"

                        let! slice = read (at + 2L) 4
                        Expect.equal slice.text "😀" "the minimum window fits one whole scalar"
                        Expect.equal slice.range_end (at + 6L) "four bytes were consumed"

                        let! broken = client.Ask(request (at + 3L) 16)
                        Expect.stringContains (problemOf broken) "character boundary" "offset inside scalar is invalid"

                        let! slice = read (at + 6L) 16
                        Expect.equal slice.text "界end" "last page"
                        Expect.isTrue slice.complete "last page reaches EOF"
                    })

            testCaseTask "TUI management requests round trip through the host"
            <| fun () ->
                let model = FakeModel()
                model.Reply("hello back", [])

                withBackend model (fun client workdir ->
                    task {
                        let mutable state = ClientState.create workdir "main"

                        let act action =
                            let next, effects = ClientTransition.update 0L (ClientEvent.Act action) state
                            state <- next

                            effects
                            |> List.choose (function
                                | ClientEffect.Send request -> Some request
                                | _ -> None)

                        let detail action = act (ClientAction.Detail action)

                        let receive notification =
                            let next, _ = ClientTransition.update 0L (ClientEvent.Received notification) state
                            state <- next

                        let roundTrip requests =
                            task {
                                let! reply = client.Ask(List.exactlyOne requests)
                                receive reply
                                return reply
                            }

                        let field key value =
                            let effects =
                                act (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.Detail key, value)))

                            Expect.isEmpty effects "editing stays local"

                        let! loaded = act (ClientAction.OpenPanel PanelKind.Settings) |> roundTrip

                        match loaded with
                        | ServerFrame.Reply(_, HostReply.Settings _) -> ()
                        | other -> failtestf "Expected settings snapshot, got %O" other

                        Expect.isEmpty (detail (DetailAction.Open SettingsDetail.Shell)) "shell form opens locally"
                        field ConfigFieldId.ShellPassEnv "VALID_NAME\ninvalid-name"
                        let! rejected = detail DetailAction.Save |> roundTrip
                        let error = problemOf rejected

                        Expect.equal
                            state.panel.Value.notice
                            (Some(PanelNotice.Attention error))
                            "host validator error remains inline"

                        Expect.equal
                            (DetailForms.read state.panel.Value ConfigFieldId.ShellPassEnv)
                            "VALID_NAME\ninvalid-name"
                            "host error preserves edit"

                        field ConfigFieldId.ShellPassEnv "VALID_NAME"
                        let! saved = detail DetailAction.Save |> roundTrip

                        match saved with
                        | ServerFrame.Reply(_, HostReply.Settings(settings)) ->
                            Expect.equal
                                (settings.config.shell |> Option.bind _.pass_env)
                                (Some [ "VALID_NAME" ])
                                "corrected whitelist saved by the host"
                        | other -> failtestf "Expected versioned update success, got %O" other

                        Expect.equal state.panel.Value.name PanelKind.Settings "successful update returns to Config"

                        let! listed = act (ClientAction.OpenPanel PanelKind.Profiles) |> roundTrip

                        match listed with
                        | ServerFrame.Reply(_, HostReply.Profile(ProfileReply.Listed [])) -> ()
                        | other -> failtestf "Expected empty profiles, got %O" other

                        Expect.isEmpty (detail DetailAction.NewProfile) "new form opens locally"
                        field (ConfigFieldId.Profile ProfileField.Name) "Invalid Name"
                        Expect.isEmpty (detail DetailAction.Save) "invalid name is rejected before sending"

                        Expect.stringContains
                            state.panel.Value.notice.Value.text
                            "lowercase ASCII"
                            "inline validation explains the name rule"

                        field (ConfigFieldId.Profile ProfileField.Name) "reviewer"
                        field (ConfigFieldId.Profile ProfileField.DisplayName) "Reviewer"
                        field (ConfigFieldId.Profile ProfileField.SystemPrompt) "One line\nAnother line"
                        field (ConfigFieldId.ProfileTools ToolSelectionField.Mode) "list"
                        field (ConfigFieldId.Profile ProfileField.PermissionMode) "bypass"
                        field (ConfigFieldId.Profile ProfileField.Escalation) "ask"
                        field (ConfigFieldId.Profile ProfileField.RawPrompt) "true"
                        let! saved = detail DetailAction.Save |> roundTrip

                        let profile =
                            match saved with
                            | ServerFrame.Reply(_, HostReply.Profile(ProfileReply.Saved profile)) -> profile
                            | other -> failtestf "Expected saved profile, got %O" other

                        Expect.equal
                            profile.system_prompt
                            "One line\nAnother line"
                            "profile preserves prompt line breaks"

                        Expect.equal profile.tools (Some []) "chat-only tools round trip"

                        act ClientAction.ClosePanel |> ignore
                        let! loaded = detail (DetailAction.OpenProfile "reviewer") |> roundTrip

                        match loaded with
                        | ServerFrame.Reply(_, HostReply.Profile(ProfileReply.Found existing)) ->
                            Expect.equal existing profile "Get reloads the saved profile"
                        | other -> failtestf "Expected profile Get, got %O" other

                        field (ConfigFieldId.Profile ProfileField.DisplayName) "Updated Reviewer"
                        let! _ = detail DetailAction.Save |> roundTrip
                        let! _ = detail (DetailAction.StartProfile false) |> roundTrip
                        Expect.isNone state.panel "Start Session returns to the composer"

                        Expect.equal
                            (ClientState.conversation state).setup.profile
                            (Some "reviewer")
                            "new draft uses the role"

                        let! _ = client.Subscribe(Some state.selected)
                        act (ClientAction.InsertComposerText "hello") |> ignore
                        let! accepted = act ClientAction.ComposerEnter |> roundTrip
                        let session, _, sequence = acceptedOf accepted
                        let! idle = client.Idle(session, sequence + 1L)
                        receive (ServerFrame.Event(HostEvent.Session idle))
                        Expect.equal idle.profile (Some "reviewer") "host binds the role on first message"
                        Expect.equal idle.title (Some "Updated Reviewer") "uses the edited display name"
                        Expect.isEmpty idle.binding.tools "chat-only profile disables tools"

                        Expect.equal
                            (idle.binding.permission_mode, idle.binding.escalation)
                            (PermissionMode.Bypass, EscalationPolicy.Ask)
                            "profile permissions apply"

                        let! status = act (ClientAction.OpenPanel PanelKind.Status) |> roundTrip

                        match status with
                        | ServerFrame.Reply(_, HostReply.HostStatus(status)) ->
                            Expect.exists
                                status.sessions
                                (fun row -> row.session = session)
                                "host status shows the live Session"

                            match state.panel |> Option.map _.state with
                            | Some(PanelPage.Status local) ->
                                Expect.equal local.snapshot (Some status) "TUI retains the host reply"
                            | _ -> failtest "the Status page is missing"
                        | other -> failtestf "Expected host status, got %O" other

                        let! _ = act (ClientAction.OpenPanel PanelKind.Profiles) |> roundTrip
                        let! _ = detail (DetailAction.OpenProfile "reviewer") |> roundTrip
                        Expect.isEmpty (detail DetailAction.ConfirmProfileDelete) "confirmation sends nothing"
                        let! deleted = detail DetailAction.DeleteProfile |> roundTrip

                        match deleted with
                        | ServerFrame.Reply(_, HostReply.Profile(ProfileReply.Deleted "reviewer")) ->
                            Expect.equal
                                state.panel.Value.state
                                (PanelPage.Profiles(ProfilesModel.Create []))
                                "profile disappears from its parent list on success"
                        | other -> failtestf "Expected profile deletion, got %O" other

                        let workspace = act (ClientAction.OpenPanel PanelKind.Hub)
                        Expect.hasLength workspace 2 "Hub requests both groups"

                        for effect in workspace do
                            let! _ = roundTrip [ effect ]
                            ()

                        Expect.isEmpty
                            (detail (DetailAction.ConfirmSessionDelete session))
                            "session deletion waits for confirmation"

                        let! deleted = detail DetailAction.AcceptHubConfirmation |> roundTrip

                        match deleted with
                        | ServerFrame.Reply(_, HostReply.Deleted(id, 1)) ->
                            Expect.equal id session "host deleted the selected Session"
                        | other -> failtestf "Expected Session deletion, got %O" other

                        Expect.isNone
                            (ClientState.conversation state).session
                            "deleted selection falls back to a draft"

                        Expect.isFalse
                            (state.sessions.entries.ContainsKey session)
                            "deletion clears the cached snapshot"
                    })

            testCaseTask "a message streams, replies, and reads back as history"
            <| fun () ->
                let model = FakeModel()
                model.Reply("hello back", [])

                withBackend model (fun client workdir ->
                    task {
                        let! _ = client.Subscribe(Some "main")
                        let! response = client.Ask(message "m1" "main" workdir "hello")
                        let session, input, sequence = acceptedOf response
                        let! idle = client.Idle(session, sequence + 1L)
                        Expect.equal idle.selector "main" "the snapshot keeps the selector"
                        Expect.equal (WorkspaceSnapshot.directory idle.workspace |> Option.get) workdir "binding"

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Delta(s, _, false, "streamed")) when s = session ->
                                    Some()
                                | _ -> None),
                                "delta"
                            )

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Message record) when
                                    record.session = session
                                    && (match record.body with
                                        | MessageContent.Assistant _ -> true
                                        | _ -> false)
                                    ->
                                    Some()
                                | _ -> None),
                                "the model turn is stored"
                            )

                        let! entries = historyOf client "h1" session

                        Expect.equal
                            (entries |> List.map (fun item -> item.kind, item.text))
                            [ ItemKind.User, "hello"; ItemKind.Assistant, "hello back" ]
                            "history"

                        Expect.equal entries[0].id ("input:" + input) "the accepted input and its record share an item"
                    })

            testCaseTask "one host freezes existing profiles and reads the latest configuration for new sessions"
            <| fun () ->
                Fixtures.withDirectory "agent-backend-snapshot" (fun directory ->
                    task {
                        Galatea.App.Common.AgentDirectory.initialize directory
                        let path = Path.Combine(directory, "config.json")

                        let initial =
                            """{"providers":{"openai":{"kind":"openai","key_env":"OLD_KEY"}},"model":{"provider":"openai","model":"first","reasoning_effort":"low","context_window":32000,"max_tokens":2000}}"""

                        let updated =
                            """{"providers":{"openai-compat":{"kind":"openai-compat","key_env":"NEW_KEY"}},"model":{"provider":"openai-compat","model":"second","reasoning_effort":"high","context_window":64000,"max_tokens":4000},"permissions":{"mode":"default","escalation":"ask"}}"""

                        File.WriteAllText(path, initial)
                        let model = FakeModel()
                        model.Reply("old session", [])
                        model.Reply("new session", [])
                        model.Reply("still usable", [])
                        let mutable subjects = None

                        do!
                            backend directory model (fun client workdir ->
                                task {
                                    let! first = client.Ask(message "m1" "old" workdir "initial")
                                    let old, _, _ = acceptedOf first
                                    File.WriteAllText(path, updated)
                                    let! second = client.Ask(message "m2" "new" workdir "new")
                                    let fresh, _, _ = acceptedOf second
                                    File.WriteAllText(path, "{")
                                    let! invalid = client.Ask(message "m3" "invalid" workdir "invalid")

                                    Expect.stringContains
                                        (problemOf invalid)
                                        "Cannot load configuration"
                                        "invalid latest config refuses new sessions"

                                    let! existing = client.Ask(toSession "m4" old "existing")
                                    acceptedOf existing |> ignore
                                    subjects <- Some(old, fresh)
                                })

                        let old, fresh = subjects.Value
                        use store = Store.Open(Config.storeDirectory directory)
                        let previous = (store.Session(SessionId old)).Value.settings
                        let next = (store.Session(SessionId fresh)).Value.settings

                        let profile settings =
                            (Config.ModelBindings().Read settings |> Result.defaultWith failtest).Value

                        Expect.equal
                            (previous.model, previous.effort, previous.mode, previous.escalation)
                            ("first", Some "low", PermissionMode.Default, EscalationPolicy.Auto)
                            "the old binding is persisted"

                        Expect.equal
                            (next.model, next.effort, next.mode, next.escalation)
                            ("second", Some "high", PermissionMode.Default, EscalationPolicy.Ask)
                            "the new binding uses current defaults"

                        Expect.equal
                            ((profile previous).contextWindow, (profile previous).keyEnvironment)
                            (32000L, Some "OLD_KEY")
                            "the old provider profile is frozen"

                        Expect.equal
                            ((profile next).contextWindow, (profile next).keyEnvironment)
                            (64000L, Some "NEW_KEY")
                            "the new provider profile persists across reopening"
                    })

            testCaseTask "settings reroutes Auto review on an existing Session and bind switches providers"
            <| fun () ->
                Fixtures.withDirectory "agent-backend-review" (fun directory ->
                    task {
                        let path = Path.Combine(directory, "config.json")

                        File.WriteAllText(
                            path,
                            """{"providers":{"main":{"kind":"openai","key_env":"MAIN_KEY"},"small":{"kind":"anthropic","key_env":"SMALL_KEY"}},
                              "model":{"provider":"main","model":"main-v1","reasoning_effort":"low"}}"""
                        )

                        let model = FakeModel()
                        let thinking = ConcurrentQueue<ModelThinking>()

                        let recordThinking (services: Services) =
                            { services with
                                model =
                                    fun mode settings ->
                                        thinking.Enqueue mode
                                        services.model mode settings
                            }

                        let call = call "external" "run" "fixture"

                        let reply reviewed =
                            model.Reply("call the adapter", [ call ])

                            if reviewed then
                                model.Reply("ALLOW", [])

                            model.Reply("complete", [])

                        do!
                            backendWith recordThinking directory model (fun client workdir ->
                                task {
                                    model.Reply("initial", [])
                                    let! _ = client.Subscribe(Some "main")
                                    let! first = client.Ask(message "first" "main" workdir "initial")
                                    let session, _, sequence = acceptedOf first
                                    let! _ = client.Idle(session, sequence + 1L)
                                    let! settings = askSettings client "get" (SettingsRequest.Get None)
                                    let version = settings.version

                                    let classifier =
                                        {
                                            provider = "small"
                                            model = "review-v1"
                                            reasoning_summary = None
                                            max_tokens = Some 512L
                                            context_window = Some 4096L
                                            reasoning_effort = Some "medium"
                                        }

                                    let guidance =
                                        { PermissionsDto.empty with
                                            classifier_environment =
                                                Some [ "  The adapter targets a local fixture.  " ]
                                            classifier_allow = Some [ "Allow the requested fixture check." ]
                                            classifier_block = Some [ "Block inspection across fixture boundaries." ]
                                        }

                                    let! configured =
                                        askSettings
                                            client
                                            "small"
                                            (SettingsRequest.Update(
                                                version,
                                                [
                                                    ConfigurationSection.ClassifierModel(Some classifier)
                                                    ConfigurationSection.Permissions(Some guidance)
                                                ]
                                            ))

                                    Expect.isFalse configured.restart_required "classifier is live"

                                    reply true
                                    let! reviewed = client.Ask(toSession "reviewed" session "Do the action")
                                    let _, _, position = acceptedOf reviewed
                                    let! _ = client.Idle(session, position + 1L)

                                    let review =
                                        model.Requests
                                        |> List.find (fun request -> request.settings.model = "review-v1")

                                    let resolved =
                                        (Config.ModelBindings().Read review.settings |> Result.defaultWith failtest)
                                            .Value

                                    Expect.equal resolved.provider "small" "review resolved across provider dialects"
                                    Expect.equal resolved.maxOutputTokens 512L "review limit"
                                    Expect.equal review.settings.effort (Some "medium") "review effort"
                                    Expect.isEmpty review.tools "review has no tool authority"

                                    Expect.stringContains
                                        review.instructions
                                        "- The adapter targets a local fixture.\n"
                                        "trimmed live environment"

                                    Expect.stringContains
                                        review.instructions
                                        "- Allow the requested fixture check."
                                        "live allow guidance"

                                    Expect.stringContains
                                        review.instructions
                                        "- Block inspection across fixture boundaries."
                                        "live block guidance"

                                    Expect.isFalse
                                        (Seq.contains ModelThinking.Suppressed thinking)
                                        "dedicated model uses configured thinking"

                                    Expect.equal
                                        (List.last model.Requests).settings.model
                                        "main-v1"
                                        "main binding is unchanged"

                                    let! restricted =
                                        askSettings
                                            client
                                            "clear"
                                            (SettingsRequest.Update(
                                                configured.version,
                                                [
                                                    ConfigurationSection.ClassifierModel None
                                                    ConfigurationSection.Permissions(
                                                        Some
                                                            { guidance with
                                                                mode = Some PermissionMode.Default
                                                                escalation = Some EscalationPolicy.Ask
                                                                deny = Some [ "run" ]
                                                            }
                                                    )
                                                ]
                                            ))

                                    reply false
                                    let before = model.Requests.Length
                                    let! denied = client.Ask(toSession "denied" session "Do it again")
                                    let _, _, position = acceptedOf denied
                                    let! idle = client.Idle(session, position + 1L)

                                    Expect.equal
                                        (idle.binding.permission_mode, idle.binding.escalation)
                                        (PermissionMode.Default, EscalationPolicy.Auto)
                                        "old Session retains its permissions"

                                    Expect.equal
                                        (model.Requests.Length - before)
                                        2
                                        "deny rule applies immediately without invoking review"

                                    let! _ =
                                        askSettings
                                            client
                                            "restore"
                                            (SettingsRequest.Update(
                                                restricted.version,
                                                [
                                                    ConfigurationSection.Permissions(
                                                        Some
                                                            { PermissionsDto.empty with
                                                                classifier_environment =
                                                                    Some [ "New fixture environment." ]
                                                            }
                                                    )
                                                ]
                                            ))

                                    reply true
                                    let before = model.Requests.Length
                                    let! fallback = client.Ask(toSession "fallback" session "Do the action again")
                                    let _, _, position = acceptedOf fallback
                                    let! _ = client.Idle(session, position + 1L)
                                    let review = model.Requests[before + 1]
                                    Expect.isEmpty review.tools "fallback still sends a review request"

                                    Expect.stringContains
                                        review.instructions
                                        "- New fixture environment."
                                        "fallback uses current guidance"

                                    Expect.isFalse
                                        (review.instructions.Contains "The adapter targets a local fixture.")
                                        "previous guidance was replaced"

                                    Expect.isFalse
                                        (review.instructions.Contains "Classifier block guidance:")
                                        "cleared block guidance is omitted"

                                    Expect.equal
                                        (thinking |> Seq.filter ((=) ModelThinking.Suppressed) |> Seq.length)
                                        1
                                        "only fallback review suppresses thinking"

                                    Expect.equal
                                        review.settings.model
                                        "main-v1"
                                        "fallback reuses the bound primary model"

                                    Expect.isNone
                                        review.settings.effort
                                        "fallback uses the provider default review effort"

                                    Expect.equal
                                        (Config.ModelBindings().Read review.settings |> Result.defaultWith failtest)
                                            .Value.provider
                                        "main"
                                        "fallback uses bound provider"

                                    let bind =
                                        { BindingRequest.empty with
                                            provider = Some "small"
                                            model = Some "alternate-main"
                                            reasoning_effort = Galatea.Protocol.Change.Clear
                                        }

                                    let! bound =
                                        client.Ask(Request.Control("bind", ControlRequest.Bind(session, bind)))

                                    acceptedOf bound |> ignore
                                    model.Reply("using the alternate provider", [])
                                    let! switched = client.Ask(toSession "switched" session "Hello")
                                    let _, _, position = acceptedOf switched
                                    let! idle = client.Idle(session, position + 1L)

                                    Expect.equal
                                        idle.binding.provider
                                        (Some "small")
                                        "clients can see the active provider"

                                    let resolved =
                                        (Config.ModelBindings().Read (List.last model.Requests).settings
                                         |> Result.defaultWith failtest)
                                            .Value

                                    Expect.equal
                                        (resolved.provider, resolved.model, resolved.keyEnvironment)
                                        ("small", "alternate-main", Some "SMALL_KEY")
                                        "next call resolves the new binding"

                                    File.WriteAllText(
                                        path,
                                        File.ReadAllText(path).Replace("SMALL_KEY", "ROTATED_KEY")
                                    )

                                    let! rebound =
                                        client.Ask(Request.Control("rebind", ControlRequest.Bind(session, bind)))

                                    acceptedOf rebound |> ignore
                                    model.Reply("using the rotated credential reference", [])
                                    let! sent = client.Ask(toSession "rotated" session "Hello again")
                                    let _, _, position = acceptedOf sent
                                    let! _ = client.Idle(session, position + 1L)

                                    let profile =
                                        Config.ModelBindings().Read (List.last model.Requests).settings
                                        |> Result.defaultWith failtest

                                    Expect.equal
                                        profile.Value.keyEnvironment
                                        (Some "ROTATED_KEY")
                                        "same-name bind resolves the edited provider"

                                    let! _ = client.Subscribe(Some "explicit")
                                    model.Reply("explicit provider", [])

                                    let! created =
                                        client.Ask(
                                            Request.Message
                                                {
                                                    id = "explicit"
                                                    target =
                                                        MessageTarget.Selector(
                                                            "explicit",
                                                            { SessionSetup.empty with
                                                                workdir = Some(AbsolutePath.create workdir)
                                                                provider = Some "small"
                                                                model = Some "custom"
                                                            }
                                                        )
                                                    text = "create with another provider"
                                                    attachments = []
                                                    admission = MessageAdmission.Default
                                                    non_interactive = false
                                                    context_only = false
                                                    json_schema = None
                                                    command = None
                                                }
                                        )

                                    let fresh, _, position = acceptedOf created
                                    let! idle = client.Idle(fresh, position + 1L)

                                    Expect.equal
                                        (idle.binding.provider, idle.binding.model)
                                        (Some "small", "custom")
                                        "new Session overrides the global provider without changing its definition"
                                })
                    })

            testCaseTask "Session instructions survive microcompaction, full compaction and host reopening"
            <| fun () ->
                Fixtures.withDirectory "agent-backend-instructions" (fun directory ->
                    task {
                        File.WriteAllText(
                            Path.Combine(directory, "config.json"),
                            """{"providers":{"local":{"kind":"openai","key_env":"FIXTURE_KEY"}},
                              "model":{"provider":"local","model":"fixture","context_window":16000,"max_tokens":1024}}"""
                        )

                        File.WriteAllText(Path.Combine(directory, "AGENTS.md"), "user-instructions-marker")
                        let supplemental = "Only this conversation has these instructions.\n保留完整文字 👋"
                        let model = FakeModel()
                        let mutable sessionId = ""

                        do!
                            backend directory model (fun client workdir ->
                                task {
                                    Directory.CreateDirectory(Path.Combine(workdir, ".git")) |> ignore

                                    File.WriteAllText(
                                        Path.Combine(workdir, "AGENTS.md"),
                                        "project-instructions-marker"
                                    )

                                    let original =
                                        {
                                            id = "new"
                                            target =
                                                MessageTarget.Selector(
                                                    "main",
                                                    { SessionSetup.empty with
                                                        workdir = Some(AbsolutePath.create workdir)
                                                        instructions = Some supplemental
                                                    }
                                                )
                                            text = "check history"
                                            admission = MessageAdmission.Default
                                            non_interactive = false
                                            context_only = true
                                            json_schema = None
                                            command = None
                                            attachments = []
                                        }

                                    let! created = client.Ask(Request.Message original)
                                    let session, _, _ = acceptedOf created
                                    sessionId <- session
                                    let! repeated = client.Ask(Request.Message original)
                                    Expect.equal repeated created "redelivery preserves the receipt"

                                    let changedRequest =
                                        { original with
                                            target =
                                                MessageTarget.Selector(
                                                    "main",
                                                    { SessionSetup.empty with
                                                        workdir = Some(AbsolutePath.create workdir)
                                                        instructions = Some "different"
                                                    }
                                                )
                                        }

                                    let! changed = client.Ask(Request.Message changedRequest)

                                    Expect.stringContains
                                        (problemOf changed)
                                        "different content"
                                        "instructions are part of the digest"

                                    let! late = client.Ask(Request.Message { original with id = "late" })

                                    Expect.stringContains
                                        (problemOf late)
                                        "new root selector"
                                        "existing Session refuses replacement"

                                    let! _ = client.Subscribe(Some session)

                                    use store = Store.Open(Config.storeDirectory directory)
                                    let id = SessionId session
                                    let append body = store.Append(id, body, at).message
                                    append (user "seed") |> ignore

                                    append (turn "" [ call "old" "probe" "{}" ]) |> ignore

                                    let old =
                                        append (
                                            MessageBody.Result(
                                                "old",
                                                TaskReply.Finished(toolText (String('a', 90_000)))
                                            )
                                        )

                                    for index in 1..6 do
                                        append (MessageBody.Notice(string<int> index)) |> ignore

                                    model.Reply("microcompacted", [])
                                    let! continued = client.Ask(toSession "continue" session "continue")
                                    let _, _, position = acceptedOf continued
                                    let! _ = client.Idle(session, position + 1L)
                                    let request = List.exactlyOne model.Requests
                                    let cleared = request.messages |> List.find (fun message -> message.id = old.id)

                                    Expect.notEqual
                                        cleared.body
                                        old.body
                                        "microcompaction replaced the large tool result by reference"

                                    Expect.equal
                                        (((store.Log id
                                           |> List.filter (fun stored -> not stored.queued)
                                           |> List.map (fun stored -> stored.message.id, stored.message)
                                           |> Map.ofList))[old.id])
                                        old
                                        "the full tool output remains in SQLite"

                                    Expect.equal
                                        request.settings.instructions
                                        (Some supplemental)
                                        "Session owns the exact text"

                                    let prefix = request.instructions

                                    Expect.stringContains
                                        prefix
                                        supplemental
                                        "instructions are rendered in the prefix"

                                    let userPosition =
                                        prefix.IndexOf("user-instructions-marker", StringComparison.Ordinal)

                                    let sessionPosition = prefix.IndexOf(supplemental, StringComparison.Ordinal)

                                    let projectPosition =
                                        prefix.IndexOf("project-instructions-marker", StringComparison.Ordinal)

                                    Expect.isTrue
                                        (userPosition >= 0
                                         && userPosition < sessionPosition
                                         && sessionPosition < projectPosition)
                                        "Session instructions follow the user file and precede project guidance"

                                    Expect.isFalse
                                        (request.messages
                                         |> List.exists (fun message ->
                                             (Transcript.formatBody message.body).Contains supplemental))
                                        "the prefix is separate from message history"

                                    model.Reply("continuation summary", [])

                                    let! compacted =
                                        client.Ask(Request.Control("compact", ControlRequest.Compact(session, None)))

                                    acceptedOf compacted |> ignore

                                    do!
                                        waitUntil
                                            within
                                            (fun _ ->
                                                (store.Log id
                                                 |> List.filter (fun stored -> not stored.queued)
                                                 |> List.map (fun stored -> stored.message.id, stored.message)
                                                 |> Map.ofList)
                                                |> Map.exists (fun _ message ->
                                                    match message.body with
                                                    | MessageBody.Summary text ->
                                                        text.Contains "continuation summary"
                                                    | _ -> false)
                                                |> Task.FromResult)
                                            "the summary is committed"

                                    let summary = List.last model.Requests

                                    Expect.equal
                                        summary.settings.instructions
                                        (Some supplemental)
                                        "full compaction retains the Session text"

                                    model.Reply("after full compaction", [])
                                    let! accepted = client.Ask(toSession "after-full" session "continue again")
                                    let _, _, position = acceptedOf accepted
                                    let! _ = client.Idle(session, position + 1L)

                                    Expect.equal
                                        (List.last model.Requests).instructions
                                        prefix
                                        "compaction keeps the original system prefix"
                                })

                        let reopened = FakeModel()
                        reopened.Reply("after reopening", [])

                        do!
                            backend directory reopened (fun client _ ->
                                task {
                                    let! _ = client.Subscribe(Some sessionId)
                                    let! accepted = client.Ask(toSession "after" sessionId "resume")
                                    let _, _, position = acceptedOf accepted
                                    let! _ = client.Idle(sessionId, position + 1L)
                                    let request = List.exactlyOne reopened.Requests

                                    Expect.equal
                                        request.settings.instructions
                                        (Some supplemental)
                                        "SQLite restores the exact instructions"

                                    Expect.stringContains
                                        request.instructions
                                        supplemental
                                        "reopened host reconstructs the prefix"

                                    Expect.isTrue
                                        (request.messages
                                         |> List.exists (fun message ->
                                             match message.body with
                                             | MessageBody.Summary _ -> true
                                             | _ -> false))
                                        "the reopened host starts from the installed summary"
                                })
                    })

            testCaseTask "redelivering a message with the same request ID stores it once"
            <| fun () ->
                let model = FakeModel()
                model.Reply("once", [])

                withBackend model (fun client workdir ->
                    task {
                        let! _ = client.Subscribe(Some "main")
                        let request = message "same" "main" workdir "hello"
                        let! first = client.Ask request
                        let session, _, sequence = acceptedOf first
                        let! _ = client.Idle(session, sequence + 1L)

                        let original =
                            match request with
                            | Request.Message value -> value
                            | _ -> failtest "expected message"

                        let! rejected =
                            client.Ask(
                                Request.Message
                                    { original with
                                        id = "strict"
                                        target = MessageTarget.Session "main"
                                    }
                            )

                        Expect.stringContains
                            (problemOf rejected)
                            "Session ID"
                            "selector cannot write through a canonical ID"

                        let! second = client.Ask request
                        Expect.equal second first "redelivery returns the original receipt"

                        let! changed = client.Ask(message "same" "main" workdir "changed text")

                        Expect.stringContains
                            (problemOf changed)
                            "different content"
                            "the request ID stays bound to its payload"

                        let! entries = historyOf client "h1" session

                        Expect.equal
                            (entries |> List.filter (fun item -> item.kind = ItemKind.User) |> List.length)
                            1
                            "stored once"
                    })

            testCaseTask "context-only input keeps its receipt and rejects changed payloads"
            <| fun () ->
                withBackend (FakeModel()) (fun client workdir ->
                    task {
                        let submitted =
                            {
                                id = "capture"
                                target =
                                    MessageTarget.Selector(
                                        "main",
                                        { SessionSetup.empty with
                                            workdir = Some(AbsolutePath.create workdir)
                                        }
                                    )
                                text = "命令"
                                attachments = []
                                admission = MessageAdmission.Default
                                non_interactive = false
                                context_only = true
                                json_schema = None
                                command = None
                            }

                        let! receipt = client.Ask(Request.Message submitted)
                        let session, input, sequence = acceptedOf receipt
                        Expect.isGreaterThan sequence 0L "a context-only message has a stored sequence"

                        let! replay = client.Ask(Request.Message submitted)
                        Expect.equal replay receipt "returns the queued receipt"

                        let! changed = client.Ask(Request.Message { submitted with context_only = false })

                        Expect.stringContains
                            (problemOf changed)
                            "different content"
                            "admission mode is part of the payload"

                        let! history =
                            askConversation client "capture-history" session CancellationToken.None

                        let stored = List.exactlyOne history.messages

                        Expect.equal (stored.id, stored.sequence) (input, sequence) "history agrees with the receipt"

                        Expect.isTrue stored.queued "context-only input waits for the next step"
                    })

            testCaseTask "a config file reload exposes unsandboxed to a new Session immediately"
            <| fun () ->
                Fixtures.withDirectory "shell-policy-reload" (fun workdir ->
                    task {
                        let directory = Path.Combine(workdir, "data")
                        AgentDirectory.initialize directory
                        let path = Config.configurationPath directory
                        File.WriteAllText(path, """{"permissions":{"allow_unsandboxed":false}}""")

                        let model = FakeModel()
                        model.Reply("before", [])
                        model.Reply("after", [])
                        let mutable current = None

                        let factory: ServiceFactory =
                            fun root settings cancellation ->
                                task {
                                    current <- Some settings
                                    let! services = Composition.services root settings cancellation

                                    return
                                        services
                                        |> Result.map (fun services ->
                                            { services with
                                                model = fun _ _ -> model.Adapter
                                            })
                                }

                        let! outcome =
                            TestAgentBackend.withClient
                                factory
                                directory
                                (fun connection cancellation ->
                                    task {
                                        let client = Client connection

                                        let shellSchema selector expected =
                                            task {
                                                let! receipt =
                                                    client.Ask(
                                                        message ("input-" + selector) selector workdir "fixture"
                                                    )

                                                acceptedOf receipt |> ignore

                                                do!
                                                    Fixtures.eventually
                                                        5.
                                                        "model receives the new Session tools"
                                                        (fun () -> model.Requests.Length = expected)

                                                return
                                                    model.Requests
                                                    |> List.last
                                                    |> _.tools
                                                    |> List.find (fun tool -> tool.name = "shell")
                                                    |> _.schema
                                            }

                                        let! before = shellSchema "before" 1
                                        Expect.isFalse (before.Contains "unsandboxed") "disabled at startup"

                                        File.WriteAllText(path, """{"permissions":{"allow_unsandboxed":true}}""")
                                        (Option.get current).Reload() |> Result.defaultWith failtest |> ignore

                                        let! after = shellSchema "after" 2
                                        let schema = JsonElement.Parse after

                                        Expect.isTrue
                                            (schema.GetProperty("properties").TryGetProperty("unsandboxed") |> fst)
                                            "schema exposes the reloaded policy"

                                        cancellation.ThrowIfCancellationRequested()
                                        return Ok()
                                    })
                                CancellationToken.None

                        outcome |> Result.defaultWith failtest
                    })

            testCaseTask "the draft catalog reuses the root tools and profile without creating a Session"
            <| fun () ->
                let model = FakeModel()

                let adapter (name: string) source =
                    { tool name ToolEffect.ReadOnly (fun _ -> Target.Path "/ignored") with
                        source = source
                        run = fun _ _ _ -> failtest "Catalog lookup must not execute a tool."
                    }

                let configure (services: Services) =
                    let snapshot = (services.tools.snapshot ())

                    let adapters =
                        [
                            adapter "files_lookup" (ToolSource.External("files", "MCP (files)"))
                            adapter "skill" (ToolSource.Local "Galatea")
                        ]

                    { services with
                        tools =
                            Fixtures.fixedToolCatalog
                                { snapshot with
                                    adapters = adapters @ snapshot.adapters
                                }
                    }

                Fixtures.withDirectory "draft-tool-catalog" (fun directory ->
                    backendWith configure directory model (fun client _ ->
                        task {
                            let query =
                                {
                                    session_id = None
                                    profile = None
                                    query = ""
                                    cursor = None
                                    page_size = 30
                                }

                            let request id query =
                                Request.Settings(
                                    id,
                                    SettingsRequest.Capabilities(
                                        CapabilityQuery.create query |> Result.defaultWith failtest
                                    )
                                )

                            let page =
                                function
                                | ServerFrame.Reply(_, HostReply.Capabilities(page)) -> page
                                | other -> failtestf "expected catalog page: %O" other

                            let! first = client.Ask(request "catalog" query)
                            let catalog = page first
                            Expect.isNone catalog.session_id "draft response stays sessionless"
                            let entries = catalog.entries |> List.map _.name
                            Expect.contains entries "ask_user" "core tools are present"
                            Expect.contains entries "agent_spawn" "root drafts can delegate"
                            Expect.contains entries "agent_send" "root drafts can message children"
                            Expect.contains entries "files_lookup" "mounted tools are present"
                            Expect.contains entries "skill" "the Skill loader is present"

                            Expect.sequenceEqual
                                catalog.inherited_tools.Value
                                entries
                                "default selection is the root catalog"

                            let profile =
                                {
                                    name = "reviewer"
                                    display_name = None
                                    provider = None
                                    model = None
                                    reasoning_effort = None
                                    permission_mode = Some PermissionMode.Plan
                                    escalation = None
                                    tools = Some [ "files_lookup"; "skill" ]
                                    raw_prompt = None
                                    system_prompt = "Review changes."
                                }

                            let! saved = client.Ask(Request.Profile("save", ProfileRequest.Save profile))

                            Expect.equal
                                saved
                                (ServerFrame.Reply("save", HostReply.Profile(ProfileReply.Saved profile)))
                                "profile is saved"

                            let! reply =
                                client.Ask(
                                    request
                                        "profile-catalog"
                                        { query with
                                            profile = Some profile.name
                                            page_size = 1
                                        }
                                )

                            let projected = page reply

                            Expect.equal
                                projected.inherited_tools
                                profile.tools
                                "the full profile selection is present on a short page"

                            Expect.isSome projected.cursor "the complete root catalog remains pageable"

                            let! filtered =
                                client.Ask(
                                    request
                                        "source"
                                        { query with
                                            profile = Some profile.name
                                            query = "MCP · FILES"
                                        }
                                )

                            let tool = (page filtered).entries |> List.exactlyOne
                            Expect.equal tool.name "files_lookup" "source search uses the displayed label"
                            Expect.isTrue tool.selected "profile marks the tool selected"

                            let! missing =
                                client.Ask(
                                    request
                                        "unknown-session"
                                        { query with
                                            session_id = Some "missing"
                                        }
                                )

                            problemOf missing |> ignore

                            let! unknownProfile =
                                client.Ask(request "unknown-profile" { query with profile = Some "missing" })

                            problemOf unknownProfile |> ignore
                            Expect.isEmpty model.Requests "no model request was made"
                            use store = Store.Open(Config.storeDirectory directory)
                            Expect.isEmpty (store.OpenRootSessions()) "no Session was created"
                        }))

            testCaseTask "the tools page describes configured adapters and core tools"
            <| fun () ->
                let model = FakeModel()
                model.Reply("ready", [])

                withBackend model (fun client workdir ->
                    task {
                        let! received = client.Ask(message "catalog-input" "main" workdir "hello")
                        let session, _, _ = acceptedOf received

                        let! reply =
                            client.Ask(
                                Request.Settings(
                                    "catalog",
                                    SettingsRequest.Capabilities(
                                        CapabilityQuery.create
                                            {
                                                session_id = Some session
                                                profile = None
                                                query = ""
                                                cursor = None
                                                page_size = 20
                                            }
                                        |> Result.defaultWith (invalidArg "query")
                                    )
                                )
                            )

                        match reply with
                        | ServerFrame.Reply(_, HostReply.Capabilities(page)) ->
                            let tool name =
                                page.entries |> List.find (fun entry -> entry.name = name)

                            let probe = tool "probe"
                            Expect.equal probe.description "probe" "description from the configured adapter"
                            Expect.equal probe.source "Test adapter" "source from the configured adapter"
                            let spec = Host.BuiltInTools |> List.find (fun spec -> spec.name = "ask_user")
                            let builtin = tool spec.name
                            Expect.equal builtin.description spec.description "description from the core definition"
                            Expect.equal builtin.source "Galatea" "built-in source"
                            Expect.isTrue builtin.selected "initial binding includes built-ins"
                        | other -> failtestf "expected tools, got %O" other
                    })

            testCaseTask "agent_manage bind_model exposes only the provider name from the frozen providerProfile"
            <| fun () ->
                Fixtures.withDirectory "agent-bind-provider" (fun directory ->
                    task {
                        AgentDirectory.initialize directory
                        let workdir = Directory.CreateDirectory(Path.Combine(directory, "work")).FullName
                        let keyPath = Path.Combine(directory, "private-key")
                        let authPath = Path.Combine(directory, "private-auth")
                        let endpoint = "https://fixture.invalid/v1"
                        let environment = "PRIVATE_FIXTURE_KEY"

                        let provider kind fields =
                            TestJson.objectValue (("kind", box kind) :: fields) |> box

                        let providers =
                            TestJson.objectValue
                                [
                                    "file", provider "openai" [ "key_file", box keyPath; "base_url", box endpoint ]
                                    "environment", provider "openai" [ "key_env", box environment ]
                                    "subscription", provider "chatgpt" [ "auth_file", box authPath ]
                                ]

                        let config = TestJson.objectValue [ "providers", box providers ]

                        File.WriteAllText(Path.Combine(directory, "config.json"), TestJson.text config)

                        let rootId, childId =
                            use store = Store.Open(Config.storeDirectory directory)

                            let bound =
                                { settings with
                                    workspace = Workspace.Dir(workdir, WorkspaceAccess.ReadWrite)
                                    mode = PermissionMode.Default
                                    escalation = EscalationPolicy.Auto
                                    tools = Set.singleton BuiltInTool.AgentManage
                                }

                            let create parent =
                                store.CreateSession(bound, Fixtures.lineageFor store parent None, None, at)
                                |> Result.defaultWith failtest

                            let root = create None
                            let child = create (Some root.id)
                            let text (SessionId id) = id
                            text root.id, text child.id

                        let model = FakeModel()
                        let providers = [ "file"; "environment"; "subscription" ]

                        let calls =
                            providers
                            |> List.map (fun name ->
                                {
                                    id = name
                                    name = BuiltInTool.AgentManage
                                    arguments =
                                        TestJson.objectValue
                                            [
                                                "action", box "bind_model"
                                                "session", box childId
                                                "provider", box name
                                                "model", box "bound-model"
                                            ]
                                        |> TestJson.text
                                })

                        model.Reply("bind the child", calls)
                        model.Reply("done", [])

                        do!
                            backend directory model (fun client _ ->
                                task {
                                    let! _ = client.Subscribe(Some rootId)
                                    let! accepted = client.Ask(toSession "bind-child" rootId "Bind the child.")
                                    let _, _, position = acceptedOf accepted
                                    let! _ = client.Idle(rootId, position + 1L)
                                    Expect.hasLength model.Requests 2 "the model received the three tool results"

                                    let results =
                                        (List.last model.Requests).messages
                                        |> List.choose (fun message ->
                                            match message.body with
                                            | MessageBody.Result(call, reply) -> Some(call, reply)
                                            | _ -> None)

                                    Expect.hasLength results providers.Length "all three bindings succeeded"

                                    for provider, reply in results do
                                        let json =
                                            match reply with
                                            | TaskReply.Finished(Outcome.Returned [ Part.Text json ]) -> json
                                            | _ -> failtestf "Binding %s failed: %O" provider reply

                                        use result = JsonDocument.Parse json
                                        let fields = result.RootElement

                                        Expect.equal
                                            (fields.GetProperty("provider").GetString())
                                            provider
                                            "provider is the configured name"

                                        Expect.sequenceEqual
                                            (fields.EnumerateObject() |> Seq.map _.Name |> Seq.sort)
                                            [ "model"; "provider"; "reasoning_effort"; "session_id" ]
                                            "the tool reports only binding fields"

                                        for hidden in
                                            [
                                                "key_file"
                                                "key_env"
                                                "auth_file"
                                                "base_url"
                                                keyPath
                                                authPath
                                                endpoint
                                                environment
                                            ] do
                                            Expect.isFalse
                                                (json.Contains(hidden, StringComparison.Ordinal))
                                                "the model never sees the frozen provider configuration"
                                })
                    })

            testCaseTask "only Roots can select delegation tools through the client"
            <| fun () ->
                Fixtures.withDirectory "delegation-catalog" (fun directory ->
                    task {
                        Galatea.App.Common.AgentDirectory.initialize directory
                        let workdir = Directory.CreateDirectory(Path.Combine(directory, "work")).FullName

                        let delegation =
                            [ BuiltInTool.AgentSpawn; BuiltInTool.AgentSend; BuiltInTool.AgentManage ]

                        let selected =
                            { settings with
                                workspace = Galatea.Agent.Workspace.Dir(workdir, WorkspaceAccess.ReadWrite)
                                profile = None
                                rawPrompt = false
                                tools = Set.ofList (BuiltInTool.Todo :: delegation)
                            }

                        let root, child =
                            use store = Store.Open(Config.storeDirectory directory)

                            let create parent =
                                store.CreateSession(selected, Fixtures.lineageFor store parent None, None, at)
                                |> Result.defaultWith failtest

                            let root = create None
                            let child = create (Some root.id)
                            let text (SessionId id) = id
                            text root.id, text child.id

                        do!
                            backend directory (FakeModel()) (fun client _ ->
                                task {
                                    let capabilities id session =
                                        task {
                                            match!
                                                client.Ask(
                                                    Request.Settings(
                                                        id,
                                                        SettingsRequest.Capabilities(
                                                            CapabilityQuery.create
                                                                {
                                                                    session_id = Some session
                                                                    profile = None
                                                                    query = ""
                                                                    cursor = None
                                                                    page_size = 30
                                                                }
                                                            |> Result.defaultWith (invalidArg "query")
                                                        )
                                                    )
                                                )
                                            with
                                            | ServerFrame.Reply(_, HostReply.Capabilities(page)) ->
                                                return page.entries
                                            | other -> return failtestf "Expected capabilities, got %O" other
                                        }

                                    let bind id session tools =
                                        client.Ask(
                                            Request.Control(
                                                id,
                                                ControlRequest.Bind(
                                                    session,
                                                    { BindingRequest.empty with
                                                        tools = Some tools
                                                    }
                                                )
                                            )
                                        )

                                    let! childTools = capabilities "child-tools" child
                                    let names = childTools |> List.map _.name
                                    Expect.contains names BuiltInTool.Todo "child catalog retains other built-ins"

                                    for name in delegation do
                                        Expect.isFalse
                                            (List.contains name names)
                                            "private helper catalog excludes delegation"

                                        let! refused = bind ("child-" + name) child [ name ]

                                        Expect.equal
                                            (problemOf refused)
                                            ("Unknown tool: " + name)
                                            "child cannot enable delegation"

                                    let! accepted = bind "root-bind" root delegation
                                    acceptedOf accepted |> ignore
                                    let! rootTools = capabilities "root-tools" root
                                    let selected = rootTools |> List.filter _.selected |> List.map _.name

                                    Expect.sequenceEqual
                                        selected
                                        (List.sort delegation)
                                        "root accepts and selects all delegation tools"
                                })
                    })

            testCaseTask "a command waits for approval and the answer runs it"
            <| fun () ->
                let model = FakeModel()

                model.Reply("running", [ call "c1" "run" "make" ])

                model.Reply("built", [])

                withBackend model (fun client workdir ->
                    task {
                        let! _ = client.Subscribe(Some "main")
                        let! response = client.Ask(message "m1" "main" workdir "build")
                        let session, _, _ = acceptedOf response

                        let! waiting =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Session s) when s.session = session && s.question.IsSome ->
                                    Some s
                                | _ -> None),
                                "a permission prompt"
                            )

                        let question = waiting.question.Value
                        Expect.equal waiting.state SessionRunState.Waiting "waiting for the user"
                        Expect.equal question.options [ "Deny"; "Approve once"; "Always allow" ] "approval choices"
                        Expect.stringContains question.text ("Working directory: " + workdir) "the Session's directory"
                        Expect.stringContains question.text "Always allow adds: run" "the rule is named"

                        let! blocked =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Task task) when
                                    task.session = session && task.state = TaskRunState.Waiting
                                    ->
                                    Some task
                                | _ -> None),
                                "the waiting task"
                            )

                        Expect.equal blocked.name "run" "the waiting task is the call that needs approval"

                        let! typo =
                            client.Ask(Request.Answer("invalid", session, question.id, "Approve eventually"))

                        match typo with
                        | ServerFrame.Problem problem ->
                            Expect.equal problem.text "Unrecognized permission answer." "a typo leaves the prompt open"
                        | reply -> failtestf "Expected a refusal, got %O" reply

                        let! answered =
                            client.Ask(Request.Answer("a1", session, question.id, "Approve once"))

                        acceptedOf answered |> ignore

                        do!
                            waitUntil
                                within
                                (fun token ->
                                    task {
                                        let! entries = readHistory client (Guid.NewGuid().ToString "N") session token

                                        return
                                            entries
                                            |> List.exists (fun item ->
                                                item.kind = ItemKind.Tool && item.state = ItemState.Returned)
                                    })
                                "the approved command returns"

                        let! entries = historyOf client "h-final" session
                        let tool = entries |> List.find (fun item -> item.kind = ItemKind.Tool)
                        Expect.equal tool.text "run make" "the tool result"
                    })

            testCaseTask "ask_user shows its question and the answer reaches the model"
            <| fun () ->
                let model = FakeModel()

                model.Reply(
                    "asking",
                    [
                        call "q1" "ask_user" """{"question":"Which target?","options":["debug","release"]}"""
                    ]
                )

                model.Reply("building release", [])

                withBackend model (fun client workdir ->
                    task {
                        let! _ = client.Subscribe(Some "main")
                        let! response = client.Ask(message "m1" "main" workdir "build it")
                        let session, _, _ = acceptedOf response

                        let! waiting =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Session s) when s.session = session && s.question.IsSome ->
                                    Some s
                                | _ -> None),
                                "a question"
                            )

                        let question = waiting.question.Value
                        Expect.equal question.text "Which target?" "the model's question"
                        Expect.equal question.options [ "debug"; "release" ] "the model's options"
                        Expect.equal waiting.state SessionRunState.Waiting "waiting for the user"

                        let! answered = client.Ask(Request.Answer("a1", session, question.id, "release"))
                        acceptedOf answered |> ignore

                        do!
                            waitUntil
                                within
                                (fun token ->
                                    task {
                                        let! entries = readHistory client (Guid.NewGuid().ToString "N") session token

                                        return entries |> List.exists (fun item -> item.text = "building release")
                                    })
                                "the model continues after the answer"
                    })

            testCaseTask "always allow saves a rule and the same command later runs without a prompt"
            <| fun () ->
                let model = FakeModel()

                let make = [ call "c1" "run" "make" ]

                model.Reply("running", make)
                model.Reply("built", [])
                model.Reply("running again", [ { make.Head with id = "c2" } ])
                model.Reply("built again", [])

                Fixtures.withDirectory "agent-backend-always" (fun directory ->
                    backend directory model (fun client workdir ->
                        task {
                            let! _ = client.Subscribe(Some "main")
                            let! response = client.Ask(message "m1" "main" workdir "build")
                            let session, _, _ = acceptedOf response

                            let! waiting =
                                client.WaitFor(
                                    (function
                                    | ServerFrame.Event(HostEvent.Session s) when
                                        s.session = session && s.question.IsSome
                                        ->
                                        Some s
                                    | _ -> None),
                                    "a permission prompt"
                                )

                            let! answered =
                                client.Ask(Request.Answer("a1", session, waiting.question.Value.id, "Always allow"))

                            acceptedOf answered |> ignore

                            let config = File.ReadAllText(Path.Combine(directory, "config.json"))
                            Expect.stringContains config "\"run\"" "the rule is saved in the user configuration"

                            let returned count =
                                waitUntil
                                    within
                                    (fun token ->
                                        task {
                                            let! entries =
                                                readHistory client (Guid.NewGuid().ToString "N") session token

                                            return
                                                (entries
                                                 |> List.filter (fun item ->
                                                     item.kind = ItemKind.Tool && item.state = ItemState.Returned)
                                                 |> List.length)
                                                >= count
                                        })
                                    "the command returns"

                            do! returned 1
                            let! second = client.Ask(toSession "m2" session "build again")
                            acceptedOf second |> ignore
                            // Nothing answers a second prompt, so the second result proves the saved rule allowed it.
                            do! returned 2
                        }))

            testCaseTask "a pending approval blocks rebinding the working directory"
            <| fun () ->
                let model = FakeModel()

                model.Reply("running", [ call "c1" "run" "make" ])

                model.Reply("built", [])

                let executedIn = tcs<string>()

                let run =
                    { tool "run" ToolEffect.HostOrExternal (fun _ -> Target.Nothing) with
                        target = fun scope _ -> Ok(Target.Path(Path.Combine(scope.directory.Value, "run")))
                        run =
                            fun ctx _ _ ->
                                executedIn.SetResult ctx.directory.Value
                                Task.FromResult(ToolResult.ofOutcome (Outcome.Returned []))
                    }

                Fixtures.withDirectory "agent-backend-reviewed-directory" (fun directory ->
                    backendWith
                        (fun services ->
                            { services with
                                tools =
                                    Fixtures.fixedToolCatalog
                                        { services.tools.snapshot () with
                                            adapters = [ run ]
                                        }
                            })
                        directory
                        model
                        (fun client workdir ->
                            task {
                                let alternate =
                                    Directory.CreateDirectory(Path.Combine(workdir, "alternate")).FullName

                                let! _ = client.Subscribe(Some "main")
                                let! response = client.Ask(message "m1" "main" workdir "build")
                                let session, _, _ = acceptedOf response

                                let! prompt =
                                    client.WaitFor(
                                        (function
                                        | ServerFrame.Event(HostEvent.Session s) when s.session = session ->
                                            s.question
                                        | _ -> None),
                                        "a permission prompt"
                                    )

                                let bind id =
                                    client.Ask(
                                        Request.Control(
                                            id,
                                            ControlRequest.Bind(
                                                session,
                                                { BindingRequest.empty with
                                                    workdir = Some(AbsolutePath.create alternate)
                                                }
                                            )
                                        )
                                    )

                                let! refused = bind "b1"

                                Expect.stringContains
                                    (problemOf refused)
                                    "before changing the working directory"
                                    "rebind is refused"

                                let! answered = client.Ask(Request.Answer("a1", session, prompt.id, "Always allow"))
                                acceptedOf answered |> ignore
                                let! actual = executedIn.Task.WaitAsync within
                                Expect.equal actual workdir "approval runs in the directory that was reviewed"

                                let config = File.ReadAllText(Path.Combine(directory, "config.json"))

                                Expect.stringContains
                                    config
                                    ($"run(/{workdir}/run)")
                                    "only the reviewed path rule is saved"

                                let! _ =
                                    client.WaitFor(
                                        (function
                                        | ServerFrame.Event(HostEvent.Message m) when
                                            m.session = session
                                            && m.sequence > 0L
                                            && (match m.body with
                                                | MessageContent.Result("c1", ToolReply.Finished _) -> true
                                                | _ -> false)
                                            ->
                                            Some m
                                        | _ -> None),
                                        "the approved turn result is stored"
                                    )

                                let! rebound = bind "b2"
                                acceptedOf rebound |> ignore
                            }))

            testCaseTask "a delayed receipt cancellation is accepted while the next client turn is running"
            <| fun () ->
                let model = FakeModel()
                model.Reply("created", [])

                let paused text =
                    let entered = tcs<unit>()
                    let release = tcs<unit>()

                    model.ReplyAsync(fun _ token ->
                        task {
                            entered.SetResult()
                            do! release.Task.WaitAsync token

                            return ModelFixture.turn "fake" text [] Usage.zero
                        })

                    entered.Task, release

                let firstEntered, firstRelease = paused "print answer"
                let nextEntered, nextRelease = paused "other answer"

                model.Reply("third answer", [])

                withBackend model (fun client workdir ->
                    task {
                        let! _ = client.Subscribe(Some "main")
                        let! created = client.Ask(message "create" "main" workdir "start")
                        let session, _, position = acceptedOf created
                        let! _ = client.Idle(session, position)

                        let! storeId =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Host hello) -> Some hello.storeId
                                | _ -> None),
                                "store identity"
                            )

                        let scoped id store = { storeId = store; commandId = id }

                        let print =
                            match toSession "print" session "print prompt" with
                            | Request.Message request ->
                                Request.Message
                                    { request with
                                        admission = MessageAdmission.RequireIdle None
                                        command = Some(scoped "stable" storeId)
                                    }
                            | _ -> failtest "expected a message"

                        let! accepted = client.Ask print
                        let _, input, _ = acceptedOf accepted
                        do! firstEntered.WaitAsync within

                        match print with
                        | Request.Message msg ->
                            let! replay = client.Ask(Request.Message { msg with id = "replay" })
                            Expect.equal (acceptedOf replay) (acceptedOf accepted) "same command while busy"

                            let! foreign =
                                client.Ask(
                                    Request.Message
                                        { msg with
                                            id = "foreign"
                                            command = Some(scoped "stable" "another")
                                        }
                                )

                            Expect.stringContains
                                (problemOf foreign)
                                "different store"
                                "identity checked before replay"
                        | _ -> failtest "expected message"

                        let! queued = client.Ask(toSession "other" session "other prompt")
                        let _, otherInput, _ = acceptedOf queued
                        let! third = client.Ask(toSession "third" session "third prompt")
                        let _, thirdInput, _ = acceptedOf third
                        firstRelease.SetResult()

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.TurnFinished(target, receipt)) when
                                    target = session && receipt = input
                                    ->
                                    Some()
                                | _ -> None),
                                "print receipt completed"
                            )

                        do! nextEntered.WaitAsync within

                        let! stale =
                            client.Ask(Request.Control("stale", ControlRequest.Cancel(session, Some input)))

                        let target, _, _ = acceptedOf stale
                        Expect.equal target session "stale cancellation acknowledges the Session"
                        nextRelease.SetResult()

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Message {
                                                                          session = target
                                                                          parent = Some parent
                                                                          body = MessageContent.Assistant(content, _, _)
                                                                      }) when
                                    target = session
                                    && parent = otherInput
                                    && content.parts = [ HistoryPart.Text "other answer" ]
                                    ->
                                    Some()
                                | _ -> None),
                                "the next client's reply survives"
                            )

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.TurnFinished(target, receipt)) when
                                    target = session && receipt = thirdInput
                                    ->
                                    Some()
                                | _ -> None),
                                "third receipt completed"
                            )

                        for key, expected in
                            [
                                RunKey.Command "stable", input
                                RunKey.Input otherInput, otherInput
                                RunKey.Input thirdInput, thirdInput
                            ] do
                            let! reply = client.Ask(Request.Run("lookup-" + expected, RunRequest.Lookup key))

                            match reply with
                            | ServerFrame.Reply(_, HostReply.Run run) ->
                                Expect.equal run.inputId expected "stable receipt"
                                Expect.equal run.attempts 1L "one attempt"

                                match run.status with
                                | RunStatus.Answered _ -> ()
                                | other -> failtestf "unexpected run state %O" other
                            | other -> failtestf "expected run reply %O" other

                        let requests = model.Requests
                        Expect.hasLength requests 4 "no turn is lost or replayed"
                        let later = MessageBody.Input(Source.User, [ Part.Text "other prompt" ])

                        Expect.isFalse
                            (requests[1].messages |> List.exists (fun item -> item.body = later))
                            "isolation"

                        Expect.contains (requests[2].messages |> List.map _.body) later "ordinary handoff"

                        let last = MessageBody.Input(Source.User, [ Part.Text "third prompt" ])

                        Expect.isFalse
                            (requests[2].messages |> List.exists (fun item -> item.body = last))
                            "third input waits"

                        Expect.contains (requests[3].messages |> List.map _.body) last "third input runs on its own"

                        let received = client.Received

                        let completion =
                            List.findIndex ((=) (ServerFrame.Event(HostEvent.TurnFinished(session, input)))) received

                        let next =
                            received
                            |> List.findIndex (function
                                | ServerFrame.Event(HostEvent.Message record) -> record.id = otherInput
                                | _ -> false)

                        Expect.isLessThan completion next "subscribers see completion before the next input"
                    })

            testCaseTask "stop interrupts the step; rename and close update the snapshot"
            <| fun () ->
                let model = FakeModel()
                model.Block()

                withBackend model (fun client workdir ->
                    task {
                        let! _ = client.Subscribe(Some "main")
                        let! response = client.Ask(message "m1" "main" workdir "think long")
                        let session, _, _ = acceptedOf response

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Session s) when
                                    s.session = session && s.state = SessionRunState.Running && s.stepping
                                    ->
                                    Some()
                                | _ -> None),
                                "running"
                            )

                        let! stopped =
                            client.Ask(Request.Control("c1", ControlRequest.Cancel(session, None)))

                        acceptedOf stopped |> ignore

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Message {
                                                                          session = s
                                                                          body = MessageContent.Notice {
                                                                                                           text = "Interrupted."
                                                                                                       }
                                                                      }) when s = session -> Some()
                                | _ -> None),
                                "the interruption notice"
                            )

                        let! _ = client.Idle(session, 0L)

                        let! renamed =
                            client.Ask(
                                Request.Rename(
                                    "r1",
                                    {
                                        session_id = session
                                        title = "Renamed"
                                    }
                                )
                            )

                        Expect.equal renamed (ServerFrame.Reply("r1", HostReply.Renamed(session))) "renamed"

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Session s) when
                                    s.session = session && s.title = Some "Renamed"
                                    ->
                                    Some()
                                | _ -> None),
                                "the title reaches the snapshot"
                            )

                        let! closed = client.Ask(Request.Control("c2", ControlRequest.Close session))
                        acceptedOf closed |> ignore

                        let! _ =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Session s) when
                                    s.session = session && s.state = SessionRunState.Closed
                                    ->
                                    Some()
                                | _ -> None),
                                "closed"
                            )

                        let! refused = client.Ask(toSession "m2" session "more")
                        Expect.equal (problemOf refused) "The Session is closed." "a closed Session refuses input"
                    })

            testCaseTask "cancel interrupts the active or parked turn and rewind stops abandoned background work"
            <| fun () ->
                task {
                    for withQuestion in [ false; true ] do
                        let model = FakeModel()

                        model.Reply(
                            "starting work",
                            [
                                call "slow" "probe" "file"
                                if withQuestion then
                                    call "q" "ask_user" """{"question":"Which target?"}"""
                            ]
                        )

                        model.Block()

                        let started = tcs<CancellationToken>()
                        let ended = tcs<unit>()

                        let configure (services: Services) =
                            { services with
                                tools =
                                    Fixtures.fixedToolCatalog
                                        { services.tools.snapshot () with
                                            adapters =
                                                (services.tools.snapshot ()).adapters
                                                |> List.map (fun tool ->
                                                    if tool.spec.name = "probe" then
                                                        { tool with
                                                            inlineWait = fun _ -> ToolInlineWait.Background
                                                            run =
                                                                fun _ _ cancellation ->
                                                                    task {
                                                                        try
                                                                            started.SetResult cancellation

                                                                            do!
                                                                                Task.Delay(
                                                                                    Timeout.Infinite,
                                                                                    cancellation
                                                                                )

                                                                            return
                                                                                ToolResult.ofOutcome (
                                                                                    Outcome.Returned []
                                                                                )
                                                                        finally
                                                                            ended.SetResult()
                                                                    }
                                                        }
                                                    else
                                                        tool)
                                        }
                            }

                        do!
                            Fixtures.withDirectory "agent-backend-rewind-tasks" (fun directory ->
                                backendWith configure directory model (fun client workdir ->
                                    task {
                                        let! _ = client.Subscribe(Some "main")
                                        let! response = client.Ask(message "m1" "main" workdir "begin")
                                        let session, input, _ = acceptedOf response

                                        let! running =
                                            client.WaitFor(
                                                (function
                                                | ServerFrame.Event(HostEvent.Task task) when
                                                    task.state = TaskRunState.Running
                                                    ->
                                                    Some task
                                                | _ -> None),
                                                "a background task is running"
                                            )

                                        if withQuestion then
                                            let! _ =
                                                client.WaitFor(
                                                    (function
                                                    | ServerFrame.Event(HostEvent.Session s) when
                                                        s.session = session && s.question.IsSome && not s.stepping
                                                        ->
                                                        Some s
                                                    | _ -> None),
                                                    "the question parks the model loop"
                                                )

                                            Expect.equal
                                                model.Requests.Length
                                                1
                                                "a parked question makes no model request"
                                        else
                                            do!
                                                waitUntil
                                                    within
                                                    (fun _ -> Task.FromResult(model.Requests.Length = 2))
                                                    "the follow-up model step starts"

                                        let rewind id cancel =
                                            client.Ask(
                                                Request.Control(id, ControlRequest.Rewind(session, input)),
                                                cancel
                                            )

                                        let! refused = rewind "busy" CancellationToken.None

                                        Expect.equal
                                            (problemOf refused)
                                            "Stop the Session before rewinding it."
                                            "rewind refuses the model step"

                                        let! cancelled =
                                            client.Ask(
                                                Request.Control("cancel", ControlRequest.Cancel(session, None))
                                            )

                                        acceptedOf cancelled |> ignore

                                        let! _ =
                                            client.WaitFor(
                                                (function
                                                | ServerFrame.Event(HostEvent.Message {
                                                                                          body = MessageContent.Notice {
                                                                                                                           text = "Interrupted."
                                                                                                                       }
                                                                                      }) -> Some()
                                                | _ -> None),
                                                "model interruption"
                                            )

                                        let! taskToken = started.Task.WaitAsync within

                                        Expect.isFalse
                                            taskToken.IsCancellationRequested
                                            "cancel leaves the background task alive"

                                        let! _ =
                                            client.WaitFor(
                                                (function
                                                | ServerFrame.Event(HostEvent.Session snapshot) when
                                                    snapshot.session = session
                                                    && snapshot.state = SessionRunState.Running
                                                    && not snapshot.stepping
                                                    && snapshot.question.IsNone
                                                    ->
                                                    Some snapshot
                                                | _ -> None),
                                                "the task remains visible"
                                            )

                                        let! rewound =
                                            task {
                                                let mutable attempt = 0
                                                let mutable response = None

                                                do!
                                                    waitUntil
                                                        within
                                                        (fun token ->
                                                            task {
                                                                attempt <- attempt + 1

                                                                let! reply =
                                                                    rewind (sprintf "rewind-%d" attempt) token

                                                                match reply with
                                                                | ServerFrame.Problem {
                                                                                          text = "Stop the Session before rewinding it."
                                                                                      } -> return false
                                                                | reply ->
                                                                    response <- Some reply
                                                                    return true
                                                            })
                                                        "the interrupted step releases the Session"

                                                return response.Value
                                            }

                                        acceptedOf rewound |> ignore
                                        do! ended.Task.WaitAsync within

                                        let! _ =
                                            client.WaitFor(
                                                (function
                                                | ServerFrame.Event(HostEvent.Task task) when
                                                    task.id = running.id && task.state.settled
                                                    ->
                                                    Some()
                                                | _ -> None),
                                                "the abandoned task settles"
                                            )

                                        let! entries = historyOf client "rewound" session
                                        Expect.isEmpty entries "the abandoned turn and its task report are absent"

                                        if withQuestion then
                                            let! cancelledQuestion =
                                                client.WaitFor(
                                                    (function
                                                    | ServerFrame.Event(HostEvent.Task task) when
                                                        task.name = "ask_user" && task.state.settled
                                                        ->
                                                        Some task
                                                    | _ -> None),
                                                    "the abandoned prompt settles"
                                                )

                                            Expect.equal
                                                (match cancelledQuestion.state with
                                                 | TaskRunState.Done outcome -> outcome.kind
                                                 | _ -> failtest "expected a settled task")
                                                OutcomeKind.Cancelled
                                                "the prompt was cancelled"
                                    }))
                }

            testCaseTask "startup notices reach the attached client"
            <| fun () ->
                let model = FakeModel()
                model.Reply("done", [])


                Fixtures.withDirectory "agent-backend-startup" (fun directory ->
                    backendWith
                        (fun services ->
                            { services with
                                tools =
                                    { services.tools with
                                        getNotices =
                                            fun () ->
                                                [ ""; "Optional MCP tool did not start."; "A Skill did not load." ]
                                    }
                            })
                        directory
                        model
                        (fun client _ ->
                            task {
                                let notice index =
                                    client.WaitFor(
                                        (function
                                        | ServerFrame.Event(HostEvent.StartupNotice(instance, received, text)) when
                                            received = index
                                            ->
                                            Some(instance, text)
                                        | _ -> None),
                                        "startup notice"
                                    )

                                let! _, setup = notice 0
                                let! instance, first = notice 2
                                let! other, second = notice 3
                                Expect.stringContains setup "/config" "first-launch setup is announced"

                                match client.Received.Head with
                                | ServerFrame.Event(HostEvent.Host host) ->
                                    Expect.equal instance host.instance "notices belong to the attached host"
                                | notification -> failtestf "host metadata must arrive first: %O" notification

                                Expect.equal other instance "both notices come from the same host"
                                Expect.equal first "Optional MCP tool did not start." "first notice"
                                Expect.equal second "A Skill did not load." "second notice"
                            }))

            testCaseTask "saved model effort mismatches reach the client before any turn"
            <| fun () ->
                Fixtures.withDirectory "agent-backend-effort-notices" (fun directory ->
                    let config =
                        """{"providers":{"qwen":{"kind":"openai-compat","base_url":"https://dashscope.aliyuncs.com/compatible-mode/v1","key_env":"FIXTURE"},"glm":{"kind":"openai-compat","base_url":"https://open.bigmodel.cn/api/paas/v4","key_env":"FIXTURE"}},"model":{"provider":"qwen","model":"qwen3.7-plus","reasoning_effort":"medium"},"classifier_model":{"provider":"glm","model":"glm-4.7","reasoning_effort":"high"}}"""

                    File.WriteAllText(Config.configurationPath directory, config)

                    backend directory (FakeModel()) (fun client _ ->
                        task {
                            let notice (path: string) =
                                client.WaitFor(
                                    (function
                                    | ServerFrame.Event(HostEvent.StartupNotice(_, _, text)) when
                                        text.StartsWith(path, StringComparison.Ordinal)
                                        ->
                                        Some text
                                    | _ -> None),
                                    "startup model effort notice"
                                )

                            let! main = notice "$.model "
                            let! classifier = notice "$.classifier_model "
                            Expect.stringContains main "reasoning_effort 'medium'" "names the saved main effort"

                            Expect.stringContains
                                main
                                "qwen3.7-plus supports only disabling thinking"
                                "main correction"

                            Expect.stringContains
                                classifier
                                "reasoning_effort 'high'"
                                "names the saved classifier effort"

                            Expect.stringContains
                                classifier
                                "glm-4.7 does not support reasoning_effort"
                                "classifier correction"

                            Expect.stringContains main "clear the setting" "actionable warning"
                        }))

            testCaseTask "fresh and compacted context estimates include Session instructions and offered tools"
            <| fun () ->
                let model = FakeModel()
                model.Reply("hello back", [])
                model.Reply("short summary", [])

                withBackend model (fun client workdir ->
                    task {
                        let! _ = client.Subscribe(Some "main")
                        let! reply = client.Ask(message "m1" "main" workdir "hello")
                        let session, input, position = acceptedOf reply

                        do!
                            waitUntil
                                within
                                (fun _ -> Task.FromResult(not model.Requests.IsEmpty))
                                "the request starts"

                        let request = model.Requests.Head

                        Expect.isTrue
                            (request.tools |> List.exists (fun spec -> spec.name = "session_query"))
                            "the Session offers session history"

                        Expect.stringContains request.instructions workdir "Session-specific instructions"

                        let! fresh =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Session snapshot) when
                                    snapshot.session = session && snapshot.head = Some input
                                    ->
                                    Some snapshot
                                | _ -> None),
                                "snapshot with the first input attached"
                            )

                        Expect.equal
                            fresh.context.estimated_tokens
                            (Some(Context.estimate None request))
                            "fresh estimate"

                        let! idle = client.Idle(session, position + 1L)

                        Expect.isFalse idle.stepping "the published Session is idle"
                        Expect.notEqual idle.head (Some input) "the idle snapshot includes the committed reply"

                        let expectedIdle =
                            let reply =
                                { request.messages.Head with
                                    body = turn "hello back" []
                                }

                            let overhead = Context.estimate None { request with messages = [] }

                            let replyTokens =
                                Context.estimate
                                    None
                                    { request with
                                        instructions = ""
                                        tools = []
                                        messages = [ reply ]
                                    }

                            max 10L overhead + replyTokens

                        Expect.equal
                            idle.context.estimated_tokens
                            (Some expectedIdle)
                            "the idle publication uses the reported input and reply"

                        let querySession id query =
                            task {
                                match! client.Ask(Request.Sessions(id, query)) with
                                | ServerFrame.Reply(_, HostReply.Sessions(page)) ->
                                    return (List.exactlyOne page.entries).snapshot
                                | other -> return failtestf "Expected a Session page, received %O" other
                            }

                        let! listed = querySession "list" SessionsQuery.empty

                        Expect.isFalse
                            ((TestJson.element listed).TryGetProperty("context") |> fst)
                            "listing omits token estimates"

                        let! detail = client.Ask(Request.GetSession("open", session))

                        let opened =
                            match detail with
                            | ServerFrame.Reply(_, HostReply.SessionDetail(value)) -> value
                            | other -> failtestf "Expected detail, received %O" other

                        Expect.isSome opened.context.estimated_tokens "opening a Session estimates context"

                        Expect.equal
                            opened.context
                            idle.context
                            "opened and live estimates use the same active context"

                        let! compacted =
                            client.Ask(Request.Control("compact", ControlRequest.Compact(session, None)))

                        acceptedOf compacted |> ignore

                        let! sequence, summary =
                            client.WaitFor(
                                (function
                                | ServerFrame.Event(HostEvent.Message {
                                                                          body = MessageContent.Summary summary
                                                                          sequence = sequence
                                                                      }) -> Some(sequence, summary)
                                | _ -> None),
                                "summary"
                            )

                        Expect.isTrue summary.complete "the client received the complete summary"
                        Expect.stringStarts summary.text "short summary\n\n" "the continuation text is preserved"

                        Expect.stringContains
                            summary.text
                            "Query earlier messages with session_query SQL, including rows before this summary."
                            "the history hint is visible"

                        let! after = client.Idle(session, sequence)

                        let summaryMessage =
                            { request.messages.Head with
                                body = MessageBody.Summary summary.text
                            }

                        let expected =
                            Context.estimate
                                None
                                { request with
                                    messages = [ summaryMessage ]
                                }

                        Expect.equal
                            after.context.estimated_tokens
                            (Some expected)
                            "the estimate includes the history hint and the same prefix"
                    })

            testCaseTask "rewinding before an input abandons the turn and keeps its workspace writes"
            <| fun () ->
                let model = FakeModel()
                model.Reply("first answer", [])

                model.Reply("", [ call "write" "shell" """{"command":"printf kept > rewind.txt"}""" ])

                model.Reply("second answer", [])

                Fixtures.withDirectory "agent-rewind" (fun directory ->
                    let state = Path.Combine(directory, "state")
                    let sandbox = Sandbox.require state |> Result.defaultWith failtest

                    backendWithWorkspace
                        (fun services ->
                            { services with
                                tools =
                                    Fixtures.fixedToolCatalog
                                        { services.tools.snapshot () with
                                            shell =
                                                Some(
                                                    ShellTool.forSession
                                                        sandbox
                                                        (fun _ -> Set.empty, Set.empty)
                                                        (fun () -> false)
                                                )
                                        }
                            })
                        state
                        (Path.Combine(directory, "work"))
                        model
                        (fun client workdir ->
                            task {
                                let! _ = client.Subscribe(Some "main")
                                let! first = client.Ask(message "m1" "main" workdir "one")
                                let session, _, sequence = acceptedOf first
                                let! _ = client.Idle(session, sequence + 1L)
                                let! second = client.Ask(toSession "m2" session "two")
                                let _, input, sequence = acceptedOf second
                                let! before = client.Idle(session, sequence + 3L)
                                let path = Path.Combine(workdir, "rewind.txt")
                                Expect.equal (File.ReadAllText path) "kept" "the detached turn wrote a file"

                                let! rewound =
                                    client.Ask(Request.Control("rw", ControlRequest.Rewind(session, input)))

                                acceptedOf rewound |> ignore

                                let! after =
                                    client.WaitFor(
                                        (fun _ ->
                                            // The newest snapshot of the Session, which follows the idle one read before.
                                            client.Received
                                            |> List.choose (function
                                                | ServerFrame.Event(HostEvent.Session s) when s.session = session ->
                                                    Some s
                                                | _ -> None)
                                            |> List.tryLast
                                            |> Option.filter (fun s -> s.head <> before.head)),
                                        "the head moves"
                                    )

                                Expect.isSome after.head "the head moves back to an earlier message"
                                let! entries = historyOf client "h1" session

                                Expect.equal
                                    (entries |> List.map _.text)
                                    [ "one"; "first answer" ]
                                    "the rewound input left the active path"

                                Expect.equal (File.ReadAllText path) "kept" "rewind only changes the conversation"
                            }))

            testCaseTask "a second backend is refused before opening the store or composing services"
            <| fun () ->
                Fixtures.withDirectory "agent-backend-shared" (fun directory ->
                    backend directory (FakeModel()) (fun _ _ ->
                        task {
                            let! refused =
                                AgentBackend.start
                                    (fun _ _ _ -> failtest "the second host must not compose services")
                                    directory
                                    None
                                    (fun () -> failtest "the second host must not initialize")
                                    (fun () -> failtest "the second host must not listen")
                                    CancellationToken.None

                            Expect.equal refused (Error BackendDiscovery.supervisorBusy) "the directory is in use"
                        }))
        ]

let private traceStoreQueries onSql (store: Store) run =
    let connections = store.ConnectionHandles

    Expect.isNonEmpty connections "trace the actual Store connections"
    let mutable count = 0
    let mutable versions = 0

    let trace =
        SQLitePCL.strdelegate_trace (fun _ sql ->
            onSql sql

            if
                sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                || sql.TrimStart().StartsWith("WITH", StringComparison.OrdinalIgnoreCase)
            then
                Threading.Interlocked.Increment(&count) |> ignore
            elif sql.TrimStart().StartsWith("PRAGMA data_version", StringComparison.OrdinalIgnoreCase) then
                Threading.Interlocked.Increment(&versions) |> ignore)

    for db in connections do
        SQLitePCL.raw.sqlite3_trace (db, trace, (null: objnull))

    try
        let result = run ()
        result, (count, versions)
    finally
        for db in connections do
            SQLitePCL.raw.sqlite3_trace (db, Unchecked.defaultof<SQLitePCL.strdelegate_trace>, (null: objnull))

let private countStoreQueries store run = traceStoreQueries ignore store run

let private summaryTests =
    testList
        "session summaries/unit"
        [
            testCase "listings omit context estimates and the handshake leaves discovery to requests"
            <| fun () ->
                Fixtures.withDirectorySync "session-summaries" (fun directory ->
                    let config = Config.parse """{}""" |> Result.defaultWith failtest

                    use store = Store.Open(Config.storeDirectory directory)

                    let settings =
                        { settings with
                            workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                            profile = None
                            rawPrompt = false
                            tools = settings.tools.Add "ask_user"
                        }

                    let create name parent =
                        store.CreateSession(settings, Fixtures.lineageFor store parent None, Some name, at)
                        |> Result.defaultWith failtest

                    let append (session: Session) seconds body =
                        store.Append(session.id, body, at.AddSeconds seconds).message.id

                    let queue (session: Session) seconds text =
                        store.Queue(session.id, user text, at.AddSeconds seconds)
                        |> Result.defaultWith failtest
                        |> ignore

                    let empty = create "Empty" None
                    let selector = "saved-selector"

                    let multi =
                        store.CreateSession(settings, SessionLineage.Root(Some selector), Some "Multi-turn", at)
                        |> Result.defaultWith failtest

                    append multi 1. (user "first turn") |> ignore
                    append multi 2. (turn "first reply" []) |> ignore
                    append multi 3. (user "second turn") |> ignore
                    append multi 4. (turn "second reply" []) |> ignore

                    let compacted = create "Compacted" None
                    let compactedPreview = "first line second 🙂" + String.replicate 117 "é"

                    append
                        compacted
                        1.
                        (MessageBody.Input(
                            Source.User,
                            [
                                Part.Text "first line\r\n"
                                Part.Image(FileRef "files/image.png", "image/png")
                                Part.Saved(FileRef "files/full.txt", "second 🙂" + String.replicate 200 "é")
                            ]
                        ))
                    |> ignore

                    append compacted 2. (turn (String.replicate 1000 "old answer ") []) |> ignore
                    append compacted 3. (MessageBody.Summary "older summary") |> ignore
                    append compacted 4. (user "recent turn") |> ignore
                    append compacted 5. (turn "recent reply" []) |> ignore
                    append compacted 6. (MessageBody.Summary "latest summary") |> ignore
                    queue compacted 7. "arrived while the step runs"
                    append compacted 8. (turn "reply written after input arrived" []) |> ignore
                    queue compacted 5. "arrived second"

                    let rewound = create "Rewound" None
                    append rewound 1. (user "kept input") |> ignore
                    let kept = append rewound 2. (turn "kept reply" [])
                    append rewound 3. (MessageBody.Summary "discarded summary") |> ignore
                    append rewound 4. (user "discarded branch") |> ignore
                    store.MoveHead(rewound.id, Some kept)
                    append rewound 5. (user "new branch") |> ignore

                    let queuedOnly = create "Queued-only" None
                    queue queuedOnly 4. "queued preview without a head"

                    let permission = create "Permission" None
                    let ask = create "Ask user" (Some permission.id)
                    let closed = create "Closed" None
                    let running = create "Running" None

                    let addTask (session: Session) name arguments state =
                        let call = call name name arguments

                        let issuing = append session 3. (turn "issued a call" [ call ])
                        let task = store.CreateTask(session.id, call, state, turn = issuing)

                        let reply =
                            match state with
                            | TaskState.Done outcome -> TaskReply.Finished outcome
                            | _ -> TaskReply.Started(task.id, task.output)

                        append session 4. (MessageBody.Result(call.id, reply)) |> ignore

                    use transport =
                        SocketInput.create directory HostLimits.maxClients ignore CancellationToken.None

                    let services: Services =
                        {
                            model = fun _ _ -> FakeModel().Adapter
                            availableModels = fun _ _ -> Task.FromResult(Ok [])
                            tools =
                                Fixtures.fixedToolCatalog
                                    {
                                        adapters = [ tool "run" ToolEffect.HostOrExternal (fun _ -> Target.Nothing) ]
                                        shell = None
                                    }
                            stop = HookRunner.stop config.hooks

                            close = fun () -> Task.CompletedTask
                        }

                    let startupSql = ConcurrentQueue<string>()

                    let opened, _ =
                        traceStoreQueries startupSql.Enqueue store (fun () ->
                            AgentService
                                .Open(
                                    directory,
                                    ClientSettings.State(directory, config),
                                    store,
                                    transport,
                                    services,
                                    CancellationToken.None
                                )
                                .GetAwaiter()
                                .GetResult())

                    use service = opened

                    Expect.isFalse
                        (startupSql
                         |> Seq.exists (fun sql ->
                             sql.Contains("FROM sessions WHERE closed=0", StringComparison.OrdinalIgnoreCase)))
                        "startup does not project every open Session"

                    let id = BackendProjection.sessionText closed.id

                    let _, detail =
                        service.SubscribeSession (Request.SubscribeSession("probe", id)) (Some id)

                    let detail = Option.get detail
                    Expect.equal detail.session id "subscription observes the selected Session"
                    Expect.isSome detail.context.estimated_tokens "subscription loads context on demand"

                    let runtime = service.Host.Runtime

                    let mutable invalidated = false

                    let changeDuringIndex (sql: string) =
                        if
                            not invalidated
                            && sql.StartsWith(
                                "SELECT 1 FROM sessions WHERE id GLOB",
                                StringComparison.OrdinalIgnoreCase
                            )
                        then
                            invalidated <- true

                            store.UpdateSession(running.id, fun s -> { s with title = Some "Running now" })
                            |> ignore

                            runtime.TryStart(running.id, false) |> ignore

                    try
                        let runningState (page: SessionPage) =
                            page.entries
                            |> List.find (fun entry ->
                                entry.snapshot.session = BackendProjection.sessionText running.id)
                            |> _.snapshot.state

                        let page, _ =
                            traceStoreQueries changeDuringIndex store (fun () ->
                                service.SessionPage SessionsQuery.empty |> Result.defaultWith failtest)

                        Expect.isTrue invalidated "a committed write invalidated the captured index"

                        Expect.equal
                            (runningState page)
                            SessionRunState.Idle
                            "the page uses its captured stepping snapshot"

                        let next = service.SessionPage SessionsQuery.empty |> Result.defaultWith failtest

                        Expect.equal (runningState next) SessionRunState.Running "the next page observes the new state"
                    finally
                        runtime.EndStep(running.id, true, false) |> ignore

                    let askArguments =
                        """{"question":"Authorize this suggestion?","options":["Deny","Approve once"]}"""

                    addTask permission "probe" "file" (TaskState.Done(Outcome.Returned []))

                    addTask
                        permission
                        "run"
                        "make"
                        ((TaskState.Active(ActiveTaskState.WaitingForPermission(Some directory))))

                    addTask permission "ask_user" askArguments (TaskState.Active ActiveTaskState.WaitingForAnswer)
                    addTask ask "ask_user" askArguments (TaskState.Active ActiveTaskState.WaitingForAnswer)
                    addTask running "probe" "file" (TaskState.Active ActiveTaskState.Running)

                    for changed in [ permission; ask; running ] do
                        service.PublishSession changed.id

                    service.Host.Close closed.id

                    let checkPage count =
                        let tree: WorktreeRef =
                            {
                                id = $"batch-tree-{count}"
                                repoRoot = directory
                                path = directory + $"-tree-{count}"
                                baseCommit = "base"
                            }

                        store.RegisterWorktree(tree, None, at) |> Result.defaultWith failtest
                        store.ActivateWorktree(tree.id, at) |> Result.defaultWith failtest

                        let workerSettings =
                            { settings with
                                workspace = Galatea.Agent.Workspace.Worktree(tree, WorkspaceAccess.ReadWrite)
                            }

                        let worker =
                            store.CreateSession(workerSettings, SessionLineage.Root None, Some "batch-worker", at)
                            |> Result.defaultWith failtest

                        let others =
                            [
                                for i in 2..count ->
                                    store.CreateSession(settings, SessionLineage.Root None, Some $"batch-{i}", at)
                                    |> Result.defaultWith failtest
                                    |> _.id
                            ]

                        let groupName = $"batch-group-{count}"
                        let group = GroupId groupName

                        store.CreateGroup(
                            group,
                            "Batch",
                            [
                                Galatea.Agent.GroupMemberEdit.Add(GroupMemberSession.Existing worker.id, "lead", true)
                            ],
                            at
                        )
                        |> Result.defaultWith failtest
                        |> ignore

                        addTask
                            worker
                            "run"
                            "make"
                            ((TaskState.Active(ActiveTaskState.WaitingForPermission(Some tree.path))))

                        let list query =
                            service.SessionPage(query, 7) |> Result.defaultWith failtest

                        try
                            let query =
                                { SessionsQuery.empty with
                                    query = Some "batch-"
                                }

                            let page, queries = countStoreQueries store (fun () -> list query)
                            let first = page.entries.Head.snapshot
                            Expect.equal first.group_id (Some groupName) "page includes the Group membership"

                            Expect.equal page.entries.Head.priority 0L "pending task projects as an approval"

                            Expect.equal
                                first.workspace
                                (WorkspaceSnapshot.Worktree(
                                    tree.path,
                                    tree.id,
                                    tree.repoRoot,
                                    tree.baseCommit,
                                    WorktreeState.Active,
                                    None,
                                    WorkspaceAccess.ReadWrite
                                ))
                                "page includes the managed worktree identity and state"

                            let expected =
                                BackendProjection.sessionText worker.id
                                :: (others |> List.map BackendProjection.sessionText |> List.sort)

                            Expect.equal
                                (page.entries |> List.map _.snapshot.session)
                                (List.take 7 expected)
                                "stable first page"

                            let next = list { query with cursor = page.cursor }

                            let filtered = list { query with attention_only = true }

                            Expect.equal
                                (filtered.entries |> List.map _.snapshot)
                                [ first ]
                                "the waiting filter agrees with the page"

                            Expect.equal
                                (next.entries |> List.map _.snapshot.session)
                                (expected |> List.skip 7 |> List.take 7)
                                "stable continuation"

                            queries
                        finally
                            store.DeleteGroup group |> Result.defaultWith failtest

                            for id in worker.id :: others do
                                store.DeleteRows(id) |> ignore

                    let thirty = checkPage 30
                    let threeHundred = checkPage 300
                    Expect.equal threeHundred thirty "listing query count is independent of the Session count"

                    Expect.equal threeHundred (8, 0) "bounded candidate reads and page details in a single snapshot"

                    let tied = DateTimeOffset.FromUnixTimeMilliseconds 5000L
                    let keys = [ for i in 0..399 -> $"tie-{i:D3}" ]

                    for key in keys do
                        let row =
                            store.CreateSession(settings, SessionLineage.Root None, None, tied, id = SessionId key)
                            |> Result.defaultWith failtest

                        if int (key.Substring 4) % 2 = 0 then
                            store.UpdateSession(row.id, fun s -> { s with closed = true }) |> ignore

                    let readTie cursor =
                        let db = store.ConnectionHandles[1]
                        let mutable steps = 0
                        let mutable statement = ""

                        let trace (sql: string) =
                            if sql.StartsWith("SELECT sessions.id AS id", StringComparison.Ordinal) then
                                statement <- sql

                        SQLitePCL.raw.sqlite3_progress_handler (
                            db,
                            20,
                            SQLitePCL.delegate_progress (fun _ ->
                                steps <- steps + 1
                                0),
                            (null: objnull)
                        )

                        try
                            let page, _ =
                                traceStoreQueries trace store (fun () ->
                                    service.SessionPage(
                                        { SessionsQuery.empty with
                                            include_ended = true
                                            cursor = Some cursor
                                        },
                                        3
                                    )
                                    |> Result.defaultWith failtest)

                            page, steps, statement
                        finally
                            SQLitePCL.raw.sqlite3_progress_handler (
                                db,
                                0,
                                Unchecked.defaultof<SQLitePCL.delegate_progress>,
                                (null: objnull)
                            )

                    let early, earlyCost, _ = readTie "2:5000:tie-020"
                    let late, lateCost, sql = readTie "2:5000:tie-350"

                    Expect.equal
                        (early.entries |> List.map _.snapshot.session)
                        keys[21..23]
                        "open and closed streams merge"

                    Expect.equal
                        (late.entries |> List.map _.snapshot.session)
                        keys[351..353]
                        "deep continuation seeks across equal times"

                    Expect.isLessThanOrEqual lateCost (earlyCost + 20) "deep cursor does not walk the earlier 330 ties"

                    let plan =
                        store.ReadTransaction(fun tx ->
                            StoreSql.query tx ("EXPLAIN QUERY PLAN " + sql) [] (fun r -> r.GetString 3))

                    Expect.isTrue
                        (plan
                         |> List.exists (fun row -> row.Contains("sessions_listing", StringComparison.Ordinal)))
                        (String.concat "\n" plan)

                    Expect.isFalse
                        (plan
                         |> List.exists (fun row -> row.Contains("TEMP B-TREE", StringComparison.Ordinal)))
                        "idle streams retain index order"

                    for key in keys do
                        store.DeleteRows(SessionId key) |> ignore

                    let unicode = [ "tie-𐀀"; "tie-"; "tie-z" ]

                    for key in unicode do
                        store.CreateSession(settings, SessionLineage.Root None, None, tied, id = SessionId key)
                        |> Result.defaultWith failtest
                        |> ignore

                    let sorted = List.sort unicode

                    let rec unicodePages cursor =
                        let page =
                            service.SessionPage(
                                { SessionsQuery.empty with
                                    query = Some "tie-"
                                    cursor = cursor
                                },
                                1
                            )
                            |> Result.defaultWith failtest

                        page.entries.Head.snapshot.session
                        :: (page.cursor |> Option.map (Some >> unicodePages) |> Option.defaultValue [])

                    Expect.equal (unicodePages None) sorted "seek follows UTF-16 ordinal order"

                    for key in unicode do
                        store.DeleteRows(SessionId key) |> ignore

                    let observed =
                        store.CreateSession(settings, SessionLineage.Root None, Some "observation", at)
                        |> Result.defaultWith failtest

                    let counts =
                        [
                            for n in [ 0; 1; 32 ] do
                                let before = store.ReadSessionObservation(observed.id, None) |> Option.get

                                for _ in (before.queuedIds.Length + 1) .. n do
                                    queue observed 3. "queued"

                                let observation = store.ReadSessionObservation(observed.id, None) |> Option.get
                                let requested = List.rev observation.queuedIds

                                let messages, count =
                                    countStoreQueries store (fun () ->
                                        store.ReadObservationMessages(observation, None, None, requested)
                                        |> Option.get)

                                Expect.equal
                                    (List.map (fun (message: Galatea.Agent.Message) -> message.id) messages.queued)
                                    requested
                                    "the batch reconstructs the caller's order"

                                yield count
                        ]

                    Expect.equal counts [ (0, 0); (1, 0); (1, 0) ] "one query for each nonempty batch"

                    store.DeleteRows(observed.id) |> ignore

                    let list query =
                        service.SessionPage query |> Result.defaultWith failtest

                    let seed i =
                        let id = SessionId(sprintf "session-%02d" i)

                        let stamp =
                            if i = 0 then 100
                            elif i < 29 then 50 - i
                            else 20

                        let start = DateTimeOffset.FromUnixTimeMilliseconds(int64 stamp)

                        store.CreateSession(settings, SessionLineage.Root None, Some "keyset-run", start, id = id)
                        |> Result.defaultWith failtest

                    let seeded = [ for i in 0..34 -> seed i ]

                    let query =
                        { SessionsQuery.empty with
                            query = Some "keyset-run"
                        }

                    let first = list query
                    Expect.hasLength first.entries 30 "default page size"
                    Expect.equal first.cursor (Some "2:20:session-29") "ties use canonical ID"

                    let rest () =
                        (list { query with cursor = first.cursor }).entries
                        |> List.map _.snapshot.session

                    let tail = [ for i in 30..34 -> sprintf "session-%02d" i ]

                    store.UpdateSession(seeded.Head.id, fun session -> { session with closed = true })
                    |> ignore

                    Expect.equal (rest ()) tail "closing an earlier row preserves the cursor"
                    store.DeleteRows(seeded.Head.id) |> ignore
                    store.ReclaimDeletedDirectories()
                    Expect.equal (rest ()) tail "deleting an earlier row preserves the cursor"

                    store.CreateSession(
                        settings,
                        SessionLineage.Root None,
                        Some "keyset-run",
                        DateTimeOffset.UnixEpoch,
                        id = seeded.Head.id
                    )
                    |> Result.defaultWith failtest
                    |> ignore

                    Expect.equal (rest ()) (tail @ [ "session-00" ]) "an earlier row can move below the boundary"

                    for bad in [ "30"; "2:bad:s"; "-2:50:s"; "2:50:"; "2:-9223372036854775808:s" ] do
                        Expect.isError (service.SessionPage { query with cursor = Some bad }) ("reject " + bad)

                    for session in seeded do
                        store.DeleteRows(session.id) |> ignore

                    let probe =
                        store.CreateSession(
                            { settings with
                                workspace = Workspace.Dir(directory + "/WANTED", WorkspaceAccess.ReadWrite)
                            },
                            SessionLineage.Root None,
                            Some(String('x', 600) + "needle"),
                            at
                        )
                        |> Result.defaultWith failtest

                    append probe 1. (user (String('x', 600) + "buried preview")) |> ignore

                    let capture size q =
                        let mutable indexSql = ""

                        let page, _ =
                            traceStoreQueries
                                (fun sql ->
                                    if
                                        sql.StartsWith(
                                            "SELECT sessions.id AS id,last_activity_at",
                                            StringComparison.Ordinal
                                        )
                                    then
                                        indexSql <- sql)
                                store
                                (fun () -> service.SessionPage(q, size) |> Result.defaultWith failtest)

                        Expect.isNonEmpty indexSql "observed the index query"
                        page, indexSql

                    let _, sql =
                        capture
                            30
                            { SessionsQuery.empty with
                                query = Some ""
                            }

                    Expect.isFalse
                        (sql.Contains("listing_search", StringComparison.Ordinal))
                        "empty search skips settings and message preview columns"

                    for needle in [ "wanted"; "needle"; "buried preview" ] do
                        let page, sql =
                            capture
                                1
                                { SessionsQuery.empty with
                                    query = Some needle
                                }

                        Expect.stringContains sql "listing_search" "text search loads search facts"

                        Expect.equal
                            (page.entries |> List.map _.snapshot.session)
                            [ BackendProjection.sessionText probe.id ]
                            "filter full facts before paging"

                        Expect.isNone page.cursor "unmatched rows do not count toward paging"

                    store.DeleteRows(probe.id) |> ignore

                    let rows =
                        (list
                            { SessionsQuery.empty with
                                include_ended = true
                            })
                            .entries

                    Expect.hasLength rows 9 "every stored Session has a row"

                    let handshake =
                        AgentRequests.snapshots service ()
                        |> List.choose (function
                            | ServerFrame.Event(HostEvent.SummaryUpdated entry) -> Some entry.snapshot
                            | _ -> None)

                    let openRows =
                        rows
                        |> List.filter (fun row -> row.snapshot.state <> SessionRunState.Closed)
                        |> List.map _.snapshot

                    Expect.isEmpty handshake "handshake does not enumerate Sessions"

                    Expect.sequenceEqual
                        ((list SessionsQuery.empty).entries |> List.map _.snapshot)
                        openRows
                        "an explicit listing obtains the same open Session metadata"

                    for row in rows do
                        let id = SessionId row.snapshot.session
                        let session, log, _ = store.Observe id |> Option.get
                        let opened = service.ReadDetail id |> Option.get
                        // The live request prefix and an estimate over the projected active path are the oracle.
                        let context = service.Host.Runtime.ContextView id
                        let request = (service.Host.PreviewRequest id).Value.request

                        let estimate =
                            Context.estimateInput
                                context.ReportedInputAnchor
                                request.instructions.Length
                                request.tools
                                (Context.applyMicrocompact context.Compaction (activePath session log))

                        Expect.equal opened.context.estimated_tokens (Some estimate) "opening loads the active path"
                        Expect.equal row.snapshot (SessionSummary.ofDetail opened) "list and detail agree"

                    let row (session: Session) =
                        rows
                        |> List.find (fun row -> row.snapshot.session = BackendProjection.sessionText session.id)

                    Expect.equal (row multi).snapshot.selector selector "the snapshot uses the stored selector"

                    Expect.isFalse
                        (File.Exists(Path.Combine(store.SessionDirectory multi.id, "selector")))
                        "creating the Session did not create a selector file"

                    Expect.equal
                        ((list SessionsQuery.empty).entries
                         |> List.map (fun row -> row.snapshot.state = SessionRunState.Closed))
                        (List.replicate 8 false)
                        "filtered snapshots omit closed Sessions"

                    Expect.equal
                        (row empty).last_activity
                        (at.ToUnixTimeMilliseconds())
                        "empty Sessions use creation time"

                    Expect.equal
                        (row compacted).snapshot.preview
                        compactedPreview
                        "compaction preserves the first user's capped preview"

                    Expect.equal
                        (row compacted).last_activity
                        (at.AddSeconds(5.).ToUnixTimeMilliseconds())
                        "the last queued input takes precedence"

                    Expect.equal
                        (row queuedOnly).snapshot.preview
                        "queued preview without a head"
                        "queued input can supply the preview"

                    Expect.equal
                        (row permission).activity
                        "waiting for approval: run, ask_user"
                        "waiting tools keep their insertion order"

                    Expect.equal (row permission).priority 0L "permission prompts need attention"

                    Expect.equal
                        (service.ReadDetail ask.id).Value.question.Value.options
                        [ "Deny"; "Approve once" ]
                        "ask_user choices survive projection"

                    Expect.equal
                        (service.ReadDetail ask.id).Value.question.Value.kind
                        QuestionKind.Prompt
                        "approval-like ask_user text stays a prompt"

                    Expect.equal
                        (service.ReadDetail permission.id).Value.question.Value.kind
                        QuestionKind.Approval
                        "permission task projects as approval"

                    Expect.equal (row running).priority 1L "running work follows prompts"
                    Expect.equal (row closed).snapshot.state SessionRunState.Closed "closed Sessions remain listed")
        ]

let private configTests =
    testList
        "agent backend config/unit"
        [
            testCaseTask "Always allow leaves configuration unchanged when denial wins the prompt"
            <| fun () ->
                Fixtures.withDirectory "agent-backend-stale-approval" (fun directory ->
                    task {
                        let configPath = Path.Combine(directory, "config.json")
                        let original = """{}"""
                        File.WriteAllText(configPath, original)
                        let config = Config.parse original |> Result.defaultWith failtest
                        use store = Store.Open(Config.storeDirectory directory)

                        use transport =
                            SocketInput.create directory HostLimits.maxClients ignore CancellationToken.None

                        use resume = new ManualResetEventSlim()

                        let suggesting = tcs<unit>()

                        let run =
                            tool "run" ToolEffect.HostOrExternal (fun _ ->
                                suggesting.SetResult()

                                if not (resume.Wait within) then
                                    failtest "approval lookup did not resume"

                                Target.Nothing)

                        let services = fakeServices config [ run ] (fun _ _ -> FakeModel().Adapter)
                        use! service = openService directory config store transport services

                        let current =
                            service.Host.CreateSession(service.Store, settings)
                            |> Result.defaultWith failtest

                        let (SessionId id) = current.id

                        let call = call "c1" "run" "make"

                        let issuing = store.Append(current.id, turn "run" [ call ], at).message.id

                        let waiting =
                            store.CreateTask(
                                current.id,
                                call,
                                (TaskState.Active(ActiveTaskState.WaitingForPermission current.settings.directory)),
                                turn = issuing
                            )

                        let question = BackendProjection.questionId waiting

                        let answer requestId reply =
                            AgentRequests.handle
                                service
                                (Request.Answer(requestId, id, question, reply))
                                CancellationToken.None

                        let allowing = answer "allow" "Always allow"

                        try
                            do! suggesting.Task.WaitAsync within
                            let! denied = (answer "deny" "Deny").WaitAsync within
                            Expect.isOk denied "denial resolves the prompt while the approval is in flight"
                        finally
                            resume.Set()

                        let! allowed = allowing.WaitAsync within

                        Expect.equal
                            allowed
                            (Error "No permission prompt is open for that task.")
                            "stale approval is refused"

                        Expect.equal (File.ReadAllText configPath) original "the stale approval never saves a rule"
                    })

            testCase "the permissions section selects a mode and parses rules"
            <| fun () ->
                match
                    Config.parse
                        """{"permissions":{"mode":"plan","allow":["read(src/**)"],"deny":["edit(//etc/**)"]}}"""
                with
                | Error reason -> failtest reason
                | Ok config ->
                    Expect.equal config.permissions.mode PermissionMode.Plan "mode"

                    Expect.equal
                        config.permissions.rules.allow
                        [
                            {
                                tool = "read"
                                pattern = Some "src/**"
                            }
                        ]
                        "allow rules"

                    Expect.hasLength config.permissions.rules.deny 1 "deny rules"

            testCase "settings expose only saved and project model choices"
            <| fun () ->
                Fixtures.withDirectorySync "agent-backend-settings" (fun directory ->
                    let config model effort =
                        TestJson.text (
                            TestJson.objectValue
                                [
                                    "providers",
                                    box (
                                        Map.ofList
                                            [
                                                "openai",
                                                (TestJson.objectValue
                                                    [ "kind", box ("openai"); "key_env", box ("OPENAI_API_KEY") ])
                                            ]
                                    )
                                    "model",
                                    box (
                                        (TestJson.objectValue
                                            [
                                                "provider", box ("openai")
                                                "model", box (model)
                                                "reasoning_effort", box (effort)
                                            ])
                                    )
                                ]
                        )

                    let effective =
                        Config.parse (config "effective-model" "high") |> Result.defaultWith failtest

                    File.WriteAllText(Path.Combine(directory, "config.json"), config "saved-model" "low")
                    let workdir = Path.Combine(directory, "work")
                    let project = Directory.CreateDirectory(Path.Combine(workdir, ".galatea"))

                    File.WriteAllText(
                        Path.Combine(project.FullName, "config.json"),
                        """{"model":"project-model","reasoning_effort":"custom"}"""
                    )

                    let snapshot =
                        ClientSettings.State(directory, effective).Get(Some workdir, [])
                        |> Result.defaultWith failtest

                    Expect.equal
                        snapshot.provider_models["openai"]
                        [ "saved-model"; "project-model" ]
                        "configured choices"

                    Expect.equal
                        (snapshot.project |> Option.bind _.reasoning_effort)
                        (Some "custom")
                        "project model retains its configured effort")

            testCase "attachment reads classify signatures and preserve strict UTF-8 text"
            <| fun () ->
                Fixtures.withDirectorySync "attachment-content" (fun directory ->
                    let plan name (bytes: byte array) =
                        File.WriteAllBytes(Path.Combine(directory, name), bytes)
                        BackendFiles.read (Some directory) [ name ] |> Result.bind BackendContent.plan

                    let text = "界🚀\r\nend"

                    match plan "notes.png" (System.Text.Encoding.UTF8.GetBytes text) with
                    | Ok [ AttachmentPlan.Text(_, decoded) ] ->
                        Expect.equal decoded text "exact text despite extension"
                    | other -> failtestf "expected text, got %O" other

                    Expect.equal
                        (plan "bad.txt" [| 0xC3uy; 0x28uy |])
                        (Error "Attachment bad.txt is neither text nor an image.")
                        "malformed UTF-8 retains the refusal"

                    match plan "preview.txt" (ImageFixture.singlePixelGif ()) with
                    | Ok [ AttachmentPlan.Image prepared ] -> Expect.equal prepared.media "image/png" "signature wins"
                    | other -> failtestf "expected image, got %O" other)

            testCase "attachment plans validate, bound and normalize images"
            <| fun () ->
                let image bytes =
                    {
                        name = "preview.gif"
                        media = "image/gif"
                        bytes = bytes
                    }

                let gif = ImageFixture.singlePixelGif ()

                match BackendContent.plan [ image gif ] with
                | Ok [ AttachmentPlan.Image prepared ] ->
                    Expect.equal prepared.media "image/png" "GIF is prepared as a PNG"
                    Expect.notEqual prepared.bytes gif "the prepared bytes are saved"
                | other -> failtestf "expected a prepared image, got %O" other

                Expect.isError (BackendContent.plan [ image gif[0..5] ]) "truncated image refused"

                let oversized = Array.zeroCreate (BackendContent.maximumImageBytes + 1)
                let result = BackendContent.plan [ image oversized ]

                Expect.equal
                    result
                    (Error "Attachment preview.gif exceeds the 20971520-byte image limit.")
                    "size checked before decoding"

            testCase "permissions default to Auto without rules"
            <| fun () ->
                match Config.parse """{}""" with
                | Error reason -> failtest reason
                | Ok config ->
                    Expect.equal config.permissions.mode PermissionMode.Default "Auto is the default"
                    Expect.equal config.permissions.rules Permissions.empty "rules start empty"

            testCase "an unknown mode or malformed rule is refused"
            <| fun () ->
                Expect.isError (Config.parse """{"permissions":{"mode":"yolo"}}""") "unknown mode"

                Expect.isError (Config.parse """{"permissions":{"ask":["shell(npm"]}}""") "malformed rule"
        ]

let private instructionTests =
    let budget = 65_536
    let byteCount (text: string) = Text.Encoding.UTF8.GetByteCount text
    let file folder = Path.Combine(folder, "AGENTS.md")

    let header folder =
        $"Workspace instructions ({file folder}):\n"

    let workspace working tools =
        let prompt =
            instructionsFor (Path.Combine(working, "data")) working tools false None

        let before = "Working directory: " + working + "\n\n"
        let start = prompt.IndexOf(before, StringComparison.Ordinal) + before.Length

        let finish =
            prompt.IndexOf("\n\nProject memory file (", start, StringComparison.Ordinal)

        prompt.Substring(start, finish - start)

    testList
        "workspace instructions/unit"
        [
            testCase "shell and todo instructions work with either tool selected alone"
            <| fun () ->
                Fixtures.withDirectorySync "tool-instructions" (fun root ->
                    let data = Path.Combine(root, "data")

                    let build tool =
                        instructionsFor data root (Set.singleton tool) false None

                    let shell = build "shell"
                    Expect.stringContains shell "workspace changes" "shell covers workspace changes"

                    let todo = build BuiltInTool.Todo
                    Expect.stringContains todo "Use `todo`" "todo retains checklist guidance"

                    Expect.isFalse
                        (todo.Contains("git apply", StringComparison.Ordinal))
                        "todo does not include shell guidance")

            testCase "query reference stays in the Skill and discovery instructions follow the offered tool"
            <| fun () ->
                Fixtures.withDirectorySync "tool-disclosure" (fun root ->
                    let build tools =
                        instructionsFor root root (Set.ofList tools) false None

                    let query = build [ BuiltInTool.SessionQuery ]

                    for term in
                        [
                            "galatea-query"
                            "messages_fts"
                            "$session_id"
                            "$workdir"
                            "200 rows, 30,000 chars, 2 s, no BLOBs"
                        ] do
                        Expect.stringContains query term "compact query contract"

                    for term in
                        [
                            "WITH RECURSIVE"
                            "SELECT m.id"
                            "unfinished FROM tasks"
                            "parent_reported_id"
                            "json_tree"
                            "## tool_search"
                            "Deferred MCP tools"
                        ] do
                        Expect.isFalse (query.Contains term) term

                    let discovery = build [ BuiltInTool.ToolSearch ]
                    Expect.stringContains discovery "## tool_search" "discovery heading"
                    Expect.stringContains discovery "keyword `query` or exact `names`" "discovery instructions")

            testCase "loads worktree instructions from the nearest Git root in order"
            <| fun () ->
                Fixtures.withDirectorySync "workspace-instructions-" (fun root ->
                    let outer = Directory.CreateDirectory(Path.Combine(root, "outer")).FullName
                    let repo = Directory.CreateDirectory(Path.Combine(outer, "repo")).FullName
                    let parent = Directory.CreateDirectory(Path.Combine(repo, "src")).FullName
                    let working = Directory.CreateDirectory(Path.Combine(parent, "component")).FullName

                    let standalone =
                        (root, [ 1..128 ])
                        ||> List.fold (fun parent _ ->
                            Directory.CreateDirectory(Path.Combine(parent, "nested")).FullName)

                    let data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName
                    Directory.CreateDirectory(Path.Combine(outer, ".git")) |> ignore
                    File.WriteAllText(Path.Combine(repo, ".git"), "gitdir: /example/worktree")
                    File.WriteAllText(Path.Combine(outer, "AGENTS.md"), "excluded-outer-file")
                    File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "included-git-root")
                    File.WriteAllText(Path.Combine(parent, "AGENTS.md"), "included-parent")
                    File.WriteAllText(Path.Combine(working, "AGENTS.md"), "included-workdir")
                    File.WriteAllText(Path.Combine(standalone, "AGENTS.md"), "included-standalone")
                    File.WriteAllText(Path.Combine(root, "AGENTS.md"), "excluded-non-repository-parent")
                    File.WriteAllText(Path.Combine(data, "AGENTS.md"), "included-user-file")

                    let instructions = instructionsFor data working Set.empty false None

                    let expected =
                        [
                            "included-user-file"
                            "included-git-root"
                            "included-parent"
                            "included-workdir"
                        ]

                    let positions =
                        expected
                        |> List.map (fun text -> instructions.IndexOf(text, StringComparison.Ordinal))

                    Expect.all positions (fun position -> position >= 0) "every applicable file is loaded"
                    Expect.equal positions (List.sort positions) "workspace instructions follow root-to-working order"
                    Expect.isFalse (instructions.Contains "excluded-outer-file") "the nearest Git root wins"

                    let instructions = instructionsFor data standalone Set.empty false None
                    Expect.stringContains instructions "included-standalone" "the working directory always applies"

                    Expect.isFalse
                        (instructions.Contains "excluded-non-repository-parent")
                        "without a Git marker within 128 levels only the working directory applies")

            testCase "workspace byte limit includes UTF-8 labels, contents, and the entry separator"
            <| fun () ->
                Fixtures.withDirectorySync "workspace-budget-" (fun root ->
                    Directory.CreateDirectory(Path.Combine(root, ".git")) |> ignore
                    let work = Directory.CreateDirectory(Path.Combine(root, "项目")).FullName
                    let outer = String('o', 4096)
                    let prefix = header root + outer + "\n\n" + header work
                    let left = budget - byteCount prefix
                    let inner = String.replicate (left / 4) "🌱" + String('i', left % 4)
                    File.WriteAllText(file root, outer)
                    File.WriteAllText(file work, inner)

                    let exact = workspace work Set.empty
                    Expect.equal exact (prefix + inner) "both entries fit in root-to-workdir order"
                    Expect.equal (byteCount exact) budget "the rendered section fills exactly 64 KiB"

                    File.AppendAllText(file work, "!")

                    for tools in [ Set.singleton "read"; Set.empty ] do
                        let section = workspace work tools
                        let pointer = section.Split("\n\n", StringSplitOptions.None)[0]

                        Expect.stringContains
                            pointer
                            (Path.GetRelativePath(work, file root))
                            "workdir-relative pointer"

                        Expect.isFalse (pointer.Contains root) "the pointer uses no absolute path"

                        Expect.equal
                            (pointer.Contains "read")
                            (Set.contains "read" tools)
                            "only suggest an offered tool"

                        Expect.isFalse (pointer.Contains outer) "outer contents are downgraded"

                        Expect.equal
                            section
                            (pointer + "\n\n" + header work + inner + "!")
                            "inner contents take priority"

                        Expect.isLessThanOrEqual (byteCount section) budget "the pointer and separator fit")

            testCase "all pointers are reserved before upgrading files in priority order"
            <| fun () ->
                Fixtures.withDirectorySync "workspace-reserve-" (fun root ->
                    Directory.CreateDirectory(Path.Combine(root, ".git")) |> ignore
                    let parent = Directory.CreateDirectory(Path.Combine(root, "parent")).FullName
                    let work = Directory.CreateDirectory(Path.Combine(parent, "work")).FullName
                    let middle = String('m', 1024)
                    File.WriteAllText(file root, String('o', budget))
                    File.WriteAllText(file parent, middle)
                    File.WriteAllText(file work, String('i', budget - byteCount (header work)))

                    let entries = (workspace work Set.empty).Split("\n\n", StringSplitOptions.None)
                    Expect.hasLength entries 3 "each file remains represented"

                    Expect.stringContains
                        entries[0]
                        (Path.GetRelativePath(work, file root))
                        "the outer pointer is reserved"

                    Expect.equal
                        entries[1]
                        (header parent + middle)
                        "the next upgrade fits after skipping the inner one"

                    Expect.stringContains entries[2] "(AGENTS.md) omitted" "the innermost file only fits in isolation")

            testCase "workspace file diagnostics retain their reasons beside budgeted entries"
            <| fun () ->
                Fixtures.withDirectorySync "workspace-diagnostics-" (fun root ->
                    Directory.CreateDirectory(Path.Combine(root, ".git")) |> ignore

                    let child parent name =
                        Directory.CreateDirectory(Path.Combine(parent, name)).FullName

                    let missing = child root "missing"
                    let linked = child missing "link"
                    let invalid = child linked "invalid"
                    let oversized = child invalid "oversized"
                    let unreadable = child oversized "fifo"
                    let work = child unreadable "work"
                    File.WriteAllText(file root, String('o', budget))
                    File.WriteAllText(file work, "local guidance")
                    File.CreateSymbolicLink(file linked, file work) |> ignore
                    File.WriteAllBytes(file invalid, [| 0xffuy |])
                    File.WriteAllText(file oversized, String('x', budget + 1))
                    use fifo = Diagnostics.Process.Start("mkfifo", [ file unreadable ])
                    fifo.WaitForExit()
                    Expect.equal fifo.ExitCode 0 "created a non-seekable file"

                    let entries = (workspace work Set.empty).Split("\n\n", StringSplitOptions.None)
                    Expect.hasLength entries 6 "the missing entry contributes no diagnostic or separator"

                    Expect.stringContains
                        entries[0]
                        (Path.GetRelativePath(work, file root))
                        "valid outer file has a pointer"

                    Expect.stringContains
                        entries[1]
                        ($"({file linked}) was skipped: it must be a regular file without links.")
                        "link"

                    Expect.stringContains entries[2] ($"({file invalid}) could not be read:") "invalid UTF-8"

                    Expect.stringContains
                        entries[3]
                        ($"({file oversized}) could not be read: Workspace instructions exceeds the configured limit of 65536 bytes")
                        "single-file limit"

                    Expect.stringContains
                        entries[4]
                        ($"({file unreadable}) could not be read: bounded file input must be seekable")
                        "unreadable"

                    Expect.equal entries[5] (header work + "local guidance") "valid inner file is inline")

            testCase "too many workspace notes retain a contiguous inner suffix and one bounded omission notice"
            <| fun () ->
                Fixtures.withDirectorySync "workspace-deep-" (fun root ->
                    let repo = Path.Combine(root, String('a', 240), String('b', 240))
                    Directory.CreateDirectory(Path.Combine(repo, ".git")) |> ignore

                    let folders =
                        [ 1..120 ]
                        |> List.scan
                            (fun parent _ -> Directory.CreateDirectory(Path.Combine(parent, "d")).FullName)
                            repo

                    let work = List.last folders

                    let expected =
                        folders
                        |> List.mapi (fun index folder ->
                            if index % 6 = 0 then
                                File.WriteAllText(file folder, String('x', budget))
                                Path.GetRelativePath(work, file folder)
                            else
                                Directory.CreateDirectory(file folder) |> ignore
                                file folder)

                    let section = workspace work Set.empty
                    Expect.isLessThanOrEqual (byteCount section) budget "notes and notice share the budget"
                    let entries = section.Split("\n\n", StringSplitOptions.None)
                    Expect.stringContains entries[0] "Outer workspace instructions omitted" "one outer omission notice"
                    let retained = entries.Length - 1
                    Expect.isGreaterThan retained 0 "inner notes fit"
                    Expect.isLessThan retained expected.Length "outer notes overflow"

                    List.iter2
                        (fun entry path ->
                            Expect.stringContains entry ("(" + path + ")") "each retained file is identified in order")
                        (entries[1..] |> Array.toList)
                        (expected |> List.skip (expected.Length - retained)))

            testCase "user, session, memory and raw prompts are independent of the workspace budget"
            <| fun () ->
                Fixtures.withDirectorySync "workspace-budget-scope-" (fun root ->
                    let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
                    Directory.CreateDirectory(Path.Combine(work, ".git")) |> ignore
                    let inlineText = String('w', budget - byteCount (header work))
                    let user = String('u', budget)
                    let session = "会话\r\n" + String('s', budget)
                    let memory = String('m', ProjectMemory.maximumBytes)
                    let memoryPath = ProjectMemory.path root work
                    Directory.CreateDirectory(Path.GetDirectoryName memoryPath |> nonNull) |> ignore
                    File.WriteAllText(memoryPath, memory)
                    File.WriteAllText(file root, user)
                    File.WriteAllText(file work, inlineText)

                    let prompt = instructionsFor root work Set.empty false (Some session)
                    Expect.stringContains prompt ($"User instructions ({file root}):\n{user}") "full user file"
                    Expect.stringContains prompt ("Session instructions:\n" + session) "full additive session text"

                    Expect.stringContains
                        prompt
                        (header work + inlineText)
                        "the entire workspace allowance remains available"

                    Expect.stringEnds prompt ($"Project memory ({memoryPath}):\n{memory}") "full memory"
                    let raw = true

                    Expect.equal (instructionsFor root work Set.empty raw (Some session)) session "exact raw text")

            testCase "workspace memory paths use a bounded slug and canonical workspace identity"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-memory-path-" (fun root ->
                    let workdir =
                        Directory.CreateDirectory(Path.Combine(root, "--A space!" + String.replicate 35 "b")).FullName

                    let alias = Path.Combine(root, "alias")
                    Directory.CreateSymbolicLink(alias, workdir) |> ignore
                    let data = Path.Combine(root, "data")
                    let path = ProjectMemory.path data workdir

                    Expect.equal (ProjectMemory.path data (alias + "/")) path "an alias shares persistent notes"

                    Expect.equal (Path.GetFileName path) "MEMORY.md" "memory file name"
                    let folder = Path.GetFileName(Path.GetDirectoryName path |> nonNull)
                    Expect.isMatch folder "^A-space-[b]{24}-[0-9a-f]{12}$" "slug and hash"

                    let other = Path.Combine(root, "other", Path.GetFileName workdir)

                    Expect.notEqual (ProjectMemory.path data other) path "same names in different paths are isolated"

                    Expect.stringContains
                        (instructionsFor data workdir Set.empty false None)
                        ("Project memory file (user-maintained, read-only for the assistant): " + path)
                        "the path is visible before creation")

            testCase "workspace memory is limited to 200 lines and 16 KiB of whole UTF-8 characters"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-memory-bounds-" (fun root ->
                    let directory = ProjectMemory.directory root root
                    Directory.CreateDirectory directory |> ignore
                    let path = ProjectMemory.path root root
                    let note = "[Project memory truncated at 200 lines / 16 KiB.]"
                    let prefix = "Project memory (" + path + "):\n"

                    let read () =
                        let instructions = instructionsFor root root Set.empty false None
                        Expect.stringContains instructions prefix "memory is loaded"
                        instructions.Substring(instructions.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)

                    File.WriteAllText(path, String.concat "\r\n" [ for n in 1..201 -> sprintf "record %d" n ])
                    let lines = read ()
                    Expect.stringContains lines "record 200\r\n" "last retained line"
                    Expect.isFalse (lines.Contains "record 201") "extra line omitted"
                    Expect.stringEnds lines note "line truncation reported"

                    let retained = String('a', 16_383)
                    File.WriteAllText(path, retained + "éafter")
                    Expect.equal (read ()) (retained + "\n" + note) "a partial UTF-8 character is discarded"
                    File.WriteAllText(path, String('x', 16_384))
                    Expect.equal (read ()) (String('x', 16_384)) "the exact byte limit fits")

            testCase "memory links and directories are skipped and directory links grant no read scope"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-memory-links-" (fun root ->
                    let data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName
                    let outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName
                    let target = Path.Combine(outside, "MEMORY.md")
                    File.WriteAllText(target, "external contents")

                    let directory = ProjectMemory.directory data root
                    Directory.CreateDirectory directory |> ignore
                    let path = ProjectMemory.path data root
                    File.CreateSymbolicLink(path, target) |> ignore

                    let skipped () =
                        let instructions = instructionsFor data root Set.empty false None
                        Expect.stringContains instructions ("Project memory (" + path + ") was skipped") "skip note"
                        Expect.isFalse (instructions.Contains "external contents") "does not read through the link"

                    skipped ()
                    File.Delete path
                    Directory.CreateDirectory path |> ignore
                    skipped ()
                    Directory.Delete(directory, true)
                    Directory.CreateSymbolicLink(directory, outside) |> ignore
                    skipped ()

                    Expect.isError (ProjectMemory.resolveDirectory data root) "a link cannot extend the read scope")

            testCase "project memory has an explicit read scope"
            <| fun () ->
                Fixtures.withDirectorySync "galatea-memory-permission-" (fun root ->
                    let data = Path.Combine(root, "user-data")

                    let memory = ProjectMemory.resolveDirectory data root |> Result.defaultWith failtest

                    let scope =
                        {
                            worktreeRoot = None
                            directory = Some root
                            sessionDirectory = Path.Combine(data, "session")
                            projectMemory = Some memory
                            readablePaths = []
                            deniedPaths = [ data ]
                            extraDirs = []
                            readOnlyExtraPaths = []
                            protectedPaths = [ data ]
                            home = root
                        }

                    let path = ProjectMemory.path data root

                    let decide scope tool kind =
                        Permissions.decide
                            PermissionMode.Default
                            EscalationPolicy.Ask
                            Permissions.empty
                            scope
                            {
                                tool = tool
                                effect = kind
                                target = Target.Path path
                            }

                    let outside =
                        { scope with
                            directory = Some(Path.Combine(root, "workspace"))
                        }

                    Expect.equal
                        (decide outside "read" ToolEffect.ReadOnly)
                        Decision.Allow
                        "explicit workspace memory read scope"

                    Expect.equal
                        (decide scope "agent_manage" ToolEffect.IsolatedWrite)
                        Decision.Ask
                        "the memory read scope does not grant edit permission")
        ]

let private hostStatusTests =
    testList
        "host status and deletion/e2e"
        [
            testCaseTask "startup leaves an unrelated owner-only sibling directory intact"
            <| fun () ->
                Fixtures.withDirectory "session-collision" (fun root ->
                    let data = Path.Combine(root, "data")
                    AgentDirectory.initialize data
                    let sibling = data + "-tmp"
                    Fixtures.createPrivateDirectory sibling
                    let reports = Directory.CreateDirectory(Path.Combine(sibling, "reports"))
                    let saved = Path.Combine(reports.FullName, "report.txt")
                    File.WriteAllText(saved, "unrelated")
                    let config = Config.parse "{}" |> Result.defaultWith failtest
                    let services = fakeServices config [] (fun _ _ -> FakeModel().Adapter)

                    withService data config services (fun _ service ->
                        task {
                            Expect.isTrue
                                (service.Notices |> List.exists (fun text -> text.Contains "sweep"))
                                "the unsafe sweep was reported"

                            Expect.isError (SessionTemp.prepare sibling (SessionId "reports")) "no takeover"
                            Expect.equal (File.ReadAllText saved) "unrelated" "the sibling contents survived"

                            let status =
                                service.HostStatus(None, None, CancellationToken.None)
                                |> Result.defaultWith failtest

                            Expect.isNone status.sessions_dir_bytes "cannot measure a foreign root"
                        }))

            testCaseTask
                "startup sweeps abandoned scratch, compaction clears caches and close or deletion removes scratch"
            <| fun () ->
                Fixtures.withDirectory "session-scratch" (fun root ->
                    let data = Path.Combine(root, "data")
                    AgentDirectory.initialize data
                    let tempRoot = SessionTemp.root data |> Result.defaultWith failtest

                    let scratch id =
                        SessionTemp.prepare tempRoot id |> Result.defaultWith failtest

                    let active, closed =
                        use store = Store.Open(Config.storeDirectory data)

                        let create () =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let active = create ()
                        let closed = create ()
                        store.CloseSessions([ closed.id ], at)
                        store.Append(active.id, user "hello", at) |> ignore
                        store.Append(active.id, turn "hello back" [], at) |> ignore
                        active.id, closed.id

                    let files = scratch active
                    let closedFiles = scratch closed
                    let orphan = scratch (SessionId "orphan")
                    let preserved = Path.Combine(files, "saved")
                    let cache = Path.Combine(files, ".galatea-cache")
                    File.WriteAllText(preserved, "keep")
                    File.WriteAllText(Path.Combine(cache, "cached"), "cache")
                    Directory.CreateSymbolicLink(Path.Combine(cache, "link"), files) |> ignore
                    Directory.CreateSymbolicLink(Path.Combine(orphan, "link"), files) |> ignore
                    let outside = Path.Combine(tempRoot, "alias")
                    Directory.CreateSymbolicLink(outside, files) |> ignore
                    let config = Config.parse "{}" |> Result.defaultWith failtest
                    let model = FakeModel()
                    let services = fakeServices config [] (fun _ _ -> model.Adapter)

                    withService data config services (fun store service ->
                        task {
                            let size () =
                                let status =
                                    service.HostStatus(None, None, CancellationToken.None)
                                    |> Result.defaultWith failtest

                                status.sessions_dir_bytes

                            Expect.isFalse (Directory.Exists closedFiles) "closed Session was swept"
                            Expect.isFalse (Directory.Exists orphan) "orphan was swept"
                            Expect.isTrue (Directory.Exists outside) "sweep skipped the symlink"
                            Expect.equal (size ()) (Some 9L) "scratch and cache counted once"

                            model.Reply("summary", [])
                            service.Host.Compact active |> Result.defaultWith failtest
                            let! settled = service.Host.WhenIdle within
                            Expect.isTrue settled "compaction settled"
                            Expect.isFalse (Directory.Exists cache) "the entire cache was cleared"
                            Expect.equal (File.ReadAllText preserved) "keep" "user scratch survived compaction"
                            Expect.equal (size ()) (Some 4L) "only scratch remains"

                            service.Host.Close active
                            let! settled = service.Host.WhenIdle within
                            Expect.isTrue settled "close and cleanup settled"
                            Expect.isFalse (Directory.Exists files) "closed Session scratch was removed"

                            let stale = scratch closed
                            let! deleted = service.Host.Delete(closed, false)
                            Expect.equal deleted (Ok [ closed ]) "deleted a previously closed Session"
                            Expect.isNone (store.Session closed) "deleted Session no longer exists"
                            Expect.isFalse (Directory.Exists stale) "deletion retries cleanup"
                            Expect.equal (size ()) (Some 0L) "the remaining symlink is not counted"
                        }))

            testCaseTask "read-only tool directories are cleaned before a named Session is reused"
            <| fun () ->
                Fixtures.withDirectory "readonly-scratch" (fun root ->
                    task {
                        let data = Path.Combine(root, "data")
                        AgentDirectory.initialize data
                        let tempRoot = SessionTemp.root data |> Fixtures.ok
                        let selector = "build"
                        let name = SessionTarget.ofSelector selector
                        let id = SessionId name

                        let prepare () =
                            SessionTemp.prepare tempRoot id |> Fixtures.ok

                        let files = Path.Combine(tempRoot, name)
                        let cache = Path.Combine(files, ".galatea-cache")
                        let output = Path.Combine(files, "output")

                        let paths =
                            [
                                Path.Combine(cache, "modules"), 0o555
                                Path.Combine(cache, "objects"), 0o500
                                Path.Combine(cache, "index"), 0o400
                                output, 0o555
                            ]

                        let seed () =
                            prepare () |> ignore

                            for path, mode in paths do
                                Directory.CreateDirectory path |> ignore
                                File.WriteAllText(Path.Combine(path, "stale"), "old")
                                File.SetUnixFileMode(path, enum mode)

                        let config = Config.parse "{}" |> Fixtures.ok
                        let model = FakeModel()
                        let services = fakeServices config [] (fun _ _ -> model.Adapter)

                        try
                            seed ()

                            return!
                                withService data config services (fun store service ->
                                    task {
                                        let create () =
                                            service.Host.CreateSession(store, settings, id = id, selector = selector)
                                            |> Fixtures.ok
                                            |> ignore

                                        Expect.isFalse (Directory.Exists files) "startup swept abandoned scratch"
                                        create ()
                                        seed ()
                                        store.Append(id, user "build", at) |> ignore
                                        store.Append(id, turn "done" [], at) |> ignore
                                        model.Reply("summary", [])
                                        service.Host.Compact id |> Fixtures.ok
                                        let! settled = service.Host.WhenIdle within
                                        Expect.isTrue settled "compaction settled"
                                        Expect.isFalse (Directory.Exists cache) "compaction removed the cache"

                                        Expect.equal
                                            (File.ReadAllText(Path.Combine(output, "stale")))
                                            "old"
                                            "scratch kept"

                                        service.Host.Close id
                                        let! settled = service.Host.WhenIdle within
                                        Expect.isTrue settled "close settled"
                                        Expect.isFalse (Directory.Exists files) "close removed scratch"

                                        seed ()
                                        let! deleted = service.Host.Delete(id, false)
                                        Expect.equal deleted (Ok [ id ]) "delete succeeded"
                                        Expect.isFalse (Directory.Exists files) "delete removed scratch"
                                        create ()
                                        let fresh = prepare ()

                                        Expect.isEmpty
                                            (Directory.GetFiles(fresh, "*", SearchOption.AllDirectories))
                                            "no stale files"
                                    })
                        finally
                            for path, _ in paths do
                                if Directory.Exists path then
                                    File.SetUnixFileMode(path, enum 0o700)
                    })

            testCaseTask "status reports live facts and deletion cleans up closed and running subtrees"
            <| fun () ->
                Fixtures.withDirectory "host-status" (fun directory ->
                    task {
                        Galatea.App.Common.AgentDirectory.initialize directory
                        let storeDirectory = Config.storeDirectory directory

                        let closedRoot, closedChild =
                            use store = Store.Open storeDirectory

                            let create parent selector =
                                store.CreateSession(settings, Fixtures.lineageFor store parent selector, None, at)
                                |> Result.defaultWith failtest

                            let root =
                                store.CreateSession(
                                    settings,
                                    SessionLineage.Root(Some "archive"),
                                    Some "Archive",
                                    at,
                                    id = SessionId(SessionTarget.ofSelector "archive")
                                )
                                |> Result.defaultWith failtest

                            let child = create (Some root.id) None

                            for session, content in [ root, "abc"; child, "abcd" ] do
                                store.UpdateSession(session.id, fun session -> { session with closed = true })
                                |> ignore

                                let files = store.SessionDirectory session.id
                                Directory.CreateDirectory files |> ignore
                                File.WriteAllText(Path.Combine(files, "saved"), content)

                            root.id, child.id

                        let entered = tcs<unit>()
                        let failedCall = tcs<unit>()
                        let allowSpawn = tcs<unit>()
                        let spawnFinished = tcs<unit>()
                        let stopped = tcs<unit>()

                        let probe arguments = call arguments "probe" arguments

                        let model =
                            {
                                stream =
                                    fun request _ cancellation ->
                                        let reply calls =
                                            Task.FromResult(
                                                Ok
                                                    {
                                                        model = "fake"
                                                        parts = [ Part.Text "reply" ]
                                                        calls = calls
                                                        reasoning = None
                                                        native = None
                                                        usage =
                                                            { Usage.zero with
                                                                input = 10L
                                                                output = 5L
                                                            }
                                                        stop = StopReason.ToolUse
                                                    }
                                            )

                                        match request.messages.Head.body with
                                        | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _) ->
                                            reply [ probe "hold" ]
                                        | _ ->
                                            match List.last request.messages with
                                            | {
                                                  body = MessageBody.Input(Source.User, _)
                                              } -> reply [ probe "fail" ]
                                            | { body = MessageBody.Result("fail", _) } ->
                                                task {
                                                    failedCall.TrySetResult() |> ignore
                                                    do! allowSpawn.Task.WaitAsync(cancellation)

                                                    return!
                                                        reply [ call "agent" "agent_spawn" """{"prompt":"hold"}""" ]
                                                }
                                            | _ ->
                                                task {
                                                    spawnFinished.TrySetResult() |> ignore
                                                    do! Task.Delay(Timeout.Infinite, cancellation)
                                                    return failtest "expected cancellation"
                                                }
                            }

                        let configure (services: Services) =
                            let probe =
                                (services.tools.snapshot ()).adapters
                                |> List.find (fun tool -> tool.spec.name = "probe")

                            let probe =
                                { probe with
                                    run =
                                        fun context arguments cancellation ->
                                            task {
                                                if arguments = "fail" then
                                                    return ToolResult.ofOutcome (Outcome.Failed "probe failed")
                                                else
                                                    try
                                                        context.write "payload"
                                                        entered.SetResult()
                                                        do! Task.Delay(Timeout.Infinite, cancellation)
                                                        return ToolResult.ofOutcome (Outcome.Cancelled)
                                                    finally
                                                        stopped.SetResult()
                                            }
                                }

                            { services with
                                model = fun _ _ -> model
                                tools = Fixtures.fixedToolCatalog (ToolSnapshot.defaults [ probe ])
                            }

                        do!
                            backendWith configure directory (FakeModel()) (fun client workdir ->
                                task {
                                    let! reply = client.Ask(message "message" "live" workdir "start")
                                    let root, _, _ = acceptedOf reply

                                    let readStatus id =
                                        task {
                                            match! client.Ask(Request.HostStatus(id, None, None)) with
                                            | ServerFrame.Reply(_, HostReply.HostStatus(status)) -> return status
                                            | reply -> return failtestf "Expected status, got %O" reply
                                        }

                                    try
                                        do! failedCall.Task.WaitAsync within
                                        let! failed = readStatus "failed"

                                        Expect.equal
                                            (failed.sessions |> List.find (fun s -> s.session = root))
                                                .consecutive_tool_failures
                                            1
                                            "failed tool is counted"
                                    finally
                                        allowSpawn.TrySetResult() |> ignore

                                    do! entered.Task.WaitAsync within
                                    do! spawnFinished.Task.WaitAsync within

                                    let! budget =
                                        client.Ask(Request.Control("budget", ControlRequest.Budget(root, 500L)))

                                    acceptedOf budget |> ignore

                                    let! status = readStatus "before"

                                    let rootStatus =
                                        status.sessions |> List.find (fun session -> session.session = root)

                                    let child =
                                        status.sessions |> List.find (fun session -> session.parent = Some root)

                                    let task = child.tasks |> List.exactlyOne

                                    Expect.equal status.pid Environment.ProcessId "host PID"
                                    Expect.isGreaterThanOrEqual status.uptime_ms 0L "elapsed host time"
                                    Expect.equal status.connected_clients 1 "connected client"
                                    Expect.equal status.leaf_tasks_running 1 "the live leaf occupies a slot"
                                    Expect.equal status.leaf_tasks_pending 0 "no leaf waits on a slot"
                                    Expect.equal status.leaf_tasks_limit 16 "leaf capacity"

                                    Expect.equal
                                        status.db_bytes
                                        (FileInfo(Path.Combine(storeDirectory, "galatea.sqlite")).Length)
                                        "database bytes"

                                    Expect.equal
                                        status.wal_bytes
                                        (FileInfo(Path.Combine(storeDirectory, "galatea.sqlite-wal")).Length)
                                        "WAL bytes"

                                    Expect.equal status.sessions_dir_bytes (Some 14L) "archive and live output bytes"
                                    Expect.hasLength status.sessions 2 "the closed archive is omitted"
                                    Expect.equal rootStatus.selector "live" "root selector"
                                    Expect.isNone rootStatus.parent "root has no parent"
                                    Expect.equal rootStatus.workdir workdir "root working directory"

                                    Expect.equal
                                        rootStatus.consecutive_tool_failures
                                        0
                                        "successful spawn resets the failure streak"

                                    Expect.equal rootStatus.budget_limit (Some 500L) "configured budget"
                                    Expect.equal rootStatus.tokens_charged 45L "root and child charges"
                                    Expect.isTrue child.stepping "child is taking a model step"
                                    Expect.equal child.turn_steps 1 "child turn steps"
                                    Expect.equal child.state SessionRunState.Running "the child is active"
                                    Expect.equal task.name "probe" "running task name"
                                    Expect.isNonEmpty task.task_id "running task ID"
                                    Expect.equal task.state HostTaskState.Running "unfinished task state"

                                    Expect.isTrue
                                        (task.elapsed_ms |> Option.exists (fun elapsed -> elapsed >= 0L))
                                        "running task age"

                                    let! refusal = client.Ask(Request.DeleteSession("refuse", root, false))

                                    Expect.stringContains
                                        (problemOf refusal)
                                        "still open or active"
                                        "open subtree refusal"

                                    match refusal with
                                    | ServerFrame.Problem problem ->
                                        Expect.equal
                                            problem.code
                                            ProblemCode.ActiveSubtree
                                            "typed refusal requires force"
                                    | other -> failtestf "Expected active-subtree refusal, got %O" other

                                    Expect.isFalse stopped.Task.IsCompleted "refusal preserves the running task"

                                    let! archived =
                                        client.Ask(
                                            Request.DeleteSession(
                                                "archive",
                                                BackendProjection.sessionText closedRoot,
                                                false
                                            )
                                        )

                                    Expect.equal
                                        archived
                                        (ServerFrame.Reply(
                                            "archive",
                                            HostReply.Deleted(BackendProjection.sessionText closedRoot, 2)
                                        ))
                                        "closed subtree deletion"

                                    for closed in [ closedRoot; closedChild ] do
                                        let files =
                                            Path.Combine(
                                                storeDirectory,
                                                "sessions",
                                                BackendProjection.sessionText closed
                                            )

                                        Expect.isFalse (Directory.Exists files) "closed Session files removed"

                                    let! forced = client.Ask(Request.DeleteSession("force", root, true))

                                    Expect.equal
                                        forced
                                        (ServerFrame.Reply("force", HostReply.Deleted(root, 2)))
                                        "the active subtree is deleted"

                                    Expect.isTrue
                                        stopped.Task.IsCompletedSuccessfully
                                        "the leaf stops before deletion returns"

                                    let! status = readStatus "after"
                                    Expect.isEmpty status.sessions "only deleted Sessions were present"
                                    Expect.equal status.leaf_tasks_running 0 "leaf released"
                                    Expect.equal status.sessions_dir_bytes (Some 0L) "all Session files removed"
                                })
                    })
        ]

let private asyncDeletionTests =
    testList
        "asynchronous session deletion/integration"
        [
            for inGroup, name in
                [
                    true, "force deletion removes Group membership while waiting and after a stopping timeout"
                    false, "a deleting child leaves sibling and parent controls live"
                ] do
                testCaseTask name
                <| fun () ->
                    Fixtures.withDirectory "async-delete" (fun directory ->
                        let config = Config.parse "{}" |> Result.defaultWith failtest
                        let model = FakeModel()

                        let release = tcs<unit>()
                        let cancelling = tcs<unit>()
                        let entered = tcs<unit>()

                        let slow =
                            { tool "probe" ToolEffect.ReadOnly (fun _ ->
                                  Target.Path(Path.Combine(directory, "probe.txt"))) with
                                run =
                                    fun _ _ cancellation ->
                                        task {
                                            use _registration =
                                                cancellation.Register(fun () -> cancelling.TrySetResult() |> ignore)

                                            entered.SetResult()
                                            do! release.Task
                                            return ToolResult.ofOutcome (Outcome.Cancelled)
                                        }
                            }

                        let services = fakeServices config [ slow ] (fun _ _ -> model.Adapter)

                        withService (Path.Combine(directory, "data")) config services (fun store service ->
                            task {
                                let create () =
                                    service.Host.CreateSession(
                                        service.Store,
                                        { settings with
                                            workspace =
                                                Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                            profile = None
                                            rawPrompt = false
                                            tools = set [ "probe" ]
                                        }
                                    )
                                    |> Result.defaultWith failtest

                                let root = create ()

                                let deleting, unrelated =
                                    if inGroup then
                                        root, create ()
                                    else
                                        let at = DateTimeOffset.UtcNow

                                        let origin =
                                            store.Append(root.id, MessageBody.Notice "delegation", at).message.id

                                        let child () =
                                            store.CreateSession(
                                                root.settings,
                                                SessionLineage.Child(root.id, origin),
                                                None,
                                                at
                                            )
                                            |> Result.defaultWith failtest

                                        child (), child ()

                                let target = BackendProjection.sessionText deleting.id

                                let request id request =
                                    AgentRequests.handle service (Request.Group(id, request)) CancellationToken.None

                                let! group =
                                    task {
                                        if inGroup then
                                            let! created =
                                                request
                                                    "create"
                                                    (GroupRequest.Create(
                                                        "Work",
                                                        [
                                                            GroupMemberSpec.ExistingSession(
                                                                target,
                                                                Some "worker",
                                                                false
                                                            )
                                                        ]
                                                    ))

                                            match created with
                                            | Ok(ServerFrame.Reply(_, HostReply.Group(GroupReply.Saved id))) ->
                                                Expect.equal
                                                    (store.GroupOf deleting.id)
                                                    (Some(GroupId id))
                                                    "worker joined"

                                                return Some id
                                            | other -> return failtestf "Expected created Group, got %O" other
                                        else
                                            return None
                                    }

                                let checkMembership id =
                                    task {
                                        for group in Option.toList group do
                                            match! request id (GroupRequest.Subscribe(Some group)) with
                                            | Ok(ServerFrame.Reply(_,
                                                                   HostReply.Group(GroupReply.Subscribed(Some snapshot)))) ->
                                                Expect.exists
                                                    snapshot.members
                                                    (fun m ->
                                                        m.session_id = target
                                                        && m.state = Some SessionRunState.Closed)
                                                    "closed member cannot be woken before deletion finishes"
                                            | other -> failtestf "Expected Group, got %O" other
                                    }

                                model.Reply("running", [ call "probe" "probe" "{}" ])

                                match group with
                                | Some id ->
                                    service.Host.PostGroupMessage(
                                        GroupId id,
                                        "start",
                                        Galatea.Agent.GroupDispatch.All
                                    )
                                    |> Result.defaultWith failtest
                                    |> ignore
                                | None ->
                                    service.Host.Send(deleting.id, [ Part.Text "start" ])
                                    |> Result.defaultWith failtest
                                    |> ignore

                                let! _ = entered.Task.WaitAsync within

                                let stopping = service.DeleteSession(target, true)

                                try
                                    do! cancelling.Task.WaitAsync within
                                    Expect.isFalse stopping.IsCompleted "deletion awaits the cancelled work"

                                    Expect.isTrue
                                        (store.Session(deleting.id).Value.closed)
                                        "the subtree is closed before waiting"

                                    do! checkMembership "during"

                                    if not inGroup then
                                        let stop name session =
                                            let request =
                                                Request.Control(
                                                    name,
                                                    ControlRequest.Cancel(
                                                        BackendProjection.sessionText session.id,
                                                        None
                                                    )
                                                )

                                            (AgentRequests.handle service request CancellationToken.None)
                                                .WaitAsync(TimeSpan.FromSeconds 2.)

                                        let! siblingStop = stop "stop-sibling" unrelated
                                        let! parentStop = stop "stop-parent" root
                                        Expect.isOk siblingStop "the sibling can stop while deletion waits"
                                        Expect.isOk parentStop "the parent can stop while deletion waits"

                                    Expect.isError
                                        (service.Host.SendContext(
                                            deleting.id,
                                            Source.System "user-shell",
                                            [ Part.Text "blocked" ]
                                        ))
                                        "the closed Session rejects sends"

                                    let! admitted =
                                        service
                                            .ChangeSessions(
                                                [ unrelated.id ],
                                                fun () ->
                                                    service.Host.SendContext(
                                                        unrelated.id,
                                                        Source.System "user-shell",
                                                        [ Part.Text "unrelated input" ]
                                                    )
                                            )
                                            .WaitAsync(TimeSpan.FromSeconds 2.)

                                    Expect.isOk admitted "another Session can take the shared lock and accept input"
                                    let! duplicate = service.DeleteSession(target, true)

                                    Expect.equal
                                        duplicate
                                        (Error DeleteSessionError.Stopping)
                                        "overlapping deletion cannot remove a reused ID"

                                    if inGroup then
                                        let! timedOut = stopping.WaitAsync within

                                        Expect.equal
                                            timedOut
                                            (Error DeleteSessionError.Stopping)
                                            "blocked work outlives the idle wait"

                                        Expect.isSome
                                            (store.Session deleting.id)
                                            "the closed row remains available for retry"

                                        do! checkMembership "after"
                                finally
                                    release.TrySetResult() |> ignore

                                let! removed =
                                    if inGroup then
                                        service.DeleteSession(target, true)
                                    else
                                        stopping

                                Expect.equal
                                    removed
                                    (Ok(deleting.id, 1))
                                    "work is joined before the record is removed"

                                Expect.isSome (store.Session unrelated.id) "the unrelated Session remains"
                            }))
        ]

let private skillRetentionTests =
    testList
        "Skill compaction/unit"
        [
            testCase "only successful named loads are protected, independent of later names or reused IDs"
            <| fun () ->
                let result text =
                    MessageBody.Result("call", TaskReply.Finished(toolText text))

                let skill args = turn "" [ call "call" "skill" args ]

                let text = String('s', 2_000)
                let newest = String('n', 2_000)
                let named = skill """{"name":"guide"}"""
                let listing = skill "{}"
                let bodies = [ named; result text; listing; result text; named; result newest ]

                let messages =
                    linear (bodies @ List.replicate 6 (MessageBody.Notice "later"))
                    |> _.chain
                    |> List.map _.message

                let plan = Context.selectMicrocompaction SkillTool.loadedName None messages
                Expect.equal (plan |> Option.map _.cutoff) (Some messages[5].id) "cutoff covers the newest Skill"
                let pin = Context.applyMicrocompact plan messages
                let (MessageId olderId) = messages[1].id

                Expect.stringContains
                    (Transcript.formatBody pin[1].body)
                    olderId
                    "superseded result names its exact message ID"

                Expect.notEqual pin[3] messages[3] "catalog listing drops"
                Expect.equal pin[5] messages[5] "newest named instructions stay verbatim"

                let failed =
                    MessageBody.Result("call", TaskReply.Finished(Outcome.Failed "failed to load"))

                let appended =
                    linear (
                        [ named; failed; named; result text; listing; result text ]
                        @ List.replicate 6 (MessageBody.Notice "later")
                    )
                    |> _.chain
                    |> List.map _.message
                    |> List.map (fun m ->
                        { m with
                            id = MessageId(Guid.NewGuid().ToString("N"))
                        })

                let extended = messages @ appended
                let advanced = Context.selectMicrocompaction SkillTool.loadedName plan extended

                Expect.equal
                    (advanced |> Option.map _.cutoff)
                    (Some appended[5].id)
                    "an eligible later result advances the cutoff"

                let compacted = Context.applyMicrocompact advanced extended
                Expect.equal (List.take messages.Length compacted) pin "advancing preserves the existing plan"
                Expect.equal compacted[messages.Length + 3] appended[3] "the newest appended Skill is protected"
        ]

let private sideQuestionTransportTests =
    let factory (model: FakeModel) query : ServiceFactory =
        fun directory config token ->
            task {
                let! services = Fixtures.services directory config token

                return
                    services
                    |> Result.map (fun value ->
                        { value with
                            model = fun _ _ -> model.Adapter
                            availableModels = query
                        })
            }

    let discovery root =
        let entered = tcs<unit>()
        let release = tcs<unit>()

        let query
            (provider: Providers.ProviderDefinition)
            (cancellation: CancellationToken)
            : Task<Result<AvailableModel list, string>> =
            task {
                Expect.equal
                    provider
                    (Providers.ProviderDefinition.ChatGpt(
                        ProviderKind.ChatGpt.defaultBaseUrl,
                        Path.Combine(root, "host", "chatgpt", "default.json")
                    ))
                    "host owns default auth path"

                entered.SetResult()
                do! release.Task.WaitAsync cancellation

                return
                    Ok
                        [
                            {
                                slug = "remote"
                                display_name = "Remote model"
                                reasoning_levels = None
                                context_window = None
                                default_reasoning_level = None
                            }
                        ]
            }

        query, entered.Task, release

    let exercise
        (model: FakeModel)
        root
        (entered: Task)
        (release: TaskCompletionSource<unit>)
        (connection: IClientConnection)
        =
        task {
            let hold () =
                let entered = tcs<unit>()
                let cancelled = tcs<unit>()
                let release = tcs<unit>()

                model.ReplyAsync(fun _ token ->
                    task {
                        try
                            entered.SetResult()
                            do! release.Task.WaitAsync token

                            return ModelFixture.turn "fake" "private answer" [] Usage.zero
                        finally
                            if token.IsCancellationRequested then
                                cancelled.TrySetResult() |> ignore
                    })

                entered.Task, cancelled.Task, release

            let client = Client connection
            use requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

            let send request =
                client.Ask(request, cancellation = requestTimeout.Token)

            let wait (signal: Task) description =
                task {
                    try
                        do! signal.WaitAsync requestTimeout.Token
                    with :? OperationCanceledException when requestTimeout.IsCancellationRequested ->
                        failtestf "%s. Replies: %O" description (List.choose Response.requestId client.Received)
                }

            let discovery =
                send (Request.Settings("model-list", SettingsRequest.AvailableModels None))

            do! wait entered "model discovery reached the provider"

            match! send (Request.Settings("read-during-discovery", SettingsRequest.Get None)) with
            | ServerFrame.Reply("read-during-discovery", HostReply.Settings(_)) -> ()
            | other -> failtestf "Expected settings request to finish before model discovery, got %O" other

            release.SetResult()

            match! discovery with
            | ServerFrame.Reply("model-list", HostReply.AvailableModels(reply)) ->
                Expect.equal
                    reply.models
                    [
                        {
                            slug = "remote"
                            display_name = "Remote model"
                            reasoning_levels = None
                            context_window = None
                            default_reasoning_level = None
                        }
                    ]
                    "remote reply"
            | other -> failtestf "Expected correlated model discovery, got %O" other

            model.Reply("main answer", [])
            let! _ = client.Subscribe(Some "main")

            let! receipt = send (message "first" "main" root "main question")

            let session, _, sequence = acceptedOf receipt
            let! _ = client.Idle(session, sequence + 1L)

            let entered, cancelled, _ = hold ()

            let waiting = send (Request.Btw("stop-side", session, "slow question"))

            do! wait entered "first side question reaches the provider"
            let! status = send (Request.HostStatus("while-held", None, None))

            match status with
            | ServerFrame.Reply(_, HostReply.HostStatus _) -> ()
            | other -> failtestf "expected status while the side question is held, got %O" other

            let! stopped = send (Request.Control("stop", ControlRequest.Cancel(session, None)))

            acceptedOf stopped |> ignore
            do! wait cancelled "Stop cancels the provider"

            match! waiting with
            | ServerFrame.Problem problem -> Expect.stringContains problem.text "cancelled" "correlated refusal"
            | other -> failtestf "expected cancelled side question, got %O" other

            let entered, _, release = hold ()
            let side = send (Request.Btw("queued-side", session, "second slow question"))
            do! wait entered "second side question reaches the provider"

            let! queued = send (toSession "queued" session "question for the main turn")
            let _, input, position = acceptedOf queued
            Expect.hasLength model.Requests 3 "the accepted message waits for the held side question"

            model.Reply("queued answer", [])
            release.SetResult()
            let! reply = side

            Expect.equal
                reply
                (ServerFrame.Reply("queued-side", HostReply.Btw(session, "private answer")))
                "correlated side reply"

            let! _ =
                client.WaitFor(
                    (function
                    | ServerFrame.Event(HostEvent.Message {
                                                              session = target
                                                              parent = Some parent
                                                              body = MessageContent.Assistant(content, _, _)
                                                          }) when
                        target = session
                        && parent = input
                        && content.parts = [ HistoryPart.Text "queued answer" ]
                        ->
                        Some()
                    | _ -> None),
                    "the queued message gets its answer after the slot releases",
                    cancellation = requestTimeout.Token
                )

            let! _ = client.Idle(session, position + 1L)

            let! created =
                send (
                    Request.Group(
                        "create",
                        GroupRequest.Create(
                            "Side question",

                            [ GroupMemberSpec.ExistingSession(session, Some "worker", false) ]
                        )
                    )
                )

            let group =
                match created with
                | ServerFrame.Reply(_, HostReply.Group(GroupReply.Saved group)) -> group
                | other -> failtestf "expected a Group, got %O" other

            match! send (Request.Group("Group-details", GroupRequest.Subscribe(Some group))) with
            | ServerFrame.Reply(_, HostReply.Group(GroupReply.Subscribed(Some _))) -> ()
            | other -> failtestf "expected a Group subscription, got %O" other

            let! refused =
                send (Request.Btw("group-side", session, "private Group member question"))

            Expect.equal
                (problemOf refused)
                "This Session belongs to a Group; post in the Group instead."
                "grouped Sessions refuse side questions"

            model.Reply("Group answer", [])

            let! posted =
                send (
                    Request.Group(
                        "post",
                        GroupRequest.Post(group, "@worker please reply", Galatea.Protocol.GroupDispatch.All)
                    )
                )

            match posted with
            | ServerFrame.Reply(_, HostReply.Group(GroupReply.Posted _)) -> ()
            | other -> failtestf "expected a correlated post receipt, got %O" other

            let! _ =
                client.WaitFor(
                    (function
                    | ServerFrame.Event(HostEvent.GroupMessage message) when
                        message.group_id = group
                        && message.sender.sessionId = Some session
                        && message.content = "Group answer"
                        ->
                        Some message
                    | _ -> None),
                    "the member answers the Group post",
                    cancellation = requestTimeout.Token
                )

            model.Reply("ready", [])
            let! _ = client.Subscribe(Some "side-disconnect")

            let! receipt =
                send (message "start-disconnect" "side-disconnect" root "start a standalone Session")

            let standalone, _, sequence = acceptedOf receipt
            let! _ = client.Idle(standalone, sequence + 1L)

            let entered, cancelled, _ = hold ()

            let! sent =
                connection.Send(Request.Btw("disconnect-side", standalone, "last slow question"), requestTimeout.Token)

            Expect.isOk sent "the last side question was sent"
            do! wait entered "last side question reaches the provider"
            do! connection.Close()
            do! wait cancelled "disconnect cancels the provider"
        }

    testList
        "side-question transport"
        [
            testList
                "integration"
                [
                    testCaseTask
                        "one socket can cancel a side question, refuse /btw in a Group, and disconnect in flight"
                    <| fun () ->
                        Fixtures.withDirectory "side-socket" (fun root ->
                            task {
                                let directory = Path.Combine(root, "host")
                                let model = FakeModel()
                                let query, entered, release = discovery root
                                use stop = new CancellationTokenSource()

                                let ready = tcs<unit>()

                                let server =
                                    AgentBackend.start
                                        (factory model query)
                                        directory
                                        None
                                        ignore
                                        (fun () -> ready.SetResult())
                                        stop.Token

                                do!
                                    withAsyncCleanup
                                        (fun () ->
                                            task {
                                                let! first = Task.WhenAny(ready.Task, server).WaitAsync within

                                                if obj.ReferenceEquals(first, server) then
                                                    let! result = server
                                                    result |> Result.defaultWith failtest
                                                    failtest "The host stopped before listening."

                                                let! result =
                                                    SocketClientConnection.AttachRunning(directory, stop.Token)

                                                let connection = result |> Result.defaultWith failtest

                                                do!
                                                    withAsyncCleanup
                                                        (fun () -> exercise model root entered release connection)
                                                        (fun () -> task { do! connection.Close() })
                                            })
                                        (fun () ->
                                            task {
                                                stop.Cancel()
                                                let! _ = server.WaitAsync within
                                                return ()
                                            })
                            })
                ]

        ]

let private subscriptionTests =
    testList
        "session subscriptions/integration"
        [
            testCaseTask "a bounded handshake and explicit subscriptions isolate first-turn details"
            <| fun () ->
                Fixtures.withDirectory "subscriptions" (fun root ->
                    task {
                        let directory = Path.Combine(root, "data")
                        let storeDirectory = Config.storeDirectory directory
                        Galatea.App.Common.AgentDirectory.initialize directory

                        let model = FakeModel()

                        model.Reply("starting", [ call "probe" "probe" "file" ])

                        model.Reply("finished", [])

                        let retired, other =
                            use store = Store.Open storeDirectory

                            let create selector =
                                store.CreateSession(
                                    { settings with
                                        workspace = Galatea.Agent.Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                                    },
                                    SessionLineage.Root(Some selector),
                                    None,
                                    at,
                                    id = SessionId(SessionTarget.ofSelector selector)
                                )
                                |> Result.defaultWith failtest

                            let retired = create "retired"

                            store.UpdateSession(retired.id, fun session -> { session with closed = true })
                            |> ignore

                            retired, create "other"

                        let factory: ServiceFactory =
                            fun _ configuration _ ->
                                let config = configuration.Current

                                Ok
                                    {
                                        model = fun _ _ -> model.Adapter
                                        availableModels = fun _ _ -> Task.FromResult(Ok [])
                                        tools =
                                            Fixtures.fixedToolCatalog
                                                {
                                                    adapters =
                                                        [
                                                            tool "probe" ToolEffect.ReadOnly (fun _ ->
                                                                Target.Path(Path.Combine(root, "file")))
                                                        ]
                                                    shell = None
                                                }
                                        stop = HookRunner.stop config.hooks

                                        close = fun () -> Task.CompletedTask
                                    }
                                |> Task.FromResult

                        use stop = new CancellationTokenSource()

                        let ready = tcs<unit>()

                        let server =
                            AgentBackend.start factory directory None ignore (fun () -> ready.SetResult()) stop.Token

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! first = Task.WhenAny(ready.Task, server).WaitAsync within

                                        if obj.ReferenceEquals(first, server) then
                                            let! result = server
                                            result |> Result.defaultWith failtest

                                        let connect () =
                                            task {
                                                let! result =
                                                    SocketClientConnection.AttachRunning(directory, stop.Token)

                                                return result |> Result.defaultWith failtest
                                            }

                                        let! first = connect ()
                                        let! second = connect ()

                                        do!
                                            withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let a, b = Client first, Client second
                                                        let! selectedA = a.Subscribe(Some "first-root")

                                                        let! selectedB =
                                                            b.Subscribe(Some(BackendProjection.sessionText other.id))

                                                        Expect.equal
                                                            selectedB
                                                            (Some(BackendProjection.sessionText other.id))
                                                            "canonical ID retained"

                                                        let sessionIds (client: Client) =
                                                            client.Received
                                                            |> List.choose (function
                                                                | ServerFrame.Event(HostEvent.SummaryUpdated entry) ->
                                                                    Some entry.snapshot.session
                                                                | _ -> None)

                                                        Expect.isEmpty
                                                            (sessionIds a)
                                                            "A does not receive an unsolicited directory"

                                                        Expect.isEmpty
                                                            (sessionIds b)
                                                            "B does not receive an unsolicited directory"

                                                        let! baseline =
                                                            a.Ask(Request.Sessions("baseline", SessionsQuery.empty))

                                                        match baseline with
                                                        | ServerFrame.Reply(_, HostReply.Sessions(page)) ->
                                                            Expect.equal
                                                                (page.entries |> List.map _.snapshot.session)
                                                                [ BackendProjection.sessionText other.id ]
                                                                "explicit listing reads only open Sessions"
                                                        | frame -> failtestf "Expected Sessions, got %O" frame

                                                        let! receipt =
                                                            a.Ask(message "m1" "first-root" root "first user input")

                                                        let session, input, sequence = acceptedOf receipt

                                                        Expect.equal
                                                            selectedA
                                                            (Some session)
                                                            "the selector resolves before creation"

                                                        let! _ = a.Idle(session, sequence + 1L)
                                                        model.Reply("private socket answer", [])

                                                        let! side =
                                                            a.Ask(
                                                                Request.Btw(
                                                                    "side",
                                                                    session,
                                                                    "private socket question"
                                                                )
                                                            )

                                                        Expect.equal
                                                            side
                                                            (ServerFrame.Reply(
                                                                "side",
                                                                HostReply.Btw(session, "private socket answer")
                                                            ))
                                                            "socket reply belongs to caller"

                                                        let! _ = b.Ask(Request.HostStatus("barrier", None, None))

                                                        Expect.isFalse
                                                            (b.Received |> List.contains side)
                                                            "reply was not broadcast"

                                                        let details client =
                                                            (client: Client).Received
                                                            |> List.filter (fun notification ->
                                                                NotificationRouting.detailSession notification =
                                                                    Some session)

                                                        let detail = details a

                                                        Expect.isTrue
                                                            (detail
                                                             |> List.exists (function
                                                                 | ServerFrame.Event(HostEvent.Message m) ->
                                                                     m.id = input
                                                                 | _ -> false))
                                                            "the first stored input reaches A"

                                                        Expect.isTrue
                                                            (detail
                                                             |> List.exists (function
                                                                 | ServerFrame.Event(HostEvent.Delta(_,
                                                                                                     Some after,
                                                                                                     _,
                                                                                                     _)) ->
                                                                     after = input
                                                                 | _ -> false))
                                                            "the first streamed delta reaches A"

                                                        Expect.isTrue
                                                            (detail
                                                             |> List.exists (function
                                                                 | ServerFrame.Event(HostEvent.Task t) ->
                                                                     t.name = "probe"
                                                                 | _ -> false))
                                                            "the task stream reaches A"

                                                        Expect.isEmpty (details b) "B receives none of A's details"

                                                        Expect.contains
                                                            (sessionIds b)
                                                            session
                                                            "B receives metadata for A's Session"

                                                        let! listing =
                                                            b.Ask(
                                                                Request.Sessions(
                                                                    "archived",
                                                                    { SessionsQuery.empty with
                                                                        include_ended = true
                                                                    }
                                                                )
                                                            )

                                                        match listing with
                                                        | ServerFrame.Reply(_, HostReply.Sessions(page)) ->
                                                            Expect.contains
                                                                (page.entries |> List.map _.snapshot.session)
                                                                (BackendProjection.sessionText retired.id)
                                                                "explicit listing includes the archived Session"
                                                        | _ -> failtestf "Expected Sessions, got %O" listing

                                                        let! cleared = a.Subscribe None
                                                        Expect.isNone cleared "unsubscribe clears the current target"
                                                        let before = (details a).Length
                                                        let observed = a.Received.Length
                                                        model.Reply("more", [])
                                                        let! next = b.Ask(toSession "m2" session "next")
                                                        let _, _, nextSequence = acceptedOf next

                                                        let! _ =
                                                            a.WaitFor(
                                                                (function
                                                                | ServerFrame.Event(HostEvent.SummaryUpdated {
                                                                                                                 snapshot = s
                                                                                                             }) when
                                                                    s.session = session
                                                                    && s.state = SessionRunState.Idle

                                                                    ->
                                                                    Some()
                                                                | _ -> None),
                                                                "idle summary after unsubscribe",
                                                                observed
                                                            )

                                                        let! _ =
                                                            a.Ask(
                                                                Request.HostStatus(
                                                                    "unsubscribed-barrier",
                                                                    None,
                                                                    None
                                                                )
                                                            )

                                                        Expect.isGreaterThan
                                                            nextSequence
                                                            sequence
                                                            "the second input was accepted"

                                                        Expect.hasLength
                                                            (details a)
                                                            before
                                                            "unsubscribe keeps details private"

                                                        let! stopped = a.Ask(Request.QuitAgent "quit")

                                                        Expect.equal
                                                            stopped
                                                            (ServerFrame.Reply("quit", HostReply.Quitting))
                                                            "A confirms shutdown"

                                                        let! _ =
                                                            b.WaitFor(
                                                                (function
                                                                | ServerFrame.Event HostEvent.Stopping -> Some()
                                                                | _ -> None),
                                                                "B receives the global shutdown notification"
                                                            )

                                                        return ()
                                                    })
                                                (fun () ->
                                                    task {
                                                        do! first.Close()
                                                        do! second.Close()
                                                    })
                                    })
                                (fun () ->
                                    task {
                                        stop.Cancel()
                                        let! result = server.WaitAsync within
                                        Expect.isOk result "the socket host stops cleanly"
                                    })
                    })
        ]

let private withComposedHost (model: FakeModel) (config: string) body =
    Fixtures.withDirectory "shell-host" (fun directory ->
        task {
            let data = Directory.CreateDirectory(Path.Combine(directory, "state")).FullName
            let work = Directory.CreateDirectory(Path.Combine(directory, "work")).FullName
            File.WriteAllText(Config.configurationPath data, config)

            let factory data config cancellation =
                task {
                    let! services = Composition.services data config cancellation

                    return
                        services
                        |> Result.map (fun services ->
                            { services with
                                model = fun _ _ -> model.Adapter
                            })
                }

            let! result =
                TestAgentBackend.withClient factory data (body data work) CancellationToken.None

            Expect.isOk result "composed host"
        })

let private withShellHost model config body =
    withComposedHost model config (fun data work connection _ ->
        task {
            let client = Client connection
            let! _ = client.Subscribe(Some "main")
            do! body data work client
            return Ok()
        })

let private shellHostSettings client operation =
    askSettings client (Guid.NewGuid().ToString("N")) operation

let private updateShellPolicy client enabled otherEdits =
    task {
        let! current = shellHostSettings client (SettingsRequest.Get None)

        let permissions = defaultArg current.config.permissions PermissionsDto.empty

        return!
            shellHostSettings
                client
                (SettingsRequest.Update(
                    current.version,
                    ConfigurationSection.Permissions(
                        Some
                            { permissions with
                                allow_unsandboxed = Some enabled
                            }
                    )
                    :: otherEdits
                ))
    }

let private shellHostTests =
    testList
        "host shell/e2e"
        [
            testCaseTask "print --tools read,apply_patch edits without shell and projects a native diff"
            <| fun () ->
                let model = FakeModel()

                withComposedHost model "{}" (fun _ work connection ct ->
                    task {
                        let file = Path.Combine(work, "note")
                        File.WriteAllText(file, "before\n")
                        let read = """{"path":"note"}"""
                        let patch = """{"path":"note","patch":"@@\n-before\n+after"}"""
                        model.Reply("", [ call "first" "read" read ])
                        model.Reply("", [ call "edit" "apply_patch" patch ])
                        model.Reply("", [ call "last" "read" read ])
                        model.Reply("done", [])

                        let options =
                            match
                                CliArgs.parse
                                    work
                                    [| "-p"; "--tools"; "read,apply_patch"; "--output-format"; "json"; "edit" |]
                            with
                            | Ok(CliInvocation.Print options) -> options
                            | _ -> failtest "expected print options"

                        use writer = new StringWriter()
                        let output = PrintClient.RunOutput(options.format, writer)
                        let! result = PrintClient.run options "edit" output connection ct
                        Expect.isOk result "headless turn"
                        output.Finish result
                        use envelope = JsonDocument.Parse(writer.ToString())
                        let session = envelope.RootElement.GetProperty("session_id").GetString() |> nonNull
                        Expect.equal (File.ReadAllText file) "after\n" "edit committed"
                        Expect.hasLength model.Requests 4 "complete scripted turn"

                        for request in model.Requests do
                            Expect.equal
                                (request.tools |> List.map _.name)
                                [ "apply_patch"; "read" ]
                                "selected schemas"

                            Expect.stringContains request.instructions "start each hunk" "patch guidance"

                        let! page = askConversation (Client connection) "history" session ct

                        let subject =
                            page.messages
                            |> List.pick (fun record ->
                                match record.body with
                                | MessageContent.Assistant(_, _, [ call ]) when call.name = "apply_patch" ->
                                    call.subject
                                | _ -> None)

                        Expect.equal subject "note" "path survives projection"

                        let diff =
                            page.messages
                            |> List.pick (fun record ->
                                match record.body with
                                | MessageContent.Result("edit", ToolReply.Finished outcome) -> outcome.diff
                                | _ -> None)

                        Expect.equal diff.text "--- a/note\n+++ b/note\n@@ -1,1 +1,1 @@\n-before\n+after\n" "wire diff"
                        Expect.isTrue diff.complete "inline"
                        let items = RecordProjection.items page.messages page.tasks
                        let edit = items |> List.find (fun item -> item.diff.IsSome)

                        Expect.stringContains
                            (ToolPresentation.diffText edit |> Option.get)
                            ("```diff\n" + diff.text)
                            "TUI diff fence"

                        for value in [ "before"; "after" ] do
                            Expect.exists
                                items
                                (fun item -> item.kind = ItemKind.Tool && item.text.Contains value)
                                "read output"

                        return Ok()
                    })

            for operation in [ "update"; "reload"; "read" ] do
                testCaseTask (operation + " refreshes the live shell, frozen instructions and input anchor")
                <| fun () ->
                    let model = FakeModel()

                    let initiallyEnabled = operation <> "read"

                    let startup =
                        if initiallyEnabled then
                            "{}"
                        else
                            """{"permissions":{"allow_unsandboxed":false}}"""

                    withShellHost model startup (fun data work client ->
                        task {
                            let guide = Path.Combine(work, "AGENTS.md")
                            File.WriteAllText(guide, "initial fixture instructions")
                            model.Reply("initial", [])
                            let! first = client.Ask(message "first" "main" work "hello")
                            let session, _, position = acceptedOf first
                            let! _ = client.Idle(session, position + 1L)

                            let context () =
                                task {
                                    match!
                                        client.Ask(
                                            Request.ReadHistory(
                                                Guid.NewGuid().ToString("N"),
                                                {
                                                    session = session
                                                    view = HistoryReadView.Context
                                                }
                                            )
                                        )
                                    with
                                    | ServerFrame.Reply(_, HostReply.History(_, HistoryReply.Context breakdown)) ->
                                        return breakdown
                                    | other -> return failtestf "expected context, got %O" other
                                }

                            let shellCatalog () =
                                task {
                                    match!
                                        client.Ask(
                                            Request.Settings(
                                                Guid.NewGuid().ToString("N"),
                                                SettingsRequest.Capabilities(
                                                    CapabilityQuery.create
                                                        {
                                                            session_id = Some session
                                                            profile = None
                                                            query = "shell"
                                                            page_size = 20
                                                            cursor = None
                                                        }
                                                    |> Result.defaultWith (invalidArg "query")
                                                )
                                            )
                                        )
                                    with
                                    | ServerFrame.Reply(_, HostReply.Capabilities(page)) ->
                                        let tool = page.entries |> List.find (fun entry -> entry.name = "shell")
                                        Expect.isTrue tool.selected "shell stays selected"
                                        return tool.description
                                    | other -> return failtestf "expected capabilities, got %O" other
                                }

                            let tool name (request: ModelRequest) =
                                request.tools |> List.find (fun spec -> spec.name = name)

                            let offered spec =
                                use schema = JsonDocument.Parse (spec: ToolSpec).schema
                                schema.RootElement.GetProperty("properties").TryGetProperty "unsandboxed" |> fst

                            Expect.equal
                                (offered (tool "shell" model.Requests.Head))
                                initiallyEnabled
                                "initial shell schema"

                            if operation = "update" then
                                File.WriteAllText(
                                    Config.configurationPath data,
                                    """{"mcp":[{"prefix":"pending","command":"/bin/false"}]}"""
                                )

                                let skill = Directory.CreateDirectory(Path.Combine(data, "skills", "pending"))

                                File.WriteAllText(
                                    Path.Combine(skill.FullName, "SKILL.md"),
                                    "---\nname: pending\ndescription: Pending discovery\n---\nLocal skill"
                                )

                                let! _ = updateShellPolicy client true []
                                ()

                            for enabled in [ not initiallyEnabled; initiallyEnabled ] do
                                let! frozen = context ()

                                Expect.isTrue frozen.anchored_to_reported "previous turn reported usage"

                                let beforeChange = client.Received.Length
                                // Distinct lengths make a rendered guide change visible in the instruction estimate.
                                let marker =
                                    sprintf
                                        "new fixture instructions %b %s"
                                        enabled
                                        (String('x', (if enabled then 256 else 512)))

                                File.WriteAllText(guide, marker)
                                let! unchanged = context ()

                                Expect.equal
                                    unchanged.system_instructions_tokens
                                    frozen.system_instructions_tokens
                                    "previous request froze instructions"

                                if operation = "update" then
                                    let! _ = updateShellPolicy client enabled []

                                    match!
                                        client.Ask(
                                            Request.Settings("pending-" + string enabled, SettingsRequest.Get None)
                                        )
                                    with
                                    | ServerFrame.Reply(_, HostReply.Settings(view)) ->
                                        Expect.isTrue view.restart_required "unloaded MCP edit remains pending"
                                    | other -> failtestf "expected settings, received %O" other
                                else
                                    File.WriteAllText(
                                        Config.configurationPath data,
                                        TestJson.text (
                                            TestJson.objectValue
                                                [
                                                    "permissions",
                                                    box ((TestJson.objectValue [ "allow_unsandboxed", box (enabled) ]))
                                                ]
                                        )
                                    )

                                    let request =
                                        if operation = "read" then
                                            SettingsRequest.Get None
                                        else
                                            SettingsRequest.Reload

                                    let! settings = shellHostSettings client request

                                    Expect.equal
                                        settings.config.permissions.Value.allow_unsandboxed
                                        (Some enabled)
                                        "external edit observed"

                                let! _ =
                                    client.WaitFor(
                                        (function
                                        | ServerFrame.Event(HostEvent.Session snapshot) when snapshot.session = session ->
                                            Some snapshot
                                        | _ -> None),
                                        "updated Session snapshot",
                                        after = beforeChange
                                    )

                                let! refreshed = context ()
                                Expect.isFalse refreshed.anchored_to_reported "previous usage anchor invalidated"

                                Expect.notEqual
                                    refreshed.system_instructions_tokens
                                    frozen.system_instructions_tokens
                                    "previous instructions discarded"

                                let! description = shellCatalog ()
                                Expect.equal (description.Contains "unsandboxed") enabled "catalog description"

                                if operation = "read" then
                                    let! reloaded = shellHostSettings client SettingsRequest.Reload
                                    let! saved = updateShellPolicy client enabled []

                                    Expect.equal
                                        saved.config.permissions
                                        reloaded.config.permissions
                                        "reload and update agree with the first read"

                                    let! resulting = shellCatalog ()

                                    Expect.equal
                                        resulting
                                        description
                                        "reload and update keep the shell schema in sync"

                                model.Reply("done", [])
                                let! receipt = client.Ask(toSession ("next-" + string enabled) session "continue")
                                let _, _, sequence = acceptedOf receipt
                                let! _ = client.Idle(session, sequence + 1L)
                                let request = List.last model.Requests

                                Expect.equal
                                    (offered (tool "shell" request))
                                    enabled
                                    "next turn uses the updated schema"

                                if operation = "update" then
                                    Expect.equal
                                        (tool "skill" request)
                                        (tool "skill" model.Requests.Head)
                                        "shell refresh did not rescan skills"

                                Expect.stringContains request.instructions marker "new guide is frozen"
                        })

            testCaseTask "failed required MCP updates and reloads still refresh the root shell and frozen instructions"
            <| fun () ->
                let model = FakeModel()

                withShellHost model "{}" (fun data work client ->
                    task {
                        let guide = Path.Combine(work, "AGENTS.md")

                        let checkTurn request enabled marker =
                            task {
                                model.Reply("done", [])
                                let! receipt = client.Ask request
                                let session, _, sequence = acceptedOf receipt
                                let! _ = client.Idle(session, sequence + 1L)
                                let turn = List.last model.Requests
                                let shell = turn.tools |> List.find (fun spec -> spec.name = "shell")
                                use schema = JsonDocument.Parse shell.schema

                                let offered =
                                    schema.RootElement.GetProperty("properties").TryGetProperty "unsandboxed" |> fst

                                Expect.equal offered enabled "root shell reflects the saved permission"
                                Expect.stringContains turn.instructions marker "root Session uses fresh instructions"
                                return session
                            }

                        File.WriteAllText(guide, "initial instructions")

                        let! session =
                            checkTurn (message "first" "main" work "hello") true "initial instructions"

                        let broken = McpMountDto.Stdio("broken", Some true, None, "/bin/false", None, None)

                        File.WriteAllText(guide, "after failed update")

                        let! saved =
                            updateShellPolicy client false [ ConfigurationSection.Mcp(Some [ broken ]) ]

                        Expect.isTrue saved.restart_required "failed mount is pending after update"

                        Expect.stringContains
                            (String.concat "\n" (defaultArg saved.notices []))
                            "Required MCP broken:"
                            "update reports the failed mount"

                        let! _ =
                            checkTurn (toSession "updated" session "continue") false "after failed update"

                        File.WriteAllText(guide, "after failed reload")

                        let path = Config.configurationPath data
                        let config = Nodes.JsonNode.Parse(File.ReadAllText path) |> nonNull
                        (config["permissions"] |> nonNull)["allow_unsandboxed"] <- true
                        File.WriteAllText(path, config.ToJsonString())

                        match! client.Ask(Request.Settings("reload", SettingsRequest.Reload)) with
                        | ServerFrame.Problem problem ->
                            Expect.stringContains problem.text "Required MCP broken:" "reload reports the failed mount"
                        | other -> failtestf "Expected reload failure, got %O" other

                        let! current = shellHostSettings client (SettingsRequest.Get None)
                        Expect.isTrue current.restart_required "failed mount is pending after reload"

                        let! _ =
                            checkTurn (toSession "reloaded" session "continue") true "after failed reload"

                        return ()
                    })

            for disable in [ false; true ] do
                testCaseTask (
                    if disable then
                        "pending approval honors a newly disabled host shell before hooks"
                    else
                        "one-time approval reads the host fixture"
                )
                <| fun () ->
                    let model = FakeModel()

                    let config =
                        """{"permissions":{"mode":"default","escalation":"ask"},"hooks":{"pre_tool_use":[{"matcher":"shell","command":"touch pre-ran"}],"post_tool_use":[{"matcher":"shell","command":"touch post-ran; echo reviewed"}]}}"""

                    withShellHost model config (fun data work client ->
                        task {
                            File.WriteAllText(Path.Combine(data, "sentinel"), "reviewed fixture")

                            let call =
                                {
                                    id = "host-call"
                                    name = "shell"
                                    arguments =
                                        TestJson.text (
                                            JsonElement.Parse
                                                """{"command":"touch command-ran && cat ../state/sentinel","description":"read fixture","unsandboxed":true}"""
                                        )
                                }

                            model.Reply("requesting", [ call ])
                            model.Reply("done", [])
                            let! first = client.Ask(message "first" "main" work "read the sentinel")
                            let session, _, sequence = acceptedOf first

                            let! question =
                                client.WaitFor(
                                    (function
                                    | ServerFrame.Event(HostEvent.Session snapshot) when snapshot.session = session ->
                                        snapshot.question
                                    | _ -> None),
                                    "host approval"
                                )

                            Expect.stringStarts question.text "UNSANDBOXED SHELL" "warning before approval"
                            Expect.equal question.options [ "Deny"; "Approve once" ] "single-use authorization"
                            Expect.isFalse (File.Exists(Path.Combine(work, "pre-ran"))) "hooks wait for approval"

                            if disable then
                                let! _ = updateShellPolicy client false []
                                ()

                            let! approved =
                                client.Ask(Request.Answer("approve", session, question.id, "Approve once"))

                            acceptedOf approved |> ignore
                            let! _ = client.Idle(session, sequence + 3L)
                            use store = Store.Open(Config.storeDirectory data)
                            let record = store.Tasks(SessionId session) |> List.exactlyOne

                            match disable, record.state with
                            | true, TaskState.Done(Outcome.Denied reason) ->
                                Expect.equal
                                    reason
                                    "Unsandboxed commands are disabled by permissions.allow_unsandboxed."
                                    "live refusal"
                            | false, TaskState.Done(Outcome.Returned parts) ->
                                Expect.contains parts (Part.Text "reviewed fixture\nExit code: 0") "approved host read"
                                Expect.contains parts (Part.Text "\n[Hook feedback]\nreviewed") "post hook"
                            | _ -> failtestf "unexpected outcome %O" record.state

                            for marker in [ "pre-ran"; "command-ran"; "post-ran" ] do
                                Expect.equal (File.Exists(Path.Combine(work, marker))) (not disable) marker
                        })

            testCaseTask "task_stop terminates a streaming background host command and its descendant"
            <| fun () ->
                if not (OperatingSystem.IsLinux()) then
                    skiptest "Linux process group"

                let model = FakeModel()

                withShellHost model """{"permissions":{"mode":"bypass"}}""" (fun data work client ->
                    task {
                        let command =
                            """flock -F child.lock sh -c 'echo background-ready; exec sleep 60' & wait"""

                        model.Reply(
                            "start",
                            [
                                {
                                    id = "start"
                                    name = "shell"
                                    arguments =
                                        TestJson.text (
                                            TestJson.objectValue
                                                [
                                                    "command", box (command)
                                                    "description", box ("lock fixture")
                                                    "unsandboxed", box (true)
                                                    "background", box (true)
                                                ]
                                        )
                                }
                            ]
                        )

                        model.Reply("running", [])
                        let! first = client.Ask(message "first" "main" work "start")
                        let session, _, _ = acceptedOf first
                        use store = Store.Open(Config.storeDirectory data)
                        let owner = SessionId session

                        do!
                            Fixtures.eventually 5. "model receives the background handle" (fun () ->
                                model.Requests.Length >= 2)

                        let id, output =
                            model.Requests[1].messages
                            |> List.pick (fun message ->
                                match message.body with
                                | MessageBody.Result("start", TaskReply.Started(TaskId id, FileRef output)) ->
                                    Some(id, output)
                                | _ -> None)

                        let path = Path.Combine(store.SessionDirectory(SessionId session), output)

                        do!
                            Fixtures.eventually 5. "task output streamed" (fun () ->
                                File.Exists path && (File.ReadAllText path).Contains "background-ready")

                        let held = Path.Combine(work, "child.lock")
                        Expect.isFalse (Fixtures.lockReleased held) "descendant owns the lock"

                        model.Reply(
                            "stopping",
                            [
                                call "stop" "task_stop" (TestJson.text (TestJson.objectValue [ "task", box (id) ]))
                            ]
                        )

                        model.Reply("stopped", [])
                        let! receipt = client.Ask(toSession "stop" session "stop the task")
                        acceptedOf receipt |> ignore

                        do!
                            Fixtures.eventually 5. "task cancellation recorded" (fun () ->
                                store.Task(TaskId id).Value.state =
                                    TaskState.Done(Outcome.Unknown "Stopped before it finished."))

                        do!
                            Fixtures.eventually 5. "background completion delivered" (fun () ->
                                store.Path owner
                                |> List.exists (fun message ->
                                    match message.body with
                                    | MessageBody.Input(Source.Task task, _) -> task = TaskId id
                                    | _ -> false))

                        do! Fixtures.eventually 5. "background group stopped" (fun () -> Fixtures.lockReleased held)
                    })
        ]

let private planModeTests =
    testList
        "Plan mode/e2e"
        [
            testCaseTask "a raw Plan permission answer cannot write an always-allow rule"
            <| fun () ->
                Fixtures.withDirectory "plan-always-rule" (fun directory ->
                    task {
                        let model = FakeModel()

                        model.Reply("permission", [ call "external" "run" "make" ])

                        do!
                            backendWith id directory model (fun client workdir ->
                                task {
                                    let configPath = Config.configurationPath directory
                                    let before = File.ReadAllText configPath

                                    let setup =
                                        { SessionSetup.empty with
                                            workdir = Some(AbsolutePath.create workdir)
                                            permission_mode = Some PermissionMode.Plan
                                        }

                                    let! _ = client.Subscribe(Some "planning")

                                    let! receipt =
                                        client.Ask(
                                            Request.Message
                                                {
                                                    id = "begin"
                                                    target = MessageTarget.Selector("planning", setup)
                                                    text = "plan"
                                                    attachments = []
                                                    admission = MessageAdmission.Default
                                                    non_interactive = false
                                                    context_only = false
                                                    json_schema = None
                                                    command = None
                                                }
                                        )

                                    let session, _, sequence = acceptedOf receipt

                                    let! question =
                                        client.WaitFor(
                                            (function
                                            | ServerFrame.Event(HostEvent.Session snapshot) when
                                                snapshot.session = session
                                                ->
                                                snapshot.question
                                            | _ -> None),
                                            "external Plan gate"
                                        )

                                    Expect.isFalse
                                        (List.contains "Always allow" question.options)
                                        "the prompt omits persistence"

                                    let! reply =
                                        client.Ask(Request.Answer("raw", session, question.id, "Always allow"))

                                    Expect.stringContains
                                        (problemOf reply)
                                        "cannot be saved as a rule"
                                        "raw permission answer is refused"

                                    Expect.equal
                                        (File.ReadAllText configPath)
                                        before
                                        "the configuration bytes stay intact"

                                    model.Reply("plan completed", [])

                                    let! once =
                                        client.Ask(Request.Answer("once", session, question.id, "Approve once"))

                                    acceptedOf once |> ignore
                                    let! _ = client.Idle(session, sequence + 3L)
                                    return ()
                                })
                    })

            testCaseTask "binding Plan changes the model prefix, tool catalog, and shell authority"
            <| fun () ->
                Fixtures.withDirectory "plan-mode" (fun directory ->
                    task {
                        let data = Path.Combine(directory, "state")
                        let workdir = Directory.CreateDirectory(Path.Combine(directory, "work")).FullName
                        Directory.CreateDirectory(Path.Combine(workdir, "child")) |> ignore
                        File.WriteAllText(Path.Combine(workdir, "fixture.txt"), "direct-read")

                        let planCall id name args = call id name (TestJson.text args)

                        let model = FakeModel()

                        model.Reply(
                            "first",
                            [
                                planCall
                                    "normal-shell"
                                    "shell"
                                    (TestJson.objectValue [ "command", box ("printf normal") ])
                            ]
                        )

                        model.Reply("normal done", [])

                        model.Reply(
                            "planning",
                            [
                                planCall
                                    "plan-shell"
                                    "shell"
                                    (TestJson.objectValue
                                        [ "command", box ("test -d child && ! touch forbidden && printf readable") ])
                                planCall "plan-read" "read" (TestJson.objectValue [ "path", box "fixture.txt" ])
                                planCall
                                    "plan-agent"
                                    "agent_spawn"
                                    (TestJson.objectValue
                                        [ "prompt", box ("implement"); "workspace", box ("worktree") ])
                            ]
                        )

                        model.Reply("plan done", [])

                        let factory data config cancellation =
                            task {
                                let! services = Composition.services data config cancellation

                                return
                                    services
                                    |> Result.map (fun services ->
                                        { services with
                                            model = fun _ _ -> model.Adapter
                                        })
                            }

                        let! result =
                            TestAgentBackend.withClient
                                factory
                                data
                                (fun connection _ ->
                                    task {
                                        let client = Client connection
                                        let! _ = client.Subscribe(Some "main")
                                        let! first = client.Ask(message "first" "main" workdir "normal")
                                        let session, _, sequence = acceptedOf first
                                        let! _ = client.Idle(session, sequence + 3L)

                                        let bind id mode =
                                            client.Ask(
                                                Request.Control(
                                                    id,
                                                    ControlRequest.Bind(
                                                        session,
                                                        { BindingRequest.empty with
                                                            permission_mode = Some mode
                                                        }
                                                    )
                                                )
                                            )

                                        let! bound = bind "plan" PermissionMode.Plan
                                        acceptedOf bound |> ignore
                                        let! planned = client.Ask(toSession "planned" session "plan")
                                        let _, _, planSequence = acceptedOf planned
                                        let! snapshot = client.Idle(session, planSequence + 5L)

                                        Expect.equal
                                            snapshot.binding.permission_mode
                                            PermissionMode.Plan
                                            "Plan binding is projected"

                                        let request = model.Requests[2]

                                        Expect.stringContains
                                            request.instructions
                                            "## plan_mode"
                                            "binding invalidates the cached prefix"

                                        let names = request.tools |> List.map _.name

                                        for name in [ "read"; "web_fetch"; "shell" ] do
                                            Expect.contains names name "root keeps read-only exploration tools"

                                        Expect.isFalse (List.contains "apply_patch" names) "Plan omits file mutation"

                                        Expect.isFalse
                                            (List.contains "edit" names || List.contains "write" names)
                                            "removed file tools are absent"

                                        let shell = request.tools |> List.find (fun tool -> tool.name = "shell")

                                        Expect.isFalse
                                            (shell.schema.Contains "\"network\"")
                                            "Plan shell omits network"

                                        Expect.stringContains
                                            shell.description
                                            "read-only"
                                            "read-only adapter advertised"

                                        let! entries = historyOf client "plan-history" session
                                        let history = entries |> List.map _.text |> String.concat "\n"
                                        Expect.stringContains history "readable" "offline shell can explore"
                                        Expect.stringContains history "direct-read" "the read adapter can explore"

                                        Expect.stringContains
                                            history
                                            "Exit code: 0"
                                            "shell fixture completed its read and caught write refusal"

                                        Expect.stringContains
                                            history
                                            "cannot spawn writable child Sessions"
                                            "writable child refused"

                                        Expect.isFalse
                                            (File.Exists(Path.Combine(workdir, "forbidden")))
                                            "the Plan shell cannot create the file"

                                        let! rebound = bind "auto" PermissionMode.Default
                                        acceptedOf rebound |> ignore

                                        model.Reply(
                                            "",
                                            [
                                                planCall
                                                    "write-after-plan"
                                                    "shell"
                                                    (TestJson.objectValue
                                                        [ "command", box "printf writable > allowed" ])
                                            ]
                                        )

                                        model.Reply("back to normal", [])
                                        let! last = client.Ask(toSession "last" session "normal again")
                                        let _, _, sequence = acceptedOf last
                                        let! _ = client.Idle(session, sequence + 3L)

                                        let lastRequest =
                                            model.Requests
                                            |> List.find (fun request ->
                                                match (List.last request.messages).body with
                                                | MessageBody.Input(Source.User, [ Part.Text "normal again" ]) ->
                                                    true
                                                | _ -> false)

                                        Expect.isFalse
                                            (lastRequest.instructions.Contains "## plan_mode")
                                            "leaving Plan refreshes the prefix"

                                        let names = lastRequest.tools |> List.map _.name

                                        Expect.isFalse
                                            (List.contains "edit" names || List.contains "write" names)
                                            "legacy file tools stay absent"

                                        Expect.contains names "apply_patch" "writable file editing restored"

                                        Expect.equal
                                            (File.ReadAllText(Path.Combine(workdir, "allowed")))
                                            "writable"
                                            "writable shell restored"

                                        return Ok()
                                    })
                                CancellationToken.None

                        Expect.isOk result "the composed backend ran"
                    })
        ]

let private rootWorktreeTests =
    let withRepository name run =
        Fixtures.withDirectory name (fun directory ->
            let data = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName
            let repo = Directory.CreateDirectory(Path.Combine(directory, "repo")).FullName
            let git = Galatea.GitFixture.run repo
            git [ "init"; "-q" ]
            File.WriteAllText(Path.Combine(repo, "baseline"), "initial\n")
            git [ "add"; "baseline" ]

            git
                [
                    "-c"
                    "user.name=Fixture"
                    "-c"
                    "user.email=fixture@example.invalid"
                    "commit"
                    "-qm"
                    "baseline"
                ]

            let configPath = Path.Combine(data, "config.json")
            File.WriteAllText(configPath, "{}")
            let config = Config.parse "{}" |> Result.defaultWith failtest
            let model = FakeModel()
            let services = fakeServices config [] (fun _ _ -> model.Adapter)

            withService data config services (fun store service ->
                let send request =
                    ClientHandlers.respond (AgentRequests.handle service) request CancellationToken.None

                run repo configPath store service send))

    let setup repo =
        { SessionSetup.empty with
            workdir = Some(AbsolutePath.create repo)
            worktree = Some true
        }

    let message id selector setup attachments =
        Request.Message
            {
                id = id
                target = MessageTarget.Selector(selector, setup)
                text = "Inspect the baseline."
                attachments = attachments
                admission = MessageAdmission.Default
                non_interactive = false
                context_only = true
                json_schema = None
                command = None
            }

    let leaveWorkInCheckout workspace =
        let wt = Workspace.ownedWorktree workspace |> Option.get
        File.WriteAllText(Path.Combine(wt.path, "unclaimed-change"), "preserve this file")

    testList
        "root worktrees/integration"
        [
            testCaseTask "creates one owned checkout and applies its sealed changes to the source"
            <| fun () ->
                withRepository "root-worktree-lifecycle" (fun repo _ store service send ->
                    task {
                        let subdir = Directory.CreateDirectory(Path.Combine(repo, "subdir")).FullName
                        File.WriteAllText(Path.Combine(subdir, "source-only.txt"), "source attachment")

                        let initial =
                            { setup subdir with
                                extra_dirs =
                                    Some
                                        [
                                            {
                                                path = subdir
                                                access = WorkspaceAccess.ReadOnly
                                            }
                                        ]
                            }

                        let request = message "opening" "isolated" initial [ "source-only.txt" ]
                        let! first = send request
                        let canonical, _, _ = acceptedOf first
                        let id = SessionId canonical

                        let session =
                            store.Session id
                            |> Option.defaultWith (fun () -> failtest "Missing root Session.")

                        let checkout =
                            match session.settings.workspace with
                            | Workspace.Worktree(wt, WorkspaceAccess.ReadWrite) -> wt
                            | workspace -> failtestf "Expected a writable checkout, got %O" workspace

                        let worktree = store.ListWorktrees() |> List.exactlyOne
                        Expect.equal worktree.reference checkout "the root uses the registered checkout"
                        Expect.equal worktree.ownerSession (Some id) "the root owns the checkout"
                        Expect.equal worktree.state WorktreeState.Active "the checkout starts active"

                        Expect.equal
                            (service.ReadDetail id).Value.extra_dirs
                            [
                                {
                                    path = HostFilePath.resolveRealPath subdir |> Result.defaultWith failtest
                                    access = WorkspaceAccess.ReadOnly
                                }
                            ]
                            "the original source is an explicit read-only extra for the actual checkout"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(checkout.path, "baseline")))
                            "initial\n"
                            "source HEAD"

                        let attachment =
                            Directory.GetFiles(Path.Combine(store.SessionDirectory id, "files"))
                            |> Array.exactlyOne

                        Expect.equal
                            (File.ReadAllText attachment)
                            "source attachment"
                            "relative attachment uses workdir"

                        File.Delete(Path.Combine(subdir, "source-only.txt"))

                        let! replay = send request

                        Expect.equal
                            replay
                            first
                            "redelivery uses the original receipt without reading attachments again"

                        let! existing = send (message "new-message" "isolated" (setup repo) [])

                        Expect.stringContains
                            (problemOf existing)
                            "new root selector"
                            "cannot recreate an existing selector"

                        Expect.hasLength (store.ListWorktrees()) 1 "only one checkout"

                        let! forked =
                            send (Request.Control("fork", ControlRequest.Fork(canonical, "blind-fork", None)))

                        let review, _, _ = acceptedOf forked
                        let detail = (service.ReadDetail(SessionId review)).Value
                        Expect.isEmpty detail.extra_dirs "the blind fork receives only its worktree"

                        let! closedReview =
                            send (Request.Control("close-review", ControlRequest.Close review))

                        acceptedOf closedReview |> ignore

                        File.WriteAllText(Path.Combine(checkout.path, "baseline"), "isolated change\n")

                        Expect.equal
                            (File.ReadAllText(Path.Combine(repo, "baseline")))
                            "initial\n"
                            "source before apply"

                        let! closed = send (Request.Control("close", ControlRequest.Close canonical))
                        acceptedOf closed |> ignore

                        let! sealedTree = service.Host.AwaitClosedWorktree id
                        let sealedTree = sealedTree |> Result.defaultWith failtest |> Option.get
                        Expect.equal sealedTree.state WorktreeState.Sealed "dirty checkout stays available for apply"

                        let! applied =
                            send (
                                Request.Worktree(
                                    "apply",
                                    WorktreeRequest.Apply(
                                        WorktreeId.create checkout.id,
                                        AbsolutePath.create repo,
                                        true
                                    )
                                )
                            )

                        match applied with
                        | ServerFrame.Reply(_, HostReply.Worktree(WorktreeReply.Applied _)) -> ()
                        | other -> failtestf "Expected apply and reclaim, got %O" other

                        Expect.equal
                            (File.ReadAllText(Path.Combine(repo, "baseline")))
                            "isolated change\n"
                            "source after apply"

                        Expect.isFalse (Directory.Exists checkout.path) "the checkout was removed"

                        Expect.equal
                            (store.GetWorktree checkout.id).Value.state
                            WorktreeState.Reclaimed
                            "durable reclaim"

                        Expect.isFalse (store.Log id).IsEmpty "the root retains its history"
                    })

            testCaseTask "requires a Git workdir and refuses Plan from explicit or default permissions"
            <| fun () ->
                withRepository "root-worktree-validation" (fun repo configPath store _ send ->
                    task {
                        let selector = "validation"

                        let attempt setup =
                            send (message "validate" selector setup [])

                        let! missing = attempt { setup repo with workdir = None }
                        Expect.stringContains (problemOf missing) "explicit workdir" "workdir is required"

                        let! notGit = attempt (setup (Path.GetDirectoryName repo |> nonNull))
                        Expect.stringContains (problemOf notGit) "Git working tree" "a repository is required"

                        let! explicitPlan =
                            attempt
                                { setup repo with
                                    permission_mode = Some PermissionMode.Plan
                                }

                        Expect.stringContains (problemOf explicitPlan) "Plan mode" "explicit Plan is refused"

                        File.WriteAllText(configPath, """{"permissions":{"mode":"plan"}}""")
                        let! defaultPlan = attempt (setup repo)
                        Expect.stringContains (problemOf defaultPlan) "Plan mode" "the resolved default is refused"
                        Expect.isEmpty (store.ListWorktrees()) "invalid requests never keep a checkout"

                        Expect.isNone
                            (store.Session(SessionId(SessionTarget.ofSelector selector)))
                            "no root is created"

                        let! overridePlan =
                            attempt
                                { setup repo with
                                    permission_mode = Some PermissionMode.Default
                                }

                        acceptedOf overridePlan |> ignore
                        Expect.equal (store.ActiveWorktreeCount()) 1 "explicit Auto overrides the default"
                    })

            testCaseTask "failed session creation or first input leaves no checkout and allows retry"
            <| fun () ->
                withRepository "root-worktree-rollback" (fun repo _ store service send ->
                    task {
                        let selector = "worktree-rollback"
                        let id = SessionId(SessionTarget.ofSelector selector)
                        let request = message "staged" selector (setup repo) []

                        let assertRolledBack () =
                            Expect.isNone (store.Session id) "no root Session"
                            Expect.isEmpty (store.ListWorktrees()) "no registered checkout or held capacity"

                            for folder in
                                [
                                    WorktreeHost.root service.Directory |> Result.defaultWith failtest
                                    Path.Combine(repo, ".git", "worktrees")
                                ] do
                                if Directory.Exists folder then
                                    Expect.isEmpty
                                        (Directory.GetFileSystemEntries folder)
                                        "no checkout files or Git registration"

                        let path = store.SessionDirectory id
                        Directory.CreateDirectory path |> ignore
                        let! refused = send request
                        problemOf refused |> ignore
                        assertRolledBack ()
                        Directory.Delete path

                        let database = Path.Combine(store.Directory, "galatea.sqlite")

                        use connection =
                            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source=%s{database};Pooling=False")

                        connection.Open()
                        use command = connection.CreateCommand()

                        command.CommandText <-
                            "CREATE TRIGGER refuse_root_input BEFORE INSERT ON messages WHEN NEW.client_id = 'staged' BEGIN SELECT RAISE(ABORT, 'simulated root input failure'); END;"

                        command.ExecuteNonQuery() |> ignore

                        try
                            let! reply = send request
                            failtestf "Expected an input failure, got %O" reply
                        with :? Microsoft.Data.Sqlite.SqliteException as error ->
                            Expect.stringContains error.Message "simulated root input failure" "failed first input"

                        assertRolledBack ()
                        Expect.isFalse (Directory.Exists path) "no staged Session files"

                        command.CommandText <- "DROP TRIGGER refuse_root_input;"
                        command.ExecuteNonQuery() |> ignore

                        let! retried = send request
                        let canonical, _, _ = acceptedOf retried
                        Expect.equal (SessionId canonical) id "the same root and request ID succeed on retry"
                        Expect.equal (store.ActiveWorktreeCount()) 1 "one checkout after retry"
                    })

            testCaseTask "a root create refusal stays primary when rollback preserves a dirty checkout"
            <| fun () ->
                withRepository "root-worktree-dirty-rollback" (fun repo _ store service _ ->
                    task {
                        let id = SessionId "refused"
                        let refusal = "Root creation refused."

                        let! outcome =
                            service.CreateWorktreeRoot(
                                id,
                                repo,
                                CancellationToken.None,
                                fun workspace ->
                                    leaveWorkInCheckout workspace
                                    (Error refusal: Result<unit, string>)
                            )

                        let tree = store.ListWorktrees() |> List.exactlyOne

                        Expect.equal
                            outcome
                            (Error(
                                refusal
                                + " Worktree cleanup failed: Preserved modified unclaimed worktree: "
                                + tree.path
                            ))
                            "the result preserves the refusal with the cleanup diagnostic"

                        Expect.isNone (store.Session id) "there is no root"
                        Expect.isNone tree.ownerSession "checkout stays unclaimed"
                        Expect.equal tree.state WorktreeState.ReclaimPending "reclaim is available for retry"

                        Expect.isTrue
                            (File.Exists(Path.Combine(tree.path, "unclaimed-change")))
                            "changes are preserved"
                    })

            testCaseTask "a root create exception survives a failure in the rollback transaction"
            <| fun () ->
                withRepository "root-worktree-failed-rollback" (fun repo _ store service _ ->
                    task {
                        let database = Path.Combine(store.Directory, "galatea.sqlite")

                        use connection =
                            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source=%s{database};Pooling=False")

                        connection.Open()
                        use command = connection.CreateCommand()

                        command.CommandText <-
                            "CREATE TRIGGER refuse_rollback BEFORE UPDATE ON worktrees WHEN NEW.state = 'reclaim_pending' BEGIN SELECT RAISE(ABORT, 'simulated rollback failure'); END;"

                        command.ExecuteNonQuery() |> ignore

                        let failure = InvalidOperationException "Root creation failed."

                        try
                            let! outcome =
                                service.CreateWorktreeRoot(
                                    SessionId "failed",
                                    repo,
                                    CancellationToken.None,
                                    fun _ -> (raise failure: Result<unit, string>)
                                )

                            failtestf "Expected the original creation exception, got %O" outcome
                        with :? InvalidOperationException as error ->
                            Expect.isTrue (Object.ReferenceEquals(error, failure)) "the original exception is rethrown"

                            match error.Data["Worktree cleanup"] with
                            | :? Microsoft.Data.Sqlite.SqliteException as cleanup ->
                                Expect.stringContains
                                    cleanup.Message
                                    "simulated rollback failure"
                                    "cleanup diagnostics"
                            | cleanup -> failtestf "Expected a cleanup exception, got %O" cleanup

                        let tree = store.ListWorktrees() |> List.exactlyOne
                        Expect.equal tree.state WorktreeState.Active "failed rollback transaction left an active row"
                        Expect.isNone tree.ownerSession "checkout remains unclaimed"

                        command.CommandText <- "DROP TRIGGER refuse_rollback;"
                        command.ExecuteNonQuery() |> ignore
                        let! reclaimed = service.Host.ReclaimWorktree(tree.id, CancellationToken.None)
                        Expect.isOk reclaimed "cleanup failure releases the lease for explicit reclaim"
                    })

            testCaseTask "a cancelled root create remains cancelled when checkout cleanup refuses"
            <| fun () ->
                withRepository "root-worktree-cancelled-rollback" (fun repo _ store service _ ->
                    task {
                        use cancellation = new CancellationTokenSource()

                        try
                            let! outcome =
                                service.CreateWorktreeRoot(
                                    SessionId "cancelled",
                                    repo,
                                    cancellation.Token,
                                    fun workspace ->
                                        leaveWorkInCheckout workspace
                                        cancellation.Cancel()
                                        cancellation.Token.ThrowIfCancellationRequested()
                                        Ok()
                                )

                            failtestf "Expected cancellation, got %O" outcome
                        with :? OperationCanceledException as error ->
                            Expect.equal
                                error.CancellationToken
                                cancellation.Token
                                "the original cancellation survives"

                            match error.Data["Worktree cleanup"] with
                            | :? string as cleanup ->
                                Expect.stringContains
                                    cleanup
                                    "Preserved modified unclaimed worktree"
                                    "cleanup diagnostic"
                            | cleanup -> failtestf "Expected a cleanup refusal, got %O" cleanup

                        let tree = store.ListWorktrees() |> List.exactlyOne
                        Expect.equal tree.state WorktreeState.ReclaimPending "the checkout needs explicit reclaim"
                    })
        ]

let private extraDirectoryTests =
    let mount access path : ExtraDir = { path = path; access = access }

    let createDirectory root name =
        Directory.CreateDirectory(Path.Combine(root, name)).FullName
        |> HostFilePath.resolveRealPath
        |> Result.defaultWith failtest

    let withExtraDirectoryTools adapters (model: FakeModel) run =
        Fixtures.withDirectory "extra-directories" (fun root ->
            let data = createDirectory root "data"
            let primary = createDirectory root "primary"
            let extra = createDirectory root "extra"
            let config = Config.parse "{}" |> Result.defaultWith failtest
            let services = fakeServices config adapters (fun _ _ -> model.Adapter)
            File.WriteAllText(Path.Combine(data, "config.json"), "{}")

            withService data config services (fun store service ->
                let send request =
                    ClientHandlers.respond (AgentRequests.handle service) request CancellationToken.None

                run root data primary extra store service send))

    let withExtraDirectories run =
        withExtraDirectoryTools [] (FakeModel()) run

    let opening primary extras mode contextOnly =
        Request.Message
            {
                id = "opening"
                target =
                    MessageTarget.Selector(
                        "extra-directories",
                        { SessionSetup.empty with
                            workdir = Some(AbsolutePath.create primary)
                            extra_dirs = Some extras
                            permission_mode = mode
                        }
                    )
                text = "Read the mounted reference."
                attachments = []
                admission = MessageAdmission.Default
                non_interactive = false
                context_only = contextOnly
                json_schema = None
                command = None
            }

    let create primary extras = opening primary extras None true

    let openInAskMode primary extras =
        opening primary extras (Some PermissionMode.Default) false

    let denyPaths (service: AgentService) (send: Request -> Task<ServerFrame>) session (paths: string list) check =
        task {
            for path in paths do
                let question () =
                    (service.ReadDetail(SessionId session)).Value.question
                    |> Option.filter (fun question -> question.text.Contains(path, StringComparison.Ordinal))

                do! Fixtures.eventually 5. ("approval for " + path) (fun () -> (question ()).IsSome)
                let prompt = (question ()).Value
                check prompt.options
                let! reply = send (Request.Answer("deny-" + prompt.id, session, prompt.id, "Deny"))
                acceptedOf reply |> ignore

            let! settled = service.Host.WhenIdle within
            Expect.isTrue settled "all requests settled"
        }

    testList
        "extra directories/integration"
        [
            testCaseTask "apply_patch protects Git metadata, Galatea data, credentials and read-only extras"
            <| fun () ->
                withStore "patch-permissions" (fun root store ->
                    task {
                        let work = createDirectory root "work"
                        let data = createDirectory work "galatea"
                        let reference = createDirectory work "readonly"
                        let hooks = createDirectory work ".git/hooks"
                        let configFile = Path.Combine(work, ".git/config")
                        File.WriteAllText(configFile, "unchanged")
                        let git = PathPolicy.gitProtection false work |> Fixtures.ok
                        let creds = PathPolicy.credentials work data |> Fixtures.ok
                        let adapter = ApplyPatchTool.adapter

                        let config =
                            { HostConfig.defaults store (fun _ -> failtest "no model") [ adapter ] with
                                editRevision = ApplyPatchTool.revision
                                permissionScope =
                                    fun _ scope _ ->
                                        Task.FromResult(
                                            Ok
                                                { scope with
                                                    deniedPaths = creds.deniedPaths
                                                    protectedPaths = creds.deniedPaths @ git.existing
                                                }
                                        )
                            }

                        let current =
                            { session with
                                settings =
                                    { settings with
                                        workspace = Workspace.Dir(work, WorkspaceAccess.ReadWrite)
                                        tools = Set.singleton adapter.spec.name
                                        escalation = EscalationPolicy.Ask
                                        extraDirs = [ mount WorkspaceAccess.ReadOnly reference ]
                                    }
                            }

                        let child =
                            { current with
                                lineage = SessionLineage.Child(SessionId "parent", MessageId "origin")
                            }

                        let decide owner path =
                            let args =
                                TestJson.text (TestJson.objectValue [ "path", box path; "action", box "delete" ])

                            HostTools.decide
                                store
                                config
                                None
                                (fun _ -> failtest "no classifier")
                                ignore
                                false
                                owner
                                (call "patch" adapter.spec.name args)
                                Map.empty
                                (Some(adapter.effect, Some adapter))
                                CancellationToken.None

                        for path in
                            [
                                configFile
                                Path.Combine(hooks, "pre-commit")
                                Path.Combine(data, "config.json")
                                Path.Combine(work, ".ssh/id_ed25519")
                                Path.Combine(work, ".netrc")
                            ] do
                            let! rootDecision, target = decide current path

                            Expect.equal
                                (rootDecision, target.Target)
                                (Decision.Ask, Target.Path path)
                                "root requires review"

                            let! childDecision, _ = decide child path

                            match childDecision with
                            | Decision.Deny reason -> Expect.stringContains reason "protected" path
                            | _ -> failtestf "child could request access to %s" path

                        let! outside, _ = decide child (Path.Combine(root, "outside"))

                        Expect.equal
                            outside
                            (Decision.Deny
                                "Child file writes must stay within its workdir and outside protected paths.")
                            "child scope"

                        let! blocked, _ = decide current (Path.Combine(reference, "file"))

                        Expect.equal
                            blocked
                            (Decision.Deny "This extra directory is read-only.")
                            "read-only mount wins"

                        let! normal, _ = decide current (Path.Combine(work, "file"))
                        Expect.equal normal Decision.Allow "ordinary workspace write"
                    })

            testCaseTask "broad workspaces allow system and owned reads but require one-time approval for private data"
            <| fun () ->
                let model = FakeModel()
                let probe = tool "probe" ToolEffect.ReadOnly Target.Path

                withExtraDirectoryTools [ probe ] model (fun root data _ _ store service send ->
                    task {
                        let id = SessionId(SessionTarget.ofSelector "extra-directories")
                        let tempRoot = SessionTemp.root data |> Result.defaultWith failtest
                        let config = Config.configurationPath data
                        let other = Path.Combine(tempRoot, "another", "scratch")

                        let automatic =
                            [
                                call "system" "probe" "/usr/bin"
                                call "memory" "probe" (ProjectMemory.path data root)
                                call "owned" "probe" (Path.Combine(store.SessionDirectory id, "files", "saved"))
                            ]

                        model.Reply("Inspect available files", automatic)
                        model.Reply("Inspect configuration", [ call "data" "probe" config ])
                        model.Reply("Inspect scratch files", [ call "temp" "probe" other ])
                        model.Reply("Done", [])

                        let! opened = send (openInAskMode root [])
                        let session, _, _ = acceptedOf opened

                        do!
                            denyPaths service send session [ config; other ] (fun options ->
                                Expect.equal options [ "Deny"; "Approve once" ] "no persistent authorization")

                        for expected in automatic do
                            let task = store.Tasks id |> List.find (fun record -> record.callId = expected.id)

                            Expect.equal
                                task.state
                                (TaskState.Done(toolText ("probe " + expected.arguments)))
                                "auto-allowed"
                    })

            testCaseTask "Git config on the primary and a writable extra needs approval even before it exists"
            <| fun () ->
                let model = FakeModel()
                let edit = tool "edit_fixture" ToolEffect.IsolatedWrite Target.Path

                withExtraDirectoryTools [ edit ] model (fun _ _ primary extra _ service send ->
                    task {
                        let existing = Path.Combine(primary, ".git", "config")
                        Directory.CreateDirectory(Path.Combine(primary, ".git", "hooks")) |> ignore
                        File.WriteAllText(existing, "")
                        let absent = Path.Combine(extra, ".git", "config")
                        model.Reply("primary", [ call "primary" edit.spec.name existing ])
                        model.Reply("extra", [ call "extra" edit.spec.name absent ])
                        model.Reply("Done", [])

                        let! opened = send (openInAskMode primary [ mount WorkspaceAccess.ReadWrite extra ])
                        let session, _, _ = acceptedOf opened

                        do! denyPaths service send session [ existing; absent ] ignore
                    })

            testCaseTask "first messages reject invalid grants and project a canonical directory alias"
            <| fun () ->
                withExtraDirectories (fun root data primary extra store service send ->
                    task {
                        let extraAlias = Path.Combine(root, "reference-alias")
                        Directory.CreateSymbolicLink(extraAlias, extra) |> ignore

                        let primaryAlias = Path.Combine(root, "primary-alias")
                        Directory.CreateSymbolicLink(primaryAlias, primary) |> ignore

                        let mounted = WorktreeHost.root data |> Result.defaultWith failtest
                        let active = createDirectory mounted "example"
                        let dataChild = createDirectory data "private"
                        let temporary = SessionTemp.root data |> Result.defaultWith failtest

                        let scratch =
                            SessionTemp.prepare temporary (SessionId "other") |> Result.defaultWith failtest

                        let regularFile = Path.Combine(extra, "reference.txt")
                        File.WriteAllText(regularFile, "reference")

                        let ro = mount WorkspaceAccess.ReadOnly

                        for invalid in
                            [
                                [ ro (Path.GetPathRoot primary |> nonNull) ]
                                [ ro primaryAlias ]
                                [ ro extra; ro extraAlias ]
                                [ ro regularFile ]
                                [ ro (Path.Combine(root, "missing")) ]
                                [ ro dataChild ]
                                [ ro temporary ]
                                [ ro scratch ]
                                [ ro root ]
                                [ ro active ]
                                List.replicate 17 (ro extra)
                                for path in PathPolicy.reservedMountPaths do
                                    [ ro path ]
                            ] do
                            let! refused = send (create primary invalid)
                            Expect.isNotEmpty (problemOf refused) "invalid authority is refused"
                            Expect.isEmpty (store.Sessions()) "no Session was admitted"

                        for path in [ data; dataChild; temporary; scratch ] do
                            let! refused = send (create path [])
                            Expect.stringContains (problemOf refused) "protected" "refused primary workspace"
                            Expect.isEmpty (store.Sessions()) "refusal leaves the selector free"

                        let! created = send (create primary [ ro extraAlias ])
                        let id, _, _ = acceptedOf created
                        let actual = HostFilePath.resolveRealPath extra |> Result.defaultWith failtest

                        Expect.equal
                            (service.ReadDetail(SessionId id)).Value.extra_dirs
                            [ ro actual ]
                            "canonical persisted path and configured access"

                        store.AttachQueued(SessionId id) |> ignore

                        let! rebound =
                            send (
                                Request.Control(
                                    "rebind",
                                    ControlRequest.Bind(
                                        id,
                                        { BindingRequest.empty with
                                            workdir = Some(AbsolutePath.create data)
                                        }
                                    )
                                )
                            )

                        Expect.stringContains (problemOf rebound) "protected" "rebinding rechecks the workdir"
                        Expect.equal (store.RequireSession(SessionId id)).settings.directory (Some primary) "unchanged"
                    })

            testCaseTask "extra bindings replace grants only on open idle roots, including require-idle admission"
            <| fun () ->
                withExtraDirectories (fun _ _ primary extra store service send ->
                    task {
                        let rw = mount WorkspaceAccess.ReadWrite extra
                        let! created = send (create primary [ rw ])
                        let root, _, _ = acceptedOf created
                        let id = SessionId root

                        let binding extras =
                            { BindingRequest.empty with
                                extra_dirs = Some extras
                            }

                        let bind request session change =
                            send (Request.Control(request, ControlRequest.Bind(session, change)))

                        let! busy = bind "busy" root (binding [])
                        Expect.stringContains (problemOf busy) "busy" "pending input prevents changes"
                        Expect.equal (service.ReadDetail id).Value.extra_dirs [ rw ] "old grant survived refusal"

                        let origin = (store.AttachQueued id |> List.exactlyOne).message.id

                        let! collision =
                            bind
                                "workdir-collision"
                                root
                                { BindingRequest.empty with
                                    workdir = Some(AbsolutePath.create rw.path)
                                }

                        Expect.stringContains
                            (problemOf collision)
                            "duplicates"
                            "retained grants validate against new workdir"

                        let child =
                            store.SeedAgentChild(
                                { settings with
                                    workspace = Workspace.readOnlyDirectory (Some primary)
                                },
                                id,
                                origin,
                                "Inspect only the primary.",
                                at,
                                SpawnContext.Fresh
                            )
                            |> Result.defaultWith failtest

                        let! childBind = bind "child" (BackendProjection.sessionText child.id) (binding [])
                        Expect.stringContains (problemOf childBind) "root" "explicit empty is itself a grant edit"

                        let! cleared = bind "clear" root (binding [])
                        acceptedOf cleared |> ignore
                        Expect.isEmpty (service.ReadDetail id).Value.extra_dirs "the replacement cleared all grants"

                        let! idle =
                            send (
                                Request.Message
                                    {
                                        id = "idle-admit"
                                        target = MessageTarget.Session root
                                        text = "Restore the grant with a note."
                                        attachments = []
                                        admission =
                                            MessageAdmission.RequireIdle(
                                                Some
                                                    {
                                                        binding = Some(binding [ rw ])
                                                        max_budget = None
                                                    }
                                            )
                                        non_interactive = false
                                        context_only = true
                                        json_schema = None
                                        command = None
                                    }
                            )

                        acceptedOf idle |> ignore

                        Expect.equal
                            (service.ReadDetail id).Value.extra_dirs
                            [ rw ]
                            "binding and receipt committed together"

                        service.Host.Close id |> ignore
                        let! closed = bind "closed" root (binding [])
                        Expect.stringContains (problemOf closed) "closed" "closed roots reject an explicit edit"
                    })

            testCaseTask "a relocated extra loses automatic read permission while the primary remains usable"
            <| fun () ->
                Fixtures.withDirectory "extra-directory-drift" (fun root ->
                    let data = createDirectory root "data"
                    let primary = createDirectory root "primary"
                    let extra = createDirectory root "extra"
                    let reference = Path.Combine(extra, "reference.txt")
                    let model = FakeModel()
                    model.Reply("Reading the reference", [ call "reference" "probe" reference ])
                    model.Reply("Read the reference", [])

                    backendWithWorkspace id data primary model (fun client _ ->
                        task {
                            let! _ = client.Subscribe(Some "extra-directories")

                            let! opened =
                                client.Ask(openInAskMode primary [ mount WorkspaceAccess.ReadOnly extra ])

                            let session, _, sequence = acceptedOf opened
                            let! _ = client.Idle(session, sequence + 3L)

                            let moved = Path.Combine(root, "moved")
                            Directory.Move(extra, moved)
                            Directory.CreateSymbolicLink(extra, moved) |> ignore

                            model.Reply(
                                "Reading the primary",
                                [ call "primary" "probe" (Path.Combine(primary, "file")) ]
                            )

                            model.Reply("Read the primary", [])

                            let! primaryRead = client.Ask(toSession "primary" session "Read the primary file.")
                            let _, _, sequence = acceptedOf primaryRead
                            let! _ = client.Idle(session, sequence + 3L)
                            let! history = historyOf client "drift-history" session

                            Expect.hasLength
                                (history
                                 |> List.filter (fun item ->
                                     item.kind = ItemKind.Tool && item.state = ItemState.Returned))
                                2
                                "the original extra and the primary both ran without approval"

                            model.Reply("Reading the relocated reference", [ call "stale" "probe" reference ])

                            let! requested =
                                client.Ask(toSession "stale" session "Read the relocated reference.")

                            acceptedOf requested |> ignore

                            let! _ =
                                client.WaitFor(
                                    (function
                                    | ServerFrame.Event(HostEvent.Session state) when
                                        state.session = session && state.question.IsSome
                                        ->
                                        Some state
                                    | _ -> None),
                                    "the relocated reference requires approval"
                                )

                            return ()
                        }))

            for parentLabel, insideExtra in [ "primary workspace", false; "writable extra", true ] do
                testCaseTask $"deleted and replaced read-only extras still block edits inside the {parentLabel}"
                <| fun () ->
                    let editName = "edit_fixture"

                    let edit =
                        { tool editName ToolEffect.IsolatedWrite Target.Path with
                            target = fun _ raw -> HostFilePath.resolveRealPath raw |> Result.map Target.Path
                        }

                    let model = FakeModel()

                    withExtraDirectoryTools [ edit ] model (fun _ _ primary writableExtra store _ send ->
                        task {
                            let parent, parentGrants =
                                if insideExtra then
                                    writableExtra, [ mount WorkspaceAccess.ReadWrite writableExtra ]
                                else
                                    primary, []

                            let extra = createDirectory parent "readonly"
                            let destination = createDirectory parent "destination"
                            let protectedFile = Path.Combine(extra, "reference.txt")
                            let writableFile = Path.Combine(parent, "writable.txt")
                            let grants = mount WorkspaceAccess.ReadOnly extra :: parentGrants

                            model.Reply("Ready", [])
                            let! opened = send (openInAskMode primary grants)
                            let session, _, sequence = acceptedOf opened
                            let id = SessionId session

                            let waitForSequence sequence =
                                waitUntil
                                    within
                                    (fun _ -> Task.FromResult(store.LatestSequence id >= sequence))
                                    "the turn completed"

                            do! waitForSequence (sequence + 1L)

                            let reviewEdit label =
                                task {
                                    let protectedCall = call (label + "-protected") editName protectedFile
                                    let writableCall = call (label + "-writable") editName writableFile
                                    model.Reply("Editing files", [ protectedCall; writableCall ])
                                    model.Reply("Done", [])

                                    let! requested = send (toSession label session "Edit the files.")
                                    let _, _, sequence = acceptedOf requested
                                    do! waitForSequence (sequence + 4L)

                                    let outcome (call: ToolCall) =
                                        store.Path id
                                        |> List.pick (fun message ->
                                            match message.body with
                                            | MessageBody.Result(id, TaskReply.Finished outcome) when id = call.id ->
                                                Some outcome
                                            | _ -> None)

                                    Expect.equal
                                        (outcome protectedCall)
                                        (Outcome.Denied "This extra directory is read-only.")
                                        "the original extra remains write-protected"

                                    Expect.equal
                                        (outcome writableCall)
                                        (toolText (editName + " " + writableFile))
                                        "an unrelated edit inside the same writable directory still runs"
                                }

                            Directory.Delete extra
                            do! reviewEdit "deleted"

                            Directory.CreateSymbolicLink(extra, destination) |> ignore
                            do! reviewEdit "replaced"
                        })

            testCaseTask "directory forks revalidate inherited extras before creating a new Session"
            <| fun () ->
                withExtraDirectories (fun _ _ primary extra store service send ->
                    task {
                        let grant = mount WorkspaceAccess.ReadWrite extra
                        let! opened = send (create primary [ grant ])
                        let session, _, _ = acceptedOf opened

                        let fork id =
                            send (Request.Control(id, ControlRequest.Fork(session, "copied-extras", None)))

                        Directory.Delete extra

                        let! refused = fork "refused-fork"
                        Expect.stringContains (problemOf refused) "no longer resolves" "unavailable extra is refused"
                        Expect.hasLength (store.Sessions()) 1 "the refused fork created no Session"

                        Directory.CreateDirectory extra |> ignore

                        let! copied = fork "successful-fork"
                        let session, _, _ = acceptedOf copied
                        Expect.equal (service.ReadDetail(SessionId session)).Value.extra_dirs [ grant ] "copied grant"
                    })
        ]

let private batchStorageTests =
    let withBatchService name run =
        Fixtures.withDirectory name (fun directory ->
            let data = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName
            File.WriteAllText(Path.Combine(data, "config.json"), "{}")
            let config = Config.parse "{}" |> Result.defaultWith failtest
            let model = FakeModel()
            let services = fakeServices config [] (fun _ _ -> model.Adapter)

            withService data config services (fun store service ->
                let send request =
                    ClientHandlers.respond (AgentRequests.handle service) request CancellationToken.None

                run directory store service send))

    testList
        "batch storage regressions/integration"
        [
            testCaseTask "continue selects the latest eligible root through a canonical workspace"
            <| fun () ->
                withBatchService "continue-workspace" (fun directory store service send ->
                    task {
                        let work = Directory.CreateDirectory(Path.Combine(directory, "workspace")).FullName
                        let other = Directory.CreateDirectory(Path.Combine(directory, "other")).FullName
                        let alias = Path.Combine(directory, "alias")
                        Directory.CreateSymbolicLink(alias, work) |> ignore

                        let create path title offset =
                            store.CreateSession(
                                { settings with
                                    workspace = Workspace.Dir(path, WorkspaceAccess.ReadWrite)
                                },
                                SessionLineage.Root None,
                                Some title,
                                at.AddSeconds offset
                            )
                            |> Result.defaultWith failtest

                        create work "previous" 1. |> ignore
                        let expected = create alias "latest" 2.
                        create other "unrelated" 3. |> ignore
                        let grouped = create work "grouped" 4.
                        let closed = create work "closed" 5.
                        service.Host.Close closed.id |> ignore

                        service.Host.CreateGroup(
                            GroupId "g",
                            "Group",
                            [ GroupMemberEdit.Add(GroupMemberSession.Existing grouped.id, "agent", true) ]
                        )
                        |> Result.defaultWith failtest
                        |> ignore

                        let! reply = send (Request.ContinueSession("continue", AbsolutePath.create work))

                        match reply with
                        | ServerFrame.Reply("continue", HostReply.SessionDetail(detail)) ->
                            Expect.equal
                                detail.session
                                (BackendProjection.sessionText expected.id)
                                "canonical alias is eligible"
                        | other -> failtestf "Expected an eligible Session, got %O" other
                    })

            testCaseTask "idle admission refuses competing work and commits binding, budget and receipt together"
            <| fun () ->
                withBatchService "idle-admission" (fun directory store service send ->
                    task {
                        let root =
                            service.Host.CreateSession(
                                service.Store,
                                { settings with
                                    workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                },
                                budget = 500L
                            )
                            |> Result.defaultWith failtest

                        let id = BackendProjection.sessionText root.id

                        let submit =
                            match toSession "headless" id "next prompt" with
                            | Request.Message request ->
                                { request with
                                    admission =
                                        MessageAdmission.RequireIdle(
                                            Some
                                                {
                                                    binding =
                                                        Some
                                                            { BindingRequest.empty with
                                                                model = Some "new-model"
                                                            }
                                                    max_budget = Some 25L
                                                }
                                        )
                                }
                            | _ -> failtest "expected message"

                        let! initial = send (Request.Sessions("before", SessionsQuery.empty))

                        match initial with
                        | ServerFrame.Reply(_, HostReply.Sessions(page)) ->
                            let entry = page.entries |> List.find (fun entry -> entry.snapshot.session = id)

                            Expect.equal
                                entry.snapshot.state
                                SessionRunState.Idle
                                "headless client selected an idle Session"
                        | other -> failtestf "Expected the initial listing, got %O" other

                        store.Queue(
                            root.id,
                            MessageBody.Input(Source.System "user-shell", [ Part.Text "competing" ]),
                            at
                        )
                        |> Result.defaultWith failtest
                        |> ignore

                        let! busy = send (Request.Message submit)

                        match busy with
                        | ServerFrame.Problem problem ->
                            Expect.equal problem.code ProblemCode.Refused "busy admission is refused"
                            Expect.stringContains problem.text "busy" "reports the admission conflict"
                        | other -> failtestf "Expected a busy refusal, got %O" other

                        let unchanged = store.Session(root.id).Value
                        Expect.equal unchanged.settings root.settings "model and settings remain untouched"
                        Expect.equal unchanged.budget (Some 500L) "budget remains untouched"
                        Expect.isNone (store.Received(root.id, submit.id)) "no receipt on refusal"
                        Expect.hasLength (store.AttachQueued root.id) 1 "only the competing input was queued"

                        let database = Path.Combine(store.Directory, "galatea.sqlite")

                        use connection =
                            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source=%s{database};Pooling=False")

                        connection.Open()
                        use sql = connection.CreateCommand()

                        sql.CommandText <-
                            "CREATE TRIGGER reject_idle_receipt BEFORE INSERT ON messages WHEN NEW.client_id = 'headless' BEGIN SELECT RAISE(ABORT, 'test rollback'); END;"

                        sql.ExecuteNonQuery() |> ignore

                        try
                            let! _ = send (Request.Message submit)
                            failtest "expected the receipt insert to fail"
                        with :? Microsoft.Data.Sqlite.SqliteException as failure ->
                            Expect.stringContains failure.Message "test rollback" "trigger rejected the receipt insert"

                        Expect.equal
                            (store.Session(root.id).Value).settings
                            root.settings
                            "write failure rolls settings back"

                        Expect.equal
                            (store.Session(root.id).Value).budget
                            root.budget
                            "write failure rolls budget back"

                        Expect.isNone (store.Received(root.id, submit.id)) "write failure stores no receipt"

                        sql.CommandText <- "DROP TRIGGER reject_idle_receipt;"
                        sql.ExecuteNonQuery() |> ignore

                        let! received = send (Request.Message submit)
                        let acceptedId, _, _ = acceptedOf received
                        Expect.equal acceptedId id "same Session admitted the retry"
                        let changed = store.Session(root.id).Value
                        Expect.equal changed.settings.model "new-model" "model is committed with the receipt"
                        Expect.equal changed.budget (Some 25L) "budget is committed with the receipt"
                        Expect.isSome (store.Received(root.id, submit.id)) "receipt is durable"
                        let! repeated = send (Request.Message submit)
                        Expect.equal repeated received "redelivery bypasses admission"

                        let! fresh =
                            send (
                                Request.Message
                                    { submit with
                                        id = "fresh-idle"
                                        target =
                                            MessageTarget.Selector(
                                                "fresh-idle",
                                                { SessionSetup.empty with
                                                    workdir = Some(AbsolutePath.create directory)
                                                }
                                            )
                                    }
                            )

                        Expect.stringContains (problemOf fresh) "existing Session" "new roots use SessionSetup"

                        Expect.isNone
                            (store.Session(SessionId(SessionTarget.ofSelector "fresh-idle")))
                            "invalid overrides create no root"
                    })

            testCaseTask "idle context-only admission keeps its receipt queued without a model step"
            <| fun () ->
                withBatchService "idle-context" (fun directory store service send ->
                    task {
                        let root =
                            service.Host.CreateSession(
                                service.Store,
                                { settings with
                                    workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                }
                            )
                            |> Result.defaultWith failtest

                        let session = BackendProjection.sessionText root.id

                        let request =
                            match toSession "context" session "shell output" with
                            | Request.Message request ->
                                { request with
                                    non_interactive = false
                                    context_only = true
                                    admission = MessageAdmission.RequireIdle None
                                }
                            | _ -> failtest "expected a message"

                        let! accepted = send (Request.Message request)
                        let _, receipt, _ = acceptedOf accepted

                        let! replay =
                            send (
                                Request.Message
                                    { request with
                                        admission =
                                            MessageAdmission.RequireIdle(
                                                Some
                                                    {
                                                        binding = Some BindingRequest.empty
                                                        max_budget = None
                                                    }
                                            )
                                    }
                            )

                        Expect.equal replay accepted "an empty binding replays the original receipt"
                        let! idle = service.Host.WhenIdle within
                        Expect.isTrue idle "no worker scheduled"
                        Expect.isNone (store.Head root.id) "no attached context"
                        Expect.isFalse (service.Host.IsStepping root.id) "context alone does not step"
                        let queued = store.Log root.id |> List.exactlyOne
                        Expect.equal (BackendProjection.messageText queued.message.id) receipt "stable receipt"
                        Expect.isTrue queued.queued "context stays queued"
                    })

            testCaseTask "explicit require_idle false keeps the legacy request receipt"
            <| fun () ->
                withBatchService "legacy-idle-digest" (fun directory store _ send ->
                    task {
                        let root =
                            store.CreateSession(
                                { settings with
                                    workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                },
                                SessionLineage.Root None,
                                None,
                                at
                            )
                            |> Result.defaultWith failtest

                        let original =
                            match toSession "unchanged-request" (BackendProjection.sessionText root.id) "prompt" with
                            | Request.Message request -> { request with context_only = true }
                            | _ -> failtest "expected request"

                        let! first = send (Request.Message original)
                        first |> acceptedOf |> ignore

                        let explicitFalse =
                            (ClientProtocol.encode (Request.Message original))
                                .Replace("\"context_only\":true", "\"context_only\":true,\"require_idle\":false")
                            |> Protocol.decode ClientLimits.maxObjectUtf8Bytes
                            |> Result.defaultWith (failtestf "explicit false decodes: %O")

                        let! replay = send explicitFalse
                        Expect.equal replay first "an explicit false preserves receipt identity"

                        let! conflict =
                            send (
                                Request.Message
                                    { original with
                                        admission = MessageAdmission.RequireIdle None
                                    }
                            )

                        Expect.stringContains (problemOf conflict) "already used" "true changes admission semantics"
                    })

            testCaseTask "fork pairs outstanding calls before copying queued input"
            <| fun () ->
                withBatchService "fork-outstanding" (fun directory store service send ->
                    task {
                        let source =
                            service.Host.CreateSession(
                                service.Store,
                                { settings with
                                    workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                }
                            )
                            |> Result.defaultWith failtest

                        let call = call "pending" "probe" "{}"

                        let issuing =
                            MessageBody.Assistant
                                {
                                    model = "fake"
                                    parts = []
                                    calls = [ { call with id = "finished" }; call ]
                                    reasoning = None
                                    native = None
                                    usage = Usage.zero
                                    stop = StopReason.ToolUse
                                }

                        let issued = store.Append(source.id, issuing, at)

                        let recorded = MessageBody.Result("finished", TaskReply.Finished(toolText "done"))

                        store.Append(source.id, recorded, at) |> ignore

                        let task =
                            store.CreateTask(
                                source.id,
                                call,
                                (TaskState.Active ActiveTaskState.Running),
                                issued.message.id
                            )

                        let queued = user "follow up"
                        store.Queue(source.id, queued, at) |> Result.defaultWith failtest |> ignore

                        let sourceId = BackendProjection.sessionText source.id

                        let fork selector before =
                            send (Request.Control(selector, ControlRequest.Fork(sourceId, selector, before)))

                        let! reply = fork "copy" None
                        let target, _, _ = acceptedOf reply
                        let path = store.Path(SessionId target)
                        Expect.isTrue (Loop.completeToolHistory path) "the fork is ready for its next model request"

                        match List.map _.body path with
                        | [ first; known; MessageBody.Result("pending", TaskReply.Finished(Outcome.Unknown _)); last ] ->
                            Expect.equal
                                (first, known, last)
                                (issuing, recorded, queued)
                                "only the missing result is added"
                        | other -> failtestf "Unexpected fork history %O" other

                        Expect.isEmpty (store.Tasks(SessionId target)) "the fork never owns the original task"

                        let before =
                            store.Queue(source.id, user "leave in the source", at)
                            |> Result.defaultWith failtest
                            |> (_.message.id >> BackendProjection.messageText)

                        let! prefixed = fork "prefix" (Some before)
                        let prefix, _, _ = acceptedOf prefixed
                        let copied = store.Path(SessionId prefix)
                        Expect.equal (List.map _.body copied) (List.map _.body path) "queued prefix"

                        let! refused =
                            send (Request.Control("rewind-queued", ControlRequest.Rewind(sourceId, before)))

                        let offPath = "The input is not on the active conversation path."
                        Expect.equal (problemOf refused) offPath "queued rewind"

                        Expect.equal
                            (store.Task task.id).Value.state
                            (TaskState.Active ActiveTaskState.Running)
                            "source work continues"
                    })

            testCaseTask "a malformed session listing cursor correlates an invalid request"
            <| fun () ->
                withBatchService "invalid-session-cursor" (fun _ _ _ send ->
                    task {
                        let query =
                            { SessionsQuery.empty with
                                cursor = Some "30"
                            }

                        let! response = send (Request.Sessions("bad-cursor", query))

                        match response with
                        | ServerFrame.Problem problem ->
                            Expect.equal problem.id (Some "bad-cursor") "request correlation"
                            Expect.equal problem.code ProblemCode.InvalidRequest "malformed keyset cursor"
                        | other -> failtestf "Expected invalid cursor, got %O" other
                    })

            testCaseTask "a blocked subtree directory is reclaimed later without keeping deleted Sessions"
            <| fun () ->
                withBatchService "retry-delete" (fun _ store _ send ->
                    task {
                        let root =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let child () =
                            store.CreateSession(settings, Fixtures.lineageFor store (Some root.id) None, None, at)
                            |> Result.defaultWith failtest

                        let busy, sibling = child (), child ()
                        let blocked = store.SessionDirectory busy.id
                        let removable = store.SessionDirectory sibling.id

                        for folder in [ store.SessionDirectory root.id; blocked; removable ] do
                            Directory.CreateDirectory folder |> ignore
                            File.WriteAllText(Path.Combine(folder, "item"), "stored")

                        let original = File.GetUnixFileMode blocked

                        let request =
                            Request.DeleteSession("retry-delete", BackendProjection.sessionText root.id, true)

                        File.SetUnixFileMode(blocked, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                        try
                            let! first = send request

                            Expect.equal
                                first
                                (ServerFrame.Reply(
                                    "retry-delete",
                                    HostReply.Deleted(BackendProjection.sessionText root.id, 3)
                                ))
                                "the subtree deletion commits"

                            Expect.isEmpty (store.Sessions()) "all subtree rows are gone"
                            Expect.isTrue (Directory.Exists blocked) "failed directory remains"
                            Expect.isFalse (Directory.Exists removable) "sibling cleanup continued"
                        finally
                            if Directory.Exists blocked then
                                File.SetUnixFileMode(blocked, original)

                        let trigger =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let target = BackendProjection.sessionText trigger.id
                        let! second = send (Request.DeleteSession("next-delete", target, true))

                        Expect.equal
                            second
                            (ServerFrame.Reply("next-delete", HostReply.Deleted(target, 1)))
                            "the next deletion also retries cleanup"

                        Expect.isEmpty (store.Sessions()) "the trigger Session is also removed"

                        Expect.isEmpty
                            (Directory.GetDirectories(Path.Combine(store.Directory, "sessions")))
                            "no orphan directories"
                    })

            testCaseTask "child Session snapshots display the delegated prompt before and after execution"
            <| fun () ->
                withBatchService "child-preview" (fun _ store service _ ->
                    task {
                        let root =
                            store.CreateSession(settings, SessionLineage.Root None, None, at)
                            |> Result.defaultWith failtest

                        let opening = store.Append(root.id, user "root prompt", at)

                        let child =
                            store.SeedAgentChild(
                                settings,
                                root.id,
                                opening.message.id,
                                "inspect the file",
                                at,
                                SpawnContext.Fresh
                            )
                            |> Result.defaultWith failtest

                        let preview id = (service.ReadDetail id).Value.preview

                        Expect.equal (preview child.id) "inspect the file" "queued prompt preview"
                        let prompt = store.AttachQueued child.id |> List.exactlyOne
                        store.Append(child.id, turn "child reply" [], at) |> ignore
                        Expect.equal (preview child.id) "inspect the file" "completion preserves the delegated prompt"

                        store.MoveHead(child.id, Some prompt.message.id)
                        Expect.equal (preview child.id) "inspect the file" "rewind keeps the attached prompt"
                        Expect.equal (preview root.id) "root prompt" "root preview stays the same"
                    })

            testCaseTask "invalid first messages leave the same selector reusable with creation options"
            <| fun () ->
                withBatchService "validate-first" (fun directory store _ send ->
                    task {
                        let setup =
                            { SessionSetup.empty with
                                workdir = Some(AbsolutePath.create directory)
                                raw_prompt = Some true
                            }

                        let textFile = Path.Combine(directory, "valid.txt")
                        File.WriteAllText(textFile, "valid text")
                        let badImage = Path.Combine(directory, "broken.png")
                        File.WriteAllBytes(badImage, [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |])

                        for selector, attachments in
                            [ "bad-path", [ "missing.txt" ]; "bad-image", [ badImage ]; "empty", [] ] do
                            let request attachments =
                                Request.Message
                                    {
                                        id = "first-" + selector
                                        target = MessageTarget.Selector(selector, setup)
                                        text = ""
                                        attachments = attachments
                                        admission = MessageAdmission.Default
                                        non_interactive = false
                                        context_only = true
                                        json_schema = None
                                        command = None
                                    }

                            let! invalid = send (request attachments)

                            match invalid with
                            | ServerFrame.Problem problem -> Expect.equal problem.code ProblemCode.Refused "bad input"
                            | other -> failtestf "Expected input refusal, got %O" other

                            Expect.isNone
                                (store.Session(SessionId(SessionTarget.ofSelector selector)))
                                "validation runs before creation"

                            let! retried = send (request [ "valid.txt" ])

                            match retried with
                            | ServerFrame.Reply(_, HostReply.Accepted(_, id, _, _)) ->
                                Expect.equal id (SessionTarget.ofSelector selector) "same selector accepted with setup"
                            | other -> failtestf "Expected the fixed first message to succeed, got %O" other
                    })

            testCaseTask
                "failed durable first-message writes discard new roots and queue refusals discard existing attachments"
            <| fun () ->
                withBatchService "rollback-input" (fun directory store service send ->
                    task {
                        let attachment = Path.Combine(directory, "attachment.txt")
                        File.WriteAllText(attachment, "staged data")
                        let selector = "staged-root"
                        let createdId = SessionId(SessionTarget.ofSelector selector)

                        let newRequest =
                            Request.Message
                                {
                                    id = "staged"
                                    target =
                                        MessageTarget.Selector(
                                            selector,
                                            { SessionSetup.empty with
                                                workdir = Some(AbsolutePath.create directory)
                                                raw_prompt = Some true
                                            }
                                        )
                                    text = ""
                                    attachments = [ attachment ]
                                    admission = MessageAdmission.Default
                                    non_interactive = false
                                    context_only = false
                                    json_schema = None
                                    command = None
                                }

                        let database = Path.Combine(store.Directory, "galatea.sqlite")

                        use connection =
                            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source=%s{database};Pooling=False")

                        connection.Open()
                        use command = connection.CreateCommand()

                        command.CommandText <-
                            "CREATE TRIGGER refuse_admission BEFORE INSERT ON messages WHEN NEW.client_id = 'staged' BEGIN SELECT RAISE(ABORT, 'simulated write refusal'); END;"

                        command.ExecuteNonQuery() |> ignore

                        try
                            let! reply = send newRequest
                            failtestf "Expected the simulated storage failure, got %O" reply
                        with :? Microsoft.Data.Sqlite.SqliteException as failure ->
                            Expect.stringContains failure.Message "simulated write refusal" "durable admission failed"

                        Expect.isNone (store.Session createdId) "the unpublished root was discarded"

                        Expect.isFalse
                            (Directory.Exists(store.SessionDirectory createdId))
                            "the staged attachment and directory were removed"

                        let id = BackendProjection.sessionText createdId

                        let _, detail =
                            service.SubscribeSession (Request.SubscribeSession("probe", id)) (Some id)

                        Expect.isNone detail "the provisional root cannot supply a subscription baseline"

                        let existing =
                            store.CreateSession(
                                { settings with
                                    workspace = Galatea.Agent.Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                                },
                                SessionLineage.Root None,
                                None,
                                at
                            )
                            |> Result.defaultWith failtest

                        for n in 1..64 do
                            store.Queue(
                                existing.id,
                                user "queued",
                                at,
                                {
                                    id = string<int> n
                                    nonInteractive = false
                                    digest = "digest"
                                }
                            )
                            |> Result.defaultWith failtest
                            |> ignore

                        let! refused =
                            send (
                                Request.Message
                                    {
                                        id = "overflow"
                                        target = MessageTarget.Session(BackendProjection.sessionText existing.id)
                                        text = ""
                                        attachments = [ attachment ]
                                        admission = MessageAdmission.Default
                                        non_interactive = false
                                        context_only = false
                                        json_schema = None
                                        command = None
                                    }
                            )

                        match refused with
                        | ServerFrame.Problem problem ->
                            Expect.equal problem.code ProblemCode.Refused "the backend surfaces queue capacity"

                            Expect.stringContains
                                problem.text
                                "Too many queued inputs"
                                "the user can retry after draining"
                        | other -> failtestf "Expected capacity refusal, got %O" other

                        let files = Path.Combine(store.SessionDirectory existing.id, "files")
                        Expect.isEmpty (Directory.GetFiles files) "the existing root's staged files were rolled back"
                        Expect.isSome (store.Session existing.id) "the existing root remains"
                    })
        ]

let tests =
    testList
        "agent backend"
        [
            projectionTests
            summaryTests
            configTests
            rootWorktreeTests
            extraDirectoryTests
            instructionTests
            e2eTests
            planModeTests
            shellHostTests
            TeamAcceptanceTests.tests
            asyncDeletionTests
            skillRetentionTests
            sideQuestionTransportTests
            subscriptionTests
            hostStatusTests
            batchStorageTests
        ]
