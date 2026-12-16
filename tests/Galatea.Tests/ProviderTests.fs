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

type private SingleByteStream(data: byte[]) =
    inherit MemoryStream(data)

    override _.ReadAsync(target: Memory<byte>, token) =
        base.ReadAsync(target.Slice(0, 1), token)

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
                    contextWindow = None
                    maxOutputTokens = None
                    reasoningEffort = None
                    webSearch = false
                    model = "m"
                }
                {
                    name = "backup"
                    provider = "test"
                    contextWindow = None
                    maxOutputTokens = None
                    reasoningEffort = None
                    webSearch = false
                    model = "fallback"
                }
            ]
        defaultModel = Some "main"
    }

let private tools =
    [
        {
            name = "read"
            description = "Read a file."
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

let private startStep index step =
    data (sprintf """{"event_type":"step.start","index":%d,"step":%s}""" index step)

let private stepDelta index delta =
    event "step.delta" (sprintf """{"index":%d,"delta":%s}""" index delta)

let private stopStep index =
    data (sprintf """{"type":"step.stop","index":%d}""" index)

let private geminiDone status =
    data (
        sprintf
            """{"event_type":"interaction.completed","interaction":{"status":"%s","usage":{"total_input_tokens":100,"total_tool_use_tokens":50,"total_cached_tokens":0,"total_output_tokens":25,"total_thought_tokens":0,"total_tokens":125}}}"""
            status
    )

let private geminiText =
    startStep 0 """{"type":"model_output"}"""
    + stepDelta 0 """{"type":"text","text":"hello"}"""
    + stopStep 0

let private geminiCall index id =
    startStep index (sprintf """{"type":"function_call","name":"read","id":"%s","arguments":{}}""" id)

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
        data """{"event_type":"interaction.created","interaction":{"status":"in_progress"}}"""
        + event "interaction.status_update" """{"status":"in_progress"}"""
        + geminiText
        + match finish with
          | Text -> geminiDone "completed"
          | Call ->
              startStep 1 """{"type":"thought"}"""
              + stepDelta 1 """{"type":"thought_summary","content":{"type":"text","text":"summary"}}"""
              + stepDelta 1 """{"type":"thought_signature","signature":"sensitive"}"""
              + stopStep 1
              + geminiCall 2 "call"
              + stepDelta 2 """{"type":"arguments_delta","arguments":"{"}"""
              + stepDelta 2 """{"type":"arguments_delta","arguments":"}"}"""
              + stopStep 2
              + geminiDone "requires_action"
          | Truncated -> geminiDone "incomplete"
          | Refusal -> geminiDone "failed"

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
                "/v1beta/interactions"
            | ProviderKind.Anthropic ->
                equalHeader ctx "x-api-key" "access"
                equalHeader ctx "anthropic-version" "2026-10-21"
                Expect.isNull ctx.Request.Headers["anthropic-beta"] "GA headers"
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

        Expect.equal (List.map (getString "role") history) [ "user"; "assistant"; "user" ] "coalesced"

        let first = getList parts id history.Head
        Expect.equal (getString "text" first[0]) "recap" "summary first"
        Expect.equal (getString "text" first[1]) "question" "prompt after summary"
        let trailing = getList parts id history[2]
        Expect.equal (getString "text" trailing[1]) "followup" "after interrupted tool"
        trailing

    let firstTool = (getList "tools" id r).Head

    Expect.isTrue (getBool "stream" r) "SSE"
    Expect.equal (getString "model" r) "m" "model id"

    let fn =
        if kind = ProviderKind.OpenAICompat then
            property "function" firstTool
        else
            firstTool

    Expect.equal (getString "description" fn) "Read a file." "tool description"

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
        Expect.equal (getInt64 "max_tokens" r) 16384L "default output"
        Expect.equal (getString "type" (property "cache_control" r)) "ephemeral" "GA cache"
        Expect.isNone (tryGetProperty "thinking" r) "omit implicit thinking"

        if not summary then
            let output = property "output_config" r
            Expect.isNone (tryGetProperty "effort" output) "omit implicit effort"
            Expect.equal (getString "type" (property "format" output)) "json_schema" "GA format"

        let tail = groups "messages" "content"
        Expect.equal (getString "type" tail[0]) "tool_result" "first"
        Expect.equal (getString "type" tail[2]) "image" "image"
        contains "input_schema"
        contains "web_search_20250305"

        if summary then
            Expect.equal (property "tool_choice" r |> getString "type") "none" "summary"
    | ProviderKind.Gemini ->
        let steps = getList "input" id r
        Expect.isFalse (getBool "store" r) "stateless"
        Expect.equal (getString "system_instruction" r) "system" "prefix"

        Expect.equal
            (List.map (getString "type") steps)
            [
                "user_input"
                "user_input"
                "function_call"
                "function_result"
                "user_input"
                "user_input"
                if summary then
                    "user_input"
            ]
            "flat steps"

        Expect.equal (getString "name" steps[3]) "read" "name from call"
        Expect.equal (getString "call_id" steps[3]) "prev" "call"
        Expect.isTrue (getBool "is_error" steps[3]) "tool error"
        Expect.equal (getString "mime_type" (getList "content" id steps[4] |> List.last)) "image/png" "image"
        contains "google_search"

        if summary then
            Expect.equal (getString "tool_choice" (property "generation_config" r)) "none" "summary"
        else
            let format = property "response_format" r
            Expect.equal (getString "mime_type" format) "application/json" "schema mime"
            Expect.equal (getString "type" format) "text" "schema type"
            Expect.equal (getString "type" (property "schema" format)) "object" "schema"

let private fixture (dir: TempDir) kind url =
    File.WriteAllBytes(dir.Path "img", [| 1uy; 2uy; 3uy |])

    if kind = ProviderKind.ChatGpt then
        credentials (dir.Path "chatgpt/default.json") "https://auth.openai.com" "client" "person" 4102444800L

    new ProviderDispatcher(dir.Root, config kind url)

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
                        webSearch = Some search
                    }

                let! raw, answer =
                    Providers.summarize dispatch opts empty [] ct
                    |> exchange listener kind (stream kind Text)

                Expect.isOk answer "summary"
                use doc = JsonDocument.Parse raw

                let has name =
                    fst (doc.RootElement.TryGetProperty(name: string))

                let declared = search && kind <> ProviderKind.OpenAICompat
                Expect.equal (has "tools") declared "search tools"
                Expect.equal (has "tool_choice") (declared && kind <> ProviderKind.Gemini) "search choice"

                if kind = ProviderKind.Gemini then
                    let choice =
                        tryGetProperty "generation_config" doc.RootElement
                        |> Option.bind (tryGetString "tool_choice")

                    Expect.equal choice (if declared then Some "none" else None) "Gemini summary choice"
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
                Providers.summarize
                    dispatch
                    { Providers.options dir.Root with
                        onPartialUsage = Some spend.Add
                    }
                    empty
                    tools
                    ct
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
                    ProviderKind.Gemini, "input", "content"
                ] do
                use dispatch = fixture dir kind url

                let! raw, answer =
                    Providers.infer dispatch (Providers.options dir.Root) ctx [] ct
                    |> exchange listener kind (stream kind Text)

                Expect.isOk answer "completion"
                use doc = JsonDocument.Parse raw
                let user = getList field id doc.RootElement |> List.exactlyOne

                if kind = ProviderKind.Gemini then
                    Expect.equal (getString "type" user) "user_input" "role"
                else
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
                    webSearch = Some true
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

            let expectedUsage =
                if kind = ProviderKind.Gemini then
                    {
                        input = 100L
                        output = 25L
                        cacheWrite = 0L
                        cachedInput = 0L
                    }
                else
                    Fixtures.usage

            Expect.equal spend (Some expectedUsage) "tool use is a breakdown of input"

            match turn with
            | TurnContent.ToolCalls blocks ->
                let calls =
                    blocks
                    |> List.choose (function
                        | TurnBlock.Call c -> Some c
                        | TurnBlock.Content _ -> None)

                let callId = (List.exactlyOne calls).id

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
                Providers.summarize dispatch opts context tools ct
                |> exchange listener kind (stream kind Text)

            verifyRequest kind true summary
            Expect.equal summarized (Ok("hello", Some expectedUsage)) "summary and spend"
            Expect.equal deltas.Count 1 "private summary"
            let! _, short = infer Truncated

            match fst (ok short) with
            | TurnContent.Truncated [ ContentBlock.Text "hello" ] -> ()
            | _ -> failtest "expected truncated"

            let! _, blocked = infer Refusal

            match kind, blocked with
            | ProviderKind.Gemini, Error(InferError.Other _) -> ()
            | _, Ok(TurnContent.Refused _, _) -> ()
            | _ -> failtest "expected refusal or failed interaction"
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

            let cfg = config ProviderKind.OpenAI url
            let backup = { cfg.models[1] with webSearch = true }

            use dispatch =
                new ProviderDispatcher(
                    dir.Root,
                    { cfg with
                        models = [ cfg.models.Head; backup ]
                    },
                    gate = gate
                )

            let opts =
                { Providers.options dir.Root with
                    fallbackModels = [ "backup" ]
                }

            let first = dispatch.Dispatch opts false None empty [] ct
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

            for status in [ 503; 500; 502; 200 ] do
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
            let _, served, model, tokens = ok recovered
            Expect.equal tokens (Some 13L) "single hop occupancy"
            Expect.equal served.model "fallback" "actual scope"
            Expect.equal model.name "backup" "actual config"

            let target search =
                dispatch.TargetScope
                    { opts with
                        model = Some "backup"
                        webSearch = search
                    }
                    empty.systemPrefix
                    []

            Expect.equal (target None) (Some served) "fallback uses its own search fingerprint"
            Expect.equal (target (Some true)) (Some served) "explicit search matches opt-in"
            Expect.notEqual (target (Some false)) (Some served) "search suppression invalidates prefix"

            Expect.notEqual
                (Some served)
                (dispatch.TargetScope opts empty.systemPrefix [])
                "fallback cannot anchor primary"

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

            let cfg = config ProviderKind.OpenAI url
            let backup = { cfg.models[1] with webSearch = true }

            use dispatch =
                new ProviderDispatcher(
                    dir.Root,
                    { cfg with
                        models = [ cfg.models.Head; backup ]
                    },
                    gate = gate
                )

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
    testCaseTask "interleaved Gemini and Compat indices stay distinct"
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

            let! pair =
                check
                    ProviderKind.Gemini
                    empty
                    (geminiCall 1 "b"
                     + geminiCall 0 "a"
                     + stepDelta 1 """{"type":"arguments_delta","arguments":"{"}"""
                     + stopStep 0
                     + stepDelta 1 """{"type":"arguments_delta","arguments":"}"}"""
                     + stopStep 1
                     + geminiDone "requires_action")

            Expect.equal pair ("a", "b") "Gemini orders calls by index"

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
            testCaseTask "Gemini anchors only reliable inputs and prefers the start of a continuation"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let responses = Collections.Generic.Queue<string>()

                    use handler =
                        { new HttpMessageHandler() with
                            override _.SendAsync(_, _) =
                                let body = responses.Dequeue()

                                Task.FromResult(
                                    new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body))
                                )
                        }

                    let cfg = config ProviderKind.Gemini "https://test.invalid"
                    use dispatch = new ProviderDispatcher(dir.Root, cfg, handler)
                    let plain = (geminiDone "completed").Replace(""""total_tool_use_tokens":50,""", "")
                    let hosted = startStep 1 """{"type":"google_search_call","id":"s"}""" + stopStep 1

                    let first =
                        data
                            """{"event_type":"interaction.completed","interaction":{"status":"requires_continuation","continuation_token":"resume","usage":{"initial_input_tokens":10,"total_input_tokens":30,"total_output_tokens":5}}}"""

                    let last =
                        plain.Replace(
                            """"total_input_tokens":100""",
                            """"initial_input_tokens":15,"total_input_tokens":100"""
                        )

                    for hops, expected in
                        [
                            [ geminiText + plain ], Some 125L
                            [ geminiText + geminiDone "completed" ], None
                            [ geminiText + hosted + plain ], None
                            [ geminiText + hosted + last ], Some 40L
                            [ first; geminiText + last ], Some 40L
                        ] do
                        List.iter responses.Enqueue hops
                        let! result = dispatch.Dispatch (Providers.options dir.Root) false None empty [] ct
                        let (_, billed), _, _, occupancy = ok result
                        Expect.equal occupancy expected "input plus all outputs without repeated input"
                        Expect.equal billed.Value.input (if hops.Length = 1 then 100L else 130L) "billing is cumulative"
                        Expect.isEmpty responses "all hops consumed"
                }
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

                }
            testCaseTask "SSE joins bytewise UTF-8, flushes EOF and stops before invalid trailing bytes"
            <| fun () ->
                task {
                    let parse raw stop =
                        task {
                            use stream = new SingleByteStream(raw)
                            let frames = ResizeArray<_>()

                            do!
                                ProviderCommon.readSseEvents
                                    stream
                                    (fun e ->
                                        frames.Add(e.event, e.data)
                                        stop)
                                    ct

                            return List.ofSeq frames
                        }

                    let! eof = parse (bytes "event:回声\r\ndata:  你🙂\r\ndata:好\r\n\r\ndata:末尾") false
                    Expect.equal eof [ "回声", " 你🙂\n好"; "", "末尾" ] "CRLF and residual line"
                    let! pending = parse "data: a\ndata\ndata: b\n"B false
                    Expect.equal pending [ "", "a\n\nb" ] "terminated lines without blank line"
                    let! doneOnly = parse "data: [DONE]"B false
                    Expect.isEmpty doneOnly "DONE at EOF"
                    let invalid = [| 58uy; 255uy; 10uy |]

                    for suffix, stop in [ "data: [DONE]\r\n\r\n", false; "", true ] do
                        let! early = parse (Array.append (bytes ("data: first\n\n" + suffix)) invalid) stop
                        Expect.equal early [ "", "first" ] "do not process next frame"

                    do!
                        Galatea.TestSupport.throwsTask<Text.DecoderFallbackException>
                            (fun () -> task { let! _ = parse invalid false in return () })
                            "strict UTF-8 in ignored fields"
                }
            testCaseTask "SSE counts all wire bytes against exact event and stream limits"
            <| fun () ->
                task {
                    let eventLimit = 4 * 1024 * 1024

                    let check data expected =
                        task {
                            use stream = new MemoryStream(data: byte[])

                            try
                                do! ProviderCommon.readSseEvents stream (fun _ -> failtest "ignored field") ct
                                failtest "oversized stream accepted"
                            with :? JsonException as ex ->
                                Expect.equal ex.Message expected "wire limit"
                        }

                    do! check (Array.create (eventLimit + 1) 65uy) "SSE event exceeds 4 MiB."
                    let raw = Array.create (32 * 1024 * 1024 + 1) 65uy

                    for i in 1..8 do
                        raw[i * eventLimit - 2] <- 10uy
                        raw[i * eventLimit - 1] <- 10uy

                    do! check raw "Provider stream exceeds 32 MiB."
                }
            test "deterministic estimate and valid calls only" {
                let estimate = Providers.estimateTokens None context tools
                Expect.equal estimate (Providers.estimateTokens None context tools) "deterministic"
                Expect.isGreaterThan estimate (Providers.estimateTokens None empty []) "image + tools"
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

            Expect.equal
                (ok answer)
                (Fixtures.final "hello", Some { Fixtures.usage with cacheWrite = 3L })
                "retained counts and stop"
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
                    webSearch = Some true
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

let private anchored =
    testList
        "unit.usage"
        [
            test "portable Responses pairs are charged once and native reasoning ciphertext is free" {
                let scope =
                    {
                        provider = "p"
                        model = "m"
                        accountDigest = "account"
                        prefixDigest = Some "prefix"
                    }

                let opaque s =
                    TurnBlock.Content(ContentBlock.Opaque(scope, s))

                let text = TurnBlock.Content(ContentBlock.Text "hello")
                let call = TurnBlock.Call(Fixtures.read "a")

                let measure target blocks =
                    Providers.estimateTokens
                        (Some target)
                        { empty with
                            messages = [ Message.Model blocks ]
                        }
                        tools

                let paired =
                    [
                        opaque """{"type":"message","content":[{"text":"hello"}]}"""
                        text
                        opaque """{"type":"function_call","call_id":"a","name":"read","arguments":"{}"}"""
                        call
                        opaque (sprintf """{"type":"reasoning","encrypted_content":"%s"}""" (String.replicate 5000 "x"))
                    ]

                let neutral = measure scope [ text; call ]
                Expect.equal (measure scope paired) neutral "native copies and encrypted bytes"
                let large = String.replicate 8000 "Q"

                let encrypted =
                    [
                        opaque (sprintf """{"type":"thought","signature":"%s"}""" large)
                        opaque (sprintf """{"type":"redacted_thinking","data":"%s"}""" large)
                    ]

                Expect.equal (measure scope (encrypted @ paired)) neutral "opaque ciphertext has no token cost"

                for template in
                    [
                        """{"type":"thought","signature":"%s","summary":[{"text":"abc"}]}"""
                        """{"type":"thinking","signature":"%s","thinking":"abc"}"""
                    ] do
                    let size value =
                        measure scope (opaque (template.Replace("%s", value)) :: paired)

                    Expect.equal (size large) (size "") "signature length is irrelevant"
                    Expect.isGreaterThan (size large) neutral "readable summary or thinking retained"

                let search = opaque """{"type":"web_search_call","id":"search"}"""
                Expect.isGreaterThan (measure scope (search :: paired)) neutral "replayed native search"

                Expect.equal
                    (measure { scope with model = "other" } (search :: paired))
                    neutral
                    "foreign opaque ignored"
            }
            test "anchor requires a matching scope, prefix, summary and retained sequence" {
                use dir = new TempDir()

                use dispatch =
                    new ProviderDispatcher(dir.Root, config ProviderKind.OpenAI "https://test.invalid")

                let opts = Providers.options dir.Root
                let target = dispatch.TargetScope opts "system" tools |> Option.get

                let changed =
                    [
                        { tools.Head with
                            description = String.replicate 60 "x"
                        }
                    ]

                let changedScope = dispatch.TargetScope opts "system" changed |> Option.get
                Expect.notEqual changedScope.prefixDigest target.prefixDigest "description affects replay"

                Expect.isGreaterThan
                    (Providers.estimateTokens None empty changed)
                    (Providers.estimateTokens None empty tools)
                    "description affects cost"

                let anchor =
                    {
                        turnSeq = 2L
                        servedScope = target
                        summary = Some "recap"
                        totalTokens = 9999L
                    }

                let window =
                    Fixtures.entries [ Fixtures.input "old"; Fixtures.answer; Fixtures.input "new" ]
                    |> List.rev

                let estimate actual summary entries anchored =
                    UsageAnchor.estimate (Some anchor) (Some actual) "system" anchored summary entries tools

                let delta =
                    Providers.estimateTokens (Some target) (Context.render "" None [ window.Head ]) []

                Expect.equal (estimate target anchor.summary window true) (9999L + delta) "only later entries"

                for actual, summary, entries in
                    [
                        changedScope, anchor.summary, window
                        { target with model = "fallback" }, anchor.summary, window
                        { target with accountDigest = "other" }, anchor.summary, window
                        target, Some "new summary", window
                        target, anchor.summary, [ window.Head ]
                    ] do
                    Expect.equal
                        (estimate actual summary entries true)
                        (estimate actual summary entries false)
                        "invalidated"

                Expect.equal
                    (UsageAnchor.estimate None (Some target) "system" true anchor.summary window tools)
                    (estimate target anchor.summary window false)
                    "cold start"
            }
            test "transport deadlines protect separate phases" {
                Expect.equal ProviderCommon.headersTimeout (TimeSpan.FromSeconds 120.) "headers"
                Expect.equal ProviderCommon.streamIdleTimeout (TimeSpan.FromSeconds 180.) "stream"
                Expect.equal ProviderCommon.totalTimeout (TimeSpan.FromMinutes 15.) "request"
            }
        ]

let private configured kind =
    testCaseTask $"{kind} model limits, thinking, cache, schema and multimodal tool outputs"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use _setup = fixture dir kind url

            let opts =
                { Providers.options dir.Root with
                    sessionId = Some "id"
                    disableCache = true
                    jsonSchema = Some """{"type":"object"}"""
                }

            let result =
                { Fixtures.result "prev" with
                    output =
                        { Fixtures.output "payload" with
                            images = [ picture ]
                        }
                }

            let ctx =
                { empty with
                    messages =
                        [
                            Message.Model [ TurnBlock.Call(Fixtures.read "prev") ]
                            Message.ToolResults [ result ]
                        ]
                }

            for effort, level, gemini in
                [
                    ReasoningEffort.Off, "none", "minimal"
                    ReasoningEffort.Low, "low", "low"
                    ReasoningEffort.Medium, "medium", "medium"
                    ReasoningEffort.High, "high", "high"
                    ReasoningEffort.XHigh, "xhigh", "xhigh"
                    ReasoningEffort.Max, "max", "xhigh"
                ] do
                let cfg = config kind url

                let model =
                    { cfg.models.Head with
                        reasoningEffort = Some effort
                        maxOutputTokens = Some 321L
                    }

                use dispatcher = new ProviderDispatcher(dir.Root, { cfg with models = [ model ] })

                let! raw, answer =
                    Providers.infer dispatcher opts ctx tools ct
                    |> exchange listener kind (stream kind Text)

                Expect.isOk answer "completion"
                use doc = JsonDocument.Parse raw
                let root = doc.RootElement

                let absent field =
                    Expect.isNone (tryGetProperty field root) field

                match kind with
                | ProviderKind.OpenAI
                | ProviderKind.ChatGpt
                | ProviderKind.OpenAICompat ->
                    Expect.equal (getString "prompt_cache_key" root) (ProviderCommon.digest "id") "64 hex session hash"
                    absent "prompt_cache_retention"

                    if kind = ProviderKind.OpenAICompat then
                        Expect.equal (getString "reasoning_effort" root) level "compat effort"
                        absent "max_completion_tokens"
                    else
                        Expect.equal (getString "effort" (property "reasoning" root)) level "responses effort"
                        let inputs = getList "input" id root
                        Expect.equal inputs.Length 3 "no extra user image"

                        Expect.equal
                            (getList "output" (getString "type") inputs[2])
                            [ "input_text"; "input_image" ]
                            "multimodal result"

                        if kind = ProviderKind.OpenAI then
                            Expect.equal (getInt64 "max_output_tokens" root) 321L "configured output"
                        else
                            Expect.isFalse (getBool "store" root) "OAuth store"
                            Expect.isTrue (getBool "stream" root) "OAuth streaming"
                            Expect.equal (getString "instructions" root) ctx.systemPrefix "OAuth instructions"

                            Expect.isFalse
                                (inputs |> List.exists (fun item -> tryGetString "role" item = Some "system"))
                                "OAuth role"

                            for field in
                                [
                                    "max_output_tokens"
                                    "max_tool_calls"
                                    "truncation"
                                    "temperature"
                                    "top_p"
                                    "user"
                                ] do
                                absent field
                | ProviderKind.Anthropic ->
                    absent "cache_control"
                    Expect.equal (getInt64 "max_tokens" root) 321L "configured output"
                    let output = property "output_config" root
                    Expect.equal (getString "type" (property "format" output)) "json_schema" "format alongside effort"

                    if effort = ReasoningEffort.Off then
                        absent "thinking"
                        Expect.isNone (tryGetProperty "effort" output) "off"
                    else
                        Expect.equal (getString "type" (property "thinking" root)) "adaptive" "thinking"
                        Expect.equal (getString "effort" output) level "effort"

                    let! summary, _ =
                        Providers.summarize dispatcher opts ctx tools ct
                        |> exchange listener kind (stream kind Text)

                    use compact = JsonDocument.Parse summary
                    Expect.isNone (tryGetProperty "thinking" compact.RootElement) "never disabled"

                    if effort = ReasoningEffort.Off then
                        Expect.isNone (tryGetProperty "output_config" compact.RootElement) "summary keeps explicit off"
                    else
                        Expect.equal
                            (getString "effort" (property "output_config" compact.RootElement))
                            "low"
                            "summary effort"
                | ProviderKind.Gemini ->
                    let generation = property "generation_config" root
                    Expect.equal (getInt64 "max_output_tokens" generation) 321L "output"
                    Expect.equal (getString "thinking_level" generation) gemini "thinking level"
                    Expect.equal (getString "mode" (property "cache_control" root)) "off" "single-use"
                    let step = getList "input" id root |> List.last
                    Expect.equal (getList "result" (getString "type") step) [ "text"; "image" ] "tool result parts"
                    Expect.isFalse (getBool "is_error" step) "success"
        }

