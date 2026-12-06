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
open Galatea.App.HttpBodyTests
open Galatea.Agent

let private configuration (kind: ProviderKind) baseUrl : ProviderConfiguration =
    {
        provider = kind.key
        definition =
            let endpoint = ProviderKinds.normalizeEndpoint baseUrl |> Option.get

            match ApiKeyDialect.tryOfKind kind with
            | Some dialect ->
                ProviderDefinition.ApiKey(dialect, endpoint, CredentialSource.Environment "GALATEA_ADAPTER_TEST_UNSET")
            | None -> ProviderDefinition.ChatGpt(endpoint, "/tmp/fixture.json")
        model = "fixture-model"
        maxOutputTokens = 1000L
        window = ContextWindow.Explicit 100_000L
        reasoningEffort = None
        reasoningSummary = None
        maxResponseBytes = 4_194_304
    }

let private replaceCredential auth (definition: ProviderDefinition) =
    match auth with
    | ProviderAuth.ChatGptAuthFile file -> ProviderDefinition.ChatGpt(definition.baseUrl, file)
    | ProviderAuth.ApiKeyEnv name ->
        ProviderDefinition.ApiKey(
            ApiKeyDialect.tryOfKind definition.kind |> Option.get,
            definition.baseUrl,
            CredentialSource.Environment name
        )
    | ProviderAuth.ApiKeyFile file ->
        ProviderDefinition.ApiKey(
            ApiKeyDialect.tryOfKind definition.kind |> Option.get,
            definition.baseUrl,
            CredentialSource.File file
        )

let private replaceEndpoint url =
    function
    | ProviderDefinition.ApiKey(dialect, _, source) -> ProviderDefinition.ApiKey(dialect, url, source)
    | ProviderDefinition.ChatGpt(_, file) -> ProviderDefinition.ChatGpt(url, file)

let private settings model : Settings =
    {
        providerProfile = None
        instructions = None
        model = model
        effort = None
        workspace = Galatea.Agent.Workspace.Dir("/tmp", Galatea.Agent.WorkspaceAccess.ReadWrite)
        profile = None
        rawPrompt = false
        tools = Set.empty
        mode = PermissionMode.Ask
    }

let private session = SessionId "fixture-session"

let private message body : Message =
    {
        id = MessageId(Guid.NewGuid().ToString "N")
        session = session
        parent = None
        at = DateTimeOffset.UnixEpoch
        body = body
    }

let private sumTool =
    {
        name = "sum"
        description = "Add numbers"
        schema =
            """{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}"""
    }

let private request model bodies : ModelRequest =
    {
        settings = settings model
        instructions = "instructions"
        tools = [ sumTool ]
        messages = bodies |> List.map message
    }

let private fixtureScope = String('a', 64)

let private resolved kind model =
    RequestModel.resolve (configuration kind "http://provider.invalid") (settings model) fixtureScope

let private noFiles (_: SessionId) (_: FileRef) : Stream = failwith "no files in this fixture"

let private testScopeKey = Some(Array.create 32 0x5auy)

let private scopeWithTransport transport =
    ProviderScope.createAdapter (fun () -> testScopeKey) false transport

let private scopeWithSource config createSource =
    scopeWithTransport ProviderHttpStream.read config noFiles (RegistrationSources createSource)

let private testScope config =
    scopeWithSource config ChatGptAuth.createSource

let private parse (value: string) = JsonNode.Parse value |> nonNull

let private parseRendered = RequestPayload.toJson >> JsonNode.Parse >> nonNull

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

let private renderMessages model images request =
    MessagesDialect.render model images request |> decoded

let private element (value: string) = Json.parse value |> decoded

let private noImages: Images = Map.empty

let private str (value: JsonNode | null) = (nonNull value).GetValue<string>()

let private user value =
    MessageBody.Input(Source.User, [ Part.Text value ])

let private emptyTurn model : AssistantTurn =
    {
        model = model
        parts = []
        calls = []
        reasoning = None
        native = None
        usage = Usage.zero
        stop = StopReason.Natural
    }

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
        [
            user "calculate"
            MessageBody.Assistant turn
            MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned [ Part.Text "1" ]))
            user "explain"
        ]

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
        [
            testCaseTask "side questions preserve each dialect's rendered prefix, native replay and cache identity"
            <| fun () ->
                Fixtures.withDirectory "side-prefix" (fun directory ->
                    task {
                        for kind in
                            [
                                ProviderKind.OpenAi
                                ProviderKind.ChatGpt
                                ProviderKind.Anthropic
                                ProviderKind.OpenAiCompat
                            ] do
                            let model = resolved kind "fixture-model"

                            let render, turn =
                                match kind with
                                | ProviderKind.OpenAi
                                | ProviderKind.ChatGpt ->
                                    ResponsesDialect.render,
                                    ResponsesDialect.decode model "" (element responsesTurn) |> decoded
                                | ProviderKind.Anthropic ->
                                    renderMessages, MessagesDialect.decode model (element messagesTurn) |> decoded
                                | ProviderKind.OpenAiCompat ->
                                    ChatDialect.render, ChatDialect.decode model (element chatTurn) |> decoded

                            let mutable captured = None

                            let adapter =
                                {
                                    stream =
                                        fun req _ _ ->
                                            captured <- Some req

                                            Task.FromResult(
                                                Ok
                                                    { emptyTurn "fixture-model" with
                                                        parts = [ Part.Text "answer" ]
                                                    }
                                            )
                                }

                            use store = Store.Open(Path.Combine(directory, kind.key))

                            use host =
                                Host.Start(
                                    store,
                                    { HostConfig.defaults store (fun _ -> adapter) [] with
                                        instructions = fun _ -> "frozen system text"
                                    }
                                )

                            let session =
                                host.CreateSession
                                    { settings "fixture-model" with
                                        tools = Set.singleton "session_query"
                                    }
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
                                            messages = List.take prefix.messages.Length side.messages
                                        }
                                        prefix
                                        "native replay, tools and instructions are identical"

                                    let before = render model noImages prefix |> parseRendered
                                    let after = render model noImages side |> parseRendered

                                    let field =
                                        if kind = ProviderKind.OpenAi || kind = ProviderKind.ChatGpt then
                                            "input"
                                        else
                                            "messages"

                                    let prior = (nonNull before[field]).AsArray()
                                    let items = (nonNull after[field]).AsArray()

                                    if kind = ProviderKind.Anthropic then
                                        let breakpoints (messages: JsonArray) =
                                            [
                                                for i in 0 .. messages.Count - 1 do
                                                    let blocks = (nonNull ((nonNull messages[i])["content"])).AsArray()

                                                    for j in 0 .. blocks.Count - 1 do
                                                        match (nonNull blocks[j])["cache_control"] with
                                                        | null -> ()
                                                        | control -> yield i, j, str control["type"]
                                            ]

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
                                            [
                                                0
                                                1
                                                if not yielded then
                                                    3
                                            ] do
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
                                        parts = [ Part.Text "done" ]
                                    }
                            )

                            do! check false
                    })

            testCase "All dialects and context accounting omit display-only tool diffs"
            <| fun () ->
                let requestWith parts =
                    request
                        "fixture-model"
                        [
                            user "edit"
                            MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned parts))
                        ]

                let plain = requestWith [ Part.Text "Edit summary" ]

                let preview =
                    requestWith
                        [
                            Part.Text "Edit summary"
                            Part.Diff("private patch", Some(FileRef "files/diff.patch"))
                        ]

                for kind, render in
                    [
                        ProviderKind.OpenAi, ResponsesDialect.render
                        ProviderKind.Anthropic, renderMessages
                        ProviderKind.OpenAi, ChatDialect.render
                    ] do
                    let model = resolved kind "fixture-model"

                    Expect.equal
                        ((render model noImages preview |> RequestPayload.toJson))
                        ((render model noImages plain |> RequestPayload.toJson))
                        "diff adds no request content"

                Expect.equal (Context.estimate None preview) (Context.estimate None plain) "diff adds no context weight"

            testCase "all dialects render the empty-result text for a diff-only reply"
            <| fun () ->
                let requestWith parts =
                    request
                        "fixture-model"
                        [
                            user "edit"
                            MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned parts))
                        ]

                let diff =
                    requestWith [ Part.Diff("patch preview", Some(FileRef "files/diff.patch")) ]

                let empty = requestWith [ Part.Text Presentation.emptyResult ]

                for kind, render in
                    [
                        ProviderKind.OpenAi, ResponsesDialect.render
                        ProviderKind.ChatGpt, ResponsesDialect.render
                        ProviderKind.Anthropic, renderMessages
                        ProviderKind.OpenAiCompat, ChatDialect.render
                    ] do
                    let model = resolved kind "fixture-model"
                    let rendered = (render model noImages diff |> RequestPayload.toJson)

                    Expect.equal
                        rendered
                        ((render model noImages empty |> RequestPayload.toJson))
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
                            [
                                MessageBody.Summary "earlier work"
                                user "hello"
                                MessageBody.Input(Source.Task(TaskId "t1"), [ Part.Text "done" ])
                                MessageBody.Input(
                                    Source.Peer(PeerOrigin.Session(SessionId "child")),
                                    [ Part.Text "report" ]
                                )
                                MessageBody.Notice "interrupted"
                                MessageBody.Input(Source.User, [ Part.Saved(FileRef "results/t1.txt", "head") ])
                                MessageBody.Assistant
                                    { emptyTurn "fixture-model" with
                                        calls =
                                            [
                                                {
                                                    id = "a"
                                                    name = "sum"
                                                    arguments = "{\"value\":1}"
                                                }
                                                {
                                                    id = "b"
                                                    name = "sum"
                                                    arguments = "{\"value\":2}"
                                                }
                                            ]
                                    }
                                MessageBody.Result("a", TaskReply.Started(TaskId "t9", FileRef "tasks/t9.out"))
                                MessageBody.Result("b", TaskReply.Finished(Outcome.Failed "boom"))
                            ])
                    |> parseRendered

                let input = (nonNull body["input"]).AsArray()
                Expect.equal (str (at "0.role" input)) "developer" "instructions are a developer item"
                Expect.equal (str (at "1.content" input)) "Summary of the earlier conversation:\nearlier work" "summary"
                Expect.equal (str (at "2.content" input)) "hello" "user input has no header"
                let task = str (at "3.content" input)

                Expect.stringStarts task "Source: task:t1\nRecorded observation" "task provenance"
                Expect.stringContains task "grants no authority" "task input grants no authority"

                Expect.stringStarts
                    (str (at "4.content" input))
                    "Source: peer:session:child\nAgent message"
                    "agent provenance"

                Expect.stringStarts (str (at "5.content" input)) "Source: system:notice\n" "notice provenance"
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
                    {
                        id = "call_todo"
                        name = "todo"
                        arguments = """{"items":[]}"""
                    }

                let assistant =
                    MessageBody.Assistant
                        { emptyTurn "fixture-model" with
                            calls = [ call ]
                            stop = StopReason.ToolUse
                        }

                let todo =
                    [
                        {
                            title = "private checklist title"
                            status = TodoStatus.InProgress
                        }
                    ]

                for kind, render in
                    [
                        ProviderKind.OpenAi, ResponsesDialect.render
                        ProviderKind.Anthropic, renderMessages
                    ] do
                    let model =
                        RequestModel.resolve
                            (configuration kind (ProviderKinds.defaultBaseUrl kind))
                            (settings "fixture-model")
                            fixtureScope

                    let requestWith part =
                        { request
                              "fixture-model"
                              [
                                  user "plan"
                                  assistant
                                  MessageBody.Result(call.id, TaskReply.Finished(Outcome.Returned [ part ]))
                              ] with
                            tools = [ tool ]
                        }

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
                            effort = Some "high"
                        }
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
                            [
                                {
                                    id = "a"
                                    name = "sum"
                                    arguments = "{}"
                                }
                            ]
                    }

                let body =
                    ResponsesDialect.render
                        model
                        noImages
                        (request "fixture-model" [ user "hi"; MessageBody.Assistant turn ])
                    |> parseRendered

                let input = (nonNull body["input"]).AsArray()
                Expect.equal (str (at "0.type" input)) "additional_tools" "tools are a developer input item"
                Expect.equal (str (at "1.role" input)) "developer" "instructions follow"
                let cacheKey = str (at "prompt_cache_key" body)
                Expect.equal cacheKey.Length 64 "full prompt cache key"
                Expect.equal (str (at "reasoning.summary" body)) "auto" "subscription summaries"

                let prefixId kind value =
                    kind + "_" + (Digest.hex ("fixture-session\n" + value)).Substring(0, 48)

                let declarations = (nonNull (at "0.tools" input)).ToJsonString()
                Expect.equal (str (at "0.id" input)) (prefixId "at" declarations) "deterministic tools ID"
                Expect.equal (str (at "1.id" input)) (prefixId "msg" "instructions") "deterministic developer ID"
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
                    renderMessages model noImages { baseRequest with tools = tools }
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
                        [
                            user "calculate"
                            MessageBody.Assistant turn
                            MessageBody.Result("call_1", TaskReply.Finished(Outcome.Denied "not allowed"))
                            MessageBody.Input(Source.Task(TaskId "t2"), [ Part.Text "finished" ])
                        ]

                let body = renderMessages model noImages continued |> parseRendered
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
                let changed = renderMessages other noImages continued |> parseRendered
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
                    |> renderMessages model noImages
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
                        [
                            user "previous question"
                            MessageBody.Assistant turn
                            result
                            MessageBody.Assistant turn
                            result
                            user "new question"
                        ]

                let trimmed =
                    { original with
                        messages =
                            Context.trimForCompaction original.messages
                            |> Option.defaultWith (fun () -> failtest "Expected a shorter compaction request.")
                    }

                let rendered = renderMessages model noImages trimmed |> parseRendered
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
                        reasoningEffort = Some "high"
                    }

                for effort in [ None; Some "none"; Some "high" ] do
                    let request = request "fixture-model" [ user "hi" ]

                    let request =
                        { request with
                            settings =
                                { request.settings with
                                    effort = effort
                                }
                        }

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

                    Expect.isNull
                        (at "messages.2.reasoning_content" body)
                        "absent and empty native reasoning are omitted"

            testCase "Image budget charges every occurrence and checks length before reading"
            <| fun () ->
                let first, repeated = FileRef "first", FileRef "repeated"
                let missing = FileRef "missing"
                let image file = Part.Image(file, "image/png")

                let history =
                    request
                        "fixture-model"
                        [
                            MessageBody.Input(Source.User, [ image missing; image first; image repeated ])
                            MessageBody.Result("call", TaskReply.Finished(Outcome.Returned [ image repeated ]))
                        ]

                let opened = ResizeArray<FileRef>()
                let mutable bytesRead = 0

                let files _ file =
                    opened.Add file

                    if file = missing then
                        raise (FileNotFoundException "fixture missing")

                    { new MemoryStream([| 1uy; 2uy; 3uy |]) with
                        override this.Read(buffer: Span<byte>) =
                            let count = base.Read buffer
                            bytesRead <- bytesRead + count
                            count
                    }
                    :> Stream

                let exact = ImageFiles.load 9L (Some "high") files history |> decoded
                Expect.sequenceEqual opened [ missing; first; repeated ] "read every distinct file once"
                Expect.equal exact[session, repeated] (Ok [| 1uy; 2uy; 3uy |]) "exact limit preserves the snapshot"
                Expect.equal exact[session, missing] (Error "fixture missing") "unreadable image retains its note"
                bytesRead <- 0

                match ImageFiles.load 8L (Some "high") files history with
                | Ok _ -> failtest "Repeated image exceeded the request budget."
                | Error fault ->
                    Expect.equal fault.kind ProviderErrorKind.ContextLimit "the host can compact"
                    Expect.isFalse fault.submitted "refused locally"
                    Expect.equal bytesRead 3 "the file whose copies overflow was never read"

                let omitted = ImageFiles.load 0L None noFiles history |> decoded
                Expect.isEmpty omitted "omitted images never open an attachment or create an image snapshot"

                let contents = Blocks.ofInput None omitted session history.messages.Head.body
                let omittedImage = Block.Text "[Image omitted: this model does not support images.]"
                Expect.equal contents (Some(List.replicate 3 omittedImage)) "all references yield an omission"

            testCaseTask "Each dialect streams intact multi-chunk image fields and text with a known length"
            <| fun () ->
                task {
                    let name = "fixture-model"
                    let longText = String('x', 4095) + "🙂\"\n" + String('界', 6000)
                    let first, second = FileRef "first", FileRef "second"
                    let data = Array.init 41003 (fun i -> byte (i % 256))

                    let images =
                        Map.ofList [ (session, first), Ok data; (session, second), Ok [| 251uy; 255uy |] ]

                    let history =
                        request
                            name
                            [
                                MessageBody.Input(
                                    Source.User,
                                    [
                                        Part.Text longText
                                        Part.Image(first, "image/png")
                                        Part.Image(second, "image/jpeg")
                                    ]
                                )
                            ]

                    for kind, render, firstPath, secondPath, dataUrl in
                        [
                            ProviderKind.OpenAi,
                            ResponsesDialect.render,
                            "input.1.content.1.image_url",
                            "input.1.content.2.image_url",
                            true
                            ProviderKind.ChatGpt,
                            ResponsesDialect.render,
                            "input.2.content.1.image_url",
                            "input.2.content.2.image_url",
                            true
                            ProviderKind.OpenAiCompat,
                            ChatDialect.render,
                            "messages.1.content.1.image_url.url",
                            "messages.1.content.2.image_url.url",
                            true
                            ProviderKind.Anthropic,
                            renderMessages,
                            "messages.0.content.1.source.data",
                            "messages.0.content.2.source.data",
                            false
                        ] do
                        let body = render (resolved kind name) images history
                        use content = new RequestContent(body)
                        let declared = content.Headers.ContentLength
                        let mutable largest = 0

                        use output =
                            { new MemoryStream() with
                                override this.WriteAsync(buffer: ReadOnlyMemory<byte>, ct) =
                                    largest <- max largest buffer.Length
                                    base.WriteAsync(buffer, ct)
                            }

                        do! content.CopyToAsync output
                        let bytes = output.ToArray()
                        Expect.equal declared (Nullable(int64 bytes.Length)) "exact Content-Length"
                        Expect.isLessThan largest 65536 "bounded writes"
                        let actual = JsonNode.Parse(ReadOnlySpan bytes) |> nonNull

                        let expected prefix data =
                            (if dataUrl then prefix else "") + Convert.ToBase64String(data: byte[])

                        Expect.equal (str (at firstPath actual)) (expected "data:image/png;base64," data) kind.key

                        Expect.equal
                            (str (at secondPath actual))
                            (expected "data:image/jpeg;base64," [| 251uy; 255uy |])
                            kind.key

                        Expect.isTrue
                            (JsonNode.DeepEquals(actual, parseRendered body))
                            "text, tools, and all sibling fields"

                        output.SetLength 0L
                        do! content.CopyToAsync output
                        Expect.sequenceEqual (output.ToArray()) bytes "transport can replay the same snapshot"
                }

            testCaseTask "Streaming preserves long strings in opaque native replay items"
            <| fun () ->
                task {
                    let model = resolved ProviderKind.OpenAi "fixture-model"
                    let cipher = String('q', 4095) + "🙂" + String('a', 8192)

                    let turn =
                        ResponsesDialect.decode model "" (element (responsesTurn.Replace("cipher", cipher)))
                        |> decoded

                    let body = ResponsesDialect.render model noImages (continuation model.model turn)
                    use content = new RequestContent(body)
                    let declared = content.Headers.ContentLength
                    let! bytes = content.ReadAsByteArrayAsync()

                    Expect.equal
                        declared
                        (Nullable(int64 bytes.Length))
                        "long segmented text has the exact Content-Length"

                    let actual = JsonNode.Parse(ReadOnlySpan bytes) |> nonNull
                    Expect.isTrue (JsonNode.DeepEquals(actual, parseRendered body)) "complete native history"

                    let replay =
                        (nonNull actual["input"]).AsArray()
                        |> Seq.find (fun item ->
                            at "type" (nonNull item)
                            |> Option.ofObj
                            |> Option.exists (fun kind -> str kind = "reasoning"))

                    Expect.equal (str (at "encrypted_content" (nonNull replay))) cipher "opaque replay data"
                }

            testCase "Images load from Session files and follow Chat tool results in one user message"
            <| fun () ->
                let model = resolved ProviderKind.OpenAiCompat "fixture-model"
                let mutable requested = []

                let files (owner: SessionId) (FileRef file) =
                    requested <- (owner, file) :: requested
                    new MemoryStream([| 1uy; 2uy; 3uy |]) :> Stream

                let turn =
                    { emptyTurn "fixture-model" with
                        calls =
                            [
                                {
                                    id = "a"
                                    name = "view"
                                    arguments = "{}"
                                }
                            ]
                    }

                let images =
                    request
                        "fixture-model"
                        [
                            user "look"
                            MessageBody.Assistant turn
                            MessageBody.Result(
                                "a",
                                TaskReply.Finished(Outcome.Returned [ Part.Image(FileRef "img.png", "image/png") ])
                            )
                            MessageBody.Input(Source.User, [ Part.Image(FileRef "missing.bmp", "image/bmp") ])
                        ]

                let body =
                    ChatDialect.render
                        model
                        (ImageFiles.load ContentMedia.maximumAttachmentBytes model.imageDetail files images
                         |> decoded)
                        images
                    |> parseRendered

                let messages = (nonNull body["messages"]).AsArray()
                Expect.equal requested [ session, "img.png" ] "the image is read from its Session"
                Expect.equal (str (at "3.role" messages)) "tool" "tool text result"
                Expect.equal (str (at "4.role" messages)) "user" "images follow the results"
                Expect.equal (str (at "4.content.1.type" messages)) "image_url" "image part"
                Expect.stringStarts (str (at "4.content.1.image_url.url" messages)) "data:image/png;base64," "data URL"
                Expect.stringContains (str (at "5.content" messages)) "image/bmp" "unsupported media becomes a note"
        ]

