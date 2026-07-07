module Galatea.App.RuntimeEndToEndSupport

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime
open Galatea.App

// ---------------- harness ----------------

let internal tmp () =
    let d =
        Path.Combine(Path.GetTempPath(), "galatea-e2e-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory d |> ignore
    d

// scripted models (the only non-real component). Cadence is DERIVED now: a reply with a tool call sustains (the loop
// runs another model call over the join's results), a reply with none rests — so a tool call CONSUMES THE NEXT scripted reply on the
// re-model call. Memory and scheduled wake are TOOLS (remember / wake calls), never a write/arm disposition on the reply.
let internal reply (say: string) (calls: ToolRequest list) : ModelResponse =
    { text = say
      toolCalls = calls
      reasoning = None }

let internal rest (words: string list) : ModelResponse = reply (String.concat "\n" words) []

let internal callC tool args : ModelResponse =
    reply
        ""
        [ { tool = ToolName tool
            args = Args args } ]

let internal callsC calls : ModelResponse = reply "" calls

let internal modelScript (replies: ModelResponse list) : Model =
    let q = System.Collections.Generic.Queue<ModelResponse>(replies)
    { respond = fun _ _ -> Task.FromResult(if q.Count > 0 then q.Dequeue() else reply "" []) } // exhausted → rest (never loops)

// what the model "sees" in a prompt, as TEXT — the framed system, plus each recent message's content with tool
// calls/results expanded to their content (Format.partsText collapses a ToolResult to "[result <tool>]", which would hide
// the tool's output from a prompt-driven scripted model; here we surface the call args and the outcome text).
let internal blockText (b: Part) =
    match b with
    | Text t -> t
    | Image _ -> ""
    | ToolCall(_, _, Args a) -> a
    | ToolResult(_, _, Returned ps) -> Format.partsText ps
    | ToolResult(_, _, Refused r) -> r

let internal promptText (p: Prompt) =
    (p.system @ (p.recent |> List.collect (fun t -> t.content)))
    |> List.map blockText
    |> String.concat "\n"

let internal modelFn (f: Prompt -> ModelResponse) : Model =
    { respond = fun p _ -> Task.FromResult(f p) }

let internal modelFault: Model =
    { respond = fun _ _ -> Task.FromException<ModelResponse>(Exception "the model is unreachable") }

let internal fsAccess ws : ToolAccessConfig =
    { kind = "fs"
      reads = [ ws ]
      writes = [ ws ]
      timeoutSec = 30.0
      command = ""
      commandArgs = []
      url = ""
      prefix = ""
      unconfined = false
      shell = ""
      shellArgs = [] }

let internal runAccess ws sec : ToolAccessConfig =
    { kind = "run"
      reads = [ ws ]
      writes = [ ws ]
      timeoutSec = sec
      command = ""
      commandArgs = []
      url = ""
      prefix = ""
      unconfined = true
      shell = ""
      shellArgs = [] }

type Harness =
    { dir: string
      env: Env
      memory: Memory
      said: ResizeArray<string>
      streamed: ResizeArray<string> // live text deltas surfaced mid-model call (the streaming preview channel)
      usage: ResizeArray<string> // the server's token usage per model call (in=/out=), via the reportUsage sink
      notices: ResizeArray<Notice>
      time: int64 ref
      mutable st: State
      mutable wm: int }

// Wire the full runtime over a fresh store, exactly as Program does. The model is built by `mkModel` from the instance's
// blobs + clock (the real provider adapter needs the blobs for image parts); a scripted model ignores them.
let internal mkHarnessF
    (mkModel: BlobStore -> (string -> unit) -> (string -> unit) -> Model)
    (toolAccess: ToolAccessConfig list)
    (skillsDir: string)
    : Harness =
    let dir = tmp ()
    let time = ref 1000L
    let clock: Clock = { now = fun () -> Instant time.Value }
    let blobs = FileBlobStore.create dir
    let said = ResizeArray<string>()
    let streamed = ResizeArray<string>()
    let usage = ResizeArray<string>()
    let notices = ResizeArray<Notice>()

    let ui: Ui =
        { display =
            (fun s ->
                said.Add s
                Task.FromResult())
          stream = (fun d -> streamed.Add d)
          notify =
            (fun n ->
                notices.Add n
                Task.FromResult()) }

    let model = mkModel blobs ui.stream (fun u -> usage.Add u) // ui first, so a streaming adapter surfaces live deltas + usage through it
    let memory = FileMemory.create dir clock
    Store.init dir
    let budget: unit -> Budget = fun () -> { chars = 24000 }
    let eventWindow, timeout = 64, TimeSpan.FromSeconds 120.0 // 120s per-model-call deadline (a real LLM call can take seconds; instant for a scripted model)
    let toolTimeout = TimeSpan.FromSeconds 120.0 // the generous per-tool-call backstop (separate from the model-call timeout)

    let provisioned, _ = ExternalTools.provision dir blobs toolAccess
    let statusSnapshot = ref RuntimeStatus.empty

    let renderStatus () : ToolOutcome =
        let rs = statusSnapshot.Value

        let wakes =
            (try
                Store.readWakes dir |> List.map (fun (Instant w) -> string w)
             with _ ->
                 [])
            |> String.concat ","

        Returned
            [ Text(
                  sprintf
                      "cadence: %s\nin-flight: %d\nwatermark: %d\narmed wakes: %s"
                      (if rs.idle then "at rest" else "active")
                      rs.inFlight
                      rs.watermark
                      wakes
              ) ]

    let recallHistory (f: BuiltinTools.RecallFilter) : ToolOutcome =
        BuiltinTools.renderHistory (Store.readLedgerAfter dir 0 |> List.map (fun r -> r.ts, r.event)) f
    // the SAME tool wiring Program uses (spawn + skill on the provisioned sharedTools, bounded once, inward built-ins on
    // top) — via Wiring.buildTools, so the harness can't drift from production.
    let tools =
        Wiring.buildTools
            { blobs = blobs
              memory = memory
              spawnModel = model
              clock = clock
              armWake = Store.armWake dir
              budget = budget
              eventWindow = eventWindow
              timeout = timeout
              toolTimeout = toolTimeout
              externalTools = provisioned
              toolAccess = toolAccess
              parentStore = dir
              deferred = Set.empty
              skillsDir = skillsDir
              status = Some renderStatus
              recall = Some recallHistory }

    let env: Env =
        { dir = dir
          model = model
          tools = tools
          ui = ui
          clock = clock
          budget = budget
          eventWindow = eventWindow
          timeout = timeout
          toolTimeout = toolTimeout
          externalTool = (fun (ToolName n) -> n = "spawn" || Map.containsKey n provisioned) // same classification Program wires
          pace = (fun () -> Task.FromResult())
          constitution = (fun () -> [ Text "I am Galatea — native to the model." ])
          pinned = (fun () -> FileMemory.readPinned dir)
          report = (fun rs -> statusSnapshot.Value <- rs)
          notePromptChars = ignore }

    Store.writeSnapshot dir 0 State.initial // genesis anchor (no seed copy needed — constitution is furnished directly)

    { dir = dir
      env = env
      memory = memory
      said = said
      streamed = streamed
      usage = usage
      notices = notices
      time = time
      st = State.initial
      wm = 0 }

// the scripted-model harness used by the deterministic scenarios above (the model ignores the runtime substrate)
let internal mkHarness (model: Model) (toolAccess: ToolAccessConfig list) (skillsDir: string) : Harness =
    mkHarnessF (fun _ _ _ -> model) toolAccess skillsDir

// fold a batch of events to rest (the production loop's testable core), threading the durable state forward
let internal drive (b: Harness) (events: Event list) : Live =
    let live = (Loop.drive b.env b.st b.wm events).Result
    b.st <- live.state
    b.wm <- live.wm
    live

let internal hears (b: Harness) (text: string) : Live =
    drive b [ Input(Sender "kai", [ Text text ]) ]
// simulate a process restart: recover the durable state from disk, exactly as Program does on wake
let internal restart (b: Harness) =
    let wm, st = Persistence.recover b.dir (fun () -> State.initial)
    b.st <- st
    b.wm <- wm

// the tool results in the recent tail (Tool messages carry a ToolResult part) — what the model "noted" from its tools
let internal notedText (live: Live) =
    live.recent
    |> List.collect (fun t -> t.content)
    |> List.choose (function
        | ToolResult(_, _, o) ->
            Some(
                match o with
                | Returned ps -> Format.partsText ps
                | Refused r -> "refused — " + r
            )
        | _ -> None)
    |> String.concat "\n"

// did a named tool surface a Refused result in the tail (the honest boundary), attributed to that tool?
let internal toolRefused (live: Live) (name: string) =
    live.recent
    |> List.collect (fun t -> t.content)
    |> List.exists (function
        | ToolResult(_, ToolName t, Refused _) -> t = name
        | _ -> false)

// a User input message carrying exactly this text reached the tail
let internal heardExactly (live: Live) (text: string) =
    live.recent
    |> List.exists (fun t ->
        (match t.role with
         | User _ -> true
         | _ -> false)
        && t.content = [ Text text ])
// an Agent (spoken) message containing this text reached the tail
let internal saidContains (live: Live) (text: string) =
    live.recent
    |> List.exists (fun t ->
        t.role = Agent
        && t.content
           |> List.exists (function
               | Text x -> x.Contains text
               | _ -> false))


let internal freePort () =
    let l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    l.Start()
    let p = (l.LocalEndpoint :?> System.Net.IPEndPoint).Port
    l.Stop()
    p

// native OpenAI Chat Completions responses are now an SSE stream (the adapter assembles delta fragments): a text reply
// is a content delta + [DONE]; a tool call is a tool_calls[index] fragment + [DONE]. `arguments` is a JSON *string*.
let internal jstr (s: string) =
    System.Text.Json.JsonSerializer.Serialize s

let internal withEnv (name: string) (value: string) (f: unit -> unit) =
    let previous = Environment.GetEnvironmentVariable name
    Environment.SetEnvironmentVariable(name, value)

    try
        f ()
    finally
        Environment.SetEnvironmentVariable(name, previous)

let internal sse (json: string) = sprintf "data: %s\n\n" json
let internal chatDone = sse "[DONE]"

let internal openAiSay (text: string) =
    sse (sprintf """{"choices":[{"delta":{"content":%s}}]}""" (jstr text))
    + sse """{"choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7}}""" // the include_usage final chunk
    + chatDone

let internal openAiToolCall (tool: string) (argsJson: string) =
    sse (
        sprintf
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":%s,"arguments":%s}}]}}]}"""
            (jstr tool)
            (jstr argsJson)
    )
    + chatDone

// native OpenAI Responses-API responses are an SSE stream (the adapter reads `data:` event lines): a text reply streams
// an output_text.delta (the live preview) then a message output_item.done; a tool call is a function_call
// output_item.done; every stream ends on response.completed. The adapter assembles the done items (reusing the
// non-streaming parser) and surfaces the deltas live.
let internal responsesSay (text: string) =
    sse (sprintf """{"type":"response.output_text.delta","delta":%s}""" (jstr text))
    + sse (
        sprintf
            """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}}"""
            (jstr text)
    )
    + sse """{"type":"response.completed","response":{"usage":{"input_tokens":11,"output_tokens":7}}}"""

let internal responsesToolCall (tool: string) (argsJson: string) =
    sse (
        sprintf
            """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","name":%s,"arguments":%s}}"""
            (jstr tool)
            (jstr argsJson)
    )
    + sse """{"type":"response.completed","response":{}}"""

// native Anthropic Messages SSE (the adapter assembles content_block deltas): a text reply opens a text block and
// streams a text_delta; a tool use opens a tool_use block and streams an input_json_delta.
let internal anthropicSay (text: string) =
    sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
    + sse (sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jstr text))
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","usage":{"output_tokens":7}}"""
    + sse """{"type":"message_stop"}"""

