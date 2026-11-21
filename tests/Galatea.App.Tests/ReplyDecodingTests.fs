module Galatea.App.ReplyDecodingTests

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Galatea.Protocol

let private hex (text: string) =
    SHA256.HashData(Encoding.UTF8.GetBytes text) |> Convert.ToHexStringLower

let private call target state sequence : CallSnapshot =
    { session = "s"
      call = "c-" + string sequence
      target = target
      state = state
      sequence = sequence
      arguments = Some "{}"
      result = None
      problem = Some "failed"
      summary =
        Some
            { action = "Run"
              subject = Some "ls"
              outcome = Some "exit 1"
              detail = Some "Reviewed command" }
      approval =
        Some
            { reviewer = "user"
              status = "awaiting_user"
              rationale = "needs review" } }

let private snapshot: SessionSnapshot =
    { QueryResponseFixtures.snapshot "s" with
        title = Some "Title"
        parent = Some "parent"
        question =
            Some
                { id = "q1"
                  text = "Which?"
                  options = [ "a"; "b" ] }
        budget_limit = Some 100L
        balance = Some 40L
        history_position = 9L
        path_position = 8L
        active_calls =
            [ call CallTargetView.Model CallRunState.Running 3L
              call (CallTargetView.Tool "shell") CallRunState.Blocked 4L
              call (CallTargetView.Tool "legacy") CallRunState.Admitted 5L ]
        blocked_calls = [ "c-4" ]
        running_calls = 1
        owner_host = None
        context =
            { estimated_tokens = Some 12L
              window_tokens = 1000L } }

let private textPart: HistoryPart =
    { kind = ContentPartKind.Text
      text = Some "hello"
      digest = None
      media_type = None
      byte_length = None
      preview = None }

let private referencePart: HistoryPart =
    { kind = ContentPartKind.Reference
      text = None
      digest = Some "digest"
      media_type = Some "text/plain"
      byte_length = Some 9L
      preview = Some "preview" }

let private message: MessageSnapshot =
    { HistoryResponseFixtures.assistant
          "s"
          "m1"
          (Some "m0")
          7L
          ""
          [ { HistoryResponseFixtures.call "c1" "shell" "{}" with
                subject = Some "ls" } ] with
        at_ms = 1000L
        parts = [ textPart; referencePart ]
        part_count = 2
        reasoning = Some "thinking" }

let private task: TaskSnapshot =
    { HistoryResponseFixtures.task
          "s"
          "t1"
          "c1"
          "shell"
          TaskRunState.Done
          (Some(HistoryResponseFixtures.outcome OutcomeKind.Failed "exit 1")) with
        finished_at_ms = Some 5L
        summary =
            { action = "Run"
              subject = Some "ls"
              outcome = Some "exit 1"
              detail = Some "Reviewed command" } }

let private capabilities: CapabilityPage =
    { session_id = "s"
      version = "v"
      binding =
        { model = "m"
          reasoning_effort = Some "high"
          workdir = "/work"
          tools = [ "shell" ]
          permission_mode = SessionPermissionMode.Default }
      entries =
        [ { id = "tool:shell"
            kind = CapabilityKind.Tool
            name = "shell"
            description = "Runs commands"
            source = Some "builtin"
            contract_key = Some "key"
            selected = Some true
            available = Some false
            activation = Some ActivationState.Notice
            reason = Some "why"
            shortened = true }
          { id = "skill:x"
            kind = CapabilityKind.Skill
            name = "x"
            description = ""
            source = None
            contract_key = None
            selected = None
            available = None
            activation = None
            reason = None
            shortened = false } ]
      cursor = Some "next" }

let private settings: SettingsSnapshot =
    { SettingsFixtures.defaults with
        project =
            Some
                { workdir = "/work"
                  model = "m"
                  reasoning_effort = Some "low" }
        model_choices = [ "a"; "b" ]
        local =
            { saved_root = Some "/saved"
              effective_root = Some "/effective" } }

let private sessions: SessionPage =
    { entries =
        [ { snapshot =
              { snapshot with
                  session = "p"
                  parent = None
                  active_calls = []
                  blocked_calls = [] }
            activity = "Idle"
            priority = 1L
            last_activity = 5L }
          { snapshot =
              { snapshot with
                  session = "child"
                  parent = Some "p"
                  active_calls = [] }
            activity = "Working"
            priority = 2L
            last_activity = 6L } ]
      cursor = Some "more" }