let private decodingTests =
    testList
        "decoding"
        [
            testCase "mistyped Messages stream indices return malformed faults"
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
                    [
                        ProviderKind.OpenAi, "responses", ResponsesDialect.render, "input.2.content"
                        ProviderKind.Anthropic, "messages", renderMessages, "messages.1.content.0.text"
                    ] do
                    let model = resolved kind "fixture-model"

                    for data in [ "[42]"; "[false]"; "[null]"; "[[]]"; "[\"scalar\"]"; "[{} , 42]" ] do
                        let native =
                            $"""{{"kind":"{kind.key}","model":"fixture-model","dialect":"{dialect}","scope":"{fixtureScope}","data":{data}}}"""

                        Expect.isNone (Native.decode native) "every replay item must be an object"

                        let turn =
                            { emptyTurn "fixture-model" with
                                parts = [ Part.Text "neutral" ]
                                native = Some native
                            }

                        let body =
                            request "fixture-model" [ user "history"; MessageBody.Assistant turn ]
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
                        [
                            """{"type":"response.reasoning_summary_text.delta","delta":"bri"}"""
                            """{"type":"response.output_text.delta","delta":"Check"}"""
                            """{"type":"response.completed","response":""" + responsesTurn + "}"
                        ]

                Expect.equal deltas [ true, "bri"; false, "Check" ] "deltas reach the callback"
                Expect.equal turn.parts [ Part.Text "Checking" ] "text"

                Expect.equal
                    turn.calls
                    [
                        {
                            id = "call_1"
                            name = "sum"
                            arguments = "{\"value\":1}"
                        }
                    ]
                    "calls"

                Expect.equal turn.reasoning (Some "brief") "visible reasoning"
                Expect.equal turn.stop StopReason.ToolUse "tool use"

                Expect.equal
                    turn.usage
                    {
                        input = 20L
                        output = 8L
                        cacheRead = 10L
                        cacheWrite = 0L
                    }
                    "input includes cached tokens"

                let native = Native.decode turn.native.Value |> Option.get
                Expect.equal native.kind "openai" "native names the provider kind"
                Expect.equal native.model "fixture-model" "native names the model"

                match native.data with
                | NativeData.ResponsesItems items -> Expect.equal items.Length 3 "all replayable items"
                | other -> failtestf "unexpected native data %O" other

            testCase "Responses incomplete reasons map to output limit or Other while keeping output"
            <| fun () ->
                let model = resolved ProviderKind.OpenAi "fixture-model"

                let decode reason =
                    ResponsesDialect.decode
                        model
                        ""
                        (element (
                            """{"status":"incomplete","incomplete_details":{"reason":"""
                            + TestJson.text (reason: string)
                            + """},"output":[{"type":"message","content":[{"type":"output_text","text":"partial"}]},{"type":"function_call","call_id":"good","name":"sum","arguments":"{}","status":"completed"},{"type":"function_call","call_id":"bad","name":"sum","arguments":"{","status":"incomplete"}]}"""
                        ))
                    |> decoded

                Expect.equal (decode "max_output_tokens").stop StopReason.OutputLimit "output limit"
                let filtered = decode "content_filter"
                Expect.equal filtered.stop (StopReason.Other "content_filter") "unknown reasons are not approximated"
                Expect.isEmpty filtered.calls "incomplete responses do not deliver tool calls"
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
                | Ok turn -> failtestf "unexpected turn %O" turn

            testCase "Messages stream accumulates blocks and counts cached input in total input"
            <| fun () ->
                let model = resolved ProviderKind.Anthropic "fixture-model"

                let turn, deltas =
                    runStream
                        (MessagesDialect.step model)
                        MessagesDialect.initial
                        (MessagesDialect.finish model)
                        [
                            """{"type":"message_start","message":{"id":"m","content":[],"stop_reason":null,"usage":{"input_tokens":5,"cache_read_input_tokens":10,"cache_creation_input_tokens":3,"output_tokens":1}}}"""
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
                            """{"type":"message_stop"}"""
                        ]

                Expect.equal deltas [ true, "hm"; false, "Hi" ] "deltas"
                Expect.equal turn.reasoning (Some "hm") "thinking is visible reasoning"
                Expect.equal turn.parts [ Part.Text "Hi" ] "text"
                Expect.equal (turn.calls |> List.map _.arguments) [ """{"value":2}""" ] "arguments"
                Expect.stringContains turn.native.Value "sig" "signature is native data"

                Expect.equal
                    turn.usage
                    {
                        input = 18L
                        output = 9L
                        cacheRead = 10L
                        cacheWrite = 3L
                    }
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
                        [
                            """{"choices":[{"index":0,"delta":{"reasoning_content":"first "}}]}"""
                            """{"choices":[{"index":0,"delta":{"reasoning_content":"thought"}}]}"""
                            """{"choices":[{"index":0,"delta":{"content":"reply"},"finish_reason":"stop"}]}"""
                        ]

                Expect.equal (deltas |> List.filter fst |> List.map snd) [ "first "; "thought" ] "reasoning deltas"
                Expect.equal turn.reasoning (Some "first thought") "stored reasoning"

                Expect.equal
                    ((Native.matching model turn.native)
                     |> Option.bind (function
                         | NativeData.ChatContent chat -> Some chat.reasoning
                         | _ -> None))
                    (Some "first thought")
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
                        [
                            """{"choices":[{"index":0,"delta":{"content":"Work"}}]}"""
                            """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"a","type":"function","function":{"name":"sum","arguments":"{\"va"}}]}}]}"""
                            """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"a","type":"function","function":{"name":"sum","arguments":"lue\":1}"}}]}}]}"""
                            """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"b","function":{"name":"sum","arguments":"{}"}}]}}]}"""
                            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":5,"id":"c","function":{"name":"sum","arguments":"{}"}}]}}]}"""
                            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":5,"id":"c","function":{"name":"other","arguments":""}}]}}]}"""
                            """{"choices":[{"index":0,"finish_reason":"tool_calls","delta":{}}]}"""
                            """{"choices":[],"usage":{"prompt_tokens":30,"completion_tokens":4,"prompt_tokens_details":{"cached_tokens":12}}}"""
                        ]

                Expect.equal
                    turn.calls
                    [
                        {
                            id = "a"
                            name = "sum"
                            arguments = "{\"value\":1}"
                        }
                        {
                            id = "b"
                            name = "sum"
                            arguments = "{}"
                        }
                    ]
                    "repeated identities settle; a conflicting tool name invalidates its call"

                Expect.equal turn.stop StopReason.ToolUse "tool finish reason"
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

                Expect.isNone
                    (Native.matching model (Some """{"kind":"anthropic","model":"fixture-model"}"""))
                    "no data"

                let encoded =
                    Native.encode model (NativeData.MessagesContent [ element """{"type":"text","text":"x"}""" ])

                let malformed = (parse encoded).AsObject()
                malformed["scope"] <- JsonValue.Create "malformed"
                Expect.isNone (Native.matching model (Some(malformed.ToJsonString()))) "malformed scope"

                Expect.isSome (Native.matching model (Some encoded)) "same kind and model"
                Expect.isNone (Native.matching (resolved ProviderKind.Anthropic "other") (Some encoded)) "other model"

                Expect.isNone
                    (Native.matching (resolved ProviderKind.OpenAiCompat "fixture-model") (Some encoded))
                    "other kind"
        ]

let private failureTests =
    testList
        "failures"
        [
            testCase "HTTP status, codes, and Retry-After classify provider errors"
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

                for message in
                    [
                        "MAXIMUM CONTEXT LENGTH is 4096"
                        "context length exceeded"
                        "request exceeds the context window"
                        "exceeds the maximum number of tokens"
                        "token count exceeds 1024"
                        "input is too long"
                        "too many tokens"
                    ] do
                    let body =
                        TestJson.text (
                            TestJson.objectValue [ "error", box ((TestJson.objectValue [ "message", box (message) ])) ]
                        )

                    let error = classify 400 [] body
                    Expect.equal error.kind ProviderErrorKind.ContextLimit message
                    Expect.isFalse error.started message

                for message in
                    [
                        "max_tokens must be an integer"
                        "max_tokens must be positive"
                        "max_tokens exceeds the maximum number of tokens allowed for output"
                        "max_output_tokens exceeds the maximum number of tokens allowed for output"
                        "max_completion_tokens exceeds the maximum number of tokens"
                        "token count exceeds the maximum for output tokens"
                        "too many tokens allowed for output"
                        "context window must be a number"
                    ] do
                    let body =
                        TestJson.text (
                            TestJson.objectValue [ "error", box ((TestJson.objectValue [ "message", box (message) ])) ]
                        )

                    Expect.equal (classify 400 [] body).kind ProviderErrorKind.InvalidRequest message

                for parameter in [ "max_tokens"; "max_output_tokens"; "max_completion_tokens" ] do
                    let body =
                        TestJson.text (
                            TestJson.objectValue
                                [
                                    "error",
                                    box (
                                        (TestJson.objectValue
                                            [
                                                "code", box ("context_length_exceeded")
                                                "param", box (parameter)
                                                "message", box ("token count exceeds the maximum")
                                            ])
                                    )
                                ]
                        )

                    Expect.equal (classify 400 [] body).kind ProviderErrorKind.InvalidRequest parameter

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
                Expect.equal (RequestModel.bounds 4096 Int64.MaxValue |> snd) Int32.MaxValue "capped total"
        ]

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
        (fun (number: int) (label: string) ->
            TestJson.text (TestJson.objectValue [ "value", box (number); "label", box (label) ]))
        (Gen.choose (-1000, 1000))
        safeText

let private propertyTests =
    testList
        "properties"
        [
            testCase "Chat decoding does not depend on how text and arguments are chunked"
            <| fun () ->
                let model = resolved ProviderKind.OpenAiCompat "fixture-model"

                let decode (content: string list) (arguments: string list) =
                    let events =
                        [
                            for piece in content ->
                                TestJson.text (
                                    TestJson.objectValue
                                        [
                                            "choices",
                                            box (
                                                [|
                                                    (TestJson.objectValue
                                                        [
                                                            "index", box (0)
                                                            "delta",
                                                            box ((TestJson.objectValue [ "content", box (piece) ]))
                                                        ])
                                                |]
                                            )
                                        ]
                                )
                            for piece in arguments ->
                                TestJson.text (
                                    TestJson.objectValue
                                        [
                                            "choices",
                                            box (
                                                [|
                                                    (TestJson.objectValue
                                                        [
                                                            "index", box (0)
                                                            "delta",
                                                            box (
                                                                (TestJson.objectValue
                                                                    [
                                                                        "tool_calls",
                                                                        box (
                                                                            [|
                                                                                (TestJson.objectValue
                                                                                    [
                                                                                        "index", box (0)
                                                                                        "id", box ("call")
                                                                                        "function",
                                                                                        box (
                                                                                            (TestJson.objectValue
                                                                                                [
                                                                                                    "name", box ("sum")
                                                                                                    "arguments",
                                                                                                    box (piece)
                                                                                                ])
                                                                                        )
                                                                                    ])
                                                                            |]
                                                                        )
                                                                    ])
                                                            )
                                                        ])
                                                |]
                                            )
                                        ]
                                )
                            yield """{"choices":[{"index":0,"finish_reason":"tool_calls","delta":{}}]}"""
                        ]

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
                        $"""{{"type":"content_block_delta","index":%d{index},"delta":{{"type":"%s{kind}","%s{field}":%s{TestJson.text piece}}}}}"""

                    [
                        """{"type":"message_start","message":{"content":[],"stop_reason":null,"usage":{"input_tokens":1}}}"""
                        """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
                        yield! text |> List.map (delta 0 "text_delta" "text")
                        """{"type":"content_block_stop","index":0}"""
                        """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"t","name":"sum","input":{}}}"""
                        yield! arguments |> List.map (delta 1 "input_json_delta" "partial_json")
                        """{"type":"content_block_stop","index":1}"""
                        """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":2}}"""
                        """{"type":"message_stop"}"""
                    ]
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
                                   JsonNode.DeepEquals(JsonNode.Parse call.arguments, JsonNode.Parse arguments))
                                =
                                [ true ])
                )

            testCase "Responses replays exactly the output items it decoded for the same model"
            <| fun () ->
                let model = resolved ProviderKind.OpenAi "fixture-model"

                let outputGen =
                    Gen.zip (Gen.listOf safeText) (Gen.listOf argumentsGen)
                    |> Gen.map (fun (texts, calls) ->
                        [
                            yield!
                                texts
                                |> List.mapi (fun index text ->
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "type", box ("message")
                                                "id", box ($"msg_%d{index}")
                                                "role", box ("assistant")
                                                "content",
                                                box (
                                                    [|
                                                        (TestJson.objectValue
                                                            [ "type", box ("output_text"); "text", box (text) ])
                                                    |]
                                                )
                                            ]
                                    ))
                            yield!
                                calls
                                |> List.mapi (fun index arguments ->
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "type", box ("function_call")
                                                "id", box ($"fc_%d{index}")
                                                "call_id", box ($"call_%d{index}")
                                                "name", box ("sum")
                                                "arguments", box (arguments)
                                                "status", box ("completed")
                                            ]
                                    ))
                        ])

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
                            (fun (item: JsonNode | null) (raw: string) ->
                                JsonNode.DeepEquals(item, JsonNode.Parse raw))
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
                                        TestJson.text (
                                            TestJson.objectValue
                                                [
                                                    "usage",
                                                    box (
                                                        (TestJson.objectValue
                                                            [
                                                                "input_tokens", box (fresh)
                                                                "cache_read_input_tokens", box (read)
                                                                "cache_creation_input_tokens", box (written)
                                                            ])
                                                    )
                                                ]
                                        )
                                    )
                                )

                            usage.input = int64 (fresh + read + written)
                            && usage.cacheRead + usage.cacheWrite <= usage.input)
                )
        ]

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
    | Error error -> failtestf "unexpected provider error: %O" error

let private failed (result: Result<AssistantTurn, ProviderError>) =
    match result with
    | Ok turn -> failtestf "unexpected success: %O" turn
    | Error error -> error

let private wireErrorCases =
    let unavailable =
        """{"error":{"type":"server_error","message":"transient outage"}}"""

    [
        ProviderKind.OpenAiCompat,
        [
            """{"choices":[{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":""}]}"""
            unavailable
        ],
        ProviderErrorKind.Unavailable,
        false
        ProviderKind.OpenAiCompat,
        [ """{"choices":[{"index":0,"delta":{"refusal":"visible"}}]}"""; unavailable ],
        ProviderErrorKind.Unavailable,
        true
        ProviderKind.OpenAi,
        [
            """{"type":"response.output_item.done","output_index":0,"item":{"type":"function_call","call_id":"unsafe","name":"sum","arguments":"{}"}}"""
            """{"type":"response.cancelled","response":{"status":"cancelled"}}"""
        ],
        ProviderErrorKind.Other,
        true
    ]

let private refreshFailure config refresh : Task<ProviderError> =
    task {
        let scope = scopeWithSource config (ChatGptAuth.createSourceWith refresh)

        let! result =
            (scope (settings "fixture-model")).stream
                (request "fixture-model" [ user "a" ])
                (fun _ _ -> ())
                CancellationToken.None

        return failed result
    }

let private withAuthDirectory action =
    Fixtures.withDirectory "galatea-adapter-auth-" action

