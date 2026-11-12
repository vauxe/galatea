module Galatea.App.ToolSummaryTests

open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 4096L }

let private request name (arguments: string) : ToolRequest =
    { name = name
      arguments = ExactText.tryCreate 65_536L arguments |> ok }

let private session = SessionId.derive [ "summary" ] |> ok |> SessionId.toText

let private handle = ShellHandle.derive (CallId.derive [ "summary" ] |> ok)

let private shell arguments returned =
    Shell.summarize (request "shell" arguments) returned

let private generic (value: ToolRequest) returned = CallSummary.generic value returned

let private hostRun =
    """{"operation":"run","target":"host","command":"git status","cwd":"/work","reason":"Inspect `state`","permissions":{"unrestricted":true}}"""

let private body text = Content.text limits text |> ok

let private toolCall (value: ToolRequest) : Call =
    { id = CallId.derive [ "projection" ] |> ok
      session = SessionId.derive [ "projection" ] |> ok
      position = 1L
      parent = None
      target = CallTarget.Tool(value, None)
      binding =
        { model = "test"
          dialect = "test"
          reasoningEffort = None
          workingDirectory = "/project"
          tools = set [ value.name ] }
      resources = CallResources.execution None }

let private observation (call: Call) outcome : CallObservation =
    { id = call.id
      position = 2L
      startedAt = Some(Instant 0L)
      request = None
      completion = Some { at = Instant 1L; outcome = outcome }
      usage = ModelUsage.unknown }

let private exited = """{"status":"ok","command_state":"exited","exit_code":1}"""
let private running = """{"status":"ok","command_state":"running"}"""

