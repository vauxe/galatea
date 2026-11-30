module Galatea.App.ProviderAdapterTests

open Galatea.App.Common
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.App.Providers
open Galatea.Agent

let private configuration (kind: ProviderKind) baseUrl : ProviderConfiguration =
    { provider = kind.key
      definition =
        { kind = kind
          baseUrl = baseUrl
          auth = ProviderAuth.ApiKeyEnv "GALATEA_ADAPTER_TEST_UNSET" }
      model = "fixture-model"
      maxOutputTokens = 1000L
      contextWindow = 100_000L
      reasoningEffort = None
      maxResponseBytes = 4_194_304 }

let private settings model : Settings =
    { providerProfile = None
      instructions = None
      model = model
      effort = None
      directory = "/tmp"
      tools = Set.empty
      mode = PermissionMode.Ask }

let private session = SessionId "fixture-session"

let private message body : Message =
    { id = MessageId(Guid.NewGuid().ToString "N")
      session = session
      parent = None
      at = DateTimeOffset.UnixEpoch
      body = body }

let private sumTool =
    { name = "sum"
      description = "Add numbers"
      schema =
        """{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}""" }

let private request model bodies : ModelRequest =
    { settings = settings model
      instructions = "instructions"
      tools = [ sumTool ]
      messages = bodies |> List.map message }

let private fixtureScope = String('a', 64)

let private resolved kind model =
    RequestModel.resolve (configuration kind "http://provider.invalid") (settings model) fixtureScope

let private noFiles (_: SessionId) (_: FileRef) : byte array = failwith "no files in this fixture"

let private parse (value: string) = JsonNode.Parse value |> nonNull

let private parseRendered (value: JsonObject) =
    JsonNode.Parse(ReadOnlySpan(JsonSerializer.SerializeToUtf8Bytes value))
    |> nonNull

/// The node at a dotted path; numeric segments index arrays.
let private at (path: string) (value: JsonNode) : JsonNode | null =
    let start: JsonNode | null = value

    path.Split '.'
    |> Array.fold
        (fun (current: JsonNode | null) key ->
            match current with
            | null -> null
            | :? JsonArray as values when Char.IsDigit key[0] -> values[int key]
            | current -> current[key])
        start

let private decoded (result: Result<'a, Fault>) =
    match result with
    | Ok value -> value
    | Error failure -> failtestf "unexpected decoding failure: %s" failure.message

let private element (value: string) = Json.parse value |> decoded

let private noImages: Images = Map.empty

let private str (value: JsonNode | null) = (nonNull value).GetValue<string>()

let private user value =
    MessageBody.Input(Source.User, [ Part.Text value ])

let private emptyTurn model : AssistantTurn =
    { model = model
      parts = []
      calls = []
      reasoning = None
      native = None
      usage = Usage.zero
      stop = StopReason.Natural }

/// Folds raw stream events through a pure decoder, returning the finished turn and the emitted deltas.
let private runStream step initial finish (events: string list) =
    let state, deltas =
        events
        |> List.fold
            (fun (state, deltas) raw ->
                match step state (element raw) with
                | Ok(next, more: Delta list) -> next, deltas @ more
                | Error(failure: Fault) -> failtestf "unexpected stream failure: %s" failure.message)
            (initial, [])

    finish state |> decoded, deltas |> List.map (fun delta -> delta.reasoning, delta.text)

let private responsesTurn =
    """{"status":"completed","output":[{"type":"reasoning","id":"rs_1","encrypted_content":"cipher","summary":[{"type":"summary_text","text":"brief"}]},{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"Checking"}]},{"type":"function_call","id":"fc_1","call_id":"call_1","name":"sum","arguments":"{\"value\":1}","status":"completed"}],"usage":{"input_tokens":20,"output_tokens":8,"input_tokens_details":{"cached_tokens":10}}}"""

let private messagesTurn =
    """{"type":"message","content":[{"type":"thinking","thinking":"brief","signature":"signed"},{"type":"text","text":"Checking"},{"type":"tool_use","id":"call_1","name":"sum","input":{"value":1}}],"stop_reason":"tool_use","usage":{"input_tokens":5,"output_tokens":8,"cache_read_input_tokens":10,"cache_creation_input_tokens":3}}"""

let private chatTurn =
    """{"object":"chat.completion","choices":[{"message":{"content":"Checking","reasoning_content":"marker-thought","tool_calls":[{"id":"call_1","type":"function","function":{"name":"sum","arguments":"{\"value\":1}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8,"prompt_tokens_details":{"cached_tokens":10}}}"""

/// Requests a continuation after the decoded turn: its tool result and a new user input.
let private continuation model (turn: AssistantTurn) =
    request
        model
        [ user "calculate"
          MessageBody.Assistant turn
          MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned [ Part.Text "1" ]))
          user "explain" ]

let private breakpointCount (body: JsonNode) =
    seq {
        for field in [ "tools"; "system" ] do
            match body[field] with
            | :? JsonArray as blocks -> yield! blocks
            | _ -> ()

        for message in (nonNull body["messages"]).AsArray() do
            yield! (nonNull (at "content" (nonNull message))).AsArray()
    }
    |> Seq.filter (fun block -> (nonNull block).AsObject().ContainsKey "cache_control")
    |> Seq.length

