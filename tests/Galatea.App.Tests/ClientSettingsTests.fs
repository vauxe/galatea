module Galatea.App.ClientSettingsTests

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
    ClientTransition.update 110 40 (ClientEvent.Act action) state

let private receive id settings state =
    ClientTransition.update 110 40 (ClientEvent.Received(Notification.Settings(id, settings))) state
    |> fst

let private panelSettings (state: ClientSnapshot) =
    state.panel |> Option.bind _.data |> Option.bind ClientPanelData.settings

let private draftState target (state: ClientSnapshot) =
    let model =
        state.panelStates.TryFind target
        |> Option.defaultValue ConversationPanelState.empty

    model.settings.defaultsDraft, ClientEditors.defaultValues target model state

let private edit name value version state =
    act
        (ClientAction.UpdatePanel(
            PanelOwner.Conversation(state.selected),
            PanelAction.EditDefault(name, Galatea.Terminal.TextEditor value, version)
        ))
        state
    |> fst

let private sent effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.Settings(id, request)) -> Some(id, request)
        | _ -> None)

let private refresh snapshot state =
    let pending, effects =
        act (ClientAction.QuerySettings(SettingsRequest.Get None)) state

    let id, _ = sent effects

    (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Settings(id, snapshot))) pending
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
          testCase "initial provider setup applies related fields together"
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
                      [ "stub", Galatea.App.Providers.ProviderKind.Stub, None
                        "openai-responses", Galatea.App.Providers.ProviderKind.Responses, Some "TEST_API_KEY"
                        "openai-chat", Galatea.App.Providers.ProviderKind.Chat, Some "TEST_API_KEY"
                        "anthropic", Galatea.App.Providers.ProviderKind.Anthropic, Some "TEST_API_KEY"
                        "openai-chatgpt", Galatea.App.Providers.ProviderKind.ChatGpt, None
                        "deepseek-chat", Galatea.App.Providers.ProviderKind.DeepSeekChat, Some "TEST_API_KEY"
                        "deepseek-responses", Galatea.App.Providers.ProviderKind.DeepSeekResponses, Some "TEST_API_KEY" ] do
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
          testCase "refreshing configuration cannot authorize stale client edits"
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

                  let editing =
                      ClientState.create root "main"
                      |> refresh first
                      |> edit SettingField.Model "my-edit" first.version

                  SettingsFixtures.handle
                      root
                      effective
                      (SettingsRequest.SetDefaults(first.version, [ SettingEdit.Model(Some "other-client") ]))
                  |> ok
                  |> ignore

                  let latest = read ()
                  let refreshed = refresh latest editing
                  let _, effects = act ClientAction.ApplyDefaults refreshed
                  let _, stale = sent effects

                  Expect.isError
                      (SettingsFixtures.handle root effective stale)
                      "the backend rejects the original version"

                  Expect.equal (Config.load root |> ok).model.model "other-client" "refresh cannot hide a conflict"

                  let reviewed, _ =
                      act
                          (ClientAction.UpdatePanel(
                              PanelOwner.Conversation("main"),
                              PanelAction.ReviewDefaults latest.version
                          ))
                          refreshed

                  let _, effects = act ClientAction.ApplyDefaults reviewed
                  let _, reviewedRequest = sent effects
                  SettingsFixtures.handle root effective reviewedRequest |> ok |> ignore
                  Expect.equal (Config.load root |> ok).model.model "my-edit" "explicit review permits replacement")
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

                  let setup, effects =
                      act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create root "main")

                  let loaded = receive (sent effects |> fst) snapshot setup
                  let editing = edit SettingField.Model "chosen" snapshot.version loaded
                  let saving, effects = act ClientAction.ApplyDefaults editing
                  let id, request = sent effects
                  let repeated, duplicate = act ClientAction.ApplyDefaults saving
                  Expect.isEmpty duplicate "the existing write owns confirmation"
                  Expect.isTrue repeated.pending[id].current "repeated Apply cannot obsolete the write"
                  let written = backend request
                  let accepted = receive id written repeated
                  Expect.equal (Config.load root |> ok).model.model "chosen" "the one write reached disk"

                  Expect.equal
                      (panelSettings accepted |> Option.map (fun settings -> settings.saved.model))
                      (Some "chosen")
                      "the acknowledged value reaches the view"

                  Expect.isNone
                      (ClientState.panelState accepted).settings.defaultsDraft
                      "the unchanged submitted draft retires"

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

                      let setup, effects =
                          act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create root "main")

                      let loaded = receive (sent effects |> fst) snapshot setup

                      let editing =
                          if covered then
                              let settings, effects = act (ClientAction.OpenPanel PanelKind.Settings) loaded
                              receive (sent effects |> fst) snapshot settings
                          else
                              loaded

                      let saving, effects =
                          editing
                          |> edit SettingField.Model "chosen" snapshot.version
                          |> act ClientAction.ApplyDefaults

                      let saveId, request = sent effects

                      let refreshing, effects =
                          act (ClientAction.QuerySettings(SettingsRequest.Get None)) saving

                      let readId, _ = sent effects
                      let confirmed = receive saveId (backend request) refreshing

                      let failed =
                          ClientTransition.update
                              110
                              40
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
                              act ClientAction.ClosePanel failed |> fst
                          else
                              failed

                      Expect.equal (Config.load root |> ok).model.model "chosen" "the write reached disk"

                      Expect.equal
                          (panelSettings returned |> Option.map _.saved.model)
                          (Some "chosen")
                          "the visible editor agrees with disk"

                      Expect.isNone
                          (ClientState.panelState returned).settings.defaultsDraft
                          "the submitted draft is confirmed"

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
                    "reasoning_free_text"
                    "local"
                    "restart_required" ] do
                  Expect.isError (SettingsSnapshot.decode (remove "" name)) (name + " is required")

              for name in
                  [ "kind"
                    "model"
                    "base_url"
                    "key_env"
                    "auth_file"
                    "context_window"
                    "max_tokens"
                    "reasoning_effort" ] do
                  Expect.isError (SettingsSnapshot.decode (remove "saved" name)) (name + " cannot silently default")

              for name in [ "saved_root"; "effective_root" ] do
                  Expect.isError (SettingsSnapshot.decode (remove "local" name)) (name + " cannot silently default")

              for invalid in
                  [ original.Replace("\"restart_required\":false", "\"restart_required\":null")
                    original.Replace("\"model_choices\":[]", "\"model_choices\":[42]")
                    original.Replace("\"version\":", "\"extra\":true,\"version\":") ] do
                  Expect.isError (SettingsSnapshot.decode (request invalid)) "malformed data fails at the boundary"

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

          testCase "invalid settings edits remain visible without losing local drafts"
          <| fun () ->
              let initial = Galatea.Tui.ClientState.create "/project" "main"

              let editing, _ =
                  (Galatea.Tui.ClientTransition.update 120 40)
                      (Galatea.Tui.ClientEvent.Act(
                          Galatea.Tui.ClientAction.SetEditor(
                              (EditorKey.Message "main"),
                              Galatea.Terminal.TextEditor("unsent")
                          )
                      ))
                      initial

              let editing = edit SettingField.MaxTokens "invalid" "v" editing
              let next, effects = act ClientAction.ApplyDefaults editing

              Expect.isEmpty effects "invalid edit never enters the transport"
              Expect.stringContains next.notice.Value "max_tokens" "the failed field is visible"
              Expect.equal next.interaction.editors[(EditorKey.Message "main")].Text "unsent" "local draft remains"

          testCase "default edits submit only changed fields and preserve explicit clearing"
          <| fun () ->
              let editing =
                  ClientState.create "/project" "main"
                  |> edit SettingField.Model "chosen" "v1"
                  |> edit SettingField.AuthFile "" "v2"

              let _, effects = act ClientAction.ApplyDefaults editing
              let _, request = sent effects

              Expect.equal
                  request
                  (SettingsRequest.SetDefaults("v1", [ SettingEdit.AuthFile None; SettingEdit.Model(Some "chosen") ]))
                  "new edits neither rebase the draft nor resubmit untouched provider fields"

          testCase "save receipts clear only the unchanged draft of their originating conversation"
          <| fun () ->
              for changeWhileSaving in [ false; true ] do
                  let editing =
                      ClientState.create "/project" "main" |> edit SettingField.Model "submitted" "v1"

                  let pending, effects = act ClientAction.ApplyDefaults editing
                  let id, _ = sent effects

                  let pending =
                      if changeWhileSaving then
                          edit SettingField.Model "newer" "v1" pending
                      else
                          pending

                  let pending, duplicate = act ClientAction.ApplyDefaults pending
                  Expect.isEmpty duplicate "saving again cannot replace the outstanding write, including after editing"

                  let other = ClientState.create "/other" "other"

                  let pending =
                      { pending with
                          selected = "other"
                          conversations = pending.conversations.Add("other", other.conversations["other"]) }

                  let pending = edit SettingField.Model "independent" "v2" pending
                  let pending, effects = act (ClientAction.OpenPanel PanelKind.Setup) pending
                  let otherRead, _ = sent effects

                  let accepted, _ =
                      (ClientTransition.update 120 40)
                          (ClientEvent.Received(
                              Notification.Settings(
                                  id,
                                  { SettingsFixtures.defaults with
                                      version = "v2" }
                              )
                          ))
                          pending

                  let draft = accepted.panelStates["main"].settings.defaultsDraft

                  Expect.equal
                      (panelSettings accepted |> Option.map _.version)
                      (Some "v2")
                      "all conversations observe the saved configuration"

                  Expect.isFalse
                      (accepted.pending.ContainsKey otherRead)
                      "the shared receipt completes the other editor's read"

                  if changeWhileSaving then
                      Expect.equal
                          (draft
                           |> Option.map (fun draft ->
                               draft.version,
                               (ClientEditors.defaultValues "main" accepted.panelStates["main"] accepted)[SettingField.Model]))
                          (Some("v1", "newer"))
                          "a receipt cannot discard newer edits or silently rebase them"
                  else
                      Expect.isNone draft "the saved draft is retired"

                  Expect.equal
                      (draftState "other" accepted)
                      (draftState "other" pending)
                      "another conversation keeps its edits"

          testCase "conflicts retain default drafts and reselection does not replace unsaved values"
          <| fun () ->
              let editing =
                  ClientState.create "/project" "main" |> edit SettingField.Model "unsent" "v1"

              let pending, effects = act ClientAction.ApplyDefaults editing
              let id, _ = sent effects

              let failed, _ =
                  (ClientTransition.update 120 40)
                      (ClientEvent.Received(
                          Notification.Problem
                              { id = Some id
                                session = None
                                code = ProblemCode.Refused
                                text = "Configuration changed." }
                      ))
                      pending

              let selected, _ =
                  act
                      (ClientAction.UpdatePanel(
                          PanelOwner.Conversation("main"),
                          PanelAction.SelectDefaultField(SettingField.Model, "server", "v2")
                      ))
                      failed

              Expect.equal
                  (selected.panelStates["main"].settings.defaultsDraft
                   |> Option.map (fun draft ->
                       draft.version, (ClientEditors.defaultValues "main" selected.panelStates["main"] selected)))
                  (editing.panelStates["main"].settings.defaultsDraft
                   |> Option.map (fun draft ->
                       draft.version, (ClientEditors.defaultValues "main" editing.panelStates["main"] editing)))
                  "conflict and reselection preserve both the value and its base version"

              Expect.equal
                  (selected.panelStates["main"].settings.defaultsDraft
                   |> Option.bind _.selectedField)
                  (Some SettingField.Model)
                  "selection belongs to the default draft"

              let discarded, _ =
                  act (ClientAction.UpdatePanel(PanelOwner.Conversation("main"), PanelAction.DiscardDefaults)) selected

              let _, effects = act ClientAction.ApplyDefaults discarded
              Expect.isEmpty effects "discarded edits cannot be submitted"

          testCase "connection setup reads its own current snapshot on every open"
          <| fun () ->
              let boot, effects =
                  act ClientAction.QueryConfiguration (ClientState.create "/project" "main")

              let first =
                  { SettingsFixtures.defaults with
                      version = "v1" }

              let latest =
                  { first with
                      version = "v2"
                      saved = { first.saved with model = "current" } }

              let boot = receive (sent effects |> fst) first boot
              let settings, effects = act (ClientAction.OpenPanel PanelKind.Settings) boot
              let settings = receive (sent effects |> fst) latest settings
              let setup, effects = act (ClientAction.OpenPanel PanelKind.Setup) settings
              let id, query = sent effects
              Expect.equal query (SettingsRequest.Get None) "setup owns a fresh read"
              Expect.isNone (panelSettings setup) "startup data is not installed as an editor snapshot"
              let loaded = receive id latest setup
              let shown = panelSettings loaded |> Option.get
              let editing = edit SettingField.Model "edited" shown.version loaded
              let saving, effects = act ClientAction.ApplyDefaults editing
              let id, request = sent effects

              Expect.equal
                  request
                  (SettingsRequest.SetDefaults("v2", [ SettingEdit.Model(Some "edited") ]))
                  "submit the displayed version"

              let saved = receive id { latest with version = "v3" } saving
              let closed = act ClientAction.ClosePanel saved |> fst
              let reopened, effects = act (ClientAction.OpenPanel PanelKind.Setup) closed
              let id, _ = sent effects
              let reloaded = receive id { latest with version = "v3" } reopened
              Expect.equal (panelSettings reloaded |> Option.map _.version) (Some "v3") "reopening reads again"

              Expect.equal
                  reloaded.conversationDefaults
                  (Some first)
                  "running defaults remain distinct from saved editor settings"

          testCase "covered settings panels receive successful and failed reads once"
          <| fun () ->
              for name in [ PanelKind.Model; PanelKind.Setup ] do
                  for succeeded in [ true; false ] do
                      let opened, effects =
                          act (ClientAction.OpenPanel name) (ClientState.create "/project" "main")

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

                      let received =
                          ClientTransition.update 110 40 (ClientEvent.Received event) covered |> fst

                      let restored = act ClientAction.ClosePanel received |> fst
                      Expect.equal restored.panel.Value.name name "return to the owning panel"
                      Expect.isNone restored.panel.Value.request "completion clears the saved request"
                      Expect.isFalse (restored.pending.ContainsKey id) "the request is retired"

                      if succeeded then
                          Expect.equal
                              (panelSettings restored)
                              (Some SettingsFixtures.defaults)
                              "saved panel keeps the response"
                      else
                          Expect.equal restored.panel.Value.notice (Some "read failed") "saved panel keeps the failure"

                      let duplicate =
                          ClientTransition.update 110 40 (ClientEvent.Received event) restored |> fst

                      Expect.equal
                          duplicate.panel
                          restored.panel
                          "duplicate completion cannot change the restored panel"

          testCase "different settings panels do not supersede each other's reads"
          <| fun () ->
              for reverse in [ false; true ] do
                  let model, effects =
                      act (ClientAction.OpenPanel PanelKind.Model) (ClientState.create "/project" "main")

                  let modelId, _ = sent effects
                  let setup, effects = act (ClientAction.OpenPanel PanelKind.Setup) model
                  let setupId, _ = sent effects
                  Expect.isTrue setup.pending[modelId].current "covered model still owns its read"

                  let modelReply =
                      { SettingsFixtures.defaults with
                          version = "model-version" }

                  let setupReply =
                      { SettingsFixtures.defaults with
                          version = "setup-version" }

                  let replies = [ modelId, modelReply; setupId, setupReply ]

                  let received =
                      (setup, (if reverse then List.rev replies else replies))
                      ||> List.fold (fun state (id, reply) -> receive id reply state)

                  Expect.equal (panelSettings received) (Some setupReply) "visible panel receives only its read"
                  let restored = act ClientAction.ClosePanel received |> fst

                  Expect.equal
                      (panelSettings restored)
                      (Some modelReply)
                      "covered panel receives its own read in either order"

          testCase "repeated same-name navigation instances retain their own reads"
          <| fun () ->
              for name in [ PanelKind.Model; PanelKind.Setup ] do
                  for reverse in [ false; true ] do
                      let first, effects =
                          act (ClientAction.OpenPanel name) (ClientState.create "/project" "main")

                      let firstId, _ = sent effects
                      let covered = act (ClientAction.OpenPanel PanelKind.Help) first |> fst
                      let second, effects = act (ClientAction.OpenPanel name) covered
                      let replacedId, _ = sent effects

                      let refreshed, effects =
                          act (ClientAction.QuerySettings(SettingsRequest.Get None)) second

                      let secondId, _ = sent effects

                      Expect.isTrue
                          refreshed.pending[firstId].current
                          "refresh cannot retire a covered same-name instance"

                      Expect.isFalse
                          refreshed.pending[replacedId].current
                          "only the active instance's old read is superseded"

                      let covered = act (ClientAction.OpenPanel PanelKind.Help) refreshed |> fst
                      let third, effects = act (ClientAction.OpenPanel name) covered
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
                  act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

              let oldId, _ = sent effects
              let closed = act ClientAction.ClosePanel first |> fst
              Expect.isFalse (closed.panels.ContainsKey first.activePanel.Value) "dismissal releases the page"
              let reopened, effects = act (ClientAction.OpenPanel PanelKind.Setup) closed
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
                          PanelOwner.Conversation("main"),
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
                  (ClientState.panelEditor (PanelField.Default SettingField.Model) "" late).Cursor
                  1
                  "a dismissed read cannot reset a newer field"

          testCase "disconnect ends loading on visible and covered pages without losing drafts"
          <| fun () ->
              let first, _ =
                  act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

              let edited = edit SettingField.Model "keep" "v1" first
              let covered = act (ClientAction.OpenPanel PanelKind.Model) edited |> fst

              let disconnected =
                  ClientTransition.update 110 40 (ClientEvent.Disconnected "offline") covered
                  |> fst

              Expect.isNone disconnected.panel.Value.request "visible page stops loading"
              Expect.isNone disconnected.panels[first.activePanel.Value].request "covered page stops loading"
              let returned = act ClientAction.ClosePanel disconnected |> fst

              Expect.equal
                  (ClientState.panelDefaultValues returned)
                  (Map.ofList [ SettingField.Model, "keep" ])
                  "navigation preserves the unsaved editor"

          testCase "refresh preserves edited fields and replaces untouched field text"
          <| fun () ->
              let opened, effects =
                  act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

              let initial = receive (sent effects |> fst) SettingsFixtures.defaults opened
              let moved = Galatea.Terminal.TextEditor("echo").SetCursor(1)

              let selected =
                  act
                      (ClientAction.UpdatePanel(
                          PanelOwner.Conversation("main"),
                          PanelAction.SetField(PanelField.Default SettingField.Model, moved)
                      ))
                      initial
                  |> fst

              let unchanged = refresh SettingsFixtures.defaults selected

              Expect.equal
                  (ClientState.panelEditor (PanelField.Default SettingField.Model) "" unchanged).Cursor
                  1
                  "an unchanged refresh preserves the cursor"

              let settings =
                  { SettingsFixtures.defaults with
                      version = "v2"
                      saved =
                          { SettingsFixtures.defaults.saved with
                              model = "server" } }

              let refreshed = refresh settings selected

              Expect.isNone
                  (ClientState.panelState refreshed).settings.defaultsDraft
                  "an untouched field is not a save draft"

              Expect.equal
                  (ClientState.panelEditor (PanelField.Default SettingField.Model) settings.saved.model refreshed).Text
                  "server"
                  "refresh replaces untouched text"

              let editor = Galatea.Terminal.TextEditor("server").SetCursor(2).Insert("!")

              let edited =
                  act
                      (ClientAction.UpdatePanel(
                          PanelOwner.Conversation("main"),
                          PanelAction.EditDefault(SettingField.Model, editor, "v2")
                      ))
                      refreshed
                  |> fst

              let refreshed = refresh { settings with version = "v3" } edited

              let field =
                  (ClientState.panelEditor (PanelField.Default SettingField.Model) "" refreshed)

              Expect.equal
                  (field.Text, field.Cursor, (field.Undo()).Text)
                  ("se!rver", 3, "server")
                  "refresh preserves text, cursor and undo together"

              Expect.equal
                  (ClientState.panelState refreshed).settings.defaultsDraft.Value.version
                  "v2"
                  "refresh cannot silently rebase the draft"

          testCase "successful save preserves the matching field's cursor and undo history"
          <| fun () ->
              let opened, effects =
                  act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

              let initial = receive (sent effects |> fst) SettingsFixtures.defaults opened
              let editor = Galatea.Terminal.TextEditor("echo").Insert("!")

              let edited =
                  act
                      (ClientAction.UpdatePanel(
                          PanelOwner.Conversation("main"),
                          PanelAction.EditDefault(SettingField.Model, editor, SettingsFixtures.defaults.version)
                      ))
                      initial
                  |> fst

              let saving, effects = act ClientAction.ApplyDefaults edited
              let moved = editor.SetCursor(2)

              let saving =
                  act
                      (ClientAction.UpdatePanel(
                          PanelOwner.Conversation("main"),
                          PanelAction.SetField(PanelField.Default SettingField.Model, moved)
                      ))
                      saving
                  |> fst

              let saved =
                  { SettingsFixtures.defaults with
                      version = "confirmed"
                      saved =
                          { SettingsFixtures.defaults.saved with
                              model = "echo!" } }

              let confirmed = receive (sent effects |> fst) saved saving
              let model = ClientState.panelState confirmed

              let editor =
                  ClientState.panelEditor (PanelField.Default SettingField.Model) "" confirmed

              Expect.isNone model.settings.defaultsDraft "the submitted edits are confirmed"

              Expect.equal
                  (editor.Text, editor.Cursor, (editor.Undo()).Text)
                  ("echo!", 2, "echo")
                  "confirmation does not rebuild an unchanged editor"

          testCase "configuration saves share one pending write across conversations and release on either result"
          <| fun () ->
              for succeeds in [ false; true ] do
                  let editing =
                      ClientState.create "/project" "main" |> edit SettingField.Model "first" "v1"

                  let saving, effects = act ClientAction.ApplyDefaults editing
                  let id, _ = sent effects
                  let other = ClientState.create "/other" "other"

                  let switched =
                      { saving with
                          selected = "other"
                          conversations = saving.conversations.Add("other", other.conversations["other"]) }
                      |> edit SettingField.Model "second" "v1"

                  let attempted, effects = act ClientAction.ApplyDefaults switched
                  Expect.isEmpty effects "another conversation cannot start a conflicting write"

                  let attempted, direct =
                      act
                          (ClientAction.QuerySettings(
                              SettingsRequest.SetDefaults("v1", [ SettingEdit.Model(Some "direct") ])
                          ))
                          attempted

                  Expect.isEmpty direct "typed direct requests use the same admission rule"

                  let completed =
                      if succeeds then
                          receive
                              id
                              { SettingsFixtures.defaults with
                                  version = "v2" }
                              attempted
                      else
                          ClientTransition.update
                              110
                              40
                              (ClientEvent.Received(
                                  Notification.Problem
                                      { id = Some id
                                        session = None
                                        code = ProblemCode.Refused
                                        text = "save failed" }
                              ))
                              attempted
                          |> fst

                  Expect.equal
                      (draftState completed.selected completed)
                      (draftState switched.selected switched)
                      "the waiting conversation keeps its draft"

                  let reviewed =
                      act
                          (ClientAction.UpdatePanel(
                              PanelOwner.Conversation("other"),
                              PanelAction.ReviewDefaults(if succeeds then "v2" else "v1")
                          ))
                          completed
                      |> fst

                  let _, effects = act ClientAction.ApplyDefaults reviewed
                  Expect.equal effects.Length 1 "a completed or failed save releases admission"

          testCase "disconnect releases save admission without resending or accepting a late receipt"
          <| fun () ->
              let editing =
                  ClientState.create "/project" "main" |> edit SettingField.Model "chosen" "v1"

              let saving, effects = act ClientAction.ApplyDefaults editing
              let id, _ = sent effects

              let disconnected, _ =
                  ClientTransition.update 110 40 (ClientEvent.Disconnected "test disconnect") saving

              Expect.isFalse
                  (disconnected.pending.ContainsKey id)
                  "a lost connection does not hold local write admission forever"

              Expect.equal
                  (draftState disconnected.selected disconnected)
                  (draftState editing.selected editing)
                  "the unconfirmed draft survives"

              let reconnected, effects =
                  ClientTransition.update 110 40 ClientEvent.Reconnected disconnected

              Expect.isFalse
                  (effects
                   |> List.exists (function
                       | ClientEffect.Send(Request.Settings(_, SettingsRequest.SetDefaults _)) -> true
                       | _ -> false))
                  "reconnect never repeats an uncertain write automatically"

              let late =
                  receive
                      id
                      { SettingsFixtures.defaults with
                          version = "v2" }
                      reconnected

              Expect.equal
                  (draftState late.selected late)
                  (draftState editing.selected editing)
                  "an old connection's receipt cannot clear the draft"

              let _, effects = act ClientAction.ApplyDefaults late
              let _, request = sent effects

              Expect.equal
                  request
                  (SettingsRequest.SetDefaults("v1", [ SettingEdit.Model(Some "chosen") ]))
                  "explicit submission retains the original version for backend conflict detection"

          testCase "refresh supersedes only the same settings panel's prior read"
          <| fun () ->
              let opened, effects =
                  act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

              let oldId, _ = sent effects

              let refreshed, effects =
                  act (ClientAction.QuerySettings(SettingsRequest.Get None)) opened

              let newId, _ = sent effects
              Expect.isFalse refreshed.pending[oldId].current "the old read is superseded"
              let stale = receive oldId SettingsFixtures.defaults refreshed
              Expect.isNone (panelSettings stale) "an old response cannot install data"
              Expect.equal stale.panel.Value.request (Some newId) "the new read keeps ownership"

              let latest =
                  { SettingsFixtures.defaults with
                      version = "latest" }

              let current = receive newId latest stale
              let duplicate = receive oldId SettingsFixtures.defaults current

              Expect.equal
                  (panelSettings duplicate)
                  (Some latest)
                  "stale and duplicate reads cannot replace the current result"

          testCase "default save and discard cannot clear the Session editor"
          <| fun () ->
              for discard in [ false; true ] do
                  let editing =
                      ClientState.create "/project" "main"
                      |> edit SettingField.Model "saved-default" "v1"

                  let saving, effects = act ClientAction.ApplyDefaults editing
                  let id, _ = sent effects

                  let switched =
                      act
                          (ClientAction.UpdatePanel(
                              PanelOwner.Conversation("main"),
                              PanelAction.SetSettingsScope SettingsScope.Session
                          ))
                          saving
                      |> fst

                  let key = (PanelField.Session SettingField.Model)

                  let editing =
                      act
                          (ClientAction.UpdatePanel(
                              PanelOwner.Conversation("main"),
                              PanelAction.SelectSessionField(SettingField.Model, "session-draft")
                          ))
                          switched
                      |> fst

                  let cleared =
                      if discard then
                          act
                              (ClientAction.UpdatePanel(PanelOwner.Conversation("main"), PanelAction.DiscardDefaults))
                              editing
                          |> fst
                      else
                          receive
                              id
                              { SettingsFixtures.defaults with
                                  version = "v2" }
                              editing

                  let model = ClientState.panelState cleared
                  Expect.isNone model.settings.defaultsDraft "the default draft is cleared"

                  Expect.equal
                      model.settings.selectedSessionField
                      (Some SettingField.Model)
                      "the Session editor stays open"

                  Expect.equal (ClientState.panelEditor key "" cleared).Text "session-draft" "the Session text survives"

          testCase "covered save receipts update the saved view and preserve newer edits"
          <| fun () ->
              for newerEdit in [ false; true ] do
                  let setup, effects =
                      act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

                  let loaded =
                      receive
                          (sent effects |> fst)
                          { SettingsFixtures.defaults with
                              version = "v1" }
                          setup

                  let editing = edit SettingField.Model "submitted" "v1" loaded
                  let saving, effects = act ClientAction.ApplyDefaults editing
                  let id, _ = sent effects

                  let saving =
                      if newerEdit then
                          edit SettingField.Model "newer" "v1" saving
                      else
                          saving

                  let model, effects = act (ClientAction.OpenPanel PanelKind.Model) saving
                  let modelRead, _ = sent effects
                  let model, effects = act ClientAction.QueryConfiguration model
                  let defaultsRead, _ = sent effects
                  let covered = act (ClientAction.OpenPanel PanelKind.Help) model |> fst

                  let received =
                      receive
                          id
                          { SettingsFixtures.defaults with
                              version = "v2" }
                          covered

                  Expect.isTrue
                      (received.pending.ContainsKey defaultsRead)
                      "running and project defaults have an independent read"

                  let returnedModel = act ClientAction.ClosePanel received |> fst

                  Expect.equal
                      (panelSettings returnedModel |> Option.map _.version)
                      (Some "v2")
                      "the covered model picker observes the saved configuration"

                  let returnedModel =
                      receive
                          modelRead
                          { SettingsFixtures.defaults with
                              version = "old" }
                          returnedModel

                  Expect.equal
                      (panelSettings returnedModel |> Option.map _.version)
                      (Some "v2")
                      "the replaced picker read cannot roll back confirmation"

                  let restored = act ClientAction.ClosePanel returnedModel |> fst

                  Expect.equal
                      (panelSettings restored |> Option.map _.version)
                      (Some "v2")
                      "the saved view gets the save result"

                  Expect.equal
                      restored.panel.Value.notice
                      (Some "Defaults saved. Restart the backend to apply them.")
                      "save feedback survives navigation"

                  let draft = (ClientState.panelState restored).settings.defaultsDraft

                  if newerEdit then
                      Expect.equal
                          (draft
                           |> Option.map (fun draft ->
                               draft.version, (ClientState.panelDefaultValues restored)[SettingField.Model]))
                          (Some("v1", "newer"))
                          "newer edits retain their base"
                  else
                      Expect.isNone draft "the unchanged submitted draft retires"

          testCase "save confirmation replaces overlapping reads in either response order and preserves new edits"
          <| fun () ->
              for readFirst in [ false; true ] do
                  for replyFirst in [ false; true ] do
                      for readFails in [ false; true ] do
                          let initial =
                              { SettingsFixtures.defaults with
                                  version = "v1" }

                          let saved =
                              { initial with
                                  version = "v2"
                                  saved =
                                      { initial.saved with
                                          model = "submitted" } }

                          let setup, effects =
                              act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

                          let loaded =
                              receive (sent effects |> fst) initial setup
                              |> edit SettingField.Model "submitted" initial.version

                          let saving, saveId, readId =
                              if readFirst then
                                  let reading, effects =
                                      act (ClientAction.QuerySettings(SettingsRequest.Get None)) loaded

                                  let readId, _ = sent effects
                                  let saving, effects = act ClientAction.ApplyDefaults reading

                                  Expect.equal
                                      saving.panel.Value.request
                                      (Some readId)
                                      "saving does not take ownership of the view's read"

                                  saving, sent effects |> fst, readId
                              else
                                  let saving, effects = act ClientAction.ApplyDefaults loaded
                                  let saveId, _ = sent effects

                                  let reading, effects =
                                      act (ClientAction.QuerySettings(SettingsRequest.Get None)) saving

                                  reading, saveId, sent effects |> fst

                          let editing = edit SettingField.Model "newer" initial.version saving

                          let readReply state =
                              if readFails then
                                  ClientTransition.update
                                      110
                                      40
                                      (ClientEvent.Received(
                                          Notification.Problem
                                              { id = Some readId
                                                session = None
                                                code = ProblemCode.Refused
                                                text = "Read failed." }
                                      ))
                                      state
                                  |> fst
                              else
                                  receive readId initial state

                          let confirmed =
                              if replyFirst then
                                  editing |> readReply |> receive saveId saved
                              else
                                  editing |> receive saveId saved |> readReply

                          Expect.equal (panelSettings confirmed) (Some saved) "a read cannot undo an acknowledged write"
                          Expect.isNone confirmed.panel.Value.request "the confirmed snapshot completes the view's read"
                          Expect.isEmpty confirmed.pending "both operations finish locally"
                          Expect.isNone confirmed.notice "confirmation resolves obsolete read errors"

                          Expect.equal
                              (draftState confirmed.selected confirmed)
                              (draftState editing.selected editing)
                              "new edits keep their reviewed version"

                          let refreshed, effects =
                              act (ClientAction.QuerySettings(SettingsRequest.Get None)) confirmed

                          let later = { saved with version = "v3" }
                          let refreshed = receive (sent effects |> fst) later refreshed

                          Expect.equal
                              (panelSettings refreshed)
                              (Some later)
                              "an explicit refresh after confirmation still works"

          testCase "save confirmation resolves editor read failures after their view closes"
          <| fun () ->
              let setup, effects =
                  act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

              let loaded = receive (sent effects |> fst) SettingsFixtures.defaults setup

              let saving, effects =
                  loaded
                  |> edit SettingField.Model "chosen" SettingsFixtures.defaults.version
                  |> act ClientAction.ApplyDefaults

              let saveId, _ = sent effects

              let refreshing, effects =
                  act (ClientAction.QuerySettings(SettingsRequest.Get None)) saving

              let readId, _ = sent effects

              let failed =
                  ClientTransition.update
                      110
                      40
                      (ClientEvent.Received(
                          Notification.Problem
                              { id = Some readId
                                session = None
                                code = ProblemCode.Refused
                                text = "Read failed." }
                      ))
                      refreshing
                  |> fst

              Expect.equal failed.notice (Some "Read failed.") "the read failure is visible before confirmation"
              let closed = act ClientAction.ClosePanel failed |> fst
              let settings, _ = act (ClientAction.OpenPanel PanelKind.Settings) closed

              let saved =
                  { SettingsFixtures.defaults with
                      version = "saved" }

              let confirmed = receive saveId saved settings
              Expect.isNone confirmed.notice "confirmation resolves read failures independently of view lifetime"

              Expect.equal (panelSettings confirmed) (Some saved) "the remaining editor receives confirmation"

          testCase "failed saves preserve independent reads and their drafts"
          <| fun () ->
              let setup, effects =
                  act (ClientAction.OpenPanel PanelKind.Setup) (ClientState.create "/project" "main")

              let readId, _ = sent effects
              let editing = edit SettingField.Model "unsent" "v1" setup
              let saving, effects = act ClientAction.ApplyDefaults editing
              let saveId, _ = sent effects

              let failed =
                  ClientTransition.update
                      110
                      40
                      (ClientEvent.Received(
                          Notification.Problem
                              { id = Some saveId
                                session = None
                                code = ProblemCode.Refused
                                text = "Configuration changed." }
                      ))
                      saving
                  |> fst

              Expect.equal failed.panel.Value.request (Some readId) "write failure does not finish the independent read"
              Expect.equal failed.notice (Some "Configuration changed.") "the write failure remains visible"
              let received = receive readId SettingsFixtures.defaults failed
              Expect.equal (panelSettings received) (Some SettingsFixtures.defaults) "the read still reaches its view"

              Expect.equal
                  received.notice
                  (Some "Configuration changed.")
                  "successful reading cannot resolve a failed write"

              Expect.equal
                  (draftState received.selected received)
                  (draftState editing.selected editing)
                  "failed writes preserve edits"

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