let internal anthropicToolUse (tool: string) (argsJson: string) =
    sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
    + sse (
        sprintf
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tu_1","name":%s}}"""
            (jstr tool)
    )
    + sse (
        sprintf
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":%s}}"""
            (jstr argsJson)
    )
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","usage":{"output_tokens":7}}"""
    + sse """{"type":"message_stop"}"""

// serve canned `responses` (one per model call, in order) from a localhost listener; the request body is drained and
// ignored. `fallback` is returned (provider-shaped) once the queue is exhausted, so a stray model call can't deadlock.
let internal withFakeProvider (fallback: string) (responses: string list) (f: string -> unit) =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let q = System.Collections.Concurrent.ConcurrentQueue<string>(responses)

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore // drain the request

                let body =
                    match q.TryDequeue() with
                    | true, r -> r
                    | _ -> fallback

                let bytes = Text.Encoding.UTF8.GetBytes body
                ctx.Response.ContentType <- "application/json"
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        f (prefix.TrimEnd('/'))
    finally
        listener.Stop()

let internal withFakeOpenAi (responses: string list) (f: string -> unit) =
    withFakeProvider (openAiSay "(no scripted response)") responses f

let internal withFakeResponses (responses: string list) (f: string -> unit) =
    withFakeProvider (responsesSay "(no scripted response)") responses f