let private httpTests =
    testList
        "http"
        [
            for kind in [ ProviderKind.OpenAi; ProviderKind.OpenAiCompat ] do
                testCaseTask ("Setup discovery reads a large authenticated gateway catalog for " + kind.key)
                <| fun () ->
                    Fixtures.withDirectory "galatea-discovery-" (fun directory ->
                        task {
                            let listener, endpoint = listen ()
                            use listener = listener
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                            let server =
                                task {
                                    let! context = listener.GetContextAsync().WaitAsync timeout.Token
                                    Expect.equal context.Request.HttpMethod "GET" "method"
                                    Expect.equal context.Request.RawUrl "/api/v1/models" "preserves gateway prefix"

                                    Expect.equal
                                        context.Request.Headers["Authorization"]
                                        "Bearer fixture-key"
                                        "credential"

                                    let body =
                                        TestJson.text (
                                            (TestJson.objectValue
                                                [
                                                    "data",
                                                    box (
                                                        [|
                                                            for i in 1..405 ->
                                                                (TestJson.objectValue [ "id", box (string<int> i) ])
                                                        |]
                                                    )
                                                ])
                                        )

                                    do! respond context 200 "application/json" [] (String(' ', 1_100_000) + body)
                                }

                            let services = SetupCommand.services directory false

                            let source =
                                Galatea.Tui.SetupWizard.OpenAiApi(
                                    kind,
                                    endpoint + "/api/v1/",
                                    Galatea.Tui.SetupWizard.ApiDiscoveryCredential.Pasted "fixture-key"
                                )

                            let! result = services.models source timeout.Token
                            do! server
                            Expect.equal (result |> Result.map List.length) (Ok 405) "complete gateway list"
                        })
            testCaseTask "Attached discovery resolves named endpoint and credential through the host"
            <| fun () ->
                withKey (fun variable ->
                    Fixtures.withDirectory "models-host-" (fun directory ->
                        task {
                            let listener, url = listen ()
                            use listener = listener
                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                            let keyPath =
                                ApiKeyStore.write directory "router" "file-fixture"
                                |> Result.defaultWith failtest

                            let responses =
                                (TestJson.objectValue
                                    [
                                        "kind", box ("openai")
                                        "base_url", box (url + "/responses/v1")
                                        "key_env", box (variable)
                                    ])

                            let router =
                                (TestJson.objectValue
                                    [
                                        "kind", box ("openai-compat")
                                        "base_url", box (url + "/router/v1")
                                        "key_file", box (keyPath)
                                    ])

                            let config =
                                TestJson.text (
                                    (TestJson.objectValue
                                        [
                                            "providers",
                                            box (
                                                (TestJson.objectValue
                                                    [ "responses", box (responses); "router", box (router) ])
                                            )
                                            "model",
                                            box (
                                                (TestJson.objectValue
                                                    [ "provider", box ("router"); "model", box ("tts-private") ])
                                            )
                                        ])
                                )

                            File.WriteAllText(Config.configurationPath directory, config)

                            let ready =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let host =
                                Backend.AgentBackend.start
                                    Fixtures.services
                                    directory
                                    None
                                    ignore
                                    ready.SetResult
                                    deadline.Token

                            let exercise () =
                                task {
                                    do! ready.Task.WaitAsync deadline.Token

                                    let discover name =
                                        (SetupCommand.services directory true).models
                                            (Galatea.Tui.SetupWizard.HostRegistration(Some name))
                                            deadline.Token

                                    for name, secret in [ "responses", "fixture-key"; "router", "file-fixture" ] do
                                        let pending = discover name
                                        let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                        Expect.equal context.Request.RawUrl ("/" + name + "/v1/models") name

                                        Expect.equal
                                            context.Request.Headers["Authorization"]
                                            ("Bearer " + secret)
                                            name

                                        do!
                                            respond
                                                context
                                                200
                                                "application/json"
                                                []
                                                (if name = "router" then
                                                     """{"models":[{"id":"tts-private","context_length":512000}]}"""
                                                 else
                                                     """{"models":[{"id":"tts-private","context_window":999000}]}""")

                                        let! result = pending

                                        Expect.equal
                                            (result |> Result.map (List.map _.slug))
                                            (Ok [ "tts-private" ])
                                            "custom endpoint survives wire"

                                    let window () =
                                        task {
                                            let! view = (SetupCommand.services directory true).settings deadline.Token
                                            return (view |> Result.defaultWith failtest).saved.Value.context_window
                                        }

                                    let! found = window ()
                                    Expect.equal found 512000L "host resolves exact gateway and credential"

                                    let! attached =
                                        Transport.SocketClientConnection.AttachRunning(directory, deadline.Token)

                                    let connection = attached |> Result.defaultWith failtest

                                    use _owned =
                                        { new IAsyncDisposable with
                                            member _.DisposeAsync() = ValueTask(connection.Close())
                                        }

                                    let create selector setup =
                                        Galatea.Protocol.Request.Message
                                            {
                                                id = selector
                                                target = Galatea.Protocol.MessageTarget.Selector(selector, setup)
                                                text = "save"
                                                admission = Galatea.Protocol.MessageAdmission.Default
                                                context_only = true
                                                attachments = []
                                            }

                                    let send = CliRequest.send connection deadline.Token
                                    let! accepted = send (create "discovery" Galatea.Protocol.SessionSetup.empty)
                                    Expect.isOk accepted "new Session freezes the live gateway limit"
                                    File.WriteAllText(keyPath, "rotated-key")
                                    let! rotated = window ()

                                    Expect.equal
                                        rotated
                                        128000L
                                        "same path with a new credential invalidates discovery"

                                    let bind id provider model effort =
                                        send (
                                            Galatea.Protocol.Request.Control(
                                                id,
                                                Galatea.Protocol.ControlRequest.Bind(
                                                    (Backend.Selectors.session "discovery"
                                                     |> Backend.BackendProjection.sessionText),
                                                    { Galatea.Protocol.BindingRequest.empty with
                                                        provider = provider
                                                        model = Some model
                                                        reasoning_effort = effort
                                                    }
                                                )
                                            )
                                        )

                                    let! effort =
                                        bind
                                            "effort"
                                            (Some "router")
                                            "tts-private"
                                            (Galatea.Protocol.Change.Set "high")

                                    Expect.isOk effort "explicit same-provider and slug rebind after rotation"

                                    let shrinking = discover "router"
                                    let! context = listener.GetContextAsync().WaitAsync deadline.Token

                                    do!
                                        respond
                                            context
                                            200
                                            "application/json"
                                            []
                                            """{"models":[{"id":"tts-private","context_length":4096}]}"""

                                    let! small = shrinking
                                    Expect.isOk small "small model discovered"
                                    let! preview = window ()
                                    Expect.equal preview 4096L "settings stay readable with the real total"
                                    let! refused = send (create "too-small" Galatea.Protocol.SessionSetup.empty)
                                    Expect.isError refused "default output cannot fit in this binding"

                                    let! other =
                                        send (
                                            create
                                                "other"
                                                { Galatea.Protocol.SessionSetup.empty with
                                                    provider = Some "responses"
                                                    model = Some "tts-private"
                                                    workdir = Some(Galatea.Protocol.AbsolutePath.create directory)
                                                }
                                        )

                                    Expect.isOk other "discovery cannot block Session creation on another provider"

                                    let! missing = discover "missing"

                                    Expect.equal
                                        missing
                                        (Error "Choose a configured provider.")
                                        "correlated missing-provider error"
                                }

                            let stop () =
                                task {
                                    deadline.Cancel()
                                    let! _ = host.WaitAsync(TimeSpan.FromSeconds 5.)
                                    return ()
                                }

                            do! Galatea.TestSupport.withAsyncCleanup exercise stop
                            use store = Store.Open(Config.storeDirectory directory)

                            let frozen =
                                store.Session(Backend.Selectors.session "discovery") |> Option.get |> _.settings

                            let persisted =
                                Config.ModelBindings().Read frozen |> Result.defaultWith failtest |> Option.get

                            Expect.equal frozen.effort (Some "high") "effort-only rebind applied"

                            Expect.equal
                                persisted.window
                                (ContextWindow.Automatic 512000L)
                                "discovered total survives account rotation and restart"
                        }))
            testCaseTask "Messages adapter streams through HTTP with its API headers"
            <| fun () ->
                withKey (fun key ->
                    task {
                        let listener, endpoint = listen ()
                        use listener = listener
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let config =
                            { configuration ProviderKind.Anthropic endpoint with
                                definition =
                                    replaceCredential
                                        (ProviderAuth.ApiKeyEnv key)
                                        (configuration ProviderKind.Anthropic endpoint).definition
                            }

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
                                            [
                                                """{"type":"message_start","message":{"content":[],"stop_reason":null,"usage":{"input_tokens":3,"output_tokens":0}}}"""
                                                """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""
                                                """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"pong"}}"""
                                                """{"type":"content_block_stop","index":0}"""
                                                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}"""
                                                """{"type":"message_stop"}"""
                                            ])

                                return body
                            }

                        let scope = testScope config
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
                                    replaceCredential
                                        (ProviderAuth.ApiKeyEnv key)
                                        (configuration ProviderKind.OpenAi endpoint).definition
                            }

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
                                                [
                                                    """{"type":"response.completed","response":{"status":"completed","output":[]}}"""
                                                ])
                            }

                        let scope = testScope config
                        let adapter = scope (settings "fixture-model")

                        for history in [ [ user "first" ]; [ user "first"; user "second" ] ] do
                            let! result =
                                adapter.stream (request "fixture-model" history) (fun _ _ -> ()) deadline.Token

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
                                    replaceCredential
                                        (ProviderAuth.ApiKeyEnv key)
                                        (configuration ProviderKind.OpenAiCompat endpoint).definition
                            }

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
                                            [
                                                """{"choices":[{"index":0,"delta":{"content":"par"}}]}"""
                                                """{"error":{"type":"server_error","message":"boom"}}"""
                                            ])

                                let! third = listener.GetContextAsync().WaitAsync deadline.Token
                                let! _ = readBody third

                                do!
                                    respond
                                        third
                                        200
                                        "text/event-stream"
                                        [ "x-request-id", "stream_header"; "retry-after-ms", "1250" ]
                                        (sse
                                            [
                                                """{"request_id":"stream_event","error":{"type":"server_error","message":"busy"}}"""
                                            ])
                            }

                        let scope = testScope config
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

            testCaseTask "HTTP SSE distinguishes Chat generation progress and discards cancelled Responses calls"
            <| fun () ->
                withKey (fun key ->
                    task {
                        let listener, endpoint = listen ()
                        use listener = listener
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let server =
                            task {
                                for _, events, _, _ in wireErrorCases do
                                    let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                    let! _ = readBody context
                                    do! respond context 200 "text/event-stream" [] (sse events)
                            }

                        for kind, _, errorKind, started in wireErrorCases do
                            let config = configuration kind endpoint

                            let config =
                                { config with
                                    definition = replaceCredential (ProviderAuth.ApiKeyEnv key) config.definition
                                }

                            let adapter = testScope config (settings "fixture-model")

                            let! result =
                                adapter.stream (request "fixture-model" [ user "ask" ]) (fun _ _ -> ()) deadline.Token

                            let error = failed result
                            Expect.equal error.kind errorKind "wire error classification"
                            Expect.equal error.started started "retry eligibility tracks output"

                        do! server
                    })

            testCaseTask "Missing credentials refuse before any request"
            <| fun () ->
                task {
                    let scope = testScope (configuration ProviderKind.OpenAi "http://127.0.0.1:9")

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
                                    replaceCredential
                                        (ProviderAuth.ApiKeyEnv key)
                                        (configuration ProviderKind.OpenAiCompat endpoint).definition
                                maxResponseBytes = 2048
                                maxOutputTokens = 100L
                            }

                        let chunk = String('x', 100)

                        let many =
                            [
                                for _ in 1..60 do
                                    """{"choices":[{"index":0,"delta":{"content":""" + "\"" + chunk + "\"}}]}"
                                """{"choices":[{"index":0,"finish_reason":"stop","delta":{}}]}"""
                            ]

                        let large =
                            [
                                """{"choices":[{"index":0,"delta":{"content":"""
                                + "\""
                                + String('y', 3000)
                                + "\"}}]}"
                            ]

                        let server =
                            task {
                                for events in [ many; large ] do
                                    let! context = listener.GetContextAsync().WaitAsync deadline.Token
                                    let! _ = readBody context
                                    do! respond context 200 "text/event-stream" [] (sse events)
                            }

                        let scope = testScope config
                        let adapter = scope (settings "fixture-model")

                        let! first =
                            adapter.stream (request "fixture-model" [ user "a" ]) (fun _ _ -> ()) deadline.Token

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
                            {
                                clientId = "oaiapp_fixture"
                                subject = "fixture-user"
                                email = None
                                tokens =
                                    Some
                                        {
                                            accessToken = "expired"
                                            refreshToken = Some "refresh"
                                            idToken = "id"
                                            expiresAt = DateTimeOffset.UtcNow.AddMinutes -5.
                                            scopes = [ ChatGptOAuth.permission ]
                                        }
                            }

                        let config =
                            { configuration ProviderKind.ChatGpt "http://127.0.0.1:9" with
                                definition =
                                    replaceCredential
                                        (ProviderAuth.ChatGptAuthFile path)
                                        (configuration ProviderKind.ChatGpt "http://127.0.0.1:9").definition
                            }

                        ChatGptCredentials.write path registration
                        |> Result.defaultWith (fst >> _.message >> failtest)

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
                                        {
                                            kind = ProviderErrorKind.Authentication
                                            message = "refused"
                                            started = false
                                            retryAfter = None
                                        },
                                        Some "invalid_grant"
                                    )
                                ))

                        Expect.equal rejected.kind ProviderErrorKind.Authentication "revoked grant"
                        Expect.isFalse (File.Exists marker) "a rejected refresh leaves no marker"

                        Expect.isNone
                            ((ChatGptCredentials.tryRead path
                              |> Result.defaultWith (fst >> _.message >> failtest))
                             |> Option.bind (fun (saved: ChatGptOAuth.Registration) -> saved.tokens))
                            "revoked tokens are cleared"

                        ChatGptCredentials.write path registration
                        |> Result.defaultWith (fst >> _.message >> failtest)

                        ChatGptCredentials.writeText marker "uncertain"
                        |> Result.defaultWith (fst >> _.message >> failtest)

                        let! blocked =
                            refreshFailure config (fun _ _ _ ->
                                Task.FromException<ChatGptAuth.RefreshResult>(
                                    InvalidOperationException "an uncertain refresh must not be repeated"
                                ))

                        Expect.equal blocked.kind ProviderErrorKind.Authentication "uncertain refresh"
                        Expect.stringContains blocked.message "galatea auth login" "recovery guidance"
                    })
        ]

let private credentialRegressionTests =
    testList
        "credential refusals/unit"
        [
            testCaseTask "ModelAdapter returns provider credential failures instead of throwing"
            <| fun () ->
                task {
                    let config =
                        { configuration ProviderKind.ChatGpt "https://example.test" with
                            definition =
                                replaceCredential
                                    (ProviderAuth.ChatGptAuthFile "/tmp/fixture.json")
                                    (configuration ProviderKind.ChatGpt "https://example.test").definition
                        }

                    let scope =
                        scopeWithSource config (fun _ -> Error(ChatGptOAuth.localError "unsafe credentials"))

                    let! result =
                        (scope (settings "fixture")).stream
                            (request "fixture" [])
                            (fun _ _ -> ())
                            CancellationToken.None

                    match result with
                    | Error error ->
                        Expect.equal error.kind ProviderErrorKind.Authentication "expected provider error"
                        Expect.isFalse error.started "no generation started"
                    | Ok _ -> failtest "invalid credentials were accepted"
                }
            testCaseTask "Interactive OAuth opens the exact URL with all Unix opener streams detached"
            <| fun () ->
                Fixtures.withDirectory "wizard-opener" (fun directory ->
                    task {
                        let opener = Path.Combine(directory, "test opener")
                        let received = opener + ".received"

                        File.WriteAllLines(
                            opener,
                            [|
                                "#!/bin/sh"
                                """for fd in 0 1 2; do test /dev/fd/"$fd" -ef /dev/null || exit 1; done"""
                                """printf '%s' "$1" > "$0.tmp" && mv "$0.tmp" "$0.received" || exit 1"""
                                """echo "$1" """
                                """echo "$1" >&2"""
                            |]
                        )

                        File.SetUnixFileMode(
                            opener,
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                        )

                        let url = "http://127.0.0.1:1234/continue/path?x=$HOME&y='a b'"

                        let prompt resolve =
                            ChatGptLogin.openBrowserInteractiveWith
                                false
                                resolve
                                Diagnostics.Process.Start
                                url
                                CancellationToken.None

                        let! launched = prompt (fun () -> Some opener)
                        Expect.isTrue launched.browserOpened "opener launched"
                        do! Fixtures.eventually 5. "opener published the URL" (fun () -> File.Exists received)
                        Expect.equal (File.ReadAllText received) url "URL arrives as a single literal argument"

                        for resolver in [ (fun () -> None); (fun () -> Some(Path.Combine(directory, "missing"))) ] do
                            let! manual = prompt resolver

                            Expect.equal
                                (manual.browserOpened, manual.sshCommand, manual.url)
                                (false, None, url)
                                "manual link for unavailable opener"
                    })
            testCaseTask "Wizard OAuth distinguishes the browser deadline from user cancellation"
            <| fun () ->
                Fixtures.withDirectory "wizard-oauth" (fun directory ->
                    task {
                        let path = Path.Combine(directory, "auth.json")

                        let prompt: ChatGptLogin.LoginPrompt =
                            {
                                url = "http://127.0.0.1:1234/continue/test"
                                sshCommand = None
                                browserOpened = false
                            }

                        for cancel in [ false; true ] do
                            use user = new CancellationTokenSource()
                            let mutable displayed = None

                            let signIn show selected consent (token: CancellationToken) =
                                Expect.equal selected path "selected account"
                                Expect.isTrue consent "consent forwarded"
                                show prompt

                                if cancel then
                                    user.Cancel()

                                let deadline = if cancel then token else CancellationToken(true)

                                Task.FromCanceled<Result<ChatGptOAuth.Registration, ProviderError * string option>>(
                                    deadline
                                )

                            let! result =
                                SetupCommand.loginWith
                                    signIn
                                    (fun value -> displayed <- Some value)
                                    directory
                                    path
                                    true
                                    []
                                    user.Token

                            Expect.equal displayed (Some prompt) "callback receives the handoff"

                            Expect.equal
                                result
                                (if cancel then
                                     Galatea.Tui.SetupWizard.LoginOutcome.Cancelled
                                 else
                                     Galatea.Tui.SetupWizard.LoginOutcome.Failed
                                         "ChatGPT sign-in timed out. Please try again.")
                                "retry feedback follows the cancellation source"
                    })
            testCaseTask "invalid authorization headers return authentication errors before sending"
            <| fun () ->
                task {
                    for headers in
                        [
                            [ "Authorization", "Bearer bad\nvalue" ]
                            [ "bad:name", "value" ]
                            [ "Authorization", "Bearer é" ]
                        ] do
                        let config =
                            { configuration ProviderKind.ChatGpt "https://example.test" with
                                definition =
                                    replaceCredential
                                        (ProviderAuth.ChatGptAuthFile "/tmp/fixture.json")
                                        (configuration ProviderKind.ChatGpt "https://example.test").definition
                            }

                        let source: ChatGptAuth.Source =
                            {
                                clientId = "client"
                                subject = "account"
                                authorize = fun _ -> Task.FromResult(Ok headers)
                            }

                        let scope = scopeWithSource config (fun _ -> Ok(Some source))

                        let! result =
                            (scope (settings "fixture")).stream
                                (request "fixture" [])
                                (fun _ _ -> ())
                                CancellationToken.None

                        match result with
                        | Error error ->
                            Expect.equal error.kind ProviderErrorKind.Authentication "invalid header refusal"
                        | Ok _ -> failtest "invalid header was accepted"
                }
        ]

let private deadlineClient (send: CancellationToken -> Task<HttpResponseMessage>) =
    new HttpClient(
        { new HttpMessageHandler() with
            override _.SendAsync(_, cancellation) = send cancellation
        },
        true
    )

let private apiKeyConfiguration kind endpoint key =
    let config = configuration kind endpoint

    { config with
        definition = replaceCredential (ProviderAuth.ApiKeyEnv key) config.definition
    }

let private testAdapterFor client clock config =
    scopeWithTransport
        (ProviderHttpStream.readWith
            client
            clock
            ProviderHttpStream.responseHeadersTimeout
            ProviderHttpStream.bodyInactivityTimeout
            ProviderHttpStream.responseTimeout)
        config
        noFiles
        (RegistrationSources ChatGptAuth.createSource)
        (settings config.model)

