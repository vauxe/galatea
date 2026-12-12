module Galatea.App.ClientSettingsTests

open Galatea.Core
open Galatea.App.Fixtures
open Galatea.App.Providers
open Galatea.App.Common
open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.Transport
open Galatea.App.ClientTestFixture
open System.Collections.Generic

let private request (text: string) =
    use json = JsonDocument.Parse text in json.RootElement.Clone()

let private receiveSettings id settings state =
    note (ServerFrame.Reply(id, HostReply.Settings(settings))) state

let private panelSettings (state: ClientSnapshot) = state.conversationDefaults

let private settingsRequests effects =
    effects
    |> List.choose (function
        | ClientEffect.Send(Request.Settings(id, request)) -> Some(id, request)
        | _ -> None)

let private sent effects = settingsRequests effects |> List.head

let private refresh snapshot state =
    let pending, effects = act (ClientAction.OpenPanel PanelKind.Settings) state
    receiveSettings (sent effects |> fst) snapshot pending

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-client-settings-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private chatGptProviderForm root =
    AgentDirectory.initialize root

    let raw =
        """{"providers":{"account":{"kind":"chatgpt"}},"model":{"provider":"account","model":"main"},"classifier_model":{"provider":"account","model":"review"}}"""

    File.WriteAllText(Config.configurationPath root, raw)
    let host = ClientSettings.State(root, Config.load root |> ok)
    let original = host.Get(Some root, []) |> ok
    let draft = ClientState.create root "draft"

    let client =
        { draft with
            defaultChatGptAuthPath = AgentDirectory.chatGptAuthPath root
            conversationDefaults = Some original
            projectDefaults = Some(root, Ok original.project)
        }
        |> refresh original

    let openDetail detail =
        ClientTestFixture.apply (ClientAction.Detail(DetailAction.Open detail))

    let form =
        client
        |> openDetail (SettingsDetail.Collection SettingsCollection.Providers)
        |> openDetail (SettingsDetail.Provider(Some "account"))

    host, original, form

let private integrationTests =
    testList
        "integration"
        [
            testCase "reload notices fit a valid settings snapshot within the wire budget"
            <| fun () ->
                temporary (fun root ->
                    let service = ClientSettings.State(root, Config.parse "{}" |> ok)
                    let snapshot = SettingsFixtures.defaults
                    let notices = "First mount failed" :: List.replicate 300 (String('界', 4_000))
                    let bounded = service.WithReloadNotices(snapshot, notices) |> ok
                    let bytes = TestJson.bytes bounded

                    Expect.isLessThanOrEqual
                        bytes.Length
                        ClientLimits.maxReplyUtf8Bytes
                        "reply size includes JSON escaping"

                    Expect.equal bounded.version snapshot.version "save result stays usable"
                    let included = bounded.notices.Value
                    Expect.equal included.Head notices.Head "first notice is retained"

                    Expect.equal
                        (List.last included)
                        (sprintf "(+%d more notices)" (notices.Length - included.Length + 1))
                        "summary counts omitted notices")

            testCase "live discovery cannot authorize a settings write that fails cold start"
            <| fun () ->
                temporary (fun root ->
                    AgentDirectory.initialize root
                    let key = ApiKeyStore.write root "gateway" "fixture" |> ok

                    let raw =
                        """{"providers":{"gateway":{"kind":"openai-compat","key_file":KEY}},"model":{"provider":"gateway","model":"custom"}}"""
                            .Replace("KEY", TestJson.text key)

                    File.WriteAllText(Config.configurationPath root, raw)
                    let config = Config.load root |> ok
                    let host = ClientSettings.State(root, config)

                    host.BeginModelDiscovery
                        config.providers["gateway"]
                        (DiscoveryIdentity.ofApiKey "fixture")
                        [
                            {
                                available =
                                    {
                                        slug = "custom"
                                        display_name = "Custom"
                                        context_window = Some 512_000L
                                        reasoning_levels = None
                                        default_reasoning_level = None
                                    }
                                supportsImages = None
                            }
                        ]
                    |> ignore

                    let view = host.Get(None, []) |> ok
                    Expect.equal view.saved.Value.context_window 512_000L "host sees the large live limit"

                    let model =
                        { view.config.model.Value with
                            max_tokens = Some 150_000L
                        }

                    Expect.isError
                        (host.Update(view.version, [ ConfigurationSection.Model(Some model) ], []))
                        "refuse cold-start-invalid output"

                    Expect.equal (File.ReadAllText(Config.configurationPath root)) raw "file remains intact"

                    Expect.equal
                        (Config.load root |> ok).model.Value.contextWindow
                        128_000L
                        "cold start still succeeds")

            testCase "an intervening project settings reply cannot hide a concurrent ChatGPT registration edit"
            <| fun () ->
                temporary (fun root ->
                    let host, original, form = chatGptProviderForm root
                    let path = Path.Combine(root, "changed.json")

                    let providers =
                        original.config.providers.Value.Add("account", ProviderDto.ChatGpt(Some path))

                    let updated =
                        host.Update(original.version, [ ConfigurationSection.Providers(Some providers) ], [])
                        |> ok

                    let checking, verify = act (ClientAction.Detail DetailAction.ChatGptSignIn) form
                    let verifyId, _ = sent verify

                    let loading, read =
                        ClientTransition.update 0L ClientEvent.LoadConfiguration checking

                    let readId, _ = sent read
                    let read = receiveSettings readId updated loading

                    Expect.equal
                        read.conversationDefaults
                        (Some updated)
                        "the intervening reply applied the provider change"

                    let changed = receiveSettings verifyId updated read
                    Expect.isNone changed.setup "OAuth waits for review"
                    Expect.equal changed.panel.Value.scope form.panel.Value.scope "the existing form remains open"

                    Expect.equal
                        (DetailForms.read changed.panel.Value (ConfigFieldId.Provider ProviderField.AuthFile))
                        path
                        "form refreshes to the current registration"

                    Expect.equal
                        changed.panel.Value.notice
                        (Some(
                            PanelNotice.Attention
                                "Provider settings changed. Review the current registration before signing in."
                        ))
                        "the concurrent change is visible")

            testCase "Manage ChatGPT sign-in refreshes an externally changed registration before OAuth"
            <| fun () ->
                temporary (fun root ->
                    let host, original, form = chatGptProviderForm root
                    let path = Path.Combine(root, "second.json")
                    let providers = original.config.providers.Value

                    let changedProvider = ProviderDto.ChatGpt(Some path)

                    let section =
                        ConfigurationSection.Providers(Some(providers.Add("account", changedProvider)))

                    host.Update(original.version, [ section ], []) |> ok |> ignore

                    let checking, verify = act (ClientAction.Detail DetailAction.ChatGptSignIn) form
                    let verifyId, request = sent verify
                    Expect.equal request (SettingsRequest.Get(Some root)) "verify the active project before OAuth"
                    Expect.isNone checking.setup "wait for the host"

                    let changed, work =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(verifyId, HostReply.Settings(host.Get(Some root, []) |> ok))
                            ))
                            checking

                    Expect.isEmpty work "stale registration cannot start credential work"
                    Expect.isNone changed.setup "stay on the form"
                    Expect.equal changed.panel.Value.scope form.panel.Value.scope "same form"

                    Expect.equal
                        (DetailForms.read changed.panel.Value (ConfigFieldId.Provider ProviderField.AuthFile))
                        path
                        "external edit is visible"

                    match changed.panel.Value.notice with
                    | Some(PanelNotice.Attention _) -> ()
                    | other -> failtestf "Expected a registration change notice, got %O" other)

            testCase "ChatGPT save and sign in uses the accepted host revision and repairs renamed provider references"
            <| fun () ->
                temporary (fun root ->
                    let host, original, form = chatGptProviderForm root

                    let set field =
                        ClientTestFixture.setField (FormField.Detail(ConfigFieldId.Provider field))

                    let save = act (ClientAction.Detail DetailAction.ChatGptSignIn)
                    let checking, verify = save form
                    let verifyId, get = sent verify
                    Expect.equal get (SettingsRequest.Get(Some root)) "verify the active project before OAuth"
                    Expect.isNone checking.setup "wait for the host"
                    let unchanged = receiveSettings verifyId original checking

                    match unchanged.setup.Value.step with
                    | SetupWizard.Credential(SetupWizard.ChatGpt(provider, SetupWizard.Checking _)) ->
                        Expect.isNone provider.path "unchanged implicit registration stays implicit"
                    | _ -> failtest "Expected direct credential check"

                    let path = Path.Combine(root, "second.json")

                    let renamed =
                        form |> set ProviderField.Name "renamed" |> set ProviderField.AuthFile path

                    let saving, effects = save renamed
                    let id, request = sent effects

                    match request with
                    | SettingsRequest.Update(version, sections) ->
                        let saved = host.Update(version, sections, []) |> ok
                        Expect.equal saved.config.model.Value.provider "renamed" "default name repaired"
                        Expect.equal saved.config.classifier_model.Value.provider "renamed" "classifier name repaired"
                        let managing = receiveSettings id saved saving

                        match managing.setup.Value.step with
                        | SetupWizard.Credential(SetupWizard.ChatGpt(provider, SetupWizard.Checking _)) ->
                            Expect.equal
                                (provider.name, provider.path)
                                ("renamed", Some path)
                                "host accepted registration"
                        | _ -> failtest "Expected direct credential check"

                        let closed, refresh =
                            ClientTransition.update 0L (ClientEvent.Setup SetupWizard.Msg.Escape) managing

                        let readId, request = settingsRequests refresh |> List.exactlyOne
                        Expect.equal request (SettingsRequest.Get(Some root)) "refresh renamed project binding"
                        let refreshed = receiveSettings readId (host.Get(Some root, []) |> ok) closed

                        Expect.equal
                            (ClientState.projectDefaults refreshed root |> Option.map _.provider)
                            (Some "renamed")
                            "fresh project provider"

                        Expect.equal
                            (QueryResponseFixtures.provider refreshed)
                            (Some "renamed")
                            "draft inherits the rename"

                        let retry, retryEffects = save renamed
                        let retryId, _ = sent retryEffects

                        match host.Update(version, sections, []) with
                        | Ok _ -> failtest "Stale host revision must be refused"
                        | Error reason ->
                            let rejected, work =
                                ClientTransition.update
                                    0L
                                    (ClientEvent.Received(
                                        ServerFrame.Problem
                                            {
                                                owner = ProblemOwner.Request retryId
                                                code = ProblemCode.Conflict
                                                text = reason.text
                                            }
                                    ))
                                    retry

                            Expect.isEmpty work "no OAuth after conflict"
                            Expect.isNone rejected.setup "form remains editable"
                            Expect.equal rejected.panel.Value.scope renamed.panel.Value.scope "keep provider draft"
                    | _ -> failtest "Expected versioned settings update")

            testCase "full settings updates are atomic, versioned, and track loaded MCP configuration"
            <| fun () ->
                temporary (fun root ->
                    let path = Path.Combine(root, "config.json")
                    File.WriteAllText(path, "{}")
                    let state = ClientSettings.State(root, Config.load root |> ok)

                    let get () = state.Get(None, []) |> ok
                    let before = get ()

                    let update version values =
                        use source = JsonDocument.Parse(values: string)

                        let sections =
                            [
                                for section in source.RootElement.EnumerateObject() do
                                    let field =
                                        match section.Name with
                                        | "providers" -> "values"
                                        | "classifier_model" -> "model_dto"
                                        | "mcp" -> "mcp_mount_dto"
                                        | name -> name + "_dto"

                                    TestJson.objectValue
                                        [
                                            "kind", box section.Name
                                            if section.Value.ValueKind <> JsonValueKind.Null then
                                                field, box section.Value
                                        ]
                            ]

                        let wire =
                            sprintf
                                """{"v":%d,"type":"request","op":"settings","id":"u","args":{"kind":"update","expected_version":%s,"sections":%s}}"""
                                FrameCodec.version
                                (TestJson.text version)
                                (TestJson.text sections)

                        match Protocol.decode ClientLimits.maxObjectUtf8Bytes wire with
                        | Ok(Request.Settings(_, SettingsRequest.Update(expected, sections))) ->
                            state.Update(expected, sections, [])
                        | Ok _ -> failtest "expected settings update"
                        | Error problem -> Error(SettingsWriteError.Refused problem.text)

                    let live =
                        """{"providers":{"a":{"kind":"openai","key_env":"KEY_A"},"b":{"kind":"anthropic","key_env":"KEY_B"}},
                          "model":{"provider":"a","model":"main"},"classifier_model":{"provider":"b","model":"review","max_tokens":1024},
                          "permissions":{"mode":"default","escalation":"ask","deny":["shell(network)"]},"shell":{"pass_env":["TASK_SETTING"]},
                          "hooks":{"stop":[{"command":"true"}]}}"""

                    let configured = update before.version live |> ok
                    Expect.isFalse configured.restart_required "live sections apply together"
                    Expect.equal (get ()) configured "read returns the complete written config and metadata"
                    Expect.equal configured.config.providers.Value["b"].key_env (Some "KEY_B") "credential reference"
                    Expect.contains configured.provider_models["a"] "main" "main choice tagged with provider"
                    Expect.contains configured.provider_models["b"] "review" "classifier choice tagged with provider"
                    Expect.equal state.Current.classifierModel.Value.provider "b" "classifier uses named provider"
                    Expect.equal state.Current.permissions.mode PermissionMode.Default "permission snapshot"
                    Expect.equal state.Current.passEnvironment (set [ "TASK_SETTING" ]) "shell snapshot"
                    Expect.equal state.Current.hooks.stop.Head.command "true" "hook snapshot"

                    let original = File.ReadAllText path

                    Expect.equal
                        (update before.version live)
                        (Error SettingsWriteError.Conflict)
                        "stale version is a typed conflict"

                    for invalid in
                        [
                            """{"providers":{"a":{"kind":"openai","api_key":"secret"}}}"""
                            """{"providers":{"a":{"kind":"openai","key_env":"invalid name"}}}"""
                            """{"providers":null,"shell":{"pass_env":["OTHER"]}}"""
                            """{"model":{"provider":"a","model":"main","context_window":10}}"""
                            """{"shell":{"pass_env":["A","A"]}}"""
                            """{"shell":{"pass_env":{"VAR":"secret"}}}"""
                            """{"mcp":[{"prefix":"bad","url":"https://example.test","env":["X"]}]}"""
                        ] do
                        Expect.isError (update configured.version invalid) invalid
                        Expect.equal (File.ReadAllText path) original "rejected update preserves file bytes"
                        Expect.equal state.Current.document configured.config "rejected update preserves live snapshot"

                    let added =
                        update
                            configured.version
                            """{"mcp":[{"prefix":"fixture","command":"/bin/true","env":["TASK_SETTING"]}]}"""
                        |> ok

                    Expect.isTrue added.restart_required "the saved MCP list has not been loaded"
                    Expect.equal added.config.mcp.Value.Head.env (Some [ "TASK_SETTING" ]) "stdio env visible"
                    Expect.equal added.config.hooks configured.config.hooks "omitted sections are retained"
                    let mounted = state.Current.mcp

                    Expect.isFalse
                        (state.Get(None, loadedMcp = mounted) |> ok).restart_required
                        "successful activation clears the flag"

                    let removed = update added.version """{"mcp":null,"classifier_model":null}""" |> ok

                    Expect.isTrue
                        (state.Get(None, loadedMcp = mounted) |> ok).restart_required
                        "removal must also be applied"

                    Expect.isFalse (get ()).restart_required "the running mount list is now empty"
                    Expect.isNone state.Current.classifierModel "null clears classifier"
                    Expect.equal removed.config.model configured.config.model "main binding remains")

            testCaseTask "overlapping settings reads publish in disk observation order"
            <| fun () ->
                task {
                    let directory = Directory.CreateTempSubdirectory("galatea-settings-observations-")
                    let path = Config.configurationPath directory.FullName
                    use firstEntered = new ManualResetEventSlim()
                    use secondStarted = new ManualResetEventSlim()
                    use release = new ManualResetEventSlim()
                    let deadline = TimeSpan.FromSeconds 5.
                    let mutable reads = 0

                    let read root =
                        if Interlocked.Increment(&reads) = 1 then
                            firstEntered.Set()
                            Expect.isTrue (release.Wait deadline) "first disk observation is released"

                        Config.read root

                    let run action =
                        Task.Factory.StartNew(
                            Func<_>(action),
                            CancellationToken.None,
                            TaskCreationOptions.LongRunning,
                            TaskScheduler.Default
                        )

                    try
                        File.WriteAllText(path, "{}")

                        let state =
                            ClientSettings.State(directory.FullName, Config.load directory.FullName |> ok, read)

                        let first = run (fun () -> state.Get(None, []) |> ok)
                        Expect.isTrue (firstEntered.Wait deadline) "first read reached the disk boundary"

                        let second =
                            run (fun () ->
                                secondStarted.Set()
                                state.Get(None, []) |> ok)

                        try
                            Expect.isTrue
                                (secondStarted.Wait deadline)
                                "second read started while the first owns the file"

                            let! ready = Task.WhenAny(second :> Task, Task.Delay 100)
                            Expect.isFalse (Object.ReferenceEquals(ready, second)) "second read cannot publish ahead"

                            let replacement = path + ".new"
                            File.WriteAllText(replacement, """{"shell":{"pass_env":["NEW"]}}""")
                            File.Move(replacement, path, overwrite = true)
                        finally
                            release.Set()

                        let! snapshots = Task.WhenAll(first, second).WaitAsync deadline
                        Expect.equal snapshots[0].version snapshots[1].version "both readers observed the replacement"

                        Expect.equal
                            state.Current.passEnvironment
                            (Set.singleton "NEW")
                            "live state kept the latest bytes"

                        Expect.equal reads 2 "one disk observation per reader"
                    finally
                        release.Set()
                        directory.Delete true
                }

            testCaseTask "two clients with one version cannot both replace configuration"
            <| fun () ->
                task {
                    let directory = Directory.CreateTempSubdirectory("galatea-settings-race-")
                    use start = new ManualResetEventSlim()

                    try
                        File.WriteAllText(Config.configurationPath directory.FullName, "{}")

                        let state =
                            ClientSettings.State(directory.FullName, Config.load directory.FullName |> ok)

                        let before = state.Get(None, []) |> ok

                        let update name =
                            System.Threading.Tasks.Task.Run(fun () ->
                                start.Wait()

                                state.Update(
                                    before.version,
                                    [ ConfigurationSection.Shell(Some { pass_env = Some [ name ] }) ],
                                    []
                                ))

                        let first, second = update "FIRST", update "SECOND"
                        start.Set()
                        let! results = System.Threading.Tasks.Task.WhenAll(first, second)
                        let winner = results |> Array.choose Result.toOption |> Array.exactlyOne
                        Expect.equal (state.Get(None, []) |> ok) winner "file and receipt agree"
                        Expect.equal state.Current.document winner.config "live configuration agrees with the winner"
                    finally
                        directory.Delete true
                }

            testCase "separate config writers serialize Update and AllowAlways against the same bytes"
            <| fun () ->
                temporary (fun directory ->
                    let path = Config.configurationPath directory
                    File.WriteAllText(path, "{}")
                    let config = Config.load directory |> ok
                    let first = ClientSettings.State(directory, config)
                    let second = ClientSettings.State(directory, config)
                    let version = (first.Get(None, []) |> ok).version

                    let update () =
                        first.Update(version, [ ConfigurationSection.Shell(Some { pass_env = Some [ "KEPT" ] }) ], [])
                        |> Result.map ignore

                    let allow () = second.AllowAlways [ "read" ]

                    let lockPath = Path.Combine(directory, "config.lock")
                    let missing = Path.Combine(directory, "missing")
                    File.CreateSymbolicLink(lockPath, missing) |> ignore
                    Expect.isError (update ()) "dangling lock symlink is refused"
                    Expect.isFalse (File.Exists missing) "lock target was never created"
                    File.Delete lockPath

                    do
                        use held =
                            Galatea.UnixFileStatus.openLock
                                lockPath
                                Galatea.UnixFileStatus.StoreLockMode.Exclusive
                                false

                        for attempt in [ update; allow ] do
                            match attempt () with
                            | Error(SettingsWriteError.Refused reason) ->
                                Expect.stringContains reason "Retry" "explicit contention"
                            | other -> failtestf "Expected lock contention, got %O" other

                        Expect.equal (File.ReadAllText path) "{}" "neither writer published"

                    use barrier = new Barrier(2)

                    let race (attempt: unit -> Result<unit, SettingsWriteError>) =
                        System.Threading.Tasks.Task.Run(fun () ->
                            barrier.SignalAndWait() |> ignore
                            attempt ())

                    let a, b = race update, race allow
                    let results = System.Threading.Tasks.Task.WhenAll(a, b).GetAwaiter().GetResult()
                    Expect.isTrue (results |> Array.exists Result.isOk) "a writer committed"
                    let disk = Config.load directory |> ok

                    Expect.equal
                        (disk.passEnvironment.Contains "KEPT")
                        (Result.isOk results[0])
                        "acknowledged update persists"

                    Expect.equal
                        (disk.document.permissions
                         |> Option.bind _.allow
                         |> Option.exists (List.contains "read"))
                        (Result.isOk results[1])
                        "acknowledged rule persists")

            testCase "update refuses a malformed file and preserves its bytes"
            <| fun () ->
                temporary (fun root ->
                    let path = Path.Combine(root, "config.json")
                    let original = """{"model":[]}"""
                    File.WriteAllText(path, original)
                    let state = ClientSettings.State(root, Config.parse "{}" |> ok)
                    let response = state.Update("v", [ ConfigurationSection.Model None ], [])
                    Expect.isError response "the malformed file cannot be changed by an optimistic update"
                    Expect.equal (File.ReadAllText path) original "original bytes")

            testCase "presets and named definitions use atomic updates"
            <| fun () ->
                temporary (fun root ->
                    let path = Path.Combine(root, "config.json")

                    File.WriteAllText(
                        path,
                        """{"providers":{"gateway":{"kind":"openai-compat","base_url":"https://example.test","key_env":"GATEWAY_KEY"}},"model":{"provider":"gateway","model":"existing"}}"""
                    )

                    let state = ClientSettings.State(root, Config.load root |> ok)
                    let before = state.Get(None, []) |> ok

                    let switch before name =
                        let providers = before.config.providers.Value

                        let definition =
                            providers.TryFind name |> Option.defaultValue (ProviderDto.ChatGpt None)

                        let model =
                            { before.config.model.Value with
                                provider = name
                                model = "gpt-6.2-astra"
                            }

                        state.Update(
                            before.version,
                            [
                                ConfigurationSection.Providers(Some(Map.add name definition providers))
                                ConfigurationSection.Model(Some model)
                            ],
                            []
                        )
                        |> ok

                    let chatgpt = switch before "chatgpt"
                    Expect.equal chatgpt.saved.Value.provider "chatgpt" "preset selected"
                    Expect.isSome chatgpt.saved.Value.auth_file "uses the OAuth credential reference"

                    Expect.equal
                        chatgpt.config.providers.Value["gateway"]
                        before.config.providers.Value["gateway"]
                        "custom endpoint and key name retained"

                    let gateway = switch chatgpt "gateway"
                    Expect.equal gateway.saved.Value.base_url "https://example.test" "existing named endpoint reused"

                    Expect.equal
                        gateway.saved.Value.key_env
                        (Some "GATEWAY_KEY")
                        "existing credential reference reused")
        ]

