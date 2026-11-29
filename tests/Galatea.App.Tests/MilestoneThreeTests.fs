module Galatea.App.MilestoneThreeTests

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

let private update event state = ClientTransition.update 0L event state
let private act action state = update (ClientEvent.Act action) state
let private apply action state = act action state |> fst

let private receive event state =
    update (ClientEvent.Received event) state

let private field id = PanelField.Detail id

let private set key text =
    apply (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SetFieldText(key, text)))

let private listKey =
    PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields

let private filterKey =
    PanelControlKey.entry PanelKind.Settings PanelField.SettingsFilter

let private pickerKey =
    PanelControlKey.list PanelKind.ModelPicker PanelListSlot.Main

let private settings =
    { SettingsFixtures.defaults with
        provider_models = Map.ofList [ "openai", [ "echo"; "next" ] ]
        provider_readiness =
            Map.ofList
                [ "openai",
                  { credential_present = true
                    status = "present" } ] }

let private initial () =
    let state =
        { ClientState.create "/project" "draft" with
            conversationDefaults = Some settings }

    ClientConversations.change "draft" (fun _ -> ClientState.draft state "/project") state

let private config () =
    initial ()
    |> apply (ClientAction.OpenPanel PanelKind.Settings)
    |> ClientPanels.update (fun panel ->
        { ClientPanel.acceptSettings settings panel with
            request = None })

let private withSession (snapshot: SessionSnapshot) =
    { ClientState.create "/project" snapshot.session with
        conversationDefaults = Some settings }
    |> receive (Notification.Session snapshot)
    |> fst

let private session () =
    withSession (QueryResponseFixtures.snapshot "root")

let private openPicker state =
    state
    |> apply ClientAction.OpenModelSettings
    |> ClientPanels.update (fun panel ->
        { ClientPanel.acceptSettings settings panel with
            request = None })

let private detail target state =
    apply (ClientAction.Detail(DetailAction.Open target)) state

let private choose =
    ClientAction.ModelPicker(ModelPickerAction.ApplyProvider(Some "openai", "next"))

let private requests effects =
    effects
    |> List.choose (function
        | ClientEffect.Send request -> Some request
        | _ -> None)

let private binding effects =
    requests effects
    |> List.pick (function
        | Request.Control(id, ControlRequest.Bind(_, binding)) -> Some(id, binding)
        | _ -> None)

let private defaultSave effects =
    requests effects
    |> List.pick (function
        | Request.Settings(id, SettingsRequest.Update(version, sections)) -> Some(id, version, sections)
        | _ -> None)

let private refuse id reason state =
    receive
        (Notification.Problem
            { id = Some id
              session = None
              code = ProblemCode.Refused
              text = reason })
        state

let private frame width height dispatch state =
    let palette = TerminalTheme.createForBackground None

    let element =
        TerminalClientView.render
            { columns = width
              lines = height
              palette = palette
              pulse = 0
              dispatch = dispatch



              terminalLink = None
              nextCompanionDisplay = fun display -> display.Next
              nextCompanionCharacter = None
              renderAvatar = None }
            state

    let bounds =
        { X = 0
          Y = 0
          Width = width
          Height = height }

    let tree =
        UiLayout.arrange state.interaction.terminal.View state.interaction.terminal.FocusedKey element bounds bounds

    let buffer = CellBuffer(width, height)

    UiDraw.draw
        (TerminalTheme.theme palette)
        (UiPrepare.update state.interaction.terminal.View tree)
        state.interaction.terminal.FocusedKey
        (HashSet<Arranged>(HashIdentity.Reference))
        ValueNone
        Style.Default
        buffer
        tree
    |> ignore

    String.concat "\n" [ for row in 0 .. height - 1 -> buffer.RowText row ], tree

let private find key tree =
    UiLayout.tryFind (fun node -> node.Element.Key = key) tree
    |> Option.defaultWith (fun () -> failtestf "Missing %s" key)

let rec private nodes (node: Arranged) =
    seq {
        yield node

        for child in node.Children do
            yield! nodes child
    }

let private configure (node: Arranged) =
    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = () }

    let bindings = Bindings(focus, node.Bounds)

    match node.Element.Node with
    | ListBox spec ->
        bindings.SelectedListIndex <- fun () -> Some spec.Selected
        bindings.Bind(KeyPress.Of Key.Enter, (fun () -> spec.OnActivate spec.Selected), BindingRole.Activate)
        bindings.Bind(KeyPress.Of Key.Up, ignore)
    | Button spec -> bindings.Bind(KeyPress.Of Key.Enter, spec.Activate, BindingRole.Activate)
    | _ -> ()

    node.Element.Configure |> List.iter (fun configure -> configure bindings)
    bindings

let rec private actionsOnly action =
    match action with
    | ClientAction.PanelGesture(_, actions) -> List.collect actionsOnly actions
    | action -> [ action ]

let private press key node =
    let chord = KeyChord.tryParse key |> Option.get

    (configure node).TryFind chord
    |> Option.defaultWith (fun () -> failtestf "No binding for %s" key)
    |> fun run -> run ()

let private tryPressFocused key focusedKey tree =
    let chord = KeyChord.tryParse key |> Option.get

    let binding =
        UiLayout.path focusedKey tree
        |> Option.defaultWith (fun () -> failtestf "Missing focused control %s" focusedKey)
        |> List.rev
        |> List.tryPick (fun node -> (configure node).TryFind chord)

    match binding with
    | Some run ->
        run ()
        true
    | None -> false

let private select key state =
    apply
        (ClientAction.UpdatePanel(
            PanelOwner.Active,
            PanelAction.SelectList(
                { panel = PanelKind.Settings
                  slot = PanelListSlot.SettingsFields },
                key
            )
        ))
        state

let private list state =
    let _, tree = frame 110 40 ignore state

    match (find listKey tree).Element.Node with
    | ListBox spec -> spec
    | _ -> failtest "Expected settings list"