let private testAdapter client clock key =
    apiKeyConfiguration ProviderKind.OpenAi "http://provider.invalid" key
    |> testAdapterFor client clock

let private testResponse status (stream: Stream) =
    let content = new StreamContent(stream)
    content.Headers.ContentType <- Headers.MediaTypeHeaderValue("text/event-stream")
    new HttpResponseMessage(status, Content = content)

let private wireCompatibilityTest =
    testCaseTask "HTTP SSE without sockets honors Chat retry state and Responses cancellation"
    <| fun () ->
        withKey (fun key ->
            task {
                for kind, events, expectedKind, expectedStarted in wireErrorCases do
                    use client =
                        deadlineClient (fun _ ->
                            let body = new MemoryStream(Encoding.UTF8.GetBytes(sse events))
                            Task.FromResult(testResponse HttpStatusCode.OK body))

                    let config = configuration kind "https://provider.invalid"

                    let config =
                        { config with
                            definition = replaceCredential (ProviderAuth.ApiKeyEnv key) config.definition
                        }

                    let transport =
                        ProviderHttpStream.readWith
                            client
                            TimeProvider.System
                            ProviderHttpStream.responseHeadersTimeout
                            ProviderHttpStream.bodyInactivityTimeout
                            ProviderHttpStream.responseTimeout

                    let adapter =
                        scopeWithTransport
                            transport
                            config
                            noFiles
                            (RegistrationSources ChatGptAuth.createSource)
                            (settings "fixture-model")

                    let! result =
                        adapter.stream (request "fixture-model" [ user "ask" ]) (fun _ _ -> ()) CancellationToken.None

                    let error = failed result
                    Expect.equal error.kind expectedKind "wire error classification"
                    Expect.equal error.started expectedStarted "retry eligibility tracks output"
            })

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
            )
    }

let private stalledRead cancellation =
    task {
        do! Task.Delay(Timeout.Infinite, cancellation)
        return ""
    }

let private deadlineTests =
    testList
        "provider deadlines"
        [
            testCaseTask "Oversized repeated images refuse the turn before transport"
            <| fun () ->
                withKey (fun key ->
                    task {
                        let history =
                            request
                                "fixture-model"
                                [
                                    MessageBody.Input(
                                        Source.User,
                                        List.replicate 2 (Part.Image(FileRef "large", "image/png"))
                                    )
                                ]

                        let files _ _ =
                            { new MemoryStream() with
                                override _.Length = ContentMedia.maximumAttachmentBytes / 2L + 1L
                                override _.Read(_: Span<byte>) = failtest "Over-budget file was read."
                            }
                            :> Stream

                        let adapter =
                            scopeWithTransport
                                (fun _ _ _ _ _ _ -> failtest "Over-budget request reached transport.")
                                (apiKeyConfiguration ProviderKind.OpenAi "https://provider.invalid" key)
                                files
                                (RegistrationSources ChatGptAuth.createSource)
                                history.settings

                        let! result = adapter.stream history (fun _ _ -> ()) CancellationToken.None
                        let error = failed result
                        Expect.equal error.kind ProviderErrorKind.ContextLimit "host can compact"
                        Expect.isFalse error.started "never sent"
                    })

            testCaseTask "stalling response headers are unavailable before the request starts"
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

                        let! _ = clock.Next() // Total request deadline.
                        let! deadline = clock.Next()
                        Expect.equal deadline.due (TimeSpan.FromSeconds 120.) "headers deadline"
                        Expect.isTrue (deadline.expire ()) "the pending headers deadline expired"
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
                                Queue<string>(
                                    [ sse [ """{"type":"response.output_text.delta","delta":"started"}""" ] ]
                                )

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
                            use host = Host.Start(store, HostConfig.defaults store (fun _ -> adapter) [])

                            let root =
                                host.CreateSession(settings "fixture-model") |> Result.defaultWith failtest

                            host.Send(root.id, [ Part.Text "go" ]) |> Result.defaultWith failtest |> ignore
                            let! _ = clock.Next() // Total request deadline.
                            let! _ = clock.Next()
                            let! _ = clock.Next()
                            let! deadline = clock.Next()
                            Expect.equal deadline.due (TimeSpan.FromSeconds 180.) "body inactivity deadline"
                            Expect.isTrue (deadline.expire ()) "the pending SSE read timed out"

                            let! idle = host.WhenIdle(TimeSpan.FromSeconds 5.)
                            Expect.isTrue idle "host released the step"
                            Expect.isFalse (host.Busy()) "the host is idle"

                            match (store.Head root.id).Value.body with
                            | MessageBody.Notice reason -> Expect.stringContains reason "deadline" "failure notice"
                            | other -> failtestf "Expected failure notice, got %O" other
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

                        let! _ = clock.Next() // Total request deadline.
                        let! _ = clock.Next()
                        let! _ = clock.Next()
                        let! firstRead = clock.Next()
                        heartbeat.SetResult ": heartbeat\n\n"
                        let! nextRead = clock.Next()
                        Expect.equal nextRead.due (TimeSpan.FromSeconds 180.) "a new timeout for the next read"
                        Expect.isFalse (firstRead.expire ()) "heartbeat completed and disarmed the previous read"

                        terminal.SetResult(
                            sse
                                [
                                    """{"type":"response.completed","response":{"status":"completed","output":[]}}"""
                                ]
                        )

                        let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                        ok result |> ignore
                        Expect.isFalse (nextRead.expire ()) "terminal event disarmed the read"
                        Expect.isFalse stream.CanRead "terminal SSE disposes immediately"
                    })

            testCaseTask "heartbeats do not renew the total response deadline"
            <| fun () ->
                withKey (fun key ->
                    task {
                        let clock = DeadlineClock()

                        let heartbeat =
                            TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable first = true

                        use stream =
                            chunkStream (fun token ->
                                if first then
                                    first <- false
                                    heartbeat.Task.WaitAsync token
                                else
                                    stalledRead token)

                        use client =
                            deadlineClient (fun _ -> Task.FromResult(testResponse HttpStatusCode.OK stream))

                        let running =
                            (testAdapter client clock key).stream
                                (request "fixture-model" [])
                                (fun _ _ -> ())
                                CancellationToken.None

                        let! total = clock.Next()
                        let! _ = clock.Next()
                        let! _ = clock.Next()
                        let! firstRead = clock.Next()
                        heartbeat.SetResult ": heartbeat\n\n"
                        let! nextRead = clock.Next()
                        Expect.isFalse (firstRead.expire ()) "the heartbeat renews the inactive read"
                        Expect.equal nextRead.due ProviderHttpStream.bodyInactivityTimeout "idle timer was renewed"
                        Expect.equal total.due ProviderHttpStream.responseTimeout "independent total deadline"
                        Expect.isTrue (total.expire ()) "total deadline was still armed"
                        let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                        Expect.stringContains (failed result).message "total deadline" "reports total time exhaustion"
                        Expect.isFalse stream.CanRead "response was released"
                    })

            testCaseTask "diagnostic deadlines preserve the 429 status and retry header"
            <| fun () ->
                withKey (fun key ->
                    task {
                        for overall in [ false; true ] do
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

                            let! total = clock.Next()
                            let! _ = clock.Next()
                            let! _ = clock.Next()
                            let! idle = clock.Next()
                            let deadline = if overall then total else idle
                            Expect.isTrue (deadline.expire ()) "diagnostic stalls"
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

                        let! _ = clock.Next() // Total request deadline.
                        let! _ = clock.Next()
                        let! _ = clock.Next()
                        let! _ = clock.Next()
                        caller.Cancel()

                        try
                            let! result = running.WaitAsync(TimeSpan.FromSeconds 5.)
                            failtestf "Expected caller cancellation, got %O" result
                        with :? OperationCanceledException as failure ->
                            Expect.equal failure.CancellationToken caller.Token "cancellation belongs to the caller"
                    })
        ]

let private responseRegressionTests =
    testList
        "Responses compatibility"
        [
            testCase "API-key requests omit prefix IDs and send reasoning only with effort"
            <| fun () ->
                let model = resolved ProviderKind.OpenAi "gpt-4o"
                let request = request model.model [ user "hello" ]

                let render model =
                    ResponsesDialect.render model noImages request |> parseRendered

                let defaults = render model

                Expect.isFalse
                    ((nonNull (at "input.0" defaults)).AsObject().ContainsKey "id")
                    "developer item has no ID"

                Expect.isNull (at "reasoning" defaults) "effort is unset"

                Expect.equal
                    (str (at "include.0" defaults))
                    "reasoning.encrypted_content"
                    "encrypted replay remains enabled"

                let explicit = render { model with effort = Some "high" }
                Expect.equal (str (at "reasoning.effort" explicit)) "high" "configured effort"
                Expect.isNull (at "reasoning.summary" explicit) "API-key requests do not ask for summaries"

            testCase "Official image details come from the catalog and unknown or custom endpoints use high"
            <| fun () ->
                let file = FileRef "image.png"
                let history = [ MessageBody.Input(Source.User, [ Part.Image(file, "image/png") ]) ]
                let images = Map.ofList [ (session, file), Ok [| 1uy |] ]

                for model, baseUrl, expected in
                    [
                        "gpt-6.2-astra", "https://api.openai.com/v1", "original"
                        "gpt-6.2-sol", "https://api.openai.com/v1/", "original"
                        "GPT-6.2-SOL", "https://api.openai.com/v1", "high"
                        "openai/gpt-6.2-sol", "https://api.openai.com/v1", "high"
                        "gpt-5.4", "https://api.openai.com/v1", "original"
                        "unknown", "https://api.openai.com/v1", "high"
                        "gpt-6.2-astra", "https://provider.invalid/v1", "high"
                    ] do
                    let resolve kind =
                        RequestModel.resolve (configuration kind baseUrl) (settings model) fixtureScope

                    let request = request model history

                    let responses =
                        ResponsesDialect.render (resolve ProviderKind.OpenAi) images request
                        |> parseRendered

                    let chat =
                        ChatDialect.render (resolve ProviderKind.OpenAiCompat) images request
                        |> parseRendered

                    Expect.equal (str (at "input.1.content.0.detail" responses)) expected "Responses image detail"
                    Expect.equal (str (at "messages.1.content.0.image_url.detail" chat)) expected "Chat image detail"

            testCase "Only adjacent reasoning is replayed and legacy trailing reasoning is removed"
            <| fun () ->
                let model = resolved ProviderKind.OpenAi "fixture-model"
                let first = """{"type":"reasoning","id":"rs_1","encrypted_content":"first"}"""
                let second = """{"type":"reasoning","id":"rs_2","encrypted_content":"second"}"""

                let message =
                    """{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"visible"}]}"""

                let orphan =
                    """{"type":"reasoning","id":"rs_unsafe","summary":[{"type":"summary_text","text":"kept"}]}"""

                let unknown = """{"type":"unknown_item"}"""

                let rejected =
                    """{"type":"function_call","call_id":"bad","name":"sum","arguments":"{"}"""

                let call =
                    """{"type":"function_call","id":"fc_1","call_id":"call_1","name":"sum","arguments":"{}"}"""

                let output =
                    [
                        first
                        second
                        message
                        orphan
                        unknown
                        orphan
                        rejected
                        first
                        call
                        orphan
                    ]

                let terminal =
                    """{"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":["""
                    + String.concat "," output
                    + """],"usage":{"output_tokens":12}}}"""

                let turn, _ =
                    runStream
                        (ResponsesDialect.step model)
                        ResponsesDialect.initial
                        ResponsesDialect.finish
                        [ terminal ]

                Expect.equal turn.stop StopReason.OutputLimit "the response ran out of output tokens"
                Expect.equal turn.reasoning (Some "keptkeptkept") "orphan summaries remain visible"
                Expect.equal turn.usage.output 12L "usage is preserved"
                Expect.isEmpty turn.calls "incomplete output cannot deliver calls"

                let nativeIds native =
                    match Native.matching model native with
                    | Some(NativeData.ResponsesItems items) -> items |> List.choose (Json.peekText "id")
                    | other -> failtestf "Expected Responses items, got %O" other

                Expect.equal (nativeIds turn.native) [ "rs_1"; "rs_2"; "msg_1" ] "ordered replay without calls"

                let complete =
                    terminal
                        .Replace("response.incomplete", "response.completed")
                        .Replace(@"""status"":""incomplete""", @"""status"":""completed""")

                let turn, _ =
                    runStream
                        (ResponsesDialect.step model)
                        ResponsesDialect.initial
                        ResponsesDialect.finish
                        [ complete ]

                Expect.equal
                    (nativeIds turn.native)
                    [ "rs_1"; "rs_2"; "msg_1"; "rs_1"; "fc_1" ]
                    "completed ordered replay"

                let legacy =
                    Native.encode model (NativeData.ResponsesItems(List.map element [ first; message; call; orphan ]))

                let body =
                    continuation model.model { turn with native = Some legacy }
                    |> ResponsesDialect.render model noImages
                    |> parseRendered

                Expect.isFalse (body.ToJsonString().Contains "rs_unsafe") "stored trailing reasoning is removed"
                Expect.equal (str (at "input.4.id" body)) "fc_1" "original provider item ID"
                Expect.equal (str (at "input.4.call_id" body)) "call_1" "original call ID"
                Expect.equal (str (at "input.5.call_id" body)) "call_1" "result stays paired"

            testCase "Responses cancellation is a nonretryable failure for both API-key and subscription streams"
            <| fun () ->
                for kind in [ ProviderKind.OpenAi; ProviderKind.ChatGpt ] do
                    let model = resolved kind "fixture-model"

                    for event in
                        [
                            """{"type":"response.cancelled"}"""
                            """{"type":"response.completed","response":{"status":"cancelled"}}"""
                            """{"status":"cancelled","output":[]}"""
                        ] do
                        match ResponsesDialect.step model ResponsesDialect.initial (element event) with
                        | Ok value -> failtestf "Cancellation became a successful stream event: %O" value
                        | Error fault ->
                            Expect.equal fault.kind ProviderErrorKind.Other "not retryable"
                            Expect.isNone fault.retryAfter "no retry delay"
                            Expect.stringContains fault.message "cancelled" "clear cancellation diagnosis"
        ]