let private continuations kind =
    testCaseTask $"{kind} continues internally, merges segments and enforces a hop limit"
    <| fun () ->
        task {
            use dir = new TempDir()
            let listener, url = LoopbackHttp.listenHttp ()
            use server = listener
            use dispatcher = fixture dir kind url

            let partial = ResizeArray<Usage>()

            let opts =
                { Providers.options dir.Root with
                    onPartialUsage = Some partial.Add
                }

            let infer () =
                dispatcher.Dispatch opts false None empty tools ct

            let anthropic = kind = ProviderKind.Anthropic

            let pause =
                if anthropic then
                    anthropicBlock """{"type":"new_block"}""" [ """{"type":"new_delta"}""" ]
                    + anthropicBlock
                        """{"type":"server_tool_use","id":"s","name":"web_search","caller":{"type":"direct"},"input":{"query":"q"}}"""
                        []
                    + anthropicBlock """{"type":"web_search_tool_result","tool_use_id":"s","content":[]}""" []
                    + (stream kind Text)
                        .Replace("end_turn", "pause_turn")
                        .Replace(
                            """{"type":"text"}""",
                            """{"type":"text","citations":[{"type":"web_search_result_location","title":"Source"}]}"""
                        )
                else
                    geminiText
                    + data
                        """{"event_type":"interaction.completed","interaction":{"status":"requires_continuation","continuation_token":"resume","usage":{"initial_input_tokens":10,"total_input_tokens":11,"total_cached_tokens":6,"total_output_tokens":2}}}"""

            let pending = infer ()
            let! first = accept server
            let! initial = readBody first
            reply first 200 "text/event-stream" pause
            let! raw, result = exchange server kind (stream kind Text) pending
            let (turn, spend), _, _, tokens = ok result

            let expected =
                if anthropic then
                    {
                        input = 22L
                        cachedInput = 12L
                        cacheWrite = 0L
                        output = 4L
                    }
                else
                    {
                        input = 111L
                        cachedInput = 6L
                        cacheWrite = 0L
                        output = 27L
                    }

            Expect.equal spend (Some expected) "bill all completed hops"
            Expect.equal tokens (Some(if anthropic then 13L else 37L)) "context occupancy excludes repeated input"
            Expect.isEmpty partial "success is billed by the caller only"

            match turn with
            | TurnContent.FinalText parts ->
                Expect.equal
                    (parts
                     |> List.choose (function
                         | ContentBlock.Text t -> Some t
                         | ContentBlock.Opaque _ -> None))
                    [ "hello"; "hello" ]
                    "segment order"
            | _ -> failtest "expected a single final turn"

            use next = JsonDocument.Parse raw

            if anthropic then
                let messages = getList "messages" id next.RootElement
                Expect.equal (List.map (getString "role") messages) [ "user"; "assistant" ] "no synthetic prompt"

                Expect.equal
                    (getList "content" (getString "type") messages[1])
                    [ "server_tool_use"; "web_search_tool_result"; "text" ]
                    "raw blocks"

                Expect.stringContains raw "direct" "preserve original server tool fields"
                Expect.stringContains raw "Source" "preserve citations"

                let window = (stream kind Text).Replace("end_turn", "model_context_window_exceeded")
                let! _, normal = infer () |> exchange server kind window

                let! _, summary =
                    Providers.summarize dispatcher opts empty tools ct
                    |> exchange server kind window

                match normal, summary with
                | Error(InferError.ContextLimit _), Error(InferError.ContextLimit _) -> ()
                | _ -> failtest "summary and normal window stops must trigger shrink"

                Expect.sequenceEqual partial [ Fixtures.usage; Fixtures.usage ] "each window error charged once"
                partial.Clear()
            else
                use original = JsonDocument.Parse initial
                Expect.equal (getString "continuation_token" next.RootElement) "resume" "resume token"

                Expect.equal
                    ((property "input" next.RootElement).GetRawText())
                    ((property "input" original.RootElement).GetRawText())
                    "stateless original input"

                let single =
                    (stream kind Text)
                        .Replace(
                            """"total_input_tokens":100""",
                            """"initial_input_tokens":30,"total_input_tokens":100"""
                        )

                let! _, standalone = infer () |> exchange server kind single
                let _, _, _, occupancy = ok standalone
                Expect.equal occupancy (Some 55L) "single interaction uses initial input when available"

                for status in [ "completed"; "failed"; "cancelled" ] do
                    let pending = infer ()
                    let! request = accept server
                    let! _ = readBody request
                    reply request 200 "text/event-stream" (pause.Replace(""""initial_input_tokens":10,""", ""))
                    let! _, completed = pending |> exchange server kind (geminiText + geminiDone status)

                    if status = "completed" then
                        let (_, billed), _, _, occupancy = ok completed
                        Expect.equal billed (Some expected) "usage retained without initial input"
                        Expect.isNone occupancy "no reliable multi-hop anchor"
                        Expect.isEmpty partial "no duplicate settlement"
                    else
                        Expect.isError completed "failed interaction"
                        Expect.sequenceEqual partial [ expected ] "failed interaction includes final spend"
                        partial.Clear()

            let looping = infer ()

            for _ in 1..6 do
                let! request = accept server
                let! _ = readBody request
                reply request 200 "text/event-stream" pause

            let! limited = looping.WaitAsync timeout
            Expect.isError limited "bounded continuation"

            Expect.sequenceEqual
                partial
                [
                    {
                        input = 66L
                        cachedInput = 36L
                        cacheWrite = 0L
                        output = 12L
                    }
                ]
                "hop exhaustion bills all six once"
        }