let private configTests =
    testList
        "config"
        [ testCase "Config groups the settings in order"
          <| fun () ->
              let state = config ()
              Expect.equal state.focusOrigin.key (Some listKey) "list owns initial focus"

              let spec = list state

              let labels =
                  spec.Items |> List.map (fun row -> row.Split("  ", StringSplitOptions.None)[0])

              Expect.equal
                  labels
                  [ "Session"
                    "Model"
                    "Reasoning effort"
                    "Permission mode"
                    "Working directory"
                    "Allowed tools"
                    "Token budget"
                    "Profile"
                    "Instructions"
                    "Raw prompt"
                    ""
                    "Providers & extensions"
                    "Providers"
                    "Classifier model"
                    "Permission rules"
                    "Allow unsandboxed"
                    "Shell pass_env"
                    "MCP mounts"
                    "Lifecycle hooks"
                    ""
                    "Client"
                    "Backdrop dim"
                    "Avatar model"
                    "Companion"
                    "Companion display"
                    "Companion color"
                    "Companion emotes"
                    "Notifications" ]
                  "Config rows and order"

              Expect.isNone state.panel.Value.settingField "no inline editor"

              for label in [ "Reasoning effort"; "Permission mode"; "Notifications" ] do
                  let index = List.findIndex ((=) label) labels
                  let column, tone = spec.ValueColumns[index] |> Option.get
                  let value = spec.Items[index][column..]
                  Expect.stringStarts value "‹ " "choice opens with a left marker"
                  Expect.isTrue (value.EndsWith " ›") "choice closes with a right marker"
                  Expect.equal tone ListValueTone.SecondaryAccent "choice uses the secondary accent"
          testCase "filter activation stays on the top rule and Escape clears before closing"
          <| fun () ->
              let state = config ()
              let screen, baseline = frame 84 24 ignore state
              Expect.stringContains screen "◇ Config · " "idle top rule names Config"
              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 84 24 actions.Add state
              press "/" (find listKey tree)
              let active = actions |> Seq.fold (fun state action -> apply action state) state
              Expect.equal active.focusOrigin.key (Some filterKey) "slash activates filter"
              let screen, tree = frame 84 24 ignore active
              Expect.stringContains screen "◇ Config · ⌕ " "editing top rule still names Config"

              Expect.equal
                  (find filterKey tree).Bounds.Y
                  (find "inspector.sheet" baseline).Bounds.Y
                  "editor lives on rule"

              Expect.equal (find listKey tree).Bounds.Y (find listKey baseline).Bounds.Y "list never shifts"
              Expect.stringContains screen "[Esc Clear filter]" "active empty filter is visible"
              let filtered = set PanelField.SettingsFilter "model" active
              let screen, _ = frame 84 24 ignore filtered

              let total =
                  (list state).Items.Length
                  - (list state).SectionHeaders.Count
                  - (list state).Dividers.Count

              let matched =
                  (list filtered).Items.Length
                  - (list filtered).SectionHeaders.Count
                  - (list filtered).Dividers.Count

              Expect.stringContains screen (sprintf "(%d/%d)" matched total) "live matched and total counts"

              let keybar =
                  screen.Split('\n') |> Array.find (fun row -> row.Contains "[Esc Clear filter]")

              Expect.isTrue (keybar.EndsWith "[Esc Clear filter]") "the keybar owns the clear target"
              let cleared = apply ClientAction.Escape filtered
              Expect.equal (ClientState.pageText PanelField.SettingsFilter "" cleared) "" "Escape clears query"
              Expect.equal cleared.focusOrigin.key (Some listKey) "Escape restores list"
              Expect.isNone (apply ClientAction.Escape cleared).panel "next Escape closes Config"

              let empty =
                  config ()
                  |> apply (ClientAction.FocusPanelFilter PanelField.SettingsFilter)
                  |> apply ClientAction.Escape

              Expect.equal empty.focusOrigin.key (Some listKey) "empty active filter also exits"
          testCase "the Config filter keeps its title and query at 24 columns"
          <| fun () ->
              let state =
                  config ()
                  |> apply (ClientAction.FocusPanelFilter PanelField.SettingsFilter)
                  |> set PanelField.SettingsFilter "backdrop"

              let actions = ResizeArray<ClientAction>()
              let screen, tree = frame 24 24 actions.Add state
              let editor = find filterKey tree

              let expectHeading (screen: string) =
                  let row = screen.Split('\n')[editor.Bounds.Y]
                  Expect.stringContains row "◇ Config" "Config stays visible"
                  Expect.stringContains row "⌕ backdrop" "the prompt and typed query fit together"

              expectHeading screen

              for key in [ "Enter"; "Down" ] do
                  actions.Clear()
                  press key editor
                  let focused = actions |> Seq.fold (fun state action -> apply action state) state
                  Expect.equal focused.focusOrigin.key (Some listKey) "focus returns to the list"
                  let screen, _ = frame 24 24 ignore focused
                  expectHeading screen
          testCase "returning to an empty filter still focuses SettingsFields"
          <| fun () ->
              let state = config () |> set PanelField.SettingsFilter "no rows match"

              let returned =
                  state |> detail SettingsDetail.Instructions |> apply ClientAction.Escape

              Expect.equal returned.focusOrigin.key (Some listKey) "list focus is restored"
              let actions = ResizeArray<ClientAction>()
              let screen, tree = frame 84 24 actions.Add returned
              let target = find listKey tree
              Expect.isTrue (UiLayout.isFocusable target.Element) "empty result remains focusable"
              Expect.stringContains screen "No matching items." "empty result is explicit"
              press "/" target

              Expect.contains
                  (actions |> Seq.toList |> List.collect actionsOnly)
                  (ClientAction.FocusPanelFilter PanelField.SettingsFilter)
                  "filter remains reachable"
          testCase "Up at the first selectable row activates filter"
          <| fun () ->
              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 84 24 actions.Add (config ())
              press "Up" (find listKey tree)

              Expect.contains
                  (actions |> Seq.toList |> List.collect actionsOnly)
                  (ClientAction.FocusPanelFilter PanelField.SettingsFilter)
                  "Up reaches filter"
          for key, expected in
              [ "Left", SessionPermissionMode.Bypass
                "Right", SessionPermissionMode.Ask
                "Space", SessionPermissionMode.Ask ] do
              testCase ("permission step " + key)
              <| fun () ->
                  let state =
                      config ()
                      |> select (PanelField.SettingsRow SettingsRowId.SessionPermissionMode).key

                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 110 40 actions.Add state
                  press key (find listKey tree)

                  let next, effects =
                      actions
                      |> Seq.fold
                          (fun (state, effects) action ->
                              let next, emitted = act action state in next, effects @ emitted)
                          (state, [])

                  Expect.isEmpty effects "draft step sends no global write"

                  Expect.equal
                      (ClientState.conversation next).setup.permissionMode
                      (Some expected)
                      "session mode stepped"

          testCase "raw prompt choices respect direction when inheriting a profile"
          <| fun () ->
              let state =
                  config ()
                  |> ClientConversations.change "draft" (fun view ->
                      (view
                       |> ConversationState.setup (
                           { view.setup with
                               profile = Some "reviewer"
                               rawPrompt = None }
                       )))

              for key, expected in [ "Left", Some false; "Right", Some true; "Space", Some true ] do
                  let actions = ResizeArray<ClientAction>()

                  let selected =
                      select (PanelField.SettingsRow SettingsRowId.SessionRawPrompt).key state

                  let _, tree = frame 110 40 actions.Add selected
                  press key (find listKey tree)
                  let changed = actions |> Seq.fold (fun state action -> apply action state) selected

                  Expect.equal
                      (ClientState.conversation changed).setup.rawPrompt
                      expected
                      (key + " follows the choice direction")
          testCase "created profile, raw prompt and instructions remain read-only"
          <| fun () ->
              let state =
                  session ()
                  |> apply (ClientAction.OpenPanel PanelKind.Settings)
                  |> ClientPanels.update (ClientPanel.acceptSettings settings)

              for id in
                  [ SettingsRowId.SessionProfile
                    SettingsRowId.SessionRawPrompt
                    SettingsRowId.SessionInstructions ] do
                  let actions = ResizeArray<ClientAction>()
                  let state = select (PanelField.SettingsRow id).key state
                  let _, tree = frame 110 40 actions.Add state

                  for key in [ "Enter"; "Space"; "Left"; "Right" ] do
                      press key (find listKey tree)

                  Expect.isEmpty actions "read-only rows have no actions"
          testCase "General Model opens the same picker and restores the retained Config list"
          <| fun () ->
              let selected = (PanelField.Session SettingField.Model).key
              let state = config () |> set PanelField.SettingsFilter "model" |> select selected
              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 110 40 actions.Add state
              press "Enter" (find listKey tree)

              Expect.contains
                  (actions |> Seq.toList |> List.collect actionsOnly)
                  ClientAction.OpenModelSettings
                  "the Config row uses the shared picker"

              let picker = actions |> Seq.fold (fun state action -> apply action state) state
              let returned = apply ClientAction.Escape picker
              Expect.equal returned.panel.Value.scope state.panel.Value.scope "covered origin retained"
              Expect.equal (ClientState.pageText PanelField.SettingsFilter "" returned) "model" "query retained"
              Expect.equal returned.panel.Value.listSelections state.panel.Value.listSelections "selection retained"
              Expect.equal returned.focusOrigin.key (Some listKey) "list focus restored"
          for loaded, limit, expected in [ false, None, "Unavailable"; true, None, "No limit"; true, Some 123L, "123" ] do
              testCase (sprintf "child budget root loaded=%b limit=%A displays %s" loaded limit expected)
              <| fun () ->
                  let child =
                      { QueryResponseFixtures.snapshot "child" with
                          root = "absent-root"
                          parent = Some "absent-root" }

                  let state = withSession child

                  let state =
                      if loaded then
                          receive
                              (Notification.Session
                                  { QueryResponseFixtures.snapshot child.root with
                                      root = child.root
                                      parent = None
                                      budget_limit = limit })
                              state
                          |> fst
                      else
                          state

                  let state =
                      state
                      |> apply (ClientAction.OpenPanel PanelKind.Settings)
                      |> ClientPanels.update (ClientPanel.acceptSettings settings)
                      |> set PanelField.SettingsFilter "Token budget"

                  let screen, _ = frame 84 24 ignore state

                  let budget =
                      screen.Split '\n'
                      |> Array.find (fun row -> row.Contains "Token budget" && not (row.Contains "◇"))

                  Expect.stringContains budget expected "loaded, unlimited and unavailable remain distinct"

                  if not loaded then
                      Expect.isFalse (budget.Contains "No limit") "unknown budget is never unlimited"
                      let spec = list state
                      let index = spec.Items |> List.findIndex (fun row -> row.Contains "Token budget")

                      Expect.equal
                          (spec.ValueColumns[index] |> Option.map snd)
                          (Some ListValueTone.Muted)
                          "unavailable value is muted"
          testCase "a closed child can visit its open root from the Token budget row"
          <| fun () ->
              let root =
                  { QueryResponseFixtures.snapshot "root" with
                      budget_limit = Some 123L }

              let child =
                  { QueryResponseFixtures.snapshot "child" with
                      parent = Some root.session
                      root = root.session
                      state = SessionRunState.Closed }

              let state =
                  withSession child
                  |> receive (Notification.Session root)
                  |> fst
                  |> apply (ClientAction.OpenPanel PanelKind.Settings)
                  |> set PanelField.SettingsFilter "Token budget"
                  |> select PanelField.TokenBudget.key

              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 84 24 actions.Add state
              press "Enter" (find listKey tree)
              let visited = actions |> Seq.fold (fun state action -> apply action state) state
              Expect.equal visited.selected root.session "activation visits the root"
              Expect.equal visited.panel.Value.name PanelKind.Settings "the root opens in Config"
          for value, expected in [ "123", 123L; "", 0L; "0", 0L ] do
              testCase (sprintf "compact Token budget saves %A" value)
              <| fun () ->
                  let root =
                      { QueryResponseFixtures.snapshot "root" with
                          root = "root"
                          parent = None
                          state = SessionRunState.Idle }

                  let state =
                      withSession root
                      |> apply (ClientAction.OpenPanel PanelKind.Settings)
                      |> ClientPanels.update (ClientPanel.acceptSettings settings)
                      |> detail SettingsDetail.TokenBudget

                  let saved, effects =
                      state
                      |> set (field DetailFieldId.TokenBudget) value
                      |> act (ClientAction.Detail DetailAction.Save)

                  Expect.contains
                      (requests effects
                       |> List.map (function
                           | Request.Control(_, control) -> Some control
                           | _ -> None))
                      (Some(ControlRequest.Budget("root", expected)))
                      "Budget semantics"

                  Expect.equal saved.panel.Value.name PanelKind.Settings "returns to Config"
                  Expect.equal saved.focusOrigin.key (Some listKey) "returns to list"
          for value in [ "-1"; "bad"; "9223372036854775808" ] do
              testCase ("budget rejects " + value)
              <| fun () ->
                  let root =
                      { QueryResponseFixtures.snapshot "root" with
                          root = "root"
                          parent = None
                          state = SessionRunState.Idle }

                  let state =
                      withSession root
                      |> apply (ClientAction.OpenPanel PanelKind.Settings)
                      |> ClientPanels.update (ClientPanel.acceptSettings settings)
                      |> detail SettingsDetail.TokenBudget
                      |> set (field DetailFieldId.TokenBudget) value

                  let refused, effects = act (ClientAction.Detail DetailAction.Save) state
                  Expect.isEmpty effects "invalid budget never sends"
                  Expect.equal refused.panel.Value.name PanelKind.SettingsDetail "keeps editable text"
                  Expect.stringContains refused.notice.Value "nonnegative integer" "clear refusal" ]

