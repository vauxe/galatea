module Galatea.App.ProviderAdapterTests

open Expecto

open System
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= adapters: native decoding (response → Reply) =================
// (Chat/Anthropic are parsed by the streaming assemblers — see the fake-SSE e2e; extractResponses is covered below.)

// ================= adapters: native multi-message rendering + tool defs + auth =================

let private blobsTmp () = FileBlobStore.create (tmpDir ())
let private catalog tools = ToolCatalog.create tools

let private responseText (response: ModelResponse) =
    response.parts
    |> List.choose (function
        | ModelContent(Text text) -> Some text
        | ModelContent(Referenced reference) -> Some(ContentRef.render reference)
        | ModelContent(Image _) -> None
        | ModelToolCall _ -> None)
    |> String.concat ""

let private responseCalls (response: ModelResponse) =
    response.parts
    |> List.choose (function
        | ModelContent _ -> None
        | ModelToolCall call -> Some call)

let private testCallId (sequence: int, index: int) =
    ToolCallId(SemanticSeq(int64 sequence), index)

let private testContract (name: ToolName) =
    ToolDefinition.create name "test contract" None
    |> fun definition -> definition.contract

let private presentedCall (id, name, args) =
    MessagePart.ToolCall
        { id = id
          contract = testContract name
          args = args }

let private presentedResult (id, _name, outcome) = MessagePart.ToolResult(id, outcome)

let private messageText text = MessagePart.Content(Text text)
let private messageImage image = MessagePart.Content(Image image)

let private userMessage who text : Message =
    { source = None
      role = User(Principal who)
      content = [ messageText text ]
      artifact = None }

let ``renderSystem renders the framed system verbatim`` () =
    let p: ModelFrame =
        { system = [ Text "My constitution — the given I woke into:\nI am free.\n\n" ]
          elision = None
          recent = []
          catalog = ToolCatalog.create []
          basedOn = SemanticSeq 0L
          frameDigest = Digest "test-frame" }

    Expect.stringContains (ModelCommon.renderSystem p) "I am free." "should contain" // the framed standing frame, verbatim into the system field

    let missing =
        { hash = String.replicate 64 "a"
          mediaType = "text/plain"
          byteLength = 1L }

    let referenced =
        { p with
            system = [ Referenced { blob = missing; preview = "preview" } ] }

    Expect.throws
        (fun () -> ModelCommon.validateFrameBlobs (blobsTmp ()) referenced |> _.Result)
        "provider admission must stop when an exact-content handle is not recallable"

let ``openAiMessages lays out native multi-message and pairs a ToolCall to its ToolResult by the shell's ToolCallId``
    ()
    =
    let recent =
        [ userMessage "ada" "look it up"
          { source = None
            role = Agent
            content =
              [ messageText "ok"
                presentedCall (testCallId (0, 7), ToolName "search", ToolArgs "{\"q\":\"cats\"}") ]
            artifact = None }
          { source = None
            role = Tool
            content = [ presentedResult (testCallId (0, 7), ToolName "search", ToolOutcome.returned [ Text "a cat" ]) ]
            artifact = None } ]

    let body =
        OpenAiChat.openAiBody
            "m"
            "sys"
            (OpenAiChat.openAiMessages (blobsTmp ()) recent).Result
            (OpenAiChat.openAiTools (ToolCatalog.create []))
            (Some 1024)
            None

    Expect.stringContains body "\"role\":\"system\"" "should contain" // the frame rides a system message
    Expect.stringContains body "\"role\":\"assistant\"" "should contain"
    Expect.stringContains body "\"role\":\"tool\"" "should contain"
    // the SAME ToolCallId pairs the assistant tool_call (id) and the tool result (tool_call_id) — a 1:1 native round-trip
    Expect.equal
        (body.Split("call_0_7").Length - 1)
        2
        "the ToolCallId appears on both the tool_call and its tool result"

let ``openAiMessages replays structured refusal and exact provider tool ids from continuation`` () =
    let callId = testCallId (0, 7)

    let recent =
        [ { source = None
            role = Agent
            content = [ messageText "declined" ]
            artifact = Some """{"role":"assistant","content":null,"refusal":"declined"}""" }
          userMessage "ada" "try a lookup"
          { source = None
            role = Agent
            content = [ presentedCall (callId, ToolName "search", ToolArgs "{\"q\":\"cats\"}") ]
            artifact =
              Some
                  """{"role":"assistant","tool_calls":[{"id":"provider_call_7","type":"function","function":{"name":"search","arguments":"{\"q\":\"cats\"}"}}]}""" }
          { source = None
            role = Tool
            content = [ presentedResult (callId, ToolName "search", ToolOutcome.returned [ Text "a cat" ]) ]
            artifact = None } ]

    let wire =
        OpenAiChat.openAiMessages (blobsTmp ()) recent |> _.Result |> Json.serialize

    Expect.stringContains wire "\"refusal\":\"declined\"" "refusal remains a refusal field"
    Expect.stringContains wire "\"content\":null" "refusal-only replay remains a valid assistant message"

    Expect.isFalse
        (wire.Contains "\"content\":\"declined\"")
        "continuation does not reattribute refusal as assistant content"

    Expect.equal
        (wire.Split("provider_call_7").Length - 1)
        2
        "the exact provider id pairs the replayed tool call and tool result"

    Expect.isFalse (wire.Contains "call_0_7") "a native continuation id is never replaced by a synthesized id"

    let divergent =
        [ { source = None
            role = Agent
            content = [ messageText "declined" ]
            artifact = Some """{"role":"assistant","content":null,"refusal":"different"}""" } ]

    Expect.throws
        (fun () -> OpenAiChat.openAiMessages (blobsTmp ()) divergent |> _.Result |> ignore)
        "a continuation artifact cannot replace accepted assistant semantics"

    let missingContent =
        [ { source = None
            role = Agent
            content = [ messageText "declined" ]
            artifact = Some """{"role":"assistant","refusal":"declined"}""" } ]

    Expect.throws
        (fun () -> OpenAiChat.openAiMessages (blobsTmp ()) missingContent |> _.Result |> ignore)
        "an assistant continuation without tool calls must carry the required content field"

let ``anthropicMessages renders the frame as the system field and pairs tool_use to tool_result by ToolCallId`` () =
    let recent =
        [ userMessage "ada" "look it up"
          { source = None
            role = Agent
            content =
              [ messageText "ok"
                presentedCall (testCallId (0, 7), ToolName "search", ToolArgs "{}") ]
            artifact = None }
          { source = None
            role = Tool
            content = [ presentedResult (testCallId (0, 7), ToolName "search", ToolOutcome.returned [ Text "a cat" ]) ]
            artifact = None } ]

    let body =
        Anthropic.anthropicBody
            "m"
            "the frame"
            (Anthropic.anthropicMessages (blobsTmp ()) recent).Result
            (Anthropic.anthropicTools (ToolCatalog.create []))
            1024
            false
            None

    Expect.stringContains body "\"system\":\"the frame\"" "should contain"
    Expect.stringContains body "tool_use" "should contain"
    Expect.stringContains body "tool_result" "should contain"
    Expect.equal (body.Split("call_0_7").Length - 1) 2 "tool_use id and tool_result tool_use_id share the ToolCallId"

let ``Anthropic marks unsuccessful tool outcomes as native tool errors`` () =
    let callId = testCallId (0, 7)

    let recent =
        [ { source = None
            role = Agent
            content = [ presentedCall (callId, ToolName "search", ToolArgs "{}") ]
            artifact = None }
          { source = None
            role = Tool
            content =
              [ presentedResult (
                    callId,
                    ToolName "search",
                    Refused
                        { code = "denied"
                          detail = "not authorized" }
                ) ]
            artifact = None } ]

    let body =
        Anthropic.anthropicMessages (blobsTmp ()) recent |> _.Result |> Json.serialize

    Expect.stringContains body "\"is_error\":true" "the provider can distinguish a failed tool from returned text"

