module Galatea.App.ProviderAdapterTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= ModelAdapter: native decoding (response → Reply) =================
// (Chat/Anthropic are parsed by the streaming assemblers — see the fake-SSE e2e; extractResponses is covered below.)

// ================= ModelAdapter: native multi-message rendering + tool defs + auth =================

let private blobsTmp () = FileBlobStore.create (tmpDir ())
let private userMessage who text : Message = { role = User(Sender who); content = [ Text text ]; reasoning = None }

let ``renderSystem renders the framed system verbatim`` () =
    let p: Prompt =
        { system = [ Text "My constitution — the given I woke into:\nI am free.\n\n" ]
          recent = []; catalog = { tools = [] } }
    Expect.stringContains (ModelAdapter.renderSystem p) ("I am free.") "should contain" // the framed standing frame, verbatim into the system field

let ``openAiMessages lays out native multi-message and pairs a ToolCall to its ToolResult by the shell's ToolCallId`` () =
    let recent =
        [ userMessage "ada" "look it up"
          { role = Agent; content = [ Text "ok"; ToolCall(ToolCallId(0, 7), ToolName "search", Args "{\"q\":\"cats\"}") ]; reasoning = None }
          { role = Tool; content = [ ToolResult(ToolCallId(0, 7), ToolName "search", Returned [ Text "a cat" ]) ]; reasoning = None } ]
    let body = ModelAdapter.openAiBody "m" "sys" ((ModelAdapter.openAiMessages (blobsTmp ()) recent).Result) (ModelAdapter.openAiTools { tools = [] }) (Some 1024)
    Expect.stringContains (body) ("\"role\":\"system\"") "should contain"    // the frame rides a system message
    Expect.stringContains (body) ("\"role\":\"assistant\"") "should contain"
    Expect.stringContains (body) ("\"role\":\"tool\"") "should contain"
    // the SAME ToolCallId pairs the assistant tool_call (id) and the tool result (tool_call_id) — a 1:1 native round-trip
    Expect.equal (body.Split("call_0_7").Length - 1) (2) "the ToolCallId appears on both the tool_call and its tool result"

