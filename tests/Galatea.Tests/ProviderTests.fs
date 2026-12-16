module Galatea.Tests.ProviderTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Tests.EngineFixture
open Galatea.Tests.ProviderFixture

let private ct = CancellationToken.None
let private timeout = TimeSpan.FromSeconds 5.

let private kinds =
    [
        ProviderKind.OpenAI
        ProviderKind.ChatGpt
        ProviderKind.OpenAICompat
        ProviderKind.Anthropic
        ProviderKind.Gemini
    ]

let private defaults = Config.parseConfig "{}"B |> ok

let private config kind url =
    let p =
        {
            name = "test"
            kind = kind
            baseUrl = Some url
            apiKey = Some "access"
            keyFile = None
            authFile = None
            apiKeyEnv = None
        }

    { defaults with
        providers = [ p ]
        models =
            [
                {
                    name = "main"
                    provider = "test"
                    model = "m"
                }
                {
                    name = "backup"
                    provider = "test"
                    model = "fallback"
                }
            ]
        defaultModel = Some "main"
    }

let private tools =
    [
        {
            name = "read"
            schema = """{"type":"object","properties":{"path":{"type":"string"}}}"""
        }
    ]

let private empty =
    {
        systemPrefix = "system"
        summary = Some "recap"
        messages = [ Message.Prompt(User, "question", []) ]
    }

let private picture =
    {
        fileId = "img"
        bytes = 3L
        mimeType = "image/png"
    }

let private history id =
    [
        Message.ToolResults
            [
                {
                    callId = id
                    output =
                        { Fixtures.output "interrupted" with
                            isError = true
                        }
                }
            ]
        Message.Prompt(User, "followup", [ picture ])
        Message.Prompt(Notice, "notice", [])
    ]

let private context =
    { empty with
        messages =
            Message.Prompt(User, "question", [])
            :: Message.Model [ TurnBlock.Call(Fixtures.read "prev") ]
            :: history "prev"
    }

let private event name data =
    "event: " + name + "\r\ndata: " + data + "\r\n\r\n"

let private data s = "data: " + s + "\n\n"
let private doneSse = data "[DONE]"

let private responseText =
    event "response.output_text.delta" """{"delta":"hello"}"""

let private responseCall id args =
    event
        "response.output_item.done"
        (sprintf """{"item":{"type":"function_call","call_id":"%s","name":"read","arguments":"%s"}}""" id args)

let private responseDone =
    event
        "response.completed"
        """{"response":{"usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":6},"output_tokens":2}}}"""

let private chatFinish reason =
    data (sprintf """{"choices":[{"delta":{},"finish_reason":"%s"}]}""" reason)
    + data
        """{"choices":[],"usage":{"prompt_tokens":11,"prompt_tokens_details":{"cached_tokens":6},"completion_tokens":2}}"""
    + doneSse

let private anthropicBlock start deltas =
    event "content_block_start" ("{\"content_block\":" + start + "}")
    + (deltas
       |> List.map (fun d -> event "content_block_delta" ("{\"delta\":" + d + "}"))
       |> String.concat "")
    + event "content_block_stop" "{}"

type private Finish =
    | Text
    | Call
    | Truncated
    | Refusal

let private stream kind finish =
    match kind with
    | ProviderKind.OpenAI
    | ProviderKind.ChatGpt ->
        match finish with
        | Text -> responseText + responseDone
        | Call ->
            responseText
            + event "response.output_item.done" """{"item":{"type":"reasoning","encrypted_content":"sensitive"}}"""
            + responseCall "call" "{}"
            + responseDone
        | Truncated ->
            responseText
            + event "response.incomplete" """{"response":{"status":"incomplete"}}"""
        | Refusal ->
            event
                "response.completed"
                """{"response":{"output":[{"type":"message","content":[{"type":"refusal","refusal":"no"}]}]}}"""
    | ProviderKind.OpenAICompat ->
        data """{"choices":[{"delta":{"content":"hello"}}]}"""
        + match finish with
          | Text -> chatFinish "stop"
          | Call ->
              data
                  """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call","function":{"name":"re","arguments":"{"}}]}}]}"""
              + data """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"ad","arguments":"}"}}]}}]}"""
              + chatFinish "tool_calls"
          | Truncated -> chatFinish "length"
          | Refusal -> chatFinish "content_filter"
    | ProviderKind.Anthropic ->
        let reason =
            match finish with
            | Text -> "end_turn"
            | Call -> "tool_use"
            | Truncated -> "max_tokens"
            | Refusal -> "refusal"

        let thinking =
            anthropicBlock
                """{"type":"thinking","thinking":""}"""
                [
                    """{"type":"thinking_delta","thinking":"hidden"}"""
                    """{"type":"signature_delta","signature":"sensitive"}"""
                ]

        let tool =
            anthropicBlock
                """{"type":"tool_use","name":"read","id":"call","input":{}}"""
                [
                    """{"type":"input_json_delta","partial_json":"{"}"""
                    """{"type":"input_json_delta","partial_json":"}"}"""
                ]

        event "message_start" """{"message":{"usage":{"input_tokens":5,"cache_read_input_tokens":6}}}"""
        + (if finish = Call then
               thinking + anthropicBlock """{"type":"redacted_thinking","data":"opaque"}""" []
           else
               "")
        + anthropicBlock """{"type":"text"}""" [ """{"type":"text_delta","text":"hello"}""" ]
        + (if finish = Call then tool else "")
        + event "message_delta" (sprintf """{"delta":{"stop_reason":"%s"},"usage":{"output_tokens":2}}""" reason)
        + event "message_stop" "{}"
    | ProviderKind.Gemini ->
        let reason =
            match finish with
            | Text
            | Call -> "STOP"
            | Truncated -> "MAX_TOKENS"
            | Refusal -> "SAFETY"

        data """{"candidates":[{"content":{"parts":[{"text":"hello"}]}}]}"""
        + (if finish = Call then
               data
                   """{"candidates":[{"content":{"parts":[{"thoughtSignature":"sensitive","functionCall":{"name":"read","args":{}}}]}}]}"""
           else
               "")
        + data (
            sprintf
                """{"candidates":[{"finishReason":"%s"}],"usageMetadata":{"promptTokenCount":11,"cachedContentTokenCount":6,"candidatesTokenCount":2}}"""
                reason
        )