let private filter text =
    act (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.SettingsFilter, text)))
    >> fst

let private settingsLayout terminalLink (state: ClientSnapshot) dispatch =
    let panel = state.panel.Value

    let content =
        ClientTestFixture.renderPanel dispatch (TerminalTheme.createForBackground None) terminalLink state panel 100 35

    let bounds =
        {
            X = 0
            Y = 0
            Width = 100
            Height = 35
        }

    UiLayout.arrange UiViewState.Empty "" content bounds bounds

let private settingsFooter link state =
    let layout = settingsLayout link state ignore
    let cells = CellBuffer(layout.Bounds.Width, layout.Bounds.Height)
    let theme = TerminalTheme.theme (TerminalTheme.createForBackground None)
    let path = System.Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)

    UiDraw.draw theme UiViewState.Empty "" path ValueNone theme.Text cells layout
    |> ignore

    cells.RowText(cells.Height - 1)

let private tryRenderedList (state: ClientSnapshot) dispatch =
    let layout = settingsLayout None state dispatch

    let key =
        if state.panel.Value.name = PanelKind.Settings then
            PanelList.SettingsFields.terminalKey
        else
            PanelList.ConfigCollection.terminalKey

    match UiLayout.tryFind (fun node -> node.Element.Key = state.panel.Value.ControlKey key) layout with
    | Some { Element = { Node = ListBox spec } } -> Some spec
    | _ -> None

let private renderedList state dispatch =
    tryRenderedList state dispatch
    |> Option.defaultWith (fun () -> failtest "Expected a settings list")

let private activateRow label (state: ClientSnapshot) =
    let mutable result = state, []
    let spec = renderedList state (fun action -> result <- act action (fst result))

    let index =
        spec.Items
        |> Seq.indexed
        |> Seq.find (fun (index, row) ->
            not (spec.SectionHeaders.Contains index)
            && row.StartsWith(label + " ", StringComparison.Ordinal))
        |> fst

    spec.OnFocus index
    spec.OnActivate index
    result

let private configuration (provider: ProviderKind option) =
    let directory = Path.GetFullPath(Path.GetTempPath())
    let path = Path.Combine(directory, "inspector.pmx")

    let initial =
        { ClientState.create directory "main" with
            preferences =
                { ClientPreferences.defaults with
                    avatar = Some(AvatarSettingFields.defaultsForModel path)
                }
        }

    let opened, effects = act (ClientAction.OpenPanel PanelKind.Settings) initial
    let id, get = sent effects
    Expect.equal get (SettingsRequest.Get None) "Config loads the current version of Global settings"

    let defaults =
        match provider with
        | None -> SettingsFixtures.unconfigured
        | Some kind ->
            let defaults = SettingsFixtures.defaults

            let model =
                { defaults.config.model.Value with
                    provider = kind.key
                }

            let definition =
                match ApiKeyDialect.tryOfKind kind with
                | Some dialect ->
                    ProviderDto.ApiKey(dialect, Some kind.defaultBaseUrl, CredentialSource.Environment "TEST_KEY")
                | None -> ProviderDto.ChatGpt None

            { defaults with
                config =
                    { defaults.config with
                        providers = Some(Map.ofList [ kind.key, definition ])
                        model = Some model
                    }
                saved =
                    Some
                        { defaults.saved.Value with
                            provider = kind.key
                            connection = ProviderConnection.Resolve definition
                        }
            }

    receiveSettings
        id
        defaults
        { opened with
            conversationDefaults = Some defaults
        }