let internal withFakeAnthropic (responses: string list) (f: string -> unit) =
    withFakeProvider (anthropicSay "(no scripted response)") responses f

// serve HTTP 503 for the first `failures` requests, then the canned `success` SSE — drives the transient-retry path
// (sendWithRetry must absorb the blip and recover within its budget, not fabricate a error).
let internal withFlakyProvider (failures: int) (success: string) (f: string -> unit) =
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

                let body =
                    if n <= failures then
                        ctx.Response.StatusCode <- 503 // a momentary overload — retryable
                        "{\"error\":\"overloaded\"}"
                    else
                        ctx.Response.ContentType <- "application/json"
                        success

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

// like withFakeResponses, but hands the callback the list of REQUEST bodies seen (in order) so a test can assert what
// the adapter actually put on the wire (e.g. that a continuation replays the encrypted reasoning item).
let internal withFakeResponsesCapturing (responses: string list) (f: string -> ResizeArray<string> -> unit) =
    let captured = ResizeArray<string>()
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let q = System.Collections.Concurrent.ConcurrentQueue<string>(responses)

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                let body = (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd()
                lock captured (fun () -> captured.Add body)

                let resp =
                    match q.TryDequeue() with
                    | true, r -> r
                    | _ -> responsesSay "(no scripted response)"

                let bytes = Text.Encoding.UTF8.GetBytes resp
                ctx.Response.ContentType <- "application/json"
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        f (prefix.TrimEnd('/')) captured
    finally
        listener.Stop()

// the openAi adapter takes (model baseUrl key blobs) — no clock (scheduled wake is a tool, the adapter never needs it)
// serve a SCRIPTED sequence of (statusCode, body) — one per request, in order; `fallback` (200) once exhausted. Lets a
// test drive a precise request-by-request script (e.g. 200, then a context-overflow 400, then 200 on the smaller retry).
let internal withScriptedProvider (script: (int * string) list) (fallback: string) (f: string -> unit) =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let q = System.Collections.Concurrent.ConcurrentQueue<int * string>(script)

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore

                let status, body =
                    match q.TryDequeue() with
                    | true, sb -> sb
                    | _ -> (200, fallback)

                ctx.Response.StatusCode <- status

                if status >= 200 && status < 300 then
                    ctx.Response.ContentType <- "application/json"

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

// serve the canned anthropic SSE, recording the Authorization header of each request into `sink` — to prove the key is
// re-resolved per request (rotation), not captured once.
let internal withAuthCapturingAnthropic (sink: ResizeArray<string>) (f: string -> unit) =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()

    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore

                lock sink (fun () ->
                    sink.Add(ctx.Request.Headers.["Authorization"] |> Option.ofObj |> Option.defaultValue ""))

                let bytes = Text.Encoding.UTF8.GetBytes(anthropicSay "ok")
                ctx.Response.ContentType <- "application/json"
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ ->
            ()

    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()

    try
        f (prefix.TrimEnd('/'))
    finally
        listener.Stop()

let internal openAiModel baseUrl : BlobStore -> (string -> unit) -> (string -> unit) -> Model =
    fun blobs stream usage -> ModelAdapter.openAi "test-model" baseUrl (fun () -> "test-key") blobs None stream usage

let internal responsesModel baseUrl : BlobStore -> (string -> unit) -> (string -> unit) -> Model =
    fun blobs stream usage ->
        ModelAdapter.responses "test-model" baseUrl (fun () -> "test-key") blobs None None stream usage

let internal responsesReasoningModel baseUrl : BlobStore -> (string -> unit) -> (string -> unit) -> Model =
    fun blobs stream usage ->
        ModelAdapter.responses "test-model" baseUrl (fun () -> "test-key") blobs None (Some "high") stream usage

let internal anthropicModel baseUrl : BlobStore -> (string -> unit) -> (string -> unit) -> Model =
    fun blobs stream usage ->
        ModelAdapter.anthropic "test-model" baseUrl (fun () -> "test-key") blobs 1024 None stream usage

let internal liveCfg () : ModelConfig option =
    if String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable "GALATEA_E2E_LLM") then
        None
    else
        let path =
            match Environment.GetEnvironmentVariable "GALATEA_E2E_CONFIG" with
            | null
            | "" -> Path.Combine(Directory.GetCurrentDirectory(), "galatea.config.json")
            | p -> p

        if not (File.Exists path) then
            failwithf "LIVE e2e config not found: %s" path
        else
            let cfg = Config.load path
            let resolved = ModelAdapter.resolve cfg

            if resolved.canUseProvider then
                Some resolved.effectiveCfg
            else
                failwithf
                    "LIVE e2e config resolved to the stub: active=%s kind=%A keyed=%b contextTarget=%A maxTokens=%A"
                    cfg.active
                    resolved.activeKindName
                    resolved.keyed
                    resolved.contextTarget
                    resolved.effMaxTokens