let private exchange server kind sse (pending: Task<'a>) =
    task {
        let! ctx = accept server
        let! raw = readBody ctx
        reply ctx 200 "text/event-stream" sse
        let! result = pending.WaitAsync timeout
        Expect.equal ctx.Request.HttpMethod "POST" "method"

        let path =
            match kind with
            | ProviderKind.Gemini ->
                equalHeader ctx "x-goog-api-key" "access"
                "/v1beta/models/m:streamGenerateContent?alt=sse"
            | ProviderKind.Anthropic ->
                equalHeader ctx "x-api-key" "access"
                equalHeader ctx "anthropic-version" "2023-06-01"
                "/v1/messages"
            | ProviderKind.OpenAI
            | ProviderKind.ChatGpt ->
                equalHeader ctx "Authorization" "Bearer access"
                "/responses"
            | ProviderKind.OpenAICompat ->
                equalHeader ctx "Authorization" "Bearer access"
                "/chat/completions"

        Expect.equal (getPath ctx) path "provider endpoint"
        return raw, result
    }

let private verifyRequest kind summary (raw: string) =
    use doc = JsonDocument.Parse raw
    let r = doc.RootElement
    let contains s = Expect.stringContains raw s "wire body"
    contains "AQID"
    contains "image/png"
    contains "interrupted"
    contains "followup"
    contains "notice"
    contains "read"
    Expect.isFalse (raw.Contains("$ref", StringComparison.Ordinal)) "flat"
    Expect.equal (raw.Contains("Next Concrete Step", StringComparison.Ordinal)) summary "summary prompt"

    let groups field parts =
        let history = getList field id r

        Expect.equal
            (List.map (getString "role") history)
            [
                "user"
                (if kind = ProviderKind.Gemini then "model" else "assistant")
                "user"
            ]
            "coalesced"

        let first = getList parts id history.Head
        Expect.equal (getString "text" first[0]) "recap" "summary first"
        Expect.equal (getString "text" first[1]) "question" "prompt after summary"
        let trailing = getList parts id history[2]
        Expect.equal (getString "text" trailing[1]) "followup" "after interrupted tool"
        trailing

    let firstTool = (getList "tools" id r).Head

    if kind <> ProviderKind.Gemini then
        Expect.isTrue (getBool "stream" r) "SSE"
        Expect.equal (getString "model" r) "m" "model id"

    match kind with
    | ProviderKind.OpenAI
    | ProviderKind.ChatGpt ->
        Expect.equal (getString "instructions" r) "system" "prefix"
        let inputs = getList "input" id r
        Expect.equal (getString "text" (getList "content" id inputs.Head).Head) "recap" "first user"
        Expect.equal (getString "type" inputs[2]) "function_call" "neutral call"
        Expect.equal (getString "type" inputs[3]) "function_call_output" "tool result"
        Expect.equal (getString "name" firstTool) "read" "flat"
        contains "input_image"
        contains "web_search"

        if summary then
            Expect.equal (getString "tool_choice" r) "none" "summary"
        else
            Expect.equal (r |> property "text" |> property "format" |> getString "type") "json_schema" "structured"
    | ProviderKind.OpenAICompat ->
        let msgs = getList "messages" id r
        Expect.equal (getString "content" msgs[0]) "system" "prefix"
        Expect.equal (getString "content" msgs[1]) "recap" "summary"
        Expect.equal (getString "role" msgs[4]) "tool" "tool result"
        Expect.equal (getString "tool_call_id" msgs[4]) "prev" "call"
        Expect.equal (getString "role" msgs[5]) "user" "user after tool"
        Expect.isTrue (property "stream_options" r |> getBool "include_usage") "usage"
        contains "image_url"
        contains "tool_calls"

        if summary then
            Expect.equal (getString "tool_choice" r) "none" "summary"
    | ProviderKind.Anthropic ->
        Expect.equal (getString "system" r) "system" "prefix"
        let tail = groups "messages" "content"
        Expect.equal (getString "type" tail[0]) "tool_result" "first"
        Expect.equal (getString "type" tail[2]) "image" "image"
        contains "input_schema"
        contains "web_search_20250305"

        if summary then
            Expect.equal (property "tool_choice" r |> getString "type") "none" "summary"
    | ProviderKind.Gemini ->
        let tail = groups "contents" "parts"
        Expect.equal (property "functionResponse" tail[0] |> getString "name") "read" "resolved from callId"
        contains "systemInstruction"
        contains "google_search"
        contains "inlineData"

        if summary then
            Expect.equal
                (r
                 |> property "toolConfig"
                 |> property "functionCallingConfig"
                 |> getString "mode")
                "NONE"
                "summary"
        else
            contains "responseSchema"
            contains "application/json"

let private fixture (dir: TempDir) kind url =
    File.WriteAllBytes(dir.Path "img", [| 1uy; 2uy; 3uy |])

    if kind = ProviderKind.ChatGpt then
        credentials (dir.Path "chatgpt/default.json") "https://auth.openai.com" "client" "person" 4102444800L

    new ProviderDispatcher(dir.Root, config kind url)

let private expectSynthetic (id: string) =
    Expect.stringStarts id "gemini_" "synthetic call ID"
    Expect.isTrue (fst (Guid.TryParseExact(id.Substring(7), "N"))) "unique suffix"

let private summaryTools kind =
    testCaseTask $"{kind} summary only disables tools declared on the wire"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use dispatch = fixture dir kind url

            for search in [ false; true ] do
                let opts =
                    { Providers.options dir.Root with
                        webSearch = search
                    }

                let! raw, answer =
                    Providers.summarize dispatch opts None empty [] ct
                    |> exchange listener kind (stream kind Text)

                Expect.isOk answer "summary"
                use doc = JsonDocument.Parse raw

                let has name =
                    fst (doc.RootElement.TryGetProperty(name: string))

                let declared = search && kind <> ProviderKind.OpenAICompat
                Expect.equal (has "tools") declared "search tools"
                Expect.equal (has "tool_choice") (declared && kind <> ProviderKind.Gemini) "search choice"
                Expect.isFalse (has "toolConfig") "no function declarations"
        }