let private wireErrors =
    testCaseTask "diagnostic fields, cache writes and incomplete Responses"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.OpenAI
            use dispatch = fixture dir kind url

            let infer () =
                Providers.infer dispatch (Providers.options dir.Root) empty tools ct

            for header in [ "request-id"; "x-request-id"; "openai-request-id"; "anthropic-request-id" ] do
                let pending = infer ()
                let! request = accept listener
                let! _ = readBody request
                request.Response.Headers.Add(header, "rid-1")

                reply
                    request
                    400
                    "application/json"
                    """{"error":{"code":"bad_input","message":"invalid input Bearer access"},"debug":"private"}"""

                match! pending with
                | Error(InferError.Other msg) ->
                    for value in [ "400"; "bad_input"; "invalid input"; "request_id=rid-1" ] do
                        Expect.stringContains msg value "diagnostic"

                    for value in [ "access"; "private"; "Bearer" ] do
                        Expect.isFalse (msg.Contains(value, StringComparison.Ordinal)) "redacted"
                | _ -> failtest "HTTP error"

            let! _, complete =
                infer ()
                |> exchange
                    server
                    kind
                    (responseText
                     + responseDone.Replace("\"cached_tokens\":6", "\"cached_tokens\":6,\"cache_write_tokens\":4"))

            Expect.equal
                (snd (ok complete))
                (Some { Fixtures.usage with cacheWrite = 4L })
                "cache writes included in total input"

            for reason in [ "content_filter"; "max_output_tokens"; "other" ] do
                let body =
                    event
                        "response.incomplete"
                        (sprintf """{"response":{"incomplete_details":{"reason":"%s"}}}""" reason)

                let! _, result = infer () |> exchange server kind (responseText + body)
                let turn, _ = ok result

                Expect.isTrue
                    (if reason = "content_filter" then
                         turn.IsRefused
                     else
                         turn.IsTruncated)
                    "incomplete reason"
        }