let internal liveHarness cfg toolAccess skills =
    mkHarnessF (fun blobs stream usage -> ModelAdapter.fromConfig blobs stream usage cfg) toolAccess skills
// Honest skip: report the live tests as Ignored (Expecto's skiptest), not a silent pass, when not opted in.
let internal noteSkipped () =
    skiptest "LIVE e2e — set GALATEA_E2E_LLM=1 + GALATEA_E2E_CONFIG=<abs path> with the provider key env var set"

let rec internal findUp (start: string) (marker: string) : string option =
    if String.IsNullOrEmpty start then
        None
    elif File.Exists(Path.Combine(start, marker)) then
        Some start
    else
        let parent = Path.GetDirectoryName start

        if isNull parent || parent = start then
            None
        else
            findUp parent marker

// The built server DLL (the slnx builds it alongside the suite). None → not built → the test skips honestly.
let internal claudeServerDll () : string option =
    findUp (AppContext.BaseDirectory) "galatea.slnx"
    |> Option.bind (fun root ->
        // search ONLY the bin/ output, and skip ref assemblies (obj/.../ref|refint) — a reference assembly is
        // metadata-only and `dotnet` can't run it, which would silently hang the handshake.
        let bin = Path.Combine(root, "mcp", "Galatea.Mcp.ClaudeCode", "bin")

        if Directory.Exists bin then
            Directory.GetFiles(bin, "Galatea.Mcp.ClaudeCode.dll", SearchOption.AllDirectories)
            |> Array.filter (fun p ->
                let s = p.Replace('\\', '/') in not (s.Contains "/ref/") && not (s.Contains "/refint/"))
            |> Array.tryHead
        else
            None)