let private summarySpend =
    testCaseTask "unusable summaries charge reported usage once and successful summaries return it"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.OpenAI
            use dispatch = fixture dir kind url
            let spend = ResizeArray<Usage>()

            let summarize body =
                Providers.summarize dispatch (Providers.options dir.Root) (Some spend.Add) empty tools ct
                |> exchange listener kind body

            for body in
                [
                    event "response.refusal.delta" """{"delta":"no"}""" + responseDone
                    responseDone
                    responseCall "x" "{}" + responseDone
                    responseText + responseDone.Replace("response.completed", "response.incomplete")
                ] do
                let! _, result = summarize body
                Expect.isError result "no usable summary"
                Expect.sequenceEqual spend [ Fixtures.usage ] "charged failed summary"
                spend.Clear()

            let! _, result = summarize (responseText + responseDone)
            Expect.equal result (Ok("hello", Some Fixtures.usage)) "caller accounts for success"
            Expect.isEmpty spend "no double charge"
        }

let private emptyPrompts =
    testCaseTask "a lone empty prompt still renders a nonempty user turn"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server

            let ctx =
                { empty with
                    summary = None
                    messages = [ Message.Prompt(User, "", []) ]
                }

            for kind, field, parts in
                [
                    ProviderKind.Anthropic, "messages", "content"
                    ProviderKind.Gemini, "contents", "parts"
                ] do
                use dispatch = fixture dir kind url

                let! raw, answer =
                    Providers.infer dispatch (Providers.options dir.Root) ctx [] ct
                    |> exchange listener kind (stream kind Text)

                Expect.isOk answer "completion"
                use doc = JsonDocument.Parse raw
                let user = getList field id doc.RootElement |> List.exactlyOne
                Expect.equal (getString "role" user) "user" "role"
                Expect.isNotEmpty (getList parts (getString "text") user |> List.exactlyOne) "placeholder"
        }