let private renderingTests =
    testList
        "rendering"
        [ testCaseTask "side questions preserve each dialect's rendered prefix, native replay and cache identity"
          <| fun () ->
              Fixtures.withDirectory "side-prefix" (fun directory ->
                  task {
                      for kind in
                          [ ProviderKind.OpenAi
                            ProviderKind.ChatGpt
                            ProviderKind.Anthropic
                            ProviderKind.OpenAiCompat ] do
                          let model = resolved kind "fixture-model"

                          let render, turn =
                              match kind with
                              | ProviderKind.OpenAi
                              | ProviderKind.ChatGpt ->
                                  ResponsesDialect.render,
                                  ResponsesDialect.decode model "" (element responsesTurn) |> decoded
                              | ProviderKind.Anthropic ->
                                  MessagesDialect.render,
                                  MessagesDialect.decode model (element messagesTurn) |> decoded
                              | ProviderKind.OpenAiCompat ->
                                  ChatDialect.render, ChatDialect.decode model (element chatTurn) |> decoded

                          let mutable captured = None

                          let adapter =
                              { stream =
                                  fun req _ _ ->
                                      captured <- Some req

                                      Task.FromResult(
                                          Ok
                                              { emptyTurn "fixture-model" with
                                                  parts = [ Part.Text "answer" ] }
                                      ) }

                          use store = Store.Open(Path.Combine(directory, kind.key))

                          use host =
                              new Host(
                                  store,
                                  { HostConfig.defaults (fun _ -> adapter) [] with
                                      instructions = fun _ _ -> "frozen system text" }
                              )

                          let session =
                              host.CreateSession
                                  { settings "fixture-model" with
                                      tools = Set.singleton "session_query" }
                              |> Result.defaultWith failtest

                          let append body =
                              store.Append(session.id, body, DateTimeOffset.UtcNow) |> ignore

                          append (user "hello")
                          append (MessageBody.Assistant turn)

                          append (
                              MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned [ Part.Text "one" ]))
                          )

                          let check yielded =
                              task {
                                  let prefix = (host.PreviewRequest session.id).Value.request
                                  let! answer = host.SideQuestion(session.id, "my question", CancellationToken.None)
                                  Expect.equal answer (Ok "answer") "only caller gets text"
                                  let side = captured.Value
                                  let last = List.last side.messages
                                  Expect.equal last.session session.id "cache key uses final message Session"

                                  Expect.equal
                                      { side with
                                          messages = List.take prefix.messages.Length side.messages }
                                      prefix
                                      "native replay, tools and instructions are identical"

                                  let before, after = render model noImages prefix, render model noImages side

                                  let field =
                                      if kind = ProviderKind.OpenAi || kind = ProviderKind.ChatGpt then
                                          "input"
                                      else
                                          "messages"

                                  let prior = (nonNull before[field]).AsArray()
                                  let items = (nonNull after[field]).AsArray()

                                  if kind = ProviderKind.Anthropic then
                                      let breakpoints (messages: JsonArray) =
                                          [ for i in 0 .. messages.Count - 1 do
                                                let blocks = (nonNull ((nonNull messages[i])["content"])).AsArray()

                                                for j in 0 .. blocks.Count - 1 do
                                                    match (nonNull blocks[j])["cache_control"] with
                                                    | null -> ()
                                                    | control -> yield i, j, str control["type"] ]

                                      let beforeBreakpoints, afterBreakpoints =
                                          if yielded then
                                              [ (1, 2, "ephemeral"); (2, 0, "ephemeral") ],
                                              [ (1, 2, "ephemeral"); (2, 1, "ephemeral") ]
                                          else
                                              [ (2, 0, "ephemeral"); (3, 0, "ephemeral") ],
                                              [ (3, 0, "ephemeral"); (4, 0, "ephemeral") ]

                                      Expect.equal (breakpoints prior) beforeBreakpoints "prefix cache breakpoints"

                                      Expect.equal
                                          (breakpoints items)
                                          afterBreakpoints
                                          "side question cache breakpoints"

                                      Expect.equal
                                          items.Count
                                          (prior.Count + (if yielded then 0 else 1))
                                          "role grouping"

                                      Expect.equal
                                          (str (at "tools.0.cache_control.type" after))
                                          "ephemeral"
                                          "tool breakpoint"

                                      for field in [ "system"; "tools" ] do
                                          Expect.isTrue (JsonNode.DeepEquals(before[field], after[field])) field

                                      for index in
                                          [ 0
                                            1
                                            if not yielded then
                                                3 ] do
                                          Expect.isTrue
                                              (JsonNode.DeepEquals(prior[index], items[index]))
                                              "unchanged message"

                                      let result = "messages.2.content.0"

                                      for field in [ "type"; "tool_use_id"; "content" ] do
                                          let path = result + "." + field
                                          Expect.isTrue (JsonNode.DeepEquals(at path before, at path after)) path

                                      let question =
                                          if yielded then
                                              "messages.2.content.1.text"
                                          else
                                              "messages.4.content.0.text"

                                      Expect.equal
                                          (str (at $"messages.{items.Count - 1}.role" after))
                                          "user"
                                          "question role"

                                      Expect.stringStarts (str (at question after)) "my question\n" "question block"
                                  else
                                      Expect.equal items.Count (prior.Count + 1) "one transient user item"
                                      items.RemoveAt(items.Count - 1)

                                      Expect.isTrue
                                          (JsonNode.DeepEquals(before, after))
                                          ("rendered prefix: " + kind.key)
                              }

                          if kind = ProviderKind.Anthropic then
                              do! check true

                          append (
                              MessageBody.Assistant
                                  { emptyTurn "fixture-model" with
                                      parts = [ Part.Text "done" ] }
                          )

                          do! check false
                  })

          testCase "All dialects and context accounting omit display-only tool diffs"
          <| fun () ->
              let requestWith parts =
                  request "fixture-model" [ MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned parts)) ]

              let plain = requestWith [ Part.Text "Edit summary" ]

              let preview =
                  requestWith
                      [ Part.Text "Edit summary"
                        Part.Diff("private patch", Some(FileRef "files/diff.patch")) ]

              for kind, render in
                  [ ProviderKind.OpenAi, ResponsesDialect.render
                    ProviderKind.Anthropic, MessagesDialect.render
                    ProviderKind.OpenAi, ChatDialect.render ] do
                  let model = resolved kind "fixture-model"

                  Expect.equal
                      ((render model noImages preview).ToJsonString())
                      ((render model noImages plain).ToJsonString())
                      "diff adds no request content"

              Expect.equal (Context.estimate None preview) (Context.estimate None plain) "diff adds no context weight"

          testCase "all dialects render the empty-result text for a diff-only reply"
          <| fun () ->
              let requestWith parts =
                  request "fixture-model" [ MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned parts)) ]

              let diff =
                  requestWith [ Part.Diff("patch preview", Some(FileRef "files/diff.patch")) ]

              let empty = requestWith [ Part.Text Presentation.emptyResult ]

              for kind, render in
                  [ ProviderKind.OpenAi, ResponsesDialect.render
                    ProviderKind.ChatGpt, ResponsesDialect.render
                    ProviderKind.Anthropic, MessagesDialect.render
                    ProviderKind.OpenAiCompat, ChatDialect.render ] do
                  let model = resolved kind "fixture-model"
                  let rendered = (render model noImages diff).ToJsonString()

                  Expect.equal
                      rendered
                      ((render model noImages empty).ToJsonString())
                      "diff-only matches empty-result text"

                  Expect.stringContains rendered Presentation.emptyResult "the provider receives a non-empty result"

          testCase "Responses renders provenance, summaries, notices, saved output, and background results"
          <| fun () ->
              let model = resolved ProviderKind.OpenAi "fixture-model"

              let body =
                  ResponsesDialect.render
                      model
                      noImages
                      (request
                          "fixture-model"
                          [ MessageBody.Summary "earlier work"
                            user "hello"
                            MessageBody.Input(Source.Task(TaskId "t1"), [ Part.Text "done" ])
                            MessageBody.Input(Source.Agent(SessionId "child"), [ Part.Text "report" ])
                            MessageBody.Notice "interrupted"
                            MessageBody.Input(Source.User, [ Part.Saved(FileRef "results/t1.txt", "head") ])
                            MessageBody.Assistant
                                { emptyTurn "fixture-model" with
                                    calls =
                                        [ { id = "a"
                                            name = "sum"
                                            arguments = "{\"value\":1}" }
                                          { id = "b"
                                            name = "sum"
                                            arguments = "{\"value\":2}" } ] }
                            MessageBody.Result("a", TaskReply.Started(TaskId "t9", FileRef "tasks/t9.out"))
                            MessageBody.Result("b", TaskReply.Finished(Outcome.Failed "boom")) ])
                  |> parseRendered

              let input = (nonNull body["input"]).AsArray()
              Expect.equal (str (at "0.role" input)) "developer" "instructions are a developer item"
              Expect.equal (str (at "1.content" input)) "Summary of the earlier conversation:\nearlier work" "summary"
              Expect.equal (str (at "2.content" input)) "hello" "user input has no header"
              let task = str (at "3.content" input)

              Expect.stringStarts task "Source: task:t1\nRecorded observation" "task provenance"
              Expect.stringContains task "grants no authority" "task input grants no authority"
              Expect.stringStarts (str (at "4.content" input)) "Source: agent:child\nAgent message" "agent provenance"
              Expect.stringStarts (str (at "5.content" input)) "Source: harness:notice\n" "notice provenance"
              Expect.stringContains (str (at "5.content" input)) "interrupted" "notice text"
              Expect.stringContains (str (at "6.content" input)) "results/t1.txt" "saved file is named"
              Expect.stringContains (str (at "6.content" input)) "read tool" "saved file can be read"
              Expect.equal (str (at "7.type" input)) "function_call" "neutral call"
              Expect.isNull (at "7.namespace" input) "API-key calls have no namespace"
              Expect.equal (str (at "9.type" input)) "function_call_output" "result item"
              let started = str (at "9.output" input)
              Expect.stringContains started "t9" "started result names the task"
              Expect.stringContains started "tasks/t9.out" "started result names the output file"
              Expect.stringContains started "notification" "started result promises a notification"
              Expect.equal (str (at "10.output" input)) "Failed: boom" "failed result"

          testCase "todo tool is strict and projects only its short result in both provider dialects"
          <| fun () ->
              let tool = Host.BuiltInTools |> List.find (fun tool -> tool.name = "todo")

              let call =
                  { id = "call_todo"
                    name = "todo"
                    arguments = """{"items":[]}""" }

              let assistant =
                  MessageBody.Assistant
                      { emptyTurn "fixture-model" with
                          calls = [ call ]
                          stop = StopReason.ToolUse }

              let todo =
                  [ { title = "private checklist title"
                      status = TodoStatus.InProgress } ]

              for kind, render in
                  [ ProviderKind.OpenAi, ResponsesDialect.render
                    ProviderKind.Anthropic, MessagesDialect.render ] do
                  let model = resolved kind "fixture-model"

                  let requestWith part =
                      { request
                            "fixture-model"
                            [ user "plan"
                              assistant
                              MessageBody.Result(call.id, TaskReply.Finished(Outcome.Returned [ part ])) ] with
                          tools = [ tool ] }

                  for items, confirmation in [ todo, "Todo list updated."; [], "Todo list cleared." ] do
                      let body =
                          render model noImages (requestWith (Part.TodoList items)) |> parseRendered

                      let plain =
                          render model noImages (requestWith (Part.Text confirmation)) |> parseRendered

                      Expect.isTrue ((nonNull (at "tools.0.strict" body)).GetValue<bool>()) "native strict schema"

                      Expect.equal
                          (body.ToJsonString())
                          (plain.ToJsonString())
                          "the typed result renders as confirmation"

                      Expect.stringContains (body.ToJsonString()) confirmation "confirmation is sent to the model"

          testCase "Responses settings select model and effort, and tools are strict when eligible"
          <| fun () ->
              let model =
                  RequestModel.resolve
                      (configuration ProviderKind.OpenAi "http://provider.invalid")
                      { settings "other-model" with
                          effort = Some "high" }
                      fixtureScope

              let body =
                  ResponsesDialect.render model noImages (request "other-model" [ user "hi" ])
                  |> parseRendered

              Expect.equal (str (at "model" body)) "other-model" "settings model"
              Expect.equal (str (at "reasoning.effort" body)) "high" "settings effort"
              Expect.equal ((body["max_output_tokens"] |> nonNull).ToJsonString()) "1000" "output limit"
              Expect.isTrue ((nonNull (at "tools.0.strict" body)).GetValue<bool>()) "eligible schema is strict"
              Expect.equal ((str (at "prompt_cache_key" body)).Length) 64 "cache key fits the API limit"

          testCase "ChatGPT plan requests use namespaced tools as developer input"
          <| fun () ->
              let model = resolved ProviderKind.ChatGpt "fixture-model"

              let turn =
                  { emptyTurn "fixture-model" with
                      calls =
                          [ { id = "a"
                              name = "sum"
                              arguments = "{}" } ] }

              let body =
                  ResponsesDialect.render
                      model
                      noImages
                      (request "fixture-model" [ user "hi"; MessageBody.Assistant turn ])
                  |> parseRendered

              let input = (nonNull body["input"]).AsArray()
              Expect.equal (str (at "0.type" input)) "additional_tools" "tools are a developer input item"
              Expect.equal (str (at "1.role" input)) "developer" "instructions follow"
              Expect.equal (str (at "3.namespace" input)) "functions" "calls use the functions namespace"
              Expect.isNull (at "tools" body) "no top-level tools"
              Expect.isNull (at "max_output_tokens" body) "no output limit field"

          testCase "Responses replays native items only for the same provider and model"
          <| fun () ->
              let model = resolved ProviderKind.OpenAi "fixture-model"
              let turn = (ResponsesDialect.decode model "" (element responsesTurn) |> decoded)
              Expect.isSome turn.native "native items are retained"

              let same =
                  ResponsesDialect.render model noImages (continuation "fixture-model" turn)
                  |> parseRendered

              let sameInput = (nonNull same["input"]).AsArray()
              Expect.equal (str (at "2.type" sameInput)) "reasoning" "reasoning replays"
              Expect.equal (str (at "2.encrypted_content" sameInput)) "cipher" "encrypted content replays"
              Expect.equal (str (at "3.id" sameInput)) "msg_1" "message identity replays"
              Expect.equal (str (at "4.call_id" sameInput)) "call_1" "call replays"

              let other = resolved ProviderKind.OpenAi "other-model"

              let changed =
                  ResponsesDialect.render other noImages (continuation "other-model" turn)
                  |> parseRendered

              let changedInput = (nonNull changed["input"]).AsArray()

              Expect.isFalse
                  (changedInput
                   |> Seq.exists (fun item ->
                       at "type" (nonNull item)
                       |> Option.ofObj
                       |> Option.exists (fun t -> str t = "reasoning")))
                  "another model receives no reasoning"

              Expect.equal (str (at "2.role" changedInput)) "assistant" "neutral assistant text"
              Expect.equal (str (at "2.content" changedInput)) "Checking" "neutral text"
              Expect.equal (str (at "3.call_id" changedInput)) "call_1" "neutral call"

              let subscription = resolved ProviderKind.ChatGpt "fixture-model"

              let otherKind =
                  ResponsesDialect.render subscription noImages (continuation "fixture-model" turn)
                  |> parseRendered

              Expect.isFalse
                  ((nonNull otherKind["input"]).AsArray()
                   |> Seq.exists (fun item ->
                       at "type" (nonNull item)
                       |> Option.ofObj
                       |> Option.exists (fun t -> str t = "reasoning")))
                  "another provider kind receives no native items"

          testCase "Messages marks only the last declared tool for caching"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"
              let baseRequest = request "fixture-model" [ user "calculate" ]

              let render tools =
                  MessagesDialect.render model noImages { baseRequest with tools = tools }
                  |> parseRendered

              Expect.isNull (at "tools" (render [])) "no tools or breakpoint for an empty declaration"

              let body = render [ sumTool; { sumTool with name = "other" } ]
              Expect.equal (breakpointCount body) 3 "one tool, one system block and one message block"
              Expect.isNull (at "tools.0.cache_control" body) "earlier declaration remains unmarked"
              Expect.equal (str (at "tools.1.cache_control.type" body)) "ephemeral" "last tool breakpoint"
              Expect.equal (str (at "system.0.cache_control.type" body)) "ephemeral" "system breakpoint remains"

              Expect.equal
                  (str (at "messages.0.content.0.cache_control.type" body))
                  "ephemeral"
                  "last cacheable message remains"

          testCase "Messages merges results with following input and replays signed thinking for the same model"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"
              let turn = (MessagesDialect.decode model (element messagesTurn) |> decoded)

              let continued =
                  request
                      "fixture-model"
                      [ user "calculate"
                        MessageBody.Assistant turn
                        MessageBody.Result("call_1", TaskReply.Finished(Outcome.Denied "not allowed"))
                        MessageBody.Input(Source.Task(TaskId "t2"), [ Part.Text "finished" ]) ]

              let body = MessagesDialect.render model noImages continued |> parseRendered
              let messages = (nonNull body["messages"]).AsArray()
              Expect.equal messages.Count 3 "user, assistant, user"
              let assistant = (nonNull (at "1.content" messages)).AsArray()
              Expect.equal (str (at "0.type" assistant)) "thinking" "thinking replays"
              Expect.equal (str (at "0.signature" assistant)) "signed" "signature replays"
              let last = (nonNull (at "2.content" messages)).AsArray()
              Expect.equal (str (at "0.type" last)) "tool_result" "result first"
              Expect.isTrue ((nonNull (at "0.is_error" last)).GetValue<bool>()) "denial is an error result"
              Expect.equal (str (at "0.content.0.text" last)) "Denied: not allowed" "denial text"
              Expect.stringStarts (str (at "1.text" last)) "Source: task:t2" "task provenance follows"
              Expect.equal (breakpointCount body) 4 "one tool, one system block and two message groups"
              Expect.isNotNull (at "2.cache_control" assistant) "last cacheable block of the previous group"
              Expect.isNotNull (at "1.cache_control" last) "last block is a cache breakpoint"
              Expect.isNotNull (at "system.0.cache_control" body) "system is a cache breakpoint"

              let other = resolved ProviderKind.Anthropic "other-model"
              let changed = MessagesDialect.render other noImages continued |> parseRendered
              let neutral = (nonNull (at "messages.1.content" changed)).AsArray()
              Expect.equal (str (at "0.type" neutral)) "text" "another model receives no thinking"
              Expect.equal (str (at "1.type" neutral)) "tool_use" "neutral call"
              Expect.equal (((at "1.input" neutral) |> nonNull).ToJsonString()) """{"value":1}""" "call input"

          testCase "Messages skips a thinking-only group when placing the two message breakpoints"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"

              let thinking =
                  """{"content":[{"type":"thinking","thinking":"brief","signature":"signed","cache_control":{"type":"ephemeral"}},{"type":"redacted_thinking","data":"opaque"},{"type":"text","text":""}],"stop_reason":"end_turn"}"""
                  |> element
                  |> MessagesDialect.decode model
                  |> decoded

              let body =
                  request "fixture-model" [ user "first"; user "second"; MessageBody.Assistant thinking; user "last" ]
                  |> MessagesDialect.render model noImages
                  |> parseRendered

              Expect.equal (breakpointCount body) 4 "all four slots are used"
              Expect.equal (str (at "messages.1.content.0.type" body)) "thinking" "signed thinking is replayed"

              Expect.equal
                  (str (at "messages.1.content.1.type" body))
                  "redacted_thinking"
                  "redacted thinking is replayed"

              Expect.equal ((nonNull (at "messages.1.content" body)).AsArray().Count) 2 "empty text was dropped"
              Expect.isNotNull (at "messages.0.content.1.cache_control" body) "last cacheable block before thinking"
              Expect.isNotNull (at "messages.2.content.0.cache_control" body) "last user block"

          testCase "Messages starts a trimmed compaction request with a user message and keeps tool pairs"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"
              let turn = MessagesDialect.decode model (element messagesTurn) |> decoded

              let result =
                  MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned [ Part.Text "result" ]))

              let original =
                  request
                      "fixture-model"
                      [ user "previous question"
                        MessageBody.Assistant turn
                        result
                        MessageBody.Assistant turn
                        result
                        user "new question" ]

              let trimmed =
                  { original with
                      messages =
                          Context.trimForCompaction original.messages
                          |> Option.defaultWith (fun () -> failtest "Expected a shorter compaction request.") }

              let rendered = MessagesDialect.render model noImages trimmed |> parseRendered
              Expect.equal (str (at "messages.0.role" rendered)) "user" "the Messages API receives a user first"
              Expect.equal (str (at "messages.1.role" rendered)) "assistant" "the retained turn follows"

              Expect.equal
                  (str (at "messages.2.content.0.type" rendered))
                  "tool_result"
                  "the retained result stays paired"

              Expect.equal
                  (str (at "messages.2.content.0.tool_use_id" rendered))
                  "call_1"
                  "the result keeps its call ID"

          testCase "Chat Completions sends only the standard effort field"
          <| fun () ->
              let config =
                  { configuration ProviderKind.OpenAiCompat "http://provider.invalid" with
                      reasoningEffort = Some "high" }

              for effort in [ None; Some "none"; Some "high" ] do
                  let request = request "fixture-model" [ user "hi" ]

                  let request =
                      { request with
                          settings =
                              { request.settings with
                                  effort = effort } }

                  let model = RequestModel.resolve config request.settings fixtureScope
                  let body = ChatDialect.render model noImages request |> parseRendered

                  Expect.equal (at "reasoning_effort" body |> Option.ofObj |> Option.map str) effort "Session effort"
                  Expect.isNull (at "thinking" body) "no vendor-specific toggle"
                  Expect.isNull (at "parallel_tool_calls" body) "parallel calls use the endpoint's default"

          testCase "Chat Completions replays provider reasoning only for the matching model"
          <| fun () ->
              let model = resolved ProviderKind.OpenAiCompat "fixture-model"
              let turn = (ChatDialect.decode model (element chatTurn) |> decoded)

              let body =
                  ChatDialect.render model noImages (continuation "fixture-model" turn)
                  |> parseRendered

              let messages = (nonNull body["messages"]).AsArray()
              Expect.equal (str (at "0.role" messages)) "system" "system instructions"
              Expect.equal (str (at "2.reasoning_content" messages)) "marker-thought" "reasoning replays"
              Expect.equal (str (at "2.tool_calls.0.id" messages)) "call_1" "call identity"
              Expect.equal (str (at "3.role" messages)) "tool" "tool result"
              Expect.isNotNull (at "max_tokens" body) "standard output field"

              let other = resolved ProviderKind.OpenAiCompat "other-model"

              let changed =
                  ChatDialect.render other noImages (continuation "other-model" turn)
                  |> parseRendered

              Expect.isNull (at "messages.2.reasoning_content" changed) "another model receives no native reasoning"

              let empty =
                  ChatDialect.decode model (element (chatTurn.Replace("marker-thought", "")))
                  |> decoded

              for turn in [ empty; { turn with native = None } ] do
                  let body =
                      ChatDialect.render model noImages (continuation "fixture-model" turn)
                      |> parseRendered

                  Expect.isNull (at "messages.2.reasoning_content" body) "absent and empty native reasoning are omitted"

          testCase "Images load from Session files and follow Chat tool results in one user message"
          <| fun () ->
              let model = resolved ProviderKind.OpenAiCompat "fixture-model"
              let mutable requested = []

              let files (owner: SessionId) (FileRef file) =
                  requested <- (owner, file) :: requested
                  [| 1uy; 2uy; 3uy |]

              let turn =
                  { emptyTurn "fixture-model" with
                      calls =
                          [ { id = "a"
                              name = "view"
                              arguments = "{}" } ] }

              let images =
                  request
                      "fixture-model"
                      [ user "look"
                        MessageBody.Assistant turn
                        MessageBody.Result(
                            "a",
                            TaskReply.Finished(Outcome.Returned [ Part.Image(FileRef "img.png", "image/png") ])
                        )
                        MessageBody.Input(Source.User, [ Part.Image(FileRef "missing.bmp", "image/bmp") ]) ]

              let body =
                  ChatDialect.render model (ImageFiles.load files images) images |> parseRendered

              let messages = (nonNull body["messages"]).AsArray()
              Expect.equal requested [ session, "img.png" ] "the image is read from its Session"
              Expect.equal (str (at "3.role" messages)) "tool" "tool text result"
              Expect.equal (str (at "4.role" messages)) "user" "images follow the results"
              Expect.equal (str (at "4.content.1.type" messages)) "image_url" "image part"
              Expect.stringStarts (str (at "4.content.1.image_url.url" messages)) "data:image/png;base64," "data URL"
              Expect.stringContains (str (at "5.content" messages)) "image/bmp" "unsupported media becomes a note" ]