// A fake `claude` (created once): emits a `--output-format json` result object so the e2e is deterministic and spends
// no real quota. echoes the prompt, threads --resume, and fails (is_error + exit 1) on the prompt "FAIL". Unix-only.
let internal fakeClaude =
    lazy
        (let path = Path.Combine(tmp (), "fake-claude.sh")

         File.WriteAllText(
             path,
             """#!/usr/bin/env bash
prompt="${@: -1}"
resume=""; prev=""
for a in "$@"; do [ "$prev" = "--resume" ] && resume="$a"; prev="$a"; done
if [ "$prompt" = "FAIL" ]; then printf '{"type":"result","is_error":true,"result":"simulated failure","session_id":"S-FAIL"}\n'; exit 1; fi
sid="S-NEW"; note=""
[ -n "$resume" ] && { sid="$resume"; note=" (resumed)"; }
printf '{"type":"result","is_error":false,"result":"echo:%s%s","session_id":"%s"}\n' "$prompt" "$note" "$sid"
"""
         )

         File.SetUnixFileMode(
             path,
             UnixFileMode.UserRead
             ||| UnixFileMode.UserWrite
             ||| UnixFileMode.UserExecute
             ||| UnixFileMode.GroupRead
             ||| UnixFileMode.OtherRead
         )

         path)