let private pickerTests =
    testList
        "model picker"
        [ testCase "default-save uncertainty survives reconnect until dismissal or a successful model save"
          <| fun () ->
              let pending, effects = config () |> openPicker |> act choose

              let id, _, _ = defaultSave effects
              let disconnected, _ = update (ClientEvent.Disconnected "transport lost") pending
              Expect.isFalse (disconnected.pending.ContainsKey id) "uncertain write is retired"
              let reconnected, _ = update ClientEvent.Reconnected disconnected

              let warning =
                  "Applied to this chat; saving global default was unconfirmed after disconnect."

              Expect.equal reconnected.notice (Some warning) "persistent partial success outlives connection notice"
              Expect.equal (ClientState.conversation reconnected).model (Some "next") "draft keeps selected model"

              let screen, _ = frame 110 40 ignore reconnected
              Expect.stringContains screen warning "Config still surfaces uncertainty"
              let alerts = apply (ClientAction.OpenPanel PanelKind.Notice) reconnected
              let screen, _ = frame 110 40 ignore alerts
              Expect.stringContains screen warning "Alerts retain uncertainty"

              let dismissed = apply ClientAction.DismissNotice reconnected

              Expect.isTrue
                  dismissed.feedback.conditions[(FeedbackOwner.ChatDefaultSave DefaultSaveSection.Model)].dismissed
                  "explicit dismissal"

              let retry, effects = reconnected |> openPicker |> act choose

              Expect.equal retry.notice (Some warning) "starting another save does not erase uncertainty"
              let retryId, _, _ = defaultSave effects

              let saved, _ =
                  receive (Notification.Settings(retryId, { settings with version = "saved" })) retry

              Expect.isFalse
                  (saved.feedback.conditions.ContainsKey(FeedbackOwner.ChatDefaultSave DefaultSaveSection.Model))
                  "confirmed save supersedes warning"
          testCase "late bind success and default failure remain visible in another chat's Config"
          <| fun () ->
              let pending, effects = session () |> openPicker |> act choose

              let bindId, _ = binding effects

              let other, _ =
                  receive (Notification.Session(QueryResponseFixtures.snapshot "other")) pending

              let other =
                  other
                  |> apply (ClientAction.SelectSession "other")
                  |> apply (ClientAction.OpenPanel PanelKind.Settings)
                  |> ClientPanels.update (ClientPanel.acceptSettings settings)

              let bound, effects =
                  receive (Notification.Accepted(bindId, "root", "control", 0L)) other

              let saveId, _, _ = defaultSave effects
              let failed, _ = refuse saveId "disk full" bound
              Expect.equal failed.selected "other" "stays in the second chat"
              Expect.equal failed.panel.Value.name PanelKind.Settings "second chat's Config stays open"
              let warning = "Applied to this chat; saving global default failed: disk full"

              let condition =
                  failed.feedback.conditions[(FeedbackOwner.ChatDefaultSave DefaultSaveSection.Model)]

              Expect.isNone condition.target "warning is shared across conversations"
              Expect.stringContains condition.text "root" "warning identifies the originating chat"
              let screen, tree = frame 110 40 ignore failed
              Expect.stringContains screen warning "partial success is visible in the second Config"
              let palette = TerminalTheme.createForBackground None

              Expect.isTrue
                  (nodes tree
                   |> Seq.exists (fun node ->
                       match node.Element.Node with
                       | Label(lines, _) ->
                           lines
                           |> List.collect id
                           |> List.exists (fun span ->
                               span.Text.Contains warning
                               && span.Style = (TerminalTheme.foreground palette.Attention
                                                |> Style.withAttributes TextAttributes.Bold))
                       | _ -> false))
                  "partial-success warning uses amber"
          for active in [ false; true ] do
              testCase (sprintf "Model picker shows provider, model and checked save-default active=%b" active)
              <| fun () ->
                  let state = if active then session () else initial ()

                  let picker =
                      state
                      |> ClientConversations.change state.selected (fun view ->
                          ConversationState.modelChoice (BindingChoice.Explicit "chat-override") view)
                      |> openPicker

                  let screen, _ = frame 84 24 ignore picker
                  Expect.stringContains screen "Select model · openai / chat-override" "current provider and model"
                  Expect.stringContains screen "[x] Also save as default for new chats" "default enabled"
          testCase "Interactive binds before saving defaults and bind refusal skips save"
          <| fun () ->
              let state = session () |> openPicker
              let pending, effects = act choose state
              let id, _ = binding effects
              Expect.equal (requests effects).Length 1 "only Bind initially"

              match pending.pending[id].context with
              | RequestContext.SaveDefaultAfterBind(version, ConfigurationSection.Model(Some model)) ->
                  Expect.equal version settings.version "follow-up version is captured"
                  Expect.equal model.model "next" "follow-up selection is captured"
              | _ -> failtest "Bind owns follow-up default save"

              let refused, effects = refuse id "bind refused" pending
              Expect.isEmpty effects "failed Bind cannot save defaults"
              Expect.equal refused.notice (Some "bind refused") "bind error is visible"

              let accepted, effects =
                  receive (Notification.Accepted(id, "root", "control", 0L)) pending

              let saveId, _, _ = defaultSave effects
              let snapshot = QueryResponseFixtures.snapshot "root"

              let applied, _ =
                  receive
                      (Notification.Session
                          { snapshot with
                              binding = { snapshot.binding with model = "next" } })
                      accepted

              let failed, _ = refuse saveId "version conflict" applied

              Expect.equal
                  failed.notice
                  (Some "Applied to this chat; saving global default failed: version conflict")
                  "explicit partial success"

              Expect.equal (ClientState.conversation failed).model (Some "next") "chat binding retained"
          testCase "Permission mode writes the default only after Bind and preserves rules"
          <| fun () ->
              let field = PanelField.SettingsRow SettingsRowId.SessionPermissionMode

              let permissions =
                  { ConfigForms.emptyPermissions with
                      mode = Some "bypass"
                      allow_unsandboxed = Some false
                      deny = Some [ "file.write" ] }

              let config =
                  { settings with
                      config =
                          { settings.config with
                              permissions = Some permissions } }

              let openMode source =
                  source
                  |> apply (ClientAction.OpenPanel PanelKind.Settings)
                  |> ClientPanels.update (ClientPanel.acceptSettings config)
                  |> apply (ClientAction.OpenSettingChoice field)

              let choose mode =
                  ClientAction.ChoicePicker(ChoicePickerAction.Confirm(ChoiceValue.Permission mode))

              let toggle = ClientAction.ChoicePicker ChoicePickerAction.ToggleDefault
              let picker = session () |> openMode
              let unchecked, effects = act (choose SessionPermissionMode.Auto) picker
              let id, request = binding effects
              Expect.equal request.permission_mode (Some SessionPermissionMode.Auto) "only this chat"

              let _, effects =
                  receive (Notification.Accepted(id, "root", "control", 0L)) unchecked

              Expect.isEmpty effects "unchecked Bind has no default write"

              let requested, effects =
                  picker |> apply toggle |> act (choose SessionPermissionMode.Auto)

              let id, _ = binding effects
              let _, refused = refuse id "permission refused" requested
              Expect.isEmpty refused "refused Bind stops the workflow"

              let accepted, effects =
                  receive (Notification.Accepted(id, "root", "control", 0L)) requested

              let save, version, sections = defaultSave effects
              Expect.equal version config.version "version from the picker"

              Expect.equal
                  sections
                  [ ConfigurationSection.Permissions(Some { permissions with mode = Some "auto" }) ]
                  "all other policy fields survive"

              let failed, _ = refuse save "disk full" accepted

              Expect.stringContains
                  failed.notice.Value
                  "Applied to this chat; saving global default failed"
                  "partial success is visible"

              for status in [ SessionRunState.Running; SessionRunState.Waiting; SessionRunState.Closed ] do
                  let snapshot = QueryResponseFixtures.snapshot "root"

                  let blocked =
                      withSession
                          { snapshot with
                              state = status
                              stepping = status = SessionRunState.Running }
                      |> openMode
                      |> apply toggle

                  let _, effects = act (choose SessionPermissionMode.Plan) blocked
                  Expect.isEmpty effects "no Bind or default write while Plan is unavailable"

              let draft, effects =
                  initial ()
                  |> openMode
                  |> apply toggle
                  |> act (choose SessionPermissionMode.Bypass)

              defaultSave effects |> ignore

              Expect.equal
                  (ClientState.conversation draft).setup.permissionMode
                  (Some SessionPermissionMode.Bypass)
                  "draft stores an explicit mode"
          testCase "draft default failure preserves explicit binding"
          <| fun () ->
              let state = config () |> openPicker
              let pending, effects = act choose state
              Expect.equal (ClientState.conversation pending).model (Some "next") "draft updates immediately"
              let id, _, _ = defaultSave effects
              let failed, _ = refuse id "disk full" pending
              Expect.equal (ClientState.conversation failed).model (Some "next") "failed save keeps draft binding"

              Expect.equal
                  failed.notice
                  (Some "Applied to this chat; saving global default failed: disk full")
                  "same partial success notice"

              let screen, _ = frame 110 40 ignore failed

              Expect.stringContains
                  screen
                  "Applied to this chat; saving global default failed: disk full"
                  "partial success remains visible over Config"
          testCase "confirming the displayed draft Permission mode pins it on the first message"
          <| fun () ->
              let profiles =
                  initial () |> ClientPanels.openPanel (PanelState.Profiles [ "bypass-profile" ])

              let draft =
                  profiles
                  |> apply (ClientAction.Detail(DetailAction.StartProfileNamed("bypass-profile", false)))

              let view = ClientState.conversation draft
              Expect.equal view.setup.profile (Some "bypass-profile") "Session will inherit the profile"
              Expect.isNone view.setup.permissionMode "no explicit draft choice yet"

              let field = PanelField.SettingsRow SettingsRowId.SessionPermissionMode

              let picker =
                  draft
                  |> apply (ClientAction.OpenPanel PanelKind.Settings)
                  |> ClientPanels.update (ClientPanel.acceptSettings settings)
                  |> apply (ClientAction.OpenSettingChoice field)

              match picker.panel.Value.state with
              | PanelState.ChoicePicker { saveDefault = Some false } -> ()
              | actual -> failtestf "Expected unchecked save-default, got %A" actual

              let key =
                  { panel = PanelKind.ChoicePicker
                    slot = PanelListSlot.Main }

              Expect.equal picker.panel.Value.listSelections[key] "auto" "global Auto is the displayed choice"

              let confirmed, effects =
                  act
                      (ClientAction.ChoicePicker(
                          ChoicePickerAction.Confirm(ChoiceValue.Permission SessionPermissionMode.Auto)
                      ))
                      picker

              Expect.isEmpty effects "confirming for a draft is local"

              Expect.equal
                  (ClientState.conversation confirmed).setup.permissionMode
                  (Some SessionPermissionMode.Auto)
                  "explicit confirmation overrides inherited permission"

              let _, effects =
                  confirmed
                  |> apply ClientAction.ClosePanel
                  |> apply (ClientAction.InsertComposerText "hello")
                  |> act ClientAction.ComposerEnter

              match requests effects with
              | [ Request.Message { target = MessageTarget.Selector(_, setup) } ] ->
                  Expect.equal setup.profile (Some "bypass-profile") "creation still selects the profile"

                  Expect.equal
                      setup.permission_mode
                      (Some SessionPermissionMode.Auto)
                      "creation sends the explicit override"
              | actual -> failtestf "Expected a draft message, got %A" actual
          testCase "partial default-save conditions are resolved independently"
          <| fun () ->
              let saveModel state = state |> openPicker |> act choose

              let savePermissions state =
                  state
                  |> apply (ClientAction.OpenSettingChoice(PanelField.SettingsRow SettingsRowId.SessionPermissionMode))
                  |> apply (ClientAction.ChoicePicker ChoicePickerAction.ToggleDefault)
                  |> act (
                      ClientAction.ChoicePicker(
                          ChoicePickerAction.Confirm(ChoiceValue.Permission SessionPermissionMode.Ask)
                      )
                  )

              let failSave save state =
                  let pending, effects = save state
                  let id, _, _ = defaultSave effects
                  refuse id "disk full" pending |> fst

              let completeSave save state =
                  let pending, effects = save state
                  let id, _, _ = defaultSave effects
                  receive (Notification.Settings(id, settings)) pending |> fst

              for section, save, other, saveOther in
                  [ DefaultSaveSection.Model, saveModel, DefaultSaveSection.Permissions, savePermissions
                    DefaultSaveSection.Permissions, savePermissions, DefaultSaveSection.Model, saveModel ] do
                  let owner = FeedbackOwner.ChatDefaultSave section

                  let saved =
                      config () |> failSave save |> failSave saveOther |> completeSave saveOther

                  Expect.stringContains
                      saved.feedback.conditions[owner].text
                      "disk full"
                      "other section leaves the warning"

                  Expect.isFalse
                      (saved.feedback.conditions.ContainsKey(FeedbackOwner.ChatDefaultSave other))
                      "saved section clears"

                  let resolved = completeSave save saved

                  Expect.isFalse
                      (resolved.feedback.conditions.ContainsKey owner)
                      "saving the original section resolves it"
          testCase "Interactive still applies the chat when another default write is pending"
          <| fun () ->
              for active in [ false; true ] do
                  let state = if active then session () else config ()

                  let pending, _ =
                      ClientState.querySettings
                          RequestContext.Default
                          (SettingsRequest.Update(
                              settings.version,
                              [ ConfigurationSection.Model settings.config.model ]
                          ))
                          state

                  let applied, effects = pending |> openPicker |> act choose

                  let finished =
                      if active then
                          let id, _ = binding effects
                          receive (Notification.Accepted(id, "root", "control", 0L)) applied |> fst
                      else
                          Expect.equal
                              (ClientState.conversation applied).model
                              (Some "next")
                              "draft applied before busy save refusal"

                          applied

                  Expect.stringContains
                      finished.notice.Value
                      "Applied to this chat; saving global default failed: A default settings save is already pending."
                      "busy default write produces explicit partial success"
          for active in [ false; true ] do
              testCase (sprintf "Unchecked model picker active=%b applies only the chat" active)
              <| fun () ->
                  let state = if active then session () else initial ()

                  let state =
                      state
                      |> apply (ClientAction.OpenPanel PanelKind.Settings)
                      |> ClientPanels.update (ClientPanel.acceptSettings settings)

                  let selected, effects =
                      state
                      |> openPicker
                      |> apply (ClientAction.ModelPicker ModelPickerAction.ToggleDefault)
                      |> act choose

                  if active then
                      binding effects |> ignore
                  else
                      Expect.equal (ClientState.conversation selected).model (Some "next") "draft binding"

                  Expect.isFalse
                      (requests effects
                       |> List.exists (function
                           | Request.Settings(_, SettingsRequest.Update _) -> true
                           | _ -> false))
                      "no default update"

                  Expect.equal selected.panel.Value.name PanelKind.Settings "back to Config"
                  Expect.equal selected.focusOrigin.key (Some listKey) "list focus"

              testCase (sprintf "Advanced model form active=%b preserves chat and limits" active)
              <| fun () ->
                  let state =
                      if active then
                          session ()
                      else
                          initial ()
                          |> apply (ClientAction.SetBinding(None, Some "explicit", Some "high"))

                  let before = ClientState.conversation state

                  let state =
                      state
                      |> apply (ClientAction.OpenPanel PanelKind.Settings)
                      |> ClientPanels.update (ClientPanel.acceptSettings settings)

                  let picker = openPicker state
                  let screen, _ = frame 110 40 ignore picker
                  Expect.stringContains screen "Model limits & advanced…" "advanced action exists"

                  let selected, effects =
                      picker
                      |> detail (SettingsDetail.Model false)
                      |> set (field (DetailFieldId.Model ModelField.Model)) "next"
                      |> act (ClientAction.Detail DetailAction.Save)

                  Expect.isFalse
                      (requests effects
                       |> List.exists (function
                           | Request.Control _ -> true
                           | _ -> false))
                      "never Bind"

                  Expect.equal
                      (ClientState.conversation selected).modelChoice
                      before.modelChoice
                      "explicit or live binding unchanged"

                  let id, _, sections = defaultSave effects

                  match sections with
                  | [ ConfigurationSection.Model(Some model) ] ->
                      Expect.equal model.max_tokens settings.config.model.Value.max_tokens "output limit retained"

                      Expect.equal
                          model.context_window
                          settings.config.model.Value.context_window
                          "context window retained"
                  | _ -> failtest "expected model section"

                  let saved, _ =
                      receive
                          (Notification.Settings(
                              id,
                              { settings with
                                  version = "new"
                                  config =
                                      { settings.config with
                                          model =
                                              Some
                                                  { settings.config.model.Value with
                                                      model = "next" } } }
                          ))
                          selected

                  Expect.equal
                      (ClientState.conversation saved).modelChoice
                      before.modelChoice
                      "receipt preserves explicit override"

                  Expect.equal saved.panel.Value.name PanelKind.Settings "back to Config"
          for saveDefault in [ false; true ] do
              testCase (sprintf "Custom model honors save-default=%b and Escape cancels its editor" saveDefault)
              <| fun () ->
                  let state =
                      config ()
                      |> openPicker
                      |> (if saveDefault then
                              id
                          else
                              apply (ClientAction.ModelPicker ModelPickerAction.ToggleDefault))
                      |> apply (ClientAction.ModelPicker(ModelPickerAction.EditCustom(Some "openai")))

                  let closed = apply ClientAction.Escape state
                  Expect.equal closed.panel.Value.name PanelKind.ModelPicker "picker stays open"
                  Expect.isNone closed.panel.Value.settingField "custom entry closed"

                  let actions = ResizeArray<ClientAction>()
                  let state = set PanelField.CustomModel "custom-s" state
                  let _, tree = frame 110 40 actions.Add state
                  press "Enter" (find (PanelControlKey.entry PanelKind.ModelPicker PanelField.CustomModel) tree)

                  let applied, effects =
                      actions
                      |> Seq.fold
                          (fun (state, effects) action ->
                              let next, emitted = act action state in next, effects @ emitted)
                          (state, [])

                  if saveDefault then
                      defaultSave effects |> ignore
                  else
                      Expect.isEmpty effects "unchecked custom model applies locally"

                  Expect.equal (ClientState.conversation applied).model (Some "custom-s") "explicit draft model"
          testCase "Model picker keeps advanced limits available without configured providers"
          <| fun () ->
              let state =
                  config ()
                  |> openPicker
                  |> ClientPanels.update (ClientPanel.acceptSettings SettingsFixtures.unconfigured)

              let screen, _ = frame 110 40 ignore state
              Expect.stringContains screen "Quick setup…" "setup remains available"
              Expect.stringContains screen "Model limits & advanced…" "advanced form remains reachable"
          testCase "Advanced action replaces the model picker in the same layer"
          <| fun () ->
              let state = config () |> openPicker
              let state = detail (SettingsDetail.Model false) state

              Expect.equal
                  state.panel.Value.state
                  (PanelState.SettingsDetail(SettingsDetail.Model false, Some settings))
                  "advanced form opens"

              Expect.equal
                  (apply ClientAction.Escape state).panel.Value.name
                  PanelKind.Settings
                  "returns directly to Config" ]

