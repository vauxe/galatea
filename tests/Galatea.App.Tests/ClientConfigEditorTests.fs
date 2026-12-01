module Galatea.App.ClientConfigEditorTests

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.TestSupport

open Galatea.App.ClientConfigTestFixture

let private multilineTargets =
    [ SettingsDetail.Instructions, ConfigFieldId.Instructions, ".md"
      SettingsDetail.Rules, ConfigFieldId.Rules RuleGroup.Allow, ".txt"
      SettingsDetail.Rules, ConfigFieldId.Rules RuleGroup.Ask, ".txt"
      SettingsDetail.Rules, ConfigFieldId.Rules RuleGroup.Deny, ".txt"
      SettingsDetail.Shell, ConfigFieldId.ShellPassEnv, ".txt"
      SettingsDetail.Mount None, ConfigFieldId.Mount MountField.Arguments, ".txt"
      SettingsDetail.Mount None, ConfigFieldId.Mount MountField.Environment, ".txt" ]

let private formTests =
    testList
        "forms"
        [ for label, create, expected in
              [ "Draft instructions",
                (fun () -> config () |> detail SettingsDetail.Instructions),
                ClientAction.Detail DetailAction.Save
                "Allow rules",
                (fun () -> config () |> detail SettingsDetail.Rules),
                ClientAction.Detail DetailAction.Save
                "Provider",
                (fun () -> config () |> detail (SettingsDetail.Provider None)),
                ClientAction.Detail DetailAction.Save
                "Provider auth path",
                (fun () ->
                    config ()
                    |> detail (SettingsDetail.Provider None)
                    |> set (field (ConfigFieldId.Provider ProviderField.Kind)) "chatgpt"),
                ClientAction.Detail DetailAction.Save
                "Profile.New",
                (fun () ->
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create ProfileDetail.New))),
                ClientAction.Detail DetailAction.Save
                "Profile.Edit",
                (fun () ->
                    initial ()
                    |> PanelRouter.openPanel (
                        PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Edit("reviewer", None)))
                    )),
                ClientAction.Detail DetailAction.Save
                "QuickSetup",
                (fun () ->
                    initial ()
                    |> PanelRouter.openPanel (
                        PanelPage.QuickSetup(
                            QuickSetupModel.Create(Some settings, Galatea.App.Common.ProviderPresets.openAi)
                        )
                    )),
                ClientAction.SaveQuickSetup ] do
              testCase ("Ctrl+S saves from every control in " + label)
              <| fun () ->
                  let state = create ()
                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 110 50 actions.Add state
                  let controls = UiLayout.focusables (UiFocus.scopeOf tree) ""
                  Expect.isNonEmpty controls "form has focusable controls"

                  for control in controls do
                      actions.Clear()
                      Expect.isTrue (tryPressFocused "Ctrl+S" control.Key tree) ("save from " + control.Key)

                      Expect.equal
                          (actions |> Seq.toList |> List.collect actionsOnly)
                          [ expected ]
                          ("exactly one save from " + control.Key)
          for label, create in
              [ "Providers", (fun () -> config () |> detail (SettingsDetail.Collection SettingsCollection.Providers))
                "SessionProfile", (fun () -> config () |> detail (SettingsDetail.SessionProfile []))
                "Settings", config
                "Composer", initial
                "Profiles",
                (fun () ->
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.Profiles(ProfilesModel.Create [ "reviewer" ])))
                "Profile.Loading",
                (fun () ->
                    initial ()
                    |> PanelRouter.openPanel (
                        PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Loading "reviewer"))
                    ))
                "Profile.ConfirmDelete",
                (fun () ->
                    initial ()
                    |> PanelRouter.openPanel (
                        PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.ConfirmDelete "reviewer"))
                    )) ] do
              testCase ("Ctrl+S stays unbound outside editable forms in " + label)
              <| fun () ->
                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 110 50 actions.Add (create ())
                  let controls = UiLayout.focusables (UiFocus.scopeOf tree) ""
                  Expect.isNonEmpty controls "view has focusable controls"

                  for control in controls do
                      Expect.isFalse (tryPressFocused "Ctrl+S" control.Key tree) ("unbound in " + control.Key)

                  Expect.isEmpty actions "no save or other action is dispatched"
          for target, id in
              [ SettingsDetail.TokenBudget, ConfigFieldId.TokenBudget
                SettingsDetail.Provider None, ConfigFieldId.Provider ProviderField.Name
                SettingsDetail.Provider None, ConfigFieldId.Provider ProviderField.AuthFile ] do
              testCase (sprintf "Enter saves scalar field %A / %A" target id)
              <| fun () ->
                  let state =
                      if target = SettingsDetail.TokenBudget then
                          session ()
                          |> apply (ClientAction.OpenPanel PanelKind.Settings)
                          |> PanelRouter.update (ClientPanel.acceptSettings settings)
                      else
                          config ()

                  let state = detail target state

                  let state =
                      if id = ConfigFieldId.Provider ProviderField.AuthFile then
                          state |> set (field (ConfigFieldId.Provider ProviderField.Kind)) "chatgpt"
                      else
                          state

                  let actions = ResizeArray<ClientAction>()
                  let screen, tree = frame 110 50 actions.Add state
                  let key = PanelKeys.entry PanelKind.SettingsDetail (field id)
                  Expect.isTrue (tryPressFocused "Enter" key tree) "field handles Enter"

                  Expect.equal
                      (actions |> Seq.toList |> List.collect actionsOnly)
                      [ ClientAction.Detail DetailAction.Save ]
                      "Enter directly saves once"

                  Expect.stringContains screen "↑↓ field · Enter/Ctrl+S save" "scalar keybar"
          testCase "Enter saves directly from every QuickSetup text field"
          <| fun () ->
              let state =
                  initial ()
                  |> PanelRouter.openPanel (
                      PanelPage.QuickSetup(
                          QuickSetupModel.Create(Some settings, Galatea.App.Common.ProviderPresets.openAi)
                      )
                  )

              let actions = ResizeArray<ClientAction>()
              let screen, tree = frame 110 50 actions.Add state

              let entries =
                  nodes tree
                  |> Seq.filter (fun node ->
                      match node.Element.Node with
                      | Edit _ -> true
                      | _ -> false)
                  |> Seq.toList

              Expect.isNonEmpty entries "setup has text fields"

              for entry in entries do
                  actions.Clear()
                  Expect.isTrue (tryPressFocused "Enter" entry.Element.Key tree) "field handles Enter"

                  Expect.equal
                      (actions |> Seq.toList |> List.collect actionsOnly)
                      [ ClientAction.SaveQuickSetup ]
                      "Enter saves setup once"

              Expect.stringContains screen "↑↓ field · ←→ preset · Enter/Ctrl+S save" "setup keybar"
          for key, expected in
              [ "Left", "chatgpt"
                "Right", "openai-compat"
                "Space", "openai-compat"
                "Enter", "openai-compat" ] do
              testCase ("Provider choice still steps on " + key)
              <| fun () ->
                  let state = config () |> detail (SettingsDetail.Provider None)
                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 110 50 actions.Add state
                  let id = ConfigFieldId.Provider ProviderField.Kind

                  let control =
                      PanelKeys.button PanelKind.SettingsDetail (("detail:choice:" + id.key))

                  Expect.isTrue (tryPressFocused key control tree) "choice handles key"
                  let emitted = actions |> Seq.toList |> List.collect actionsOnly
                  Expect.equal emitted.Length 1 "one choice update"
                  Expect.isFalse (List.contains (ClientAction.Detail DetailAction.Save) emitted) "no save"
                  let next = actions |> Seq.fold (fun state action -> apply action state) state
                  Expect.equal (DetailForms.read next.panel.Value id) expected "choice steps in the requested direction"
          for target in
              [ SettingsDetail.Provider None
                SettingsDetail.TokenBudget
                SettingsDetail.Mount None
                SettingsDetail.Hook(HookGroup.PreToolUse, None) ] do
              testCase (sprintf "compact scalar fields for %A" target)
              <| fun () ->
                  let state =
                      if target = SettingsDetail.TokenBudget then
                          let root =
                              { QueryResponseFixtures.snapshot "root" with
                                  root = "root"
                                  parent = None
                                  state = SessionRunState.Idle }

                          withSession root
                          |> apply (ClientAction.OpenPanel PanelKind.Settings)
                          |> PanelRouter.update (ClientPanel.acceptSettings settings)
                      else
                          config ()

                  let state = detail target state
                  let _, tree = frame 110 40 ignore state

                  let scalars =
                      nodes tree
                      |> Seq.filter (fun node ->
                          match node.Element.Node with
                          | Edit spec -> not spec.Multiline
                          | _ -> false)
                      |> Seq.toList

                  Expect.isNonEmpty scalars "scalar inputs exist"

                  for node in scalars do
                      Expect.equal node.Bounds.Height 1 "scalar input is one row"

                  let borders =
                      nodes tree
                      |> Seq.filter (fun node ->
                          match node.Element.Node with
                          | Bordered _ -> true
                          | _ -> false)

                  for border in borders do
                      Expect.isTrue
                          (nodes border
                           |> Seq.exists (fun node ->
                               match node.Element.Node with
                               | Edit spec -> spec.Multiline
                               | _ -> false))
                          "borders only enclose multiline wells"
          for target, id, _ in multilineTargets do
              testCase (sprintf "five-row well, editor action and keybar for %A / %A" target id)
              <| fun () ->
                  let state = config () |> detail target
                  let screen, tree = frame 110 40 ignore state

                  match (find (PanelKeys.entry PanelKind.SettingsDetail (field id)) tree).Element.Node with
                  | Edit spec ->
                      Expect.equal spec.MinimumRows 5 "five-row contract"

                      Expect.isGreaterThanOrEqual
                          (find (PanelKeys.entry PanelKind.SettingsDetail (field id)) tree).Bounds.Height
                          5
                          "actual well rows"
                  | _ -> failtest "expected well"

                  let editLabel =
                      match id with
                      | ConfigFieldId.Mount MountField.Arguments -> "[Edit Args in $EDITOR]"
                      | ConfigFieldId.Mount MountField.Environment -> "[Edit Env in $EDITOR]"
                      | ConfigFieldId.Rules group -> "[Edit " + group.key + " rules in $EDITOR]"
                      | _ -> "[Edit in $EDITOR]"

                  Expect.stringContains screen editLabel "external action visible"

                  Expect.stringContains screen "Enter newline · Ctrl+S save · Ctrl+G $EDITOR" "accurate keybar"
          testCase "MCP actions stay visible above the keybar at 40x12"
          <| fun () ->
              let state = config () |> detail (SettingsDetail.Mount None)
              let screen, tree = frame 40 12 ignore state
              let keybar = find (state.panel.Value.keyScope.key "keybar") tree

              for button, label in [ "detail:save", "[Save]"; "detail:cancel", "[Cancel]" ] do
                  let node = find (PanelKeys.button PanelKind.SettingsDetail button) tree
                  Expect.isGreaterThan node.Clip.Height 0 "action has visible rows"
                  Expect.isLessThan node.Bounds.Y keybar.Bounds.Y "action is strictly above keybar"
                  Expect.stringContains screen label "action is drawn"

              let _, normal = frame 84 24 ignore (config () |> detail SettingsDetail.Instructions)

              match
                  (find (PanelKeys.entry PanelKind.SettingsDetail (field ConfigFieldId.Instructions)) normal)
                      .Element.Node
              with
              | Edit spec -> Expect.equal spec.MinimumRows 5 "normal viewport retains five-row well"
              | _ -> failtest "expected instructions editor"
          testCase "short terminal clamps wells and keeps actions and keybar visible"
          <| fun () ->
              for width, height in [ 80, 24; 40, 12 ] do
                  let state = config () |> detail SettingsDetail.Instructions
                  let screen, tree = frame width height ignore state

                  let save = find (PanelKeys.button PanelKind.SettingsDetail "detail:save") tree

                  let keybar = find (state.panel.Value.keyScope.key "keybar") tree
                  Expect.isLessThan save.Bounds.Y keybar.Bounds.Y "Save remains above keybar"
                  Expect.stringContains screen "[Save]" "save visible"
                  Expect.stringContains screen "[Cancel]" "cancel visible" ]