let private unitTests =
    testList
        "unit"
        [
            testCase "independent sheets focus their primary controls"
            <| fun () ->
                let initial = ClientState.create "/project" "main"
                let state, _ = act (ClientAction.OpenPanel PanelKind.Status) initial

                Expect.equal
                    state.focusOrigin.key
                    (Some(state.panel.Value.ControlKey "scroll"))
                    "Status owns a reading target"

                let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) initial

                Expect.equal
                    config.focusOrigin.key
                    (Some(config.panel.Value.ControlKey(PanelList.SettingsFields.terminalKey)))
                    "Config opens on its list"

                let context, _ = act (ClientAction.OpenPanel PanelKind.Context) initial

                Expect.equal
                    context.focusOrigin.key
                    (Some(context.panel.Value.ControlKey "scroll"))
                    "Context owns a reading target"

                let model, _ = act ClientAction.OpenModelSettings initial
                Expect.equal model.panel.Value.name PanelKind.ModelPicker "Model opens its own picker"

                Expect.equal
                    model.focusOrigin.key
                    (Some(model.panel.Value.ControlKey(PanelList.Models.terminalKey)))
                    "Model focuses the list"

            testCase "Config filters across groups and matches descriptions"
            <| fun () ->
                let state = configuration None
                let spec = renderedList (filter "workdir" state) ignore
                Expect.equal spec.SectionHeaders (Set.singleton 0) "Session heading stays visible"
                Expect.hasLength spec.Items 2 "working directory is the only match"
                Expect.isEmpty spec.Dividers "a single group needs no dividers"

                let spec = renderedList (filter "model" state) ignore

                let headings =
                    spec.SectionHeaders |> Set.toList |> List.map (fun index -> spec.Items[index])

                Expect.equal
                    headings
                    [ "Session"; "Setup"; "Providers & extensions"; "Client" ]
                    "one query spans all groups"

                let spec = renderedList (filter "HTTP or stdio" state) ignore
                Expect.stringStarts spec.Items[1] "MCP mounts" "collection descriptions are searchable"

            testCase "Config footer warns for automatic and explicit PMX images on remote or multiplexed terminals"
            <| fun () ->
                let state = configuration None
                let choice = "←→ step · Enter choose · / filter"
                let subpage = "↑↓ move · Enter open · / filter"

                let footer field display link =
                    let prefs = state.preferences

                    let options =
                        { prefs.avatar.Value with
                            Display = display
                        }

                    let selected, _ =
                        act
                            (ClientAction.OpenAvatarSettings field)
                            { state with
                                preferences = { prefs with avatar = Some options }
                            }

                    settingsFooter link selected

                for link in [ "over SSH/Mosh"; "in tmux/screen" ] do
                    for display, expected in
                        [
                            AvatarDisplay.Auto, $"Auto uses chars %s{link}. Images may lag or fail to appear."
                            AvatarDisplay.Kitty, $"Use chars %s{link}. Images may lag or fail to appear."
                            AvatarDisplay.Sixel, $"Use chars %s{link}. Images may lag or fail to appear."
                            (AvatarDisplay.Cell CellDisplay.Chars), choice
                            (AvatarDisplay.Cell CellDisplay.Pixel), choice
                            (AvatarDisplay.Cell CellDisplay.Braille), choice
                        ] do
                        Expect.stringContains
                            (footer AvatarSettingField.Display display (Some link))
                            expected
                            "selected Display footer"

                        Expect.stringContains
                            (footer AvatarSettingField.Model display (Some link))
                            subpage
                            "moving to Model shows the subpage hint"

                        Expect.stringContains
                            (footer AvatarSettingField.Display display None)
                            choice
                            "local terminal shows the choice hint"

                Expect.stringContains
                    (settingsFooter None (filter "no matching setting" state))
                    subpage
                    "empty list hint"

            testCase "Config suggests lower bandwidth on remote Companion character and display rows"
            <| fun () ->
                let initial = configuration None

                let select label avatar mode =
                    let snapshot =
                        { initial with
                            preferences =
                                { initial.preferences with
                                    avatar = avatar
                                    companion =
                                        { initial.preferences.companion with
                                            Mode = mode
                                        }
                                }
                        }

                    let mutable selected = snapshot

                    let spec =
                        renderedList snapshot (fun action -> selected <- act action selected |> fst)

                    spec.Items
                    |> Seq.findIndex (fun row -> row.StartsWith(label + " ", StringComparison.Ordinal))
                    |> spec.OnFocus

                    selected

                let choice = "←→ step · Enter choose · / filter"
                let ssh = Some "over SSH/Mosh"
                let mux = Some "in tmux/screen"

                for label in [ "Companion"; "Companion display" ] do
                    let selected = select label None CompanionMode.Auto

                    Expect.stringContains
                        (settingsFooter ssh selected)
                        "Use braille/mono over SSH/Mosh to save bandwidth, or ssh -C for SSH."
                        "SSH and Mosh use the remote hint"

                    Expect.stringContains
                        (settingsFooter mux selected)
                        "Use braille/mono in tmux/screen to save bandwidth."
                        "multiplexers use the corresponding hint"

                    Expect.stringContains (settingsFooter None selected) choice "local terminals keep controls"

                Expect.stringContains
                    (select "Companion" None CompanionMode.Off |> settingsFooter ssh)
                    choice
                    "Off keeps the normal choice hint"

                Expect.stringContains
                    (select "Companion" initial.preferences.avatar CompanionMode.Auto
                     |> settingsFooter ssh)
                    "Read only · / filter"
                    "a PMX model keeps the read-only hint"

            testCase "Config puts Companion color immediately after display"
            <| fun () ->
                let initial = configuration None

                for color in StageColor.Ordered do
                    let snapshot =
                        { initial with
                            preferences =
                                { initial.preferences with
                                    avatar = None
                                    companion =
                                        { CompanionOptions.defaults with
                                            Display = CellDisplay.Pixel
                                            Color = color
                                        }
                                }
                        }

                    let spec = renderedList (filter "Companion" snapshot) ignore

                    let display =
                        spec.Items |> Seq.findIndex (fun row -> row.StartsWith("Companion display  "))

                    let colorIndex = display + 1
                    let displayColumn, displayLength, _ = List.exactlyOne spec.StyledRanges[display]
                    let colorColumn, colorLength, _ = List.exactlyOne spec.StyledRanges[colorIndex]

                    let displayValue = spec.Items[display].Substring displayColumn
                    Expect.equal displayValue "‹ pixel ›" "display label"
                    Expect.equal displayLength displayValue.Length "the range covers the display value"

                    Expect.stringStarts spec.Items[colorIndex] "Companion color  " "row order"
                    let colorValue = spec.Items[colorIndex].Substring colorColumn
                    Expect.equal colorValue $"‹ %s{color.Key} ›" "color label"
                    Expect.equal colorLength colorValue.Length "the range covers the color value"

            testCase "Config rediscovers companion packs only after a saved mode change"
            <| fun () ->
                let initial = configuration None

                use pack = new CompanionPackFixture.PackFixture()

                let config =
                    { initial with
                        preferences = ClientPreferences.defaults
                        companionPacks = [ pack.Load() ]
                    }

                let current = config.preferences.companion

                for field, expected, expectedEffects in
                    [
                        CompanionSettingField.Character,
                        { current with
                            Mode = CompanionMode.Character "deepseek"
                        },
                        [ ClientEffect.ReloadCompanionPacks ]
                        CompanionSettingField.Display,
                        { current with
                            Display = CellDisplay.Pixel
                        },
                        []
                        CompanionSettingField.Color, { current with Color = StageColor.Mono }, []
                        CompanionSettingField.Emotes, { current with Emotes = false }, []
                    ] do
                    match act (ClientAction.StepSetting(FormField.Companion field, 1)) config with
                    | pending, [ ClientEffect.SavePreferences(operation, requested) ] ->
                        Expect.equal requested.companion expected $"{field} requests the new option"

                        let saved, effects =
                            ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Ok requested)) pending

                        Expect.equal saved.preferences.companion expected $"{field} commits the new option"
                        Expect.equal effects expectedEffects $"{field} follow-up effects"
                    | _, effects -> failtestf "Expected one save, got %O" effects

            testCase "Config shows Companion as inactive while a PMX model is set and restores its choices after Clear"
            <| fun () ->
                let state = configuration None

                let companion =
                    {
                        Mode = CompanionMode.Character "deepseek"
                        Display = CellDisplay.Braille
                        Color = StageColor.Mono
                        Emotes = false
                    }

                use pack = new CompanionPackFixture.PackFixture()

                let configured =
                    { state with
                        preferences =
                            { state.preferences with
                                companion = companion
                            }
                        companionPacks = [ pack.Load() ]
                    }

                let character = FormField.Companion CompanionSettingField.Character
                let filtered = filter "Companion" configured
                let events = ResizeArray<ClientAction>()
                let spec = renderedList filtered events.Add
                Expect.hasLength spec.Items 2 "only Companion remains under Client"
                let index = 1
                let column, length, tone = List.exactlyOne spec.StyledRanges[index]

                let value = spec.Items[index].Substring column
                Expect.equal value "inactive (3D set)" "inactive status is shown as the value"
                Expect.equal length value.Length "the range covers the full status"

                Expect.equal tone ListRangeStyle.Muted "inactive status is muted"

                spec.OnFocus index

                let selected =
                    events |> Seq.fold (fun current action -> act action current |> fst) filtered

                Expect.equal
                    (ClientTestFixture.Config.settingsSelection selected.panel.Value)
                    (Some character.key)
                    "Companion row key"

                Expect.stringContains
                    (settingsFooter None selected)
                    "Read only · / filter"
                    "paused row has a read-only hint"

                events.Clear()
                spec.OnActivate index
                Expect.isEmpty events "activating the paused row dispatches nothing"

                let picker, _ = activateRow "Avatar model" (filter "Avatar model" configured)

                let pending, effects =
                    act
                        (ClientAction.PanelMessage(picker.panel.Value.scope, PanelMsg.PathPicker PathPickerAction.Clear))
                        picker

                let restored =
                    match effects with
                    | [ ClientEffect.SavePreferences(operation, saved) ] ->
                        Expect.isNone saved.avatar "Clear removes PMX"
                        Expect.equal saved.companion companion "Clear preserves the companion preferences"

                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Ok saved)) pending
                        |> fst
                    | _ -> failtestf "Expected a preference save, got %O" effects

                let restored = filter "Companion" restored
                let spec = renderedList restored ignore

                for label, value in
                    [
                        "Companion", "‹ deepseek ›"
                        "Companion display", "‹ braille ›"
                        "Companion color", "‹ mono ›"
                        "Companion emotes", "‹ off ›"
                    ] do
                    let index = spec.Items |> Seq.findIndex (fun row -> row.StartsWith(label + "  "))
                    let column, length, tone = List.exactlyOne spec.StyledRanges[index]
                    Expect.equal (spec.Items[index].Substring column) value label
                    Expect.equal length value.Length "the range covers the full choice"
                    Expect.equal tone ListRangeStyle.SecondaryAccent "restored row is editable"

                let off =
                    { restored with
                        preferences =
                            { restored.preferences with
                                companion =
                                    { companion with
                                        Mode = CompanionMode.Off
                                    }
                            }
                    }

                Expect.hasLength (renderedList off ignore).Items 2 "Off also hides the dependent choices"

                let expectBlocked field snapshot =
                    let next, effects =
                        act (ClientAction.StepSetting(FormField.Companion field, 1)) snapshot

                    Expect.isEmpty effects "hidden or read-only rows cannot save"
                    Expect.equal next.preferences snapshot.preferences "blocked edit preserves preferences"

                expectBlocked CompanionSettingField.Character configured

                for field in
                    [
                        CompanionSettingField.Display
                        CompanionSettingField.Color
                        CompanionSettingField.Emotes
                    ] do
                    expectBlocked field configured
                    expectBlocked field off

                let pending, effects = act (ClientAction.StepSetting(character, 1)) off

                let restoredFromOff =
                    match effects with
                    | [ ClientEffect.SavePreferences(id, _) ] ->
                        ClientTransition.update
                            0L
                            (ClientEvent.PreferencesSaved(id, Ok pending.preferencesPending.Value.preferences))
                            pending
                        |> fst
                    | _ -> failtestf "Expected an Off-to-Auto save, got %O" effects

                let spec = renderedList restoredFromOff ignore
                Expect.hasLength spec.Items 5 "Auto makes all companion rows editable again"
                Expect.equal restoredFromOff.preferences.companion.Color StageColor.Mono "Off preserves color"

            testCase "hidden stage preference edits share admission and merge only on the matching successful reply"
            <| fun () ->
                let initial =
                    ClientState.create (Galatea.App.TestPaths.absolutePath "/project") "first"

                let edit change =
                    act (ClientAction.EditStagePreferences change)

                let display = StagePreferenceEdit.SetCompanionDisplay CellDisplay.Pixel
                let color = StagePreferenceEdit.ToggleColor

                use pack = new CompanionPackFixture.PackFixture()

                let stage =
                    { initial with
                        companionPacks = [ pack.Load() ]
                    }
                    |> QueryResponseFixtures.withCompanion
                        { initial.preferences.companion with
                            Mode = CompanionMode.Character "deepseek"
                        }

                let hidden = act (ClientAction.Avatar(AvatarAction.SetUiHidden true)) stage |> fst

                let start change snapshot =
                    match edit change snapshot with
                    | pending, [ ClientEffect.SavePreferences(id, preferences) ] -> pending, id, preferences
                    | _, effects -> failtestf "Expected one save, got %O" effects

                for snapshot, change in [ stage, color; hidden, StagePreferenceEdit.CyclePmxDisplay ] do
                    let _, effects = edit change snapshot
                    Expect.isEmpty effects "only the active hidden stage admits its own shortcuts"

                let saving, id, requested = start display hidden
                Expect.equal saving.preferences hidden.preferences "preferences wait for disk"
                Expect.equal saving.interaction.avatar hidden.interaction.avatar "stage waits for disk"
                Expect.equal requested.companion.Display CellDisplay.Pixel "effect contains the selected geometry"

                let loaded, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesLoaded(Ok requested)) hidden

                Expect.equal
                    effects
                    [ ClientEffect.ReloadThemes; ClientEffect.ReloadCompanionPacks ]
                    "loading preferences rediscovers local catalogs"

                Expect.equal loaded.preferences requested "loading commits persisted options"

                Expect.equal
                    loaded.stageDisplay
                    (StageDisplay.Companion CellDisplay.Pixel)
                    "loading synchronizes an already active companion"


                let blocked, effects = edit color saving
                Expect.isEmpty effects "color shortcut is consumed during display save"
                Expect.equal blocked.preferencesPending saving.preferencesPending "same pending operation"

                let _, effects = act (ClientAction.StepSetting(FormField.Notifications, 1)) blocked
                Expect.isEmpty effects "Config also waits for the shortcut"

                let failed, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Error "disk full")) blocked

                Expect.isEmpty effects "failure never applies preferences"
                Expect.isNone failed.preferencesPending "failure releases admission"
                Expect.equal failed.interaction.avatar hidden.interaction.avatar "failure preserves live display"
                Expect.equal failed.notice (Some "disk full") "existing preference notice is visible"

                let retrying, retry, _ = start display failed

                let stale, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Ok requested)) retrying

                Expect.isEmpty effects "stale success has no effects"
                Expect.equal stale.preferencesPending retrying.preferencesPending "stale success cannot settle a retry"

                let intervening =
                    stale
                    |> (act (ClientAction.Avatar(AvatarAction.Orbit(0.2f, 0.1f))) >> fst)
                    |> (act (ClientAction.Avatar(AvatarAction.SetUiHidden false)) >> fst)

                let applied, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(retry, Ok requested)) intervening

                Expect.isEmpty effects "shortcut applies without rediscovering companion packs"
                Expect.equal applied.preferences requested "matching success commits requested preferences"

                Expect.equal applied.interaction.avatar intervening.interaction.avatar "success preserves interaction"

                Expect.equal
                    applied.stageDisplay
                    (StageDisplay.Companion CellDisplay.Pixel)
                    "display derives from saved preferences"

                let duplicate, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(retry, Error "duplicate")) applied

                Expect.isEmpty effects "duplicate reply has no effects"
                Expect.equal duplicate.feedback applied.feedback "duplicate failure reports nothing"

                let visibleConfig, _ =
                    hidden
                    |> act ClientAction.Escape
                    |> fst
                    |> act (ClientAction.StepSetting(FormField.Notifications, 1))

                let pending =
                    visibleConfig |> act (ClientAction.Avatar(AvatarAction.SetUiHidden true)) |> fst

                let blocked, effects = edit color pending
                Expect.isEmpty effects "shortcut waits for Config"
                Expect.equal blocked.preferencesPending visibleConfig.preferencesPending "Config retains the save"

            testCase "hidden companion character edits persist only on successful save"
            <| fun () ->
                let initial = ClientState.create (TestPaths.absolutePath "/project") "first"

                use fixture = new CompanionPackFixture.PackFixture()
                let pack = fixture.Load()

                let visible =
                    { initial with
                        companionPacks = [ pack; { pack with Id = "claude" } ]
                    }
                    |> QueryResponseFixtures.withCompanion initial.preferences.companion

                let hidden = act (ClientAction.Avatar(AvatarAction.SetUiHidden true)) visible |> fst

                let edit id =
                    act (ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionCharacter id))

                let start id snapshot =
                    match edit id snapshot with
                    | pending, [ ClientEffect.SavePreferences(operation, preferences) ] ->
                        pending, operation, preferences
                    | _, effects -> failtestf "Expected one character save, got %O" effects

                for id in [ ""; "../claude"; "a b"; "auto"; "AUTO"; "off"; "Off" ] do
                    let updated, effects = edit id hidden
                    Expect.isEmpty effects "invalid or reserved ID cannot save"
                    Expect.isNone updated.preferencesPending "invalid ID never enters pending state"

                let _, effects = edit "claude" visible
                Expect.isEmpty effects "visible UI cannot use the stage shortcut"

                let saving, operation, requested = start "claude" hidden
                Expect.equal saving.preferences hidden.preferences "the stage waits for disk"
                Expect.equal saving.preferencesPending.Value.origin PreferenceSaveOrigin.Stage "stage save"
                Expect.equal requested.companion.Mode (CompanionMode.Character "claude") "save the selected character"

                let blocked, effects = edit "deepseek" saving
                Expect.isEmpty effects "repeat key is ignored during save"
                Expect.equal blocked.preferencesPending saving.preferencesPending "first save remains pending"

                let failed, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Error "disk full")) blocked

                Expect.isEmpty effects "failed save has no side effects"
                Expect.isNone failed.preferencesPending "failure releases admission"
                Expect.equal failed.preferences hidden.preferences "failed save preserves preferences"
                Expect.equal failed.notice (Some "disk full") "save failure is visible in the hint"

                let retrying, retry, requested = start "claude" failed

                temporary (fun root ->
                    let path = Path.Combine(root, "tui.json")

                    let result =
                        ClientTestFixture.savePreferences path requested
                        |> Result.map (fun () -> requested)

                    result |> ok |> ignore
                    Expect.equal (ClientPreferences.load path |> ok) requested "new selection round trips"

                    let saved, effects =
                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(retry, result)) retrying

                    Expect.isEmpty effects "shortcut saves without catalog discovery"
                    Expect.isNone saved.preferencesPending "success releases admission"
                    Expect.equal saved.preferences requested "success commits the selected character"

                    Expect.equal
                        saved.interaction.avatar
                        hidden.interaction.avatar
                        "stage controls and visibility persist"

                    Expect.equal
                        (DirectorInput.resolveCompanion saved |> Option.map _.Id)
                        (Some "claude")
                        "saved mode resolves directly from the catalog"

                    let unchanged, effects = edit "claude" saved
                    Expect.isEmpty effects "same character is ignored"
                    Expect.isNone unchanged.preferencesPending "same character never enters pending state")


            testCase "Config filters PMX settings and hides them when the model is cleared"
            <| fun () ->
                let state = configuration (Some ProviderKind.ChatGpt)

                let rows state query =
                    tryRenderedList (filter query state) ignore
                    |> Option.map (fun spec ->
                        spec.Items
                        |> Seq.indexed
                        |> Seq.choose (fun (index, row) ->
                            if spec.SectionHeaders.Contains index then
                                None
                            else
                                Some row)
                        |> Seq.toList)
                    |> Option.defaultValue []

                let contains (part: string) (items: string list) =
                    items |> List.exists (fun item -> item.Contains(part, StringComparison.Ordinal))

                Expect.isEmpty (rows state "motion") "removed fields remain hidden"
                let avatarRows = rows state "Avatar"
                Expect.hasLength avatarRows 3 "the PMX model, display and color rows are visible"
                Expect.isTrue (contains "Avatar display" (rows state "draws the avatar")) "description is searchable"

                let _, effects =
                    act (ClientAction.StepSetting(FormField.Avatar AvatarSettingField.Color, 1)) state

                match effects with
                | [ ClientEffect.SavePreferences(_, saved) ] ->
                    Expect.equal saved.avatar.Value.Color StageColor.Mono "color steps to mono"
                    Expect.equal saved.companion state.preferences.companion "PMX preserves Companion options"
                | _ -> failtestf "Expected a preference save, got %O" effects

                let disabled =
                    { state with
                        preferences = ClientPreferences.defaults
                    }

                let avatarRows = rows disabled "Avatar"
                Expect.isTrue (contains "Avatar model" avatarRows) "model remains available"
                Expect.isFalse (contains "Avatar display" avatarRows) "display requires a PMX model"
                Expect.isFalse (contains "Avatar color" avatarRows) "color requires a PMX model"

            testCase "ChoicePicker opens on the current value, cancels without writing and confirms once"
            <| fun () ->
                let origin = configuration None |> filter "Avatar display"

                let scrollKey = origin.panel.Value.ControlKey "scroll"

                let terminal = origin.interaction.terminal

                let storedView =
                    { terminal.View with
                        Scrolls = Map.ofList [ scrollKey, 3 ]
                    }

                let origin =
                    { origin with
                        interaction =
                            { origin.interaction with
                                terminal = { terminal with View = storedView }
                            }
                    }

                let picker, effects = activateRow "Avatar display" origin
                Expect.isEmpty effects "opening makes no writes"
                Expect.equal picker.panel.Value.name PanelKind.ChoicePicker "Enter opens the dock"

                Expect.equal
                    (ClientTestFixture.Config.choiceSelection picker.panel.Value)
                    (Some "auto")
                    "current value selected"

                let cancelled, effects = act ClientAction.Escape picker
                Expect.isEmpty effects "Escape makes no writes"
                Expect.equal cancelled.preferences origin.preferences "preferences unchanged"
                Expect.equal cancelled.panel.Value.scope origin.panel.Value.scope "original page restored"
                Expect.equal cancelled.interaction.terminal.View.Scrolls[scrollKey] 3 "scroll offset restored"

                Expect.equal
                    cancelled.focusOrigin.key
                    (Some(cancelled.panel.Value.ControlKey(PanelList.SettingsFields.terminalKey)))
                    "original list focused"

                let confirmed, effects =
                    act
                        (ClientAction.PanelMessage(
                            picker.panel.Value.scope,
                            PanelMsg.ChoicePicker(
                                ChoicePickerAction.Confirm(
                                    (SettingChoice.AvatarDisplay(AvatarDisplay.Cell CellDisplay.Chars)).key
                                )
                            )
                        ))
                        picker

                match effects with
                | [ ClientEffect.SavePreferences(_, saved) ] ->
                    Expect.equal
                        saved.avatar.Value.Display
                        (AvatarDisplay.Cell CellDisplay.Chars)
                        "one save for confirmed value"

                    Expect.equal confirmed.panel.Value.scope origin.panel.Value.scope "confirmation returns to Config"
                | other -> failtestf "Expected one save, got %O" other

            testCase "Backdrop dim steps by five, clamps, and accepts an exact percent"
            <| fun () ->
                let state = configuration None
                let dim = FormField.BackdropDim

                let saved (pending, effects) expected =
                    match effects with
                    | [ ClientEffect.SavePreferences(operation, preferences) ] ->
                        Expect.equal preferences.backdropDim expected "save the exact dim percent"
                        Expect.equal preferences.avatar state.preferences.avatar "keep the PMX settings"

                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Ok preferences)) pending
                        |> fst
                    | other -> failtestf "Expected one preference write, got %O" other

                let saving, writes = act (ClientAction.StepSetting(dim, -1)) state
                let queued, effects = act (ClientAction.StepSetting(dim, -1)) saving
                Expect.isEmpty effects "rapid repeat waits for the in-flight write"

                match writes with
                | [ ClientEffect.SavePreferences(operation, first) ] ->
                    Expect.equal first.backdropDim 55 "first step writes 55"

                    let pending =
                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Ok first)) queued
                        |> fun result -> saved result 50

                    Expect.equal pending.preferences.backdropDim 50 "repeat reaches 50"
                | other -> failtestf "Expected the first preference write, got %O" other

                let brighter =
                    act (ClientAction.StepSetting(dim, -1)) state |> fun result -> saved result 55

                let returned =
                    act (ClientAction.StepSetting(dim, 1)) brighter |> fun result -> saved result 60

                let nearLimit =
                    { returned with
                        preferences =
                            { returned.preferences with
                                backdropDim = 98
                            }
                    }

                let capped =
                    act (ClientAction.StepSetting(dim, 1)) nearLimit
                    |> fun result -> saved result 100

                let _, effects = act (ClientAction.StepSetting(dim, 1)) capped
                Expect.isEmpty effects "stepping at 100 does not rewrite it"

                let editing, effects = activateRow "Backdrop dim" (filter "Backdrop dim" returned)
                Expect.isEmpty effects "opening the form does not write"
                Expect.equal editing.panel.Value.name PanelKind.BackdropDim "compact numeric form"

                Expect.equal
                    editing.focusOrigin.key
                    (Some(editing.panel.Value.ControlKey(PanelKeys.entry PanelKind.BackdropDim dim)))
                    "focus numeric editor"

                Expect.equal (ClientState.pageText dim "" editing) "60" "starts at the current value"

                let set value =
                    act (ClientAction.UpdatePanel(PanelAction.SetFieldText(dim, value))) editing
                    |> fst

                let stepped, effects = ClientTestFixture.Panel.routeFocused "Left" editing
                Expect.isEmpty effects "stepping in the form waits for save"
                Expect.equal (ClientState.pageText dim "" stepped) "55" "Left changes the draft"

                let clamped, _ = ClientTestFixture.Panel.routeFocused "Right" (set "98")
                Expect.equal (ClientState.pageText dim "" clamped) "100" "Right clamps the draft"

                for invalid in [ ""; "-1"; "101"; "34.5" ] do
                    let refused, effects = set invalid |> act ClientAction.SubmitBackdropDim
                    Expect.isEmpty effects "invalid input has no effect"
                    Expect.equal refused.panel.Value.scope editing.panel.Value.scope "stay in form"

                    Expect.equal
                        refused.panel.Value.notice
                        (Some(PanelNotice.Attention ClientPreferences.backdropDimError))
                        "range error is inline"

                let applied =
                    set "37" |> act ClientAction.SubmitBackdropDim |> fun result -> saved result 37

                Expect.equal applied.preferences.backdropDim 37 "exact integer committed"
                Expect.equal applied.panel.Value.scope state.panel.Value.scope "restores the Config page"

                Expect.equal
                    (ClientState.pageText FormField.SettingsFilter "" applied)
                    "Backdrop dim"
                    "original filter restored"

            testCase "exact Backdrop dim follows and replaces an in-flight inline change"
            <| fun () ->
                let dim = FormField.BackdropDim
                let state = configuration None |> filter "Backdrop dim"
                let saving, effects = act (ClientAction.StepSetting(dim, 1)) state

                let operation, first =
                    match effects with
                    | [ ClientEffect.SavePreferences(operation, first) ] ->
                        Expect.equal first.backdropDim 65 "the step starts the first write"
                        operation, first
                    | other -> failtestf "Expected one preference write, got %O" other

                Expect.stringContains (renderedList saving ignore).Items[1] "65%" "Config shows the pending value"
                let editing, effects = activateRow "Backdrop dim" saving
                Expect.isEmpty effects "opening the exact editor is local"
                Expect.equal (ClientState.pageText dim "" editing) "65" "editor starts at the effective value"

                let submit value state =
                    state
                    |> act (ClientAction.UpdatePanel(PanelAction.SetFieldText(dim, value)))
                    |> fst
                    |> act (ClientAction.PanelGesture(state.panel.Value.scope, [ ClientAction.SubmitBackdropDim ]))

                let queued, effects = submit "42" editing
                Expect.isEmpty effects "exact value waits behind the first write"
                Expect.equal queued.panel.Value.scope state.panel.Value.scope "the exact editor closes"

                Expect.equal
                    (queued.preferencesPending.Value.queuedBackdropDim |> Option.map fst)
                    (Some 42)
                    "only 42 is queued"

                Expect.stringContains (renderedList queued ignore).Items[1] "42%" "the row reflects the queued target"

                let reopened, _ = activateRow "Backdrop dim" queued
                Expect.equal (ClientState.pageText dim "" reopened) "42" "the queued target seeds the editor"
                let restored, _ = submit "65" reopened

                Expect.isNone
                    restored.preferencesPending.Value.queuedBackdropDim
                    "matching the in-flight target clears the queue"

                let latest, effects = reopened |> submit "43"

                Expect.isEmpty effects "a newer edit also waits behind the in-flight write"

                let flushed, effects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Ok first)) latest

                match effects with
                | [ ClientEffect.SavePreferences(_, write) ] ->
                    Expect.equal write.backdropDim 43 "the newest value replaces the earlier queued edit"
                    Expect.isNone flushed.preferencesPending.Value.queuedBackdropDim "no superseded edit remains queued"
                | other -> failtestf "Expected just the latest queued write, got %O" other

                for result in [ Ok first; Error "first write failed" ] do
                    let pending, effects =
                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, result)) queued

                    match effects with
                    | [ ClientEffect.SavePreferences(exact, preferences) ] ->
                        Expect.equal preferences.backdropDim 42 "settling the first write flushes the exact value"
                        Expect.stringContains (renderedList pending ignore).Items[1] "42%" "the row does not revert"

                        let saved, effects =
                            ClientTransition.update 0L (ClientEvent.PreferencesSaved(exact, Ok preferences)) pending

                        Expect.isEmpty effects "the queue is empty"
                        Expect.equal saved.preferences.backdropDim 42 "the exact value is persisted"
                    | other -> failtestf "Expected the exact preference write, got %O" other

            testCase "all provider presets open a direct form with an inline ChatGPT auth path"
            <| fun () ->
                let config =
                    { configuration None with
                        defaultChatGptAuthPath = "/data/chatgpt/default.json"
                    }
                    |> filter "Providers"

                let providers, effects = activateRow "Providers" config
                Expect.isEmpty effects "opening the collection is local"

                for preset in ProviderPresets.all do
                    let opened, effects = activateRow preset.label providers
                    Expect.isEmpty effects "opening a form is local"
                    Expect.equal opened.coveredPanels.Length 2 "Config and Providers are covered"

                    match opened.panel.Value.state with
                    | PanelPage.SettingsDetail {
                                                   detail = SettingsDetail.AddProvider value
                                               } -> Expect.equal value preset "correct preset"
                    | other -> failtestf "Expected the provider form, got %O" other

                    let read = DetailForms.read opened.panel.Value
                    Expect.equal (read (ConfigFieldId.Provider ProviderField.Kind)) preset.kind.key "preset dialect"
                    Expect.equal (read (ConfigFieldId.Provider ProviderField.Name)) preset.name "preset name"

                    Expect.equal
                        (read (ConfigFieldId.Provider ProviderField.KeyEnvironment))
                        (defaultArg preset.keyEnvironment "")
                        "preset credential variable"

                    Expect.equal
                        (read (ConfigFieldId.Provider ProviderField.BaseUrl))
                        (defaultArg preset.baseUrl "")
                        "preset endpoint"

                    if preset.kind = ProviderKind.ChatGpt then
                        let auth = ConfigFieldId.Provider ProviderField.AuthFile
                        Expect.equal (read auth) config.defaultChatGptAuthPath "default auth path"

                        let spec =
                            ConfigForms.fieldsFor None read (SettingsDetail.AddProvider preset)
                            |> List.find (fun field -> field.id = auth)

                        Expect.equal spec.input DetailInput.Text "can edit directly in the form"

                    let closed, _ = act ClientAction.Escape opened
                    Expect.equal closed.panel.Value.scope providers.panel.Value.scope "back to Providers"

                    Expect.equal
                        (ClientTestFixture.Config.detailSelection closed.panel.Value)
                        (Some("preset:" + preset.name))
                        "back to the originating preset row"

                    let returned, _ = act ClientAction.Escape closed

                    let settingsList = PanelList.SettingsFields

                    Expect.equal returned.panel.Value.scope config.panel.Value.scope "back to Config"

                    Expect.equal
                        returned.focusOrigin.key
                        (Some(returned.panel.Value.ControlKey(settingsList.terminalKey)))
                        "focus returns to the settings list"

                    Expect.equal
                        (ClientTestFixture.Config.settingsSelection returned.panel.Value)
                        (Some((FormField.SettingsRow SettingsRowId.Providers).key))
                        "Providers stays selected"

            testCase "Config saves notification choices live without restarting the avatar"
            <| fun () ->
                let problem = "Avatar renderer failed"
                let state = configuration None |> act (ClientAction.AvatarNotice problem) |> fst

                let changed, effects =
                    act (ClientAction.StepSetting(FormField.Notifications, 1)) state

                Expect.equal changed.panel.Value.name PanelKind.Settings "step stays in the list"

                match effects with
                | [ ClientEffect.SavePreferences(operation, saved) ] ->
                    Expect.equal saved.notifications NotificationMode.Bell "Desktop steps to Bell"
                    Expect.equal saved.avatar state.preferences.avatar "preserves the Avatar settings"

                    let applied, effects =
                        ClientTransition.update 0L (ClientEvent.PreferencesSaved(operation, Ok saved)) changed

                    Expect.equal applied.preferences saved "the saved mode applies live"
                    Expect.isEmpty effects "the avatar does not need to reload"

                    Expect.isTrue
                        (applied.feedback.conditions
                         |> Map.exists (fun owner condition ->
                             match owner with
                             | FeedbackOwner.Local(_, ClientOperation.Avatar) -> condition.text = problem
                             | _ -> false))
                        "the Avatar error survives the notification preference save"
                | _ -> failtestf "Expected a notification preference save, got %O" effects

            testCase "the shared model picker chooses a named provider and sends it on creation"
            <| fun () ->
                let defaults = SettingsFixtures.defaults

                let gateway =
                    SettingsFixtures.changeProvider
                        defaults.config.providers.Value["openai"]
                        (Some ProviderKind.OpenAiCompat)
                        None
                        (Some(Some "GATEWAY_KEY"))
                        (Some None)
                        None

                let snapshot =
                    { defaults with
                        config =
                            { defaults.config with
                                providers = Some(defaults.config.providers.Value.Add("gateway", gateway))
                            }
                        provider_models = Map.ofList [ "openai", [ "echo" ]; "gateway", [ "gateway-model" ] ]
                    }

                let loaded = ClientState.create (Path.GetTempPath()) "main" |> refresh snapshot

                let picker, _ = act ClientAction.OpenModelSettings loaded

                let selected, effects =
                    act
                        (ClientAction.ModelPicker(ModelPickerAction.ApplyProvider(Some "gateway", "gateway-model")))
                        picker

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.Send(Request.Settings(_,
                                                              SettingsRequest.Update(_,
                                                                                     [ ConfigurationSection.Model(Some model) ]))) ->
                             model.provider = "gateway" && model.model = "gateway-model"
                         | _ -> false))
                    "draft selection saves the global provider and model"

                let provider, model, _ =
                    ClientState.conversationBinding selected (ClientState.conversation selected)

                Expect.equal
                    (provider, model)
                    (Some "gateway", Some "gateway-model")
                    "provider and its model move together"

                let _, effects =
                    ClientDrafts.beginMessage selected.selected "created" "hello" MessageOrigin.Composer selected

                let message =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.Message message) -> Some message
                        | _ -> None)

                Expect.equal
                    (Message.provider message, Message.model message)
                    (Some "gateway", Some "gateway-model")
                    "admission carries the explicit selections"

            testCase "offline Avatar searches local settings and loads Global settings after reconnect"
            <| fun () ->
                let initial = ClientState.create "/project" "main"

                let offline, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline") initial

                let opened, effects =
                    act (ClientAction.OpenAvatarSettings AvatarSettingField.Model) offline

                Expect.equal effects [ ClientEffect.ReloadThemes ] "offline Config only discovers local themes"

                Expect.isNone
                    (tryRenderedList (filter "Avatar display" opened) ignore)
                    "Avatar display requires a model"

                Expect.equal
                    opened.focusOrigin.key
                    (Some(opened.panel.Value.ControlKey(PanelList.SettingsFields.terminalKey)))
                    "Avatar focuses Model in Config"

                let reconnected, effects = ClientTransition.update 0L ClientEvent.Reconnected opened
                let id, request = sent effects
                Expect.equal request (SettingsRequest.Get None) "reconnect loads a writable Global settings snapshot"
                let ready = receiveSettings id SettingsFixtures.defaults reconnected

                Expect.equal
                    (panelSettings ready |> Option.map _.version)
                    (Some SettingsFixtures.defaults.version)
                    "Config receives a live version"

            testCase "project reads settle the requested draft when the host normalizes its directory"
            <| fun () ->
                let directory = TestPaths.absolutePath "/project"

                let workdir =
                    Path.Combine(directory, "sub", "..") + string Path.DirectorySeparatorChar

                let project =
                    {
                        workdir = directory
                        context_window = None
                        provider = "openai"
                        model = "project-model"
                        reasoning_effort = None
                    }

                let waiting, effects =
                    update ClientEvent.LoadConfiguration (ClientState.create workdir "draft")

                let id, request = settingsRequests effects |> List.exactlyOne
                Expect.equal request (SettingsRequest.Get(Some workdir)) "read the draft directory"

                for returned, expected in
                    [
                        project, Ok(Some project)
                        { project with
                            workdir = directory + "-other"
                        },
                        Error()
                    ] do
                    let settings =
                        { SettingsFixtures.defaults with
                            project = Some returned
                        }

                    let settled, effects =
                        update (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings settings))) waiting

                    Expect.equal
                        (ClientState.projectResolution settled workdir)
                        (Some expected)
                        "settle the requested project"

                    Expect.isEmpty (settingsRequests effects) "the completed read needs no retry"

            testCase "credential read failures settle the active draft's project"
            <| fun () ->
                let workdir = TestPaths.absolutePath "/project"

                for context in
                    [
                        RequestContext.CredentialSettingsRead
                        RequestContext.VerifyChatGptProvider "account"
                    ] do
                    let waiting, effects =
                        ClientState.create workdir "draft"
                        |> ClientState.querySettings None context (SettingsRequest.Get(Some workdir))

                    let id, _ = settingsRequests effects |> List.exactlyOne
                    Expect.isTrue (ClientState.readingProjectDefaults waiting workdir) "reuse the credential read"

                    let failed, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request id
                                        code = ProblemCode.Refused
                                        text = "Read failed."
                                    }
                            ))
                            waiting

                    Expect.equal (ClientState.projectResolution failed workdir) (Some(Error())) "remember the failure"
                    Expect.isEmpty (settingsRequests effects) "no duplicate project read after the failure"

            testCase "global settings reads and writes preserve project draft inheritance"
            <| fun () ->
                let workdir = "/project"

                let project =
                    {
                        workdir = workdir
                        context_window = None
                        provider = "openai"
                        model = "project-model"
                        reasoning_effort = Some "high"
                    }

                let globalSettings = SettingsFixtures.defaults

                let pending, read =
                    ClientTransition.update 0L ClientEvent.LoadConfiguration (ClientState.create workdir "draft")

                let configured =
                    receiveSettings
                        (sent read |> fst)
                        { globalSettings with
                            project = Some project
                        }
                        pending

                let checkProject state =
                    Expect.equal (ClientState.projectDefaults state workdir) (Some project) "project is retained"

                    Expect.equal
                        (ClientState.draftDefaults state workdir)
                        (Some project.provider, Some project.model, project.reasoning_effort)
                        "new drafts inherit the project binding"

                for panel in [ PanelKind.Settings; PanelKind.ModelPicker ] do
                    let reading, effects = act (ClientAction.OpenPanel panel) configured
                    let id, request = sent effects
                    Expect.equal request (SettingsRequest.Get None) "panel requests global settings"
                    receiveSettings id globalSettings reading |> checkProject

                let changed, effects =
                    ClientState.querySettings
                        None
                        RequestContext.Default
                        (SettingsRequest.Update(globalSettings.version, [ ConfigurationSection.Shell None ]))
                        configured

                let updated =
                    receiveSettings
                        (sent effects |> fst)
                        { globalSettings with
                            version = "updated"
                        }
                        changed

                checkProject updated

                let reloading, effects = act ClientAction.ReloadSettings updated
                let reloaded = receiveSettings (sent effects |> fst) globalSettings reloading
                checkProject reloaded

                let refreshing, effects =
                    ClientTransition.update 0L ClientEvent.LoadConfiguration reloaded

                let cleared = receiveSettings (sent effects |> fst) globalSettings refreshing

                Expect.isNone (ClientState.projectDefaults cleared workdir) "a fresh project read clears a removed file"

                Expect.equal
                    (ClientState.draftDefaults cleared workdir |> fun (_, model, _) -> model)
                    (Some globalSettings.saved.Value.model)
                    "drafts fall back to the global model"

            testCase "reloading providers retires the resolved project binding and reads the active draft again"
            <| fun () ->
                let workdir = "/project"

                let latest =
                    { SettingsFixtures.defaults with
                        version = "new"
                    }

                let providers = latest.config.providers.Value

                let previous =
                    { latest with
                        version = "old"
                        config =
                            { latest.config with
                                providers = Some(providers.Add("project", providers["openai"]))
                            }
                        project =
                            Some
                                {
                                    workdir = workdir
                                    context_window = None
                                    provider = "project"
                                    model = "old-project-model"
                                    reasoning_effort = None
                                }
                    }

                let pending, read =
                    update ClientEvent.LoadConfiguration (ClientState.create workdir "draft")

                let prior = receiveSettings (sent read |> fst) previous pending
                let reloading, reload = act ClientAction.ReloadSettings prior

                let refreshed, effects =
                    update
                        (ClientEvent.Received(ServerFrame.Reply(sent reload |> fst, HostReply.Settings(latest))))
                        reloading

                Expect.isNone
                    (ClientState.projectDefaults refreshed workdir)
                    "a new global configuration drops the old resolution"

                Expect.notEqual
                    (QueryResponseFixtures.provider refreshed)
                    (Some "project")
                    "the removed provider leaves the draft"

                let refreshId, request = sent effects

                Expect.equal
                    request
                    (SettingsRequest.Get(Some workdir))
                    "the draft is resolved against the new providers"

                let failed, _ =
                    update
                        (ClientEvent.Received(
                            ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request refreshId
                                    code = ProblemCode.Refused
                                    text = "Project provider must name a configured provider."
                                }
                        ))
                        refreshed

                Expect.isNone
                    (QueryResponseFixtures.provider failed)
                    "a refused project read leaves no inherited provider"

                Expect.isFalse (failed.pending.ContainsKey refreshId) "the refusal settles the refresh"

            testCase "settings operations and snapshots cross the wire without JSON state"
            <| fun () ->
                let requests =
                    [
                        SettingsRequest.Get(Some "/project")
                        SettingsRequest.Reload
                        SettingsFixtures.update
                            { SettingsFixtures.defaults with
                                version = "version"
                            }
                            [
                                ConfigurationSection.Model(
                                    Some
                                        { SettingsFixtures.defaults.config.model.Value with
                                            model = "next"
                                            reasoning_summary = None
                                            max_tokens = Some 512L
                                        }
                                )
                            ]
                        SettingsRequest.Capabilities(
                            CapabilityQuery.create
                                {
                                    session_id = Some "session"
                                    profile = None
                                    query = "files"
                                    cursor = Some "cursor"
                                    page_size = 17
                                }
                            |> Result.defaultWith (invalidArg "query")
                        )
                    ]

                for settings in requests do
                    let value = Request.Settings("request", settings)

                    Expect.equal
                        (Protocol.decode 65536 (ClientProtocol.encode value))
                        (Ok value)
                        "request type survives wire encoding"

                let notification =
                    ServerFrame.Reply(
                        "request",
                        HostReply.Settings(
                            { SettingsFixtures.defaults with
                                notices = Some [ "Reload notice" ]
                            }
                        )
                    )

                Expect.equal
                    (ClientProtocol.readFrame 65536 (Protocol.encode notification))
                    (Ok notification)
                    "complete snapshot survives wire encoding"

            testCase "settings decoding rejects omitted and malformed response fields"
            <| fun () ->
                let original = TestJson.text SettingsFixtures.defaults

                let remove parent name =
                    let node = JsonNode.Parse original |> Option.ofObj |> Option.get

                    let target =
                        if parent = "" then
                            node
                        else
                            node[parent] |> Option.ofObj |> Option.get

                    target.AsObject().Remove name |> ignore
                    TestJson.element node

                for name in [ "version"; "config"; "provider_models"; "restart_required" ] do
                    Expect.isError
                        ((TestJson.decode ProtocolCodecs.settingsSnapshot) (remove "" name))
                        (name + " is required")

                for name in [ "provider"; "kind"; "model"; "base_url"; "context_window" ] do
                    Expect.isError
                        ((TestJson.decode ProtocolCodecs.settingsSnapshot) (remove "saved" name))
                        (name + " cannot silently default")

                for invalid in
                    [
                        original.Replace("\"restart_required\":false", "\"restart_required\":null")
                        original.Replace("\"provider_models\":{}", "\"provider_models\":{\"openai\":[42]}")
                        original.Replace("\"version\":", "\"reasoning_free_text\":true,\"version\":")
                        original.Replace("\"version\":", "\"local\":{},\"version\":")
                        original.Replace("\"version\":", "\"extra\":true,\"version\":")
                    ] do
                    Expect.isError
                        ((TestJson.decode ProtocolCodecs.settingsSnapshot) (request invalid))
                        "malformed data fails at the boundary"

            testCase "settings request fields and reply types match their operation"
            <| fun () ->
                for body in
                    [
                        """{"operation":"get","values":{"model":"bad"}}"""
                        """{"operation":"update","expected_version":"v","workdir":"/project","values":{"model":"x"}}"""
                        """{"operation":"update","expected_version":"v","values":{"max_tokens":"100"}}"""
                        """{"operation":"update","expected_version":"v","values":{"model":"x","model":"y"}}"""
                        """{"operation":"update","expected_version":"v","values":{"api_key":"secret"}}"""
                        """{"operation":"capabilities","session_id":"s","page_size":0}"""
                    ] do
                    let wire = "{\"kind\":\"settings\",\"id\":\"r\"," + body.Substring(1)
                    Expect.isError (Protocol.decode 65536 wire) "unsupported fields or value types are refused"

                let get = Request.Settings("r", SettingsRequest.Get None)

                Expect.isFalse
                    (Response.matches
                        get
                        (ServerFrame.Reply("r", HostReply.Capabilities(QueryResponseFixtures.capabilities "s"))))
                    "catalog replies cannot satisfy settings reads"

                let catalog =
                    Request.Settings(
                        "r",
                        SettingsRequest.Capabilities(
                            CapabilityQuery.create
                                {
                                    session_id = Some "s"
                                    profile = None
                                    query = ""
                                    cursor = None
                                    page_size = 30
                                }
                            |> Result.defaultWith (invalidArg "query")
                        )
                    )

                Expect.isFalse
                    (Response.matches catalog (ServerFrame.Reply("r", HostReply.Settings(SettingsFixtures.defaults))))
                    "defaults cannot satisfy catalog reads"

            testCase
                "the footer folder action opens the draft directory directly and restores the composer on cancel and confirm"
            <| fun _ ->
                let initial = ClientState.create (Path.GetTempPath()) "main"

                let opened, effects =
                    act (ClientAction.BrowseSetting(FormField.Session SettingField.Workdir)) initial

                let id =
                    match effects with
                    | [ ClientEffect.ReadPathPicker(id, PathPickerRead.Start(PathPickerKind.Folder, current, workdir)) ] ->
                        Expect.equal
                            current
                            ((ClientState.conversation initial).Workdir(initial.sessions))
                            "picker starts in the draft directory"

                        Expect.equal workdir current "picker uses the same working directory as fallback"
                        id
                    | other -> failtestf "Expected a directory read, got %O" other

                Expect.equal (opened.panel |> Option.map _.name) (Some PanelKind.PathPicker) "picker opens directly"
                Expect.isEmpty opened.coveredPanels "no settings panel is created"
                Expect.equal (ClientState.composerEditor opened).Text "" "the slash command is consumed"

                let cancelled, _ = act ClientAction.Escape opened
                Expect.isNone cancelled.panel "Escape closes the picker"

                Expect.equal cancelled.focusOrigin.region FocusRegion.Composer "Escape restores composer focus"

                let directory = Path.Combine(Path.GetTempPath(), "galatea-cd")

                let applied, effects =
                    ClientTransition.update
                        0L
                        (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected directory)))
                        opened

                Expect.isNone applied.panel "confirmation closes the picker"

                Expect.equal
                    (settingsRequests effects |> List.map snd)
                    [ SettingsRequest.Get(Some directory) ]
                    "the new directory is resolved once"

                Expect.equal applied.focusOrigin.region FocusRegion.Composer "confirmation restores composer focus"

                Expect.equal
                    ((ClientState.conversation applied).Workdir(applied.sessions))
                    directory
                    "confirmation updates the draft directory"

            testCase "accepting the current directory clears its old refusal and closes the picker"
            <| fun () ->
                let workdir = Path.GetTempPath()

                let initial, effects =
                    ClientState.create workdir "main"
                    |> act (ClientAction.BrowseSetting(FormField.Session SettingField.Workdir))

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.ReadPathPicker(id, _) -> Some id
                        | _ -> None)

                let withRefusals =
                    { initial with
                        feedback =
                            initial
                            |> ClientRequests.localFeedback ClientOperation.Binding "Old directory refusal."
                            |> fun feedback -> { initial with feedback = feedback }
                            |> ClientRequests.localFeedback ClientOperation.Copy "Clipboard unavailable."
                    }

                let applied, effects =
                    ClientTransition.update
                        0L
                        (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected workdir)))
                        withRefusals

                Expect.isNone applied.panel "the unchanged directory is accepted"
                Expect.isEmpty (settingsRequests effects) "the directory needs no new read"

            testCase "covered settings panels receive successful and failed reads once"
            <| fun () ->
                for succeeded in [ true; false ] do
                    let opened, effects =
                        act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

                    let id, _ = sent effects
                    let covered = act (ClientAction.OpenPanel PanelKind.Close) opened |> fst

                    let event =
                        if succeeded then
                            ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults))
                        else
                            ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request id
                                    code = ProblemCode.Refused
                                    text = "read failed"
                                }

                    let received =
                        ClientTransition.update 0L (ClientEvent.Received event) covered |> fst

                    let restored = act ClientAction.ClosePanel received |> fst
                    Expect.equal restored.panel.Value.name PanelKind.Settings "return to the owning panel"

                    Expect.isNone
                        (PanelRouter.activeRequest restored restored.panel.Value)
                        "completion clears the saved request"

                    Expect.isFalse (restored.pending.ContainsKey id) "the request is retired"

                    if succeeded then
                        Expect.equal
                            (panelSettings restored)
                            (Some SettingsFixtures.defaults)
                            "saved panel keeps the response"
                    else
                        Expect.equal
                            restored.panel.Value.notice
                            (Some(PanelNotice.Attention "read failed"))
                            "saved panel keeps the failure"

                    let duplicate =
                        ClientTransition.update 0L (ClientEvent.Received event) restored |> fst

                    Expect.equal duplicate.panel restored.panel "duplicate completion cannot change the restored panel"

            testCase "the Settings read settles after a model picker that shares it closes"
            <| fun () ->
                let opened, effects =
                    act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

                let id, request = sent effects
                Expect.equal request (SettingsRequest.Get None) "read global settings"

                let picker, effects = act ClientAction.OpenModelSettings opened
                Expect.isEmpty (settingsRequests effects) "the model picker shares the in-flight read"

                Expect.equal
                    (PanelRouter.activeRequest picker picker.panel.Value)
                    (Some id)
                    "the model picker displays the shared loading state"

                let returned, effects = act ClientAction.ClosePanel picker
                Expect.isEmpty (settingsRequests effects) "returning does not start another read"
                Expect.equal returned.panel.Value.scope opened.panel.Value.scope "the first panel is restored"

                let ready = receiveSettings id SettingsFixtures.defaults returned
                Expect.equal (panelSettings ready) (Some SettingsFixtures.defaults) "the read still applies"
                Expect.isNone (PanelRouter.activeRequest ready ready.panel.Value) "one receipt settles both panels"

                Expect.isEmpty ready.pending "only the shared global read was sent"

            testCase "a reopened Settings page reuses the pending global read"
            <| fun () ->
                let first, effects =
                    act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

                let id, _ = sent effects
                let closed = act ClientAction.ClosePanel first |> fst
                let reopened, effects = act (ClientAction.OpenPanel PanelKind.Settings) closed
                Expect.isEmpty (settingsRequests effects) "a new panel instance uses the same read"
                Expect.notEqual reopened.panel.Value.scope first.panel.Value.scope "the panels have distinct identities"

                let ready = receiveSettings id SettingsFixtures.defaults reopened
                Expect.equal (panelSettings ready) (Some SettingsFixtures.defaults) "the shared reply fills the page"

                let moved = Galatea.Terminal.TextEditor("echo").SetCursor(1)

                let edited =
                    act (ClientAction.UpdatePanel(PanelAction.SetField(FormField.SettingsFilter, moved))) ready
                    |> fst

                let duplicate =
                    receiveSettings
                        id
                        { SettingsFixtures.defaults with
                            version = "obsolete"
                        }
                        edited

                Expect.equal (panelSettings duplicate) (Some SettingsFixtures.defaults) "a retired reply cannot reapply"

                Expect.equal
                    (ClientEditors.pageEditor duplicate.panel.Value (FormField.SettingsFilter) "").Cursor
                    1
                    "a retired reply does not reset the filter"

            testCase "disconnect ends loading on visible and covered pages without losing drafts"
            <| fun () ->
                let first, _ =
                    act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

                let edited =
                    first
                    |> QueryResponseFixtures.configured SettingsFixtures.defaults
                    |> act (ClientAction.Detail(DetailAction.Open(SettingsDetail.Model false)))
                    |> fst
                    |> act (
                        ClientAction.UpdatePanel(
                            PanelAction.SetFieldText(FormField.Detail(ConfigFieldId.Model ModelField.Model), "keep")
                        )
                    )
                    |> fst

                let covered = act (ClientAction.OpenPanel PanelKind.Close) edited |> fst

                let disconnected =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline") covered |> fst

                Expect.isNone
                    (PanelRouter.activeRequest disconnected disconnected.panel.Value)
                    "visible page stops loading"

                Expect.isNone
                    (PanelRouter.activeRequest disconnected (fst disconnected.coveredPanels.Head))
                    "covered page stops loading"

                let returned = act ClientAction.ClosePanel disconnected |> fst

                Expect.equal
                    (ClientState.pageText (FormField.Detail(ConfigFieldId.Model ModelField.Model)) "" returned)
                    "keep"
                    "navigation preserves the unsaved editor"

            testCase "oversized settings replies keep their request correlation"
            <| fun () ->
                let snapshot =
                    { SettingsFixtures.defaults with
                        provider_models = Map.ofList [ "openai", [ String.replicate 1_048_576 "x" ] ]
                    }

                match
                    NotificationLine.encode (ServerFrame.Reply("large-settings", HostReply.Settings(snapshot)))
                    |> fun line -> System.Text.Encoding.UTF8.GetString(line.bytes.Span)
                    |> ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes
                    |> ok
                with
                | ServerFrame.Problem problem ->
                    Expect.equal problem.id (Some "large-settings") "bounded fallback matches the request"
                | _ -> failtest "expected bounded failure"

            testCase "avatar settings validate, serialize saves, and preserve other fields"
            <| fun () ->
                let root =
                    Path.GetFullPath(Path.Combine(Path.GetTempPath(), "galatea-avatar-settings"))

                let modelA = Path.Combine(root, "a.pmx")
                let modelB = Path.Combine(root, "b.pmx")

                let offline, _ =
                    ClientState.create root "main"
                    |> ClientTransition.update 0L (ClientEvent.Disconnected "offline")

                Expect.isNone
                    (CommandRegistry.reason offline (ClientAction.OpenAvatarSettings AvatarSettingField.Model))
                    "Avatar settings command stays available offline"

                let opened, openingEffects =
                    act (ClientAction.OpenAvatarSettings AvatarSettingField.Model) offline

                Expect.equal openingEffects [ ClientEffect.ReloadThemes ] "offline Config only discovers local themes"

                Expect.equal (opened.panel |> Option.map _.name) (Some PanelKind.Settings) "Avatar opens Config"

                Expect.equal
                    opened.focusOrigin.key
                    (Some(opened.panel.Value.ControlKey(PanelList.SettingsFields.terminalKey)))
                    "Avatar focuses its setting in Config"

                let pick field value =
                    SettingsActions.applyPickedPath (FormField.Avatar field) value

                let relativeEdit, relativeEffects =
                    pick AvatarSettingField.Model "relative.pmx" opened

                Expect.isEmpty relativeEffects "relative model path emits no save effect"

                let problem =
                    FeedbackOwner.Local(relativeEdit.selected, ClientOperation.Preferences)

                Expect.equal
                    (relativeEdit.feedback.conditions.TryFind problem |> Option.map _.text)
                    (Some "model: Use an absolute .pmx path.")
                    "model validation reports the reason"

                let saving, saveEffects = pick AvatarSettingField.Model modelA opened

                let saveId, savedPrefs =
                    saveEffects
                    |> List.pick (function
                        | ClientEffect.SavePreferences(id, prefs) -> Some(id, prefs)
                        | _ -> None)

                Expect.equal (savedPrefs.avatar |> Option.map _.Model) (Some modelA) "save payload carries model path"

                Expect.isSome saving.preferencesPending "save is tracked as single-flight pending"

                let blocked, blockedEffects =
                    act (ClientAction.StepSetting(FormField.Avatar AvatarSettingField.Display, 1)) saving

                Expect.isEmpty blockedEffects "concurrent avatar edits wait for the active save"

                Expect.equal
                    blocked.preferences
                    ClientPreferences.defaults
                    "unconfirmed save does not mutate committed prefs"

                let failed, failedEffects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(saveId, Error "disk full")) saving

                Expect.isEmpty failedEffects "failed save emits no ApplyAvatar effect"
                Expect.isNone failed.preferencesPending "failed save releases admission"
                Expect.equal failed.preferences ClientPreferences.defaults "failed save preserves previous preferences"

                Expect.equal
                    failed.panel.Value.notice
                    (Some(PanelNotice.Attention "disk full"))
                    "failed save reports error"

                let retrySaving, retryEffects = pick AvatarSettingField.Model modelA failed

                let retryId, retryPrefs =
                    retryEffects
                    |> List.pick (function
                        | ClientEffect.SavePreferences(id, prefs) -> Some(id, prefs)
                        | _ -> None)

                let enabled, applyEffects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(retryId, Ok retryPrefs)) retrySaving

                Expect.equal enabled.preferences retryPrefs "confirmed save commits preferences"

                Expect.equal
                    applyEffects
                    [ ClientEffect.ApplyAvatar retryPrefs.avatar ]
                    "confirmed save requests live avatar reload"

                let withRunning = enabled

                let applySave state effects =
                    match effects with
                    | [ ClientEffect.SavePreferences(id, prefs) ] ->
                        let next, applied =
                            ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Ok prefs)) state

                        Expect.equal applied [ ClientEffect.ApplyAvatar prefs.avatar ] "saved preferences apply live"
                        next, prefs
                    | _ -> failtestf "Expected an avatar save, got %O" effects

                let withDisplay, displayPrefs =
                    act (ClientAction.StepSetting(FormField.Avatar AvatarSettingField.Display, -1)) withRunning
                    ||> applySave

                Expect.equal
                    displayPrefs.avatar
                    (Some
                        { retryPrefs.avatar.Value with
                            Display = AvatarDisplay.Sixel
                        })
                    "display changes alone"

                let failedRuntime, _ =
                    act (ClientAction.AvatarNotice "Avatar disabled: missing file") withDisplay

                Expect.equal
                    failedRuntime.interaction.avatar
                    withDisplay.interaction.avatar
                    "renderer feedback preserves interaction"

                Expect.equal failedRuntime.preferences displayPrefs "runtime failure keeps saved config editable"

                let _, retry = pick AvatarSettingField.Model modelA failedRuntime

                Expect.equal
                    retry
                    [ ClientEffect.ApplyAvatar displayPrefs.avatar ]
                    "reselecting the model retries the renderer"

                let clearingSaving, clearingEffects = pick AvatarSettingField.Model "" withDisplay

                let clearId, clearPrefs =
                    clearingEffects
                    |> List.pick (function
                        | ClientEffect.SavePreferences(id, prefs) -> Some(id, prefs)
                        | _ -> None)

                Expect.isNone clearPrefs.avatar "clearing model disables avatar"

                let disabled, disableEffects =
                    ClientTransition.update 0L (ClientEvent.PreferencesSaved(clearId, Ok clearPrefs)) clearingSaving

                Expect.isNone disabled.interaction.avatar "disabling clears active avatar state"
                Expect.equal disableEffects [ ClientEffect.ApplyAvatar None ] "disabling requests renderer disposal"

                let _, modelBPrefs = pick AvatarSettingField.Model modelB withDisplay ||> applySave

                Expect.equal
                    modelBPrefs.avatar
                    (Some
                        { displayPrefs.avatar.Value with
                            Model = modelB
                        })
                    "changing the model preserves Display"

            testCase "equivalent avatar edits clear validation feedback without saving"
            <| fun () ->
                let root = Path.GetTempPath()
                let model = Path.Combine(root, "avatar.pmx")

                let options = AvatarSettingFields.defaultsForModel model

                let preferences: ClientPreferences =
                    { ClientPreferences.defaults with
                        avatar = Some options
                    }

                let configured, _ =
                    ClientState.create root "main"
                    |> ClientTransition.update 0L (ClientEvent.PreferencesLoaded(Ok preferences))
                    |> fst
                    |> QueryResponseFixtures.withPmx options
                    |> act (ClientAction.OpenAvatarSettings AvatarSettingField.Model)

                let pickModel =
                    SettingsActions.applyPickedPath (FormField.Avatar AvatarSettingField.Model)

                let invalid, effects = pickModel "relative.pmx" configured
                Expect.isEmpty effects "relative Model is refused"
                let problem = FeedbackOwner.Local(invalid.selected, ClientOperation.Preferences)
                Expect.isTrue (invalid.feedback.conditions.ContainsKey problem) "Model validation reports a problem"

                let corrected, effects = pickModel model invalid
                Expect.isEmpty effects "the equivalent path emits no save or reload"
                Expect.equal corrected.preferences preferences "the committed preferences are unchanged"

                Expect.isFalse
                    (corrected.feedback.conditions.ContainsKey problem)
                    "correcting an unchanged value clears validation"
        ]