let private dialect kind =
    testCaseTask $"{kind} streams calls and usage, renders context, summarizes and classifies stops"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use dispatch = fixture dir kind url
            let deltas = ResizeArray<string>()

            let opts =
                { Providers.options dir.Root with
                    webSearch = true
                    jsonSchema = Some """{"type":"object"}"""
                    emitDelta = deltas.Add
                }

            let infer finish =
                Providers.infer dispatch opts context tools ct
                |> exchange listener kind (stream kind finish)

            let! raw, result = infer Call
            verifyRequest kind false raw
            Expect.equal (List.ofSeq deltas) [ "hello" ] "delta"
            let turn, spend = ok result
            Expect.equal spend (Some Fixtures.usage) "usage with cache"

            match turn with
            | TurnContent.ToolCalls blocks ->
                let calls =
                    blocks
                    |> List.choose (function
                        | TurnBlock.Call c -> Some c
                        | TurnBlock.Content _ -> None)

                let callId = (List.exactlyOne calls).id

                if kind = ProviderKind.Gemini then
                    expectSynthetic callId
                else
                    Expect.equal callId "call" "provider ID"

                Expect.equal calls [ Fixtures.read callId ] "assembled tool"

                let replay blocks =
                    let ctx =
                        { empty with
                            messages = Message.Model blocks :: history callId
                        }

                    Providers.infer dispatch { opts with emitDelta = ignore } ctx tools ct
                    |> exchange listener kind (stream kind Text)

                let! native, answer = replay blocks
                Expect.isOk answer "replayed"

                if kind <> ProviderKind.OpenAICompat then
                    Expect.stringContains native "sensitive" "matching scope replays native"

                    for change in
                        [
                            (fun (s: ReplayScope) -> { s with provider = "different" })
                            (fun s -> { s with model = "different" })
                            (fun s -> { s with prefixDigest = None })
                            (fun s -> { s with accountDigest = "different" })
                        ] do
                        let mismatch =
                            blocks
                            |> List.map (function
                                | TurnBlock.Content(ContentBlock.Opaque(scope, payload)) ->
                                    TurnBlock.Content(ContentBlock.Opaque(change scope, payload))
                                | (TurnBlock.Content(ContentBlock.Text _) | TurnBlock.Call _) as b -> b)

                        let! safe, result = replay mismatch
                        Expect.isOk result "cross-scope replay"
                        Expect.isFalse (safe.Contains("sensitive", StringComparison.Ordinal)) "stripped"
                        Expect.stringContains safe "hello" "neutral text retained"
                        Expect.stringContains safe callId "neutral tool retained"
            | TurnContent.FinalText _
            | TurnContent.Truncated _
            | TurnContent.Refused _ -> failtest "expected tools"

            let! summary, summarized =
                Providers.summarize dispatch opts None context tools ct
                |> exchange listener kind (stream kind Text)

            verifyRequest kind true summary
            Expect.equal summarized (Ok("hello", Some Fixtures.usage)) "summary and spend"
            Expect.equal deltas.Count 1 "private summary"
            let! _, short = infer Truncated

            match fst (ok short) with
            | TurnContent.Truncated [ ContentBlock.Text "hello" ] -> ()
            | _ -> failtest "expected truncated"

            let! _, blocked = infer Refusal

            match fst (ok blocked) with
            | TurnContent.Refused _ -> ()
            | _ -> failtest "expected refusal"
        }


let private transport =
    testCaseTask "302 never follows, cookies never return, and local compat needs no key"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use dispatch = fixture dir ProviderKind.OpenAI url

            let infer () =
                Providers.infer dispatch (Providers.options dir.Root) empty [] ct

            let first = infer ()
            let! request = accept listener
            equalHeader request "Authorization" "Bearer access"
            let! _ = readBody request
            request.Response.RedirectLocation <- url + "leak"
            request.Response.Headers.Add("Set-Cookie", "sid=secret; Path=/")
            reply request 302 "text/plain" ""
            let! refused = first.WaitAsync timeout
            Expect.isError refused "redirect refused without following"
            let second = infer ()
            let! next = accept listener
            Expect.equal (getPath next) "/responses" "never hit redirect"
            Expect.isNull next.Request.Headers["Cookie"] "no cookies"
            let! _ = readBody next
            reply next 200 "text/event-stream" (responseText + responseDone)
            let! answer = second
            Expect.isOk answer "second request"
            let local = config ProviderKind.OpenAICompat url
            use handler = new HttpClientHandler()

            use compat =
                new ProviderDispatcher(
                    dir.Root,
                    { local with
                        providers =
                            [
                                { local.providers.Head with
                                    apiKey = None
                                }
                            ]
                    },
                    handler
                )

            let pending = Providers.infer compat (Providers.options dir.Root) empty [] ct
            let! request = accept listener
            Expect.isFalse handler.UseCookies "injected handler cookies"
            Expect.isFalse handler.AllowAutoRedirect "injected handler redirect"
            Expect.isNull request.Request.Headers["Authorization"] "optional auth"
            let! _ = readBody request
            reply request 200 "text/event-stream" (stream ProviderKind.OpenAICompat Text)
            let! localResult = pending
            Expect.isOk localResult "keyless"
        }