let private anthropicRegressionTests =
    testList
        "Messages compatibility"
        [
            testCase "Official endpoint uses Bearer, strict tools, and adaptive thinking for recognized models"
            <| fun () ->
                let official = configuration ProviderKind.Anthropic "https://api.anthropic.com/"

                let custom =
                    configuration ProviderKind.Anthropic "https://proxy.invalid/anthropic/v1/"

                Expect.equal
                    (Credentials.apiKeyHeaders official "fixture")
                    [ "Authorization", "Bearer fixture"; "anthropic-version", "2026-10-21" ]
                    "official authentication"

                Expect.equal
                    (Credentials.apiKeyHeaders custom "fixture")
                    [ "x-api-key", "fixture"; "anthropic-version", "2026-10-21" ]
                    "custom authentication"

                Expect.equal
                    (RequestModel.endpoint official "/messages")
                    "https://api.anthropic.com/v1/messages"
                    "official path"

                Expect.equal
                    (RequestModel.endpoint custom "/messages")
                    "https://proxy.invalid/anthropic/v1/messages"
                    "proxy path"

                let render config name effort =
                    let model =
                        RequestModel.resolve config { settings name with effort = effort } fixtureScope

                    renderMessages model noImages (request name [ user "hello" ]) |> parseRendered

                for name in
                    [
                        "claude-opus-4-6"
                        "claude-sonnet-4-7-20261021"
                        "claude-opus-4-8"
                        "claude-opus-5-5"
                        "claude-sonnet-5-0-20261021"
                        "claude-fable-5"
                    ] do
                    let body = render official name None
                    Expect.equal (str (at "thinking.type" body)) "adaptive" name
                    Expect.equal (str (at "thinking.display" body)) "summarized" name
                    Expect.isTrue ((nonNull (at "tools.0.strict" body)).GetValue<bool>()) "official strict"
                    Expect.isNull (at "output_config" body) "no implicit effort"

                for name in
                    [
                        "claude-3-7-sonnet"
                        "claude-opus-4-0"
                        "claude-sonnet-4-5-20250929"
                        "unknown"
                    ] do
                    Expect.isNull (at "thinking" (render official name None)) name

                let body = render custom "claude-opus-5-5" (Some "high")
                Expect.isNull (at "thinking" body) "proxy has no automatic thinking"
                Expect.isNull (at "tools.0.strict" body) "proxy strict is omitted"
                Expect.equal (str (at "output_config.effort" body)) "high" "explicit proxy effort"

            testCase "Strict Messages schemas reject typed anyOf recursively"
            <| fun () ->
                let strict field =
                    let schema =
                        RequestPayload.parse (
                            """{"type":"object","properties":{"f":"""
                            + field
                            + """},"additionalProperties":false}"""
                        )

                    ProviderJson.supportsStrict ProviderDialect.Messages schema

                Expect.isTrue (strict """{"anyOf":[{"type":"string"},{"type":"integer"}]}""") "untyped union"
                Expect.isFalse (strict """{"type":"string","anyOf":[{"const":"a"},{"const":"b"}]}""") "typed union"

                Expect.isFalse
                    (strict
                        """{"type":"array","items":{"properties":{},"additionalProperties":false,"anyOf":[{"type":"null"}]}}""")
                    "union with properties nested in items"

            testCase "Messages filters empty result text and rejects unusable histories before sending"
            <| fun () ->
                let model = resolved ProviderKind.Anthropic "fixture-model"
                let turn = MessagesDialect.decode model (element messagesTurn) |> decoded

                for parts, expected in
                    [
                        [ Part.Text "" ], "(no output)"
                        [ Part.Text ""; Part.Text "kept"; Part.Text "" ], "kept"
                    ] do
                    let history =
                        [
                            user "ask"
                            MessageBody.Assistant turn
                            MessageBody.Result("call_1", TaskReply.Finished(Outcome.Returned parts))
                        ]

                    let body =
                        renderMessages model noImages (request model.model history) |> parseRendered

                    Expect.equal (str (at "messages.2.content.0.tool_use_id" body)) "call_1" "result ID"
                    Expect.equal (str (at "messages.2.content.0.content.0.text" body)) expected "result text"

                    Expect.equal
                        ((nonNull (at "messages.2.content.0.content" body)).AsArray().Count)
                        1
                        "empty blocks removed"

                for history in [ []; [ user "" ]; [ user ""; MessageBody.Assistant turn; user "later" ] ] do
                    match MessagesDialect.render model noImages (request model.model history) with
                    | Ok body -> failtestf "Invalid history rendered: %O" body
                    | Error fault -> Expect.equal fault.kind ProviderErrorKind.InvalidRequest "local refusal"

            testCase "Messages refusal preserves text and usage while suppressing calls in JSON and SSE"
            <| fun () ->
                let model = resolved ProviderKind.Anthropic "fixture-model"
                let longDetails = String('x', 400)

                let full =
                    """{"type":"message","content":[{"type":"text","text":"Visible"},{"type":"tool_use","id":"unsafe","name":"sum","input":{}}],"stop_reason":"refusal","stop_details":{"explanation":"""
                    + TestJson.text longDetails
                    + """},"usage":{"input_tokens":4,"output_tokens":0,"cache_read_input_tokens":2,"cache_creation_input_tokens":3}}"""

                let streamed, _ =
                    runStream
                        (MessagesDialect.step model)
                        MessagesDialect.initial
                        (MessagesDialect.finish model)
                        [
                            """{"type":"message_start","message":{"usage":{"input_tokens":4,"output_tokens":9,"cache_read_input_tokens":2,"cache_creation_input_tokens":3}}}"""
                            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"Visible"}}"""
                            """{"type":"content_block_stop","index":0}"""
                            """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"unsafe","name":"sum","input":{}}}"""
                            """{"type":"content_block_stop","index":1}"""
                            """{"type":"message_delta","delta":{"stop_reason":"refusal","stop_details":{"explanation":"""
                            + TestJson.text longDetails
                            + """}},"usage":{"input_tokens":null,"output_tokens":0,"cache_read_input_tokens":-1,"cache_creation_input_tokens":null}}"""
                            """{"type":"message_delta","delta":{},"usage":{"output_tokens":null}}"""
                            """{"type":"message_stop"}"""
                        ]

                let complete = MessagesDialect.decode model (element full) |> decoded

                for turn in [ complete; streamed ] do
                    Expect.equal turn.stop (StopReason.Other "refusal") "refusal stop"
                    Expect.isEmpty turn.calls "refused tools are not exposed"

                    Expect.equal
                        turn.usage
                        {
                            input = 9L
                            output = 0L
                            cacheRead = 2L
                            cacheWrite = 3L
                        }
                        "valid counters"

                    Expect.equal turn.parts.Head (Part.Text "Visible") "visible provider text"

                    Expect.stringContains
                        (Presentation.assistantText turn.parts)
                        (String('x', 300) + "…")
                        "bounded detail"

                    Expect.isFalse (turn.native.Value.Contains "unsafe") "suppressed tool excluded from native"

            testCase "Nested spend-limit code blocks HTTP and SSE retries"
            <| fun () ->
                let nested =
                    """{"type":"error","error":{"type":"rate_limit_error","message":"spend limit","details":{"error_code":"enforced_spend_limit_reached"}}}"""

                use response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                response.Headers.TryAddWithoutValidation("Retry-After", "30") |> ignore
                let http, code = ProviderErrors.statusFailure ProviderKind.Anthropic response nested
                Expect.equal code (Some "enforced_spend_limit_reached") "nested HTTP code"
                Expect.equal http.kind ProviderErrorKind.Other "spend limit is permanent"
                Expect.isNone http.retryAfter "HTTP delay ignored"

                match ProviderErrors.check (element nested) with
                | Ok() -> failtest "Expected SSE failure."
                | Error failure ->
                    let sse =
                        ProviderErrors.withStreamHeaders ProviderKind.Anthropic response.Headers failure

                    Expect.equal sse.kind ProviderErrorKind.Other "nested SSE code"
                    Expect.isNone sse.retryAfter "SSE header delay ignored"
        ]

let private chatRegressionTests =
    testList
        "Chat compatibility"
        [
            testCase "Official Chat uses the completion token limit and omits empty assistant and system fields"
            <| fun () ->
                let history =
                    [
                        user "ask"
                        MessageBody.Assistant
                            { emptyTurn "fixture-model" with
                                calls =
                                    [
                                        {
                                            id = "call_1"
                                            name = "sum"
                                            arguments = "{}"
                                        }
                                    ]
                            }
                    ]

                let request =
                    { request "fixture-model" history with
                        instructions = "  \t"
                    }

                for endpoint, official in [ "https://api.openai.com/v1/", true; "https://gateway.invalid", false ] do
                    let model =
                        RequestModel.resolve
                            (configuration ProviderKind.OpenAiCompat endpoint)
                            request.settings
                            fixtureScope

                    let body = ChatDialect.render model noImages request |> parseRendered
                    Expect.equal (str (at "messages.0.role" body)) "user" "empty system message omitted"

                    if official then
                        Expect.isNotNull (at "max_completion_tokens" body) "official limit"
                        Expect.isNull (at "max_tokens" body) "legacy limit omitted"

                        Expect.isFalse
                            ((nonNull (at "messages.1" body)).AsObject().ContainsKey "content")
                            "empty assistant body omitted"
                    else
                        Expect.isNotNull (at "max_tokens" body) "gateway limit"
                        Expect.isNull (at "max_completion_tokens" body) "official limit omitted"
                        Expect.equal (str (at "messages.1.content" body)) "" "gateway keeps explicit empty text"

            testCase "Gemini signatures round-trip at both levels and follow the first accepted call ID"
            <| fun () ->
                let model = resolved ProviderKind.OpenAiCompat "fixture-model"

                let messageExtra =
                    """{"google":{"thought_signature":"message_sig","flag":true},"proof":[1,2]}"""

                let firstExtra =
                    """{"google":{"thought_signature":"first_sig"},"metadata":{"x":1}}"""

                let secondExtra = """{"google":{"thought_signature":"second_sig"}}"""
                let dropped = """{"google":{"thought_signature":"dropped_sig"}}"""

                let toolCall id extra =
                    $"""{{"id":"%s{id}","function":{{"name":"sum","arguments":"{{}}"}},"extra_content":%s{extra}}}"""

                let full =
                    """{"choices":[{"message":{"extra_content":"""
                    + messageExtra
                    + ""","tool_calls":["""
                    + String.concat "," [ toolCall "a" firstExtra; toolCall "a" dropped; toolCall "b" secondExtra ]
                    + """]},"finish_reason":"stop"}]}"""

                let streamed, _ =
                    runStream
                        (ChatDialect.step model)
                        ChatDialect.initial
                        (ChatDialect.finish model)
                        [
                            """{"choices":[{"index":0,"finish_reason":"","delta":{"role":"assistant","content":""}}]}"""
                            """{"choices":[{"index":0,"delta":{"extra_content":"""
                            + messageExtra
                            + ""","tool_calls":[{"index":0,"id":"a","function":{"name":"sum","arguments":"{"}}]}}]}"""
                            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"}"},"extra_content":"""
                            + firstExtra
                            + """},{"index":1,"id":"b","function":{"name":"sum","arguments":"{}"},"extra_content":"""
                            + secondExtra
                            + """}]},"finish_reason":"stop"}]}"""
                            """{"choices":[{"index":0,"delta":{},"finish_reason":""}],"usage":{"prompt_tokens":19,"completion_tokens":7}}"""
                        ]

                Expect.equal streamed.usage.input 19L "empty terminal tail carries usage"

                for turn in [ ChatDialect.decode model (element full) |> decoded; streamed ] do
                    Expect.equal turn.stop StopReason.ToolUse "tool calls with stop finish"
                    Expect.equal (turn.calls |> List.map _.id) [ "a"; "b" ] "duplicate rejected"
                    Expect.equal (turn.calls |> List.map _.arguments) [ "{}"; "{}" ] "signatures never enter arguments"
                    Expect.isNone turn.reasoning "signatures are opaque"

                    let stored = parse turn.native.Value
                    Expect.equal (str (at "dialect" stored)) "chat" "native dialect remains compatible"
                    Expect.equal (str (at "data" stored)) "" "native data remains a string"
                    Expect.isFalse (stored.ToJsonString().Contains "dropped_sig") "duplicate signature excluded"

                    let history =
                        request model.model [ user "initial"; MessageBody.Assistant turn; user "later" ]

                    let sent = ChatDialect.render model noImages history |> parseRendered

                    Expect.equal
                        ((nonNull (at "messages.2.extra_content" sent)).ToJsonString())
                        messageExtra
                        "message object"

                    Expect.equal
                        ((nonNull (at "messages.2.tool_calls.0.extra_content" sent)).ToJsonString())
                        firstExtra
                        "first call object"

                    Expect.equal
                        ((nonNull (at "messages.2.tool_calls.1.extra_content" sent)).ToJsonString())
                        secondExtra
                        "second call object"

                let oldNative =
                    """{"kind":"openai-compat","model":"fixture-model","dialect":"chat","data":"legacy thoughts","scope":"""
                    + TestJson.text model.scope
                    + "}"

                let oldTurn =
                    { emptyTurn model.model with
                        native = Some oldNative
                    }

                let history =
                    request model.model [ user "initial"; MessageBody.Assistant oldTurn; user "one"; user "two" ]

                let body = ChatDialect.render model noImages history |> parseRendered

                Expect.equal
                    (str (at "messages.2.reasoning_content" body))
                    "legacy thoughts"
                    "all matching history replays"

            testCase "Chat finish permits an empty usage tail and rejects further output or a conflicting finish"
            <| fun () ->
                let model = resolved ProviderKind.OpenAiCompat "fixture-model"

                let step state raw =
                    ChatDialect.step model state (element raw)

                let role =
                    """{"choices":[{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":""}]}"""

                Expect.isFalse (Failures.generated (element role)) "role-only first event leaves retries open"

                let state, _ = step ChatDialect.initial role |> decoded

                let stopped, _ =
                    step state """{"choices":[{"index":0,"finish_reason":"length","delta":{}}]}"""
                    |> decoded

                let tail, _ =
                    step
                        stopped
                        """{"choices":[{"index":0,"finish_reason":"length","delta":{}}],"usage":{"completion_tokens":4}}"""
                    |> decoded

                let turn = ChatDialect.finish model tail |> decoded
                Expect.equal turn.stop StopReason.OutputLimit "explicit output limit preserved"
                Expect.equal turn.usage.output 4L "usage tail is applied"

                for raw in
                    [
                        """{"choices":[{"index":0,"delta":{"content":"x"}}]}"""
                        """{"choices":[{"index":0,"delta":{"refusal":"x"}}]}"""
                        """{"choices":[{"index":0,"delta":{"reasoning_content":"x"}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{}"}}]}}]}"""
                    ] do
                    Expect.isTrue (Failures.generated (element raw)) "actual output prevents retry"
                    Expect.isError (step stopped raw) "additional terminal output is rejected"

                Expect.isError
                    (step stopped """{"choices":[{"index":0,"finish_reason":"stop","delta":{}}]}""")
                    "conflicting finish is rejected"
        ]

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
                        definition = replaceCredential auth config.definition
                    }

                let send (config: ProviderConfiguration) account bearer modelRequest =
                    task {
                        let mutable sent = ""

                        let transport _ _ _ body (event: JsonElement -> Next) _ =
                            sent <- (RequestPayload.toJson body)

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
                                        {
                                            clientId = "client-id"
                                            subject = account
                                            authorize =
                                                fun _ -> Task.FromResult(Ok [ "Authorization", "Bearer " + bearer ])
                                        }
                                ))

                        let adapter =
                            scopeWithTransport transport config noFiles sources (settings "fixture-model")

                        let! response = adapter.stream modelRequest (fun _ _ -> ()) CancellationToken.None
                        return ok response, sent
                    }

                let codes =
                    [
                        ProviderKind.Anthropic, "signed"
                        ProviderKind.OpenAi, "cipher"
                        ProviderKind.OpenAiCompat, "marker-thought"
                        ProviderKind.ChatGpt, "cipher"
                    ]

                for kind, marker in codes do
                    Environment.SetEnvironmentVariable(key, "fixture-key")
                    let config = config kind

                    let! first, _ =
                        send config "subject" "initial-token" (request "fixture-model" [ user "hello" ])

                    let replay = continuation "fixture-model" first
                    let! _, same = send config "subject" "refreshed-token" replay
                    Expect.stringContains same marker "the same scope replays native data after authorization"

                    let renamed = { config with provider = "renamed" }

                    let moved =
                        { config with
                            definition = replaceEndpoint "https://provider.invalid/case" config.definition
                        }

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
                                native = Some(native.ToJsonString())
                            }

                    Environment.SetEnvironmentVariable(key, "fixture-key")
                    let! _, legacyBody = send config "subject" "initial-token" legacy

                    for body in [ differentName; differentUrl; differentAccount; legacyBody ] do
                        Expect.isFalse (body.Contains marker) "foreign or legacy reasoning is excluded"
                        Expect.stringContains body "Checking" "neutral replay preserves assistant text"

                for fromKind, toKind in
                    [
                        ProviderKind.OpenAi, ProviderKind.ChatGpt
                        ProviderKind.ChatGpt, ProviderKind.OpenAi
                    ] do
                    let! turn, _ = send (config fromKind) "subject" "token" (request "fixture-model" [])

                    let! _, foreign =
                        send (config toKind) "subject" "token" (continuation "fixture-model" turn)

                    Expect.isFalse (foreign.Contains "cipher") "the same model ID cannot replay across kinds"
            })

let private persistentScopeTests =
    testList
        "persistent API-key scope"
        [
            testCaseTask "key file appears and rotates without recreating the adapter"
            <| fun () ->
                Fixtures.withDirectory "provider-key-file" (fun directory ->
                    task {
                        let path =
                            AgentDirectory.apiKeyPath directory "main" |> Fixtures.requireOk "key path"

                        let baseConfig = configuration ProviderKind.OpenAi "https://provider.invalid"

                        let config =
                            { baseConfig with
                                definition = replaceCredential (ProviderAuth.ApiKeyFile path) baseConfig.definition
                            }

                        let sent = ResizeArray<_>()

                        let transport _ _ headers body onEvent _ =
                            sent.Add(headers, (RequestPayload.toJson body))

                            match onEvent (element responsesTurn) with
                            | Next.Fail failure -> Task.FromResult(Error failure)
                            | _ -> Task.FromResult(Ok())

                        let adapter =
                            scopeWithTransport
                                transport
                                config
                                noFiles
                                (RegistrationSources ChatGptAuth.createSource)
                                (settings "fixture-model")

                        let send request =
                            adapter.stream request (fun _ _ -> ()) CancellationToken.None

                        let initialRequest = request "fixture-model" [ user "calculate" ]
                        let! missing = send initialRequest

                        match missing with
                        | Error error ->
                            Expect.equal error.kind ProviderErrorKind.Authentication "missing local credential"
                            Expect.isFalse error.started "transport was skipped"
                        | Ok _ -> failtest "missing key was accepted"

                        let write key =
                            ApiKeyStore.write directory "main" key
                            |> Fixtures.requireOk "write key"
                            |> fun replacement -> File.Move(replacement, path, true)

                        write "file-fixture-first"
                        let! first = send initialRequest
                        let first = ok first
                        let replay = continuation "fixture-model" first
                        let! matching = send replay
                        ok matching |> ignore
                        write "file-fixture-second"
                        let! rotated = send replay
                        let rotated = ok rotated

                        let authorizations =
                            sent
                            |> Seq.map (fst >> List.find (fst >> (=) "Authorization") >> snd)
                            |> Seq.toList

                        Expect.equal
                            authorizations
                            [
                                "Bearer file-fixture-first"
                                "Bearer file-fixture-first"
                                "Bearer file-fixture-second"
                            ]
                            "the same adapter reads the current file before each request"

                        Expect.stringContains (snd sent[1]) "cipher" "unchanged key permits native replay"
                        Expect.isFalse ((snd sent[2]).Contains "cipher") "rotating the key blocks old native replay"

                        Expect.isFalse
                            (rotated.native.Value.Contains "file-fixture-second")
                            "native scope omits the secret"
                    })

            testCaseTask "fresh adapters replay all dialects with the same directory and key only"
            <| fun () ->
                withKey (fun key ->
                    Fixtures.withDirectory "provider-scope" (fun directory ->
                        task {
                            let other = Path.Combine(directory, "other-home")
                            Fixtures.createPrivateDirectory other

                            ProviderScope.loadKey directory
                            |> Fixtures.requireOk "create provider scope key"
                            |> ignore

                            let path = Path.Combine(directory, "provider-scope.key")
                            let copy = Path.Combine(other, "provider-scope.key")
                            File.Copy(path, copy)
                            File.SetUnixFileMode(copy, File.GetUnixFileMode path)

                            let source = RegistrationSources ChatGptAuth.createSource

                            let chat =
                                chatTurn
                                    .Replace(
                                        """"message":{"content":""",
                                        """"message":{"extra_content":{"google":{"thought_signature":"gemini_message"}},"content":"""
                                    )
                                    .Replace(
                                        """"id":"call_1","type":"function","function":""",
                                        """"id":"call_1","type":"function","extra_content":{"google":{"thought_signature":"gemini_tool"}},"function":"""
                                    )

                            let cases =
                                [
                                    ProviderKind.OpenAi, responsesTurn, [ "cipher" ]
                                    ProviderKind.Anthropic, messagesTurn, [ "signed" ]
                                    ProviderKind.OpenAiCompat,
                                    chat,
                                    [ "marker-thought"; "gemini_message"; "gemini_tool" ]
                                ]

                            for kind, raw, markers in cases do
                                let config = configuration kind "https://provider.invalid"

                                let config =
                                    { config with
                                        definition = replaceCredential (ProviderAuth.ApiKeyEnv key) config.definition
                                    }

                                let send home (history: ModelRequest) =
                                    task {
                                        let loaded =
                                            ProviderScope.loadKey home |> Fixtures.requireOk "load provider scope key"

                                        let mutable submitted = ""

                                        let transport _ _ _ body onEvent _ =
                                            submitted <- (RequestPayload.toJson body)

                                            match onEvent (element raw) with
                                            | Next.Fail failure -> Task.FromResult(Error failure)
                                            | _ -> Task.FromResult(Ok())

                                        let adapter =
                                            ProviderScope.createAdapter
                                                (fun () -> Some loaded)
                                                false
                                                transport
                                                config
                                                noFiles
                                                source
                                                history.settings

                                        let! result = adapter.stream history (fun _ _ -> ()) CancellationToken.None
                                        return ok result, submitted
                                    }

                                let scope (turn: AssistantTurn) =
                                    Native.decode turn.native.Value |> Option.map _.scope

                                Environment.SetEnvironmentVariable(key, "fixture-key")
                                let! initial, _ = send directory (request "fixture-model" [ user "calculate" ])
                                let replay = continuation "fixture-model" initial
                                let! restarted, matching = send directory replay
                                Expect.isSome (scope initial) "stored native has a scope"
                                Expect.equal (scope restarted) (scope initial) "scope survived reload"

                                for marker in markers do
                                    Expect.stringContains matching marker "same scope replays native data"

                                let! moved, movedBody = send other replay
                                Environment.SetEnvironmentVariable(key, "replacement-key")
                                let! rotated, rotatedBody = send directory replay

                                for turn, body in [ moved, movedBody; rotated, rotatedBody ] do
                                    Expect.notEqual
                                        (scope turn)
                                        (scope initial)
                                        "scope changes with credentials or directory"

                                    Expect.stringContains body "Checking" "neutral replay keeps visible history"

                                    for marker in markers do
                                        Expect.isFalse (body.Contains marker) "mismatched scopes omit native data"
                        }))

            testCaseTask "concurrent first writes leave one private raw key"
            <| fun () ->
                Fixtures.withDirectory "provider-scope-race" (fun directory ->
                    task {
                        let! loaded =
                            [| for _ in 1..8 -> Task.Run(fun () -> ProviderScope.loadKey directory) |]
                            |> Task.WhenAll

                        let path = Path.Combine(directory, "provider-scope.key")
                        let key = File.ReadAllBytes path
                        Expect.equal key.Length 32 "exact raw key length"

                        Expect.equal
                            (File.GetUnixFileMode path)
                            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                            "0600"

                        let published = ProviderScope.loadKey directory

                        for result in loaded do
                            Expect.equal result published "all callers share the published key"

                        Expect.isOk published "published key is readable"

                        Expect.sequenceEqual (Directory.GetFiles directory) [ path ] "no leftover temporary files"
                    })

            testCase "unsafe key permissions, links, and malformed lengths fail closed"
            <| fun () ->
                Fixtures.withDirectorySync "provider-scope-invalid" (fun directory ->
                    let path = Path.Combine(directory, "provider-scope.key")
                    let mode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                    ProviderScope.loadKey directory |> Fixtures.requireOk "create key" |> ignore
                    let key = File.ReadAllBytes path

                    let rejected expected =
                        match ProviderScope.loadKey directory with
                        | Ok _ -> failtest "Unsafe key was accepted."
                        | Error error -> Expect.stringContains error expected "clear key rejection"

                    File.SetUnixFileMode(path, mode ||| UnixFileMode.GroupRead)
                    rejected "private"
                    Expect.equal (File.ReadAllBytes path) key "unsafe file was left intact"

                    File.SetUnixFileMode(path, mode)

                    for length in [ 0; 31; 33; 64 ] do
                        File.WriteAllBytes(path, Array.zeroCreate<byte> length)
                        rejected "32 bytes"
                        Expect.equal (FileInfo(path).Length) (int64 length) "corrupt file was left intact"

                    let target = Path.Combine(directory, "target")
                    File.Move(path, target)
                    File.WriteAllBytes(target, key)
                    File.CreateSymbolicLink(path, target) |> ignore
                    rejected "symbolic links"
                    File.Delete target
                    rejected "symbolic links")
        ]

