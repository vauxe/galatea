module Galatea.App.ClientSettingsTests

open Galatea.App.Common
open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open Expecto
open Galatea.App
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.Transport

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private request (text: string) =
    use json = JsonDocument.Parse text in json.RootElement.Clone()

let private act action state =
    ClientTransition.update (ClientEvent.Act action) state

let private receive id settings state =
    ClientTransition.update (ClientEvent.Received(Notification.Settings(id, settings))) state
    |> fst

let private panelSettings (state: ClientSnapshot) = state.panel |> Option.bind _.settings

let private edit name value state =
    act (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.EditSetting(PanelField.Default name, value))) state
    |> fst

let private editedValue name (state: ClientSnapshot) =
    ClientState.pageText (PanelField.Default name) "" state

let private sent effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.Settings(id, request)) -> Some(id, request)
        | _ -> None)

let private refresh snapshot state =
    let pending, effects = act (ClientAction.OpenPanel PanelKind.Settings) state

    let id, _ = sent effects

    (ClientTransition.update) (ClientEvent.Received(Notification.Settings(id, snapshot))) pending
    |> fst

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-client-settings-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private integrationTests =
    testList
        "integration"
        [ testCase "reload notices fit a valid settings snapshot within the wire budget"
          <| fun () ->
              temporary (fun root ->
                  let service = ClientSettings.State(root, Config.parse "{}" |> ok)
                  let snapshot = SettingsFixtures.defaults
                  let notices = "First mount failed" :: List.replicate 300 (String('界', 4_000))
                  let bounded = service.WithReloadNotices(snapshot, notices) |> ok
                  let bytes = HostJson.serializeToUtf8Bytes bounded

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

          testCase "full settings updates are atomic, versioned, and track loaded MCP configuration"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "config.json")
                  File.WriteAllText(path, "{}")
                  let state = ClientSettings.State(root, Config.load root |> ok)

                  let get () = state.Get None |> ok
                  let before = get ()

                  let update version values =
                      let wire =
                          """{"kind":"settings","id":"u","operation":"update","expected_version":"""
                          + JsonSerializer.Serialize version
                          + ""","values":"""
                          + values
                          + "}"

                      match Protocol.decode ClientLimits.maxObjectUtf8Bytes wire with
                      | Ok(Request.Settings(_, SettingsRequest.Update(expected, sections))) ->
                          state.Update(expected, sections)
                      | Ok _ -> failtest "expected settings update"
                      | Error problem -> Error problem.text

                  let live =
                      """{"providers":{"a":{"kind":"openai","key_env":"KEY_A"},"b":{"kind":"anthropic","key_env":"KEY_B"}},
                          "model":{"provider":"a","model":"main"},"classifier_model":{"provider":"b","model":"review","max_tokens":1024},
                          "permissions":{"mode":"ask","deny":["shell(excluded)"]},"shell":{"pass_env":["TASK_SETTING"]},
                          "hooks":{"stop":[{"command":"true"}]}}"""

                  let configured = update before.version live |> ok
                  Expect.isFalse configured.restart_required "live sections apply together"
                  Expect.equal (get ()) configured "read returns the complete written config and metadata"
                  Expect.equal configured.config.providers.Value["b"].key_env (Some "KEY_B") "credential reference"
                  Expect.contains configured.provider_models["a"] "main" "main choice tagged with provider"
                  Expect.contains configured.provider_models["b"] "review" "classifier choice tagged with provider"
                  Expect.equal state.Current.classifierModel.Value.provider "b" "classifier uses named provider"
                  Expect.equal state.Current.permissions.mode Galatea.Agent.PermissionMode.Ask "permission snapshot"
                  Expect.equal state.Current.passEnvironment (set [ "TASK_SETTING" ]) "shell snapshot"
                  Expect.equal state.Current.hooks.stop.Head.command "true" "hook snapshot"

                  let original = File.ReadAllText path
                  Expect.isError (update before.version live) "stale version is refused"

                  for invalid in
                      [ """{"providers":{"a":{"kind":"openai","api_key":"secret"}}}"""
                        """{"providers":{"a":{"kind":"openai","key_env":"invalid name"}}}"""
                        """{"providers":null,"shell":{"pass_env":["OTHER"]}}"""
                        """{"model":{"provider":"a","model":"main","context_window":10}}"""
                        """{"shell":{"pass_env":["A","A"]}}"""
                        """{"shell":{"pass_env":{"VAR":"secret"}}}"""
                        """{"mcp":[{"prefix":"bad","url":"https://example.test","env":["X"]}]}""" ] do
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
                  state.MarkMcpLoaded state.Current.mcp
                  Expect.isFalse (get ()).restart_required "successful activation clears the flag"
                  let removed = update added.version """{"mcp":null,"classifier_model":null}""" |> ok
                  Expect.isTrue removed.restart_required "removal must also be applied"
                  state.MarkMcpLoaded state.Current.mcp
                  Expect.isFalse (get ()).restart_required "the running mount list is now empty"
                  Expect.isNone state.Current.classifierModel "null clears classifier"
                  Expect.equal removed.config.model configured.config.model "main binding remains")

          testCaseTask "two clients with one version cannot both replace configuration"
          <| fun () ->
              task {
                  let directory = Directory.CreateTempSubdirectory("galatea-settings-race-")
                  use start = new ManualResetEventSlim()

                  try
                      File.WriteAllText(Config.configurationPath directory.FullName, "{}")

                      let state =
                          ClientSettings.State(directory.FullName, Config.load directory.FullName |> ok)

                      let before = state.Get None |> ok

                      let update name =
                          System.Threading.Tasks.Task.Run(fun () ->
                              start.Wait()

                              state.Update(
                                  before.version,
                                  [ ConfigurationSection.Shell(Some { pass_env = Some [ name ] }) ]
                              ))

                      let first, second = update "FIRST", update "SECOND"
                      start.Set()
                      let! results = System.Threading.Tasks.Task.WhenAll(first, second)
                      let winner = results |> Array.choose Result.toOption |> Array.exactlyOne
                      Expect.equal (state.Get None |> ok) winner "file and receipt agree"
                      Expect.equal state.Current.document winner.config "live configuration agrees with the winner"
                  finally
                      directory.Delete true
              }

          testCase "update refuses a malformed file and preserves its bytes"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "config.json")
                  let original = """{"model":[]}"""
                  File.WriteAllText(path, original)
                  let state = ClientSettings.State(root, Config.parse "{}" |> ok)
                  let response = state.Update("v", [ ConfigurationSection.Model None ])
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
                  let before = state.Get None |> ok

                  let switch before name =
                      match SettingsFixtures.update before [ SettingEdit.Provider(Some name) ] with
                      | SettingsRequest.Update(expected, sections) -> state.Update(expected, sections) |> ok
                      | _ -> failtest "expected update"

                  let chatgpt = switch before "chatgpt"
                  Expect.equal chatgpt.saved.Value.provider "chatgpt" "preset selected"
                  Expect.isSome chatgpt.saved.Value.auth_file "uses the OAuth credential reference"

                  Expect.equal
                      chatgpt.config.providers.Value["gateway"]
                      before.config.providers.Value["gateway"]
                      "custom endpoint and key name retained"

                  let gateway = switch chatgpt "gateway"
                  Expect.equal gateway.saved.Value.base_url "https://example.test" "existing named endpoint reused"
                  Expect.equal gateway.saved.Value.key_env (Some "GATEWAY_KEY") "existing credential reference reused")
          testCase "a refreshed panel keeps the edit's original version until the user retries a refusal"
          <| fun () ->
              temporary (fun root ->
                  File.WriteAllText(
                      Path.Combine(root, "config.json"),
                      """{"providers":{"openai":{"kind":"openai","key_env":"TEST_API_KEY"}},"model":{"provider":"openai","model":"first"}}"""
                  )

                  let effective = Config.load root |> ok

                  let read () =
                      SettingsFixtures.handle root effective (SettingsRequest.Get None) |> ok

                  let first = read ()
                  let field = PanelField.Default SettingField.Model

                  let editor =
                      (Galatea.Terminal.TextEditor "my").Insert("-edit").SetCursor(2).SetCursor(4, true)

                  let editing =
                      ClientState.create root "main"
                      |> refresh first
                      |> edit SettingField.Model editor.Text
                      |> ClientPanelUpdate.update PanelOwner.Active (PanelAction.SetField(field, editor))

                  SettingsFixtures.handle
                      root
                      effective
                      (SettingsFixtures.update first [ SettingEdit.Model(Some "other-client") ])
                  |> ok
                  |> ignore

                  let latest = read ()
                  let refreshed = refresh latest editing
                  let saving, effects = act ClientAction.SubmitInlineSetting refreshed
                  let id, stale = sent effects

                  Expect.equal
                      stale
                      (SettingsRequest.Update(
                          first.version,
                          [ ConfigurationSection.Model(
                                Some
                                    { latest.config.model.Value with
                                        model = editor.Text }
                            ) ]
                      ))
                      "the background read cannot change the edit's expected version"

                  let reason =
                      match SettingsFixtures.handle root effective stale with
                      | Error reason -> reason
                      | Ok _ -> failtest "the backend must reject the stale version"

                  Expect.equal saving.panel.Value.editors[field] editor "sending retains the editor"

                  Expect.equal
                      (Config.load root |> ok).model.Value.model
                      "other-client"
                      "a stale commit preserves the saved value"

                  let refused, effects =
                      ClientTransition.update
                          (ClientEvent.Received(
                              Notification.Problem
                                  { id = Some id
                                    session = None
                                    code = ProblemCode.Refused
                                    text = reason }
                          ))
                          saving

                  Expect.isEmpty effects "refusal does not retry automatically"
                  Expect.equal refused.notice (Some reason) "the refusal is visible"
                  Expect.equal refused.panel.Value.settingField (Some field) "the same field stays active"
                  Expect.equal refused.panel.Value.editors[field] editor "text, cursor, selection and undo survive"

                  let retrying, effects = act ClientAction.SubmitInlineSetting refused
                  let retryId, current = sent effects

                  Expect.equal
                      current
                      (SettingsFixtures.update latest [ SettingEdit.Model(Some editor.Text) ])
                      "explicit retry uses the refreshed version"

                  let confirmed =
                      receive retryId (SettingsFixtures.handle root effective current |> ok) retrying

                  Expect.equal (Config.load root |> ok).model.Value.model editor.Text "the retry reaches disk"
                  Expect.isNone confirmed.panel.Value.settingField "the correlated reply closes the edit"
                  Expect.isFalse (confirmed.panel.Value.editors.ContainsKey field) "the saved field editor is removed")
          testCase "repeated save clicks produce one write and retain its successful receipt"
          <| fun () ->
              temporary (fun root ->
                  File.WriteAllText(
                      Path.Combine(root, "config.json"),
                      """{"providers":{"openai":{"kind":"openai","key_env":"TEST_API_KEY"}},"model":{"provider":"openai","model":"first"}}"""
                  )

                  let effective = Config.load root |> ok

                  let backend request =
                      SettingsFixtures.handle root effective request |> ok

                  let snapshot = backend (SettingsRequest.Get None)

                  let settings, effects =
                      act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create root "main")

                  let loaded = receive (sent effects |> fst) snapshot settings
                  let editing = edit SettingField.Model "chosen" loaded
                  let saving, effects = act ClientAction.SubmitInlineSetting editing
                  let id, request = sent effects
                  let repeated, duplicate = act ClientAction.SubmitInlineSetting saving
                  Expect.isEmpty duplicate "the existing write owns confirmation"
                  Expect.isTrue repeated.pending[id].current "repeated Apply cannot obsolete the write"
                  let written = backend request
                  let accepted = receive id written repeated
                  Expect.equal (Config.load root |> ok).model.Value.model "chosen" "the one write reached disk"

                  Expect.equal
                      (panelSettings accepted
                       |> Option.map (fun settings -> settings.saved.Value.model))
                      (Some "chosen")
                      "the acknowledged value reaches the view"

                  Expect.isNone accepted.panel.Value.settingField "the unchanged submitted draft retires"

                  Expect.isNone accepted.notice "no false conflict remains"

                  Expect.equal
                      accepted.panel.Value.notice
                      (Some "Configuration saved")
                      "the successful receipt stays visible")
          testCase "saved configuration reaches returning editors despite an overlapping failed refresh"
          <| fun () ->
              for covered in [ false; true ] do
                  temporary (fun root ->
                      File.WriteAllText(
                          Path.Combine(root, "config.json"),
                          """{"providers":{"openai":{"kind":"openai","key_env":"TEST_API_KEY"}},"model":{"provider":"openai","model":"first"}}"""
                      )

                      let effective = Config.load root |> ok

                      let backend request =
                          SettingsFixtures.handle root effective request |> ok

                      let snapshot = backend (SettingsRequest.Get None)

                      let opened, effects =
                          act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create root "main")

                      let loaded = receive (sent effects |> fst) snapshot opened

                      let editing =
                          if covered then
                              let help = act (ClientAction.OpenPanel PanelKind.Help) loaded |> fst
                              let settings, effects = act (ClientAction.OpenPanel PanelKind.Settings) help
                              receive (sent effects |> fst) snapshot settings
                          else
                              loaded

                      let saving, effects =
                          editing
                          |> edit SettingField.Model "chosen"
                          |> act ClientAction.SubmitInlineSetting

                      let saveId, request = sent effects

                      let refreshing, effects = act (ClientAction.OpenPanel PanelKind.Settings) saving

                      let readId, _ = sent effects
                      let confirmed = receive saveId (backend request) refreshing

                      let failed =
                          ClientTransition.update
                              (ClientEvent.Received(
                                  Notification.Problem
                                      { id = Some readId
                                        session = None
                                        code = ProblemCode.Refused
                                        text = "Configuration read failed." }
                              ))
                              confirmed
                          |> fst

                      let returned =
                          if covered then
                              failed
                              |> act ClientAction.ClosePanel
                              |> fst
                              |> act ClientAction.ClosePanel
                              |> fst
                          else
                              failed

                      Expect.equal (Config.load root |> ok).model.Value.model "chosen" "the write reached disk"

                      Expect.equal
                          (returned.panel |> Option.map _.name)
                          (Some PanelKind.Settings)
                          "the original editor is visible"

                      Expect.equal
                          (panelSettings returned |> Option.map _.saved.Value.model)
                          (Some "chosen")
                          "the visible editor agrees with disk"

                      Expect.isNone returned.panel.Value.settingField "the submitted draft is confirmed"

                      Expect.isNone returned.notice "the obsolete refresh cannot report a new failure"

                      Expect.equal
                          returned.panel.Value.notice
                          (Some "Configuration saved")
                          "confirmation survives refresh and navigation") ]

