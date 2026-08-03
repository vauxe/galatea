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

    let image =
        { hash = String.replicate 64 "b"
          mediaType = "image/png"
          byteLength = 1L }

    Expect.throws
        (fun () -> ModelCommon.renderSystem { p with system = [ Image image ] } |> ignore)
        "a text-only system field must not replace a standing image with a marker"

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
            "max_tokens")
        "OpenAI omits the cap when the owner provisioned none"
    // The `openai` kind is the compatibility adapter. Keep its wire on the legacy field shared by Chat Completions
    // implementations; an endpoint requiring the Responses wire uses the `openai-responses` kind instead.
    Expect.stringContains
        (OpenAiChat.openAiBody "m" "sys" msgs (OpenAiChat.openAiTools (ToolCatalog.create [])) (Some 4096) None)
        "\"max_tokens\":4096"
        "OpenAI sends the owner's cap when set"

    Expect.isFalse
        ((OpenAiChat.openAiBody "m" "sys" msgs (OpenAiChat.openAiTools (ToolCatalog.create [])) (Some 4096) None)
            .Contains
            "max_completion_tokens")
        "the compatibility adapter does not require max_completion_tokens"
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

let ``the Anthropic body does not opt into prompt caching without owner policy`` () =
    let blobs = blobsTmp ()

    let msgs = (Anthropic.anthropicMessages blobs [ userMessage "x" "hi" ]).Result

    let body =
        Anthropic.anthropicBody "m" "the frame" msgs (Anthropic.anthropicTools (ToolCatalog.create [])) 1024 None

    use document = System.Text.Json.JsonDocument.Parse body
    let root = document.RootElement

    Expect.isFalse
        (root.TryGetProperty("cache_control") |> fst)
        "prompt caching is an optional billed policy, not an implicit transport default"

    Expect.equal
        (root.GetProperty("system").GetString())
        "the frame"
        "omitting caching does not change the system representation"

    Expect.isFalse
        (root.GetProperty("messages").GetRawText().Contains "cache_control")
        "no hidden cache breakpoint is injected into message content"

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

let ``the OpenAI Chat body uses the portable compatibility contract`` () =
    let blobs = blobsTmp ()
    let msgs = (OpenAiChat.openAiMessages blobs [ userMessage "x" "hi" ]).Result

    let legacyCatalog =
        ToolCatalog.create
            [ { tool = ToolName "lookup"
                description = "look up an item"
                schema = None } ]

    let body =
        OpenAiChat.openAiBody "m" "frame" msgs (OpenAiChat.openAiTools legacyCatalog) None None

    use doc = System.Text.Json.JsonDocument.Parse body

    let fields = doc.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq

    Expect.equal
        fields
        (Set.ofList [ "messages"; "model"; "stream"; "tools" ])
        "the generic request contains only the portable fields Galatea needs"

    Expect.isTrue (doc.RootElement.GetProperty("stream").GetBoolean()) "the adapter requests the streamed protocol"

    Expect.isFalse
        (doc.RootElement.TryGetProperty("store") |> fst)
        "the generic compatibility wire does not assume provider-side storage controls"

    Expect.isFalse
        (doc.RootElement.TryGetProperty("stream_options") |> fst)
        "the generic compatibility wire does not assume optional stream metadata"

    Expect.isFalse
        (doc.RootElement.TryGetProperty("prompt_cache_key") |> fst)
        "the generic compatibility wire does not impose OpenAI-specific cache routing"

    let user = doc.RootElement.GetProperty("messages").EnumerateArray() |> Seq.item 1

    Expect.equal
        (user.GetProperty("content").ValueKind)
        JsonValueKind.String
        "a text-only legacy message uses the original string content shape"

let ``tool-result images render natively where supported and stop on a text-only wire`` () =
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

    Expect.throws
        (fun () -> OpenAiChat.openAiMessages blobs recent |> _.GetAwaiter().GetResult() |> ignore)
        "Chat Completions tool messages are text-only, so an image result must stop instead of becoming a marker"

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

let ``Anthropic preserves native image evidence on an uncertain tool outcome`` () =
    let blobs = blobsTmp ()
    let bytes = [| 4uy; 5uy; 6uy |]
    let evidence = (blobs.put "image/png" bytes).Result
    let callId = testCallId (0, 1)

    let recent =
        [ { source = None
            role = Agent
            content = [ presentedCall (callId, ToolName "inspect", ToolArgs "{}") ]
            artifact = None }
          { source = None
            role = Tool
            content =
              [ presentedResult (
                    callId,
                    ToolName "inspect",
                    Uncertain
                        { stage = ResponseReceived
                          code = "ambiguous"
                          detail = "response may have completed"
                          evidence = Some evidence }
                ) ]
            artifact = None } ]

    let body = Anthropic.anthropicMessages blobs recent |> _.Result |> Json.serialize
    Expect.stringContains body "\"is_error\":true" "uncertainty remains a failed native tool result"
    Expect.stringContains body "\"type\":\"image\"" "image evidence remains a native content block"
    Expect.stringContains body (Convert.ToBase64String bytes) "the evidence bytes reach the model"

let ``ChatGPT continuation strips provider item ids only from the outbound clone`` () =
    let message =
        { source = None
          role = Agent
          content = [ messageText "kept" ]
          artifact =
            Some
                """[{"id":"msg_provider","type":"message","role":"assistant","content":[{"type":"output_text","text":"kept"}]}]""" }

    let input =
        OpenAiResponses.chatGptInput (blobsTmp ()) [ message ]
        |> _.Result
        |> List.toArray
        |> Json.serialize

    Expect.isFalse (input.Contains "msg_provider") "store:false ChatGPT replay does not send provider item ids"
    Expect.stringContains input "\"text\":\"kept\"" "stripping an id does not alter the accepted semantic item"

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
        (fun () -> modelSessionFromConfig blobs cfg |> ignore)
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
        "the stateless continuation field is explicit and matches the Codex request contract"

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

let ``ChatGPT standard and Responses Lite bodies keep their distinct Codex wire contracts`` () =
    let tools =
        OpenAiResponses.responsesTools (ToolCatalog.create [ ToolDefinition.create (ToolName "lookup") "lookup" None ])

    let user =
        box
            {| ``type`` = "message"
               role = "user"
               content =
                [| box
                       {| ``type`` = "input_text"
                          text = "hello" |} |] |}

    let standard =
        OpenAiResponses.chatGptBody false "cache" "model" "instructions" [ user ] tools (Some "medium")

    use standardDocument = JsonDocument.Parse standard
    let standardRoot = standardDocument.RootElement
    Expect.equal (standardRoot.GetProperty("instructions").GetString()) "instructions" "standard instructions"
    Expect.equal (standardRoot.GetProperty("tools").GetArrayLength()) 1 "standard tools stay top-level"
    Expect.isTrue (standardRoot.GetProperty("parallel_tool_calls").GetBoolean()) "standard calls may be parallel"

    let developer =
        box
            {| ``type`` = "message"
               role = "developer"
               content =
                [| box
                       {| ``type`` = "input_text"
                          text = "instructions" |} |] |}

    let lite =
        OpenAiResponses.chatGptBody true "cache" "model" "" [ developer; user ] tools (Some "medium")

    use liteDocument = JsonDocument.Parse lite
    let liteRoot = liteDocument.RootElement
    Expect.isFalse (liteRoot.TryGetProperty("instructions") |> fst) "Lite has no top-level instructions"
    Expect.isFalse (liteRoot.TryGetProperty("tools") |> fst) "Lite has no top-level tools"
    Expect.isFalse (liteRoot.GetProperty("parallel_tool_calls").GetBoolean()) "Lite disables parallel calls"
    Expect.equal (liteRoot.GetProperty("reasoning").GetProperty("context").GetString()) "all_turns" "Lite context"

    let liteInput = liteRoot.GetProperty("input").EnumerateArray() |> Seq.toArray
    Expect.equal (liteInput.[0].GetProperty("type").GetString()) "additional_tools" "Lite embeds tools first"
    Expect.equal (liteInput.[0].GetProperty("role").GetString()) "developer" "embedded tool authority"
    Expect.equal (liteInput.[0].GetProperty("tools").GetArrayLength()) 1 "all tools are embedded"
    Expect.equal (liteInput.[1].GetProperty("role").GetString()) "developer" "instructions are input"