let private externalTests =
    testList
        "external editor"
        [ testCase "pending form save refuses opening EDITOR without losing text"
          <| fun () ->
              let key = field (ConfigFieldId.Rules RuleGroup.Allow)

              let state = config () |> detail SettingsDetail.Rules |> set key "shell(git status)"

              let pending, effects = act (ClientAction.Detail DetailAction.Save) state
              let id, _, _ = defaultSave effects
              Expect.equal pending.panel.Value.request (Some id) "form save is pending"
              let refused, effects = act (ClientAction.OpenPanelExternalEditor key) pending
              Expect.isEmpty effects "editor is not launched"
              Expect.equal refused.panel.Value.editors pending.panel.Value.editors "form text and revisions stay intact"
              Expect.equal refused.panel.Value.request (Some id) "pending save stays owned"

              Expect.equal
                  refused.notice
                  (Some "Wait for the current request to finish before opening $EDITOR.")
                  "clear refusal"
          testCase "EDITOR return during a pending save survives the ACK closing the form"
          <| fun () ->
              let key = field (ConfigFieldId.Rules RuleGroup.Allow)

              let state = config () |> detail SettingsDetail.Rules |> set key "shell(git status)"

              let editing, effects = act (ClientAction.OpenPanelExternalEditor key) state

              let target, version =
                  match effects with
                  | [ ClientEffect.OpenExternalEditor(target, version, _, _) ] -> target, version
                  | _ -> failtest "expected editor launch"

              let saving, effects = act (ClientAction.Detail DetailAction.Save) editing
              let saveId, _, _ = defaultSave effects
              Expect.equal saving.panel.Value.request (Some saveId) "save started while editor owns terminal"

              let recovered, effects =
                  update (ClientEvent.ExternalEditFinished(target, version, Ok "edited rules")) saving

              Expect.isEmpty effects "return never writes pending form"
              Expect.equal recovered.panel.Value.editors[key].Text "shell(git status)" "pending payload stays intact"

              Expect.equal
                  recovered.notice
                  (Some "Panel changed while editing; edited text saved to Alerts")
                  "recovery notice"

              let draftId, draft = recovered.recoveredDrafts |> List.exactlyOne
              Expect.equal draft.editor.Text "edited rules" "returned text is retained"

              let saved, _ =
                  receive (Notification.Settings(saveId, { settings with version = "saved" })) recovered

              Expect.equal saved.panel.Value.name PanelKind.Settings "save ACK closes form"

              Expect.equal
                  (saved.recoveredDrafts |> List.exactlyOne |> snd).editor.Text
                  "edited rules"
                  "ACK cannot discard recovery"

              let alerts = apply (ClientAction.OpenPanel PanelKind.Notice) saved
              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 110 40 actions.Add alerts
              press "Enter" (find (alerts.panel.Value.keyScope.key ("copy-recovered:" + draftId)) tree)

              let _, effects =
                  actions
                  |> Seq.fold
                      (fun (state, effects) action -> let next, emitted = act action state in next, effects @ emitted)
                      (alerts, [])

              Expect.equal
                  effects
                  [ ClientEffect.Copy(saved.active.target, "edited rules") ]
                  "Alerts still copy exact returned text"
          for targetField, tabCount, expectedText in
              [ MountField.Arguments, 2, "--expected-argument"
                MountField.Environment, 3, "EXPECTED_ENV" ] do
              testCase (sprintf "tabbing from MCP env to %A EDITOR button keeps its explicit target" targetField)
              <| fun () ->
                  let args = field (ConfigFieldId.Mount MountField.Arguments)
                  let env = field (ConfigFieldId.Mount MountField.Environment)

                  let state =
                      config ()
                      |> detail (SettingsDetail.Mount None)
                      |> set args "--expected-argument"
                      |> set env "EXPECTED_ENV"

                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 84 24 actions.Add state
                  let targets = UiLayout.focusables (UiFocus.scopeOf tree) ""

                  let start =
                      { state.interaction.terminal with
                          FocusedKey = state.panel.Value.keyScope.key (PanelKeys.entry PanelKind.SettingsDetail env) }

                  let focused =
                      [ 1..tabCount ]
                      |> List.fold (fun focused _ -> UiFocus.move 1 targets focused) start

                  let expected = ConfigFieldId.Mount targetField

                  Expect.equal
                      focused.FocusedKey
                      (state.panel.Value.keyScope.key (
                          PanelKeys.button PanelKind.SettingsDetail ("detail:external-editor:" + expected.key)
                      ))
                      "keyboard reaches explicit button"

                  press "Enter" (find focused.FocusedKey tree)

                  let _, effects =
                      actions
                      |> Seq.fold
                          (fun (state, effects) action ->
                              let next, emitted = act action state in next, effects @ emitted)
                          (state, [])

                  Expect.equal
                      effects
                      [ ClientEffect.OpenExternalEditor(
                            ExternalEditTarget.Panel(state.panel.Value.scope, field expected, state.active),
                            state.panel.Value.editors[field expected].Version,
                            expectedText,
                            ".txt"
                        ) ]
                      "button launches the selected field as plain text"
          for target, id, extension in multilineTargets do
              testCase (sprintf "Ctrl+G opens %A / %A with %s" target id extension)
              <| fun () ->
                  let state = config () |> detail target |> set (field id) "original"
                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 110 40 actions.Add state
                  press "Ctrl+G" (find (PanelKeys.entry PanelKind.SettingsDetail (field id)) tree)

                  let pending, effects =
                      actions
                      |> Seq.fold
                          (fun (state, effects) action ->
                              let next, emitted = act action state in next, effects @ emitted)
                          (state, [])

                  let editor = state.panel.Value.editors[field id]

                  Expect.equal
                      effects
                      [ ClientEffect.OpenExternalEditor(
                            ExternalEditTarget.Panel(state.panel.Value.scope, field id, state.active),
                            editor.Version,
                            "original",
                            extension
                        ) ]
                      "scoped effect"

                  let updated, _ =
                      update
                          (ClientEvent.ExternalEditFinished(
                              ExternalEditTarget.Panel(state.panel.Value.scope, field id, state.active),
                              editor.Version,
                              Ok "edited\ntext"
                          ))
                          pending

                  Expect.equal updated.panel.Value.editors[field id].Text "edited\ntext" "matching revision applies"

                  Expect.equal
                      updated.focusOrigin.key
                      (Some(updated.panel.Value.keyScope.key (PanelKeys.entry PanelKind.SettingsDetail (field id))))
                      "focus returns to field"
          testCase "Edit in EDITOR button targets the primary multiline field"
          <| fun () ->
              let state =
                  config ()
                  |> detail SettingsDetail.Instructions
                  |> set (field ConfigFieldId.Instructions) "original"

              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 110 40 actions.Add state
              press "Enter" (find (PanelKeys.button PanelKind.SettingsDetail "detail:external-editor") tree)

              Expect.contains
                  (actions |> Seq.toList |> List.collect actionsOnly)
                  (ClientAction.OpenPanelExternalEditor(field ConfigFieldId.Instructions))
                  "button targets form field"
          for scenario in [ "closed"; "switched"; "changed" ] do
              testCase ("stale return preserves edited text in Alerts when " + scenario)
              <| fun () ->
                  let key = field ConfigFieldId.Instructions
                  let state = config () |> detail SettingsDetail.Instructions |> set key "original"
                  let pending, effects = act (ClientAction.OpenPanelExternalEditor key) state

                  let target, version =
                      match effects with
                      | [ ClientEffect.OpenExternalEditor(target, version, _, _) ] -> target, version
                      | _ -> failtest "expected edit effect"

                  let changed =
                      match scenario with
                      | "closed" -> apply ClientAction.ClosePanel pending
                      | "switched" -> pending |> apply ClientAction.ClosePanel |> detail SettingsDetail.Instructions
                      | _ -> set key "newer" pending

                  let recovered, effects =
                      update (ClientEvent.ExternalEditFinished(target, version, Ok "precious edited text")) changed

                  Expect.isEmpty effects "no unsolicited writes"

                  Expect.equal
                      recovered.notice
                      (Some "Panel changed while editing; edited text saved to Alerts")
                      "clear notice"

                  if scenario = "changed" then
                      Expect.equal recovered.panel.Value.editors[key].Text "newer" "newer text retained"

                  let id, draft = recovered.recoveredDrafts |> List.exactlyOne
                  Expect.equal draft.editor.Text "precious edited text" "returned text never discarded"
                  let _, copied = act (ClientAction.CopyRecovered id) recovered

                  Expect.equal
                      copied
                      [ ClientEffect.Copy(recovered.active.target, "precious edited text") ]
                      "copy access"

                  let alerts = apply (ClientAction.OpenPanel PanelKind.Notice) recovered
                  let _, tree = frame 110 40 ignore alerts

                  find (alerts.panel.Value.keyScope.key ("copy-recovered:" + id)) tree |> ignore
          testCase "editor error keeps current form text"
          <| fun () ->
              let key = field ConfigFieldId.Instructions
              let state = config () |> detail SettingsDetail.Instructions |> set key "original"
              let editor = state.panel.Value.editors[key]

              let updated, _ =
                  update
                      (ClientEvent.ExternalEditFinished(
                          ExternalEditTarget.Panel(state.panel.Value.scope, key, state.active),
                          editor.Version,
                          Error "editor failed"
                      ))
                      state

              Expect.equal updated.panel.Value.editors[key] editor "error preserves editor including revision"
              Expect.equal updated.notice (Some "editor failed") "error visible"
          testCase "Profile system prompt uses Markdown and five-row well"
          <| fun () ->
              let state =
                  initial ()
                  |> PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create ProfileDetail.New))

              let key = field (ConfigFieldId.Profile ProfileField.SystemPrompt)

              let state =
                  PanelRouter.update
                      (DetailForms.seedValues [ ConfigFieldId.Profile ProfileField.SystemPrompt, "prose" ])
                      state

              let _, effects = act (ClientAction.OpenPanelExternalEditor key) state

              match effects with
              | [ ClientEffect.OpenExternalEditor(ExternalEditTarget.Panel(_, actual, _), _, "prose", ".md") ] ->
                  Expect.equal actual key "profile prompt target"
              | _ -> failtestf "Unexpected effect %A" effects

              let screen, tree = frame 110 50 ignore state
              Expect.stringContains screen "[Edit in $EDITOR]" "profile has editor action"

              match (find (PanelKeys.entry PanelKind.ProfileDetail key) tree).Element.Node with
              | Edit spec -> Expect.equal spec.MinimumRows 5 "profile well minimum"
              | _ -> failtest "expected profile well" ]

