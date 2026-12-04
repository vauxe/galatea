module Galatea.App.RequestDecodingTests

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
            require_idle = None
            idle_overrides = None
            context_only = false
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
                reasoning_effort = effort
                workdir = workdir
                tools = tools
                permission_mode = None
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

let private slice: HistoryRange = { offset = 4L; maximumBytes = 128 }

let private requests: (string * Request) list =
    [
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
        "sessions", Request.Sessions("s", SessionsQuery.empty)
        "sessions filtered",
        Request.Sessions(
            "s",
            {
                session_id = Some "x"
                query = Some "q"
                directory = Some directory
                state = Some SessionRunState.Waiting
                include_ended = true
                attention_only = true
                cursor = Some "c"
                page_size = Some 5
            }
        )
        "message selector",
        message
            (MessageTarget.Selector(
                "main",
                { SessionSetup.empty with
                    workdir = Some directory
                    provider = Some "provider"
                    model = Some "model"
                    reasoning_effort = Some(Some "high")
                    instructions = Some "附加指令"
                }
            ))
            id
        "message selector cleared effort",
        message
            (MessageTarget.Selector(
                "main",
                { SessionSetup.empty with
                    reasoning_effort = Some None
                }
            ))
            id
        "message selector bare", message (MessageTarget.Selector("main", SessionSetup.empty)) id
        "message session", message (MessageTarget.Session "s") id
        "idle message with overrides",
        message (MessageTarget.Session "s") (fun message ->
            { message with
                require_idle = Some true
                idle_overrides =
                    Some
                        {
                            binding =
                                Some
                                    { BindingRequest.empty with
                                        model = Some "new-model"
                                        reasoning_effort = Some(Some "low")
                                    }
                            max_budget = Some 70L
                        }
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
                    permission_mode = Some SessionPermissionMode.Plan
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
                                    {
                                        kind = "openai"
                                        base_url = Some "https://example.test"
                                        key_env = Some "KEY"
                                        key_file = None
                                        auth_file = None
                                    }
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
            SettingsRequest.Capabilities
                {
                    session_id = Some "s"
                    profile = None
                    query = "tool"
                    cursor = Some "c"
                    page_size = 10
                }
        )
    ]

let private problem raw =
    match Protocol.decode 65_536 raw with
    | Error problem -> problem
    | Ok request -> failtestf "Expected a refusal, decoded %A" request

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
                    | Error found -> failtestf "%s: %A" name found

            testCase "draft capability queries omit the session ID and validate identity"
            <| fun () ->
                let request =
                    Request.Settings(
                        "draft-tools",
                        SettingsRequest.Capabilities
                            {
                                session_id = None
                                profile = Some "reviewer"
                                query = ""
                                cursor = None
                                page_size = 30
                            }
                    )

                let wire = ClientProtocol.encode request
                Expect.isFalse (wire.Contains "session_id") "a draft omits its session ID"
                Expect.equal (Protocol.decode 4096 wire) (Ok request) "draft query round trip"

                refuses
                    (Some "tools")
                    "$.session_id must be nonempty and at most 256 UTF-8 bytes."
                    """{"kind":"settings","operation":"capabilities","id":"tools","session_id":"  "}"""

                refuses
                    (Some "tools")
                    "$.profile is only available for drafts."
                    """{"kind":"settings","operation":"capabilities","id":"tools","session_id":"s","profile":"reviewer"}"""

            testCase "a missing member names its path and keeps the request id"
            <| fun () ->
                refuses (Some "m") "$.text is required" """{"kind":"message","id":"m","session":"main"}"""

                refuses
                    (Some "a")
                    "$.question_id is required"
                    """{"kind":"answer","id":"a","session_id":"s","text":"x"}"""

                refuses
                    (Some "c")
                    "$.tokens is required"
                    """{"kind":"control","id":"c","control":"budget","session":"s"}"""

                refuses
                    (Some "h")
                    "$.view must be one of: input_draft, context, request_preview, record_text, conversation"
                    """{"kind":"history","id":"h","view":"content_bytes","session_id":"s"}"""

                refuses
                    (Some "s")
                    "$.expected_version is required"
                    """{"kind":"settings","id":"s","operation":"update","values":{"model":"m"}}"""

            testCase "cancel omits the optional receipt or validates its identity"
            <| fun () ->
                let encoded =
                    ClientProtocol.encode (Request.Control("c", ControlRequest.Cancel("s", None)))

                use packet = JsonDocument.Parse encoded
                Expect.isFalse (packet.RootElement.TryGetProperty("input") |> fst) "session cancel omits input"

                refuses
                    (Some "c")
                    "$.input must be nonempty and at most 256 UTF-8 bytes."
                    """{"kind":"control","id":"c","control":"cancel","session":"s","input":" "}"""

                refuses
                    (Some "c")
                    "$.input cannot be null"
                    """{"kind":"control","id":"c","control":"cancel","session":"s","input":null}"""

            testCase "rewind refuses the retired file controls"
            <| fun () ->
                refuses
                    (Some "c")
                    "$.mode is not a known field"
                    """{"kind":"control","id":"c","control":"rewind","session":"s","before_input":"i","mode":"force_files"}"""

                refuses
                    (Some "h")
                    "$.view must be one of: input_draft, context, request_preview, record_text, conversation"
                    """{"kind":"history","id":"h","view":"rewind_preview","session_id":"s","before_input":"i"}"""

            testCase "an unknown member names its path and keeps the request id"
            <| fun () ->
                refuses (Some "q") "$.extra is not a known field" """{"kind":"quit_agent","id":"q","extra":1}"""
                refuses (Some "s") "$.extra is not a known field" """{"kind":"sessions","id":"s","extra":0}"""

                refuses
                    (Some "h")
                    "$.through is not a known field"
                    """{"kind":"history","id":"h","session_id":"s","view":"conversation","through":9}"""

                refuses
                    (Some "c")
                    "$.objective is not a known field"
                    """{"kind":"control","id":"c","control":"cancel","session":"s","objective":"x"}"""

                refuses
                    (Some "s")
                    "$.values.unknown is not a known section."
                    """{"kind":"settings","id":"s","operation":"update","expected_version":"v","values":{"unknown":1}}"""

            testCase "an explicit null names its path and keeps the request id"
            <| fun () ->
                refuses
                    (Some "m")
                    "$.text cannot be null"
                    """{"kind":"message","id":"m","session":"main","text":null}"""

                refuses (Some "s") "$.page_size cannot be null" """{"kind":"sessions","id":"s","page_size":null}"""

                refuses
                    (Some "m")
                    "$.context_only cannot be null"
                    """{"kind":"message","id":"m","session":"main","text":"x","context_only":null}"""

                refuses
                    (Some "c")
                    "$.tools cannot be null"
                    """{"kind":"control","id":"c","control":"bind","session":"s","tools":null}"""

            testCase "an explicit null on an optional text member is refused with its path"
            <| fun () ->
                refuses
                    (Some "m")
                    "$.workdir cannot be null"
                    """{"kind":"message","id":"m","session":"main","text":"x","workdir":null}"""

                refuses
                    (Some "h")
                    "$.query cannot be null"
                    """{"kind":"history","id":"h","view":"conversation","session_id":"s","query":null}"""

                refuses
                    (Some "s")
                    "$.workdir cannot be null"
                    """{"kind":"settings","id":"s","operation":"get","workdir":null}"""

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

            testCase "a bind keeps absent, null, and text reasoning efforts apart"
            <| fun () ->
                let decode (effort: string) =
                    Protocol.decode
                        4096
                        ("{\"kind\":\"control\",\"id\":\"c\",\"control\":\"bind\",\"session\":\"s\""
                         + effort
                         + "}")

                Expect.equal (decode "") (Ok(binding None None None None)) "absent leaves the effort"

                Expect.equal
                    (decode ",\"reasoning_effort\":null")
                    (Ok(binding None (Some None) None None))
                    "null clears"

                Expect.equal
                    (decode ",\"reasoning_effort\":\"low\"")
                    (Ok(binding None (Some(Some "low")) None None))
                    "text sets"

                Expect.isError (decode ",\"reasoning_effort\":3") "other types are refused"

                for patch in [ None; Some None; Some(Some "low") ] do
                    let request = binding None patch None None
                    let encoded = ClientProtocol.encode request
                    Expect.equal (Protocol.decode 4096 encoded) (Ok request) "binding patch round-trips"

                let idle =
                    message (MessageTarget.Session "s") (fun message ->
                        { message with
                            require_idle = Some true
                            idle_overrides =
                                Some
                                    {
                                        binding =
                                            Some
                                                { BindingRequest.empty with
                                                    reasoning_effort = Some None
                                                }
                                        max_budget = None
                                    }
                        })

                let encoded = ClientProtocol.encode idle
                Expect.stringContains encoded "\"reasoning_effort\":null" "idle binding can explicitly clear the effort"
                Expect.equal (Protocol.decode 4096 encoded) (Ok idle) "an explicit clear survives round-trip"

            testCase "wire framing counts actual UTF-8 bytes at the limit"
            <| fun () ->
                let raw = """{"kind":"message","id":"m","session":"main","text":"界🐱"}"""
                let size = System.Text.Encoding.UTF8.GetByteCount raw

                Expect.isOk (Protocol.decode size raw) "the exact byte limit is accepted"
                Expect.isError (Protocol.decode (size - 1) raw) "a multibyte frame exceeds a smaller limit"

                let malformed = raw.Replace("界", string (char 0xD800))

                Expect.equal
                    (problem malformed).text
                    "Input is not valid UTF-8 text."
                    "the fast size path still rejects malformed text"

            testCase "the request id is read first and only a valid id correlates"
            <| fun () ->
                refuses None "$.id is required" """{"kind":"quit_agent"}"""
                refuses None "$.id has the wrong value type" """{"kind":"quit_agent","id":3}"""

                refuses None "$.id must be nonempty and at most 256 UTF-8 bytes." """{"kind":"quit_agent","id":" "}"""

                refuses (Some "x") "$.kind is required" """{"id":"x"}"""

                refuses
                    (Some "x")
                    "$.kind must be one of: answer, quit_agent, message, sessions, control, settings, history, rename, profile, worktree, group_preset, group, subscribe, host_status, delete_session, btw"
                    """{"kind":"nope","id":"x"}"""

                refuses
                    (Some "x")
                    "$.text is repeated"
                    """{"kind":"message","id":"x","session":"main","text":"a","text":"b"}"""

                refuses None "$.id is repeated" """{"kind":"quit_agent","id":"x","id":"y"}"""
                refuses None "$ must be an object" "[1]"

            testCase "escaped duplicate names retain id-first correlation"
            <| fun () ->
                refuses None "$.id is repeated" """{"kind":"quit_agent","id":"1","\u0069d":"2"}"""

                refuses
                    (Some "m")
                    "$.text is repeated"
                    """{"kind":"message","text":"a","\u0074ext":"b","session":"main","id":"m"}"""

                refuses None "$.id is required" """{"kind":"message","text":"a","\u0074ext":"b","session":"main"}"""

                refuses
                    (Some "s")
                    "$.values.model is repeated"
                    """{"kind":"settings","id":"s","operation":"update","expected_version":"v","values":{"model":{},"\u006dodel":{}}}"""

            testCase "flattened message target fields are selected strictly"
            <| fun () ->
                refuses
                    (Some "m")
                    "$ requires exactly one of session and session_id."
                    """{"kind":"message","id":"m","text":"x","session":"main","session_id":"s"}"""

                refuses
                    (Some "m")
                    "$.workdir is not a known field"
                    """{"kind":"message","id":"m","text":"x","session_id":"s","workdir":"/tmp"}"""

                refuses
                    (Some "m")
                    "$.session cannot be null"
                    """{"kind":"message","id":"m","text":"x","session":null}"""

            testCase "surrogate escapes are refused in wire property names and values"
            <| fun () ->
                refuses None "$.id must be valid text." """{"kind":"quit_agent","id":"\uD800"}"""
                refuses (Some "m") "$ is not valid JSON" """{"kind":"quit_agent","\uD800":0,"id":"m"}"""

                refuses
                    (Some "m")
                    "$.text has the wrong value type"
                    """{"kind":"message","id":"m","text":"\uDC00","session":"main"}"""

            testCase "message idle overrides require an idle flag and a positive budget"
            <| fun () ->
                for field in [ ""; """"require_idle":false,""" ] do
                    refuses
                        (Some "m")
                        "$.idle_overrides requires $.require_idle to be true."
                        ("""{"kind":"message","id":"m","session_id":"s","text":"x","""
                         + field
                         + """"idle_overrides":{"max_budget":70}}""")

                refuses
                    (Some "m")
                    "$.idle_overrides.max_budget must be positive."
                    """{"kind":"message","id":"m","session_id":"s","text":"x","require_idle":true,"idle_overrides":{"max_budget":0}}"""

            testCase "semantic rules keep their path messages"
            <| fun () ->
                refuses
                    (Some "a")
                    "$.text must be nonempty and fit the message limit."
                    """{"kind":"answer","id":"a","session_id":"s","question_id":"q","text":" "}"""

                refuses
                    (Some "m")
                    "$ requires exactly one of session and session_id."
                    """{"kind":"message","id":"m","text":"x"}"""

                refuses
                    (Some "m")
                    "$.capture is not a known field"
                    """{"kind":"message","id":"m","session":"main","text":"x","capture":{}}"""

                refuses
                    (Some "h")
                    "$.page_size is outside its supported range."
                    """{"kind":"history","id":"h","view":"conversation","session_id":"s","page_size":33}"""

            testCase "focus and side question accept exact UTF-8 bounds and refuse malformed payloads"
            <| fun () ->
                for limit, request in
                    [
                        ClientLimits.maxFocusUtf8Bytes,
                        fun text -> Request.Control("c", ControlRequest.Compact("s", Some text))
                        ClientLimits.maxQuestionUtf8Bytes, fun text -> Request.Btw("b", "s", text)
                    ] do
                    let decode text =
                        request text
                        |> ClientProtocol.encode
                        |> Protocol.decode ClientLimits.maxObjectUtf8Bytes

                    let exact = String('é', limit / 2)
                    Expect.isOk (decode exact) "inclusive bound"
                    Expect.isError (decode (exact + "a")) "one byte over limit"
                    Expect.isError (decode "  ") "blank argument"

                let decodeSession identity =
                    Request.Btw("b", identity, "why")
                    |> ClientProtocol.encode
                    |> Protocol.decode ClientLimits.maxObjectUtf8Bytes

                let session = String('é', 128)
                Expect.isOk (decodeSession session) "256-byte identity"
                Expect.isError (decodeSession (session + "a")) "257-byte identity"
                Expect.isError (decodeSession " ") "blank identity"

                for line in
                    [
                        """{"kind":"control","control":"compact","id":"c","session":"s","focus":null}"""
                        """{"kind":"btw","id":"b","session_id":"s","question":"why","extra":true}"""
                    ] do
                    Expect.isError (Protocol.decode ClientLimits.maxObjectUtf8Bytes line) "strict request"

            testCase "Session instruction text is bounded and accepts strict UTF-8 only"
            <| fun () ->
                let encode instructions =
                    message
                        (MessageTarget.Selector(
                            "main",
                            { SessionSetup.empty with
                                workdir = Some directory
                                instructions = Some instructions
                            }
                        ))
                        id
                    |> ClientProtocol.encode

                let maximum = String('界', ClientLimits.maxInstructionsUtf8Bytes / 3) + "a"
                Expect.isOk (Protocol.decode ClientLimits.maxObjectUtf8Bytes (encode maximum)) "64 KiB exactly"

                Expect.isError
                    (Protocol.decode ClientLimits.maxObjectUtf8Bytes (encode (maximum + "a")))
                    "UTF-8 byte limit"

                for invalid in
                    [
                        """{"kind":"message","id":"m","session":"main","text":"x","instructions":"\uD800"}"""
                        """{"kind":"message","id":"m","session":"main","text":"x","instructions":null}"""
                        """{"kind":"message","id":"m","session_id":"persisted","text":"x","instructions":"new"}"""
                    ] do
                    Expect.isError (Protocol.decode ClientLimits.maxObjectUtf8Bytes invalid) invalid

            testCase "selector and bind requests reject blank model and effort overrides"
            <| fun () ->
                for name in [ "provider"; "model"; "reasoning_effort" ] do
                    let value = JsonSerializer.Serialize(" \t ")
                    let field = JsonSerializer.Serialize name + ":" + value
                    let error = "$." + name + " must be nonempty and at most 256 UTF-8 bytes."

                    refuses
                        (Some "m")
                        error
                        ("""{"kind":"message","id":"m","session":"main","text":"hello",""" + field + "}")

                    refuses
                        (Some "b")
                        error
                        ("""{"kind":"control","id":"b","control":"bind","session":"main","""
                         + field
                         + "}")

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

                Expect.equal (UnicodeText.prefixScalars 2 malformed) (malformed.Substring(0, 2)) "scalar prefix is safe"

            testCase "line limits and invalid text refuse before decoding"
            <| fun () ->
                Expect.equal
                    (Protocol.decode 8 """{"kind":"quit_agent","id":"q"}""")
                    (Error
                        {
                            id = None
                            session = None
                            code = ProblemCode.InvalidRequest
                            text = "Input line exceeds its byte limit."
                        })
                    "oversized line"

                for text in [ string (char 0xD800); "\\ud800" ] do
                    Expect.isError
                        (Protocol.decode 4096 ("{\"kind\":\"quit_agent\",\"id\":\"" + text + "\"}"))
                        "an unpaired surrogate is not valid text"
        ]