let private geminiIntegrity =
    testCaseTask
        "Gemini rejects partial calls, incomplete streams and failed statuses, and replays private search steps"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Gemini
            use dispatch = fixture dir kind url

            let infer ctx sse =
                Providers.infer dispatch (Providers.options dir.Root) ctx tools ct
                |> exchange listener kind sse

            let action = geminiDone "requires_action"
            let call = geminiCall 0 "id"

            for body in
                [
                    call + action
                    call + stopStep 0
                    call + stopStep 0 + geminiDone "completed"
                    call
                    + stepDelta 0 """{"type":"arguments_delta","arguments":"{"}"""
                    + stopStep 0
                    + action
                    geminiCall 0 "" + stopStep 0 + action
                    action
                    geminiDone "requires_continuation"
                    geminiDone "cancelled"
                    geminiDone "failed"
                    data """{"event_type":"error","error":{"message":"failed"}}"""
                ] do
                let! _, result = infer empty body
                Expect.isError result "must not execute"

            let search =
                startStep 0 """{"type":"google_search_call","id":"s"}"""
                + stepDelta 0 """{"type":"google_search_call","arguments":{"queries":["term"]},"signature":"private"}"""
                + stopStep 0
                + startStep 1 """{"type":"google_search_result","call_id":"s"}"""
                + stepDelta 1 """{"type":"google_search_result","is_error":false,"result":[{"title":"result"}]}"""
                + stepDelta 1 """{"type":"future"}"""
                + stopStep 1
                + geminiDone "completed"

            let! _, result = infer empty search

            match fst (ok result) with
            | TurnContent.FinalText parts ->
                let replay =
                    { empty with
                        messages =
                            [
                                Message.Model(List.map TurnBlock.Content parts)
                                Message.Prompt(User, "next", [])
                            ]
                    }

                let! native, _ = infer replay (stream kind Text)

                for field in [ "private"; "term"; "google_search_result"; "call_id" ] do
                    Expect.stringContains native field "merged step"

                let! crossed, _ = infer { replay with systemPrefix = "changed" } (stream kind Text)
                Expect.isFalse (crossed.Contains("private", StringComparison.Ordinal)) "scoped search"
            | _ -> failtest "search is not a local function"
        }