let private values: (string * Notification) list =
    [ "quitting", Notification.Quitting "q"
      "host shared",
      Notification.Host
          { instance = "i"
            mode = HostMode.Shared }
      "host standalone",
      Notification.Host
          { instance = "i"
            mode = HostMode.Standalone }
      "accepted", Notification.Accepted("a", "s", "input", 3L)
      "session", Notification.Session snapshot
      "session minimal", Notification.Session(QueryResponseFixtures.snapshot "s")
      "message assistant", Notification.Message message
      "message input", Notification.Message(HistoryResponseFixtures.user "s" "m0" None 1L "hello")
      "message queued input",
      Notification.Message
          { HistoryResponseFixtures.user "s" "m9" None 9L "" with
              queued = true }
      "message finished result",
      Notification.Message(
          HistoryResponseFixtures.finished
              "s"
              "m2"
              (Some "m1")
              8L
              "c1"
              (HistoryResponseFixtures.outcome OutcomeKind.Returned "ok")
      )
      "message started result", Notification.Message(HistoryResponseFixtures.started "s" "m3" (Some "m2") 9L "c2" "t2")
      "message notice", Notification.Message(HistoryResponseFixtures.notice "s" "m4" (Some "m3") 10L "Stopped.")
      "task done", Notification.Task task
      "task running", Notification.Task(HistoryResponseFixtures.task "s" "t2" "c2" "shell" TaskRunState.Running None)
      "delta text", Notification.Delta("s", Some "turn", false, "chunk")
      "delta first step", Notification.Delta("s", None, false, "chunk")
      "delta reasoning", Notification.Delta("s", Some "turn", true, "chunk")
      "problem full",
      Notification.Problem
          { id = Some "r"
            session = Some "s"
            code = ProblemCode.InvalidRequest
            text = "bad" }
      "problem bare",
      Notification.Problem
          { id = None
            session = None
            code = ProblemCode.InvalidRequest
            text = "bad" }
      "history draft", Notification.History("h", HistoryReply.InputDraft { input = "input-1"; text = "draft" })
      "history conversation",
      Notification.History(
          "h",
          HistoryReply.Conversation
              { snapshot = Some 9L
                messages = [ HistoryResponseFixtures.user "s" "m0" None 6L "hello"; message ]
                tasks = [ task ]
                cursor = Some "older" }
      )
      "history conversation bare",
      Notification.History(
          "h",
          HistoryReply.Conversation
              { snapshot = None
                messages = []
                tasks = []
                cursor = None }
      )
      "history record text",
      Notification.History(
          "h",
          HistoryReply.RecordText
              { entry = "e"
                field = RecordField.Part 2
                range_start = 0L
                range_end = 3L
                total_bytes = 3L
                complete = true
                text = "abc" }
      )
      "history content bytes",
      Notification.History(
          "h",
          HistoryReply.ContentBytes
              { digest = "d"
                media_type = "text/plain"
                range_start = 0L
                range_end = 3L
                byte_length = 3L
                complete = true
                text = Some "abc"
                base64 = Convert.ToBase64String "abc"B }
      )
      "history content bytes binary",
      Notification.History(
          "h",
          HistoryReply.ContentBytes
              { digest = "d"
                media_type = "application/octet-stream"
                range_start = 0L
                range_end = 3L
                byte_length = 3L
                complete = true
                text = None
                base64 = Convert.ToBase64String [| 0uy; 255uy; 1uy |] }
      )
      "settings", Notification.Settings("s", settings)
      "settings defaults", Notification.Settings("s", SettingsFixtures.defaults)
      "capabilities", Notification.Capabilities("c", capabilities)
      "sessions", Notification.Sessions("l", sessions)
      "sessions empty", Notification.Sessions("l", { entries = []; cursor = None })
      "renamed", Notification.Renamed("n", "session") ]

let private decode (raw: string) = ClientProtocol.decode 1_000_000 raw

let private child (node: JsonObject) (name: string) = (node[name] |> nonNull).AsObject()

let private mutate (notification: Notification) (change: JsonObject -> unit) =
    let node = (JsonNode.Parse(Protocol.encode notification) |> nonNull).AsObject()
    change node
    node.ToJsonString()

let private problemOf id text =
    Ok(
        Notification.Problem
            { id = Some id
              session = None
              code = ProblemCode.InvalidRequest
              text = text }
    )

