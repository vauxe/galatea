module Galatea.App.ProviderEndToEndTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.RuntimeEndToEndSupport


let ``real adapter, fake provider: the model greets back through the actual request/response path`` () =
    withFakeOpenAi [ openAiSay "hello, Kai" ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello, Kai") "should contain"
        Expect.contains (b.usage) ("in=11 out=7") "the server's token usage was reported for status (observability)")

let ``real adapter, fake provider: the model calls a tool natively, then replies with its result`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "wire-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"WIRED"}""" (System.Text.Json.JsonSerializer.Serialize path)
    withFakeOpenAi [ openAiToolCall "fs_write" argsJson; openAiSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [ fsAccess ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "should hold" // the native tool call really ran the fs tool
        Expect.equal (File.ReadAllText path) ("WIRED") "should be equal"
        Expect.contains (b.said) ("wrote it") "should contain") // and the next model call (over the tool result) returned text

let ``real adapter: a transient 503 is retried with backoff, then succeeds`` () =
    // a flaky provider: the first request gets a 503 (overloaded), the next succeeds. The adapter must retry (a transient
    // failure is not "the model is unreachable") and surface the eventual reply, not error on the first blip.
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let count = ref 0
    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                let n = System.Threading.Interlocked.Increment count
                let resp = ctx.Response
                let bytes =
                    if n = 1 then
                        resp.StatusCode <- 503
                        Text.Encoding.UTF8.GetBytes "{\"error\":\"overloaded\"}"
                    else
                        resp.ContentType <- "application/json"
                        Text.Encoding.UTF8.GetBytes(openAiSay "hello after retry")
                resp.OutputStream.Write(bytes, 0, bytes.Length)
                resp.OutputStream.Close()
        with _ -> ()
    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()
    try
        let b = mkHarnessF (openAiModel (prefix.TrimEnd('/'))) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello after retry") "the transient 503 was retried and then succeeded"
        Expect.isTrue (count.Value >= 2) "the request was retried (the server saw at least two attempts)"
    finally
        listener.Stop()

let ``real adapter, fake provider: a reply with only text (no tool call) becomes plain speech`` () =
    withFakeOpenAi [ openAiSay "just talking, no tool" ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) ("just talking, no tool") "should contain" // the assistant text is spoken
        Expect.isFalse (live.state.active) "should not hold")

let ``real adapter, fake provider: Chat SSE accumulates content + tool-call args split across multiple chunks`` () =
    // the central streaming risk: per-index fragment accumulation must NOT reset each chunk. Split the spoken text across
    // two content deltas, and a tool_call's arguments across two chunks (name only in the first) — the assembler must
    // concatenate both correctly.
    let ws = tmp ()
    let path = Path.Combine(ws, "split.txt")
    let argsFull = sprintf """{"path":%s,"content":"SPLIT"}""" (jstr path)
    let mid = argsFull.Length / 2
    let frag1, frag2 = argsFull.Substring(0, mid), argsFull.Substring(mid)
    let stream =
        sse """{"choices":[{"delta":{"content":"multi-"}}]}"""
        + sse """{"choices":[{"delta":{"content":"chunk"}}]}"""
        + sse (sprintf """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"fs_write","arguments":%s}}]}}]}""" (jstr frag1))
        + sse (sprintf """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":%s}}]}}]}""" (jstr frag2))
        + chatDone
    withFakeOpenAi [ stream; openAiSay "done" ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [ fsAccess ws ] ""
        hears b "go" |> ignore
        Expect.contains (b.said) ("multi-chunk") "the content fragments accumulated into the spoken text"
        Expect.isTrue (File.Exists path) "the tool ran — its arguments accumulated across chunks into valid JSON"
        Expect.equal (File.ReadAllText path) ("SPLIT") "the split arguments assembled correctly")

let ``real adapter, fake provider: the Responses API path greets back through the actual request/response path`` () =
    withFakeResponses [ responsesSay "hello from Responses" ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello from Responses") "should contain") // the real responsesInput/responsesBody/extractResponses path ran
let ``real adapter, fake provider: the Responses SSE stream surfaces text deltas live to the UI`` () =
    withFakeResponses [ responsesSay "live tokens" ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("live tokens") "the assembled reply still surfaces canonically"
        Expect.isTrue (b.streamed |> Seq.exists (fun d -> d.Contains "live tokens")) "the output_text.delta surfaced live through ui.stream"
        Expect.contains (b.usage) ("in=11 out=7") "response.completed usage was reported for status")

let ``real adapter, fake provider: the Responses API path calls a tool natively, then replies with its result`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "resp-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"RESP-WIRED"}""" (System.Text.Json.JsonSerializer.Serialize path)
    withFakeResponses [ responsesToolCall "fs_write" argsJson; responsesSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [ fsAccess ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "should hold" // the flat function_call item really ran the fs tool
        Expect.equal (File.ReadAllText path) ("RESP-WIRED") "should be equal"
        Expect.contains (b.said) ("wrote it") "should contain") // and the next model call (over the function_call_output) returned text

let ``real adapter, fake provider: a mid-stream response.failed errors honestly, never a fabricated reply`` () =
    // the SSE opens 200 then carries an in-band failure (no usable output) — must surface as a ModelError + ModelUnavailable
    // notice, never an empty/partial fabricated success (honest at the boundary).
    let failed = sse """{"type":"response.failed","response":{"error":{"message":"overloaded"}}}"""
    withFakeResponses [ failed ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no words fabricated when the provider failed in-band"
        Expect.contains (b.notices) (ModelUnavailable) "the in-band failure surfaces as the honest unreachable notice"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not frozen")

let ``real adapter, fake provider: terminal response.incomplete commits the partial message, not an error`` () =
    let partial =
        sse """{"type":"response.output_text.delta","delta":"partial"}"""
        + sse """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"max_output_tokens"}}}"""
    withFakeResponses [ partial ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) ("partial") "the provider gave terminal delta text without a completed item, so the partial message is still committed"
        Expect.isEmpty (b.notices) "response.incomplete is a terminal truncation, not provider unreachable"
        Expect.isFalse (live.state.active) "and cadence derives from the partial reply")

let ``real adapter, fake provider: response.incomplete with filtered content errors honestly`` () =
    let filtered =
        sse """{"type":"response.output_text.delta","delta":"partial"}"""
        + sse """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"content_filter"}}}"""
    withFakeResponses [ filtered ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "filtered partial output is not committed as a model message"
        Expect.contains (b.notices) (ModelUnavailable) "content-filtered incomplete output errors at the boundary"
        Expect.isFalse (live.state.active) "and the loop comes to rest after the boundary error")

let ``real adapter, fake provider: incomplete Responses tool-call stream errors honestly`` () =
    let partialTool =
        sse """{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call_1","name":"fs_write"}}"""
        + sse """{"type":"response.function_call_arguments.delta","delta":"{\"path\""}"""
        + sse """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"max_output_tokens"}}}"""
    withFakeResponses [ partialTool ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "write a note"
        Expect.isEmpty (b.said) "an incomplete tool call is not treated as silent rest"
        Expect.contains (b.notices) (ModelUnavailable) "the incomplete tool-call stream errors at the boundary"
        Expect.isFalse (live.state.active) "and the loop comes to rest after the boundary error")

let ``real adapter, fake provider: the Responses reasoning path replays the encrypted reasoning item across a tool call`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "reason-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"REASONED"}""" (System.Text.Json.JsonSerializer.Serialize path)
    // 1st model call (SSE): a reasoning item (encrypted_content) + a function_call, both as output_item.done; 2nd model call: a plain reply
    let r1 =
        sse (sprintf """{"type":"response.output_item.done","item":{"type":"reasoning","id":"rs_9","summary":[],"encrypted_content":"ENCRT-XYZ"}}""")
        + sse (sprintf """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","name":"fs_write","arguments":%s}}""" (jstr argsJson))
        + sse """{"type":"response.completed","response":{}}"""
    withFakeResponsesCapturing [ r1; responsesSay "done reasoning" ] (fun baseUrl captured ->
        let b = mkHarnessF (responsesReasoningModel baseUrl) [ fsAccess ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "the function_call ran the fs tool"
        Expect.contains (b.said) ("done reasoning") "the model returned text after the tool result"
        // the CONTINUATION request (after the tool result) must replay the encrypted reasoning item — a store:false
        // reasoning continuation needs it (the API requires the reasoning item that preceded the function_call)
        Expect.isTrue (captured.Count >= 2) "two requests were made (initial + continuation)"
        Expect.stringContains (captured.[captured.Count - 1]) ("ENCRT-XYZ") "the continuation replays the encrypted reasoning item"
        Expect.stringContains (captured.[captured.Count - 1]) ("reasoning.encrypted_content") "...and still requests encrypted reasoning on the continuation")

let ``real adapter, fake provider: fromConfig routes openai-responses to the Responses API path`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeResponses [ responsesSay "routed through Responses" ] (fun baseUrl ->
            // the full config → dispatch → responses provider → wire path (fromConfig recognizes the openai-responses active)
            let cfg = Config.parse (sprintf """{"model":{"active":"openai-responses","providers":{"openai-responses":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","contextWindow":200000}}}}""" (jstr baseUrl))
            let b = mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""
            hears b "hi" |> ignore
            Expect.contains (b.said) ("routed through Responses") "fromConfig selected the Responses provider and the full wire path ran"))