let ``ChatGPT subscription maps Ultra to Max only on its provider wire`` () =
    let tools = OpenAiResponses.responsesTools (ToolCatalog.create [])

    let effortOf (body: string) =
        use document = JsonDocument.Parse body
        document.RootElement.GetProperty("reasoning").GetProperty("effort").GetString()

    Expect.equal
        (OpenAiResponses.chatGptBody false "cache" "model" "" [] tools (Some "ultra")
         |> effortOf)
        "max"
        "Codex sends max for Ultra on the standard ChatGPT wire"

    Expect.equal
        (OpenAiResponses.chatGptBody true "cache" "model" "" [] tools (Some "ultra")
         |> effortOf)
        "max"
        "Codex sends max for Ultra on the Responses Lite wire"

    Expect.equal
        (OpenAiResponses.chatGptBody false "cache" "model" "" [] tools (Some "medium")
         |> effortOf)
        "medium"
        "ordinary subscription efforts remain unchanged"

    Expect.equal
        (OpenAiResponses.responsesBody "model" "" [] tools None (Some "ultra")
         |> effortOf)
        "ultra"
        "the API-key Responses wire remains owner- and endpoint-defined"

let private websocketBody instructions input =
    sprintf
        """{"model":"gpt-5","instructions":%s,"input":%s,"store":false,"stream":true,"include":["reasoning.encrypted_content"],"prompt_cache_key":"session","tool_choice":"auto","parallel_tool_calls":true}"""
        (JsonSerializer.Serialize instructions)
        input

let ``ChatGPT WebSocket first request is a full Codex response.create`` () =
    let body =
        websocketBody "be exact" "[{\"type\":\"message\",\"role\":\"user\",\"content\":[]}]"

    let request = OpenAiResponses.prepareWebSocketRequest false None body None

    use bodyDocument = JsonDocument.Parse body
    use requestDocument = JsonDocument.Parse request
    let root = requestDocument.RootElement

    Expect.equal (root.GetProperty("type").GetString()) "response.create" "the Codex WebSocket event type is explicit"
    Expect.isFalse (root.TryGetProperty("previous_response_id") |> fst) "the first request starts a new chain"

    Expect.isTrue
        (JsonElement.DeepEquals(root.GetProperty("input"), bodyDocument.RootElement.GetProperty("input")))
        "the first request carries the complete logical input"

    Expect.equal
        (root.GetProperty("client_metadata").GetProperty("session_id").GetString())
        "session"
        "the request carries the existing session identity without inventing another id"

let ``ChatGPT WebSocket reuses only an exact completed prefix`` () =
    let previousBody =
        websocketBody "be exact" "[{\"type\":\"message\",\"role\":\"user\",\"content\":[]}]"

    let output =
        """{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}"""

    let currentInput =
        """[{"type":"message","role":"user","content":[]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]},{"type":"function_call_output","call_id":"call_1","output":"ok"}]"""

    let currentBody = websocketBody "be exact" currentInput

    let incremental =
        OpenAiResponses.prepareWebSocketRequest false None currentBody (Some(previousBody, "resp_1", [ output ]))

    use incrementalDocument = JsonDocument.Parse incremental
    let incrementalRoot = incrementalDocument.RootElement

    Expect.equal
        (incrementalRoot.GetProperty("previous_response_id").GetString())
        "resp_1"
        "the cached response is linked"

    Expect.equal (incrementalRoot.GetProperty("input").GetArrayLength()) 1 "only the new input suffix is sent"

    Expect.equal
        (incrementalRoot.GetProperty("input").EnumerateArray()
         |> Seq.exactlyOne
         |> _.GetProperty("type").GetString())
        "function_call_output"
        "the suffix is unchanged"

    let changedProperties = websocketBody "different" currentInput

    let fullAfterPropertyChange =
        OpenAiResponses.prepareWebSocketRequest false None changedProperties (Some(previousBody, "resp_1", [ output ]))

    use changedDocument = JsonDocument.Parse fullAfterPropertyChange

    Expect.isFalse
        (changedDocument.RootElement.TryGetProperty("previous_response_id") |> fst)
        "changed context starts a new chain"

    Expect.equal
        (changedDocument.RootElement.GetProperty("input").GetArrayLength())
        3
        "the new chain carries full input"

    let divergentBody =
        websocketBody
            "be exact"
            "[{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"different\"}]}]"

    let fullAfterDivergence =
        OpenAiResponses.prepareWebSocketRequest false None divergentBody (Some(previousBody, "resp_1", [ output ]))

    use divergentDocument = JsonDocument.Parse fullAfterDivergence

    Expect.isFalse
        (divergentDocument.RootElement.TryGetProperty("previous_response_id") |> fst)
        "a divergent history is never compressed"

let ``Responses Lite WebSocket marks every request with Codex Lite metadata`` () =
    let request =
        OpenAiResponses.prepareWebSocketRequest true None (websocketBody "" "[]") None

    use document = JsonDocument.Parse request

    Expect.equal
        (document.RootElement
            .GetProperty("client_metadata")
            .GetProperty("ws_request_header_x_openai_internal_codex_responses_lite")
            .GetString())
        "true"
        "the backend can select Responses Lite on each reused WebSocket request"

let ``ChatGPT WebSocket reuse leaves room for the configured model deadline`` () =
    Expect.equal
        (OpenAiResponses.chatGptWebSocketReuseMilliseconds (TimeSpan.FromMinutes 10.0))
        (Some 2_940_000L)
        "the default ten-minute call budget is reserved before the sixty-minute connection limit"

    Expect.isNone
        (OpenAiResponses.chatGptWebSocketReuseMilliseconds (TimeSpan.FromMinutes 59.0))
        "calls that cannot fit with safety margin use HTTP instead of risking an ambiguous WebSocket expiry"