let tests =
    testList
        "reply decoding/unit"
        [ testCase "every notification case round-trips through the host encoder"
          <| fun () ->
              for name, value in values do
                  Expect.equal (decode (Protocol.encode value)) (Ok value) name

          testCase "message records reject unknown members and members outside their kind"
          <| fun () ->
              let page =
                  Notification.History(
                      "h",
                      HistoryReply.Conversation
                          { snapshot = None
                            messages = [ message ]
                            tasks = []
                            cursor = None }
                  )

              let unknownField =
                  mutate page (fun root ->
                      let messages = ((child root "items")["messages"] |> nonNull).AsArray()
                      (messages[0] |> nonNull).AsObject()["future"] <- JsonValue.Create 42)

              Expect.equal
                  (decode unknownField)
                  (problemOf "h" "$.items.messages[0].future is not a known field")
                  "unknown message member is rejected"

              let sourceless =
                  mutate (Notification.Message(HistoryResponseFixtures.user "s" "m0" None 1L "x")) (fun root ->
                      (child root "message").Remove "source" |> ignore)

              Expect.equal
                  (decode sourceless)
                  (Error "$.message.source is required for this message kind.")
                  "input names its producer"

              let both =
                  mutate (Notification.Message(HistoryResponseFixtures.started "s" "m3" None 1L "c" "t")) (fun root ->
                      (child root "message")["outcome"] <-
                          JsonNode.Parse """{"kind":"returned","text":"","parts":[]}""")

              Expect.isError (decode both) "a result is finished or started, not both"

              let notDone =
                  mutate (Notification.Task task) (fun root ->
                      (child root "task")["state"] <- JsonValue.Create "running")

              Expect.isError (decode notDone) "only a done task carries an outcome"

          testCase "an absent optional member is None, null is rejected, and a required member must be present"
          <| fun () ->
              let absentKey =
                  mutate (Notification.Settings("s", settings)) (fun root ->
                      (child (child root "items") "saved").Remove("key_env") |> ignore)

              match decode absentKey with
              | Ok(Notification.Settings(_, value)) -> Expect.isNone value.saved.key_env "absent is None"
              | other -> failtestf "%A" other

              let nullValue =
                  mutate (Notification.Settings("s", settings)) (fun root ->
                      (child (child root "items") "saved")["key_env"] <- null)

              Expect.equal (decode nullValue) (problemOf "s" "$.items.saved.key_env cannot be null") "null"

              let modelAbsent =
                  mutate (Notification.Settings("s", settings)) (fun root ->
                      (child (child root "items") "saved").Remove("model") |> ignore)

              Expect.equal (decode modelAbsent) (problemOf "s" "$.items.saved.model is required") "required"

              let cursorAbsent =
                  mutate (Notification.Sessions("l", sessions)) (fun root ->
                      (child root "items").Remove("cursor") |> ignore)

              match decode cursorAbsent with
              | Ok(Notification.Sessions(_, page)) -> Expect.isNone page.cursor "page cursor"
              | other -> failtestf "%A" other

              let cursorNull =
                  mutate (Notification.Sessions("l", sessions)) (fun root -> (child root "items")["cursor"] <- null)

              Expect.equal (decode cursorNull) (problemOf "l" "$.items.cursor cannot be null") "page cursor null"

          testCase "an omitted optional member rejects an explicit null"
          <| fun () ->
              let raw =
                  mutate (Notification.Delta("s", Some "m0", false, "text")) (fun root -> root["after"] <- null)

              Expect.equal (decode raw) (Error "$.after cannot be null") "after"

              let problem =
                  mutate
                      (Notification.Problem
                          { id = None
                            session = None
                            code = ProblemCode.InvalidRequest
                            text = "x" })
                      (fun root -> root["id"] <- null)

              Expect.equal (decode problem) (Error "$.id cannot be null") "problem id"

          testCase "a task decodes absent optional members, rejects null, and requires the others"
          <| fun () ->
              let running =
                  { HistoryResponseFixtures.task "s" "t2" "c2" "shell" TaskRunState.Running None with
                      started_at_ms = Some 1L
                      finished_at_ms = Some 2L }

              let original = Notification.Task running
              let optional = [ "started_at_ms"; "finished_at_ms" ]

              let bare =
                  { running with
                      started_at_ms = None
                      finished_at_ms = None }

              Expect.equal
                  (decode (
                      mutate original (fun root ->
                          for name in optional do
                              (child root "task").Remove name |> ignore)
                  ))
                  (Ok(Notification.Task bare))
                  "absent members are None"

              for name in optional @ [ "outcome" ] do
                  Expect.equal
                      (decode (mutate original (fun root -> (child root "task")[name] <- null)))
                      (Error("$.task." + name + " cannot be null"))
                      (name + " null")

              for name in
                  [ "session"
                    "id"
                    "call_id"
                    "name"
                    "arguments"
                    "state"
                    "output"
                    "summary" ] do
                  Expect.equal
                      (decode (mutate original (fun root -> (child root "task").Remove name |> ignore)))
                      (Error("$.task." + name + " is required"))
                      (name + " required")

          testCase "a Session snapshot's active Calls reject null and accept absent optional members"
          <| fun () ->
              let optional = [ "arguments"; "result"; "problem"; "summary"; "approval" ]

              Expect.equal
                  (decode (
                      mutate (Notification.Session snapshot) (fun root ->
                          (((root["active_calls"] |> nonNull).AsArray()[0]) |> nonNull)["arguments"] <- null)
                  ))
                  (Error "$.active_calls[0].arguments cannot be null")
                  "nested Call null"

              let nestedAbsent =
                  mutate (Notification.Session snapshot) (fun root ->
                      for entry in (root["active_calls"] |> nonNull).AsArray() do
                          for name in optional do
                              (entry |> nonNull).AsObject().Remove name |> ignore

                      root.Remove "question" |> ignore)

              match decode nestedAbsent with
              | Ok(Notification.Session value) ->
                  Expect.isNone value.question "absent question"
                  Expect.all value.active_calls (fun call -> call.approval.IsNone) "calls without optional members"
              | other -> failtestf "%A" other

          testCase "a tool summary decodes absent members and rejects null, unknown, and missing members"
          <| fun () ->
              let original = Notification.Task task

              let summary (root: JsonObject) = child (child root "task") "summary"

              let minimal =
                  mutate original (fun root ->
                      for name in [ "subject"; "outcome"; "detail" ] do
                          (summary root).Remove name |> ignore)

              match decode minimal with
              | Ok(Notification.Task value) ->
                  Expect.equal
                      value.summary
                      { action = "Run"
                        subject = None
                        outcome = None
                        detail = None }
                      "only the action is required"
              | other -> failtestf "%A" other

              for name in [ "subject"; "outcome"; "detail" ] do
                  Expect.equal
                      (decode (mutate original (fun root -> (summary root)[name] <- null)))
                      (Error("$.task.summary." + name + " cannot be null"))
                      (name + " null")

              Expect.equal
                  (decode (mutate original (fun root -> (summary root).Remove "action" |> ignore)))
                  (Error "$.task.summary.action is required")
                  "action required"

              Expect.isError
                  (decode (mutate original (fun root -> (summary root)["future"] <- JsonValue.Create 1)))
                  "unknown summary members are rejected"

          testCase "a message record decodes absent optional members, rejects null, and requires the others"
          <| fun () ->
              let page =
                  Notification.History(
                      "h",
                      HistoryReply.Conversation
                          { snapshot = Some 1L
                            messages = [ message ]
                            tasks = []
                            cursor = None }
                  )

              let entry (root: JsonObject) =
                  let first = ((child root "items")["messages"] |> nonNull).AsArray()[0]
                  (first |> nonNull).AsObject()

              let optional = [ "parent"; "reasoning" ]

              let bare =
                  { message with
                      parent = None
                      reasoning = None }

              match
                  decode (
                      mutate page (fun root ->
                          for name in optional do
                              (entry root).Remove name |> ignore)
                  )
              with
              | Ok(Notification.History(_, HistoryReply.Conversation value)) ->
                  Expect.equal value.messages.Head bare "absent members are None"
              | other -> failtestf "%A" other

              for name in optional @ [ "text"; "source"; "call_id"; "outcome"; "task" ] do
                  Expect.equal
                      (decode (mutate page (fun root -> (entry root)[name] <- null)))
                      (problemOf "h" ("$.items.messages[0]." + name + " cannot be null"))
                      (name + " null")

              for name in
                  [ "session"
                    "id"
                    "sequence"
                    "at_ms"
                    "queued"
                    "kind"
                    "parts"
                    "part_count"
                    "tool_calls"
                    "complete" ] do
                  Expect.equal
                      (decode (mutate page (fun root -> (entry root).Remove name |> ignore)))
                      (problemOf "h" ("$.items.messages[0]." + name + " is required"))
                      (name + " required")

              let part (root: JsonObject) =
                  (((entry root)["parts"] |> nonNull).AsArray()[0] |> nonNull).AsObject()

              for name in [ "text"; "digest"; "media_type"; "byte_length"; "preview" ] do
                  Expect.equal
                      (decode (mutate page (fun root -> (part root)[name] <- null)))
                      (problemOf "h" ("$.items.messages[0].parts[0]." + name + " cannot be null"))
                      ("part " + name + " null")

              Expect.equal
                  (decode (mutate page (fun root -> (part root).Remove "kind" |> ignore)))
                  (problemOf "h" "$.items.messages[0].parts[0].kind is required")
                  "part kind required"

          testCase "host-encoded records with absent values contain no null and decode to equal values"
          <| fun () ->
              for notification in
                  [ Notification.Task(HistoryResponseFixtures.task "s" "t" "c" "shell" TaskRunState.Pending None)
                    Notification.Message(HistoryResponseFixtures.user "s" "m" None 1L "") ] do
                  let encoded = Protocol.encode notification
                  Expect.isFalse (encoded.Contains "null") "the host omits absent members"
                  Expect.equal (decode encoded) (Ok notification) "the value survives"

          testCase "an unknown member names its path"
          <| fun () ->
              let extra =
                  mutate (Notification.Quitting "q") (fun root -> root["extra"] <- JsonValue.Create 1)

              Expect.equal (decode extra) (Error "$.extra is not a known field") "root member"

              let nested =
                  mutate (Notification.Renamed("n", "s")) (fun root ->
                      (child root "items")["extra"] <- JsonValue.Create 1)

              Expect.equal (decode nested) (problemOf "n" "$.items.extra is not a known field") "reply member"

          testCase "a malformed reply body becomes a problem for its request"
          <| fun () ->
              Expect.equal
                  (decode
                      """{"kind":"history","id":"h","view":"conversation","items":{"messages":[{"id":3}],"tasks":[]}}""")
                  (problemOf "h" "$.items.messages[0].id has the wrong value type")
                  "history"

              Expect.equal
                  (decode """{"kind":"renamed","id":"n","items":{"session":" "}}""")
                  (problemOf "n" "$.items.session must not be empty.")
                  "rename"

              Expect.equal
                  (decode """{"kind":"sessions","id":"l"}""")
                  (problemOf "l" "$.items is required")
                  "missing items"

              Expect.equal
                  (decode """{"kind":"history","id":"h","view":"other","items":{}}""")
                  (problemOf "h" "$.view must be one of: input_draft, conversation, record_text, content_bytes")
                  "view"

          testCase "a reply without an id is an error"
          <| fun () ->
              Expect.equal (decode """{"kind":"renamed","items":{"session":"s"}}""") (Error "$.id is required") "id"

          testCase "the host handshake checks its protocol version and mode"
          <| fun () ->
              let version =
                  mutate
                      (Notification.Host
                          { instance = "i"
                            mode = HostMode.Shared })
                      (fun root -> root["protocol_version"] <- JsonValue.Create 1)

              Expect.equal
                  (decode version)
                  (Error "$.protocol_version is not supported. Run matching host and client versions.")
                  "version"

              let mode =
                  mutate
                      (Notification.Host
                          { instance = "i"
                            mode = HostMode.Shared })
                      (fun root -> root["mode"] <- JsonValue.Create "other")

              Expect.equal (decode mode) (Error "$.mode must be one of: standalone, shared.") "mode"

          testCase "notifications beyond the byte limit or without a known kind are refused"
          <| fun () ->
              Expect.isError (ClientProtocol.decode 10 (Protocol.encode (Notification.Quitting "q"))) "limit"

              Expect.equal
                  (decode """{"kind":"unknown"}""")
                  (Error
                      "$.kind must be one of: quitting, host, accepted, session, message, task, delta, problem, history, sessions, settings, renamed")
                  "kind"

          testCase "Session snapshot rules name their path"
          <| fun () ->
              let check (change: JsonObject -> unit) expected =
                  Expect.equal (decode (mutate (Notification.Session snapshot) change)) (Error expected) expected

              check
                  (fun root -> root["path_position"] <- JsonValue.Create 10)
                  "$.path_position cannot exceed $.history_position."

              check
                  (fun root -> root["history_position"] <- JsonValue.Create -1)
                  "$.history_position must be a nonnegative integer."

              check (fun root -> root["instance"] <- JsonValue.Create " ") "$.instance must not be empty."

              check
                  (fun root ->
                      ((root["active_calls"] |> nonNull).AsArray()[0] |> nonNull)["session"] <-
                          JsonValue.Create "other")
                  "$.active_calls[0].session must match the Session."

              check
                  (fun root -> (child root "question")["options"] <- JsonSerializer.SerializeToNode [ "x"; "x" ])
                  "$.question is invalid."

          testCase "a mistyped value or an old protocol shape is refused with its path"
          <| fun () ->
              Expect.equal
                  (decode """{"kind":"accepted","id":"a","session":"s","input":"i","sequence":"3"}""")
                  (Error "$.sequence has the wrong value type")
                  "wrong type" ]