let private runtimeTest =
    testCaseTask "panel editor suspends the terminal and round-trips through runWithEffects"
    <| fun () ->
        Fixtures.withDirectory "galatea-m3-editor-" (fun root ->
            task {
                use peer = new ClientConnectionFixture()
                use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                let token = lifetime.Token
                let terminal = TerminalInteractionTests.TestPresentation(width = 100, height = 36)

                let edits =
                    Channel.CreateUnbounded<(string * string) * TaskCompletionSource<Result<string, string>>>()

                let edit input (cancellation: CancellationToken) =
                    let result =
                        TaskCompletionSource<Result<string, string>>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        )

                    edits.Writer.TryWrite(input, result) |> ignore
                    result.Task.WaitAsync cancellation

                let running =
                    TerminalClient.runWithEffects
                        (Some edit)
                        None
                        terminal.Device
                        terminal.Attach
                        (fun _ -> Ok())
                        root
                        "draft"
                        peer.Connection
                        token

                do!
                    withAsyncCleanup
                        (fun () ->
                            task {
                                do! terminal.WaitForFocusedRegion("composer", token)
                                terminal.Push "/config\r"
                                do! terminal.WaitFor("◇ Config", token)
                                do! terminal.WaitForFocusedMetric(listKey, token)
                                terminal.Push "/instructions"
                                do! terminal.WaitFor("Instructions", token)
                                terminal.Push "\u001b[B\r"

                                let key =
                                    PanelKeys.entry PanelKind.SettingsDetail (field ConfigFieldId.Instructions)

                                do! terminal.WaitForFocusedMetric(key, token)
                                terminal.Push "panel text\u0007"
                                let! (input, extension), result = edits.Reader.ReadAsync token

                                Expect.equal
                                    (input, extension)
                                    ("panel text", ".md")
                                    "panel draft reaches injected worker"

                                Expect.isFalse terminal.App.Value.Running "terminal suspended before editor starts"
                                result.SetResult(Ok "returned from editor\nsecond line")
                                do! terminal.WaitFor("returned from editor", token)
                                do! terminal.WaitForFocusedMetric(key, token)
                                Expect.isTrue terminal.App.Value.Running "terminal resumed"
                                terminal.Push "\u0013"
                                do! terminal.WaitForFocusedMetric(listKey, token)
                                terminal.Push "\r"
                                do! terminal.WaitFor("returned from editor", token)
                            })
                        (fun () ->
                            task {
                                lifetime.Cancel()
                                do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                            })
            })


let tests =
    testList
        "config editor"
        [ testList "unit" [ formTests; externalTests ]
          testList "integration" [ runtimeTest ] ]