let ``ChatGPT session close does not wait for uncooperative model preparation`` () =
    let image =
        { hash = String.replicate 64 "c"
          mediaType = "image/png"
          byteLength = 1L }

    let frame: ModelFrame =
        { system = [ Image image ]
          elision = None
          recent = []
          catalog = ToolCatalog.create []
          basedOn = SemanticSeq 0L
          frameDigest = Digest "closing-frame" }

    let readStarted =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let releaseRead =
        TaskCompletionSource<byte[] option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let blobs: BlobStore =
        { put = fun _ _ -> failtest "the response path does not publish blobs"
          get =
            fun _ ->
                readStarted.TrySetResult() |> ignore
                releaseRead.Task
          find = fun _ -> Task.FromResult None }

    let rec source: CodexAuth.Source =
        { authorize =
            fun ct ->
                task {
                    ct.ThrowIfCancellationRequested()

                    return
                        { headers = [ "Authorization", "Bearer test" ]
                          onUnauthorized = None }
                }
          bindingKey = "test-principal"
          sessionId = "test-session"
          newSession = fun () -> source }

    let model, close =
        OpenAiResponses.createChatGptSession "gpt-5" (16 * 1024 * 1024) (TimeSpan.FromMinutes 10.0) source blobs None

    use cancellation = new Threading.CancellationTokenSource()
    let response = model.respond frame cancellation.Token
    readStarted.Task.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult()
    let closing = Task.Run close
    let closedPromptly = closing.Wait(TimeSpan.FromSeconds 2.0)
    Expect.isFalse response.IsCompleted "closing the session cannot force an uncooperative blob read to finish"
    cancellation.Cancel()
    releaseRead.TrySetResult(Some [| 0uy |]) |> ignore

    Expect.throwsT<OperationCanceledException>
        (fun () -> response.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult() |> ignore)
        "the canceled model call exits after its in-progress preparation is released"

    Expect.isTrue closedPromptly "session teardown cannot inherit an uncooperative provider task's lifetime"

    Expect.isTrue (closing.Wait(TimeSpan.FromSeconds 2.0)) "close remains a finite operation"

let ``ChatGPT request preparation does not hold the transport lease`` () =
    let image =
        { hash = String.replicate 64 "d"
          mediaType = "image/png"
          byteLength = 1L }

    let frame: ModelFrame =
        { system = [ Image image ]
          elision = None
          recent = []
          catalog = ToolCatalog.create []
          basedOn = SemanticSeq 0L
          frameDigest = Digest "preparation-frame" }

    let firstReadStarted =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let secondReadStarted =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let releaseFirstRead =
        TaskCompletionSource<byte[] option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let releaseSecondRead =
        TaskCompletionSource<byte[] option>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable reads = 0

    let blobs: BlobStore =
        { put = fun _ _ -> failtest "the response path does not publish blobs"
          get =
            fun _ ->
                match Threading.Interlocked.Increment(&reads) with
                | 1 ->
                    firstReadStarted.TrySetResult() |> ignore
                    releaseFirstRead.Task
                | 2 ->
                    secondReadStarted.TrySetResult() |> ignore
                    releaseSecondRead.Task
                | _ -> Task.FromResult(Some [| 0uy |])
          find = fun _ -> Task.FromResult None }

    let rec source: CodexAuth.Source =
        { authorize =
            fun ct ->
                task {
                    ct.ThrowIfCancellationRequested()
                    return failtest "canceled preparation must not reach provider authorization"
                }
          bindingKey = "test-principal"
          sessionId = "test-session"
          newSession = fun () -> source }

    let model, close =
        OpenAiResponses.createChatGptSession "gpt-5" (16 * 1024 * 1024) (TimeSpan.FromMinutes 10.0) source blobs None

    use firstCancellation = new Threading.CancellationTokenSource()
    use secondCancellation = new Threading.CancellationTokenSource()
    let first = model.respond frame firstCancellation.Token
    firstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult()
    let second = model.respond frame secondCancellation.Token
    let secondPrepared = secondReadStarted.Task.Wait(TimeSpan.FromSeconds 2.0)

    firstCancellation.Cancel()
    secondCancellation.Cancel()
    releaseFirstRead.TrySetResult(Some [| 0uy |]) |> ignore
    releaseSecondRead.TrySetResult(Some [| 0uy |]) |> ignore

    let awaitCancellation (pending: Task<ModelResponse>) =
        try
            pending.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult() |> ignore
        with :? OperationCanceledException ->
            ()

    awaitCancellation first
    awaitCancellation second
    close ()

    Expect.isTrue
        secondPrepared
        "a detached preparation cannot prevent the next Runtime-owned attempt from preparing its request"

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

let private fakePrincipalJwt (exp: int64) (accountId: string) (userId: string) =
    let header = b64url """{"alg":"none","typ":"JWT"}"""

    let payload =
        b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":%s,"chatgpt_user_id":%s}}"""
                exp
                (JsonSerializer.Serialize accountId)
                (JsonSerializer.Serialize userId)
        )

    sprintf "%s.%s.sig" header payload

let private fakeFedRampJwt (exp: int64) (accountId: string) (fedRamp: bool) =
    let header = b64url """{"alg":"none","typ":"JWT"}"""

    let payload =
        b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_account_id":%s,"chatgpt_account_is_fedramp":%s}}"""
                exp
                (JsonSerializer.Serialize accountId)
                (if fedRamp then "true" else "false")
        )

    sprintf "%s.%s.sig" header payload

let private authJson accountId (accessJwt: string) =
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
      accountId = Some acct
      refreshAfter = CodexAuth.expiryOf acc |> Option.map (fun expires -> expires.AddMinutes -5.0) }

let private sourceAuthorization (source: CodexAuth.Source) =
    source.authorize Threading.CancellationToken.None |> _.GetAwaiter().GetResult()

let private sourceHeaders source = (sourceAuthorization source).headers

let private recoverUnauthorized (authorization: ModelCommon.RequestAuthorization) =
    authorization.onUnauthorized
    |> Option.defaultWith (fun () -> failtest "expected 401 recovery")
    |> fun recover -> recover ModelCommon.RecoverRejection |> _.GetAwaiter().GetResult()
    |> ignore

let ``CodexAuth decodes only the access-token expiry needed for refresh scheduling`` () =
    let jwt = fakeJwt 1893456000L "acct_ABC"

    Expect.equal
        (CodexAuth.expiryOf jwt)
        (Some(DateTimeOffset.FromUnixTimeSeconds 1893456000L))
        "the access-token expiry is available for proactive refresh"

    Expect.equal (CodexAuth.expiryOf "not-a-jwt") None "malformed tokens are total"

    let segments = jwt.Split '.'

    let nonCanonical =
        segments[0] + "." + segments[1].Insert(1, "    ") + "." + segments[2]

    Expect.equal
        (CodexAuth.expiryOf nonCanonical)
        None
        "JWT payloads use canonical unpadded base64url rather than permissive standard Base64"

    let duplicateExp =
        sprintf "%s.%s.sig" (b64url """{"alg":"none","typ":"JWT"}""") (b64url """{"exp":1893456000,"exp":1893456001}""")

    Expect.equal (CodexAuth.expiryOf duplicateExp) None "Codex's modeled JWT expiry cannot be ambiguous"

    let nonZeroTrailingBits =
        sprintf "%s.eyJleHAiOjEyfR.sig" (b64url """{"alg":"none","typ":"JWT"}""")

    Expect.equal
        (CodexAuth.expiryOf nonZeroTrailingBits)
        None
        "unpadded base64url with non-zero discarded bits is not canonical"

