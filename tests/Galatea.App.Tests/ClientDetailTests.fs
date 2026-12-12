module Galatea.App.ClientDetailTests

open Galatea.Core
open System
open System.IO
open Expecto
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.Tui
open Galatea.App.ClientTestFixture
open System.Collections.Generic
open System.Text.Json.Nodes
open Galatea.Terminal

let private detail action = act (ClientAction.Detail action)

let private openDetail target =
    detail (DetailAction.Open target) >> fst

let private collectionList = PanelList.ConfigCollection

let private selectRow row (state: ClientSnapshot) =
    apply (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.SelectRow row)) state

let private field key value =
    apply (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.Detail key, value)))

let private fields values state =
    (state, values) ||> List.fold (fun next (key, value) -> field key value next)

let private sent effects =
    effects
    |> List.choose (function
        | ClientEffect.Send request -> Some request
        | _ -> None)

let private settingsUpdate effects =
    match sent effects with
    | [ Request.Settings(id, SettingsRequest.Update(version, sections)) ] -> id, version, sections
    | actual -> failtestf "Expected one settings update, got %O" actual

let private snapshotWith patch source =
    let config =
        (source.config, patch)
        ||> List.fold (fun config ->
            function
            | ConfigurationSection.Providers value -> { config with providers = value }
            | ConfigurationSection.Model value -> { config with model = value }
            | ConfigurationSection.ClassifierModel value -> { config with classifier_model = value }
            | ConfigurationSection.Permissions value -> { config with permissions = value }
            | ConfigurationSection.Shell value -> { config with shell = value }
            | ConfigurationSection.Mcp value -> { config with mcp = value }
            | ConfigurationSection.Hooks value -> { config with hooks = value })

    { source with
        config = config
        version = source.version + "-saved"
    }

let private config snapshot =
    ClientState.create "/work" "draft"
    |> act (ClientAction.OpenPanel PanelKind.Settings)
    |> fun (opened, effects) ->
        let id = sent effects |> List.exactlyOne |> Request.id
        receive (ServerFrame.Reply(id, HostReply.Settings snapshot)) opened |> fst

let private save state =
    let saving, effects = detail DetailAction.Save state
    saving, settingsUpdate effects

let private refuse id code reason state =
    receive
        (ServerFrame.Problem
            {
                owner = ProblemOwner.Request id
                code = code
                text = reason
            })
        state
    |> fst

let private example = SettingsFixtures.defaults

let private session id parent root state =
    { QueryResponseFixtures.snapshot id with
        instance = "instance"
        title = Some id
        parent = parent
        root = root
        profile = Some "reviewer"
        workspace = WorkspaceSnapshot.Dir("/work", WorkspaceAccess.ReadWrite)
        state = state
        binding.provider = Some "openai"
        binding.model = "echo"
        binding.permission_mode = PermissionMode.Default
        context.window_tokens = 4096L
    }