let private backoff =
    testCaseTask "one slot serves a sibling during Retry-After, then exhausts 5xx and switches model"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use gate = new SemaphoreSlim(1, 1)

            use dispatch =
                new ProviderDispatcher(dir.Root, config ProviderKind.OpenAI url, gate = gate)

            let opts =
                { Providers.options dir.Root with
                    fallbackModels = [ "backup" ]
                }

            let first = Providers.infer dispatch opts empty [] ct
            let! limited = accept listener
            let! _ = readBody limited
            Expect.equal gate.CurrentCount 0 "pending HTTP holds gate"

            // The image does not exist until after the sibling has queued.
            let sibling =
                Providers.infer
                    dispatch
                    opts
                    { empty with
                        systemPrefix = "sibling"
                        messages = [ Message.Prompt(User, "later", [ picture ]) ]
                    }
                    []
                    ct

            Expect.isFalse sibling.IsCompleted "image loading waits for admission"
            dir.Write picture.fileId "abc" |> ignore
            limited.Response.Headers.Add("Retry-After", "1")
            let timer = Diagnostics.Stopwatch.StartNew()
            reply limited 429 "application/json" "{}"
            let! next = accept listener
            let! body = readBody next
            Expect.stringContains body "sibling" "sibling admitted during backoff"
            Expect.stringContains body "YWJj" "image read after admission"
            Expect.isLessThan timer.Elapsed.TotalMilliseconds 950. "semaphore released before sleeping"
            reply next 200 "text/event-stream" (responseText + responseDone)
            let! second = sibling.WaitAsync timeout
            Expect.isOk second "sibling"

            for status in [ 503; 500; 200 ] do
                let! request = accept listener
                let! raw = readBody request
                Expect.isGreaterThanOrEqual timer.Elapsed.TotalMilliseconds 950. "respected Retry-After"
                use doc = JsonDocument.Parse raw
                Expect.equal (getString "model" doc.RootElement) (if status = 200 then "fallback" else "m") "candidate"

                if status = 200 then
                    reply request 200 "text/event-stream" (responseText + responseDone)
                else
                    reply request status "application/json" "{}"

            let! recovered = first.WaitAsync timeout
            Expect.isOk recovered "fallback completed"
            Expect.equal gate.CurrentCount 1 "slot returned"
        }

let private errors =
    testCaseTask "only context overflow reaches compaction, partial output and invalid calls never retry or fail over"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use dispatch = fixture dir ProviderKind.OpenAI url

            let ask status body =
                task {
                    let opts =
                        { Providers.options dir.Root with
                            fallbackModels = [ "backup" ]
                        }

                    let pending = Providers.infer dispatch opts empty tools ct
                    let! request = accept listener
                    let! _ = readBody request
                    reply request status "text/event-stream" body
                    return! pending.WaitAsync timeout
                }

            for status, body in
                [
                    413, ""
                    400, "Maximum context length exceeded"
                    400, "prompt is too long"
                    400, "exceeds the maximum"
                    400, "input length and `max_tokens` exceed context limit"
                    400, "input plus max_tokens exceeds context limit"
                    200, event "response.failed" """{"response":{"error":{"code":"context_length_exceeded"}}}"""
                    200, event "error" """{"error":{"code":400,"message":"input is too long"}}"""
                ] do
                match! ask status body with
                | Error(InferError.ContextLimit _) -> ()
                | other -> failtestf "expected context error, got %O" other

            let busy = event "error" """{"error":{"code":"server_error"}}"""
            let partial = event "response.function_call_arguments.delta" """{"delta":"{"}"""

            for status, body in
                [
                    400, "invalid model"
                    400, "max_output_tokens exceeds the maximum"
                    401, "invalid API key"
                    200, responseText + busy
                    200, partial + busy
                    200, partial + responseDone
                    200,
                    event "response.function_call_arguments.done" """{"arguments":"{\"a\":1}"}"""
                    + responseCall "x" "{}"
                    + responseDone
                    200, responseCall "x" "{" + responseDone
                    200, responseCall " " "{}" + responseDone
                    200, responseCall "x" "{}" + responseCall "x" "{}" + responseDone
                    200, responseCall "x" "[]" + responseDone
                    200, responseText + doneSse
                    200, data "invalid"
                ] do
                match! ask status body with
                | Error(InferError.Other _) -> ()
                | other -> failtestf "expected unretryable error, got %O" other
        }