let ``CodexAuth.parse accepts the selected ChatGPT token record and ignores API-key-only auth`` () =
    let token = fakeJwt (farUnix ()) "acct"

    let parsed =
        CodexAuth.parse (authJson "acct" token)
        |> Option.defaultWith (fun () -> failtest "expected ChatGPT tokens")

    Expect.equal parsed.accessToken token "the selected bearer is retained"
    Expect.equal parsed.accountId (Some "acct") "the account binding is retained"

    Expect.isNone
        (CodexAuth.parse (authJson "acct" "not-a-jwt"))
        "Codex rejects a managed session whose id_token is not a JWT"

    let malformedClaim =
        sprintf
            "%s.%s.sig"
            (b64url """{"alg":"none","typ":"JWT"}""")
            (b64url """{"https://api.openai.com/auth":{"chatgpt_account_is_fedramp":"yes"}}""")

    Expect.isNone
        (CodexAuth.parse (authJson "acct" malformedClaim))
        "Codex rejects a JWT whose modeled routing claims have the wrong JSON type"

    let claimlessToken =
        sprintf "%s.%s.sig" (b64url """{"alg":"none","typ":"JWT"}""") (b64url (sprintf """{"exp":%d}""" (farUnix ())))

    Expect.isSome
        (CodexAuth.parse (authJson "acct" claimlessToken))
        "a valid personal token may omit the optional ChatGPT auth claim"

    Expect.isNone
        (CodexAuth.parse """{"auth_mode":"apikey","OPENAI_API_KEY":"sk-test"}""")
        "an API-key login is not subscription authority"

    Expect.isNone
        (CodexAuth.parse ((authJson "acct" token).Replace("\"chatgpt\"", "\"headers\"")))
        "a different Codex authentication mode cannot borrow stored token fields"

    Expect.isNone
        (CodexAuth.parse """{"tokens":{"id_token":"a","access_token":"b","refresh_token":"c","account_id":"d"}}""")
        "Codex does not expose token-backed auth without last_refresh"

    Expect.isNone
        (CodexAuth.parse ((authJson "acct" token).Replace("00:00:00Z", "00:00:00")))
        "Codex last_refresh requires the explicit RFC 3339 offset used by DateTime<Utc>"

    let mismatched =
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"id_token":%s,"access_token":%s,"refresh_token":"r","account_id":"other"},"last_refresh":"2026-01-01T00:00:00Z"}"""
            (JsonSerializer.Serialize token)
            (JsonSerializer.Serialize token)

    let selected =
        CodexAuth.parse mismatched
        |> Option.defaultWith (fun () -> failtest "the stored routing account is authoritative")

    Expect.equal selected.accountId (Some "other") "JWT claims cannot replace the owner-selected routing account"

    let missingAccount =
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"id_token":%s,"access_token":%s,"refresh_token":"r"},"last_refresh":"2026-01-01T00:00:00Z"}"""
            (JsonSerializer.Serialize token)
            (JsonSerializer.Serialize token)

    let accountless =
        CodexAuth.parse missingAccount
        |> Option.defaultWith (fun () -> failtest "Codex accepts a managed personal session without a routing account")

    Expect.equal accountless.accountId None "a routing account is never invented from a JWT claim"

    let duplicateMode =
        (authJson "acct" token)
            .Replace("{\"auth_mode\":\"chatgpt\"", "{\"auth_mode\":\"apikey\",\"auth_mode\":\"chatgpt\"")

    Expect.isNone (CodexAuth.parse duplicateMode) "Codex's modeled auth mode cannot be ambiguous"

    let duplicateAccount =
        (authJson "acct" token).Replace("\"account_id\":\"acct\"", "\"account_id\":\"other\",\"account_id\":\"acct\"")

    Expect.isNone (CodexAuth.parse duplicateAccount) "Codex's modeled routing account cannot be ambiguous"

    let duplicateClaimToken =
        sprintf
            "%s.%s.sig"
            (b64url """{"alg":"none","typ":"JWT"}""")
            (b64url
                """{"https://api.openai.com/auth":null,"https://api.openai.com/auth":{"chatgpt_account_id":"acct"}}""")

    Expect.isNone
        (CodexAuth.parse (authJson "acct" duplicateClaimToken))
        "Codex's modeled identity claim cannot be ambiguous"

let ``CodexAuth.parse follows Codex managed-auth mode selection`` () =
    let token = fakeJwt (farUnix ()) "acct"
    let managed = tokenAuthJson token "refresh" "acct"

    Expect.isSome (CodexAuth.parse managed) "absent mode with no competing credential resolves to managed ChatGPT"

    Expect.isNone
        (CodexAuth.parse (managed.TrimEnd('}') + ",\"OPENAI_API_KEY\":\"sk-selected\"}"))
        "an absent mode resolves to the selected API key before residual ChatGPT tokens"

    Expect.isNone
        (CodexAuth.parse (managed.TrimEnd('}') + ",\"personal_access_token\":\"pat-selected\"}"))
        "an absent mode resolves to a selected personal access token before residual ChatGPT tokens"

    Expect.isNone
        (CodexAuth.parse (managed.TrimEnd('}') + ",\"bedrock_api_key\":{\"secret\":\"selected\"}}"))
        "an absent mode resolves to selected Bedrock credentials before residual ChatGPT tokens"

    Expect.isNone
        (CodexAuth.parse (managed.TrimEnd('}') + ",\"auth_mode\":\"chatgptAuthTokens\"}"))
        "externally supplied ChatGPT tokens are not managed or persisted by Galatea"