let private multilineTargets =
    [ SettingsDetail.Instructions, DetailFieldId.Instructions, ".md"
      SettingsDetail.Rules, DetailFieldId.Rules RuleGroup.Allow, ".txt"
      SettingsDetail.Rules, DetailFieldId.Rules RuleGroup.Ask, ".txt"
      SettingsDetail.Rules, DetailFieldId.Rules RuleGroup.Deny, ".txt"
      SettingsDetail.Shell, DetailFieldId.ShellPassEnv, ".txt"
      SettingsDetail.Mount None, DetailFieldId.Mount MountField.Arguments, ".txt"
      SettingsDetail.Mount None, DetailFieldId.Mount MountField.Environment, ".txt" ]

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
                    |> set (field (DetailFieldId.Provider ProviderField.Kind)) "chatgpt"),
                ClientAction.Detail DetailAction.Save
                "Profile.New",
                (fun () ->
                    initial ()
                    |> ClientPanels.openPanel (PanelState.ProfileDetail ProfileDetail.New)),
                ClientAction.Detail DetailAction.Save
                "Profile.Edit",
                (fun () ->
                    initial ()
                    |> ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.Edit("reviewer", None)))),
                ClientAction.Detail DetailAction.Save
                "QuickSetup",
                (fun () ->
                    initial ()
                    |> ClientPanels.openPanel (
                        PanelState.QuickSetup(Some settings, Galatea.App.Common.ProviderPresets.openAi)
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
                "Profiles", (fun () -> initial () |> ClientPanels.openPanel (PanelState.Profiles [ "reviewer" ]))
                "Profile.Loading",
                (fun () ->
                    initial ()
                    |> ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.Loading "reviewer")))
                "Profile.ConfirmDelete",
                (fun () ->
                    initial ()
                    |> ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.ConfirmDelete "reviewer"))) ] do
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
              [ SettingsDetail.TokenBudget, DetailFieldId.TokenBudget
                SettingsDetail.Provider None, DetailFieldId.Provider ProviderField.Name
                SettingsDetail.Provider None, DetailFieldId.Provider ProviderField.AuthFile ] do
              testCase (sprintf "Enter saves scalar field %A / %A" target id)
              <| fun () ->
                  let state =
                      if target = SettingsDetail.TokenBudget then
                          session ()
                          |> apply (ClientAction.OpenPanel PanelKind.Settings)
                          |> ClientPanels.update (ClientPanel.acceptSettings settings)
                      else
                          config ()

                  let state = detail target state

                  let state =
                      if id = DetailFieldId.Provider ProviderField.AuthFile then
                          state |> set (field (DetailFieldId.Provider ProviderField.Kind)) "chatgpt"
                      else
                          state

                  let actions = ResizeArray<ClientAction>()
                  let screen, tree = frame 110 50 actions.Add state
                  let key = PanelControlKey.entry PanelKind.SettingsDetail (field id)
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
                  |> ClientPanels.openPanel (
                      PanelState.QuickSetup(Some settings, Galatea.App.Common.ProviderPresets.openAi)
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
                  let id = DetailFieldId.Provider ProviderField.Kind

                  let control =
                      PanelControlKey.button PanelKind.SettingsDetail (PanelButton.CycleChoice id)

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
                          |> ClientPanels.update (ClientPanel.acceptSettings settings)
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

                  match (find (PanelControlKey.entry PanelKind.SettingsDetail (field id)) tree).Element.Node with
                  | Edit spec ->
                      Expect.equal spec.MinimumRows 5 "five-row contract"

                      Expect.isGreaterThanOrEqual
                          (find (PanelControlKey.entry PanelKind.SettingsDetail (field id)) tree).Bounds.Height
                          5
                          "actual well rows"
                  | _ -> failtest "expected well"

                  let editLabel =
                      match id with
                      | DetailFieldId.Mount MountField.Arguments -> "[Edit Args in $EDITOR]"
                      | DetailFieldId.Mount MountField.Environment -> "[Edit Env in $EDITOR]"
                      | DetailFieldId.Rules group -> "[Edit " + group.key + " rules in $EDITOR]"
                      | _ -> "[Edit in $EDITOR]"

                  Expect.stringContains screen editLabel "external action visible"

                  Expect.stringContains screen "Enter newline · Ctrl+S save · Ctrl+G $EDITOR" "accurate keybar"
          testCase "MCP actions stay visible above the keybar at 40x12"
          <| fun () ->
              let state = config () |> detail (SettingsDetail.Mount None)
              let screen, tree = frame 40 12 ignore state
              let keybar = find "settings-detail:keybar" tree

              for button, label in [ PanelButton.Save, "[Save]"; PanelButton.Cancel, "[Cancel]" ] do
                  let node = find (PanelControlKey.button PanelKind.SettingsDetail button) tree
                  Expect.isGreaterThan node.Clip.Height 0 "action has visible rows"
                  Expect.isLessThan node.Bounds.Y keybar.Bounds.Y "action is strictly above keybar"
                  Expect.stringContains screen label "action is drawn"

              let _, normal = frame 84 24 ignore (config () |> detail SettingsDetail.Instructions)

              match
                  (find (PanelControlKey.entry PanelKind.SettingsDetail (field DetailFieldId.Instructions)) normal)
                      .Element.Node
              with
              | Edit spec -> Expect.equal spec.MinimumRows 5 "normal viewport retains five-row well"
              | _ -> failtest "expected instructions editor"
          testCase "short terminal clamps wells and keeps actions and keybar visible"
          <| fun () ->
              for width, height in [ 80, 24; 40, 12 ] do
                  let state = config () |> detail SettingsDetail.Instructions
                  let screen, tree = frame width height ignore state

                  let save =
                      find (PanelControlKey.button PanelKind.SettingsDetail PanelButton.Save) tree

                  let keybar = find "settings-detail:keybar" tree
                  Expect.isLessThan save.Bounds.Y keybar.Bounds.Y "Save remains above keybar"
                  Expect.stringContains screen "[Save]" "save visible"
                  Expect.stringContains screen "[Cancel]" "cancel visible" ]