let private filter text =
    act (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SetFieldText(PanelField.SettingsFilter, text)))
    >> fst

let private tryRenderedList (state: ClientSnapshot) dispatch =
    let panel = state.panel.Value

    let content =
        TerminalPanels.render
            dispatch
            (TerminalTheme.createForBackground None)
            state
            panel
            100
            35
            (fun _ -> failtest "Settings do not read the transcript")
            (fun _ _ -> failtest "Settings do not prepare the transcript")

    let bounds =
        { X = 0
          Y = 0
          Width = 100
          Height = 35 }

    let layout = UiLayout.arrange UiViewState.Empty "" content bounds bounds
    let key = PanelControlKey.list panel.name PanelListSlot.SettingsFields

    match UiLayout.tryFind (fun node -> node.Element.Key = key) layout with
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
        |> List.findIndex (fun row -> row.StartsWith(label + " ", StringComparison.Ordinal))

    spec.OnActivate index
    result

let private configurationTab (provider: ProviderKind option) =
    let directory = Path.GetFullPath(Path.GetTempPath())
    let path = Path.Combine(directory, "inspector.pmx")

    let initial =
        { ClientState.create directory "main" with
            preferences =
                { ClientPreferences.defaults with
                    avatar = Some(AvatarSettingFields.defaultsForModel path) } }

    let openTab, effects = act (ClientAction.OpenPanel PanelKind.Settings) initial
    let id, get = sent effects
    Expect.equal get (SettingsRequest.Get None) "Config loads the current version of Global settings"

    let defaults =
        match provider with
        | None -> SettingsFixtures.unconfigured
        | Some kind ->
            let defaults = SettingsFixtures.defaults

            let model =
                { defaults.config.model.Value with
                    provider = kind.key }

            let definition =
                { kind = kind.key
                  base_url = None
                  key_env =
                    if kind = ProviderKind.ChatGpt then
                        None
                    else
                        Some "TEST_KEY"
                  auth_file = None }

            { defaults with
                config =
                    { defaults.config with
                        providers = Some(Map.ofList [ kind.key, definition ])
                        model = Some model }
                saved =
                    Some
                        { defaults.saved.Value with
                            provider = kind.key
                            kind = kind } }

    receive id defaults openTab

