module Galatea.App.ToolSummaryTests

open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.App.Fixtures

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

let private callId = CallId.derive [ "summary" ] |> ok

/// Summarize through the adapter's own `prepare`, as a client projection does.
let private summaryOf (adapter: ToolAdapter) (value: ToolRequest) returned =
    ToolAdapter.summarizer [ adapter ] callId value returned

type private Tools =
    { shell: ToolAdapter
      content: ToolAdapter
      delegation: ToolAdapter
      question: ToolAdapter
      image: ToolAdapter
      skill: ToolAdapter }

/// The adapters need a Store and a skill package; their summaries read neither.
let private toolTest name (test: Tools -> unit) =
    testCase name (fun () ->
        withDirectorySync "galatea-summary-" (fun root ->
            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok

            use shell =
                Shell.createWithHost ShellLimits.defaults limits None true None store |> ok

            let skills = Path.Combine(root, "skills")
            Directory.CreateDirectory(Path.Combine(skills, "review")) |> ignore

            File.WriteAllText(
                Path.Combine(skills, "review", "SKILL.md"),
                "---\nname: review\ndescription: Review changes.\n---\nInstructions.\n"
            )

            let configuration =
                (Config.parse
                    """{"model":{"kind":"openai-responses","model":"gpt-6.1-sol","key_env":"SUMMARY_KEY"}}"""
                 |> ok)
                    .model

            test
                { shell = shell.adapter
                  content = ContentTool.create limits store
                  delegation = DelegateTool.create limits store Map.empty
                  question = QuestionTool.create limits store
                  image =
                    ViewImageTool.create limits store (ExecutionEnvironment.createHost "/bin/sh" []) configuration
                  skill = (Skills.activate [ skills ] limits store |> ok).registration |> Option.get }))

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
        "tool summaries/integration"
        [ toolTest "shell run names the command and reports its exit code"
          <| fun tools ->
              let shell raw returned =
                  summaryOf tools.shell (request "shell" raw) returned

              Expect.equal
                  (shell """{"operation":"run","command":"make test"}""" (Some exited))
                  { action = "Run"
                    subject = Some "make test"
                    outcome = Some "exit 1"
                    detail = None }
                  "sandbox run"

          toolTest "shell outcome falls back to the command state"
          <| fun tools ->
              let shell raw returned =
                  summaryOf tools.shell (request "shell" raw) returned

              let run = """{"operation":"run","command":"sleep 99"}"""
              Expect.equal (shell run (Some running)).outcome (Some "running") "running command"
              Expect.isNone (shell run None).outcome "no outcome before return"
              Expect.isNone (shell run (Some """{"status":"refused"}""")).outcome "refusal has no command state"

          toolTest "shell host run carries the review text as detail"
          <| fun tools ->
              let shell raw returned =
                  summaryOf tools.shell (request "shell" raw) returned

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

          toolTest "shell interact names the session; host input adds its review detail"
          <| fun tools ->
              let shell raw returned =
                  summaryOf tools.shell (request "shell" raw) returned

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

          toolTest "shell terminate names the session"
          <| fun tools ->
              let shell raw returned =
                  summaryOf tools.shell (request "shell" raw) returned

              Expect.equal
                  (shell
                      (sprintf """{"operation":"terminate","session":"%s"}""" handle)
                      (Some """{"status":"ok","command_state":"terminated","exit_code":143}"""))
                  { action = "Terminate"
                    subject = Some handle
                    outcome = Some "exit 143"
                    detail = None }
                  "terminate"

          toolTest "shell invalid arguments give the generic summary"
          <| fun tools ->
              let shell raw returned =
                  summaryOf tools.shell (request "shell" raw) returned

              for raw in
                  [ "not json"
                    """{"operation":"run"}"""
                    """{"operation":"run","command":"x","extra":1}"""
                    """{"operation":"interact","session":"nope"}"""
                    """{"operation":"fly"}""" ] do
                  let value = request "shell" raw
                  Expect.equal (shell raw (Some "first\nsecond")) (generic value (Some "first\nsecond")) raw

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

          toolTest "open names the content and reports a problem"
          <| fun tools ->
              let digest = String.replicate 64 "a"
              let value = request "open" (sprintf """{"digest":"%s","offset":4}""" digest)

              Expect.equal
                  (summaryOf tools.content value (Some """{"text":"x"}"""))
                  { action = "Read"
                    subject = Some digest
                    outcome = None
                    detail = None }
                  "success"

              Expect.equal
                  (summaryOf tools.content value (Some """{"problem":"Offset is outside the content."}""")).outcome
                  (Some "Offset is outside the content.")
                  "problem"

              Expect.equal
                  (summaryOf tools.content (request "open" """{"entry_id":"e-1","part":1}""") None).subject
                  (Some "e-1")
                  "entry"

              let invalid = request "open" """{"digest":"a","entry_id":"b"}"""
              Expect.equal (summaryOf tools.content invalid None) (generic invalid None) "invalid arguments"

          toolTest "delegate names its operation and target or objective"
          <| fun tools ->
              let summarize raw =
                  summaryOf tools.delegation (request "delegate" raw) None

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

              Expect.equal (summaryOf tools.delegation invalid None) (generic invalid None) "invalid target"

          toolTest "view_image, ask_user, and skill name their subject"
          <| fun tools ->
              Expect.equal
                  (summaryOf tools.image (request "view_image" """{"path":"shot.png"}""") (Some "ignored"))
                  { action = "View image"
                    subject = Some "shot.png"
                    outcome = None
                    detail = None }
                  "view_image"

              Expect.equal
                  (summaryOf tools.question (request "ask_user" """{"question":"Which branch?","options":["a"]}""") None)
                      .subject
                  (Some "Which branch?")
                  "ask_user"

              Expect.equal
                  (summaryOf tools.skill (request "skill" """{"operation":"load","name":"review"}""") None)
                  { action = "Skill"
                    subject = Some "load review"
                    outcome = None
                    detail = None }
                  "load"

              Expect.equal
                  (summaryOf
                      tools.skill
                      (request "skill" """{"operation":"resource","name":"review","path":"a.md"}""")
                      None)
                      .subject
                  (Some "resource review a.md")
                  "resource"

              let image = request "view_image" """{"path":"a","detail":"huge"}"""
              Expect.equal (summaryOf tools.image image None) (generic image None) "view_image invalid"

              let question = request "ask_user" """{"question":" "}"""
              Expect.equal (summaryOf tools.question question None) (generic question None) "ask_user invalid"

              let skill = request "skill" """{"operation":"unknown"}"""
              Expect.equal (summaryOf tools.skill skill None) (generic skill None) "skill invalid"

          testCase "the summarizer covers goal_decide and falls back to generic for unknown tools"
          <| fun () ->
              let summarize = ToolAdapter.summarizer [] callId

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

          toolTest "a problem text replaces the tool outcome in the projection"
          <| fun tools ->
              let call = toolCall (request "shell" """{"operation":"run","command":"make"}""")

              let project outcome =
                  (ClientProjection.call
                      limits
                      (ToolAdapter.summarizer [ tools.shell ])
                      call
                      (Some(observation call outcome))
                      CallState.Settled)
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
                  (ClientProjection.call limits (ToolAdapter.summarizer [ tools.shell ]) call None CallState.Admitted)
                      .summary
                  |> Option.get

              Expect.isNone pending.outcome "no outcome before the Call returns"

          toolTest "summary fields are bounded once"
          <| fun tools ->
              let long = String.replicate 600 "é"

              let call =
                  toolCall (request "shell" (sprintf """{"operation":"run","command":"%s"}""" long))

              let summary =
                  (ClientProjection.call limits (ToolAdapter.summarizer [ tools.shell ]) call None CallState.Admitted)
                      .summary
                  |> Option.get

              Expect.isLessThanOrEqual (Utf8.byteCount summary.subject.Value) 512 "subject bytes"

              let host =
                  toolCall (request "shell" (hostRun.Replace("git status", String.replicate 1200 "word ")))

              let small =
                  { limits with
                      maxPreviewUtf8Bytes = 1024L }

              let detail =
                  (ClientProjection.call small (ToolAdapter.summarizer [ tools.shell ]) host None CallState.Admitted)
                      .summary
                  |> Option.get

              Expect.isLessThanOrEqual (Utf8.byteCount detail.detail.Value) 1024 "detail follows the preview limit" ]
