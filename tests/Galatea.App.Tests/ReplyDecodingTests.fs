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
        goal =
            Some
                { revision = 2L
                  state = GoalRunState.Active
                  objective = "ship"
                  reason = "because"
                  evidence = [ RecordId.create "record-1" ] }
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
              call (CallTargetView.Unclassified "legacy") CallRunState.Admitted 5L ]
        blocked_calls = [ "c-4" ]
        running_calls = 1
        context =
            { estimated_tokens = Some 12L
              window_tokens = 1000L } }

let private item: HistoryItem =
    { id = "stream:turn"
      record = Some(RecordId.create "record-1")
      session = "s"
      sequence = 7L
      recorded_at_ms = 1000L
      kind = ItemKind.Assistant
      label = "Assistant"
      tool = Some "shell"
      text = Some "hello"
      state = Some ItemState.Complete
      call = Some "c-1"
      turn = Some "turn"
      source = Some "model"
      parts =
        [ { kind = ContentPartKind.Text
            text = Some "hello"
            digest = None
            media_type = None
            byte_length = None
            preview = None }
          { kind = ContentPartKind.Reference
            text = None
            digest = Some "digest"
            media_type = Some "text/plain"
            byte_length = Some 9L
            preview = Some "preview" } ]
      part_count = 2
      arguments = Some "{}"
      summary =
        Some
            { action = "Run"
              subject = Some "ls"
              outcome = Some "exit 1"
              detail = Some "Reviewed command" }
      metadata = None
      availability = ContentAvailability.Exact }

let private textSource: CaptureSource =
    { kind = CaptureKind.Diff
      id = "diff-1"
      version = Some "v1"
      path = Some "a.fs"
      baseVersion = Some "base"
      target = Some "target"
      rangeStart = Some 1L
      rangeEnd = Some 4L }

let private fileCapture: CapturedContent =
    { token = "token-file"
      digest = hex "body"
      media_type = "text/plain"
      byte_length = 4L
      preview = Some "body"
      preview_truncated = false
      origin = CaptureOrigin.File("a.txt", 0L, 4L) }

let private textCapture: CapturedContent =
    { token = "token-text"
      digest = hex "pasted"
      media_type = "text/plain"
      byte_length = 6L
      preview = None
      preview_truncated = false
      origin = CaptureOrigin.Text textSource }

let private preview: WorkspaceText =
    { path = "a.fs"
      version = "v1"
      text = Some "héllo"
      rangeStart = 0L
      rangeEnd = 6L
      totalBytes = 6L
      comparison = None
      mediaType = Some "text/plain"
      lineStart = Some 1L }

let private diff: WorkspaceText =
    { preview with
        comparison = Some DiffComparison.IndexToWorkingTree
        mediaType = None
        lineStart = None }

