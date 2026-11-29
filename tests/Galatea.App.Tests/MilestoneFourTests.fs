module Galatea.App.MilestoneFourTests

open System
open System.Collections.Generic
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.TestSupport

let private act action state =
    ClientTransition.update 0L (ClientEvent.Act action) state

let private apply action state = act action state |> fst

let private set field value =
    apply (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SetFieldText(field, value)))

let private initial () =
    { ClientState.create "/project" "root" with
        connected = true }
    |> ClientTransition.update 0L (ClientEvent.Received(Notification.Session(QueryResponseFixtures.snapshot "root")))
    |> fst

let private openPanel kind = apply (ClientAction.OpenPanel kind)

let private ready state =
    ClientPanels.update (fun panel -> { panel with request = None }) state

let private main kind =
    PanelControlKey.list kind PanelListSlot.Main

let private panelState value state =
    ClientPanels.update
        (fun panel ->
            { panel with
                state = value
                request = None })
        state

let private render width height dispatch state =
    let palette = TerminalTheme.createForBackground None

    TerminalClientView.render
        { columns = width
          lines = height
          palette = palette
          pulse = 0
          dispatch = dispatch



          terminalLink = None
          nextCompanionDisplay = fun display -> display.Next
          nextCompanionCharacter = None
          renderAvatar =
            state.interaction.avatar
            |> Option.map (fun _ -> fun _ _ _ -> Some(Ui.empty |> Ui.fill, None)) }
        state

let private frame width height dispatch state =
    let palette = TerminalTheme.createForBackground None
    let element = render width height dispatch state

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

let private resolveFocused state =
    let _, tree = frame 110 40 ignore state
    let targets = UiLayout.focusables (UiFocus.scopeOf tree) ""
    let requested = ClientNavigation.resolveFocus state.focusOrigin targets

    UiFocus.resolve targets requested (ClientNavigation.fallback state) state.interaction.terminal
    |> fun terminal -> ClientTransition.commitTerminal terminal state

let private routeFocused key state =
    let mutable current = resolveFocused state
    let effects = ResizeArray<ClientEffect>()

    let dispatch action =
        let next, emitted = act action current
        current <- next
        effects.AddRange emitted

    let _, tree = frame 110 40 dispatch current
    let targets = UiLayout.focusables (UiFocus.scopeOf tree) ""

    let updateInteraction change =
        current <- ClientTransition.commitTerminal (change current.interaction.terminal) current

    let focus =
        { new IFocusControl with
            member _.FocusNext() =
                updateInteraction (UiFocus.move 1 targets)

            member _.FocusPrevious() =
                updateInteraction (UiFocus.move -1 targets)

            member _.FocusVertical delta =
                updateInteraction (UiFocus.moveVertical delta targets)

            member _.FocusHorizontal delta =
                updateInteraction (UiFocus.moveHorizontal delta targets)

            member _.Focus key =
                updateInteraction (fun terminal -> { terminal with FocusedKey = key }) }

    let chord = KeyChord.tryParse key |> Option.get

    UiLayout.path current.interaction.terminal.FocusedKey tree
    |> Option.defaultWith (fun () -> failtest "Focused control is absent")
    |> List.rev
    |> List.tryPick (fun node ->
        let bindings = Bindings(focus, node.Bounds)

        UiDefaults.bind
            (fun () -> render 110 40 dispatch current)
            (fun () -> current.interaction.terminal)
            (fun () -> current.interaction.terminal.View)
            updateInteraction
            node
            bindings

        node.Element.Configure |> List.iter (fun configure -> configure bindings)

        match bindings.TryFind chord with
        | Some run ->
            run ()
            Some()
        | None ->
            match chord.Key, bindings.Text with
            | Key.Character _, Some insert when chord.Modifiers = Modifiers.None && insert key -> Some()
            | _ -> None)
    |> ignore

    resolveFocused current, List.ofSeq effects

let private typeFocused text state =
    ((state, []), text |> Seq.map string<char>)
    ||> Seq.fold (fun (state, effects) key ->
        let next, emitted = routeFocused key state
        next, effects @ emitted)


let private invoke key control state =
    let actions = ResizeArray<ClientAction>()
    let _, tree = frame 110 40 actions.Add state
    press key (find control tree)

    ((state, []), actions)
    ||> Seq.fold (fun (state, effects) action -> let next, emitted = act action state in next, effects @ emitted)

let private expectAction key control expected state =
    let actions = ResizeArray<ClientAction>()
    let _, tree = frame 110 40 actions.Add state
    press key (find control tree)
    Expect.contains (actions |> Seq.toList |> List.collect actionsOnly) expected "list dispatches the exact action"

let private clickAt column row tree state =
    let node =
        UiLayout.pathAt column row tree
        |> Option.map List.last
        |> Option.defaultWith (fun () -> failtest "No hit target")

    let bounds = node.Bounds

    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = () }

    let bindings = Bindings(focus, bounds)

    let interaction =
        { state.interaction.terminal with
            View = UiPrepare.update state.interaction.terminal.View tree }

    UiDefaults.bind (fun () -> tree.Element) (fun () -> interaction) (fun () -> interaction.View) ignore node bindings
    node.Element.Configure |> List.iter (fun configure -> configure bindings)

    let args =
        { Column = column
          Row = row
          LocalColumn = column - bounds.X
          LocalRow = row - bounds.Y
          Bounds = bounds
          Button = Left
          Modifiers = Modifiers.None
          ClickCount = 1 }

    bindings.Click |> Option.iter (fun click -> click args)
    node.Element.Key

let private clickActions width key state =
    let actions = ResizeArray<ClientAction>()
    let _, tree = frame width 40 actions.Add state
    let target = find key tree
    Expect.isTrue (target.Clip.Width > 0 && target.Clip.Height > 0) "control is visible"
    Expect.equal (clickAt target.Clip.X target.Clip.Y tree state) key "control owns the hit"
    actions |> List.ofSeq |> List.collect actionsOnly

let private inPanel kind control = PanelControlKey.button kind control

let private root = QueryResponseFixtures.snapshot "root"

let private child =
    { QueryResponseFixtures.snapshot "child" with
        parent = Some "root"
        root = "root" }

let private sessions () =
    initial ()
    |> openPanel PanelKind.Sessions
    |> panelState (
        PanelState.Sessions
            { SessionBrowserState.Empty with
                page =
                    Some(
                        "",
                        { entries =
                            [ root; child ]
                            |> List.map (fun snapshot ->
                                { snapshot = snapshot
                                  activity = ""
                                  priority = 2L
                                  last_activity = 1L })
                          cursor = Some "older" }
                    ) }
    )

let private tools () =
    initial ()
    |> openPanel PanelKind.Tools
    |> ready
    |> ClientConversations.change "root" (fun view ->
        { view with
            capabilities =
                Some
                    { query = ""
                      entries =
                        [ { name = "read"
                            description = "Read files"
                            description_truncated = None
                            source = "built-in"
                            selected = true } ]
                      cursor = Some "more"
                      sessionId = Some "root"
                      baseline = DraftToolBaseline.Pending
                      status = CapabilityStatus.Ready
                      notice = None } })

let private profiles () =
    initial ()
    |> openPanel PanelKind.Profiles
    |> panelState (PanelState.Profiles [ "reviewer" ])

let private worker: ChannelMember =
    { actor_kind = ChannelActorKind.Session
      actor_id = "worker"
      handle = "worker"
      muted = false
      last_seen_seq = 0L
      joined_at = 0L
      state = Some SessionRunState.Idle
      question = None }

let private room: ChannelSnapshot =
    { channel_id = "room"
      title = "Review"
      kind = ChannelKind.Group
      ttl_budget = 6
      coordinator = None
      archived = false
      created_at = 0L
      updated_at = 0L
      latest_seq = 0L
      members = [ worker ] }