let private decodingTests =
    testList
        "decoding"
        [ testCase "mistyped Messages stream indices return malformed faults"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"

              let started, _ =
                  MessagesDialect.step
                      model
                      MessagesDialect.initial
                      (element """{"type":"message_start","message":{}}""")
                  |> decoded

              for index in [ "false"; "[]"; "\"0\""; "null"; "{}"; "0.5"; "2147483648" ] do
                  let event =
                      element (
                          $"""{{"type":"content_block_start","index":{index},"content_block":{{"type":"text","text":""}}}}"""
                      )

                  match MessagesDialect.step model started event with
                  | Error failure ->
                      Expect.equal
                          failure.message
                          "Invalid provider response: index must be a 32-bit JSON integer."
                          "the index parser refuses the malformed value"
                  | Ok _ -> failtest "A malformed index must be refused."

          testCase "native scalar replay items fall back to neutral rendering"
          <| fun () ->
              for kind, dialect, render, path in
                  [ ProviderKind.OpenAi, "responses", ResponsesDialect.render, "input.1.content"
                    ProviderKind.Anthropic, "messages", MessagesDialect.render, "messages.0.content.0.text" ] do
                  let model = resolved kind "fixture-model"

                  for data in [ "[42]"; "[false]"; "[null]"; "[[]]"; "[\"scalar\"]"; "[{} , 42]" ] do
                      let native =
                          $"""{{"kind":"{kind.key}","model":"fixture-model","dialect":"{dialect}","scope":"{fixtureScope}","data":{data}}}"""

                      Expect.isNone (Native.decode native) "every replay item must be an object"

                      let turn =
                          { emptyTurn "fixture-model" with
                              parts = [ Part.Text "neutral" ]
                              native = Some native }

                      let body =
                          request "fixture-model" [ MessageBody.Assistant turn ]
                          |> render model noImages
                          |> parseRendered

                      Expect.equal
                          (str (at path body))
                          "neutral"
                          "neutral assistant text survives malformed native data"

          testCase "Responses streams deltas and normalizes usage, calls, reasoning, and native data"
          <| fun () ->
              let model = resolved ProviderKind.OpenAi "fixture-model"

              let turn, deltas =
                  runStream
                      (ResponsesDialect.step model)
                      ResponsesDialect.initial
                      ResponsesDialect.finish
                      [ """{"type":"response.reasoning_summary_text.delta","delta":"bri"}"""
                        """{"type":"response.output_text.delta","delta":"Check"}"""
                        """{"type":"response.completed","response":""" + responsesTurn + "}" ]

              Expect.equal deltas [ true, "bri"; false, "Check" ] "deltas reach the callback"
              Expect.equal turn.parts [ Part.Text "Checking" ] "text"

              Expect.equal
                  turn.calls
                  [ { id = "call_1"
                      name = "sum"
                      arguments = "{\"value\":1}" } ]
                  "calls"

              Expect.equal turn.reasoning (Some "brief") "visible reasoning"
              Expect.equal turn.stop StopReason.ToolUse "tool use"

              Expect.equal
                  turn.usage
                  { input = 20L
                    output = 8L
                    cacheRead = 10L
                    cacheWrite = 0L }
                  "input includes cached tokens"

              let native = Native.decode turn.native.Value |> Option.get
              Expect.equal native.kind "openai" "native names the provider kind"
              Expect.equal native.model "fixture-model" "native names the model"

              match native.data with
              | NativeData.ResponsesItems items -> Expect.equal items.Length 3 "all replayable items"
              | other -> failtestf "unexpected native data %A" other

          testCase "Responses incomplete reasons map to output limit or Other while keeping output"
          <| fun () ->
              let model = resolved ProviderKind.OpenAi "fixture-model"

              let decode reason =
                  ResponsesDialect.decode
                      model
                      ""
                      (element (
                          """{"status":"incomplete","incomplete_details":{"reason":"""
                          + JsonSerializer.Serialize(reason: string)
                          + """},"output":[{"type":"message","content":[{"type":"output_text","text":"partial"}]},{"type":"function_call","call_id":"good","name":"sum","arguments":"{}","status":"completed"},{"type":"function_call","call_id":"bad","name":"sum","arguments":"{","status":"incomplete"}]}"""
                      ))
                  |> decoded

              Expect.equal (decode "max_output_tokens").stop StopReason.OutputLimit "output limit"
              let filtered = decode "content_filter"
              Expect.equal filtered.stop (StopReason.Other "content_filter") "unknown reasons are not approximated"
              Expect.equal (filtered.calls |> List.map _.id) [ "good" ] "complete calls are kept"
              Expect.contains filtered.parts (Part.Text "partial") "text is kept"
              Expect.equal filtered.usage Usage.zero "absent usage is zero"

          testCase "Responses without a terminal event is a malformed stream, not an exception"
          <| fun () ->
              let model = resolved ProviderKind.OpenAi "fixture-model"

              let state =
                  ResponsesDialect.step
                      model
                      ResponsesDialect.initial
                      (element """{"type":"response.output_text.delta","delta":"x"}""")
                  |> decoded
                  |> fst

              match ResponsesDialect.finish state with
              | Error failure -> Expect.equal failure.kind ProviderErrorKind.Other "malformed"
              | Ok turn -> failtestf "unexpected turn %A" turn

          testCase "Messages stream accumulates blocks and counts cached input in total input"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"

              let turn, deltas =
                  runStream
                      (MessagesDialect.step model)
                      MessagesDialect.initial
                      (MessagesDialect.finish model)
                      [ """{"type":"message_start","message":{"id":"m","content":[],"stop_reason":null,"usage":{"input_tokens":5,"cache_read_input_tokens":10,"cache_creation_input_tokens":3,"output_tokens":1}}}"""
                        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}"""
                        """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hm"}}"""
                        """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig"}}"""
                        """{"type":"content_block_stop","index":0}"""
                        """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}"""
                        """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Hi"}}"""
                        """{"type":"content_block_stop","index":1}"""
                        """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"t","name":"sum","input":{}}}"""
                        """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"value\":"}}"""
                        """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"2}"}}"""
                        """{"type":"content_block_stop","index":2}"""
                        """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":9}}"""
                        """{"type":"message_stop"}""" ]

              Expect.equal deltas [ true, "hm"; false, "Hi" ] "deltas"
              Expect.equal turn.reasoning (Some "hm") "thinking is visible reasoning"
              Expect.equal turn.parts [ Part.Text "Hi" ] "text"
              Expect.equal (turn.calls |> List.map _.arguments) [ """{"value":2}""" ] "arguments"
              Expect.stringContains turn.native.Value "sig" "signature is native data"

              Expect.equal
                  turn.usage
                  { input = 18L
                    output = 9L
                    cacheRead = 10L
                    cacheWrite = 3L }
                  "input counts all input tokens"

          testCase "Messages stop reasons keep unknown values as Other"
          <| fun () ->
              Expect.equal (MessagesDialect.stopReason "end_turn") StopReason.Natural "natural"
              Expect.equal (MessagesDialect.stopReason "max_tokens") StopReason.OutputLimit "output limit"

              Expect.equal
                  (MessagesDialect.stopReason "model_context_window_exceeded")
                  StopReason.ContextLimit
                  "context"

              Expect.equal (MessagesDialect.stopReason "refusal") (StopReason.Other "refusal") "refusal"
              Expect.equal (MessagesDialect.stopReason "pause_turn") (StopReason.Other "pause_turn") "pause"
              Expect.equal (MessagesDialect.stopReason "novel") (StopReason.Other "novel") "unknown"

          testCase "Chat Completions streams reasoning and replays it on the assistant message"
          <| fun () ->
              let model = resolved ProviderKind.OpenAiCompat "fixture-model"

              let turn, deltas =
                  runStream
                      (ChatDialect.step model)
                      ChatDialect.initial
                      (ChatDialect.finish model)
                      [ """{"choices":[{"index":0,"delta":{"reasoning_content":"first "}}]}"""
                        """{"choices":[{"index":0,"delta":{"reasoning_content":"thought"}}]}"""
                        """{"choices":[{"index":0,"delta":{"content":"reply"},"finish_reason":"stop"}]}""" ]

              Expect.equal (deltas |> List.filter fst |> List.map snd) [ "first "; "thought" ] "reasoning deltas"
              Expect.equal turn.reasoning (Some "first thought") "stored reasoning"

              Expect.equal
                  (Native.matching model turn.native)
                  (Some(NativeData.ChatReasoning "first thought"))
                  "native reasoning"

              let history =
                  request "fixture-model" [ user "question"; MessageBody.Assistant turn ]

              let body = ChatDialect.render model noImages history |> parseRendered
              Expect.equal (str (at "messages.2.reasoning_content" body)) "first thought" "same model replay"

          testCase "Chat stream settles repeated ids and names without concatenation and tolerates missing indexes"
          <| fun () ->
              let model = resolved ProviderKind.OpenAiCompat "fixture-model"

              let turn, _ =
                  runStream
                      (ChatDialect.step model)
                      ChatDialect.initial
                      (ChatDialect.finish model)
                      [ """{"choices":[{"index":0,"delta":{"content":"Work"}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"a","type":"function","function":{"name":"sum","arguments":"{\"va"}}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"a","type":"function","function":{"name":"sum","arguments":"lue\":1}"}}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"b","function":{"name":"sum","arguments":"{}"}}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":5,"id":"c","function":{"name":"sum","arguments":"{}"}}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":5,"id":"d","function":{"arguments":""}}]}}]}"""
                        """{"choices":[{"index":0,"finish_reason":"surprise","delta":{}}]}"""
                        """{"choices":[],"usage":{"prompt_tokens":30,"completion_tokens":4,"prompt_tokens_details":{"cached_tokens":12}}}""" ]

              Expect.equal
                  turn.calls
                  [ { id = "a"
                      name = "sum"
                      arguments = "{\"value\":1}" }
                    { id = "b"
                      name = "sum"
                      arguments = "{}" } ]
                  "repeated identities settle; a conflicting identity invalidates its call"

              Expect.equal turn.stop (StopReason.Other "surprise") "unknown finish reason"
              Expect.contains turn.parts (Part.Text "Work") "output is kept"
              Expect.equal turn.usage.input 30L "prompt tokens"
              Expect.equal turn.usage.cacheRead 12L "cached tokens"
              Expect.isNone turn.native "OpenAI Chat has no native data"

          testCase "Duplicate and malformed calls are discarded with a visible note"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"

              let turn =
                  MessagesDialect.decode
                      model
                      (element
                          """{"type":"message","content":[{"type":"tool_use","id":"same","name":"sum","input":{"value":1}},{"type":"tool_use","id":"same","name":"sum","input":{"value":2}},{"type":"tool_use","name":"sum","input":{}}],"stop_reason":"tool_use"}""")
                  |> decoded

              Expect.equal (turn.calls |> List.map _.arguments) [ """{"value":1}""" ] "first identity wins"
              Expect.equal turn.parts.Length 2 "each discarded call has a note"

          testCase "Native data from another build, kind, or model is not replayed"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"
              Expect.isNone (Native.matching model (Some "not json")) "unreadable data"
              Expect.isNone (Native.matching model (Some """{"kind":"anthropic","model":"fixture-model"}""")) "no data"

              let encoded =
                  Native.encode model (NativeData.MessagesContent [ element """{"type":"text","text":"x"}""" ])

              let malformed = (parse encoded).AsObject()
              malformed["scope"] <- JsonValue.Create "malformed"
              Expect.isNone (Native.matching model (Some(malformed.ToJsonString()))) "malformed scope"

              Expect.isSome (Native.matching model (Some encoded)) "same kind and model"
              Expect.isNone (Native.matching (resolved ProviderKind.Anthropic "other") (Some encoded)) "other model"

              Expect.isNone
                  (Native.matching (resolved ProviderKind.OpenAiCompat "fixture-model") (Some encoded))
                  "other kind" ]

