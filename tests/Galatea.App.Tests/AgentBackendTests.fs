module Galatea.App.AgentBackendTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Protocol
open Galatea.Tui
open Galatea.Agent
open Galatea.TestSupport
open Galatea.App.Backend
open Galatea.App.Transport

let private within = TimeSpan.FromSeconds 10.

let private properties =
    Config.QuickThrowOnFailure.WithMaxTest(200).WithEndSize(40).WithQuietOnSuccess(true)

// Pure projection fixtures.

let private at = DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero)

let private settings =
    { model = "fake"
      effort = None
      directory = "/work"
      tools = Set.ofList [ "probe"; "run" ]
      mode = PermissionMode.Default }

let private session =
    { id = SessionId "s1"
      parent = None
      root = SessionId "s1"
      title = None
      head = None
      settings = settings
      spent = Usage.zero
      budget = None
      closed = false }

let private context: ProjectionContext =
    { instance = "instance"
      subject = fun _ arguments -> Some arguments
      suggest = fun _ _ _ -> None
      estimateContext = fun session path -> Some(Context.estimate (Context.build session.settings "" [] path))
      contextWindow = 1000L }

let private turn text calls =
    MessageBody.Assistant
        { model = "fake"
          parts = [ Part.Text text ]
          calls = calls
          reasoning = None
          native = None
          usage = Usage.zero
          stop = StopReason.Natural }

/// A linear log of bodies with sequences 1..n, its head at the last message.
let private linear (bodies: MessageBody list) =
    let log =
        bodies
        |> List.mapi (fun index body ->
            { sequence = int64 (index + 1)
              queued = false
              message =
                { id = MessageId("m" + string<int> index)
                  session = session.id
                  parent =
                    if index = 0 then
                        None
                    else
                        Some(MessageId("m" + string<int> (index - 1)))
                  at = at
                  body = body } })

    let head = log |> List.tryLast |> Option.map _.message.id
    BackendProjection.ofLog { session with head = head } log []

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private conversation pageSize =
    { ConversationQuery.empty with
        pageSize = pageSize }

/// Every page from the newest backwards, following cursors.
let private allPages (view: SessionView) (query: ConversationQuery) =
    let rec go cursor acc guard =
        match BackendProjection.page context (fun _ -> None) view { query with cursor = cursor } with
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
        [ Gen.elements [ "a"; "hello"; "ünïcode"; "" ] |> Gen.map user
          Gen.elements [ "answer"; "more" ] |> Gen.map (fun text -> turn text [])
          Gen.constant (MessageBody.Notice "Interrupted.") ]

/// The same Session as protocol records, for the client-side projection.
let private records (view: SessionView) =
    view.chain |> List.map (BackendProjection.messageRecord context (fun _ -> None)),
    view.tasks |> List.map (BackendProjection.taskRecord context)