let private schemaProjection =
    testCaseTask "Anthropic relaxes nested wire constraints while local validation remains strict"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Anthropic
            use dispatch = fixture dir kind url

            let request value =
                let opts =
                    { Providers.options dir.Root with
                        jsonSchema = Some value
                    }

                Providers.infer dispatch opts empty [] ct
                |> exchange listener kind (stream kind Text)

            let schema =
                """{"type":"object","additionalProperties":true,"properties":{"minimum":{"type":"array","items":{"oneOf":[{"type":"integer","minimum":2,"maximum":4},{"type":"string","minLength":2,"maxLength":4},{"type":"object","properties":{"inner":{"type":"number","minimum":0}}}]}}}}"""

            let! raw, result = request schema
            Expect.isOk result "wire"
            use doc = JsonDocument.Parse raw

            let wire =
                doc.RootElement
                |> property "output_config"
                |> property "format"
                |> property "schema"

            let nested = wire |> property "properties" |> property "minimum" |> property "items"
            let choices = getList "anyOf" id nested
            Expect.isNone (tryGetProperty "oneOf" nested) "rewrite oneOf"

            for obj in [ wire; choices[2] ] do
                Expect.isFalse (getBool "additionalProperties" obj) "closed object"

            for field in [ "minimum"; "maximum"; "minLength"; "maxLength" ] do
                Expect.isFalse (nested.GetRawText().Contains(field, StringComparison.Ordinal)) field

            let valid = JsonSchema.compile schema |> ok
            Expect.isTrue (valid """{"minimum":[3,"abc",{"inner":1}],"other":true}""") "original remains open"

            for value in [ "1"; "5"; "\"a\""; "\"abcde\""; """{"inner":-1}""" ] do
                Expect.isFalse (valid (sprintf """{"minimum":[%s]}""" value)) value

            let! raw, _ =
                request
                    """{"$defs":{"a":{"type":"array","minItems":2,"maxItems":4,"uniqueItems":true}},"definitions":{"b":{"not":{},"type":"array","minItems":0}},"allOf":[{"type":"array","minItems":1,"prefixItems":[{"anyOf":[{"type":"number","multipleOf":2,"exclusiveMinimum":1,"exclusiveMaximum":10}]}]}]}"""

            use doc = JsonDocument.Parse raw

            let projected =
                doc.RootElement
                |> property "output_config"
                |> property "format"
                |> property "schema"

            for field in
                [
                    "not"
                    "maxItems"
                    "uniqueItems"
                    "multipleOf"
                    "exclusiveMinimum"
                    "exclusiveMaximum"
                ] do
                Expect.isFalse (projected.GetRawText().Contains("\"" + field + "\"", StringComparison.Ordinal)) field

            Expect.isNone (projected |> property "$defs" |> property "a" |> tryGetProperty "minItems") "too large"
            Expect.equal (projected |> property "definitions" |> property "b" |> getInt64 "minItems") 0L "zero retained"
            Expect.equal (getList "allOf" (getInt64 "minItems") projected) [ 1L ] "one retained"
        }