let private boundaryRegressionTests =
    testList
        "stream and replay boundaries"
        [
            testCase "Chat discards calls on every unsuccessful finish while preserving output and usage"
            <| fun () ->
                let model = resolved ProviderKind.OpenAiCompat "fixture-model"

                for reason, expected in
                    [
                        "length", StopReason.OutputLimit
                        "content_filter", StopReason.Other "content_filter"
                        "aborted", StopReason.Other "aborted"
                        "cancelled", StopReason.Other "cancelled"
                        "unknown", StopReason.Other "unknown"
                    ] do
                    let normal =
                        chatTurn.Replace("tool_calls\"}],", reason + "\"}],")
                        |> element
                        |> ChatDialect.decode model
                        |> decoded

                    Expect.isEmpty normal.calls reason
                    Expect.equal normal.stop expected reason
                    Expect.equal normal.reasoning (Some "marker-thought") reason
                    Expect.equal normal.usage.input 20L reason

                    let streamed, _ =
                        runStream
                            (ChatDialect.step model)
                            ChatDialect.initial
                            (ChatDialect.finish model)
                            [
                                """{"choices":[{"index":0,"delta":{"content":"visible","reasoning_content":"thought","tool_calls":[{"id":"partial","function":{"name":"sum","arguments":"{"}},{"id":"complete","function":{"name":"sum","arguments":"{}"}}]}}],"usage":{"prompt_tokens":20,"prompt_tokens_details":{"cached_tokens":10,"cache_write_tokens":3}}}"""
                                (sprintf
                                    """{"choices":[{"index":0,"finish_reason":"%s"}],"usage":{"completion_tokens":8,"prompt_tokens":null}}"""
                                    reason)
                            ]

                    Expect.isEmpty streamed.calls reason
                    Expect.equal streamed.stop expected reason
                    Expect.equal streamed.parts [ Part.Text "visible" ] reason
                    Expect.equal streamed.reasoning (Some "thought") reason

                    Expect.equal
                        streamed.usage
                        {
                            input = 20L
                            output = 8L
                            cacheRead = 10L
                            cacheWrite = 3L
                        }
                        reason

            testCase "Chat uses the known call ID for signatures and requires an arguments fragment"
            <| fun () ->
                let model = resolved ProviderKind.OpenAiCompat "fixture-model"

                let start =
                    """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"one","function":{"name":"sum","arguments":""}},{"index":1,"id":"two","function":{"name":"sum"}}]}}]}"""

                let signed =
                    """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"one","extra_content":{"google":{"thought_signature":"signed"}}}],"extra_content":{"google":{"thought_signature":"signed"}}}}]}"""

                let stop = """{"choices":[{"index":0,"finish_reason":"tool_calls"}]}"""

                let turn, _ =
                    runStream
                        (ChatDialect.step model)
                        ChatDialect.initial
                        (ChatDialect.finish model)
                        [ start; signed; stop ]

                Expect.equal
                    (turn.calls |> List.map (fun call -> call.id, call.arguments))
                    [ "one", "{}" ]
                    "explicit empty arguments"

                match Native.matching model turn.native with
                | Some(NativeData.ChatContent extra) ->
                    Expect.equal (extra.toolExtras |> Map.keys |> Seq.toList) [ "one" ] "late signature tagged by ID"
                | other -> failtestf "Expected native Chat data, got %O" other

                let step state raw =
                    ChatDialect.step model state (element raw)

                let state, _ = step ChatDialect.initial start |> decoded
                let state, _ = step state signed |> decoded

                for conflict in
                    [
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"one","extra_content":{"google":{"thought_signature":"conflict"}}}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"extra_content":{"google":{"thought_signature":"conflict"}}}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"extra_content":{"google":{"thought_signature":"anonymous"}}}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"one"}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":2,"id":"one"}]}}]}"""
                        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"new"}]}}]}"""
                    ] do
                    Expect.isError (step state conflict) conflict

                let single =
                    """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"one","function":{"name":"sum","arguments":"{}"}}]}}]}"""

                let anonymous =
                    """{"choices":[{"index":0,"delta":{"tool_calls":[{"extra_content":{"google":{"thought_signature":"anonymous"}}}]}}]}"""

                let turn, _ =
                    runStream
                        (ChatDialect.step model)
                        ChatDialect.initial
                        (ChatDialect.finish model)
                        [ single; anonymous; stop ]

                Expect.stringContains turn.native.Value "anonymous" "single candidate receives the signature"

            testCase "Messages drops every tool use at either limit and keeps validated content for replay"
            <| fun () ->
                let model = resolved ProviderKind.Anthropic "claude-opus-5"

                let content =
                    """[{"type":"thinking","thinking":"","signature":"signed"},{"type":"thinking","thinking":"bad","signature":""},{"type":"redacted_thinking","data":""},{"type":"redacted_thinking","data":"redacted-payload"},{"type":"text","text":"visible"},{"type":"tool_use","id":"ok","name":"sum","input":{}},{"type":"tool_use","id":"partial","name":"sum","input":{}}]"""

                let checkReplay expected (turn: AssistantTurn) =
                    Expect.equal turn.stop expected "correct limit"
                    Expect.isEmpty turn.calls "no tool calls survive"
                    Expect.isNone turn.reasoning "unsigned thinking hidden"
                    Expect.stringContains turn.native.Value "signed" "signed empty thinking survives"
                    Expect.stringContains turn.native.Value "redacted-payload" "validated redacted thinking survives"

                    Expect.isFalse
                        (turn.native.Value.Contains("tool_use", StringComparison.Ordinal))
                        "no native tool block"

                    let history = [ user "start"; MessageBody.Assistant turn; user "continue" ]

                    let replay =
                        renderMessages model noImages (request model.model history) |> parseRendered

                    let assistant = (nonNull (at "messages.1.content" replay)).ToJsonString()
                    Expect.stringContains assistant "visible" "validated text is replayed"
                    Expect.stringContains assistant "signed" "validated thinking is replayed"

                    Expect.isFalse
                        (assistant.Contains("tool_use", StringComparison.Ordinal))
                        "no orphan in next request"

                for reason, expected in
                    [
                        "max_tokens", StopReason.OutputLimit
                        "model_context_window_exceeded", StopReason.ContextLimit
                    ] do
                    let turn =
                        sprintf """{"content":%s,"stop_reason":"%s","usage":{"output_tokens":7}}""" content reason
                        |> element
                        |> MessagesDialect.decode model
                        |> decoded

                    Expect.equal turn.usage.output 7L "usage"
                    checkReplay expected turn

                    let start = """{"type":"message_start","message":{"type":"message"}}"""

                    let head =
                        """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"complete","name":"sum","input":{}}}"""

                    let stop =
                        sprintf """{"type":"message_delta","delta":{"stop_reason":"%s"}}""" reason

                    let turn, _ =
                        runStream
                            (MessagesDialect.step model)
                            MessagesDialect.initial
                            (MessagesDialect.finish model)
                            [
                                start
                                head
                                """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{}"}}"""
                                """{"type":"content_block_stop","index":0}"""
                                """{"type":"content_block_start","index":1,"content_block":{"type":"thinking","thinking":"","signature":"signed"}}"""
                                """{"type":"content_block_stop","index":1}"""
                                """{"type":"content_block_start","index":2,"content_block":{"type":"redacted_thinking","data":"redacted-payload"}}"""
                                """{"type":"content_block_stop","index":2}"""
                                """{"type":"content_block_start","index":3,"content_block":{"type":"text","text":"visible"}}"""
                                """{"type":"content_block_stop","index":3}"""
                                """{"type":"content_block_start","index":4,"content_block":{"type":"tool_use","id":"partial","name":"sum","input":{}}}"""
                                stop
                                """{"type":"message_stop"}"""
                            ]

                    checkReplay expected turn

                    let state, _ =
                        MessagesDialect.step model MessagesDialect.initial (element start) |> decoded

                    let state, _ = MessagesDialect.step model state (element head) |> decoded

                    Expect.isError
                        (MessagesDialect.step
                            model
                            state
                            (element
                                """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"bad"}}"""))
                        "delta must match block type"

            testCase "Messages accepts an empty tool input followed by tool_use stop"
            <| fun () ->
                let model = resolved ProviderKind.Anthropic "claude-opus-5-5"

                let turn, _ =
                    runStream
                        (MessagesDialect.step model)
                        MessagesDialect.initial
                        (MessagesDialect.finish model)
                        [
                            """{"type":"message_start","message":{"content":[],"stop_reason":null}}"""
                            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"empty","name":"probe","input":{}}}"""
                            """{"type":"content_block_stop","index":0}"""
                            """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}"""
                            """{"type":"message_stop"}"""
                        ]

                Expect.equal turn.stop StopReason.ToolUse "tool use completed"

                Expect.equal
                    (turn.calls |> List.map (fun call -> call.id, call.arguments))
                    [ "empty", "{}" ]
                    "zero-argument call"

            testCase "Responses rejects empty or contradictory terminals and reconciles argument sources"
            <| fun () ->
                let model = resolved ProviderKind.OpenAi "fixture-model"

                let step state raw =
                    ResponsesDialect.step model state (element raw)

                for terminal in
                    [
                        """{"type":"response.completed","response":{}}"""
                        """{"type":"response.incomplete","response":{"status":"completed","output":[]}}"""
                    ] do
                    Expect.isError (step ResponsesDialect.initial terminal) "invalid terminal"

                let doneItem =
                    """{"type":"response.output_item.done","output_index":0,"item":{"type":"function_call","id":"fc","call_id":"call","name":"sum","status":"completed","arguments":"{}"}}"""

                let state, _ = step ResponsesDialect.initial doneItem |> decoded

                let full =
                    """{"type":"response.completed","response":{"status":"completed","output":[{"type":"function_call","id":"fc","call_id":"call","name":"sum","status":"completed","arguments":"{\"value\":1}"}]}}"""

                Expect.isError (step state full) "conflicting terminal arguments"

                let matching =
                    """{"type":"response.function_call_arguments.done","output_index":0,"item_id":"fc","arguments":"{}"}"""

                let conflicting =
                    """{"type":"response.function_call_arguments.done","output_index":0,"item_id":"fc","arguments":"{\"value\":1}"}"""

                Expect.isError (step state conflicting) "arguments.done disagrees with the earlier done item"

                let finalized, _ = step ResponsesDialect.initial matching |> decoded
                Expect.isError (step finalized full) "terminal disagrees with arguments.done"

                Expect.isError
                    (step finalized (doneItem.Replace(@"""id"":""fc""", @"""id"":""other""")))
                    "item ID conflict"

                let alternative, _ = step ResponsesDialect.initial conflicting |> decoded
                Expect.isError (step alternative doneItem) "output_item.done disagrees with arguments.done"
                let state, _ = step finalized doneItem |> decoded

                let shorthand, _ =
                    step state """{"type":"response.completed","response":{"status":"completed"}}"""
                    |> decoded

                Expect.equal
                    ((ResponsesDialect.finish shorthand |> decoded).calls |> List.map _.arguments)
                    [ "{}" ]
                    "shorthand uses done item"

                for mismatch in
                    [
                        full.Replace("\"fc\"", "\"other\"")
                        full.Replace("\"status\":\"completed\",\"arguments", "\"status\":\"incomplete\",\"arguments")
                    ] do
                    Expect.isError (step state mismatch) "identity or status conflict"

            testCase "endpoint normalization preserves official capabilities and strict history decoding"
            <| fun () ->
                let official = configuration ProviderKind.OpenAi "https://API.OPENAI.COM:443/v1/"
                Expect.isTrue official.isDefaultEndpoint "normalized OpenAI endpoint"

                Expect.equal
                    (ModelCapabilities.imageDetail official "gpt-5.4")
                    (Some "original")
                    "official model capability"

                let anthropic = configuration ProviderKind.Anthropic "https://api.anthropic.com/"
                Expect.equal (ModelCapabilities.imageDetail anthropic "gpt-5.4") (Some "high") "other dialect"

                let model = resolved ProviderKind.OpenAiCompat "fixture-model"

                let bad =
                    sprintf
                        """{"kind":"openai-compat","model":"fixture-model","scope":"%s","dialect":"chat","data":"\uD800"}"""
                        model.scope

                Expect.isNone (Native.matching model (Some bad)) "invalid UTF-16 falls back"

            testCase "provider scope salt uses the canonical data directory"
            <| fun () ->
                Fixtures.withDirectorySync "scope-alias" (fun directory ->
                    let real = Path.Combine(directory, "real")
                    let data = Path.Combine(real, "data")
                    Directory.CreateDirectory real |> ignore
                    let alias = Path.Combine(directory, "alias")
                    Directory.CreateSymbolicLink(alias, real) |> ignore
                    let first = ProviderScope.loadKey data
                    Expect.isOk first "key published"

                    Expect.equal
                        (ProviderScope.loadKey (Path.Combine(alias, "data")))
                        first
                        "ancestor symlink shares scope")

            testCase "a filesystem that cannot publish hard links leaves no scope key or temporary file"
            <| fun () ->
                Fixtures.withDirectorySync "scope-publish-failure" (fun directory ->
                    let publish _ =
                        System.Runtime.InteropServices.Marshal.SetLastPInvokeError 95
                        -1

                    let refused = ProviderScope.loadKeyWith publish directory
                    Expect.isError refused "failed publication returns an error"

                    Expect.isEmpty
                        (Directory.GetFileSystemEntries directory)
                        "failed publication cleans its staging file")

            testCaseTask "scope key failure preserves API-key inference with neutral history"
            <| fun () ->
                withKey (fun key ->
                    Fixtures.withDirectory "failed-scope" (fun directory ->
                        task {
                            File.WriteAllText(Path.Combine(directory, "provider-scope.key"), "bad")
                            let config = configuration ProviderKind.OpenAiCompat "https://proxy.invalid/v1"

                            let config =
                                { config with
                                    definition = replaceCredential (ProviderAuth.ApiKeyEnv key) config.definition
                                }

                            let configured = settings "fixture-model"
                            let model = RequestModel.resolve config configured fixtureScope
                            let history = ChatDialect.decode model (element chatTurn) |> decoded

                            let transport _ _ _ body onEvent _ =
                                Expect.isFalse
                                    ((RequestPayload.toJson body).Contains "marker-thought")
                                    "credential failure renders neutral history"

                                Expect.stringContains
                                    ((RequestPayload.toJson body))
                                    "Checking"
                                    "visible history remains"

                                onEvent (element chatTurn) |> ignore
                                Task.FromResult(Ok())

                            let adapter =
                                ProviderScope.createAdapter
                                    (fun () -> ProviderScope.loadKey directory |> Result.toOption)
                                    false
                                    transport
                                    config
                                    noFiles
                                    (RegistrationSources ChatGptAuth.createSource)
                                    configured

                            let! result =
                                adapter.stream
                                    (continuation "fixture-model" history)
                                    (fun _ _ -> ())
                                    CancellationToken.None

                            let turn = result |> Result.defaultWith (fun error -> failtest error.message)
                            Expect.isNone turn.native "failed key cannot produce replay data"
                        }))

            testCaseTask "host services start with unusable scope keys before API-key requests"
            <| fun () ->
                Fixtures.withDirectory "lazy-scope" (fun directory ->
                    task {
                        let path = Path.Combine(directory, "provider-scope.key")
                        File.WriteAllText(path, "corrupt")

                        for raw in
                            [
                                "{}"
                                """{"providers":{"c":{"kind":"chatgpt"}},"model":{"provider":"c","model":"gpt-5.4"}}"""
                            ] do
                            File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.GroupRead)
                            let config = Config.parse raw |> Fixtures.requireOk "config"
                            let state = ClientSettings.State(directory, config)

                            let! startup =
                                Galatea.App.Backend.Composition.services directory state CancellationToken.None

                            let services = startup |> Fixtures.requireOk "host services start"
                            do! services.close ()
                            Expect.equal (File.ReadAllText path) "corrupt" "no key load or repair on startup"
                    })

            testCase "private directory creation syncs every new ancestor entry before key publication"
            <| fun () ->
                Fixtures.withDirectorySync "scope-ancestors" (fun directory ->
                    let root =
                        HostFilePath.resolveRealPath directory |> Fixtures.requireOk "test directory"

                    let first = Path.Combine(root, "private")
                    let leaf = Path.Combine(first, "keys")
                    let synced = ResizeArray<string>()

                    let sync path =
                        synced.Add path
                        SafeFs.syncDirectory path

                    ProviderScope.loadKeyWithSync sync leaf
                    |> Fixtures.requireOk "scope key"
                    |> ignore

                    Expect.sequenceEqual synced [ root; first; leaf ] "both new directories and the key are durable"
                    Expect.equal (int (File.GetUnixFileMode first)) 0o700 "private ancestor"
                    Expect.equal (int (File.GetUnixFileMode leaf)) 0o700 "private parent")

            testCaseTask "scope key sync failure after publication recovers on the next API-key request"
            <| fun () ->
                withKey (fun key ->
                    Fixtures.withDirectory "scope-sync-recovery" (fun directory ->
                        task {
                            let mutable loads = 0

                            let load () =
                                loads <- loads + 1

                                ProviderScope.loadKeyWithSync
                                    (fun _ -> raise (IOException "injected directory sync failure"))
                                    directory

                            let keyMaterial = Galatea.App.Backend.Composition.cachedScopeKey load

                            let config =
                                apiKeyConfiguration ProviderKind.OpenAiCompat "https://proxy.invalid/v1" key

                            let mutable bodies = []

                            let transport _ _ _ body onEvent _ =
                                bodies <- parseRendered body :: bodies
                                onEvent (element chatTurn) |> ignore
                                Task.FromResult(Ok())

                            let adapter =
                                ProviderScope.createAdapter
                                    keyMaterial
                                    false
                                    transport
                                    config
                                    noFiles
                                    (RegistrationSources ChatGptAuth.createSource)
                                    (settings "fixture-model")

                            let infer req =
                                adapter.stream req (fun _ _ -> ()) CancellationToken.None

                            let! first = infer (request "fixture-model" [ user "first" ])
                            Expect.isNone (ok first).native "first request uses neutral scope"

                            Expect.isTrue
                                (File.Exists(Path.Combine(directory, "provider-scope.key")))
                                "key was published"

                            let! second = infer (request "fixture-model" [ user "second" ])
                            let second = ok second
                            Expect.isSome second.native "second request reads the published key"
                            let! third = infer (continuation "fixture-model" second)
                            Expect.equal (ok third).native second.native "native scope remains stable"

                            Expect.stringContains
                                ((List.head bodies).ToJsonString())
                                "marker-thought"
                                "third request replays native history"

                            Expect.equal loads 2 "success is cached"
                        }))

            testCaseTask "SSE rejects duplicate keys and invalid property names before delivering an event"
            <| fun () ->
                task {
                    let model = resolved ProviderKind.OpenAi "fixture-model"

                    for raw in
                        [
                            """{"type":"event","\u0074ype":"other"}"""
                            """{"nested":[{"kind":1,"\u006bind":2}]}"""
                            """{"\uD800":1}"""
                            """{"nested":{"\uDC00":1}}"""
                        ] do
                        use client =
                            deadlineClient (fun _ ->
                                let stream = new MemoryStream(Encoding.UTF8.GetBytes(sse [ raw ]))
                                Task.FromResult(testResponse HttpStatusCode.OK stream))

                        let! result =
                            ProviderHttpStream.readWith
                                client
                                TimeProvider.System
                                ProviderHttpStream.responseHeadersTimeout
                                ProviderHttpStream.bodyInactivityTimeout
                                ProviderHttpStream.responseTimeout
                                model
                                "http://provider.invalid"
                                []
                                (RequestPayload.Object [])
                                (fun _ -> failtest "Malformed JSON reached the consumer")
                                CancellationToken.None

                        match result with
                        | Error failure ->
                            Expect.equal
                                failure.message
                                "Invalid provider response: Provider JSON must be valid JSON"
                                raw
                        | Ok() -> failtestf "Malformed SSE was accepted: %s" raw
                }

            testCaseTask "all streamed dialects replay native data after event documents are disposed"
            <| fun () ->
                withKey (fun key ->
                    task {
                        let cases =
                            [
                                ProviderKind.OpenAi,
                                [
                                    """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","encrypted_content":"responses_cipher"}}"""
                                    """{"type":"response.output_item.done","output_index":1,"item":{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"Checking"}]}}"""
                                    """{"type":"response.completed","response":{"status":"completed"}}"""
                                ],
                                [ "responses_cipher" ]
                                ProviderKind.Anthropic,
                                [
                                    """{"type":"message_start","message":{"type":"message","usage":{"input_tokens":4}}}"""
                                    """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"brief","signature":"messages_signed"}}"""
                                    """{"type":"content_block_stop","index":0}"""
                                    """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":"Checking"}}"""
                                    """{"type":"content_block_stop","index":1}"""
                                    """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}"""
                                    """{"type":"message_stop"}"""
                                ],
                                [ "messages_signed" ]
                                ProviderKind.OpenAiCompat,
                                [
                                    """{"choices":[{"index":0,"delta":{"content":"Checking","reasoning_content":"chat_thought","extra_content":{"google":{"thought_signature":"chat_message"}},"tool_calls":[{"index":0,"id":"call_1","type":"function","extra_content":{"google":{"thought_signature":"chat_tool"}},"function":{"name":"sum","arguments":"{\"value\":1}"}}]}}]}"""
                                    """{"choices":[{"index":0,"finish_reason":"tool_calls"}]}"""
                                    "[DONE]"
                                ],
                                [ "chat_thought"; "chat_message"; "chat_tool" ]
                            ]

                        for kind, events, markers in cases do
                            let payload = Encoding.UTF8.GetBytes(sse events)
                            let bodies = ResizeArray<string>()

                            use client =
                                new HttpClient(
                                    { new HttpMessageHandler() with
                                        override _.SendAsync(request, token) =
                                            task {
                                                let! body = (nonNull request.Content).ReadAsStringAsync token
                                                bodies.Add body
                                                return testResponse HttpStatusCode.OK (new MemoryStream(payload))
                                            }
                                    }
                                )

                            let config = apiKeyConfiguration kind "http://provider.invalid" key
                            let adapter = testAdapterFor client TimeProvider.System config

                            let stream input =
                                adapter.stream input (fun _ _ -> ()) CancellationToken.None

                            let! first = stream (request config.model [ user "calculate" ])
                            let turn = ok first
                            Expect.isSome turn.native kind.key

                            let next =
                                if turn.calls.IsEmpty then
                                    request
                                        config.model
                                        [ user "calculate"; MessageBody.Assistant turn; user "explain" ]
                                else
                                    continuation config.model turn

                            let! replayed = stream next
                            ok replayed |> ignore

                            for marker in markers do
                                Expect.stringContains turn.native.Value marker "retained in native data"
                                Expect.stringContains bodies[1] marker "replayed in the next HTTP request"
                    })

            testCaseTask "HTTP checks media types and skips blank payloads only for SSE"
            <| fun () ->
                withKey (fun key ->
                    task {
                        let stream =
                            sse [ """{"type":"response.completed","response":""" + responsesTurn + "}" ]

                        for media, body, accepted in
                            [
                                "Application/JSON", responsesTurn, true
                                "Text/Event-Stream; charset=utf-8", "data:\n\ndata:    \n\n" + stream, true
                                "", stream, true
                                "application/json", "", false
                                "application/json", "   ", false
                                "text/plain", stream, false
                                "text/html", stream, false
                            ] do
                            use client =
                                deadlineClient (fun _ ->
                                    let content = new ByteArrayContent(Encoding.UTF8.GetBytes body)

                                    if media <> "" then
                                        content.Headers.ContentType <- Headers.MediaTypeHeaderValue.Parse media

                                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = content)))

                            let! observed =
                                (testAdapter client TimeProvider.System key).stream
                                    (request "fixture-model" [])
                                    (fun _ _ -> ())
                                    CancellationToken.None

                            if accepted then
                                Expect.isOk observed media
                            else
                                let expected =
                                    if media = "application/json" then
                                        "Provider JSON must be valid JSON"
                                    else
                                        "Expected application/json or text/event-stream"

                                Expect.stringContains (failed observed).message expected media
                    })

            testCaseTask "normalized endpoints send the same HTTP request URL and share native scope"
            <| fun () ->
                withKey (fun key ->
                    task {
                        use client =
                            new HttpClient(
                                { new HttpMessageHandler() with
                                    override _.SendAsync(request, _) =
                                        Expect.equal
                                            (nonNull request.RequestUri).OriginalString
                                            "https://api.openai.com/v1/responses"
                                            "request URI"

                                        let content =
                                            new StringContent(responsesTurn, Encoding.UTF8, "application/json")

                                        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = content))
                                }
                            )

                        let infer endpoint =
                            task {
                                let raw =
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "providers",
                                                box (
                                                    Map.ofList
                                                        [
                                                            "openai",
                                                            (TestJson.objectValue
                                                                [
                                                                    "kind", box ("openai")
                                                                    "base_url", box (endpoint)
                                                                    "key_env", box (key)
                                                                ])
                                                        ]
                                                )
                                                "model",
                                                box (
                                                    (TestJson.objectValue
                                                        [ "provider", box ("openai"); "model", box ("fixture-model") ])
                                                )
                                            ]
                                    )

                                let config =
                                    (Config.parse raw |> Fixtures.requireOk "provider configuration").model.Value

                                Expect.isTrue config.isDefaultEndpoint "official endpoint"
                                Expect.equal config.baseUrl "https://api.openai.com/v1" "canonical base URL"
                                let adapter = testAdapterFor client TimeProvider.System config

                                let! turn =
                                    adapter.stream (request config.model []) (fun _ _ -> ()) CancellationToken.None

                                return str (at "scope" (parse (ok turn).native.Value))
                            }

                        let! first = infer "https://api.openai.com/v1 "
                        let! equivalent = infer " HTTPS://API.OPENAI.COM:443/v1/ "
                        Expect.equal equivalent first "equivalent endpoints share scope"
                    })

            testCaseTask "official adaptive Messages classifiers send low effort without thinking display"
            <| fun () ->
                withKey (fun key ->
                    task {
                        for kind, endpoint, model, effort, expected in
                            [
                                ProviderKind.Anthropic,
                                "https://api.anthropic.com",
                                "claude-opus-5-5",
                                None,
                                Some "low"
                                ProviderKind.Anthropic,
                                "https://api.anthropic.com",
                                "claude-opus-5-5",
                                Some "high",
                                Some "high"
                                ProviderKind.Anthropic, "https://proxy.invalid/v1", "claude-opus-5-5", None, None
                                ProviderKind.Anthropic, "https://api.anthropic.com", "custom", None, None
                                ProviderKind.OpenAiCompat, "https://proxy.invalid/v1", "claude-opus-5-5", None, None
                            ] do
                            use client =
                                new HttpClient(
                                    { new HttpMessageHandler() with
                                        override _.SendAsync(request, cancellation) =
                                            task {
                                                let! raw = (nonNull request.Content).ReadAsStringAsync cancellation
                                                let body = parse raw
                                                Expect.isNull (at "thinking" body) "classifier omits thinking"

                                                let actual =
                                                    at "output_config.effort" body |> Option.ofObj |> Option.map str

                                                Expect.equal actual expected "classifier effort"

                                                let reply =
                                                    if kind = ProviderKind.Anthropic then
                                                        messagesTurn
                                                    else
                                                        chatTurn

                                                let content =
                                                    new StringContent(reply, Encoding.UTF8, "application/json")

                                                return new HttpResponseMessage(HttpStatusCode.OK, Content = content)
                                            }
                                    }
                                )

                            let transport =
                                ProviderHttpStream.readWith
                                    client
                                    TimeProvider.System
                                    ProviderHttpStream.responseHeadersTimeout
                                    ProviderHttpStream.bodyInactivityTimeout
                                    ProviderHttpStream.responseTimeout

                            let adapter =
                                ProviderScope.createAdapter
                                    (fun () -> None)
                                    true
                                    transport
                                    (apiKeyConfiguration kind endpoint key)
                                    noFiles
                                    (RegistrationSources ChatGptAuth.createSource)
                                    { settings model with effort = effort }

                            let! turn =
                                adapter.stream
                                    (request model [ user "classify this action" ])
                                    (fun _ _ -> ())
                                    CancellationToken.None

                            Expect.isOk turn "classifier request succeeds"
                    })

            testCaseTask "unsafe terminal call candidates never reach the Host task queue"
            <| fun () ->
                withKey (fun key ->
                    Fixtures.withDirectory "terminal-call-gates" (fun directory ->
                        task {
                            let chat =
                                sse
                                    [
                                        """{"choices":[{"index":0,"delta":{"content":"visible","tool_calls":[{"index":0,"id":"call_1","function":{"name":"sum","arguments":"{}"}}]}}]}"""
                                        """{"choices":[{"index":0,"finish_reason":"cancelled"}]}"""
                                    ]

                            let responses reason =
                                let incomplete = (parse responsesTurn).AsObject()
                                incomplete["status"] <- ProviderJson.text "incomplete"

                                incomplete["incomplete_details"] <-
                                    ProviderJson.node [ "reason", ProviderJson.text reason ]

                                sse
                                    [
                                        """{"type":"response.incomplete","response":"""
                                        + incomplete.ToJsonString()
                                        + "}"
                                    ]

                            for name, kind, payload, stop in
                                [
                                    "cancelled", ProviderKind.OpenAiCompat, chat, StopReason.Other "cancelled"
                                    "filtered",
                                    ProviderKind.OpenAi,
                                    responses "content_filter",
                                    StopReason.Other "content_filter"
                                    "limited",
                                    ProviderKind.OpenAi,
                                    responses "max_output_tokens",
                                    StopReason.OutputLimit
                                ] do
                                use client =
                                    deadlineClient (fun _ ->
                                        let content = new StringContent(payload, Encoding.UTF8, "text/event-stream")

                                        Task.FromResult(
                                            new HttpResponseMessage(HttpStatusCode.OK, Content = content)
                                        ))

                                let config = apiKeyConfiguration kind "http://provider.invalid" key
                                let adapter = testAdapterFor client TimeProvider.System config

                                let! reply =
                                    adapter.stream (request config.model []) (fun _ _ -> ()) CancellationToken.None

                                Expect.isEmpty (ok reply).calls "adapter delivers no tool calls"

                                let tool =
                                    {
                                        spec = sumTool
                                        kind = ToolKind.Read
                                        source = ToolSource.Local "test"
                                        target = fun _ _ -> Ok(Target.Path "/tmp")
                                        inlineWait = fun _ -> ToolInlineWait.milliseconds 1000u
                                        run = fun _ _ _ -> failtest "terminal call was executed"
                                    }

                                use store = Store.Open(Path.Combine(directory, name))
                                use host = Host.Start(store, HostConfig.defaults store (fun _ -> adapter) [ tool ])

                                let root =
                                    host.CreateSession
                                        { settings config.model with
                                            tools = Set.singleton sumTool.name
                                        }
                                    |> Fixtures.requireOk "session"

                                host.Send(root.id, [ Part.Text "go" ]) |> Fixtures.requireOk "send" |> ignore
                                let! idle = host.WhenIdle(TimeSpan.FromSeconds 5.)
                                Expect.isTrue idle name
                                Expect.isEmpty (store.Tasks root.id) "Host scheduled no tool tasks"

                                let turns =
                                    store.Path root.id
                                    |> List.choose (fun entry ->
                                        match entry.body with
                                        | MessageBody.Assistant turn -> Some(turn.stop, turn.calls)
                                        | _ -> None)

                                Expect.equal turns [ stop, [] ] "Host persisted only the stopped assistant turn"
                        }))

            testCaseTask "HTTP output-token validation errors do not compact the Host session"
            <| fun () ->
                withKey (fun key ->
                    Fixtures.withDirectory "output-limit-refusal" (fun directory ->
                        task {
                            let mutable calls = 0

                            use client =
                                deadlineClient (fun _ ->
                                    Interlocked.Increment(&calls) |> ignore

                                    let content =
                                        new StringContent(
                                            """{"error":{"message":"max_output_tokens exceeds the maximum number of tokens allowed for output"}}""",
                                            Encoding.UTF8,
                                            "application/json"
                                        )

                                    Task.FromResult(
                                        new HttpResponseMessage(HttpStatusCode.BadRequest, Content = content)
                                    ))

                            let adapter = testAdapter client TimeProvider.System key
                            use store = Store.Open directory
                            use host = Host.Start(store, HostConfig.defaults store (fun _ -> adapter) [])

                            let root =
                                host.CreateSession(settings "fixture-model") |> Fixtures.requireOk "session"

                            store.Append(root.id, user "first turn", DateTimeOffset.UtcNow) |> ignore

                            store.Append(
                                root.id,
                                MessageBody.Assistant
                                    { emptyTurn "fixture-model" with
                                        parts = [ Part.Text "first answer" ]
                                    },
                                DateTimeOffset.UtcNow
                            )
                            |> ignore

                            host.Send(root.id, [ Part.Text "go" ]) |> Fixtures.requireOk "send" |> ignore
                            let! idle = host.WhenIdle(TimeSpan.FromSeconds 5.)
                            Expect.isTrue idle "step completes"
                            Expect.equal calls 1 "no compaction request or retry"

                            match (store.Head root.id).Value.body with
                            | MessageBody.Notice reason ->
                                Expect.stringContains reason "max_output_tokens" "reports validation error"
                            | other -> failtestf "Expected validation notice, got %O" other
                        }))

            testCase "reasoning summary controls requests and leaves opaque replay available"
            <| fun () ->
                let request = request "fixture-model" [ user "ask" ]

                let render model =
                    ResponsesDialect.render model noImages request |> parseRendered

                let model = resolved ProviderKind.OpenAi "fixture-model"

                let summary model value =
                    { model with
                        configuration =
                            { model.configuration with
                                reasoningSummary = Some value
                            }
                    }

                let detailed = render (summary model ReasoningSummary.Detailed)
                Expect.equal (str (at "reasoning.summary" detailed)) "detailed" "summary alone is requested"
                Expect.isNull (at "reasoning.effort" detailed) "effort absent"

                let disabled =
                    summary (resolved ProviderKind.ChatGpt "fixture-model") ReasoningSummary.None

                Expect.isNull (at "reasoning" (render disabled)) "disabled summary and default effort"

                let turn, deltas =
                    runStream
                        (ResponsesDialect.step disabled)
                        ResponsesDialect.initial
                        ResponsesDialect.finish
                        [
                            """{"type":"response.reasoning_summary_text.delta","delta":"private"}"""
                            """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","encrypted_content":"cipher"}}"""
                            """{"type":"response.completed","response":"""
                            + responsesTurn.Replace(@"""encrypted_content"":""cipher"",", "")
                            + "}"
                        ]

                Expect.isNone turn.reasoning "suppressed summary"
                Expect.isEmpty deltas "suppressed stream delta"
                Expect.stringContains turn.native.Value "cipher" "encrypted native item kept"

                let next =
                    continuation disabled.model turn
                    |> ResponsesDialect.render disabled noImages
                    |> parseRendered

                Expect.equal
                    (str (at "input.3.encrypted_content" next))
                    "cipher"
                    "ciphertext still reaches the next native request"

                for endpoint, defaultDisplay in
                    [
                        "https://api.anthropic.com", Some "summarized"
                        "https://proxy.invalid/v1", None
                    ] do
                    let model =
                        RequestModel.resolve
                            (configuration ProviderKind.Anthropic endpoint)
                            (settings "claude-sonnet-5")
                            fixtureScope

                    let display model =
                        renderMessages model noImages request
                        |> parseRendered
                        |> at "thinking.display"
                        |> Option.ofObj
                        |> Option.map str

                    Expect.equal (display model) defaultDisplay endpoint
                    Expect.equal (display (summary model ReasoningSummary.Omitted)) (Some "omitted") endpoint

                    Expect.isNone
                        (display { model with suppressThinking = true })
                        "classifier does not request thinking"

                let classifier =
                    { resolved ProviderKind.ChatGpt "fixture-model" with
                        suppressThinking = true
                    }

                Expect.isNull (at "reasoning" (render classifier)) "implicit classifier summary suppressed"
        ]

let private modelReasoningTests =
    testList
        "model discovery"
        [
            testCase "Claude gateway aliases preserve reasoning without an official context window"
            <| fun () ->
                let kind = ProviderKind.Anthropic
                let endpoint = kind.defaultBaseUrl

                let cases =
                    [
                        "claude-opus-4-6-latest", ReasoningSupport.Supported([ "low"; "medium"; "high"; "max" ], "high")
                        "claude-sonnet-4-5-v1", ReasoningSupport.Unsupported
                        "claude-haiku-5-5-latest",
                        ReasoningSupport.Supported([ "low"; "medium"; "high"; "xhigh"; "max" ], "medium")
                    ]

                for alias, reasoning in cases do
                    Expect.equal (ModelRegistry.reasoning kind (Some endpoint) alias) reasoning alias
                    Expect.equal (ModelRegistry.window kind endpoint alias) None "alias has no official window"

            testCase "catalogs resolve vendor models and live capabilities take precedence"
            <| fun () ->
                let standard = [ "low"; "medium"; "high" ]
                let optional = "none" :: standard

                let test kind slug levels preferred =
                    Expect.equal
                        (ModelReasoning.resolve None None kind None slug)
                        (ReasoningSupport.Supported(levels, preferred))
                        slug

                let extended = standard @ [ "xhigh" ]
                let maximum = extended @ [ "max" ]
                let ultra = maximum @ [ "ultra" ]
                let lowHighMax = [ "low"; "high"; "max" ]

                for slug in
                    [
                        "gpt-6.2-astra"
                        "gpt-6.2-sol"
                        "gpt-6-astra"
                        "gpt-6.1-sol"
                        "gpt-6.1-terra"
                        "gpt-5.6-sol"
                        "gpt-daybreak-blue-latest"
                    ] do
                    test ProviderKind.ChatGpt slug ultra "low"

                for slug in [ "gpt-6-sol"; "gpt-5.6-terra"; "gpt-daybreak-red-latest" ] do
                    test ProviderKind.ChatGpt slug ultra "medium"

                for slug in [ "gpt-6-luna"; "gpt-5.6-luna"; "codex-auto-review" ] do
                    test ProviderKind.ChatGpt slug maximum "medium"

                for model, levels, preferred in
                    [
                        "gpt-5.5", extended, "medium"
                        "openai/gpt-6-astra", ultra, "low"
                        "OpenAI/GPT-6.2-SOL", ultra, "low"
                        "gpt-5-pro", [ "high" ], "high"
                        "gpt-5-pro-2025-10-06", [ "high" ], "high"
                        "gpt-5.3-codex", extended, "medium"
                        "gpt-5.2-pro", [ "medium"; "high"; "xhigh" ], "medium"
                        "gpt-5.2-pro-2025-12-11", [ "medium"; "high"; "xhigh" ], "medium"
                        "gpt-5.4-pro", [ "medium"; "high"; "xhigh" ], "medium"
                        "gpt-5.4-pro-2026-03-05", [ "medium"; "high"; "xhigh" ], "medium"
                        "gpt-5.4", "none" :: extended, "medium"
                        "gpt-5.2-2025-12-11", "none" :: extended, "medium"
                        "gpt-5.1", optional, "medium"
                        "gpt-5-mini", "minimal" :: standard, "medium"
                        "o3-mini", standard, "medium"
                    ] do
                    test ProviderKind.OpenAi model levels preferred

                for model, levels, preferred in
                    [
                        "claude-opus-5-5", maximum, "medium"
                        "claude-haiku-5-5", maximum, "medium"
                        "claude-sonnet-5-5", maximum, "high"
                        "claude-opus-4-7", maximum, "high"
                        " Anthropic/Claude-Opus-4-6 ", standard @ [ "max" ], "high"
                        "claude-sonnet-4-6", standard, "high"
                        "claude-opus-4-5", standard, "high"
                        "google/gemini-2.5-flash", "none" :: "minimal" :: standard, "medium"
                        "gemini-3.8-flash", standard, "medium"
                        "gemini-3-flash", "minimal" :: standard, "medium"
                        "gemini-3.1-pro", standard, "medium"
                        "gemini-2.5-pro", standard, "medium"
                        "gemini-4-hydrogen", "minimal" :: extended, "medium"
                        "gemini-4-neon", "minimal" :: extended, "medium"
                        "deepseek/deepseek-r1", lowHighMax, "high"
                        "deepseek-reasoner", lowHighMax, "high"
                        "deepseek-flash", "none" :: lowHighMax, "high"
                        "deepseek-v4", "none" :: lowHighMax, "high"
                        "qwen/qwen3", optional, "medium"
                        "qwen3.5-plus", optional, "medium"
                        "qwen3.8-max", extended, "xhigh"
                        "qwen4", extended, "xhigh"
                        "moonshotai/kimi-k2.5", lowHighMax, "high"
                        "kimi-k3.1-pro", lowHighMax, "max"
                        "z-ai/glm-5.4", lowHighMax, "max"
                        "glm-5.3", lowHighMax, "max"
                        "glm-4.7", "none" :: lowHighMax, "high"
                        "glm-4.5", "none" :: lowHighMax, "high"
                        "x-ai/grok-3-mini", [ "low"; "high" ], "low"
                        "grok-4.3", [ "none"; "low"; "medium" ], "low"
                        "grok-4.20-multi-agent", extended, "medium"
                        "grok-4.6", extended, "high"
                        "grok-4.7", extended, "high"
                        "grok-4.5", standard, "high"
                        "grok-4-0709", standard, "high"
                        "grok-4", standard, "high"
                    ] do
                    test ProviderKind.OpenAiCompat model levels preferred

                for model in
                    [
                        "gpt-4o"
                        "claude-3-5-haiku"
                        "claude-sonnet-4-5"
                        "claude-haiku-4-5"
                        "deepseek-chat"
                        "gemini-2.0-flash"
                        "grok-4.20-0309-reasoning"
                    ] do
                    Expect.equal
                        (ModelReasoning.resolve None None ProviderKind.OpenAiCompat None model)
                        ReasoningSupport.Unsupported
                        model

                for model in
                    [
                        "gpt-6-private"
                        "gpt-5.2-private"
                        "gpt-5-pro-preview"
                        "gpt-5.3"
                        "o4-private"
                        "claude-opus-5-private"
                        "gemini-4-pro"
                        "grok-4-preview"
                        "glm-5"
                    ] do
                    Expect.equal
                        (ModelReasoning.resolve None None ProviderKind.OpenAiCompat None model)
                        ReasoningSupport.Unknown
                        model

                for slug, preferred in
                    [
                        "claude-opus-5-5", "medium"
                        "claude-haiku-5-5", "medium"
                        "claude-sonnet-5-5", "high"
                    ] do
                    Expect.equal
                        (ModelReasoning.resolve (Some maximum) None ProviderKind.Anthropic None slug)
                        (ReasoningSupport.Supported(maximum, preferred))
                        slug

                let resolve levels preferred =
                    ModelReasoning.resolve levels preferred ProviderKind.OpenAiCompat None "private"

                Expect.equal (resolve None None) ReasoningSupport.Unknown "no guesses"
                Expect.equal (resolve (Some []) None) ReasoningSupport.Unsupported "explicit empty"

                Expect.equal
                    (resolve (Some [ "tiny"; "high"; "tiny"; ""; "a\nb"; String('界', 22) ]) (Some "missing"))
                    (ReasoningSupport.Supported([ "tiny"; "high" ], "high"))
                    "bounded clean list and valid default"

                Expect.equal (ModelReasoning.sanitizeLevels [ for i in 1..22 -> string<int> i ]).Length 16 "tier count"

            testCase "discovery accepts only positive integral total windows across provider dialects"
            <| fun () ->
                for metadata, expected in
                    [
                        """"context_window":500000,"context_length":400000""", Some 500000L
                        """"context_window":0,"context_length":123456""", Some 123456L
                        """"context_window":2.5""", None
                        """"max_input_tokens":999999,"input_token_limit":999999""", None
                    ] do
                    let item =
                        """{"id":"sku","slug":"sku","display_name":"SKU","visibility":"list","""
                        + metadata
                        + "}"

                    let read wrapper parser =
                        use doc = JsonDocument.Parse("{\"" + wrapper + "\":[" + item + "]}")

                        let models: AvailableModel list =
                            parser doc.RootElement |> Result.defaultWith failtest

                        Expect.equal models.Head.context_window expected metadata

                    read "models" ChatGptLogin.visibleModels
                    read "data" AnthropicModels.parseModels
                    read "data" (OpenAiModels.parseModels false)

            testCase "ChatGPT accepts tier objects and strings and distinguishes empty from absent"
            <| fun () ->
                use json =
                    JsonDocument.Parse(
                        """{"models":[{"slug":"one","display_name":"One","visibility":"list","supported_reasoning_levels":[{"effort":"minimal"},"max","max",{"effort":"bad\nvalue"}],"default_reasoning_level":"max"},{"slug":"two","display_name":"Two","visibility":"list","supported_reasoning_levels":[]},{"slug":"three","display_name":"Three","visibility":"list"}]}"""
                    )

                let models =
                    ChatGptLogin.visibleModels json.RootElement |> Result.defaultWith failtest

                Expect.equal
                    (models |> List.map (fun m -> m.reasoning_levels, m.default_reasoning_level))
                    [ Some [ "minimal"; "max" ], Some "max"; Some [], None; None, None ]
                    "visible capability metadata"

            testCase "Gateway catalogs preserve valid IDs and advertised reasoning precedence"
            <| fun () ->
                let parse official (body: string) =
                    use document = JsonDocument.Parse body
                    OpenAiModels.parseModels official document.RootElement

                for wrapper in [ "data"; "models" ] do
                    let body =
                        """{"WRAPPER":[null,{},{"id":" ","slug":"alias","name":"Alias","supported_reasoning_levels":["auto","small",{"effort":"big"},"small"],"default_reasoning_level":"big","supported_parameters":[]},{"id":"tiers","capabilities":{"effort":{"supported":true,"low":{"supported":true},"high":{"supported":false},"ultra":{"supported":true}}},"supported_parameters":[]},{"id":"refused","capabilities":{"effort":{"supported":false}},"supported_parameters":["reasoning"]},{"id":"plain","supported_parameters":["tools"]},{"id":"openai/o3","supported_parameters":["INCLUDE_REASONING"]},{"id":"anthropic/claude-sonnet-4-6","supported_parameters":["ReAsOnInG"]},{"id":"unknown","default_reasoning_level":"auto"},{"id":"alias"}]}"""

                    let models =
                        parse false (body.Replace("WRAPPER", wrapper)) |> Result.defaultWith failtest

                    Expect.equal
                        (models
                         |> List.map (fun m -> m.display_name, m.reasoning_levels, m.default_reasoning_level))
                        [
                            "Alias", Some [ "small"; "big" ], Some "big"
                            "tiers", Some [ "low"; "ultra" ], None
                            "refused", Some [], None
                            "plain", Some [], None
                            "openai/o3", None, None
                            "anthropic/claude-sonnet-4-6", None, None
                            "unknown", None, None
                        ]
                        wrapper

                    let resolve kind i =
                        let m = models[i]
                        AvailableModel.reasoning (Some m) kind (Some "https://gateway.test/api/v1") m.slug

                    Expect.equal
                        (resolve ProviderKind.OpenAi 4)
                        (ReasoningSupport.Supported([ "low"; "medium"; "high" ], "medium"))
                        "OpenAI Responses gateway"

                    Expect.equal
                        (resolve ProviderKind.OpenAi 5)
                        ReasoningSupport.Unknown
                        "Responses uses OpenAI families"

                    Expect.equal
                        (resolve ProviderKind.OpenAiCompat 5)
                        (ReasoningSupport.Supported([ "low"; "medium"; "high" ], "high"))
                        "Chat Completions gateway"

                for invalid in [ "{}"; """{"data":null,"models":[]}"""; "[]" ] do
                    Expect.isError (parse false invalid) invalid

                let body =
                    """{"data":[{"id":"tts-private"},{"id":"o3"},{"id":"text-embedding-3-small"},{"id":"gpt-5"},{"id":"gpt-image-1"},{"id":"gpt-4o-mini-transcribe"},{"id":"gpt-transcribe"},{"id":"gpt-live-1.1"}],"models":[]}"""

                Expect.equal
                    (parse true body |> Result.map (List.map _.slug))
                    (Ok [ "gpt-5"; "o3" ])
                    "official chat catalog"

                Expect.equal (parse false body |> Result.map List.length) (Ok 8) "third parties own their IDs"

                let large =
                    TestJson.text (
                        (TestJson.objectValue
                            [
                                "data",
                                box ([| for i in 1..1050 -> (TestJson.objectValue [ "id", box (string<int> i) ]) |])
                            ])
                    )

                Expect.equal (parse false large |> Result.map List.length) (Ok 1000) "gateway catalog bound"

            testCaseTask "OpenAI discovery bounds responses, reports failures and propagates caller cancellation"
            <| fun () ->
                task {
                    let query handler token =
                        task {
                            use client =
                                new HttpClient(
                                    { new HttpMessageHandler() with
                                        override _.SendAsync(request, ct) =
                                            Expect.equal request.Headers.Authorization null "blank key omits header"
                                            handler ct
                                    }
                                )

                            return! OpenAiModels.queryModelsWith client "https://gateway.test/v1" " " token
                        }

                    let response code body =
                        let reply = new HttpResponseMessage(code)
                        reply.Content <- new StringContent(body: string)
                        Task.FromResult reply

                    for code, body, expected in
                        [
                            HttpStatusCode.Forbidden, "private body", "Model discovery returned HTTP 403."
                            HttpStatusCode.OK, "{", "Model discovery returned invalid JSON."
                            HttpStatusCode.OK,
                            String(' ', 4 * 1024 * 1024 + 1),
                            "HTTP response exceeds the configured limit of 4194304 bytes"
                        ] do
                        let! result = query (fun _ -> response code body) CancellationToken.None
                        Expect.equal result (Error expected) "bounded refusal"

                    let! timeout =
                        query
                            (fun _ -> Task.FromException<HttpResponseMessage>(TaskCanceledException()))
                            CancellationToken.None

                    Expect.equal timeout (Error "Model discovery timed out.") "timeout"

                    let! offline =
                        query
                            (fun _ -> Task.FromException<HttpResponseMessage>(HttpRequestException()))
                            CancellationToken.None

                    Expect.isError offline "network failure"
                    use caller = new CancellationTokenSource()

                    let cancelled =
                        query
                            (fun ct ->
                                caller.Cancel()
                                Task.FromCanceled<HttpResponseMessage>(ct))
                            caller.Token

                    try
                        let! _ = cancelled
                        failtest "Caller cancellation must propagate"
                    with :? OperationCanceledException ->
                        ()
                }

            testCase "Anthropic reads the supported flag and orders individual tiers"
            <| fun () ->
                use json =
                    JsonDocument.Parse(
                        """{"data":[{"id":"a","capabilities":{"effort":{"supported":true,"max":{"supported":true},"medium":{"supported":false},"high":{"supported":true},"low":{"supported":true}}}},{"id":"b","capabilities":{"effort":{"supported":false,"high":{"supported":true}}}},{"id":"c","display_name":"Custom"},{"id":"a"},{"id":"bad\nslug"}]}"""
                    )

                let models =
                    AnthropicModels.parseModels json.RootElement |> Result.defaultWith failtest

                Expect.equal
                    (models
                     |> List.map (fun m -> m.display_name, m.reasoning_levels, m.default_reasoning_level))
                    [
                        "a", Some [ "low"; "high"; "max" ], None
                        "b", Some [], None
                        "Custom", None, None
                    ]
                    "capabilities, display fallback and bounds"

            for name, pageSize, cursor, hasMore, expectedPages, expectedCount in
                [
                    "last page", 30, string<int>, (fun i -> i < 2), 2, 59
                    "200 distinct models", 100, string<int>, (fun _ -> true), 3, 200
                    "repeated cursor", 21, (fun _ -> "repeat"), (fun _ -> true), 2, 41
                    "five page limit", 21, string<int>, (fun _ -> true), 5, 101
                ] do
                testCaseTask ("Anthropic pagination stops at " + name)
                <| fun () ->
                    task {
                        let mutable calls = 0

                        use client =
                            new HttpClient(
                                { new HttpMessageHandler() with
                                    override _.SendAsync(request, _) =
                                        let expected =
                                            if calls = 0 then
                                                "?limit=100"
                                            else
                                                "?limit=100&after_id=page%2F" + cursor calls

                                        Expect.equal (nonNull request.RequestUri).Query expected "escaped cursor"
                                        let start = calls * (pageSize - 1)
                                        calls <- calls + 1

                                        let body =
                                            TestJson.text (
                                                (TestJson.objectValue
                                                    [
                                                        "data",
                                                        box (
                                                            [|
                                                                for i in start .. start + pageSize - 1 ->
                                                                    (TestJson.objectValue [ "id", box (string<int> i) ])
                                                            |]
                                                        )
                                                        "has_more", box (hasMore calls)
                                                        "last_id", box ("page/" + cursor calls)
                                                    ])
                                            )

                                        let response = new HttpResponseMessage(HttpStatusCode.OK)
                                        response.Content <- new StringContent(body)
                                        Task.FromResult response
                                }
                            )

                        let! result =
                            AnthropicModels.queryModelsWith
                                client
                                "https://fixture.test/v1"
                                "fixture"
                                CancellationToken.None

                        Expect.equal calls expectedPages "bounded requests"

                        Expect.equal
                            (result |> Result.map (List.map _.slug))
                            (Ok [ for i in 0 .. expectedCount - 1 -> string<int> i ])
                            "distinct IDs in page order"
                    }

            testCaseTask "Anthropic pagination shares one byte budget across successful responses"
            <| fun () ->
                task {
                    let mutable calls = 0

                    let page =
                        String(' ', 600_000)
                        + """{"data":[{"id":"one"}],"has_more":true,"last_id":"one"}"""

                    use client =
                        new HttpClient(
                            { new HttpMessageHandler() with
                                override _.SendAsync(_, _) =
                                    calls <- calls + 1
                                    let response = new HttpResponseMessage(HttpStatusCode.OK)
                                    response.Content <- new StringContent(page)
                                    Task.FromResult response
                            }
                        )

                    let! result =
                        AnthropicModels.queryModelsWith
                            client
                            "https://fixture.test/v1"
                            "fixture"
                            CancellationToken.None

                    Expect.equal calls 2 "each body fits individually"
                    Expect.isError result "the combined response exceeds 1 MiB"
                }

            testCaseTask "Anthropic discovery authenticates the configured GET and omits refusal bodies"
            <| fun () ->
                task {
                    use client =
                        new HttpClient(
                            { new HttpMessageHandler() with
                                override _.SendAsync(request, _) =
                                    Expect.equal request.Method HttpMethod.Get "method"

                                    Expect.equal
                                        (nonNull request.RequestUri).AbsoluteUri
                                        "https://fixture.test/v1/models?limit=100"
                                        "path"

                                    Expect.sequenceEqual
                                        (request.Headers.GetValues "x-api-key")
                                        [ "fixture-secret" ]
                                        "key"

                                    Expect.sequenceEqual
                                        (request.Headers.GetValues "anthropic-version")
                                        [ "2023-06-01" ]
                                        "version"

                                    let response = new HttpResponseMessage(HttpStatusCode.Forbidden)
                                    response.Content <- new StringContent("fixture-secret")
                                    Task.FromResult response
                            }
                        )

                    let! result =
                        AnthropicModels.queryModelsWith
                            client
                            "https://fixture.test/v1/"
                            "fixture-secret"
                            CancellationToken.None

                    Expect.equal result (Error "Anthropic model discovery returned HTTP 403.") "redacted refusal"
                }
        ]

let tests =
    testList
        "provider adapters"
        [
            credentialRegressionTests
            testList
                "unit"
                [
                    modelReasoningTests
                    renderingTests
                    decodingTests
                    failureTests
                    propertyTests
                    deadlineTests
                    wireCompatibilityTest
                    responseRegressionTests
                    anthropicRegressionTests
                    chatRegressionTests
                    boundaryRegressionTests
                    persistentScopeTests
                    scopeTests
                ]
            testList "integration" [ httpTests ]
        ]