let private failureTests =
    testList
        "failures"
        [ testCase "HTTP status, codes, and Retry-After classify provider errors"
          <| fun () ->
              let classify (status: int) (headers: (string * string) list) body =
                  use response = new HttpResponseMessage(enum<HttpStatusCode> status)

                  for name, value in headers do
                      response.Headers.TryAddWithoutValidation(name, value) |> ignore

                  ProviderErrors.statusFailure ProviderKind.OpenAiCompat response body
                  |> fst
                  |> Fault.toProviderError false

              let limited = classify 429 [ "Retry-After", "7"; "x-request-id", "req_1" ] "{}"
              Expect.equal limited.kind ProviderErrorKind.RateLimit "429"
              Expect.equal limited.retryAfter (Some(TimeSpan.FromSeconds 7.)) "Retry-After seconds"
              Expect.isFalse limited.started "an HTTP refusal did not start"
              Expect.stringContains limited.message "req_1" "request id"

              let milliseconds = classify 503 [ "retry-after-ms", "1500" ] "upstream"
              Expect.equal milliseconds.kind ProviderErrorKind.Unavailable "503"
              Expect.equal milliseconds.retryAfter (Some(TimeSpan.FromMilliseconds 1500.)) "retry-after-ms"

              Expect.equal
                  (classify 400 [] """{"error":{"code":"context_length_exceeded","message":"too long"}}""").kind
                  ProviderErrorKind.ContextLimit
                  "context limit"

              Expect.equal (classify 413 [] "").kind ProviderErrorKind.ContextLimit "request too large"
              Expect.equal (classify 401 [] "").kind ProviderErrorKind.Authentication "authentication"

              Expect.equal
                  (classify 400 [] """{"error":{"type":"invalid_request_error","message":"bad"}}""").kind
                  ProviderErrorKind.InvalidRequest
                  "invalid"

              Expect.equal
                  (classify
                      429
                      [ "Retry-After", "30" ]
                      """{"error":{"code":"insufficient_quota","message":"no credit"}}""")
                      .kind
                  ProviderErrorKind.Other
                  "quota is not retried"

              let usage =
                  classify
                      429
                      [ "Retry-After", "30" ]
                      """{"error":{"code":"subscription_sharing_usage_limit_exceeded","message":"limit"}}"""

              Expect.isNone usage.retryAfter "a usage limit carries no assumed reset delay"
              Expect.stringContains usage.message "chatgpt.com/settings/usage" "usage guidance"

          testCase "Error request IDs follow dialect precedence and fall back to the body"
          <| fun () ->
              use response = new HttpResponseMessage(HttpStatusCode.BadRequest)
              response.Headers.Add("request-id", "msg_req")
              response.Headers.Add("x-request-id", "openai_req")

              let body =
                  """{"request_id":"body_req","error":{"code":"bad_argument","param":"model","message":"Bad model"}}"""

              let classify kind =
                  let fault, _ = ProviderErrors.statusFailure kind response body
                  Fault.toProviderError false fault

              Expect.stringContains (classify ProviderKind.Anthropic).message "request_id=msg_req" "Messages header"
              Expect.stringContains (classify ProviderKind.ChatGpt).message "request_id=openai_req" "OpenAI header"
              Expect.stringContains (classify ProviderKind.ChatGpt).message "param=model" "parameter"

              response.Headers.Clear()
              Expect.stringContains (classify ProviderKind.ChatGpt).message "request_id=body_req" "error body"

              let malformed, _ =
                  ProviderErrors.statusFailure ProviderKind.OpenAiCompat response """{"error":{}}"""

              Expect.equal malformed.kind ProviderErrorKind.InvalidRequest "HTTP status survives malformed error data"

          testCase "Retry-After dates are relative to the clock"
          <| fun () ->
              let now = DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero)

              let header = Headers.RetryConditionHeaderValue(now.AddSeconds 90.)

              Expect.equal (ProviderErrors.retryAfter now None (Some header)) (Some(TimeSpan.FromSeconds 90.)) "date"

              Expect.equal
                  (ProviderErrors.retryAfter now (Some "250") (Some header))
                  (Some(TimeSpan.FromMilliseconds 250.))
                  "ms first"

              Expect.equal (ProviderErrors.retryAfter now (Some "soon") None) None "unparsable"

              Expect.equal
                  (ProviderErrors.retryAfter now (Some "1e100") (Some header))
                  (Some(TimeSpan.FromSeconds 90.))
                  "out-of-range milliseconds fall back to Retry-After"

          testCase "Stream errors record whether output started"
          <| fun () ->
              let failure =
                  match
                      ProviderErrors.check (
                          element """{"type":"error","error":{"type":"overloaded_error","message":"busy"}}"""
                      )
                  with
                  | Error failure -> failure
                  | Ok() -> failtest "expected a failure"

              let before = Fault.toProviderError false failure
              Expect.equal before.kind ProviderErrorKind.Unavailable "overload"
              Expect.isFalse before.started "nothing generated"
              Expect.isTrue (Fault.toProviderError true failure).started "output was generated"

              let context =
                  Fault.create ProviderErrorKind.ContextLimit "long" |> Fault.toProviderError true

              Expect.isFalse context.started "a context refusal never started"

          testCase "Only failed I/O becomes a transport failure"
          <| fun () ->
              let recognized (error: exn) =
                  match error with
                  | TransportFailure.Recognized failure -> Some failure.kind
                  | _ -> None

              Expect.equal (recognized (IOException "reset")) (Some ProviderErrorKind.Unavailable) "I/O"
              Expect.equal (recognized (InvalidDataException "too large")) (Some ProviderErrorKind.Other) "size"
              Expect.isNone (recognized (InvalidOperationException "bug")) "bugs stay exceptions"

          testCase "Response bounds keep the event limit and scale the total with output tokens"
          <| fun () ->
              Expect.equal (RequestModel.bounds 4096 100L) (4096, 4096 + 100 * 512) "scaled total"
              Expect.equal (RequestModel.bounds 4096 Int64.MaxValue |> snd) Int32.MaxValue "capped total" ]

