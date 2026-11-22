module Galatea.App.ProviderAdapterTests

open Galatea.App.Common
open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Net.WebSockets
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

let private configuration kind baseUrl : ProviderConfiguration =
    { kind = kind
      model = "fixture-model"
      baseUrl = baseUrl
      auth = ProviderAuth.ApiKeyEnv "GALATEA_ADAPTER_TEST_UNSET"
      maxOutputTokens = 1000L
      contextWindow = 100_000L
      reasoningEffort = None
      maxResponseBytes = 4_194_304 }

let private settings model : Settings =
    { model = model
      effort = None
      directory = "/tmp"
      tools = Set.empty
      mode = PermissionMode.Default }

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

let private resolved kind model =
    RequestModel.resolve (configuration kind "http://provider.invalid") (settings model)

let private noFiles (_: SessionId) (_: FileRef) : byte array = failwith "no files in this fixture"

let private parse (value: string) = JsonNode.Parse value |> nonNull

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

let private deepSeekTurn =
    """{"object":"chat.completion","choices":[{"message":{"content":"Checking","reasoning_content":"marker-thought","tool_calls":[{"id":"call_1","type":"function","function":{"name":"sum","arguments":"{\"value\":1}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8,"prompt_tokens_details":{"cached_tokens":10}}}"""

/// Requests a continuation after the decoded turn: its tool result and a new user input.
let private continuation model (turn: AssistantTurn) =
    request
        model
        [ user "calculate"
          MessageBody.Assistant turn
          MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned [ Part.Text "1" ]))
          user "explain" ]

