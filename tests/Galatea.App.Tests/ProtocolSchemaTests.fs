module Galatea.App.ProtocolSchemaTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Protocol
open Galatea.App.Common

let private decode = Protocol.decode ClientLimits.maxObjectUtf8Bytes
let private receive = ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes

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
                        """{"prefix":"tool","url":"https://tool.example","env":["TOKEN"]}"""
                        """{"prefix":"tool","url":"https://tool.example","auth":{"env":"TOKEN","file":"/token"}}"""
                    ]

                Expect.isError
                    (JsonCodec.decodeText ProtocolCodecs.permissionsDto """{"mode":"unknown"}""")
                    "permission modes are typed at the configuration boundary"

                Expect.isError
                    (JsonCodec.decodeText ProtocolCodecs.todoItemSnapshot """{"title":"Task","status":"unknown"}""")
                    "todo state is typed at the reply boundary"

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
