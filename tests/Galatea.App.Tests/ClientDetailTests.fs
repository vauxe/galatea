module Galatea.App.ClientDetailTests

open System
open Expecto
open Galatea.Protocol
open Galatea.Tui

let private act action state =
    ClientTransition.update 0L (ClientEvent.Act action) state

let private detail action = act (ClientAction.Detail action)

let private receive notification state =
    ClientTransition.update 0L (ClientEvent.Received notification) state

let private apply action = act action >> fst

let private openDetail target =
    detail (DetailAction.Open target) >> fst

let private field key value =
    apply (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SetFieldText(PanelField.Detail key, value)))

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
    | actual -> failtestf "Expected one settings update, got %A" actual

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
        version = source.version + "-saved" }

let private config snapshot =
    ClientState.create "/work" "draft"
    |> act (ClientAction.OpenPanel PanelKind.Settings)
    |> fun (opened, effects) ->
        let id = sent effects |> List.exactlyOne |> Request.id
        receive (Notification.Settings(id, snapshot)) opened |> fst

let private save state =
    let saving, effects = detail DetailAction.Save state
    saving, settingsUpdate effects

let private refuse id code reason state =
    receive
        (Notification.Problem
            { id = Some id
              session = None
              code = code
              text = reason })
        state
    |> fst

let private example = SettingsFixtures.defaults

let private session id parent root state =
    { instance = "instance"
      session = id
      selector = id
      title = Some id
      preview = ""
      parent = parent
      root = root
      profile = Some "reviewer"
      workspace_write = Some true
      head = None
      state = state
      stepping = false
      question = None
      binding =
        { provider = Some "openai"
          model = "echo"
          reasoning_effort = None
          workdir = "/work"
          tools = []
          permission_mode = SessionPermissionMode.Auto }
      budget_limit = None
      tokens_charged = 0L
      context =
        { estimated_tokens = None
          window_tokens = 4096L } }

let private listed snapshot =
    { snapshot = snapshot
      activity = ""
      priority = 0L
      last_activity = 0L }

