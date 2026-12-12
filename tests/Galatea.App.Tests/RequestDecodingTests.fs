module Galatea.App.RequestDecodingTests

open Galatea.Core
open Galatea.App.Common
open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Protocol

let private directory =
    Path.GetFullPath(Path.Combine(Path.GetTempPath(), "project"))

let private message target extra : Request =
    Request.Message(
        {
            id = "m"
            target = target
            text = "hello"
            attachments = [ "a.txt" ]
            admission = MessageAdmission.Default
            non_interactive = false
            context_only = false
            json_schema = None
            command = None
        }
        |> extra
    )

let private binding model effort workdir tools : Request =
    Request.Control(
        "c",
        ControlRequest.Bind(
            "s",
            {
                provider = None
                model = model
                reasoning_effort = Change.ofOverride effort
                workdir = Option.map AbsolutePath.create workdir
                tools = tools
                permission_mode = None
                escalation = None
                extra_dirs = None
            }
        )
    )

let private conversation: ConversationQuery =
    {
        query = Some "needle"
        around = Some(RecordId.create "around")
        cursor = Some "next"
        after = Some 3L
        pageSize = 7
    }

let private history view : Request =
    Request.ReadHistory("h", { session = "s"; view = view })

let private slice: HistoryRange =
    {
        offset = 4294967296L
        maximumBytes = 128
    }

let private requests: (string * Request) list =
    [
        "by command", Request.Run("q", RunRequest.Lookup(RunKey.Command "command"))
        "by receipt", Request.Run("q", RunRequest.Lookup(RunKey.Input "input"))
        "resume held", Request.Run("q", RunRequest.Resume("store", "input"))
        "answer", Request.Answer("a", "s", "q", "yes")
        "quit", Request.QuitAgent "q"
        "rename",
        Request.Rename(
            "r",
            {
                session_id = "s"
                title = "New title"
            }
        )
        "continue in directory", Request.ContinueSession("continue", AbsolutePath.create directory)
        "sessions", Request.Sessions("s", SessionsQuery.empty)
        "host status continuation", Request.HostStatus("s", Some "opaque", Some 2)
        "require idle without overrides",
        message (MessageTarget.Session "s") (fun m ->
            { m with
                admission = MessageAdmission.RequireIdle None
            })
        "sessions filtered",
        Request.Sessions(
            "s",
            {
                query = Some "q"
                include_ended = true
                attention_only = true
                cursor = Some "c"
            }
        )
        "message selector",
        message
            (MessageTarget.Selector(
                "main",
                { SessionSetup.empty with
                    workdir = Some(AbsolutePath.create directory)
                    provider = Some "provider"
                    model = Some "model"
                    reasoning_effort = Galatea.Protocol.Change.Set "high"
                    instructions = Some "附加指令"
                }
            ))
            id
        "message selector cleared effort",
        message
            (MessageTarget.Selector(
                "main",
                { SessionSetup.empty with
                    reasoning_effort = Galatea.Protocol.Change.Clear
                }
            ))
            id
        "message selector bare", message (MessageTarget.Selector("main", SessionSetup.empty)) id
        "message session", message (MessageTarget.Session "s") id
        "idle message with overrides",
        message (MessageTarget.Session "s") (fun message ->
            { message with
                admission =
                    MessageAdmission.RequireIdle(
                        Some
                            {
                                binding =
                                    Some
                                        { BindingRequest.empty with
                                            model = Some "new-model"
                                            reasoning_effort = Galatea.Protocol.Change.Set "low"
                                        }
                                max_budget = Some 70L
                            }
                    )
            })
        "context-only message",
        message (MessageTarget.Session "s") (fun message -> { message with context_only = true })
        "control cancel", Request.Control("c", ControlRequest.Cancel("s", None))
        "control cancel receipt", Request.Control("c", ControlRequest.Cancel("s", Some "receipt"))
        "btw", Request.Btw("b", "s", "why this path?")
        "focused compact", Request.Control("c", ControlRequest.Compact("s", Some "file names"))
        "control close", Request.Control("c", ControlRequest.Close "s")
        "control compact", Request.Control("c", ControlRequest.Compact("s", None))
        "control rewind", Request.Control("c", ControlRequest.Rewind("s", "i"))
        "control fork", Request.Control("c", ControlRequest.Fork("s", "sel", Some "i"))
        "control fork bare", Request.Control("c", ControlRequest.Fork("s", "sel", None))
        "control budget", Request.Control("c", ControlRequest.Budget("s", 12_345L))
        "control bind unchanged", binding None None None None
        "control bind clear", binding None (Some None) None None
        "control bind set", binding (Some "m") (Some(Some "low")) (Some directory) (Some [ "a"; "b" ])
        "control bind permission mode",
        Request.Control(
            "c",
            ControlRequest.Bind(
                "s",
                { BindingRequest.empty with
                    permission_mode = Some PermissionMode.Plan
                }
            )
        )
        "control bind provider",
        Request.Control(
            "c",
            ControlRequest.Bind(
                "s",
                { BindingRequest.empty with
                    provider = Some "gateway"
                    model = Some "m"
                }
            )
        )
        "history draft", history (HistoryReadView.InputDraft(RecordId.create "input"))
        "history text", history (HistoryReadView.RecordText(RecordId.create "r", RecordField.Reasoning, slice))
        "history conversation", history (HistoryReadView.Conversation conversation)
        "history conversation bare", history (HistoryReadView.Conversation ConversationQuery.empty)
        "settings get", Request.Settings("s", SettingsRequest.Get None)
        "settings get workdir", Request.Settings("s", SettingsRequest.Get(Some directory))
        "settings set",
        Request.Settings(
            "s",
            SettingsRequest.Update(
                "version",
                [
                    ConfigurationSection.Model None
                    ConfigurationSection.Providers(
                        Some(
                            Map.ofList
                                [
                                    "custom",
                                    SettingsFixtures.provider
                                        ProviderKind.OpenAi
                                        (Some "https://example.test")
                                        (Some "KEY")
                                        None
                                        None
                                ]
                        )
                    )
                    ConfigurationSection.Shell(Some { pass_env = Some [ "PASSED" ] })
                    ConfigurationSection.Mcp(Some [])
                ]
            )
        )
        "settings capabilities",
        Request.Settings(
            "s",
            SettingsRequest.Capabilities(
                CapabilityQuery.create
                    {
                        session_id = Some "s"
                        profile = None
                        query = "tool"
                        cursor = Some "c"
                        page_size = 10
                    }
                |> Result.defaultWith (invalidArg "query")
            )
        )
    ]