let private existingTests = [ unitTests; integrationTests ]

let private classifierConfig =
    testList
        "classifier configuration/unit"
        [
            testCase "shell rules accept scopes for ask and deny only and reject command syntax"
            <| fun () ->
                let parse section rule =
                    Config.parse ($"""{{"permissions":{{"{section}":["{rule}"]}}}}""")

                for section in [ "allow"; "ask"; "deny" ] do
                    Expect.isOk (parse section "shell") "bare shell"

                    for scope in [ "offline"; "network"; "unsandboxed" ] do
                        let result = parse section $"shell({scope})"

                        if section = "allow" then
                            Expect.isError result "no persistent scope allow"
                        else
                            Expect.isOk result "scope rule"

                    for rule in [ "shell(git *)"; "shell()"; "shell(*)" ] do
                        match parse section rule with
                        | Ok _ -> failtest "accepted a command rule"
                        | Error reason ->
                            Expect.stringContains reason "permissions.classifier_allow" "allow guidance"
                            Expect.stringContains reason "permissions.classifier_block" "block guidance"

            testCase "omitted guidance stays empty and configured guidance is trimmed in order"
            <| fun () ->
                let legacy = Config.parse "{}" |> ok
                Expect.equal legacy.permissions.classifier Galatea.Agent.ClassifierPolicy.empty "empty guidance"

                let configured =
                    Config.parse
                        """{"permissions":{"classifier_environment":["  local fixtures  ","first\nsecond"],"classifier_allow":["inspect"],"classifier_block":[" mutate\t"]}}"""
                    |> ok

                Expect.equal
                    configured.permissions.classifier.environment
                    [ "local fixtures"; "first\nsecond" ]
                    "environment order"

                Expect.equal configured.permissions.classifier.allow [ "inspect" ] "allow guidance"
                Expect.equal configured.permissions.classifier.block [ "mutate" ] "block guidance"

            testCase "each guidance list enforces entry count, text validity and UTF-8 byte length"
            <| fun () ->
                let config = (Config.parse "{}" |> ok).document
                let basePermissions = PermissionsDto.empty
                let maxText = String('界', 341) + "x"

                for name, field in
                    [
                        "classifier_environment",
                        fun entries ->
                            { basePermissions with
                                classifier_environment = Some entries
                            }
                        "classifier_allow",
                        fun entries ->
                            { basePermissions with
                                classifier_allow = Some entries
                            }
                        "classifier_block",
                        fun entries ->
                            { basePermissions with
                                classifier_block = Some entries
                            }
                    ] do
                    let validate entries =
                        Config.validate
                            { config with
                                permissions = Some(field entries)
                            }

                    Expect.isOk (validate (List.replicate 64 maxText)) "64 entries of 1024 UTF-8 bytes"

                    for entries, path, reason in
                        [
                            List.replicate 65 "value", "", "at most 64 entries"
                            [ " \t " ], "[0]", "must be non-blank"
                            [ "valid"; "NUL\u0000value" ], "[1]", "no NUL characters"
                            [ String([| char 0xD800 |]) ], "[0]", "valid UTF-8 text"
                            [ maxText + "x" ], "[0]", "at most 1024 UTF-8 bytes"
                        ] do
                        match validate entries with
                        | Ok _ -> failtestf "Accepted invalid %s" name
                        | Error error ->
                            Expect.stringContains error ("$.permissions." + name + path) "path identifies the bad input"
                            Expect.stringContains error reason "validation explains the refusal"

                Expect.isError
                    (Config.parse """{"permissions":{"classifier_environment":["\uD800"]}}""")
                    "wire decoding rejects an unpaired surrogate"
        ]