let private externalTests =
    testList
        "external editor"
        [ testCase "pending form save refuses opening EDITOR without losing text"
          <| fun () ->
              let key = field (DetailFieldId.Rules RuleGroup.Allow)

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
              let key = field (DetailFieldId.Rules RuleGroup.Allow)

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
              press "Enter" (find (PanelControlKey.button PanelKind.Notice (PanelButton.CopyRecovered draftId)) tree)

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
                  let args = field (DetailFieldId.Mount MountField.Arguments)
                  let env = field (DetailFieldId.Mount MountField.Environment)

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
                          FocusedKey = PanelControlKey.entry PanelKind.SettingsDetail env }

                  let focused =
                      [ 1..tabCount ]
                      |> List.fold (fun focused _ -> UiFocus.move 1 targets focused) start

                  let expected = DetailFieldId.Mount targetField

                  Expect.equal
                      focused.FocusedKey
                      (PanelControlKey.button PanelKind.SettingsDetail (PanelButton.EditExternalField expected))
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
                            ExternalEditTarget.Panel(state.panel.Value.scope, field expected),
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
                  press "Ctrl+G" (find (PanelControlKey.entry PanelKind.SettingsDetail (field id)) tree)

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
                            ExternalEditTarget.Panel(state.panel.Value.scope, field id),
                            editor.Version,
                            "original",
                            extension
                        ) ]
                      "scoped effect"

                  let updated, _ =
                      update
                          (ClientEvent.ExternalEditFinished(
                              ExternalEditTarget.Panel(state.panel.Value.scope, field id),
                              editor.Version,
                              Ok "edited\ntext"
                          ))
                          pending

                  Expect.equal updated.panel.Value.editors[field id].Text "edited\ntext" "matching revision applies"

                  Expect.equal
                      updated.focusOrigin.key
                      (Some(PanelControlKey.entry PanelKind.SettingsDetail (field id)))
                      "focus returns to field"
          testCase "Edit in EDITOR button targets the primary multiline field"
          <| fun () ->
              let state =
                  config ()
                  |> detail SettingsDetail.Instructions
                  |> set (field DetailFieldId.Instructions) "original"

              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 110 40 actions.Add state
              press "Enter" (find (PanelControlKey.button PanelKind.SettingsDetail PanelButton.EditExternal) tree)

              Expect.contains
                  (actions |> Seq.toList |> List.collect actionsOnly)
                  (ClientAction.OpenPanelExternalEditor(field DetailFieldId.Instructions))
                  "button targets form field"
          for scenario in [ "closed"; "switched"; "changed" ] do
              testCase ("stale return preserves edited text in Alerts when " + scenario)
              <| fun () ->
                  let key = field DetailFieldId.Instructions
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

                  find (PanelControlKey.button PanelKind.Notice (PanelButton.CopyRecovered id)) tree
                  |> ignore
          testCase "editor error keeps current form text"
          <| fun () ->
              let key = field DetailFieldId.Instructions
              let state = config () |> detail SettingsDetail.Instructions |> set key "original"
              let editor = state.panel.Value.editors[key]

              let updated, _ =
                  update
                      (ClientEvent.ExternalEditFinished(
                          ExternalEditTarget.Panel(state.panel.Value.scope, key),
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
                  |> ClientPanels.openPanel (PanelState.ProfileDetail ProfileDetail.New)

              let key = field (DetailFieldId.Profile ProfileField.SystemPrompt)

              let state =
                  ClientPanels.update
                      (DetailForms.seedValues [ DetailFieldId.Profile ProfileField.SystemPrompt, "prose" ])
                      state

              let _, effects = act (ClientAction.OpenPanelExternalEditor key) state

              match effects with
              | [ ClientEffect.OpenExternalEditor(ExternalEditTarget.Panel(_, actual), _, "prose", ".md") ] ->
                  Expect.equal actual key "profile prompt target"
              | _ -> failtestf "Unexpected effect %A" effects

              let screen, tree = frame 110 50 ignore state
              Expect.stringContains screen "[Edit in $EDITOR]" "profile has editor action"

              match (find (PanelControlKey.entry PanelKind.ProfileDetail key) tree).Element.Node with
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
                                    PanelControlKey.entry PanelKind.SettingsDetail (field DetailFieldId.Instructions)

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
        "milestone three"
        [ testList "unit" [ configTests; pickerTests; formTests; externalTests ]
          testList "integration" [ runtimeTest ] ]
