module Galatea.App.ClientSettingsTests

open Galatea.App.Common
open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Galatea.App
open Galatea.Protocol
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

let private handle root effective (request: JsonElement) =
    try
        JsonFixture.withRequestHead "settings" [] request
        |> SettingsRequest.decode
        |> Result.bind (fun request ->
            SettingsFixtures.handle root effective request
            |> Result.map HostJson.serializeToElement)
    with failure ->
        Error failure.Message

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
        [ testCase "validated default edit is atomic, versioned and requires restart"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "config.json")

                  File.WriteAllText(
                      path,
                      """{"model":{"kind":"openai-responses","model":"first","key_env":"TEST_API_KEY"}}"""
                  )

                  let effective = Config.load root |> ok

                  let shown = handle root effective (request """{"operation":"get"}""") |> ok

                  let previous = shown.GetProperty("version").GetString()

                  Expect.equal
                      previous
                      "863c5bbc7c82138b3557cf65e15146ed5c3d4c53152da9492248fd492858e83c"
                      "configuration version remains compatible with existing clients"

                  Expect.equal
                      (shown.GetProperty("saved").GetProperty("key_env").GetString())
                      "TEST_API_KEY"
                      "only credential name shown"

                  let edit =
                      JsonSerializer.Serialize
                          {| operation = "set_defaults"
                             expected_version = previous
                             values = {| model = "second" |} |}

                  let updated = handle root effective (request edit) |> ok

                  Expect.isTrue
                      (updated.GetProperty("restart_required").GetBoolean())
                      "running configuration distinguished"

                  Expect.equal (updated.GetProperty("saved").GetProperty("model").GetString()) "second" "saved value"

                  Expect.equal
                      (updated.GetProperty("effective").GetProperty("model").GetString())
                      "first"
                      "effective value"

                  Expect.equal ((Config.load root |> ok).model.model) "second" "valid config on disk"
                  Expect.isError (handle root effective (request edit)) "stale version rejected"
                  Expect.equal ((Config.load root |> ok).model.model) "second" "stale write left file unchanged")
          testCase "saving a model default creates the model section in an empty configuration"
          <| fun () ->
              temporary (fun root ->
                  let effective = Config.parse """{"model":{"kind":"stub"}}""" |> ok
                  File.WriteAllText(Path.Combine(root, "config.json"), "{}")

                  let before = ClientSettings.get root effective None |> ok

                  let after =
                      ClientSettings.setDefaults root effective before.version [ SettingEdit.MaxTokens(Some 4096L) ]
                      |> ok

                  Expect.notEqual after.version before.version "saving updates the version"
                  Expect.equal (Config.load root |> ok).model.maxOutputTokens 4096L "the default is saved on disk")
          testCase "saving a model default refuses a malformed model section"
          <| fun () ->
              temporary (fun root ->
                  let effective = Config.parse """{"model":{"kind":"stub"}}""" |> ok
                  let path = Path.Combine(root, "config.json")
                  let original = """{"model":[]}"""
                  File.WriteAllText(path, original)

                  let result =
                      ClientSettings.setDefaults root effective "" [ SettingEdit.MaxTokens(Some 4096L) ]

                  Expect.equal
                      result
                      (Error "$.model has the wrong value type")
                      "invalid model is refused at read time"

                  Expect.equal (File.ReadAllText path) original "the malformed file is preserved")
          testCase "invalid provider and raw credential fields do not replace configuration"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "config.json")

                  let original =
                      """{"model":{"kind":"openai-responses","model":"first","key_env":"TEST_API_KEY"}}"""

                  File.WriteAllText(path, original)
                  let effective = Config.load root |> ok

                  let shown = handle root effective (request """{"operation":"get"}""") |> ok

                  let version = shown.GetProperty("version").GetString()

                  let edit field valueJson =
                      "{\"operation\":\"set_defaults\",\"expected_version\":\""
                      + version
                      + "\",\"values\":{\""
                      + field
                      + "\":"
                      + valueJson
                      + "}}"
                      |> request
                      |> handle root effective

                  Expect.isError (edit "key_env" "\"raw value with spaces\"") "credential must be an environment name"
                  Expect.isError (edit "api_key" "\"secret\"") "raw credential field refused"
                  Expect.isError (edit "context_window" "-1") "invalid model limit refused"
                  Expect.equal (File.ReadAllText path) original "failed edits preserve original bytes")
          testCase "initial provider configuration applies related fields together"
          <| fun () ->
              temporary (fun root ->
                  File.WriteAllText(Path.Combine(root, "config.json"), """{"model":{"kind":"stub"}}""")
                  let effective = Config.load root |> ok

                  let shown = handle root effective (request """{"operation":"get"}""") |> ok

                  let version = shown.GetProperty("version").GetString()

                  let change =
                      JsonSerializer.Serialize
                          {| operation = "set_defaults"
                             expected_version = version
                             values =
                              {| kind = "openai-responses"
                                 model = "chosen-model"
                                 key_env = "MY_API_KEY" |} |}

                  let updated = handle root effective (request change) |> ok

                  Expect.equal
                      (updated.GetProperty("saved").GetProperty("kind").GetString())
                      "openai-responses"
                      "provider selected"

                  Expect.equal
                      ((Config.load root |> ok).model.keyEnvironment)
                      (Some "MY_API_KEY")
                      "credential source saved"

                  Expect.isTrue (updated.GetProperty("restart_required").GetBoolean()) "restart required")
          testCase "settings edits preserve all provider kinds across the host and wire boundary"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "config.json")

                  for key, kind, keyEnvironment in
                      [ "stub", Galatea.App.Common.ProviderKind.Stub, None
                        "openai-responses", Galatea.App.Common.ProviderKind.Responses, Some "TEST_API_KEY"
                        "openai-chat", Galatea.App.Common.ProviderKind.Chat, Some "TEST_API_KEY"
                        "anthropic", Galatea.App.Common.ProviderKind.Anthropic, Some "TEST_API_KEY"
                        "openai-chatgpt", Galatea.App.Common.ProviderKind.ChatGpt, None
                        "deepseek-chat", Galatea.App.Common.ProviderKind.DeepSeekChat, Some "TEST_API_KEY"
                        "deepseek-responses", Galatea.App.Common.ProviderKind.DeepSeekResponses, Some "TEST_API_KEY" ] do
                      File.WriteAllText(path, """{"model":{"kind":"stub"}}""")
                      let effective = Config.load root |> ok
                      let shown = handle root effective (request """{"operation":"get"}""") |> ok

                      let edit =
                          JsonSerializer.Serialize
                              {| operation = "set_defaults"
                                 expected_version = shown.GetProperty("version").GetString()
                                 values =
                                  {| kind = key
                                     model = "chosen-model"
                                     key_env = keyEnvironment |} |}

                      let updated = handle root effective (request edit) |> ok
                      Expect.equal ((Config.load root |> ok).model.kind) kind ("stored provider for " + key)
                      Expect.equal (updated.GetProperty("saved").GetProperty("kind").GetString()) key "wire key")
          testCase "a refreshed panel keeps the edit's original version until the user retries a refusal"
          <| fun () ->
              temporary (fun root ->
                  File.WriteAllText(
                      Path.Combine(root, "config.json"),
                      """{"model":{"kind":"openai-responses","model":"first","key_env":"TEST_API_KEY"}}"""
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
                      (SettingsRequest.SetDefaults(first.version, [ SettingEdit.Model(Some "other-client") ]))
                  |> ok
                  |> ignore

                  let latest = read ()
                  let refreshed = refresh latest editing
                  let saving, effects = act ClientAction.SubmitInlineSetting refreshed
                  let id, stale = sent effects

                  Expect.equal
                      stale
                      (SettingsRequest.SetDefaults(first.version, [ SettingEdit.Model(Some editor.Text) ]))
                      "the background read cannot change the edit's expected version"

                  let reason =
                      match SettingsFixtures.handle root effective stale with
                      | Error reason -> reason
                      | Ok _ -> failtest "the backend must reject the stale version"

                  Expect.equal saving.panel.Value.editors[field] editor "sending retains the editor"

                  Expect.equal
                      (Config.load root |> ok).model.model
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
                      (SettingsRequest.SetDefaults(latest.version, [ SettingEdit.Model(Some editor.Text) ]))
                      "explicit retry uses the refreshed version"

                  let confirmed =
                      receive retryId (SettingsFixtures.handle root effective current |> ok) retrying

                  Expect.equal (Config.load root |> ok).model.model editor.Text "the retry reaches disk"
                  Expect.isNone confirmed.panel.Value.settingField "the correlated reply closes the edit"
                  Expect.isFalse (confirmed.panel.Value.editors.ContainsKey field) "the saved field editor is removed")
          testCase "repeated save clicks produce one write and retain its successful receipt"
          <| fun () ->
              temporary (fun root ->
                  File.WriteAllText(
                      Path.Combine(root, "config.json"),
                      """{"model":{"kind":"openai-responses","model":"first","key_env":"TEST_API_KEY"}}"""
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
                  Expect.equal (Config.load root |> ok).model.model "chosen" "the one write reached disk"

                  Expect.equal
                      (panelSettings accepted |> Option.map (fun settings -> settings.saved.model))
                      (Some "chosen")
                      "the acknowledged value reaches the view"

                  Expect.isNone accepted.panel.Value.settingField "the unchanged submitted draft retires"

                  Expect.isNone accepted.notice "no false conflict remains"

                  Expect.equal
                      accepted.panel.Value.notice
                      (Some "Defaults saved. Restart the backend to apply them.")
                      "the successful receipt stays visible")
          testCase "saved configuration reaches returning editors despite an overlapping failed refresh"
          <| fun () ->
              for covered in [ false; true ] do
                  temporary (fun root ->
                      File.WriteAllText(
                          Path.Combine(root, "config.json"),
                          """{"model":{"kind":"openai-responses","model":"first","key_env":"TEST_API_KEY"}}"""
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

                      Expect.equal (Config.load root |> ok).model.model "chosen" "the write reached disk"

                      Expect.equal
                          (returned.panel |> Option.map _.name)
                          (Some PanelKind.Settings)
                          "the original editor is visible"

                      Expect.equal
                          (panelSettings returned |> Option.map _.saved.model)
                          (Some "chosen")
                          "the visible editor agrees with disk"

                      Expect.isNone returned.panel.Value.settingField "the submitted draft is confirmed"

                      Expect.isNone returned.notice "the obsolete refresh cannot report a new failure"

                      Expect.equal
                          returned.panel.Value.notice
                          (Some "Defaults saved. Restart the backend to apply them.")
                          "confirmation survives refresh and navigation") ]

let private unitTests =
    testList
        "unit"
        [ testCase "settings operations and snapshots cross the wire without JSON state"
          <| fun () ->
              let requests =
                  [ SettingsRequest.Get(Some "/project")
                    SettingsRequest.SetDefaults(
                        "version",
                        [ SettingEdit.Model(Some "next")
                          SettingEdit.ReasoningEffort None
                          SettingEdit.MaxTokens(Some 512L)
                          SettingEdit.LocalRoot(Some "/work") ]
                    )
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

              let notification = Notification.Settings("request", SettingsFixtures.defaults)

              Expect.equal
                  (ClientProtocol.decode 65536 (Protocol.encode notification))
                  (Ok notification)
                  "complete snapshot survives wire encoding"

          testCase "settings decoding rejects omitted and malformed response fields"
          <| fun () ->
              let original = JsonSerializer.Serialize SettingsFixtures.defaults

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
                    "saved"
                    "effective"
                    "project"
                    "model_choices"
                    "reasoning_choices"
                    "local"
                    "restart_required" ] do
                  Expect.isError (HostJson.decode<SettingsSnapshot> (remove "" name)) (name + " is required")

              for name in
                  [ "kind"
                    "model"
                    "base_url"
                    "key_env"
                    "auth_file"
                    "context_window"
                    "max_tokens"
                    "reasoning_effort" ] do
                  Expect.isError
                      (HostJson.decode<SettingsSnapshot> (remove "saved" name))
                      (name + " cannot silently default")

              for name in [ "saved_root"; "effective_root" ] do
                  Expect.isError
                      (HostJson.decode<SettingsSnapshot> (remove "local" name))
                      (name + " cannot silently default")

              for invalid in
                  [ original.Replace("\"restart_required\":false", "\"restart_required\":null")
                    original.Replace("\"model_choices\":[]", "\"model_choices\":[42]")
                    original.Replace("\"version\":", "\"reasoning_free_text\":true,\"version\":")
                    original.Replace("\"version\":", "\"extra\":true,\"version\":") ] do
                  Expect.isError
                      (HostJson.decode<SettingsSnapshot> (request invalid))
                      "malformed data fails at the boundary"

          testCase "settings request fields and reply types match their operation"
          <| fun () ->
              for body in
                  [ """{"operation":"get","values":{"model":"bad"}}"""
                    """{"operation":"set_defaults","expected_version":"v","workdir":"/project","values":{"model":"x"}}"""
                    """{"operation":"set_defaults","expected_version":"v","values":{"max_tokens":"100"}}"""
                    """{"operation":"set_defaults","expected_version":"v","values":{"model":"x","model":"y"}}"""
                    """{"operation":"set_defaults","expected_version":"v","values":{"api_key":"secret"}}"""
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
                      saved =
                          { settings.saved with
                              reasoning_effort = Some "high" } }

              let _, effects =
                  refresh configured loaded
                  |> edit SettingField.ReasoningEffort ""
                  |> act ClientAction.SubmitInlineSetting

              Expect.equal
                  (snd (sent effects))
                  (SettingsRequest.SetDefaults(settings.version, [ SettingEdit.ReasoningEffort None ]))
                  "a blank optional field explicitly clears that field"

              let _, effects =
                  act (ClientAction.StepSetting(PanelField.Default SettingField.Kind, 1)) loaded

              match snd (sent effects) with
              | SettingsRequest.SetDefaults(version, [ SettingEdit.Kind(Some _) ]) ->
                  Expect.equal version settings.version "Left and Right use the displayed version"
              | request -> failtestf "Expected one provider edit, got %A" request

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
                      saved = { first.saved with model = "current" } }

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
                  (SettingsRequest.SetDefaults("v2", [ SettingEdit.Model(Some "edited") ]))
                  "submit the displayed version"

              let saved = receive id { latest with version = "v3" } saving
              let closed = act ClientAction.ClosePanel saved |> fst
              let reopened, effects = act (ClientAction.OpenPanel PanelKind.Settings) closed
              let id, _ = sent effects
              let reloaded = receive id { latest with version = "v3" } reopened
              Expect.equal (panelSettings reloaded |> Option.map _.version) (Some "v3") "reopening reads again"

              Expect.equal
                  reloaded.conversationDefaults
                  (Some first)
                  "running defaults remain distinct from saved editor settings"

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
                          { settings.saved with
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
                      (SettingsRequest.SetDefaults(settings.version, [ SettingEdit.Model(Some "second") ]))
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
                       | ClientEffect.Send(Request.Settings(_, SettingsRequest.SetDefaults _)) -> true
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
              | _ -> failtest "expected bounded failure" ]

let tests = testList "client settings" [ unitTests; integrationTests ]