let ``CodexAuth rejects control characters before credentials can become HTTP headers`` () =
    let idToken = fakeJwt (farUnix ()) "acct"
    let unsafeAccess = "token\r\nx-injected: yes"

    let json =
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"id_token":%s,"access_token":%s,"refresh_token":"r","account_id":"acct"},"last_refresh":"2026-01-01T00:00:00Z"}"""
            (JsonSerializer.Serialize idToken)
            (JsonSerializer.Serialize unsafeAccess)

    Expect.isNone (CodexAuth.parse json) "a bearer must be a visible-ASCII header value"

let ``CodexAuth refresh request and optional response patch match Codex`` () =
    let body = CodexAuth.refreshBody "refresh-secret"
    Expect.stringContains body "\"grant_type\":\"refresh_token\"" "refresh grant"
    Expect.stringContains body "\"refresh_token\":\"refresh-secret\"" "selected refresh token"
    Expect.stringContains body "app_EMoamEEZ73f0CkXaXp7hrann" "first-party OAuth client id"

    let currentToken = fakeJwt (farUnix ()) "acct"
    let current = mkTokens currentToken "refresh-old" "acct"
    let rotated = fakeJwt (farUnix () + 60L) "acct"

    let patched =
        CodexAuth.parseRefreshResponse (sprintf """{"access_token":%s}""" (JsonSerializer.Serialize rotated)) current
        |> Option.defaultWith (fun () -> failtest "expected an optional token patch")

    Expect.equal patched.accessToken rotated "a returned field rotates"
    Expect.equal patched.idToken current.idToken "an omitted field remains"
    Expect.equal patched.refreshToken "refresh-old" "an omitted refresh token is not discarded"

    let otherPrincipalToken = fakeJwt (farUnix () + 120L) "other"

    let opaquePatch =
        CodexAuth.parseRefreshResponse
            (sprintf
                """{"id_token":%s,"access_token":%s}"""
                (JsonSerializer.Serialize otherPrincipalToken)
                (JsonSerializer.Serialize otherPrincipalToken))
            current
        |> Option.defaultWith (fun () -> failtest "JWT routing claims are not refresh-response authority")

    Expect.equal opaquePatch.accountId (Some "acct") "refresh preserves the selected stored routing account"

    let emptyPatch =
        CodexAuth.parseRefreshResponse "{}" current
        |> Option.defaultWith (fun () -> failtest "a successful empty patch still advances refresh state")

    Expect.equal emptyPatch.accessToken current.accessToken "an empty successful patch keeps the current token"

    Expect.isNone
        (CodexAuth.parseRefreshResponse
            (sprintf
                """{"access_token":%s,"access_token":%s}"""
                (JsonSerializer.Serialize currentToken)
                (JsonSerializer.Serialize rotated))
            current)
        "Codex's modeled refresh fields cannot be ambiguous"

let ``CodexAuth refresh classification fences only rejected refresh authority`` () =
    let token = fakeJwt (farUnix ()) "acct"
    let current = mkTokens token "refresh" "acct"

    match CodexAuth.classifyRefreshResponse 200 "{}" current with
    | CodexAuth.Refreshed _ -> ()
    | outcome -> failtestf "a valid optional patch is successful, got %A" outcome

    match CodexAuth.classifyRefreshResponse 500 "{}" current with
    | CodexAuth.TransientFailure _ -> ()
    | outcome -> failtestf "server failure remains retryable, got %A" outcome

    match CodexAuth.classifyRefreshResponse 400 """{"error":{"code":"refresh_token_reused"}}""" current with
    | CodexAuth.PermanentFailure reason -> Expect.stringContains reason "codex login" "the recovery is actionable"
    | outcome -> failtestf "rejected refresh authority must be fenced, got %A" outcome

let ``CodexAuth.writeBack patches tokens atomically and preserves unrelated fields and permissions`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let initialToken = fakeJwt (farUnix ()) "acct"

    let original =
        (authJson "acct" initialToken).TrimEnd('}') + ""","other":{"keep":1}}"""

    File.WriteAllText(path, original)

    if not (OperatingSystem.IsWindows()) then
        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

    let expected = CodexAuth.parse original |> Option.get
    let refreshedToken = fakeJwt (farUnix () + 120L) "acct"
    let refreshed = mkTokens refreshedToken "refresh-new" "acct"

    Expect.isTrue (CodexAuth.writeBack path expected refreshed) "the owner-selected snapshot is patched"

    use document = JsonDocument.Parse(File.ReadAllText path)

    Expect.equal
        (document.RootElement.GetProperty("other").GetProperty("keep").GetInt32())
        1
        "unknown Codex fields survive"

    Expect.equal (CodexAuth.parse (File.ReadAllText path) |> Option.get).accessToken refreshedToken "rotation persists"

    Expect.isEmpty
        (Directory.GetFiles(Path.GetDirectoryName path, "*.tmp"))
        "a credential-bearing temporary file is never left behind"

    if not (OperatingSystem.IsWindows()) then
        let exposed =
            UnixFileMode.GroupRead
            ||| UnixFileMode.GroupWrite
            ||| UnixFileMode.GroupExecute
            ||| UnixFileMode.OtherRead
            ||| UnixFileMode.OtherWrite
            ||| UnixFileMode.OtherExecute

        Expect.equal
            (File.GetUnixFileMode(path) &&& exposed)
            (enum<UnixFileMode> 0)
            "atomic persistence does not widen Codex credential permissions"

    let malformedPath = Path.Combine(tmpDir (), "malformed-auth.json")

    let malformedPrefix =
        Text.Encoding.UTF8.GetBytes(original.TrimEnd('}') + ",\"otherText\":\"")

    let malformedBytes =
        Array.concat [ malformedPrefix; [| 0xffuy |]; Text.Encoding.UTF8.GetBytes "\"}" ]

    File.WriteAllBytes(malformedPath, malformedBytes)

    Expect.isFalse
        (CodexAuth.writeBack malformedPath expected refreshed)
        "a non-UTF-8 Codex file is rejected instead of rewriting a replacement character"

    Expect.sequenceEqual
        (File.ReadAllBytes malformedPath)
        malformedBytes
        "malformed unrelated fields are never silently transcoded during credential writeback"

let ``CodexAuth source emits stable Codex backend headers for one principal`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let token = fakeJwt (farUnix ()) "acct"
    File.WriteAllText(path, authJson "acct" token)

    let refreshUnexpected _ _ : Task<CodexAuth.RefreshOutcome> =
        failtest "a usable token must not refresh"

    let source =
        CodexAuth.createSourceWith refreshUnexpected path "galatea"
        |> Option.defaultWith (fun () -> failtest "expected source")

    let headers = sourceHeaders source |> Map.ofList
    Expect.equal headers["Authorization"] ("Bearer " + token) "bearer"
    Expect.equal headers["chatgpt-account-id"] "acct" "account"
    Expect.equal headers["originator"] "galatea" "the client identifies itself honestly"
    Expect.equal headers["session-id"] source.sessionId "session id"
    Expect.equal headers["thread-id"] source.sessionId "thread id is stable"
    Expect.equal headers["x-client-request-id"] source.sessionId "Codex correlates the stable thread id"
    Expect.isFalse (String.IsNullOrWhiteSpace source.bindingKey) "the model binding has a stable principal"

    let next = source.newSession ()
    let nextHeaders = sourceHeaders next |> Map.ofList
    Expect.equal next.bindingKey source.bindingKey "transport sessions keep the credential principal"
    Expect.notEqual next.sessionId source.sessionId "each model instance gets a distinct transport session"
    Expect.equal nextHeaders["session-id"] next.sessionId "the new session owns its handshake routing id"
    Expect.equal nextHeaders["thread-id"] next.sessionId "the new session owns its thread routing id"

let ``CodexAuth source accepts an accountless personal session without inventing a routing header`` () =
    let path = Path.Combine(tmpDir (), "accountless-auth.json")
    let header = b64url """{"alg":"none","typ":"JWT"}"""

    let payload =
        b64url (
            sprintf
                """{"exp":%d,"https://api.openai.com/auth":{"chatgpt_plan_type":"pro","chatgpt_user_id":"user-123"}}"""
                (farUnix ())
        )

    let token = sprintf "%s.%s.sig" header payload

    File.WriteAllText(
        path,
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"id_token":%s,"access_token":%s,"refresh_token":"refresh"},"last_refresh":"2026-01-01T00:00:00Z"}"""
            (JsonSerializer.Serialize token)
            (JsonSerializer.Serialize token)
    )

    let source =
        CodexAuth.createSourceWith (fun _ _ -> failtest "a usable token must not refresh") path "galatea"
        |> Option.defaultWith (fun () -> failtest "expected Codex's accountless personal session to be accepted")

    let headers = sourceHeaders source |> Map.ofList
    Expect.isFalse (headers.ContainsKey "chatgpt-account-id") "an absent routing account omits the optional header"
    Expect.isFalse (String.IsNullOrWhiteSpace source.bindingKey) "the available user identity still binds the source"

let ``CodexAuth principal binding has an unambiguous structural encoding`` () =
    let source accountId userId =
        let path = Path.Combine(tmpDir (), Guid.NewGuid().ToString "N" + ".json")
        let token = fakePrincipalJwt (farUnix ()) accountId userId
        File.WriteAllText(path, tokenAuthJson token "refresh" accountId)

        CodexAuth.createSourceWith (fun _ _ -> failtest "a usable token must not refresh") path "galatea"
        |> Option.defaultWith (fun () -> failtest "expected a managed ChatGPT source")

    let left = source "a|b" "c"
    let right = source "a" "b|c"

    Expect.equal left.bindingKey "3:a|b1:c8:personal" "a stable user identity retains the existing artifact binding"

    Expect.notEqual
        left.bindingKey
        right.bindingKey
        "different account/user tuples cannot collide through delimiter characters"

