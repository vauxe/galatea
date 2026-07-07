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

    let argsJson =
        sprintf """{"path":%s,"content":"WIRED"}""" (System.Text.Json.JsonSerializer.Serialize path)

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
        with _ ->
            ()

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
        + sse (
            sprintf
                """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"fs_write","arguments":%s}}]}}]}"""
                (jstr frag1)
        )
        + sse (
            sprintf """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":%s}}]}}]}""" (jstr frag2)
        )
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

        Expect.isTrue
            (b.streamed |> Seq.exists (fun d -> d.Contains "live tokens"))
            "the output_text.delta surfaced live through ui.stream"

        Expect.contains (b.usage) ("in=11 out=7") "response.completed usage was reported for status")

let ``real adapter, fake provider: the Responses API path calls a tool natively, then replies with its result`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "resp-note.txt")

    let argsJson =
        sprintf """{"path":%s,"content":"RESP-WIRED"}""" (System.Text.Json.JsonSerializer.Serialize path)

    withFakeResponses [ responsesToolCall "fs_write" argsJson; responsesSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [ fsAccess ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "should hold" // the flat function_call item really ran the fs tool
        Expect.equal (File.ReadAllText path) ("RESP-WIRED") "should be equal"
        Expect.contains (b.said) ("wrote it") "should contain") // and the next model call (over the function_call_output) returned text

let ``real adapter, fake provider: a mid-stream response.failed errors honestly, never a fabricated reply`` () =
    // the SSE opens 200 then carries an in-band failure (no usable output) — must surface as a ModelError + ModelUnavailable
    // notice, never an empty/partial fabricated success (honest at the boundary).
    let failed =
        sse """{"type":"response.failed","response":{"error":{"message":"overloaded"}}}"""

    withFakeResponses [ failed ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no words fabricated when the provider failed in-band"
        Expect.contains (b.notices) (ModelUnavailable) "the in-band failure surfaces as the honest unreachable notice"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not frozen")

let ``real adapter, fake provider: terminal response.incomplete commits the partial message, not an error`` () =
    let partial =
        sse """{"type":"response.output_text.delta","delta":"partial"}"""
        + sse
            """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"max_output_tokens"}}}"""

    withFakeResponses [ partial ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"

        Expect.contains
            (b.said)
            ("partial")
            "the provider gave terminal delta text without a completed item, so the partial message is still committed"

        Expect.isEmpty (b.notices) "response.incomplete is a terminal truncation, not provider unreachable"
        Expect.isFalse (live.state.active) "and cadence derives from the partial reply")

let ``real adapter, fake provider: response.incomplete with filtered content errors honestly`` () =
    let filtered =
        sse """{"type":"response.output_text.delta","delta":"partial"}"""
        + sse
            """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"content_filter"}}}"""

    withFakeResponses [ filtered ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "filtered partial output is not committed as a model message"
        Expect.contains (b.notices) (ModelUnavailable) "content-filtered incomplete output errors at the boundary"
        Expect.isFalse (live.state.active) "and the loop comes to rest after the boundary error")

let ``real adapter, fake provider: incomplete Responses tool-call stream errors honestly`` () =
    let partialTool =
        sse
            """{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call_1","name":"fs_write"}}"""
        + sse """{"type":"response.function_call_arguments.delta","delta":"{\"path\""}"""
        + sse
            """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"max_output_tokens"}}}"""

    withFakeResponses [ partialTool ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "write a note"
        Expect.isEmpty (b.said) "an incomplete tool call is not treated as silent rest"
        Expect.contains (b.notices) (ModelUnavailable) "the incomplete tool-call stream errors at the boundary"
        Expect.isFalse (live.state.active) "and the loop comes to rest after the boundary error")

let ``real adapter, fake provider: the Responses reasoning path replays the encrypted reasoning item across a tool call``
    ()
    =
    let ws = tmp ()
    let path = Path.Combine(ws, "reason-note.txt")

    let argsJson =
        sprintf """{"path":%s,"content":"REASONED"}""" (System.Text.Json.JsonSerializer.Serialize path)
    // 1st model call (SSE): a reasoning item (encrypted_content) + a function_call, both as output_item.done; 2nd model call: a plain reply
    let r1 =
        sse (
            sprintf
                """{"type":"response.output_item.done","item":{"type":"reasoning","id":"rs_9","summary":[],"encrypted_content":"ENCRT-XYZ"}}"""
        )
        + sse (
            sprintf
                """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","name":"fs_write","arguments":%s}}"""
                (jstr argsJson)
        )
        + sse """{"type":"response.completed","response":{}}"""

    withFakeResponsesCapturing [ r1; responsesSay "done reasoning" ] (fun baseUrl captured ->
        let b = mkHarnessF (responsesReasoningModel baseUrl) [ fsAccess ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "the function_call ran the fs tool"
        Expect.contains (b.said) ("done reasoning") "the model returned text after the tool result"
        // the CONTINUATION request (after the tool result) must replay the encrypted reasoning item — a store:false
        // reasoning continuation needs it (the API requires the reasoning item that preceded the function_call)
        Expect.isTrue (captured.Count >= 2) "two requests were made (initial + continuation)"

        Expect.stringContains
            (captured.[captured.Count - 1])
            ("ENCRT-XYZ")
            "the continuation replays the encrypted reasoning item"

        Expect.stringContains
            (captured.[captured.Count - 1])
            ("reasoning.encrypted_content")
            "...and still requests encrypted reasoning on the continuation")

let ``real adapter, fake provider: fromConfig routes openai-responses to the Responses API path`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeResponses [ responsesSay "routed through Responses" ] (fun baseUrl ->
            // the full config → dispatch → responses provider → wire path (fromConfig recognizes the openai-responses active)
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"openai-responses","providers":{"openai-responses":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","contextWindow":200000}}}}"""
                        (jstr baseUrl)
                )

            let b =
                mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""

            hears b "hi" |> ignore

            Expect.contains
                (b.said)
                ("routed through Responses")
                "fromConfig selected the Responses provider and the full wire path ran"))

