module Galatea.App.ProjectConfigurationTests

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Expecto
open Galatea.App.Backend
open Galatea.App.Fixtures
open Galatea.Protocol
open Galatea.App.Common

let private writeProject workdir (text: string) =
    let directory = Path.Combine(workdir, ".galatea")
    Directory.CreateDirectory directory |> ignore
    let path = Path.Combine(directory, "config.json")
    File.WriteAllText(path, text)
    path

let private rawConfig =
    """{"providers":{"openai":{"kind":"openai","key_env":"FIXTURE_KEY"}},"model":{"provider":"openai","model":"default","reasoning_effort":"low"}}"""

let private config = Config.parse rawConfig |> ok
let private fallback = config.model |> Option.get

let private run directory requests =
    task {
        let! result = BackendFixture.run directory requests CancellationToken.None
        return result |> ok |> List.map parseJson
    }

let private message id selector workdir (model: string option) =
    ClientProtocol.encode (
        Request.Message
            {
                id = id
                target =
                    MessageTarget.Selector(
                        selector,
                        { SessionSetup.empty with
                            workdir = Some(AbsolutePath.create workdir)
                            model = model
                        }
                    )
                text = "saved context"
                attachments = []
                non_interactive = false
                context_only = true
                json_schema = None
                command = None
                admission = MessageAdmission.Default
            }
    )

let private sessions home (events: JsonElement list) =
    task {
        let page =
            events
            |> List.find (fun item -> TestJson.operation item = "session.list")
            |> TestJson.payload

        let sessionIds =
            page.GetProperty("items").GetProperty("entries").EnumerateArray()
            |> Seq.map (fun entry -> entry.GetProperty("summary").GetProperty("session").GetString() |> nonNull)
            |> List.ofSeq

        let! frames =
            run
                home
                [
                    for id in sessionIds -> ClientProtocol.encode (Request.GetSession("read-" + id, id))
                ]

        return
            frames
            |> List.choose (fun frame ->
                if TestJson.operation frame = "session.get" then
                    let detail = (TestJson.payload frame).GetProperty "detail"
                    Some(detail.GetProperty("selector").GetString() |> nonNull, detail.GetProperty "binding")
                else
                    None)
            |> Map.ofList
    }

let private projCase name action =
    testCase name (fun () -> withDirectorySync "gp-" action)

let private projTask name action =
    testCaseTask name (fun () -> withDirectory "gp-" action)