let tests =
    testList
        "tool summaries/unit"
        [ testCase "shell run names the command and reports its exit code"
          <| fun () ->
              Expect.equal
                  (shell """{"operation":"run","command":"make test"}""" (Some exited))
                  { action = "Run"
                    subject = Some "make test"
                    outcome = Some "exit 1"
                    detail = None }
                  "sandbox run"

          testCase "shell outcome falls back to the command state"
          <| fun () ->
              let run = """{"operation":"run","command":"sleep 99"}"""
              Expect.equal (shell run (Some running)).outcome (Some "running") "running command"
              Expect.isNone (shell run None).outcome "no outcome before return"
              Expect.isNone (shell run (Some """{"status":"refused"}""")).outcome "refusal has no command state"

          testCase "shell host run carries the review text as detail"
          <| fun () ->
              let summary = shell hostRun None
              Expect.equal summary.action "Run on host" "action"
              Expect.equal summary.subject (Some "git status") "subject"

              Expect.equal
                  summary.detail
                  (Some(
                      "Backend host · unrestricted account access · outside Docker.\n"
                      + "Directory: `/work`\n"
                      + "Request reason: `` Inspect `state` ``\n"
                      + "Command:\n```text\ngit status\n```"
                  ))
                  "detail"

          testCase "shell interact names the session; host input adds its review detail"
          <| fun () ->
              let poll =
                  shell (sprintf """{"operation":"interact","session":"%s"}""" handle) (Some running)

              Expect.equal poll.action "Interact" "action"
              Expect.equal poll.subject (Some handle) "subject"
              Expect.equal poll.outcome (Some "running") "outcome"
              Expect.isNone poll.detail "polling needs no review"

              let input =
                  shell
                      (sprintf
                          """{"operation":"interact","session":"%s","input":"yes","eof":true,"reason":"Answer the prompt"}"""
                          handle)
                      None

              Expect.equal
                  input.detail
                  (Some(
                      "Backend host · separately reviewed input · existing process scope.\n"
                      + sprintf "Process: `%s`\n" handle
                      + "Request reason: `Answer the prompt`\n"
                      + "Input: `yes`\n"
                      + "Close stdin after input."
                  ))
                  "input detail"

          testCase "shell terminate names the session"
          <| fun () ->
              Expect.equal
                  (shell
                      (sprintf """{"operation":"terminate","session":"%s"}""" handle)
                      (Some """{"status":"ok","command_state":"terminated","exit_code":143}"""))
                  { action = "Terminate"
                    subject = Some handle
                    outcome = Some "exit 143"
                    detail = None }
                  "terminate"

          testCase "shell invalid arguments give the generic summary"
          <| fun () ->
              for raw in
                  [ "not json"
                    """{"operation":"run"}"""
                    """{"operation":"run","command":"x","extra":1}"""
                    """{"operation":"interact","session":"nope"}"""
                    """{"operation":"fly"}""" ] do
                  let value = request "shell" raw
                  Expect.equal (Shell.summarize value (Some "first\nsecond")) (generic value (Some "first\nsecond")) raw

          testCase "generic summary is the tool name and the first nonblank returned line"
          <| fun () ->
              let value = request "other" "{}"

              Expect.equal
                  (generic value (Some "\n  \n first line \nsecond"))
                  { action = "other"
                    subject = None
                    outcome = Some "first line"
                    detail = None }
                  "generic"

              Expect.isNone (generic value None).outcome "nothing before return"

          testCase "open names the content and reports a problem"
          <| fun () ->
              let digest = String.replicate 64 "a"
              let value = request "open" (sprintf """{"digest":"%s","offset":4}""" digest)

              Expect.equal
                  (ContentTool.summarize value (Some """{"text":"x"}"""))
                  { action = "Read"
                    subject = Some digest
                    outcome = None
                    detail = None }
                  "success"

              Expect.equal
                  (ContentTool.summarize value (Some """{"problem":"Offset is outside the content."}""")).outcome
                  (Some "Offset is outside the content.")
                  "problem"

              Expect.equal
                  (ContentTool.summarize (request "open" """{"entry_id":"e-1","part":1}""") None).subject
                  (Some "e-1")
                  "entry"

              let invalid = request "open" """{"digest":"a","entry_id":"b"}"""
              Expect.equal (ContentTool.summarize invalid None) (generic invalid None) "invalid arguments"

          testCase "delegate names its operation and target or objective"
          <| fun () ->
              let summarize raw =
                  DelegateTool.summarize limits (request "delegate" raw) None

              Expect.equal
                  (summarize """{"operation":"start","objective":"Fix the parser"}""")
                  { action = "Delegate"
                    subject = Some "start Fix the parser"
                    outcome = None
                    detail = None }
                  "start"

              Expect.equal
                  (summarize (sprintf """{"operation":"status","target":"%s"}""" session)).subject
                  (Some("status " + session))
                  "status"

              Expect.equal (summarize """{"operation":"wait"}""").subject (Some "wait") "wait without target"

              let invalid =
                  request "delegate" """{"operation":"send","target":"x","message":"m"}"""

              Expect.equal (DelegateTool.summarize limits invalid None) (generic invalid None) "invalid target"

          testCase "view_image, ask_user, and skill name their subject"
          <| fun () ->
              Expect.equal
                  (ViewImageTool.summarize (request "view_image" """{"path":"shot.png"}""") (Some "ignored"))
                  { action = "View image"
                    subject = Some "shot.png"
                    outcome = None
                    detail = None }
                  "view_image"

              Expect.equal
                  (QuestionTool.summarize (request "ask_user" """{"question":"Which branch?","options":["a"]}""") None)
                      .subject
                  (Some "Which branch?")
                  "ask_user"

              Expect.equal
                  (Skills.summarize (request "skill" """{"operation":"load","name":"review"}""") None)
                  { action = "Skill"
                    subject = Some "load review"
                    outcome = None
                    detail = None }
                  "load"

              Expect.equal
                  (Skills.summarize (request "skill" """{"operation":"resource","name":"review","path":"a.md"}""") None)
                      .subject
                  (Some "resource review a.md")
                  "resource"

              let image = request "view_image" """{"path":"a","detail":"huge"}"""
              Expect.equal (ViewImageTool.summarize image None) (generic image None) "view_image invalid"

              let question = request "ask_user" """{"question":" "}"""
              Expect.equal (QuestionTool.summarize question None) (generic question None) "ask_user invalid"

              let skill = request "skill" """{"operation":"unknown"}"""
              Expect.equal (Skills.summarize skill None) (generic skill None) "skill invalid"

          testCase "the summarizer covers goal_decide and falls back to generic for unknown tools"
          <| fun () ->
              let summarize = ToolAdapter.summarizer []

              Expect.equal
                  (summarize (request "goal_decide" """{"action":"wait","reason":"blocked"}""") None)
                  { action = "Goal"
                    subject = Some "wait"
                    outcome = None
                    detail = None }
                  "goal"

              let unknown = request "mcp__tool" "{}"
              Expect.equal (summarize unknown (Some "done")) (generic unknown (Some "done")) "unknown"

              let invalid = request "goal_decide" """{"action":1}"""
              Expect.equal (summarize invalid None) (generic invalid None) "invalid goal"

          testCase "a problem text replaces the tool outcome in the projection"
          <| fun () ->
              let call = toolCall (request "shell" """{"operation":"run","command":"make"}""")

              let project outcome =
                  (ClientProjection.call limits Shell.summarize call (Some(observation call outcome)) CallState.Settled)
                      .summary
                  |> Option.get

              let returned =
                  project (CallOutcome.Returned(InvocationOutput.Tool(Some(body exited))))

              Expect.equal returned.outcome (Some "exit 1") "tool outcome"
              Expect.equal returned.action "Run" "action"
              Expect.equal returned.subject (Some "make") "subject"

              let refused =
                  project (CallOutcome.Refused(Problem.create (body "\n  Denied   by\tpolicy  \nsecond line")))

              Expect.equal refused.outcome (Some "Denied by policy") "the first problem line, on one line"

              let pending =
                  (ClientProjection.call limits Shell.summarize call None CallState.Admitted).summary
                  |> Option.get

              Expect.isNone pending.outcome "no outcome before the Call returns"

          testCase "summary fields are bounded once"
          <| fun () ->
              let long = String.replicate 600 "é"

              let call =
                  toolCall (request "shell" (sprintf """{"operation":"run","command":"%s"}""" long))

              let summary =
                  (ClientProjection.call limits Shell.summarize call None CallState.Admitted).summary
                  |> Option.get

              Expect.isLessThanOrEqual (Utf8.byteCount summary.subject.Value) 512 "subject bytes"

              let host =
                  toolCall (request "shell" (hostRun.Replace("git status", String.replicate 1200 "word ")))

              let small =
                  { limits with
                      maxPreviewUtf8Bytes = 1024L }

              let detail =
                  (ClientProjection.call small Shell.summarize host None CallState.Admitted).summary
                  |> Option.get

              Expect.isLessThanOrEqual (Utf8.byteCount detail.detail.Value) 1024 "detail follows the preview limit" ]