let ``real adapter, fake provider: fromConfig routes by explicit provider kind, not profile name`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeResponses [ responsesSay "routed by kind" ] (fun baseUrl ->
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","contextWindow":200000}}}}"""
                        (jstr baseUrl)
                )

            let b =
                mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""

            hears b "hi" |> ignore

            Expect.contains
                (b.said)
                ("routed by kind")
                "fromConfig selected the Responses provider from kind while active remained a profile name"))

let ``real adapter, fake provider: fromConfig refuses OpenAI-compatible profiles without a context window`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeProvider """{"id":"m"}""" [] (fun baseUrl ->
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","maxTokens":1024}}}}"""
                        (jstr baseUrl)
                )

            let b =
                mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""

            hears b "hi" |> ignore

            Expect.isTrue
                (b.said |> Seq.exists (fun s -> s.Contains "stub model"))
                "fromConfig shares production resolver gating"

            Expect.isEmpty (b.streamed) "the stub does not stream provider deltas"
            Expect.isEmpty (b.usage) "the stub does not report provider usage"))

let ``real adapter, fake provider: resolve applies production discovery and gating`` () =
    withEnv "GALATEA_E2E_RESOLVE_KEY" "sk-test" (fun () ->
        withFakeProvider """{"id":"m"}""" [] (fun baseUrl ->
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESOLVE_KEY","maxTokens":1024}}}}"""
                        (jstr baseUrl)
                )

            let resolved = ModelAdapter.resolve cfg
            Expect.equal resolved.activeKindName (Some "openai-responses") "kind still selects the wire dialect"
            Expect.isTrue (resolved.known && resolved.keyed) "the profile is recognized and keyed"

            Expect.isFalse
                resolved.canUseProvider
                "production startup refuses OpenAI-compatible profiles without a contextWindow"

            Expect.isNone resolved.contextTarget "the fake OpenAI models endpoint reports no input window")

        withFakeProvider """{"max_input_tokens":200000,"max_tokens":4096}""" [] (fun baseUrl ->
            let cfg =
                Config.parse (
                    sprintf
                        """{"model":{"active":"claude-work","providers":{"claude-work":{"kind":"anthropic","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESOLVE_KEY"}}}}"""
                        (jstr baseUrl)
                )

            let resolved = ModelAdapter.resolve cfg
            let provider = Config.activeProvider resolved.effectiveCfg |> Option.get

            Expect.equal
                resolved.activeKindName
                (Some "anthropic")
                "kind selects Anthropic even when the profile has a custom name"

            Expect.equal
                resolved.contextTarget
                (Some 190000)
                "discovery applies the same 5 percent input-window margin as Program startup"

            Expect.equal
                provider.contextWindow
                (Some 190000)
                "the effective config carries the discovered input window"

            Expect.equal
                provider.maxTokens
                (Some 4096)
                "the effective config carries the discovered Anthropic output cap"

            Expect.isTrue resolved.canUseProvider "the discovered Anthropic config can model call"))

let ``real adapter, fake provider: the Anthropic SSE stream greets back and surfaces text deltas live`` () =
    withFakeAnthropic [ anthropicSay "hello from Anthropic" ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello from Anthropic") "the assembled reply surfaces" // anthropicStreamReply assembled the content_block deltas

        Expect.isTrue
            (b.streamed |> Seq.exists (fun d -> d.Contains "hello from Anthropic"))
            "the text_delta surfaced live through ui.stream"

        Expect.contains (b.usage) ("in=11 out=7") "message_start + message_delta usage was reported for status")