let private renderingTests =
    testList
        "rendering"
        [ testCase "Responses renders provenance, summaries, notices, saved output, and background results"
          <| fun () ->
              let model = resolved ProviderKind.Responses "fixture-model"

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
                  |> parse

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

          testCase "Responses settings select model and effort, and tools are strict when eligible"
          <| fun () ->
              let model =
                  RequestModel.resolve
                      (configuration ProviderKind.Responses "http://provider.invalid")
                      { settings "other-model" with
                          effort = Some "high" }

              let body =
                  ResponsesDialect.render model noImages (request "other-model" [ user "hi" ])
                  |> parse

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
                  |> parse

              let input = (nonNull body["input"]).AsArray()
              Expect.equal (str (at "0.type" input)) "additional_tools" "tools are a developer input item"
              Expect.equal (str (at "1.role" input)) "developer" "instructions follow"
              Expect.equal (str (at "3.namespace" input)) "functions" "calls use the functions namespace"
              Expect.isNull (at "tools" body) "no top-level tools"
              Expect.isNull (at "max_output_tokens" body) "no output limit field"

          testCase "Responses replays native items only for the same provider and model"
          <| fun () ->
              let model = resolved ProviderKind.Responses "fixture-model"
              let turn = (ResponsesDialect.decode model "" (element responsesTurn) |> decoded)
              Expect.isSome turn.native "native items are retained"

              let same =
                  ResponsesDialect.render model noImages (continuation "fixture-model" turn)
                  |> parse

              let sameInput = (nonNull same["input"]).AsArray()
              Expect.equal (str (at "2.type" sameInput)) "reasoning" "reasoning replays"
              Expect.equal (str (at "2.encrypted_content" sameInput)) "cipher" "encrypted content replays"
              Expect.equal (str (at "3.id" sameInput)) "msg_1" "message identity replays"
              Expect.equal (str (at "4.call_id" sameInput)) "call_1" "call replays"

              let other = resolved ProviderKind.Responses "other-model"

              let changed =
                  ResponsesDialect.render other noImages (continuation "other-model" turn)
                  |> parse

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

              let deepSeek = resolved ProviderKind.DeepSeekResponses "fixture-model"

              let otherKind =
                  ResponsesDialect.render deepSeek noImages (continuation "fixture-model" turn)
                  |> parse

              Expect.isFalse
                  ((nonNull otherKind["input"]).AsArray()
                   |> Seq.exists (fun item ->
                       at "type" (nonNull item)
                       |> Option.ofObj
                       |> Option.exists (fun t -> str t = "reasoning")))
                  "another provider kind receives no native items"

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

              let body = MessagesDialect.render model noImages continued |> parse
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
              Expect.isNotNull (at "1.cache_control" last) "last block is a cache breakpoint"
              Expect.isNotNull (at "system.0.cache_control" body) "system is a cache breakpoint"

              let other = resolved ProviderKind.Anthropic "other-model"
              let changed = MessagesDialect.render other noImages continued |> parse
              let neutral = (nonNull (at "messages.1.content" changed)).AsArray()
              Expect.equal (str (at "0.type" neutral)) "text" "another model receives no thinking"
              Expect.equal (str (at "1.type" neutral)) "tool_use" "neutral call"
              Expect.equal (((at "1.input" neutral) |> nonNull).ToJsonString()) """{"value":1}""" "call input"

          testCase "DeepSeek Chat maps Session effort to its thinking toggle"
          <| fun () ->
              let config =
                  { configuration ProviderKind.DeepSeekChat "http://provider.invalid" with
                      reasoningEffort = Some "high" }

              for effort, expected in [ None, None; Some "none", Some "disabled"; Some "high", Some "enabled" ] do
                  let request = request "deepseek" [ user "hi" ]

                  let request =
                      { request with
                          settings =
                              { request.settings with
                                  effort = effort } }

                  let model = RequestModel.resolve config request.settings
                  let body = ChatDialect.render model noImages request |> parse

                  Expect.isNull (at "reasoning_effort" body) "OpenAI effort is never sent"
                  let thinking = at "thinking.type" body |> Option.ofObj |> Option.map str
                  Expect.equal thinking expected "thinking matches the Session effort"

          testCase "DeepSeek Chat preserves the reasoning field on thinking tool history"
          <| fun () ->
              let model = resolved ProviderKind.DeepSeekChat "fixture-model"
              let turn = (ChatDialect.decode model (element deepSeekTurn) |> decoded)

              let body =
                  ChatDialect.render model noImages (continuation "fixture-model" turn) |> parse

              let messages = (nonNull body["messages"]).AsArray()
              Expect.equal (str (at "0.role" messages)) "system" "system instructions"
              Expect.equal (str (at "2.reasoning_content" messages)) "marker-thought" "reasoning replays"
              Expect.equal (str (at "2.tool_calls.0.id" messages)) "call_1" "call identity"
              Expect.equal (str (at "3.role" messages)) "tool" "tool result"
              Expect.isNotNull (at "max_tokens" body) "DeepSeek output field"

              let other = resolved ProviderKind.DeepSeekChat "other-model"

              let changed =
                  ChatDialect.render other noImages (continuation "other-model" turn) |> parse

              Expect.equal
                  (str (at "messages.2.reasoning_content" changed))
                  "marker-thought"
                  "visible reasoning fallback"

              let empty =
                  ChatDialect.decode model (element (deepSeekTurn.Replace("marker-thought", "")))
                  |> decoded

              Expect.equal
                  (Native.matching model empty.native)
                  (Some(NativeData.ChatReasoning ""))
                  "non-streaming decode preserves empty native reasoning"

              let missing =
                  { turn with
                      native = None
                      reasoning = None }

              let body =
                  ChatDialect.render model noImages (continuation "fixture-model" missing)
                  |> parse

              Expect.equal (str (at "messages.2.reasoning_content" body)) "" "legacy history without reasoning"

              let disabled = { model with effort = Some "none" }

              let body =
                  ChatDialect.render disabled noImages (continuation "fixture-model" missing)
                  |> parse

              Expect.isNull (at "messages.2.reasoning_content" body) "the fallback is only needed with thinking"

              let openAi = resolved ProviderKind.Chat "fixture-model"

              let plain =
                  ChatDialect.render openAi noImages (continuation "fixture-model" turn) |> parse

              Expect.equal (str (at "messages.0.role" plain)) "developer" "OpenAI Chat uses developer instructions"
              Expect.isNull (at "messages.2.reasoning_content" plain) "OpenAI Chat has no reasoning replay"

          testCase "Images load from Session files and follow Chat tool results in one user message"
          <| fun () ->
              let model = resolved ProviderKind.Chat "fixture-model"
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
                  ChatDialect.render model (ImageFiles.load files model images) images |> parse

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
        [ testCase "Responses streams deltas and normalizes usage, calls, reasoning, and native data"
          <| fun () ->
              let model = resolved ProviderKind.Responses "fixture-model"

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
              Expect.equal native.kind "openai-responses" "native names the provider kind"
              Expect.equal native.model "fixture-model" "native names the model"

              match native.data with
              | NativeData.ResponsesItems items -> Expect.equal items.Length 3 "all replayable items"
              | other -> failtestf "unexpected native data %A" other

          testCase "Responses incomplete reasons map to output limit or Other while keeping output"
          <| fun () ->
              let model = resolved ProviderKind.Responses "fixture-model"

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
              let model = resolved ProviderKind.Responses "fixture-model"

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

          testCase "Chat stream settles repeated ids and names without concatenation and tolerates missing indexes"
          <| fun () ->
              let model = resolved ProviderKind.Chat "fixture-model"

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

              Expect.isSome (Native.matching model (Some encoded)) "same kind and model"
              Expect.isNone (Native.matching (resolved ProviderKind.Anthropic "other") (Some encoded)) "other model"
              Expect.isNone (Native.matching (resolved ProviderKind.Chat "fixture-model") (Some encoded)) "other kind" ]

let private failureTests =
    testList
        "failures"
        [ testCase "HTTP status, codes, and Retry-After classify provider errors"
          <| fun () ->
              let classify (status: int) (headers: (string * string) list) body =
                  use response = new HttpResponseMessage(enum<HttpStatusCode> status)

                  for name, value in headers do
                      response.Headers.TryAddWithoutValidation(name, value) |> ignore

                  ProviderErrors.statusFailure ProviderKind.Chat response body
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
                  ProviderErrors.statusFailure ProviderKind.Chat response """{"error":{}}"""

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

          testCase "WebSocket fallback is bounded and reset by a completed response"
          <| fun () ->
              let after outcomes = outcomes |> List.fold Fallback.next 0

              Expect.isFalse
                  (Fallback.httpOnly (after (List.replicate (Fallback.failureLimit - 1) SocketOutcome.Transient)))
                  "below the limit"

              Expect.isTrue
                  (Fallback.httpOnly (after (List.replicate Fallback.failureLimit SocketOutcome.Transient)))
                  "at the limit"

              Expect.equal (after [ SocketOutcome.Transient; SocketOutcome.Completed ]) 0 "completion resets"
              Expect.isTrue (Fallback.httpOnly (after [ SocketOutcome.UpgradeRejected ])) "upgrade rejection"

          testCaseTask "Responses reads many synchronous events across small and empty fragments"
          <| fun () ->
              task {
                  use wire = new MemoryStream()
                  let fragmented = [| 0x01uy; 1uy; byte '{'; 0uy; 0uy; 0x80uy; 1uy; byte '}' |]

                  for _ in 1..12000 do
                      wire.Write(fragmented, 0, fragmented.Length)

                  wire.Position <- 0L
                  use socket = WebSocket.CreateFromStream(wire, false, null, Timeout.InfiniteTimeSpan)
                  let model = resolved ProviderKind.Responses "fixture-model"
                  let mutable events = 0

                  let onEvent (_: JsonElement) =
                      events <- events + 1
                      if events = 12000 then Next.Stop else Next.Continue

                  let reading =
                      ResponsesSocket.readMessages model false onEvent socket CancellationToken.None

                  Expect.isTrue reading.IsCompletedSuccessfully "all fragment reads complete synchronously"
                  let! result = reading
                  Expect.equal (decoded result) ResponsesSocket.Ending.Finished "all events are decoded"
                  Expect.equal events 12000 "all fragmented messages reached the consumer"
              }

          testCaseTask "Responses bounds consecutive empty fragments"
          <| fun () ->
              task {
                  use wire = new MemoryStream()
                  wire.WriteByte 0x01uy
                  wire.WriteByte 0uy

                  for _ in 1..2048 do
                      wire.WriteByte 0uy
                      wire.WriteByte 0uy

                  wire.Position <- 0L
                  use socket = WebSocket.CreateFromStream(wire, false, null, Timeout.InfiniteTimeSpan)
                  let model = resolved ProviderKind.Responses "fixture-model"

                  match!
                      ResponsesSocket.readMessages model false (fun _ -> Next.Stop) socket CancellationToken.None
                  with
                  | Error failure -> Expect.stringContains failure.message "empty Responses fragments" "fragment bound"
                  | Ok _ -> failtest "expected empty fragments to exceed the limit"
              }

          testCase "Response bounds keep the event limit and scale the total with output tokens"
          <| fun () ->
              Expect.equal (RequestModel.bounds 4096 100L) (4096, 4096 + 100 * 512) "scaled total"
              Expect.equal (RequestModel.bounds 4096 Int64.MaxValue |> snd) Int32.MaxValue "capped total"

          testCase "Continuation digests compare JSON values and preserve array order"
          <| fun () ->
              let first = parse """{"number":1.2300e24,"items":["\u00e9",null,1,-0]}"""
              let equivalent = parse """{"items":["é",null,1.0,0],"number":123e22}"""
              let differentOrder = parse """{"items":["é",1,null,0],"number":123e22}"""

              let differentNumber =
                  parse """{"items":["é",null,1,0],"number":123.000000000000000000000001e22}"""

              let digests = Digest.items [| first; equivalent; differentOrder; differentNumber |]
              Expect.equal digests[0] digests[1] "equivalent properties, escapes and numbers"
              Expect.notEqual digests[0] digests[2] "array order is significant"
              Expect.notEqual digests[0] digests[3] "exact numbers are significant"
              Expect.equal digests[0].Length 64 "SHA-256 in hex" ]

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
              let model = resolved ProviderKind.Chat "fixture-model"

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
              let model = resolved ProviderKind.Responses "fixture-model"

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
                          |> parse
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
    use port = new TcpListener(IPAddress.Loopback, 0)
    port.Start()
    let number = (port.LocalEndpoint :?> IPEndPoint).Port
    port.Stop()
    let endpoint = $"http://127.0.0.1:%d{number}"
    let listener = new HttpListener()
    listener.Prefixes.Add(endpoint + "/")
    listener.Start()
    listener, endpoint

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

let private receiveSocket (socket: WebSocket) (token: CancellationToken) =
    task {
        let buffer = Array.zeroCreate<byte> 65536
        use message = new MemoryStream()
        let mutable complete = false

        while not complete do
            let! frame = socket.ReceiveAsync(buffer.AsMemory(), token)

            if frame.MessageType = WebSocketMessageType.Close then
                failtest "unexpected client close"

            message.Write(buffer, 0, frame.Count)
            complete <- frame.EndOfMessage

        return parse (Encoding.UTF8.GetString(message.ToArray()))
    }

let private sendSocket (socket: WebSocket) (value: string) token =
    socket.SendAsync((Encoding.UTF8.GetBytes value).AsMemory(), WebSocketMessageType.Text, true, token).AsTask()

let private ok (result: Result<AssistantTurn, ProviderError>) =
    match result with
    | Ok turn -> turn
    | Error error -> failtestf "unexpected provider error: %A" error

let private failed (result: Result<AssistantTurn, ProviderError>) =
    match result with
    | Ok turn -> failtestf "unexpected success: %A" turn
    | Error error -> error

let private completed id output =
    """{"type":"response.completed","response":{"id":"""
    + JsonSerializer.Serialize(id: string)
    + ""","status":"completed","output":"""
    + output
    + "}}"

let private refreshFailure config refresh : Task<ProviderError> =
    task {
        use scope =
            new ProviderScope(config, noFiles, 0, ChatGptAuth.createSourceWith refresh)

        let! result =
            (scope.Adapter(settings "fixture-model")).stream
                (request "fixture-model" [ user "a" ])
                (fun _ _ -> ())
                CancellationToken.None

        return failed result
    }

let private withAuthDirectory (action: string -> Task<unit>) =
    task {
        let directory =
            Path.Combine(Path.GetTempPath(), "galatea-adapter-auth-" + Guid.NewGuid().ToString "N")

        if OperatingSystem.IsWindows() then
            Directory.CreateDirectory directory |> ignore
        else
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
                              auth = ProviderAuth.ApiKeyEnv key }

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

                      use scope = new ProviderScope(config, noFiles, 0)
                      let deltas = ResizeArray<string>()

                      let! result =
                          (scope.Adapter(settings "fixture-model")).stream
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

          testCaseTask "HTTP refusals and mid-stream errors carry started and retry-after"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.Chat endpoint with
                              auth = ProviderAuth.ApiKeyEnv key }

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

                      use scope = new ProviderScope(config, noFiles, 0)
                      let adapter = scope.Adapter(settings "fixture-model")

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
                  use scope =
                      new ProviderScope(configuration ProviderKind.Responses "http://127.0.0.1:9", noFiles, 0)

                  let! result =
                      (scope.Adapter(settings "fixture-model")).stream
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
                          { configuration ProviderKind.Chat endpoint with
                              auth = ProviderAuth.ApiKeyEnv key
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

                      use scope = new ProviderScope(config, noFiles, 0)
                      let adapter = scope.Adapter(settings "fixture-model")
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
                              auth = ProviderAuth.ChatGptAuthFile path }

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

