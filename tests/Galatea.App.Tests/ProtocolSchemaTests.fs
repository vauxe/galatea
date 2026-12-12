module Galatea.App.ProtocolSchemaTests

open Galatea.Core
open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Protocol
open Galatea.App.Common

let private decode = Protocol.decode ClientLimits.maxObjectUtf8Bytes
let private receive = ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes

let private extraDirectories =
    [
        {
            path = (Path.Combine(Path.GetTempPath(), "docs"))
            access = WorkspaceAccess.ReadOnly
        }
        {
            path = (Path.Combine(Path.GetTempPath(), "output"))
            access = WorkspaceAccess.ReadWrite
        }
    ]

let tests =
    testList
        "protocol schema/unit"
        [
            testCase "resolved ProviderSettings round-trip with the wire fields"
            <| fun () ->
                let settings = SettingsFixtures.defaults.saved.Value
                let codec = ProtocolCodecs.providerSettings

                for connection in
                    [
                        settings.connection
                        ProviderConnection.ApiKey(
                            ApiKeyDialect.OpenAi,
                            "https://gateway.example/v1",
                            CredentialSource.File "/keys/api"
                        )
                        ProviderConnection.ChatGpt None
                        ProviderConnection.ChatGpt(Some "/keys/chatgpt")
                    ] do
                    let value =
                        { settings with
                            connection = connection
                        }

                    let encoded =
                        JsonCodec.writeString JsonCodec.compact (fun writer -> JsonCodec.encode codec writer value)

                    Expect.equal (JsonCodec.decodeText codec encoded) (Ok value) "the connection survives the wire"
                    use json = JsonDocument.Parse encoded

                    Expect.equal
                        (json.RootElement.GetProperty("base_url").GetString())
                        value.base_url
                        "mandatory resolved URL"

            testCase "provider and MCP alternatives reject conflicting authority before host settings"
            <| fun () ->
                let refuses codec invalid =
                    for raw in invalid do
                        Expect.isError (JsonCodec.decodeText codec raw) raw

                refuses
                    ProtocolCodecs.providerDto
                    [
                        """{"kind":"openai"}"""
                        """{"kind":"openai","key_env":"KEY","key_file":"/key"}"""
                        """{"kind":"anthropic","key_env":"KEY","auth_file":"/login"}"""
                        """{"kind":"chatgpt","key_env":"KEY"}"""
                        """{"kind":"chatgpt","base_url":"https://other.example/v1"}"""
                    ]

                refuses
                    ProtocolCodecs.mcpMountDto
                    [
                        """{"prefix":"tool"}"""
                        """{"prefix":"tool","command":"mcp","url":"https://tool.example"}"""
                        """{"prefix":"tool","command":"mcp","auth":{"env":"TOKEN"}}"""
                        """{"prefix":"tool","command":"mcp","headers":[]}"""
                        """{"prefix":"tool","url":"https://tool.example","env":["TOKEN"]}"""
                        """{"prefix":"tool","url":"https://tool.example","auth":{"env":"TOKEN","file":"/token"}}"""
                    ]

                refuses
                    ProtocolCodecs.mcpHeaderDto
                    [
                        """{"name":"X-Test"}"""
                        """{"name":"X-Test","value":"","env":"TOKEN"}"""
                        """{"name":"X-Test","env":"TOKEN","file":"/token"}"""
                        """{"name":"X-Test","file":"/token","value":"literal"}"""
                    ]

                Expect.isError
                    (JsonCodec.decodeText ProtocolCodecs.permissionsDto """{"mode":"unknown"}""")
                    "permission modes are typed at the configuration boundary"

                Expect.isError
                    (JsonCodec.decodeText ProtocolCodecs.todoItem """{"title":"Task","status":"unknown"}""")
                    "todo state is typed at the reply boundary"

            testCase "shared todo and worktree states retain their exact v9 JSON"
            <| fun () ->
                let todos = [ "pending"; "in_progress"; "done"; "skipped"; "failed" ]
                let states = [ "creating"; "active"; "sealed"; "reclaim_pending"; "reclaimed" ]

                for status, key in List.zip TodoStatus.values todos do
                    let item = { title = "Task"; status = status }
                    let wire = $$"""{"title":"Task","status":"{{key}}"}"""
                    Expect.equal (TodoStatus.tryOfKey key) (Some status) key
                    Expect.equal (JsonCodec.encodeToString ProtocolCodecs.todoItem item) wire key
                    Expect.equal (JsonCodec.decodeText ProtocolCodecs.todoItem wire) (Ok item) key

                for state, key in List.zip WorktreeState.values states do
                    let wire = "\"" + key + "\""
                    Expect.equal (WorktreeState.tryOfKey key) (Some state) key
                    Expect.equal (JsonCodec.encodeToString ProtocolCodecs.worktreeState state) wire key
                    Expect.equal (JsonCodec.decodeText ProtocolCodecs.worktreeState wire) (Ok state) key

                Expect.isNone (WorktreeState.tryOfKey "unknown") "invalid stored state"
                Expect.isNone (TodoStatus.tryOfKey "InProgress") "the store's JSON tag is not a wire key"

            testCase "replacing a binding preserves every creation-only field"
            <| fun () ->
                let creation =
                    { SessionSetup.empty with
                        title = Some "Review"
                        instructions = Some "Check changes"
                        profile = Some "reviewer"
                        raw_prompt = Some false
                        max_budget = Some 100L
                        worktree = Some true
                    }

                let binding =
                    {
                        provider = Some "mock"
                        model = Some "chosen"
                        reasoning_effort = Change.Clear
                        workdir = Some(AbsolutePath.create (Path.GetTempPath()))
                        tools = Some []
                        permission_mode = Some PermissionMode.Plan
                        escalation = Some EscalationPolicy.Deny
                        extra_dirs = Some extraDirectories
                    }

                let setup = SessionSetup.withBinding binding creation
                Expect.equal (SessionSetup.toBinding setup) binding "all eight binding fields"
                Expect.equal (SessionSetup.withBinding BindingRequest.empty setup) creation "clearing a binding"

            testCase "HTTP MCP settings round-trip all header sources"
            <| fun () ->
                let raw =
                    """{"prefix":"tool","url":"https://tool.example","headers":[{"name":"X-Literal","value":""},{"name":"X-Env","env":"TOKEN"},{"name":"X-File","file":"/header"}]}"""

                let expected =
                    McpMountDto.Http(
                        "tool",
                        None,
                        None,
                        "https://tool.example",
                        None,
                        Some
                            [
                                {
                                    name = "X-Literal"
                                    value = McpHeaderValueDto.Value ""
                                }
                                {
                                    name = "X-Env"
                                    value = McpHeaderValueDto.Environment "TOKEN"
                                }
                                {
                                    name = "X-File"
                                    value = McpHeaderValueDto.File "/header"
                                }
                            ]
                    )

                let codec = ProtocolCodecs.mcpMountDto
                Expect.equal (JsonCodec.decodeText codec raw) (Ok expected) "flat HTTP config"
                Expect.equal (JsonCodec.encodeToString codec expected) raw "stable wire names and source shapes"

            testCase "Session creation round-trips the worktree flag and permission mode"
            <| fun () ->
                for worktree in [ None; Some false; Some true ] do
                    let setup =
                        { SessionSetup.empty with
                            workdir = Some(AbsolutePath.create (Path.GetTempPath()))
                            worktree = worktree
                            permission_mode = Some PermissionMode.Default
                            escalation = Some EscalationPolicy.Ask
                        }

                    let request =
                        Request.Message
                            {
                                id = "create"
                                text = "Review the change"
                                attachments = []
                                non_interactive = false
                                context_only = false
                                json_schema = None
                                command = None
                                admission = MessageAdmission.Default
                                target = MessageTarget.Selector("review", setup)
                            }

                    let wire = ClientProtocol.encode request
                    Expect.equal (decode wire) (Ok request) "Session setup round-trips"
                    use document = JsonDocument.Parse wire
                    let target = (TestJson.payload document.RootElement).GetProperty "target"
                    let fields = target.GetProperty "setup"

                    let flag =
                        TestJson.tryField "worktree" fields
                        |> Option.map (fun value -> value.GetBoolean())

                    Expect.equal flag worktree "only the supplied flag is written"
                    Expect.equal (TestJson.fieldText "permission_mode" fields) "default" "canonical wire mode"
                    Expect.equal (TestJson.fieldText "escalation" fields) "ask" "escalation policy"

                    if worktree = Some true then
                        Expect.isError
                            (decode (wire.Replace("\"worktree\":true", "\"worktree\":\"true\"")))
                            "the wire requires a Boolean"

            testCase "Session setup accepts an optional title"
            <| fun () ->
                let codec = ProtocolCodecs.sessionSetup
                let title = String.replicate 128 "🌊"
                let tooLong = title + "a"

                for value, expected in
                    [
                        SessionSetup.empty, """{}"""
                        { SessionSetup.empty with
                            title = Some " Review "
                        },
                        """{"title":" Review "}"""
                    ] do
                    Expect.equal (JsonCodec.encodeToString codec value) expected "creation settings on the wire"
                    Expect.equal (JsonCodec.decodeText codec expected) (Ok value) "setup round-trip"

                Expect.isOk (JsonCodec.decodeText codec $$"""{"title":"{{title}}"}""") "512 UTF-8 bytes"

                for invalid in
                    [
                        """{"title":""}"""
                        """{"title":" \t"}"""
                        """{"title":null}"""
                        $$"""{"title":"{{tooLong}}"}"""
                    ] do
                    Expect.isError (JsonCodec.decodeText codec invalid) invalid

            testCase "extra directory request fields preserve omission, clearing, and ordered grants"
            <| fun () ->
                for directories in [ None; Some []; Some extraDirectories ] do
                    let setup =
                        { SessionSetup.empty with
                            extra_dirs = directories
                        }

                    let change =
                        { BindingRequest.empty with
                            extra_dirs = directories
                        }

                    let message target admission =
                        Request.Message
                            {
                                id = "m"
                                text = "Review the change"
                                attachments = []
                                non_interactive = false
                                context_only = false
                                json_schema = None
                                command = None
                                target = target
                                admission = admission
                            }

                    let idle =
                        MessageAdmission.RequireIdle(
                            Some
                                {
                                    binding = Some change
                                    max_budget = None
                                }
                        )

                    for request, path in
                        [
                            message (MessageTarget.Selector("main", setup)) MessageAdmission.Default,
                            [ "target"; "setup" ]
                            Request.Control("bind", ControlRequest.Bind("session", change)), [ "change" ]
                            message (MessageTarget.Session "session") idle, [ "idle_overrides"; "binding" ]
                        ] do
                        let wire = ClientProtocol.encode request
                        Expect.equal (decode wire) (Ok request) "extra directories round-trip"
                        use document = JsonDocument.Parse wire

                        let fields =
                            path
                            |> List.fold
                                (fun (node: JsonElement) (key: string) -> node.GetProperty key)
                                (TestJson.payload document.RootElement)

                        let accessKeys =
                            TestJson.tryField "extra_dirs" fields
                            |> Option.map (fun items ->
                                [
                                    for item in items.EnumerateArray() ->
                                        item.GetProperty("access").GetString() |> nonNull
                                ])

                        let expectedKeys =
                            directories
                            |> Option.map (fun grants -> if grants.IsEmpty then [] else [ "read_only"; "read_write" ])

                        Expect.equal accessKeys expectedKeys "only a supplied list appears, using the canonical modes"

            testCase "extra directory wire values require absolute paths, valid access, and at most sixteen entries"
            <| fun () ->
                let path = extraDirectories.Head.path
                let address = TestJson.text path

                let grant access =
                    $"""{{"path":{address},"access":"{access}"}}"""

                let directories items =
                    """{"extra_dirs":[""" + String.concat "," items + "]}"

                let decodeFields codec =
                    for invalid in
                        [
                            """{"path":"relative","access":"read_only"}"""
                            grant "ro"
                            $"""{{"path":{address}}}"""
                            $"""{{"path":{address},"access":"read_only","write":true}}"""
                        ] do
                        Expect.isError (JsonCodec.decodeText codec (directories [ invalid ])) "invalid grant refused"

                    let decodeCount count =
                        JsonCodec.decodeText codec (directories (List.replicate count (grant "read_only")))

                    Expect.isOk (decodeCount ClientLimits.maxExtraDirs) "at the directory limit"
                    Expect.isError (decodeCount (ClientLimits.maxExtraDirs + 1)) "over the directory limit"

                decodeFields ProtocolCodecs.sessionSetup
                decodeFields ProtocolCodecs.bindingRequest

            testCase "Session detail reports extra directories and defaults an absent field to empty"
            <| fun () ->
                for directories in [ []; extraDirectories ] do
                    let detail =
                        { QueryResponseFixtures.snapshot "session" with
                            extra_dirs = directories
                        }

                    let frame = ServerFrame.Event(HostEvent.Session detail)
                    let wire = Protocol.encode frame
                    Expect.equal (receive wire) (Ok frame) "detail survives the wire"
                    use document = JsonDocument.Parse wire
                    let fields = TestJson.payload document.RootElement

                    Expect.equal
                        ((TestJson.tryField "extra_dirs" fields).IsSome)
                        (not directories.IsEmpty)
                        "legacy empty detail retains its shape"

            testCase "invalid record identities cannot reach the client projection"
            <| fun () ->
                let message = HistoryResponseFixtures.user "s" "record-placeholder" None 1L "hello"

                for invalid in [ ""; "   " ] do
                    let reject frame =
                        let wire = (Protocol.encode frame).Replace("record-placeholder", invalid)

                        match receive wire with
                        | Error _ when Response.requestId frame = None -> ()
                        | Error(ClientReadError.InvalidReply(id, _)) ->
                            Expect.equal (Some id) (Response.requestId frame) "malformed correlated reply"
                        | result -> failtestf "accepted invalid identity %O" result

                    reject (ServerFrame.Event(HostEvent.Message message))

                    reject (
                        ServerFrame.Reply("q", HostReply.Accepted(AdmissionKind.Message, "s", "record-placeholder", 1L))
                    )

                    reject (
                        ServerFrame.Reply("q", HostReply.History("s", HistoryResponseFixtures.page [ message ] [] None))
                    )

            testCase "request, session and host errors round-trip their one owner"
            <| fun () ->
                for owner in [ ProblemOwner.Request "q"; ProblemOwner.Session "s"; ProblemOwner.Host ] do
                    let frame =
                        ServerFrame.Problem
                            {
                                owner = owner
                                code = ProblemCode.Unavailable
                                text = "busy"
                            }

                    Expect.equal (receive (Protocol.encode frame)) (Ok frame) "lossless attribution"

            testCase "capability searches count Unicode scalars on both sides of the wire"
            <| fun () ->
                let query length =
                    Request.Settings(
                        "q",
                        SettingsRequest.Capabilities(
                            CapabilityQuery.create
                                {
                                    session_id = None
                                    profile = None
                                    query = String.replicate length "🌊"
                                    cursor = None
                                    page_size = 1
                                }
                            |> Result.defaultWith (invalidArg "query")
                        )
                    )

                for length in [ 129; 256 ] do
                    let request = query length
                    Expect.equal (decode (ClientProtocol.encode request)) (Ok request) "astral scalars round-trip"

                Expect.throwsT<ArgumentException>
                    (fun () -> ClientProtocol.encode (query 257) |> ignore)
                    "257 scalars exceed the limit"

            testCase "invalid requests retain only a unique valid correlation ID"
            <| fun () ->
                for raw, expected in
                    [
                        """{"v":1,"type":"request","id":"i","op":"host.status","args":{}}""", Some "i"
                        (TestJson.currentFrame """{"type":"reply","id":"i","op":"host.status","args":{}}"""), Some "i"
                        (TestJson.currentFrame """{"type":"request","id":"i","op":"unknown","args":{}}"""), Some "i"
                        (TestJson.currentFrame """{"type":"request","id":"i","op":"host.status","args":{"extra":1}}"""),
                        Some "i"
                        (TestJson.currentFrame
                            """{"type":"request","id":"i","op":"session.control","args":{"kind":"unknown"}}"""),
                        Some "i"
                        (TestJson.currentFrame """{"type":"request","id":"i","id":"j","op":"host.status","args":{}}"""),
                        None
                        (TestJson.currentFrame
                            """{"type":"request","id":"i","op":"session.get","args":{"target":"s","target":"s"}}"""),
                        Some "i"
                    ] do
                    match decode raw with
                    | Error p -> Expect.equal p.id expected raw
                    | Ok _ -> failtest raw

            testCase "only a reply can correlate a malformed payload"
            <| fun () ->
                for members in
                    [
                        """"result":{"op":"host.quit"},"error":{"code":"refused","text":"closed"}"""
                        """"error":{"code":"new","text":"closed"}"""
                        """"result":{"op":"unknown"}"""
                        """"error":{"code":"refused","text":"closed","extra":1}"""
                    ] do
                    match receive ((TestJson.currentFrame """{"type":"reply","id":"i",""") + members + "}") with
                    | Error(ClientReadError.InvalidReply(id, _)) -> Expect.equal id "i" members
                    | _ -> failtest members

                Expect.isError
                    (receive (TestJson.currentFrame """{"type":"event","id":"i","event":"unknown","data":{}}"""))
                    "an event cannot own a reply"

            testCase "frame and identity limits count UTF-8 bytes"
            <| fun () ->
                let raw = ClientProtocol.encode (Request.HostStatus("id", None, None))
                let padded = raw.PadRight(ClientLimits.maxObjectUtf8Bytes)
                Expect.isOk (decode padded) "exact frame limit"
                Expect.isError (decode (padded + " ")) "one byte over"

                let request id =
                    raw.Replace("\"id\":\"id\"", "\"id\":\"" + id + "\"")

                Expect.isOk (decode (request (String.replicate 64 "🌊"))) "256 bytes"
                Expect.isError (decode (request (String.replicate 65 "🌊"))) "260 bytes"

            testCase "decoders enforce independent range, identity and tool-list boundaries"
            <| fun () ->
                let request op args =
                    (TestJson.currentFrame """{"type":"request","id":"i","op":""")
                    + TestJson.text op
                    + ""","args":"""
                    + args
                    + "}"

                let numeric field (low: int64) (high: int64) make =
                    for value in
                        [
                            low - 1L
                            low
                            high
                            if high < Int64.MaxValue then
                                high + 1L
                        ] do
                        let expected = low <= value && value <= high
                        Expect.equal (decode (make value) |> Result.isOk) expected (field + string<int64> value)

                let groupAfter n =
                    request "group" ($"""{{"kind":"history","group_id":"g","after":{n}}}""")

                numeric "after" 0L Int64.MaxValue groupAfter

                let historyView view =
                    request "session.history" ("""{"session":"s","view":""" + view + "}")

                let conversation size after =
                    historyView (
                        $"""{{"kind":"conversation","conversation_query":{{"page_size":{size},"after":{after}}}}}"""
                    )

                numeric "page_size" 1L 32L (fun n -> conversation n 0L)
                numeric "after" 0L Int64.MaxValue (conversation 1L)

                let slice offset maximum index =
                    historyView (
                        $"""{{"kind":"record_text","record":"m","field":{{"kind":"part","index":{index}}},"range":{{"offset":{offset},"maximum_bytes":{maximum}}}}}"""
                    )

                numeric "offset" 0L Int64.MaxValue (fun n -> slice n 4L 0L)
                numeric "maximum_bytes" 4L 16384L (fun n -> slice 0L n 0L)
                numeric "index" 0L (int64 Int32.MaxValue) (slice 0L 4L)

                numeric "page_size" 1L 100L (fun n ->
                    request
                        "settings"
                        ($"""{{"kind":"capabilities","capability_query":{{"query":"","page_size":{n}}}}}"""))

                numeric "max_budget" 1L Int64.MaxValue (fun n ->
                    request
                        "session.message"
                        ($"""{{"text":"x","attachments":[],"context_only":false,"require_idle":true,"idle_overrides":{{"max_budget":{n}}},"target":{{"kind":"session","id":"s"}}}}"""))

                numeric "tokens" 0L Int64.MaxValue (fun n ->
                    request "session.control" ($"""{{"kind":"budget","session":"s","tokens":{n}}}"""))

                for id, expected in
                    [
                        "", false
                        " ", false
                        "x", true
                        String('x', 256), true
                        String('x', 257), false
                    ] do
                    Expect.equal
                        (decode (request "group" ("""{"kind":"history","group_id":""" + TestJson.text id + "}"))
                         |> Result.isOk)
                        expected
                        "wire identity"

                let page names =
                    (TestJson.currentFrame
                        """{"type":"reply","id":"q","result":{"op":"settings.capabilities","items":{"entries":[],"inherited_tools":[""")
                    + String.concat "," names
                    + "]}}}"

                for count, expected in [ 0, true; 4096, true; 4097, false ] do
                    let raw = page [ for i in 1..count -> TestJson.text (string<int> i) ]

                    match receive raw with
                    | Ok(ServerFrame.Reply(_, HostReply.Capabilities _)) ->
                        Expect.isTrue expected "within the wire limit"
                    | Error(ClientReadError.InvalidReply(id, _)) ->
                        Expect.equal (expected, id) (false, "q") "correlated refusal"
                    | other -> failtestf "unexpected capability response %O" other

                match receive (page [ TestJson.text "tool"; TestJson.text "tool" ]) with
                | Error(ClientReadError.InvalidReply(id, _)) -> Expect.equal id "q" "duplicate inherited tool refused"
                | other -> failtestf "Expected duplicate-tool refusal, got %O" other

                Expect.isError (decode ((groupAfter 2L).Replace("2}", "2.0}"))) "wire requires integer token spelling"

                Expect.isError
                    (decode ((groupAfter 2L).Replace("\"after\":2", "\"after\":2,\"after\":2")))
                    "wire rejects duplicate members"

                let unicode = String.replicate 65 "🌊"

                Expect.isError
                    (decode (request "group" ("""{"kind":"history","group_id":""" + TestJson.text unicode + "}")))
                    "65 scalars exceed the tighter UTF-8 budget"

            testCase "malformed nested targets never acknowledge a read or enter the timeline"
            <| fun () ->
                let message = HistoryResponseFixtures.user "B" "m" None 1L "foreign"
                let task = HistoryResponseFixtures.task "B" "t" "c" "read" TaskRunState.Running

                let read =
                    Request.ReadHistory(
                        "q",
                        {
                            session = "A"
                            view = HistoryReadView.Conversation ConversationQuery.empty
                        }
                    )

                let groupMessage =
                    {
                        group_id = "B"
                        seq = 1L
                        id = "m"
                        sender = GroupSender.User
                        content = "foreign"
                    }

                let checkPage after seqs next expected =
                    let req = Request.Group("q", GroupRequest.History("B", Some after))

                    let page =
                        {
                            group_id = "B"
                            messages = seqs |> List.map (fun seq -> { groupMessage with seq = seq })
                            next_after = next
                        }

                    Expect.equal
                        (Response.matches req (ServerFrame.Reply("q", HostReply.Group(GroupReply.History page))))
                        expected
                        "only monotone pages settle the read"

                checkPage 2L [] (Some Int64.MaxValue) false
                checkPage 2L [ 3L; 3L ] None false
                checkPage 2L [ 4L; 3L ] None false
                checkPage 2L [ 2L ] None false
                checkPage 2L [ 3L; 5L ] (Some 4L) false
                checkPage 2L [ 3L; 5L ] (Some 5L) true
                checkPage 2L [] None true

                let history messages tasks =
                    ServerFrame.Reply("q", HostReply.History("A", HistoryResponseFixtures.page messages tasks None))

                for request, frame in
                    [
                        read, history [ message ] []
                        read, history [] [ task ]
                        Request.Group("q", GroupRequest.History("A", None)),
                        ServerFrame.Reply(
                            "q",
                            HostReply.Group(
                                GroupReply.History
                                    {
                                        group_id = "A"
                                        messages = [ groupMessage ]
                                        next_after = None
                                    }
                            )
                        )
                    ] do
                    Expect.isFalse (Response.matches request frame) "inner ID mismatch"

                    let initial = Galatea.Tui.ClientState.create (Path.GetTempPath()) "A"

                    let waiting, _ =
                        Galatea.Tui.ClientRequests.sendBackground
                            "A"
                            None
                            Galatea.Tui.RequestContext.Default
                            request
                            initial

                    let after, _ =
                        Galatea.Tui.ClientTransition.update 0L (Galatea.Tui.ClientEvent.Received frame) waiting

                    Expect.isFalse (after.pending.ContainsKey "q") "client retires the invalid page"

                    Expect.equal
                        (after.records, after.groupDirectory)
                        (initial.records, initial.groupDirectory)
                        "no foreign records merged"

                    match receive (Protocol.encode frame) with
                    | Error(ClientReadError.InvalidReply(id, _)) -> Expect.equal id "q" "reject entire reply"
                    | other -> failtestf "foreign row accepted %O" other

                let frame = ServerFrame.Event(HostEvent.GroupMessage groupMessage)
                let encoded = Protocol.encode frame
                Expect.equal (receive encoded) (Ok frame) "matching Group message round-trips"

                use document = JsonDocument.Parse encoded
                let data = document.RootElement.GetProperty "data"

                Expect.equal
                    (data.GetRawText())
                    (JsonCodec.encodeToString ProtocolCodecs.groupMessage groupMessage)
                    "the event data is the message itself"

                Expect.throwsT<ArgumentException>
                    (fun () -> Protocol.encode (ServerFrame.Event(HostEvent.TurnFinished("A", ""))) |> ignore)
                    "writer rejects empty receipt"

            testCase "a matching request ID cannot acknowledge a different target"
            <| fun () ->
                let reply = ServerFrame.Reply("i", HostReply.Subscribed(Some "other"))
                Expect.isFalse (Response.matches (Request.Subscribe("i", Some "session")) reply) "wrong subscription"
                Expect.isTrue (Response.matches (Request.Subscribe("i", Some "other")) reply) "matching subscription"
                let deleted = ServerFrame.Reply("i", HostReply.Deleted("other", 1))
                Expect.isFalse (Response.matches (Request.DeleteSession("i", "session", true)) deleted) "wrong deletion"
        ]