let private schemaGuard =
    testCaseTask "Anthropic skips formats that would close maps or forbid required keys"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Anthropic
            let cfg = config kind url

            let schemas =
                [
                    """{"type":"object","additionalProperties":{"type":"string"}}"""
                    """{"type":"object","oneOf":[{"properties":{"a":{"type":"string"}}},{"properties":{"b":{"type":"integer"}}}]}"""
                    """{"anyOf":[{"required":["a"]},{"required":["b"]}]}"""
                    """{"properties":{"a":{"type":"string"}},"required":["a","b"]}"""
                    """{"type":"array","items":{"properties":{"map":{"additionalProperties":{"type":"integer"}}}}}"""
                    """{"type":["object","null"],"anyOf":[{"properties":{"a":{}}}]}"""
                    """{"type":"object","allOf":[{"properties":{"a":{}}}]}"""
                ]

            for effort in [ None; Some ReasoningEffort.High ] do
                let model =
                    { cfg.models.Head with
                        reasoningEffort = effort
                    }

                use dispatch = new ProviderDispatcher(dir.Root, { cfg with models = [ model ] })

                for schema in schemas do
                    let opts =
                        { Providers.options dir.Root with
                            jsonSchema = Some schema
                        }

                    let! raw, result =
                        Providers.infer dispatch opts empty [] ct
                        |> exchange listener kind (stream kind Text)

                    Expect.isOk result "send without an incompatible format"
                    use doc = JsonDocument.Parse raw

                    match effort with
                    | None -> Expect.isNone (tryGetProperty "output_config" doc.RootElement) "no empty output_config"
                    | Some _ ->
                        let output = property "output_config" doc.RootElement
                        Expect.equal (getString "effort" output) "high" "keep reasoning effort"
                        Expect.isNone (tryGetProperty "format" output) "omit only format"

            use dispatch = fixture dir kind url

            let opts =
                { Providers.options dir.Root with
                    jsonSchema =
                        Some
                            """{"type":[null,"object"],"properties":{"required":{"type":"string"}},"required":["required"]}"""
                }

            let! raw, result =
                Providers.infer dispatch opts empty [] ct
                |> exchange listener kind (stream kind Text)

            Expect.isOk result "non-string type elements cannot throw"
            use doc = JsonDocument.Parse raw

            let wire =
                doc.RootElement
                |> property "output_config"
                |> property "format"
                |> property "schema"

            Expect.isFalse (getBool "additionalProperties" wire) "declared keys still project"
        }