let private projectionTests =
    testList
        "agent backend projection/unit"
        [ testCase "the client derives items and Calls from the host's records of storage"
          <| fun () ->
              let call id name =
                  { id = id
                    name = name
                    arguments = "{\"command\":\"" + id + "\"}" }

              let assistant =
                  MessageBody.Assistant
                      { model = "fake"
                        parts = [ Part.Text "working" ]
                        calls = [ call "c1" "run"; call "c2" "probe"; call "c3" "run" ]
                        reasoning = Some "thinking"
                        native = None
                        usage = Usage.zero
                        stop = StopReason.ToolUse }

              let view =
                  linear
                      [ user "start"
                        MessageBody.Input(Source.Harness "user-shell", [ Part.Text "$ ls" ])
                        MessageBody.Input(Source.Agent(SessionId "child"), [ Part.Text "from child" ])
                        assistant
                        MessageBody.Result("c1", TaskReply.Finished(Outcome.Returned [ Part.Text "ok" ]))
                        MessageBody.Result("c2", TaskReply.Started(TaskId "t2", FileRef "tasks/t2.out"))
                        MessageBody.Result("c3", TaskReply.Finished(Outcome.Denied "no"))
                        MessageBody.Input(Source.Task(TaskId "t2"), [ Part.Text "t2 finished" ])
                        MessageBody.Summary "earlier work"
                        MessageBody.Notice "Stopped."
                        turn "done" [] ]

              let task id callId state =
                  { id = TaskId id
                    session = session.id
                    turn = Some(MessageId "m3")
                    callId = callId
                    name = "probe"
                    arguments = "{}"
                    state = state
                    output = FileRef("tasks/" + id + ".out")
                    startedAt = Some at
                    finishedAt = None }

              let view =
                  { view with
                      tasks = [ task "t2" "c2" (TaskState.Done(Outcome.Failed "broke")) ] }

              let messages, tasks = records view
              let items = Galatea.Tui.RecordProjection.items messages tasks

              Expect.equal
                  (items |> List.map (fun item -> item.kind, item.id))
                  [ ItemKind.User, "input:m0"
                    ItemKind.Context, "input:m1"
                    ItemKind.Message, "input:m2"
                    ItemKind.Reasoning, "stream:m2:reasoning"
                    ItemKind.Assistant, "stream:m2"
                    ItemKind.Tool, "call:m3/c1"
                    ItemKind.Tool, "call:m3/c2"
                    ItemKind.Tool, "call:m3/c3"
                    ItemKind.Summary, "stream:m7"
                    ItemKind.Notice, "input:m9"
                    ItemKind.Assistant, "stream:m9" ]
                  "one item per visible fact; results and task notifications fold into their call"

              let state id =
                  items |> List.find (fun item -> item.id = id) |> _.state

              Expect.equal (state "call:m3/c1") ItemState.Returned "a finished result"
              Expect.equal (state "call:m3/c2") ItemState.Failed "a started task's outcome"
              Expect.equal (state "call:m3/c3") ItemState.Refused "a denied call"

              let call =
                  let records = SessionRecords.addMessages messages SessionRecords.empty
                  SessionRecords.call records (BackendProjection.taskRecord context view.tasks.Head)

              Expect.equal call.call "m3/c2" "a task's Call is keyed by the turn that issued it"
              Expect.equal call.state CallRunState.Settled "a done task settles its Call"

              Expect.equal
                  (BackendProjection.questionId view view.tasks.Head)
                  call.call
                  "permission prompts name the same key"

          testCase "a page reads attachment lengths only for projected message parts"
          <| fun () ->
              let image = FileRef "files/image.png"
              let saved = FileRef "results/saved.txt"
              let missing = FileRef "results/missing.txt"

              let call =
                  { id = "c1"
                    name = "probe"
                    arguments = "{}" }

              let view =
                  { linear
                        [ MessageBody.Input(Source.User, [ Part.Image(image, "image/png") ])
                          turn "" [ call ]
                          MessageBody.Result("c1", TaskReply.Finished(Outcome.Returned [ Part.Saved(saved, "peek") ])) ] with
                      tasks =
                          [ { id = TaskId "t1"
                              session = session.id
                              turn = Some(MessageId "m1")
                              callId = call.id
                              name = call.name
                              arguments = call.arguments
                              state = TaskState.Done(Outcome.Returned [ Part.Saved(missing, "missing") ])
                              output = FileRef "tasks/t1.out"
                              startedAt = Some at
                              finishedAt = Some at } ] }

              let requested = ResizeArray<FileRef>()

              let length file =
                  requested.Add file

                  if file = missing then None else Some 42L

              let newer =
                  BackendProjection.page context length view (conversation 2)
                  |> Result.defaultWith failtest

              Expect.isEmpty requested "result and task previews do not read file lengths"

              requested.Clear()

              let older =
                  BackendProjection.page
                      context
                      length
                      view
                      { conversation 2 with
                          cursor = newer.cursor }
                  |> Result.defaultWith failtest

              Expect.sequenceEqual requested [ image ] "the older image is resolved only when read"

              match older.messages[0].body with
              | MessageContent.Input(_, content, _) ->
                  Expect.equal
                      content.parts
                      [ HistoryPart.Image("files/image.png", "image/png", Some 42L) ]
                      "message bytes"
              | body -> failtestf "Expected input, got %A" body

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
                              after = Some(int64 after) }

                      allPages view query |> List.map _.id = expected)
              )

          testCase "record text slices reassemble the full text on character boundaries"
          <| fun () ->
              let arbitrary =
                  gen {
                      let! text = Gen.elements [ ""; "plain"; "ünïcödé"; "日本語のテキスト"; "😀 emoji 😀" ]
                      let! repeat = Gen.choose (1, 40)
                      let! window = Gen.choose (1, 16)
                      return String.replicate repeat text, window
                  }
                  |> Arb.fromGen

              Check.One(
                  properties,
                  Prop.forAll arbitrary (fun (text, window) ->
                      let rec collect offset acc =
                          match BackendProjection.slice (RecordId.create "e") RecordField.Text text offset window with
                          | Error reason -> failtest reason
                          | Ok slice when slice.complete -> List.rev (slice.text :: acc)
                          | Ok slice -> collect slice.range_end (slice.text :: acc)

                      String.concat "" (collect 0L []) = text)
              )

          testCase "assistant turns, tool calls, and results project to client items"
          <| fun () ->
              let call =
                  { id = "c1"
                    name = "probe"
                    arguments = "/work/a" }

              let view =
                  linear
                      [ user "look"
                        turn "probing" [ call ]
                        MessageBody.Result("c1", TaskReply.Finished(Outcome.Returned [ Part.Text "found" ]))
                        MessageBody.Summary "short"
                        MessageBody.Notice "Interrupted." ]

              let messages, tasks = records view
              let items = Galatea.Tui.RecordProjection.items messages tasks

              Expect.equal
                  (items |> List.map (fun item -> item.kind, item.id))
                  [ ItemKind.User, "input:m0"
                    ItemKind.Assistant, "stream:m0"
                    ItemKind.Tool, "call:m1/c1"
                    ItemKind.Summary, "stream:m2"
                    ItemKind.Notice, "input:m4" ]
                  "one item per visible fact; results fold into their call"

              let tool = items |> List.find (fun item -> item.kind = ItemKind.Tool)
              Expect.equal tool.state ItemState.Returned "the call shows its outcome"
              Expect.equal tool.text "found" "the result text"
              Expect.equal tool.recordPosition (Some 3L) "a settled call takes its result's sequence"

              let summary = items |> List.find (fun item -> item.kind = ItemKind.Summary)
              Expect.equal summary.recordPosition (Some 4L) "the seam position is retained as a number"

              match BackendProjection.fieldText view (RecordId.create "m3") RecordField.Text with
              | Ok(FieldText.Inline text) ->
                  Expect.equal summary.text text "the preview and full read use the same source coordinates"
              | other -> failtestf "Expected inline summary text, got %A" other

          testCase "permission snapshots with long allow rules fit the client question limit"
          <| fun () ->
              let arguments = "{\"command\":\"" + String.replicate 12_000 "界" + "\"}"

              let task: TaskRecord =
                  { id = TaskId "waiting"
                    session = session.id
                    turn = None
                    callId = "approval"
                    name = "run"
                    arguments = arguments
                    state = TaskState.WaitingForPermission "/reviewed"
                    output = FileRef "tasks/waiting.txt"
                    startedAt = None
                    finishedAt = None }

              let view = { linear [] with tasks = [ task ] }

              let projection =
                  { context with
                      suggest = fun (_, directory) _ _ -> Some [ "run(" + directory + " " + arguments + ")" ] }

              let snapshot =
                  BackendProjection.snapshot projection None (SessionState.WaitingForUser [ task.id ]) false None view

              let question = snapshot.question.Value

              Expect.isLessThanOrEqual
                  (System.Text.Encoding.UTF8.GetByteCount question.text)
                  ClientLimits.maxQuestionUtf8Bytes
                  "the full authorization prompt fits in a notification"

              Expect.stringContains
                  question.text
                  "Working directory: /reviewed"
                  "the prompt shows the recorded directory"

              Expect.stringContains question.text "Always allow adds: run(/reviewed " "the rule uses the same directory"

              let notification = Notification.Session snapshot

              let decoded =
                  Protocol.encode notification
                  |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes

              Expect.equal decoded (Ok notification) "a projected question is readable over HTTP"

          testCase "truncated arguments and outcomes make their message records incomplete"
          <| fun () ->
              let longText = String.replicate 2_000 "界"

              let call: ToolCall =
                  { id = "call"
                    name = "run"
                    arguments = longText }

              let assistant =
                  MessageBody.Assistant
                      { model = "fake"
                        parts = [ Part.Text "answer" ]
                        calls = [ call ]
                        reasoning = Some "thought"
                        native = None
                        usage = Usage.zero
                        stop = StopReason.ToolUse }

              let view =
                  linear
                      [ assistant
                        MessageBody.Result(call.id, TaskReply.Finished(Outcome.Failed longText)) ]

              let messages, _ = records view

              match messages[0].body, messages[1].body with
              | MessageContent.Assistant(content, _, [ call ]), MessageContent.Result(_, ToolReply.Finished outcome) ->
                  Expect.isFalse call.arguments_complete "the call preview was cut"
                  Expect.isFalse content.complete "the assistant record reports the truncated call"
                  Expect.isFalse outcome.complete "the outcome preview was cut"
              | bodies -> failtestf "Expected an assistant and its result, got %A" bodies

              let record = RecordId.create "m0"

              Expect.equal
                  (BackendProjection.fieldText view record RecordField.Reasoning)
                  (Ok(FieldText.Inline "thought"))
                  "reasoning is a distinct retained field"

              Expect.equal
                  (BackendProjection.fieldText view record RecordField.Text)
                  (Ok(FieldText.Inline "answer"))
                  "ordinary text has its own field"

          testCase "a bind changes the permission mode and the snapshot reports it"
          <| fun () ->
              let applyBinding =
                  Controls.bind
                      settings.tools
                      { BindingRequest.empty with
                          permission_mode = Some SessionPermissionMode.Plan }
                      None
                  |> Result.defaultWith failtest

              let latest = { settings with model = "new model" }
              let changed = applyBinding latest
              Expect.equal changed.mode PermissionMode.Plan "the mode changes"
              Expect.equal changed.model latest.model "the bind preserves the latest value of fields it does not change"

              let view = linear [ user "hi" ]

              let snapshot =
                  BackendProjection.snapshot
                      context
                      None
                      SessionState.Idle
                      false
                      None
                      { view with
                          session = { view.session with settings = changed } }

              Expect.equal snapshot.binding.permission_mode SessionPermissionMode.Plan "snapshot mode"

          testCase "a history cursor survives appending messages but expires after a rewind"
          <| fun () ->
              let before = linear [ user "one"; turn "a" []; user "two" ]
              let view = linear [ user "one"; turn "a" []; user "two"; turn "b" [] ]
              Expect.equal view.pathPosition 0L "no rewind yet"

              let first =
                  BackendProjection.page context (fun _ -> None) before (conversation 2)
                  |> Result.defaultWith failtest

              Expect.isSome first.cursor "there is an older page"

              let continuation =
                  { conversation 2 with
                      cursor = first.cursor }

              let older =
                  BackendProjection.page context (fun _ -> None) view continuation
                  |> Result.defaultWith failtest

              Expect.equal older.snapshot first.snapshot "the cursor keeps the original snapshot"
              Expect.equal (older.messages |> List.map _.id) [ "m0" ] "the cursor continues to older messages"

              let rewound =
                  BackendProjection.ofLog
                      { view.session with
                          head = Some(MessageId "m1") }
                      view.chain
                      []

              Expect.equal rewound.pathPosition 4L "abandoned messages move the path position"
              Expect.equal rewound.historyPosition 4L "history keeps every sequence"

              Expect.equal
                  (BackendProjection.page context (fun _ -> None) rewound continuation)
                  (Error "Conversation path changed; refresh the Session before reading history.")
                  "the rewind invalidates the cursor"

          testCase "a streaming step names the message it follows until its turn is stored"
          <| fun () ->
              let view = linear [ user "hi" ]

              let observed =
                  Some
                      { view = view
                        state = SessionState.Running
                        stepping = false
                        owner = None }

              let first, state =
                  Presentation.event
                      context
                      (fun _ -> None)
                      (Event.Delta(session.id, false, "he"))
                      observed
                      Presentation.empty

              Expect.isFalse (Presentation.observes (Event.Delta(session.id, false, "x")) state) "the step is open"

              let second, state =
                  Presentation.event context (fun _ -> None) (Event.Delta(session.id, false, "llo")) None state

              let afters notifications =
                  notifications
                  |> List.choose (function
                      | Notification.Delta(_, after, _, text) -> Some(after, text)
                      | _ -> None)

              Expect.equal (afters first) [ Some "m0", "he" ] "the first delta follows the head"
              Expect.equal (afters second) [ Some "m0", "llo" ] "later deltas keep the step"

              let message =
                  { id = MessageId "m1"
                    session = session.id
                    parent = Some(MessageId "m0")
                    at = at
                    body = turn "hello" [] }

              let entry =
                  { sequence = 42L
                    queued = false
                    message = message }

              let stored, state =
                  Presentation.event context (fun _ -> None) (Event.MessageAppended entry) observed state

              Expect.isTrue
                  (stored
                   |> List.exists (function
                       | Notification.Message record ->
                           record.id = "m1"
                           && (match record.body with
                               | MessageContent.Assistant _ -> true
                               | _ -> false)
                           && record.sequence = entry.sequence
                       | _ -> false))
                  "the stored turn is sent as a record"

              Expect.isTrue state.steps.IsEmpty "no step stays open"

          testCase "unchanged snapshots are not published twice"
          <| fun () ->
              let observed =
                  { view = linear [ user "hi" ]
                    state = SessionState.Idle
                    stepping = false
                    owner = None }

              let first, state = Presentation.session context observed Presentation.empty
              let second, _ = Presentation.session context observed state
              Expect.hasLength first 1 "first snapshot"
              Expect.isEmpty second "unchanged" ]