let private channelsWith snapshots =
    let state, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Channels)

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send(Request.Channel(id, ChannelRequest.List _)) -> Some id
            | _ -> None)

    ClientTransition.update
        0L
        (ClientEvent.Received(Notification.Channel(id, ChannelReply.Listed(snapshots, Some "next"))))
        state
    |> fst

let private channels () = channelsWith [ room ]

let private manage () =
    channels ()
    |> apply (ClientAction.Channel(ChannelAction.Manage "room"))
    |> ready

let private picker () =
    let state, effects =
        initial ()
        |> act (ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir))

    let id =
        effects
        |> List.pick (function
            | ClientEffect.ReadPathPicker(id, _) -> Some id
            | _ -> None)

    ClientTransition.update
        0L
        (ClientEvent.PathPickerRead(
            id,
            Ok(
                PathPickerReadResult.Directory(
                    { directory = "/project"
                      entries =
                        [ { path = "/project/src"
                            name = "src"
                            kind = PathEntryKind.Directory
                            hidden = false } ]
                      truncated = false },
                    None
                )
            )
        ))
        state
    |> fst

let private question () =
    let q =
        { id = "approval"
          kind = QuestionKind.Approval
          text = "Allow the operation?"
          options = [ "Approve once"; "Always allow"; "Deny" ] }

    initial ()
    |> ClientTransition.update
        0L
        (ClientEvent.Received(
            Notification.Session
                { root with
                    question = Some q
                    state = SessionRunState.Waiting }
        ))
    |> fst

let private rewind () =
    initial ()
    |> openPanel PanelKind.Rewind
    |> ClientConversations.change "root" (fun view ->
        ConversationItems.put
            ({ ClientConversations.item
                   "input:prompt"
                   ItemKind.User
                   "You"
                   "Original prompt"
                   (ClientItemSource.Record 1L)
                   ItemState.Included with
                record = Some(RecordId.create "prompt") }
             |> ClientItem.metadata (
                 Some
                     { ItemMetadata.empty with
                         starts_turn = Some true }
             ))
            { view with cursor = Some "older" })

