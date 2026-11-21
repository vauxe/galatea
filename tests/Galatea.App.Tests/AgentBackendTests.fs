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
    BackendProjection.ofLog { session with head = head } log [] Map.empty

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private conversation pageSize =
    { ConversationQuery.empty with
        pageSize = pageSize }

/// Every page from the newest backwards, following cursors.
let private allPages (view: SessionView) (query: ConversationQuery) =
    let rec go cursor acc guard =
        match BackendProjection.page context view { query with cursor = cursor } with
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
    view.chain |> List.map (BackendProjection.messageRecord context view.files),
    view.tasks |> List.map (BackendProjection.taskRecord context view.files)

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

              Expect.equal (state "call:m3/c1") (Some ItemState.Returned) "a finished result"
              Expect.equal (state "call:m3/c2") (Some ItemState.Failed) "a started task's outcome"
              Expect.equal (state "call:m3/c3") (Some ItemState.Refused) "a denied call"

              let call =
                  Galatea.Tui.RecordProjection.call
                      messages
                      (BackendProjection.taskRecord context view.files view.tasks.Head)

              Expect.equal call.call "m3/c2" "a task's Call is keyed by the turn that issued it"
              Expect.equal call.state CallRunState.Settled "a done task settles its Call"

              Expect.equal
                  (BackendProjection.questionId view view.tasks.Head)
                  call.call
                  "permission prompts name the same key"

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
                              through = Some view.historyPosition }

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
                          match BackendProjection.slice "e" RecordField.Text text offset window with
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
              Expect.equal tool.state (Some ItemState.Returned) "the call shows its outcome"
              Expect.equal tool.text (Some "found") "the result text"
              Expect.equal tool.sequence 3L "a settled call takes its result's sequence"

              Expect.stringStarts
                  (items[3].text |> Option.defaultValue "")
                  Galatea.Tui.RecordProjection.compactionPrefix
                  "summaries carry the compaction prefix"

          testCase "a bind changes the permission mode and the snapshot reports it"
          <| fun () ->
              let changed =
                  Controls.bind
                      settings.tools
                      settings
                      { BindingRequest.empty with
                          permission_mode = Some SessionPermissionMode.Plan }
                      None
                  |> Result.defaultWith failtest

              Expect.equal changed.mode PermissionMode.Plan "the mode changes"
              Expect.equal changed.model settings.model "other settings stay"

              let view = linear [ user "hi" ]

              let snapshot =
                  BackendProjection.snapshot
                      context
                      None
                      SessionState.Idle
                      None
                      { view with
                          session = { view.session with settings = changed } }

              Expect.equal snapshot.binding.permission_mode SessionPermissionMode.Plan "snapshot mode"

          testCase "a rewind moves the path position past abandoned messages"
          <| fun () ->
              let view = linear [ user "one"; turn "a" []; user "two"; turn "b" [] ]
              Expect.equal view.pathPosition 0L "no rewind yet"

              let rewound =
                  BackendProjection.ofLog
                      { view.session with
                          head = Some(MessageId "m1") }
                      (view.chain)
                      []
                      Map.empty

              Expect.equal rewound.pathPosition 4L "abandoned messages move the path position"
              Expect.equal rewound.historyPosition 4L "history keeps every sequence"

              Expect.isError
                  (BackendProjection.page
                      context
                      rewound
                      { conversation 8 with
                          through = Some 3L })
                  "stale"

          testCase "a streaming step names the message it follows until its turn is stored"
          <| fun () ->
              let view = linear [ user "hi" ]

              let observed =
                  Some
                      { view = view
                        state = SessionState.Running
                        owner = None }

              let first, state =
                  Presentation.event context (Event.Delta(session.id, false, "he")) observed Presentation.empty

              Expect.isFalse (Presentation.observes (Event.Delta(session.id, false, "x")) state) "the step is open"

              let second, state =
                  Presentation.event context (Event.Delta(session.id, false, "llo")) None state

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

              let stored, state =
                  Presentation.event context (Event.MessageAppended message) observed state

              Expect.isTrue
                  (stored
                   |> List.exists (function
                       | Notification.Message record -> record.id = "m1" && record.kind = MessageKind.Assistant
                       | _ -> false))
                  "the stored turn is sent as a record"

              Expect.isTrue state.steps.IsEmpty "no step stays open"

          testCase "unchanged snapshots are not published twice"
          <| fun () ->
              let observed =
                  { view = linear [ user "hi" ]
                    state = SessionState.Idle
                    owner = None }

              let first, state = Presentation.session context observed Presentation.empty
              let second, _ = Presentation.session context observed state
              Expect.hasLength first 1 "first snapshot"
              Expect.isEmpty second "unchanged" ]