let ``native tool definitions render every catalog tool (incl. built-in tools); tools omitted when empty`` () =
    let blobs = blobsTmp ()
    // the built-in tools are plain catalog tools now (no adapter-side injection) — they render natively iff present
    let catalog =
        ToolCatalog.create
            [ { tool = ToolName "recall"
                description = "read this instance's ledger"
                schema = None }
              { tool = ToolName "remember"
                description = "append a memory"
                schema = None }
              { tool = ToolName "wake"
                description = "schedule next wake"
                schema = None } ]

    let msgs = (OpenAiChat.openAiMessages blobs [ userMessage "x" "hi" ]).Result

    let oa =
        OpenAiChat.openAiBody "m" "sys" msgs (OpenAiChat.openAiTools catalog) (Some 1024) None

    Expect.stringContains oa "\"role\":\"system\"" "should contain"

    for n in [ "recall"; "remember"; "wake" ] do
        Expect.stringContains oa n ("native tool " + n)

    Expect.isFalse (oa.Contains "response_format") "no json-mode — native tool-calling replaces the JSON wire"
    // an empty catalog → no tools field at all (e.g. an instance with no external tools)
    Expect.isFalse
        ((OpenAiChat.openAiBody "m" "sys" msgs (OpenAiChat.openAiTools (ToolCatalog.create [])) (Some 1024) None)
            .Contains
            "\"tools\"")
        "should not contain"
    // Anthropic: native tool defs carry input_schema; tools omitted when empty
    let an =
        Anthropic.anthropicBody
            "m"
            "sys"
            (Anthropic.anthropicMessages blobs [ userMessage "x" "hi" ]).Result
            (Anthropic.anthropicTools catalog)
            1024
            false
            None

    Expect.stringContains an "input_schema" "should contain"
    Expect.stringContains an "remember" "should contain"

    Expect.isFalse
        ((Anthropic.anthropicBody "m" "sys" [] (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 false None)
            .Contains
            "\"tools\"")
        "should not contain"

let ``a tool's advertised parameter schema is rendered on the wire (Some), else accept-any (None) — all three dialects``
    ()
    =
    // a tool carrying a real JSON Schema (e.g. an MCP server's inputSchema) must reach the model verbatim, not anyObj.
    let withSchema =
        { tool = ToolName "lookup"
          description = "look up an item"
          schema = Some """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""" }

    let noSchema =
        { tool = ToolName "ping"
          description = "no params"
          schema = None }

    let cat = ToolCatalog.create [ withSchema; noSchema ]
    // Some → the real schema's properties/required ride the request; None → the accept-any fallback (additionalProperties)
    for body in
        [ Anthropic.anthropicBody "m" "sys" [] (Anthropic.anthropicTools cat) 1024 false None
          OpenAiChat.openAiBody "m" "sys" [] (OpenAiChat.openAiTools cat) None None
          OpenAiResponses.responsesBody "m" "sys" [] (OpenAiResponses.responsesTools cat) None None ] do
        Expect.stringContains body "\"required\":[\"id\"]" "the advertised schema reaches the wire verbatim"
        Expect.stringContains body "\"properties\"" "schema properties present"
        Expect.stringContains body "additionalProperties" "the None tool falls back to accept-any"

let ``provider rendering rejects malformed tool arguments and schemas before request construction`` () =
    let recentWith args =
        [ { source = None
            role = Agent
            content = [ presentedCall (testCallId (0, 7), ToolName "lookup", ToolArgs args) ]
            artifact = None }
          { source = None
            role = Tool
            content = [ presentedResult (testCallId (0, 7), ToolName "lookup", ToolOutcome.returned [ Text "done" ]) ]
            artifact = None } ]

    for args in [ "{not json"; "[]"; "{\"id\":1,\"id\":2}" ] do
        for render in
            [ fun () ->
                  Anthropic.anthropicMessages (blobsTmp ()) (recentWith args)
                  |> _.GetAwaiter().GetResult()
                  |> ignore
              fun () ->
                  OpenAiChat.openAiMessages (blobsTmp ()) (recentWith args)
                  |> _.GetAwaiter().GetResult()
                  |> ignore
              fun () ->
                  OpenAiResponses.responsesInput (blobsTmp ()) (recentWith args)
                  |> _.GetAwaiter().GetResult()
                  |> ignore ] do
            Expect.throws render "every provider must reject ambiguous or malformed tool arguments before request IO"

    for schema in
        [ "{not json"
          "[]"
          "{\"type\":\"object\",\"type\":\"array\"}"
          "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\",\"type\":\"number\"}}}" ] do
        let catalog =
            ToolCatalog.create
                [ { tool = ToolName "lookup"
                    description = "look up an item"
                    schema = Some schema } ]

        for render in
            [ fun () -> Anthropic.anthropicTools catalog |> ignore
              fun () -> OpenAiChat.openAiTools catalog |> ignore
              fun () -> OpenAiResponses.responsesTools catalog |> ignore ] do
            Expect.throws
                render
                "a present malformed schema must stop request construction instead of widening the tool contract"

let ``every built-in tool advertises a well-formed JSON Schema that reaches the wire (no silent accept-any fallback)``
    ()
    =
    let toolAccess: ToolAccessConfig list =
        [ Run
              { timeoutSec = 10.0
                shell = None
                shellArgs = [] } ]

    use processHost = new ProcessSessions.Host()
    let resolution = ExternalTools.resolve (Directory.GetCurrentDirectory()) toolAccess
    let externalTools, _ = ExternalTools.provision processHost resolution

    let mem: CuratedMemory =
        { validate = fun _ -> Task.FromResult(Ok())
          commit = fun _ _ -> Task.FromResult()
          readAll = fun () -> Task.FromResult []
          previewPinned = fun _ -> Task.FromResult [] }

    let tools =
        BuiltinTools.registry mem (Some(fun () -> ToolOutcome.returned [ Text "ok" ])) None externalTools

    let catalog = ToolCatalog.create (tools.catalog.tools @ [ Skills.schema ])
    // Every advertised schema must be valid object JSON. Provider rendering also rejects violations, but this loop
    // identifies the faulty built-in contract directly instead of waiting for request construction.
    for s in catalog.tools do
        match s.schema with
        | Some j ->
            let (ToolName n) = s.tool
            use d = System.Text.Json.JsonDocument.Parse j

            Expect.equal d.RootElement.ValueKind JsonValueKind.Object (n + ": schema is a JSON object")
        | None -> ()
    // and the real schemas reach the wire (distinctive fragments present only if they parsed + rendered, not fell back)
    let an =
        Anthropic.anthropicBody "m" "sys" [] (Anthropic.anthropicTools catalog) 1024 false None

    Expect.stringContains an "\"pin\"" "remember id/pin schema reached the wire"
    Expect.stringContains an "\"at\"" "wake schema reached the wire"
    Expect.stringContains an "\"command\"" "run schema reached the wire"

let ``max_tokens is owner-provisioned: OpenAI omits it when unset, sends it when set; Anthropic always sends it`` () =
    let blobs = blobsTmp ()
    let msgs = (OpenAiChat.openAiMessages blobs [ userMessage "x" "hi" ]).Result
    // OpenAI, unset → omit the field entirely (the server applies the model's own max; the runtime imposes no ceiling and
    // need not know any model's limit)
    Expect.isFalse
        ((OpenAiChat.openAiBody "m" "sys" msgs (OpenAiChat.openAiTools (ToolCatalog.create [])) None None).Contains
            "max_completion_tokens")
        "OpenAI omits the cap when the owner provisioned none"
    // OpenAI, set → the owner's cap is sent as max_completion_tokens (max_tokens is deprecated and rejected by
    // reasoning models)
    Expect.stringContains
        (OpenAiChat.openAiBody "m" "sys" msgs (OpenAiChat.openAiTools (ToolCatalog.create [])) (Some 4096) None)
        "\"max_completion_tokens\":4096"
        "OpenAI sends the owner's cap when set"
    // Anthropic always sends it (the API requires it; the caller guarantees a value)
    let an =
        Anthropic.anthropicBody
            "m"
            "sys"
            (Anthropic.anthropicMessages blobs [ userMessage "x" "hi" ]).Result
            (Anthropic.anthropicTools (ToolCatalog.create []))
            4096
            false
            None

    Expect.stringContains an "\"max_tokens\":4096" "Anthropic always sends max_tokens"

let ``the Anthropic body uses automatic caching on the official host and a plain request on a gateway`` () =
    let blobs = blobsTmp ()

    let msgs = (Anthropic.anthropicMessages blobs [ userMessage "x" "hi" ]).Result

    let cached =
        Anthropic.anthropicBody "m" "the frame" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 true None

    use cachedDocument = System.Text.Json.JsonDocument.Parse cached
    let cachedRoot = cachedDocument.RootElement

    Expect.equal
        (cachedRoot.GetProperty("cache_control").GetProperty("type").GetString())
        "ephemeral"
        "the official host enables Anthropic automatic caching at the request level"

    Expect.equal
        (cachedRoot.GetProperty("system").GetString())
        "the frame"
        "automatic caching does not change the system representation"

    Expect.isFalse
        (cachedRoot.GetProperty("messages").GetRawText().Contains "cache_control")
        "automatic caching does not inject explicit block breakpoints"

    let plain =
        Anthropic.anthropicBody "m" "the frame" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 false None

    use plainDocument = System.Text.Json.JsonDocument.Parse plain
    let plainRoot = plainDocument.RootElement
    let hasCacheControl, _ = plainRoot.TryGetProperty "cache_control"

    Expect.isFalse hasCacheControl "a compatible gateway does not receive Anthropic-specific caching"
    Expect.equal (plainRoot.GetProperty("system").GetString()) "the frame" "a gateway also receives a string system"

let ``Anthropic automatic caching preserves the exact message representation`` () =
    let blobs = blobsTmp ()

    let recent =
        [ userMessage "ada" "first"
          { source = None
            role = Agent
            content = [ messageText "a reply" ]
            artifact = None }
          userMessage "ada" "second" ]

    let msgs = (Anthropic.anthropicMessages blobs recent).Result

    let cached =
        Anthropic.anthropicBody "m" "frame" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 true None

    let plain =
        Anthropic.anthropicBody "m" "frame" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 false None

    use cachedDocument = System.Text.Json.JsonDocument.Parse cached
    use plainDocument = System.Text.Json.JsonDocument.Parse plain

    Expect.equal
        (cachedDocument.RootElement.GetProperty("messages").GetRawText())
        (plainDocument.RootElement.GetProperty("messages").GetRawText())
        "turning on request-level caching does not rewrite provider continuation blocks"

let ``the Anthropic body sends effort without choosing a thinking mode`` () =
    let blobs = blobsTmp ()

    let msgs = (Anthropic.anthropicMessages blobs [ userMessage "x" "hi" ]).Result

    let on =
        Anthropic.anthropicBody
            "m"
            "sys"
            msgs
            (Anthropic.anthropicTools (ToolCatalog.create []))
            2048
            false
            (Some "high")

    use onDocument = JsonDocument.Parse on
    let outputConfig = onDocument.RootElement.GetProperty("output_config")
    Expect.equal (outputConfig.GetProperty("effort").GetString()) "high" "effort is nested under output_config"

    Expect.isFalse
        (onDocument.RootElement.TryGetProperty("thinking") |> fst)
        "effort does not guess a model-specific thinking mode"

    let off =
        Anthropic.anthropicBody "m" "sys" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 false None

    use offDocument = JsonDocument.Parse off

    Expect.isFalse
        (offDocument.RootElement.TryGetProperty("output_config") |> fst)
        "reasoningEffort None → no output_config field"

let ``Anthropic merges a tool-result message adjacent to a user message into one user message (no consecutive same-role)``
    ()
    =
    let blobs = blobsTmp ()
    // a Tool result message immediately followed by a User input (reachable when a model call returned empty, then a new
    // message arrived). Both render to wire role "user"; Anthropic rejects two consecutive user messages, so they merge.
    let recent =
        [ userMessage "ada" "look"
          { source = None
            role = Agent
            content = [ presentedCall (testCallId (0, 1), ToolName "search", ToolArgs "{}") ]
            artifact = None }
          { source = None
            role = Tool
            content = [ presentedResult (testCallId (0, 1), ToolName "search", ToolOutcome.returned [ Text "a cat" ]) ]
            artifact = None }
          userMessage "ada" "and now?" ]

    let msgs = (Anthropic.anthropicMessages blobs recent).Result

    let roles =
        msgs
        |> List.map (fun m ->
            if (Json.serialize m).Contains "\"role\":\"assistant\"" then
                "a"
            else
                "u")

    Expect.isFalse
        (List.pairwise roles |> List.exists (fun (x, y) -> x = "u" && y = "u"))
        "no two consecutive user-role messages on the wire"

    let body = Json.serialize (List.toArray msgs)
    Expect.stringContains body "tool_result" "the tool result is preserved (leads the merged user message)"
    Expect.stringContains body "and now?" "the following user text is preserved in the same message"

let ``the OpenAI body carries a stable prompt_cache_key derived from the standing frame`` () =
    let blobs = blobsTmp ()
    let msgs = (OpenAiChat.openAiMessages blobs [ userMessage "x" "hi" ]).Result
    // extract the prompt_cache_key VALUE (whole-body equality would be satisfied by the system message alone, which
    // embeds the frame — so it would not isolate the key; parse it out and compare the key itself)
    let keyOf (frame: string) =
        let body =
            OpenAiChat.openAiBody "m" frame msgs (OpenAiChat.openAiTools (ToolCatalog.create [])) None None

        use doc = System.Text.Json.JsonDocument.Parse body
        doc.RootElement.GetProperty("prompt_cache_key").GetString()

    Expect.equal (keyOf "frame A") (keyOf "frame A") "the same frame yields the same cache key (stable across messages)"

    Expect.notEqual
        (keyOf "frame A")
        (keyOf "frame B")
        "a different frame yields a different cache key (derived from the frame)"

let ``a tool result image renders natively where supported and keeps a hashed handle in every dialect`` () =
    let blobs = blobsTmp ()
    let bytes = [| 1uy; 2uy; 3uy |]
    let b = (blobs.put "image/png" bytes).Result

    let recent =
        [ userMessage "ada" "look"
          { source = None
            role = Agent
            content = [ presentedCall (testCallId (0, 1), ToolName "pic", ToolArgs "{}") ]
            artifact = None }
          { source = None
            role = Tool
            content =
              [ presentedResult (testCallId (0, 1), ToolName "pic", ToolOutcome.returned [ Text "here:"; Image b ]) ]
            artifact = None } ]
    // Anthropic: the tool_result content is a block array with a NATIVE image block (base64 bytes), not a flat text marker
    let an =
        Anthropic.anthropicBody
            "m"
            "sys"
            (Anthropic.anthropicMessages blobs recent).Result
            (Anthropic.anthropicTools (ToolCatalog.create []))
            1024
            false
            None

    Expect.stringContains an "\"type\":\"image\"" "the tool-result image is sent as a native Anthropic image block"
    Expect.stringContains an (Convert.ToBase64String bytes) "...with the actual bytes (the model can see the image)"

    Expect.stringContains
        an
        (sprintf "[image %s image/png %d]" b.hash b.byteLength)
        "Anthropic also keeps the copyable handle so the model can remember the image later"
    // OpenAI: tool content is a string, but the image marker carries the FULL hash (recallable), not just the media type
    let oa =
        OpenAiChat.openAiBody
            "m"
            "sys"
            (OpenAiChat.openAiMessages blobs recent).Result
            (OpenAiChat.openAiTools (ToolCatalog.create []))
            None
            None

    Expect.stringContains
        oa
        (sprintf "[image %s image/png %d]" b.hash b.byteLength)
        "OpenAI tool content keeps a hashed handle (the wire can't carry the image natively)"

    let responses =
        OpenAiResponses.responsesBody
            "m"
            "sys"
            (OpenAiResponses.responsesInput blobs recent).Result
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            None
            None

    Expect.stringContains responses "\"type\":\"input_image\"" "Responses sends a native tool-output image"
    Expect.stringContains responses "data:image/png;base64" "the Responses model receives the image bytes"

    Expect.stringContains
        responses
        (sprintf "[image %s image/png %d]" b.hash b.byteLength)
        "Responses also keeps the copyable image handle"

let ``provider adapters reject an orphaned tool result instead of silently dropping semantic content`` () =
    let blobs = blobsTmp ()

    let recent =
        [ { source = None
            role = Tool
            content =
              [ presentedResult (testCallId (0, 99), ToolName "search", ToolOutcome.returned [ Text "ORPHANED-RESULT" ]) ]
            artifact = None }
          userMessage "ada" "continue" ]

    Expect.throws
        (fun () -> (OpenAiChat.openAiMessages blobs recent).Result |> ignore)
        "OpenAI rendering fails instead of erasing the result"

    Expect.throws
        (fun () -> (Anthropic.anthropicMessages blobs recent).Result |> ignore)
        "Anthropic rendering fails instead of erasing the result"

let ``provider adapters reject an orphaned tool call instead of fabricating a result`` () =
    let blobs = blobsTmp ()

    let recent =
        [ userMessage "ada" "go"
          { source = None
            role = Agent
            content = [ presentedCall (testCallId (0, 5), ToolName "search", ToolArgs "{}") ]
            artifact = None } ]

    Expect.throws
        (fun () -> (Anthropic.anthropicMessages blobs recent).Result |> ignore)
        "the adapter never invents a ToolResolved event"

let ``anthropic continuation replays complete blocks and exact provider tool ids`` () =
    let blobs = blobsTmp ()

    let asst: Message =
        { source = None
          role = Agent
          content =
            [ messageText "before"
              presentedCall (testCallId (0, 7), ToolName "search", ToolArgs "{\"q\":\"cats\"}") ]
          artifact =
            Some
                """[{"type":"thinking","thinking":"deep","signature":"SIG123"},{"type":"text","text":"before"},{"type":"tool_use","id":"toolu_exact","name":"search","input":{"q":"cats"}}]""" }

    let recent =
        [ userMessage "ada" "look"
          asst
          { source = None
            role = Tool
            content = [ presentedResult (testCallId (0, 7), ToolName "search", ToolOutcome.returned [ Text "ok" ]) ]
            artifact = None } ]

    let body =
        Anthropic.anthropicBody
            "m"
            "sys"
            (Anthropic.anthropicMessages blobs recent).Result
            (Anthropic.anthropicTools (ToolCatalog.create []))
            1024
            false
            None

    let thinkingIndex = body.IndexOf "SIG123"
    let textIndex = body.IndexOf "before"
    let callIndex = body.IndexOf "toolu_exact"

    Expect.isTrue
        (thinkingIndex >= 0 && thinkingIndex < textIndex && textIndex < callIndex)
        "thinking, text, and tool_use blocks retain the provider-authored order"

    Expect.equal (body.Split("toolu_exact").Length - 1) 2 "the tool result refers to the exact provider tool_use id"

    Expect.isFalse (body.Contains "call_0_7") "a semantic coordinate is not substituted for provider continuation state"

let ``anthropic continuation rejects divergent semantics and duplicate provider tool ids`` () =
    let agent content artifact =
        { source = None
          role = Agent
          content = content
          artifact = Some artifact }

    let call index name =
        presentedCall (testCallId (0, index), ToolName name, ToolArgs "{}")

    let tool names =
        { source = None
          role = Tool
          content =
            names
            |> List.mapi (fun index name ->
                presentedResult (testCallId (0, index), ToolName name, ToolOutcome.returned [ Text "ok" ]))
          artifact = None }

    for recent in
        [ [ agent [ call 0 "accepted" ] """[{"type":"tool_use","id":"toolu_1","name":"different","input":{}}]"""
            tool [ "accepted" ] ]
          [ agent
                [ call 0 "first"; call 1 "second" ]
                """[{"type":"tool_use","id":"toolu_same","name":"first","input":{}},{"type":"tool_use","id":"toolu_same","name":"second","input":{}}]"""
            tool [ "first"; "second" ] ]
          [ agent [ call 0 "accepted" ] """{"type":"tool_use"}"""; tool [ "accepted" ] ] ] do
        Expect.throws
            (fun () -> Anthropic.anthropicMessages (blobsTmp ()) recent |> _.Result |> ignore)
            "opaque continuation state must be unique and agree with accepted semantics"

let ``a window beginning on an assistant message is sent as-is`` () =
    let blobs = blobsTmp ()
    // A long-conversation window whose oldest kept message is an assistant reply. Anthropic (Opus 4.8 / Sonnet 4.6 /
    // Haiku 4.5) and OpenAI all accept an assistant-first request, and the docs allow "multiple user and assistant
    // messages" — so NO leading-user anchor is prepended; the request opens on the assistant message verbatim. The only
    // role constraint is the FINAL message (the 4.6+ family dropped assistant prefill), which the loop guarantees by
    // only calling the model when the newest message is a user input or tool-result.
    let recent =
        [ { source = None
            role = Agent
            content = [ messageText "earlier reply" ]
            artifact = None }
          userMessage "ada" "and now?" ]

    let an = (Anthropic.anthropicMessages blobs recent).Result

    match an with
    | first :: _ ->
        Expect.stringContains
            (Json.serialize first)
            "\"role\":\"assistant\""
            "an assistant-first window opens on the assistant message — no spurious anchor"
    | [] -> failwith "expected at least one message"

    let oa = (OpenAiChat.openAiMessages blobs recent).Result

    match oa with
    | first :: _ ->
        Expect.stringContains
            (Json.serialize first)
            "\"role\":\"assistant\""
            "OpenAI likewise accepts an assistant-first request"
    | [] -> failwith "expected at least one message"

let ``a user message carries its sender (the API has no sender field), and consecutive senders merge into one message``
    ()
    =
    let blobs = blobsTmp ()
    // two inputs from different people, journaled back-to-back (one arrived while a model call was in flight)
    let recent = [ userMessage "ada" "hi"; userMessage "bo" "me too" ]
    let msgs = (OpenAiChat.openAiMessages blobs recent).Result
    // attribution is preserved as a chat-style prefix...
    let body = Json.serialize (List.toArray msgs)
    Expect.stringContains body "ada: hi" "the sender is folded into the user text (the wire has no sender field)"
    Expect.stringContains body "bo: me too" "should contain"
    // ...and the two same-role user messages coalesce into a single user message (no consecutive-user-role on the wire)
    Expect.equal (List.length msgs) 1 "consecutive user messages merge into one user message"

let ``an empty assistant reply remains an explicit turn without rendering empty native content`` () =
    let blobs = blobsTmp ()
    // an empty model reply (no text, no calls) landed in the tail; a later model call must still produce a valid Anthropic body
    let recent =
        [ userMessage "ada" "hi"
          { source = None
            role = Agent
            content = []
            artifact = None }
          userMessage "ada" "still there?" ]

    let messages = (Anthropic.anthropicMessages blobs recent).Result

    let body =
        Anthropic.anthropicBody "m" "sys" messages (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 false None

    Expect.isFalse
        (body.Contains "\"content\":[]")
        "an empty assistant message must use an honest textual representation"

    Expect.stringContains body "(empty reply)" "the accepted empty reply remains visible in the provider view"
    Expect.equal (List.length messages) 3 "the empty reply preserves the boundary between the two user turns"

let ``input images carry a copyable handle marker into the native request (so the model can remember them)`` () =
    let blobs = blobsTmp ()
    let b = (blobs.put "image/png" [| 1uy; 2uy |]).Result

    let recent =
        [ { source = None
            role = User(Principal "ada")
            content = [ messageText "see this"; messageImage b ]
            artifact = None } ]

    let oa =
        OpenAiChat.openAiBody
            "m"
            ""
            (OpenAiChat.openAiMessages blobs recent).Result
            (OpenAiChat.openAiTools (ToolCatalog.create []))
            (Some 1024)
            None

    Expect.stringContains
        oa
        (sprintf "[image %s image/png %d]" b.hash b.byteLength)
        "the self-describing handle (full hash) lets the model reference the image in a remember"

    Expect.stringContains oa "data:image/png;base64" "and the native image block is still sent alongside the handle"

let ``the remember tool keeps an input image via its handle (multimodal authoring)`` () =
    let dir = tmpDir ()
    let mem = FileMemory.create dir clock
    let hash = String.replicate 64 "a"
    // the handle carries the content address, media type, and trusted size.
    memoryTool mem "remember" (sprintf """{"content":"the red bicycle","images":["%s image/png 3"]}""" hash)
    |> ignore

    match
        memoryTool
            mem
            "remember"
            """{"content":"not an image","images":["deadbeef image/png 3","../secret image/png 3"]}"""
    with
    | Refused refusal ->
        Expect.stringContains (ToolOutcome.refusalText refusal) "image" "one invalid handle refuses the complete edit"
    | outcome -> failtestf "invalid image handles must not produce a partial memory, got %A" outcome

    let items = (mem.readAll ()).Result

    let item =
        items
        |> List.find (fun i -> Format.partsText i.content |> fun text -> text.Contains "red bicycle")

    Expect.equal
        item.content
        [ Text "the red bicycle"
          Image
              { hash = hash
                mediaType = "image/png"
                byteLength = 3L } ]
        "a valid content-addressed handle is kept"

    Expect.equal (List.length items) 1 "the refused mixed image list writes no text-only remainder"

let ``anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both`` () =
    let keysOf url =
        Anthropic.anthropicAuth url "SECRET" |> List.map fst |> Set.ofList

    let official = keysOf "https://api.anthropic.com"
    Expect.contains official "x-api-key" "should contain"
    Expect.isFalse (official.Contains "Authorization") "should not contain"
    let gateway = keysOf "https://ark.cn-beijing.volces.com/api/v3"
    Expect.contains gateway "Authorization" "should contain"
    Expect.isFalse (gateway.Contains "x-api-key") "should not contain"
    Expect.contains official "anthropic-version" "should contain"

let ``stub model echoes honestly and never pretends to be a provider`` () =
    let p: ModelFrame =
        { system = []
          elision = None
          recent = [ userMessage "ada" "hello" ]
          catalog = ToolCatalog.create []
          basedOn = SemanticSeq 0L
          frameDigest = Digest "test-frame" }

    let r = (ModelRegistry.stub.respond p Threading.CancellationToken.None).Result
    Expect.stringContains (responseText r) "hello" "should contain" // echoes the last inbound message
    Expect.stringContains (responseText r) "stub" "should contain" // ...and flags it is the stub, honestly
    Expect.isEmpty (responseCalls r) "should be empty"
    Expect.equal r.artifact None "should be equal"

let ``fromConfig rejects an active provider whose credential is unavailable`` () =
    let dir = tmpDir ()
    let blobs = FileBlobStore.create dir

    let cfg =
        Config.parse
            """{"model":{"active":"openai","providers":{"openai":{"kind":"openai","model":"m","baseUrl":"http://x/v3","keyEnv":"GALATEA_UNSET_77","contextWindow":16000}}}}"""

    Expect.throws
        (fun () -> modelFromConfig blobs ignore cfg |> ignore)
        "an explicit provider selection cannot silently become the stub"

let ``Config rejects Anthropic without maxTokens`` () =
    Environment.SetEnvironmentVariable("GALATEA_ANTHRO_KEY_1", "sk-test")

    Expect.throws
        (fun () ->
            Config.parse
                """{"model":{"active":"anthropic","providers":{"anthropic":{"kind":"anthropic","model":"m","baseUrl":"http://127.0.0.1:1","keyEnv":"GALATEA_ANTHRO_KEY_1","contextWindow":16000}}}}"""
            |> ignore)
        "the API-required output limit is a configuration invariant"

    Environment.SetEnvironmentVariable("GALATEA_ANTHRO_KEY_1", null)

// ================= adapters: OpenAI Responses API (third native dialect) =================

let ``extractResponses projects semantics and preserves the complete Responses output for continuation`` () =
    let output =
        """[{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"provider reasoning summary"}],"encrypted_content":"ENC123"},{"type":"message","id":"msg_1","role":"assistant","phase":"commentary","status":"completed","content":[{"type":"output_text","text":"hi","annotations":[]}]},{"type":"function_call","id":"fc_1","call_id":"provider-call-1","status":"completed","name":"run","arguments":"{\"command\":\"ls\"}"}]"""

    let r = OpenAiResponses.extractResponses ("{\"output\":" + output + "}")

    Expect.equal (responseText r) "hi" "assistant text comes from the message item's output_text part"
    let expectedTool = ToolName "run"
    let expectedArgs = ToolArgs """{"command":"ls"}"""

    Expect.equal
        (responseCalls r)
        [ { tool = expectedTool
            args = expectedArgs } ]
        "function_call name + arguments (a JSON string) captured verbatim"

    Expect.equal r.artifact (Some output) "manual stateless continuation replays every output item unchanged"

    Expect.throws
        (fun () ->
            OpenAiResponses.extractResponses
                """{"output":[{"type":"reasoning","id":"rs_missing","summary":[{"type":"summary_text","text":"x"}]},{"type":"message","id":"msg_2","role":"assistant","phase":"final_answer","status":"completed","content":[{"type":"output_text","text":"hi","annotations":[]}]}]}"""
            |> ignore)
        "store:false reasoning without encrypted_content cannot provide stateless continuation"
    // only a tool call: no message, no reasoning
    let r2 =
        OpenAiResponses.extractResponses
            """{"output":[{"type":"function_call","call_id":"call_0_2","name":"run","arguments":"{}"}]}"""

    Expect.equal (responseText r2) "" "no message item → no text"

    Expect.equal (responseCalls r2 |> List.map (fun c -> let (ToolName n) = c.tool in n)) [ "run" ] "should be equal"

    Expect.isTrue
        (r2.artifact |> Option.exists (fun artifact -> artifact.Contains "call_0_2"))
        "the original function_call is continuation state"

    let r3 = OpenAiResponses.extractResponses """{"output":[]}"""
    Expect.equal (responseText r3, responseCalls r3) ("", []) "should be equal"
    Expect.equal r3.artifact None "an empty output has no native continuation state"

    let emptyReplay =
        [ { source = Some(SemanticSeq 1L)
            role = Agent
            content = []
            artifact = r3.artifact } ]
        |> OpenAiResponses.responsesInput (blobsTmp ())
        |> _.Result
        |> Json.serialize

    Expect.stringContains emptyReplay "(empty reply)" "an accepted empty Agent turn remains explicit on replay"

    let reasoningOnly =
        OpenAiResponses.extractResponses
            """{"output":[{"type":"reasoning","id":"rs_only","summary":[],"encrypted_content":"ENC_ONLY"}]}"""

    let reasoningOnlyReplay =
        [ { source = Some(SemanticSeq 2L)
            role = Agent
            content = []
            artifact = reasoningOnly.artifact } ]
        |> OpenAiResponses.responsesInput (blobsTmp ())
        |> _.Result
        |> Json.serialize

    Expect.stringContains reasoningOnlyReplay "ENC_ONLY" "the untouched reasoning item remains in context"

    Expect.stringContains
        reasoningOnlyReplay
        "(empty reply)"
        "a reasoning-only response still represents its accepted empty Agent turn explicitly"

let ``extractResponses rejects a function call without a usable provider call id`` () =
    for invalid in
        [ """{"output":[{"type":"function_call","name":"run","arguments":"{}"}]}"""
          """{"output":[{"type":"function_call","call_id":"   ","name":"run","arguments":"{}"}]}""" ] do
        Expect.throws
            (fun () -> OpenAiResponses.extractResponses invalid |> ignore)
            "a malformed provider call must fail before semantic admission and tool execution"

let ``extractResponses rejects duplicate provider call ids`` () =
    Expect.throws
        (fun () ->
            OpenAiResponses.extractResponses
                """{"output":[{"type":"function_call","call_id":"call_same","name":"first","arguments":"{}"},{"type":"function_call","call_id":"call_same","name":"second","arguments":"{}"}]}"""
            |> ignore)
        "one provider call id cannot identify two distinct tool calls"

let ``responsesInput replays complete output items and uses the provider call id for tool results`` () =
    let recent =
        [ userMessage "ada" "look it up"
          { source = Some(SemanticSeq 2L)
            role = Agent
            content =
              [ messageText "ok"
                presentedCall (testCallId (2, 0), ToolName "search", ToolArgs "{}") ]
            artifact =
              Some
                  """[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"ENC"},{"type":"message","id":"msg_1","role":"assistant","phase":"commentary","status":"completed","content":[{"type":"output_text","text":"ok","annotations":[]}]},{"type":"function_call","id":"fc_1","call_id":"provider-call-7","status":"completed","name":"search","arguments":"{}"}]""" }
          { source = Some(SemanticSeq 3L)
            role = Tool
            content = [ presentedResult (testCallId (2, 0), ToolName "search", ToolOutcome.returned [ Text "found" ]) ]
            artifact = None } ]

    let body =
        OpenAiResponses.responsesInput (blobsTmp ()) recent
        |> _.Result
        |> Json.serialize

    Expect.stringContains body "\"phase\":\"commentary\"" "assistant phase is replayed unchanged"
    Expect.stringContains body "\"id\":\"fc_1\"" "the provider function-call item is replayed unchanged"

    Expect.equal
        (body.Split("provider-call-7").Length - 1)
        2
        "the provider call_id links the original function_call to its function_call_output"

    Expect.isFalse (body.Contains "call_2_0") "semantic ToolCallId is not substituted for provider continuation state"

let ``responsesInput rejects continuation artifacts that diverge from accepted semantics`` () =
    let message artifact =
        { source = Some(SemanticSeq 2L)
          role = Agent
          content = [ messageText "accepted" ]
          artifact = Some artifact }

    Expect.throws
        (fun () ->
            OpenAiResponses.responsesInput
                (blobsTmp ())
                [ message
                      """[{"type":"message","id":"msg_different","status":"completed","role":"assistant","content":[{"type":"output_text","text":"different","annotations":[]}]}]""" ]
            |> _.Result
            |> ignore)
        "provider continuation metadata cannot replace the content Runtime accepted"

    Expect.throws
        (fun () ->
            OpenAiResponses.responsesInput
                (blobsTmp ())
                [ { source = Some(SemanticSeq 2L)
                    role = Agent
                    content = [ presentedCall (testCallId (2, 0), ToolName "run", ToolArgs "{}") ]
                    artifact = Some """[{"type":"function_call","call_id":" ","name":"run","arguments":"{}"}]""" }
                  { source = Some(SemanticSeq 3L)
                    role = Tool
                    content =
                      [ presentedResult (testCallId (2, 0), ToolName "run", ToolOutcome.returned [ Text "done" ]) ]
                    artifact = None } ]
            |> _.Result
            |> ignore)
        "persisted continuation state must satisfy the same nonblank call_id contract as fresh output"

    Expect.throws
        (fun () ->
            OpenAiResponses.responsesInput
                (blobsTmp ())
                [ { source = Some(SemanticSeq 2L)
                    role = Agent
                    content = [ presentedCall (testCallId (2, 0), ToolName "run", ToolArgs "{}") ]
                    artifact = Some """{"type":"function_call"}""" }
                  { source = Some(SemanticSeq 3L)
                    role = Tool
                    content =
                      [ presentedResult (testCallId (2, 0), ToolName "run", ToolOutcome.returned [ Text "done" ]) ]
                    artifact = None } ]
            |> _.Result
            |> ignore)
        "a malformed attached continuation artifact must fail instead of falling back to invented wire ids"

let ``extractResponses preserves the authored order of text and function calls`` () =
    let response =
        OpenAiResponses.extractResponses
            """{"output":[{"type":"message","id":"msg_before","status":"completed","role":"assistant","content":[{"type":"output_text","text":"before","annotations":[]}]},{"type":"function_call","call_id":"call_0_1","name":"run","arguments":"{}"},{"type":"message","id":"msg_after","status":"completed","role":"assistant","content":[{"type":"output_text","text":"after","annotations":[]}]}]}"""

    let observed =
        response.parts
        |> List.map (function
            | ModelContent content -> "content:" + Format.partsText [ content ]
            | ModelToolCall call ->
                let (ToolName name) = call.tool
                "call:" + name)

    Expect.equal observed [ "content:before"; "call:run"; "content:after" ] "provider-neutral replies preserve order"

let ``extractResponses preserves a refusal as authored model content`` () =
    let response =
        OpenAiResponses.extractResponses
            """{"output":[{"type":"message","id":"msg_refusal","status":"completed","role":"assistant","content":[{"type":"refusal","refusal":"I cannot help with that."}]}]}"""

    Expect.equal (responseText response) "I cannot help with that." "a completed refusal must not become an empty reply"

let ``extractResponses rejects an unsupported output item instead of erasing it`` () =
    Expect.throws
        (fun () ->
            OpenAiResponses.extractResponses """{"output":[{"type":"web_search_call"}]}"""
            |> ignore)
        "unsupported provider output must fail the model attempt"

let ``responsesInput lays out flat sibling items and pairs a function_call to its output by the shell's ToolCallId``
    ()
    =
    let recent =
        [ userMessage "ada" "look it up"
          { source = None
            role = Agent
            content =
              [ messageText "ok"
                presentedCall (testCallId (0, 7), ToolName "search", ToolArgs "{\"q\":\"cats\"}") ]
            artifact = None }
          { source = None
            role = Tool
            content = [ presentedResult (testCallId (0, 7), ToolName "search", ToolOutcome.returned [ Text "a cat" ]) ]
            artifact = None } ]

    let body =
        OpenAiResponses.responsesBody
            "m"
            "sys"
            (OpenAiResponses.responsesInput (blobsTmp ()) recent).Result
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            (Some 1024)
            None
    // the system prompt rides the top-level `instructions`, NOT a message
    Expect.stringContains body "\"instructions\":\"sys\"" "the frame is the top-level instructions string"
    Expect.isFalse (body.Contains "\"role\":\"system\"") "no system message — Responses uses instructions"
    // Flat sibling items: an assistant EasyInputMessage, a function_call, and a function_call_output.
    Expect.stringContains body "\"type\":\"function_call\"" "the tool call is a flat function_call item"
    Expect.stringContains body "\"type\":\"function_call_output\"" "the result is a flat function_call_output item"
    Expect.stringContains body "input_text" "the user's words ride an input_text part"

    use document = JsonDocument.Parse body

    let assistant =
        document.RootElement.GetProperty("input").EnumerateArray() |> Seq.item 1

    Expect.equal (assistant.GetProperty("role").GetString()) "assistant" "the history role remains assistant"
    Expect.equal (assistant.GetProperty("content").GetString()) "ok" "assistant text uses EasyInputMessage content"
    let assistantFields = assistant.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq

    Expect.isFalse (Set.contains "id" assistantFields) "EasyInputMessage needs no output id"
    Expect.isFalse (Set.contains "status" assistantFields) "EasyInputMessage needs no output status"
    // the SAME ToolCallId pairs the function_call and its function_call_output (call_id on both)
    Expect.equal
        (body.Split("call_0_7").Length - 1)
        2
        "the ToolCallId pairs the function_call and its function_call_output"
    // stateless: store=false (full history is replayed each message, never chained by previous_response_id)
    Expect.stringContains body "\"store\":false" "Responses is sent stateless (store:false)"

let ``the Responses body: flat tool defs (omitted when empty), owner-provisioned max_output_tokens, instructions omitted when empty, stable cache key``
    ()
    =
    let blobs = blobsTmp ()

    let input = (OpenAiResponses.responsesInput blobs [ userMessage "x" "hi" ]).Result

    let catalog =
        ToolCatalog.create
            [ { tool = ToolName "recall"
                description = "read this instance's ledger"
                schema = None } ]

    let withTools =
        OpenAiResponses.responsesBody "m" "sys" input (OpenAiResponses.responsesTools catalog) (Some 1024) None

    Expect.stringContains withTools "\"tool_choice\":\"auto\"" "tools present → tool_choice auto"
    Expect.stringContains withTools "recall" "the catalog tool is declared"

    Expect.isFalse
        (withTools.Contains "\"function\":{")
        "Responses declares tools FLAT (name at top level), not nested under a function object"
    // empty catalog → no tools field at all (an instance with no external tools)
    Expect.isFalse
        ((OpenAiResponses.responsesBody
            "m"
            "sys"
            input
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            (Some 1024)
            None)
            .Contains
            "\"tools\"")
        "tools omitted when empty"
    // max_output_tokens: omitted when None (the server's own max), sent when set
    Expect.isFalse
        ((OpenAiResponses.responsesBody
            "m"
            "sys"
            input
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            None
            None)
            .Contains
            "max_output_tokens")
        "Responses omits max_output_tokens when the owner provisioned none"

    Expect.stringContains
        (OpenAiResponses.responsesBody
            "m"
            "sys"
            input
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            (Some 4096)
            None)
        "\"max_output_tokens\":4096"
        "sends the owner's cap when set"
    // instructions omitted when the frame is empty (no empty top-level field)
    Expect.isFalse
        ((OpenAiResponses.responsesBody "m" "" input (OpenAiResponses.responsesTools (ToolCatalog.create [])) None None)
            .Contains
            "\"instructions\"")
        "instructions omitted when the frame is empty"
    // a stable prompt_cache_key derived from the instructions/frame
    let keyOf (frame: string) =
        use doc =
            System.Text.Json.JsonDocument.Parse(
                OpenAiResponses.responsesBody
                    "m"
                    frame
                    input
                    (OpenAiResponses.responsesTools (ToolCatalog.create []))
                    None
                    None
            )

        doc.RootElement.GetProperty("prompt_cache_key").GetString()

    Expect.equal (keyOf "frame A") (keyOf "frame A") "the same frame yields the same cache key"
    Expect.notEqual (keyOf "frame A") (keyOf "frame B") "a different frame yields a different cache key"

let ``the Responses body uses stateless reasoning defaults and only sends configured effort`` () =
    let blobs = blobsTmp ()

    let input = (OpenAiResponses.responsesInput blobs [ userMessage "x" "hi" ]).Result

    let on =
        OpenAiResponses.responsesBody
            "m"
            "sys"
            input
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            (Some 1024)
            (Some "high")

    use onDocument = JsonDocument.Parse on
    let reasoning = onDocument.RootElement.GetProperty("reasoning")
    Expect.equal (reasoning.GetProperty("effort").GetString()) "high" "effort is nested under reasoning"

    Expect.isFalse (reasoning.TryGetProperty("summary") |> fst) "effort does not implicitly request a reasoning summary"

    Expect.stringContains
        on
        "\"include\":[\"reasoning.encrypted_content\"]"
        "encrypted reasoning is requested explicitly — stateless continuation depends on it, not on store:false"

    let off =
        OpenAiResponses.responsesBody
            "m"
            "sys"
            input
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            (Some 1024)
            None

    use offDocument = JsonDocument.Parse off

    Expect.isFalse
        (offDocument.RootElement.TryGetProperty("reasoning") |> fst)
        "reasoningEffort None → no reasoning param"

    Expect.stringContains
        off
        "\"include\":[\"reasoning.encrypted_content\"]"
        "encrypted reasoning is requested even when no effort override is configured"

let ``responsesInput carries an input image as a native input_image plus a copyable handle marker`` () =
    let blobs = blobsTmp ()
    let b = (blobs.put "image/png" [| 1uy; 2uy |]).Result

    let recent =
        [ { source = None
            role = User(Principal "ada")
            content = [ messageText "see this"; messageImage b ]
            artifact = None } ]

    let body =
        OpenAiResponses.responsesBody
            "m"
            ""
            (OpenAiResponses.responsesInput blobs recent).Result
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            (Some 1024)
            None

    Expect.stringContains body "\"type\":\"input_image\"" "the image is a native Responses input_image part"
    Expect.stringContains body "data:image/png;base64" "...carrying the data URL (the bytes reach the model)"

    Expect.stringContains
        body
        (sprintf "[image %s image/png %d]" b.hash b.byteLength)
        "and a copyable handle marker (full hash) so the model can remember it"


// ================= ChatGPT subscription auth (openai-chatgpt kind: CodexAuth over the Responses wire) =================

let private withUnauthorizedResponsesServer action =
    use portProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    portProbe.Start()
    let port = (portProbe.LocalEndpoint :?> System.Net.IPEndPoint).Port
    portProbe.Stop()

    let prefix = sprintf "http://127.0.0.1:%d/" port
    use listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ref 0

    let server =
        System.Threading.Thread(
            System.Threading.ThreadStart(fun () ->
                try
                    while listener.IsListening do
                        let context = listener.GetContext()
                        System.Threading.Interlocked.Increment requests |> ignore
                        context.Request.InputStream.CopyTo(Stream.Null)
                        let bytes = System.Text.Encoding.UTF8.GetBytes "{\"error\":\"expired credential\"}"
                        context.Response.StatusCode <- 401
                        context.Response.ContentType <- "application/json"
                        context.Response.ContentLength64 <- int64 bytes.Length
                        context.Response.OutputStream.Write(bytes, 0, bytes.Length)
                        context.Response.OutputStream.Close()
                with _ ->
                    ()),
            IsBackground = true
        )

    server.Start()

    try
        action (prefix.TrimEnd '/') (fun () -> requests.Value)
    finally
        listener.Stop()

let ``openai-chatgpt surfaces a 401 after one model HTTP dispatch`` () =
    withUnauthorizedResponsesServer (fun baseUrl requestCount ->
        let refreshes = ref 0

        let model =
            OpenAiResponses.createWithAuth
                "openai-chatgpt"
                "model"
                baseUrl
                (16 * 1024 * 1024)
                (fun () -> [ "Authorization", "Bearer stale" ])
                "account"
                "session"
                (fun () -> System.Threading.Interlocked.Increment refreshes |> ignore)
                (blobsTmp ())
                None
                None
                ignore

        let prompt: ModelFrame =
            { system = []
              elision = None
              recent = [ userMessage "ada" "hello" ]
              catalog = ToolCatalog.create []
              basedOn = SemanticSeq 1L
              frameDigest = Digest "frame" }

        let surfaced =
            try
                model.respond prompt System.Threading.CancellationToken.None
                |> _.GetAwaiter().GetResult()
                |> ignore

                false
            with ModelCommon.ProviderUnauthorized _ ->
                true

        Expect.equal (requestCount ()) 1 "one ModelAttempt performs one model HTTP dispatch"
        Expect.isTrue surfaced "the credential rejection is surfaced to Runtime"
        Expect.equal refreshes.Value 1 "the refresh hook prepares credentials for a later Runtime-owned attempt")

let private b64url (s: string) =
    Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes s).TrimEnd('=').Replace('+', '-').Replace('/', '_')

// A minimal (unsigned) JWT carrying just the claims CodexAuth reads: exp and the ChatGPT account id.
let private fakeJwt (exp: int64) (accountId: string) =
    let header = b64url """{"alg":"none","typ":"JWT"}"""

    let payload =
        b64url (sprintf """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"%s"}}""" exp accountId)

    sprintf "%s.%s.sig" header payload

let private authJson (accessJwt: string) =
    sprintf
        """{"auth_mode":"chatgpt","OPENAI_API_KEY":"sk-legacy","tokens":{"id_token":"x","access_token":"%s","refresh_token":"rt-123","account_id":"acct_from_file"},"last_refresh":"2026-01-01T00:00:00Z"}"""
        accessJwt

// Relative expiries (NOT an absolute year) so no test silently starts hitting the real network once a fixed date passes.
let private farUnix () =
    DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds() // comfortably outside the 5-min window → usable

let private nearUnix () =
    DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120L // inside the 5-min window → not usable

let private mkTokens acc rf acct : CodexAuth.Tokens =
    { accessToken = acc
      refreshToken = rf
      accountId = acct
      expiresAt = DateTimeOffset.UtcNow.AddHours 1.0 }

let ``CodexAuth decodes the JWT exp and the ChatGPT account id from the access token`` () =
    let jwt = fakeJwt 1893456000L "acct_ABC" // 2030-01-01

    Expect.equal
        (CodexAuth.expiryOf jwt)
        (Some(DateTimeOffset.FromUnixTimeSeconds 1893456000L))
        "exp decoded from the JWT payload"

    Expect.equal (CodexAuth.accountIdOf jwt) "acct_ABC" "account id decoded from the auth claim"
    // a non-JWT / malformed token yields no exp and no account id (treated as expired, empty account) — never throws
    Expect.equal (CodexAuth.expiryOf "not-a-jwt") None "a malformed token has no exp"
    Expect.equal (CodexAuth.accountIdOf "not-a-jwt") "" "a malformed token has no account id"

let ``CodexAuth.parse reads a ChatGPT session and ignores an api-key-only auth.json`` () =
    let jwt = fakeJwt 1893456000L "acct_ABC"

    match CodexAuth.parse (authJson jwt) with
    | Some t ->
        Expect.equal t.accessToken jwt "access token read from tokens"
        Expect.equal t.refreshToken "rt-123" "refresh token read from tokens"
        Expect.equal t.accountId "acct_from_file" "account id prefers the file field when present"
    | None -> failwith "expected a ChatGPT session to parse"
    // account id falls back to the JWT claim when the file omits it
    let noAcct =
        """{"tokens":{"access_token":"%%","refresh_token":"rt"}}""".Replace("%%", fakeJwt 1893456000L "acct_JWT")

    Expect.equal
        (CodexAuth.parse noAcct |> Option.map (fun t -> t.accountId))
        (Some "acct_JWT")
        "account id derived from the token when the file omits it"
    // an api-key-only auth.json (no tokens object) is NOT a subscription credential
    Expect.equal
        (CodexAuth.parse """{"auth_mode":"apikey","OPENAI_API_KEY":"sk-x"}""")
        None
        "an api-key-only auth.json is not a ChatGPT session"

    Expect.equal (CodexAuth.parse "{ not json") None "malformed auth.json degrades to None, never throws"

let ``CodexAuth.available and defaultAuthPath honor CODEX_HOME`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    Expect.isFalse (CodexAuth.available path) "no file → not available"
    File.WriteAllText(path, authJson (fakeJwt 1893456000L "acct_ABC"))
    Expect.isTrue (CodexAuth.available path) "a ChatGPT session file → available"
    // defaultAuthPath honors $CODEX_HOME (as codex does), else ~/.codex/auth.json
    let prev = Environment.GetEnvironmentVariable "CODEX_HOME"

    try
        Environment.SetEnvironmentVariable("CODEX_HOME", dir)
        Expect.equal (CodexAuth.defaultAuthPath ()) path "defaultAuthPath uses $CODEX_HOME/auth.json"
    finally
        Environment.SetEnvironmentVariable("CODEX_HOME", prev)

let ``CodexAuth.refreshBody carries the first-party client id and the refresh grant`` () =
    let body = CodexAuth.refreshBody "rt-xyz"
    Expect.stringContains body "\"grant_type\":\"refresh_token\"" "the refresh grant"
    Expect.stringContains body "\"refresh_token\":\"rt-xyz\"" "the stored refresh token"
    Expect.stringContains body "app_EMoamEEZ73f0CkXaXp7hrann" "OpenAI's first-party OAuth client id"

let ``CodexAuth.createSource builds subscription headers and binds reasoning to the stable account id`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let jwt = fakeJwt (farUnix ()) "acct_ABC" // usable exp → no refresh, no network
    File.WriteAllText(path, authJson jwt)
    // inject a refresh that fails loudly if reached: a usable token must never trigger a refresh (so this stays offline —
    // a `usable` regression fails fast here instead of firing a real 20s POST to auth.openai.com)
    match CodexAuth.createSourceWith (fun _ -> failwith "no refresh expected: the token is usable") path "galatea" with
    | Some src ->
        // the binding key is the STABLE account id, not the rotating access token (so replay survives a refresh)
        Expect.equal src.bindingKey "acct_from_file" "reasoning binds to the account id"
        let hs = src.headers () |> Map.ofList
        Expect.equal (Map.tryFind "Authorization" hs) (Some("Bearer " + jwt)) "bearer is the ChatGPT access token"
        Expect.equal (Map.tryFind "chatgpt-account-id" hs) (Some "acct_from_file") "the account id header is sent"
        Expect.equal (Map.tryFind "originator" hs) (Some "galatea") "an honest originator (not an impersonated client)"
        // the request fingerprint: a User-Agent + a session id, and NO OpenAI-Beta on the HTTP path
        Expect.isTrue
            ((Map.tryFind "User-Agent" hs |> Option.defaultValue "").StartsWith "galatea/")
            "a name/version User-Agent is sent (a UA-less request would be the main fingerprint anomaly)"

        Expect.isTrue (Map.containsKey "session-id" hs) "a session-id is sent"

        Expect.isFalse
            (Map.containsKey "OpenAI-Beta" hs)
            "OpenAI-Beta is NOT sent on the HTTP path (the backend does not require it)"
    | None -> failwith "expected a source from a valid ChatGPT session"
    // no ChatGPT session → no source (an explicit selection will be rejected)
    Expect.isNone
        (CodexAuth.createSource 4096 (Path.Combine(dir, "absent.json")) "galatea")
        "a missing auth.json yields no source"

let ``CodexAuth.parse tolerates a ChatGPT session whose access token carries no exp (available, but treated as expired)``
    ()
    =
    let noExpJwt =
        b64url """{"alg":"none"}"""
        + "."
        + b64url """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_NE"}}"""
        + ".sig"

    let json =
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt"}}""" noExpJwt

    Expect.isSome
        (CodexAuth.parse json)
        "a session with a no-exp access token still parses (so `available` opens the gate)"

    Expect.equal
        (CodexAuth.parse json |> Option.map (fun t -> t.expiresAt))
        (Some DateTimeOffset.MinValue)
        "no exp → MinValue, i.e. treated as expired so the next call refreshes"

let ``CodexAuth.parseRefreshResponse covers its branches (valid, refresh fallback, empty access, malformed, no-exp expiry)``
    ()
    =
    let jwt = fakeJwt (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 100000L) "acct_R"

    match
        CodexAuth.parseRefreshResponse (sprintf """{"access_token":"%s","refresh_token":"rt-new"}""" jwt) "rt-old"
    with
    | Some t ->
        Expect.equal t.accessToken jwt "the new access token is read"
        Expect.equal t.refreshToken "rt-new" "the rotated refresh token is read"
        Expect.equal t.accountId "acct_R" "the account id is decoded from the new access token"
    | None -> failwith "expected a parsed token"
    // a response that omits refresh_token keeps the one we sent (rotation is optional per response)
    Expect.equal
        (CodexAuth.parseRefreshResponse (sprintf """{"access_token":"%s"}""" jwt) "rt-fallback"
         |> Option.map (fun t -> t.refreshToken))
        (Some "rt-fallback")
        "an omitted refresh_token falls back to the sent token"
    // an empty / absent access token is a failed refresh (never fabricate a session)
    Expect.isNone (CodexAuth.parseRefreshResponse """{"refresh_token":"rt"}""" "rt-old") "no access token → None"
    Expect.isNone (CodexAuth.parseRefreshResponse "{ not json" "rt-old") "malformed response → None"
    // a fresh access token without an exp claim → the conservative ~55 min fallback expiry
    let noExpJwt =
        b64url """{"alg":"none"}"""
        + "."
        + b64url """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_R"}}"""
        + ".sig"

    match CodexAuth.parseRefreshResponse (sprintf """{"access_token":"%s","refresh_token":"rt"}""" noExpJwt) "rt" with
    | Some t ->
        Expect.isTrue
            (t.expiresAt > DateTimeOffset.UtcNow.AddMinutes 50.0)
            "a no-exp refreshed token gets the ~55 min fallback expiry"
    | None -> failwith "expected a parsed token"

let ``CodexAuth.writeBack updates the tokens, preserves every other field, is owner-only, and leaves no temp`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")

    File.WriteAllText(
        path,
        """{"auth_mode":"chatgpt","OPENAI_API_KEY":"sk-legacy","tokens":{"id_token":"idt","access_token":"old","refresh_token":"rt-old","account_id":"acct_X"},"last_refresh":"2020-01-01T00:00:00Z"}"""
    )

    CodexAuth.writeBack
        path
        { accessToken = "new-access"
          refreshToken = "rt-new"
          accountId = "acct_X"
          expiresAt = DateTimeOffset.UtcNow }

    use doc = JsonDocument.Parse(File.ReadAllText path)
    let root = doc.RootElement
    Expect.equal (root.GetProperty("auth_mode").GetString()) "chatgpt" "auth_mode preserved"

    Expect.equal
        (root.GetProperty("OPENAI_API_KEY").GetString())
        "sk-legacy"
        "the legacy API key codex stored is preserved (not dropped)"

    let tk = root.GetProperty "tokens"
    Expect.equal (tk.GetProperty("access_token").GetString()) "new-access" "access token updated"

    Expect.equal
        (tk.GetProperty("refresh_token").GetString())
        "rt-new"
        "refresh token updated (rotation persisted so codex stays in sync)"

    Expect.equal (tk.GetProperty("id_token").GetString()) "idt" "other token fields (id_token) preserved"
    Expect.equal (tk.GetProperty("account_id").GetString()) "acct_X" "account id preserved"
    Expect.isEmpty (Directory.GetFiles(dir, "*.tmp")) "the atomic write leaves no temp file behind"

    if not (OperatingSystem.IsWindows()) then
        let leaked =
            File.GetUnixFileMode path
            &&& (UnixFileMode.GroupRead
                 ||| UnixFileMode.GroupWrite
                 ||| UnixFileMode.GroupExecute
                 ||| UnixFileMode.OtherRead
                 ||| UnixFileMode.OtherWrite
                 ||| UnixFileMode.OtherExecute)

        Expect.equal
            leaked
            UnixFileMode.None
            "the credential file is owner-only (no group/other bits) — the secret is never world-readable"

let ``CodexAuth.createSource adopts a fresher on-disk token per call (rotation pickup) while the binding key stays stable``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let jwtOld = fakeJwt (nearUnix ()) "acct_STABLE"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-old","account_id":"acct_STABLE"}}""" jwtOld
    )
    // inject a refresh that fails loudly if reached: adoption of a fresh on-disk token must NOT trigger a refresh (offline)
    match
        CodexAuth.createSourceWith
            (fun _ -> failwith "no refresh expected: a fresh on-disk token should be adopted")
            path
            "galatea"
    with
    | Some src ->
        // simulate codex refreshing the file to a fresh token BEFORE the first header build — the near-expiry in-memory
        // token must NOT be used; the fresher on-disk token is adopted, with NO network call (the far exp is usable)
        let jwtNew = fakeJwt (farUnix ()) "acct_STABLE"

        File.WriteAllText(
            path,
            sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-new","account_id":"acct_STABLE"}}""" jwtNew
        )

        let bearer () =
            src.headers ()
            |> List.tryFind (fun (k, _) -> k = "Authorization")
            |> Option.map snd

        Expect.equal
            (bearer ())
            (Some("Bearer " + jwtNew))
            "a per-call header build adopts the fresher on-disk token (proves headers is not snapshot at creation, and the in-memory near-expiry token is not used)"
        // now overwrite disk with yet another fresh token: because the adopted token is usable, the next call must NOT
        // re-read disk — a regression that re-read every call would return jwtThird here. This proves the in-memory cache.
        let jwtThird = fakeJwt (farUnix ()) "acct_STABLE"

        File.WriteAllText(
            path,
            sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-3","account_id":"acct_STABLE"}}""" jwtThird
        )

        Expect.equal
            (bearer ())
            (Some("Bearer " + jwtNew))
            "the usable in-memory token is reused without re-reading disk (not jwtThird)"

        Expect.equal
            src.bindingKey
            "acct_STABLE"
            "the reasoning binding key stays the stable account id across the token swap"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth.createSource does not adopt a fresher on-disk token from a different account`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_A"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-old","account_id":"acct_A"}}""" stale
    )

    let calls = ref 0
    let refreshed = fakeJwt (farUnix ()) "acct_A"

    let fakeRefresh (_: string) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.Refreshed(mkTokens refreshed "rt-new" "acct_A"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let other = fakeJwt (farUnix ()) "acct_B"

        File.WriteAllText(
            path,
            sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-other","account_id":"acct_B"}}""" other
        )

        let hs = src.headers () |> Map.ofList
        Expect.equal (Map.tryFind "Authorization" hs) (Some("Bearer " + refreshed)) "same-account refresh wins"
        Expect.equal (Map.tryFind "chatgpt-account-id" hs) (Some "acct_A") "the header stays on the source account"
        Expect.equal src.bindingKey "acct_A" "the reasoning binding stays aligned with the header account"
        Expect.equal calls.Value 1 "different-account disk token is not adopted"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth refuses a refresh response for a different account before building headers`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_A"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-A","account_id":"acct_A"}}""" stale
    )

    let calls = ref 0
    let other = fakeJwt (farUnix ()) "acct_B"

    let fakeRefresh (_: string) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.Refreshed(mkTokens other "rt-B" "acct_B"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let error =
            try
                src.headers () |> ignore
                None
            with ModelCommon.ProviderUnauthorized detail ->
                Some detail

        Expect.isSome error "a refresh may not rotate the immutable credential principal"
        Expect.stringContains error.Value "different account" "the authentication failure names the causal mismatch"
        Expect.equal src.bindingKey "acct_A" "the source remains bound to its initial principal"

        Expect.throws
            (fun () -> src.headers () |> ignore)
            "the rejected refresh token remains fenced until same-account credentials appear"

        Expect.equal calls.Value 1 "the mismatched refresh token is not retried"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``Config rejects openai-chatgpt without a contextWindow`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    File.WriteAllText(path, authJson (fakeJwt (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 100000L) "acct_ABC"))
    // A present session and recognized kind do not make an unbounded provider usable. Resolution is local and requires
    // the owner-provisioned limit; startup never probes the provider outside a model attempt.
    Expect.throws
        (fun () ->
            Config.parse (
                sprintf
                    """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","authFile":%s}}}}"""
                    (JsonSerializer.Serialize path)
            )
            |> ignore)
        "an active provider must have a finite owner-provisioned frame limit"