let private listed snapshot =
    {
        snapshot = SessionSummary.ofDetail snapshot
        activity = ""
        priority = 0L
        last_activity = 0L
    }

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "saving a provider under the Model Picker returns to the refreshed collection"
                <| fun () ->
                    let providers =
                        config example
                        |> openDetail (SettingsDetail.Collection SettingsCollection.Providers)
                        |> selectRow "provider:openai"

                    let editing =
                        providers
                        |> openDetail (SettingsDetail.Provider(Some "openai"))
                        |> field (ConfigFieldId.Provider ProviderField.Name) "primary"

                    let saving, (id, _, patch) = save editing
                    let renamed = snapshotWith patch example
                    let picker = apply ClientAction.OpenModelSettings saving
                    Expect.equal picker.panel.Value.name PanelKind.ModelPicker "the shortcut covers the saving form"
                    let updated, _ = receive (ServerFrame.Reply(id, HostReply.Settings(renamed))) picker
                    Expect.equal updated.panel.Value.scope picker.panel.Value.scope "the picker stays open"
                    let returned = apply ClientAction.Escape updated
                    let collection = returned.panel.Value
                    Expect.equal collection.scope providers.panel.Value.scope "Escape returns to the same collection"

                    Expect.equal
                        collection.state
                        (PanelPage.SettingsDetail(
                            ConfigDetailModel
                                .Create(SettingsDetail.Collection SettingsCollection.Providers, None)
                                .Select
                                "provider:primary"
                        ))
                        "the collection displays the saved version"

                    Expect.equal
                        (ClientTestFixture.Config.detailSelection collection)
                        (Some "provider:primary")
                        "saved row selected"

                    Expect.equal
                        returned.focusOrigin.key
                        (Some(returned.panel.Value.ControlKey(collectionList.terminalKey)))
                        "focus returns to the collection list"
                testCase "adding a compatible provider requires a Base URL before sending settings"
                <| fun () ->
                    let add preset =
                        config SettingsFixtures.unconfigured
                        |> openDetail (SettingsDetail.Collection SettingsCollection.Providers)
                        |> openDetail (SettingsDetail.AddProvider preset)

                    for preset in [ ProviderPresets.gemini; ProviderPresets.compatible ] do
                        let adding =
                            add preset
                            |> field
                                (ConfigFieldId.Provider ProviderField.KeyEnvironment)
                                (defaultArg preset.keyEnvironment "TEAM_KEY")
                            |> field (ConfigFieldId.Provider ProviderField.BaseUrl) ""

                        let refused, effects = detail DetailAction.Save adding
                        Expect.isEmpty (sent effects) "no settings write can send the key to a fallback endpoint"

                        Expect.equal
                            refused.panel.Value.notice
                            (Some(PanelNotice.Attention "Enter the Base URL for this compatible provider."))
                            "inline refusal"

                    for preset in [ ProviderPresets.anthropic; ProviderPresets.openAi ] do
                        let _, (_, _, patch) = save (add preset)
                        let saved = snapshotWith patch SettingsFixtures.unconfigured

                        Expect.isNone
                            saved.config.providers.Value[preset.name].base_url
                            "native endpoint remains implicit"

                testCase "provider form rejects two API key sources and round-trips a file reference"
                <| fun () ->
                    Fixtures.withDirectorySync "galatea-key-form-" (fun directory ->
                        let path =
                            ApiKeyStore.write directory "openai" "fixture-form-secret"
                            |> Fixtures.requireOk "key"

                        let keyEnv = ConfigFieldId.Provider ProviderField.KeyEnvironment
                        let keyFile = ConfigFieldId.Provider ProviderField.KeyFile
                        let initial = TestJson.text example.config
                        File.WriteAllText(Config.configurationPath directory, initial)

                        let host =
                            ClientSettings.State(directory, Config.parse initial |> Fixtures.requireOk "config")

                        let snapshot = host.Get(None, []) |> Fixtures.requireOk "settings"

                        let openProvider =
                            openDetail (SettingsDetail.Collection SettingsCollection.Providers)
                            >> openDetail (SettingsDetail.Provider(Some "openai"))

                        let conflicting = config snapshot |> openProvider |> field keyFile path
                        let refused, effects = detail DetailAction.Save conflicting
                        Expect.isEmpty (sent effects) "conflicting credentials are rejected before sending"
                        Expect.isSome refused.panel.Value.notice "the form shows an inline refusal"

                        let saving, (id, version, patch) = refused |> field keyEnv "" |> save
                        let updated = host.Update(version, patch, []) |> Fixtures.requireOk "save"

                        let returned, _ =
                            receive (ServerFrame.Reply(id, HostReply.Settings(updated))) saving

                        let reopened = openDetail (SettingsDetail.Provider(Some "openai")) returned
                        Expect.equal (DetailForms.read reopened.panel.Value keyFile) path "reopened file path"
                        Expect.equal (DetailForms.read reopened.panel.Value keyEnv) "" "environment field stays empty"

                        Expect.equal
                            (updated.saved |> Option.bind _.key_file)
                            (Some path)
                            "host saved the file reference")

                testCase "provider CRUD updates both model references in the same versioned write"
                <| fun () ->
                    let snapshot =
                        { example with
                            config =
                                { example.config with
                                    classifier_model = example.config.model
                                }
                        }

                    let providers =
                        config snapshot
                        |> openDetail (SettingsDetail.Collection SettingsCollection.Providers)

                    let editing =
                        providers
                        |> openDetail (SettingsDetail.Provider(Some "openai"))
                        |> field (ConfigFieldId.Provider ProviderField.Name) "primary"

                    let saving, (id, version, patch) = save editing
                    Expect.equal version snapshot.version "uses the version at open"
                    let renamed = snapshotWith patch snapshot

                    Expect.equal
                        (renamed.config.providers.Value |> Map.keys |> Seq.toList)
                        [ "primary" ]
                        "provider renamed"

                    Expect.equal renamed.config.model.Value.provider "primary" "default follows rename"
                    Expect.equal renamed.config.classifier_model.Value.provider "primary" "classifier follows rename"

                    let refused = refuse id ProblemCode.Refused "The configuration changed." saving
                    Expect.equal refused.panel.Value.scope editing.panel.Value.scope "host refusal keeps editing page"

                    Expect.equal
                        (DetailForms.read refused.panel.Value (ConfigFieldId.Provider ProviderField.Name))
                        "primary"
                        "host refusal keeps edited fields"

                    Expect.equal
                        refused.panel.Value.notice
                        (Some(PanelNotice.Attention "The configuration changed."))
                        "host error is inline"

                    let updated, _ = receive (ServerFrame.Reply(id, HostReply.Settings(renamed))) saving

                    Expect.equal
                        updated.panel.Value.scope
                        providers.panel.Value.scope
                        "successful save returns to provider list"

                    let adding =
                        updated
                        |> openDetail (SettingsDetail.AddProvider ProviderPresets.chatGpt)
                        |> fields
                            [
                                (ConfigFieldId.Provider ProviderField.Name), "subscriber"
                                (ConfigFieldId.Provider ProviderField.Kind), "chatgpt"
                                (ConfigFieldId.Provider ProviderField.KeyEnvironment), "DISCARDED"
                                (ConfigFieldId.Provider ProviderField.AuthFile), "/work/auth.json"
                            ]

                    let saving, (id, _, patch) = save adding
                    let added = snapshotWith patch renamed
                    Expect.hasLength (Map.toList added.config.providers.Value) 2 "both named providers are retained"

                    Expect.equal
                        added.config.providers.Value["subscriber"]
                        (ProviderDto.ChatGpt(Some "/work/auth.json"))
                        "ChatGPT saves only its own credentials fields"

                    let updated, _ = receive (ServerFrame.Reply(id, HostReply.Settings(added))) saving

                    let saving, effects =
                        updated
                        |> openDetail (SettingsDetail.Provider(Some "primary"))
                        |> detail (DetailAction.RemoveProvider "primary")

                    let id, version, patch = settingsUpdate effects
                    Expect.equal version added.version "collection picks up the new version"

                    Expect.equal
                        patch
                        [
                            ConfigurationSection.Providers(
                                Some(Map.filter (fun key _ -> key = "subscriber") added.config.providers.Value)
                            )
                            ConfigurationSection.Model None
                            ConfigurationSection.ClassifierModel None
                        ]
                        "removal clears both references atomically"

                    let deleted = snapshotWith patch added

                    let returned, _ =
                        receive (ServerFrame.Reply(id, HostReply.Settings(deleted))) saving

                    Expect.equal
                        returned.panel.Value.state
                        (PanelPage.SettingsDetail(
                            ConfigDetailModel
                                .Create(SettingsDetail.Collection SettingsCollection.Providers, None)
                                .Select
                                "provider:primary"
                        ))
                        "delete returns to the refreshed provider list"

                testCase "default and classifier forms validate limits and clear independently"
                <| fun () ->
                    for classifier in [ false; true ] do
                        let section =
                            if classifier then
                                ConfigurationSection.ClassifierModel
                            else
                                ConfigurationSection.Model

                        let editing =
                            config example
                            |> openDetail (SettingsDetail.Model classifier)
                            |> fields
                                [
                                    (ConfigFieldId.Model ModelField.Provider), "openai"
                                    (ConfigFieldId.Model ModelField.Model), "review"
                                    (ConfigFieldId.Model ModelField.ReasoningEffort), "high"
                                    (ConfigFieldId.Model ModelField.ContextWindow), "4096"
                                    (ConfigFieldId.Model ModelField.MaxTokens), "4096"
                                ]

                        let invalid, effects = detail DetailAction.Save editing
                        Expect.isEmpty effects "invalid context sends no request"
                        Expect.isSome invalid.panel.Value.notice "validation is inline"

                        let _, (_, _, patch) =
                            invalid |> field (ConfigFieldId.Model ModelField.MaxTokens) "1024" |> save

                        Expect.equal
                            patch
                            [
                                section (
                                    Some
                                        {
                                            provider = "openai"
                                            model = "review"
                                            reasoning_effort = Some "high"
                                            context_window = Some 4096L
                                            reasoning_summary = None
                                            max_tokens = Some 1024L
                                        }
                                )
                            ]
                            "complete model"

                        let _, effects = detail DetailAction.ClearModel editing
                        let _, _, clear = settingsUpdate effects
                        Expect.equal clear [ section None ] "clear only selected model"

                        for window, tokens, expectedWindow, expectedTokens in
                            [ "", "200000", None, Some 200_000L; "4096", "", Some 4096L, None ] do
                            let _, (_, _, patch) =
                                editing
                                |> fields
                                    [
                                        (ConfigFieldId.Model ModelField.ContextWindow), window
                                        (ConfigFieldId.Model ModelField.MaxTokens), tokens
                                    ]
                                |> save

                            Expect.equal
                                patch
                                [
                                    section (
                                        Some
                                            {
                                                provider = "openai"
                                                model = "review"
                                                reasoning_effort = Some "high"
                                                context_window = expectedWindow
                                                reasoning_summary = None
                                                max_tokens = expectedTokens
                                            }
                                    )
                                ]
                                "an omitted limit is resolved against the host model catalog"

                testCase "reasoning summary follows the selected dialect and round-trips both model forms"
                <| fun () ->
                    let providers =
                        [
                            "openai",
                            SettingsFixtures.provider ProviderKind.OpenAi None (Some "OPENAI_API_KEY") None None
                            "chatgpt", ProviderDto.ChatGpt None
                            "anthropic",
                            SettingsFixtures.provider ProviderKind.Anthropic None (Some "ANTHROPIC_API_KEY") None None
                        ]
                        |> Map.ofList

                    let summary = ConfigFieldId.Model ModelField.ReasoningSummary
                    let provider = ConfigFieldId.Model ModelField.Provider

                    for classifier in [ false; true ] do
                        let section = ConfigForms.modelSection classifier
                        let selected = example.config.model.Value

                        let snapshot =
                            snapshotWith
                                [
                                    ConfigurationSection.Providers(Some providers)
                                    section (
                                        Some
                                            { selected with
                                                reasoning_summary = Some ReasoningSummary.Detailed
                                            }
                                    )
                                ]
                                example

                        let target = SettingsDetail.Model classifier
                        let form = config snapshot |> openDetail target

                        let read (state: ClientSnapshot) =
                            DetailForms.read state.panel.Value summary

                        Expect.equal (read form) "detailed" "seed from saved settings"

                        let compatible = field provider "chatgpt" form
                        Expect.equal (read compatible) "detailed" "compatible dialect retains summary"
                        let changed = field provider "anthropic" compatible
                        Expect.equal (read changed) "" "incompatible dialect clears summary in place"
                        let edited = field summary "omitted" changed
                        let _, (_, _, patch) = save edited
                        let updated = snapshotWith patch snapshot
                        Expect.equal (config updated |> openDetail target |> read) "omitted" "reopened after save"

                        let _, (_, _, cleared) = field summary "" edited |> save

                        Expect.equal
                            (snapshotWith cleared snapshot |> config |> openDetail target |> read)
                            ""
                            "default clears optional field"

                testCase "permissions and shell preserve other settings and submit line lists"
                <| fun () ->
                    let initial =
                        { PermissionsDto.empty with
                            mode = Some PermissionMode.Default
                            escalation = Some EscalationPolicy.Ask
                            allow_unsandboxed = Some false
                            deny = Some [ "shell(unsandboxed)" ]
                            classifier_block = Some [ "retain this\nas one item" ]
                        }

                    let snapshot =
                        { example with
                            config =
                                { example.config with
                                    permissions = Some initial
                                }
                        }

                    let settings = config snapshot

                    let unsandboxed = FormField.SettingsRow SettingsRowId.AllowUnsandboxed
                    let _, effects = act (ClientAction.StepSetting(unsandboxed, 1)) settings
                    let _, _, patch = settingsUpdate effects

                    Expect.equal
                        patch
                        [
                            ConfigurationSection.Permissions(
                                Some
                                    { initial with
                                        allow_unsandboxed = Some true
                                    }
                            )
                        ]
                        "changing unsandboxed access preserves mode and rules"

                    for group in [ RuleGroup.Allow; RuleGroup.Ask; RuleGroup.Deny ] do
                        let _, (_, _, patch) =
                            settings
                            |> openDetail SettingsDetail.Rules
                            |> field (ConfigFieldId.Rules group) "read(/work/*)\r\n\r\nread(src/**)"
                            |> save

                        let entries = Some [ "read(/work/*)"; "read(src/**)" ]

                        let expected =
                            match group with
                            | RuleGroup.Allow -> { initial with allow = entries }
                            | RuleGroup.Ask -> { initial with ask = entries }
                            | RuleGroup.Deny -> { initial with deny = entries }

                        Expect.equal patch [ ConfigurationSection.Permissions(Some expected) ] "writes one rules group"

                    let _, (_, _, patch) =
                        settings
                        |> openDetail SettingsDetail.Shell
                        |> field ConfigFieldId.ShellPassEnv "ONE\nTWO"
                        |> save

                    Expect.equal
                        patch
                        [ ConfigurationSection.Shell(Some { pass_env = Some [ "ONE"; "TWO" ] }) ]
                        "writes shell whitelist"

                testCase "classifier guidance form validates and round-trips all three versioned fields"
                <| fun () ->
                    Fixtures.withDirectorySync "galatea-classifier-form-" (fun directory ->
                        let raw =
                            """{"permissions":{"allow_unsandboxed":false,"allow":["read"],"classifier_environment":["first\nsecond\u0085third\u2028fourth"],"classifier_allow":["old allow"],"classifier_block":["old block"]}}"""

                        File.WriteAllText(Config.configurationPath directory, raw)

                        let host =
                            ClientSettings.State(directory, Config.parse raw |> Fixtures.requireOk "config")

                        let snapshot = host.Get(None, []) |> Fixtures.requireOk "settings"
                        let openRules = openDetail SettingsDetail.Rules
                        let environment = ConfigFieldId.Classifier ClassifierField.Environment
                        let allow = ConfigFieldId.Classifier ClassifierField.Allow
                        let block = ConfigFieldId.Classifier ClassifierField.Block
                        let read id (state: ClientSnapshot) = DetailForms.read state.panel.Value id
                        let settings = config snapshot

                        let permissionRow =
                            (ClientTestFixture.Config.list settings).Items
                            |> Seq.find (fun row -> row.StartsWith("Permission rules", StringComparison.Ordinal))

                        Expect.stringContains permissionRow "Rules 1 · Classifier 3" "counts all three guidance fields"

                        let form = openRules settings
                        let retained = "first\nsecond\u0085third\u2028fourth"
                        let escaped = JsonCodec.encodeToString JsonCodec.string retained

                        Expect.equal (read environment form) escaped "loads multiline environment as one quoted line"
                        Expect.equal (read allow form) "old allow" "loads allow guidance"
                        Expect.equal (read block form) "old block" "loads block guidance"

                        let invalid = String('界', 342)
                        let changed = form |> field allow invalid |> field block "    "
                        let refused, effects = detail DetailAction.Save changed
                        Expect.isEmpty (sent effects) "an invalid list does not send a write"
                        Expect.equal (read allow refused) invalid "invalid input stays editable"
                        Expect.equal (read block refused) "    " "other pending input is retained"

                        let saving, (id, version, patch) =
                            refused |> field allow "  one \r\n\r\n two  " |> save

                        Expect.equal version snapshot.version "uses the form's version"
                        let updated = host.Update(version, patch, []) |> Fixtures.requireOk "save"
                        let permissions = updated.config.permissions.Value

                        Expect.equal
                            permissions.classifier_environment
                            (Some [ retained ])
                            "untouched multiline item retains its boundary"

                        Expect.equal permissions.classifier_allow (Some [ "one"; "two" ]) "one trimmed entry per line"
                        Expect.equal permissions.classifier_block (Some []) "clearing an existing list persists"
                        Expect.equal permissions.allow_unsandboxed (Some false) "unsandboxed setting survives"
                        Expect.equal permissions.allow (Some [ "read" ]) "ordinary allow rules survive"

                        let returned, _ = receive (ServerFrame.Reply(id, HostReply.Settings updated)) saving
                        let reopened = openRules returned
                        Expect.equal (read allow reopened) "one\ntwo" "saved guidance is seeded when reopened"
                        Expect.equal (read block reopened) "" "cleared guidance is seeded when reopened"

                        let literal = "\"staging\" deploys"
                        let added = read environment reopened + "\nnew first\n" + literal + "\nnew second"
                        let _, (_, version, patch) = reopened |> field environment added |> save

                        let updated = host.Update(version, patch, []) |> Fixtures.requireOk "save again"

                        Expect.equal
                            updated.config.permissions.Value.classifier_environment
                            (Some [ retained; "new first"; literal; "new second" ])
                            "decodes the JSON string and keeps ordinary text with quotes as typed"

                        host.AllowAlways [ "read(src/**)" ] |> Fixtures.requireOk "always allow"
                        let saved = host.Get(None, []) |> Fixtures.requireOk "reload saved guidance"

                        Expect.equal
                            saved.config.permissions.Value.classifier_allow
                            (Some [ "one"; "two" ])
                            "always allow preserves classifier guidance")

                testCase "MCP forms encode only the selected transport and authentication"
                <| fun () ->
                    let collection =
                        config example |> openDetail (SettingsDetail.Collection SettingsCollection.Mcp)

                    let stdio =
                        collection
                        |> openDetail (SettingsDetail.Mount None)
                        |> fields
                            [
                                (ConfigFieldId.Mount MountField.Prefix), "local"
                                (ConfigFieldId.Mount MountField.ReadOnly), "true"
                                (ConfigFieldId.Mount MountField.Command), "/work/server"
                                (ConfigFieldId.Mount MountField.Arguments), "--flag\n\"\"\n\"two\\nlines\""
                                (ConfigFieldId.Mount MountField.Environment), "SERVER_KEY"
                                (ConfigFieldId.Mount MountField.Url), "https://ignored.test"
                            ]

                    let saving, (id, _, patch) = save stdio
                    let snapshot = snapshotWith patch example
                    let mount = List.exactlyOne snapshot.config.mcp.Value
                    Expect.equal mount.read_only (Some true) "explicit read-only trust"
                    Expect.equal mount.command (Some "/work/server") "stdio command"
                    Expect.equal mount.args (Some [ "--flag"; ""; "two\nlines" ]) "argument lines round trip exactly"
                    Expect.equal mount.env (Some [ "SERVER_KEY" ]) "stdio environment whitelist"
                    Expect.isNone mount.url "stdio omits URL"
                    Expect.isNone mount.auth "stdio omits auth"

                    let collection, _ =
                        receive
                            (ServerFrame.Reply(
                                id,
                                HostReply.Settings(
                                    { snapshot with
                                        restart_required = true
                                    }
                                )
                            ))
                            saving

                    for kind, auth in
                        [
                            "none", None
                            "env", Some(CredentialSource.Environment "TOKEN")
                            "file", Some(CredentialSource.File "/work/token")
                        ] do
                        let _, (_, _, patch) =
                            collection
                            |> openDetail (SettingsDetail.Mount(Some 0))
                            |> fields
                                [
                                    (ConfigFieldId.Mount MountField.Transport), "http"
                                    (ConfigFieldId.Mount MountField.Url), "https://example.test/mcp"
                                    (ConfigFieldId.Mount MountField.Auth), kind
                                    (ConfigFieldId.Mount MountField.AuthEnvironment), "TOKEN"
                                    (ConfigFieldId.Mount MountField.TokenFile), "/work/token"
                                    (ConfigFieldId.Mount MountField.Required), "true"
                                ]
                            |> save

                        let mount = (snapshotWith patch snapshot).config.mcp.Value |> List.exactlyOne

                        Expect.equal
                            mount
                            (McpMountDto.Http("local", Some true, Some true, "https://example.test/mcp", auth, None))
                            "HTTP sends one authentication shape and no stdio fields"

                    let saving, effects =
                        collection
                        |> openDetail (SettingsDetail.Mount(Some 0))
                        |> detail (DetailAction.RemoveMount 0)

                    let id, _, patch = settingsUpdate effects

                    Expect.equal
                        patch
                        [ ConfigurationSection.Mcp(Some []) ]
                        "removing the last mount clears the collection"

                    let cleared = snapshotWith patch snapshot

                    let returned, _ =
                        receive (ServerFrame.Reply(id, HostReply.Settings(cleared))) saving

                    Expect.equal
                        returned.panel.Value.state
                        (PanelPage.SettingsDetail(
                            ConfigDetailModel.Create(SettingsDetail.Collection SettingsCollection.Mcp, None).Select
                                "add"
                        ))
                        "delete returns to the refreshed mount list"

                testCase "MCP forms display and preserve configured custom headers"
                <| fun () ->
                    let headers =
                        Some
                            [
                                {
                                    name = "X-First"
                                    value = McpHeaderValueDto.Value "sensitive literal"
                                }
                                {
                                    name = "X-Second"
                                    value = McpHeaderValueDto.File "/work/header"
                                }
                            ]

                    let mount =
                        McpMountDto.Http("remote", Some false, Some true, "https://example.test/mcp", None, headers)

                    let state =
                        snapshotWith [ ConfigurationSection.Mcp(Some [ mount ]) ] example
                        |> config
                        |> openDetail (SettingsDetail.Collection SettingsCollection.Mcp)
                        |> openDetail (SettingsDetail.Mount(Some 0))

                    let screen, _ = frame 100 26 ignore state
                    Expect.stringContains screen "Custom headers (2)" "header count is visible"
                    Expect.isFalse (screen.Contains("sensitive literal", StringComparison.Ordinal)) "literal is hidden"

                    let _, (_, _, patch) =
                        state |> field (ConfigFieldId.Mount MountField.Required) "true" |> save

                    let expected =
                        McpMountDto.Http("remote", Some true, Some true, "https://example.test/mcp", None, headers)

                    Expect.equal patch [ ConfigurationSection.Mcp(Some [ expected ]) ] "saving keeps the full settings"

                testCase "deleting the last of two MCP mounts selects the previous mount"
                <| fun () ->
                    let mount = McpMountDto.Stdio("first", None, None, "/work/server", None, None)

                    let snapshot =
                        snapshotWith
                            [
                                ConfigurationSection.Mcp(
                                    Some [ mount; McpMountDto.Stdio("last", None, None, "/work/server", None, None) ]
                                )
                            ]
                            example

                    let saving, effects =
                        config snapshot
                        |> openDetail (SettingsDetail.Collection SettingsCollection.Mcp)
                        |> selectRow "1"
                        |> openDetail (SettingsDetail.Mount(Some 1))
                        |> detail (DetailAction.RemoveMount 1)

                    let id, _, patch = settingsUpdate effects
                    let saved = snapshotWith patch snapshot
                    Expect.equal saved.config.mcp (Some [ mount ]) "the first mount survives"
                    let returned, _ = receive (ServerFrame.Reply(id, HostReply.Settings(saved))) saving

                    Expect.equal
                        (ClientTestFixture.Config.detailSelection returned.panel.Value)
                        (Some "0")
                        "the surviving mount is selected"

                testCase "deleting the only Stop hook selects Add stop hook"
                <| fun () ->
                    let group = HookGroup.Stop

                    let hook =
                        {
                            command = "stop"
                            matcher = None
                            timeout_ms = None
                        }

                    let snapshot =
                        snapshotWith [ ConfigForms.hookSection group example.config [ hook ] ] example

                    let saving, effects =
                        config snapshot
                        |> openDetail (SettingsDetail.Collection SettingsCollection.Hooks)
                        |> selectRow (group.key + ":0")
                        |> openDetail (SettingsDetail.Hook(group, Some 0))
                        |> detail (DetailAction.RemoveHook(group, 0))

                    let id, _, patch = settingsUpdate effects
                    let saved = snapshotWith patch snapshot
                    Expect.isEmpty (ConfigForms.hookList group saved.config) "the Stop group is empty"
                    let returned, _ = receive (ServerFrame.Reply(id, HostReply.Settings(saved))) saving

                    Expect.equal
                        (ClientTestFixture.Config.detailSelection returned.panel.Value)
                        (Some(group.key + ":add"))
                        "selection stays in Stop"

                testCase "ordered hooks support add edit move and delete with no matcher on stop"
                <| fun () ->
                    for group in [ HookGroup.PreToolUse; HookGroup.PostToolUse; HookGroup.Stop ] do
                        let first =
                            {
                                command = "first"
                                matcher = None
                                timeout_ms = None
                            }

                        let value = ConfigForms.setHooks group (Some [ first ]) ConfigForms.emptyHooks

                        let snapshot =
                            { example with
                                config =
                                    { example.config with
                                        hooks = Some value
                                    }
                            }

                        let collection =
                            config snapshot
                            |> openDetail (SettingsDetail.Collection SettingsCollection.Hooks)

                        let creating = collection |> openDetail (SettingsDetail.Hook(group, None))

                        Expect.equal
                            (creating.panel.Value.editors.ContainsKey(
                                FormField.Detail(ConfigFieldId.Hook HookField.Matcher)
                            ))
                            (group <> HookGroup.Stop)
                            "stop form omits matcher"

                        let saving, (id, _, patch) =
                            creating
                            |> fields
                                [
                                    (ConfigFieldId.Hook HookField.Command), "second"
                                    (ConfigFieldId.Hook HookField.Matcher), "edit*"
                                    (ConfigFieldId.Hook HookField.Timeout), "5000"
                                ]
                            |> save

                        let second =
                            {
                                command = "second"
                                timeout_ms = Some 5000L
                                matcher = if group = HookGroup.Stop then None else Some "edit*"
                            }

                        let updated = snapshotWith patch snapshot

                        Expect.equal
                            (ConfigForms.hookList group updated.config)
                            [ first; second ]
                            "append maintains order and matcher rules"

                        let collection, _ =
                            receive (ServerFrame.Reply(id, HostReply.Settings(updated))) saving

                        let _, (_, _, patch) =
                            collection
                            |> openDetail (SettingsDetail.Hook(group, Some 0))
                            |> field (ConfigFieldId.Hook HookField.Command) "edited"
                            |> save

                        Expect.equal
                            (ConfigForms.hookList group (snapshotWith patch updated).config)
                            [ { first with command = "edited" }; second ]
                            "editing preserves index"

                        let moving, effects =
                            collection
                            |> openDetail (SettingsDetail.Hook(group, Some 1))
                            |> detail (DetailAction.MoveHook(group, 1, -1))

                        let id, _, patch = settingsUpdate effects
                        let moved = snapshotWith patch updated

                        Expect.equal (ConfigForms.hookList group moved.config) [ second; first ] "reorder on the host"

                        let returned, _ = receive (ServerFrame.Reply(id, HostReply.Settings(moved))) moving

                        Expect.equal
                            returned.panel.Value.state
                            (PanelPage.SettingsDetail(
                                ConfigDetailModel
                                    .Create(SettingsDetail.Collection SettingsCollection.Hooks, None)
                                    .Select(group.key + ":0")
                            ))
                            "move returns to the refreshed hook list"

                        Expect.equal
                            (ClientTestFixture.Config.detailSelection returned.panel.Value)
                            (Some(group.key + ":0"))
                            "focus follows the moved hook"

                        let _, effects =
                            collection
                            |> openDetail (SettingsDetail.Hook(group, Some 0))
                            |> detail (DetailAction.RemoveHook(group, 0))

                        let _, _, patch = settingsUpdate effects

                        Expect.equal
                            (ConfigForms.hookList group (snapshotWith patch updated).config)
                            [ second ]
                            "delete leaves the other entries"

                testCase "stale MCP and hook indices leave the collection unchanged"
                <| fun () ->
                    let group = HookGroup.Stop

                    let mount = McpMountDto.Stdio("local", None, None, "server", None, None)

                    let hook =
                        {
                            command = "check"
                            timeout_ms = None
                            matcher = None
                        }

                    let snapshot =
                        snapshotWith
                            [
                                ConfigurationSection.Mcp(Some [ mount ])
                                ConfigForms.hookSection group example.config [ hook ]
                            ]
                            example

                    let settings = config snapshot

                    let mounts =
                        settings |> openDetail (SettingsDetail.Collection SettingsCollection.Mcp)

                    let hooks =
                        settings |> openDetail (SettingsDetail.Collection SettingsCollection.Hooks)

                    for index in [ -1; 1 ] do
                        let mountForm = SettingsDetail.Mount(Some index)
                        let hookForm = SettingsDetail.Hook(group, Some index)

                        for collection, actions in
                            [
                                mounts, [ DetailAction.RemoveMount index; DetailAction.Open mountForm ]
                                hooks,
                                [
                                    DetailAction.RemoveHook(group, index)
                                    DetailAction.MoveHook(group, index, -index)
                                    DetailAction.MoveHook(group, 0, index)
                                    DetailAction.Open hookForm
                                ]
                            ] do
                            for action in actions do
                                let next, effects = detail action collection
                                Expect.isEmpty effects "stale actions send no settings update"
                                Expect.equal next.panel collection.panel "stale actions keep the current collection"

                        for stale, newItem in
                            [
                                mountForm, SettingsDetail.Mount None
                                hookForm, SettingsDetail.Hook(group, None)
                            ] do
                            let fields target =
                                ConfigForms.seedValues
                                    settings.defaultChatGptAuthPath
                                    target
                                    (Some snapshot)
                                    SessionSetup.empty

                            Expect.equal
                                (fields stale)
                                (fields newItem)
                                "a missing item safely falls back to unseeded fields"

                        Expect.equal
                            (ConfigForms.replace (Some index) "edited" [ "original" ])
                            [ "original" ]
                            "stale edits preserve the list"

                testCase "reconnect refreshes the open collection before its next write"
                <| fun () ->
                    let group = HookGroup.Stop

                    let collection =
                        config example
                        |> openDetail (SettingsDetail.Collection SettingsCollection.Hooks)

                    let disconnected, _ =
                        ClientTransition.update 0L (ClientEvent.Disconnected "lost connection") collection

                    let reconnecting, effects =
                        ClientTransition.update 0L ClientEvent.Reconnected disconnected

                    let id =
                        match sent effects with
                        | [ Request.Settings(id, SettingsRequest.Get None) ] -> id
                        | actual -> failtestf "Expected a collection refresh, got %O" actual

                    let hook =
                        {
                            command = "added while disconnected"
                            timeout_ms = None
                            matcher = None
                        }

                    let updated =
                        snapshotWith [ ConfigForms.hookSection group example.config [ hook ] ] example

                    let refreshed, _ =
                        receive (ServerFrame.Reply(id, HostReply.Settings(updated))) reconnecting

                    Expect.equal refreshed.conversationDefaults (Some updated) "the active collection shows the refresh"

                    let _, effects =
                        refreshed
                        |> openDetail (SettingsDetail.Hook(group, Some 0))
                        |> detail (DetailAction.RemoveHook(group, 0))

                    let _, version, patch = settingsUpdate effects
                    Expect.equal version updated.version "the edit uses the refreshed version"

                    Expect.equal
                        patch
                        [ ConfigForms.hookSection group updated.config [] ]
                        "the edit uses the refreshed list"

                testCase "first message carries the full draft setup and validates instruction bytes"
                <| fun () ->
                    let settings = config example

                    let profiles, effects =
                        detail (DetailAction.Open(SettingsDetail.SessionProfile [])) settings

                    let id =
                        match sent effects with
                        | [ Request.Profile(id, ProfileRequest.List) ] -> id
                        | actual -> failtestf "Expected profiles list, got %O" actual

                    let choosing, _ =
                        receive (ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Listed [ "reviewer" ]))) profiles

                    let select state =
                        detail (DetailAction.SetSessionProfile(Some "reviewer")) state |> resolveProfile

                    let explicit =
                        ClientConversations.change
                            choosing.selected
                            (fun view ->
                                ConversationState.setup
                                    { view.setup with
                                        permission_mode = Some PermissionMode.Plan
                                        escalation = Some EscalationPolicy.Ask
                                    }
                                    view)
                            choosing

                    Expect.equal
                        (ClientChrome.permissionLabel (select explicit))
                        "plan · ask"
                        "explicit overrides survive"

                    let ready = select choosing

                    Expect.equal
                        (ClientChrome.permissionLabel ready)
                        "bypass · auto"
                        "selector inherits saved permissions"

                    let ready, _ = detail DetailAction.ToggleRawPrompt ready

                    let saving, effects =
                        detail (DetailAction.SetSessionPermission PermissionMode.Bypass) ready

                    let id, _, patch = settingsUpdate effects

                    let ready, _ =
                        receive (ServerFrame.Reply(id, HostReply.Settings(snapshotWith patch example))) saving

                    let editing = ready |> openDetail SettingsDetail.Instructions

                    let refused, effects =
                        editing
                        |> field ConfigFieldId.Instructions (String.replicate 23000 "界")
                        |> detail DetailAction.Save

                    Expect.isEmpty effects "oversize text never reaches the host"
                    Expect.isSome refused.panel.Value.notice "byte limit shown"

                    let instructions = "First line\n第二行"

                    let ready, _ =
                        refused
                        |> field ConfigFieldId.Instructions instructions
                        |> detail DetailAction.Save

                    let browsing, effects = act ClientAction.BrowseTools ready

                    let id =
                        match sent effects with
                        | [ Request.Settings(id, SettingsRequest.Capabilities query) ] when
                            query.session_id.IsNone && query.profile = Some "reviewer"
                            ->
                            id
                        | actual -> failtestf "Expected the draft's catalog, got %O" actual

                    let entries =
                        [
                            for name in [ "probe"; "run" ] ->
                                {
                                    name = name
                                    description = ""
                                    description_truncated = None
                                    source = "Galatea"
                                    selected = true
                                }
                        ]

                    let loaded, _ =
                        receive
                            (ServerFrame.Reply(
                                id,
                                HostReply.Capabilities(CapabilityPage.Draft(entries, None, Some [ "probe"; "run" ]))
                            ))
                            browsing

                    let chat =
                        loaded
                        |> apply (ClientAction.ToggleTool "probe")
                        |> apply (ClientAction.ToggleTool "run")

                    Expect.equal (ClientState.conversation chat).setup.tools (Some []) "empty whitelist is explicit"

                    let sendPrompt state =
                        state
                        |> apply ClientAction.ClosePanel
                        |> apply ClientAction.ClosePanel
                        |> apply (ClientAction.InsertComposerText "hello")
                        |> act ClientAction.ComposerEnter
                        |> snd
                        |> sent

                    match sendPrompt chat with
                    | [ Request.Message {
                                            target = MessageTarget.Selector("draft", setup)
                                        } ] ->
                        Expect.equal setup.tools (Some []) "all unchecked tools submit an explicit empty whitelist"
                    | actual -> failtestf "Expected draft admission, got %O" actual

                    let ready =
                        chat
                        |> apply (ClientAction.ToggleTool "probe")
                        |> apply (ClientAction.ToggleTool "run")

                    match sendPrompt ready with
                    | [ Request.Message {
                                            target = MessageTarget.Selector("draft", setup)
                                        } ] ->
                        Expect.equal
                            setup
                            { SessionSetup.empty with
                                workdir = Some(AbsolutePath.create "/work")
                                profile = Some "reviewer"
                                raw_prompt = Some true
                                instructions = Some instructions
                                permission_mode = Some PermissionMode.Bypass
                                tools = Some [ "probe"; "run" ]
                            }
                            "every creation-only selection reaches the wire"
                    | actual -> failtestf "Expected draft admission, got %O" actual

                testCase "draft Tools keeps hidden inherited tools on filtered edits and discards stale catalog pages"
                <| fun () ->
                    let request effects =
                        match
                            sent effects
                            |> List.choose (function
                                | Request.Settings(id, SettingsRequest.Capabilities query) -> Some(id, query)
                                | _ -> None)
                        with
                        | [ value ] -> value
                        | other -> failtestf "expected one catalog query, got %O" other

                    let entry =
                        {
                            name = "probe"
                            description = "Find the needle in files"
                            description_truncated = None
                            source = "Galatea"
                            selected = true
                        }

                    let page id baseline =
                        ServerFrame.Reply(
                            id,
                            HostReply.Capabilities(CapabilityPage.Draft([ entry ], Some "1", baseline))
                        )

                    let opened, effects =
                        config example
                        |> apply ClientAction.ClosePanel
                        |> apply (ClientAction.InsertComposerText "/tools")
                        |> act ClientAction.ComposerEnter

                    let oldId, oldQuery = request effects
                    Expect.equal opened.panel.Value.name PanelKind.Tools "/tools opens the draft checklist"
                    Expect.isNone oldQuery.session_id "draft identity has no Session"

                    let filtered, effects =
                        opened
                        |> apply (
                            ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.CapabilityQuery, "needle"))
                        )
                        |> act ClientAction.SearchCapabilities

                    let baselineId, baselineQuery = request effects
                    Expect.equal baselineQuery.query "" "fetch the full selection before searching"
                    let stale, _ = receive (page oldId (Some [ "stale" ])) filtered

                    Expect.equal
                        (ClientState.conversation stale).capabilities.Value.baseline
                        DraftToolBaseline.Pending
                        "superseded baseline"

                    let searching, effects =
                        receive (page baselineId (Some [ "probe"; "run"; "hidden" ])) stale

                    let searchId, search = request effects
                    Expect.equal search.query "needle" "the search follows the baseline request"
                    let loaded, _ = receive (page searchId None) searching
                    let edited, effects = act (ClientAction.ToggleTool "probe") loaded
                    Expect.isEmpty (sent effects) "draft edits do not send a Bind"

                    Expect.equal
                        (ClientState.conversation edited).setup.tools
                        (Some [ "run"; "hidden" ])
                        "unseen inherited tools survive unchecking"

                    let loading, effects = act ClientAction.SearchCapabilities edited
                    let beforeReload, _ = request effects

                    let reloaded, effects =
                        receive (ServerFrame.Event HostEvent.ToolCatalogChanged) loading

                    let reloadId, reload = request effects
                    Expect.equal reload.query "" "reload retires old pagination and requests a fresh baseline"
                    let stale, _ = receive (page beforeReload None) reloaded

                    Expect.equal
                        (ClientState.conversation stale).setup.tools
                        (Some [ "run"; "hidden" ])
                        "explicit tools survive a reload"

                    Expect.equal
                        (ClientState.conversation stale).capabilities.Value.baseline
                        DraftToolBaseline.Pending
                        "the old page is discarded"

                    let profiled =
                        ClientConversations.change
                            stale.selected
                            (fun view ->
                                ConversationState.setup
                                    { view.setup with
                                        profile = Some "reviewer"
                                    }
                                    view)
                            stale

                    let profiled, effects = act (ClientAction.OpenPanel PanelKind.Tools) profiled
                    let profileId, profileQuery = request effects
                    Expect.equal profileQuery.profile (Some "reviewer") "the new draft profile owns the request"
                    let stale, _ = receive (page reloadId (Some [ "stale" ])) profiled

                    Expect.equal
                        (ClientState.conversation stale).capabilities.Value.baseline
                        DraftToolBaseline.Pending
                        "the old profile's response is discarded"

                    let snapshot =
                        { session "live" None "live" SessionRunState.Idle with
                            selector = "draft"
                        }

                    let bound, effects = receive (ServerFrame.Event(HostEvent.Session snapshot)) stale
                    let liveId, liveQuery = request effects

                    Expect.equal
                        (liveQuery.session_id, liveQuery.profile)
                        (Some "live", None)
                        "binding replaces the draft identity"

                    let stale, _ = receive (page profileId (Some [ "stale" ])) bound

                    Expect.equal
                        (PanelRouter.activeRequest stale stale.panel.Value)
                        (Some liveId)
                        "a late draft reply cannot settle the bound panel"

                    Expect.isEmpty
                        (ClientState.conversation stale).capabilities.Value.entries
                        "the bound catalog does not retain draft data"

                testCase "live Tools refreshes and toggles settle independently"
                <| fun () ->
                    let initial = ClientTestFixture.Config.session ()

                    let entry: CapabilityEntry =
                        {
                            name = "probe"
                            description = "Find files"
                            description_truncated = None
                            source = "Galatea"
                            selected = false
                        }

                    let load effects state =
                        let id =
                            sent effects
                            |> List.pick (function
                                | Request.Settings(id, SettingsRequest.Capabilities _) -> Some id
                                | _ -> None)

                        receive
                            (ServerFrame.Reply(
                                id,
                                HostReply.Capabilities(CapabilityPage.Session("root", [ entry ], None))
                            ))
                            state
                        |> fst

                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Tools) initial
                    let ready = load effects opened

                    let ready =
                        { ready with
                            requestPrefix = "p"
                            requestSequence = 8L
                        }

                    let loading, refresh = act (ClientAction.RefreshCapabilities("", None)) ready
                    let binding, effects = act (ClientAction.ToggleTool "probe") loading
                    let id, _ = ClientTestFixture.Config.binding effects

                    Expect.equal (sent refresh |> List.exactlyOne |> Request.id) "p-9" "older catalog request"
                    Expect.equal id "p-10" "newer Bind crosses a digit boundary"

                    Expect.equal
                        (PanelRouter.activeRequest binding binding.panel.Value)
                        (Some id)
                        "the newest request owns loading"

                    let ready = load refresh binding

                    Expect.equal
                        (ClientState.conversation ready).capabilities.Value.status
                        CapabilityStatus.Ready
                        "refresh settles during Bind"

                    Expect.isTrue ready.pending[id].current "the catalog reply leaves Bind current"

                    let searching, search = act ClientAction.SearchCapabilities ready
                    let searchId = sent search |> List.exactlyOne |> Request.id
                    Expect.equal searchId "p-11" "a newer search shares the Bind's digit count"

                    Expect.equal
                        (PanelRouter.activeRequest searching searching.panel.Value)
                        (Some searchId)
                        "the latest catalog request owns loading"

                    let failed = refuse id ProblemCode.Refused "Bind refused" searching

                    Expect.equal
                        failed.panel.Value.notice
                        (Some(PanelNotice.Attention "Bind refused"))
                        "Bind failure reaches Tools"

                    let settled = load search failed

                    Expect.equal
                        (ClientState.conversation settled).capabilities.Value.status
                        CapabilityStatus.Ready
                        "search also settles"

                    Expect.equal
                        settled.panel.Value.notice
                        failed.panel.Value.notice
                        "search does not discard Bind failure"

                testCase "refreshing filtered inherited Tools replaces the baseline before toggles"
                <| fun () ->
                    let query effects =
                        match sent effects with
                        | [ Request.Settings(id, SettingsRequest.Capabilities request) ] -> id, request
                        | other -> failtestf "Expected one capabilities request, got %O" other

                    let respond id names inherited state =
                        let entries =
                            [
                                for name in names ->
                                    {
                                        name = name
                                        description = ""
                                        description_truncated = None
                                        source = "Galatea"
                                        selected = true
                                    }
                            ]

                        receive
                            (ServerFrame.Reply(
                                id,
                                HostReply.Capabilities(CapabilityPage.Draft(entries, None, inherited))
                            ))
                            state

                    let initial = config example |> apply ClientAction.ClosePanel

                    let draft =
                        ClientConversations.change
                            initial.selected
                            (fun view ->
                                ConversationState.setup
                                    { view.setup with
                                        profile = Some "reviewer"
                                    }
                                    view)
                            initial

                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Tools) draft
                    let id, request = query effects
                    Expect.equal request.profile (Some "reviewer") "catalog includes the draft profile"

                    let loaded =
                        respond id [ "read"; "grep" ] (Some [ "read"; "grep" ]) opened
                        |> fst
                        |> apply (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.CapabilityQuery, "read")))

                    let search state =
                        let loading, effects = act ClientAction.SearchCapabilities state
                        let id, request = query effects
                        Expect.equal request.query "" "refresh starts with the unfiltered baseline"
                        id, loading

                    let finishSearch id tools state =
                        let searching, effects = respond id tools (Some tools) state
                        let searchId, request = query effects
                        Expect.equal request.query "read" "the filtered page follows the baseline"
                        respond searchId [ "read" ] None searching |> fst

                    let id, loading = search loaded
                    let filtered = finishSearch id [ "read"; "grep" ] loading

                    Expect.equal
                        (ClientState.draftToolSelection (ClientState.conversation filtered))
                        (Some [ "read"; "grep" ])
                        "old inherited selection"

                    let id, loading = search filtered
                    let capabilities = (ClientState.conversation loading).capabilities.Value
                    Expect.equal capabilities.notice (Some "Refreshing tools…") "baseline refresh is visible"
                    let premature, effects = act (ClientAction.ToggleTool "read") loading
                    Expect.isEmpty effects "an inherited toggle waits for the baseline"
                    Expect.isNone (ClientState.conversation premature).setup.tools "no stale allowlist is pinned"

                    let refreshed = finishSearch id [ "read"; "edit" ] premature
                    let toggled = apply (ClientAction.ToggleTool "read") refreshed

                    Expect.equal
                        (ClientState.conversation toggled).setup.tools
                        (Some [ "edit" ])
                        "the toggle uses the fresh baseline"

                testCase "an oversized draft baseline requires explicit empty selection"
                <| fun () ->
                    let draft = ClientState.create "/work" "draft"
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Tools) draft
                    let id = sent effects |> List.exactlyOne |> Request.id

                    let entry =
                        {
                            name = "probe"
                            description = ""
                            description_truncated = None
                            source = "Galatea"
                            selected = true
                        }

                    let loaded, _ =
                        receive
                            (ServerFrame.Reply(id, HostReply.Capabilities(CapabilityPage.Draft([ entry ], None, None))))
                            opened

                    let refused = apply (ClientAction.ToggleTool "probe") loaded

                    Expect.isNone
                        (ClientState.conversation refused).setup.tools
                        "unchecking cannot discard unknown defaults"

                    let empty = apply ClientAction.StartEmptyDraftTools refused
                    Expect.equal (ClientState.conversation empty).setup.tools (Some []) "explicitly start empty"
                    let selected = apply (ClientAction.ToggleTool "probe") empty

                    Expect.equal
                        (ClientState.conversation selected).setup.tools
                        (Some [ "probe" ])
                        "listed tools can now be selected"

                testCase "a profile draft can restore its inherited raw prompt"
                <| fun () ->
                    let initial = config example

                    for profile, expected in
                        [
                            Some "reviewer", [ Some true; Some false; None; Some true ]
                            None, [ Some true; Some false; Some true; Some false ]
                        ] do
                        let start =
                            ClientConversations.change
                                initial.selected
                                (fun view -> (view |> ConversationState.setup ({ view.setup with profile = profile })))
                                initial

                        expected
                        |> List.fold
                            (fun state raw ->
                                let next, effects = detail DetailAction.ToggleRawPrompt state
                                Expect.isEmpty effects "a draft choice is local"

                                Expect.equal
                                    (ClientState.conversation next).setup.raw_prompt
                                    raw
                                    "raw prompt cycles through the applicable choices"

                                next)
                            start
                        |> ignore

                testCase "profile folder selection creates a fresh draft in the selected directory"
                <| fun () ->
                    let active =
                        ClientState.create "/work" "original"
                        |> PanelRouter.openPanel (
                            PanelPage.ProfileDetail(
                                ProfileForm.Create(ProfileDetail.Edit("reviewer", Some PermissionMode.Bypass, None))
                            )
                        )

                    let picker, effects = detail (DetailAction.StartProfile true) active

                    let readId =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadPathPicker(id,
                                                          PathPickerRead.Start(PathPickerKind.Folder, "/work", "/work")) ->
                                Some id
                            | _ -> None)

                    let chosen =
                        ClientEvent.PathPickerRead(readId, Ok(PathPickerReadResult.Selected "/alternate"))

                    let created, _ = ClientTransition.update 0L chosen picker
                    let draft = ClientState.conversation created
                    Expect.notEqual created.selected active.selected "the selected folder starts a new draft"
                    Expect.equal (draft.Workdir(created.sessions)) "/alternate" "uses the chosen workdir"
                    Expect.equal draft.setup.profile (Some "reviewer") "preserves the originating profile"

                    Expect.equal
                        (ClientState.permissionMode None created)
                        PermissionMode.Bypass
                        "reflects the known profile mode"

                    Expect.isNone
                        draft.setup.permission_mode
                        "displaying the inherited mode leaves the draft inheriting"

                    Expect.isNone draft.session "no Session exists until message admission"
                    Expect.isNone created.panel "returns to the conversation"

                testCase "Config can explicitly bind bypass for an existing Session"
                <| fun () ->
                    let saved = session "root" None "root" SessionRunState.Idle

                    let settings, _ =
                        ClientState.create "/work" "root"
                        |> receive (ServerFrame.Event(HostEvent.Session saved))

                    let settings =
                        PanelRouter.openPanel ((PanelRouter.tryCreate PanelKind.Settings "" |> Option.get)) settings

                    let _, effects =
                        detail (DetailAction.SetSessionPermission PermissionMode.Bypass) settings

                    match sent effects with
                    | [ Request.Control(_, ControlRequest.Bind("root", binding)) ] ->
                        Expect.equal
                            binding
                            { BindingRequest.empty with
                                permission_mode = Some PermissionMode.Bypass
                            }
                            "only the Permission mode binding changes"
                    | actual -> failtestf "Expected permission mode bind, got %O" actual

                testCase "closed Sessions block cycling and direct permission changes"
                <| fun () ->
                    let draft = ClientState.create "/work" "root"

                    let closed, _ =
                        receive
                            (ServerFrame.Event(HostEvent.Session(session "root" None "root" SessionRunState.Closed)))
                            draft

                    Expect.equal
                        (ClientState.conversation closed).session
                        (Some "root")
                        "the selected Session has closed"

                    Expect.isNone
                        (CommandRegistry.reason draft ClientAction.CyclePermissionMode)
                        "draft cycling is available"

                    Expect.equal
                        (CommandRegistry.reason closed ClientAction.CyclePermissionMode)
                        (Some "This Session has ended.")
                        "closed Session cycling explains why it is unavailable"

                    let _, effects = act ClientAction.CyclePermissionMode closed
                    Expect.isEmpty (sent effects) "closed Session cycling sends no binding"

                    let settings =
                        PanelRouter.openPanel ((PanelRouter.tryCreate PanelKind.Settings "" |> Option.get)) closed

                    let _, effects =
                        detail (DetailAction.SetSessionPermission PermissionMode.Bypass) settings

                    Expect.isEmpty (sent effects) "direct Config action sends no binding"

                testCase "the Model picker keeps an existing named provider binding when changing models"
                <| fun () ->
                    let initial = ClientState.create "/work" "root"

                    let running, _ =
                        receive
                            (ServerFrame.Event(HostEvent.Session(session "root" None "root" SessionRunState.Idle)))
                            initial

                    Expect.equal
                        (QueryResponseFixtures.provider running)
                        (Some "openai")
                        "the host has pinned a provider"

                    let opened, effects = act ClientAction.OpenModelSettings running
                    let id = sent effects |> List.exactlyOne |> Request.id
                    let picker, _ = receive (ServerFrame.Reply(id, HostReply.Settings(example))) opened

                    for picker in
                        [
                            picker
                            act (ClientAction.ModelPicker(ModelPickerAction.StepEffort 1)) picker |> fst
                        ] do
                        let _, effects =
                            act
                                (ClientAction.ModelPicker(ModelPickerAction.ApplyProvider(Some "openai", "new-model")))
                                picker

                        let bindings =
                            sent effects
                            |> List.choose (function
                                | Request.Control(_, ControlRequest.Bind("root", binding)) -> Some binding
                                | _ -> None)

                        Expect.equal
                            bindings
                            [
                                { BindingRequest.empty with
                                    provider = Some "openai"
                                    model = Some "new-model"
                                    reasoning_effort = Galatea.Protocol.Change.Clear
                                }
                            ]
                            "same-provider selection asks the host to resolve its current definition"

                testCase "successful Profiles and Host Status retries resolve their previous refusal"
                <| fun () ->
                    let initial = ClientState.create "/work" "draft"

                    for panel, reply in
                        [
                            PanelKind.Profiles,
                            fun id -> ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Listed [ "reviewer" ]))
                            PanelKind.Status,
                            fun id -> ServerFrame.Reply(id, HostReply.HostStatus(QueryResponseFixtures.hostStatus))
                        ] do
                        let opened, effects = act (ClientAction.OpenPanel panel) initial
                        let id = sent effects |> List.exactlyOne |> Request.id
                        let failed = refuse id ProblemCode.Unavailable "Temporary failure." opened
                        Expect.equal failed.notice (Some "Temporary failure.") "the original refusal is visible"

                        let retry, effects = act (ClientAction.OpenPanel panel) failed
                        let id = sent effects |> List.exactlyOne |> Request.id
                        let recovered, _ = receive (reply id) retry
                        Expect.isEmpty recovered.feedback.conditions "success resolves the correlated refusal"

                testCase "successful forced deletion clears the refusal while the current draft survives"
                <| fun () ->
                    let draft = ClientState.create "/work" "draft"
                    let root = session "root" None "root" SessionRunState.Closed
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Hub) draft

                    let id =
                        sent effects
                        |> List.pick (function
                            | Request.Sessions(id, _) -> Some id
                            | _ -> None)

                    let browsing, _ =
                        receive
                            (ServerFrame.Reply(id, HostReply.Sessions(SessionPage.create [ listed root ] None)))
                            opened

                    let confirming, _ = detail (DetailAction.ConfirmSessionDelete "root") browsing
                    let deleting, effects = detail DetailAction.AcceptHubConfirmation confirming
                    let id = sent effects |> List.exactlyOne |> Request.id

                    let scope = deleting.panel.Value.keyScope

                    let deleting =
                        ClientTransition.commitTerminal
                            { deleting.interaction.terminal with
                                FocusedKey = scope.key (PanelKeys.button PanelKind.Hub "detail:confirm-delete")
                            }
                            deleting

                    let failed = refuse id ProblemCode.ActiveSubtree "Force is required." deleting
                    Expect.equal failed.focusOrigin.key (Some(scope.key HubModel.cancelKey)) "refusal focuses Cancel"

                    Expect.equal
                        failed.panel.Value.sessions.Value.confirmation
                        (Some(HubConfirmation.ForceSubtree "root"))
                        "force confirmation is distinct"

                    Expect.isTrue
                        failed.panel.Value.state.meta.destructive
                        "force confirmation declares destructive mode"

                    Expect.isNonEmpty failed.feedback.conditions "the original refusal is visible"
                    let deleting, effects = detail DetailAction.AcceptHubConfirmation failed
                    let id = sent effects |> List.exactlyOne |> Request.id

                    let recovered, _ =
                        receive (ServerFrame.Reply(id, HostReply.Deleted("root", 2))) deleting

                    Expect.equal recovered.selected draft.selected "the originating draft survives deletion"
                    Expect.isEmpty recovered.feedback.conditions "the preceding refusal is resolved"
                    Expect.equal recovered.notice (Some "Deleted 2 session(s).") "the success notice is visible"

                testCase "removing a background subtree drops director items and the Group return to its member"
                <| fun () ->
                    let root = session "root" None "root" SessionRunState.Closed
                    let child = session "child" (Some "root") "root" SessionRunState.Waiting
                    let initial = ClientState.create "/work" "draft"

                    let item =
                        ClientConversations.item
                            "deleted-output"
                            ItemKind.Assistant
                            "Assistant"
                            "old"
                            ClientItemSource.Local
                            ItemState.Streaming

                    let entries = Map.ofList [ item.id, item ]

                    let state =
                        { initial with
                            sessions = QueryResponseFixtures.cached [ root.session, root; child.session, child ]
                            groupReturn =
                                Some
                                    {
                                        groupId = "team"
                                        session = child.session
                                        bookmark = (initial.interaction.reader (ReaderKey.Group "team")).Bookmark()
                                    }
                            director =
                                { DirectorSignals.empty with
                                    session = Some child.session
                                    items = DirectorItems.observe entries None DirectorItems.empty
                                }
                        }

                    let next, _ =
                        receive (ServerFrame.Event(HostEvent.SessionRemoved root.session)) state

                    Expect.equal next.selected initial.selected "unrelated draft remains selected"
                    Expect.isEmpty next.director.items.entries "the removed subtree releases director entries"
                    Expect.isNone next.groupReturn "the bookmarked member was removed"
                    Expect.isEmpty next.sessions.detailedIds "the subtree releases its detail index"
                    Expect.isEmpty next.attention "attention derives from retained session details"

                testCase "closing a Session page evicts a detail without any remaining reference"
                <| fun () ->
                    let id = "viewed"
                    let details = session id None id SessionRunState.Closed
                    let initial = ClientState.create "/work" "draft"

                    let index =
                        initial.sessions.observe DetailSource.Read details
                        |> fun index -> index.list (listed details)

                    let page = SessionPage.create [ listed details ] None
                    let browser = HubModel.accept SessionsQuery.empty page index HubModel.Empty

                    let opened =
                        { initial with sessions = index }
                        |> PanelRouter.openPanel (PanelPage.Hub browser)

                    let next, _ = act ClientAction.ClosePanel opened

                    Expect.isNone (next.sessions.detail id) "closing the last page releases the detail"
                    Expect.isFalse (next.sessions.detailedIds.Contains id) "closing the page releases the detail id"

                    Expect.isFalse
                        (next.sessions.entries.ContainsKey id)
                        "closing the page releases the directory entry"

                testCase "closed deletion escalates through confirmation and evicts the selected subtree"
                <| fun () ->
                    let root = session "root" None "root" SessionRunState.Closed
                    let child = session "child" (Some "root") "root" SessionRunState.Running
                    let survivor = session "other" None "other" SessionRunState.Idle
                    let start = ClientState.create "/work" "draft"

                    let start =
                        { start with
                            sessions = QueryResponseFixtures.cached [ "root", root; "child", child; "other", survivor ]
                            records = Map.ofList [ "child", SessionRecords.empty ]
                        }
                        |> ClientConversations.change "draft" (fun view ->
                            ({ view with
                                shellRunning = Some "local-shell"
                             }
                             |> ConversationState.bind ("child")))

                    let start =
                        start
                        |> ClientConversations.change survivor.session (ConversationState.bind survivor.session)

                    let loading, effects = act (ClientAction.OpenPanel PanelKind.Hub) start

                    let id =
                        sent effects
                        |> List.pick (function
                            | Request.Sessions(id, _) -> Some id
                            | _ -> None)

                    let browsing, _ =
                        receive
                            (ServerFrame.Reply(
                                id,
                                HostReply.Sessions(SessionPage.create (List.map listed [ root; child; survivor ]) None)
                            ))
                            loading

                    let confirming, effects = detail (DetailAction.ConfirmSessionDelete "root") browsing
                    Expect.isEmpty effects "opening confirmation never deletes"

                    let deleting, effects = detail DetailAction.AcceptHubConfirmation confirming

                    let id =
                        match sent effects with
                        | [ Request.DeleteSession(id, "root", false) ] -> id
                        | actual -> failtestf "Expected non-forced deletion, got %O" actual

                    let unrelated =
                        refuse id ProblemCode.Refused "The Session or a descendant is still open or active." deleting

                    Expect.equal
                        unrelated.panel.Value.sessions.Value.confirmation
                        confirming.panel.Value.sessions.Value.confirmation
                        "English prose cannot change the confirmation kind"

                    let retry =
                        refuse
                            id
                            ProblemCode.ActiveSubtree
                            "The Session or a descendant is still open or active. Stop it first or pass --force."
                            deleting

                    Expect.equal
                        retry.panel.Value.sessions.Value.confirmation
                        (Some(HubConfirmation.ForceSubtree "root"))
                        "upgrade needs a distinct confirmation"

                    let deleting, effects = detail DetailAction.AcceptHubConfirmation retry

                    let id =
                        match sent effects with
                        | [ Request.DeleteSession(id, "root", true) ] -> id
                        | actual -> failtestf "Expected forced subtree deletion, got %O" actual

                    let next, interrupted =
                        receive (ServerFrame.Reply(id, HostReply.Deleted("root", 2))) deleting

                    Expect.contains
                        interrupted
                        (ClientEffect.InterruptShell "local-shell")
                        "local shell work is interrupted with its deleted conversation"

                    let afterOutput, _ =
                        ClientTransition.update 0L (ClientEvent.ShellOutput("draft", "local-shell", "late output")) next

                    let finished =
                        {
                            command = "probe"
                            directory = "/work"
                            stdout = "late"
                            stderr = ""
                            exitCode = Some 0
                            interrupted = false
                            truncated = false
                            captured = true
                            screenOmitted = false
                            partial = false
                            problem = None
                        }

                    let afterShell, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.ShellFinished("draft", "local-shell", true, finished))
                            afterOutput

                    Expect.isEmpty effects "late shell completion cannot send to a deleted Session"

                    Expect.isFalse
                        (afterShell.conversations.ContainsKey "draft")
                        "late shell events cannot re-create the deleted chat"

                    Expect.equal
                        (Map.keys next.sessions.entries |> Seq.toList)
                        [ "other" ]
                        "only the surviving session is cached"

                    Expect.isFalse (next.conversations.ContainsKey "draft") "old selected conversation is evicted"
                    Expect.isNone (ClientState.conversation next).session "selection lands on a fresh draft"

                    Expect.equal
                        (sent interrupted
                         |> List.choose (function
                             | Request.Settings(_, SettingsRequest.Get workdir) -> Some workdir
                             | _ -> None))
                        [ Some start.workdir ]
                        "the new draft resolves project defaults at the launch directory"

                    Expect.isEmpty next.records "descendant records are gone"
                    Expect.isEmpty next.attention "descendant attention is cleared"
                    Expect.isNone next.panel "old panels cannot retain the deleted conversation"

                    let confirming, _ = detail (DetailAction.ConfirmSessionDelete "child") browsing

                    Expect.equal
                        confirming.panel.Value.sessions.Value.confirmation
                        (Some(HubConfirmation.DeleteSession("child", true)))
                        "open sessions require forced confirmation immediately"
            ]
    ]