let tests =
    testList
        "project configuration/integration"
        [
            projCase "project defaults preserve provider settings and use only the selected directory" (fun root ->
                let home = Path.Combine(root, "home")

                Expect.equal (Config.projectModel home root config |> ok) (Some fallback) "missing config inherits"

                Expect.isFalse (Directory.Exists(Path.Combine(root, ".galatea"))) "query does not create config"

                writeProject root """{"model":"project-model","reasoning_effort":"high"}"""
                |> ignore

                let chosen = Config.projectModel home root config |> ok |> Option.get
                Expect.equal chosen.model "project-model" "project model"
                Expect.equal chosen.reasoningEffort (Some "high") "project effort"

                Expect.equal
                    { chosen with
                        model = fallback.model
                        reasoningEffort = fallback.reasoningEffort
                    }
                    fallback
                    "provider remains global"

                let child = Path.Combine(root, "child")
                Directory.CreateDirectory child |> ignore
                Expect.equal (Config.projectModel home child config |> ok) (Some fallback) "no parent discovery"

                for candidate in
                    [
                        Path.Combine(root, ".galatea")
                        Path.Combine(root, ".galatea") + string Path.DirectorySeparatorChar
                    ] do
                    Expect.equal
                        (Config.projectModel candidate root config |> ok)
                        (Some fallback)
                        "user home is not a project layer")
            projCase "a project can choose an existing provider but cannot change its authority" (fun root ->
                let home = Path.Combine(root, "home")

                let config =
                    Config.parse
                        """{"providers":{"openai":{"kind":"openai","key_env":"FIXTURE_KEY"},"other":{"kind":"anthropic","key_env":"SECOND_KEY","base_url":"https://example.test"}},
                          "model":{"provider":"openai","model":"default"}}"""
                    |> ok

                writeProject root """{"provider":"other","model":"alternate","reasoning_effort":"medium"}"""
                |> ignore

                let selected = Config.projectModel home root config |> ok |> Option.get

                Expect.equal
                    (selected.provider, selected.model, selected.keyEnvironment, selected.baseUrl)
                    ("other", "alternate", Some "SECOND_KEY", "https://example.test")
                    "project selects a global definition"

                for raw in
                    [
                        """{"provider":"missing"}"""
                        """{"providers":{"rogue":{"key_env":"SECRET"}}}"""
                        """{"permissions":{"mode":"bypass"}}"""
                        """{"mcp":[]}"""
                        """{"shell":{"pass_env":["SECRET"]}}"""
                    ] do
                    writeProject root raw |> ignore
                    Expect.isError (Config.projectModel home root config) raw)
            projCase "invalid project configuration fails without falling back" (fun root ->
                let home = Path.Combine(root, "home")

                for raw in
                    [
                        """{"model":""}"""
                        """{"reasoning_effort":null}"""
                        """{"model":"first","model":"second"}"""
                        """{"base_url":"https://example.test"}"""
                        """{"tools":{}}"""
                        """{"tools":{"host_execution":true}}"""
                        "{"
                        String.replicate 65_537 " "
                    ] do
                    writeProject root raw |> ignore

                    Expect.isError
                        (Config.projectModel home root config)
                        (if raw.Length > 64 then "bounded file" else raw))
            testCase "linked project configuration is refused" (fun () ->
                withDirectorySync "gp-" (fun root ->
                    let external = Path.Combine(root, "external")
                    Directory.CreateDirectory external |> ignore
                    File.WriteAllText(Path.Combine(external, "config.json"), "{}")
                    Directory.CreateSymbolicLink(Path.Combine(root, ".galatea"), external) |> ignore

                    Expect.isError (Config.projectModel (Path.Combine(root, "home")) root config) "directory link"))
            projCase "Settings exposes project defaults without replacing user settings" (fun root ->
                let home = Path.Combine(root, "home")
                AgentDirectory.initialize home
                File.WriteAllText(Path.Combine(home, "config.json"), rawConfig)

                writeProject root """{"model":"project-model","reasoning_effort":"high"}"""
                |> ignore

                let configuration = Config.load home |> ok
                let request = SettingsRequest.Get(Some root)

                let view = SettingsFixtures.handle home configuration request |> ok

                Expect.equal view.project.Value.model "project-model" "project projection"
                Expect.equal view.saved.Value.model configuration.model.Value.model "global remains global"
                Expect.isFalse view.restart_required "project defaults do not require host restart")
            projTask
                "one host applies independent project defaults and preserves existing bindings and redelivery"
                (fun root ->
                    task {
                        let home = Path.Combine(root, "home")
                        let a, b = Path.Combine(root, "a"), Path.Combine(root, "b")
                        writeProject a """{"reasoning_effort":"high"}""" |> ignore
                        writeProject b """{"model":"unavailable","reasoning_effort":"low"}""" |> ignore
                        AgentDirectory.initialize home
                        File.WriteAllText(Path.Combine(home, "config.json"), rawConfig)
                        let first = message "first" "a" a None

                        let explicit =
                            json (
                                TestJson.objectValue
                                    [
                                        "v", box (FrameCodec.version)
                                        "type", box ("request")
                                        "id", box ("explicit")
                                        "op", box ("session.message")
                                        "args",
                                        box (
                                            (TestJson.objectValue
                                                [
                                                    "text", box ("saved context")
                                                    "context_only", box (true)
                                                    "attachments", box ([]: string list)
                                                    "target",
                                                    box (
                                                        (TestJson.objectValue
                                                            [
                                                                "kind", box ("selector")
                                                                "selector", box ("c")
                                                                "setup",
                                                                box (
                                                                    (TestJson.objectValue
                                                                        [
                                                                            "workdir", box (b)
                                                                            "provider", box ("openai")
                                                                            "model", box (fallback.model)
                                                                            "reasoning_effort",
                                                                            box (
                                                                                (JsonElement.Parse
                                                                                    """{"action":"set","value":"medium"}""")
                                                                            )
                                                                        ])
                                                                )
                                                            ])
                                                    )
                                                ])
                                        )
                                    ]
                            )

                        let cleared =
                            let request = JsonNode.Parse(explicit) |> nonNull
                            request["id"] <- JsonValue.Create "cleared"
                            let target = (nonNull request["args"]).AsObject()["target"] |> nonNull
                            target["selector"] <- JsonValue.Create "d"

                            (nonNull target["setup"]).AsObject()["reasoning_effort"] <-
                                JsonNode.Parse """{"action":"clear"}"""

                            request.ToJsonString()

                        let! initialEvents =
                            run
                                home
                                [
                                    first
                                    message "second" "b" b (Some fallback.model)
                                    explicit
                                    cleared
                                    (ClientProtocol.encode (Request.Sessions("initial", SessionsQuery.empty)))
                                ]

                        let! initial = sessions home initialEvents

                        Expect.equal
                            (initial["a"].GetProperty("reasoning_effort").GetString())
                            "high"
                            "project A default"

                        Expect.equal
                            (initial["b"].GetProperty("reasoning_effort").GetString())
                            "low"
                            "project B default"

                        Expect.equal
                            (initial["b"].GetProperty("model").GetString())
                            fallback.model
                            "explicit model wins"

                        Expect.equal
                            (initial["c"].GetProperty("reasoning_effort").GetString())
                            "medium"
                            "explicit effort wins"

                        Expect.isFalse
                            (initial["d"].TryGetProperty("reasoning_effort") |> fst)
                            "explicit clear overrides the configured effort at admission"

                        writeProject a "{" |> ignore

                        let! resumed =
                            run
                                home
                                [
                                    first
                                    explicit
                                    explicit.Replace("medium", "high")
                                    explicit.Replace("explicit", "new-selection")
                                    (TestJson.currentFrame
                                        """{"type":"request","id":"followup","op":"session.message","args":{"text":"saved context","context_only":true,"attachments":[],"target":{"kind":"selector","selector":"a","setup":{}}}}""")
                                    message "invalid" "new" a None
                                    (ClientProtocol.encode (Request.Sessions("resumed", SessionsQuery.empty)))
                                ]

                        let hasEvent kind id =
                            resumed
                            |> List.exists (fun item ->
                                TestJson.operation item = kind && TestJson.notificationId item = Some id)

                        Expect.isTrue (hasEvent "session.message" "first") "redelivery does not reread configuration"

                        let explicitKinds =
                            resumed
                            |> List.choose (fun item ->
                                match TestJson.notificationId item with
                                | Some "explicit" -> Some(TestJson.operation item)
                                | _ -> None)

                        Expect.equal
                            explicitKinds
                            [ "session.message"; "error" ]
                            "identical explicit selection is redelivered; changed selection conflicts"

                        Expect.isTrue
                            (hasEvent "error" "new-selection")
                            "new requests cannot select a model on an existing Session"

                        Expect.isTrue
                            (hasEvent "session.message" "followup")
                            "existing Session accepts new input without preparing project defaults"

                        let! current = sessions home resumed

                        Expect.equal
                            (current["a"].GetProperty("reasoning_effort").GetString())
                            "high"
                            "saved binding survives changes and restart"

                        Expect.isFalse (current.ContainsKey "new") "invalid configuration cannot create a Session"
                    })
            projTask "model binds and idle overrides freeze the destination window across host restarts" (fun root ->
                task {
                    let home = Path.Combine(root, "home")
                    AgentDirectory.initialize home
                    let configPath = Config.configurationPath home

                    let original =
                        """{"providers":{"deep":{"kind":"openai-compat","base_url":"https://api.deepseek.com/v1","key_env":"KEY"},"anthropic":{"kind":"anthropic","key_env":"KEY"}},"model":{"provider":"deep","model":"deepseek-flash","max_tokens":131072}}"""

                    File.WriteAllText(configPath, original)

                    let create =
                        Request.Message
                            {
                                id = "create"
                                target =
                                    MessageTarget.Selector(
                                        "windows",
                                        { SessionSetup.empty with
                                            workdir = Some(AbsolutePath.create root)
                                        }
                                    )
                                text = "hello"
                                attachments = []
                                non_interactive = false
                                context_only = false
                                json_schema = None
                                command = None
                                admission = MessageAdmission.RequireIdle None
                            }

                    let! created =
                        TestAgentBackend.withClient
                            Fixtures.services
                            home
                            (fun connection token ->
                                task {
                                    let! subscribed =
                                        CliRequest.subscribe
                                            ignore
                                            connection
                                            token
                                            (Request.Subscribe("follow", Some "windows"))

                                    let session = subscribed |> ok
                                    let mutable finished = None

                                    let observe =
                                        function
                                        | ServerFrame.Event(HostEvent.TurnFinished(target, input)) when
                                            target = session
                                            ->
                                            finished <- Some input
                                        | _ -> ()

                                    match! CliRequest.exchange connection token token observe create with
                                    | Ok(ServerFrame.Reply(_, HostReply.Accepted(_, target, input, _))) ->
                                        Expect.equal target session "the receipt matches the subscription"

                                        while finished <> Some input do
                                            let! frame = CliRequest.read connection token
                                            observe (frame |> ok)

                                        return Ok session
                                    | other -> return failtestf "Expected a message receipt, got %O" other
                                })
                            CancellationToken.None

                    let session = created |> ok

                    let persisted provider slug total output =
                        use store = Galatea.Agent.Store.Open(Config.storeDirectory home)

                        let frozen =
                            store.Session(Galatea.Agent.SessionId session) |> Option.get |> _.settings

                        let model = Config.ModelBindings().Read frozen |> ok |> Option.get

                        Expect.equal
                            (model.provider, model.model, model.window, model.maxOutputTokens)
                            (provider, slug, Providers.ContextWindow.Automatic total, output)
                            "persisted Session"

                    let bind id provider slug =
                        ClientProtocol.encode (
                            Request.Control(
                                id,
                                ControlRequest.Bind(
                                    session,
                                    { BindingRequest.empty with
                                        provider = provider
                                        model = Some slug
                                    }
                                )
                            )
                        )

                    let reply id command kind =
                        task {
                            let! events = run home [ command ]

                            let response = events |> List.find (fun e -> TestJson.notificationId e = Some id)

                            Expect.equal (TestJson.operation response) kind (response.GetRawText())
                        }

                    persisted "deep" "deepseek-flash" 1_048_576L 131_072L
                    do! reply "small" (bind "small" None "deepseek-reasoner") "error"
                    do! reply "unknown" (bind "unknown" None "private-model") "error"
                    persisted "deep" "deepseek-flash" 1_048_576L 131_072L
                    do! reply "haiku" (bind "haiku" (Some "anthropic") "claude-haiku-4-5") "session.control"
                    persisted "anthropic" "claude-haiku-4-5" 200_000L 8192L

                    // The model-only bind must still use the Session's frozen official endpoint.
                    File.WriteAllText(configPath, original.Replace("\"anthropic\":{", "\"removed\":{"))
                    do! reply "opus" (bind "opus" None "claude-opus-5-5") "session.control"
                    persisted "anthropic" "claude-opus-5-5" 1_000_000L 8192L

                    let idle =
                        json (
                            TestJson.objectValue
                                [
                                    "v", box (FrameCodec.version)
                                    "type", box ("request")
                                    "id", box ("idle")
                                    "op", box ("session.message")
                                    "args",
                                    box (
                                        (TestJson.objectValue
                                            [
                                                "text", box ("context")
                                                "context_only", box (true)
                                                "require_idle", box (true)
                                                "idle_overrides",
                                                box (
                                                    (JsonElement.Parse """{"binding":{"model":"claude-haiku-4-5"}}""")
                                                )
                                                "attachments", box ([]: string list)
                                                "target",
                                                box (
                                                    (TestJson.objectValue
                                                        [ "kind", box ("session"); "id", box (session) ])
                                                )
                                            ])
                                    )
                                ]
                        )

                    do! reply "idle" idle "session.message"
                    persisted "anthropic" "claude-haiku-4-5" 200_000L 8192L
                    do! reply "back" (bind "back" (Some "deep") "deepseek-flash") "session.control"
                    persisted "deep" "deepseek-flash" 1_048_576L 131_072L
                })
            projTask "accepted session-id messages retain their receipts after close" (fun root ->
                task {
                    let home = Path.Combine(root, "home")
                    AgentDirectory.initialize home
                    let! created = run home [ message "create" "main" root None ]

                    let session =
                        created
                        |> List.find (fun item -> TestJson.operation item = "session.message")
                        |> TestJson.payload
                        |> _.GetProperty("session").GetString()
                        |> nonNull

                    let admitted =
                        json (
                            TestJson.objectValue
                                [
                                    "v", box (FrameCodec.version)
                                    "type", box ("request")
                                    "id", box ("saved")
                                    "op", box ("session.message")
                                    "args",
                                    box (
                                        (TestJson.objectValue
                                            [
                                                "text", box ("saved context")
                                                "context_only", box (true)
                                                "attachments", box ([]: string list)
                                                "target",
                                                box (
                                                    (TestJson.objectValue
                                                        [ "kind", box ("session"); "id", box (session) ])
                                                )
                                            ])
                                    )
                                ]
                        )

                    let close =
                        json (
                            TestJson.objectValue
                                [
                                    "v", box (FrameCodec.version)
                                    "type", box ("request")
                                    "id", box ("close")
                                    "op", box ("session.control")
                                    "args",
                                    box ((TestJson.objectValue [ "session", box (session); "kind", box ("close") ]))
                                ]
                        )

                    let! _ = run home [ admitted; close ]
                    let! events = run home [ admitted; admitted.Replace("saved", "new") ]

                    let responses =
                        events
                        |> List.choose (fun item ->
                            let kind = TestJson.operation item

                            if TestJson.notificationId item |> Option.isSome then
                                Some kind
                            else
                                None)

                    Expect.equal
                        responses
                        [ "session.message"; "error" ]
                        "receipts survive close while new input remains refused"
                })
        ]