let private terminalCalls =
    testCaseTask "Responses reconciles completed calls against explicit terminal output"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.OpenAI
            use dispatch = fixture dir kind url

            let infer body =
                Providers.infer dispatch (Providers.options dir.Root) empty tools ct
                |> exchange listener kind body

            let call = responseCall "x" "{}"

            let terminal items =
                event "response.completed" (sprintf """{"response":{"output":[%s]}}""" items)

            let item =
                """{"type":"function_call","call_id":"x","name":"read","arguments":"{}","status":"completed"}"""

            for body in
                [
                    call + terminal (item.Replace("completed", "incomplete"))
                    call + terminal (item.Replace("function_call", "message"))
                    call + terminal (item.Replace("read", "other"))
                    call + terminal ""
                    call + responseCall "y" "{}" + terminal item
                ] do
                let! _, result = infer body
                Expect.isError result "conflicting or omitted call"

            for ending in [ responseDone; terminal item ] do
                let! _, result = infer (call + ending)
                let turn, _ = ok result
                Expect.isTrue turn.IsToolCalls "absent output or matching call preserves the streamed call"
        }

let private incremental =
    testCaseTask "emits UTF-8 deltas before terminal event and releases the slot on cancellation"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use gate = new SemaphoreSlim(1, 1)

            use dispatch =
                new ProviderDispatcher(dir.Root, config ProviderKind.OpenAI url, gate = gate)

            let got =
                TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

            use caller = new CancellationTokenSource(timeout)

            let opts =
                { Providers.options dir.Root with
                    emitDelta = got.SetResult
                }

            let pending = Providers.infer dispatch opts empty tools caller.Token
            let! request = accept listener
            let! _ = readBody request
            request.Response.SendChunked <- true
            request.Response.ContentType <- "text/event-stream"
            let output = request.Response.OutputStream

            let s =
                bytes "event: response.output_text.delta\r\ndata: {\r\ndata: \"delta\":\"中文\"}\r\n\r\n"

            do! output.WriteAsync(s.AsMemory(), ct)
            do! output.FlushAsync ct
            let! delta = got.Task.WaitAsync timeout
            Expect.equal delta "中文" "multiline delta"
            Expect.isFalse pending.IsCompleted "incremental"
            caller.Cancel()

            try
                let! _ = pending.WaitAsync timeout
                failtest "ignored cancellation"
            with :? OperationCanceledException ->
                ()

            request.Response.Close()
            Expect.equal gate.CurrentCount 1 "released"
        }

let private distinct =
    testCaseTask "parallel and successive Gemini calls without IDs and interleaved Compat indices stay distinct"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server

            let check kind ctx sse =
                task {
                    use dispatch = fixture dir kind url

                    let! _, answer =
                        Providers.infer dispatch (Providers.options dir.Root) ctx tools ct
                        |> exchange listener kind sse

                    match fst (ok answer) with
                    | TurnContent.ToolCalls [ TurnBlock.Call a; TurnBlock.Call b ] ->
                        Expect.notEqual a.id b.id "parallel IDs"
                        Expect.equal (a.args, b.args) ("{}", "{}") "args"
                        return a.id, b.id
                    | TurnContent.ToolCalls _
                    | TurnContent.FinalText _
                    | TurnContent.Truncated _
                    | TurnContent.Refused _ -> return failtest "missing tools"
                }

            let! a, b =
                check
                    ProviderKind.Gemini
                    empty
                    (data
                        """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"read","args":{}}},{"functionCall":{"name":"read","args":{}}}]},"finishReason":"STOP"}]}""")

            let next =
                { empty with
                    messages =
                        [
                            Message.Model [ TurnBlock.Call(Fixtures.read a); TurnBlock.Call(Fixtures.read b) ]
                            Message.ToolResults [ Fixtures.result a; Fixtures.result b ]
                        ]
                }

            let! c, explicitId =
                check
                    ProviderKind.Gemini
                    next
                    (data
                        """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"read","args":{}}},{"functionCall":{"id":"gemini_0","name":"read","args":{}}}]},"finishReason":"STOP"}]}""")

            List.iter expectSynthetic [ a; b; c ]
            Expect.equal (Set.ofList [ a; b; c ]).Count 3 "unique across turns"
            Expect.equal explicitId "gemini_0" "preserve supplied ID"

            let! ids =
                check
                    ProviderKind.OpenAICompat
                    empty
                    (data
                        """{"choices":[{"delta":{"tool_calls":[{"index":1,"id":"b","function":{"name":"read","arguments":"{"}},{"index":0,"id":"a","function":{"name":"read","arguments":"{}"}}]}}]}"""

                     + data """{"choices":[{"delta":{"tool_calls":[{"index":1,"function":{"arguments":"}"}}]}}]}"""
                     + chatFinish "tool_calls")

            Expect.equal ids ("a", "b") "compat indices"
        }