let private propertyConfig =
    Config.QuickThrowOnFailure.WithMaxTest(100).WithEndSize(20).WithQuietOnSuccess(true)

/// Splits `value` into consecutive chunks at the given cut points.
let private chunks (value: string) (cuts: int list) =
    let points =
        cuts
        |> List.map (fun cut -> (abs cut) % (value.Length + 1))
        |> List.append [ 0; value.Length ]
        |> List.distinct
        |> List.sort

    points |> List.pairwise |> List.map (fun (a, b) -> value.Substring(a, b - a))

let private safeText =
    Gen.elements [ "a"; "b"; "é"; " "; "\""; "\\"; "\n"; "{"; "1" ]
    |> Gen.listOf
    |> Gen.map (String.concat "")

let private argumentsGen =
    Gen.map2
        (fun (number: int) (label: string) -> JsonSerializer.Serialize {| value = number; label = label |})
        (Gen.choose (-1000, 1000))
        safeText

let private propertyTests =
    testList
        "properties"
        [ testCase "Chat decoding does not depend on how text and arguments are chunked"
          <| fun () ->
              let model = resolved ProviderKind.OpenAiCompat "fixture-model"

              let decode (content: string list) (arguments: string list) =
                  let events =
                      [ for piece in content ->
                            JsonSerializer.Serialize
                                {| choices =
                                    [| {| index = 0
                                          delta = {| content = piece |} |} |] |}
                        for piece in arguments ->
                            JsonSerializer.Serialize
                                {| choices =
                                    [| {| index = 0
                                          delta =
                                           {| tool_calls =
                                               [| {| index = 0
                                                     id = "call"
                                                     ``function`` = {| name = "sum"; arguments = piece |} |} |] |} |} |] |}
                        yield """{"choices":[{"index":0,"finish_reason":"tool_calls","delta":{}}]}""" ]

                  runStream (ChatDialect.step model) ChatDialect.initial (ChatDialect.finish model) events
                  |> fst

              Check.One(
                  propertyConfig,
                  Prop.forAll
                      (Gen.zip3 safeText argumentsGen (Gen.listOf (Gen.choose (0, 200))) |> Arb.fromGen)
                      (fun (text, arguments, cuts) ->
                          decode (chunks text cuts) (chunks arguments cuts) = decode [ text ] [ arguments ])
              )

          testCase "Messages decoding does not depend on how text and input JSON are chunked"
          <| fun () ->
              let model = resolved ProviderKind.Anthropic "fixture-model"

              let decode (text: string list) (arguments: string list) =
                  let delta index kind field (piece: string) =
                      $"""{{"type":"content_block_delta","index":%d{index},"delta":{{"type":"%s{kind}","%s{field}":%s{JsonSerializer.Serialize piece}}}}}"""

                  [ """{"type":"message_start","message":{"content":[],"stop_reason":null,"usage":{"input_tokens":1}}}"""
                    """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
                    yield! text |> List.map (delta 0 "text_delta" "text")
                    """{"type":"content_block_stop","index":0}"""
                    """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"t","name":"sum","input":{}}}"""
                    yield! arguments |> List.map (delta 1 "input_json_delta" "partial_json")
                    """{"type":"content_block_stop","index":1}"""
                    """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":2}}"""
                    """{"type":"message_stop"}""" ]
                  |> runStream (MessagesDialect.step model) MessagesDialect.initial (MessagesDialect.finish model)
                  |> fst

              Check.One(
                  propertyConfig,
                  Prop.forAll
                      (Gen.zip3 safeText argumentsGen (Gen.listOf (Gen.choose (0, 200))) |> Arb.fromGen)
                      (fun (text, arguments, cuts) ->
                          let whole = decode [ text ] [ arguments ]

                          decode (chunks text cuts) (chunks arguments cuts) = whole
                          && whole.calls
                             |> List.map (fun call ->
                                 JsonNode.DeepEquals(JsonNode.Parse call.arguments, JsonNode.Parse arguments)) = [ true ])
              )

          testCase "Responses replays exactly the output items it decoded for the same model"
          <| fun () ->
              let model = resolved ProviderKind.OpenAi "fixture-model"

              let outputGen =
                  Gen.zip (Gen.listOf safeText) (Gen.listOf argumentsGen)
                  |> Gen.map (fun (texts, calls) ->
                      [ yield!
                            texts
                            |> List.mapi (fun index text ->
                                JsonSerializer.Serialize
                                    {| ``type`` = "message"
                                       id = $"msg_%d{index}"
                                       role = "assistant"
                                       content =
                                        [| {| ``type`` = "output_text"
                                              text = text |} |] |})
                        yield!
                            calls
                            |> List.mapi (fun index arguments ->
                                JsonSerializer.Serialize
                                    {| ``type`` = "function_call"
                                       id = $"fc_%d{index}"
                                       call_id = $"call_%d{index}"
                                       name = "sum"
                                       arguments = arguments
                                       status = "completed" |}) ])

              Check.One(
                  propertyConfig,
                  Prop.forAll (Arb.fromGen outputGen) (fun items ->
                      let root =
                          element ("""{"status":"completed","output":[""" + String.concat "," items + "]}")

                      let turn = ResponsesDialect.decode model "" root |> decoded

                      let replayed =
                          ResponsesDialect.render
                              model
                              noImages
                              (request "fixture-model" [ MessageBody.Assistant turn ])
                          |> parseRendered
                          |> at "input"
                          |> nonNull
                          |> _.AsArray()
                          |> Seq.skip 1
                          |> Seq.toList

                      replayed.Length = items.Length
                      && List.forall2
                          (fun (item: JsonNode | null) (raw: string) -> JsonNode.DeepEquals(item, JsonNode.Parse raw))
                          replayed
                          items)
              )

          testCase "Messages usage counts all input and keeps cache counts as subsets"
          <| fun () ->
              Check.One(
                  propertyConfig,
                  Prop.forAll
                      (Gen.zip3 (Gen.choose (0, 100000)) (Gen.choose (0, 100000)) (Gen.choose (0, 100000))
                       |> Arb.fromGen)
                      (fun (fresh, read, written) ->
                          let usage =
                              MessagesDialect.usage (
                                  element (
                                      JsonSerializer.Serialize
                                          {| usage =
                                              {| input_tokens = fresh
                                                 cache_read_input_tokens = read
                                                 cache_creation_input_tokens = written |} |}
                                  )
                              )

                          usage.input = int64 (fresh + read + written)
                          && usage.cacheRead + usage.cacheWrite <= usage.input)
              ) ]