let private socketTests =
    testList
        "websocket"
        [ testCaseTask "Responses WebSocket sends only the delta after image history and native replay"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.Responses endpoint with
                              auth = ProviderAuth.ApiKeyEnv key }

                      let reasoning =
                          """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","encrypted_content":"cipher","summary":[]}}"""

                      let call =
                          """{"type":"response.output_item.done","output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"sum","arguments":"{\"value\":1}","status":"completed"}}"""

                      let server =
                          task {
                              let! context = listener.GetContextAsync().WaitAsync deadline.Token
                              Expect.isTrue context.Request.IsWebSocketRequest "API-key Responses uses WebSocket"
                              let! accepted = context.AcceptWebSocketAsync(null)
                              use socket = accepted.WebSocket
                              let! first = receiveSocket socket deadline.Token
                              Expect.equal (str (at "type" first)) "response.create" "create message"
                              Expect.isNull (at "stream" first) "WebSocket payload omits stream"
                              Expect.isNull (at "previous_response_id" first) "first request is full"
                              let image = str (at "input.1.content.1.image_url" first)
                              Expect.isGreaterThan image.Length (2 * 1024 * 1024) "full request includes the image"
                              do! sendSocket socket reasoning deadline.Token
                              do! sendSocket socket call deadline.Token

                              do!
                                  sendSocket
                                      socket
                                      """{"type":"response.completed","response":{"id":"resp_1"}}"""
                                      deadline.Token

                              let! second = receiveSocket socket deadline.Token
                              Expect.equal (str (at "previous_response_id" second)) "resp_1" "continuation"
                              let input = (nonNull second["input"]).AsArray()
                              Expect.equal input.Count 2 "only the new items are sent"
                              Expect.equal (str (at "0.type" input)) "function_call_output" "result"
                              Expect.equal (str (at "1.content" input)) "explain" "new input"

                              do!
                                  sendSocket
                                      socket
                                      (completed
                                          "resp_2"
                                          """[{"type":"message","id":"msg_2","content":[{"type":"output_text","text":"done"}]}]""")
                                      deadline.Token

                              let! third = receiveSocket socket deadline.Token

                              Expect.equal
                                  (str (at "previous_response_id" third))
                                  "resp_2"
                                  "equal history can continue"

                              Expect.equal ((nonNull third["input"]).AsArray().Count) 0 "empty delta"
                              do! sendSocket socket (completed "resp_3" "[]") deadline.Token

                              let! rewritten = receiveSocket socket deadline.Token
                              Expect.isNull (at "previous_response_id" rewritten) "rewritten image forces full history"
                              Expect.equal ((nonNull rewritten["input"]).AsArray().Count) 7 "full rewritten input"
                              Expect.notEqual (str (at "input.1.content.1.image_url" rewritten)) image "changed image"
                              do! sendSocket socket (completed "resp_4" "[]") deadline.Token

                              let! changed = receiveSocket socket deadline.Token
                              Expect.isNull (at "previous_response_id" changed) "changed properties force full history"
                              Expect.equal (str (at "reasoning.effort" changed)) "high" "updated effort"

                              Expect.equal
                                  ((nonNull changed["input"]).AsArray().Count)
                                  7
                                  "full input after effort change"

                              do! sendSocket socket (completed "resp_5" "[]") deadline.Token
                          }

                      let file = FileRef "files/example.png"
                      let image = Array.zeroCreate<byte> (2 * 1024 * 1024)
                      use scope = new ProviderScope(config, (fun _ _ -> image), 1)
                      let adapter = scope.Adapter(settings "fixture-model")

                      let firstRequest =
                          request
                              "fixture-model"
                              [ MessageBody.Input(
                                    Source.User,
                                    [ Part.Text "calculate"; Part.Image(file, "image/png") ]
                                ) ]

                      let send (adapter: ModelAdapter) input =
                          adapter.stream input (fun _ _ -> ()) deadline.Token

                      let! first = send adapter firstRequest
                      let turn = ok first

                      let next =
                          { firstRequest with
                              messages =
                                  firstRequest.messages
                                  @ ([ MessageBody.Assistant turn
                                       MessageBody.Result(
                                           "call_1",
                                           TaskReply.Finished(Outcome.Returned [ Part.Text "1" ])
                                       )
                                       user "explain" ]
                                     |> List.map message) }

                      let! second = send adapter next
                      Expect.equal (ok second).parts [ Part.Text "done" ] "continued response"

                      let equal =
                          { next with
                              messages = next.messages @ [ message (MessageBody.Assistant(ok second)) ] }

                      let! third = send adapter equal
                      Expect.isEmpty (ok third).parts "response to empty delta"

                      image[image.Length - 1] <- 1uy
                      let! rewritten = send adapter equal
                      ok rewritten |> ignore

                      let higherEffort =
                          scope.Adapter(
                              { settings "fixture-model" with
                                  effort = Some "high" }
                          )

                      let! changed = send higherEffort equal
                      ok changed |> ignore
                      do! server
                  })

          testCaseTask "A missing response or connection limit reconnects and retries with full history"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.Responses endpoint with
                              auth = ProviderAuth.ApiKeyEnv key }

                      let accept () =
                          task {
                              let! context = listener.GetContextAsync().WaitAsync deadline.Token
                              let! accepted = context.AcceptWebSocketAsync(null)
                              return accepted.WebSocket
                          }

                      let server =
                          task {
                              use! first = accept ()
                              let! initial = receiveSocket first deadline.Token
                              let full = (nonNull initial["input"]).ToJsonString()
                              do! sendSocket first (completed "first" "[]") deadline.Token

                              let reject socket id error =
                                  task {
                                      let! incremental = receiveSocket socket deadline.Token

                                      Expect.equal
                                          (str incremental["previous_response_id"])
                                          id
                                          "continuation before rejection"

                                      Expect.equal ((nonNull incremental["input"]).AsArray().Count) 0 "empty delta"

                                      let event =
                                          """{"type":"error","code":""" + JsonSerializer.Serialize(error: string) + "}"

                                      do! sendSocket socket event deadline.Token
                                  }

                              let verifyFull socket =
                                  task {
                                      let! retry = receiveSocket socket deadline.Token
                                      Expect.isNull retry["previous_response_id"] "retry has no previous ID"

                                      Expect.equal
                                          ((nonNull retry["input"]).ToJsonString())
                                          full
                                          "all original input is sent"
                                  }

                              do! reject first "first" "previous_response_not_found"
                              use! second = accept ()
                              do! verifyFull second
                              do! sendSocket second (completed "second" "[]") deadline.Token
                              do! reject second "second" "websocket_connection_limit_reached"
                              use! third = accept ()
                              do! verifyFull third
                              do! sendSocket third (completed "third" "[]") deadline.Token
                          }

                      use scope = new ProviderScope(config, noFiles, 1)
                      let adapter = scope.Adapter(settings "fixture-model")

                      for _ in 1..3 do
                          let! result =
                              adapter.stream (request "fixture-model" [ user "a" ]) (fun _ _ -> ()) deadline.Token

                          ok result |> ignore

                      do! server
                  })

          testCaseTask "An aborted pooled Responses socket is replaced before sending"
          <| fun () ->
              task {
                  let listener, endpoint = listen ()
                  use listener = listener
                  use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  let sockets = ResizeArray<ClientWebSocket>()

                  use pool =
                      new ResponsesSocket.Pool(
                          1,
                          createSocket =
                              fun () ->
                                  let socket = new ClientWebSocket()
                                  sockets.Add socket
                                  socket
                      )

                  let model =
                      RequestModel.resolve (configuration ProviderKind.Responses endpoint) (settings "fixture-model")

                  let exchange id =
                      task {
                          let! context = listener.GetContextAsync().WaitAsync deadline.Token
                          let! accepted = context.AcceptWebSocketAsync(null)
                          use socket = accepted.WebSocket
                          let! payload = receiveSocket socket deadline.Token
                          do! sendSocket socket (completed id "[]") deadline.Token
                          return payload
                      }

                  let read id =
                      task {
                          let received = exchange id

                          let response =
                              pool.Read(
                                  model,
                                  "session",
                                  [],
                                  ResponsesDialect.prepare model noImages (request "fixture-model" [ user "a" ]),
                                  (fun _ -> Next.Stop),
                                  (fun () -> Some(id, [||])),
                                  deadline.Token
                              )

                          let! payload = received
                          let! result = response
                          decoded result
                          Expect.isNull payload["previous_response_id"] "each connection starts with full input"
                          return payload
                      }

                  let! first = read "first"
                  sockets[0].Abort()
                  let! second = read "second"

                  Expect.isTrue
                      (JsonNode.DeepEquals(first["input"], second["input"]))
                      "the replacement sends full input"

                  Expect.equal sockets.Count 2 "one replacement connection is opened"
              }

          testCaseTask "A reused Responses socket that closes after receiving the request does not replay it"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.Responses endpoint with
                              auth = ProviderAuth.ApiKeyEnv key }

                      let accept () =
                          task {
                              let! context = listener.GetContextAsync().WaitAsync deadline.Token
                              let! accepted = context.AcceptWebSocketAsync(null)
                              return accepted.WebSocket
                          }

                      let server =
                          task {
                              use! first = accept ()
                              let! _ = receiveSocket first deadline.Token
                              do! sendSocket first (completed "first" "[]") deadline.Token
                              let! incremental = receiveSocket first deadline.Token

                              Expect.equal
                                  (str incremental["previous_response_id"])
                                  "first"
                                  "the pooled socket is reused"

                              do! first.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token)

                          }

                      use scope = new ProviderScope(config, noFiles, 1)
                      let adapter = scope.Adapter(settings "fixture-model")

                      let read () =
                          adapter.stream (request "fixture-model" [ user "a" ]) (fun _ _ -> ()) deadline.Token

                      let! first = read ()
                      ok first |> ignore

                      let response = read ()
                      do! server
                      let unexpectedReplay = listener.GetContextAsync()
                      let! finished = Task.WhenAny(response :> Task, unexpectedReplay :> Task).WaitAsync deadline.Token

                      Expect.equal
                          finished
                          (response :> Task)
                          "the failed read returns without opening a new connection"

                      match! response with
                      | Error error ->
                          Expect.equal error.kind ProviderErrorKind.Unavailable "the socket closed mid-response"
                          Expect.isTrue error.started "the submitted request may have started"
                      | Ok _ -> failtest "expected the submitted request to fail"
                  })

          testCaseTask "An upgrade rejection selects HTTP for the Session"
          <| fun () ->
              let verify status =
                  withKey (fun key ->
                      task {
                          let listener, endpoint = listen ()
                          use listener = listener
                          use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                          let config =
                              { configuration ProviderKind.Responses endpoint with
                                  auth = ProviderAuth.ApiKeyEnv key }

                          let reply =
                              sse
                                  [ completed
                                        "resp"
                                        """[{"type":"message","content":[{"type":"output_text","text":"ok"}]}]""" ]

                          let server =
                              task {
                                  let! upgrade = listener.GetContextAsync().WaitAsync deadline.Token
                                  Expect.isTrue upgrade.Request.IsWebSocketRequest "first attempt is WebSocket"
                                  upgrade.Response.StatusCode <- status
                                  upgrade.Response.Close()

                                  for _ in 1..2 do
                                      let! post = listener.GetContextAsync().WaitAsync deadline.Token
                                      Expect.isFalse post.Request.IsWebSocketRequest "HTTP is used"
                                      let! _ = readBody post
                                      do! respond post 200 "text/event-stream" [] reply
                              }

                          use scope = new ProviderScope(config, noFiles, 1)
                          let adapter = scope.Adapter(settings "fixture-model")

                          for text in [ "a"; "b" ] do
                              let! result =
                                  adapter.stream (request "fixture-model" [ user text ]) (fun _ _ -> ()) deadline.Token

                              Expect.equal (ok result).parts [ Part.Text "ok" ] "HTTP response"

                          do! server
                      })

              task {
                  for status in [ 404; 405; 426 ] do
                      do! verify status
              }

          testCaseTask "Disposing the pool during completion retires the leased connection"
          <| fun () ->
              task {
                  let listener, endpoint = listen ()
                  use listener = listener
                  use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  use pool = new ResponsesSocket.Pool(1)

                  let model =
                      RequestModel.resolve (configuration ProviderKind.Responses endpoint) (settings "fixture-model")

                  let server =
                      task {
                          let! context = listener.GetContextAsync().WaitAsync deadline.Token
                          let! accepted = context.AcceptWebSocketAsync(null)
                          use socket = accepted.WebSocket
                          let! _ = receiveSocket socket deadline.Token
                          do! sendSocket socket (completed "last" "[]") deadline.Token
                      }

                  let read continuation =
                      pool.Read(
                          model,
                          "session",
                          [],
                          ResponsesDialect.prepare model noImages (request "fixture-model" [ user "a" ]),
                          (fun _ -> Next.Stop),
                          continuation,
                          deadline.Token
                      )

                  let! result =
                      read (fun () ->
                          (pool :> IDisposable).Dispose()
                          Some("last", [||]))

                  result |> decoded
                  do! server

                  do!
                      Galatea.TestSupport.throwsTask<ObjectDisposedException>
                          (fun () ->
                              task {
                                  let! _ = read (fun () -> None)
                                  return ()
                              })
                          "the completed lease cannot return to the disposed pool"
              }

          testCaseTask "Repeated transient WebSocket failures fall back to HTTP after a bounded count"
          <| fun () ->
              withKey (fun key ->
                  task {
                      let listener, endpoint = listen ()
                      use listener = listener
                      use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                      let config =
                          { configuration ProviderKind.Responses endpoint with
                              auth = ProviderAuth.ApiKeyEnv key }

                      let server =
                          task {
                              for _ in 1 .. Fallback.failureLimit do
                                  let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                  Expect.isTrue context.Request.IsWebSocketRequest "WebSocket is retried"
                                  let! accepted = context.AcceptWebSocketAsync(null)
                                  use socket = accepted.WebSocket
                                  let! _ = receiveSocket socket deadline.Token
                                  socket.Abort()

                              let! post = listener.GetContextAsync().WaitAsync deadline.Token
                              Expect.isFalse post.Request.IsWebSocketRequest "repeated failures select HTTP"
                              let! _ = readBody post

                              do!
                                  respond
                                      post
                                      200
                                      "text/event-stream"
                                      []
                                      (sse
                                          [ completed
                                                "resp"
                                                """[{"type":"message","content":[{"type":"output_text","text":"ok"}]}]""" ])
                          }

                      use scope = new ProviderScope(config, noFiles, 1)
                      let adapter = scope.Adapter(settings "fixture-model")

                      for _ in 1 .. Fallback.failureLimit do
                          let! result =
                              adapter.stream (request "fixture-model" [ user "a" ]) (fun _ _ -> ()) deadline.Token

                          let error = failed result
                          Expect.equal error.kind ProviderErrorKind.Unavailable "transport failure"
                          Expect.isTrue error.started "the socket failed after submitting the request"

                      let! final = adapter.stream (request "fixture-model" [ user "a" ]) (fun _ _ -> ()) deadline.Token
                      Expect.equal (ok final).parts [ Part.Text "ok" ] "HTTP response"
                      do! server
                  }) ]

let private stubTests =
    testList
        "stub"
        [ testCaseTask "The stub echoes a trailing user input"
          <| fun () ->
              task {
                  use scope = new ProviderScope(configuration ProviderKind.Stub "", noFiles, 0)
                  let adapter = scope.Adapter(settings "stub")
                  let deltas = ResizeArray<string>()

                  let! result =
                      adapter.stream
                          (request "stub" [ user "echo" ])
                          (fun _ text -> deltas.Add text)
                          CancellationToken.None

                  let turn = ok result
                  Expect.equal turn.parts [ Part.Text "echo" ] "echo"
                  Expect.equal (List.ofSeq deltas) [ "echo" ] "delta"

                  let! quiet =
                      adapter.stream (request "stub" [ MessageBody.Notice "n" ]) (fun _ _ -> ()) CancellationToken.None

                  Expect.isEmpty (ok quiet).parts "no reply to non-user input"
              } ]

let tests =
    testList
        "provider adapters"
        [ testList "unit" [ renderingTests; decodingTests; failureTests; propertyTests; stubTests ]
          testList "integration" [ httpTests; socketTests ] ]