// Mount the built claude server subprocess through the real MCP client (prefix "cc"). fakeBin → the deterministic
// fake claude; None → the real `claude`. ROOT-CAUSE TIMEOUT FIX: the server's own per-call bound
// (GALATEA_CLAUDE_TIMEOUT_SECONDS) is set STRICTLY BELOW the client's patience (callTimeoutSec), so the server always
// returns a result — a success, or an honest "timed out" isError — BEFORE the client would evict the call. The earlier
// 120s error was exactly a client eviction firing while the server was still working (client 120s < server 600s).
let internal mountClaude (fakeBin: string option) (callTimeoutSec: float) : (Mcp.Entry list * Mcp.Client) option =
    match claudeServerDll () with
    | None -> None
    | Some dll ->
        Environment.SetEnvironmentVariable(
            "GALATEA_CLAUDE_BIN",
            (match fakeBin with
             | Some p -> p
             | None -> null)
        )

        Environment.SetEnvironmentVariable("GALATEA_CLAUDE_TIMEOUT_SECONDS", string (max 30 (int callTimeoutSec - 60)))

        (Mcp.mount
            (FileBlobStore.create (tmp ()))
            "cc"
            (TimeSpan.FromSeconds 60.0)
            (TimeSpan.FromSeconds callTimeoutSec)
            (Mcp.stdioTransport "dotnet" [ dll ]))
            .Result

// Mount the Codex CLI's OWN MCP server (`codex mcp-server`, prefix "cx"). None if codex isn't installed / handshake fails.
let internal mountCodex (callTimeoutSec: float) : (Mcp.Entry list * Mcp.Client) option =
    (Mcp.mount
        (FileBlobStore.create (tmp ()))
        "cx"
        (TimeSpan.FromSeconds 60.0)
        (TimeSpan.FromSeconds callTimeoutSec)
        (Mcp.stdioTransport "codex" [ "mcp-server" ]))
        .Result

let internal agentsOptIn () =
    Environment.GetEnvironmentVariable "GALATEA_E2E_AGENTS" = "1"

// Clear the process-global env vars mountClaude sets, so they don't outlive a test (the claude/codex tests are
// sequenced, so this is hygiene rather than a correctness requirement).
let internal clearClaudeEnv () =
    Environment.SetEnvironmentVariable("GALATEA_CLAUDE_BIN", null)
    Environment.SetEnvironmentVariable("GALATEA_CLAUDE_TIMEOUT_SECONDS", null)

let internal rx (pat: string) (s: string) : string option =
    let m = System.Text.RegularExpressions.Regex.Match(s, pat)
    if m.Success then Some m.Groups.[1].Value else None

let internal toolNames (entries: Mcp.Entry list) =
    (ToolRegistry.create (Map.ofList entries)).catalog().tools
    |> List.map (fun s -> s.tool)

let internal callText (entries: Mcp.Entry list) (tool: string) (argsJson: string) : string =
    match
        ((ToolRegistry.create (Map.ofList entries)).call
            { tool = ToolName tool
              args = Args argsJson })
            .Result
    with
    | Returned ps -> Format.partsText ps
    | Refused e -> "REFUSED: " + e