let ``real adapter, fake provider: fromConfig routes by explicit provider kind, not profile name`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeResponses [ responsesSay "routed by kind" ] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"model":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","contextWindow":200000}}}}""" (jstr baseUrl))
            let b = mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""
            hears b "hi" |> ignore
            Expect.contains (b.said) ("routed by kind") "fromConfig selected the Responses provider from kind while active remained a profile name"))

let ``real adapter, fake provider: fromConfig refuses OpenAI-compatible profiles without a context window`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeProvider """{"id":"m"}""" [] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"model":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","maxTokens":1024}}}}""" (jstr baseUrl))
            let b = mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""
            hears b "hi" |> ignore
            Expect.isTrue (b.said |> Seq.exists (fun s -> s.Contains "stub model")) "fromConfig shares production resolver gating"
            Expect.isEmpty (b.streamed) "the stub does not stream provider deltas"
            Expect.isEmpty (b.usage) "the stub does not report provider usage"))

let ``real adapter, fake provider: resolve applies production discovery and gating`` () =
    withEnv "GALATEA_E2E_RESOLVE_KEY" "sk-test" (fun () ->
        withFakeProvider """{"id":"m"}""" [] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"model":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESOLVE_KEY","maxTokens":1024}}}}""" (jstr baseUrl))
            let resolved = ModelAdapter.resolve cfg
            Expect.equal resolved.activeKindName (Some "openai-responses") "kind still selects the wire dialect"
            Expect.isTrue (resolved.known && resolved.keyed) "the profile is recognized and keyed"
            Expect.isFalse resolved.canUseProvider "production startup refuses OpenAI-compatible profiles without a contextWindow"
            Expect.isNone resolved.contextTarget "the fake OpenAI models endpoint reports no input window")
        withFakeProvider """{"max_input_tokens":200000,"max_tokens":4096}""" [] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"model":{"active":"claude-work","providers":{"claude-work":{"kind":"anthropic","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESOLVE_KEY"}}}}""" (jstr baseUrl))
            let resolved = ModelAdapter.resolve cfg
            let provider = Config.activeProvider resolved.effectiveCfg |> Option.get
            Expect.equal resolved.activeKindName (Some "anthropic") "kind selects Anthropic even when the profile has a custom name"
            Expect.equal resolved.contextTarget (Some 190000) "discovery applies the same 5 percent input-window margin as Program startup"
            Expect.equal provider.contextWindow (Some 190000) "the effective config carries the discovered input window"
            Expect.equal provider.maxTokens (Some 4096) "the effective config carries the discovered Anthropic output cap"
            Expect.isTrue resolved.canUseProvider "the discovered Anthropic config can model call"))

let ``real adapter, fake provider: the Anthropic SSE stream greets back and surfaces text deltas live`` () =
    withFakeAnthropic [ anthropicSay "hello from Anthropic" ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello from Anthropic") "the assembled reply surfaces" // anthropicStreamReply assembled the content_block deltas
        Expect.isTrue (b.streamed |> Seq.exists (fun d -> d.Contains "hello from Anthropic")) "the text_delta surfaced live through ui.stream"
        Expect.contains (b.usage) ("in=11 out=7") "message_start + message_delta usage was reported for status")

let ``real adapter, fake provider: the Anthropic SSE stream assembles a native tool_use, then replies`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "anthro-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"ANTHRO"}""" (System.Text.Json.JsonSerializer.Serialize path)
    withFakeAnthropic [ anthropicToolUse "fs_write" argsJson; anthropicSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [ fsAccess ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "the assembled tool_use (input_json_delta) ran the fs tool"
        Expect.equal (File.ReadAllText path) ("ANTHRO") "should be equal"
        Expect.contains (b.said) ("wrote it") "and the next model call (over the tool result) returned text")

let ``real adapter, fake provider: an Anthropic classifier refusal (stop_reason) errors honestly, never a silent rest`` () =
    // HTTP 200, a partial may stream, then delta.stop_reason="refusal": the streamed partial is DISCARDED and the message
    // surfaces as a ModelError + ModelUnavailable notice — never a silent empty rest that would hide the decline.
    let refusal =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
        + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
        + sse (sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jstr "I cannot"))
        + sse """{"type":"content_block_stop","index":0}"""
        + sse """{"type":"message_delta","delta":{"stop_reason":"refusal"},"usage":{"output_tokens":3}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "do something disallowed"
        Expect.isEmpty (b.said) "the streamed partial is discarded — no reply is fabricated for a classifier refusal"
        Expect.contains (b.notices) (ModelUnavailable) "a refusal surfaces as the honest unreachable notice, not an empty rest"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not frozen")

let ``real adapter, fake provider: a mid-stream Anthropic error event errors honestly, never a fabricated reply`` () =
    // the SSE opens 200 then carries an in-band `error` event (e.g. overloaded) — must surface as a ModelError, never a
    // silently-swallowed empty/partial reply (the Anthropic path now follows the boundary the Responses path already did).
    let errored =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
        + sse """{"type":"error","error":{"type":"overloaded_error","message":"overloaded"}}"""
    withFakeAnthropic [ errored ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no words fabricated when the Anthropic stream carries an in-band error"
        Expect.contains (b.notices) (ModelUnavailable) "the in-band error surfaces as the honest unreachable notice"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not frozen")

let ``real adapter, fake provider: a momentary 503 is retried within the budget, then succeeds`` () =
    // the provider 503s once (a brief overload), then returns the real reply: sendWithRetry must ABSORB the blip and
    // recover — the reply is produced, no fabricated error. Proves in-model call retry rides out a momentary transient.
    withFlakyProvider 1 (anthropicSay "recovered after a blip") (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("recovered after a blip") "the transient 503 was retried within budget and the reply came through")

let ``real adapter, fake provider: the API key is re-resolved per request (uses rotation), not captured once`` () =
    // the key thunk returns a fresh value each call; two messages must carry DIFFERENT keys on the wire — proving the adapter
    // re-reads the key per request (a key rotated in the env takes effect without a restart), never captures it once.
    let auths = ResizeArray<string>()
    let n = ref 0
    withAuthCapturingAnthropic auths (fun baseUrl ->
        let rotatingKey () = incr n; sprintf "rotating-key-%d" n.Value // simulate env var rotation between requests
        let b = mkHarnessF (fun blobs stream usage -> ModelAdapter.anthropic "test-model" baseUrl rotatingKey blobs 1024 None stream usage) [] ""
        hears b "one" |> ignore
        hears b "two" |> ignore)
    Expect.isTrue (auths.Count >= 2) "two requests were made"
    Expect.stringContains (auths.[0]) "rotating-key-" "the Authorization header carried the thunk's value"
    Expect.notEqual (auths.[0]) (auths.[1]) "the key was re-resolved per request (rotation takes effect), not captured once"

let private ctxOverflow = """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 250000 tokens > 200000 maximum"}}"""