let private readOnlyPanelsTests =
    testList
        "read-only panels/unit"
        [
            testCase "read-only Status and pre-turn Context expose focusable scroll targets without tabs or Back"
            <| fun () ->
                for kind in [ PanelKind.Status; PanelKind.Context ] do
                    let state = unconfigured () |> apply (ClientAction.OpenPanel kind)
                    let screen, tree = frame 80 24 ignore state
                    let panel = state.panel.Value

                    let key =
                        match panel.state with

                        | _ -> panel.ControlKey "scroll"

                    let targets = UiLayout.focusables tree ""

                    Expect.isTrue
                        (targets
                         |> List.exists (fun target -> target.Key = key && target.Region = FocusRegion.Panel.key))
                        "reading target owns panel focus"

                    Expect.equal state.focusOrigin.key (Some key) "initial focus is a reading target"
                    Expect.isFalse (screen.Contains "[Back]") "no header button"

                    Expect.isFalse
                        (screen.Contains "◂Status▸"
                         || screen.Contains "◂Context▸"
                         || screen.Contains "◂Config▸")
                        "no tab deck"

                    let bindings = configured (find key tree)

                    bindings.TryFind(KeyPress.Of Key.Escape)
                    |> Option.get
                    |> fun action -> action ()

                    let dismissed = apply ClientAction.Escape state
                    Expect.isNone dismissed.panel "Esc dismisses independently"
                    Expect.equal dismissed.focusOrigin.region FocusRegion.Composer "focus returns to composer"
            testCase "Status keybar follows the viewport as focus moves into the host list"
            <| fun () ->
                let active: HostSessionStatus =
                    {
                        session = "active"
                        selector = "active"
                        parent = None
                        title = None
                        workdir = "/project"
                        model = "test"
                        state = SessionRunState.Idle
                        stepping = false
                        turn_steps = 0
                        consecutive_tool_failures = 0
                        tokens_charged = 0L
                        budget_limit = None
                        last_activity = 0L
                        tasks = []
                    }

                let opened, effects =
                    unconfigured () |> act (ClientAction.OpenPanel PanelKind.Status)

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.HostStatus(id, None, None)) -> Some id
                        | _ -> None)

                let status =
                    { QueryResponseFixtures.hostStatus with
                        sessions = [ active ]
                    }

                let state =
                    ClientTransition.update
                        0L
                        (ClientEvent.Received(ServerFrame.Reply(id, HostReply.HostStatus(status))))
                        opened
                    |> fst

                let scope = state.panel.Value.keyScope

                let _, first = frame 40 12 ignore state
                let initialScroll = find (scope.key "scroll") first
                Expect.equal initialScroll.Bounds.Y initialScroll.Children.Head.Bounds.Y "status starts at the top"

                let focused =
                    ClientTransition.commitTerminal
                        { state.interaction.terminal with
                            FocusedKey = scope.key (StatusPanelState.listKey StatusList.Sessions)
                        }
                        state

                let screen, tree = frame 40 12 ignore focused
                let scroll = find (scope.key "scroll") tree
                let content = scroll.Children.Head
                let offset = scroll.Bounds.Y - content.Bounds.Y
                Expect.isGreaterThan offset 0 "focus reveals the lower active Session row"

                let expected =
                    sprintf
                        "%d–%d/%d"
                        (offset + 1)
                        (min content.Bounds.Height (offset + scroll.Bounds.Height))
                        content.Bounds.Height

                let keybar = find (scope.key "keybar") tree

                Expect.stringContains
                    (screen.Split('\n')[keybar.Bounds.Y])
                    expected
                    "same-frame range uses arranged slice"

                Expect.isFalse (screen.Contains "0 turn steps") "zero turn steps are omitted"
                Expect.isFalse (screen.Contains "0 consecutive tool failures") "zero failures are omitted"
            testCase "Tool call Markdown separates result, facts and retained content"
            <| fun () ->
                let issuer =
                    HistoryResponseFixtures.assistant
                        "root"
                        "assistant"
                        None
                        1L
                        ""
                        [ HistoryResponseFixtures.call "call" "shell" "{}" ]

                let outcome =
                    HistoryResponseFixtures.outcome OutcomeKind.Returned """{"exit_code":0}"""

                let task =
                    { HistoryResponseFixtures.task "root" "task" "call" "shell" (TaskRunState.Done outcome) with
                        facts = Some(TaskFactsSnapshot.Shell(Some 0, false))
                    }

                let callId = RecordProjection.callKey issuer.id task.call_id

                let state =
                    ClientTestFixture.Panel.initial ()
                    |> receive (ServerFrame.Event(HostEvent.Message issuer))
                    |> fst
                    |> receive (ServerFrame.Event(HostEvent.Task task))
                    |> fst
                    |> PanelRouter.openPanel (PanelPage.Call { reference = CallRef.Call callId })

                let item =
                    (ClientState.conversation state).items
                    |> Map.values
                    |> Seq.find (fun item -> item.call = Some callId)

                let panel =
                    PanelView.prepare ignore defaultPalette None state state.panel.Value 80 24

                let reader = panel.readers |> Map.values |> Seq.exactlyOne
                let markdown = (reader.Entries |> List.exactlyOne).text

                let expected =
                    $"Exit code: 0\n\nexit_code: 0\ntimed_out: false\n\n{item.label} · {item.state.key}\n{item.text}"

                Expect.stringContains markdown expected "each section starts a Markdown block"
            testCase "Status formats uptime and storage with human units"
            <| fun () ->
                Expect.equal (StatusPanel.duration 760000L) "12m 40s" "uptime"
                Expect.equal (StatusPanel.storage 65536L) "64 KiB" "binary storage"
                Expect.equal (StatusPanel.storage 1258291L) "1.2 MiB" "readable fraction"
        ]