let private limits =
    testList
        "unit.providers"
        [
            testCaseTask "SSE stops at DONE, resets event fields and bounds lines before allocating strings"
            <| fun () ->
                task {
                    let frames = ResizeArray<ProviderCommon.SseEvent>()

                    let parse raw =
                        task {
                            use stream = new MemoryStream(bytes raw)

                            do!
                                ProviderCommon.readSseEvents
                                    stream
                                    (fun e ->
                                        frames.Add e
                                        false)
                                    ct
                        }

                    do!
                        parse
                            ": ping\r\nevent: first\r\ndata: a\r\ndata:b\r\n\r\ndata: next\n\ndata: [DONE]\n\ndata: ignored\n\n"

                    Expect.equal
                        (frames |> Seq.map (fun e -> e.event, e.data) |> Seq.toList)
                        [ "first", "a\nb"; "", "next" ]
                        "events"

                    try
                        do! parse ("data: " + String('x', 4 * 1024 * 1024))
                        failtest "oversize event accepted"
                    with :? JsonException ->
                        ()
                }
            test "deterministic estimate and valid calls only" {
                let estimate = Providers.estimateTokens context tools
                Expect.equal estimate (Providers.estimateTokens context tools) "deterministic"
                Expect.isGreaterThan estimate (Providers.estimateTokens empty []) "image + tools"
                Expect.isError (ProviderCommon.validate (TurnContent.ToolCalls [], None)) "missing call"

                Expect.isError
                    (ProviderCommon.validate (
                        TurnContent.ToolCalls [ TurnBlock.Content(ContentBlock.Text "only") ],
                        None
                    ))
                    "only text"
            }
            testSequenced
            <| test "inline and host-only env sources round-trip without reaching child tools" {
                let name = "GALATEA_TEST_PROVIDER_KEY"
                let before = Environment.GetEnvironmentVariable name

                try
                    Environment.SetEnvironmentVariable(name, "host-key")

                    let raw =
                        """{"providers":[{"name":"a","kind":"openai","apiKeyEnv":"GALATEA_TEST_PROVIDER_KEY"},{"name":"b","kind":"gemini","apiKey":"inline-key"}]}"""

                    let config = Config.parseConfig (bytes raw) |> ok
                    Expect.equal (Config.serializeConfig config |> Config.parseConfig) (Ok config) "preserved"
                    let resolve = ProviderCommon.resolveApiKey "/unused"
                    Expect.equal (resolve config.providers[0]) (Ok(Some "host-key")) "env"
                    Expect.equal (resolve config.providers[1]) (Ok(Some "inline-key")) "inline"
                    Expect.isFalse (Map.containsKey name (Config.currentLaunchEnv ())) "excluded"
                    Environment.SetEnvironmentVariable(name, null)

                    Expect.equal
                        (resolve config.providers[0])
                        (Error "Missing or invalid API key for 'a'. Set key_file, apiKeyEnv or apiKey.")
                        "missing"
                finally
                    Environment.SetEnvironmentVariable(name, before)
            }
        ]

let private files =
    test "owner-only no-follow key files and bounded safe image reads" {
        use dir = new TempDir()
        let path = dir.Write "keys/test" "secret\n"
        let p = (config ProviderKind.OpenAI "").providers.Head

        let key name =
            ProviderCommon.resolveApiKey dir.Root { p with keyFile = Some name }

        File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)

        for name in [ "test"; "keys/test"; path ] do
            Expect.equal (key name) (Ok(Some "secret")) "file precedence"

        Directory.CreateSymbolicLink(dir.Path "var", dir.Path "keys") |> ignore
        let rooted = dir.Path "var/test"
        Expect.equal (key rooted) (Ok(Some "secret")) "rooted path under a symlink"
        Expect.isError (key "var/test") "relative traversal stays no-follow"
        File.CreateSymbolicLink(dir.Path "keys/alias", path) |> ignore
        Expect.isError (key "alias") "symlink"
        Expect.isError (key (dir.Path "var/alias")) "rooted symlink leaf"

        for permissions in [ 0o644; 0o2600 ] do
            File.SetUnixFileMode(path, enum<UnixFileMode> permissions)
            Expect.isError (key rooted) "mode"

        let image = ProviderCommon.loadImages dir.Root

        let reject media =
            Expect.isError (Storage.protect (fun () -> image media)) "unsafe image"

        reject { picture with fileId = "../test" }
        reject { picture with fileId = "keys/alias" }
        use sparse = File.Create(dir.Path "img")
        sparse.SetLength(9L * 1024L * 1024L)
        sparse.Close()
        reject picture

        let large =
            { picture with
                bytes = 9L * 1024L * 1024L
            }

        image large |> ignore
        reject large
    }