let tests =
    testList
        "client management/unit"
        [ testCase "provider CRUD updates both model references in the same versioned write"
          <| fun () ->
              let snapshot =
                  { example with
                      config =
                          { example.config with
                              classifier_model = example.config.model } }

              let providers =
                  config snapshot
                  |> openDetail (SettingsDetail.Collection SettingsCollection.Providers)

              let editing =
                  providers
                  |> openDetail (SettingsDetail.Provider(Some "openai"))
                  |> field (DetailFieldId.Provider ProviderField.Name) "primary"

              let saving, (id, version, patch) = save editing
              Expect.equal version snapshot.version "uses the version at open"
              let renamed = snapshotWith patch snapshot
              Expect.equal (renamed.config.providers.Value |> Map.keys |> Seq.toList) [ "primary" ] "provider renamed"
              Expect.equal renamed.config.model.Value.provider "primary" "default follows rename"
              Expect.equal renamed.config.classifier_model.Value.provider "primary" "classifier follows rename"

              let refused = refuse id ProblemCode.Refused "The configuration changed." saving
              Expect.equal refused.panel.Value.scope editing.panel.Value.scope "host refusal keeps editing page"

              Expect.equal
                  (DetailForms.read refused.panel.Value (DetailFieldId.Provider ProviderField.Name))
                  "primary"
                  "host refusal keeps edited fields"

              Expect.equal refused.panel.Value.notice (Some "The configuration changed.") "host error is inline"

              let updated, _ = receive (Notification.Settings(id, renamed)) saving

              Expect.equal
                  updated.panel.Value.scope
                  providers.panel.Value.scope
                  "successful save returns to provider list"

              let adding =
                  updated
                  |> openDetail (SettingsDetail.Provider None)
                  |> fields
                      [ (DetailFieldId.Provider ProviderField.Name), "subscriber"
                        (DetailFieldId.Provider ProviderField.Kind), "chatgpt"
                        (DetailFieldId.Provider ProviderField.KeyEnvironment), "DISCARDED"
                        (DetailFieldId.Provider ProviderField.AuthFile), "/work/auth.json" ]

              let saving, (id, _, patch) = save adding
              let added = snapshotWith patch renamed
              Expect.hasLength (Map.toList added.config.providers.Value) 2 "both named providers are retained"

              Expect.equal
                  added.config.providers.Value["subscriber"]
                  { kind = "chatgpt"
                    key_env = None
                    base_url = None
                    auth_file = Some "/work/auth.json" }
                  "ChatGPT saves only its own credentials fields"

              let updated, _ = receive (Notification.Settings(id, added)) saving
              let _, effects = detail (DetailAction.RemoveProvider "primary") updated
              let _, version, patch = settingsUpdate effects
              Expect.equal version added.version "collection picks up the new version"

              Expect.equal
                  patch
                  [ ConfigurationSection.Providers(
                        Some(Map.filter (fun key _ -> key = "subscriber") added.config.providers.Value)
                    )
                    ConfigurationSection.Model None
                    ConfigurationSection.ClassifierModel None ]
                  "removal clears both references atomically"

          testCase "default and classifier forms validate limits and clear independently"
          <| fun () ->
              for classifier in [ false; true ] do
                  let editing =
                      config example
                      |> openDetail (SettingsDetail.Model classifier)
                      |> fields
                          [ (DetailFieldId.Model ModelField.Provider), "openai"
                            (DetailFieldId.Model ModelField.Model), "review"
                            (DetailFieldId.Model ModelField.ReasoningEffort), "high"
                            (DetailFieldId.Model ModelField.ContextWindow), "4096"
                            (DetailFieldId.Model ModelField.MaxTokens), "4096" ]

                  let invalid, effects = detail DetailAction.Save editing
                  Expect.isEmpty effects "invalid context sends no request"
                  Expect.isSome invalid.panel.Value.notice "validation is inline"

                  let _, (_, _, patch) =
                      invalid |> field (DetailFieldId.Model ModelField.MaxTokens) "1024" |> save

                  let section =
                      if classifier then
                          ConfigurationSection.ClassifierModel
                      else
                          ConfigurationSection.Model

                  Expect.equal
                      patch
                      [ section (
                            Some
                                { provider = "openai"
                                  model = "review"
                                  reasoning_effort = Some "high"
                                  context_window = Some 4096L
                                  max_tokens = Some 1024L }
                        ) ]
                      "complete model"

                  let _, effects = detail DetailAction.ClearModel editing
                  let _, _, clear = settingsUpdate effects
                  Expect.equal clear [ section None ] "clear only selected model"

                  for window, tokens, expectedWindow, expectedTokens in
                      [ "", "200000", None, Some 200_000L; "4096", "", Some 4096L, None ] do
                      let _, (_, _, patch) =
                          editing
                          |> fields
                              [ (DetailFieldId.Model ModelField.ContextWindow), window
                                (DetailFieldId.Model ModelField.MaxTokens), tokens ]
                          |> save

                      Expect.equal
                          patch
                          [ section (
                                Some
                                    { provider = "openai"
                                      model = "review"
                                      reasoning_effort = Some "high"
                                      context_window = expectedWindow
                                      max_tokens = expectedTokens }
                            ) ]
                          "an omitted limit is resolved against the host model catalog"

          testCase "permissions and shell preserve other settings and submit line lists"
          <| fun () ->
              let initial =
                  { ConfigForms.emptyPermissions with
                      mode = Some "ask"
                      allow_unsandboxed = Some false
                      deny = Some [ "shell(rm *)" ] }

              let snapshot =
                  { example with
                      config =
                          { example.config with
                              permissions = Some initial } }

              let settings = config snapshot

              let _, effects =
                  act (ClientAction.StepSetting(PanelField.SettingsRow SettingsRowId.GlobalPermissionMode, 2)) settings

              let _, _, mode = settingsUpdate effects

              Expect.equal
                  mode
                  [ ConfigurationSection.Permissions(Some { initial with mode = Some "bypass" }) ]
                  "change mode only"

              for group in [ RuleGroup.Allow; RuleGroup.Ask; RuleGroup.Deny ] do
                  let _, (_, _, patch) =
                      settings
                      |> openDetail (SettingsDetail.Rules group)
                      |> field DetailFieldId.Rules "read(/work/*)\r\n\r\nshell(git status)"
                      |> save

                  let expected =
                      ConfigForms.setRules group (Some [ "read(/work/*)"; "shell(git status)" ]) initial

                  Expect.equal patch [ ConfigurationSection.Permissions(Some expected) ] "writes one rules group"

              let _, (_, _, toggled) =
                  settings
                  |> openDetail (SettingsDetail.Rules RuleGroup.Allow)
                  |> field DetailFieldId.AllowUnsandboxed "true"
                  |> save

              Expect.equal
                  toggled
                  [ ConfigurationSection.Permissions(
                        Some
                            { initial with
                                allow = Some []
                                allow_unsandboxed = Some true }
                    ) ]
                  "editing host scope preserves deny rules and mode"

              let _, (_, _, patch) =
                  settings
                  |> openDetail SettingsDetail.Shell
                  |> field DetailFieldId.ShellPassEnv "ONE\nTWO"
                  |> save

              Expect.equal
                  patch
                  [ ConfigurationSection.Shell(Some { pass_env = Some [ "ONE"; "TWO" ] }) ]
                  "writes shell whitelist"

          testCase "MCP forms encode only the selected transport and authentication"
          <| fun () ->
              let collection =
                  config example |> openDetail (SettingsDetail.Collection SettingsCollection.Mcp)

              let stdio =
                  collection
                  |> openDetail (SettingsDetail.Mount None)
                  |> fields
                      [ (DetailFieldId.Mount MountField.Prefix), "local"
                        (DetailFieldId.Mount MountField.Command), "/work/server"
                        (DetailFieldId.Mount MountField.Arguments), "--flag\n\"\"\n\"two\\nlines\""
                        (DetailFieldId.Mount MountField.Environment), "SERVER_KEY"
                        (DetailFieldId.Mount MountField.Url), "https://ignored.test" ]

              let saving, (id, _, patch) = save stdio
              let snapshot = snapshotWith patch example
              let mount = List.exactlyOne snapshot.config.mcp.Value
              Expect.equal mount.command (Some "/work/server") "stdio command"
              Expect.equal mount.args (Some [ "--flag"; ""; "two\nlines" ]) "argument lines round trip exactly"
              Expect.equal mount.env (Some [ "SERVER_KEY" ]) "stdio environment whitelist"
              Expect.isNone mount.url "stdio omits URL"
              Expect.isNone mount.auth "stdio omits auth"

              let collection, _ =
                  receive
                      (Notification.Settings(
                          id,
                          { snapshot with
                              restart_required = true }
                      ))
                      saving

              for kind, auth in
                  [ "none", None
                    "env", Some { env = Some "TOKEN"; file = None }
                    "file",
                    Some
                        { env = None
                          file = Some "/work/token" } ] do
                  let _, (_, _, patch) =
                      collection
                      |> openDetail (SettingsDetail.Mount(Some 0))
                      |> fields
                          [ (DetailFieldId.Mount MountField.Transport), "http"
                            (DetailFieldId.Mount MountField.Url), "https://example.test/mcp"
                            (DetailFieldId.Mount MountField.Auth), kind
                            (DetailFieldId.Mount MountField.AuthEnvironment), "TOKEN"
                            (DetailFieldId.Mount MountField.TokenFile), "/work/token"
                            (DetailFieldId.Mount MountField.Required), "true" ]
                      |> save

                  let mount = (snapshotWith patch snapshot).config.mcp.Value |> List.exactlyOne

                  Expect.equal
                      mount
                      { prefix = "local"
                        required = Some true
                        auth = auth
                        command = None
                        args = None
                        env = None
                        url = Some "https://example.test/mcp" }
                      "HTTP sends one authentication shape and no stdio fields"

              let _, effects = detail (DetailAction.RemoveMount 0) collection
              let _, _, patch = settingsUpdate effects
              Expect.equal patch [ ConfigurationSection.Mcp(Some []) ] "removing the last mount clears the collection"

          testCase "ordered hooks support add edit move and delete with no matcher on stop"
          <| fun () ->
              for group in [ HookGroup.PreToolUse; HookGroup.PostToolUse; HookGroup.Stop ] do
                  let first =
                      { command = "first"
                        matcher = None
                        timeout_ms = None }

                  let value = ConfigForms.setHooks group (Some [ first ]) ConfigForms.emptyHooks

                  let snapshot =
                      { example with
                          config =
                              { example.config with
                                  hooks = Some value } }

                  let collection =
                      config snapshot
                      |> openDetail (SettingsDetail.Collection(SettingsCollection.Hooks group))

                  let creating = collection |> openDetail (SettingsDetail.Hook(group, None))

                  Expect.equal
                      (creating.panel.Value.editors.ContainsKey(PanelField.Detail(DetailFieldId.Hook HookField.Matcher)))
                      (group <> HookGroup.Stop)
                      "stop form omits matcher"

                  let saving, (id, _, patch) =
                      creating
                      |> fields
                          [ (DetailFieldId.Hook HookField.Command), "second"
                            (DetailFieldId.Hook HookField.Matcher), "edit*"
                            (DetailFieldId.Hook HookField.Timeout), "5000" ]
                      |> save

                  let second =
                      { command = "second"
                        timeout_ms = Some 5000L
                        matcher = if group = HookGroup.Stop then None else Some "edit*" }

                  let updated = snapshotWith patch snapshot

                  Expect.equal
                      (ConfigForms.hookList group updated.config)
                      [ first; second ]
                      "append maintains order and matcher rules"

                  let collection, _ = receive (Notification.Settings(id, updated)) saving

                  let _, (_, _, patch) =
                      collection
                      |> openDetail (SettingsDetail.Hook(group, Some 0))
                      |> field (DetailFieldId.Hook HookField.Command) "edited"
                      |> save

                  Expect.equal
                      (ConfigForms.hookList group (snapshotWith patch updated).config)
                      [ { first with command = "edited" }; second ]
                      "editing preserves index"

                  let _, effects = detail (DetailAction.MoveHook(group, 1, -1)) collection
                  let _, _, patch = settingsUpdate effects

                  Expect.equal
                      (ConfigForms.hookList group (snapshotWith patch updated).config)
                      [ second; first ]
                      "reorder on the host"

                  let _, effects = detail (DetailAction.RemoveHook(group, 0)) collection
                  let _, _, patch = settingsUpdate effects

                  Expect.equal
                      (ConfigForms.hookList group (snapshotWith patch updated).config)
                      [ second ]
                      "delete leaves the other entries"

          testCase "stale MCP and hook indices leave the collection unchanged"
          <| fun () ->
              let group = HookGroup.Stop

              let mount =
                  { prefix = "local"
                    required = None
                    auth = None
                    command = Some "server"
                    args = None
                    env = None
                    url = None }

              let hook =
                  { command = "check"
                    timeout_ms = None
                    matcher = None }

              let snapshot =
                  snapshotWith
                      [ ConfigurationSection.Mcp(Some [ mount ])
                        ConfigForms.hookSection group example.config [ hook ] ]
                      example

              let settings = config snapshot

              let mounts =
                  settings |> openDetail (SettingsDetail.Collection SettingsCollection.Mcp)

              let hooks =
                  settings
                  |> openDetail (SettingsDetail.Collection(SettingsCollection.Hooks group))

              for index in [ -1; 1 ] do
                  let mountForm = SettingsDetail.Mount(Some index)
                  let hookForm = SettingsDetail.Hook(group, Some index)

                  for collection, actions in
                      [ mounts, [ DetailAction.RemoveMount index; DetailAction.Open mountForm ]
                        hooks,
                        [ DetailAction.RemoveHook(group, index)
                          DetailAction.MoveHook(group, index, -index)
                          DetailAction.MoveHook(group, 0, index)
                          DetailAction.Open hookForm ] ] do
                      for action in actions do
                          let next, effects = detail action collection
                          Expect.isEmpty effects "stale actions send no settings update"
                          Expect.equal next.panel collection.panel "stale actions keep the current collection"

                  for stale, newItem in
                      [ mountForm, SettingsDetail.Mount None
                        hookForm, SettingsDetail.Hook(group, None) ] do
                      let fields target =
                          ConfigForms.seedValues target (Some snapshot) DraftSetup.empty

                      Expect.equal (fields stale) (fields newItem) "a missing item safely falls back to unseeded fields"

                  Expect.equal
                      (ConfigForms.replace (Some index) "edited" [ "original" ])
                      [ "original" ]
                      "stale edits preserve the list"

          testCase "reconnect refreshes the open collection before its next write"
          <| fun () ->
              let group = HookGroup.Stop

              let collection =
                  config example
                  |> openDetail (SettingsDetail.Collection(SettingsCollection.Hooks group))

              let disconnected, _ =
                  ClientTransition.update 0L (ClientEvent.Disconnected "lost connection") collection

              let reconnecting, effects =
                  ClientTransition.update 0L ClientEvent.Reconnected disconnected

              let id =
                  match sent effects with
                  | [ Request.Settings(id, SettingsRequest.Get None) ] -> id
                  | actual -> failtestf "Expected a collection refresh, got %A" actual

              let hook =
                  { command = "added while disconnected"
                    timeout_ms = None
                    matcher = None }

              let updated =
                  snapshotWith [ ConfigForms.hookSection group example.config [ hook ] ] example

              let refreshed, _ = receive (Notification.Settings(id, updated)) reconnecting
              Expect.equal refreshed.panel.Value.settings (Some updated) "the active collection shows the refresh"

              let _, effects = detail (DetailAction.RemoveHook(group, 0)) refreshed
              let _, version, patch = settingsUpdate effects
              Expect.equal version updated.version "the edit uses the refreshed version"
              Expect.equal patch [ ConfigForms.hookSection group updated.config [] ] "the edit uses the refreshed list"

          testCase "first message carries the full draft setup and validates instruction bytes"
          <| fun () ->
              let settings = config example

              let profiles, effects =
                  detail (DetailAction.Open(SettingsDetail.SessionProfile [])) settings

              let id =
                  match sent effects with
                  | [ Request.Profile(id, ProfileRequest.List) ] -> id
                  | actual -> failtestf "Expected profiles list, got %A" actual

              let choosing, _ =
                  receive (Notification.Profile(id, ProfileReply.Listed [ "reviewer" ])) profiles

              let ready, _ = detail (DetailAction.SetSessionProfile(Some "reviewer")) choosing
              let ready, _ = detail DetailAction.ToggleRawPrompt ready

              let ready, _ =
                  detail (DetailAction.SetSessionPermission SessionPermissionMode.Bypass) ready

              let editing = ready |> openDetail SettingsDetail.Instructions

              let refused, effects =
                  editing
                  |> field DetailFieldId.Instructions (String.replicate 23000 "界")
                  |> detail DetailAction.Save

              Expect.isEmpty effects "oversize text never reaches the host"
              Expect.isSome refused.panel.Value.notice "byte limit shown"

              let instructions = "First line\n第二行"

              let ready, _ =
                  refused
                  |> field DetailFieldId.Instructions instructions
                  |> detail DetailAction.Save

              let tools =
                  ready
                  |> openDetail SettingsDetail.SessionTools
                  |> field (DetailFieldId.SessionTools ToolSelectionField.Mode) "list"

              let chat, _ = detail DetailAction.Save tools
              Expect.equal (ClientState.conversation chat).setup.tools (Some []) "empty whitelist is explicit"

              let ready, _ =
                  chat
                  |> openDetail SettingsDetail.SessionTools
                  |> field (DetailFieldId.SessionTools ToolSelectionField.Names) "probe\nrun"
                  |> detail DetailAction.Save

              let _, effects =
                  ready
                  |> apply ClientAction.ClosePanel
                  |> apply (ClientAction.InsertComposerText "hello")
                  |> act ClientAction.ComposerEnter

              match sent effects with
              | [ Request.Message { target = MessageTarget.Selector("draft", setup) } ] ->
                  Expect.equal
                      setup
                      { SessionSetup.empty with
                          workdir = Some "/work"
                          profile = Some "reviewer"
                          raw_prompt = Some true
                          instructions = Some instructions
                          permission_mode = Some SessionPermissionMode.Bypass
                          tools = Some [ "probe"; "run" ] }
                      "every creation-only selection reaches the wire"
              | actual -> failtestf "Expected draft admission, got %A" actual

          testCase "a profile draft can restore its inherited raw prompt"
          <| fun () ->
              let initial = config example

              for profile, expected in
                  [ Some "reviewer", [ Some true; Some false; None; Some true ]
                    None, [ Some true; Some false; Some true; Some false ] ] do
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
                              (ClientState.conversation next).setup.rawPrompt
                              raw
                              "raw prompt cycles through the applicable choices"

                          next)
                      start
                  |> ignore

          testCase "profile folder selection creates a fresh draft in the selected directory"
          <| fun () ->
              let active =
                  ClientState.create "/work" "original"
                  |> ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.Edit "reviewer"))

              let picker, effects = detail (DetailAction.StartProfile true) active

              let readId =
                  effects
                  |> List.pick (function
                      | ClientEffect.ReadPathPicker(id, PathPickerRead.Start(PathPickerKind.Folder, "/work", "/work")) ->
                          Some id
                      | _ -> None)

              let chosen =
                  ClientEvent.PathPickerRead(readId, Ok(PathPickerReadResult.Selected "/alternate"))

              let created, _ = ClientTransition.update 0L chosen picker
              let draft = ClientState.conversation created
              Expect.notEqual created.selected active.selected "the selected folder starts a new draft"
              Expect.equal draft.workdir "/alternate" "uses the chosen workdir"
              Expect.equal draft.setup.profile (Some "reviewer") "preserves the originating profile"
              Expect.isNone draft.session "no Session exists until message admission"
              Expect.isNone created.panel "returns to the conversation"

          testCase "Config can explicitly bind bypass for an existing Session"
          <| fun () ->
              let saved = session "root" None "root" SessionRunState.Idle

              let settings, _ =
                  ClientState.create "/work" "root" |> receive (Notification.Session saved)

              let settings =
                  ClientPanels.openPanel ((PanelState.tryCreate PanelKind.Settings |> Option.get)) settings

              let _, effects =
                  detail (DetailAction.SetSessionPermission SessionPermissionMode.Bypass) settings

              match sent effects with
              | [ Request.Control(_, ControlRequest.Bind("root", binding)) ] ->
                  Expect.equal
                      binding
                      { BindingRequest.empty with
                          permission_mode = Some SessionPermissionMode.Bypass }
                      "only the Permission mode binding changes"
              | actual -> failtestf "Expected permission mode bind, got %A" actual

          testCase "closed Sessions block cycling and direct permission changes"
          <| fun () ->
              let draft = ClientState.create "/work" "root"

              let closed, _ =
                  receive (Notification.Session(session "root" None "root" SessionRunState.Closed)) draft

              Expect.equal (ClientState.conversation closed).session (Some "root") "the selected Session has closed"

              Expect.isNone
                  (CommandAvailability.reason draft ClientAction.CyclePermissionMode)
                  "draft cycling is available"

              Expect.equal
                  (CommandAvailability.reason closed ClientAction.CyclePermissionMode)
                  (Some "This Session has ended.")
                  "closed Session cycling explains why it is unavailable"

              let _, effects = act ClientAction.CyclePermissionMode closed
              Expect.isEmpty (sent effects) "closed Session cycling sends no binding"

              let settings =
                  ClientPanels.openPanel ((PanelState.tryCreate PanelKind.Settings |> Option.get)) closed

              let _, effects =
                  detail (DetailAction.SetSessionPermission SessionPermissionMode.Bypass) settings

              Expect.isEmpty (sent effects) "direct Config action sends no binding"

          testCase "the Model picker keeps an existing named provider binding when changing models"
          <| fun () ->
              let initial = ClientState.create "/work" "root"

              let running, _ =
                  receive (Notification.Session(session "root" None "root" SessionRunState.Idle)) initial

              Expect.equal (ClientState.conversation running).provider (Some "openai") "the host has pinned a provider"

              let opened, effects = act ClientAction.OpenModelSettings running
              let id = sent effects |> List.exactlyOne |> Request.id
              let picker, _ = receive (Notification.Settings(id, example)) opened

              for picker, effort in
                  [ picker, None
                    act (ClientAction.ModelPicker(ModelPickerAction.StepEffort 1)) picker |> fst, Some(Some "low") ] do
                  let _, effects =
                      act (ClientAction.ModelPicker(ModelPickerAction.ApplyProvider(Some "openai", "new-model"))) picker

                  let bindings =
                      sent effects
                      |> List.choose (function
                          | Request.Control(_, ControlRequest.Bind("root", binding)) -> Some binding
                          | _ -> None)

                  Expect.equal
                      bindings
                      [ { BindingRequest.empty with
                            model = Some "new-model"
                            reasoning_effort = effort } ]
                      "same-provider selection omits the provider field"

          testCase "successful Profiles and Host Status retries resolve their previous refusal"
          <| fun () ->
              let initial = ClientState.create "/work" "draft"

              for panel, reply in
                  [ PanelKind.Profiles, fun id -> Notification.Profile(id, ProfileReply.Listed [ "reviewer" ])
                    PanelKind.Status, fun id -> Notification.HostStatus(id, QueryResponseFixtures.hostStatus) ] do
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
              let opened, effects = act (ClientAction.OpenPanel PanelKind.Sessions) draft
              let id = sent effects |> List.exactlyOne |> Request.id

              let browsing, _ =
                  receive
                      (Notification.Sessions(
                          id,
                          { entries = [ listed root ]
                            cursor = None }
                      ))
                      opened

              let confirming, _ = detail (DetailAction.ConfirmSessionDelete "root") browsing
              let deleting, effects = detail DetailAction.DeleteSession confirming
              let id = sent effects |> List.exactlyOne |> Request.id

              let failed = refuse id ProblemCode.ActiveSubtree "Force is required." deleting

              Expect.isNonEmpty failed.feedback.conditions "the original refusal is visible"
              let deleting, effects = detail DetailAction.DeleteSession failed
              let id = sent effects |> List.exactlyOne |> Request.id
              let recovered, _ = receive (Notification.Deleted(id, "root", 2)) deleting
              Expect.equal recovered.selected draft.selected "the originating draft survives deletion"
              Expect.isEmpty recovered.feedback.conditions "the preceding refusal is resolved"
              Expect.equal recovered.notice (Some "Deleted 2 session(s).") "the success notice is visible"

          testCase "closed deletion escalates through confirmation and evicts the selected subtree"
          <| fun () ->
              let root = session "root" None "root" SessionRunState.Closed
              let child = session "child" (Some "root") "root" SessionRunState.Running
              let survivor = session "other" None "other" SessionRunState.Idle
              let start = ClientState.create "/work" "draft"

              let start =
                  { start with
                      sessions = Map.ofList [ "root", root; "child", child; "other", survivor ]
                      records = Map.ofList [ "child", SessionRecords.empty ]
                      attention = Set.singleton "child" }
                  |> ClientConversations.change "draft" (fun view ->
                      ({ view with
                          shellRunning = Some "local-shell" }
                       |> ConversationState.bind ("child")))

              let loading, effects = act (ClientAction.OpenPanel PanelKind.Sessions) start
              let id = sent effects |> List.exactlyOne |> Request.id

              let browsing, _ =
                  receive
                      (Notification.Sessions(
                          id,
                          { entries = List.map listed [ root; child; survivor ]
                            cursor = None }
                      ))
                      loading

              let confirming, effects = detail (DetailAction.ConfirmSessionDelete "root") browsing
              Expect.isEmpty effects "opening confirmation never deletes"

              let deleting, effects = detail DetailAction.DeleteSession confirming

              let id =
                  match sent effects with
                  | [ Request.DeleteSession(id, "root", false) ] -> id
                  | actual -> failtestf "Expected non-forced deletion, got %A" actual

              let unrelated =
                  refuse id ProblemCode.Refused "The Session or a descendant is still open or active." deleting

              Expect.equal
                  unrelated.panel.Value.sessions.Value.deletion
                  confirming.panel.Value.sessions.Value.deletion
                  "English prose cannot change the confirmation kind"

              let retry =
                  refuse
                      id
                      ProblemCode.ActiveSubtree
                      "The Session or a descendant is still open or active. Stop it first or pass --force."
                      deleting

              Expect.equal
                  retry.panel.Value.sessions.Value.deletion
                  (Some(SessionDeletion.ForceSubtree "root"))
                  "upgrade needs a distinct confirmation"

              let deleting, effects = detail DetailAction.DeleteSession retry

              let id =
                  match sent effects with
                  | [ Request.DeleteSession(id, "root", true) ] -> id
                  | actual -> failtestf "Expected forced subtree deletion, got %A" actual

              let next, interrupted = receive (Notification.Deleted(id, "root", 2)) deleting

              Expect.contains
                  interrupted
                  (ClientEffect.InterruptShell "local-shell")
                  "local shell work is interrupted with its deleted conversation"

              let afterOutput, _ =
                  ClientTransition.update 0L (ClientEvent.ShellOutput("draft", "local-shell", "late output")) next

              let finished =
                  { command = "probe"
                    directory = "/work"
                    stdout = "late"
                    stderr = ""
                    exitCode = Some 0
                    interrupted = false
                    truncated = false
                    captured = true
                    screenOmitted = false
                    partial = false
                    problem = None }

              let afterShell, effects =
                  ClientTransition.update
                      0L
                      (ClientEvent.ShellFinished("draft", "local-shell", true, finished))
                      afterOutput

              Expect.isEmpty effects "late shell completion cannot send to a deleted Session"

              Expect.isFalse
                  (afterShell.conversations.ContainsKey "draft")
                  "late shell events cannot re-create the deleted chat"

              Expect.equal (Map.keys next.sessions |> Seq.toList) [ "other" ] "only the surviving session is cached"
              Expect.isFalse (next.conversations.ContainsKey "draft") "old selected conversation is evicted"
              Expect.isNone (ClientState.conversation next).session "selection lands on a fresh draft"
              Expect.isEmpty next.records "descendant records are gone"
              Expect.isEmpty next.attention "descendant attention is cleared"
              Expect.isNone next.panel "old panels cannot retain the deleted conversation"

              let confirming, _ = detail (DetailAction.ConfirmSessionDelete "child") browsing

              Expect.equal
                  confirming.panel.Value.sessions.Value.deletion
                  (Some(SessionDeletion.Confirm("child", true)))
                  "open sessions require forced confirmation immediately" ]