let private capabilities: CapabilityPage =
    { session_id = "s"
      version = "v"
      binding =
        { model = "m"
          reasoning_effort = Some "high"
          workdir = "/work"
          tools = [ "shell" ] }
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
            kind = CapabilityKind.Other "future"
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
            { saved_enabled = true
              saved_root = Some "/saved"
              effective_enabled = false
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

let private diagnostics =
    use document = JsonDocument.Parse """{"usage":{"input":1},"controls":null}"""
    document.RootElement.Clone()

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
      "call tool", Notification.Call(call (CallTargetView.Tool "shell") CallRunState.Running 1L)
      "call model", Notification.Call(call CallTargetView.Model CallRunState.Settled 2L)
      "call compaction", Notification.Call(call CallTargetView.Compaction CallRunState.Running 3L)
      "call legacy", Notification.Call(call (CallTargetView.Unclassified "x") CallRunState.Settled 4L)
      "control", Notification.Control("s", "input", 4L, "pause")
      "reply with turn", Notification.Reply("s", "c", 5L, "text", Some "turn")
      "reply without turn", Notification.Reply("s", "c", 5L, "text", None)
      "delta text", Notification.Delta("s", "turn", false, "chunk")
      "delta reasoning", Notification.Delta("s", "turn", true, "chunk")
      "problem full",
      Notification.Problem
          { id = Some "r"
            session = Some "s"
            text = "bad" }
      "problem bare",
      Notification.Problem
          { id = None
            session = None
            text = "bad" }
      "history limit", Notification.HistoryLimit(Some 10L)
      "history limit unbounded", Notification.HistoryLimit None
      "history draft",
      Notification.History(
          "h",
          HistoryReply.InputDraft
              { input = "input-1"
                text = "draft"
                references = [ fileCapture; textCapture ] }
      )
      "history conversation",
      Notification.History(
          "h",
          HistoryReply.Conversation
              { snapshot = Some 9L
                entries =
                  [ item
                    { item with
                        record = None
                        parts = []
                        part_count = 0
                        text = None } ]
                cursor = Some "older" }
      )
      "history conversation bare",
      Notification.History(
          "h",
          HistoryReply.Conversation
              { snapshot = None
                entries = []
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
      "workspace list",
      Notification.Workspace(
          "w",
          WorkspaceReply.List
              { path = "/work"
                items =
                  [ { name = "a"
                      path = "/work/a"
                      directory = true
                      link = false
                      git =
                        Some
                            { staged = true
                              unstaged = false
                              untracked = false
                              conflicted = true } }
                    { name = "b"
                      path = "/work/b"
                      directory = false
                      link = true
                      git = None } ]
                cursor = Some "next"
                repository = Some "/work" }
      )
      "workspace list complete",
      Notification.Workspace(
          "w",
          WorkspaceReply.List
              { path = "/work"
                items = []
                cursor = None
                repository = None }
      )
      "workspace search",
      Notification.Workspace(
          "w",
          WorkspaceReply.Search
              { hits =
                  [ { path = "a.fs"
                      kind = SearchHitKind.Text
                      line = Some 3L
                      column = Some 5L
                      preview = Some "let x"
                      preview_truncated = true }
                    { path = "b"
                      kind = SearchHitKind.Directory
                      line = None
                      column = None
                      preview = None
                      preview_truncated = false } ]
                continuation = Some "k"
                skipped_excluded = 1L
                skipped_links = 0L
                skipped_binary = 2L
                skipped_oversized = 0L }
      )
      "workspace preview", Notification.Workspace("w", WorkspaceReply.Preview preview)
      "workspace preview binary",
      Notification.Workspace(
          "w",
          WorkspaceReply.Preview
              { preview with
                  text = None
                  lineStart = None }
      )
      "workspace status",
      Notification.Workspace(
          "w",
          WorkspaceReply.GitStatus
              { repository = "/work"
                entries =
                  [ { path = "a"
                      index = "M"
                      worktree = " "
                      untracked = false
                      conflicted = false
                      renamed_from = Some "old" } ]
                cursor = Some "n"
                total_entries = 5L
                source_version = "sv" }
      )
      "workspace diff", Notification.Workspace("w", WorkspaceReply.GitDiff("/work", diff))
      "workspace mkdir", Notification.Workspace("w", WorkspaceReply.Mkdir("/work/new", true))
      "workspace capture file", Notification.Workspace("w", WorkspaceReply.Capture fileCapture)
      "workspace capture text", Notification.Workspace("w", WorkspaceReply.Capture textCapture)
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
              text = text }
    )

let tests =
    testList
        "reply decoding/unit"
        [ testCase "every notification case round-trips through the host encoder"
          <| fun () ->
              for name, value in values do
                  Expect.equal (decode (Protocol.encode value)) (Ok value) name

          testCase "diagnostics data round-trips by its text"
          <| fun () ->
              match decode (Protocol.encode (Notification.Diagnostics("d", diagnostics))) with
              | Ok(Notification.Diagnostics(id, data)) ->
                  Expect.equal id "d" "identity"
                  Expect.equal (data.GetRawText()) (diagnostics.GetRawText()) "data"
              | other -> failtestf "%A" other

          testCase "history metadata round-trips as typed item facts and rejects unknown fields"
          <| fun () ->
              let metadata =
                  { ItemMetadata.empty with
                      starts_turn = Some true
                      included_inputs = Some [ "i1"; "i2" ] }

              let notification =
                  Notification.History(
                      "h",
                      HistoryReply.Conversation
                          { snapshot = None
                            entries = [ { item with metadata = Some metadata } ]
                            cursor = None }
                  )

              match decode (Protocol.encode notification) with
              | Ok(Notification.History(_, HistoryReply.Conversation page)) ->
                  Expect.equal page.entries.Head.metadata (Some metadata) "metadata"
              | other -> failtestf "%A" other

              let unknownField =
                  mutate notification (fun root ->
                      let entries = ((child root "items")["entries"] |> nonNull).AsArray()
                      let entry = (entries[0] |> nonNull).AsObject()
                      (child entry "metadata")["future"] <- JsonValue.Create 42)

              Expect.equal
                  (decode unknownField)
                  (problemOf "h" "$.items.entries[0].metadata.future is not a known field")
                  "unknown metadata field is rejected"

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
                  mutate (Notification.Reply("s", "c", 1L, "text", None)) (fun root -> root["turn"] <- null)

              Expect.equal (decode raw) (Error "$.turn cannot be null") "turn"

              let problem =
                  mutate
                      (Notification.Problem
                          { id = None
                            session = None
                            text = "x" })
                      (fun root -> root["id"] <- null)

              Expect.equal (decode problem) (Error "$.id cannot be null") "problem id"

          testCase "a Call snapshot decodes absent optional members, rejects null, and requires the others"
          <| fun () ->
              let original =
                  Notification.Call(call (CallTargetView.Tool "shell") CallRunState.Running 1L)

              let bare =
                  { call (CallTargetView.Unclassified "shell") CallRunState.Running 1L with
                      arguments = None
                      result = None
                      problem = None
                      summary = None
                      approval = None }

              let optional =
                  [ "target_kind"; "arguments"; "result"; "problem"; "summary"; "approval" ]

              let absent (root: JsonObject) =
                  for name in optional do
                      root.Remove name |> ignore

              Expect.equal (decode (mutate original absent)) (Ok(Notification.Call bare)) "absent members are None"

              for name in optional do
                  Expect.equal
                      (decode (mutate original (fun root -> root[name] <- null)))
                      (Error("$." + name + " cannot be null"))
                      (name + " null")

              Expect.equal
                  (decode (mutate original (fun root -> (child root "approval")["rationale"] <- null)))
                  (Error "$.approval.rationale cannot be null")
                  "nested null"

              for name in [ "session"; "call"; "target"; "state"; "sequence" ] do
                  Expect.equal
                      (decode (mutate original (fun root -> root.Remove name |> ignore)))
                      (Error("$." + name + " is required"))
                      (name + " required")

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
                          absent ((entry |> nonNull).AsObject())

                      root.Remove "question" |> ignore)

              match decode nestedAbsent with
              | Ok(Notification.Session value) ->
                  Expect.isNone value.question "absent question"

                  Expect.all value.active_calls (fun call -> call.approval.IsNone) "calls without optional members"

                  Expect.all
                      value.active_calls
                      (fun call ->
                          match call.target with
                          | CallTargetView.Unclassified _ -> true
                          | _ -> false)
                      "calls without a category stay unclassified"
              | other -> failtestf "%A" other

          testCase "a tool summary decodes absent members and rejects null, unknown, and missing members"
          <| fun () ->
              let original =
                  Notification.Call(call (CallTargetView.Tool "shell") CallRunState.Running 1L)

              let summary (root: JsonObject) = child root "summary"

              let minimal =
                  mutate original (fun root ->
                      for name in [ "subject"; "outcome"; "detail" ] do
                          (summary root).Remove name |> ignore)

              match decode minimal with
              | Ok(Notification.Call value) ->
                  Expect.equal
                      value.summary
                      (Some
                          { action = "Run"
                            subject = None
                            outcome = None
                            detail = None })
                      "only the action is required"
              | other -> failtestf "%A" other

              for name in [ "subject"; "outcome"; "detail" ] do
                  Expect.equal
                      (decode (mutate original (fun root -> (summary root)[name] <- null)))
                      (Error("$.summary." + name + " cannot be null"))
                      (name + " null")

              Expect.equal
                  (decode (mutate original (fun root -> (summary root).Remove "action" |> ignore)))
                  (Error "$.summary.action is required")
                  "action required"

              Expect.isError
                  (decode (mutate original (fun root -> (summary root)["future"] <- JsonValue.Create 1)))
                  "unknown summary members are rejected"

          testCase "a history item decodes absent optional members, rejects null, and requires the others"
          <| fun () ->
              let page =
                  Notification.History(
                      "h",
                      HistoryReply.Conversation
                          { snapshot = Some 1L
                            entries = [ item ]
                            cursor = None }
                  )

              let entry (root: JsonObject) =
                  let first = ((child root "items")["entries"] |> nonNull).AsArray()[0]
                  (first |> nonNull).AsObject()

              let optional =
                  [ "record"
                    "tool"
                    "text"
                    "state"
                    "call"
                    "turn"
                    "source"
                    "arguments"
                    "summary" ]

              let bare =
                  { item with
                      record = None
                      tool = None
                      text = None
                      state = None
                      call = None
                      turn = None
                      source = None
                      arguments = None
                      summary = None }

              let bareItem =
                  decode (
                      mutate page (fun root ->
                          for name in optional do
                              (entry root).Remove name |> ignore)
                  )

              match bareItem with
              | Ok(Notification.History(_, HistoryReply.Conversation value)) ->
                  Expect.equal value.entries.Head bare "absent members are None"
              | other -> failtestf "%A" other

              for name in optional @ [ "metadata" ] do
                  Expect.equal
                      (decode (mutate page (fun root -> (entry root)[name] <- null)))
                      (problemOf "h" ("$.items.entries[0]." + name + " cannot be null"))
                      (name + " null")

              for name in
                  [ "session"
                    "sequence"
                    "recorded_at_ms"
                    "kind"
                    "label"
                    "parts"
                    "part_count"
                    "availability" ] do
                  Expect.equal
                      (decode (mutate page (fun root -> (entry root).Remove name |> ignore)))
                      (problemOf "h" ("$.items.entries[0]." + name + " is required"))
                      (name + " required")

              let part (root: JsonObject) =
                  (((entry root)["parts"] |> nonNull).AsArray()[0] |> nonNull).AsObject()

              for name in [ "text"; "digest"; "media_type"; "byte_length"; "preview" ] do
                  Expect.equal
                      (decode (mutate page (fun root -> (part root)[name] <- null)))
                      (problemOf "h" ("$.items.entries[0].parts[0]." + name + " cannot be null"))
                      ("part " + name + " null")

              Expect.equal
                  (decode (mutate page (fun root -> (part root).Remove "kind" |> ignore)))
                  (problemOf "h" "$.items.entries[0].parts[0].kind is required")
                  "part kind required"

          testCase "a host-encoded Call snapshot with absent values contains no null and decodes to an equal value"
          <| fun () ->
              let bare =
                  { call (CallTargetView.Unclassified "legacy") CallRunState.Running 1L with
                      arguments = None
                      result = None
                      problem = None
                      approval = None }

              let encoded = Protocol.encode (Notification.Call bare)

              Expect.isFalse (encoded.Contains "null") "the host omits absent members"
              Expect.isFalse (encoded.Contains "target_kind") "an unclassified Call has no category"
              Expect.equal (decode encoded) (Ok(Notification.Call bare)) "the value survives"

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
                  (decode """{"kind":"history","id":"h","view":"conversation","items":{"entries":[{"id":3}]}}""")
                  (problemOf "h" "$.items.entries[0].id has the wrong value type")
                  "history"

              Expect.equal
                  (decode """{"kind":"workspace","id":"w","operation":"unknown","items":{}}""")
                  (problemOf "w" "$.operation is not a known workspace operation.")
                  "operation"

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
                      "$.kind must be one of: diagnostics, quitting, host, accepted, session, call, control, reply, delta, problem, history_limit, history, sessions, workspace, settings, renamed")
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
                  (fun root -> (child root "goal")["evidence"] <- JsonSerializer.SerializeToNode [ "" ])
                  "$.goal.evidence[0] must not be empty."

              check
                  (fun root -> (child root "question")["options"] <- JsonSerializer.SerializeToNode [ "x"; "x" ])
                  "$.question is invalid."

          testCase "a mistyped value or an old protocol shape is refused with its path"
          <| fun () ->
              Expect.equal
                  (decode """{"kind":"accepted","id":"a","session":"s","input":"i","sequence":"3"}""")
                  (Error "$.sequence has the wrong value type")
                  "wrong type"

              Expect.equal
                  (decode """{"kind":"history_limit","retained_bytes":-1}""")
                  (Error "$.retained_bytes must be nonnegative.")
                  "negative limit"

              Expect.equal
                  (decode """{"kind":"history_limit","retained_bytes":null}""")
                  (Error "$.retained_bytes cannot be null")
                  "null limit"

              Expect.equal (decode """{"kind":"history_limit"}""") (Ok(Notification.HistoryLimit None)) "absent limit" ]