let private reasoningSummaryConfig =
    testList
        "reasoning summary configuration/unit"
        [
            testCase "old settings wire, config and provider snapshots keep the field absent"
            <| fun () ->
                let config =
                    Config.parse
                        """{"providers":{"p":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"p","model":"m"}}"""
                    |> ok

                let profile = Config.ModelBindings().Snapshot config.model
                Expect.isFalse (profile.Value.Contains "reasoning_summary") "legacy snapshot shape"

                let settings: Galatea.Agent.Settings =
                    {
                        providerProfile = profile
                        workspace = Galatea.Agent.Workspace.Dir("/tmp", WorkspaceAccess.ReadWrite)
                        extraDirs = []
                        profile = None
                        rawPrompt = false
                        model = "m"
                        effort = None
                        tools = Set.empty
                        mode = PermissionMode.Default
                        escalation = EscalationPolicy.Ask
                        instructions = None
                    }

                Expect.isNone ((Config.ModelBindings().Read settings |> ok).Value.reasoningSummary) "no synthetic value"
                let raw = TestJson.text SettingsFixtures.defaults
                Expect.isFalse (raw.Contains "reasoning_summary") "omitted over wire"

            testCase "reasoning summary round-trips and is validated on both bindings and the snapshot"
            <| fun () ->
                let raw =
                    """{"providers":{"p":{"kind":"openai","key_env":"KEY"},"a":{"kind":"anthropic","key_env":"ANTHROPIC_KEY"},"c":{"kind":"openai-compat","key_env":"COMPAT_KEY"}},"model":{"provider":"p","model":"m","reasoning_summary":"detailed"},"classifier_model":{"provider":"a","model":"review","reasoning_summary":"omitted"}}"""

                let config = Config.parse raw |> ok
                Expect.equal config.model.Value.reasoningSummary (Some ReasoningSummary.Detailed) "typed main summary"

                Expect.equal
                    config.classifierModel.Value.reasoningSummary
                    (Some ReasoningSummary.Omitted)
                    "typed classifier summary"

                let profile = Config.ModelBindings().Snapshot config.model

                let settings: Galatea.Agent.Settings =
                    {
                        providerProfile = profile
                        workspace = Galatea.Agent.Workspace.Dir("/tmp", WorkspaceAccess.ReadWrite)
                        extraDirs = []
                        profile = None
                        rawPrompt = false
                        model = "m"
                        effort = None
                        tools = Set.empty
                        mode = PermissionMode.Default
                        escalation = EscalationPolicy.Ask
                        instructions = None
                    }

                Expect.equal (Config.ModelBindings().Read settings |> ok) config.model "snapshot round trip"

                let switched =
                    Config.selectModel Config.offlineWindow config config.model (Some "a") (Some "other") None
                    |> ok
                    |> Option.get

                Expect.isNone switched.reasoningSummary "cross-dialect switch"

                let renamed =
                    Config.selectModel Config.offlineWindow config config.model None (Some "new") None
                    |> ok

                Expect.equal renamed.Value.reasoningSummary (Some ReasoningSummary.Detailed) "model-only change"

                let incompatible =
                    { settings with
                        providerProfile = profile |> Option.map (fun raw -> raw.Replace("detailed", "omitted"))
                    }

                Expect.isError (Config.ModelBindings().Read incompatible) "invalid snapshot"

                let changed =
                    { SettingsFixtures.defaults with
                        config = config.document
                    }

                Expect.equal
                    ((TestJson.decode ProtocolCodecs.settingsSnapshot) (request (TestJson.text changed))
                     |> ok)
                    changed
                    "new wire shape round trip"

                for invalid in
                    [
                        raw.Replace("\"detailed\"", "null")
                        raw.Replace("\"omitted\"", "\"auto\"")
                        raw.Replace("\"provider\":\"p\"", "\"provider\":\"c\"")
                    ] do
                    Expect.isError (Config.parse invalid) "reject null, cross-dialect and compat values"
        ]