// End-to-end fixtures: the backend behind the in-process transport.

type private FakeModel() =
    let responders =
        ConcurrentQueue<ModelRequest -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>>>()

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

    member this.WaitFor(pick: Notification -> 'T option, message: string) =
        task {
            let mutable found = None

            do!
                waitUntil
                    within
                    (fun () ->
                        found <- this.Received |> List.tryPick pick
                        Task.FromResult found.IsSome)
                    message

            return found.Value
        }

    /// Sends a request and returns its response.
    member this.Ask(request: Request) =
        task {
            let! sent = connection.Send(request, CancellationToken.None)
            Expect.isOk sent "request sent"
            return! this.WaitFor((fun n -> if Response.matches request n then Some n else None), "response")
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
          context_only = false
          capture = None }

let private toSession id session text =
    Request.Message
        { id = id
          target = MessageTarget.Session session
          text = text
          attachments = []
          context_only = false
          capture = None }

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
let private backend directory (model: FakeModel) (body: Client -> string -> Task<unit>) =
    task {
        let workdir = Path.Combine(directory, "work")
        Directory.CreateDirectory workdir |> ignore

        let tools =
            [ tool "probe" ToolKind.Read (fun arguments -> Target.Path(Path.Combine(workdir, arguments)))
              tool "run" ToolKind.Execute Target.Command ]

        let! outcome =
            AgentBackend.standalone
                (Composition.fixedServices (fun _ -> model.Adapter) tools)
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
                                  record.session = session && record.kind = MessageKind.Assistant
                                  ->
                                  Some()
                              | _ -> None),
                              "the model turn is stored"
                          )

                      let! entries = historyOf client "h1" session

                      Expect.equal
                          (entries |> List.map (fun item -> item.kind, item.text))
                          [ ItemKind.User, Some "hello"; ItemKind.Assistant, Some "hello back" ]
                          "history"

                      Expect.equal entries[0].id ("input:" + input) "the accepted input and its record share an item"
                  })

          testCaseTask "redelivering a message with the same request ID stores it once"
          <| fun () ->
              let model = FakeModel()
              model.Reply("once", [])

              withBackend model (fun client workdir ->
                  task {
                      let! first = client.Ask(message "same" "main" workdir "hello")
                      let session, input, sequence = acceptedOf first
                      let! _ = client.Idle(session, sequence + 1L)
                      let! second = client.Ask(toSession "same" session "hello")
                      let _, again, _ = acceptedOf second
                      Expect.equal again input "the same input"
                      let! entries = historyOf client "h1" session

                      Expect.equal
                          (entries |> List.filter (fun item -> item.kind = ItemKind.User) |> List.length)
                          1
                          "stored once"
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
                                              item.kind = ItemKind.Tool && item.state = Some ItemState.Returned)
                                  })
                              "the approved command returns"

                      let! entries = historyOf client "h-final" session
                      let tool = entries |> List.find (fun item -> item.kind = ItemKind.Tool)
                      Expect.equal tool.text (Some "run make") "the tool result"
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

                                      return entries |> List.exists (fun item -> item.text = Some "building release")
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
                                                   item.kind = ItemKind.Tool && item.state = Some ItemState.Returned)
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
                              | Notification.Session s when s.session = session && s.state = SessionRunState.Running ->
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
                                                       kind = MessageKind.Notice
                                                       text = Some "Interrupted." } when s = session -> Some()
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
                          (entries |> List.choose _.text)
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
        [ testCase "the permissions section selects a mode and parses rules"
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
