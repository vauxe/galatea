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

let private update event state = ClientTransition.update event state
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

let private openPicker destination state =
    state
    |> apply (ClientAction.OpenModelPicker destination)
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
              copy = ignore
              currentReader = state.interaction.reader
              prepareReader = (fun _ _ -> ())
              terminalLink = None
              nextCompanionDisplay = fun display -> display.Next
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
        [ testCase "list-first focus and exact section order without Global shortcuts or editor"
          <| fun () ->
              for configured in [ false; true ] do
                  let state =
                      if configured then
                          config ()
                      else
                          let state = config ()

                          { state with
                              conversationDefaults = Some SettingsFixtures.unconfigured }
                          |> ClientConversations.change "draft" (fun view ->
                              { view with
                                  modelChoice = BindingChoice.Inherited None
                                  providerChoice = BindingChoice.Inherited None })
                          |> ClientPanels.update (ClientPanel.acceptSettings SettingsFixtures.unconfigured)

                  Expect.equal state.focusOrigin.key (Some listKey) "list owns initial focus"
                  let spec = list state
                  let headings = spec.SectionHeaders |> Seq.map (fun i -> spec.Items[i]) |> Seq.toList

                  Expect.equal
                      headings
                      ((if configured then [] else [ "Setup" ])
                       @ [ "Session"; "Defaults & providers"; "Permissions & extensions"; "Client" ])
                      "section order"

                  let labels = String.concat "\n" spec.Items

                  Expect.isFalse
                      (labels.Contains "Default model details" || labels.Contains "Key environment")
                      "no duplicate shortcuts"

                  Expect.equal
                      (spec.Items
                       |> List.filter (fun row -> row.TrimStart().StartsWith("Reasoning effort"))
                       |> List.length)
                      1
                      "one effort row"

                  Expect.isNone state.panel.Value.settingField "no bottom inline editor"

                  for label in
                      [ "Model"
                        "Working directory"
                        "Allowed tools"
                        "Providers"
                        "Default model"
                        "Instructions" ] do
                      Expect.isTrue
                          (spec.Items
                           |> List.exists (fun row ->
                               row.TrimStart().StartsWith(label + " ")
                               && row.EndsWith " ›"
                               && not (row.Contains "‹ ")))
                          (label + " has a subpage marker")

                  for label in [ "Reasoning effort"; "Notifications" ] do
                      let index =
                          spec.Items
                          |> List.findIndex (fun row -> row.TrimStart().StartsWith(label + " "))

                      let column, tone = spec.ValueColumns[index] |> Option.get
                      let value = spec.Items[index][column..]
                      Expect.stringStarts value "‹ " "choice opens with a left marker"
                      Expect.isTrue (value.EndsWith " ›") "choice closes with a right marker"
                      Expect.equal tone ListValueTone.SecondaryAccent "choice value uses the secondary accent"
          testCase "filter activation stays on the top rule and Escape clears before closing"
          <| fun () ->
              let state = config ()
              let _, baseline = frame 84 24 ignore state
              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 84 24 actions.Add state
              press "/" (find listKey tree)
              let active = actions |> Seq.fold (fun state action -> apply action state) state
              Expect.equal active.focusOrigin.key (Some filterKey) "slash activates filter"
              let screen, tree = frame 84 24 ignore active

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
          for key, expected in [ "Left", "bypass"; "Right", "ask"; "Space", "ask"; "Enter", "ask" ] do
              testCase ("default permission choice " + key)
              <| fun () ->
                  let state =
                      config ()
                      |> select (PanelField.SettingsRow SettingsRowId.GlobalPermissionMode).key

                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 110 40 actions.Add state
                  press key (find listKey tree)

                  let _, effects =
                      actions
                      |> Seq.fold
                          (fun (state, effects) action ->
                              let next, emitted = act action state in next, effects @ emitted)
                          (state, [])

                  let _, version, sections = defaultSave effects
                  Expect.equal version settings.version "optimistic version"

                  match sections with
                  | [ ConfigurationSection.Permissions(Some permissions) ] ->
                      Expect.equal permissions.mode (Some expected) "cycles directly"
                  | _ -> failtestf "Unexpected sections %A" sections
          testCase "raw prompt choices respect direction when inheriting a profile"
          <| fun () ->
              let state =
                  config ()
                  |> ClientConversations.change "draft" (fun view ->
                      { view with
                          setup =
                              { view.setup with
                                  profile = Some "reviewer"
                                  rawPrompt = None } })

              for key, expected in
                  [ "Left", Some false
                    "Right", Some true
                    "Space", Some true
                    "Enter", Some true ] do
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
          for destination in [ ModelPickerDestination.SessionOnly; ModelPickerDestination.DefaultOnly ] do
              testCase (sprintf "%A returns to the retained Config list" destination)
              <| fun () ->
                  let selected =
                      if destination = ModelPickerDestination.SessionOnly then
                          (PanelField.Session SettingField.Model).key
                      else
                          (PanelField.SettingsRow SettingsRowId.DefaultModel).key

                  let state = config () |> set PanelField.SettingsFilter "model" |> select selected
                  let actions = ResizeArray<ClientAction>()
                  let _, tree = frame 110 40 actions.Add state
                  press "Enter" (find listKey tree)

                  Expect.contains
                      (actions |> Seq.toList |> List.collect actionsOnly)
                      (ClientAction.OpenModelPicker destination)
                      "typed row destination"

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
              let pending, effects =
                  config () |> openPicker ModelPickerDestination.Interactive |> act choose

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
                  dismissed.feedback.conditions[ClientState.modelDefaultWarningOwner].dismissed
                  "explicit dismissal"

              let retry, effects =
                  reconnected |> openPicker ModelPickerDestination.DefaultOnly |> act choose

              Expect.equal retry.notice (Some warning) "starting another save does not erase uncertainty"
              let retryId, _, _ = defaultSave effects

              let saved, _ =
                  receive (Notification.Settings(retryId, { settings with version = "saved" })) retry

              Expect.isFalse
                  (saved.feedback.conditions.ContainsKey ClientState.modelDefaultWarningOwner)
                  "confirmed save supersedes warning"
          testCase "late bind success and default failure remain visible in another chat's Config"
          <| fun () ->
              let pending, effects =
                  session () |> openPicker ModelPickerDestination.Interactive |> act choose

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
              let condition = failed.feedback.conditions[ClientState.modelDefaultWarningOwner]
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
              for destination in
                  [ ModelPickerDestination.DefaultOnly
                    ModelPickerDestination.SessionOnly
                    ModelPickerDestination.Interactive ] do
                  testCase (sprintf "%A heading active=%b names the destination and its model" destination active)
                  <| fun () ->
                      let state = if active then session () else initial ()

                      let state =
                          state
                          |> ClientConversations.change state.selected (fun view ->
                              { view with
                                  modelChoice = BindingChoice.Explicit "chat-override" })
                          |> apply (ClientAction.OpenPanel PanelKind.Settings)
                          |> openPicker destination

                      let screen, _ = frame 84 24 ignore state
                      let heading = screen.Split '\n' |> Array.find (fun row -> row.Contains "◇")
                      let scope = if active then "Session" else "Draft"

                      let expected =
                          match destination with
                          | ModelPickerDestination.DefaultOnly -> "Config · Default model · echo"
                          | ModelPickerDestination.SessionOnly ->
                              "Config · Session model · " + scope + " · chat-override"
                          | ModelPickerDestination.Interactive -> "Select model · " + scope + " · chat-override"

                      Expect.stringContains heading expected "destination-specific top rule"

                      if destination = ModelPickerDestination.DefaultOnly then
                          Expect.isFalse
                              (heading.Contains "Draft" || heading.Contains "chat-override")
                              "default heading excludes chat context"
          testCase "DefaultOnly heading uses Unset without a saved default"
          <| fun () ->
              let state =
                  config ()
                  |> openPicker ModelPickerDestination.DefaultOnly
                  |> ClientPanels.update (ClientPanel.acceptSettings SettingsFixtures.unconfigured)

              let screen, _ = frame 84 24 ignore state
              Expect.stringContains screen "Config · Default model · Unset" "unset global default is explicit"
          testCase "the Interactive entry point retargets a covered picker"
          <| fun () ->
              let state =
                  config ()
                  |> openPicker ModelPickerDestination.SessionOnly
                  |> apply ClientAction.OpenModelSettings

              match state.panel.Value.state with
              | PanelState.ModelPicker(ModelPickerDestination.Interactive, _, _, _) -> ()
              | other -> failtestf "Expected Interactive picker, got %A" other
          testCase "Interactive binds before saving defaults and bind refusal skips save"
          <| fun () ->
              let state = session () |> openPicker ModelPickerDestination.Interactive
              let pending, effects = act choose state
              let id, _ = binding effects
              Expect.equal (requests effects).Length 1 "only Bind initially"

              match pending.pending[id].context with
              | RequestContext.ModelPickerBind(version, model) ->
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
          testCase "draft default failure preserves explicit binding"
          <| fun () ->
              let state = config () |> openPicker ModelPickerDestination.Interactive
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

                  let applied, effects =
                      pending |> openPicker ModelPickerDestination.Interactive |> act choose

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
              testCase (sprintf "SessionOnly active=%b never writes defaults" active)
              <| fun () ->
                  let state = if active then session () else initial ()

                  let state =
                      state
                      |> apply (ClientAction.OpenPanel PanelKind.Settings)
                      |> ClientPanels.update (ClientPanel.acceptSettings settings)

                  let selected, effects =
                      state |> openPicker ModelPickerDestination.SessionOnly |> act choose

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

              testCase (sprintf "DefaultOnly active=%b preserves chat and model limits" active)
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

                  let picker = openPicker ModelPickerDestination.DefaultOnly state
                  let screen, _ = frame 110 40 ignore picker
                  Expect.stringContains screen "Model limits & advanced…" "advanced action exists"
                  let selected, effects = act choose picker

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
          testCase "Interactive S binds directly on the list and never writes defaults"
          <| fun () ->
              let state = initial () |> openPicker ModelPickerDestination.Interactive
              let actions = ResizeArray<ClientAction>()
              let _, tree = frame 110 40 actions.Add state
              press "S" (find pickerKey tree)

              let next, effects =
                  actions
                  |> Seq.fold
                      (fun (state, effects) action -> let next, emitted = act action state in next, effects @ emitted)
                      (state, [])

              Expect.isEmpty effects "local draft apply only"
              Expect.equal (ClientState.conversation next).model (Some "echo") "highlight applied"
              Expect.isNone next.panel "picker closes"
          for destination in
              [ ModelPickerDestination.Interactive
                ModelPickerDestination.SessionOnly
                ModelPickerDestination.DefaultOnly ] do
              testCase (sprintf "CustomModel %A keeps S as text and Escape only cancels entry" destination)
              <| fun () ->
                  let state =
                      config ()
                      |> openPicker destination
                      |> apply (ClientAction.ModelPicker(ModelPickerAction.EditCustom(Some "openai")))

                  let _, tree = frame 110 40 ignore state

                  let editor =
                      find (PanelControlKey.entry PanelKind.ModelPicker PanelField.CustomModel) tree

                  Expect.isNone
                      ((configure editor).TryFind(KeyPress.Of(Key.Character "S")))
                      "no session shortcut on editor"

                  Expect.isFalse
                      (nodes tree
                       |> Seq.exists (fun node ->
                           node.Element.Key <> pickerKey
                           && (configure node).TryFind(KeyPress.Of(Key.Character "S")).IsSome))
                      "S is scoped to ListBox"

                  let next = apply ClientAction.Escape state
                  Expect.equal next.panel.Value.name PanelKind.ModelPicker "picker stays open"
                  Expect.isNone next.panel.Value.settingField "custom entry closed"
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

                  if destination = ModelPickerDestination.SessionOnly then
                      Expect.isEmpty effects "custom session-only apply"
                  else
                      defaultSave effects |> ignore

                  Expect.equal
                      (ClientState.conversation applied).model
                      (if destination = ModelPickerDestination.DefaultOnly then
                           Some "echo"
                       else
                           Some "custom-s")
                      "destination respected"
          testCase "DefaultOnly keeps advanced limits available without configured providers"
          <| fun () ->
              let state =
                  config ()
                  |> openPicker ModelPickerDestination.DefaultOnly
                  |> ClientPanels.update (ClientPanel.acceptSettings SettingsFixtures.unconfigured)

              let screen, _ = frame 110 40 ignore state
              Expect.stringContains screen "Quick setup…" "setup remains available"
              Expect.stringContains screen "Model limits & advanced…" "advanced form remains reachable"
          testCase "DefaultOnly advanced action opens model limits as a covered form"
          <| fun () ->
              let state = config () |> openPicker ModelPickerDestination.DefaultOnly
              let state = detail (SettingsDetail.Model false) state

              Expect.equal
                  state.panel.Value.state
                  (PanelState.SettingsDetail(SettingsDetail.Model false, Some settings))
                  "advanced form opens"

              Expect.equal (apply ClientAction.Escape state).panel.Value.name PanelKind.ModelPicker "returns to picker" ]