open Galatea.TestSupport
open Galatea.App.ClientTestFixture.Panel

let private panelInteractionTests =
    testList
        "dialog gestures/unit"
        [
            for kind, create in [ PanelKind.Hub, sessions; PanelKind.Profiles, profiles ] do
                testCase (sprintf "%O delete confirmation focuses Cancel and Enter cancels" kind)
                <| fun () ->
                    let confirmation, _ = routeFocused "d" (create ())

                    let confirmationKind =
                        if kind = PanelKind.Profiles then
                            PanelKind.ProfileDetail
                        else
                            kind

                    Expect.equal
                        confirmation.focusOrigin.key
                        (Some(
                            confirmation.panel.Value.ControlKey(
                                PanelKeys.button confirmationKind "detail:cancel-delete"
                            )
                        ))
                        "safe default focus"

                    let screen, _ = frame 110 40 ignore confirmation

                    Expect.stringContains
                        screen
                        "Tab switch · Enter confirm focused"
                        "keybar describes focused activation"

                    if kind = PanelKind.Hub then
                        Expect.stringContains screen "[Esc Back]" "the keybar owns dismissal"
                        Expect.isFalse (screen.Contains "· Esc cancel") "no duplicate dismissal hint"

                    let cancelled, effects = routeFocused "Enter" confirmation
                    Expect.isEmpty effects "Enter on Cancel sends no delete"
                    Expect.equal cancelled.panel.Value.name kind "returns to browser"

                    if kind = PanelKind.Hub then
                        Expect.isNone cancelled.panel.Value.sessions.Value.confirmation "session confirmation cleared"
            for count, digitHint in [ 0, ""; 1, "1 choose"; 2, "1–2 choose"; 9, "1–9 choose"; 10, "1–9 choose" ] do
                testCase (sprintf "approval with %d choices advertises only bound digits" count)
                <| fun () ->
                    let state = initial ()

                    let q =
                        {
                            id = "approval"
                            kind = QuestionKind.Approval
                            text = "Allow the operation?"
                            options = [ for n in 1..count -> sprintf "Option %d" n ]
                        }

                    let state =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { root with
                                            question = Some q
                                            state = SessionRunState.Waiting
                                        }
                                )
                            ))
                            state
                        |> fst

                    let screen, _ = frame 110 40 ignore state
                    Expect.isFalse (screen.Contains "1–10 choose") "no unsupported digit 10"

                    if count = 0 then
                        Expect.isFalse (screen.Contains " choose") "no empty digit range"
                    else
                        Expect.stringContains screen digitHint "accurate digit hint"

                    if count = 10 then
                        let _, effects = routeFocused "9" state

                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Answer(_, _, _, "Option 9")) -> true
                                 | _ -> false))
                            "9 chooses the ninth option"

                        let selected =
                            ([ 1..9 ], state)
                            ||> List.foldBack (fun _ current -> routeFocused "Down" current |> fst)

                        let _, effects = routeFocused "Enter" selected

                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Answer(_, _, _, "Option 10")) -> true
                                 | _ -> false))
                            "arrows and Enter reach the tenth option"
            testCase "approval title is in top rule and answer input occupies one row"
            <| fun () ->
                let state = question ()
                let screen, tree = frame 110 40 ignore state
                Expect.stringContains screen "✦ Approval required" "approval top rule"
                let heading = find (panelKey "heading" state) tree
                Expect.equal heading.Bounds.Height 1 "top rule is one row"

                let input = "question:entry:answer:approval"

                Expect.equal (find input tree).Bounds.Height 1 "compact custom reason input remains available"
                Expect.equal (screen.Split("Approval required").Length - 1) 1 "no duplicate body heading"
            for number in [ 1..3 ] do
                testCase (sprintf "approval %d chooses immediately without intercepting answer digits" number)
                <| fun () ->
                    let state = question ()

                    expectAction
                        (string<int> number)
                        (main PanelKind.Question)
                        (ClientAction.AnswerQuestion(
                            "root",
                            "approval",
                            [ "Approve once"; "Always allow"; "Deny" ][number - 1]
                        ))
                        state

                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 40 actions.Add state

                    let input = "question:entry:answer:approval"

                    Expect.isFalse (tryPressFocused (string<int> number) input tree) "digit remains editor text"
                    Expect.isEmpty actions "no accidental approval"
            for key, expected in
                [
                    "Enter", [ ClientAction.RewindPrompt "prompt" ]
                    "f", [ ClientAction.ForkBeforePrompt "prompt"; ClientAction.ClosePanel ]
                ] do
                testCase ("Rewind " + key + " uses the scoped prompt picker")
                <| fun () ->
                    let state = rewind ()
                    let sent = ResizeArray<ClientAction>()
                    let _, tree = frame 110 40 sent.Add state
                    Expect.isTrue (tryPressFocused key (panelKey "prompts" state) tree) "the shortcut is bound"
                    let action = panelGesture expected state
                    Expect.sequenceEqual sent [ action ] "the prompt picker emits a scoped gesture"

                    if key = "f" then
                        let forked, effects = act action state
                        Expect.isNone forked.panel "keyboard fork closes the panel"

                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Control(_, ControlRequest.Fork(_, _, Some "prompt"))) ->
                                     true
                                 | _ -> false))
                            "keyboard fork uses the selected prompt boundary"

            testCase "Rename uses a one-row scalar input and Enter/Ctrl+S rename"
            <| fun () ->
                let state = initial () |> openPanel PanelKind.Rename
                let input = state.panel.Value.ControlKey "title"

                let submit = ClientAction.RenameSession

                let _, tree = frame 80 24 ignore state
                Expect.equal (find input tree).Bounds.Height 1 "one row"
                expectAction "Enter" input submit state
                let actions = ResizeArray<ClientAction>()
                let _, tree = frame 80 24 actions.Add state
                Expect.isTrue (tryPressFocused "Ctrl+S" input tree) "direct save"

                Expect.contains (actions |> Seq.toList |> List.collect actionsOnly) submit "rename command"
        ]


let tests =
    testList "client management" (existingTests @ [ readOnlyPanelsTests; panelInteractionTests ])