// End-to-end fixtures: the backend behind the in-process transport.

type private FakeModel() =
    let responders =
        ConcurrentQueue<ModelRequest -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>>>()

    let requests = ConcurrentQueue<ModelRequest>()

    member _.Requests = List.ofSeq requests

    member _.Reply(text: string, calls: ToolCall list) =
        responders.Enqueue(fun _ _ ->
            Task.FromResult(
                Ok
                    { model = "fake"
                      parts = [ Part.Text text ]
                      calls = calls
                      reasoning = None
                      native = None
                      usage =
                        { Usage.zero with
                            input = 10L
                            output = 5L }
                      stop =
                        if calls.IsEmpty then
                            StopReason.Natural
                        else
                            StopReason.ToolUse }
            ))

    member _.Block() =
        responders.Enqueue(fun _ cancellation ->
            task {
                do! Task.Delay(Timeout.Infinite, cancellation)

                return
                    Error
                        { kind = ProviderErrorKind.Other
                          message = "unreachable"
                          started = false
                          retryAfter = None }
            })

    member _.Adapter =
        { stream =
            fun request emit cancellation ->
                requests.Enqueue request

                match responders.TryDequeue() with
                | true, respond ->
                    emit false "streamed"
                    respond request cancellation
                | _ ->
                    Task.FromResult(
                        Error
                            { kind = ProviderErrorKind.Other
                              message = "No scripted reply."
                              started = false
                              retryAfter = None }
                    ) }