let ``real adapter, fake provider: the Anthropic SSE stream assembles a native tool_use, then replies`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "anthro-note.txt")

    let argsJson =
        sprintf """{"path":%s,"content":"ANTHRO"}""" (System.Text.Json.JsonSerializer.Serialize path)

    withFakeAnthropic [ anthropicToolUse "fs_write" argsJson; anthropicSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [ fsAccess ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "the assembled tool_use (input_json_delta) ran the fs tool"
        Expect.equal (File.ReadAllText path) ("ANTHRO") "should be equal"
        Expect.contains (b.said) ("wrote it") "and the next model call (over the tool result) returned text")

let ``real adapter, fake provider: an Anthropic classifier refusal (stop_reason) errors honestly, never a silent rest``
    ()
    =
    // HTTP 200, a partial may stream, then delta.stop_reason="refusal": the streamed partial is DISCARDED and the message
    // surfaces as a ModelError + ModelUnavailable notice — never a silent empty rest that would hide the decline.
    let refusal =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
        + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
        + sse (
            sprintf
                """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}"""
                (jstr "I cannot")
        )
        + sse """{"type":"content_block_stop","index":0}"""
        + sse """{"type":"message_delta","delta":{"stop_reason":"refusal"},"usage":{"output_tokens":3}}"""
        + sse """{"type":"message_stop"}"""

    withFakeAnthropic [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "do something disallowed"
        Expect.isEmpty (b.said) "the streamed partial is discarded — no reply is fabricated for a classifier refusal"

        Expect.contains
            (b.notices)
            (ModelUnavailable)
            "a refusal surfaces as the honest unreachable notice, not an empty rest"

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

        Expect.contains
            (b.said)
            ("recovered after a blip")
            "the transient 503 was retried within budget and the reply came through")

let ``real adapter, fake provider: the API key is re-resolved per request (uses rotation), not captured once`` () =
    // the key thunk returns a fresh value each call; two messages must carry DIFFERENT keys on the wire — proving the adapter
    // re-reads the key per request (a key rotated in the env takes effect without a restart), never captures it once.
    let auths = ResizeArray<string>()
    let n = ref 0

    withAuthCapturingAnthropic auths (fun baseUrl ->
        let rotatingKey () =
            incr n
            sprintf "rotating-key-%d" n.Value // simulate env var rotation between requests

        let b =
            mkHarnessF
                (fun blobs stream usage ->
                    ModelAdapter.anthropic "test-model" baseUrl rotatingKey blobs 1024 None stream usage)
                []
                ""

        hears b "one" |> ignore
        hears b "two" |> ignore)

    Expect.isTrue (auths.Count >= 2) "two requests were made"
    Expect.stringContains (auths.[0]) "rotating-key-" "the Authorization header carried the thunk's value"

    Expect.notEqual
        (auths.[0])
        (auths.[1])
        "the key was re-resolved per request (rotation takes effect), not captured once"

let private ctxOverflow =
    """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 250000 tokens > 200000 maximum"}}"""

let ``real adapter, fake provider: a context-overflow 400 drops the oldest messages and retries`` () =
    // model call 1 (200) grows the tail; model call 2 hits a context-overflow 400, then the loop drops the oldest messages and retries
    // (request 3) on a smaller tail, which succeeds. Proves the runtime recovers from an overflow (the char budget can't
    // predict token cost) instead of failing forever.
    withScriptedProvider
        [ (200, anthropicSay "ok"); (400, ctxOverflow); (200, anthropicSay "fits now") ]
        (anthropicSay "extra")
        (fun baseUrl ->
            let b = mkHarnessF (anthropicModel baseUrl) [] ""
            hears b "one" |> ignore // request 1 → 200 "ok" (tail: one, ok)
            let live = hears b "two" // request 2 → 400 overflow → drop oldest, retry → request 3 → 200 "fits now"

            Expect.contains
                (b.said)
                ("fits now")
                "the runtime recovered from the context overflow by retrying with a smaller tail"

            Expect.isFalse (live.state.active) "and came to rest, not stuck failing")

let ``real adapter, fake provider: a context overflow the newest message can't fit errors honestly (bounded, no infinite shrink)``
    ()
    =
    // a single-message tail that overflows can't be shrunk below the newest message → the loop stops shrinking and errors
    // honestly (never an infinite drop-and-retry), surfaced as the unreachable notice, never a fabricated reply.
    withScriptedProvider [ (400, ctxOverflow) ] ctxOverflow (fun baseUrl ->
        let b = mkHarnessF (anthropicModel baseUrl) [] ""
        let live = hears b "hi" // 1 message → overflow → can't drop below 1 → honest ModelError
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

let ``real adapter, fake provider: streams without terminal completion return ModelError honestly, never silent-rest``
    ()
    =
    let chatPartial = sse """{"choices":[{"delta":{"content":"partial"}}]}"""

    withFakeOpenAi [ chatPartial ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Chat: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (ModelUnavailable) "Chat: missing [DONE] errors at the boundary"
        Expect.isFalse (live.state.active) "Chat: the loop stops instead of treating EOF as rest")

    let responsesPartial =
        sse
            """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"partial"}]}}"""

    withFakeResponses [ responsesPartial ] (fun baseUrl ->
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Responses: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (ModelUnavailable) "Responses: missing response.completed errors at the boundary"
        Expect.isFalse (live.state.active) "Responses: the loop stops instead of treating EOF as rest")

    let anthropicPartial =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""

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
        sse
            """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","arguments":"{}"}}"""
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
    let refusal =
        sse """{"choices":[{"delta":{"refusal":"I cannot comply."}}]}""" + chatDone

    withFakeOpenAi [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (openAiModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) "I cannot comply." "Chat refusal is model text, so it is surfaced as speech"
        Expect.isEmpty (b.notices) "Chat refusal text is not a provider error"
        Expect.isFalse (live.state.active) "the loop comes to rest after the model reply")

    let filtered =
        sse """{"choices":[{"delta":{},"finish_reason":"content_filter"}]}""" + chatDone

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

        Expect.contains
            (b.said)
            "I cannot comply."
            "Responses refusal text is model output, so it is surfaced as speech"

        Expect.isEmpty (b.notices) "Responses refusal text is not a provider error"
        Expect.isFalse (live.state.active) "the loop comes to rest after the model reply")


// A minimal (unsigned) JWT carrying just the claims CodexAuth reads — a valid, non-expired ChatGPT session, so
// createSource never calls auth.openai.com (this test stays offline except for the local fake Responses server).
let private jwtWithExp (exp: int64) (acct: string) =
    let b64 (s: string) =
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes s).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    sprintf
        "%s.%s.sig"
        (b64 """{"alg":"none"}""")
        (b64 (sprintf """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"%s"}}""" exp acct))

let ``real adapter, fake provider: fromConfig wires openai-chatgpt to the Responses wire via the codex session (not the stub)``
    ()
    =
    withFakeResponses [ responsesSay "hello over the subscription" ] (fun baseUrl ->
        let dir = tmp ()
        let authPath = Path.Combine(dir, "auth.json")

        let jwt =
            jwtWithExp (DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()) "acct_E2E"

        File.WriteAllText(
            authPath,
            sprintf
                """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct_E2E"}}"""
                jwt
        )
        // active openai-chatgpt, baseUrl pointed at the fake Responses server, session from the on-disk auth.json
        let cfg =
            Config.parse (
                sprintf
                    """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","baseUrl":%s,"contextWindow":200000,"authFile":%s}}}}"""
                    (jstr baseUrl)
                    (jstr authPath)
            )

        let b =
            mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""

        hears b "hi" |> ignore

        Expect.contains
            (b.said)
            ("hello over the subscription")
            "fromConfig built a REAL openai-chatgpt model (not the stub) and drove the Responses wire against the configured backend using the codex session")

// Run `f` against a one-shot local HTTP server that answers a single request with the given status + body.
let private withOneShotServer (status: int) (body: string) (f: string -> 'a) : 'a =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()

    let serve () =
        try
            let ctx = listener.GetContext()
            (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
            ctx.Response.StatusCode <- status
            let bytes = Text.Encoding.UTF8.GetBytes body
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        f (prefix.TrimEnd('/'))
    finally
        listener.Stop()

let ``real network: CodexAuth.refreshAt classifies the response (200 rotates, 4xx invalid_grant is permanent, transient is retryable)``
    ()
    =
    let jwt =
        jwtWithExp (DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()) "acct_R"
    // 200 with a valid rotated token → Refreshed; the sent token is the fallback, but the response rotates it
    match
        withOneShotServer 200 (sprintf """{"access_token":"%s","refresh_token":"rt-A"}""" jwt) (fun url ->
            (CodexAuth.refreshAt url "rt-old").Result)
    with
    | CodexAuth.Refreshed t ->
        Expect.equal (t.accessToken) (jwt) "the rotated access token is read from the 200 body"
        Expect.equal (t.refreshToken) ("rt-A") "the rotated refresh token is read"
        Expect.equal (t.accountId) ("acct_R") "the account id is decoded from the new access token"
    | other -> failwithf "expected Refreshed on a 200 refresh, got %A" other
    // a 4xx repudiating the refresh_token → PermanentFailure (re-POSTing it can never help), with an actionable message
    match
        withOneShotServer 400 """{"error":"invalid_grant"}""" (fun url -> (CodexAuth.refreshAt url "rt-old").Result)
    with
    | CodexAuth.PermanentFailure m ->
        Expect.stringContains (m) ("codex login") "an invalid_grant 4xx is permanent and names the fix"
    | other -> failwithf "expected PermanentFailure on invalid_grant, got %A" other
    // a 200 with a malformed body is an anomaly → TransientFailure (bounded retry), never a fabricated session
    match withOneShotServer 200 "{ not json" (fun url -> (CodexAuth.refreshAt url "rt-old").Result) with
    | CodexAuth.TransientFailure _ -> ()
    | other -> failwithf "expected TransientFailure on a malformed 200 body, got %A" other
    // a 5xx is server-side and may clear → TransientFailure (retryable), not a dead session
    match
        withOneShotServer 503 """{"error":"upstream unavailable"}""" (fun url ->
            (CodexAuth.refreshAt url "rt-old").Result)
    with
    | CodexAuth.TransientFailure _ -> ()
    | other -> failwithf "expected TransientFailure on a 5xx, got %A" other

let ``real network: CodexAuth.refreshAt does NOT follow a redirect (never forwards the refresh_token)`` () =
    // the secondary would return a VALID token — so if refreshAt followed the redirect it would return Refreshed. Asserting
    // it is NOT Refreshed proves the token endpoint's redirects are disabled (the refresh_token rides the POST body and must not be re-sent).
    let jwt =
        jwtWithExp (DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()) "acct_R"

    withOneShotServer 200 (sprintf """{"access_token":"%s","refresh_token":"rt-A"}""" jwt) (fun secondaryUrl ->
        let port = freePort ()
        let prefix = sprintf "http://localhost:%d/" port
        let listener = new System.Net.HttpListener()
        listener.Prefixes.Add prefix
        listener.Start()

        let serve () =
            try
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                ctx.Response.StatusCode <- 307
                ctx.Response.RedirectLocation <- secondaryUrl
                ctx.Response.OutputStream.Close()
            with _ ->
                ()

        System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

        try
            match (CodexAuth.refreshAt (prefix.TrimEnd('/')) "rt-old").Result with
            | CodexAuth.Refreshed _ ->
                failwith "a 307 must NOT be followed — the refresh_token would be forwarded to the redirect target"
            | _ -> () // an unfollowed 307 is a (transient) non-follow: the refresh_token is never re-sent
        finally
            listener.Stop())

let ``real adapter: the openai-chatgpt request carries the subscription auth headers on the wire`` () =
    // The header CONTENT is unit-tested on `src.headers ()`; this proves the FORWARDING seam (makeModel → responsesStreamReply)
    // actually puts them on the request — a regression that dropped them would 401 every real call while unit tests stayed green.
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let captured = System.Collections.Concurrent.ConcurrentDictionary<string, string>()

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore

                for k in
                    [ "Authorization"
                      "chatgpt-account-id"
                      "originator"
                      "User-Agent"
                      "session-id"
                      "OpenAI-Beta" ] do
                    match ctx.Request.Headers.[k] with
                    | null -> ()
                    | v -> captured.[k] <- v

                let resp = ctx.Response
                resp.ContentType <- "text/event-stream"
                let bytes = Text.Encoding.UTF8.GetBytes(responsesSay "ok")
                resp.OutputStream.Write(bytes, 0, bytes.Length)
                resp.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        let dir = tmp ()
        let authPath = Path.Combine(dir, "auth.json")

        let jwt =
            jwtWithExp (DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()) "acct_HDR"

        File.WriteAllText(
            authPath,
            sprintf
                """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct_HDR"}}"""
                jwt
        )

        let cfg =
            Config.parse (
                sprintf
                    """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","baseUrl":%s,"contextWindow":200000,"authFile":%s}}}}"""
                    (jstr (prefix.TrimEnd('/')))
                    (jstr authPath)
            )

        let b =
            mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""

        hears b "hi" |> ignore

        let cap k =
            match captured.TryGetValue k with
            | true, v -> v
            | _ -> ""

        Expect.equal
            (cap "Authorization")
            ("Bearer " + jwt)
            "the ChatGPT access token is sent as the bearer on the wire"

        Expect.equal (cap "chatgpt-account-id") ("acct_HDR") "the account id header reaches the wire"
        Expect.equal (cap "originator") ("galatea") "the honest originator reaches the wire"
        Expect.isTrue ((cap "User-Agent").StartsWith "galatea/") "a name/version User-Agent reaches the wire"
        Expect.notEqual (cap "session-id") ("") "a session-id reaches the wire"
        Expect.equal (cap "OpenAI-Beta") ("") "OpenAI-Beta is NOT sent on the HTTP path"
    finally
        listener.Stop()

let ``real adapter: the openai-chatgpt request body is zstd-compressed and decompresses to the Responses JSON`` () =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let mutable contentEncoding = ""
    let mutable sessionIdHeader = ""
    let raw = ResizeArray<byte>()

    let serve () =
        try
            let ctx = listener.GetContext()

            (match ctx.Request.Headers.["Content-Encoding"] with
             | null -> ()
             | v -> contentEncoding <- v)

            (match ctx.Request.Headers.["session-id"] with
             | null -> ()
             | v -> sessionIdHeader <- v)

            use ms = new IO.MemoryStream()
            ctx.Request.InputStream.CopyTo ms // HttpListener does NOT decompress the request body, so these are the raw sent bytes
            raw.AddRange(ms.ToArray())
            ctx.Response.ContentType <- "text/event-stream"
            let b = Text.Encoding.UTF8.GetBytes(responsesSay "ok")
            ctx.Response.OutputStream.Write(b, 0, b.Length)
            ctx.Response.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        let dir = tmp ()
        let authPath = Path.Combine(dir, "auth.json")

        let jwt =
            jwtWithExp (DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()) "acct_Z"

        File.WriteAllText(
            authPath,
            sprintf
                """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct_Z"}}"""
                jwt
        )

        let cfg =
            Config.parse (
                sprintf
                    """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","baseUrl":%s,"contextWindow":200000,"authFile":%s}}}}"""
                    (jstr (prefix.TrimEnd('/')))
                    (jstr authPath)
            )

        let b =
            mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) [] ""

        hears b "hi" |> ignore
        Expect.equal (contentEncoding) ("zstd") "the request body is sent with Content-Encoding: zstd"
        // decompress the captured bytes and confirm they are the real stateless Responses request (proves it round-trips)
        use d = new ZstdSharp.Decompressor()

        let plain =
            System.Text.Encoding.UTF8.GetString((d.Unwrap(System.ReadOnlySpan<byte>(raw.ToArray()))).ToArray())

        Expect.stringContains (plain) ("\"store\":false") "the decompressed body is the stateless Responses request"
        Expect.stringContains (plain) ("\"model\":\"gpt-5.5\"") "…for the configured model"
        // no reasoningEffort in the config → the openai-chatgpt kind DEFAULTS to the highest effort ("xhigh") and requests
        // encrypted reasoning (these are reasoning models)
        Expect.stringContains
            (plain)
            ("\"effort\":\"xhigh\"")
            "reasoning defaults to the highest effort (xhigh) when unconfigured"

        Expect.stringContains
            (plain)
            ("reasoning.encrypted_content")
            "…and encrypted reasoning is requested so it can be replayed across tool calls"
        // the cache-routing key is the per-session id (matches the session-id header) — so parallel instances route apart
        use doc = System.Text.Json.JsonDocument.Parse plain
        Expect.notEqual (sessionIdHeader) ("") "a session-id header was sent"

        Expect.equal
            (doc.RootElement.GetProperty("prompt_cache_key").GetString())
            (sessionIdHeader)
            "prompt_cache_key is the per-session id (same value as the session-id header)"
    finally
        listener.Stop()

let private chatgptPrompt: Prompt =
    { system = []
      recent =
        [ { role = User(Sender "x")
            content = [ Text "hi" ]
            reasoning = None } ]
      catalog = { tools = [] } }

let ``real adapter: a 401 triggers a token refresh and exactly one retry (reactive recovery)`` () =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let reqCount = ref 0
    let auths = ResizeArray<string>()

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                let n = System.Threading.Interlocked.Increment reqCount

                (match ctx.Request.Headers.["Authorization"] with
                 | null -> ()
                 | v -> auths.Add v)

                let resp = ctx.Response

                if n = 1 then // first call: reject as unauthorized
                    resp.StatusCode <- 401
                    let b = Text.Encoding.UTF8.GetBytes """{"error":"token expired"}"""
                    resp.OutputStream.Write(b, 0, b.Length)
                    resp.OutputStream.Close()
                else // after refresh: succeed
                    resp.ContentType <- "text/event-stream"
                    let b = Text.Encoding.UTF8.GetBytes(responsesSay "recovered after refresh")
                    resp.OutputStream.Write(b, 0, b.Length)
                    resp.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        let dir = tmp ()
        let authPath = Path.Combine(dir, "auth.json")
        let far = DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()
        let stale = jwtWithExp far "acct_401"

        File.WriteAllText(
            authPath,
            sprintf
                """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt-old","account_id":"acct_401"}}"""
                stale
        )

        let fresh = jwtWithExp (far + 99L) "acct_401" // a DISTINCT token so we can see the retry used it
        let refreshed = ref false

        let fakeRefresh (_: string) =
            refreshed.Value <- true

            Task.FromResult(
                CodexAuth.Refreshed(
                    { accessToken = fresh
                      refreshToken = "rt-new"
                      accountId = "acct_401"
                      expiresAt = DateTimeOffset.UtcNow.AddHours 1.0 }
                    : CodexAuth.Tokens
                )
            )

        let src = CodexAuth.createSourceWith fakeRefresh authPath "galatea" |> Option.get

        let m =
            OpenAiResponses.createWithAuth
                "openai-chatgpt"
                "gpt-5.5"
                (prefix.TrimEnd('/'))
                src.headers
                src.bindingKey
                src.sessionId
                src.onUnauthorized
                (FileBlobStore.create (tmp ()))
                None
                (Some "xhigh")
                ignore
                ignore

        let reply = (m.respond chatgptPrompt System.Threading.CancellationToken.None).Result

        Expect.stringContains
            (reply.text)
            ("recovered after refresh")
            "the 401 was recovered: refresh + one retry produced the reply"

        Expect.isTrue (refreshed.Value) "the token was refreshed on the 401"
        Expect.equal (reqCount.Value) (2) "exactly one retry (401, then success) — not a retry storm"
        Expect.notEqual (auths.[0]) (auths.[1]) "the retry used the REFRESHED bearer, not the stale one"
        Expect.equal (auths.[1]) ("Bearer " + fresh) "the retry carried the new access token"
    finally
        listener.Stop()

let ``real adapter: a terminal usage-limit 429 is NOT retried and surfaces the limit`` () =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let reqCount = ref 0
    let resetsAt = DateTimeOffset.UtcNow.AddMinutes(60.0).ToUnixTimeSeconds()

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                System.Threading.Interlocked.Increment reqCount |> ignore
                let resp = ctx.Response
                resp.StatusCode <- 429

                let b =
                    Text.Encoding.UTF8.GetBytes(
                        sprintf
                            """{"error":{"type":"usage_limit_reached","message":"You have hit your ChatGPT usage limit","plan_type":"pro","resets_at":%d}}"""
                            resetsAt
                    )

                resp.OutputStream.Write(b, 0, b.Length)
                resp.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        let dir = tmp ()
        let authPath = Path.Combine(dir, "auth.json")

        let jwt =
            jwtWithExp (DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()) "acct_429"

        File.WriteAllText(
            authPath,
            sprintf
                """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct_429"}}"""
                jwt
        )

        let cfg =
            Config.parse (
                sprintf
                    """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","baseUrl":%s,"contextWindow":200000,"authFile":%s}}}}"""
                    (jstr (prefix.TrimEnd('/')))
                    (jstr authPath)
            )

        let m = ModelAdapter.fromConfig (FileBlobStore.create (tmp ())) ignore ignore cfg

        let err =
            try
                (m.respond chatgptPrompt System.Threading.CancellationToken.None).Result
                |> ignore

                ""
            with ex ->
                (if isNull ex.InnerException then ex else ex.InnerException).Message

        Expect.equal
            (reqCount.Value)
            (1)
            "a terminal usage-limit 429 is NOT retried (retrying a hard limit is pointless)"

        Expect.stringContains (err) ("usage limit") "the surfaced error names the usage limit"
        Expect.stringContains (err) ("pro plan") "…with the plan"
        Expect.stringContains (err) ("resets in") "…and a reset-time hint"
    finally
        listener.Stop()

// A local server that answers each request per a status→body script, counting requests; the last entry repeats.
let private withScriptedListener (script: (int * string) list) (f: string -> int ref -> 'a) : 'a =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let reqCount = ref 0

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                let n = System.Threading.Interlocked.Increment reqCount
                let status, body = script.[min (n - 1) (script.Length - 1)]
                let resp = ctx.Response
                resp.StatusCode <- status

                if status < 300 then
                    resp.ContentType <- "text/event-stream"

                let bytes = Text.Encoding.UTF8.GetBytes body
                resp.OutputStream.Write(bytes, 0, bytes.Length)
                resp.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        f (prefix.TrimEnd('/')) reqCount
    finally
        listener.Stop()

let private chatgptModel (baseUrl: string) (authPath: string) =
    let far = DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()

    File.WriteAllText(
        authPath,
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct"}}"""
            (jwtWithExp far "acct")
    )

    let cfg =
        Config.parse (
            sprintf
                """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","baseUrl":%s,"contextWindow":200000,"authFile":%s}}}}"""
                (jstr baseUrl)
                (jstr authPath)
        )

    ModelAdapter.fromConfig (FileBlobStore.create (tmp ())) ignore ignore cfg

let ``real adapter: a transient (non-terminal) 429 is retried within budget, then succeeds`` () =
    withScriptedListener
        [ (429, """{"error":"rate limited, please slow down"}""")
          (200, responsesSay "ok after backoff") ]
        (fun baseUrl reqCount ->
            let m = chatgptModel baseUrl (Path.Combine(tmp (), "auth.json"))
            let reply = (m.respond chatgptPrompt System.Threading.CancellationToken.None).Result

            Expect.stringContains
                (reply.text)
                ("ok after backoff")
                "a transient 429 (no hard-limit markers) is retried within budget and then succeeds"

            Expect.isTrue (reqCount.Value >= 2) "the transient 429 was retried (server saw >= 2 requests)")

let ``real adapter: a 401 on the api-key path surfaces honestly and is not retried`` () =
    withScriptedListener [ (401, """{"error":"unauthorized"}""") ] (fun baseUrl reqCount ->
        // the api-key Responses path has no refresh hook (onUnauthorized = None) → a 401 must propagate, not retry/loop
        let b = mkHarnessF (responsesModel baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no reply is fabricated on a 401"

        Expect.contains
            (b.notices)
            (ModelUnavailable)
            "a 401 on the api-key path surfaces as the honest unreachable notice"

        Expect.isFalse (live.state.active) "the loop comes to rest, not looping"
        Expect.equal (reqCount.Value) (1) "the api-key path does not retry a 401 (no refresh hook)")

let ``real adapter: a persistent 401 on the subscription path retries exactly once, then surfaces an error`` () =
    withScriptedListener [ (401, """{"error":"token expired"}""") ] (fun baseUrl reqCount ->
        let authPath = Path.Combine(tmp (), "auth.json")
        let far = DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()

        File.WriteAllText(
            authPath,
            sprintf
                """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct"}}"""
                (jwtWithExp far "acct")
        )

        let fakeRefresh (_: string) =
            Task.FromResult(
                CodexAuth.Refreshed(
                    { accessToken = jwtWithExp (far + 1L) "acct"
                      refreshToken = "rt2"
                      accountId = "acct"
                      expiresAt = DateTimeOffset.UtcNow.AddHours 1.0 }
                    : CodexAuth.Tokens
                )
            )

        let src = CodexAuth.createSourceWith fakeRefresh authPath "galatea" |> Option.get

        let m =
            OpenAiResponses.createWithAuth
                "openai-chatgpt"
                "gpt-5.5"
                baseUrl
                src.headers
                src.bindingKey
                src.sessionId
                src.onUnauthorized
                (FileBlobStore.create (tmp ()))
                None
                (Some "xhigh")
                ignore
                ignore

        let threw =
            try
                (m.respond chatgptPrompt System.Threading.CancellationToken.None).Result
                |> ignore

                false
            with _ ->
                true

        Expect.isTrue (threw) "a persistent 401 (refresh didn't help) surfaces an error"
        Expect.equal (reqCount.Value) (2) "exactly ONE retry after refresh (2 requests) — it does not loop")

let ``real adapter: fromConfig recovers a 401 by adopting a peer-refreshed on-disk token (full wiring, offline)`` () =
    // Exercises the PRODUCTION path fromConfig → createSource → createWithAuth → src.onUnauthorized (a regression that
    // dropped that wiring or passed `ignore` would compile and pass every other test). Offline: the "peer" writes a
    // strictly-newer usable token to disk, so refreshNow adopts it with NO network refresh.
    let authPath = Path.Combine(tmp (), "auth.json")
    let far = DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()
    let older = jwtWithExp far "acct"
    let newer = jwtWithExp (far + 1000000L) "acct"

    File.WriteAllText(
        authPath,
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct"}}"""
            older
    )

    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let reqCount = ref 0
    let auths = ResizeArray<string>()

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                let n = System.Threading.Interlocked.Increment reqCount

                (match ctx.Request.Headers.["Authorization"] with
                 | null -> ()
                 | v -> auths.Add v)

                let resp = ctx.Response

                if n = 1 then
                    File.WriteAllText(
                        authPath,
                        sprintf
                            """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt2","account_id":"acct"}}"""
                            newer
                    ) // a peer refreshed

                    resp.StatusCode <- 401
                    let b = Text.Encoding.UTF8.GetBytes """{"error":"expired"}"""
                    resp.OutputStream.Write(b, 0, b.Length)
                    resp.OutputStream.Close()
                else
                    resp.ContentType <- "text/event-stream"
                    let b = Text.Encoding.UTF8.GetBytes(responsesSay "recovered via disk")
                    resp.OutputStream.Write(b, 0, b.Length)
                    resp.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        let cfg =
            Config.parse (
                sprintf
                    """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","baseUrl":%s,"contextWindow":200000,"authFile":%s}}}}"""
                    (jstr (prefix.TrimEnd('/')))
                    (jstr authPath)
            )

        let m = ModelAdapter.fromConfig (FileBlobStore.create (tmp ())) ignore ignore cfg
        let reply = (m.respond chatgptPrompt System.Threading.CancellationToken.None).Result

        Expect.stringContains
            (reply.text)
            ("recovered via disk")
            "fromConfig's 401 hook recovered by adopting the peer-refreshed on-disk token"

        Expect.equal (reqCount.Value) (2) "exactly one retry"

        Expect.equal
            (auths.[1])
            ("Bearer " + newer)
            "the retry carried the newer on-disk token (adopted with NO network refresh)"
    finally
        listener.Stop()

let ``real adapter: the api-key Responses path sends PLAIN JSON (only the subscription path compresses)`` () =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let mutable contentEncoding = "absent"
    let raw = ResizeArray<byte>()

    let serve () =
        try
            let ctx = listener.GetContext()
            use ms = new IO.MemoryStream()
            ctx.Request.InputStream.CopyTo ms
            raw.AddRange(ms.ToArray())

            (match ctx.Request.Headers.["Content-Encoding"] with
             | null -> ()
             | v -> contentEncoding <- v)

            ctx.Response.ContentType <- "text/event-stream"
            let b = Text.Encoding.UTF8.GetBytes(responsesSay "ok")
            ctx.Response.OutputStream.Write(b, 0, b.Length)
            ctx.Response.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        // the api-key Responses provider (dialect "openai-responses") must NOT compress — OpenAI rejects Content-Encoding:
        // zstd on api.openai.com; only the ChatGPT-subscription backend accepts it
        let b = mkHarnessF (responsesModel (prefix.TrimEnd('/'))) [] ""
        hears b "hi" |> ignore

        Expect.equal
            (contentEncoding)
            ("absent")
            "the api-key Responses path sends plain JSON (no Content-Encoding: zstd)"

        Expect.stringContains
            (System.Text.Encoding.UTF8.GetString(raw.ToArray()))
            ("\"store\":false")
            "…and the body is the plain Responses request"
    finally
        listener.Stop()

let tests =
    testList
        "Galatea.App.ProviderEndToEndTests"
        [ testList
              "e2e"
              [ testCase
                    "real adapter: the openai-chatgpt request body is zstd-compressed and decompresses to the Responses JSON"
                    ``real adapter: the openai-chatgpt request body is zstd-compressed and decompresses to the Responses JSON``
                testCase
                    "real adapter: fromConfig recovers a 401 by adopting a peer-refreshed on-disk token (full wiring, offline)"
                    ``real adapter: fromConfig recovers a 401 by adopting a peer-refreshed on-disk token (full wiring, offline)``
                testCase
                    "real adapter: the api-key Responses path sends PLAIN JSON (only the subscription path compresses)"
                    ``real adapter: the api-key Responses path sends PLAIN JSON (only the subscription path compresses)``
                testCase
                    "real adapter: a 401 triggers a token refresh and exactly one retry (reactive recovery)"
                    ``real adapter: a 401 triggers a token refresh and exactly one retry (reactive recovery)``
                testCase
                    "real adapter: a terminal usage-limit 429 is NOT retried and surfaces the limit"
                    ``real adapter: a terminal usage-limit 429 is NOT retried and surfaces the limit``
                testCase
                    "real adapter: a transient (non-terminal) 429 is retried within budget, then succeeds"
                    ``real adapter: a transient (non-terminal) 429 is retried within budget, then succeeds``
                testCase
                    "real adapter: a 401 on the api-key path surfaces honestly and is not retried"
                    ``real adapter: a 401 on the api-key path surfaces honestly and is not retried``
                testCase
                    "real adapter: a persistent 401 on the subscription path retries exactly once, then surfaces an error"
                    ``real adapter: a persistent 401 on the subscription path retries exactly once, then surfaces an error``
                testCase
                    "real adapter, fake provider: fromConfig wires openai-chatgpt to the Responses wire via the codex session (not the stub)"
                    ``real adapter, fake provider: fromConfig wires openai-chatgpt to the Responses wire via the codex session (not the stub)``
                testCase
                    "real adapter: the openai-chatgpt request carries the subscription auth headers on the wire"
                    ``real adapter: the openai-chatgpt request carries the subscription auth headers on the wire``
                testCase
                    "real network: CodexAuth.refreshAt classifies the response (200 rotates, 4xx invalid_grant is permanent, transient is retryable)"
                    ``real network: CodexAuth.refreshAt classifies the response (200 rotates, 4xx invalid_grant is permanent, transient is retryable)``
                testCase
                    "real network: CodexAuth.refreshAt does NOT follow a redirect (never forwards the refresh_token)"
                    ``real network: CodexAuth.refreshAt does NOT follow a redirect (never forwards the refresh_token)``
                testCase
                    "real adapter, fake provider: the model greets back through the actual request/response path"
                    ``real adapter, fake provider: the model greets back through the actual request/response path``
                testCase
                    "real adapter, fake provider: the model calls a tool natively, then replies with its result"
                    ``real adapter, fake provider: the model calls a tool natively, then replies with its result``
                testCase
                    "real adapter: a transient 503 is retried with backoff, then succeeds"
                    ``real adapter: a transient 503 is retried with backoff, then succeeds``
                testCase
                    "real adapter, fake provider: a reply with only text (no tool call) becomes plain speech"
                    ``real adapter, fake provider: a reply with only text (no tool call) becomes plain speech``
                testCase
                    "real adapter, fake provider: Chat SSE accumulates content + tool-call args split across multiple chunks"
                    ``real adapter, fake provider: Chat SSE accumulates content + tool-call args split across multiple chunks``
                testCase
                    "real adapter, fake provider: the Responses API path greets back through the actual request/response path"
                    ``real adapter, fake provider: the Responses API path greets back through the actual request/response path``
                testCase
                    "real adapter, fake provider: the Responses SSE stream surfaces text deltas live to the UI"
                    ``real adapter, fake provider: the Responses SSE stream surfaces text deltas live to the UI``
                testCase
                    "real adapter, fake provider: the Responses API path calls a tool natively, then replies with its result"
                    ``real adapter, fake provider: the Responses API path calls a tool natively, then replies with its result``
                testCase
                    "real adapter, fake provider: a mid-stream response.failed errors honestly, never a fabricated reply"
                    ``real adapter, fake provider: a mid-stream response.failed errors honestly, never a fabricated reply``
                testCase
                    "real adapter, fake provider: terminal response.incomplete commits the partial message, not an error"
                    ``real adapter, fake provider: terminal response.incomplete commits the partial message, not an error``
                testCase
                    "real adapter, fake provider: response.incomplete with filtered content errors honestly"
                    ``real adapter, fake provider: response.incomplete with filtered content errors honestly``
                testCase
                    "real adapter, fake provider: incomplete Responses tool-call stream errors honestly"
                    ``real adapter, fake provider: incomplete Responses tool-call stream errors honestly``
                testCase
                    "real adapter, fake provider: the Responses reasoning path replays the encrypted reasoning item across a tool call"
                    ``real adapter, fake provider: the Responses reasoning path replays the encrypted reasoning item across a tool call``
                testCase
                    "real adapter, fake provider: fromConfig routes openai-responses to the Responses API path"
                    ``real adapter, fake provider: fromConfig routes openai-responses to the Responses API path``
                testCase
                    "real adapter, fake provider: fromConfig routes by explicit provider kind, not profile name"
                    ``real adapter, fake provider: fromConfig routes by explicit provider kind, not profile name``
                testCase
                    "real adapter, fake provider: fromConfig refuses OpenAI-compatible profiles without a context window"
                    ``real adapter, fake provider: fromConfig refuses OpenAI-compatible profiles without a context window``
                testCase
                    "real adapter, fake provider: resolve applies production discovery and gating"
                    ``real adapter, fake provider: resolve applies production discovery and gating``
                testCase
                    "real adapter, fake provider: the Anthropic SSE stream greets back and surfaces text deltas live"
                    ``real adapter, fake provider: the Anthropic SSE stream greets back and surfaces text deltas live``
                testCase
                    "real adapter, fake provider: the Anthropic SSE stream assembles a native tool_use, then replies"
                    ``real adapter, fake provider: the Anthropic SSE stream assembles a native tool_use, then replies``
                testCase
                    "real adapter, fake provider: an Anthropic classifier refusal (stop_reason) errors honestly, never a silent rest"
                    ``real adapter, fake provider: an Anthropic classifier refusal (stop_reason) errors honestly, never a silent rest``
                testCase
                    "real adapter, fake provider: a mid-stream Anthropic error event errors honestly, never a fabricated reply"
                    ``real adapter, fake provider: a mid-stream Anthropic error event errors honestly, never a fabricated reply``
                testCase
                    "real adapter, fake provider: a momentary 503 is retried within the budget, then succeeds"
                    ``real adapter, fake provider: a momentary 503 is retried within the budget, then succeeds``
                testCase
                    "real adapter, fake provider: the API key is re-resolved per request (uses rotation), not captured once"
                    ``real adapter, fake provider: the API key is re-resolved per request (uses rotation), not captured once``
                testCase
                    "real adapter, fake provider: a context-overflow 400 drops the oldest messages and retries"
                    ``real adapter, fake provider: a context-overflow 400 drops the oldest messages and retries``
                testCase
                    "real adapter, fake provider: a context overflow the newest message can't fit errors honestly (bounded, no infinite shrink)"
                    ``real adapter, fake provider: a context overflow the newest message can't fit errors honestly (bounded, no infinite shrink)``
                testCase
                    "real adapter, fake provider: a content-less completed stream is a silent rest, not an error"
                    ``real adapter, fake provider: a content-less completed stream is a silent rest, not an error``
                testCase
                    "real adapter, fake provider: content-less completed Chat and Responses streams are silent rest"
                    ``real adapter, fake provider: content-less completed Chat and Responses streams are silent rest``
                testCase
                    "real adapter, fake provider: streams without terminal completion return ModelError honestly, never silent-rest"
                    ``real adapter, fake provider: streams without terminal completion return ModelError honestly, never silent-rest``
                testCase
                    "real adapter, fake provider: Anthropic message_start then message_stop without message_delta errors"
                    ``real adapter, fake provider: Anthropic message_start then message_stop without message_delta errors``
                testCase
                    "real adapter, fake provider: malformed terminal tool-call streams return ModelError honestly"
                    ``real adapter, fake provider: malformed terminal tool-call streams return ModelError honestly``
                testCase
                    "real adapter, fake provider: malformed SSE data errors honestly even if a terminal event follows"
                    ``real adapter, fake provider: malformed SSE data errors honestly even if a terminal event follows``
                testCase
                    "real adapter, fake provider: OpenAI Chat refusal is speech; content-filter still errors"
                    ``real adapter, fake provider: OpenAI Chat refusal is speech; content-filter still errors``
                testCase
                    "real adapter, fake provider: Responses refusal streams are surfaced as model speech"
                    ``real adapter, fake provider: Responses refusal streams are surfaced as model speech`` ] ]
