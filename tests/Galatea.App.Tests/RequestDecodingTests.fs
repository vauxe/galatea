module Galatea.App.RequestDecodingTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Protocol

let private directory =
    Path.GetFullPath(Path.Combine(Path.GetTempPath(), "project"))

let private source =
    { kind = CaptureKind.Diff
      id = "diff-1"
      version = Some "v1"
      path = Some "src/a.fs"
      baseVersion = Some "base"
      target = Some "target"
      rangeStart = Some 2L
      rangeEnd = Some 9L }

let private message target extra : Request =
    Request.Message(
        { id = "m"
          target = target
          text = "hello"
          attachments = [ "a.txt" ]
          captures = [ "token" ]
          context_only = false
          capture = None }
        |> extra
    )

let private context =
    use document = JsonDocument.Parse """{"origin":"test"}"""
    document.RootElement.Clone()

let private binding model effort workdir tools : Request =
    Request.Control(
        "c",
        ControlRequest.Bind(
            "s",
            { model = model
              reasoning_effort = effort
              workdir = workdir
              tools = tools }
        )
    )

let private workspace target action : Request =
    Request.Workspace("w", { target = target; action = action })

let private session = WorkspaceTarget.Session "s"
let private root = WorkspaceTarget.Directory directory

let private conversation: ConversationQuery =
    { query = Some "needle"
      around = Some(RecordId.create "around")
      record = Some(RecordId.create "record")
      cursor = Some "next"
      after = Some 3L
      through = Some 9L
      pageSize = 7 }

let private history view : Request =
    Request.ReadHistory("h", { session = "s"; view = view })

let private slice: HistoryRange = { offset = 4L; maximumBytes = 128 }

let private requests: (string * Request) list =
    [ "diagnostics", Request.Diagnostics("d", "s", None)
      "diagnostics with call", Request.Diagnostics("d", "s", Some "call")
      "answer", Request.Answer("a", "s", "q", "yes")
      "quit", Request.QuitAgent "q"
      "rename",
      Request.Rename(
          "r",
          { session_id = "s"
            title = "New title" }
      )
      "sessions", Request.Sessions("s", SessionsQuery.empty)
      "sessions filtered",
      Request.Sessions(
          "s",
          { session_id = Some "x"
            query = Some "q"
            directory = Some directory
            state = Some SessionRunState.Paused
            include_ended = true
            attention_only = true
            cursor = Some "c"
            page_size = Some 5 }
      )
      "message selector", message (MessageTarget.Selector("main", Some directory, Some "model", Some "high")) id
      "message selector bare", message (MessageTarget.Selector("main", None, None, None)) id
      "message session", message (MessageTarget.Session "s") id
      "message capture",
      message (MessageTarget.Session "s") (fun value ->
          { value with
              context_only = true
              capture = Some context })
      "control pause", Request.Control("c", ControlRequest.Pause "s")
      "control resume", Request.Control("c", ControlRequest.Resume "s")
      "control cancel", Request.Control("c", ControlRequest.Cancel "s")
      "control close", Request.Control("c", ControlRequest.Close "s")
      "control compact", Request.Control("c", ControlRequest.Compact "s")
      "control withdraw", Request.Control("c", ControlRequest.WithdrawInput("s", "i"))
      "control rewind", Request.Control("c", ControlRequest.Rewind("s", "i"))
      "control fork", Request.Control("c", ControlRequest.Fork("s", "sel", Some "i"))
      "control fork bare", Request.Control("c", ControlRequest.Fork("s", "sel", None))
      "control budget", Request.Control("c", ControlRequest.Budget("s", 12_345L))
      "control bind unchanged", binding None None None None
      "control bind clear", binding None (Some None) None None
      "control bind set", binding (Some "m") (Some(Some "low")) (Some directory) (Some [ "a"; "b" ])
      "control goal set",
      Request.Control(
          "c",
          ControlRequest.Goal
              { session = "s"
                expected_revision = 3L
                definition = Some { objective = "ship" } }
      )
      "control goal clear",
      Request.Control(
          "c",
          ControlRequest.Goal
              { session = "s"
                expected_revision = 0L
                definition = None }
      )
      "history draft", history (HistoryReadView.InputDraft(RecordId.create "input"))
      "history bytes", history (HistoryReadView.ContentBytes("digest", slice))
      "history text", history (HistoryReadView.RecordText(RecordId.create "r", Some "e", RecordField.Part 2, slice))
      "history conversation", history (HistoryReadView.Conversation conversation)
      "history conversation bare", history (HistoryReadView.Conversation ConversationQuery.empty)
      "settings get", Request.Settings("s", SettingsRequest.Get None)
      "settings get workdir", Request.Settings("s", SettingsRequest.Get(Some directory))
      "settings set",
      Request.Settings(
          "s",
          SettingsRequest.SetDefaults(
              "version",
              [ SettingEdit.Kind(Some ProviderKind.Responses)
                SettingEdit.Model None
                SettingEdit.BaseUrl(Some "https://example.test")
                SettingEdit.KeyEnvironment(Some "KEY")
                SettingEdit.AuthFile None
                SettingEdit.ContextWindow(Some 4096L)
                SettingEdit.MaxTokens None
                SettingEdit.ReasoningEffort(Some "high")
                SettingEdit.LocalEnabled(Some true)
                SettingEdit.LocalRoot None ]
          )
      )
      "settings capabilities",
      Request.Settings(
          "s",
          SettingsRequest.Capabilities
              { session_id = "s"
                query = "tool"
                cursor = Some "c"
                page_size = 10 }
      )
      "workspace list", workspace session (WorkspaceAction.List(".", Some "c", 20, true))
      "workspace search",
      workspace root (WorkspaceAction.Search("src", "needle", WorkspaceSearchMode.Text, Some "k", 9))
      "workspace preview line", workspace session (WorkspaceAction.Preview("a", PreviewPosition.Line 4, 100))
      "workspace preview offset", workspace session (WorkspaceAction.Preview("a", PreviewPosition.Offset 4L, 100))
      "workspace status", workspace root (WorkspaceAction.GitStatus(".", Some "c", 10))
      "workspace diff", workspace root (WorkspaceAction.GitDiff("a", true, 5L, 200, Some "v"))
      "workspace mkdir", workspace session (WorkspaceAction.Mkdir "new")
      "workspace capture file", workspace session (WorkspaceAction.CaptureFile("a", 3L, Some 50, Some "v"))
      "workspace capture file bare", workspace session (WorkspaceAction.CaptureFile("a", 0L, None, None))
      "workspace capture text", workspace root (WorkspaceAction.CaptureText("body", source)) ]