open Galatea.App.ClientTestFixture.View

let private presentationTests =
    testList
        "configured model catalog/unit"
        [
            testCase "catalog only exports configured model IDs verbatim"
            <| fun () ->
                let root =
                    Path.Combine(Path.GetTempPath(), "galatea-m1-" + Guid.NewGuid().ToString("N"))

                Directory.CreateDirectory root |> ignore

                try
                    File.WriteAllText(
                        Path.Combine(root, "config.json"),
                        """{"providers":{"official":{"kind":"openai","key_env":"OPENAI_API_KEY"},"gateway":{"kind":"openai-compat","key_env":"GATEWAY_KEY","base_url":"https://example.invalid/v1"},"subscription":{"kind":"chatgpt"}},"model":{"provider":"gateway","model":"Vendor/Keep-MY-ID"},"classifier_model":{"provider":"official","model":"Custom-Review","max_tokens":1024}}"""
                    )

                    let loaded = Config.load root |> Result.defaultWith failtest

                    let settings =
                        ClientSettings.State(root, loaded).Get(None, []) |> Result.defaultWith failtest

                    Expect.equal
                        settings.provider_models
                        (Map.ofList
                            [
                                "official", [ "Custom-Review" ]
                                "gateway", [ "Vendor/Keep-MY-ID" ]
                                "subscription", []
                            ])
                        "no inferred OpenAI or internal catalog slugs"

                    Expect.equal
                        (SettingFields.modelChoicesFor None (Some settings) |> Set.ofList)
                        (set [ "Vendor/Keep-MY-ID"; "Custom-Review" ])
                        "global choices derive from the same explicit bindings"
                finally
                    Directory.Delete(root, true)
        ]