let tests =
    testList
        "milestone four"
        [ testList
              "unit"
              [ testCase "wide conversation uses the full pane and independently activates Session strip chips"
                <| fun () ->
                    let grandchild =
                        { QueryResponseFixtures.snapshot "grandchild" with
                            parent = Some "child"
                            root = "root" }

                    let selected =
                        initial ()
                        |> apply (ClientAction.SelectSession "child")
                        |> fun state ->
                            { state with
                                sessions = Map.ofList [ "root", root; "child", child; "grandchild", grandchild ] }

                    for width in [ 80; 116; 160 ] do
                        let _, tree = frame width 40 ignore selected
                        let transcript = find "conversation" tree
                        Expect.equal transcript.Bounds.Width (width - 2) "only the standard transcript insets remain"

                        Expect.isLessThan
                            (find "subagents.strip" tree).Bounds.Y
                            transcript.Bounds.Y
                            "strip sits above the transcript"

                        for key, action in
                            [ "strip.sessions", ClientAction.OpenPanel PanelKind.Sessions
                              "strip.parent", ClientAction.SelectSession "root"
                              "strip.child:grandchild", ClientAction.SelectSession "grandchild" ] do
                            Expect.equal (clickActions width key selected) [ action ] "strip action"

                testCase "wide channel uses the transcript width and member overflow preserves channel return"
                <| fun () ->
                    let visible =
                        { room with
                            coordinator = Some worker.handle
                            members =
                                [ { worker with
                                      state = Some SessionRunState.Running } ] }

                    let state =
                        channelsWith [ visible ]
                        |> apply (ClientAction.Channel(ChannelAction.Open "room"))

                    let screen, tree = frame 140 40 ignore state

                    Expect.equal (find "conversation" tree).Bounds.Width 138 "channel timeline fills the work pane"

                    Expect.stringContains
                        screen
                        "@worker · running · [coord]"
                        "member activity and coordinator are visible"

                    Expect.equal
                        (clickActions 140 "channel:member:worker" state)
                        [ ClientAction.OpenChannelSession "worker" ]
                        "member opens the private Session"

                    for width in [ 20; 140 ] do
                        Expect.equal
                            (clickActions width "strip.members" state)
                            [ ClientAction.Channel(ChannelAction.Manage "room") ]
                            "Members works at every usable width"

                    let detail =
                        state |> apply (ClientAction.Channel(ChannelAction.Manage "room")) |> ready

                    let actions =
                        clickActions
                            110
                            (inPanel PanelKind.ChannelDetail (PanelButton.OpenMemberSession "worker"))
                            detail

                    Expect.equal
                        actions
                        [ ClientAction.OpenChannelSession "worker" ]
                        "overflow opens the same Session action"

                    let memberSession =
                        actions |> List.fold (fun snapshot action -> apply action snapshot) detail

                    Expect.equal
                        (memberSession.channelReturn |> Option.map _.channelId)
                        (Some "room")
                        "member keeps the channel bookmark"

                testCase "composer chrome scopes model, context, latest, directory, help, hide, send and stop clicks"
                <| fun () ->
                    let state = initial ()

                    let session =
                        { root with
                            stepping = true
                            tokens_charged = 147L
                            context =
                                { root.context with
                                    estimated_tokens = Some 300L
                                    window_tokens = 1000L } }

                    let reader =
                        TranscriptState()
                            .SetEntries(
                                [ { id = "reply"
                                    kind = TranscriptKind.AssistantMessage
                                    summary = TranscriptSummary.plain ""
                                    text = String.concat "\n" (List.replicate 50 "line")
                                    readFailed = false
                                    state = ItemState.Complete
                                    complete = true
                                    expanded = true } ]
                            )
                            .Layout(120, 25)
                            .Scroll(-1)

                    let active =
                        { state with
                            sessions = state.sessions.Add("root", session) }
                        |> apply (ClientAction.SetReader(state.readerKey, reader))
                        |> apply (ClientAction.InsertComposerText "follow-up")

                    for key, action in
                        [ "horizon.model", ClientAction.OpenModelSettings
                          "horizon.context", ClientAction.OpenPanel PanelKind.Context
                          "horizon.latest", ClientAction.JumpToLatest
                          "footer.permission", ClientAction.CyclePermissionMode
                          "footer.workdir", ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir)
                          "composer:send", ClientAction.ComposerEnter
                          "composer:stop", ClientAction.StopAgent ] do
                        Expect.equal (clickActions 140 key active) [ action ] "independent chrome hit"

                    let _, narrow = frame 40 16 ignore active

                    Expect.equal
                        (find ComposerControl.Editor.key narrow).Bounds.Width
                        28
                        "Send and Stop reserve only their labels"

                    let quiet = initial ()

                    Expect.equal
                        (clickActions 120 "footer.keys" quiet)
                        [ ClientAction.OpenPanel PanelKind.Help ]
                        "Help target"

                    let stage =
                        quiet
                        |> apply (ClientAction.EnableCompanion Galatea.Avatar.CompanionOptions.defaults)

                    Expect.equal
                        (clickActions 120 "footer.hide" stage)
                        [ ClientAction.Avatar AvatarAction.ToggleUiOverlay ]
                        "hide stage action"

                    let shell =
                        quiet
                        |> apply (ClientAction.SetShellMode true)
                        |> apply (ClientAction.InsertComposerText "pwd")

                    Expect.equal
                        (clickActions 120 "composer:run" shell)
                        [ ClientAction.ComposerEnter ]
                        "Run shares Enter"

                    let actions = ResizeArray<ClientAction>()
                    let warned = quiet |> apply (ClientAction.Notice "! Check connection")
                    let _, tree = frame 120 40 actions.Add warned
                    let footer = find "footer.supporting" tree
                    clickAt (footer.Bounds.X + 5) footer.Bounds.Y tree warned |> ignore
                    Expect.isEmpty actions "status text does not invoke the separate Details control"

                    Expect.equal
                        (clickActions 120 "footer.details" warned)
                        [ ClientAction.OpenPanel PanelKind.Notice ]
                        "Details target"

                testCase "panel keybar uses scoped Escape and search hint uses the list filter action"
                <| fun () ->
                    let browser = sessions ()
                    let screen, _ = frame 110 40 ignore browser
                    Expect.stringContains screen "[Esc Close]" "top-level close"
                    Expect.equal (clickActions 110 "sessions:escape" browser) [ ClientAction.Escape ] "close action"

                    Expect.equal
                        (clickActions 110 "sessions:filter-hint" browser)
                        [ ClientAction.FocusPanelFilter PanelField.SessionQuery ]
                        "filter action"

                    let filtered = browser |> set PanelField.SessionQuery "root"
                    let screen, _ = frame 110 40 ignore filtered
                    Expect.stringContains screen "[Esc Clear filter]" "the first Escape clears the filter"

                    Expect.equal
                        (clickActions 110 "sessions:escape" filtered)
                        [ ClientAction.Escape ]
                        "clear uses Escape"

                    let covered =
                        initial ()
                        |> openPanel PanelKind.Settings
                        |> apply ClientAction.OpenModelSettings

                    let screen, _ = frame 110 40 ignore covered
                    Expect.stringContains screen "[Esc Back]" "covered panel indicates back"

                    Expect.equal
                        (clickActions 110 "model-picker:escape" covered)
                        [ ClientAction.Escape ]
                        "back uses Escape"

                testCase "panel mouse shortcuts dispatch the same scoped actions as their keys"
                <| fun () ->
                    let browser = sessions ()

                    for kind, control, action, state in
                        [ PanelKind.Context,
                          PanelButton.Compact,
                          ClientAction.CompactContext None,
                          initial () |> openPanel PanelKind.Context
                          PanelKind.Context,
                          PanelButton.BrowseTools,
                          ClientAction.BrowseTools,
                          initial () |> openPanel PanelKind.Context
                          PanelKind.Sessions,
                          PanelButton.Delete,
                          ClientAction.Detail(DetailAction.ConfirmSessionDelete "root"),
                          browser
                          PanelKind.Sessions,
                          PanelButton.MoreResults,
                          ClientAction.SearchSessions(Some "older"),
                          browser
                          PanelKind.Rewind,
                          PanelButton.MoreResults,
                          ClientAction.LoadHistory(Some "older", None),
                          rewind ()
                          PanelKind.Question,
                          PanelButton.SubmitAnswer("root", "approval"),
                          ClientAction.SubmitQuestionAnswer("root", "approval"),
                          question ()
                          PanelKind.Rename,
                          PanelButton.Rename,
                          ClientAction.SubmitSessionTitle,
                          initial () |> openPanel PanelKind.Rename
                          PanelKind.Search,
                          PanelButton.Submit,
                          ClientAction.SearchHistory None,
                          initial () |> openPanel PanelKind.Search ] do
                        Expect.equal (clickActions 110 (inPanel kind control) state) [ action ] "panel mouse action"

                    Expect.equal
                        (clickActions 110 (inPanel PanelKind.Rewind PanelButton.Fork) (rewind ()))
                        [ ClientAction.ForkBeforePrompt "prompt"; ClientAction.ClosePanel ]
                        "mouse fork keeps the same close sequence"

                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 40 actions.Add browser
                    let list = find (main PanelKind.Sessions) tree
                    clickAt (list.Bounds.X + 2) list.Bounds.Y tree browser |> ignore

                    Expect.contains
                        (actions |> List.ofSeq |> List.collect actionsOnly)
                        (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.ToggleExpandedSession "root"))
                        "the parent marker toggles its own tree"

                    Expect.isFalse
                        (actions
                         |> Seq.collect actionsOnly
                         |> Seq.exists (function
                             | ClientAction.OpenBrowserSession _ -> true
                             | _ -> false))
                        "clicking the marker does not open the Session"

                testCase "Alt+P and Escape return to the Config filter editor"
                <| fun () ->
                    let state = initial () |> openPanel PanelKind.Settings
                    let filtered = state |> routeFocused "/" |> fst |> typeFocused "mod" |> fst
                    let filter = PanelControlKey.entry PanelKind.Settings PanelField.SettingsFilter
                    Expect.equal filtered.focusOrigin.key (Some filter) "slash enters the filter"

                    let covered, _ = routeFocused "Alt+P" filtered
                    Expect.equal covered.panel.Value.name PanelKind.ModelPicker "global shortcut covers Config"
                    let returned, _ = routeFocused "Esc" covered
                    Expect.equal returned.panel.Value.scope state.panel.Value.scope "Escape returns to the same Config"
                    Expect.equal returned.focusOrigin.key (Some filter) "filter regains focus"
                    let typed, _ = typeFocused "el" returned

                    Expect.equal
                        (ClientState.pageText PanelField.SettingsFilter "" typed)
                        "model"
                        "typing appends in the editor"

                    let list = typed |> routeFocused "Down" |> fst
                    let picker, _ = routeFocused "Enter" list

                    Expect.equal
                        picker.panel.Value.name
                        PanelKind.ModelPicker
                        "the filtered Model row opens its subpage"

                    let returned, _ = routeFocused "Esc" picker

                    Expect.equal
                        returned.focusOrigin.key
                        (Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields))
                        "the subpage returns to the current tab's list"

                testCase "scrolled Config clicks resolve the exact visible row and action"
                <| fun () ->
                    let key =
                        { panel = PanelKind.Settings
                          slot = PanelListSlot.SettingsFields }

                    let field = PanelField.Session SettingField.ReasoningEffort

                    let select field =
                        ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SelectList(key, field))

                    let state = initial () |> openPanel PanelKind.Settings |> apply (select field.key)
                    let terminal = state.interaction.terminal

                    let state =
                        { state with
                            interaction =
                                { state.interaction with
                                    terminal =
                                        { terminal with
                                            View = terminal.View.WithScroll(state.panel.Value.listViewKey key.slot, 1) } } }

                    let actions = ResizeArray<ClientAction>()
                    let screen, tree = frame 110 24 actions.Add state
                    let list = find key.terminalKey tree

                    match list.Element.Node with
                    | ListBox spec ->
                        let view = UiPrepare.update state.interaction.terminal.View tree
                        let offset = view.ListIndexAt(key.terminalKey, spec, 0)
                        Expect.isGreaterThan offset 0 "the displayed list is scrolled"

                        let indexOf label =
                            spec.Items
                            |> List.findIndex (fun row -> row.TrimStart().StartsWith(label, StringComparison.Ordinal))

                        let index = indexOf "Reasoning effort"
                        let row = spec.Items[index]
                        let start, _ = Option.get spec.ValueColumns[index]
                        let previous = list.Bounds.X + 2 + TextWidth.measure (row.Substring(0, start))
                        let following = list.Bounds.X + 2 + TextWidth.measure row - 1
                        let tools = PanelField.Session SettingField.Tools
                        let instructions = PanelField.SettingsRow SettingsRowId.SessionInstructions

                        for label, index, column, expected in
                            [ "Reasoning effort",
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
                              "Instructions", indexOf "Instructions", list.Bounds.X + 2, [ select instructions.key ] ] do
                            let y = list.Bounds.Y + index - offset
                            Expect.isTrue (list.Clip.Contains(column, y)) "the click falls inside the visible list"
                            Expect.stringContains (screen.Split('\n')[y]) label "the clicked row is on screen"
                            actions.Clear()
                            Expect.equal (clickAt column y tree state) key.terminalKey "the Config list owns the hit"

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
                        |> ClientPanels.update (ClientPanel.acceptSettings SettingsFixtures.defaults)
                        |> apply (ClientAction.Detail(DetailAction.Open(SettingsDetail.Provider None)))

                    let field = DetailFieldId.Provider ProviderField.Kind
                    let _, tree = frame 20 40 ignore state

                    for direction in [ -1; 1 ] do
                        let key =
                            inPanel PanelKind.SettingsDetail (PanelButton.StepChoice(field, direction))

                        let arrow = find key tree
                        Expect.equal arrow.Clip.Width 3 "the full arrow remains visible"

                        match clickActions 20 key state with
                        | [ ClientAction.UpdatePanel(_, PanelAction.SetFieldText(PanelField.Detail actual, _)) ] ->
                            Expect.equal actual field "the arrow cycles the provider kind"
                        | actions -> failtestf "Expected an arrow action, got %A" actions

                testCase "channel and path panel buttons use list key and history actions"
                <| fun () ->
                    let memberTarget = worker.actor_id, worker.handle

                    let history =
                        picker ()
                        |> ClientPanels.update (fun panel ->
                            match panel.state with
                            | PanelState.PathPicker picker ->
                                let withHistory =
                                    { picker with
                                        back = [ { directory = "/"; highlighted = None } ]
                                        forward =
                                            [ { directory = "/project/src"
                                                highlighted = None } ] }

                                { panel with
                                    state = PanelState.PathPicker withHistory }
                            | _ -> panel)

                    for kind, button, action, state in
                        [ PanelKind.Channels,
                          PanelButton.ManageChannel,
                          ClientAction.Channel(ChannelAction.Manage "room"),
                          channels ()
                          PanelKind.Channels,
                          PanelButton.MoreResults,
                          ClientAction.Channel(ChannelAction.ListMore "next"),
                          channels ()
                          PanelKind.ChannelDetail,
                          PanelButton.Coordinator,
                          ClientAction.Channel(ChannelAction.ToggleCoordinator memberTarget),
                          manage ()
                          PanelKind.ChannelDetail,
                          PanelButton.MuteMember,
                          ClientAction.Channel(ChannelAction.ToggleMuted memberTarget),
                          manage ()
                          PanelKind.ChannelDetail,
                          PanelButton.TriggerMember,
                          ClientAction.Channel(ChannelAction.TriggerMember memberTarget),
                          manage ()
                          PanelKind.ChannelDetail,
                          PanelButton.RemoveMember,
                          ClientAction.Channel(ChannelAction.RemoveMember memberTarget),
                          manage ()
                          PanelKind.PathPicker,
                          PanelButton.PathBack,
                          ClientAction.PathPicker PathPickerAction.Back,
                          history
                          PanelKind.PathPicker,
                          PanelButton.PathForward,
                          ClientAction.PathPicker PathPickerAction.Forward,
                          history ] do
                        Expect.equal (clickActions 110 (inPanel kind button) state) [ action ] "panel shortcut action"

                for kind, create, slot, field in
                    [ PanelKind.Sessions, sessions, PanelListSlot.Main, PanelField.SessionQuery
                      PanelKind.Tools, tools, PanelListSlot.Capabilities, PanelField.CapabilityQuery
                      PanelKind.PathPicker, picker, PanelListSlot.Main, PanelField.PathFilter
                      PanelKind.Profiles, profiles, PanelListSlot.Main, PanelField.ProfileFilter
                      PanelKind.Channels, channels, PanelListSlot.Main, PanelField.ChannelFilter ] do
                    testCase (
                        sprintf "%A opens on list and inline filter keeps rows stable through clear and close" kind
                    )
                    <| fun () ->
                        let state = create ()
                        let listKey = PanelControlKey.list kind slot
                        Expect.equal state.focusOrigin.key (Some listKey) "opens on list"
                        let _, tree = frame 110 40 ignore state
                        let top = (find listKey tree).Bounds.Y
                        let filtering, _ = routeFocused "/" state
                        let key = PanelControlKey.entry kind field
                        Expect.equal filtering.focusOrigin.key (Some key) "slash focuses top rule"
                        let _, tree = frame 110 40 ignore filtering
                        Expect.equal (find key tree).Bounds.Height 1 "inline editor occupies one row"
                        Expect.equal (find listKey tree).Bounds.Y top "filter does not shift rows"
                        let filtered = filtering |> set field "r"
                        let cleared = routeFocused "Esc" filtered |> fst
                        Expect.equal (ClientState.pageText field "" cleared) "" "first Escape clears"
                        Expect.equal cleared.focusOrigin.key (Some listKey) "returns to list"
                        Expect.isNone (routeFocused "Esc" cleared |> fst).panel "second Escape closes"
                        let empty = routeFocused "/" state |> fst |> routeFocused "Esc" |> fst
                        Expect.isSome empty.panel "empty active filter also unwinds before close"
                        Expect.equal empty.focusOrigin.key (Some listKey) "empty filter returns to list"
                testCase "inline top-rule editors stay visible at 40x12"
                <| fun () ->
                    for create, field in
                        [ sessions, PanelField.SessionQuery
                          tools, PanelField.CapabilityQuery
                          picker, PanelField.PathFilter
                          profiles, PanelField.ProfileFilter
                          channels, PanelField.ChannelFilter ] do
                        let state = create () |> apply (ClientAction.FocusPanelFilter field)
                        let _, tree = frame 40 12 ignore state
                        let input = find (PanelControlKey.entry state.panel.Value.name field) tree
                        Expect.isGreaterThan input.Clip.Width 0 "filter has visible input columns"
                        Expect.equal input.Bounds.Height 1 "filter remains a single row"

                testCase "Sessions Enter opens and Right expands without opening a childless row"
                <| fun () ->
                    let state = sessions ()
                    let expanded, effects = invoke "Right" (main PanelKind.Sessions) state
                    Expect.isEmpty effects "expansion starts no request"
                    Expect.isTrue (expanded.panel.Value.sessions.Value.expandedSessions.Contains "root") "expanded"
                    let collapsed, _ = invoke "Left" (main PanelKind.Sessions) expanded
                    Expect.isEmpty collapsed.panel.Value.sessions.Value.expandedSessions "collapsed"

                    let only =
                        state
                        |> panelState (
                            PanelState.Sessions
                                { SessionBrowserState.Empty with
                                    page =
                                        Some(
                                            "",
                                            { entries =
                                                [ { snapshot = root
                                                    activity = ""
                                                    priority = 2L
                                                    last_activity = 0L } ]
                                              cursor = None }
                                        ) }
                        )

                    let unchanged, effects = invoke "Right" (main PanelKind.Sessions) only
                    Expect.equal unchanged.panel only.panel "childless Right is a no-op"
                    Expect.isEmpty effects "childless Right starts no request"

                    expectAction
                        "Enter"
                        (main PanelKind.Sessions)
                        (ClientAction.OpenBrowserSession(Some "root", Some "root"))
                        state
                testCase "Sessions d confirms deletion and m requests the cursor"
                <| fun () ->
                    let deleted, _ = invoke "d" (main PanelKind.Sessions) (sessions ())
                    Expect.isSome deleted.panel.Value.sessions.Value.deletion "inline confirmation opens"
                    let screen, _ = frame 110 40 ignore deleted
                    Expect.stringContains screen "[Force delete]" "confirmation action retained"
                    expectAction "m" (main PanelKind.Sessions) (ClientAction.SearchSessions(Some "older")) (sessions ())
                for kind, create in [ PanelKind.Sessions, sessions; PanelKind.Profiles, profiles ] do
                    testCase (sprintf "%A delete confirmation focuses Cancel and Enter cancels" kind)
                    <| fun () ->
                        let confirmation, _ = routeFocused "d" (create ())

                        let confirmationKind =
                            if kind = PanelKind.Profiles then
                                PanelKind.ProfileDetail
                            else
                                kind

                        Expect.equal
                            confirmation.focusOrigin.key
                            (Some(PanelControlKey.button confirmationKind PanelButton.CancelDelete))
                            "safe default focus"

                        let screen, _ = frame 110 40 ignore confirmation

                        Expect.stringContains
                            screen
                            "Tab switch · Enter confirm focused"
                            "keybar describes focused activation"

                        let cancelled, effects = routeFocused "Enter" confirmation
                        Expect.isEmpty effects "Enter on Cancel sends no delete"
                        Expect.equal cancelled.panel.Value.name kind "returns to browser"

                        if kind = PanelKind.Sessions then
                            Expect.isNone cancelled.panel.Value.sessions.Value.deletion "session confirmation cleared"
                for key in [ "Space"; "Enter" ] do
                    testCase ("Tools " + key + " toggles selected tool")
                    <| fun () ->
                        expectAction
                            key
                            (PanelControlKey.list PanelKind.Tools PanelListSlot.Capabilities)
                            (ClientAction.ToggleTool "read")
                            (tools ())
                testCase "Tools r refreshes and m loads more"
                <| fun () ->
                    let key = PanelControlKey.list PanelKind.Tools PanelListSlot.Capabilities
                    expectAction "r" key ClientAction.SearchCapabilities (tools ())
                    expectAction "m" key (ClientAction.RefreshCapabilities("", Some "more")) (tools ())
                for kind, create, field, expected in
                    [ PanelKind.Sessions, sessions, PanelField.SessionQuery, ClientAction.SearchSessions None
                      PanelKind.Tools, tools, PanelField.CapabilityQuery, ClientAction.SearchCapabilities ] do
                    testCase (sprintf "%A Enter submits inline search and returns to list" kind)
                    <| fun () ->
                        let state =
                            create () |> apply (ClientAction.FocusPanelFilter field) |> set field "read"

                        let next, _ = invoke "Enter" (PanelControlKey.entry kind field) state

                        Expect.equal
                            next.focusOrigin.key
                            (Some(
                                PanelControlKey.list
                                    kind
                                    (if kind = PanelKind.Tools then
                                         PanelListSlot.Capabilities
                                     else
                                         PanelListSlot.Main)
                            ))
                            "submit returns focus"

                        expectAction "Enter" (PanelControlKey.entry kind field) expected state
                for key, expected in
                    [ "Enter", DetailAction.OpenProfile "reviewer"
                      "n", DetailAction.NewProfile
                      "s", DetailAction.StartProfileNamed("reviewer", false)
                      "w", DetailAction.StartProfileNamed("reviewer", true)
                      "d", DetailAction.ConfirmProfileDeleteNamed "reviewer" ] do
                    testCase ("Profiles " + key + " acts on selected profile")
                    <| fun () ->
                        let state = profiles ()
                        Expect.equal state.focusOrigin.key (Some(main PanelKind.Profiles)) "profile list first"
                        expectAction key (main PanelKind.Profiles) (ClientAction.Detail expected) state
                        let next, _ = invoke key (main PanelKind.Profiles) state

                        match key with
                        | "s" ->
                            Expect.equal
                                (ClientState.conversation next).setup.profile
                                (Some "reviewer")
                                "starts draft with profile"
                        | "w" ->
                            Expect.equal next.panel.Value.name PanelKind.PathPicker "opens folder picker"

                            let picked =
                                let picker =
                                    match next.panel.Value.state with
                                    | PanelState.PathPicker value -> value
                                    | _ -> failtest "picker"

                                let id, _, _ = picker.reading.Value

                                ClientTransition.update
                                    0L
                                    (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected "/chosen")))
                                    next
                                |> fst

                            Expect.equal
                                (ClientState.conversation picked).setup.profile
                                (Some "reviewer")
                                "folder retains profile binding"

                            Expect.equal (ClientState.conversation picked).workdir "/chosen" "chosen folder used"
                        | "d" ->
                            Expect.equal
                                next.panel.Value.state
                                (PanelState.ProfileDetail(ProfileDetail.ConfirmDelete "reviewer"))
                                "direct confirmation"
                        | _ -> ()
                testCase "profile delete cancellation restores its exact list or edited form"
                <| fun () ->
                    let listed = profiles ()

                    let confirmed =
                        listed
                        |> apply (ClientAction.Detail(DetailAction.ConfirmProfileDeleteNamed "reviewer"))

                    let cancelled = confirmed |> apply ClientAction.Escape

                    Expect.equal
                        cancelled.panel.Value.scope
                        listed.panel.Value.scope
                        "direct confirmation returns to list"

                    let edited =
                        listed
                        |> ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.Edit("reviewer", None)))
                        |> set (PanelField.Detail(DetailFieldId.Profile ProfileField.DisplayName)) "Unsaved name"

                    let confirmed =
                        edited |> apply (ClientAction.Detail DetailAction.ConfirmProfileDelete)

                    let cancelled = confirmed |> apply ClientAction.Escape

                    Expect.equal
                        cancelled.panel.Value.scope
                        edited.panel.Value.scope
                        "editor confirmation returns to same form"

                    Expect.equal
                        (ClientEditors.pageText
                            cancelled.panel.Value
                            (PanelField.Detail(DetailFieldId.Profile ProfileField.DisplayName))
                            "")
                        "Unsaved name"
                        "unsaved form preserved"

                    for confirmed in
                        [ confirmed
                          listed
                          |> apply (ClientAction.Detail(DetailAction.ConfirmProfileDeleteNamed "reviewer")) ] do
                        let deleting, effects =
                            act (ClientAction.Detail DetailAction.DeleteProfile) confirmed

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Profile(id, ProfileRequest.Delete "reviewer")) -> Some id
                                | _ -> None)

                        let deleted =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(Notification.Profile(id, ProfileReply.Deleted "reviewer")))
                                deleting
                            |> fst

                        Expect.equal
                            deleted.panel.Value.state
                            (PanelState.Profiles [])
                            "successful deletion returns to updated list"

                testCase "Profiles keybar keeps Esc close visible at 84x24"
                <| fun () ->
                    let screen, _ = frame 84 24 ignore (profiles ())

                    Expect.stringContains
                        screen
                        "↑↓ · Enter edit · n new · s start · w folder · d del · / filter"
                        "all profile shortcuts fit on one row"
                testCase "empty Profiles keeps initial list focus and n opens New profile"
                <| fun () ->
                    let state = profiles () |> panelState (PanelState.Profiles [])
                    let screen, _ = frame 110 40 ignore state
                    Expect.stringContains screen "No profiles saved yet." "empty state"

                    let focused = resolveFocused state
                    Expect.equal focused.focusOrigin.key (Some(main PanelKind.Profiles)) "empty list is focusable"
                    let created, _ = routeFocused "n" state
                    Expect.equal created.panel.Value.state (PanelState.ProfileDetail ProfileDetail.New) "n creates"
                for loading in [ false; true ] do
                    testCase (sprintf "Profiles loading=%b routes its first n through the focused list" loading)
                    <| fun () ->
                        let state =
                            if loading then
                                initial () |> openPanel PanelKind.Profiles
                            else
                                profiles () |> panelState (PanelState.Profiles [])

                        let focused = resolveFocused state
                        Expect.equal focused.focusOrigin.key (Some(main PanelKind.Profiles)) "list owns initial focus"
                        let _, tree = frame 110 40 ignore focused

                        find (PanelControlKey.button PanelKind.Profiles PanelButton.NewProfile) tree
                        |> ignore

                        let created, effects = routeFocused "n" focused

                        Expect.equal
                            created.panel.Value.state
                            (PanelState.ProfileDetail ProfileDetail.New)
                            "n opens form"

                        Expect.isEmpty effects "opening the form sends no mutation"

                        if loading then
                            let replied, _ =
                                ClientTransition.update
                                    0L
                                    (ClientEvent.Received(
                                        Notification.Profile(
                                            state.panel.Value.request.Value,
                                            ProfileReply.Listed [ "late" ]
                                        )
                                    ))
                                    created

                            Expect.equal replied.panel created.panel "late list reply preserves the new form"

                            Expect.isTrue
                                (ClientPanels.exists (fun panel -> panel.state = PanelState.Profiles [ "late" ]) replied)
                                "covered list receives its reply"

                    for key, kind in [ "g", ChannelKind.Group; "d", ChannelKind.Dm ] do
                        testCase (
                            sprintf "Channels loading=%b routes its first %s through the focused list" loading key
                        )
                        <| fun () ->
                            let state =
                                if loading then
                                    initial () |> openPanel PanelKind.Channels
                                else
                                    channelsWith []

                            let focused = resolveFocused state

                            Expect.equal
                                focused.focusOrigin.key
                                (Some(main PanelKind.Channels))
                                "list owns initial focus"

                            let screen, tree = frame 110 40 ignore focused

                            if not loading then
                                Expect.stringContains screen "No channels yet." "unfiltered empty note"

                            for kind in [ ChannelKind.Group; ChannelKind.Dm ] do
                                find (PanelControlKey.button PanelKind.Channels (PanelButton.NewChannel kind)) tree
                                |> ignore

                            let created, _ = routeFocused key focused

                            Expect.equal
                                created.panel.Value.state
                                (PanelState.ChannelDetail(ChannelDetail.Create(kind, [], None)))
                                "first key creates"

                            if loading then
                                let replied, _ =
                                    ClientTransition.update
                                        0L
                                        (ClientEvent.Received(
                                            Notification.Channel(
                                                state.panel.Value.request.Value,
                                                ChannelReply.Listed([ room ], None)
                                            )
                                        ))
                                        created

                                Expect.equal replied.panel created.panel "late list reply preserves the channel form"

                testCase "Profiles n stays scoped to its list target"
                <| fun () ->
                    let empty = profiles () |> panelState (PanelState.Profiles [])
                    let scroll = routeFocused "Shift+Tab" empty |> fst

                    Expect.equal
                        scroll.focusOrigin.key
                        (Some(PanelControlKey.scroll PanelKind.Profiles PanelScroll.Content))
                        "keyboard reaches scroll body"

                    let unchanged, effects = routeFocused "n" scroll
                    Expect.equal unchanged.panel scroll.panel "scroll body has no profile shortcut"
                    Expect.isEmpty effects "non-list n emits nothing"

                for kind, create, field, letters, emptyNote in
                    [ PanelKind.Profiles,
                      (fun () -> profiles () |> panelState (PanelState.Profiles [ "reviewer"; "nswd" ])),
                      PanelField.ProfileFilter,
                      "nswd",
                      "No matching profiles."
                      PanelKind.Channels,
                      (fun () ->
                          channelsWith
                              [ room
                                { room with
                                    channel_id = "second"
                                    title = "mgdl" } ]),
                      PanelField.ChannelFilter,
                      "mgdl",
                      "No matching channels." ] do
                    for activate in [ "/"; "Up" ] do
                        for accept in [ "Enter"; "Down" ] do
                            testCase (
                                sprintf
                                    "%A %s filter consumes shortcut letters and %s returns to its list"
                                    kind
                                    activate
                                    accept
                            )
                            <| fun () ->
                                let state = create () |> resolveFocused
                                let screen, tree = frame 110 40 ignore state
                                Expect.stringContains screen "2 items" "heading counts loaded entries"
                                let row = (find (main kind) tree).Bounds.Y
                                let filtering, effects = routeFocused activate state
                                Expect.isEmpty effects "filter opens locally"

                                Expect.equal
                                    filtering.focusOrigin.key
                                    (Some(PanelControlKey.entry kind field))
                                    "filter receives focus"

                                let filtered, effects = typeFocused letters filtering
                                Expect.isEmpty effects "shortcut letters emit no requests"

                                Expect.equal
                                    filtered.panel.Value.scope
                                    state.panel.Value.scope
                                    "no list operation opens a form"

                                Expect.equal
                                    (ClientEditors.pageText filtered.panel.Value field "")
                                    letters
                                    "all letters insert text"

                                let screen, tree = frame 110 40 ignore filtered
                                Expect.stringContains screen "(1/2)" "heading counts matches"
                                Expect.equal (find (main kind) tree).Bounds.Y row "filter does not move rows"
                                let accepted, effects = routeFocused accept filtered
                                Expect.isEmpty effects "local filter acceptance sends no request"
                                Expect.equal accepted.focusOrigin.key (Some(main kind)) "returns to list"
                                let cleared, _ = routeFocused "Esc" accepted

                                Expect.equal
                                    (ClientEditors.pageText cleared.panel.Value field "")
                                    ""
                                    "first Escape clears"

                                Expect.equal cleared.focusOrigin.key (Some(main kind)) "clear restores list focus"
                                Expect.isNone (routeFocused "Esc" cleared |> fst).panel "second Escape closes"

                                let unmatched = typeFocused "unmatched" filtering |> fst
                                let screen, _ = frame 110 40 ignore unmatched
                                Expect.stringContains screen emptyNote "filtered empty note is specific"
                                Expect.stringContains screen "(0/2)" "zero matches retain total"

                for covered in [ false; true ] do
                    testCase (sprintf "delayed profile delete after Escape removes matching editors covered=%b" covered)
                    <| fun () ->
                        let edited =
                            profiles ()
                            |> ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.Edit("reviewer", None)))
                            |> set (PanelField.Detail(DetailFieldId.Profile ProfileField.DisplayName)) "Unsaved"

                        let confirmation =
                            edited |> apply (ClientAction.Detail DetailAction.ConfirmProfileDelete)

                        let deleting, effects =
                            confirmation |> routeFocused "Left" |> fst |> routeFocused "Enter"

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Profile(id, ProfileRequest.Delete "reviewer")) -> Some id
                                | _ -> None)

                        let escaped = routeFocused "Esc" deleting |> fst

                        Expect.equal
                            escaped.panel.Value.state
                            edited.panel.Value.state
                            "Escape uncovers editor before reply"

                        let waiting =
                            if covered then
                                escaped |> openPanel PanelKind.Notice
                            else
                                escaped

                        let deleted, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(Notification.Profile(id, ProfileReply.Deleted "reviewer")))
                                waiting

                        Expect.isFalse
                            (ClientPanels.exists
                                (fun panel ->
                                    panel.state = PanelState.ProfileDetail(ProfileDetail.Edit("reviewer", None)))
                                deleted)
                            "no active or covered editor can recreate the profile"

                        let listed =
                            if covered then
                                routeFocused "Esc" deleted |> fst
                            else
                                deleted

                        Expect.equal listed.panel.Value.state (PanelState.Profiles []) "returns to cleaned list"
                        let _, effects = routeFocused "Ctrl+S" listed
                        Expect.isEmpty effects "Save after the late reply cannot recreate the profile"

                testCase "rewind preparation blocks focused f and l and direct fork/history actions"
                <| fun () ->
                    let preparing, effects = routeFocused "Enter" (rewind ())

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ })) ->
                                Some id
                            | _ -> None)

                    Expect.isTrue (ClientState.rewindBusy preparing) "InputDraft counts as busy"
                    let screen, _ = frame 110 40 ignore preparing
                    Expect.isFalse (screen.Contains "f fork") "fork hint hidden while preparing"
                    Expect.isFalse (screen.Contains "l older") "older hint hidden while preparing"

                    for key in [ "f"; "l" ] do
                        let next, effects = routeFocused key preparing
                        Expect.isEmpty effects "busy key emits no request"
                        Expect.equal next.panel.Value.scope preparing.panel.Value.scope "busy key keeps rewind open"

                    for action in
                        [ ClientAction.ForkBeforePrompt "prompt"
                          ClientAction.ForkConversation
                          ClientAction.LoadHistory(Some "older", None) ] do
                        Expect.isEmpty (act action preparing |> snd) "transition guards bypassed bindings too"

                    let rewinding, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                Notification.History(
                                    id,
                                    HistoryReply.InputDraft
                                        { input = "prompt"
                                          text = "Original prompt" }
                                )
                            ))
                            preparing

                    Expect.isTrue (ClientState.rewindBusy rewinding) "mutation remains busy after preparation"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control(_, ControlRequest.Rewind _)) -> true
                             | _ -> false))
                        "delayed draft starts the intended rewind"

                    for key in [ "f"; "l" ] do
                        Expect.isEmpty (routeFocused key rewinding |> snd) "mutation also blocks competing actions"

                testCase "delayed Tools refresh preserves active filter focus and r m remain text"
                <| fun () ->
                    let refreshing, effects = routeFocused "r" (tools ())

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Capabilities _)) -> Some id
                            | _ -> None)

                    let filtering = routeFocused "/" refreshing |> fst

                    let replied, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                Notification.Capabilities(
                                    id,
                                    { session_id = Some "root"
                                      entries = (ClientState.conversation refreshing).capabilities.Value.entries
                                      cursor = Some "more"
                                      inherited_tools = None }
                                )
                            ))
                            filtering

                    Expect.isEmpty effects "reply only updates the checklist"

                    Expect.equal
                        replied.focusOrigin.key
                        (Some(PanelControlKey.entry PanelKind.Tools PanelField.CapabilityQuery))
                        "reply leaves filter focused"

                    let typed, effects = typeFocused "rm" replied
                    Expect.isEmpty effects "typing r m never refreshes or pages"

                    Expect.equal
                        (ClientEditors.pageText typed.panel.Value PanelField.CapabilityQuery "")
                        "rm"
                        "filter receives both letters"

                for normal, typed in
                    [ for normal in [ false; true ] do
                          for typed in [ ""; "src"; "/other" ] -> normal, typed ] do
                    testCase (
                        sprintf
                            "PathPicker filter Escape preserves delayed directory read normal=%b query=%A"
                            normal
                            typed
                    )
                    <| fun () ->
                        let loading, effects =
                            if normal then
                                picker () |> act (ClientAction.PathPicker PathPickerAction.Home)
                            else
                                initial ()
                                |> act (ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir))

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.ReadPathPicker(id, _) -> Some id
                                | _ -> None)

                        let cleared =
                            loading
                            |> routeFocused "/"
                            |> fst
                            |> typeFocused typed
                            |> fst
                            |> routeFocused "Esc"
                            |> fst

                        let picker =
                            match cleared.panel.Value.state with
                            | PanelState.PathPicker picker -> picker
                            | _ -> failtest "picker expected"

                        Expect.isSome picker.reading "filter clear keeps initial I/O"

                        let listing =
                            { directory = "/project"
                              entries =
                                [ { path = "/project/src"
                                    name = "src"
                                    kind = PathEntryKind.Directory
                                    hidden = false } ]
                              truncated = false }

                        let loaded, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Directory(listing, None))))
                                cleared

                        let picker =
                            match loaded.panel.Value.state with
                            | PanelState.PathPicker picker -> picker
                            | _ -> failtest "picker expected"

                        Expect.equal picker.root (Some listing) "delayed listing populates root and entries"
                        Expect.isNone picker.reading "read completes"
                        let screen, tree = frame 110 40 ignore loaded
                        Expect.stringContains screen "src/" "directory entries render"

                        match
                            (find (PanelControlKey.button PanelKind.PathPicker PanelButton.PathSelectFolder) tree)
                                .Element.Node
                        with
                        | Button _ -> ()
                        | _ -> failtest "folder selection must be enabled after loading"

                testCase "PathPicker Escape cancels an explicit path submission before its late selection"
                <| fun () ->
                    let filtering = picker () |> routeFocused "/" |> fst |> typeFocused "/chosen" |> fst
                    let submitted, effects = routeFocused "Enter" filtering

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadPathPicker(id, _) -> Some id
                            | _ -> None)

                    let cleared = routeFocused "Esc" submitted |> fst

                    let picker =
                        match cleared.panel.Value.state with
                        | PanelState.PathPicker picker -> picker
                        | _ -> failtest "picker expected"

                    Expect.isNone picker.reading "Escape cancels the explicit path submission"

                    let replied, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected "/chosen")))
                            cleared

                    Expect.equal replied.panel cleared.panel "late path selection is ignored"
                    Expect.isEmpty effects "cancelled path cannot apply a working directory"

                for count, digitHint in [ 0, ""; 1, "1 choose"; 2, "1–2 choose"; 9, "1–9 choose"; 10, "1–9 choose" ] do
                    testCase (sprintf "approval with %d choices advertises only bound digits" count)
                    <| fun () ->
                        let state = initial ()

                        let q =
                            { id = "approval"
                              kind = QuestionKind.Approval
                              text = "Allow the operation?"
                              options = [ for n in 1..count -> sprintf "Option %d" n ] }

                        let state =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    Notification.Session
                                        { root with
                                            question = Some q
                                            state = SessionRunState.Waiting }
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

                for key, action in
                    [ "Enter", ChannelAction.Open "room"
                      "m", ChannelAction.Manage "room"
                      "g", ChannelAction.Create ChannelKind.Group
                      "d", ChannelAction.Create ChannelKind.Dm
                      "l", ChannelAction.ListMore "next" ] do
                    testCase ("Channels " + key + " dispatches distinct action")
                    <| fun () -> expectAction key (main PanelKind.Channels) (ClientAction.Channel action) (channels ())
                for key, action in
                    [ "c", ChannelAction.ToggleCoordinator("worker", "worker")
                      "m", ChannelAction.ToggleMuted("worker", "worker")
                      "t", ChannelAction.TriggerMember("worker", "worker")
                      "x", ChannelAction.RemoveMember("worker", "worker")
                      "a", ChannelAction.Add ] do
                    testCase ("member " + key + " binds only on the ListBox")
                    <| fun () ->
                        let state = manage ()
                        expectAction key (main PanelKind.ChannelDetail) (ClientAction.Channel action) state
                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame 110 40 actions.Add state

                        match (find (main PanelKind.ChannelDetail) tree).Element.Node with
                        | ListBox _ -> ()
                        | _ -> failtest "member list expected"

                        for field in [ ChannelField.Title; ChannelField.Ttl ] do
                            let input =
                                PanelControlKey.entry
                                    PanelKind.ChannelDetail
                                    (PanelField.Detail(DetailFieldId.Channel field))

                            Expect.isFalse
                                (tryPressFocused key input tree)
                                "letters inside scalar inputs never run member operations"

                        Expect.isEmpty actions "typing triggers no member actions"
                for create, width, height in [ false, 80, 24; true, 80, 24; false, 40, 12; true, 40, 12 ] do
                    testCase (
                        sprintf
                            "channel create=%b saves with Ctrl+S and pins scalar fields and actions at %dx%d"
                            create
                            width
                            height
                    )
                    <| fun () ->
                        let state =
                            if create then
                                channels ()
                                |> apply (ClientAction.Channel(ChannelAction.Create ChannelKind.Group))
                            else
                                manage ()

                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame width height actions.Add state

                        let input =
                            PanelControlKey.entry
                                PanelKind.ChannelDetail
                                (PanelField.Detail(DetailFieldId.Channel ChannelField.Title))

                        Expect.isTrue (tryPressFocused "Ctrl+S" input tree) "direct save from text input"

                        Expect.contains
                            (actions |> Seq.toList |> List.collect actionsOnly)
                            (ClientAction.Channel ChannelAction.Save)
                            "save command"

                        let keybar = find "channel-detail:keybar" tree
                        Expect.isLessThan (find input tree).Bounds.Y keybar.Bounds.Y "scalar field above keybar"
                        Expect.isGreaterThan (find input tree).Clip.Height 0 "field visible"
                for kind in [ ChannelKind.Group; ChannelKind.Dm ] do
                    for members in [ []; [ ChannelMemberSpec.Human "me" ] ] do
                        testCase (
                            sprintf "new %s with %d members puts scalar fields first at 84x24" kind.key members.Length
                        )
                        <| fun () ->
                            let state =
                                channels ()
                                |> apply (ClientAction.Channel(ChannelAction.Create kind))
                                |> panelState (PanelState.ChannelDetail(ChannelDetail.Create(kind, members, None)))

                            let screen, tree = frame 84 24 ignore state

                            let field field =
                                find
                                    (PanelControlKey.entry
                                        PanelKind.ChannelDetail
                                        (PanelField.Detail(DetailFieldId.Channel field)))
                                    tree

                            let title = field ChannelField.Title
                            let budget = field ChannelField.Ttl
                            let list = find (main PanelKind.ChannelDetail) tree
                            let actions = find "channel-detail:actions" tree
                            let keybar = find "channel-detail:keybar" tree

                            Expect.equal
                                title.Bounds.Y
                                ((find "channel-detail:heading" tree).Bounds.Y + 1)
                                "title first"

                            Expect.equal budget.Bounds.Y (title.Bounds.Y + 1) "budget follows title"
                            Expect.stringContains screen "Relay budget (1–128)" "complete budget label"
                            Expect.equal list.Bounds.Y (budget.Bounds.Y + 1) "members follow scalar fields"
                            Expect.equal list.Bounds.Height 1 "one member row without filler"
                            Expect.isLessThan list.Bounds.Y actions.Bounds.Y "members above actions"
                            Expect.equal actions.Bounds.Y (keybar.Bounds.Y - 1) "actions pinned above keybar"
                            Expect.stringContains screen "Add member…" "add action visible"
                            Expect.stringContains screen "Create channel" "create action visible"

                            if members.IsEmpty then
                                Expect.stringContains screen "No members added yet." "specific empty draft hint"
                                Expect.isTrue list.Element.Focusable "empty members retain list focus"

                            expectAction
                                "a"
                                (main PanelKind.ChannelDetail)
                                (ClientAction.Channel ChannelAction.Add)
                                state
                testCase "draft member c/x/a use one list"
                <| fun () ->
                    let spec = ChannelMemberSpec.Session("worker", Some "worker")

                    let state =
                        channels ()
                        |> fun state ->
                            { state with
                                sessions = state.sessions.Add("worker", QueryResponseFixtures.snapshot "worker") }
                        |> apply (ClientAction.Channel(ChannelAction.Create ChannelKind.Group))
                        |> panelState (
                            PanelState.ChannelDetail(ChannelDetail.Create(ChannelKind.Group, [ spec ], None))
                        )

                    for key, action in
                        [ "c", ChannelAction.ToggleDraftCoordinator(0, spec)
                          "x", ChannelAction.RemoveDraftMember(0, spec)
                          "a", ChannelAction.Add ] do
                        expectAction key (main PanelKind.ChannelDetail) (ClientAction.Channel action) state
                testCase "path filter submit returns to tree and absolute path resolves asynchronously"
                <| fun () ->
                    let state = picker () |> apply (ClientAction.FocusPanelFilter PanelField.PathFilter)

                    let filtered, effects =
                        invoke
                            "Enter"
                            (PanelControlKey.entry PanelKind.PathPicker PanelField.PathFilter)
                            (state |> set PanelField.PathFilter "src")

                    Expect.isEmpty effects "filter does not read disk"
                    Expect.equal filtered.focusOrigin.key (Some(main PanelKind.PathPicker)) "returns to tree"

                    let _, effects =
                        invoke
                            "Enter"
                            (PanelControlKey.entry PanelKind.PathPicker PanelField.PathFilter)
                            (state |> set PanelField.PathFilter "~/src")

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.ReadPathPicker(_, PathPickerRead.Resolve("~/src", PathPickerKind.Folder)) ->
                                 true
                             | _ -> false))
                        "path jump retained"
                testCase "approval title is in top rule and answer input occupies one row"
                <| fun () ->
                    let state = question ()
                    let screen, tree = frame 110 40 ignore state
                    Expect.stringContains screen "✦ Approval required" "approval top rule"
                    let heading = find "question:heading" tree
                    Expect.equal heading.Bounds.Height 1 "top rule is one row"

                    let input =
                        PanelControlKey.entry PanelKind.Question (PanelField.QuestionAnswer "approval")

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

                        let input =
                            PanelControlKey.entry PanelKind.Question (PanelField.QuestionAnswer "approval")

                        Expect.isFalse (tryPressFocused (string<int> number) input tree) "digit remains editor text"
                        Expect.isEmpty actions "no accidental approval"
                for key, expected in
                    [ "Enter", ClientAction.RewindPrompt "prompt"
                      "f", ClientAction.ForkBeforePrompt "prompt"
                      "l", ClientAction.LoadHistory(Some "older", None) ] do
                    testCase ("Rewind " + key + " uses prompt ListBox")
                    <| fun () ->
                        expectAction key (main PanelKind.Rewind) expected (rewind ())

                        if key = "f" then
                            expectAction key (main PanelKind.Rewind) ClientAction.ClosePanel (rewind ())
                testCase "Rename uses a one-row scalar input and Enter/Ctrl+S rename"
                <| fun () ->
                    let state = initial () |> openPanel PanelKind.Rename
                    let input = PanelControlKey.entry PanelKind.Rename PanelField.SessionTitle
                    let _, tree = frame 80 24 ignore state
                    Expect.equal (find input tree).Bounds.Height 1 "one row"
                    expectAction "Enter" input ClientAction.SubmitSessionTitle state
                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 80 24 actions.Add state
                    Expect.isTrue (tryPressFocused "Ctrl+S" input tree) "direct save"

                    Expect.contains
                        (actions |> Seq.toList |> List.collect actionsOnly)
                        ClientAction.SubmitSessionTitle
                        "rename command"
                testCase "every panel heading omits Back and docks trap focus at compact sizes"
                <| fun () ->
                    let states =
                        [ for kind in FSharp.Reflection.FSharpType.GetUnionCases typeof<PanelKind> do
                              let value =
                                  FSharp.Reflection.FSharpValue.MakeUnion(kind, [||]) |> nonNull :?> PanelKind

                              match PanelState.tryCreate value with
                              | Some state -> yield ClientPanels.openPanel state (initial ())
                              | None -> ()
                          yield manage ()
                          yield picker ()
                          yield question ()
                          yield rewind () ]

                    for state in states do
                        for width, height in [ 80, 24; 40, 12 ] do
                            let _, tree = frame width height ignore state

                            Expect.isFalse
                                (nodes tree
                                 |> Seq.exists (fun node ->
                                     match node.Element.Node with
                                     | Button spec -> spec.Label = "Back"
                                     | _ -> false))
                                "no Back buttons"

                            let scope = UiFocus.scopeOf tree

                            if TerminalLayout.isDockedGate state.panel.Value.name then
                                Expect.isTrue scope.Element.FocusScope "dock traps focus" ] ]