// HTTP fixtures --------------------------------------------------------------------------------

let private listen () =
    let listener, endpoint = Fixtures.listenHttp ()
    listener, endpoint.TrimEnd('/')

let private respond (context: HttpListenerContext) status contentType (headers: (string * string) list) (body: string) =
    task {
        context.Response.StatusCode <- status
        context.Response.ContentType <- contentType

        for name, value in headers do
            context.Response.Headers[name] <- value

        let bytes = Encoding.UTF8.GetBytes body
        context.Response.ContentLength64 <- int64 bytes.Length
        do! context.Response.OutputStream.WriteAsync(bytes.AsMemory())
        context.Response.Close()
    }

let private readBody (context: HttpListenerContext) =
    task {
        use reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)
        return! reader.ReadToEndAsync()
    }

let private sse (events: string list) =
    events |> List.map (fun event -> "data: " + event + "\n\n") |> String.concat ""

let private withKey (action: string -> Task<unit>) =
    task {
        let name = "GALATEA_ADAPTER_" + Guid.NewGuid().ToString "N"
        Environment.SetEnvironmentVariable(name, "fixture-key")

        try
            do! action name
        finally
            Environment.SetEnvironmentVariable(name, null)
    }

let private ok (result: Result<AssistantTurn, ProviderError>) =
    match result with
    | Ok turn -> turn
    | Error error -> failtestf "unexpected provider error: %A" error

let private failed (result: Result<AssistantTurn, ProviderError>) =
    match result with
    | Ok turn -> failtestf "unexpected success: %A" turn
    | Error error -> error

let private refreshFailure config refresh : Task<ProviderError> =
    task {
        let scope =
            ProviderScope.createWithSource config noFiles (ChatGptAuth.createSourceWith refresh)

        let! result =
            (scope (settings "fixture-model")).stream
                (request "fixture-model" [ user "a" ])
                (fun _ _ -> ())
                CancellationToken.None

        return failed result
    }

let private withAuthDirectory (action: string -> Task<unit>) =
    task {
        let directory =
            Path.Combine(Path.GetTempPath(), "galatea-adapter-auth-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory(
            directory,
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )
        |> ignore

        try
            do! action directory
        finally
            Directory.Delete(directory, true)
    }