open Galatea.TestSupport
open Galatea.App.ClientTestFixture.Panel

let private panelInteractionTests =
    testList
        "config interaction/unit"
        [
            testCase "Alt+P and Escape return to the Config filter editor"
            <| fun () ->
                let state = initial () |> openPanel PanelKind.Settings
                let filtered = state |> routeFocused "/" |> fst |> typeFocused "mod" |> fst
                let filter = PanelKeys.entry PanelKind.Settings FormField.SettingsFilter

                Expect.equal
                    filtered.focusOrigin.key
                    (Some(filtered.panel.Value.ControlKey(filter)))
                    "slash enters the filter"

                let covered, _ = routeFocused "Alt+P" filtered
                Expect.equal covered.panel.Value.name PanelKind.ModelPicker "global shortcut covers Config"
                let returned, _ = routeFocused "Esc" covered
                Expect.equal returned.panel.Value.scope state.panel.Value.scope "Escape returns to the same Config"

                Expect.equal
                    returned.focusOrigin.key
                    (Some(returned.panel.Value.ControlKey(filter)))
                    "filter regains focus"

                let typed, _ = typeFocused "el" returned

                Expect.equal
                    (ClientState.pageText FormField.SettingsFilter "" typed)
                    "model"
                    "typing appends in the editor"

                let list = typed |> routeFocused "Down" |> fst
                let picker, _ = routeFocused "Enter" list

                Expect.equal picker.panel.Value.name PanelKind.ModelPicker "the filtered Model row opens its subpage"

                let returned, _ = routeFocused "Esc" picker

                Expect.equal
                    returned.focusOrigin.key
                    (Some(returned.panel.Value.ControlKey(PanelList.SettingsFields.terminalKey)))
                    "the subpage returns to the current tab's list"
            testCase "scrolled Config clicks resolve the exact visible row and action"
            <| fun () ->
                let key = PanelList.SettingsFields

                let field = FormField.Session SettingField.ReasoningEffort

                let state =
                    initial ()
                    |> openPanel PanelKind.Settings
                    |> QueryResponseFixtures.configured SettingsFixtures.defaults
                    |> fun state ->
                        let session = state.sessions.detail "root" |> Option.get

                        let session =
                            { session with
                                binding =
                                    { session.binding with
                                        provider = Some "openai"
                                        model = "gpt-5.4"
                                    }
                            }

                        { state with
                            sessions = state.sessions.observe DetailSource.Read session
                        }

                let select field =
                    ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.SelectRow field)

                let state = apply (select field.key) state

                let terminal = state.interaction.terminal

                let state =
                    { state with
                        interaction =
                            { state.interaction with
                                terminal =
                                    { terminal with
                                        View = terminal.View.WithScroll(state.panel.Value.listViewKey key, 1)
                                    }
                            }
                    }

                let actions = ResizeArray<ClientAction>()
                let screen, tree = frame 110 24 actions.Add state
                let list = find key.terminalKey tree

                match list.Element.Node with
                | ListBox spec ->
                    let view = UiPrepare.update state.interaction.terminal.View tree
                    let offset = view.ListIndexAt(list.Element.Key, spec, 0)
                    Expect.isGreaterThan offset 0 "the displayed list is scrolled"

                    let indexOf (label: string) =
                        spec.Items
                        |> Seq.findIndex (fun row -> row.TrimStart().StartsWith(label, StringComparison.Ordinal))

                    let index = indexOf "Reasoning effort"
                    let row = spec.Items[index]
                    let start, _, _ = List.exactlyOne spec.StyledRanges[index]
                    let previous = list.Bounds.X + 2 + TextWidth.measure (row.Substring(0, start))
                    let following = list.Bounds.X + 2 + TextWidth.measure row - 1
                    let tools = FormField.Session SettingField.Tools
                    let instructions = FormField.SettingsRow SettingsRowId.SessionInstructions

                    for label, index, column, expected in
                        [
                            "Reasoning effort",
                            index,
                            previous,
                            [ select field.key; ClientAction.StepSetting(field, -1) ]
                            "Reasoning effort",
                            index,
                            previous + 2,
                            [ select field.key; select field.key; ClientAction.OpenSettingChoice field ]
                            "Reasoning effort",
                            index,
                            following,
                            [ select field.key; ClientAction.StepSetting(field, 1) ]
                            "Allowed tools",
                            indexOf "Allowed tools",
                            list.Bounds.X + 2,
                            [ select tools.key; select tools.key; ClientAction.BrowseTools ]
                            "Instructions", indexOf "Instructions", list.Bounds.X + 2, [ select instructions.key ]
                        ] do
                        let y = list.Bounds.Y + index - offset
                        let clip = list.Clip
                        Expect.isTrue (clip.Contains(column, y)) "the click falls inside the visible list"
                        Expect.stringContains (screen.Split('\n')[y]) label "the clicked row is on screen"
                        actions.Clear()
                        Expect.equal (clickAt column y tree state) list.Element.Key "the Config list owns the hit"

                        Expect.equal
                            (actions |> Seq.collect actionsOnly |> List.ofSeq)
                            expected
                            "the displayed hit zone dispatches exactly the expected actions"
                | _ -> failtest "Settings renders the choice list"
            testCase "Config detail choice arrows stay clickable at twenty columns"
            <| fun () ->
                let state =
                    initial ()
                    |> openPanel PanelKind.Settings
                    |> QueryResponseFixtures.configured SettingsFixtures.defaults
                    |> apply (ClientAction.Detail(DetailAction.Open(SettingsDetail.Provider None)))

                let field = ConfigFieldId.Provider ProviderField.Kind
                let _, tree = frame 20 40 ignore state

                for direction in [ -1; 1 ] do
                    let key =
                        inPanel
                            PanelKind.SettingsDetail
                            (("detail:choice:" + field.key + (if direction < 0 then ":previous" else ":next")))

                    let arrow = find key tree
                    Expect.equal arrow.Clip.Width 3 "the full arrow remains visible"

                    match clickActions 20 key state with
                    | [ ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.Detail actual, _)) ] ->
                        Expect.equal actual field "the arrow cycles the provider kind"
                    | actions -> failtestf "Expected an arrow action, got %O" actions
        ]


let tests =
    testList
        "client settings"
        (existingTests
         @ [
             classifierConfig
             reasoningSummaryConfig
             presentationTests
             panelInteractionTests
         ])