let ``CodexAuth binding separates opaque credentials without a stable user id`` () =
    let accessToken = fakeJwt (farUnix ()) "shared-access"

    let source marker =
        let path = Path.Combine(tmpDir (), Guid.NewGuid().ToString "N" + ".json")
        let header = b64url """{"alg":"none","typ":"JWT"}"""

        let payload =
            b64url (sprintf """{"exp":%d,"credential_marker":%s}""" (farUnix ()) (JsonSerializer.Serialize marker))

        let token = sprintf "%s.%s.sig" header payload

        File.WriteAllText(
            path,
            sprintf
                """{"auth_mode":"chatgpt","tokens":{"id_token":%s,"access_token":%s,"refresh_token":"refresh","account_id":"shared-account"},"last_refresh":"2026-01-01T00:00:00Z"}"""
                (JsonSerializer.Serialize token)
                (JsonSerializer.Serialize accessToken)
        )

        let source =
            CodexAuth.createSourceWith (fun _ _ -> failtest "a usable token must not refresh") path "galatea"
            |> Option.defaultWith (fun () -> failtest "expected an opaque managed ChatGPT source")

        source, token

    let left, leftIdToken = source "left"
    let right, rightIdToken = source "right"

    Expect.notEqual
        left.bindingKey
        right.bindingKey
        "credentials without a stable user claim cannot share provider artifacts"

    for binding, idToken in [ left.bindingKey, leftIdToken; right.bindingKey, rightIdToken ] do
        Expect.isFalse (binding.Contains idToken) "the non-secret binding never contains its raw ID token"
        Expect.isFalse (binding.Contains accessToken) "the non-secret binding never contains its raw access token"

let ``CodexAuth refresh is asynchronous, persisted, and creates no private lock protocol`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let stale = fakeFedRampJwt (nearUnix ()) "acct" false
    let fresh = fakeFedRampJwt (farUnix ()) "acct" true
    File.WriteAllText(path, tokenAuthJson stale "refresh-old" "acct")
    let calls = ref 0

    let fakeRefresh (submitted: CodexAuth.Tokens) (ct: Threading.CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()
            calls.Value <- calls.Value + 1
            Expect.equal submitted.accessToken stale "the selected snapshot authorizes refresh"
            return CodexAuth.Refreshed(mkTokens fresh "refresh-new" "acct")
        }

    let source = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get
    let headers = sourceHeaders source |> Map.ofList
    Expect.equal headers["Authorization"] ("Bearer " + fresh) "the refreshed bearer authorizes the request"
    Expect.equal headers["X-OpenAI-Fedramp"] "true" "mutable routing headers come from the refreshed token"
    Expect.equal calls.Value 1 "one source serializes its refresh"
    Expect.equal (CodexAuth.parse (File.ReadAllText path) |> Option.get).accessToken fresh "rotation persists"
    Expect.isFalse (File.Exists(path + ".lock")) "Galatea does not invent a lock Codex ignores"

let ``CodexAuth atomic refresh preserves an owner-selected auth file symlink`` () =
    if not (OperatingSystem.IsWindows()) then
        let directory = tmpDir ()
        let target = Path.Combine(directory, "auth-target.json")
        let link = Path.Combine(directory, "auth.json")
        let stale = fakeJwt (nearUnix ()) "acct"
        let fresh = fakeJwt (farUnix ()) "acct"
        File.WriteAllText(target, tokenAuthJson stale "refresh-old" "acct")
        File.CreateSymbolicLink(link, target) |> ignore

        let refresh _ _ =
            Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "refresh-new" "acct"))

        let source = CodexAuth.createSourceWith refresh link "galatea" |> Option.get
        sourceHeaders source |> ignore

        Expect.isNotNull
            (File.ResolveLinkTarget(link, false))
            "atomic credential replacement targets the linked file, not the symlink entry"

        Expect.equal
            (CodexAuth.parse (File.ReadAllText target) |> Option.get).accessToken
            fresh
            "the linked credential target receives the rotation"

let ``CodexAuth 401 recovery persists a rotation without redispatching the model request`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let rejected = fakeJwt (farUnix ()) "acct"
    let fresh = fakeJwt (farUnix () + 120L) "acct"
    File.WriteAllText(path, tokenAuthJson rejected "refresh-old" "acct")
    let calls = ref 0

    let fakeRefresh _ _ =
        calls.Value <- calls.Value + 1
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "refresh-new" "acct"))

    let source = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get
    let first = sourceAuthorization source

    recoverUnauthorized first

    Expect.equal calls.Value 1 "401 recovery performs one credential exchange"

    let restarted =
        CodexAuth.createSourceWith
            (fun _ _ -> failtest "the persisted rotation must survive source reconstruction")
            path
            "galatea"
        |> Option.get

    let second = sourceAuthorization restarted
    Expect.equal calls.Value 1 "source reconstruction does not repeat a successful refresh"

    Expect.equal
        (second.headers |> Map.ofList |> Map.find "Authorization")
        ("Bearer " + fresh)
        "the later attempt uses the accepted rotation"

let ``CodexAuth writeback compares persisted credentials, not a derived refresh schedule`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let idToken = fakeJwt (farUnix ()) "acct"

    File.WriteAllText(
        path,
        sprintf
            """{"auth_mode":"chatgpt","tokens":{"id_token":%s,"access_token":"opaque-old","refresh_token":"refresh-old","account_id":"acct"},"last_refresh":"2020-01-01T00:00:00Z"}"""
            (JsonSerializer.Serialize idToken)
    )

    let calls = ref 0

    let fakeRefresh (submitted: CodexAuth.Tokens) _ =
        calls.Value <- calls.Value + 1

        Task.FromResult(
            CodexAuth.Refreshed
                { submitted with
                    accessToken = sprintf "opaque-%d" calls.Value
                    refreshToken = sprintf "refresh-%d" calls.Value
                    // For an opaque access token Codex derives this schedule from last_refresh. It is runtime state,
                    // not part of the credential snapshot persisted in auth.json.
                    refreshAfter = Some(DateTimeOffset.UtcNow.AddDays 8.0) }
        )

    let source = CodexAuth.createSourceWith fakeRefresh path "galatea" |> Option.get
    let first = sourceAuthorization source

    Expect.equal
        (first.headers |> Map.ofList |> Map.find "Authorization")
        "Bearer opaque-1"
        "the stale opaque token refreshes"

    recoverUnauthorized first

    let second = sourceAuthorization source

    Expect.equal calls.Value 2 "a later Runtime-owned attempt can refresh the same persisted principal again"

    Expect.equal
        (second.headers |> Map.ofList |> Map.find "Authorization")
        "Bearer opaque-2"
        "derived refresh timing cannot make the unchanged token snapshot look externally modified"

let ``CodexAuth source cancellation stops an uncompleted refresh without mutating auth.json`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct"
    File.WriteAllText(path, tokenAuthJson stale "refresh-old" "acct")
    let before = File.ReadAllText path

    let waitForCancellation _ (ct: Threading.CancellationToken) =
        task {
            do! Task.Delay(Threading.Timeout.Infinite, ct)
            return CodexAuth.TransientFailure "unreachable"
        }

    let source =
        CodexAuth.createSourceWith waitForCancellation path "galatea" |> Option.get

    use cts = new Threading.CancellationTokenSource()
    let authorization = source.authorize cts.Token
    cts.Cancel()

    try
        authorization.GetAwaiter().GetResult() |> ignore
        failtest "cancellation before the refresh completes must stop authorization"
    with :? OperationCanceledException ->
        ()

    Expect.equal (File.ReadAllText path) before "a cancelled attempt performs no credential write"