let private httpTests =
    testList
        "http"
        [ testCaseTask "Messages adapter streams through HTTP with its API headers"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.Anthropic endpoint with
                              definition =
                                  { (configuration ProviderKind.Anthropic endpoint).definition with
                                      auth = ProviderAuth.ApiKeyEnv key } }

                      let server =
                          task {
                              let! context = listener.GetContextAsync().WaitAsync deadline.Token
                              Expect.equal context.Request.RawUrl "/messages" "endpoint"
                              Expect.equal context.Request.Headers["x-api-key"] "fixture-key" "API key header"
                              Expect.equal context.Request.Headers["anthropic-version"] "2026-10-21" "API version"
                              let! body = readBody context

                              do!
                                  respond
                                      context
                                      200
                                      "text/event-stream"
                                      []
                                      (sse
                                          [ """{"type":"message_start","message":{"content":[],"stop_reason":null,"usage":{"input_tokens":3,"output_tokens":0}}}"""
                                            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
                                            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"pong"}}"""
                                            """{"type":"content_block_stop","index":0}"""
                                            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}"""
                                            """{"type":"message_stop"}""" ])

                              return body
                          }

                      let scope = ProviderScope.create config noFiles
                      let deltas = ResizeArray<string>()

                      let! result =
                          (scope (settings "fixture-model")).stream
                              (request "fixture-model" [ user "ping" ])
                              (fun _ text -> deltas.Add text)
                              deadline.Token

                      let! body = server
                      let turn = ok result
                      Expect.equal turn.parts [ Part.Text "pong" ] "streamed text"
                      Expect.equal (List.ofSeq deltas) [ "pong" ] "delta callback"
                      Expect.equal turn.stop StopReason.Natural "natural stop"
                      Expect.equal (str (at "model" (parse body))) "fixture-model" "settings model"
                  })

          testCaseTask "Responses posts full local history through HTTP SSE"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.OpenAi endpoint with
                              definition =
                                  { (configuration ProviderKind.OpenAi endpoint).definition with
                                      auth = ProviderAuth.ApiKeyEnv key } }

                      let server =
                          task {
                              for expected in [ [ "first" ]; [ "first"; "second" ] ] do
                                  let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                  Expect.equal context.Request.HttpMethod "POST" "Responses starts with a POST"
                                  Expect.equal context.Request.RawUrl "/responses" "Responses endpoint"
                                  Expect.equal context.Request.Headers["Accept"] "text/event-stream" "SSE requested"

                                  Expect.equal
                                      context.Request.Headers["Authorization"]
                                      "Bearer fixture-key"
                                      "API-key authentication"

                                  let! body = readBody context
                                  let body = parse body
                                  Expect.isTrue ((nonNull body["stream"]).GetValue<bool>()) "stream is enabled"
                                  Expect.isNull body["previous_response_id"] "history is local"

                                  let input = (nonNull body["input"]).AsArray()

                                  Expect.equal (str (at "0.role" input)) "developer" "instructions come first"

                                  let userHistory =
                                      input
                                      |> Seq.choose (fun item ->
                                          let item = nonNull item

                                          if str (at "role" item) = "user" then
                                              Some(str (at "content" item))
                                          else
                                              None)
                                      |> List.ofSeq

                                  Expect.equal userHistory expected "full user history is sent"

                                  do!
                                      respond
                                          context
                                          200
                                          "text/event-stream"
                                          []
                                          (sse
                                              [ """{"type":"response.completed","response":{"status":"completed","output":[]}}""" ])
                          }

                      let scope = ProviderScope.create config noFiles
                      let adapter = scope (settings "fixture-model")

                      for history in [ [ user "first" ]; [ user "first"; user "second" ] ] do
                          let! result = adapter.stream (request "fixture-model" history) (fun _ _ -> ()) deadline.Token
                          Expect.equal (ok result).stop StopReason.Natural "SSE response completes"

                      do! server
                  })

          testCaseTask "HTTP refusals and mid-stream errors carry started and retry-after"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.OpenAiCompat endpoint with
                              definition =
                                  { (configuration ProviderKind.OpenAiCompat endpoint).definition with
                                      auth = ProviderAuth.ApiKeyEnv key } }

                      let server =
                          task {
                              let! first = listener.GetContextAsync().WaitAsync deadline.Token
                              let! _ = readBody first

                              do!
                                  respond
                                      first
                                      429
                                      "application/json"
                                      [ "Retry-After", "3" ]
                                      """{"error":{"type":"rate_limit_error","message":"slow down"}}"""

                              let! second = listener.GetContextAsync().WaitAsync deadline.Token
                              let! _ = readBody second

                              do!
                                  respond
                                      second
                                      200
                                      "text/event-stream"
                                      [ "x-request-id", "stream_header" ]
                                      (sse
                                          [ """{"choices":[{"index":0,"delta":{"content":"par"}}]}"""
                                            """{"error":{"type":"server_error","message":"boom"}}""" ])

                              let! third = listener.GetContextAsync().WaitAsync deadline.Token
                              let! _ = readBody third

                              do!
                                  respond
                                      third
                                      200
                                      "text/event-stream"
                                      [ "x-request-id", "stream_header"; "retry-after-ms", "1250" ]
                                      (sse
                                          [ """{"request_id":"stream_event","error":{"type":"server_error","message":"busy"}}""" ])
                          }

                      let scope = ProviderScope.create config noFiles
                      let adapter = scope (settings "fixture-model")

                      let! refused =
                          adapter.stream (request "fixture-model" [ user "a" ]) (fun _ _ -> ()) deadline.Token

                      let refused = failed refused
                      Expect.equal refused.kind ProviderErrorKind.RateLimit "rate limit"
                      Expect.isFalse refused.started "refusal did not start"
                      Expect.equal refused.retryAfter (Some(TimeSpan.FromSeconds 3.)) "retry-after"

                      let! broken =
                          adapter.stream (request "fixture-model" [ user "b" ]) (fun _ _ -> ()) deadline.Token

                      let broken = failed broken
                      Expect.equal broken.kind ProviderErrorKind.Unavailable "server error"
                      Expect.isTrue broken.started "output had started"

                      Expect.stringContains
                          broken.message
                          "request_id=stream_header"
                          "stream uses HTTP header as fallback"

                      let! eventError =
                          adapter.stream (request "fixture-model" [ user "c" ]) (fun _ _ -> ()) deadline.Token

                      let eventError = failed eventError

                      Expect.stringContains
                          eventError.message
                          "request_id=stream_event"
                          "stream event takes precedence"

                      Expect.equal eventError.retryAfter (Some(TimeSpan.FromMilliseconds 1250.)) "stream retry delay"
                      Expect.isFalse eventError.started "explicit refusal before output"
                      do! server
                  })

          testCaseTask "Missing credentials refuse before any request"
          <| fun () ->
              task {
                  let scope =
                      ProviderScope.create (configuration ProviderKind.OpenAi "http://127.0.0.1:9") noFiles

                  let! result =
                      (scope (settings "fixture-model")).stream
                          (request "fixture-model" [ user "a" ])
                          (fun _ _ -> ())
                          CancellationToken.None

                  let error = failed result
                  Expect.equal error.kind ProviderErrorKind.Authentication "authentication"
                  Expect.isFalse error.started "not started"
                  Expect.stringContains error.message "GALATEA_ADAPTER_TEST_UNSET" "names the variable"
              }

          testCaseTask "Each SSE event is bounded while the total scales with output tokens"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.OpenAiCompat endpoint with
                              definition =
                                  { (configuration ProviderKind.OpenAiCompat endpoint).definition with
                                      auth = ProviderAuth.ApiKeyEnv key }
                              maxResponseBytes = 2048
                              maxOutputTokens = 100L }

                      let chunk = String('x', 100)

                      let many =
                          [ for _ in 1..60 do
                                """{"choices":[{"index":0,"delta":{"content":""" + "\"" + chunk + "\"}}]}"
                            """{"choices":[{"index":0,"finish_reason":"stop","delta":{}}]}""" ]

                      let large =
                          [ """{"choices":[{"index":0,"delta":{"content":"""
                            + "\""
                            + String('y', 3000)
                            + "\"}}]}" ]

                      let server =
                          task {
                              for events in [ many; large ] do
                                  let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                  let! _ = readBody context
                                  do! respond context 200 "text/event-stream" [] (sse events)
                          }

                      let scope = ProviderScope.create config noFiles
                      let adapter = scope (settings "fixture-model")
                      let! first = adapter.stream (request "fixture-model" [ user "a" ]) (fun _ _ -> ()) deadline.Token
                      let turn = ok first

                      Expect.equal
                          (Seq.length (
                              match turn.parts with
                              | [ Part.Text value ] -> value
                              | _ -> ""
                          ))
                          6000
                          "a stream larger than one event limit completes"

                      let! second =
                          adapter.stream (request "fixture-model" [ user "b" ]) (fun _ _ -> ()) deadline.Token

                      let error = failed second
                      Expect.equal error.kind ProviderErrorKind.Other "oversized event"
                      Expect.stringContains error.message "2048" "names the event limit"
                      do! server
                  })

          testCaseTask "ChatGPT refresh clears its marker when the outcome is known"
          <| fun () ->
              withAuthDirectory (fun directory ->
                  task {
                      let path = Path.Combine(directory, "account.json")
                      let marker = path + ".refreshing"

                      let registration: ChatGptOAuth.Registration =
                          { clientId = "oaiapp_fixture"
                            subject = "fixture-user"
                            email = None
                            tokens =
                              Some
                                  { accessToken = "expired"
                                    refreshToken = Some "refresh"
                                    idToken = "id"
                                    expiresAt = DateTimeOffset.UtcNow.AddMinutes -5.
                                    scopes = [ ChatGptOAuth.permission ] } }

                      let config =
                          { configuration ProviderKind.ChatGpt "http://127.0.0.1:9" with
                              definition =
                                  { (configuration ProviderKind.ChatGpt "http://127.0.0.1:9").definition with
                                      auth = ProviderAuth.ChatGptAuthFile path } }

                      ChatGptCredentials.write path registration

                      let! notSent =
                          refreshFailure config (fun _ _ _ ->
                              Task.FromResult(
                                  ChatGptAuth.NotSent(ProviderErrors.notSentError (HttpRequestException "offline"))
                              ))

                      Expect.equal notSent.kind ProviderErrorKind.Unavailable "unsent refresh is transient"
                      Expect.isFalse notSent.started "not started"
                      Expect.isFalse (File.Exists marker) "an unsent refresh leaves no marker"

                      let! rejected =
                          refreshFailure config (fun _ _ _ ->
                              Task.FromResult(
                                  ChatGptAuth.Rejected(
                                      { kind = ProviderErrorKind.Authentication
                                        message = "refused"
                                        started = false
                                        retryAfter = None },
                                      Some "invalid_grant"
                                  )
                              ))

                      Expect.equal rejected.kind ProviderErrorKind.Authentication "revoked grant"
                      Expect.isFalse (File.Exists marker) "a rejected refresh leaves no marker"

                      Expect.isNone
                          (ChatGptCredentials.read path
                           |> Option.bind (fun (saved: ChatGptOAuth.Registration) -> saved.tokens))
                          "revoked tokens are cleared"

                      ChatGptCredentials.write path registration
                      ChatGptCredentials.writeText marker "uncertain"

                      let! blocked =
                          refreshFailure config (fun _ _ _ ->
                              Task.FromException<ChatGptAuth.RefreshResult>(
                                  InvalidOperationException "an uncertain refresh must not be repeated"
                              ))

                      Expect.equal blocked.kind ProviderErrorKind.Authentication "uncertain refresh"
                      Expect.stringContains blocked.message "galatea auth login" "recovery guidance"
                  }) ]

let private credentialRegressionTests =
    testList
        "credential refusals/unit"
        [ testCaseTask "ModelAdapter returns provider credential failures instead of throwing"
          <| fun () ->
              task {
                  let config =
                      { configuration ProviderKind.ChatGpt "https://example.test" with
                          definition =
                              { (configuration ProviderKind.ChatGpt "https://example.test").definition with
                                  auth = ProviderAuth.ChatGptAuthFile "/tmp/fixture.json" } }

                  let scope =
                      ProviderScope.createWithSource config noFiles (fun _ ->
                          raise (ProviderErrors.local "unsafe credentials"))

                  let! result =
                      (scope (settings "fixture")).stream (request "fixture" []) (fun _ _ -> ()) CancellationToken.None

                  match result with
                  | Error error ->
                      Expect.equal error.kind ProviderErrorKind.Authentication "expected provider error"
                      Expect.isFalse error.started "no generation started"
                  | Ok _ -> failtest "invalid credentials were accepted"
              }
          testCaseTask "invalid authorization headers return authentication errors before sending"
          <| fun () ->
              task {
                  for headers in
                      [ [ "Authorization", "Bearer bad\nvalue" ]
                        [ "bad:name", "value" ]
                        [ "Authorization", "Bearer é" ] ] do
                      let config =
                          { configuration ProviderKind.ChatGpt "https://example.test" with
                              definition =
                                  { (configuration ProviderKind.ChatGpt "https://example.test").definition with
                                      auth = ProviderAuth.ChatGptAuthFile "/tmp/fixture.json" } }

                      let source: ChatGptAuth.Source =
                          { clientId = "client"
                            subject = "account"
                            authorize = fun _ -> Task.FromResult(Ok headers) }

                      let scope = ProviderScope.createWithSource config noFiles (fun _ -> Ok(Some source))

                      let! result =
                          (scope (settings "fixture")).stream
                              (request "fixture" [])
                              (fun _ _ -> ())
                              CancellationToken.None

                      match result with
                      | Error error -> Expect.equal error.kind ProviderErrorKind.Authentication "invalid header refusal"
                      | Ok _ -> failtest "invalid header was accepted"
              } ]

type private DeadlineClock() =
    inherit TimeProvider()

    let timers =
        System.Threading.Channels.Channel.CreateUnbounded<TimeSpan * (unit -> bool)>()

    member _.Next() =
        timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds 5.)

    override _.CreateTimer(callback, state, due, _) =
        let mutable stopped = 0

        let stop () = Interlocked.Exchange(&stopped, 1) = 0

        let expire () =
            if stop () then
                callback.Invoke state
                true
            else
                false

        timers.Writer.TryWrite(due, expire) |> ignore

        { new ITimer with
            member _.Change(_, _) = false
          interface IDisposable with
              member _.Dispose() = stop () |> ignore
          interface IAsyncDisposable with
              member _.DisposeAsync() =
                  stop () |> ignore
                  ValueTask() }

let private deadlineClient (send: CancellationToken -> Task<HttpResponseMessage>) =
    new HttpClient(
        { new HttpMessageHandler() with
            override _.SendAsync(_, cancellation) = send cancellation },
        true
    )

let private testAdapter client clock key =
    let config = configuration ProviderKind.OpenAi "http://provider.invalid"

    let config =
        { config with
            definition =
                { config.definition with
                    auth = ProviderAuth.ApiKeyEnv key } }

    ProviderScope.createWithTransport
        (ProviderHttpStream.readWith
            client
            clock
            ProviderHttpStream.responseHeadersTimeout
            ProviderHttpStream.bodyInactivityTimeout)
        config
        noFiles
        (RegistrationSources ChatGptAuth.createSource)
        (settings "fixture-model")

let private testResponse status (stream: Stream) =
    let content = new StreamContent(stream)
    content.Headers.ContentType <- Headers.MediaTypeHeaderValue("text/event-stream")
    new HttpResponseMessage(status, Content = content)

let private chunkStream (read: CancellationToken -> Task<string>) =
    { new MemoryStream() with
        override _.ReadAsync(buffer: Memory<byte>, cancellation: CancellationToken) =
            ValueTask<int>(
                task {
                    let! chunk = read cancellation
                    let bytes = Encoding.UTF8.GetBytes chunk
                    bytes.AsMemory().CopyTo buffer
                    return bytes.Length
                }
            ) }