let private problem raw =
    match Protocol.decode 65_536 raw with
    | Error problem -> problem
    | Ok request -> failtestf "Expected a refusal, decoded %O" request

let private refuses (id: string option) (expected: string) raw =
    let found = problem raw
    Expect.equal found.text expected raw
    Expect.equal found.id id ("request id correlation for " + raw)

let tests =
    testList
        "request decoding/unit"
        [
            testCase "every request case round-trips through its encoder"
            <| fun () ->
                for name, request in requests do
                    match ClientProtocol.encode request |> Protocol.decode 65_536 with
                    | Ok decoded -> Expect.equal decoded request name
                    | Error found -> failtestf "%s: %O" name found

            testCase "message JSON schema preserves v9 bytes on omission and round-trips when supplied"
            <| fun () ->
                let absent = message (MessageTarget.Session "s") id

                let frozen =
                    """{"v":9,"type":"request","id":"m","op":"session.message","args":{"text":"hello","attachments":["a.txt"],"context_only":false,"target":{"kind":"session","id":"s"}}}"""

                Expect.equal (ClientProtocol.encode absent) frozen "existing request bytes"
                Expect.equal (Protocol.decode 4096 frozen) (Ok absent) "non_interactive defaults to false"

                let schema = """ {"type":"object"} """

                let request =
                    message (MessageTarget.Session "s") (fun m ->
                        { m with
                            json_schema = Some schema
                            non_interactive = true
                        })

                let encoded = ClientProtocol.encode request
                use frame = JsonDocument.Parse encoded
                let args = TestJson.payload frame.RootElement
                Expect.equal (TestJson.fieldText "json_schema" args) schema "schema text retains its bytes"
                Expect.equal (Protocol.decode 4096 encoded) (Ok request) "the schema round-trips"

            testCase "message JSON schema requires a string"
            <| fun () ->
                let args =
                    """{"type":"request","id":"m","op":"session.message","args":{"text":"hello","attachments":[],"context_only":false,"target":{"kind":"session","id":"s"},"""

                for fragment, detail in
                    [
                        """"json_schema":{"type":"object"}""", "$.args.json_schema has the wrong value type"
                        """"json_schema":null""", "$.args.json_schema has the wrong value type"
                    ] do
                    refuses (Some "m") detail (TestJson.currentFrame (args + fragment + "}}"))

            testCase "headless options scope JSON schema to print"
            <| fun () ->
                let schema = """ {"type":"object"} """
                let parse = Array.ofList >> CliArgs.parse (Directory.GetCurrentDirectory())

                match parse [ "-p"; "--json-schema"; schema ] with
                | Ok(CliInvocation.Print options) ->
                    Expect.equal options.jsonSchema (Some schema) "schema string retains whitespace"
                | Error reason -> failtest reason
                | Ok _ -> failtest "expected print options"

                for args in
                    [
                        [ "--json-schema"; schema ]
                        [ "-p"; "--json-schema"; "{" ]
                        [ "-p"; "--json-schema"; schema; "--json-schema"; schema ]
                    ] do
                    Expect.isError (parse args) (String.concat " " args)

            testCase "inline Group member rejects a blank workdir from a form and from the wire"
            <| fun () ->
                let codec = ProtocolCodecs.inlineAgentSpec
                let memberJson = """{"workspace":"none","handle":"reader","is_coordinator":false}"""

                let member_: GroupPresetMember =
                    {
                        handle = "reader"
                        role_prompt = None
                        profile = None
                        is_coordinator = false
                        workspace = GroupWorkspace.DirRo
                        provider = None
                        model = None
                        reasoning_effort = Change.Keep
                    }

                Expect.isError (GroupPreset.withWorkdir member_ (Some " ")) "local form"
                let wire = memberJson.Replace("}", ""","workdir":" "}""")
                Expect.isError (JsonCodec.decodeText codec wire) "wire field"

            testCase "draft capability queries omit the session ID and validate identity"
            <| fun () ->
                let request =
                    Request.Settings(
                        "draft-tools",
                        SettingsRequest.Capabilities(
                            CapabilityQuery.create
                                {
                                    session_id = None
                                    profile = Some "reviewer"
                                    query = ""
                                    cursor = None
                                    page_size = 30
                                }
                            |> Result.defaultWith (invalidArg "query")
                        )
                    )

                let wire = ClientProtocol.encode request
                Expect.isFalse (wire.Contains "session_id") "a draft omits its session ID"
                Expect.equal (Protocol.decode 4096 wire) (Ok request) "draft query round trip"

                refuses
                    (Some "tools")
                    "$.args.capability_query.session_id must contain a non-whitespace character."
                    (TestJson.currentFrame
                        """{"type":"request","id":"tools","op":"settings","args":{"kind":"capabilities","capability_query":{"session_id":"  ","page_size":30,"query":""}}}""")

                refuses
                    (Some "tools")
                    "$.args.capability_query cannot contain both session_id and profile."
                    (TestJson.currentFrame
                        """{"type":"request","id":"tools","op":"settings","args":{"kind":"capabilities","capability_query":{"session_id":"s","profile":"reviewer","page_size":30,"query":""}}}""")

            testCase "a missing member names its path and keeps the request id"
            <| fun () ->
                refuses
                    (Some "m")
                    "$.args.text is required"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                refuses
                    (Some "a")
                    "$.args.question is required"
                    (TestJson.currentFrame
                        """{"type":"request","id":"a","op":"session.answer","args":{"text":"x","session":"s"}}""")

                refuses
                    (Some "c")
                    "$.args.tokens is required"
                    (TestJson.currentFrame
                        """{"type":"request","id":"c","op":"session.control","args":{"session":"s","kind":"budget"}}""")

                refuses
                    (Some "h")
                    "$.args.view.kind is not a known case"
                    (TestJson.currentFrame
                        """{"type":"request","id":"h","op":"session.history","args":{"session":"s","view":{"kind":"content_bytes"}}}""")

                refuses
                    (Some "s")
                    "$.args.expected_version is required"
                    (TestJson.currentFrame
                        """{"type":"request","id":"s","op":"settings","args":{"kind":"update","sections":[{"kind":"hooks"}]}}""")

            testCase "cancel omits the optional receipt or validates its identity"
            <| fun () ->
                let encoded =
                    ClientProtocol.encode (Request.Control("c", ControlRequest.Cancel("s", None)))

                use packet = JsonDocument.Parse encoded
                Expect.isFalse (packet.RootElement.TryGetProperty("input") |> fst) "session cancel omits input"

                refuses
                    (Some "c")
                    "$.args.input must contain a non-whitespace character."
                    (TestJson.currentFrame
                        """{"type":"request","id":"c","op":"session.control","args":{"session":"s","input":" ","kind":"cancel"}}""")

                refuses
                    (Some "c")
                    "$.args.input has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"c","op":"session.control","args":{"session":"s","input":null,"kind":"cancel"}}""")

            testCase "rewind refuses the retired file controls"
            <| fun () ->
                refuses
                    (Some "c")
                    "$.args.mode is not a known field"
                    (TestJson.currentFrame
                        """{"type":"request","id":"c","op":"session.control","args":{"session":"s","before_input":"i","mode":"force_files","kind":"rewind"}}""")

                refuses
                    (Some "h")
                    "$.args.view.kind is not a known case"
                    (TestJson.currentFrame
                        """{"type":"request","id":"h","op":"session.history","args":{"session":"s","view":{"kind":"rewind_preview","before_input":"i"}}}""")

            testCase "an unknown member names its path and keeps the request id"
            <| fun () ->
                refuses
                    (Some "q")
                    "$.args.extra is not a known field"
                    (TestJson.currentFrame """{"type":"request","id":"q","op":"host.quit","args":{"extra":1}}""")

                refuses
                    (Some "s")
                    "$.args.extra is not a known field"
                    (TestJson.currentFrame
                        """{"type":"request","id":"s","op":"session.list","args":{"extra":0,"include_ended":false,"attention_only":false}}""")

                refuses
                    (Some "h")
                    "$.args.view.conversation_query.through is not a known field"
                    (TestJson.currentFrame
                        """{"type":"request","id":"h","op":"session.history","args":{"session":"s","view":{"kind":"conversation","conversation_query":{"through":9,"page_size":30}}}}""")

                refuses
                    (Some "c")
                    "$.args.objective is not a known field"
                    (TestJson.currentFrame
                        """{"type":"request","id":"c","op":"session.control","args":{"session":"s","objective":"x","kind":"cancel"}}""")

                refuses
                    (Some "s")
                    "$.args.sections[0].kind is not a known case"
                    (TestJson.currentFrame
                        """{"type":"request","id":"s","op":"settings","args":{"expected_version":"v","kind":"update","sections":[{"kind":"unknown","unknown_dto":1}]}}""")

            testCase "an explicit null names its path and keeps the request id"
            <| fun () ->
                refuses
                    (Some "m")
                    "$.args.text has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":null,"attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                refuses
                    (Some "s")
                    "$.args.query has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"s","op":"session.list","args":{"query":null,"include_ended":false,"attention_only":false}}""")

                refuses
                    (Some "m")
                    "$.args.context_only has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","context_only":null,"attachments":[],"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                refuses
                    (Some "c")
                    "$.args.change.tools must be an array"
                    (TestJson.currentFrame
                        """{"type":"request","id":"c","op":"session.control","args":{"session":"s","kind":"bind","change":{"tools":null}}}""")

            testCase "an explicit null on an optional text member is refused with its path"
            <| fun () ->
                refuses
                    (Some "m")
                    "$.args.target.setup.workdir has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{"workdir":null}}}}""")

                refuses
                    (Some "h")
                    "$.args.view.conversation_query.query has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"h","op":"session.history","args":{"session":"s","view":{"kind":"conversation","conversation_query":{"query":null,"page_size":30}}}}""")

                refuses
                    (Some "s")
                    "$.args.workdir has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"s","op":"settings","args":{"workdir":null,"kind":"get"}}""")

            testCase "encoders omit absent optional members"
            <| fun () ->
                for name, request in requests do
                    Expect.isFalse
                        ((ClientProtocol.encode request).Contains "null"
                         && not (
                             name.StartsWith "control bind"
                             || name = "settings set"
                             || name = "message selector cleared effort"
                         ))
                        (name + " writes no null")

            testCase "a bind keeps omission, clear, and set apart"
            <| fun () ->
                let decode (effort: string) =
                    Protocol.decode
                        4096
                        ((TestJson.currentFrame
                            """{"type":"request","id":"c","op":"session.control","args":{"kind":"bind","session":"s","change":{""")
                         + effort
                         + "}}}")

                Expect.equal (decode "") (Ok(binding None None None None)) "absent leaves the effort"

                Expect.equal
                    (decode """"reasoning_effort":{"action":"clear"}""")
                    (Ok(binding None (Some None) None None))
                    "clear removes effort"

                Expect.equal
                    (decode """"reasoning_effort":{"action":"set","value":"low"}""")
                    (Ok(binding None (Some(Some "low")) None None))
                    "set chooses effort"

                Expect.isError (decode """"reasoning_effort":null""") "an implicit clear is refused"
                Expect.isError (decode """"reasoning_effort":3""") "other types are refused"

                for patch in [ None; Some None; Some(Some "low") ] do
                    let request = binding None patch None None
                    let encoded = ClientProtocol.encode request
                    Expect.equal (Protocol.decode 4096 encoded) (Ok request) "binding patch round-trips"

                let idle =
                    message (MessageTarget.Session "s") (fun message ->
                        { message with
                            admission =
                                MessageAdmission.RequireIdle(
                                    Some
                                        {
                                            binding =
                                                Some
                                                    { BindingRequest.empty with
                                                        reasoning_effort = Galatea.Protocol.Change.Clear
                                                    }
                                            max_budget = None
                                        }
                                )
                        })

                let encoded = ClientProtocol.encode idle

                Expect.stringContains
                    encoded
                    """"reasoning_effort":{"action":"clear"}"""
                    "idle binding can explicitly clear the effort"

                Expect.equal (Protocol.decode 4096 encoded) (Ok idle) "an explicit clear survives round-trip"

            testCase "wire framing counts actual UTF-8 bytes at the limit"
            <| fun () ->
                let raw =
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"界🐱","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                let size = System.Text.Encoding.UTF8.GetByteCount raw

                Expect.isOk (Protocol.decode size raw) "the exact byte limit is accepted"
                Expect.isError (Protocol.decode (size - 1) raw) "a multibyte frame exceeds a smaller limit"

                let bytes = ReadOnlyMemory(Utf8.encode raw)

                Expect.equal
                    (Protocol.decodeUtf8 size bytes)
                    (Protocol.decode size raw)
                    "UTF-8 decodes the same request"

                Expect.equal
                    (Protocol.decodeUtf8 (size - 1) bytes)
                    (Protocol.decode (size - 1) raw)
                    "UTF-8 preserves the size refusal"

                let malformed = raw.Replace("界", string (char 0xD800))

                Expect.equal
                    (problem malformed).text
                    "Input is not valid UTF-8 text."
                    "the fast size path still rejects malformed text"

            testCase "the request id is read first and only a valid id correlates"
            <| fun () ->
                refuses
                    None
                    "$.id is required"
                    (TestJson.currentFrame """{"type":"request","op":"host.quit","args":{}}""")

                refuses
                    None
                    "$.id has the wrong value type"
                    (TestJson.currentFrame """{"type":"request","id":3,"op":"host.quit","args":{}}""")

                refuses
                    None
                    "$.id must be nonempty and at most 256 UTF-8 bytes."
                    (TestJson.currentFrame """{"type":"request","id":" ","op":"host.quit","args":{}}""")

                refuses
                    (Some "x")
                    "$.op is required and must be a unique string"
                    (TestJson.currentFrame """{"type":"request","id":"x","args":{}}""")

                refuses
                    (Some "x")
                    "$.op is not a known case"
                    (TestJson.currentFrame """{"type":"request","id":"x","op":"nope","args":{}}""")

                refuses
                    (Some "x")
                    "$.args.text is repeated"
                    (TestJson.currentFrame
                        """{"type":"request","id":"x","op":"session.message","args":{"text":"a","text":"b","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                refuses
                    None
                    "$.id is repeated"
                    (TestJson.currentFrame """{"type":"request","id":"x","op":"host.quit","args":{},"id":"y"}""")

                refuses None "$ must be an object" "[1]"

            testCase "escaped duplicate names retain id-first correlation"
            <| fun () ->
                refuses
                    None
                    "$.id is repeated"
                    (TestJson.currentFrame """{"type":"request","id":"1","op":"host.quit","args":{},"\u0069d":"2"}""")

                refuses
                    (Some "m")
                    "$.args.text is repeated"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"a","\u0074ext":"b","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                refuses
                    None
                    "$.id is required"
                    (TestJson.currentFrame
                        """{"type":"request","op":"session.message","args":{"text":"a","\u0074ext":"b","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                refuses
                    (Some "s")
                    "$.args.sections[0].kind is repeated"
                    (TestJson.currentFrame
                        """{"type":"request","id":"s","op":"settings","args":{"kind":"update","expected_version":"v","sections":[{"kind":"model","\u006bind":"model"}]}}""")

            testCase "request shape reports structural errors in property order"
            <| fun () ->
                for properties, expected in
                    [
                        """"first":0,"other":1""", "$.first is not a known field"
                        """"first":0,"other":1,"\u006fther":2,"args":null""", "$.other is repeated"
                        """"first":0,"\u0066irst":1,"\uD800":2""", "$.first is repeated"
                        """"first":0,"args":null,"other":1,"\u0066irst":2""", "$.args is repeated"
                        """"first":0,"other":1,"\uD800":2,"\u0066irst":3""", "$ contains an invalid property name"
                    ] do
                    let raw =
                        """{"type":"request","id":"r","args":{},"""
                        + properties
                        + ""","op":"host.quit"}"""

                    refuses (Some "r") expected (TestJson.currentFrame raw)

            testCase "a malformed request operation takes precedence over shape errors"
            <| fun () ->
                for operation, expected in
                    [
                        "", "$.op is required and must be a unique string"
                        ""","op":null""", "$.op is required and must be a unique string"
                        ""","op":"host.quit","\u006fp":"host.quit" """, "$.op is required and must be a unique string"
                        ""","op":"unknown" """, "$.op is not a known case"
                    ] do
                    let raw =
                        """{"type":"request","id":"r","args":{},"first":0,"other":1,"\u006fther":2,"\uD800":3"""
                        + operation
                        + "}"

                    refuses (Some "r") expected (TestJson.currentFrame raw)

            testCase "message target variants are closed"
            <| fun () ->
                refuses
                    (Some "m")
                    "$.args.target.id is not a known field"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{},"id":"s"}}}""")

                refuses
                    (Some "m")
                    "$.args.workdir is not a known field"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","workdir":"/tmp","attachments":[],"context_only":false,"target":{"kind":"session","id":"s"}}}""")

                refuses
                    (Some "m")
                    "$.args.target.selector has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","attachments":[],"context_only":false,"target":{"kind":"selector","selector":null,"setup":{}}}}""")

            testCase "surrogate escapes are refused in wire property names and values"
            <| fun () ->
                refuses
                    None
                    "$.id must be valid text."
                    (TestJson.currentFrame """{"type":"request","id":"\uD800","op":"host.quit","args":{}}""")

                refuses
                    (Some "m")
                    "$.args contains an invalid property name"
                    (TestJson.currentFrame """{"type":"request","id":"m","op":"host.quit","args":{"\uD800":0}}""")

                refuses
                    (Some "m")
                    "$.args.text has the wrong value type"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"\uDC00","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

            testCase "message idle overrides require an idle flag and a positive budget"
            <| fun () ->
                for field in [ ""; """"require_idle":false,""" ] do
                    refuses
                        (Some "m")
                        "$.args idle_overrides requires require_idle to be true."
                        ((TestJson.currentFrame
                            """{"type":"request","id":"m","op":"session.message","args":{"target":{"kind":"session","id":"s"},"text":"x","context_only":false,"attachments":[],""")
                         + field
                         + """"idle_overrides":{"max_budget":70}}}""")

                refuses
                    (Some "m")
                    "$.args.idle_overrides.max_budget is outside the allowed range"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","require_idle":true,"idle_overrides":{"max_budget":0},"attachments":[],"context_only":false,"target":{"kind":"session","id":"s"}}}""")

            testCase "semantic rules keep their path messages"
            <| fun () ->
                let unsupportedControl =
                    TestJson.currentFrame
                        """{"type":"request","id":"control","op":"session.control","args":{"session":"main","kind":"unknown"}}"""
                    |> problem

                Expect.equal unsupportedControl.id (Some "control") "unsupported control keeps the request identity"
                Expect.equal unsupportedControl.code ProblemCode.InvalidRequest "unsupported control is invalid"
                Expect.stringStarts unsupportedControl.text "$.args.kind is not a known case" "control tag validation"

                refuses
                    (Some "a")
                    "$.args.text must contain a non-whitespace character."
                    (TestJson.currentFrame
                        """{"type":"request","id":"a","op":"session.answer","args":{"text":" ","session":"s","question":"q"}}""")

                refuses
                    (Some "m")
                    "$.args.target.kind is required"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","attachments":[],"context_only":false,"target":{}}}""")

                refuses
                    (Some "m")
                    "$.args.capture is not a known field"
                    (TestJson.currentFrame
                        """{"type":"request","id":"m","op":"session.message","args":{"text":"x","capture":{},"attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{}}}}""")

                refuses
                    (Some "h")
                    "$.args.view.conversation_query.page_size is outside the allowed range"
                    (TestJson.currentFrame
                        """{"type":"request","id":"h","op":"session.history","args":{"session":"s","view":{"kind":"conversation","conversation_query":{"page_size":33}}}}""")

            testCase "focus and side question accept exact UTF-8 bounds and refuse malformed payloads"
            <| fun () ->
                for limit, request in
                    [
                        ClientLimits.maxFocusUtf8Bytes,
                        fun text -> Request.Control("c", ControlRequest.Compact("s", Some text))
                        ClientLimits.maxQuestionUtf8Bytes, fun text -> Request.Btw("b", "s", text)
                    ] do
                    let decode text =
                        request "TOKEN"
                        |> ClientProtocol.encode
                        |> fun wire -> wire.Replace(TestJson.text "TOKEN", TestJson.text text)
                        |> Protocol.decode ClientLimits.maxObjectUtf8Bytes

                    let exact = String('é', limit / 2)
                    Expect.isOk (decode exact) "inclusive bound"
                    Expect.isError (decode (exact + "a")) "one byte over limit"
                    Expect.isError (decode "  ") "blank argument"

                let decodeSession identity =
                    Request.Btw("b", "TOKEN", "why")
                    |> ClientProtocol.encode
                    |> fun wire -> wire.Replace(TestJson.text "TOKEN", TestJson.text identity)
                    |> Protocol.decode ClientLimits.maxObjectUtf8Bytes

                let session = String('é', 128)
                Expect.isOk (decodeSession session) "256-byte identity"
                Expect.isError (decodeSession (session + "a")) "257-byte identity"
                Expect.isError (decodeSession " ") "blank identity"

                for line in
                    [
                        (TestJson.currentFrame
                            """{"type":"request","id":"c","op":"session.control","args":{"session":"s","focus":null,"kind":"compact"}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"b","op":"session.btw","args":{"session_id":"s","question":"why","extra":true}}""")
                    ] do
                    Expect.isError (Protocol.decode ClientLimits.maxObjectUtf8Bytes line) "strict request"

            testCase "Session instruction text is bounded and accepts strict UTF-8 only"
            <| fun () ->
                let encode instructions =
                    message
                        (MessageTarget.Selector(
                            "main",
                            { SessionSetup.empty with
                                workdir = Some(AbsolutePath.create directory)
                                instructions = Some "TOKEN"
                            }
                        ))
                        id
                    |> ClientProtocol.encode
                    |> fun wire -> wire.Replace(TestJson.text "TOKEN", TestJson.text instructions)

                let maximum = String('界', ClientLimits.maxInstructionsUtf8Bytes / 3) + "a"
                Expect.isOk (Protocol.decode ClientLimits.maxObjectUtf8Bytes (encode maximum)) "64 KiB exactly"

                Expect.isError
                    (Protocol.decode ClientLimits.maxObjectUtf8Bytes (encode (maximum + "a")))
                    "UTF-8 byte limit"

                for invalid in
                    [
                        (TestJson.currentFrame
                            """{"type":"request","id":"m","op":"session.message","args":{"text":"x","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{"instructions":"\uD800"}}}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"m","op":"session.message","args":{"text":"x","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{"instructions":null}}}}""")
                        (TestJson.currentFrame
                            """{"type":"request","id":"m","op":"session.message","args":{"text":"x","instructions":"new","attachments":[],"context_only":false,"target":{"kind":"session","id":"persisted"}}}""")
                    ] do
                    Expect.isError (Protocol.decode ClientLimits.maxObjectUtf8Bytes invalid) invalid

            testCase "selector and bind requests reject blank model and effort overrides"
            <| fun () ->
                for name in [ "provider"; "model"; "reasoning_effort" ] do
                    let value = TestJson.text (" \t ")

                    let field =
                        TestJson.text name
                        + ":"
                        + (if name = "reasoning_effort" then
                               """{"action":"set","value":""" + value + "}"
                           else
                               value)

                    let fieldPath = if name = "reasoning_effort" then name + ".value" else name

                    let error path =
                        path + fieldPath + " must contain a non-whitespace character."

                    refuses
                        (Some "m")
                        (error "$.args.target.setup.")
                        ((TestJson.currentFrame
                            """{"type":"request","id":"m","op":"session.message","args":{"text":"hello","attachments":[],"context_only":false,"target":{"kind":"selector","selector":"main","setup":{""")
                         + field
                         + "}}}}")

                    refuses
                        (Some "b")
                        (error "$.args.change.")
                        ((TestJson.currentFrame
                            """{"type":"request","id":"b","op":"session.control","args":{"kind":"bind","session":"main","change":{""")
                         + field
                         + "}}}")

            testCase "strict JSON text refuses unpaired UTF-16 surrogate escapes"
            <| fun () ->
                for raw in [ "\"\\uD800\""; "\"\\uDC00\""; "\"\\uD800x\""; "\"\\uD800\\uD800\"" ] do
                    use document = JsonDocument.Parse raw
                    Expect.isNone (StrictJson.text document.RootElement) raw

                use paired = JsonDocument.Parse "\"\\uD83D\\uDE00\""
                Expect.equal (StrictJson.text paired.RootElement) (Some "😀") "paired escapes decode"

            testCase "UTF-8 prefixes preserve the original string and stop at whole scalars"
            <| fun () ->
                let text = String.Concat("a", "é界", "😀")

                Expect.isTrue
                    (obj.ReferenceEquals(UnicodeText.prefixUtf8Bytes 15L text, text))
                    "fast path reuses source"

                Expect.isTrue
                    (obj.ReferenceEquals(UnicodeText.prefixUtf8Bytes 10L text, text))
                    "exact byte fit reuses source"

                Expect.equal (UnicodeText.prefixUtf8Bytes 5L text) "aé" "three-byte scalar does not fit"
                Expect.equal (UnicodeText.prefixUtf8Bytes 9L text) "aé界" "four-byte scalar does not fit"
                let malformed = String([| char 0xD800; 'x'; char 0xDC00 |])
                Expect.equal (UnicodeText.scalarCount malformed) 3 "lone surrogates count as individual scalars"

                Expect.equal
                    (UnicodeText.prefixUtf8Bytes 3L malformed)
                    (malformed.Substring(0, 1))
                    "replacement costs three UTF-8 bytes"

            testCase "line limits and invalid text refuse before decoding"
            <| fun () ->
                Expect.equal
                    (Protocol.decode
                        8
                        (TestJson.currentFrame """{"type":"request","id":"q","op":"host.quit","args":{}}"""))
                    (Error
                        {
                            owner = ProblemOwner.Host
                            code = ProblemCode.InvalidRequest
                            text = "Input line exceeds its byte limit."
                        })
                    "oversized line"

                for text in [ string (char 0xD800); "\\ud800" ] do
                    Expect.isError
                        (Protocol.decode 4096 ("{\"kind\":\"quit_agent\",\"id\":\"" + text + "\"}"))
                        "an unpaired surrogate is not valid text"

            testCase "malformed UTF-8 bytes refuse before request correlation"
            <| fun () ->
                let raw =
                    TestJson.currentFrame """{"type":"request","id":"q","op":"host.quit","args":{"extra":"~"}}"""

                let bytes =
                    Utf8.encode raw
                    |> Array.map (fun byte -> if byte = 0x7Euy then 0xFFuy else byte)
                    |> ReadOnlyMemory

                let refused maximum text =
                    Expect.equal
                        (Protocol.decodeUtf8 maximum bytes)
                        (Error
                            {
                                owner = ProblemOwner.Host
                                code = ProblemCode.InvalidRequest
                                text = text
                            })
                        "the line is refused before JSON fields are decoded"

                refused bytes.Length "Input is not valid UTF-8 text."
                refused (bytes.Length - 1) "Input line exceeds its byte limit."
        ]
