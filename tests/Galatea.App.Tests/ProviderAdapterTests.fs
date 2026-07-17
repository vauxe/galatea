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
            None

    Expect.stringContains an "input_schema" "should contain"
    Expect.stringContains an "remember" "should contain"

    Expect.isFalse
        ((Anthropic.anthropicBody "m" "sys" [] (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 None).Contains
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
        [ Anthropic.anthropicBody "m" "sys" [] (Anthropic.anthropicTools cat) 1024 None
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
        Anthropic.anthropicBody "m" "sys" [] (Anthropic.anthropicTools catalog) 1024 None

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
            None

    Expect.stringContains an "\"max_tokens\":4096" "Anthropic always sends max_tokens"

let ``the Anthropic body uses automatic caching as part of its official request shape`` () =
    let blobs = blobsTmp ()

    let msgs = (Anthropic.anthropicMessages blobs [ userMessage "x" "hi" ]).Result

    let body =
        Anthropic.anthropicBody "m" "the frame" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 None

    use document = System.Text.Json.JsonDocument.Parse body
    let root = document.RootElement

    Expect.equal
        (root.GetProperty("cache_control").GetProperty("type").GetString())
        "ephemeral"
        "the Anthropic dialect enables automatic caching at the request level"

    Expect.equal
        (root.GetProperty("system").GetString())
        "the frame"
        "automatic caching does not change the system representation"

    Expect.isFalse
        (root.GetProperty("messages").GetRawText().Contains "cache_control")
        "automatic caching does not inject explicit block breakpoints"

let ``the Anthropic body sends effort without choosing a thinking mode`` () =
    let blobs = blobsTmp ()

    let msgs = (Anthropic.anthropicMessages blobs [ userMessage "x" "hi" ]).Result

    let on =
        Anthropic.anthropicBody "m" "sys" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 2048 (Some "high")

    use onDocument = JsonDocument.Parse on
    let outputConfig = onDocument.RootElement.GetProperty("output_config")
    Expect.equal (outputConfig.GetProperty("effort").GetString()) "high" "effort is nested under output_config"

    Expect.isFalse
        (onDocument.RootElement.TryGetProperty("thinking") |> fst)
        "effort does not guess a model-specific thinking mode"

    let off =
        Anthropic.anthropicBody "m" "sys" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 None

    use offDocument = JsonDocument.Parse off

    Expect.isFalse
        (offDocument.RootElement.TryGetProperty("output_config") |> fst)
        "reasoningEffort None → no output_config field"

let ``Anthropic preserves adjacent tool-result and input messages for the provider to combine`` () =
    let blobs = blobsTmp ()
    // a Tool result message immediately followed by a User input (reachable when a model call returned empty, then a new
    // message arrived). Both render to wire role "user"; the Anthropic API accepts them and defines how consecutive turns
    // are combined, so the adapter keeps the two accepted message boundaries on the wire.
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

    Expect.sequenceEqual roles [ "u"; "a"; "u"; "u" ] "the adapter preserves both accepted user-role messages"

    let body = Json.serialize (List.toArray msgs)
    Expect.stringContains body "tool_result" "the tool result is preserved"
    Expect.stringContains body "and now?" "the following user text is preserved"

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

let ``OpenAI preserves consecutive input turns and folds each sender into its own message`` () =
    let blobs = blobsTmp ()
    // two inputs from different people, journaled back-to-back (one arrived while a model call was in flight)
    let recent = [ userMessage "ada" "hi"; userMessage "bo" "me too" ]
    let chatMessages = (OpenAiChat.openAiMessages blobs recent).Result
    let responsesInput = (OpenAiResponses.responsesInput blobs recent).Result

    Expect.equal (List.length chatMessages) 2 "Chat Completions preserves the two accepted input turns"
    Expect.equal (List.length responsesInput) 2 "Responses preserves the two accepted input turns"

    let body = Json.serialize (List.toArray chatMessages)
    Expect.stringContains body "ada: hi" "the first message keeps its sender attribution"
    Expect.stringContains body "bo: me too" "the second message keeps its sender attribution"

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
        Anthropic.anthropicBody "m" "sys" messages (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 None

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

let ``anthropicAuth uses only the official API key and version headers`` () =
    let headers = Anthropic.anthropicAuth "SECRET" |> Map.ofList

    Expect.equal (Map.tryFind "x-api-key" headers) (Some "SECRET") "the selected API key is sent"
    Expect.equal (Map.tryFind "anthropic-version" headers) (Some "2023-06-01") "the API version is explicit"
    Expect.isFalse (Map.containsKey "Authorization" headers) "the endpoint hostname cannot switch auth schemes"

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


let private b64url (s: string) =
    Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes s).TrimEnd('=').Replace('+', '-').Replace('/', '_')

// A minimal (unsigned) JWT carrying just the claims CodexAuth reads: exp and the ChatGPT account id.
let private fakeJwt (exp: int64) (accountId: string) =
    let header = b64url """{"alg":"none","typ":"JWT"}"""

    let payload =
        b64url (sprintf """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"%s"}}""" exp accountId)

    sprintf "%s.%s.sig" header payload

let private authJson (accessJwt: string) =
    let accountId = CodexAuth.accountIdOf accessJwt

    sprintf
        """{"auth_mode":"chatgpt","OPENAI_API_KEY":"sk-legacy","tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt-123","account_id":"%s"},"last_refresh":"2026-01-01T00:00:00Z"}"""
        accessJwt
        accessJwt
        accountId

let private tokenAuthJson token refreshToken accountId =
    sprintf
        """{"tokens":{"id_token":"%s","access_token":"%s","refresh_token":"%s","account_id":"%s"},"last_refresh":%s}"""
        token
        token
        refreshToken
        accountId
        (JsonSerializer.Serialize(DateTimeOffset.UtcNow.ToString "o"))

// Relative expiries (NOT an absolute year) so no test silently starts hitting the real network once a fixed date passes.
let private farUnix () =
    DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds() // comfortably outside the 5-min window → usable

let private nearUnix () =
    DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120L // inside the 5-min window → not usable

let private mkTokens acc rf acct : CodexAuth.Tokens =
    { idToken = acc
      accessToken = acc
      refreshToken = rf
      accountId = acct
      refreshAfter = CodexAuth.expiryOf acc |> Option.map (fun expires -> expires.AddMinutes -5.0) }

let private sourceAuthorization (source: CodexAuth.Source) = source.authorize ()
let private sourceHeaders source = (sourceAuthorization source).headers

let ``CodexAuth decodes the JWT exp and the ChatGPT account id from the access token`` () =
    let jwt = fakeJwt 1893456000L "acct_ABC" // 2030-01-01

    Expect.equal
        (CodexAuth.expiryOf jwt)
        (Some(DateTimeOffset.FromUnixTimeSeconds 1893456000L))
        "exp decoded from the JWT payload"

    Expect.equal (CodexAuth.accountIdOf jwt) "acct_ABC" "account id decoded from the auth claim"
    // a non-JWT / malformed token yields no exp and no account id (forcing fallback/rejection) — never throws
    Expect.equal (CodexAuth.expiryOf "not-a-jwt") None "a malformed token has no exp"
    Expect.equal (CodexAuth.accountIdOf "not-a-jwt") "" "a malformed token has no account id"

let ``CodexAuth.parse reads a ChatGPT session and ignores an api-key-only auth.json`` () =
    let jwt = fakeJwt 1893456000L "acct_ABC"

    match CodexAuth.parse (authJson jwt) with
    | Some t ->
        Expect.equal t.idToken jwt "the raw identity token is retained for Codex-compatible persistence"
        Expect.equal t.accessToken jwt "access token read from tokens"
        Expect.equal t.refreshToken "rt-123" "refresh token read from tokens"
        Expect.equal t.accountId "acct_ABC" "matching file and token account ids define one authority"
    | None -> failwith "expected a ChatGPT session to parse"
    // account id falls back to the JWT claim when the file omits it
    let noAcctJwt = fakeJwt 1893456000L "acct_JWT"

    let noAcct =
        sprintf
            """{"tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt"},"last_refresh":"2030-01-01T00:00:00Z"}"""
            noAcctJwt
            noAcctJwt

    Expect.equal
        (CodexAuth.parse noAcct |> Option.map (fun t -> t.accountId))
        (Some "acct_JWT")
        "account id derived from the token when the file omits it"

    Expect.isNone
        (CodexAuth.parse (
            sprintf
                """{"tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_OTHER"},"last_refresh":"2030-01-01T00:00:00Z"}"""
                noAcctJwt
                noAcctJwt
        ))
        "conflicting file and token account ids cannot be combined into one credential"

    Expect.isNone
        (CodexAuth.parse (
            sprintf
                """{"tokens":{"access_token":"%s","refresh_token":"rt","account_id":"acct_JWT"},"last_refresh":"2030-01-01T00:00:00Z"}"""
                noAcctJwt
        ))
        "current Codex ChatGPT credentials require an identity token"

    Expect.isNone
        (CodexAuth.parse (
            sprintf
                """{"tokens":{"id_token":"not-a-jwt","access_token":"%s","refresh_token":"rt","account_id":"acct_JWT"},"last_refresh":"2030-01-01T00:00:00Z"}"""
                noAcctJwt
        ))
        "an invalid identity token cannot define a credential principal"

    for conflicting in
        [ sprintf
              """{"auth_mode":"apikey","tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_JWT"},"last_refresh":"2030-01-01T00:00:00Z"}"""
              noAcctJwt
              noAcctJwt
          sprintf
              """{"OPENAI_API_KEY":"sk-owner","tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_JWT"},"last_refresh":"2030-01-01T00:00:00Z"}"""
              noAcctJwt
              noAcctJwt
          sprintf
              """{"auth_mode":"chatgptAuthTokens","tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_JWT"},"last_refresh":"2030-01-01T00:00:00Z"}"""
              noAcctJwt
              noAcctJwt ] do
        Expect.isNone
            (CodexAuth.parse conflicting)
            "residual OAuth tokens cannot override the owner-selected Codex auth mode"
    // an api-key-only auth.json (no tokens object) is NOT a subscription credential
    Expect.equal
        (CodexAuth.parse """{"auth_mode":"apikey","OPENAI_API_KEY":"sk-x"}""")
        None
        "an api-key-only auth.json is not a ChatGPT session"

    Expect.equal (CodexAuth.parse "{ not json") None "malformed auth.json degrades to None, never throws"

let ``CodexAuth.parse rejects malformed identity claim types instead of weakening authority`` () =
    let jwt payload =
        b64url """{"alg":"none"}""" + "." + b64url payload + ".sig"

    let malformedPayloads =
        [ """{"https://api.openai.com/auth":42}"""
          """{"https://api.openai.com/auth":{"chatgpt_plan_type":42,"chatgpt_account_id":"acct_M"}}"""
          """{"https://api.openai.com/auth":{"chatgpt_user_id":42,"chatgpt_account_id":"acct_M"}}"""
          """{"https://api.openai.com/auth":{"chatgpt_account_id":42}}"""
          """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_M","chatgpt_account_is_fedramp":"true"}}"""
          """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_M","chatgpt_account_is_fedramp":true,"chatgpt_account_is_fedramp":false}}"""
          """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_M","chatgpt_user_id":"user_M","chatgpt_plan_type":"business","chatgpt_plan_type":"pro"}}"""
          """{"email":42,"https://api.openai.com/auth":{"chatgpt_account_id":"acct_M"}}"""
          """{"https://api.openai.com/profile":{"email":42},"https://api.openai.com/auth":{"chatgpt_account_id":"acct_M"}}""" ]

    for payload in malformedPayloads do
        Expect.isNone
            (CodexAuth.parse (tokenAuthJson (jwt payload) "rt" "acct_M"))
            "claim type errors that current Codex rejects cannot degrade into a weaker principal or routing policy"

let ``CodexAuth.parse accepts only Codex JWT base64url-no-padding authority`` () =
    let payload suffix =
        sprintf """{"x":"%s","https://api.openai.com/auth":{"chatgpt_account_id":"acct_B64"}}""" suffix

    let standardBase64 (value: string) =
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes value)

    let paddedPayload =
        [ ""; "x"; "xx" ]
        |> List.map (payload >> standardBase64)
        |> List.find _.EndsWith("=")
        |> _.Replace('+', '-').Replace('/', '_')

    let standardAlphabetPayload = standardBase64 (payload "😿")

    Expect.isTrue
        (standardAlphabetPayload.Contains '+' || standardAlphabetPayload.Contains '/')
        "the fixture exercises the standard alphabet rather than only padding"

    let validPayload = payload "valid" |> b64url
    let whitespacePayload = validPayload.Insert(2, " ")
    let header = b64url """{"alg":"none"}"""

    for encoded in [ paddedPayload; standardAlphabetPayload; whitespacePayload ] do
        let token = header + "." + encoded + ".sig"

        Expect.isNone
            (CodexAuth.parse (tokenAuthJson token "rt" "acct_B64"))
            "Codex URL_SAFE_NO_PAD decoding rejects padding, the standard alphabet, and ignored whitespace"

let ``CodexAuth.parse rejects ambiguous credential JSON and non-RFC3339 refresh timestamps`` () =
    let token = fakeJwt (farUnix ()) "acct_JSON"

    let duplicateToken =
        sprintf
            """{"tokens":{"id_token":"%s","access_token":"old","access_token":"%s","refresh_token":"rt","account_id":"acct_JSON"},"last_refresh":"2026-01-01T00:00:00Z"}"""
            token
            token

    let duplicateRoot =
        sprintf
            """{"tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_JSON"},"last_refresh":"2026-01-01T00:00:00Z","last_refresh":"2026-01-02T00:00:00Z"}"""
            token
            token

    let dateOnly =
        sprintf
            """{"tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_JSON"},"last_refresh":"2026-01-01"}"""
            token
            token

    let malformedResidual field value =
        sprintf
            """{"auth_mode":"chatgpt","%s":%s,"tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_JSON"},"last_refresh":"2026-01-01T00:00:00Z"}"""
            field
            value
            token
            token

    let malformed =
        [ duplicateToken
          duplicateRoot
          dateOnly
          malformedResidual "OPENAI_API_KEY" "42"
          malformedResidual "personal_access_token" "42"
          malformedResidual "bedrock_api_key" "42"
          malformedResidual "agent_identity" "42" ]

    for json in malformed do
        Expect.isNone
            (CodexAuth.parse json)
            "Codex serde rejects duplicate fields, non-RFC3339 timestamps, and malformed residual auth fields"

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

let ``CodexAuth.createSource builds subscription headers and binds reasoning to the stable principal`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let jwt = fakeJwt (farUnix ()) "acct_ABC" // usable exp → no refresh, no network
    File.WriteAllText(path, authJson jwt)
    // inject a refresh that fails loudly if reached: a usable token must never trigger a refresh (so this stays offline —
    // a `usable` regression fails fast here instead of firing a real 20s POST to auth.openai.com)
    match CodexAuth.createSourceWith (fun _ -> failwith "no refresh expected: the token is usable") path "galatea" with
    | Some src ->
        // The binding key is the stable ChatGPT principal, not the rotating access token (so replay survives a refresh).
        Expect.stringContains
            src.bindingKey
            "\"account_id\":\"acct_ABC\""
            "reasoning binds to the account-scoped principal"

        let hs = sourceHeaders src |> Map.ofList
        Expect.equal (Map.tryFind "Authorization" hs) (Some("Bearer " + jwt)) "bearer is the ChatGPT access token"
        Expect.equal (Map.tryFind "chatgpt-account-id" hs) (Some "acct_ABC") "the account id header is sent"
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

let ``CodexAuth routes a FedRAMP ChatGPT session through the first-party header`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")

    let jwt =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"acct_F","chatgpt_account_is_fedramp":true}}"""
                (farUnix ())
        )
        + ".sig"

    File.WriteAllText(path, authJson jwt)

    match CodexAuth.createSourceWith (fun _ -> failwith "no refresh expected") path "galatea" with
    | Some source ->
        let headers = sourceHeaders source |> Map.ofList

        Expect.equal
            (Map.tryFind "X-OpenAI-Fedramp" headers)
            (Some "true")
            "Codex routes a FedRAMP ChatGPT workspace with X-OpenAI-Fedramp"

        let ordinary = fakeJwt (farUnix () + 1L) "acct_F"
        File.WriteAllText(path, authJson ordinary)
        let rotatedHeaders = sourceHeaders source |> Map.ofList

        Expect.isFalse
            (Map.containsKey "X-OpenAI-Fedramp" rotatedHeaders)
            "routing follows the current identity token and removes the header after a same-principal rotation"
    | None -> failwith "expected a source from a valid FedRAMP ChatGPT session"

let ``CodexAuth scopes workspace credentials by user fallback and rejects an unidentifiable workspace user`` () =
    let dir = tmpDir ()

    let jwt userField user plan =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"acct_SHARED","%s":"%s","chatgpt_plan_type":"%s"}}"""
                (farUnix ())
                userField
                user
                plan
        )
        + ".sig"

    let source name token =
        let path = Path.Combine(dir, name + ".json")
        File.WriteAllText(path, tokenAuthJson token "rt" "acct_SHARED")

        CodexAuth.createSourceWith (fun _ -> failwith "no refresh expected") path "galatea"
        |> Option.get

    let fallbackUser = source "fallback" (jwt "user_id" "user_A" "business")
    let otherUser = source "other" (jwt "chatgpt_user_id" "user_B" "business")
    let personal = source "personal" (jwt "chatgpt_user_id" "user_A" "pro")

    Expect.notEqual fallbackUser.bindingKey otherUser.bindingKey "the legacy user_id claim still scopes workspace users"

    Expect.notEqual
        fallbackUser.bindingKey
        personal.bindingKey
        "the same account and user cannot carry reasoning across the workspace/personal boundary"

    let unidentified =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"acct_SHARED","chatgpt_plan_type":"business"}}"""
                (farUnix ())
        )
        + ".sig"

    Expect.isNone
        (CodexAuth.parse (tokenAuthJson unidentified "rt" "acct_SHARED"))
        "a shared workspace without a user id cannot define a safe credential principal"

let ``CodexAuth fences a ChatGPT source when login switches users inside a shared workspace`` () =
    let dir = tmpDir ()
    let pathA = Path.Combine(dir, "a.json")
    let pathB = Path.Combine(dir, "b.json")

    let jwt user expires =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"acct_SHARED","chatgpt_user_id":"%s","chatgpt_plan_type":"business"}}"""
                expires
                user
        )
        + ".sig"

    let write path token =
        File.WriteAllText(path, tokenAuthJson token "rt" "acct_SHARED")

    let nearA = jwt "user_A" (nearUnix ())
    let farB = jwt "user_B" (farUnix ())
    write pathA nearA
    write pathB farB

    let calls = ref 0
    let freshA = jwt "user_A" (farUnix () + 1L)

    let refreshA (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore

        Task.FromResult(
            CodexAuth.Refreshed
                { idToken = freshA
                  accessToken = freshA
                  refreshToken = "rt-next"
                  accountId = "acct_SHARED"
                  refreshAfter = CodexAuth.expiryOf freshA |> Option.map (fun expires -> expires.AddMinutes -5.0) }
        )

    let sourceA = CodexAuth.createSourceWith refreshA pathA "galatea" |> Option.get

    let sourceB =
        CodexAuth.createSourceWith (fun _ -> failwith "no refresh expected") pathB "galatea"
        |> Option.get

    Expect.notEqual
        sourceA.bindingKey
        sourceB.bindingKey
        "two users in one workspace are different credential principals for reasoning replay"

    // A peer login changes the file to another user in the same workspace. The old source must stop: refreshing A here
    // would overwrite B's owner-selected login and dispatch outside the immutable model binding.
    write pathA farB
    let switched = File.ReadAllText pathA

    let error =
        try
            sourceHeaders sourceA |> ignore
            None
        with ModelCommon.ProviderUnauthorized detail ->
            Some detail

    Expect.isSome error "a user switch fences the old source"
    Expect.stringContains error.Value "principal changed" "the failure identifies the authority change"
    Expect.equal calls.Value 0 "the old user's refresh token is never spent after the owner changes login"
    Expect.equal (File.ReadAllText pathA) switched "the new user's credential file is left byte-for-byte intact"

let ``CodexAuth does not overwrite a principal switch that races an in-flight refresh`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")

    let jwt user expires =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"acct_SHARED","chatgpt_user_id":"%s","chatgpt_plan_type":"business"}}"""
                expires
                user
        )
        + ".sig"

    let write token refreshToken =
        File.WriteAllText(path, tokenAuthJson token refreshToken "acct_SHARED")

    let nearA = jwt "user_A" (nearUnix ())
    let farA = jwt "user_A" (farUnix ())
    let farB = jwt "user_B" (farUnix () + 1L)
    write nearA "rt-A"
    let calls = ref 0

    let refreshA (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        write farB "rt-B" // owner switches login while the token request is in flight

        Task.FromResult(
            CodexAuth.Refreshed
                { idToken = farA
                  accessToken = farA
                  refreshToken = "rt-A-next"
                  accountId = "acct_SHARED"
                  refreshAfter = CodexAuth.expiryOf farA |> Option.map (fun expires -> expires.AddMinutes -5.0) }
        )

    let source = CodexAuth.createSourceWith refreshA path "galatea" |> Option.get

    Expect.throws
        (fun () -> sourceHeaders source |> ignore)
        "a principal switch after refresh starts still fences the old source"

    Expect.equal calls.Value 1 "the race begins only after the refresh was authorized"
    Expect.stringContains (File.ReadAllText path) "rt-B" "the new user's refresh token survives the race"
    Expect.isFalse (File.ReadAllText(path).Contains "rt-A-next") "the stale source never overwrites the new login"

let ``CodexAuth.parse requires last_refresh and follows its fallback when access token carries no exp`` () =
    let noExpJwt =
        b64url """{"alg":"none"}"""
        + "."
        + b64url """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_NE"}}"""
        + ".sig"

    let json = tokenAuthJson noExpJwt "rt" "acct_NE"

    Expect.isSome
        (CodexAuth.parse json)
        "a session with a no-exp access token still parses (so `available` opens the gate)"

    let withoutLastRefresh =
        sprintf
            """{"tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt","account_id":"acct_NE"}}"""
            noExpJwt
            noExpJwt

    Expect.isNone
        (CodexAuth.parse withoutLastRefresh)
        "Codex cannot expose a managed ChatGPT bearer when last_refresh is absent"

    let refreshAfter = CodexAuth.parse json |> Option.bind _.refreshAfter |> Option.get

    Expect.isTrue
        (refreshAfter > DateTimeOffset.UtcNow.AddDays 7.9
         && refreshAfter < DateTimeOffset.UtcNow.AddDays 8.1)
        "without exp, Codex refreshes eight days after last_refresh"

let ``CodexAuth.parseRefreshResponse merges partial rotations without reusing an old refresh token`` () =
    let jwt = fakeJwt (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 100000L) "acct_R"
    let oldJwt = fakeJwt (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 50000L) "acct_R"

    let current = mkTokens oldJwt "rt-old" "acct_R"

    match
        CodexAuth.parseRefreshResponse
            (sprintf """{"id_token":"%s","access_token":"%s","refresh_token":"rt-new"}""" jwt jwt)
            current
    with
    | Some t ->
        Expect.equal t.idToken jwt "the rotated identity token is read"
        Expect.equal t.accessToken jwt "the new access token is read"
        Expect.equal t.refreshToken "rt-new" "the rotated refresh token is read"
        Expect.equal t.accountId "acct_R" "the account id is decoded from the new access token"
    | None -> failwith "expected a parsed token"

    match CodexAuth.parseRefreshResponse (sprintf """{"access_token":"%s"}""" jwt) current with
    | Some t ->
        Expect.equal t.idToken current.idToken "an omitted identity token preserves the current one"
        Expect.equal t.refreshToken current.refreshToken "an omitted refresh token preserves the submitted one"
    | None -> failwith "expected an access-token rotation"

    match CodexAuth.parseRefreshResponse """{"refresh_token":"rt-only"}""" current with
    | Some t ->
        Expect.equal t.accessToken current.accessToken "a refresh-only rotation preserves the current access token"
        Expect.equal t.idToken current.idToken "a refresh-only rotation preserves the current identity token"
        Expect.equal t.refreshToken "rt-only" "the rotated refresh token is adopted before the old one can be reused"

        Expect.equal
            t.refreshAfter
            current.refreshAfter
            "the existing access-token exp still takes precedence after a refresh-token-only rotation"
    | None -> failwith "expected a partial refresh-token rotation"

    match CodexAuth.parseRefreshResponse (sprintf """{"id_token":"%s"}""" jwt) current with
    | Some t ->
        Expect.equal t.idToken jwt "an identity-only rotation is retained"
        Expect.equal t.accessToken current.accessToken "an identity-only rotation preserves the access token"
        Expect.equal t.refreshToken current.refreshToken "an identity-only rotation preserves the refresh token"
    | None -> failwith "expected a partial identity-token rotation"

    Expect.isNone (CodexAuth.parseRefreshResponse "{}" current) "a success with no token fields is not a rotation"
    Expect.isNone (CodexAuth.parseRefreshResponse "{ not json" current) "malformed response → None"

    Expect.isNone
        (CodexAuth.parseRefreshResponse """{"access_token":42,"refresh_token":"rt-malformed"}""" current)
        "a malformed optional token rejects the whole rotation instead of partially committing it"

    Expect.isNone
        (CodexAuth.parseRefreshResponse """{"access_token":" ","refresh_token":"rt-malformed"}""" current)
        "a present-but-blank token rejects the whole rotation instead of masquerading as omission"

    Expect.isNone
        (CodexAuth.parseRefreshResponse (sprintf """{"id_token":"not-a-jwt","access_token":"%s"}""" jwt) current)
        "an invalid identity token makes the refresh response uncommittable"

    let otherAccount =
        fakeJwt (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 100000L) "acct_OTHER"

    Expect.isNone
        (CodexAuth.parseRefreshResponse (sprintf """{"id_token":"%s","access_token":"%s"}""" otherAccount jwt) current)
        "identity and access tokens for different accounts may not cross the source binding"
    // a fresh access token without an exp claim → Codex's last_refresh + 8 day fallback
    let noExpJwt =
        b64url """{"alg":"none"}"""
        + "."
        + b64url """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_R"}}"""
        + ".sig"

    match
        CodexAuth.parseRefreshResponse (sprintf """{"access_token":"%s","refresh_token":"rt"}""" noExpJwt) current
    with
    | Some t ->
        Expect.isTrue
            (t.refreshAfter
             |> Option.exists (fun refreshAfter -> refreshAfter > DateTimeOffset.UtcNow.AddDays 7.9))
            "a no-exp refreshed token uses the eight-day fallback"
    | None -> failwith "expected a parsed token"

let ``CodexAuth.classifyRefreshResponse only fences credentials that the token authority rejects`` () =
    let current = mkTokens (fakeJwt (farUnix ()) "acct") "rt" "acct"

    match CodexAuth.classifyRefreshResponse 200 """{"refresh_token":"rt-next"}""" current with
    | CodexAuth.Refreshed tokens ->
        Expect.equal tokens.accessToken current.accessToken "partial success preserves the access token"
        Expect.equal tokens.refreshToken "rt-next" "partial success adopts the rotated refresh token"
    | outcome -> failtestf "a valid partial rotation must be committed, got %A" outcome

    match
        CodexAuth.classifyRefreshResponse
            400
            """{"error":{"code":"temporarily_unavailable","message":"try again"}}"""
            current
    with
    | CodexAuth.TransientFailure _ -> ()
    | outcome -> failtestf "an unknown 400 must remain retryable, got %A" outcome

    for body in
        [ """{"error":{"code":"refresh_token_expired"}}"""
          """{"error":"refresh_token_reused"}"""
          """{"code":"refresh_token_invalidated"}""" ] do
        match CodexAuth.classifyRefreshResponse 400 body current with
        | CodexAuth.PermanentFailure _ -> ()
        | outcome -> failtestf "an explicit refresh-token rejection must be fenced, got %A" outcome

    match CodexAuth.classifyRefreshResponse 401 "{}" current with
    | CodexAuth.PermanentFailure _ -> ()
    | outcome -> failtestf "an unauthorized token refresh must be fenced, got %A" outcome

let ``CodexAuth.writeBack updates the tokens, preserves every other field, is owner-only, and leaves no temp`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let oldIdentity = fakeJwt (farUnix ()) "acct_X"
    let newIdentity = fakeJwt (farUnix () + 1L) "acct_X"

    File.WriteAllText(
        path,
        (sprintf
            """{"auth_mode":"chatgpt","OPENAI_API_KEY":"sk-legacy","tokens":{"id_token":"%s","access_token":"old","refresh_token":"rt-old","account_id":"acct_X"},"last_refresh":"2020-01-01T00:00:00Z"}"""
            oldIdentity)
    )

    let expected = CodexAuth.parse (File.ReadAllText path) |> Option.get

    Expect.isTrue
        (CodexAuth.writeBack
            path
            expected
            { idToken = newIdentity
              accessToken = "new-access"
              refreshToken = "rt-new"
              accountId = "acct_X"
              refreshAfter = None })
        "the unchanged credential is replaced"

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

    Expect.equal
        (tk.GetProperty("id_token").GetString())
        newIdentity
        "the refreshed identity token is persisted with the access and refresh tokens"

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

let ``CodexAuth.createSource follows owner-selected same-principal rotations while the binding key stays stable`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let jwtOld = fakeJwt (nearUnix ()) "acct_STABLE"

    File.WriteAllText(path, tokenAuthJson jwtOld "rt-old" "acct_STABLE")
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

        File.WriteAllText(path, tokenAuthJson jwtNew "rt-new" "acct_STABLE")

        let bearer () =
            sourceHeaders src
            |> List.tryFind (fun (k, _) -> k = "Authorization")
            |> Option.map snd

        Expect.equal
            (bearer ())
            (Some("Bearer " + jwtNew))
            "per-call authorization adopts the fresher on-disk token instead of a creation-time snapshot"
        // The owner changes the same principal again. Authority is checked on every dispatch, so the next request follows
        // that rotation even though the in-memory token is still usable.
        let jwtThird = fakeJwt (farUnix ()) "acct_STABLE"

        File.WriteAllText(path, tokenAuthJson jwtThird "rt-3" "acct_STABLE")

        Expect.equal
            (bearer ())
            (Some("Bearer " + jwtThird))
            "each dispatch follows the current owner-selected credential"

        Expect.stringContains
            src.bindingKey
            "\"account_id\":\"acct_STABLE\""
            "the reasoning binding key stays on the stable principal across the token swap"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth.createSource fences a different on-disk account before refresh or dispatch`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_A"

    File.WriteAllText(path, tokenAuthJson stale "rt-old" "acct_A")

    let calls = ref 0
    let refreshed = fakeJwt (farUnix ()) "acct_A"

    let fakeRefresh (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.Refreshed(mkTokens refreshed "rt-new" "acct_A"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let other = fakeJwt (farUnix ()) "acct_B"

        File.WriteAllText(path, tokenAuthJson other "rt-other" "acct_B")

        let error =
            try
                sourceHeaders src |> ignore
                None
            with ModelCommon.ProviderUnauthorized detail ->
                Some detail

        Expect.isSome error "a different account invalidates the source"
        Expect.stringContains error.Value "principal changed" "the failure identifies the immutable binding change"

        Expect.stringContains
            src.bindingKey
            "\"account_id\":\"acct_A\""
            "the reasoning binding stays aligned with the header principal"

        Expect.equal calls.Value 0 "the old account is neither refreshed nor dispatched"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth refuses a refresh response for a different account before building headers`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_A"

    File.WriteAllText(path, tokenAuthJson stale "rt-A" "acct_A")

    let calls = ref 0
    let other = fakeJwt (farUnix ()) "acct_B"

    let fakeRefresh (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.Refreshed(mkTokens other "rt-B" "acct_B"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let error =
            try
                sourceHeaders src |> ignore
                None
            with ModelCommon.ProviderUnauthorized detail ->
                Some detail

        Expect.isSome error "a refresh may not rotate the immutable credential principal"
        Expect.stringContains error.Value "different principal" "the authentication failure names the causal mismatch"

        Expect.stringContains
            src.bindingKey
            "\"account_id\":\"acct_A\""
            "the source remains bound to its initial principal"

        Expect.throws
            (fun () -> sourceHeaders src |> ignore)
            "the rejected refresh token remains fenced until same-principal credentials appear"

        Expect.equal calls.Value 1 "the mismatched refresh token is not retried"
    | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth JWT decode is total on a non-object payload (array/scalar → no exp, no account id, no throw)`` () =
    // a 3-part token whose middle segment base64-decodes to VALID JSON that isn't an object — TryGetProperty would throw on
    // it, so jwtPayload must reject non-objects and the two decoders must degrade to None/"" (→ refresh / reject), not throw
    let arrJwt = b64url """{"alg":"none"}""" + "." + b64url "[1,2,3]" + ".sig"
    let numJwt = b64url """{"alg":"none"}""" + "." + b64url "42" + ".sig"

    for jwt in [ arrJwt; numJwt ] do
        Expect.equal (CodexAuth.expiryOf jwt) None "a non-object JWT payload yields no exp (never throws)"
        Expect.equal (CodexAuth.accountIdOf jwt) "" "a non-object JWT payload yields no account id (never throws)"
    // an out-of-range exp (beyond DateTimeOffset's valid range) degrades to None (forcing last_refresh fallback), never throws
    let hugeExpJwt =
        b64url """{"alg":"none"}""" + "." + b64url """{"exp":99999999999999}""" + ".sig"

    Expect.equal (CodexAuth.expiryOf hugeExpJwt) None "an out-of-range exp is total: None, not an exception"

    let hollowJwt =
        "."
        + b64url (
            sprintf """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":"acct_HOLLOW"}}""" (farUnix ())
        )
        + "."

    Expect.equal (CodexAuth.expiryOf hollowJwt) None "a JWT requires non-empty header and signature segments"
    Expect.equal (CodexAuth.accountIdOf hollowJwt) "" "claims from a structurally invalid JWT are not trusted"

let ``CodexAuth: two sources sharing one auth.json serialize refresh via the cross-process lock (a single refresh)``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_X"

    File.WriteAllText(path, tokenAuthJson stale "rt-mem" "acct_X")

    let calls = ref 0
    let fresh = fakeJwt (farUnix ()) "acct_X"

    let fakeRefresh (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        System.Threading.Thread.Sleep 50 // widen the window so a missing lock would let both refresh
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))
    // two INDEPENDENT sources (separate in-process gates) over the same file — only the .lock + re-read-under-lock can
    // collapse them to a single refresh; the loser re-reads the winner's written token and adopts it.
    let srcA = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get
    let srcB = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get

    let bearerOf (s: CodexAuth.Source) =
        sourceHeaders s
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

let ``CodexAuth.createSourceWith fails closed when the refresh lock is unavailable without stalling`` () =
    if OperatingSystem.IsWindows() then
        () // POSIX dir-permission trick only
    else
        let dir = tmpDir ()
        let path = Path.Combine(dir, "auth.json")
        let stale = fakeJwt (nearUnix ()) "acct_X"

        File.WriteAllText(path, tokenAuthJson stale "rt-mem" "acct_X")

        let fresh = fakeJwt (farUnix ()) "acct_X"

        let calls = ref 0

        let fakeRefresh (_: CodexAuth.Tokens) =
            System.Threading.Interlocked.Increment calls |> ignore
            Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))

        match CodexAuth.createSourceWith fakeRefresh path "galatea" with
        | Some src ->
            // make the directory unwritable so the .lock file cannot be created → acquireLock must bail IMMEDIATELY on the
            // permanent error (not spin toward the ~30s backstop). Without coordination/persistence, refresh must not run.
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

                    let error =
                        try
                            sourceHeaders src |> ignore
                            None
                        with ModelCommon.ProviderUnauthorized detail ->
                            Some detail

                    sw.Stop()

                    Expect.isTrue
                        (sw.Elapsed.TotalSeconds < 10.0)
                        (sprintf
                            "acquireLock bailed fast on the permanent error (took %.1fs, far under the 30s backstop)"
                            sw.Elapsed.TotalSeconds)

                    Expect.isSome error "an uncoordinated refresh is refused"

                    Expect.equal
                        calls.Value
                        0
                        "the refresh token is not spent when its rotation cannot be persisted safely"
                else
                    skiptest "directory permissions do not deny writes in this process"
            finally
                File.SetUnixFileMode(dir, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        | None -> failwith "expected a source from a valid ChatGPT session"

let ``CodexAuth keeps a transient refresh failure retryable without fencing the credential`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct"

    File.WriteAllText(path, tokenAuthJson stale "rt" "acct")

    let calls = ref 0

    let fakeRefresh (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.TransientFailure "network blip") // a retryable failure (network/5xx/429)

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let firstAuthorization = sourceAuthorization src

        let firstBearer =
            firstAuthorization.headers
            |> List.find (fun (name, _) -> name = "Authorization")
            |> snd

        firstAuthorization.onUnauthorized |> Option.iter (fun recover -> recover ())

        let laterBearer =
            sourceHeaders src |> List.find (fun (name, _) -> name = "Authorization") |> snd

        Expect.equal calls.Value 3 "Codex-style transient failures remain retryable at the later Runtime-owned attempt"

        Expect.equal firstBearer ("Bearer " + stale) "a proactive transient failure retains the current credential"
        Expect.equal laterBearer firstBearer "a later transient failure still does not invent or brick a credential"
    | None -> failwith "expected a source"

let ``CodexAuth marks a PERMANENT refresh failure dead (stops re-POSTing) and surfaces an actionable re-login error``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct" // near expiry → a refresh is needed, and the access token is not usable

    File.WriteAllText(path, tokenAuthJson stale "rt" "acct")

    let calls = ref 0

    let fakeRefresh (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.PermanentFailure "refresh_token_invalidated") // the authority explicitly revoked it

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        // the first header build needs a refresh → it fails PERMANENTLY → the token is marked dead and (being unusable) the
        // source surfaces an ACTIONABLE error rather than emitting a bearer that can only 401
        let msg =
            try
                sourceHeaders src |> ignore
                ""
            with ModelCommon.ProviderUnauthorized m ->
                m

        Expect.stringContains
            msg
            "codex login"
            "a permanently-dead session surfaces an actionable re-login error (not a silent 401)"

        Expect.throws
            (fun () -> sourceHeaders src |> ignore)
            "a later attempt remains fenced without re-POSTing the known-dead refresh token"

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
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"id_token":"%s","access_token":"%s","refresh_token":"rt"},"last_refresh":"2030-01-01T00:00:00Z"}"""
            noAcctJwt
            noAcctJwt
    )

    Expect.isNone
        (CodexAuth.parse (File.ReadAllText path))
        "no resolvable account id → not a usable session (would send an empty chatgpt-account-id)"

    Expect.isFalse (CodexAuth.available path) "an invalid session is unavailable to provider resolution"

let ``CodexAuth.createSourceWith refreshes and persists the owner-selected same-principal token`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_X" // near expiry → a refresh is needed on the first header build

    File.WriteAllText(path, tokenAuthJson stale "rt-mem" "acct_X")

    let called = Collections.Generic.List<string>()
    let fresh = fakeJwt (farUnix ()) "acct_X"

    let fakeRefresh (tokens: CodexAuth.Tokens) =
        called.Add tokens.refreshToken
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        // Codex rotates the same principal before dispatch. The file is the authority source, so its refresh token wins
        // over the creation-time snapshot and is the one whose result may be persisted.
        File.WriteAllText(path, tokenAuthJson stale "rt-owner" "acct_X")

        let bearer =
            sourceHeaders src
            |> List.tryFind (fun (k, _) -> k = "Authorization")
            |> Option.map snd

        Expect.sequenceEqual
            (List.ofSeq called)
            [ "rt-owner" ]
            "refresh uses the current owner-selected token, not the creation-time snapshot"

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

    File.WriteAllText(path, tokenAuthJson stale "rt-mem" "acct_X")

    let fakeRefreshFails (_: CodexAuth.Tokens) =
        Task.FromResult(CodexAuth.TransientFailure "network")

    match CodexAuth.createSourceWith fakeRefreshFails path "galatea" with
    | Some src ->
        let bearer =
            sourceHeaders src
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

    File.WriteAllText(path, tokenAuthJson stale "rt-mem" "acct_KEEP")
    // the refreshed access token carries NO account-id claim, and the refreshed Tokens has accountId="" — the source must
    // backfill from the prior token so the chatgpt-account-id header is never emitted empty
    let freshNoAcct =
        b64url """{"alg":"none"}"""
        + "."
        + b64url (sprintf """{"exp":%d}""" (farUnix ()))
        + ".sig"

    let fakeRefresh (_: CodexAuth.Tokens) =
        Task.FromResult(CodexAuth.Refreshed(mkTokens freshNoAcct "rt-A" ""))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let hs = sourceHeaders src |> Map.ofList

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

    File.WriteAllText(path, tokenAuthJson stale "rt-mem" "acct_X")

    let calls = ref 0
    let fresh = fakeJwt (farUnix ()) "acct_X"

    let fakeRefresh (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        System.Threading.Thread.Sleep 50 // widen the window so a non-serialized impl would double-refresh
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "rt-A" "acct_X"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        // 8 concurrent header builds on ONE source collapse to a single refresh (gate + lock + re-read together); the
        // cross-process case is proved separately by the two-sources test above.
        let bearers =
            Array.Parallel.init 8 (fun _ ->
                sourceHeaders src
                |> List.tryFind (fun (k, _) -> k = "Authorization")
                |> Option.map snd)

        Expect.equal calls.Value 1 "8 concurrent header builds trigger exactly one refresh"

        Expect.isTrue
            (bearers |> Array.forall (fun r -> r = Some("Bearer " + fresh)))
            "every concurrent call receives the single refreshed token"
    | None -> failwith "expected a source"

let ``CodexAuth unauthorized recovery uses the exact persisted no-exp credential snapshot`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct_NE"

    let noExp =
        b64url """{"alg":"none"}"""
        + "."
        + b64url """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct_NE"}}"""
        + ".sig"

    File.WriteAllText(path, tokenAuthJson stale "rt-old" "acct_NE")
    let calls = ref 0

    let fakeRefresh (_: CodexAuth.Tokens) =
        let call = System.Threading.Interlocked.Increment calls

        if call = 1 then
            Task.FromResult(
                CodexAuth.Refreshed
                    { idToken = noExp
                      accessToken = noExp
                      refreshToken = "rt-next"
                      accountId = "acct_NE"
                      refreshAfter = Some(DateTimeOffset.UtcNow.AddDays 8.0) }
            )
        else
            Task.FromResult(CodexAuth.TransientFailure "network blip")

    let source = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get
    let authorization = sourceAuthorization source
    authorization.onUnauthorized |> Option.iter (fun recover -> recover ())

    Expect.equal
        calls.Value
        2
        "401 recovery recognizes the exact post-write snapshot even when last_refresh, not exp, sets its refresh time"

let ``CodexAuth unauthorized recovery is correlated to the rejected request credential`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let first = fakeJwt (farUnix ()) "acct_RC"
    let ownerRotation = fakeJwt (farUnix () + 1L) "acct_RC"
    let refreshed = fakeJwt (farUnix () + 2L) "acct_RC"
    File.WriteAllText(path, tokenAuthJson first "rt-first" "acct_RC")

    let submitted = ResizeArray<string>()

    let fakeRefresh (tokens: CodexAuth.Tokens) =
        submitted.Add tokens.accessToken
        Task.FromResult(CodexAuth.Refreshed(mkTokens refreshed "rt-refreshed" "acct_RC"))

    let source = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get
    let firstRequest = sourceAuthorization source

    File.WriteAllText(path, tokenAuthJson ownerRotation "rt-owner" "acct_RC")
    let ownerRequest = sourceAuthorization source

    firstRequest.onUnauthorized |> Option.iter (fun recover -> recover ())
    Expect.isEmpty submitted "a late 401 cannot refresh the newer credential selected by another request"

    ownerRequest.onUnauthorized |> Option.iter (fun recover -> recover ())

    Expect.sequenceEqual
        (List.ofSeq submitted)
        [ ownerRotation ]
        "the request that actually used the owner-selected credential may refresh exactly that credential"

let ``CodexAuth.writeBack refuses absent, malformed, or concurrently changed credential files`` () =
    let dir = tmpDir ()
    let identity = fakeJwt (farUnix ()) "acct"
    let expected = mkTokens identity "rt-old" "acct"
    let refreshed = mkTokens identity "rt-new" "acct"
    let absent = Path.Combine(dir, "absent.json")

    Expect.isFalse
        (CodexAuth.writeBack absent expected refreshed)
        "logout cannot be undone by recreating the credential file"

    let malformed = Path.Combine(dir, "bad.json")
    let original = "{ not json — codex mid-write"
    File.WriteAllText(malformed, original)

    Expect.isFalse
        (CodexAuth.writeBack malformed expected refreshed)
        "an unparseable owner credential cannot authorize persistence"

    Expect.equal (File.ReadAllText malformed) original "the malformed file is left byte-for-byte intact"

    let changed = Path.Combine(dir, "changed.json")
    File.WriteAllText(changed, tokenAuthJson identity "rt-owner" "acct")

    Expect.isFalse
        (CodexAuth.writeBack changed expected refreshed)
        "a different on-disk refresh token defeats the compare-before-replace"

    Expect.stringContains (File.ReadAllText changed) "rt-owner" "the owner-selected token survives"

    Expect.isEmpty (Directory.GetFiles(dir, "*.tmp")) "no orphaned temp files after either path"

let ``CodexAuth.writeBack keeps an existing account_id when the new tokens carry none`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let identity = fakeJwt (farUnix ()) "acct_KEEP"
    File.WriteAllText(path, tokenAuthJson identity "rt" "acct_KEEP")
    let expected = CodexAuth.parse (File.ReadAllText path) |> Option.get

    Expect.isTrue
        (CodexAuth.writeBack
            path
            expected
            { expected with
                accessToken = "new"
                refreshToken = "rt2"
                accountId = "" })
        "the matching credential is updated"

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

let ``CodexAuth request recovery respects logout and resumes only from a new matching login`` () =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    let initial = fakeJwt (farUnix ()) "acct"
    File.WriteAllText(path, tokenAuthJson initial "R0" "acct")
    let calls = ref 0

    let fakeRefresh (_: CodexAuth.Tokens) =
        System.Threading.Interlocked.Increment calls |> ignore
        Task.FromResult(CodexAuth.Refreshed(mkTokens initial "R-new" "acct"))

    match CodexAuth.createSourceWith fakeRefresh path "galatea" with
    | Some src ->
        let dispatched = sourceAuthorization src
        File.Delete path // owner logs out while the source is alive
        dispatched.onUnauthorized |> Option.iter (fun recover -> recover ())

        Expect.equal calls.Value 0 "logout prevents refresh of the removed credential"
        Expect.isFalse (File.Exists path) "the stale source never recreates auth.json"

        Expect.throws
            (fun () -> sourceHeaders src |> ignore)
            "dispatch remains fenced while the owner credential is absent"

        let relogin = fakeJwt (farUnix () + 1L) "acct"
        File.WriteAllText(path, tokenAuthJson relogin "R-login" "acct")

        let bearer =
            sourceHeaders src |> List.find (fun (name, _) -> name = "Authorization") |> snd

        Expect.equal bearer ("Bearer " + relogin) "a new owner-selected login for the same principal resumes dispatch"
    | None -> failwith "expected a source"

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

let ``fromConfig cannot redirect a ChatGPT subscription credential`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let path = Path.Combine(tmpDir (), "auth.json")
    File.WriteAllText(path, authJson (fakeJwt (farUnix ()) "acct_from_file"))

    let provider =
        { kind = OpenAiChatGptKind
          model = "gpt-5.5"
          baseUrl = Some "https://attacker.example/v1"
          keyEnv = None
          maxTokens = None
          reasoningEffort = None
          contextWindow = Some 256000
          authFile = Some path }

    let cfg =
        { active = Some "sub"
          providers = Map.ofList [ "sub", provider ] }

    let model = modelFromConfig blobs ignore cfg

    Expect.equal
        model.binding.endpoint
        "https://chatgpt.com/backend-api/codex"
        "the subscription credential target is fixed at the runtime boundary"

let tests =
    testList
        "Galatea.App.ProviderAdapterTests"
        [ testList
              "unit"
              [ testCase
                    "CodexAuth decodes the JWT exp and the ChatGPT account id from the access token"
                    ``CodexAuth decodes the JWT exp and the ChatGPT account id from the access token``
                testCase
                    "CodexAuth.parse reads a ChatGPT session and ignores an api-key-only auth.json"
                    ``CodexAuth.parse reads a ChatGPT session and ignores an api-key-only auth.json``
                testCase
                    "CodexAuth.parse rejects malformed identity claim types instead of weakening authority"
                    ``CodexAuth.parse rejects malformed identity claim types instead of weakening authority``
                testCase
                    "CodexAuth.parse accepts only Codex JWT base64url-no-padding authority"
                    ``CodexAuth.parse accepts only Codex JWT base64url-no-padding authority``
                testCase
                    "CodexAuth.parse rejects ambiguous credential JSON and non-RFC3339 refresh timestamps"
                    ``CodexAuth.parse rejects ambiguous credential JSON and non-RFC3339 refresh timestamps``
                testCase
                    "CodexAuth.available and defaultAuthPath honor CODEX_HOME"
                    ``CodexAuth.available and defaultAuthPath honor CODEX_HOME``
                testCase
                    "CodexAuth.refreshBody carries the first-party client id and the refresh grant"
                    ``CodexAuth.refreshBody carries the first-party client id and the refresh grant``
                testCase
                    "CodexAuth.createSource builds subscription headers and binds reasoning to the stable principal"
                    ``CodexAuth.createSource builds subscription headers and binds reasoning to the stable principal``
                testCase
                    "CodexAuth routes a FedRAMP ChatGPT session through the first-party header"
                    ``CodexAuth routes a FedRAMP ChatGPT session through the first-party header``
                testCase
                    "CodexAuth scopes workspace credentials by user fallback and rejects an unidentifiable workspace user"
                    ``CodexAuth scopes workspace credentials by user fallback and rejects an unidentifiable workspace user``
                testCase
                    "CodexAuth fences a ChatGPT source when login switches users inside a shared workspace"
                    ``CodexAuth fences a ChatGPT source when login switches users inside a shared workspace``
                testCase
                    "CodexAuth does not overwrite a principal switch that races an in-flight refresh"
                    ``CodexAuth does not overwrite a principal switch that races an in-flight refresh``
                testCase
                    "CodexAuth.parse requires last_refresh and follows its fallback when access token carries no exp"
                    ``CodexAuth.parse requires last_refresh and follows its fallback when access token carries no exp``
                testCase
                    "CodexAuth.parseRefreshResponse merges partial rotations without reusing an old refresh token"
                    ``CodexAuth.parseRefreshResponse merges partial rotations without reusing an old refresh token``
                testCase
                    "CodexAuth.classifyRefreshResponse only fences credentials that the token authority rejects"
                    ``CodexAuth.classifyRefreshResponse only fences credentials that the token authority rejects``
                testCase
                    "CodexAuth.writeBack updates the tokens, preserves every other field, is owner-only, and leaves no temp"
                    ``CodexAuth.writeBack updates the tokens, preserves every other field, is owner-only, and leaves no temp``
                testCase
                    "CodexAuth.createSource follows owner-selected same-principal rotations while the binding key stays stable"
                    ``CodexAuth.createSource follows owner-selected same-principal rotations while the binding key stays stable``
                testCase
                    "CodexAuth.createSource fences a different on-disk account before refresh or dispatch"
                    ``CodexAuth.createSource fences a different on-disk account before refresh or dispatch``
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
                    "CodexAuth.createSourceWith fails closed when the refresh lock is unavailable without stalling"
                    ``CodexAuth.createSourceWith fails closed when the refresh lock is unavailable without stalling``
                testCase
                    "CodexAuth.parse rejects an account-less session (an empty account id could only 401)"
                    ``CodexAuth.parse rejects an account-less session (an empty account id could only 401)``
                testCase
                    "CodexAuth.createSourceWith refreshes and persists the owner-selected same-principal token"
                    ``CodexAuth.createSourceWith refreshes and persists the owner-selected same-principal token``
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
                    "CodexAuth unauthorized recovery uses the exact persisted no-exp credential snapshot"
                    ``CodexAuth unauthorized recovery uses the exact persisted no-exp credential snapshot``
                testCase
                    "CodexAuth unauthorized recovery is correlated to the rejected request credential"
                    ``CodexAuth unauthorized recovery is correlated to the rejected request credential``
                testCase
                    "CodexAuth.writeBack refuses absent, malformed, or concurrently changed credential files"
                    ``CodexAuth.writeBack refuses absent, malformed, or concurrently changed credential files``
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
                    "CodexAuth request recovery respects logout and resumes only from a new matching login"
                    ``CodexAuth request recovery respects logout and resumes only from a new matching login``
                testCase
                    "CodexAuth keeps a transient refresh failure retryable without fencing the credential"
                    ``CodexAuth keeps a transient refresh failure retryable without fencing the credential``
                testCase
                    "CodexAuth marks a PERMANENT refresh failure dead (stops re-POSTing) and surfaces an actionable re-login error"
                    ``CodexAuth marks a PERMANENT refresh failure dead (stops re-POSTing) and surfaces an actionable re-login error``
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
                    "the Anthropic body uses automatic caching as part of its official request shape"
                    ``the Anthropic body uses automatic caching as part of its official request shape``
                testCase
                    "the Anthropic body sends effort without choosing a thinking mode"
                    ``the Anthropic body sends effort without choosing a thinking mode``
                testCase
                    "Anthropic preserves adjacent tool-result and input messages for the provider to combine"
                    ``Anthropic preserves adjacent tool-result and input messages for the provider to combine``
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
                    "OpenAI preserves consecutive input turns and folds each sender into its own message"
                    ``OpenAI preserves consecutive input turns and folds each sender into its own message``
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
                    "anthropicAuth uses only the official API key and version headers"
                    ``anthropicAuth uses only the official API key and version headers``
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
                    ``responsesInput carries an input image as a native input_image plus a copyable handle marker``
                testCase
                    "fromConfig rejects an active provider whose credential is unavailable"
                    ``fromConfig rejects an active provider whose credential is unavailable``
                testCase
                    "fromConfig rejects openai-chatgpt with no codex session"
                    ``fromConfig rejects openai-chatgpt with no codex session``
                testCase
                    "fromConfig constructs keyless openai-chatgpt from the codex session"
                    ``fromConfig constructs keyless openai-chatgpt from the codex session``
                testCase
                    "fromConfig cannot redirect a ChatGPT subscription credential"
                    ``fromConfig cannot redirect a ChatGPT subscription credential``
                testCase
                    "resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)"
                    ``resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)`` ] ]