let ``CodexAuth commits a successful token rotation before honoring model-attempt cancellation`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let stale = fakeJwt (nearUnix ()) "acct"
    let fresh = fakeJwt (farUnix ()) "acct"
    File.WriteAllText(path, tokenAuthJson stale "refresh-old" "acct")
    use cts = new Threading.CancellationTokenSource()

    let rotate _ _ =
        cts.Cancel()
        Task.FromResult(CodexAuth.Refreshed(mkTokens fresh "refresh-new" "acct"))

    let source = CodexAuth.createSourceWith rotate path "galatea" |> Option.get
    let authorization = source.authorize cts.Token |> _.GetAwaiter().GetResult()

    Expect.equal
        (authorization.headers |> Map.ofList |> Map.find "Authorization")
        ("Bearer " + fresh)
        "the accepted rotation becomes the current credential"

    Expect.equal
        (CodexAuth.parse (File.ReadAllText path) |> Option.get).refreshToken
        "refresh-new"
        "a rotated refresh token is durable before the cancelled model dispatch can return"

    Expect.isTrue cts.IsCancellationRequested "the request layer still sees cancellation and cannot dispatch model IO"

let ``CodexAuth transient refresh stays retryable while permanent rejection is cached`` () =
    let transientPath = Path.Combine(tmpDir (), "transient.json")
    let stale = fakeJwt (nearUnix ()) "acct"
    File.WriteAllText(transientPath, tokenAuthJson stale "refresh-old" "acct")
    let transientCalls = ref 0

    let transient _ _ =
        transientCalls.Value <- transientCalls.Value + 1
        Task.FromResult(CodexAuth.TransientFailure "network")

    let transientSource =
        CodexAuth.createSourceWith transient transientPath "galatea" |> Option.get

    Expect.equal
        (sourceHeaders transientSource |> Map.ofList |> Map.find "Authorization")
        ("Bearer " + stale)
        "stale token may still work"

    sourceHeaders transientSource |> ignore
    Expect.equal transientCalls.Value 2 "transient refresh can be retried by a later attempt"

    let permanentPath = Path.Combine(tmpDir (), "permanent.json")
    File.WriteAllText(permanentPath, tokenAuthJson stale "refresh-old" "acct")
    let permanentCalls = ref 0

    let permanent _ _ =
        permanentCalls.Value <- permanentCalls.Value + 1
        Task.FromResult(CodexAuth.PermanentFailure "revoked")

    let permanentSource =
        CodexAuth.createSourceWith permanent permanentPath "galatea" |> Option.get

    for _ in 1..2 do
        Expect.throwsT<ModelCommon.ProviderUnauthorized>
            (fun () -> sourceHeaders permanentSource |> ignore)
            "rejected refresh authority remains fenced"

    Expect.equal permanentCalls.Value 1 "a permanent rejection is not reposted"

let ``CodexAuth source never redispatches a bearer it observed the provider reject`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let rejected = fakeJwt (farUnix ()) "acct"
    File.WriteAllText(path, tokenAuthJson rejected "refresh" "acct")
    let refreshCalls = ref 0

    let unavailable submitted _ =
        refreshCalls.Value <- refreshCalls.Value + 1

        if refreshCalls.Value = 1 then
            Task.FromResult(CodexAuth.Refreshed submitted)
        else
            Task.FromResult(CodexAuth.TransientFailure "refresh service unavailable")

    let source = CodexAuth.createSourceWith unavailable path "galatea" |> Option.get
    let first = sourceAuthorization source
    recoverUnauthorized first

    Expect.throwsT<ModelCommon.ProviderUnauthorized>
        (fun () -> sourceHeaders source |> ignore)
        "a failed forced refresh stops before another provider dispatch"

    Expect.equal
        refreshCalls.Value
        2
        "an unchanged successful patch stays fenced and a later Runtime-owned attempt tries refresh again"

let ``CodexAuth refuses a refresh that changes the bound principal`` () =
    let path = Path.Combine(tmpDir (), "auth.json")
    let initial = fakeJwt (nearUnix ()) "acct-A"
    let other = fakeJwt (farUnix ()) "acct-B"
    File.WriteAllText(path, tokenAuthJson initial "refresh-A" "acct-A")
    let before = File.ReadAllText path

    let switchesPrincipal _ _ =
        Task.FromResult(CodexAuth.Refreshed(mkTokens other "refresh-B" "acct-B"))

    let source =
        CodexAuth.createSourceWith switchesPrincipal path "galatea" |> Option.get

    Expect.throwsT<ModelCommon.ProviderUnauthorized>
        (fun () -> sourceHeaders source |> ignore)
        "refresh cannot cross the immutable model binding"

    Expect.equal (File.ReadAllText path) before "the different principal is never persisted"

let ``CodexAuth.defaultAuthPath honors an absolute CODEX_HOME`` () =
    let previous = Environment.GetEnvironmentVariable "CODEX_HOME"
    let root = tmpDir ()

    try
        Environment.SetEnvironmentVariable("CODEX_HOME", root)
        Expect.equal (CodexAuth.defaultAuthPath ()) (Path.Combine(root, "auth.json")) "explicit root"

        Environment.SetEnvironmentVariable("CODEX_HOME", "relative")

        Expect.throwsT<FormatException>
            (fun () -> CodexAuth.defaultAuthPath () |> ignore)
            "relative credential roots are ambiguous"
    finally
        Environment.SetEnvironmentVariable("CODEX_HOME", previous)

let ``resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)``
    ()
    =
    let dir = tmpDir ()
    let path = Path.Combine(dir, "auth.json")
    File.WriteAllText(path, authJson "acct_ABC" (fakeJwt 1893456000L "acct_ABC")) // far-future exp → a valid, non-expired session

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
        (fun () -> modelSessionFromConfig blobs cfg |> ignore)
        "an explicit subscription selection cannot silently become the stub"