/// A JSON element compares by identity, so a capture compares by its text.
let private comparable (request: Request) =
    match request with
    | Request.Message value ->
        Choice1Of2(Request.Message { value with capture = None }, value.capture |> Option.map _.GetRawText())
    | other -> Choice2Of2 other

let private problem raw =
    match Protocol.decode 65_536 raw with
    | Error problem -> problem
    | Ok request -> failtestf "Expected a refusal, decoded %A" request

let private refuses (id: string option) (expected: string) raw =
    let found = problem raw
    Expect.equal found.text expected raw
    Expect.equal found.id id ("request id correlation for " + raw)

let tests =
    testList
        "request decoding/unit"
        [ testCase "every request case round-trips through its encoder"
          <| fun () ->
              for name, request in requests do
                  match ClientProtocol.encode request |> Protocol.decode 65_536 with
                  | Ok decoded -> Expect.equal (comparable decoded) (comparable request) name
                  | Error found -> failtestf "%s: %A" name found

          testCase "a missing member names its path and keeps the request id"
          <| fun () ->
              refuses (Some "m") "$.text is required" """{"kind":"message","id":"m","session":"main"}"""

              refuses
                  (Some "a")
                  "$.question_id is required"
                  """{"kind":"answer","id":"a","session_id":"s","text":"x"}"""

              refuses
                  (Some "c")
                  "$.tokens is required"
                  """{"kind":"control","id":"c","control":"budget","session":"s"}"""

              refuses
                  (Some "h")
                  "$.digest is required"
                  """{"kind":"history","id":"h","view":"content_bytes","session_id":"s"}"""

              refuses
                  (Some "w")
                  "$.source is required"
                  """{"kind":"workspace","id":"w","operation":"capture","session_id":"s","text":"x"}"""

              refuses
                  (Some "s")
                  "$.expected_version is required"
                  """{"kind":"settings","id":"s","operation":"set_defaults","values":{"model":"m"}}"""

          testCase "an unknown member names its path and keeps the request id"
          <| fun () ->
              refuses (Some "q") "$.extra is not a known field" """{"kind":"quit_agent","id":"q","extra":1}"""
              refuses (Some "s") "$.extra is not a known field" """{"kind":"sessions","id":"s","extra":0}"""

              refuses
                  (Some "c")
                  "$.objective is not a known field"
                  """{"kind":"control","id":"c","control":"pause","session":"s","objective":"x"}"""

              refuses
                  (Some "w")
                  "$.cursor is not a known field"
                  """{"kind":"workspace","id":"w","operation":"mkdir","session_id":"s","cursor":"x"}"""

              refuses
                  (Some "s")
                  "$.values.unknown is not a known field"
                  """{"kind":"settings","id":"s","operation":"set_defaults","expected_version":"v","values":{"unknown":1}}"""

          testCase "an explicit null names its path and keeps the request id"
          <| fun () ->
              refuses (Some "m") "$.text cannot be null" """{"kind":"message","id":"m","session":"main","text":null}"""

              refuses (Some "s") "$.page_size cannot be null" """{"kind":"sessions","id":"s","page_size":null}"""

              refuses
                  (Some "m")
                  "$.context_only cannot be null"
                  """{"kind":"message","id":"m","session":"main","text":"x","context_only":null}"""

              refuses
                  (Some "c")
                  "$.tools cannot be null"
                  """{"kind":"control","id":"c","control":"bind","session":"s","tools":null}"""

          testCase "an explicit null on an optional text member is refused with its path"
          <| fun () ->
              refuses
                  (Some "m")
                  "$.workdir cannot be null"
                  """{"kind":"message","id":"m","session":"main","text":"x","workdir":null}"""

              refuses
                  (Some "d")
                  "$.call_id cannot be null"
                  """{"kind":"diagnostics","id":"d","session_id":"s","call_id":null}"""

              refuses
                  (Some "w")
                  "$.cursor cannot be null"
                  """{"kind":"workspace","id":"w","operation":"list","session_id":"s","cursor":null}"""

              refuses
                  (Some "h")
                  "$.query cannot be null"
                  """{"kind":"history","id":"h","view":"conversation","session_id":"s","query":null}"""

              refuses
                  (Some "s")
                  "$.workdir cannot be null"
                  """{"kind":"settings","id":"s","operation":"get","workdir":null}"""

          testCase "encoders omit absent optional members"
          <| fun () ->
              for name, request in requests do
                  Expect.isFalse
                      ((ClientProtocol.encode request).Contains "null"
                       && not (name.StartsWith "control bind" || name = "settings set"))
                      (name + " writes no null")

          testCase "a bind keeps absent, null, and text reasoning efforts apart"
          <| fun () ->
              let decode (effort: string) =
                  Protocol.decode
                      4096
                      ("{\"kind\":\"control\",\"id\":\"c\",\"control\":\"bind\",\"session\":\"s\""
                       + effort
                       + "}")

              Expect.equal (decode "") (Ok(binding None None None None)) "absent leaves the effort"

              Expect.equal (decode ",\"reasoning_effort\":null") (Ok(binding None (Some None) None None)) "null clears"

              Expect.equal
                  (decode ",\"reasoning_effort\":\"low\"")
                  (Ok(binding None (Some(Some "low")) None None))
                  "text sets"

              Expect.isError (decode ",\"reasoning_effort\":3") "other types are refused"

          testCase "the request id is read first and only a valid id correlates"
          <| fun () ->
              refuses None "$.id is required" """{"kind":"quit_agent"}"""
              refuses None "$.id has the wrong value type" """{"kind":"quit_agent","id":3}"""

              refuses None "$.id must be nonempty and at most 256 UTF-8 bytes." """{"kind":"quit_agent","id":" "}"""

              refuses (Some "x") "$.kind is required" """{"id":"x"}"""

              refuses
                  (Some "x")
                  "$.kind must be one of: diagnostics, answer, quit_agent, message, sessions, control, workspace, settings, history, rename"
                  """{"kind":"nope","id":"x"}"""

              refuses
                  (Some "x")
                  "$.text is repeated"
                  """{"kind":"message","id":"x","session":"main","text":"a","text":"b"}"""

              refuses None "$.id is repeated" """{"kind":"quit_agent","id":"x","id":"y"}"""
              refuses None "$ must be an object" "[1]"

          testCase "semantic rules keep their path messages"
          <| fun () ->
              refuses
                  (Some "a")
                  "$.text must be nonempty and fit the message limit."
                  """{"kind":"answer","id":"a","session_id":"s","question_id":"q","text":" "}"""

              refuses
                  (Some "m")
                  "$ requires exactly one of session and session_id."
                  """{"kind":"message","id":"m","text":"x"}"""

              refuses
                  (Some "m")
                  "$.capture requires context_only."
                  """{"kind":"message","id":"m","session":"main","text":"x","capture":{}}"""

              refuses
                  (Some "c")
                  "$.expected_revision must be a nonnegative integer."
                  """{"kind":"control","id":"c","control":"goal","session":"s","expected_revision":-1,"clear":true}"""

              refuses
                  (Some "h")
                  "$.page_size is outside its supported range."
                  """{"kind":"history","id":"h","view":"conversation","session_id":"s","page_size":33}"""

              refuses
                  (Some "w")
                  "$ requires exactly one Session identity or absolute workdir."
                  """{"kind":"workspace","id":"w","operation":"mkdir","path":"a"}"""

          testCase "line limits and invalid text refuse before decoding"
          <| fun () ->
              Expect.equal
                  (Protocol.decode 8 """{"kind":"quit_agent","id":"q"}""")
                  (Error
                      { id = None
                        session = None
                        text = "Input line exceeds its byte limit." })
                  "oversized line"

              for text in [ string (char 0xD800); "\\ud800" ] do
                  Expect.isError
                      (Protocol.decode 4096 ("{\"kind\":\"quit_agent\",\"id\":\"" + text + "\"}"))
                      "an unpaired surrogate is not valid text" ]