let ``anthropicMessages renders the frame as the system field and pairs tool_use to tool_result by ToolCallId`` () =
    let recent =
        [ userMessage "ada" "look it up"
          { role = Agent; content = [ Text "ok"; ToolCall(ToolCallId(0, 7), ToolName "search", Args "{}") ]; reasoning = None }
          { role = Tool; content = [ ToolResult(ToolCallId(0, 7), ToolName "search", Returned [ Text "a cat" ]) ]; reasoning = None } ]
    let body = ModelAdapter.anthropicBody "m" "the frame" ((ModelAdapter.anthropicMessages (blobsTmp ()) "m" recent).Result) (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.stringContains (body) ("\"system\":\"the frame\"") "should contain"
    Expect.stringContains (body) ("tool_use") "should contain"
    Expect.stringContains (body) ("tool_result") "should contain"
    Expect.equal (body.Split("call_0_7").Length - 1) (2) "tool_use id and tool_result tool_use_id share the ToolCallId"

let ``native tool definitions render every catalog tool (incl. built-in tools); tools omitted when empty`` () =
    let blobs = blobsTmp ()
    // the built-in tools are plain catalog tools now (no adapter-side injection) — they render natively iff present
    let catalog =
        { tools =
            [ { tool = ToolName "recall"; description = "read this instance's ledger"; schema = None }
              { tool = ToolName "remember"; description = "append a memory"; schema = None }
              { tool = ToolName "wake"; description = "schedule next wake"; schema = None } ] }
    let msgs = (ModelAdapter.openAiMessages blobs [ userMessage "x" "hi" ]).Result
    let oa = ModelAdapter.openAiBody "m" "sys" msgs (ModelAdapter.openAiTools catalog) (Some 1024)
    Expect.stringContains (oa) ("\"role\":\"system\"") "should contain"
    for n in [ "recall"; "remember"; "wake" ] do Expect.stringContains (oa) (n) ("native tool " + n)
    Expect.isFalse ((oa).Contains "response_format") "no json-mode — native tool-calling replaces the JSON wire"
    // an empty catalog → no tools field at all (e.g. an instance with no external tools)
    Expect.isFalse ((ModelAdapter.openAiBody "m" "sys" msgs (ModelAdapter.openAiTools { tools = [] }) (Some 1024)).Contains "\"tools\"") "should not contain"
    // Anthropic: native tool defs carry input_schema; tools omitted when empty
    let an = ModelAdapter.anthropicBody "m" "sys" ((ModelAdapter.anthropicMessages blobs "m" [ userMessage "x" "hi" ]).Result) (ModelAdapter.anthropicTools catalog) 1024 false None
    Expect.stringContains (an) ("input_schema") "should contain"
    Expect.stringContains (an) ("remember") "should contain"
    Expect.isFalse ((ModelAdapter.anthropicBody "m" "sys" [] (ModelAdapter.anthropicTools { tools = [] }) 1024 false None).Contains "\"tools\"") "should not contain"

let ``a tool's advertised parameter schema is rendered on the wire (Some), else accept-any (None) — all three dialects`` () =
    // a tool carrying a real JSON Schema (e.g. an MCP server's inputSchema) must reach the model verbatim, not anyObj.
    let withSchema = { tool = ToolName "lookup"; description = "look up an item"; schema = Some """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""" }
    let noSchema = { tool = ToolName "ping"; description = "no params"; schema = None }
    let cat = { tools = [ withSchema; noSchema ] }
    // Some → the real schema's properties/required ride the request; None → the accept-any fallback (additionalProperties)
    for body in [ ModelAdapter.anthropicBody "m" "sys" [] (ModelAdapter.anthropicTools cat) 1024 false None
                  ModelAdapter.openAiBody "m" "sys" [] (ModelAdapter.openAiTools cat) None
                  ModelAdapter.responsesBody "m" "sys" [] (ModelAdapter.responsesTools cat) None None ] do
        Expect.stringContains (body) ("\"required\":[\"id\"]") "the advertised schema reaches the wire verbatim"
        Expect.stringContains (body) ("\"properties\"") "schema properties present"
        Expect.stringContains (body) ("additionalProperties") "the None tool falls back to accept-any"

let ``every built-in tool advertises a well-formed JSON Schema that reaches the wire (no silent accept-any fallback)`` () =
    let store = tmpDir ()
    let work = tmpDir ()
    let toolAccess: ToolAccessConfig list =
        [ { kind = "fs"; reads = [ work ]; writes = [ work ]; timeoutSec = 10.0; command = ""; commandArgs = []; url = ""; prefix = ""; unconfined = false; shell = ""; shellArgs = [] }
          { kind = "run"; reads = [ work ]; writes = [ work ]; timeoutSec = 10.0; command = ""; commandArgs = []; url = ""; prefix = ""; unconfined = true; shell = ""; shellArgs = [] } ]
    let externalTools, _ = ExternalTools.provision store (blobsTmp ()) toolAccess
    let mem: Memory = { remember = (fun _ -> Task.FromResult()); readAll = (fun () -> Task.FromResult []) }
    let tools = BuiltinTools.registry mem clock ignore (Some(fun () -> Returned [ Text "ok" ])) None externalTools
    let catalog = { tools = (tools.catalog ()).tools @ [ Skills.schema; Spawn.schema ] }
    // every advertised schema must be VALID JSON: a typo would be silently swallowed by schemaObj's anyObj fallback,
    // dropping the typed args with no build or parse error to flag it.
    for s in catalog.tools do
        match s.schema with
        | Some j ->
            let (ToolName n) = s.tool
            use d = System.Text.Json.JsonDocument.Parse j
            Expect.equal (d.RootElement.ValueKind) (System.Text.Json.JsonValueKind.Object) (n + ": schema is a JSON object")
        | None -> ()
    // and the real schemas reach the wire (distinctive fragments present only if they parsed + rendered, not fell back)
    let an = ModelAdapter.anthropicBody "m" "sys" [] (ModelAdapter.anthropicTools catalog) 1024 false None
    Expect.stringContains (an) ("\"required\":[\"content\"]") "remember/revise schema reached the wire"
    Expect.stringContains (an) ("\"seconds\"") "wake schema reached the wire"
    Expect.stringContains (an) ("\"path\"") "fs_* schema reached the wire"
    Expect.stringContains (an) ("\"task\"") "spawn schema reached the wire"

let ``max_tokens is owner-provisioned: OpenAI omits it when unset, sends it when set; Anthropic always sends it`` () =
    let blobs = blobsTmp ()
    let msgs = (ModelAdapter.openAiMessages blobs [ userMessage "x" "hi" ]).Result
    // OpenAI, unset → omit the field entirely (the server applies the model's own max; the runtime imposes no ceiling and
    // need not know any model's limit)
    Expect.isFalse ((ModelAdapter.openAiBody "m" "sys" msgs (ModelAdapter.openAiTools { tools = [] }) None).Contains "max_tokens") "OpenAI omits max_tokens when the owner provisioned none"
    // OpenAI, set → the owner's cap is sent
    Expect.stringContains (ModelAdapter.openAiBody "m" "sys" msgs (ModelAdapter.openAiTools { tools = [] }) (Some 4096)) ("\"max_tokens\":4096") "OpenAI sends the owner's cap when set"
    // Anthropic always sends it (the API requires it; the caller guarantees a value)
    let an = ModelAdapter.anthropicBody "m" "sys" ((ModelAdapter.anthropicMessages blobs "m" [ userMessage "x" "hi" ]).Result) (ModelAdapter.anthropicTools { tools = [] }) 4096 false None
    Expect.stringContains (an) ("\"max_tokens\":4096") "Anthropic always sends max_tokens"

let ``the Anthropic body caches the standing frame on the official host, plain string on a gateway`` () =
    let blobs = blobsTmp ()
    let msgs = (ModelAdapter.anthropicMessages blobs "m" [ userMessage "x" "hi" ]).Result
    // cacheSystem=true (the official host) → the frame is a cache_control:ephemeral content item, cached across messages
    let cached = ModelAdapter.anthropicBody "m" "the frame" msgs (ModelAdapter.anthropicTools { tools = [] }) 1024 true None
    Expect.stringContains (cached) ("cache_control") "the official host caches the standing frame"
    Expect.stringContains (cached) ("ephemeral") "should contain"
    Expect.stringContains (cached) ("the frame") "the frame text is still present"
    // cacheSystem=false (a gateway) → plain string system, no cache_control
    let plain = ModelAdapter.anthropicBody "m" "the frame" msgs (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.isFalse ((plain).Contains "cache_control") "a gateway gets the plain string system (no cache_control)"
    Expect.stringContains (plain) ("\"system\":\"the frame\"") "plain string system"

let ``the Anthropic body marks the last message with a cache breakpoint on the official host (the conversation prefix), none on a gateway`` () =
    let blobs = blobsTmp ()
    let recent = [ userMessage "ada" "first"; { role = Agent; content = [ Text "a reply" ]; reasoning = None }; userMessage "ada" "second" ]
    let msgs = (ModelAdapter.anthropicMessages blobs "m" recent).Result
    let lastContentItemHasCacheControl (body: string) =
        use d = System.Text.Json.JsonDocument.Parse body
        let lastMsg = d.RootElement.GetProperty("messages").EnumerateArray() |> Seq.last
        let lastContentItem = lastMsg.GetProperty("content").EnumerateArray() |> Seq.last
        fst (lastContentItem.TryGetProperty "cache_control")
    // official host → the LAST message's LAST content item carries cache_control (the transcript-so-far is cached) — cc's addCacheBreakpoints
    let cached = ModelAdapter.anthropicBody "m" "frame" msgs (ModelAdapter.anthropicTools { tools = [] }) 1024 true None
    Expect.isTrue (lastContentItemHasCacheControl cached) "the official host marks the conversation prefix (last message's last content item)"
    Expect.stringContains (cached) ("ada: second") "the original content survives the cache round-trip"
    // gateway → no message-level breakpoint
    let plain = ModelAdapter.anthropicBody "m" "frame" msgs (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.isFalse (lastContentItemHasCacheControl plain) "a gateway gets no message cache breakpoint"

let ``the Anthropic body enables the adaptive thinking field and effort only when reasoningEffort is set (current Claude shape, no budget_tokens)`` () =
    let blobs = blobsTmp ()
    let msgs = (ModelAdapter.anthropicMessages blobs "m" [ userMessage "x" "hi" ]).Result
    // set → thinking:{type:adaptive, display:summarized} + output_config:{effort}; the owner's effort is sent
    let on = ModelAdapter.anthropicBody "m" "sys" msgs (ModelAdapter.anthropicTools { tools = [] }) 2048 false (Some "high")
    Expect.stringContains (on) ("\"adaptive\"") "reasoningEffort set → adaptive thinking field enabled"
    Expect.stringContains (on) ("\"effort\":\"high\"") "the owner's effort is sent in output_config"
    Expect.stringContains (on) ("\"summarized\"") "display:summarized so the reasoning summary is recallable"
    // the fixed-budget format is gone (it 400s on Opus 4.7+/Fable 5)
    Expect.isFalse ((on).Contains "budget_tokens") "no budget_tokens field"
    Expect.isFalse ((on).Contains "enabled") "no legacy thinking type:enabled"
    // None → no thinking / output_config field (the runtime never guesses provider reasoning support)
    let off = ModelAdapter.anthropicBody "m" "sys" msgs (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.isFalse ((off).Contains "\"thinking\"") "reasoningEffort None → no thinking field"
    Expect.isFalse ((off).Contains "output_config") "reasoningEffort None → no output_config field"

let ``Anthropic merges a tool-result message adjacent to a user message into one user message (no consecutive same-role)`` () =
    let blobs = blobsTmp ()
    // a Tool result message immediately followed by a User input (reachable when a model call returned empty, then a new
    // message arrived). Both render to wire role "user"; Anthropic rejects two consecutive user messages, so they merge.
    let recent =
        [ userMessage "ada" "look"
          { role = Agent; content = [ ToolCall(ToolCallId(0, 1), ToolName "search", Args "{}") ]; reasoning = None }
          { role = Tool; content = [ ToolResult(ToolCallId(0, 1), ToolName "search", Returned [ Text "a cat" ]) ]; reasoning = None }
          userMessage "ada" "and now?" ]
    let msgs = (ModelAdapter.anthropicMessages blobs "m" recent).Result
    let roles = msgs |> List.map (fun m -> if (Json.serialize m).Contains "\"role\":\"assistant\"" then "a" else "u")
    Expect.isFalse (List.pairwise roles |> List.exists (fun (x, y) -> x = "u" && y = "u")) "no two consecutive user-role messages on the wire"
    let body = Json.serialize (List.toArray msgs)
    Expect.stringContains (body) ("tool_result") "the tool result is preserved (leads the merged user message)"
    Expect.stringContains (body) ("and now?") "the following user text is preserved in the same message"

let ``the OpenAI body carries a stable prompt_cache_key derived from the standing frame`` () =
    let blobs = blobsTmp ()
    let msgs = (ModelAdapter.openAiMessages blobs [ userMessage "x" "hi" ]).Result
    // extract the prompt_cache_key VALUE (whole-body equality would be satisfied by the system message alone, which
    // embeds the frame — so it would not isolate the key; parse it out and compare the key itself)
    let keyOf (frame: string) =
        let body = ModelAdapter.openAiBody "m" frame msgs (ModelAdapter.openAiTools { tools = [] }) None
        use doc = System.Text.Json.JsonDocument.Parse body
        doc.RootElement.GetProperty("prompt_cache_key").GetString()
    Expect.equal (keyOf "frame A") (keyOf "frame A") "the same frame yields the same cache key (stable across messages)"
    Expect.notEqual (keyOf "frame A") (keyOf "frame B") "a different frame yields a different cache key (derived from the frame)"

let ``a tool result image renders natively to Anthropic and keeps a hashed handle in every dialect`` () =
    let blobs = blobsTmp ()
    let bytes = [| 1uy; 2uy; 3uy |]
    let b = (blobs.put "image/png" bytes).Result
    let recent =
        [ userMessage "ada" "look"
          { role = Agent; content = [ ToolCall(ToolCallId(0, 1), ToolName "pic", Args "{}") ]; reasoning = None }
          { role = Tool; content = [ ToolResult(ToolCallId(0, 1), ToolName "pic", Returned [ Text "here:"; Image b ]) ]; reasoning = None } ]
    // Anthropic: the tool_result content is a block array with a NATIVE image block (base64 bytes), not a flat text marker
    let an = ModelAdapter.anthropicBody "m" "sys" ((ModelAdapter.anthropicMessages blobs "m" recent).Result) (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.stringContains (an) ("\"type\":\"image\"") "the tool-result image is sent as a native Anthropic image block"
    Expect.stringContains (an) (Convert.ToBase64String bytes) "...with the actual bytes (the model can see the image)"
    Expect.stringContains (an) (sprintf "[image %s image/png]" b.hash) "Anthropic also keeps the copyable handle so the model can remember the image later"
    // OpenAI: tool content is a string, but the image marker carries the FULL hash (recallable), not just the media type
    let oa = ModelAdapter.openAiBody "m" "sys" ((ModelAdapter.openAiMessages blobs recent).Result) (ModelAdapter.openAiTools { tools = [] }) None
    Expect.stringContains (oa) (sprintf "[image %s image/png]" b.hash) "OpenAI tool content keeps a hashed handle (the wire can't carry the image natively)"

let ``an orphaned tool result (its ToolCall trimmed out of the window) is dropped — no dangling pair on the wire`` () =
    // a window that opens with a ToolResult whose ToolCall fell outside it (the eventWindow / char-trim boundary case). Both
    // providers' official APIs reject a dangling tool_result; like cc/codex, the orphan is dropped (recall keeps it).
    let blobs = blobsTmp ()
    let recent =
        [ { role = Tool; content = [ ToolResult(ToolCallId(0, 99), ToolName "search", Returned [ Text "ORPHANED-RESULT" ]) ]; reasoning = None }
          userMessage "ada" "continue" ]
    let oa = ModelAdapter.openAiBody "m" "sys" ((ModelAdapter.openAiMessages blobs recent).Result) (ModelAdapter.openAiTools { tools = [] }) (Some 1024)
    Expect.isFalse ((oa).Contains "\"role\":\"tool\"") "the orphan must not render as a tool message (no tool_call_id to pair)"
    Expect.isFalse ((oa).Contains "ORPHANED-RESULT") "the dangling result is dropped from the wire (recall keeps the verbatim)"
    Expect.stringContains (oa) ("ada: continue") "and the request is still valid — the surviving user message is sent"
    let an = ModelAdapter.anthropicBody "m" "sys" ((ModelAdapter.anthropicMessages blobs "m" recent).Result) (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.isFalse ((an).Contains "tool_result") "the orphan must not render as a tool_result block"
    Expect.isFalse ((an).Contains "ORPHANED-RESULT") "dropped"

let ``an orphaned tool call (its ToolResult outside the window) keeps the call and gets a synthetic result, completing the pair`` () =
    let blobs = blobsTmp ()
    // an assistant tool_use whose ToolResult is not in the window — both providers reject an unanswered tool_use, so a
    // synthetic error result is appended (cc/codex), preserving the model's action.
    let recent = [ userMessage "ada" "go"; { role = Agent; content = [ ToolCall(ToolCallId(0, 5), ToolName "search", Args "{}") ]; reasoning = None } ]
    let an = ModelAdapter.anthropicBody "m" "sys" ((ModelAdapter.anthropicMessages blobs "m" recent).Result) (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.stringContains (an) ("tool_use") "the model's tool_use is kept (its action is preserved)"
    Expect.stringContains (an) ("tool_result") "and a synthetic result completes the pair (no unanswered tool_use)"
    Expect.equal (an.Split("call_0_5").Length - 1) (2) "the tool_use and its synthetic tool_result share the ToolCallId"

let ``anthropic reasoning is replayed only to the same model and credential`` () =
    let blobs = blobsTmp ()
    let baseUrl = "https://api.anthropic.com"
    let binding = ModelAdapter.reasoningBinding "anthropic" "m" baseUrl "k1"
    // an assistant tool-use message carrying its binding-enveloped Anthropic thinking block (with a signature)
    let asst: Message =
        { role = Agent
          content = [ ToolCall(ToolCallId(0, 7), ToolName "search", Args "{}") ]
          reasoning = Some(sprintf """{"id":%s,"entries":[{"type":"thinking","thinking":"deep","signature":"SIG123"}]}""" (System.Text.Json.JsonSerializer.Serialize binding)) }
    let recent = [ userMessage "ada" "look"; asst; { role = Tool; content = [ ToolResult(ToolCallId(0, 7), ToolName "search", Returned [ Text "ok" ]) ]; reasoning = None } ]
    let bodyFor b = ModelAdapter.anthropicBody "m" "sys" ((ModelAdapter.anthropicMessages blobs b recent).Result) (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    // same model + same credential → the Anthropic thinking block (signature included) is replayed verbatim
    Expect.stringContains (bodyFor binding) ("SIG123") "reasoning is replayed to the same model and credential"
    // a model change → a different binding → the signature would not validate, so it is dropped
    Expect.isFalse ((bodyFor (ModelAdapter.reasoningBinding "anthropic" "other" baseUrl "k1")).Contains "SIG123") "a different model must drop the model-bound thinking block"
    // a credential change (same model, rotated key) → a different binding → dropped
    Expect.isFalse ((bodyFor (ModelAdapter.reasoningBinding "anthropic" "m" baseUrl "k2")).Contains "SIG123") "a credential change must drop the credential-bound thinking block"

let ``a window beginning on an assistant message is sent as-is (current models accept it); only an emptied window is anchored`` () =
    let blobs = blobsTmp ()
    // A long-conversation window whose oldest kept message is an assistant reply. Anthropic (Opus 4.8 / Sonnet 4.6 /
    // Haiku 4.5) and OpenAI all accept an assistant-first request, and the docs allow "multiple user and assistant
    // messages" — so NO leading-user anchor is prepended; the request opens on the assistant message verbatim. The only
    // role constraint is the FINAL message (the 4.6+ family dropped assistant prefill), which the loop guarantees by
    // only calling the model when the newest message is a user input or tool-result.
    let recent = [ { role = Agent; content = [ Text "earlier reply" ]; reasoning = None }; userMessage "ada" "and now?" ]
    let an = (ModelAdapter.anthropicMessages blobs "m" recent).Result
    match an with
    | first :: _ -> Expect.stringContains (Json.serialize first) ("\"role\":\"assistant\"") "an assistant-first window opens on the assistant message — no spurious anchor"
    | [] -> failwith "expected at least one message"
    let oa = (ModelAdapter.openAiMessages blobs recent).Result
    match oa with
    | first :: _ -> Expect.stringContains (Json.serialize first) ("\"role\":\"assistant\"") "OpenAI likewise accepts an assistant-first request"
    | [] -> failwith "expected at least one message"
    // repairPairs CAN drop the whole window to empty (here a lone orphaned tool-result, whose ToolCall is outside the
    // window). The providers reject an empty messages array, so ensureNonEmpty guarantees at least one user message.
    let orphan = [ { role = Tool; content = [ ToolResult(ToolCallId(0, 9), ToolName "search", Returned [ Text "x" ]) ]; reasoning = None } ]
    let anchored = (ModelAdapter.anthropicMessages blobs "m" orphan).Result
    Expect.isNonEmpty anchored "an emptied window is anchored to a non-empty payload"
    Expect.stringContains (Json.serialize (List.head anchored)) ("\"role\":\"user\"") "the anchor is a neutral user message"

let ``a user message carries its sender (the API has no sender field), and consecutive senders merge into one message`` () =
    let blobs = blobsTmp ()
    // two inputs from different people, journaled back-to-back (one arrived while a model call was in flight)
    let recent = [ userMessage "ada" "hi"; userMessage "bo" "me too" ]
    let msgs = (ModelAdapter.openAiMessages blobs recent).Result
    // attribution is preserved as a chat-style prefix...
    let body = Json.serialize (List.toArray msgs)
    Expect.stringContains (body) ("ada: hi") "the sender is folded into the user text (the wire has no sender field)"
    Expect.stringContains (body) ("bo: me too") "should contain"
    // ...and the two same-role user messages coalesce into a single user message (no consecutive-user-role on the wire)
    Expect.equal (List.length msgs) (1) "consecutive user messages merge into one user message"

let ``an empty assistant reply does not render an empty content array (Anthropic rejects content:[])`` () =
    let blobs = blobsTmp ()
    // an empty model reply (no text, no calls) landed in the tail; a later model call must still produce a valid Anthropic body
    let recent = [ userMessage "ada" "hi"; { role = Agent; content = []; reasoning = None }; userMessage "ada" "still there?" ]
    let body = ModelAdapter.anthropicBody "m" "sys" ((ModelAdapter.anthropicMessages blobs "m" recent).Result) (ModelAdapter.anthropicTools { tools = [] }) 1024 false None
    Expect.isFalse ((body).Contains "\"content\":[]") "an empty assistant message must be dropped, never rendered as content:[]"

let ``input images carry a copyable handle marker into the native request (so the model can remember them)`` () =
    let blobs = blobsTmp ()
    let b = (blobs.put "image/png" [| 1uy; 2uy |]).Result
    let recent = [ { role = User(Sender "ada"); content = [ Text "see this"; Image b ]; reasoning = None } ]
    let oa = ModelAdapter.openAiBody "m" "" ((ModelAdapter.openAiMessages blobs recent).Result) (ModelAdapter.openAiTools { tools = [] }) (Some 1024)
    Expect.stringContains (oa) (sprintf "[image %s image/png]" b.hash) "the self-describing handle (full hash) lets the model reference the image in a remember"
    Expect.stringContains (oa) ("data:image/png;base64") "and the native image block is still sent alongside the handle"

let ``the remember tool keeps an input image via its handle (multimodal authoring)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    let hash = String.replicate 64 "a"
    // the handle the adapter showed: "<hash> <mediaType>" (brackets / "image " prefix tolerated)
    memoryTool mem ignore "remember" (sprintf """{"content":"the red bicycle","images":["%s image/png"]}""" hash) |> ignore
    memoryTool mem ignore "remember" """{"content":"not an image","images":["deadbeef image/png","../secret image/png"]}""" |> ignore
    let items = (mem.readAll ()).Result
    let item = items |> List.find (fun i -> Format.partsText i.content |> fun text -> text.Contains "red bicycle")
    let invalid = items |> List.find (fun i -> Format.partsText i.content = "not an image")
    Expect.equal (item.content) ([ Text "the red bicycle"; Image { hash = hash; mediaType = "image/png" } ]) "a valid content-addressed handle is kept"
    Expect.equal (invalid.content) ([ Text "not an image" ]) "invalid image handles are ignored rather than becoming blob refs"

let ``anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both`` () =
    let keysOf url = ModelAdapter.anthropicAuth url "SECRET" |> List.map fst |> Set.ofList
    let official = keysOf "https://api.anthropic.com"
    Expect.contains (official) ("x-api-key") "should contain"
    Expect.isFalse ((official).Contains("Authorization")) "should not contain"
    let gateway = keysOf "https://ark.cn-beijing.volces.com/api/v3"
    Expect.contains (gateway) ("Authorization") "should contain"
    Expect.isFalse ((gateway).Contains("x-api-key")) "should not contain"
    Expect.contains (official) ("anthropic-version") "should contain"

let ``stub model echoes honestly and never pretends to be a provider`` () =
    let p: Prompt = { system = []; recent = [ userMessage "ada" "hello" ]; catalog = { tools = [] } }
    let r = (ModelAdapter.stub.respond p System.Threading.CancellationToken.None).Result
    Expect.stringContains (r.text) ("hello") "should contain" // echoes the last inbound message
    Expect.stringContains (r.text) ("stub") "should contain"  // ...and flags it is the stub, honestly
    Expect.isEmpty (r.toolCalls) "should be empty"
    Expect.equal (r.reasoning) (None) "should be equal"

let ``fromConfig falls back to the stub when the active provider has no key`` () =
    let dir = tmpDir ()
    let blobs = FileBlobStore.create dir
    let cfg = Config.parse """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"m","baseUrl":"http://x/v3","keyEnv":"GALATEA_UNSET_77"}}}}"""
    let model = ModelAdapter.fromConfig blobs ignore ignore cfg
    let p: Prompt = { system = []; recent = [ userMessage "x" "hi" ]; catalog = { tools = [] } }
    Expect.stringContains ((model.respond p System.Threading.CancellationToken.None).Result.text) ("stub") "should contain"

let ``fromConfig: Anthropic without maxTokens falls to the stub (the API requires it; the runtime never guesses)`` () =
    Environment.SetEnvironmentVariable("GALATEA_ANTHRO_KEY_1", "sk-test")
    let blobs = FileBlobStore.create (tmpDir ())
    // anthropic active, key present, but no maxTokens → the API-required value is absent → stub, exactly like a missing key
    let cfg = Config.parse """{"model":{"active":"anthropic","providers":{"anthropic":{"kind":"anthropic","model":"m","baseUrl":"http://127.0.0.1:1","keyEnv":"GALATEA_ANTHRO_KEY_1"}}}}"""
    let p: Prompt = { system = []; recent = [ userMessage "x" "hi" ]; catalog = { tools = [] } }
    Expect.stringContains (((ModelAdapter.fromConfig blobs ignore ignore cfg).respond p System.Threading.CancellationToken.None).Result.text) ("stub") "anthropic without maxTokens → stub"
    Environment.SetEnvironmentVariable("GALATEA_ANTHRO_KEY_1", null)

// ================= ModelAdapter: OpenAI Responses API (third native dialect) =================

let ``extractResponses reads assistant text from output_text, function_call, and captures the encrypted reasoning item`` () =
    // a Responses output: a reasoning item (summary + encrypted_content + a server id), an assistant message, a function_call
    let r = ModelAdapter.extractResponses """{"output":[{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"provider reasoning summary"}],"encrypted_content":"ENC123"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hi"}]},{"type":"function_call","call_id":"call_0_1","name":"run","arguments":"{\"command\":\"ls\"}"}]}"""
    Expect.equal (r.text) ("hi") "assistant text comes from the message item's output_text part"
    Expect.equal (r.toolCalls) ([ { tool = ToolName "run"; args = Args """{"command":"ls"}""" } ]) "function_call name + arguments (a JSON string) captured verbatim"
    // the reasoning item is captured WITH encrypted_content (for replay), as a re-emittable JSON array; the server id is DROPPED
    Expect.isTrue (r.reasoning |> Option.exists (fun s -> s.Contains "ENC123")) "the encrypted_content is captured for replay"
    Expect.isTrue (r.reasoning |> Option.exists (fun s -> s.Contains "provider reasoning summary")) "the summary is preserved within the reasoning item"
    Expect.isFalse (r.reasoning |> Option.exists (fun s -> s.Contains "rs_1")) "the server item id is dropped (a store:false continuation has no persisted item)"
    // a reasoning item WITHOUT encrypted_content (reasoning not enabled) is not captured — nothing to replay
    let rNoEnc = ModelAdapter.extractResponses """{"output":[{"type":"reasoning","summary":[{"type":"summary_text","text":"x"}]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hi"}]}]}"""
    Expect.equal (rNoEnc.reasoning) (None) "no encrypted_content → nothing to replay → None"
    // only a tool call: no message, no reasoning
    let r2 = ModelAdapter.extractResponses """{"output":[{"type":"function_call","call_id":"call_0_2","name":"run","arguments":"{}"}]}"""
    Expect.equal (r2.text) ("") "no message item → no text"
    Expect.equal (r2.toolCalls |> List.map (fun c -> let (ToolName n) = c.tool in n)) ([ "run" ]) "should be equal"
    Expect.equal (r2.reasoning) (None) "no reasoning item → None"
    let r3 = ModelAdapter.extractResponses """{"output":[]}"""
    Expect.equal ((r3.text, r3.toolCalls)) (("", [])) "should be equal"

let ``responsesInput lays out flat sibling items and pairs a function_call to its output by the shell's ToolCallId`` () =
    let recent =
        [ userMessage "ada" "look it up"
          { role = Agent; content = [ Text "ok"; ToolCall(ToolCallId(0, 7), ToolName "search", Args "{\"q\":\"cats\"}") ]; reasoning = None }
          { role = Tool; content = [ ToolResult(ToolCallId(0, 7), ToolName "search", Returned [ Text "a cat" ]) ]; reasoning = None } ]
    let body = ModelAdapter.responsesBody "m" "sys" ((ModelAdapter.responsesInput (blobsTmp ()) "m" recent).Result) (ModelAdapter.responsesTools { tools = [] }) (Some 1024) None
    // the system prompt rides the top-level `instructions`, NOT a message
    Expect.stringContains (body) ("\"instructions\":\"sys\"") "the frame is the top-level instructions string"
    Expect.isFalse ((body).Contains "\"role\":\"system\"") "no system message — Responses uses instructions"
    // flat sibling items: an assistant output_text message, a function_call, a function_call_output
    Expect.stringContains (body) ("\"type\":\"function_call\"") "the tool call is a flat function_call item"
    Expect.stringContains (body) ("\"type\":\"function_call_output\"") "the result is a flat function_call_output item"
    Expect.stringContains (body) ("output_text") "the assistant's words ride an output_text part"
    Expect.stringContains (body) ("input_text") "the user's words ride an input_text part"
    // the SAME ToolCallId pairs the function_call and its function_call_output (call_id on both)
    Expect.equal (body.Split("call_0_7").Length - 1) (2) "the ToolCallId pairs the function_call and its function_call_output"
    // stateless: store=false (full history is replayed each message, never chained by previous_response_id)
    Expect.stringContains (body) ("\"store\":false") "Responses is sent stateless (store:false)"

let ``the Responses body: flat tool defs (omitted when empty), owner-provisioned max_output_tokens, instructions omitted when empty, stable cache key`` () =
    let blobs = blobsTmp ()
    let input = (ModelAdapter.responsesInput blobs "m" [ userMessage "x" "hi" ]).Result
    let catalog = { tools = [ { tool = ToolName "recall"; description = "read this instance's ledger"; schema = None } ] }
    let withTools = ModelAdapter.responsesBody "m" "sys" input (ModelAdapter.responsesTools catalog) (Some 1024) None
    Expect.stringContains (withTools) ("\"tool_choice\":\"auto\"") "tools present → tool_choice auto"
    Expect.stringContains (withTools) ("recall") "the catalog tool is declared"
    Expect.isFalse ((withTools).Contains "\"function\":{") "Responses declares tools FLAT (name at top level), not nested under a function object"
    // empty catalog → no tools field at all (an instance with no external tools)
    Expect.isFalse ((ModelAdapter.responsesBody "m" "sys" input (ModelAdapter.responsesTools { tools = [] }) (Some 1024) None).Contains "\"tools\"") "tools omitted when empty"
    // max_output_tokens: omitted when None (the server's own max), sent when set
    Expect.isFalse ((ModelAdapter.responsesBody "m" "sys" input (ModelAdapter.responsesTools { tools = [] }) None None).Contains "max_output_tokens") "Responses omits max_output_tokens when the owner provisioned none"
    Expect.stringContains (ModelAdapter.responsesBody "m" "sys" input (ModelAdapter.responsesTools { tools = [] }) (Some 4096) None) ("\"max_output_tokens\":4096") "sends the owner's cap when set"
    // instructions omitted when the frame is empty (no empty top-level field)
    Expect.isFalse ((ModelAdapter.responsesBody "m" "" input (ModelAdapter.responsesTools { tools = [] }) None None).Contains "\"instructions\"") "instructions omitted when the frame is empty"
    // a stable prompt_cache_key derived from the instructions/frame
    let keyOf (frame: string) =
        use doc = System.Text.Json.JsonDocument.Parse(ModelAdapter.responsesBody "m" frame input (ModelAdapter.responsesTools { tools = [] }) None None)
        doc.RootElement.GetProperty("prompt_cache_key").GetString()
    Expect.equal (keyOf "frame A") (keyOf "frame A") "the same frame yields the same cache key"
    Expect.notEqual (keyOf "frame A") (keyOf "frame B") "a different frame yields a different cache key"

let ``the Responses body enables reasoning (effort + encrypted_content) only when reasoningEffort is set`` () =
    let blobs = blobsTmp ()
    let input = (ModelAdapter.responsesInput blobs "m" [ userMessage "x" "hi" ]).Result
    // reasoningEffort set → reasoning.effort at that level + include asks for the encrypted reasoning (so a store:false
    // tool-use continuation can replay it, which the API requires)
    let on = ModelAdapter.responsesBody "m" "sys" input (ModelAdapter.responsesTools { tools = [] }) (Some 1024) (Some "high")
    Expect.stringContains (on) ("\"effort\":\"high\"") "reasoningEffort set → reasoning.effort at that level"
    Expect.stringContains (on) ("reasoning.encrypted_content") "...and include asks for the encrypted reasoning"
    // None → the runtime never guesses provider reasoning support: no reasoning param, no include
    let off = ModelAdapter.responsesBody "m" "sys" input (ModelAdapter.responsesTools { tools = [] }) (Some 1024) None
    Expect.isFalse ((off).Contains "\"reasoning\"") "reasoningEffort None → no reasoning param"
    Expect.isFalse ((off).Contains "encrypted_content") "...and no include"

let ``responses reasoning item is replayed only to the same model and credential`` () =
    let blobs = blobsTmp ()
    let baseUrl = "https://api.openai.com/v1"
    let binding = ModelAdapter.reasoningBinding "openai-responses" "m" baseUrl "k1"
    // an assistant tool-use message carrying its binding-enveloped reasoning item (with encrypted_content)
    let asst: Message =
        { role = Agent
          content = [ ToolCall(ToolCallId(0, 7), ToolName "search", Args "{}") ]
          reasoning = Some(sprintf """{"id":%s,"entries":[{"type":"reasoning","summary":[],"encrypted_content":"ENC777"}]}""" (System.Text.Json.JsonSerializer.Serialize binding)) }
    let recent = [ userMessage "ada" "look"; asst; { role = Tool; content = [ ToolResult(ToolCallId(0, 7), ToolName "search", Returned [ Text "ok" ]) ]; reasoning = None } ]
    let bodyFor b = ModelAdapter.responsesBody "m" "sys" ((ModelAdapter.responsesInput blobs b recent).Result) (ModelAdapter.responsesTools { tools = [] }) (Some 1024) (Some "high")
    // same model + same credential → the reasoning item (encrypted_content) is replayed, leading the message before the function_call
    Expect.stringContains (bodyFor binding) ("ENC777") "the encrypted reasoning is replayed to the same model and credential (a store:false continuation needs it)"
    // a model change → a different binding → dropped
    Expect.isFalse ((bodyFor (ModelAdapter.reasoningBinding "openai-responses" "other" baseUrl "k1")).Contains "ENC777") "a different model must drop the model-bound reasoning item"
    // a credential change (same model, rotated key) → a different binding → dropped
    Expect.isFalse ((bodyFor (ModelAdapter.reasoningBinding "openai-responses" "m" baseUrl "k2")).Contains "ENC777") "a credential change must drop the credential-bound reasoning item"

let ``reasoning is not replayed across wire dialects on a shared gateway (same model and credential)`` () =
    let blobs = blobsTmp ()
    // one gateway serving BOTH wires: same baseUrl + key + model, only the dialect differs
    let baseUrl = "https://gateway.example/v1"
    let anthropicBinding = ModelAdapter.reasoningBinding "anthropic" "m" baseUrl "k1"
    let responsesBinding = ModelAdapter.reasoningBinding "openai-responses" "m" baseUrl "k1"
    Expect.notEqual anthropicBinding responsesBinding "the binding must distinguish wire dialects, even at the same model + credential"
    // reasoning produced under the Anthropic dialect (a thinking block with a signature)
    let asst: Message =
        { role = Agent
          content = [ ToolCall(ToolCallId(0, 7), ToolName "search", Args "{}") ]
          reasoning = Some(sprintf """{"id":%s,"entries":[{"type":"thinking","thinking":"deep","signature":"SIG123"}]}""" (System.Text.Json.JsonSerializer.Serialize anthropicBinding)) }
    let recent = [ userMessage "ada" "look"; asst; { role = Tool; content = [ ToolResult(ToolCallId(0, 7), ToolName "search", Returned [ Text "ok" ]) ]; reasoning = None } ]
    // driving the OpenAI Responses dialect against the SAME model + credential: the Anthropic thinking block must NOT cross over
    let body = ModelAdapter.responsesBody "m" "sys" ((ModelAdapter.responsesInput blobs responsesBinding recent).Result) (ModelAdapter.responsesTools { tools = [] }) (Some 1024) (Some "high")
    Expect.isFalse ((body).Contains "SIG123") "an Anthropic thinking block must not be replayed into a Responses request even at the same model/credential"

let ``responsesInput carries an input image as a native input_image plus a copyable handle marker`` () =
    let blobs = blobsTmp ()
    let b = (blobs.put "image/png" [| 1uy; 2uy |]).Result
    let recent = [ { role = User(Sender "ada"); content = [ Text "see this"; Image b ]; reasoning = None } ]
    let body = ModelAdapter.responsesBody "m" "" ((ModelAdapter.responsesInput blobs "m" recent).Result) (ModelAdapter.responsesTools { tools = [] }) (Some 1024) None
    Expect.stringContains (body) ("\"type\":\"input_image\"") "the image is a native Responses input_image part"
    Expect.stringContains (body) ("data:image/png;base64") "...carrying the data URL (the bytes reach the model)"
    Expect.stringContains (body) (sprintf "[image %s image/png]" b.hash) "and a copyable handle marker (full hash) so the model can remember it"


let tests =
    testList "Galatea.App.ProviderAdapterTests" [
        testList "unit" [
            testCase "renderSystem renders the framed system verbatim" ``renderSystem renders the framed system verbatim``
            testCase "openAiMessages lays out native multi-message and pairs a ToolCall to its ToolResult by the shell's ToolCallId" ``openAiMessages lays out native multi-message and pairs a ToolCall to its ToolResult by the shell's ToolCallId``
            testCase "anthropicMessages renders the frame as the system field and pairs tool_use to tool_result by ToolCallId" ``anthropicMessages renders the frame as the system field and pairs tool_use to tool_result by ToolCallId``
            testCase "native tool definitions render every catalog tool (incl. built-in tools); tools omitted when empty" ``native tool definitions render every catalog tool (incl. built-in tools); tools omitted when empty``
            testCase "a tool's advertised parameter schema is rendered on the wire (Some), else accept-any (None) — all three dialects" ``a tool's advertised parameter schema is rendered on the wire (Some), else accept-any (None) — all three dialects``
            testCase "every built-in tool advertises a well-formed JSON Schema that reaches the wire (no silent accept-any fallback)" ``every built-in tool advertises a well-formed JSON Schema that reaches the wire (no silent accept-any fallback)``
            testCase "max_tokens is owner-provisioned: OpenAI omits it when unset, sends it when set; Anthropic always sends it" ``max_tokens is owner-provisioned: OpenAI omits it when unset, sends it when set; Anthropic always sends it``
            testCase "the Anthropic body caches the standing frame on the official host, plain string on a gateway" ``the Anthropic body caches the standing frame on the official host, plain string on a gateway``
            testCase "the Anthropic body marks the last message with a cache breakpoint on the official host (the conversation prefix), none on a gateway" ``the Anthropic body marks the last message with a cache breakpoint on the official host (the conversation prefix), none on a gateway``
            testCase "the Anthropic body enables the adaptive thinking field and effort only when reasoningEffort is set (current Claude shape, no budget_tokens)" ``the Anthropic body enables the adaptive thinking field and effort only when reasoningEffort is set (current Claude shape, no budget_tokens)``
            testCase "Anthropic merges a tool-result message adjacent to a user message into one user message (no consecutive same-role)" ``Anthropic merges a tool-result message adjacent to a user message into one user message (no consecutive same-role)``
            testCase "the OpenAI body carries a stable prompt_cache_key derived from the standing frame" ``the OpenAI body carries a stable prompt_cache_key derived from the standing frame``
            testCase "a tool result image renders natively to Anthropic and keeps a hashed handle in every dialect" ``a tool result image renders natively to Anthropic and keeps a hashed handle in every dialect``
            testCase "an orphaned tool result (its ToolCall trimmed out of the window) is dropped — no dangling pair on the wire" ``an orphaned tool result (its ToolCall trimmed out of the window) is dropped — no dangling pair on the wire``
            testCase "an orphaned tool call (its ToolResult outside the window) keeps the call and gets a synthetic result, completing the pair" ``an orphaned tool call (its ToolResult outside the window) keeps the call and gets a synthetic result, completing the pair``
            testCase "anthropic reasoning is replayed only to the same model and credential" ``anthropic reasoning is replayed only to the same model and credential``
            testCase "a window beginning on an assistant message is sent as-is (current models accept it); only an emptied window is anchored" ``a window beginning on an assistant message is sent as-is (current models accept it); only an emptied window is anchored``
            testCase "a user message carries its sender (the API has no sender field), and consecutive senders merge into one message" ``a user message carries its sender (the API has no sender field), and consecutive senders merge into one message``
            testCase "an empty assistant reply does not render an empty content array (Anthropic rejects content:[])" ``an empty assistant reply does not render an empty content array (Anthropic rejects content:[])``
            testCase "input images carry a copyable handle marker into the native request (so the model can remember them)" ``input images carry a copyable handle marker into the native request (so the model can remember them)``
            testCase "the remember tool keeps an input image via its handle (multimodal authoring)" ``the remember tool keeps an input image via its handle (multimodal authoring)``
            testCase "anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both" ``anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both``
            testCase "stub model echoes honestly and never pretends to be a provider" ``stub model echoes honestly and never pretends to be a provider``
            testCase "extractResponses reads assistant text from output_text, function_call, and captures the encrypted reasoning item" ``extractResponses reads assistant text from output_text, function_call, and captures the encrypted reasoning item``
            testCase "responsesInput lays out flat sibling items and pairs a function_call to its output by the shell's ToolCallId" ``responsesInput lays out flat sibling items and pairs a function_call to its output by the shell's ToolCallId``
            testCase "the Responses body: flat tool defs (omitted when empty), owner-provisioned max_output_tokens, instructions omitted when empty, stable cache key" ``the Responses body: flat tool defs (omitted when empty), owner-provisioned max_output_tokens, instructions omitted when empty, stable cache key``
            testCase "the Responses body enables reasoning (effort + encrypted_content) only when reasoningEffort is set" ``the Responses body enables reasoning (effort + encrypted_content) only when reasoningEffort is set``
            testCase "responses reasoning item is replayed only to the same model and credential" ``responses reasoning item is replayed only to the same model and credential``
            testCase "reasoning is not replayed across wire dialects on a shared gateway (same model and credential)" ``reasoning is not replayed across wire dialects on a shared gateway (same model and credential)``
            testCase "responsesInput carries an input image as a native input_image plus a copyable handle marker" ``responsesInput carries an input image as a native input_image plus a copyable handle marker``
        ]
        testList "integration" [
            testCase "fromConfig falls back to the stub when the active provider has no key" ``fromConfig falls back to the stub when the active provider has no key``
            testCase "fromConfig: Anthropic without maxTokens falls to the stub (the API requires it; the runtime never guesses)" ``fromConfig: Anthropic without maxTokens falls to the stub (the API requires it; the runtime never guesses)``
        ]
    ]