let private tool name kind (target: string -> Target) =
    { spec =
        { name = name
          description = name
          schema = "{}" }
      source = "Test adapter"
      kind = kind
      inlineWait = TimeSpan.FromSeconds 5.
      target = fun _ arguments -> Ok(target arguments)
      run = fun _ arguments _ -> Task.FromResult(Outcome.Returned [ Part.Text(name + " " + arguments) ]) }

type private Client(connection: IClientConnection) =
    let received = ConcurrentQueue<Notification>()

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

    member this.WaitFor(pick: Notification -> 'T option, message: string, ?after: int) =
        task {
            let mutable found = None

            do!
                waitUntil
                    within
                    (fun () ->
                        found <- this.Received |> List.skip (defaultArg after 0) |> List.tryPick pick
                        Task.FromResult found.IsSome)
                    message

            return found.Value
        }

    /// Sends a request and returns its response.
    member this.Ask(request: Request) =
        task {
            let after = received.Count
            let! sent = connection.Send(request, CancellationToken.None)
            Expect.isOk sent "request sent"
            return! this.WaitFor((fun n -> if Response.matches request n then Some n else None), "response", after)
        }

    /// Waits for an idle snapshot of a Session after it stored a message at `position` or later.
    member this.Idle(session: string, position: int64) =
        this.WaitFor(
            (fun _ ->
                this.Received
                |> List.skipWhile (function
                    | Notification.Message message -> not (message.session = session && message.sequence >= position)
                    | _ -> position > 0L)
                |> List.tryPick (function
                    | Notification.Session s when s.session = session && s.state = SessionRunState.Idle -> Some s
                    | _ -> None)),
            "Session became idle"
        )

let private message id selector workdir text =
    Request.Message
        { id = id
          target = MessageTarget.Selector(selector, Some workdir, None, None)
          text = text
          attachments = []
          context_only = false }

let private toSession id session text =
    Request.Message
        { id = id
          target = MessageTarget.Session session
          text = text
          attachments = []
          context_only = false }

let private acceptedOf =
    function
    | Notification.Accepted(_, session, input, sequence) -> session, input, sequence
    | other -> failtestf "expected accepted, got %A" other

let private problemOf =
    function
    | Notification.Problem problem -> problem.text
    | other -> failtestf "expected a problem, got %A" other

let private historyOf (client: Client) id session =
    task {
        match!
            client.Ask(
                Request.ReadHistory(
                    id,
                    { session = session
                      view = HistoryReadView.Conversation ConversationQuery.empty }
                )
            )
        with
        | Notification.History(_, HistoryReply.Conversation page) ->
            return Galatea.Tui.RecordProjection.items page.messages page.tasks
        | other -> return failtestf "expected history, got %A" other
    }

/// Runs one backend on `directory` with `body` as its client.
let private backendWith configure directory (model: FakeModel) (body: Client -> string -> Task<unit>) =
    task {
        let workdir = Path.Combine(directory, "work")
        Directory.CreateDirectory workdir |> ignore

        let tools =
            [ tool "probe" ToolKind.Read (fun arguments -> Target.Path(Path.Combine(workdir, arguments)))
              tool "run" ToolKind.Execute Target.Command ]

        let factory: ServiceFactory =
            fun _ _ _ ->
                { model = fun _ -> model.Adapter
                  tools = tools
                  notices = []
                  forgetSession = ignore
                  close = fun () -> Task.CompletedTask }
                |> configure
                |> Ok
                |> Task.FromResult

        let! outcome =
            AgentBackend.standalone
                factory
                directory
                (fun _ ->
                    InProcessTransport.create (fun connection _ _ ->
                        task {
                            do! body (Client connection) workdir
                            return Ok()
                        }))
                CancellationToken.None

        Expect.equal outcome (Ok()) "backend run"
    }

let private backend = backendWith id

let private withBackend (model: FakeModel) body =
    Fixtures.withDirectory "agent-backend" (fun directory -> backend directory model body)

let private e2eTests =
    testList
        "agent backend/e2e"
        [ testCaseTask "a message streams, replies, and reads back as history"
          <| fun () ->
              let model = FakeModel()
              model.Reply("hello back", [])

              withBackend model (fun client workdir ->
                  task {
                      let! response = client.Ask(message "m1" "main" workdir "hello")
                      let session, input, sequence = acceptedOf response
                      let! idle = client.Idle(session, sequence + 1L)
                      Expect.equal idle.selector "main" "the snapshot keeps the selector"
                      Expect.equal idle.binding.workdir workdir "binding"

                      let! _ =
                          client.WaitFor(
                              (function
                              | Notification.Delta(s, _, false, "streamed") when s = session -> Some()
                              | _ -> None),
                              "delta"
                          )

                      let! _ =
                          client.WaitFor(
                              (function
                              | Notification.Message record when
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

          testCaseTask "redelivering a message with the same request ID stores it once"
          <| fun () ->
              let model = FakeModel()
              model.Reply("once", [])

              withBackend model (fun client workdir ->
                  task {
                      let request = message "same" "main" workdir "hello"
                      let! first = client.Ask request
                      let session, _, sequence = acceptedOf first
                      let! _ = client.Idle(session, sequence + 1L)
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
                          { id = "capture"
                            target = MessageTarget.Selector("main", Some workdir, None, None)
                            text = "命令"
                            attachments = []
                            context_only = true }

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

                      let! page =
                          client.Ask(
                              Request.ReadHistory(
                                  "capture-history",
                                  { session = session
                                    view = HistoryReadView.Conversation ConversationQuery.empty }
                              )
                          )

                      match page with
                      | Notification.History(_, HistoryReply.Conversation history) ->
                          let stored = List.exactlyOne history.messages
                          Expect.equal (stored.id, stored.sequence) (input, sequence) "history agrees with the receipt"
                          Expect.isTrue stored.queued "context-only input waits for the next step"
                      | other -> failtestf "expected history, got %A" other
                  })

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
                                  SettingsRequest.Capabilities
                                      { session_id = session
                                        query = ""
                                        cursor = None
                                        page_size = 20 }
                              )
                          )

                      match reply with
                      | Notification.Capabilities(_, page) ->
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
                      | other -> failtestf "expected tools, got %A" other
                  })

          testCaseTask "a command waits for approval and the answer runs it"
          <| fun () ->
              let model = FakeModel()

              model.Reply(
                  "running",
                  [ { id = "c1"
                      name = "run"
                      arguments = "make" } ]
              )

              model.Reply("waiting", [])
              model.Reply("built", [])

              withBackend model (fun client workdir ->
                  task {
                      let! response = client.Ask(message "m1" "main" workdir "build")
                      let session, _, _ = acceptedOf response

                      let! waiting =
                          client.WaitFor(
                              (function
                              | Notification.Session s when s.session = session && s.question.IsSome -> Some s
                              | _ -> None),
                              "a permission prompt"
                          )

                      let question = waiting.question.Value
                      Expect.equal waiting.state SessionRunState.Waiting "waiting for the user"
                      Expect.equal question.options [ "Deny"; "Approve once"; "Always allow" ] "approval choices"
                      Expect.stringContains question.text ("Working directory: " + workdir) "the Session's directory"
                      Expect.stringContains question.text "Always allow adds: run(make)" "the rule is named"

                      let! blocked =
                          client.WaitFor(
                              (function
                              | Notification.Task task when task.session = session && task.state = TaskRunState.Waiting ->
                                  Some task
                              | _ -> None),
                              "the waiting task"
                          )

                      Expect.equal blocked.name "run" "the waiting task is the call that needs approval"

                      let! typo = client.Ask(Request.Answer("invalid", session, question.id, "Approve eventually"))

                      match typo with
                      | Notification.Problem problem ->
                          Expect.equal problem.text "Unrecognized permission answer." "a typo leaves the prompt open"
                      | reply -> failtestf "Expected a refusal, got %A" reply

                      let! answered = client.Ask(Request.Answer("a1", session, question.id, "Approve once"))
                      acceptedOf answered |> ignore

                      do!
                          waitUntil
                              within
                              (fun () ->
                                  task {
                                      let! entries = historyOf client (Guid.NewGuid().ToString "N") session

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
                  [ { id = "q1"
                      name = "ask_user"
                      arguments = """{"question":"Which target?","options":["debug","release"]}""" } ]
              )

              model.Reply("waiting for the answer", [])
              model.Reply("building release", [])

              withBackend model (fun client workdir ->
                  task {
                      let! response = client.Ask(message "m1" "main" workdir "build it")
                      let session, _, _ = acceptedOf response

                      let! waiting =
                          client.WaitFor(
                              (function
                              | Notification.Session s when s.session = session && s.question.IsSome -> Some s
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
                              (fun () ->
                                  task {
                                      let! entries = historyOf client (Guid.NewGuid().ToString "N") session

                                      return entries |> List.exists (fun item -> item.text = "building release")
                                  })
                              "the model continues after the answer"
                  })

          testCaseTask "always allow saves a rule and the same command later runs without a prompt"
          <| fun () ->
              let model = FakeModel()

              let make =
                  [ { id = "c1"
                      name = "run"
                      arguments = "make" } ]

              model.Reply("running", make)
              model.Reply("waiting", [])
              model.Reply("built", [])
              model.Reply("running again", [ { make.Head with id = "c2" } ])
              model.Reply("built again", [])

              Fixtures.withDirectory "agent-backend-always" (fun directory ->
                  backend directory model (fun client workdir ->
                      task {
                          let! response = client.Ask(message "m1" "main" workdir "build")
                          let session, _, _ = acceptedOf response

                          let! waiting =
                              client.WaitFor(
                                  (function
                                  | Notification.Session s when s.session = session && s.question.IsSome -> Some s
                                  | _ -> None),
                                  "a permission prompt"
                              )

                          let! answered =
                              client.Ask(Request.Answer("a1", session, waiting.question.Value.id, "Always allow"))

                          acceptedOf answered |> ignore

                          let config = File.ReadAllText(Path.Combine(directory, "config.json"))
                          Expect.stringContains config "run(make)" "the rule is saved in the user configuration"

                          let returned count =
                              waitUntil
                                  within
                                  (fun () ->
                                      task {
                                          let! entries = historyOf client (Guid.NewGuid().ToString "N") session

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

              model.Reply(
                  "running",
                  [ { id = "c1"
                      name = "run"
                      arguments = "make" } ]
              )

              model.Reply("waiting", [])
              model.Reply("built", [])

              let executedIn =
                  TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

              let run =
                  { tool "run" ToolKind.Execute Target.Command with
                      target =
                          fun scope arguments -> Ok(Target.Command(arguments + " " + Path.GetFileName scope.directory))
                      run =
                          fun ctx _ _ ->
                              executedIn.SetResult ctx.directory
                              Task.FromResult(Outcome.Returned []) }

              Fixtures.withDirectory "agent-backend-reviewed-directory" (fun directory ->
                  backendWith
                      (fun services -> { services with tools = [ run ] })
                      directory
                      model
                      (fun client workdir ->
                          task {
                              let alternate =
                                  Directory.CreateDirectory(Path.Combine(directory, "alternate")).FullName

                              let! response = client.Ask(message "m1" "main" workdir "build")
                              let session, _, _ = acceptedOf response

                              let! prompt =
                                  client.WaitFor(
                                      (function
                                      | Notification.Session s when s.session = session -> s.question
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
                                                  workdir = Some alternate }
                                          )
                                      )
                                  )

                              let! refused = bind "b1"
                              Expect.stringContains (problemOf refused) "open permission prompts" "rebind is refused"

                              let! answered = client.Ask(Request.Answer("a1", session, prompt.id, "Always allow"))
                              acceptedOf answered |> ignore
                              let! actual = executedIn.Task.WaitAsync within
                              Expect.equal actual workdir "approval runs in the directory that was reviewed"

                              let config = File.ReadAllText(Path.Combine(directory, "config.json"))

                              Expect.stringContains
                                  config
                                  ("run(make " + Path.GetFileName workdir + ")")
                                  "only the reviewed rule is saved"

                              let! rebound = bind "b2"
                              acceptedOf rebound |> ignore
                          }))

          testCaseTask "stop interrupts the step; rename and close update the snapshot"
          <| fun () ->
              let model = FakeModel()
              model.Block()

              withBackend model (fun client workdir ->
                  task {
                      let! response = client.Ask(message "m1" "main" workdir "think long")
                      let session, _, _ = acceptedOf response

                      let! _ =
                          client.WaitFor(
                              (function
                              | Notification.Session s when
                                  s.session = session && s.state = SessionRunState.Running && s.stepping
                                  ->
                                  Some()
                              | _ -> None),
                              "running"
                          )

                      let! stopped = client.Ask(Request.Control("c1", ControlRequest.Cancel session))
                      acceptedOf stopped |> ignore

                      let! _ =
                          client.WaitFor(
                              (function
                              | Notification.Message { session = s
                                                       body = MessageContent.Notice { text = "Interrupted." } } when
                                  s = session
                                  ->
                                  Some()
                              | _ -> None),
                              "the interruption notice"
                          )

                      let! _ = client.Idle(session, 0L)

                      let! renamed =
                          client.Ask(
                              Request.Rename(
                                  "r1",
                                  { session_id = session
                                    title = "Renamed" }
                              )
                          )

                      Expect.equal renamed (Notification.Renamed("r1", session)) "renamed"

                      let! _ =
                          client.WaitFor(
                              (function
                              | Notification.Session s when s.session = session && s.title = Some "Renamed" -> Some()
                              | _ -> None),
                              "the title reaches the snapshot"
                          )

                      let! closed = client.Ask(Request.Control("c2", ControlRequest.Close session))
                      acceptedOf closed |> ignore

                      let! _ =
                          client.WaitFor(
                              (function
                              | Notification.Session s when s.session = session && s.state = SessionRunState.Closed ->
                                  Some()
                              | _ -> None),
                              "closed"
                          )

                      let! refused = client.Ask(toSession "m2" session "more")
                      Expect.equal (problemOf refused) "The Session is closed." "a closed Session refuses input"
                  })

          testCaseTask "cancel interrupts the model while rewind stops abandoned background and waiting tasks"
          <| fun () ->
              task {
                  for withQuestion in [ false; true ] do
                      let model = FakeModel()

                      model.Reply(
                          "starting work",
                          [ { id = "slow"
                              name = "probe"
                              arguments = "file" }
                            if withQuestion then
                                { id = "q"
                                  name = "ask_user"
                                  arguments = """{"question":"Which target?"}""" } ]
                      )

                      model.Block()

                      let started =
                          TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let ended =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let configure (services: Services) =
                          { services with
                              tools =
                                  services.tools
                                  |> List.map (fun tool ->
                                      if tool.spec.name = "probe" then
                                          { tool with
                                              inlineWait = TimeSpan.Zero
                                              run =
                                                  fun _ _ cancellation ->
                                                      task {
                                                          try
                                                              started.SetResult cancellation
                                                              do! Task.Delay(Timeout.Infinite, cancellation)
                                                              return Outcome.Returned []
                                                          finally
                                                              ended.SetResult()
                                                      } }
                                      else
                                          tool) }

                      do!
                          Fixtures.withDirectory "agent-backend-rewind-tasks" (fun directory ->
                              backendWith configure directory model (fun client workdir ->
                                  task {
                                      let! response = client.Ask(message "m1" "main" workdir "begin")
                                      let session, input, _ = acceptedOf response

                                      let! running =
                                          client.WaitFor(
                                              (function
                                              | Notification.Task task when task.state = TaskRunState.Running ->
                                                  Some task
                                              | _ -> None),
                                              "a background task is running"
                                          )

                                      do!
                                          waitUntil
                                              within
                                              (fun () -> Task.FromResult(model.Requests.Length = 2))
                                              "the follow-up model step starts"

                                      let rewind id =
                                          client.Ask(Request.Control(id, ControlRequest.Rewind(session, input)))

                                      let! refused = rewind "busy"

                                      Expect.equal
                                          (problemOf refused)
                                          "Stop the Session before rewinding it."
                                          "rewind refuses the model step"

                                      let! cancelled =
                                          client.Ask(Request.Control("cancel", ControlRequest.Cancel session))

                                      acceptedOf cancelled |> ignore

                                      let! _ =
                                          client.WaitFor(
                                              (function
                                              | Notification.Message { body = MessageContent.Notice { text = "Interrupted." } } ->
                                                  Some()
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
                                              | Notification.Session snapshot when
                                                  snapshot.session = session
                                                  && snapshot.state = (if withQuestion then
                                                                           SessionRunState.Waiting
                                                                       else
                                                                           SessionRunState.Running)
                                                  && not snapshot.stepping
                                                  && snapshot.question.IsSome = withQuestion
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
                                                      (fun () ->
                                                          task {
                                                              attempt <- attempt + 1
                                                              let! reply = rewind (sprintf "rewind-%d" attempt)

                                                              match reply with
                                                              | Notification.Problem { text = "Stop the Session before rewinding it." } ->
                                                                  return false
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
                                              | Notification.Task task when task.id = running.id && task.state.settled ->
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
                                                  | Notification.Task task when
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

          testCaseTask "startup notices reach the attached client and closing a Session releases provider state"
          <| fun () ->
              let model = FakeModel()
              model.Reply("done", [])
              let forgotten = TaskCompletionSource<SessionId>()

              Fixtures.withDirectory "agent-backend-startup" (fun directory ->
                  backendWith
                      (fun services ->
                          { services with
                              notices = [ ""; "Optional MCP tool did not start."; "A plugin did not load." ]
                              forgetSession = forgotten.SetResult })
                      directory
                      model
                      (fun client workdir ->
                          task {
                              let notice index =
                                  client.WaitFor(
                                      (function
                                      | Notification.StartupNotice(instance, received, text) when received = index ->
                                          Some(instance, text)
                                      | _ -> None),
                                      "startup notice"
                                  )

                              let! instance, first = notice 1
                              let! other, second = notice 2

                              match client.Received.Head with
                              | Notification.Host host ->
                                  Expect.equal instance host.instance "notices belong to the attached host"
                              | notification -> failtestf "host metadata must arrive first: %A" notification

                              Expect.equal other instance "both notices come from the same host"
                              Expect.equal first "Optional MCP tool did not start." "first notice"
                              Expect.equal second "A plugin did not load." "second notice"

                              let! reply = client.Ask(message "m1" "main" workdir "hello")
                              let session, _, position = acceptedOf reply
                              let! _ = client.Idle(session, position + 1L)
                              let! closed = client.Ask(Request.Control("close", ControlRequest.Close session))
                              acceptedOf closed |> ignore
                              let! released = forgotten.Task.WaitAsync within

                              Expect.equal
                                  released
                                  (SessionId session)
                                  "provider state released for the closed Session"
                          }))

          testCaseTask "fresh and compacted context estimates include Session instructions and offered tools"
          <| fun () ->
              let model = FakeModel()
              model.Reply("hello back", [])
              model.Reply("short summary", [])

              withBackend model (fun client workdir ->
                  task {
                      let! reply = client.Ask(message "m1" "main" workdir "hello")
                      let session, _, position = acceptedOf reply
                      do! waitUntil within (fun () -> Task.FromResult(not model.Requests.IsEmpty)) "the request starts"
                      let request = model.Requests.Head
                      Expect.isNonEmpty request.tools "the Session offers tools"
                      Expect.stringContains request.instructions workdir "Session-specific instructions"

                      let! fresh =
                          client.WaitFor(
                              (function
                              | Notification.Session snapshot when snapshot.session = session -> Some snapshot
                              | _ -> None),
                              "initial snapshot"
                          )

                      Expect.equal fresh.context.estimated_tokens (Some(Context.estimate request)) "fresh estimate"
                      let! _ = client.Idle(session, position + 1L)

                      let! compacted = client.Ask(Request.Control("compact", ControlRequest.Compact session))
                      acceptedOf compacted |> ignore

                      let! summary =
                          client.WaitFor(
                              (function
                              | Notification.Message({ body = MessageContent.Summary _ } as record) -> Some record
                              | _ -> None),
                              "summary"
                          )

                      let! after = client.Idle(session, summary.sequence)

                      let summaryMessage =
                          { request.messages.Head with
                              body = MessageBody.Summary "short summary" }

                      let expected =
                          Context.estimate
                              { request with
                                  messages = [ summaryMessage ] }

                      Expect.equal after.context.estimated_tokens (Some expected) "summary uses the same prefix"
                  })

          testCaseTask "rewinding before an input abandons it and moves the head back"
          <| fun () ->
              let model = FakeModel()
              model.Reply("first answer", [])
              model.Reply("second answer", [])

              withBackend model (fun client workdir ->
                  task {
                      let! first = client.Ask(message "m1" "main" workdir "one")
                      let session, _, sequence = acceptedOf first
                      let! _ = client.Idle(session, sequence + 1L)
                      let! second = client.Ask(toSession "m2" session "two")
                      let _, input, sequence = acceptedOf second
                      let! before = client.Idle(session, sequence + 1L)
                      let! rewound = client.Ask(Request.Control("rw", ControlRequest.Rewind(session, input)))
                      acceptedOf rewound |> ignore

                      let! after =
                          client.WaitFor(
                              (fun _ ->
                                  // The newest snapshot of the Session, which follows the idle one read before.
                                  client.Received
                                  |> List.choose (function
                                      | Notification.Session s when s.session = session -> Some s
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
                  })

          testCaseTask "a second backend on the same data directory cannot drive a root the first owns"
          <| fun () ->
              Fixtures.withDirectory "agent-backend-shared" (fun directory ->
                  task {
                      let model = FakeModel()
                      model.Reply("mine", [])

                      let created =
                          TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let finished =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let first =
                          backend directory model (fun client workdir ->
                              task {
                                  let! response = client.Ask(message "m1" "main" workdir "hello")
                                  let session, _, sequence = acceptedOf response
                                  let! _ = client.Idle(session, sequence + 1L)
                                  created.SetResult session
                                  do! finished.Task.WaitAsync within
                              })

                      let second =
                          backend directory (FakeModel()) (fun client _ ->
                              task {
                                  try
                                      let! session = created.Task.WaitAsync within
                                      let! refused = client.Ask(toSession "m2" session "intrude")

                                      let problem = problemOf refused

                                      Expect.stringContains
                                          problem
                                          "runs this Session"
                                          "ownership refuses the second backend"

                                      Expect.stringContains problem "read-only" "the refusal explains the limit"

                                      let! entries = historyOf client "h1" session
                                      Expect.hasLength entries 2 "the second backend still reads shared storage"
                                  finally
                                      finished.TrySetResult() |> ignore
                              })

                      let! _ = Task.WhenAll [| first; second |]
                      ()
                  }) ]

let private configTests =
    testList
        "agent backend config/unit"
        [ testCaseTask "Always allow leaves configuration unchanged when denial wins the prompt"
          <| fun () ->
              Fixtures.withDirectory "agent-backend-stale-approval" (fun directory ->
                  task {
                      let configPath = Path.Combine(directory, "config.json")
                      let original = """{"model":{"kind":"stub"}}"""
                      File.WriteAllText(configPath, original)
                      let config = Config.parse original |> Result.defaultWith failtest
                      use store = Store.Open(Config.storeDirectory directory)
                      use transport = InProcessTransport.create (fun _ _ _ -> Task.FromResult(Ok()))
                      use resume = new ManualResetEventSlim()

                      let suggesting =
                          TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let run =
                          tool "run" ToolKind.Execute (fun arguments ->
                              suggesting.SetResult()

                              if not (resume.Wait within) then
                                  failtest "approval lookup did not resume"

                              Target.Command arguments)

                      let services: Services =
                          { model = fun _ -> FakeModel().Adapter
                            tools = [ run ]
                            notices = []
                            forgetSession = ignore
                            close = fun () -> Task.CompletedTask }

                      use service =
                          new AgentService(directory, config, store, transport, services, ignore)

                      let current = service.Host.CreateSession settings |> Result.defaultWith failtest
                      let (SessionId id) = current.id

                      let call =
                          { id = "c1"
                            name = "run"
                            arguments = "make" }

                      let issuing = store.Append(current.id, turn "run" [ call ], at).message.id

                      let waiting =
                          store.CreateTask(
                              current.id,
                              call,
                              TaskState.WaitingForPermission current.settings.directory,
                              turn = issuing
                          )

                      let view =
                          BackendProjection.ofLog (store.Session current.id).Value (store.Log current.id) [ waiting ]

                      let question = BackendProjection.questionId view waiting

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
                      """{"model":{"kind":"stub"},"permissions":{"mode":"auto","allow":["shell(npm *)"],"deny":["edit(//etc/**)"]}}"""
              with
              | Error reason -> failtest reason
              | Ok config ->
                  Expect.equal config.permissions.mode PermissionMode.Auto "mode"

                  Expect.equal
                      config.permissions.rules.allow
                      [ { tool = "shell"
                          pattern = Some "npm *" } ]
                      "allow rules"

                  Expect.hasLength config.permissions.rules.deny 1 "deny rules"

          testCase "settings combine saved, effective and project choices with the bundled catalog"
          <| fun () ->
              Fixtures.withDirectorySync "agent-backend-settings" (fun directory ->
                  let config model effort =
                      $$"""{ "model": { "kind":"openai-responses","model":"{{model}}","key_env":"OPENAI_API_KEY","reasoning_effort":"{{effort}}" } }"""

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
                      ClientSettings.get directory effective (Some workdir)
                      |> Result.defaultWith failtest

                  Expect.equal
                      (List.take 3 snapshot.model_choices)
                      [ "saved-model"; "effective-model"; "project-model" ]
                      "configured choices"

                  Expect.contains snapshot.model_choices "gpt-6-astra" "bundled catalog"
                  Expect.equal snapshot.model_choices (List.distinct snapshot.model_choices) "unique models"

                  Expect.equal
                      snapshot.reasoning_choices
                      [ "low"; "medium"; "high"; "custom" ]
                      "standard and configured effort choices")

          testCase "attachment plans validate, bound and normalize images"
          <| fun () ->
              let image bytes =
                  { name = "preview.gif"
                    media = "image/gif"
                    bytes = bytes }

              let gif =
                  Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7")

              match BackendContent.plan [ image gif ] with
              | Ok [ AttachmentPlan.Image prepared ] ->
                  Expect.equal prepared.media "image/png" "GIF is prepared as a PNG"
                  Expect.notEqual prepared.bytes gif "the prepared bytes are saved"
              | other -> failtestf "expected a prepared image, got %A" other

              Expect.isError (BackendContent.plan [ image gif[0..5] ]) "truncated image refused"

              let oversized = Array.zeroCreate (BackendContent.maximumImageBytes + 1)
              let result = BackendContent.plan [ image oversized ]

              Expect.equal
                  result
                  (Error "Attachment preview.gif exceeds the 20971520-byte image limit.")
                  "size checked before decoding"

          testCase "permissions default to the default mode without rules"
          <| fun () ->
              match Config.parse """{"model":{"kind":"stub"}}""" with
              | Error reason -> failtest reason
              | Ok config -> Expect.equal config.permissions PermissionPolicy.defaults "defaults"

          testCase "an unknown mode or malformed rule is refused"
          <| fun () ->
              Expect.isError (Config.parse """{"model":{"kind":"stub"},"permissions":{"mode":"yolo"}}""") "unknown mode"

              Expect.isError
                  (Config.parse """{"model":{"kind":"stub"},"permissions":{"ask":["shell(npm"]}}""")
                  "malformed rule" ]

let tests = testList "agent backend" [ projectionTests; configTests; e2eTests ]