let private unitTests =
    testList
        "unit"
        [ testCase "settings edits refuse a selected provider that is no longer configured"
          <| fun () ->
              let initial = SettingsFixtures.defaults

              let missing =
                  { initial with
                      config = { initial.config with providers = None } }

              Expect.equal
                  (SettingFields.patch missing [ SettingEdit.Model(Some "new") ])
                  (Error "Choose a configured provider.")
                  "the stale model selection is an ordinary refusal"

          testCase "the Inspector has three tabs and commands focus their primary controls"
          <| fun () ->
              let initial = ClientState.create "/project" "main"

              Expect.equal
                  InspectorDeck.tabs
                  [| PanelKind.Status, "Status"
                     PanelKind.Context, "Context"
                     PanelKind.Settings, "Config" |]
                  "the Inspector shows Status, Context, and Config in order"

              let state, _ = act (ClientAction.OpenPanel PanelKind.Status) initial

              Expect.equal
                  state.focusOrigin.key
                  (Some(PanelControlKey.button PanelKind.Status (PanelButton.Tab PanelKind.Status)))
                  "Status opens on its tab"

              let filterKey =
                  Some(PanelControlKey.entry PanelKind.Settings PanelField.SettingsFilter)

              let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) initial
              Expect.equal config.focusOrigin.key filterKey "Config opens on Filter"
              let switched, _ = act (ClientAction.SwitchPanel PanelKind.Settings) state

              Expect.equal
                  switched.focusOrigin.key
                  (Some(PanelControlKey.button PanelKind.Settings (PanelButton.Tab PanelKind.Settings)))
                  "switching to Config keeps focus on its tab"

              let returned, _ = act (ClientAction.SwitchPanel PanelKind.Status) switched
              Expect.equal returned.focusOrigin.key state.focusOrigin.key "switching back focuses the Status tab"

              let model, _ = act ClientAction.OpenModelSettings initial
              Expect.equal model.panel.Value.name PanelKind.ModelPicker "Model opens its own picker"

              Expect.equal
                  model.focusOrigin.key
                  (Some(PanelControlKey.list PanelKind.ModelPicker PanelListSlot.Main))
                  "Model focuses the list"

          testCase "Model applies to the draft with or without a versioned snapshot"
          <| fun () ->
              for connected, loaded in [ false, true; true, false; true, true ] do
                  let initial =
                      { ClientState.create "/project" "main" with
                          connected = connected }

                  let opened, effects = act ClientAction.OpenModelSettings initial

                  let picker =
                      if loaded && connected then
                          let id, _ = sent effects
                          receive id SettingsFixtures.defaults opened
                      elif loaded then
                          { opened with
                              conversationDefaults = Some SettingsFixtures.defaults }
                      else
                          opened

                  let ready, _ = act (ClientAction.ModelPicker(ModelPickerAction.StepEffort 1)) picker

                  let provider = ClientState.modelPickerProvider ready.panel.Value ready

                  let applied, effects =
                      act (ClientAction.ModelPicker(ModelPickerAction.ApplyProvider(provider, " custom "))) ready

                  let draft = ClientState.conversation applied

                  Expect.equal draft.model (Some "custom") "the draft uses the chosen model"
                  Expect.equal draft.effort (Some "low") "the draft uses the chosen effort"
                  Expect.isNone applied.panel "applying closes the picker"
                  Expect.isEmpty applied.feedback.conditions "applying to a draft needs no connection or settings read"

                  if loaded && connected then
                      Expect.equal
                          (sent effects |> snd)
                          (SettingsFixtures.update
                              SettingsFixtures.defaults
                              [ SettingEdit.Model(Some "custom"); SettingEdit.ReasoningEffort(Some "low") ])
                          "Enter also saves both defaults with the loaded version"
                  else
                      Expect.isEmpty effects "without a connection or version, the change is local"

          testCaseTask "Config dividers separate groups and preserve pointer and keyboard targeting"
          <| fun () ->
              task {
                  let state = configurationTab None
                  let width, height = 100, 47
                  let device = TestTerminalDevice(width, height)
                  let actions = Channel.CreateUnbounded<ClientAction>()

                  let view () =
                      ClientPresentationFixture.renderPanels
                          { dispatch = fun action -> actions.Writer.TryWrite action |> ignore
                            palette = TerminalTheme.createForBackground None }
                          state
                          width
                          height
                      |> Ui.inRegion FocusRegion.Panel

                  let app = UiApp(device, view)

                  let key =
                      { panel = PanelKind.Settings
                        slot = PanelListSlot.SettingsFields }

                  app.Focus(PanelControlKey.entry PanelKind.Settings PanelField.SettingsFilter)
                  use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                  let running = app.RunAsync cancellation.Token

                  let expectAction expected =
                      task {
                          let! ready =
                              Galatea.TestSupport.TestWait.Until(
                                  (fun () -> actions.Reader.TryPeek() |> fst),
                                  TimeSpan.FromSeconds 3.
                              )

                          if not ready then
                              failtestf "Expected %A with focus %A. Screen:\n%s" expected app.FocusedTarget device.Text

                          let! action = actions.Reader.ReadAsync cancellation.Token

                          Expect.equal
                              action
                              (ClientAction.PanelGesture(state.panel.Value.scope, [ expected ]))
                              "Config action"
                      }

                  let expectSelection (field: PanelField) =
                      expectAction (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SelectList(key, field.key)))

                  do!
                      Galatea.TestSupport.withAsyncCleanup
                          (fun () ->
                              task {
                                  let! ready =
                                      Galatea.TestSupport.TestWait.Until(
                                          (fun () -> (app.Bounds key.terminalKey).IsSome),
                                          TimeSpan.FromSeconds 5.
                                      )

                                  Expect.isTrue ready "Config list reached the terminal"
                                  let bounds = (app.Bounds key.terminalKey).Value

                                  let rows =
                                      device.Read(fun screen ->
                                          [ for y in bounds.Y .. bounds.Bottom - 1 ->
                                                (screen.RowText y).Substring(bounds.X, bounds.Width) ])

                                  let headings =
                                      [ for title in [ "Session"; "Global"; "Avatar"; "Client preferences" ] ->
                                            rows |> List.findIndex (fun row -> row.Trim() = title) ]

                                  let divider = String.replicate bounds.Width "─"

                                  let dividerRows =
                                      rows
                                      |> List.indexed
                                      |> List.choose (fun (index, row) -> if row = divider then Some index else None)

                                  Expect.equal
                                      dividerRows
                                      (headings |> List.tail |> List.map (fun index -> index - 1))
                                      "one full-width divider directly precedes each later heading"

                                  let x, y = bounds.X + 1, bounds.Y + List.head dividerRows + 1
                                  let click = sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y
                                  let down = "\u001b[B"
                                  let up = "\u001b[A"
                                  let lastSession = PanelField.Session SettingField.Tools
                                  let provider = PanelField.Default SettingField.Provider
                                  let display = PanelField.Avatar AvatarSettingField.Display

                                  device.Push(click + down + down)
                                  do! expectSelection (PanelField.Session SettingField.ReasoningEffort)

                                  device.Push(String.replicate 7 down + "\u001b[C")
                                  do! expectSelection (PanelField.Session SettingField.Workdir)
                                  do! expectSelection lastSession

                                  for key in
                                      [ SettingsRowId.SessionPermissionMode
                                        SettingsRowId.SessionProfile
                                        SettingsRowId.SessionRawPrompt
                                        SettingsRowId.SessionInstructions ] do
                                      do! expectSelection (PanelField.SettingsRow key)

                                  do! expectSelection provider
                                  do! expectAction (ClientAction.StepSetting(provider, 1))

                                  let activate (label: string) field =
                                      task {
                                          device.Push "\r "
                                          do! expectAction (ClientAction.StepSetting(field, 1))
                                          do! expectAction (ClientAction.StepSetting(field, 1))

                                          let row =
                                              rows
                                              |> List.findIndex (fun text ->
                                                  text.TrimStart().StartsWith(label + " ", StringComparison.Ordinal))

                                          let y = bounds.Y + row + 1
                                          device.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                                          do! expectSelection field
                                          do! expectAction (ClientAction.StepSetting(field, 1))
                                      }

                                  do! activate "Provider" provider

                                  let details =
                                      [ SettingsRowId.Providers
                                        SettingsRowId.DefaultModel
                                        SettingsRowId.ClassifierModel
                                        SettingsRowId.GlobalPermissionMode
                                        SettingsRowId.Permissions RuleGroup.Allow
                                        SettingsRowId.Permissions RuleGroup.Ask
                                        SettingsRowId.Permissions RuleGroup.Deny
                                        SettingsRowId.ShellPassEnv
                                        SettingsRowId.Mcp
                                        SettingsRowId.Hooks HookGroup.PreToolUse
                                        SettingsRowId.Hooks HookGroup.PostToolUse
                                        SettingsRowId.Hooks HookGroup.Stop ]

                                  device.Push(up + String.replicate (7 + details.Length) down + "\u001b[D")
                                  do! expectSelection (PanelField.SettingsRow SettingsRowId.SessionInstructions)
                                  do! expectSelection provider
                                  do! expectSelection (PanelField.Default SettingField.Model)
                                  do! expectSelection (PanelField.Default SettingField.ReasoningEffort)
                                  do! expectSelection (PanelField.Default SettingField.KeyEnvironment)
                                  do! expectSelection (PanelField.Default SettingField.BaseUrl)

                                  for key in details do
                                      do! expectSelection (PanelField.SettingsRow key)

                                  do! expectSelection (PanelField.Avatar AvatarSettingField.Model)
                                  do! expectSelection display
                                  do! expectAction (ClientAction.StepSetting(display, -1))
                                  do! activate "Display" display
                              })
                          (fun () ->
                              task {
                                  app.Stop()
                                  do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                              })
              }

          testCase "Config omits dividers when the filter leaves one group"
          <| fun () ->
              let state = configurationTab None

              for query, title in [ "workdir", "Session"; "Global", "Global"; "Avatar", "Avatar" ] do
                  let spec = renderedList (filter query state) ignore
                  Expect.equal spec.SectionHeaders (Set.singleton 0) ("only one group matches " + query)
                  Expect.stringStarts spec.Items[0] title "the heading belongs to the matching group"
                  Expect.isEmpty spec.Dividers "a single group needs no dividers"

          testCase "Config filters all visible scopes and hides fields that do not apply"
          <| fun () ->
              let state = configurationTab (Some ProviderKind.ChatGpt)

              let rows state query =
                  tryRenderedList (filter query state) ignore
                  |> Option.map _.Items
                  |> Option.defaultValue []

              let contains (part: string) (items: string list) =
                  items |> List.exists (fun item -> item.Contains(part, StringComparison.Ordinal))

              Expect.isEmpty (rows state "layout") "the removed avatar field does not appear in Config"
              Expect.isEmpty (rows state "motion") "Motion does not appear in Config"

              let avatarRows = renderedList (filter "Avatar" state) ignore
              Expect.equal avatarRows.Items.Length 3 "the Avatar heading has two settings"
              Expect.isTrue (contains "Display" avatarRows.Items) "a configured avatar exposes Display"

              let models = rows state "MoDeL"

              for heading in [ "Session"; "Global"; "Avatar" ] do
                  Expect.isTrue (contains heading models) ("model filter matches " + heading)

              for query, label in
                  [ "workdir", "Working directory"
                    "new chats", "Provider"
                    "draws the avatar", "Display"
                    "pmx", "Model"
                    "OAuth sign-in", "Auth file" ] do
                  Expect.isTrue (contains label (rows state query)) ("matches " + query)

              for provider, expected in
                  [ None, [ "API key variable"; "Base URL" ]
                    Some ProviderKind.ChatGpt, [ "Auth file"; "Base URL" ]
                    Some ProviderKind.OpenAi, [ "API key variable"; "Base URL" ] ] do
                  let fields = rows (configurationTab provider) ""

                  for field in
                      [ "Auth file"
                        "Base URL"
                        "API key variable"
                        "Context window"
                        "Max output tokens" ] do
                      Expect.equal (contains field fields) (List.contains field expected) ("visibility for " + field)

              let disabled =
                  { state with
                      preferences = ClientPreferences.defaults }

              let avatarRows = rows disabled "Avatar"
              Expect.isTrue (contains "Model" avatarRows) "model remains available"

              Expect.isFalse (contains "Display" avatarRows) "Display requires an avatar model"

          testCase "activating closed choices cycles forward without opening an editor"
          <| fun () ->
              let state = configurationTab None
              let display, preferences = activateRow "Display" (filter "display" state)
              let provider, settings = activateRow "Provider" (filter "provider" state)

              Expect.isNone display.panel.Value.settingField "Display has no inline editor"
              Expect.isNone provider.panel.Value.settingField "Provider has no inline editor"

              match preferences with
              | [ ClientEffect.SavePreferences(_, saved) ] ->
                  Expect.equal saved.avatar.Value.Display AvatarDisplay.Chars "Display steps from Auto to Chars"
              | _ -> failtestf "Expected a preference save, got %A" preferences

              Expect.equal
                  (sent settings |> snd)
                  (SettingsFixtures.update SettingsFixtures.unconfigured [ SettingEdit.Provider(Some "anthropic") ])
                  "the first provider choice configures Anthropic"

          testCase "Config saves notification choices live without restarting the avatar"
          <| fun () ->
              let problem = "Avatar renderer failed"
              let state = configurationTab None |> act (ClientAction.DisableAvatar problem) |> fst
              let changed, effects = activateRow "Notifications" (filter "notifications" state)
              Expect.isNone changed.panel.Value.settingField "Notifications is a closed choice"

              match effects with
              | [ ClientEffect.SavePreferences(operation, saved) ] ->
                  Expect.equal saved.notifications NotificationMode.Bell "Desktop steps to Bell"
                  Expect.equal saved.avatar state.preferences.avatar "preserves the Avatar settings"

                  let applied, effects =
                      ClientTransition.update (ClientEvent.PreferencesSaved(operation, Ok())) changed

                  Expect.equal applied.preferences saved "the saved mode applies live"
                  Expect.isEmpty effects "the avatar does not need to reload"

                  Expect.isTrue
                      (applied.feedback.conditions
                       |> Map.exists (fun owner condition ->
                           match owner with
                           | FeedbackOwner.Local(_, ClientOperation.Avatar) -> condition.text = problem
                           | _ -> false))
                      "the Avatar error survives the notification preference save"
              | _ -> failtestf "Expected a notification preference save, got %A" effects

          testCase "the draft provider row chooses a named provider and sends it on creation"
          <| fun () ->
              let defaults = SettingsFixtures.defaults

              let gateway =
                  { defaults.config.providers.Value["openai"] with
                      kind = "openai-compat"
                      key_env = Some "GATEWAY_KEY" }

              let snapshot =
                  { defaults with
                      config =
                          { defaults.config with
                              providers = Some(defaults.config.providers.Value.Add("gateway", gateway)) }
                      provider_models = Map.ofList [ "openai", [ "echo" ]; "gateway", [ "gateway-model" ] ] }

              let loaded = ClientState.create (Path.GetTempPath()) "main" |> refresh snapshot

              let selected, effects =
                  act (ClientAction.StepSetting(PanelField.Session SettingField.Provider, 1)) loaded

              Expect.isEmpty effects "draft selection remains local"
              let view = ClientState.conversation selected

              Expect.equal
                  (view.provider, view.model)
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

          testCase "Config steps, edits, and browses filtered rows by their owning scope"
          <| fun () ->
              let state = configurationTab (Some ProviderKind.ChatGpt)
              let display = PanelField.Avatar AvatarSettingField.Display

              let stepped, effects =
                  act (ClientAction.StepSetting(display, 1)) (filter "display" state)

              let id =
                  match effects with
                  | [ ClientEffect.SavePreferences(id, saved) ] ->
                      Expect.equal
                          saved.avatar.Value.Display
                          AvatarDisplay.Chars
                          "the avatar choice applies immediately"

                      id
                  | _ -> failtestf "Expected an avatar save, got %A" effects

              let state, _ =
                  ClientTransition.update (ClientEvent.PreferencesSaved(id, Ok())) stepped

              let effort = PanelField.Session SettingField.ReasoningEffort

              let stepped, effects =
                  act (ClientAction.StepSetting(effort, 1)) (filter "effort" state)

              Expect.isEmpty effects "draft Session effort is local"
              Expect.equal (ClientState.conversation stepped).effort (Some "low") "the Session preset applies"

              let provider = PanelField.Default SettingField.Provider

              let _, effects =
                  act (ClientAction.StepSetting(provider, 1)) (filter "provider" state)

              Expect.equal
                  (sent effects |> snd)
                  (SettingsFixtures.update (panelSettings state).Value [ SettingEdit.Provider(Some "anthropic") ])
                  "a Global preset uses the same versioned save route"

              let editAndSubmit query label field value =
                  let editing, _ = activateRow label (filter query state)
                  Expect.equal editing.panel.Value.settingField (Some field) ("opens " + label)

                  editing
                  |> act (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SetFieldText(field, value)))
                  |> fst
                  |> act ClientAction.SubmitInlineSetting

              let sessionField = PanelField.Session SettingField.Model
              let edited, effects = editAndSubmit "Session" "Model" sessionField "session-model"
              Expect.isEmpty effects "saving a draft Session model is local"
              Expect.equal (ClientState.conversation edited).model (Some "session-model") "the Session edit applies"
              Expect.isNone edited.panel.Value.settingField "saving the Session value closes the editor"

              let globalField = PanelField.Default SettingField.Model
              let saving, effects = editAndSubmit "Global" "Model" globalField "new-default"
              let id, request = sent effects

              Expect.equal
                  request
                  (SettingsFixtures.update (panelSettings state).Value [ SettingEdit.Model(Some "new-default") ])
                  "a global inline save uses the active tab's version"

              let refused, _ =
                  ClientTransition.update
                      (ClientEvent.Received(
                          Notification.Problem
                              { id = Some id
                                session = None
                                code = ProblemCode.Refused
                                text = "Global save refused." }
                      ))
                      saving

              Expect.equal
                  refused.panel.Value.notice
                  (Some "Global save refused.")
                  "the failure appears in the initiating tab"

              Expect.equal refused.panel.Value.settingField (Some globalField) "the failure keeps the inline draft"

              let saved = receive id SettingsFixtures.defaults saving
              Expect.isNone saved.panel.Value.settingField "confirmation closes the global editor"

              for query, label, field in
                  [ "workdir", "Working directory", PanelField.Session SettingField.Workdir
                    "auth", "Auth file", PanelField.Default SettingField.AuthFile
                    "pmx", "Model", PanelField.Avatar AvatarSettingField.Model ] do
                  let picker, effects = activateRow label (filter query state)

                  match picker.panel.Value.state, effects with
                  | PanelState.PathPicker path, [ ClientEffect.ReadPathPicker _ ] ->
                      Expect.equal path.target.field field ("picker opens for " + label)
                  | _ -> failtestf "Expected a path picker for %s, got %A" label effects

                  let returned, _ = act ClientAction.Escape picker

                  Expect.equal
                      returned.focusOrigin.key
                      (Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields))
                      "returns to the originating settings list"

                  Expect.equal
                      (ClientState.pageText PanelField.SettingsFilter "" returned)
                      query
                      "the picker preserves the filter"

                  let list =
                      { panel = PanelKind.Settings
                        slot = PanelListSlot.SettingsFields }

                  Expect.equal
                      (returned.panel.Value.listSelections.TryFind list)
                      (Some field.key)
                      "the originating row remains selected"

                  let cleared, _ = act ClientAction.Escape returned

                  Expect.equal
                      (ClientState.pageText PanelField.SettingsFilter "" cleared)
                      ""
                      "Escape clears the filter from the row"

                  Expect.equal cleared.panel.Value.name PanelKind.Settings "clearing the filter keeps the tab open"

          testCase "offline Avatar searches local settings and loads Global settings after reconnect"
          <| fun () ->
              let initial = ClientState.create "/project" "main"

              let offline, _ =
                  ClientTransition.update (ClientEvent.Disconnected "offline") initial

              let opened, effects =
                  act (ClientAction.OpenAvatarSettings AvatarSettingField.Model) offline

              Expect.isEmpty effects "local tab requires no backend read"

              Expect.isNone (tryRenderedList (filter "display" opened) ignore) "Display requires a model"

              Expect.equal
                  opened.focusOrigin.key
                  (Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields))
                  "Avatar focuses Model in Config"

              let reconnected, effects = ClientTransition.update ClientEvent.Reconnected opened
              let id, request = sent effects
              Expect.equal request (SettingsRequest.Get None) "reconnect loads a writable Global settings snapshot"
              let ready = receive id SettingsFixtures.defaults reconnected

              Expect.equal
                  (panelSettings ready |> Option.map _.version)
                  (Some SettingsFixtures.defaults.version)
                  "Config receives a live version"

          testCase "settings operations and snapshots cross the wire without JSON state"
          <| fun () ->
              let requests =
                  [ SettingsRequest.Get(Some "/project")
                    SettingsRequest.Reload
                    SettingsFixtures.update
                        { SettingsFixtures.defaults with
                            version = "version" }
                        [ SettingEdit.Model(Some "next"); SettingEdit.MaxTokens(Some 512L) ]
                    SettingsRequest.Capabilities
                        { session_id = "session"
                          query = "files"
                          cursor = Some "cursor"
                          page_size = 17 } ]

              for settings in requests do
                  let value = Request.Settings("request", settings)

                  Expect.equal
                      (Protocol.decode 65536 (ClientProtocol.encode value))
                      (Ok value)
                      "request type survives wire encoding"

              let notification =
                  Notification.Settings(
                      "request",
                      { SettingsFixtures.defaults with
                          notices = Some [ "Reload notice" ] }
                  )

              Expect.equal
                  (ClientProtocol.decode 65536 (Protocol.encode notification))
                  (Ok notification)
                  "complete snapshot survives wire encoding"

          testCase "settings decoding rejects omitted and malformed response fields"
          <| fun () ->
              let original = HostJson.serialize SettingsFixtures.defaults

              let remove parent name =
                  let node = JsonNode.Parse original |> Option.ofObj |> Option.get

                  let target =
                      if parent = "" then
                          node
                      else
                          node[parent] |> Option.ofObj |> Option.get

                  target.AsObject().Remove name |> ignore
                  HostJson.serializeToElement node

              for name in
                  [ "version"
                    "config"
                    "provider_models"
                    "model_choices"
                    "reasoning_choices"
                    "restart_required" ] do
                  Expect.isError (HostJson.decode<SettingsSnapshot> (remove "" name)) (name + " is required")

              for name in [ "provider"; "kind"; "model"; "base_url"; "context_window"; "max_tokens" ] do
                  Expect.isError
                      (HostJson.decode<SettingsSnapshot> (remove "saved" name))
                      (name + " cannot silently default")

              for invalid in
                  [ original.Replace("\"restart_required\":false", "\"restart_required\":null")
                    original.Replace("\"model_choices\":[]", "\"model_choices\":[42]")
                    original.Replace("\"version\":", "\"reasoning_free_text\":true,\"version\":")
                    original.Replace("\"version\":", "\"local\":{},\"version\":")
                    original.Replace("\"version\":", "\"extra\":true,\"version\":") ] do
                  Expect.isError
                      (HostJson.decode<SettingsSnapshot> (request invalid))
                      "malformed data fails at the boundary"

          testCase "settings request fields and reply types match their operation"
          <| fun () ->
              for body in
                  [ """{"operation":"get","values":{"model":"bad"}}"""
                    """{"operation":"update","expected_version":"v","workdir":"/project","values":{"model":"x"}}"""
                    """{"operation":"update","expected_version":"v","values":{"max_tokens":"100"}}"""
                    """{"operation":"update","expected_version":"v","values":{"model":"x","model":"y"}}"""
                    """{"operation":"update","expected_version":"v","values":{"api_key":"secret"}}"""
                    """{"operation":"capabilities","session_id":"s","page_size":0}""" ] do
                  let wire = "{\"kind\":\"settings\",\"id\":\"r\"," + body.Substring(1)
                  Expect.isError (Protocol.decode 65536 wire) "unsupported fields or value types are refused"

              let get = Request.Settings("r", SettingsRequest.Get None)

              Expect.isFalse
                  (Response.matches get (Notification.Capabilities("r", QueryResponseFixtures.capabilities "s")))
                  "catalog replies cannot satisfy settings reads"

              let catalog =
                  Request.Settings(
                      "r",
                      SettingsRequest.Capabilities
                          { session_id = "s"
                            query = ""
                            cursor = None
                            page_size = 30 }
                  )

              Expect.isFalse
                  (Response.matches catalog (Notification.Settings("r", SettingsFixtures.defaults)))
                  "defaults cannot satisfy catalog reads"

          testCase "default commits validate and send exactly one field"
          <| fun () ->
              let settings = SettingsFixtures.defaults
              let loaded = refresh settings (ClientState.create "/project" "main")

              let invalid, effects =
                  loaded
                  |> edit SettingField.ContextWindow "invalid"
                  |> act ClientAction.SubmitInlineSetting

              Expect.isEmpty effects "invalid integers send no write"
              Expect.equal (editedValue SettingField.ContextWindow invalid) "invalid" "the input remains editable"
              Expect.stringContains invalid.notice.Value "integer" "the editor reports the validation failure"

              let configured =
                  { settings with
                      config =
                          { settings.config with
                              model =
                                  Some
                                      { settings.config.model.Value with
                                          reasoning_effort = Some "high" } }
                      saved =
                          Some
                              { settings.saved.Value with
                                  reasoning_effort = Some "high" } }

              let _, effects =
                  refresh configured loaded
                  |> edit SettingField.ReasoningEffort ""
                  |> act ClientAction.SubmitInlineSetting

              Expect.equal
                  (snd (sent effects))
                  (SettingsFixtures.update configured [ SettingEdit.ReasoningEffort None ])
                  "a blank optional field explicitly clears that field"

              let _, effects =
                  act (ClientAction.StepSetting(PanelField.Default SettingField.Provider, 1)) loaded

              match snd (sent effects) with
              | SettingsRequest.Update(version,
                                       [ ConfigurationSection.Model(Some _); ConfigurationSection.Providers(Some _) ]) ->
                  Expect.equal version settings.version "Left and Right use the displayed version"
              | request -> failtestf "Expected one provider edit, got %A" request

          testCase "/cd opens the draft directory directly and restores the composer on cancel and confirm"
          <| fun _ ->
              let initial = ClientState.create (Path.GetTempPath()) "main"
              let slash, _ = act (ClientAction.TypeComposerText "/cd") initial
              let opened, effects = act ClientAction.ComposerEnter slash

              let id =
                  match effects with
                  | [ ClientEffect.ReadPathPicker(id, PathPickerRead.Start(PathPickerKind.Folder, current, workdir)) ] ->
                      Expect.equal
                          current
                          (ClientState.conversation initial).workdir
                          "picker starts in the draft directory"

                      Expect.equal workdir current "picker uses the same working directory as fallback"
                      id
                  | other -> failtestf "Expected a directory read, got %A" other

              Expect.equal (opened.panel |> Option.map _.name) (Some PanelKind.PathPicker) "picker opens directly"
              Expect.isEmpty opened.coveredPanels "no settings panel is created"
              Expect.equal (ClientState.composerEditor opened).Text "" "the slash command is consumed"

              let cancelled, _ = act ClientAction.Escape opened
              Expect.isNone cancelled.panel "Escape closes the picker"

              Expect.equal
                  (ClientNavigation.origin cancelled).region
                  FocusRegion.Composer
                  "Escape restores composer focus"

              let directory = Path.Combine(Path.GetTempPath(), "galatea-cd")

              let applied, _ =
                  ClientTransition.update
                      (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected directory)))
                      opened

              Expect.isNone applied.panel "confirmation closes the picker"

              Expect.equal
                  (ClientNavigation.origin applied).region
                  FocusRegion.Composer
                  "confirmation restores composer focus"

              Expect.equal
                  (ClientState.conversation applied).workdir
                  directory
                  "confirmation updates the draft directory"

          testCase "blank working directories leave the inline editor and binding intact"
          <| fun () ->
              let loaded =
                  refresh SettingsFixtures.defaults (ClientState.create "/project" "main")

              let field = PanelField.Session SettingField.Workdir

              let editing =
                  ClientPanelUpdate.update PanelOwner.Active (PanelAction.EditSetting(field, "  ")) loaded

              let refused, effects = act ClientAction.SubmitInlineSetting editing

              Expect.isEmpty effects "blank edits send no request"
              Expect.equal refused.panel.Value.settingField (Some field) "the editor stays open"
              Expect.equal (ClientState.conversation refused).workdir "/project" "workspace stays unchanged"
              Expect.stringContains refused.notice.Value "working directory" "the refusal explains the input"

          testCase "Settings reads its own current snapshot on every open"
          <| fun () ->
              let boot, effects =
                  ClientTransition.update ClientEvent.LoadConfiguration (ClientState.create "/project" "main")

              let first =
                  { SettingsFixtures.defaults with
                      version = "v1" }

              let latest =
                  { first with
                      version = "v2"
                      saved =
                          Some
                              { first.saved.Value with
                                  model = "current" } }

              let boot = receive (sent effects |> fst) first boot
              let settings, effects = act (ClientAction.OpenPanel PanelKind.Settings) boot
              let id, query = sent effects
              Expect.equal query (SettingsRequest.Get None) "Settings owns a fresh read"
              Expect.isNone (panelSettings settings) "startup data is not installed as an editor snapshot"
              let loaded = receive id latest settings
              let editing = edit SettingField.Model "edited" loaded
              let saving, effects = act ClientAction.SubmitInlineSetting editing
              let id, request = sent effects

              Expect.equal
                  request
                  (SettingsFixtures.update latest [ SettingEdit.Model(Some "edited") ])
                  "submit the displayed version"

              let saved = receive id { latest with version = "v3" } saving
              let closed = act ClientAction.ClosePanel saved |> fst
              let reopened, effects = act (ClientAction.OpenPanel PanelKind.Settings) closed
              let id, _ = sent effects
              let reloaded = receive id { latest with version = "v3" } reopened
              Expect.equal (panelSettings reloaded |> Option.map _.version) (Some "v3") "reopening reads again"

              Expect.equal
                  reloaded.conversationDefaults
                  (Some { latest with version = "v3" })
                  "a committed global write updates the defaults for new conversations"

          testCase "covered settings panels receive successful and failed reads once"
          <| fun () ->
              for succeeded in [ true; false ] do
                  let opened, effects =
                      act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

                  let id, _ = sent effects
                  let covered = act (ClientAction.OpenPanel PanelKind.Help) opened |> fst

                  let event =
                      if succeeded then
                          Notification.Settings(id, SettingsFixtures.defaults)
                      else
                          Notification.Problem
                              { id = Some id
                                session = None
                                code = ProblemCode.Refused
                                text = "read failed" }

                  let received = ClientTransition.update (ClientEvent.Received event) covered |> fst

                  let restored = act ClientAction.ClosePanel received |> fst
                  Expect.equal restored.panel.Value.name PanelKind.Settings "return to the owning panel"
                  Expect.isNone restored.panel.Value.request "completion clears the saved request"
                  Expect.isFalse (restored.pending.ContainsKey id) "the request is retired"

                  if succeeded then
                      Expect.equal
                          (panelSettings restored)
                          (Some SettingsFixtures.defaults)
                          "saved panel keeps the response"
                  else
                      Expect.equal restored.panel.Value.notice (Some "read failed") "saved panel keeps the failure"

                  let duplicate = ClientTransition.update (ClientEvent.Received event) restored |> fst

                  Expect.equal duplicate.panel restored.panel "duplicate completion cannot change the restored panel"

          testCase "repeated same-name navigation instances retain their own reads"
          <| fun () ->
              for reverse in [ false; true ] do
                  let first, effects =
                      act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

                  let firstId, _ = sent effects
                  let covered = act (ClientAction.OpenPanel PanelKind.Help) first |> fst
                  let second, effects = act (ClientAction.OpenPanel PanelKind.Settings) covered
                  let replacedId, _ = sent effects

                  let refreshed, effects = act (ClientAction.OpenPanel PanelKind.Settings) second

                  let secondId, _ = sent effects

                  Expect.isTrue refreshed.pending[firstId].current "refresh cannot retire a covered same-name instance"

                  Expect.isFalse
                      refreshed.pending[replacedId].current
                      "only the active instance's old read is superseded"

                  let covered = act (ClientAction.OpenPanel PanelKind.Help) refreshed |> fst
                  let third, effects = act (ClientAction.OpenPanel PanelKind.Settings) covered
                  let thirdId, _ = sent effects

                  let replies =
                      [ firstId, "first"
                        secondId, "second"
                        thirdId, "third"
                        replacedId, "obsolete" ]

                  let completed =
                      (third, (if reverse then List.rev replies else replies))
                      ||> List.fold (fun state (id, version) ->
                          receive
                              id
                              { SettingsFixtures.defaults with
                                  version = version }
                              state)

                  Expect.equal
                      (panelSettings completed |> Option.map _.version)
                      (Some "third")
                      "visible instance gets its own reply"

                  let second =
                      completed
                      |> act ClientAction.ClosePanel
                      |> fst
                      |> act ClientAction.ClosePanel
                      |> fst

                  Expect.equal
                      (panelSettings second |> Option.map _.version)
                      (Some "second")
                      "middle instance gets its refreshed reply"

                  let first =
                      second
                      |> act ClientAction.ClosePanel
                      |> fst
                      |> act ClientAction.ClosePanel
                      |> fst

                  Expect.equal
                      (panelSettings first |> Option.map _.version)
                      (Some "first")
                      "oldest instance still receives its reply"

                  Expect.isEmpty first.pending "all receipts retire independently"

          testCase "closing and reopening a page cannot apply an earlier read to the new page"
          <| fun () ->
              let first, effects =
                  act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

              let oldId, _ = sent effects
              let closed = act ClientAction.ClosePanel first |> fst
              Expect.isNone closed.panel "dismissal releases the panel"
              let reopened, effects = act (ClientAction.OpenPanel PanelKind.Settings) closed
              let newId, _ = sent effects

              let late =
                  receive
                      oldId
                      { SettingsFixtures.defaults with
                          version = "old" }
                      reopened

              Expect.isNone (panelSettings late) "the old reply cannot fill a new instance"
              Expect.equal late.panel.Value.request (Some newId) "the new read remains pending"

              let ready =
                  receive
                      newId
                      { SettingsFixtures.defaults with
                          version = "new" }
                      late

              Expect.equal (panelSettings ready |> Option.map _.version) (Some "new") "only the new reply is displayed"
              Expect.isEmpty ready.pending "both receipts retire"

              let readyFirst =
                  receive
                      newId
                      { SettingsFixtures.defaults with
                          version = "new" }
                      reopened

              let moved = Galatea.Terminal.TextEditor("echo").SetCursor(1)

              let movedState =
                  act
                      (ClientAction.UpdatePanel(
                          PanelOwner.Active,
                          PanelAction.SetField(PanelField.Default SettingField.Model, moved)
                      ))
                      readyFirst
                  |> fst

              let late =
                  receive
                      oldId
                      { SettingsFixtures.defaults with
                          version = "old" }
                      movedState

              Expect.equal
                  (ClientEditors.pageEditor late.panel.Value (PanelField.Default SettingField.Model) "").Cursor
                  1
                  "a dismissed read cannot reset a newer field"

          testCase "disconnect ends loading on visible and covered pages without losing drafts"
          <| fun () ->
              let first, _ =
                  act (ClientAction.OpenPanel PanelKind.Settings) (ClientState.create "/project" "main")

              let edited = edit SettingField.Model "keep" first
              let covered = act (ClientAction.OpenPanel PanelKind.Help) edited |> fst

              let disconnected =
                  ClientTransition.update (ClientEvent.Disconnected "offline") covered |> fst

              Expect.isNone disconnected.panel.Value.request "visible page stops loading"
              Expect.isNone (fst disconnected.coveredPanels.Head).request "covered page stops loading"
              let returned = act ClientAction.ClosePanel disconnected |> fst

              Expect.equal (editedValue SettingField.Model returned) "keep" "navigation preserves the unsaved editor"

          testCase "a save does not take ownership of a newer inline edit"
          <| fun () ->
              let settings = SettingsFixtures.defaults
              let initial = refresh settings (ClientState.create "/project" "main")

              let saving, effects =
                  initial
                  |> edit SettingField.Model "submitted"
                  |> act ClientAction.SubmitInlineSetting

              let saveId, _ = sent effects
              let editor = Galatea.Terminal.TextEditor("next").Insert("-edit").SetCursor(1)

              let newer =
                  saving
                  |> edit SettingField.Model editor.Text
                  |> ClientPanelUpdate.update
                      PanelOwner.Active
                      (PanelAction.SetField(PanelField.Default SettingField.Model, editor))

              let reading, effects = act (ClientAction.OpenPanel PanelKind.Settings) newer
              let readId, _ = sent effects
              let covered = act (ClientAction.OpenPanel PanelKind.Help) reading |> fst

              let latest =
                  { settings with
                      version = "v2"
                      saved =
                          Some
                              { settings.saved.Value with
                                  model = "submitted" } }

              for readFirst in [ true; false ] do
                  let confirmed =
                      if readFirst then
                          covered |> receive readId settings |> receive saveId latest
                      else
                          covered |> receive saveId latest |> receive readId settings

                  let returned = act ClientAction.ClosePanel confirmed |> fst
                  Expect.equal (panelSettings returned) (Some latest) "the write retires overlapping reads"

                  Expect.equal
                      (ClientEditors.pageEditor returned.panel.Value (PanelField.Default SettingField.Model) "")
                      editor
                      "a newer edit retains its text, cursor and undo history"

                  Expect.isEmpty returned.pending "all receipts retire"

          testCase "one global save is allowed across conversations"
          <| fun () ->
              for succeeds in [ true; false ] do
                  let settings = SettingsFixtures.defaults
                  let initial = refresh settings (ClientState.create "/project" "main")

                  let writing, effects =
                      initial
                      |> edit SettingField.Model "first"
                      |> act ClientAction.SubmitInlineSetting

                  let firstId, _ = sent effects
                  let other, _ = act (ClientAction.NewSession "other") writing
                  let other = refresh settings other |> edit SettingField.Model "second"
                  let blocked, effects = act ClientAction.SubmitInlineSetting other
                  Expect.isEmpty effects "another conversation cannot submit a concurrent write"
                  Expect.equal (editedValue SettingField.Model blocked) "second" "the second field remains editable"

                  let settled =
                      if succeeds then
                          receive firstId { settings with version = "latest" } blocked
                      else
                          ClientTransition.update
                              (ClientEvent.Received(
                                  Notification.Problem
                                      { id = Some firstId
                                        session = None
                                        code = ProblemCode.Refused
                                        text = "save refused" }
                              ))
                              blocked
                          |> fst

                  let _, effects = act ClientAction.SubmitInlineSetting settled

                  Expect.equal
                      (snd (sent effects))
                      (SettingsFixtures.update settings [ SettingEdit.Model(Some "second") ])
                      "either result releases the write and the second edit keeps its original version"

          testCase "disconnect releases a write and ignores its late receipt"
          <| fun () ->
              let settings = SettingsFixtures.defaults
              let initial = refresh settings (ClientState.create "/project" "main")

              let saving, effects =
                  initial
                  |> edit SettingField.Model "submitted"
                  |> act ClientAction.SubmitInlineSetting

              let id, _ = sent effects
              let offline, _ = ClientTransition.update (ClientEvent.Disconnected "offline") saving
              let online, effects = ClientTransition.update ClientEvent.Reconnected offline
              Expect.isFalse (ClientRequests.savingDefaults online) "disconnect releases admission"

              Expect.isFalse
                  (effects
                   |> List.exists (function
                       | ClientEffect.Send(Request.Settings(_, SettingsRequest.Update _)) -> true
                       | _ -> false))
                  "reconnect does not repeat a write"

              let late = receive id { settings with version = "late" } online
              Expect.equal (panelSettings late) (panelSettings online) "late reply cannot change the saved snapshot"

          testCase "failed save preserves a concurrent read and reports the refusal"
          <| fun () ->
              let settings = SettingsFixtures.defaults
              let initial = refresh settings (ClientState.create "/project" "main")

              let writing, effects =
                  initial
                  |> edit SettingField.Model "submitted"
                  |> act ClientAction.SubmitInlineSetting

              let saveId, _ = sent effects
              let reading, effects = act (ClientAction.OpenPanel PanelKind.Settings) writing
              let readId, _ = sent effects

              let failed, _ =
                  ClientTransition.update
                      (ClientEvent.Received(
                          Notification.Problem
                              { id = Some saveId
                                session = None
                                code = ProblemCode.Refused
                                text = "save refused" }
                      ))
                      reading

              Expect.equal failed.panel.Value.request (Some readId) "the read still owns its reply"
              let refreshed = receive readId { settings with version = "v2" } failed
              Expect.equal (panelSettings refreshed |> Option.map _.version) (Some "v2") "the read completes"
              Expect.equal refreshed.notice (Some "save refused") "the failed write remains visible"

          testCase "oversized settings replies keep their request correlation"
          <| fun () ->
              let snapshot =
                  { SettingsFixtures.defaults with
                      model_choices = [ String.replicate 1_048_576 "x" ] }

              match
                  NotificationLine.encode (Notification.Settings("large-settings", snapshot))
                  |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes
                  |> ok
              with
              | Notification.Problem problem ->
                  Expect.equal problem.id (Some "large-settings") "bounded fallback matches the request"
              | _ -> failtest "expected bounded failure"

          testCase "inline avatar saves clear the submitted revision and preserve newer edits"
          <| fun () ->
              let root = Path.GetTempPath()
              let model = Path.Combine(root, "avatar.pmx")
              let field = PanelField.Avatar AvatarSettingField.Model

              let opened, _ =
                  ClientState.create root "main"
                  |> act (ClientAction.OpenAvatarSettings AvatarSettingField.Model)

              let edit action state =
                  act (ClientAction.UpdatePanel(PanelOwner.Active, action)) state |> fst

              let enter value =
                  edit (PanelAction.EditSetting(field, value)) opened

              let submit state =
                  act ClientAction.SubmitInlineSetting state

              let selected (state: ClientSnapshot) =
                  state.panel |> Option.bind _.settingField

              let invalid, refused = enter "relative.pmx" |> submit
              Expect.isEmpty refused "validation refuses the save"
              Expect.equal (selected invalid) (Some field) "validation keeps the editor open"

              let unchanged, effects = enter "" |> submit
              Expect.isEmpty effects "an unchanged value needs no save"
              Expect.isNone (selected unchanged) "an accepted unchanged value closes the editor"

              let saving, effects = enter model |> submit
              Expect.equal (selected saving) (Some field) "the submitted editor stays open while saving"

              let operation, preferences =
                  match effects with
                  | [ ClientEffect.SavePreferences(id, preferences) ] -> id, preferences
                  | _ -> failtestf "Expected one preference save, got %A" effects

              let complete state =
                  ClientTransition.update (ClientEvent.PreferencesSaved(operation, Ok())) state

              let saved, effects = complete saving
              Expect.isNone (selected saved) "successful save closes the submitted editor"
              Expect.equal saved.preferences preferences "successful save commits preferences"
              Expect.equal effects [ ClientEffect.ApplyAvatar preferences.avatar ] "success applies the avatar"

              let newerModel = Path.Combine(root, "newer.pmx")

              let newer, _ =
                  saving |> edit (PanelAction.SetFieldText(field, newerModel)) |> complete

              Expect.equal (selected newer) (Some field) "successful save keeps the newer editor open"
              Expect.equal (ClientState.pageText field "" newer) newerModel "the newer value remains available"

          testCase "avatar settings validate, serialize saves, and preserve other fields"
          <| fun () ->
              let root =
                  Path.GetFullPath(Path.Combine(Path.GetTempPath(), "galatea-avatar-settings"))

              let modelA = Path.Combine(root, "a.pmx")
              let modelB = Path.Combine(root, "b.pmx")

              let offline, _ =
                  ClientState.create root "main"
                  |> ClientTransition.update (ClientEvent.Disconnected "offline")

              Expect.isNone
                  (CommandAvailability.reason offline (ClientAction.OpenAvatarSettings AvatarSettingField.Model))
                  "Avatar settings command stays available offline"

              let opened, openingEffects =
                  act (ClientAction.OpenAvatarSettings AvatarSettingField.Model) offline

              Expect.isEmpty openingEffects "opening offline sends no backend read"

              Expect.equal (opened.panel |> Option.map _.name) (Some PanelKind.Settings) "Avatar opens Config"

              Expect.equal
                  opened.focusOrigin.key
                  (Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields))
                  "Avatar focuses its setting in Config"

              let pick field value =
                  ClientSettingsActions.applyPickedPath (PanelField.Avatar field) "" value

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
                  act (ClientAction.StepSetting(PanelField.Avatar AvatarSettingField.Display, 1)) saving

              Expect.isEmpty blockedEffects "concurrent avatar edits wait for the active save"

              Expect.equal
                  blocked.preferences
                  ClientPreferences.defaults
                  "unconfirmed save does not mutate committed prefs"

              let failed, failedEffects =
                  ClientTransition.update (ClientEvent.PreferencesSaved(saveId, Error "disk full")) saving

              Expect.isEmpty failedEffects "failed save emits no ApplyAvatar effect"
              Expect.isNone failed.preferencesPending "failed save releases admission"
              Expect.equal failed.preferences ClientPreferences.defaults "failed save preserves previous preferences"
              Expect.equal failed.panel.Value.notice (Some "disk full") "failed save reports error"

              let retrySaving, retryEffects = pick AvatarSettingField.Model modelA failed

              let retryId, retryPrefs =
                  retryEffects
                  |> List.pick (function
                      | ClientEffect.SavePreferences(id, prefs) -> Some(id, prefs)
                      | _ -> None)

              let enabled, applyEffects =
                  ClientTransition.update (ClientEvent.PreferencesSaved(retryId, Ok())) retrySaving

              Expect.equal enabled.preferences retryPrefs "confirmed save commits preferences"

              Expect.equal
                  applyEffects
                  [ ClientEffect.ApplyAvatar retryPrefs.avatar ]
                  "confirmed save requests live avatar reload"

              let withRunning, _ = act (ClientAction.EnableAvatar retryPrefs.avatar.Value) enabled

              let applySave state effects =
                  match effects with
                  | [ ClientEffect.SavePreferences(id, prefs) ] ->
                      let next, applied =
                          ClientTransition.update (ClientEvent.PreferencesSaved(id, Ok())) state

                      Expect.equal applied [ ClientEffect.ApplyAvatar prefs.avatar ] "saved preferences apply live"
                      next, prefs
                  | _ -> failtestf "Expected an avatar save, got %A" effects

              let withDisplay, displayPrefs =
                  act (ClientAction.StepSetting(PanelField.Avatar AvatarSettingField.Display, -1)) withRunning
                  ||> applySave

              Expect.equal
                  displayPrefs.avatar
                  (Some
                      { retryPrefs.avatar.Value with
                          Display = AvatarDisplay.Sixel })
                  "display changes alone"

              let failedRuntime, _ =
                  act (ClientAction.DisableAvatar "Avatar disabled: missing file") withDisplay

              Expect.isNone failedRuntime.interaction.avatar "runtime failure disables active stage"
              Expect.equal failedRuntime.preferences displayPrefs "runtime failure keeps saved config editable"

              let _, reapplied = pick AvatarSettingField.Model modelA failedRuntime ||> applySave

              Expect.equal
                  reapplied
                  displayPrefs
                  "resubmitting the same model retries the renderer after runtime failure"

              let clearingSaving, clearingEffects = pick AvatarSettingField.Model "" withDisplay

              let clearId, clearPrefs =
                  clearingEffects
                  |> List.pick (function
                      | ClientEffect.SavePreferences(id, prefs) -> Some(id, prefs)
                      | _ -> None)

              Expect.isNone clearPrefs.avatar "clearing model disables avatar"

              let disabled, disableEffects =
                  ClientTransition.update (ClientEvent.PreferencesSaved(clearId, Ok())) clearingSaving

              Expect.isNone disabled.interaction.avatar "disabling clears active avatar state"
              Expect.equal disableEffects [ ClientEffect.ApplyAvatar None ] "disabling requests renderer disposal"

              let _, modelBPrefs = pick AvatarSettingField.Model modelB withDisplay ||> applySave

              Expect.equal
                  modelBPrefs.avatar
                  (Some
                      { displayPrefs.avatar.Value with
                          Model = modelB })
                  "changing the model preserves Display"

          testCase "equivalent avatar edits clear validation feedback without saving"
          <| fun () ->
              let root = Path.GetTempPath()
              let model = Path.Combine(root, "avatar.pmx")

              let options = AvatarSettingFields.defaultsForModel model

              let preferences: ClientPreferences =
                  { ClientPreferences.defaults with
                      avatar = Some options }

              let configured, _ =
                  ClientState.create root "main"
                  |> ClientTransition.update (ClientEvent.PreferencesLoaded(Ok preferences))
                  |> fst
                  |> act (ClientAction.EnableAvatar options)
                  |> fst
                  |> act (ClientAction.OpenAvatarSettings AvatarSettingField.Model)

              let pickModel =
                  ClientSettingsActions.applyPickedPath (PanelField.Avatar AvatarSettingField.Model) ""

              let invalid, effects = pickModel "relative.pmx" configured
              Expect.isEmpty effects "relative Model is refused"
              let problem = FeedbackOwner.Local(invalid.selected, ClientOperation.Preferences)
              Expect.isTrue (invalid.feedback.conditions.ContainsKey problem) "Model validation reports a problem"

              let corrected, effects = pickModel model invalid
              Expect.isEmpty effects "the equivalent path emits no save or reload"
              Expect.equal corrected.preferences preferences "the committed preferences are unchanged"

              Expect.isFalse
                  (corrected.feedback.conditions.ContainsKey problem)
                  "correcting an unchanged value clears validation" ]

let tests = testList "client settings" [ unitTests; integrationTests ]