let private stalledRead cancellation =
    task {
        do! Task.Delay(Timeout.Infinite, cancellation)
        return ""
    }

let private deadlineTests =
    testList
        "provider deadlines"
        [ testCaseTask "stalling response headers are unavailable before the request starts"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let clock = DeadlineClock()

                      use client =
                          deadlineClient (fun token ->
                              task {
                                  let! _ = stalledRead token
                                  return new HttpResponseMessage()
                              })

                      let running =
                          (testAdapter client clock key).stream
                              (request "fixture-model" [])
                              (fun _ _ -> ())
                              CancellationToken.None

                      let! due, expire = clock.Next()
                      Expect.equal due (TimeSpan.FromSeconds 120.) "headers deadline"
                      Expect.isTrue (expire ()) "the pending headers deadline expired"
                      let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                      let error = failed result
                      Expect.equal error.kind ProviderErrorKind.Unavailable "header timeout is unavailable"
                      Expect.isFalse error.started "header timeout can be retried"
                  })

          testCaseTask "a mid-SSE deadline yields a failure notice and releases the host step"
          <| fun () ->
              withKey (fun key ->
                  Fixtures.withDirectory "mid-sse-deadline" (fun directory ->
                      task {
                          let clock = DeadlineClock()

                          let chunks =
                              Queue<string>([ sse [ """{"type":"response.output_text.delta","delta":"started"}""" ] ])

                          use stream =
                              chunkStream (fun token ->
                                  if chunks.Count > 0 then
                                      Task.FromResult(chunks.Dequeue())
                                  else
                                      stalledRead token)

                          use client =
                              deadlineClient (fun _ -> Task.FromResult(testResponse HttpStatusCode.OK stream))

                          let adapter = testAdapter client clock key
                          use store = Store.Open directory
                          use host = new Host(store, HostConfig.defaults (fun _ -> adapter) [])

                          let root =
                              host.CreateSession(settings "fixture-model") |> Result.defaultWith failtest

                          host.Send(root.id, [ Part.Text "go" ]) |> Result.defaultWith failtest |> ignore
                          let! _, _ = clock.Next()
                          let! _, _ = clock.Next()
                          let! _, _ = clock.Next()
                          let! due, expire = clock.Next()
                          Expect.equal due (TimeSpan.FromSeconds 60.) "body inactivity deadline"
                          Expect.isTrue (expire ()) "the pending SSE read timed out"

                          let! idle = host.WhenIdle(TimeSpan.FromSeconds 5.)
                          Expect.isTrue idle "host released the step"
                          Expect.isFalse (host.Busy()) "the host is idle"

                          match (store.Head root.id).Value.body with
                          | MessageBody.Notice reason -> Expect.stringContains reason "deadline" "failure notice"
                          | other -> failtestf "Expected failure notice, got %A" other
                      }))

          testCaseTask "an SSE heartbeat resets the deadline and a terminal event disposes the response"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let clock = DeadlineClock()

                      let heartbeat =
                          TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let terminal =
                          TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                      let reads = Queue<Task<string>>([ heartbeat.Task; terminal.Task ])
                      use stream = chunkStream (fun token -> reads.Dequeue().WaitAsync token)

                      use client =
                          deadlineClient (fun _ -> Task.FromResult(testResponse HttpStatusCode.OK stream))

                      let running =
                          (testAdapter client clock key).stream
                              (request "fixture-model" [])
                              (fun _ _ -> ())
                              CancellationToken.None

                      let! _, _ = clock.Next()
                      let! _, _ = clock.Next()
                      let! _, firstRead = clock.Next()
                      heartbeat.SetResult ": heartbeat\n\n"
                      let! due, nextRead = clock.Next()
                      Expect.equal due (TimeSpan.FromSeconds 60.) "a new timeout for the next read"
                      Expect.isFalse (firstRead ()) "heartbeat completed and disarmed the previous read"

                      terminal.SetResult(
                          sse [ """{"type":"response.completed","response":{"status":"completed","output":[]}}""" ]
                      )

                      let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                      ok result |> ignore
                      Expect.isFalse (nextRead ()) "terminal event disarmed the read"
                      Expect.isFalse stream.CanRead "terminal SSE disposes immediately"
                  })

          testCaseTask "a stalled diagnostic body preserves the 429 status and retry header"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let clock = DeadlineClock()
                      use stream = chunkStream stalledRead

                      use client =
                          deadlineClient (fun _ ->
                              let response = testResponse HttpStatusCode.TooManyRequests stream

                              response.Headers.RetryAfter <-
                                  Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds 7.)

                              Task.FromResult response)

                      let running =
                          (testAdapter client clock key).stream
                              (request "fixture-model" [])
                              (fun _ _ -> ())
                              CancellationToken.None

                      let! _, _ = clock.Next()
                      let! _, _ = clock.Next()
                      let! _, expire = clock.Next()
                      Expect.isTrue (expire ()) "diagnostic stalls"
                      let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                      let error = failed result
                      Expect.equal error.kind ProviderErrorKind.RateLimit "the HTTP status still applies"
                      Expect.equal error.retryAfter (Some(TimeSpan.FromSeconds 7.)) "headers still apply"
                      Expect.isFalse error.started "a diagnostic response did not start generation"
                  })

          testCaseTask "caller cancellation remains cancellation even when a read deadline is armed"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let clock = DeadlineClock()
                      use caller = new CancellationTokenSource()
                      use stream = chunkStream stalledRead

                      use client =
                          deadlineClient (fun _ -> Task.FromResult(testResponse HttpStatusCode.OK stream))

                      let running =
                          (testAdapter client clock key).stream
                              (request "fixture-model" [])
                              (fun _ _ -> ())
                              caller.Token

                      let! _, _ = clock.Next()
                      let! _, _ = clock.Next()
                      let! _, _ = clock.Next()
                      caller.Cancel()

                      try
                          let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                          failtestf "Expected caller cancellation, got %A" result
                      with :? OperationCanceledException as failure ->
                          Expect.equal failure.CancellationToken caller.Token "cancellation belongs to the caller"
                  }) ]

let private scopeTests =
    testCaseTask "native reasoning stays inside the authorized provider and account scope"
    <| fun () ->
        withKey (fun key ->
            task {
                let config kind =
                    let config = configuration kind "https://provider.invalid/Case"

                    let auth =
                        if kind = ProviderKind.ChatGpt then
                            ProviderAuth.ChatGptAuthFile "/tmp/galatea-identity.json"
                        else
                            ProviderAuth.ApiKeyEnv key

                    { config with
                        provider = "shared"
                        definition = { config.definition with auth = auth } }

                let send (config: ProviderConfiguration) account bearer modelRequest =
                    task {
                        let mutable sent = ""

                        let transport _ _ _ (body: JsonObject) (event: JsonElement -> Next) _ =
                            sent <- body.ToJsonString()

                            let raw =
                                match config.kind with
                                | ProviderKind.OpenAi
                                | ProviderKind.ChatGpt ->
                                    """{"type":"response.completed","response":""" + responsesTurn + "}"
                                | ProviderKind.Anthropic -> messagesTurn
                                | ProviderKind.OpenAiCompat -> chatTurn

                            match event (element raw) with
                            | Next.Fail failure -> Task.FromResult(Error failure)
                            | _ -> Task.FromResult(Ok())

                        let sources =
                            RegistrationSources(fun _ ->
                                Ok(
                                    Some
                                        { clientId = "client-id"
                                          subject = account
                                          authorize =
                                            fun _ -> Task.FromResult(Ok [ "Authorization", "Bearer " + bearer ]) }
                                ))

                        let adapter =
                            ProviderScope.createWithTransport
                                transport
                                config
                                noFiles
                                sources
                                (settings "fixture-model")

                        let! response = adapter.stream modelRequest (fun _ _ -> ()) CancellationToken.None
                        return ok response, sent
                    }

                let codes =
                    [ ProviderKind.Anthropic, "signed"
                      ProviderKind.OpenAi, "cipher"
                      ProviderKind.OpenAiCompat, "marker-thought"
                      ProviderKind.ChatGpt, "cipher" ]

                for kind, marker in codes do
                    Environment.SetEnvironmentVariable(key, "fixture-key")
                    let config = config kind
                    let! first, _ = send config "subject" "initial-token" (request "fixture-model" [ user "hello" ])
                    let replay = continuation "fixture-model" first
                    let! _, same = send config "subject" "refreshed-token" replay
                    Expect.stringContains same marker "the same scope replays native data after authorization"

                    let renamed = { config with provider = "renamed" }

                    let moved =
                        { config with
                            definition =
                                { config.definition with
                                    baseUrl = "https://provider.invalid/case" } }

                    let! _, differentName = send renamed "subject" "initial-token" replay
                    let! _, differentUrl = send moved "subject" "initial-token" replay
                    Environment.SetEnvironmentVariable(key, "replacement-key")
                    let! _, differentAccount = send config "other-subject" "other-token" replay

                    let native = (parse first.native.Value).AsObject()
                    native.Remove "scope" |> ignore

                    let legacy =
                        continuation
                            "fixture-model"
                            { first with
                                native = Some(native.ToJsonString()) }

                    Environment.SetEnvironmentVariable(key, "fixture-key")
                    let! _, legacyBody = send config "subject" "initial-token" legacy

                    for body in [ differentName; differentUrl; differentAccount; legacyBody ] do
                        Expect.isFalse (body.Contains marker) "foreign or legacy reasoning is excluded"
                        Expect.stringContains body "Checking" "neutral replay preserves assistant text"

                for fromKind, toKind in
                    [ ProviderKind.OpenAi, ProviderKind.ChatGpt
                      ProviderKind.ChatGpt, ProviderKind.OpenAi ] do
                    let! turn, _ = send (config fromKind) "subject" "token" (request "fixture-model" [])
                    let! _, foreign = send (config toKind) "subject" "token" (continuation "fixture-model" turn)
                    Expect.isFalse (foreign.Contains "cipher") "the same model ID cannot replay across kinds"
            })

let tests =
    testList
        "provider adapters"
        [ credentialRegressionTests
          testList
              "unit"
              [ renderingTests
                decodingTests
                failureTests
                propertyTests
                deadlineTests
                scopeTests ]
          testList "integration" [ httpTests ] ]