let ``fromConfig constructs each explicit ChatGPT subscription wire from the Codex session`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let path = Path.Combine(tmpDir (), "auth.json")
    File.WriteAllText(path, authJson "acct_from_file" (fakeJwt (farUnix ()) "acct_from_file"))

    for kind, modelId in [ "openai-chatgpt", "standard"; "openai-chatgpt-lite", "lite" ] do
        let cfg =
            Config.parse (
                sprintf
                    """{"model":{"active":"sub","providers":{"sub":{"kind":"%s","model":"%s","contextWindow":256000,"authFile":%s}}}}"""
                    kind
                    modelId
                    (JsonSerializer.Serialize path)
            )

        use modelSession = modelSessionFromConfig blobs cfg
        let model = modelSession.Model
        Expect.equal model.binding.provider kind "the selected subscription wire is bound explicitly"
        Expect.equal model.binding.identity (ModelIdentity modelId) "the selected model is bound"

let ``fromConfig cannot redirect a ChatGPT subscription credential`` () =
    let blobs = FileBlobStore.create (tmpDir ())
    let path = Path.Combine(tmpDir (), "auth.json")
    File.WriteAllText(path, authJson "acct_from_file" (fakeJwt (farUnix ()) "acct_from_file"))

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

    use modelSession = modelSessionFromConfig blobs cfg
    let model = modelSession.Model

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
                    "the Anthropic body does not opt into prompt caching without owner policy"
                    ``the Anthropic body does not opt into prompt caching without owner policy``
                testCase
                    "the Anthropic body sends effort without choosing a thinking mode"
                    ``the Anthropic body sends effort without choosing a thinking mode``
                testCase
                    "Anthropic preserves adjacent tool-result and input messages for the provider to combine"
                    ``Anthropic preserves adjacent tool-result and input messages for the provider to combine``
                testCase
                    "the OpenAI Chat body uses the portable compatibility contract"
                    ``the OpenAI Chat body uses the portable compatibility contract``
                testCase
                    "tool-result images render natively where supported and stop on a text-only wire"
                    ``tool-result images render natively where supported and stop on a text-only wire``
                testCase
                    "Anthropic preserves native image evidence on an uncertain tool outcome"
                    ``Anthropic preserves native image evidence on an uncertain tool outcome``
                testCase
                    "ChatGPT continuation strips provider item ids only from the outbound clone"
                    ``ChatGPT continuation strips provider item ids only from the outbound clone``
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
                    "fromConfig rejects an active provider whose credential is unavailable"
                    ``fromConfig rejects an active provider whose credential is unavailable``
                testCase
                    "extractResponses projects semantics and preserves the complete Responses output for continuation"
                    ``extractResponses projects semantics and preserves the complete Responses output for continuation``
                testCase
                    "extractResponses rejects a function call without a usable provider call id"
                    ``extractResponses rejects a function call without a usable provider call id``
                testCase
                    "extractResponses rejects duplicate provider call ids"
                    ``extractResponses rejects duplicate provider call ids``
                testCase
                    "responsesInput replays complete output items and uses the provider call id for tool results"
                    ``responsesInput replays complete output items and uses the provider call id for tool results``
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
                    "ChatGPT standard and Responses Lite bodies keep their distinct Codex wire contracts"
                    ``ChatGPT standard and Responses Lite bodies keep their distinct Codex wire contracts``
                testCase
                    "ChatGPT subscription maps Ultra to Max only on its provider wire"
                    ``ChatGPT subscription maps Ultra to Max only on its provider wire``
                testCase
                    "ChatGPT WebSocket first request is a full Codex response.create"
                    ``ChatGPT WebSocket first request is a full Codex response.create``
                testCase
                    "ChatGPT WebSocket reuses only an exact completed prefix"
                    ``ChatGPT WebSocket reuses only an exact completed prefix``
                testCase
                    "Responses Lite WebSocket marks every request with Codex Lite metadata"
                    ``Responses Lite WebSocket marks every request with Codex Lite metadata``
                testCase
                    "ChatGPT WebSocket reuse leaves room for the configured model deadline"
                    ``ChatGPT WebSocket reuse leaves room for the configured model deadline``
                testCase
                    "ChatGPT session close does not wait for uncooperative model preparation"
                    ``ChatGPT session close does not wait for uncooperative model preparation``
                testCase
                    "ChatGPT request preparation does not hold the transport lease"
                    ``ChatGPT request preparation does not hold the transport lease``
                testCase
                    "responsesInput carries an input image as a native input_image plus a copyable handle marker"
                    ``responsesInput carries an input image as a native input_image plus a copyable handle marker``
                testCase
                    "CodexAuth decodes only the access-token expiry needed for refresh scheduling"
                    ``CodexAuth decodes only the access-token expiry needed for refresh scheduling``
                testCase
                    "CodexAuth.parse accepts the selected ChatGPT token record and ignores API-key-only auth"
                    ``CodexAuth.parse accepts the selected ChatGPT token record and ignores API-key-only auth``
                testCase
                    "CodexAuth.parse follows Codex managed-auth mode selection"
                    ``CodexAuth.parse follows Codex managed-auth mode selection``
                testCase
                    "CodexAuth rejects control characters before credentials can become HTTP headers"
                    ``CodexAuth rejects control characters before credentials can become HTTP headers``
                testCase
                    "CodexAuth refresh request and optional response patch match Codex"
                    ``CodexAuth refresh request and optional response patch match Codex``
                testCase
                    "CodexAuth refresh classification fences only rejected refresh authority"
                    ``CodexAuth refresh classification fences only rejected refresh authority``
                testCase
                    "CodexAuth.writeBack patches tokens atomically and preserves unrelated fields and permissions"
                    ``CodexAuth.writeBack patches tokens atomically and preserves unrelated fields and permissions``
                testCase
                    "CodexAuth source emits stable Codex backend headers for one principal"
                    ``CodexAuth source emits stable Codex backend headers for one principal``
                testCase
                    "CodexAuth source accepts an accountless personal session without inventing a routing header"
                    ``CodexAuth source accepts an accountless personal session without inventing a routing header``
                testCase
                    "CodexAuth principal binding has an unambiguous structural encoding"
                    ``CodexAuth principal binding has an unambiguous structural encoding``
                testCase
                    "CodexAuth binding separates opaque credentials without a stable user id"
                    ``CodexAuth binding separates opaque credentials without a stable user id``
                testCase
                    "CodexAuth refresh is asynchronous, persisted, and creates no private lock protocol"
                    ``CodexAuth refresh is asynchronous, persisted, and creates no private lock protocol``
                testCase
                    "CodexAuth atomic refresh preserves an owner-selected auth file symlink"
                    ``CodexAuth atomic refresh preserves an owner-selected auth file symlink``
                testCase
                    "CodexAuth 401 recovery persists a rotation without redispatching the model request"
                    ``CodexAuth 401 recovery persists a rotation without redispatching the model request``
                testCase
                    "CodexAuth writeback compares persisted credentials, not a derived refresh schedule"
                    ``CodexAuth writeback compares persisted credentials, not a derived refresh schedule``
                testCase
                    "CodexAuth source cancellation stops an uncompleted refresh without mutating auth.json"
                    ``CodexAuth source cancellation stops an uncompleted refresh without mutating auth.json``
                testCase
                    "CodexAuth commits a successful token rotation before honoring model-attempt cancellation"
                    ``CodexAuth commits a successful token rotation before honoring model-attempt cancellation``
                testCase
                    "CodexAuth transient refresh stays retryable while permanent rejection is cached"
                    ``CodexAuth transient refresh stays retryable while permanent rejection is cached``
                testCase
                    "CodexAuth source never redispatches a bearer it observed the provider reject"
                    ``CodexAuth source never redispatches a bearer it observed the provider reject``
                testCase
                    "CodexAuth refuses a refresh that changes the bound principal"
                    ``CodexAuth refuses a refresh that changes the bound principal``
                testCase
                    "CodexAuth.defaultAuthPath honors an absolute CODEX_HOME"
                    ``CodexAuth.defaultAuthPath honors an absolute CODEX_HOME``
                testCase
                    "resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)"
                    ``resolve marks openai-chatgpt usable when a codex session and contextWindow are present (the startup decision Program uses)``
                testCase
                    "fromConfig rejects openai-chatgpt with no codex session"
                    ``fromConfig rejects openai-chatgpt with no codex session``
                testCase
                    "fromConfig constructs each explicit ChatGPT subscription wire from the Codex session"
                    ``fromConfig constructs each explicit ChatGPT subscription wire from the Codex session``
                testCase
                    "fromConfig cannot redirect a ChatGPT subscription credential"
                    ``fromConfig cannot redirect a ChatGPT subscription credential`` ] ]