let ``real adapter, fake provider: a context-overflow 400 drops the oldest messages and retries`` () =
    // model call 1 (200) grows the tail; model call 2 hits a context-overflow 400, then the loop drops the oldest messages and retries
    // (request 3) on a smaller tail, which succeeds. Proves the runtime recovers from an overflow (the char budget can't
    // predict token cost) instead of failing forever.
    withScriptedProvider [ (200, anthropicSay "ok"); (400, ctxOverflow); (200, anthropicSay "fits now") ] (anthropicSay "extra") (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        hears b "one" |> ignore             // request 1 → 200 "ok" (tail: one, ok)
        let live = hears b "two"            // request 2 → 400 overflow → drop oldest, retry → request 3 → 200 "fits now"
        Expect.contains (b.said) ("fits now") "the runtime recovered from the context overflow by retrying with a smaller tail"
        Expect.isFalse (live.state.active) "and came to rest, not stuck failing")

let ``real adapter, fake provider: a context overflow the newest message can't fit errors honestly (bounded, no infinite shrink)`` () =
    // a single-message tail that overflows can't be shrunk below the newest message → the loop stops shrinking and errors
    // honestly (never an infinite drop-and-retry), surfaced as the unreachable notice, never a fabricated reply.
    withScriptedProvider [ (400, ctxOverflow) ] ctxOverflow (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "hi"             // 1 message → overflow → can't drop below 1 → honest ModelError
        Expect.isEmpty (b.said) "no fabricated reply when even the minimal tail overflows"
        Expect.contains (b.notices) (ModelUnavailable) "an unshrinkable overflow surfaces honestly"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not looping forever")

let ``real adapter, fake provider: a content-less completed stream is a silent rest, not an error`` () =
    // A complete provider message with no text and no tool call is the native expression of rest: the model chose no act and
    // no words. In-band provider errors/refusals still error elsewhere; a clean message_stop is not one.
    let empty =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
        + sse """{"type":"message_delta","usage":{"output_tokens":0}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ empty ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no words are fabricated"
        Expect.isEmpty (b.notices) "a clean silent rest is not a provider error"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not stuck")

let ``real adapter, fake provider: content-less completed Chat and Responses streams are silent rest`` () =
    withFakeOpenAi [ chatDone ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Chat: no words are fabricated"
        Expect.isEmpty (b.notices) "Chat: a clean [DONE] rest is not a provider error"
        Expect.isFalse (live.state.active) "Chat: the loop comes to rest")
    withFakeResponses [ sse """{"type":"response.completed","response":{}}""" ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Responses: no words are fabricated"
        Expect.isEmpty (b.notices) "Responses: a clean response.completed rest is not a provider error"
        Expect.isFalse (live.state.active) "Responses: the loop comes to rest")

let ``real adapter, fake provider: streams without terminal completion return ModelError honestly, never silent-rest`` () =
    let chatPartial = sse """{"choices":[{"delta":{"content":"partial"}}]}"""
    withFakeOpenAi [ chatPartial ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Chat: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (ModelUnavailable) "Chat: missing [DONE] errors at the boundary"
        Expect.isFalse (live.state.active) "Chat: the loop stops instead of treating EOF as rest")
    let responsesPartial =
        sse """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"partial"}]}}"""
    withFakeResponses [ responsesPartial ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Responses: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (ModelUnavailable) "Responses: missing response.completed errors at the boundary"
        Expect.isFalse (live.state.active) "Responses: the loop stops instead of treating EOF as rest")
    let anthropicPartial = sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
    withFakeAnthropic [ anthropicPartial ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Anthropic: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (ModelUnavailable) "Anthropic: missing message_stop errors at the boundary"
        Expect.isFalse (live.state.active) "Anthropic: the loop stops instead of treating EOF as rest")

let ``real adapter, fake provider: Anthropic message_start then message_stop without message_delta errors`` () =
    let terminalOnly =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ terminalOnly ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "a stream missing the required message_delta is not committed as a silent reply"
        Expect.contains (b.notices) (ModelUnavailable) "the incomplete Anthropic stream errors at the boundary"
        Expect.isFalse (live.state.active) "the loop stops after the boundary error")

let ``real adapter, fake provider: malformed terminal tool-call streams return ModelError honestly`` () =
    let chatToolWithoutName =
        sse """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{}"}}]}}]}"""
        + chatDone
    withFakeOpenAi [ chatToolWithoutName ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "call a tool"
        Expect.isEmpty (b.said) "Chat: a malformed tool call is not treated as silent rest"
        Expect.contains (b.notices) (ModelUnavailable) "Chat: malformed terminal tool-call stream errors"
        Expect.isFalse (live.state.active) "Chat: the loop stops after the boundary error")
    let responsesToolWithoutName =
        sse """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","arguments":"{}"}}"""
        + sse """{"type":"response.completed","response":{}}"""
    withFakeResponses [ responsesToolWithoutName ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "call a tool"
        Expect.isEmpty (b.said) "Responses: a malformed tool call is not treated as silent rest"
        Expect.contains (b.notices) (ModelUnavailable) "Responses: malformed terminal tool-call stream errors"
        Expect.isFalse (live.state.active) "Responses: the loop stops after the boundary error")
    let anthropicArgsWithoutToolStart =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
        + sse """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{}"}}"""
        + sse """{"type":"message_delta","usage":{"output_tokens":1}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ anthropicArgsWithoutToolStart ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "call a tool"
        Expect.isEmpty (b.said) "Anthropic: tool args without a tool_use block are not treated as silent rest"
        Expect.contains (b.notices) (ModelUnavailable) "Anthropic: malformed terminal tool-call stream errors"
        Expect.isFalse (live.state.active) "Anthropic: the loop stops after the boundary error")

let ``real adapter, fake provider: malformed SSE data errors honestly even if a terminal event follows`` () =
    let garbledThenStop = sse "{not-json}" + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ garbledThenStop ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "malformed provider data is not committed as a silent reply"
        Expect.contains (b.notices) (ModelUnavailable) "malformed data errors honestly"
        Expect.isFalse (live.state.active) "the loop stops after the boundary error")

let ``real adapter, fake provider: OpenAI Chat refusal is speech; content-filter still errors`` () =
    let refusal = sse """{"choices":[{"delta":{"refusal":"I cannot comply."}}]}""" + chatDone
    withFakeOpenAi [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) "I cannot comply." "Chat refusal is model text, so it is surfaced as speech"
        Expect.isEmpty (b.notices) "Chat refusal text is not a provider error"
        Expect.isFalse (live.state.active) "the loop comes to rest after the model reply")
    let filtered = sse """{"choices":[{"delta":{},"finish_reason":"content_filter"}]}""" + chatDone
    withFakeOpenAi [ filtered ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "filtered content is not treated as a silent reply"
        Expect.contains (b.notices) (ModelUnavailable) "content_filter errors honestly at the boundary"
        Expect.isFalse (live.state.active) "the loop stops after the content-filter error")

let ``real adapter, fake provider: Responses refusal streams are surfaced as model speech`` () =
    let refusal =
        sse """{"type":"response.refusal.delta","delta":"I cannot"}"""
        + sse """{"type":"response.refusal.done","refusal":"I cannot comply."}"""
        + sse """{"type":"response.completed","response":{}}"""
    withFakeResponses [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) "I cannot comply." "Responses refusal text is model output, so it is surfaced as speech"
        Expect.isEmpty (b.notices) "Responses refusal text is not a provider error"
        Expect.isFalse (live.state.active) "the loop comes to rest after the model reply")


let tests =
    testList "Galatea.App.ProviderEndToEndTests" [
        testList "e2e" [
            testCase "real adapter, fake provider: the model greets back through the actual request/response path" ``real adapter, fake provider: the model greets back through the actual request/response path``
            testCase "real adapter, fake provider: the model calls a tool natively, then replies with its result" ``real adapter, fake provider: the model calls a tool natively, then replies with its result``
            testCase "real adapter: a transient 503 is retried with backoff, then succeeds" ``real adapter: a transient 503 is retried with backoff, then succeeds``
            testCase "real adapter, fake provider: a reply with only text (no tool call) becomes plain speech" ``real adapter, fake provider: a reply with only text (no tool call) becomes plain speech``
            testCase "real adapter, fake provider: Chat SSE accumulates content + tool-call args split across multiple chunks" ``real adapter, fake provider: Chat SSE accumulates content + tool-call args split across multiple chunks``
            testCase "real adapter, fake provider: the Responses API path greets back through the actual request/response path" ``real adapter, fake provider: the Responses API path greets back through the actual request/response path``
            testCase "real adapter, fake provider: the Responses SSE stream surfaces text deltas live to the UI" ``real adapter, fake provider: the Responses SSE stream surfaces text deltas live to the UI``
            testCase "real adapter, fake provider: the Responses API path calls a tool natively, then replies with its result" ``real adapter, fake provider: the Responses API path calls a tool natively, then replies with its result``
            testCase "real adapter, fake provider: a mid-stream response.failed errors honestly, never a fabricated reply" ``real adapter, fake provider: a mid-stream response.failed errors honestly, never a fabricated reply``
            testCase "real adapter, fake provider: terminal response.incomplete commits the partial message, not an error" ``real adapter, fake provider: terminal response.incomplete commits the partial message, not an error``
            testCase "real adapter, fake provider: response.incomplete with filtered content errors honestly" ``real adapter, fake provider: response.incomplete with filtered content errors honestly``
            testCase "real adapter, fake provider: incomplete Responses tool-call stream errors honestly" ``real adapter, fake provider: incomplete Responses tool-call stream errors honestly``
            testCase "real adapter, fake provider: the Responses reasoning path replays the encrypted reasoning item across a tool call" ``real adapter, fake provider: the Responses reasoning path replays the encrypted reasoning item across a tool call``
            testCase "real adapter, fake provider: fromConfig routes openai-responses to the Responses API path" ``real adapter, fake provider: fromConfig routes openai-responses to the Responses API path``
            testCase "real adapter, fake provider: fromConfig routes by explicit provider kind, not profile name" ``real adapter, fake provider: fromConfig routes by explicit provider kind, not profile name``
            testCase "real adapter, fake provider: fromConfig refuses OpenAI-compatible profiles without a context window" ``real adapter, fake provider: fromConfig refuses OpenAI-compatible profiles without a context window``
            testCase "real adapter, fake provider: resolve applies production discovery and gating" ``real adapter, fake provider: resolve applies production discovery and gating``
            testCase "real adapter, fake provider: the Anthropic SSE stream greets back and surfaces text deltas live" ``real adapter, fake provider: the Anthropic SSE stream greets back and surfaces text deltas live``
            testCase "real adapter, fake provider: the Anthropic SSE stream assembles a native tool_use, then replies" ``real adapter, fake provider: the Anthropic SSE stream assembles a native tool_use, then replies``
            testCase "real adapter, fake provider: an Anthropic classifier refusal (stop_reason) errors honestly, never a silent rest" ``real adapter, fake provider: an Anthropic classifier refusal (stop_reason) errors honestly, never a silent rest``
            testCase "real adapter, fake provider: a mid-stream Anthropic error event errors honestly, never a fabricated reply" ``real adapter, fake provider: a mid-stream Anthropic error event errors honestly, never a fabricated reply``
            testCase "real adapter, fake provider: a momentary 503 is retried within the budget, then succeeds" ``real adapter, fake provider: a momentary 503 is retried within the budget, then succeeds``
            testCase "real adapter, fake provider: the API key is re-resolved per request (uses rotation), not captured once" ``real adapter, fake provider: the API key is re-resolved per request (uses rotation), not captured once``
            testCase "real adapter, fake provider: a context-overflow 400 drops the oldest messages and retries" ``real adapter, fake provider: a context-overflow 400 drops the oldest messages and retries``
            testCase "real adapter, fake provider: a context overflow the newest message can't fit errors honestly (bounded, no infinite shrink)" ``real adapter, fake provider: a context overflow the newest message can't fit errors honestly (bounded, no infinite shrink)``
            testCase "real adapter, fake provider: a content-less completed stream is a silent rest, not an error" ``real adapter, fake provider: a content-less completed stream is a silent rest, not an error``
            testCase "real adapter, fake provider: content-less completed Chat and Responses streams are silent rest" ``real adapter, fake provider: content-less completed Chat and Responses streams are silent rest``
            testCase "real adapter, fake provider: streams without terminal completion return ModelError honestly, never silent-rest" ``real adapter, fake provider: streams without terminal completion return ModelError honestly, never silent-rest``
            testCase "real adapter, fake provider: Anthropic message_start then message_stop without message_delta errors" ``real adapter, fake provider: Anthropic message_start then message_stop without message_delta errors``
            testCase "real adapter, fake provider: malformed terminal tool-call streams return ModelError honestly" ``real adapter, fake provider: malformed terminal tool-call streams return ModelError honestly``
            testCase "real adapter, fake provider: malformed SSE data errors honestly even if a terminal event follows" ``real adapter, fake provider: malformed SSE data errors honestly even if a terminal event follows``
            testCase "real adapter, fake provider: OpenAI Chat refusal is speech; content-filter still errors" ``real adapter, fake provider: OpenAI Chat refusal is speech; content-filter still errors``
            testCase "real adapter, fake provider: Responses refusal streams are surfaced as model speech" ``real adapter, fake provider: Responses refusal streams are surfaced as model speech``
        ]
    ]