let private geminiSignedCall =
    testCaseTask "Gemini replays the signed raw step once with assembled arguments and a named result"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Gemini
            use dispatch = fixture dir kind url
            let opts = Providers.options dir.Root

            let signed =
                startStep
                    0
                    """{"type":"function_call","id":"c","name":"read","signature":"signed","extra":123,"arguments":{}}"""
                + stepDelta 0 """{"type":"arguments_delta","arguments":"{\"path\":"}"""
                + stepDelta 0 """{"type":"arguments_delta","arguments":"\"file\"}"}"""
                + stopStep 0
                + geminiDone "requires_action"

            let! _, result =
                Providers.infer dispatch opts empty tools ct |> exchange listener kind signed

            match fst (ok result) with
            | TurnContent.ToolCalls([ TurnBlock.Content(ContentBlock.Opaque(scope, _)); TurnBlock.Call call ] as blocks) ->
                let context parts =
                    { empty with
                        messages = [ Message.Model parts; Message.ToolResults [ Fixtures.result call.id ] ]
                    }

                let cost parts =
                    Providers.estimateTokens (Some scope) (context parts) tools

                Expect.equal (cost blocks) (cost [ TurnBlock.Call call ]) "one charge"

                for same in [ true; false ] do
                    let ctx =
                        { context blocks with
                            systemPrefix = if same then empty.systemPrefix else "changed"
                        }

                    let! raw, answer =
                        Providers.infer dispatch opts ctx tools ct
                        |> exchange listener kind (stream kind Text)

                    Expect.isOk answer "replay"
                    use doc = JsonDocument.Parse raw
                    let steps = getList "input" id doc.RootElement

                    Expect.equal
                        (List.map (getString "type") steps)
                        [ "user_input"; "function_call"; "function_result" ]
                        "no duplicates"

                    Expect.equal
                        (tryGetString "signature" steps[1])
                        (if same then Some "signed" else None)
                        "scoped signature"

                    Expect.equal (tryGetInt64 "extra" steps[1]) (if same then Some 123L else None) "provider metadata"
                    Expect.equal (property "arguments" steps[1] |> getString "path") "file" "assembled args"
                    Expect.equal (getString "name" steps[2]) "read" "result name"
            | _ -> failtest "signed call must retain native and neutral blocks"
        }