let ``CodexAuth JWT decode is total on a non-object payload (array/scalar → no exp, no account id, no throw)`` () =
    // a 3-part token whose middle segment base64-decodes to VALID JSON that isn't an object — TryGetProperty would throw on
    // it, so jwtPayload must reject non-objects and the two decoders must degrade to None/"" (→ refresh / reject), not throw
    let arrJwt = b64url """{"alg":"none"}""" + "." + b64url "[1,2,3]" + ".sig"
    let numJwt = b64url """{"alg":"none"}""" + "." + b64url "42" + ".sig"

    for jwt in [ arrJwt; numJwt ] do
        Expect.equal (CodexAuth.expiryOf jwt) None "a non-object JWT payload yields no exp (never throws)"
        Expect.equal (CodexAuth.accountIdOf jwt) "" "a non-object JWT payload yields no account id (never throws)"
    // an out-of-range exp (beyond DateTimeOffset's valid range) degrades to None (→ treated as expired → refresh), never throws
    let hugeExpJwt =
        b64url """{"alg":"none"}""" + "." + b64url """{"exp":99999999999999}""" + ".sig"

    Expect.equal (CodexAuth.expiryOf hugeExpJwt) None "an out-of-range exp is total: None, not an exception"

let ``CodexAuth: two sources sharing one auth.json serialize refresh via the cross-process lock (a single refresh)``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_X"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-mem","account_id":"acct_X"}}""" stale
    )

    let calls = ref 0
    let fresh = fakeJwt (farUnix ()) "acct_X"

    let fakeRefresh (_: string) =
        System.Threading.Interlocked.Increment calls |> ignore
        System.Threading.Thread.Sleep 50 // widen the window so a missing lock would let both refresh
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))
    // two INDEPENDENT sources (separate in-process gates) over the same file — only the .lock + re-read-under-lock can
    // collapse them to a single refresh; the loser re-reads the winner's written token and adopts it.
    let srcA = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get
    let srcB = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get

    let bearerOf (s: CodexAuth.Source) =
        s.headers ()
        |> List.tryFind (fun (k, _) -> k = "Authorization")
        |> Option.map snd

    let results =
        [| async { return bearerOf srcA }; async { return bearerOf srcB } |]
        |> Async.Parallel
        |> Async.RunSynchronously

    Expect.equal
        calls.Value
        1
        "two sources sharing one auth.json refresh only ONCE — the cross-process lock serializes them and the loser adopts the written token (no double-spend)"

    Expect.isTrue
        (results |> Array.forall (fun r -> r = Some("Bearer " + fresh)))
        "both sources end up on the single refreshed token"

let ``CodexAuth.createSourceWith bails the lock fast on a permanent error and refreshes best-effort (no ~30s stall)``
    ()
    =
    if OperatingSystem.IsWindows() then
        () // POSIX dir-permission trick only
    else
        let dir = tmpDir ()
        let path = Path.Combine(dir, "auth.json")
        let stale = fakeJwt (nearUnix ()) "acct_X"

        File.WriteAllText(
            path,
            sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-mem","account_id":"acct_X"}}""" stale
        )

        let fresh = fakeJwt (farUnix ()) "acct_X"

        let fakeRefresh (_: string) =
            Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))

        match CodexAuth.createSourceWith fakeRefresh path "galatea" with
        | Some src ->
            // make the directory unwritable so the .lock file cannot be created → acquireLock must bail IMMEDIATELY on the
            // permanent error (not spin toward the ~30s backstop); the refresh still proceeds best-effort without the lock
            File.SetUnixFileMode(dir, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

            try
                // root ignores directory-mode denial, so writes still succeed — the permanent-error branch can't be
                // exercised; probe it and skip the assertions rather than pass vacuously.
                let deniedWrites =
                    try
                        File.WriteAllText(Path.Combine(dir, ".probe"), "x")
                        File.Delete(Path.Combine(dir, ".probe"))
                        false
                    with _ ->
                        true

                if deniedWrites then
                    let sw = Diagnostics.Stopwatch.StartNew()

                    let bearer =
                        src.headers ()
                        |> List.tryFind (fun (k, _) -> k = "Authorization")
                        |> Option.map snd

                    sw.Stop()

                    Expect.isTrue
                        (sw.Elapsed.TotalSeconds < 10.0)
                        (sprintf
                            "acquireLock bailed fast on the permanent error (took %.1fs, far under the 30s backstop)"
                            sw.Elapsed.TotalSeconds)

                    Expect.equal
                        bearer
                        (Some("Bearer " + fresh))
                        "the refresh still happened best-effort without the lock"
                else
                    skiptest "directory permissions do not deny writes in this process"
            finally
                File.SetUnixFileMode(dir, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth backs off a TRANSIENT refresh failure (does not re-hit the token endpoint on the very next 401)`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct"}}""" stale
    )

    let calls = ref 0

    let fakeRefresh (_: string) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.TransientFailure "network blip") // a retryable failure (network/5xx/429)

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        src.onUnauthorized () // 1st 401 → attempts a refresh (transient fail) → starts the exponential backoff (~2s)
        src.onUnauthorized () // 2nd 401 immediately → within the backoff window → must NOT re-hit the token endpoint

        Expect.equal
            calls.Value
            1
            "a transient failure backs off — the token endpoint isn't re-POSTed within the backoff window (no hammering)"
    | None -> failwith "expected a source"

let ``CodexAuth marks a PERMANENT refresh failure dead (stops re-POSTing) and surfaces an actionable re-login error``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct" // near expiry → a refresh is needed, and the access token is not usable

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct"}}""" stale
    )

    let calls = ref 0

    let fakeRefresh (_: string) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.PermanentFailure "invalid_grant") // the refresh token is repudiated (revoked / re-logged-in elsewhere)

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        // the first header build needs a refresh → it fails PERMANENTLY → the token is marked dead and (being unusable) the
        // source surfaces an ACTIONABLE error rather than emitting a bearer that can only 401
        let msg =
            try
                src.headers () |> ignore
                ""
            with ModelCommon.ProviderUnauthorized m ->
                m

        Expect.stringContains
            msg
            "codex login"
            "a permanently-dead session surfaces an actionable re-login error (not a silent 401)"

        src.onUnauthorized () // a later 401 must NOT re-POST the known-dead refresh token

        Expect.equal
            calls.Value
            1
            "the dead refresh token is POSTed once, then never again (no hammering auth.openai.com with a revoked token)"
    | None -> failwith "expected a source"

let ``CodexAuth.parse rejects an account-less session (an empty account id could only 401)`` () =
    // access + refresh present, but NO account_id file field AND no chatgpt_account_id claim in the JWT
    let noAcctJwt =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (sprintf """{"exp":%d}""" (farUnix ()))
        + ".sig"

    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")

    File.WriteAllText(
        path,
        sprintf """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt"}}""" noAcctJwt
    )

    Expect.isNone
        (CodexAuth.parse (File.ReadAllText path))
        "no resolvable account id → not a usable session (would send an empty chatgpt-account-id)"

    Expect.isFalse (CodexAuth.available path) "an invalid session is unavailable to provider resolution"

let ``CodexAuth.createSourceWith refreshes with the IN-MEMORY token, adopts + persists it, never the on-disk (revoked) token``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_X" // near expiry → a refresh is needed on the first header build

    File.WriteAllText(
        path,
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"access_token":"%s","refresh_token":"rt-mem","account_id":"acct_X"}}"""
            stale
    )

    let called = Collections.Generic.List<string>()
    let fresh = fakeJwt (farUnix ()) "acct_X"

    let fakeRefresh (rt: string) =
        called.Add rt
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        // codex (or a failed earlier persist) leaves a DIFFERENT, possibly-revoked refresh token on disk; the in-memory
        // one must be used. Disk access is still near-expiry so it is not adopted, forcing the refresh branch.
        File.WriteAllText(
            path,
            sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-DISK-REVOKED","account_id":"acct_X"}}""" stale
        )

        let bearer =
            src.headers ()
            |> List.tryFind (fun (k, _) -> k = "Authorization")
            |> Option.map snd

        Expect.sequenceEqual
            (List.ofSeq called)
            [ "rt-mem" ]
            "refresh uses the IN-MEMORY refresh token, never the on-disk (revoked) one — the anti-brick invariant"

        Expect.equal bearer (Some("Bearer " + fresh)) "the refreshed access token is adopted for the request"
        use doc = JsonDocument.Parse(File.ReadAllText path)
        let tk = doc.RootElement.GetProperty "tokens"

        Expect.equal
            (tk.GetProperty("access_token").GetString())
            fresh
            "the fresh access token is persisted back (so codex/next start see it)"

        Expect.equal (tk.GetProperty("refresh_token").GetString()) "rt-A" "the rotated refresh token is persisted"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth.createSourceWith keeps the stale token when a needed refresh fails (surfaces a real 401, never throws or bricks)``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_X"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-mem","account_id":"acct_X"}}""" stale
    )

    let fakeRefreshFails (_: string) =
        Task.FromResult(CodexAuth.TransientFailure "network")

    match CodexAuth.createSourceWith fakeRefreshFails path "galatea" with
    | Some src ->
        let bearer =
            src.headers ()
            |> List.tryFind (fun (k, _) -> k = "Authorization")
            |> Option.map snd

        Expect.equal
            bearer
            (Some("Bearer " + stale))
            "a transient refresh failure keeps the stale token so the call surfaces a real 401 — it never throws and never fabricates a session"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth.createSourceWith backfills the account id from the prior token when a refresh omits it`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_KEEP"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-mem","account_id":"acct_KEEP"}}""" stale
    )
    // the refreshed access token carries NO account-id claim, and the refreshed Tokens has accountId="" — the source must
    // backfill from the prior token so the chatgpt-account-id header is never emitted empty
    let freshNoAcct =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (sprintf """{"exp":%d}""" (farUnix ()))
        + ".sig"

    let fakeRefresh (_: string) =
        Task.FromResult(CodexAuth.Refreshed(mkTokens freshNoAcct "rt-A" ""))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let hs = src.headers () |> Map.ofList

        Expect.equal
            (Map.tryFind "chatgpt-account-id" hs)
            (Some "acct_KEEP")
            "the account id is backfilled from the prior token when the refresh omits it"

        Expect.equal
            (Map.tryFind "Authorization" hs)
            (Some("Bearer " + freshNoAcct))
            "the refreshed access token is still adopted"
    | None -> failwith "expected a source"

let ``CodexAuth.createSourceWith collapses concurrent header builds on one source to a single refresh`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_X"

    File.WriteAllText(
        path,
        sprintf """{"tokens":{"access_token":"%s","refresh_token":"rt-mem","account_id":"acct_X"}}""" stale
    )

    let calls = ref 0
    let fresh = fakeJwt (farUnix ()) "acct_X"

    let fakeRefresh (_: string) =
        System.Threading.Interlocked.Increment calls |> ignore
        System.Threading.Thread.Sleep 50 // widen the window so a non-serialized impl would double-refresh
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        // 8 concurrent header builds on ONE source collapse to a single refresh (gate + lock + re-read together); the
        // cross-process case is proved separately by the two-sources test above.
        let bearers =
            Array.Parallel.init 8 (fun _ ->
                src.headers ()
                |> List.tryFind (fun (k, _) -> k = "Authorization")
                |> Option.map snd)

        Expect.equal calls.Value 1 "8 concurrent header builds trigger exactly one refresh"

        Expect.isTrue
            (bearers |> Array.forall (fun r -> r = Some("Bearer " + fresh)))
            "every concurrent call receives the single refreshed token"
    | None -> failwith "expected a source"

let ``CodexAuth.writeBack creates a fresh file when absent, and refuses to clobber an unparseable existing file`` () =
    let dir = tmpDir ()
    // absent target → created with the tokens
    let p1 = Path.Combine(dir, "fresh.json")
    CodexAuth.writeBack p1 (mkTokens "acc-a" "rt-a" "acct")
    use d1 = JsonDocument.Parse(File.ReadAllText p1)

    Expect.equal
        (d1.RootElement.GetProperty("tokens").GetProperty("access_token").GetString())
        "acc-a"
        "an absent target is created with the tokens"

    if not (OperatingSystem.IsWindows()) then
        let leaked =
            File.GetUnixFileMode p1
            &&& (UnixFileMode.GroupRead
                 ||| UnixFileMode.GroupWrite
                 ||| UnixFileMode.GroupExecute
                 ||| UnixFileMode.OtherRead
                 ||| UnixFileMode.OtherWrite
                 ||| UnixFileMode.OtherExecute)

        Expect.equal
            leaked
            UnixFileMode.None
            "a freshly created credential file is owner-only (0600), not world-readable"
    // present-but-unparseable (codex mid-write / partial read) → left EXACTLY as-is, never overwritten with a stripped-down object
    let p2 = Path.Combine(dir, "bad.json")
    let original = "{ not json — codex mid-write"
    File.WriteAllText(p2, original)
    CodexAuth.writeBack p2 (mkTokens "acc-b" "rt-b" "acct")

    Expect.equal
        (File.ReadAllText p2)
        original
        "an unparseable existing file is left untouched (codex's fields are never dropped)"

    Expect.isEmpty (Directory.GetFiles(dir, "*.tmp")) "no orphaned temp files after either path"

let ``CodexAuth.writeBack keeps an existing account_id when the new tokens carry none`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    File.WriteAllText(path, """{"tokens":{"access_token":"old","refresh_token":"rt","account_id":"acct_KEEP"}}""")
    CodexAuth.writeBack path (mkTokens "new" "rt2" "") // empty account id
    use doc = JsonDocument.Parse(File.ReadAllText path)
    let tk = doc.RootElement.GetProperty "tokens"

    Expect.equal
        (tk.GetProperty("account_id").GetString())
        "acct_KEEP"
        "an empty new account id does not erase the existing one"

    Expect.equal (tk.GetProperty("access_token").GetString()) "new" "the access token is still updated"

let ``CodexAuth.defaultAuthPath falls back to ~/.codex/auth.json when CODEX_HOME is unset or empty`` () =
    let prev = Environment.GetEnvironmentVariable "CODEX_HOME"
    let expectedTail = Path.Combine(".codex", "auth.json")

    try
        Environment.SetEnvironmentVariable("CODEX_HOME", null)
        Expect.isTrue ((CodexAuth.defaultAuthPath ()).EndsWith expectedTail) "unset CODEX_HOME → ~/.codex/auth.json"
        Environment.SetEnvironmentVariable("CODEX_HOME", "")
        Expect.isTrue ((CodexAuth.defaultAuthPath ()).EndsWith expectedTail) "empty CODEX_HOME → ~/.codex/auth.json"
    finally
        Environment.SetEnvironmentVariable("CODEX_HOME", prev)

let ``CodexAuth.defaultAuthPath normalizes absolute CODEX_HOME and rejects relative roots`` () =
    let prev = Environment.GetEnvironmentVariable "CODEX_HOME"
    let root = Path.Combine(tmpDir (), "nested", "..", "codex-home")

    try
        Environment.SetEnvironmentVariable("CODEX_HOME", root)

        Expect.equal
            (CodexAuth.defaultAuthPath ())
            (Path.Combine(Path.GetFullPath root, "auth.json"))
            "an absolute environment override is normalized"

        for relative in [ "codex-home"; "."; "   " ] do
            Environment.SetEnvironmentVariable("CODEX_HOME", relative)

            Expect.throws
                (fun () -> CodexAuth.defaultAuthPath () |> ignore)
                "a non-empty CODEX_HOME must never select credentials through the process working directory"
    finally
        Environment.SetEnvironmentVariable("CODEX_HOME", prev)

let ``Config rejects a keyed provider without keyEnv`` () =
    Expect.throws
        (fun () ->
            Config.parse
                """{"model":{"active":"o","providers":{"o":{"kind":"openai","model":"m","contextWindow":200000}}}}"""
            |> ignore)
        "a keyed provider cannot cross the typed boundary without a credential source"

let ``CodexAuth.onUnauthorized never adopts an OLDER on-disk token (anti-brick on 401)`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let far = DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds()
    let a0 = fakeJwt far "acct" // an older token that is still USABLE (future exp) — the hazard case

    let write t =
        File.WriteAllText(
            path,
            sprintf """{"tokens":{"access_token":"%s","refresh_token":"R0","account_id":"acct"}}""" t
        )

    write a0
    let calls = ref 0

    let fakeRefresh (_: string) =
        System.Threading.Interlocked.Increment calls |> ignore
        let exp = far + 1000000L * int64 calls.Value // each refresh yields a STRICTLY later expiry, as real tokens do

        Task.FromResult(
            CodexAuth.Refreshed(
                { accessToken = fakeJwt exp "acct"
                  refreshToken = "R-new"
                  accountId = "acct"
                  expiresAt = DateTimeOffset.FromUnixTimeSeconds exp }
                : CodexAuth.Tokens
            )
        )

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        // 1st 401: disk == current (nothing newer to adopt) → force a refresh; the in-memory token now leads disk in expiry
        src.onUnauthorized ()
        Expect.equal calls.Value 1 "first 401 forced a refresh (disk == current)"
        // simulate disk frozen BEHIND memory (writeBack failed, or a peer wrote an older-but-usable token): put a0 back
        write a0
        // 2nd 401: the on-disk token is OLDER than the in-memory one → must NOT be adopted (its refresh token is revoked →
        // that would brick); force a fresh refresh forward instead
        src.onUnauthorized ()

        let bearer =
            src.headers ()
            |> List.tryFind (fun (k, _) -> k = "Authorization")
            |> Option.map snd
            |> Option.defaultValue ""

        Expect.notEqual bearer ("Bearer " + a0) "onUnauthorized must NOT revert to the older on-disk token (anti-brick)"

        Expect.equal
            calls.Value
            2
            "it refreshed forward via the in-memory token instead of adopting the stale disk token"
    | None -> failwith "expected a source"

let ``the openai-chatgpt path keys prompt_cache_key by session (parallel-safe), not by the frame`` () =
    // responsesBodyWith uses the given key verbatim as the routing key (the openai-chatgpt path passes a per-session id),
    // while responsesBody derives it from the frame (the api-key path).
    let bySession =
        OpenAiResponses.responsesBodyWith
            "sess-xyz"
            "m"
            "sys"
            []
            (OpenAiResponses.responsesTools (ToolCatalog.create []))
            None
            None

    Expect.stringContains
        bySession
        "\"prompt_cache_key\":\"sess-xyz\""
        "the explicit per-session key is used verbatim as the cache-routing key"

    let byFrame =
        OpenAiResponses.responsesBody "m" "sys" [] (OpenAiResponses.responsesTools (ToolCatalog.create [])) None None

    Expect.isFalse (byFrame.Contains "\"prompt_cache_key\":\"sess-xyz\"") "the frame path does not use the session key"
    // two Sources over the same auth.json mint DISTINCT session ids → distinct routing keys, so parallel instances don't
    // funnel onto one cache-routing key (the whole point for heavy parallelism)
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    File.WriteAllText(path, authJson (fakeJwt (farUnix ()) "acct_X"))
    let s1 = CodexAuth.createSource 4096 path "galatea" |> Option.get
    let s2 = CodexAuth.createSource 4096 path "galatea" |> Option.get
    Expect.notEqual s1.sessionId "" "a session id is present"

    Expect.notEqual
        s1.sessionId
        s2.sessionId
        "each Source mints its own session id → parallel instances get independent routing keys"

let ``the openai-chatgpt kind targets the ChatGPT Codex backend by default`` () =
    Expect.equal
        (ModelRegistry.defaultBaseUrl OpenAiChatGptKind)
        "https://chatgpt.com/backend-api/codex"
        "the subscription kind hits the ChatGPT Codex backend, not api.openai.com"

let ``resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    File.WriteAllText(path, authJson (fakeJwt 1893456000L "acct_ABC")) // far-future exp → a valid, non-expired session

    let cfg =
        Config.parse (
            sprintf
                """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"authFile":%s}}}}"""
                (JsonSerializer.Serialize path)
        )

    let r = ModelRegistry.resolve cfg
    Expect.isTrue r.canUseProvider "a present codex session + contextWindow → the provider is usable (not the stub)"
    Expect.equal r.activeKindName (Some "openai-chatgpt") "the active kind is recognized at resolve time"
    // A missing session remains an explicit readiness error for Program/fromConfig.
    let absent = Path.Combine(tmpDir (), "absent", "auth.json")

    let cfgNo =
        Config.parse (
            sprintf
                """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"authFile":%s}}}}"""
                (JsonSerializer.Serialize absent)
        )

    Expect.isFalse (ModelRegistry.resolve cfgNo).canUseProvider "no codex session makes the selection unavailable"

let ``fromConfig rejects openai-chatgpt with no codex session`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let absent = Path.Combine(tmpDir (), "nope.json")

    let cfg =
        Config.parse (
            sprintf
                """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"authFile":%s}}}}"""
                (JsonSerializer.Serialize absent)
        )

    Expect.throws
        (fun () -> modelFromConfig blobs ignore cfg |> ignore)
        "an explicit subscription selection cannot silently become the stub"

let ``fromConfig constructs keyless openai-chatgpt from the codex session`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let path = Path.Combine(tmpDir (), "auth.json")
    File.WriteAllText(path, authJson (fakeJwt (farUnix ()) "acct_from_file"))

    let cfg =
        Config.parse (
            sprintf
                """{"model":{"active":"sub","providers":{"sub":{"kind":"openai-chatgpt","model":"gpt-5.5","contextWindow":256000,"authFile":%s}}}}"""
                (JsonSerializer.Serialize path)
        )

    let model = modelFromConfig blobs ignore cfg
    Expect.equal model.binding.provider "openai-chatgpt" "the keyless subscription provider is constructed"
    Expect.equal model.binding.identity (ModelIdentity "gpt-5.5") "the selected model is bound"

let tests =
    testList
        "Galatea.App.ProviderAdapterTests"
        [ testList
              "unit"
              [ testCase
                    "openai-chatgpt surfaces a 401 after one model HTTP dispatch"
                    ``openai-chatgpt surfaces a 401 after one model HTTP dispatch``
                testCase
                    "CodexAuth decodes the JWT exp and the ChatGPT account id from the access token"
                    ``CodexAuth decodes the JWT exp and the ChatGPT account id from the access token``
                testCase
                    "CodexAuth.parse reads a ChatGPT session and ignores an api-key-only auth.json"
                    ``CodexAuth.parse reads a ChatGPT session and ignores an api-key-only auth.json``
                testCase
                    "CodexAuth.available and defaultAuthPath honor CODEX_HOME"
                    ``CodexAuth.available and defaultAuthPath honor CODEX_HOME``
                testCase
                    "CodexAuth.refreshBody carries the first-party client id and the refresh grant"
                    ``CodexAuth.refreshBody carries the first-party client id and the refresh grant``
                testCase
                    "CodexAuth.createSource builds subscription headers and binds reasoning to the stable account id"
                    ``CodexAuth.createSource builds subscription headers and binds reasoning to the stable account id``
                testCase
                    "CodexAuth.parse tolerates a ChatGPT session whose access token carries no exp (available, but treated as expired)"
                    ``CodexAuth.parse tolerates a ChatGPT session whose access token carries no exp (available, but treated as expired)``
                testCase
                    "CodexAuth.parseRefreshResponse covers its branches (valid, refresh fallback, empty access, malformed, no-exp expiry)"
                    ``CodexAuth.parseRefreshResponse covers its branches (valid, refresh fallback, empty access, malformed, no-exp expiry)``
                testCase
                    "CodexAuth.writeBack updates the tokens, preserves every other field, is owner-only, and leaves no temp"
                    ``CodexAuth.writeBack updates the tokens, preserves every other field, is owner-only, and leaves no temp``
                testCase
                    "CodexAuth.createSource adopts a fresher on-disk token per call (rotation pickup) while the binding key stays stable"
                    ``CodexAuth.createSource adopts a fresher on-disk token per call (rotation pickup) while the binding key stays stable``
                testCase
                    "CodexAuth.createSource does not adopt a fresher on-disk token from a different account"
                    ``CodexAuth.createSource does not adopt a fresher on-disk token from a different account``
                testCase
                    "CodexAuth refuses a refresh response for a different account before building headers"
                    ``CodexAuth refuses a refresh response for a different account before building headers``
                testCase
                    "CodexAuth JWT decode is total on a non-object payload (array/scalar → no exp, no account id, no throw)"
                    ``CodexAuth JWT decode is total on a non-object payload (array/scalar → no exp, no account id, no throw)``
                testCase
                    "CodexAuth: two sources sharing one auth.json serialize refresh via the cross-process lock (a single refresh)"
                    ``CodexAuth: two sources sharing one auth.json serialize refresh via the cross-process lock (a single refresh)``
                testCase
                    "CodexAuth.createSourceWith bails the lock fast on a permanent error and refreshes best-effort (no ~30s stall)"
                    ``CodexAuth.createSourceWith bails the lock fast on a permanent error and refreshes best-effort (no ~30s stall)``
                testCase
                    "CodexAuth.parse rejects an account-less session (an empty account id could only 401)"
                    ``CodexAuth.parse rejects an account-less session (an empty account id could only 401)``
                testCase
                    "CodexAuth.createSourceWith refreshes with the IN-MEMORY token, adopts + persists it, never the on-disk (revoked) token"
                    ``CodexAuth.createSourceWith refreshes with the IN-MEMORY token, adopts + persists it, never the on-disk (revoked) token``
                testCase
                    "CodexAuth.createSourceWith keeps the stale token when a needed refresh fails (surfaces a real 401, never throws or bricks)"
                    ``CodexAuth.createSourceWith keeps the stale token when a needed refresh fails (surfaces a real 401, never throws or bricks)``
                testCase
                    "CodexAuth.createSourceWith backfills the account id from the prior token when a refresh omits it"
                    ``CodexAuth.createSourceWith backfills the account id from the prior token when a refresh omits it``
                testCase
                    "CodexAuth.createSourceWith collapses concurrent header builds on one source to a single refresh"
                    ``CodexAuth.createSourceWith collapses concurrent header builds on one source to a single refresh``
                testCase
                    "CodexAuth.writeBack creates a fresh file when absent, and refuses to clobber an unparseable existing file"
                    ``CodexAuth.writeBack creates a fresh file when absent, and refuses to clobber an unparseable existing file``
                testCase
                    "CodexAuth.writeBack keeps an existing account_id when the new tokens carry none"
                    ``CodexAuth.writeBack keeps an existing account_id when the new tokens carry none``
                testCase
                    "CodexAuth.defaultAuthPath falls back to ~/.codex/auth.json when CODEX_HOME is unset or empty"
                    ``CodexAuth.defaultAuthPath falls back to ~/.codex/auth.json when CODEX_HOME is unset or empty``
                testCase
                    "CodexAuth.defaultAuthPath normalizes absolute CODEX_HOME and rejects relative roots"
                    ``CodexAuth.defaultAuthPath normalizes absolute CODEX_HOME and rejects relative roots``
                testCase
                    "Config rejects a keyed provider without keyEnv"
                    ``Config rejects a keyed provider without keyEnv``
                testCase
                    "CodexAuth.onUnauthorized never adopts an OLDER on-disk token (anti-brick on 401)"
                    ``CodexAuth.onUnauthorized never adopts an OLDER on-disk token (anti-brick on 401)``
                testCase
                    "CodexAuth backs off a TRANSIENT refresh failure (does not re-hit the token endpoint on the very next 401)"
                    ``CodexAuth backs off a TRANSIENT refresh failure (does not re-hit the token endpoint on the very next 401)``
                testCase
                    "CodexAuth marks a PERMANENT refresh failure dead (stops re-POSTing) and surfaces an actionable re-login error"
                    ``CodexAuth marks a PERMANENT refresh failure dead (stops re-POSTing) and surfaces an actionable re-login error``
                testCase
                    "the openai-chatgpt path keys prompt_cache_key by session (parallel-safe), not by the frame"
                    ``the openai-chatgpt path keys prompt_cache_key by session (parallel-safe), not by the frame``
                testCase
                    "the openai-chatgpt kind targets the ChatGPT Codex backend by default"
                    ``the openai-chatgpt kind targets the ChatGPT Codex backend by default``
                testCase
                    "renderSystem renders the framed system verbatim"
                    ``renderSystem renders the framed system verbatim``
                testCase
                    "openAiMessages lays out native multi-message and pairs a ToolCall to its ToolResult by the shell's ToolCallId"
                    ``openAiMessages lays out native multi-message and pairs a ToolCall to its ToolResult by the shell's ToolCallId``
                testCase
                    "openAiMessages replays structured refusal and exact provider tool ids from continuation"
                    ``openAiMessages replays structured refusal and exact provider tool ids from continuation``
                testCase
                    "anthropicMessages renders the frame as the system field and pairs tool_use to tool_result by ToolCallId"
                    ``anthropicMessages renders the frame as the system field and pairs tool_use to tool_result by ToolCallId``
                testCase
                    "Anthropic marks unsuccessful tool outcomes as native tool errors"
                    ``Anthropic marks unsuccessful tool outcomes as native tool errors``
                testCase
                    "native tool definitions render every catalog tool (incl. built-in tools); tools omitted when empty"
                    ``native tool definitions render every catalog tool (incl. built-in tools); tools omitted when empty``
                testCase
                    "a tool's advertised parameter schema is rendered on the wire (Some), else accept-any (None) — all three dialects"
                    ``a tool's advertised parameter schema is rendered on the wire (Some), else accept-any (None) — all three dialects``
                testCase
                    "provider rendering rejects malformed tool arguments and schemas before request construction"
                    ``provider rendering rejects malformed tool arguments and schemas before request construction``
                testCase
                    "every built-in tool advertises a well-formed JSON Schema that reaches the wire (no silent accept-any fallback)"
                    ``every built-in tool advertises a well-formed JSON Schema that reaches the wire (no silent accept-any fallback)``
                testCase
                    "max_tokens is owner-provisioned: OpenAI omits it when unset, sends it when set; Anthropic always sends it"
                    ``max_tokens is owner-provisioned: OpenAI omits it when unset, sends it when set; Anthropic always sends it``
                testCase
                    "the Anthropic body uses automatic caching on the official host and a plain request on a gateway"
                    ``the Anthropic body uses automatic caching on the official host and a plain request on a gateway``
                testCase
                    "Anthropic automatic caching preserves the exact message representation"
                    ``Anthropic automatic caching preserves the exact message representation``
                testCase
                    "the Anthropic body sends effort without choosing a thinking mode"
                    ``the Anthropic body sends effort without choosing a thinking mode``
                testCase
                    "Anthropic merges a tool-result message adjacent to a user message into one user message (no consecutive same-role)"
                    ``Anthropic merges a tool-result message adjacent to a user message into one user message (no consecutive same-role)``
                testCase
                    "the OpenAI body carries a stable prompt_cache_key derived from the standing frame"
                    ``the OpenAI body carries a stable prompt_cache_key derived from the standing frame``
                testCase
                    "a tool result image renders natively where supported and keeps a hashed handle in every dialect"
                    ``a tool result image renders natively where supported and keeps a hashed handle in every dialect``
                testCase
                    "provider adapters reject an orphaned tool result instead of silently dropping semantic content"
                    ``provider adapters reject an orphaned tool result instead of silently dropping semantic content``
                testCase
                    "provider adapters reject an orphaned tool call instead of fabricating a result"
                    ``provider adapters reject an orphaned tool call instead of fabricating a result``
                testCase
                    "anthropic continuation replays complete blocks and exact provider tool ids"
                    ``anthropic continuation replays complete blocks and exact provider tool ids``
                testCase
                    "anthropic continuation rejects divergent semantics and duplicate provider tool ids"
                    ``anthropic continuation rejects divergent semantics and duplicate provider tool ids``
                testCase
                    "a window beginning on an assistant message is sent as-is"
                    ``a window beginning on an assistant message is sent as-is``
                testCase
                    "a user message carries its sender (the API has no sender field), and consecutive senders merge into one message"
                    ``a user message carries its sender (the API has no sender field), and consecutive senders merge into one message``
                testCase
                    "an empty assistant reply remains an explicit turn without rendering empty native content"
                    ``an empty assistant reply remains an explicit turn without rendering empty native content``
                testCase
                    "input images carry a copyable handle marker into the native request (so the model can remember them)"
                    ``input images carry a copyable handle marker into the native request (so the model can remember them)``
                testCase
                    "the remember tool keeps an input image via its handle (multimodal authoring)"
                    ``the remember tool keeps an input image via its handle (multimodal authoring)``
                testCase
                    "anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both"
                    ``anthropicAuth uses x-api-key for the official API and Bearer for gateways — never both``
                testCase
                    "stub model echoes honestly and never pretends to be a provider"
                    ``stub model echoes honestly and never pretends to be a provider``
                testCase
                    "extractResponses projects semantics and preserves the complete Responses output for continuation"
                    ``extractResponses projects semantics and preserves the complete Responses output for continuation``
                testCase
                    "responsesInput replays complete output items and uses the provider call id for tool results"
                    ``responsesInput replays complete output items and uses the provider call id for tool results``
                testCase
                    "extractResponses rejects a function call without a usable provider call id"
                    ``extractResponses rejects a function call without a usable provider call id``
                testCase
                    "extractResponses rejects duplicate provider call ids"
                    ``extractResponses rejects duplicate provider call ids``
                testCase
                    "responsesInput rejects continuation artifacts that diverge from accepted semantics"
                    ``responsesInput rejects continuation artifacts that diverge from accepted semantics``
                testCase
                    "extractResponses preserves the authored order of text and function calls"
                    ``extractResponses preserves the authored order of text and function calls``
                testCase
                    "extractResponses preserves a refusal as authored model content"
                    ``extractResponses preserves a refusal as authored model content``
                testCase
                    "extractResponses rejects an unsupported output item instead of erasing it"
                    ``extractResponses rejects an unsupported output item instead of erasing it``
                testCase
                    "responsesInput lays out flat sibling items and pairs a function_call to its output by the shell's ToolCallId"
                    ``responsesInput lays out flat sibling items and pairs a function_call to its output by the shell's ToolCallId``
                testCase
                    "the Responses body: flat tool defs (omitted when empty), owner-provisioned max_output_tokens, instructions omitted when empty, stable cache key"
                    ``the Responses body: flat tool defs (omitted when empty), owner-provisioned max_output_tokens, instructions omitted when empty, stable cache key``
                testCase
                    "the Responses body uses stateless reasoning defaults and only sends configured effort"
                    ``the Responses body uses stateless reasoning defaults and only sends configured effort``
                testCase
                    "responsesInput carries an input image as a native input_image plus a copyable handle marker"
                    ``responsesInput carries an input image as a native input_image plus a copyable handle marker`` ]
          testList
              "integration"
              [ testCase
                    "fromConfig rejects an active provider whose credential is unavailable"
                    ``fromConfig rejects an active provider whose credential is unavailable``
                testCase "Config rejects Anthropic without maxTokens" ``Config rejects Anthropic without maxTokens``
                testCase
                    "fromConfig rejects openai-chatgpt with no codex session"
                    ``fromConfig rejects openai-chatgpt with no codex session``
                testCase
                    "fromConfig constructs keyless openai-chatgpt from the codex session"
                    ``fromConfig constructs keyless openai-chatgpt from the codex session``
                testCase
                    "resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)"
                    ``resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)``
                testCase
                    "Config rejects openai-chatgpt without a contextWindow"
                    ``Config rejects openai-chatgpt without a contextWindow`` ] ]