let private multilineTargets =
    [ SettingsDetail.Instructions, DetailFieldId.Instructions, ".md"
      SettingsDetail.Rules RuleGroup.Allow, DetailFieldId.Rules, ".txt"
      SettingsDetail.Rules RuleGroup.Ask, DetailFieldId.Rules, ".txt"
      SettingsDetail.Rules RuleGroup.Deny, DetailFieldId.Rules, ".txt"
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
                (fun () -> config () |> detail (SettingsDetail.Rules RuleGroup.Allow)),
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
                    |> ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.Edit "reviewer"))),
                ClientAction.Detail DetailAction.Save
                "QuickSetup",
                (fun () ->
                    initial ()
                    |> ClientPanels.openPanel (
                        PanelState.QuickSetup(Some settings, Galatea.App.Common.ProviderKind.OpenAi)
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
              [ "Collection", (fun () -> config () |> detail (SettingsDetail.Collection SettingsCollection.Providers))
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
                      PanelState.QuickSetup(Some settings, Galatea.App.Common.ProviderKind.OpenAi)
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

              Expect.stringContains screen "↑↓ field · ←→ dialect · Enter/Ctrl+S save" "setup keybar"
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
              let key = field DetailFieldId.Rules

              let state =
                  config ()
                  |> detail (SettingsDetail.Rules RuleGroup.Allow)
                  |> set key "shell(git status)"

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
              let key = field DetailFieldId.Rules

              let state =
                  config ()
                  |> detail (SettingsDetail.Rules RuleGroup.Allow)
                  |> set key "shell(git status)"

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