let private imageBudget =
    testCaseTask "only cumulative image overflow requests compaction"
    <| fun () ->
        task {
            use dir = new TempDir()

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, _) =
                        failtest "invalid images reached transport"
                }

            use dispatch =
                new ProviderDispatcher(dir.Root, config ProviderKind.OpenAI "https://test.invalid", handler)

            let infer messages =
                Providers.infer dispatch (Providers.options dir.Root) { empty with messages = messages } [] ct

            let prompt image = Message.Prompt(User, "", [ image ])
            let limit = 16L * 1024L * 1024L

            let large =
                { picture with
                    fileId = "large"
                    bytes = limit
                }

            let resize size =
                use sparse = File.Create(dir.Path large.fileId)
                sparse.SetLength size

            resize limit
            dir.Write picture.fileId "abc" |> ignore

            let history =
                [
                    prompt picture
                    Message.Model [ TurnBlock.Content(ContentBlock.Text "ok") ]
                    prompt large
                ]

            match! infer history with
            | Error(InferError.ContextLimit _) -> ()
            | other -> failtestf "expected image context limit, got %O" other

            resize (limit + 1L)

            for media in
                [
                    { picture with fileId = "missing" }
                    large
                    { large with bytes = limit + 1L }
                ] do
                match! infer [ prompt media ] with
                | Error(InferError.Other _) -> ()
                | other -> failtestf "expected single image error, got %O" other
        }

let private anthropicUsage =
    testCaseTask "Anthropic partial usage deltas retain the stop reason and both cache counts"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Anthropic
            use dispatch = fixture dir kind url

            let sse =
                event
                    "message_start"
                    """{"message":{"usage":{"input_tokens":1,"cache_read_input_tokens":5,"cache_creation_input_tokens":3}}}"""
                + anthropicBlock """{"type":"text","text":"hello"}""" []
                + event "message_delta" """{"delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":2}}"""
                + event "message_delta" """{"delta":{},"usage":{"cache_read_input_tokens":6}}"""
                + event "message_delta" """{"delta":{},"usage":{"output_tokens":2}}"""
                + event "message_stop" "{}"

            let! _, answer =
                Providers.infer dispatch (Providers.options dir.Root) empty [] ct
                |> exchange listener kind sse

            Expect.equal (ok answer) (Fixtures.final "hello", Some Fixtures.usage) "retained counts and stop"
        }

let private nativeSearch =
    testCaseTask "Anthropic search arguments replay only in the original prefix and never become local calls"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Anthropic
            use dispatch = fixture dir kind url

            let opts =
                { Providers.options dir.Root with
                    webSearch = true
                }

            let search =
                anthropicBlock
                    """{"type":"server_tool_use","name":"web_search","id":"srv","input":{}}"""
                    [
                        """{"type":"input_json_delta","partial_json":"{\"query\":"}"""
                        """{"type":"input_json_delta","partial_json":"\"example\"}"}"""
                    ]
                + anthropicBlock """{"type":"web_search_tool_result","tool_use_id":"srv","content":[]}""" []
                + anthropicBlock """{"type":"text","text":"answer"}""" []
                + event "message_delta" """{"delta":{"stop_reason":"end_turn"}}"""
                + event "message_stop" "{}"

            let! _, answer =
                Providers.infer dispatch opts empty tools ct |> exchange listener kind search

            match fst (ok answer) with
            | TurnContent.FinalText blocks ->
                let follow prefix =
                    let ctx =
                        { empty with
                            systemPrefix = prefix
                            messages =
                                [
                                    Message.Model(List.map TurnBlock.Content blocks)
                                    Message.Prompt(User, "next", [])
                                ]
                        }

                    Providers.infer dispatch opts ctx tools ct
                    |> exchange listener kind (stream kind Text)

                let! native, _ = follow empty.systemPrefix
                Expect.stringContains native "example" "partial search arguments merged"
                let! stripped, _ = follow "new prefix"
                Expect.isFalse (stripped.Contains("server_tool_use", StringComparison.Ordinal)) "server block removed"
                Expect.stringContains stripped "answer" "preserves neutral answer"
            | TurnContent.Truncated _
            | TurnContent.Refused _
            | TurnContent.ToolCalls _ -> failtest "expected native tool result"
        }

let tests =
    testList
        "providers"
        [
            limits
            testList
                "integration.providers"
                [
                    yield! List.map dialect kinds
                    yield! List.map summaryTools kinds
                    summarySpend
                    emptyPrompts
                    anthropicUsage
                    imageBudget
                    transport
                    backoff
                    incremental
                    errors
                    terminalCalls
                    distinct
                    nativeSearch
                    files
                ]
        ]