let private anthropicReplay =
    testCaseTask "Anthropic merges repeated pauses and removes empty text and unpaired search blocks"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Anthropic
            use dispatch = fixture dir kind url

            let opts =
                { Providers.options dir.Root with
                    webSearch = Some true
                }

            let pending = Providers.infer dispatch opts empty tools ct

            for text in [ "one"; "two" ] do
                let! request = accept listener
                let! _ = readBody request

                let body =
                    anthropicBlock """{"type":"text","text":"","citations":[]}""" []
                    + (stream kind Text).Replace("hello", text).Replace("end_turn", "pause_turn")

                reply request 200 "text/event-stream" body

            let! raw, answer = exchange listener kind (stream kind Text) pending
            use doc = JsonDocument.Parse raw
            let messages = getList "messages" id doc.RootElement
            Expect.equal (List.map (getString "role") messages) [ "user"; "assistant" ] "one merged assistant"
            Expect.equal (getList "content" (getString "text") messages[1]) [ "one"; "two" ] "empty citations stripped"

            Expect.equal
                (fst (ok answer))
                (TurnContent.FinalText(List.map ContentBlock.Text [ "one"; "two"; "hello" ]))
                "no empty history blocks"

            let scope = dispatch.TargetScope opts empty.systemPrefix tools |> Option.get

            let native value =
                TurnBlock.Content(ContentBlock.Opaque(scope, value))

            let useBlock =
                native """{"type":"server_tool_use","name":"web_search","id":"srv","input":{}}"""

            let resultBlock =
                native """{"type":"web_search_tool_result","tool_use_id":"srv","content":[]}"""

            let blocks = [ useBlock; TurnBlock.Call(Fixtures.read "c") ]

            let mixed =
                { empty with
                    messages = [ Message.Model blocks; Message.ToolResults [ Fixtures.result "c" ] ]
                }

            let! summary, _ =
                Providers.summarize dispatch opts mixed tools ct
                |> exchange listener kind (stream kind Text)

            Expect.isFalse
                (summary.Contains("server_tool_use", StringComparison.Ordinal))
                "summary prompt cannot interrupt search"

            Expect.stringContains summary "tool_result" "client pair kept"

            let truncated =
                { empty with
                    messages =
                        [
                            Message.Model [ TurnBlock.Content(ContentBlock.Text "partial"); useBlock ]
                            Message.Prompt(Notice, "Continue from where you stopped.", [])
                        ]
                }

            let! retry, _ =
                Providers.infer dispatch opts truncated tools ct
                |> exchange listener kind (stream kind Text)

            Expect.isFalse
                (retry.Contains("server_tool_use", StringComparison.Ordinal))
                "prompt after a truncated search"

            Expect.stringContains retry "partial" "other assistant content retained"
            Expect.stringContains retry "Continue from where you stopped." "continuation prompt retained"

            let orphan =
                { empty with
                    messages =
                        [
                            Message.Model [ resultBlock; TurnBlock.Content(ContentBlock.Text "after cut") ]
                            Message.Prompt(User, "next", [])
                        ]
                }

            let! after, _ =
                Providers.infer dispatch opts orphan tools ct
                |> exchange listener kind (stream kind Text)

            Expect.isFalse (after.Contains("web_search_tool_result", StringComparison.Ordinal)) "orphan omitted"
            Expect.stringContains after "after cut" "other content kept"

            let tail bs =
                Fixtures.entries [ Fixtures.model (TurnContent.ToolCalls bs); Fixtures.reply "c" ]

            let pending = Anthropic.hasPendingServerTool (Some scope)
            Expect.isTrue (pending (tail blocks)) "pending"
            Expect.isFalse (pending (tail (blocks @ [ resultBlock ]))) "resolved"

            for target in
                [
                    None
                    Some { scope with model = "different" }
                    Some
                        { scope with
                            prefixDigest = Some "changed"
                        }
                    Some { scope with provider = "other" }
                ] do
                Expect.isFalse (Anthropic.hasPendingServerTool target (tail blocks)) "no foreign pending search"

            let foreignResult =
                TurnBlock.Content(
                    ContentBlock.Opaque(
                        { scope with model = "different" },
                        """{"type":"web_search_tool_result","tool_use_id":"srv"}"""
                    )
                )

            Expect.isTrue (pending (tail (blocks @ [ foreignResult ]))) "foreign results cannot resolve a local search"
        }

let private failedContinuations =
    testCaseTask "completed hops are billed once across errors, cancellation and exhausted budgets"
    <| fun () ->
        task {
            use dir = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            let kind = ProviderKind.Anthropic
            use dispatch = fixture dir kind url
            let partial = ResizeArray<Usage>()

            let opts =
                { Providers.options dir.Root with
                    onPartialUsage = Some partial.Add
                }

            let pause = (stream kind Text).Replace("end_turn", "pause_turn")

            let respond status body =
                task {
                    let! request = accept listener
                    let! _ = readBody request
                    reply request status "text/event-stream" body
                }

            for status, body, hops in
                [
                    400, "{}", 1
                    200, event "error" """{"error":{"type":"invalid_request_error"}}""", 1
                    200, (stream kind Text).Replace("end_turn", "model_context_window_exceeded"), 2
                ] do
                let pending = Providers.infer dispatch opts empty tools ct
                do! respond 200 pause
                do! respond status body
                let! result = pending.WaitAsync timeout
                Expect.isError result "failure propagated"
                Expect.equal partial.Count 1 "one settlement"
                Expect.equal partial[0].input (int64 hops * 11L) "completed inputs"
                Expect.equal partial[0].output (int64 hops * 2L) "completed outputs"
                partial.Clear()

            let transient = Providers.infer dispatch opts empty tools ct
            do! respond 200 pause

            for _ in 1..4 do
                do! respond 503 "{}"

            let! exhausted = transient.WaitAsync timeout
            Expect.isError exhausted "retries exhausted"
            Expect.sequenceEqual partial [ Fixtures.usage ] "only the completed hop is billed"
            partial.Clear()
            let mutable attempt = 0

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, _) =
                        attempt <- attempt + 1

                        if attempt = 1 then
                            Task.FromResult(
                                new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(pause))
                            )
                        else
                            Task.FromException<HttpResponseMessage>(OperationCanceledException())
                }

            use timed = new ProviderDispatcher(dir.Root, config kind url, handler)
            let! expired = Providers.infer timed opts empty tools ct
            Expect.isError expired "transport timeout"
            Expect.sequenceEqual partial [ Fixtures.usage ] "timeout charges completed hop"
            partial.Clear()
            use cancel = new CancellationTokenSource()
            let pending = Providers.infer dispatch opts empty tools cancel.Token
            do! respond 200 pause
            let! request = accept listener
            let! _ = readBody request
            cancel.Cancel()

            try
                let! _ = pending.WaitAsync timeout
                failtest "cancellation ignored"
            with :? OperationCanceledException ->
                ()

            request.Response.Close()
            Expect.sequenceEqual partial [ Fixtures.usage ] "cancelled follow-up billed"
            partial.Clear()

            let limited =
                Providers.infer
                    dispatch
                    { opts with
                        canContinue = Some(fun pending -> pending < 13L)
                    }
                    empty
                    tools
                    ct

            do! respond 200 pause
            let! result = limited.WaitAsync timeout
            Expect.isError result "budget stopped before sending hop one"
            Expect.sequenceEqual partial [ Fixtures.usage ] "exhausted first hop billed"
        }

let tests =
    testList
        "providers"
        [
            anchored
            limits
            testList
                "integration.providers"
                [
                    yield! List.map configured kinds
                    continuations ProviderKind.Anthropic
                    continuations ProviderKind.Gemini
                    schemaProjection
                    schemaGuard
                    geminiSignedCall
                    anthropicReplay
                    failedContinuations
                    wireErrors
                    geminiIntegrity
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
