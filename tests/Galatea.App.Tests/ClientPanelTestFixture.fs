module internal Galatea.App.ClientPanelTestFixture

open System
open System.Collections.Generic
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.TestSupport
open Galatea.App.TerminalInteractionTests

let act action state =
    ClientTransition.update 0L (ClientEvent.Act action) state

let apply action state = act action state |> fst

let set field value =
    apply (ClientAction.UpdatePanel(PanelAction.SetFieldText(field, value)))

let initial () =
    { ClientState.create "/project" "root" with
        connected = true
    }
    |> ClientTransition.update
        0L
        (ClientEvent.Received(ServerFrame.Event(HostEvent.Session(QueryResponseFixtures.snapshot "root"))))
    |> fst

let openPanel kind = apply (ClientAction.OpenPanel kind)

let ready state =
    PanelRouter.update (fun panel -> { panel with request = None }) state

let main kind = PanelKeys.list kind ""

let panelKey local (state: ClientSnapshot) = state.panel.Value.keyScope.key local

let panelMessage message (state: ClientSnapshot) =
    ClientAction.PanelMessage(state.panel.Value.scope, message)

let panelState value state =
    PanelRouter.update
        (fun panel ->
            { panel with
                state = value
                request = None
            })
        state

let render width height dispatch state =
    let palette = TerminalTheme.createForBackground None

    TerminalClientView.render
        {
            columns = width
            lines = height
            palette = palette
            pulse = 0
            dispatch = dispatch



            terminalLink = None
            nextCompanionDisplay = fun display -> display.Next
            nextCompanionCharacter = None
            renderAvatar =
                state.interaction.avatar
                |> Option.map (fun _ -> fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
        }
        state

let frame width height dispatch state =
    let palette = TerminalTheme.createForBackground None
    let element = render width height dispatch state

    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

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

let find key tree =
    UiLayout.tryFind (fun node -> matchesMetric key node.Element.Key) tree
    |> Option.defaultWith (fun () -> failtestf "Missing %s" key)

let rec nodes (node: Arranged) =
    seq {
        yield node

        for child in node.Children do
            yield! nodes child
    }

let configure (node: Arranged) =
    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = ()
        }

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

let actionsOnly = ClientConfigTestFixture.actionsOnly

let press key node =
    let chord = KeyChord.tryParse key |> Option.get

    (configure node).TryFind chord
    |> Option.defaultWith (fun () -> failtestf "No binding for %s" key)
    |> fun run -> run ()

let tryPressFocused key focusedKey tree =
    let chord = KeyChord.tryParse key |> Option.get

    let binding =
        UiLayout.path (find focusedKey tree).Element.Key tree
        |> Option.defaultWith (fun () -> failtestf "Missing focused control %s" focusedKey)
        |> List.rev
        |> List.tryPick (fun node -> (configure node).TryFind chord)

    match binding with
    | Some run ->
        run ()
        true
    | None -> false

let resolveFocused state =
    let _, tree = frame 110 40 ignore state
    let targets = UiLayout.focusables (UiFocus.scopeOf tree) ""
    let requested = ClientNavigation.resolveFocus state state.focusOrigin targets

    UiFocus.resolve targets requested (ClientNavigation.fallback state) state.interaction.terminal
    |> fun terminal -> ClientTransition.commitTerminal terminal state

let routeFocused key state =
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
                updateInteraction (fun terminal -> { terminal with FocusedKey = key })
        }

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

let typeFocused text state =
    ((state, []), text |> Seq.map string<char>)
    ||> Seq.fold (fun (state, effects) key ->
        let next, emitted = routeFocused key state
        next, effects @ emitted)


let invoke key control state =
    let actions = ResizeArray<ClientAction>()
    let _, tree = frame 110 40 actions.Add state
    press key (find control tree)

    ((state, []), actions)
    ||> Seq.fold (fun (state, effects) action -> let next, emitted = act action state in next, effects @ emitted)

let expectAction key control expected state =
    let actions = ResizeArray<ClientAction>()
    let _, tree = frame 110 40 actions.Add state
    press key (find control tree)
    Expect.contains (actions |> Seq.toList |> List.collect actionsOnly) expected "list dispatches the exact action"

let clickAt column row tree state =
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
            member _.Focus _ = ()
        }

    let bindings = Bindings(focus, bounds)

    let interaction =
        { state.interaction.terminal with
            View = UiPrepare.update state.interaction.terminal.View tree
        }

    UiDefaults.bind (fun () -> tree.Element) (fun () -> interaction) (fun () -> interaction.View) ignore node bindings
    node.Element.Configure |> List.iter (fun configure -> configure bindings)

    let args =
        {
            Column = column
            Row = row
            LocalColumn = column - bounds.X
            LocalRow = row - bounds.Y
            Bounds = bounds
            Button = Left
            Modifiers = Modifiers.None
            ClickCount = 1
        }

    bindings.Click |> Option.iter (fun click -> click args)
    node.Element.Key

let clickActions width key state =
    let actions = ResizeArray<ClientAction>()
    let _, tree = frame width 40 actions.Add state
    let target = find key tree
    Expect.isTrue (target.Clip.Width > 0 && target.Clip.Height > 0) "control is visible"
    Expect.equal (clickAt target.Clip.X target.Clip.Y tree state) target.Element.Key "control owns the hit"
    actions |> List.ofSeq |> List.collect actionsOnly

let inPanel kind control = PanelKeys.button kind control

let root = QueryResponseFixtures.snapshot "root"

let child =
    { QueryResponseFixtures.snapshot "child" with
        parent = Some "root"
        root = "root"
    }

let sessions () =
    initial ()
    |> openPanel PanelKind.Hub
    |> panelState (
        PanelPage.Hub
            { HubModel.Empty with
                page =
                    Some(
                        "",
                        {
                            entries =
                                [ root; child ]
                                |> List.map (fun snapshot ->
                                    {
                                        snapshot = snapshot |> SessionSummary.ofDetail
                                        activity = ""
                                        priority = 2L
                                        last_activity = 1L
                                    })
                            cursor = Some "older"
                        }
                    )
            }

    )

let tools () =
    initial ()
    |> openPanel PanelKind.Tools
    |> ready
    |> ClientConversations.change "root" (fun view ->
        { view with
            capabilities =
                Some
                    {
                        query = ""
                        entries =
                            [
                                {
                                    name = "read"
                                    description = "Read files"
                                    description_truncated = None
                                    source = "built-in"
                                    selected = true
                                }
                            ]
                        cursor = Some "more"
                        sessionId = Some "root"
                        baseline = DraftToolBaseline.Pending
                        status = CapabilityStatus.Ready
                        notice = None
                    }
        })

let profiles () =
    initial ()
    |> openPanel PanelKind.Profiles
    |> panelState (PanelPage.Profiles(ProfilesModel.Create [ "reviewer" ]))

let worker: GroupMember =
    {
        session_id = "worker"
        workspace = GroupWorkspace.DirRw
        is_coordinator = false
        worktree_id = None
        pending_wakes = 0
        turn_active = None
        handle = "worker"
        muted = false
        state = Some SessionRunState.Idle
        question = None
    }

let group: GroupSnapshot =
    {
        group_id = "group"
        title = "Review"

        archived = false
        created_at = 0L
        updated_at = 0L
        latest_seq = 0L
        members = [ worker ]
    }

let groupsWith snapshots =
    let state, effects = initial () |> act (ClientAction.OpenHubGroups)

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send(Request.Group(id, GroupRequest.List None)) -> Some id
            | _ -> None)

    ClientTransition.update
        0L
        (ClientEvent.Received(
            ServerFrame.Reply(HostReply.Group(id, GroupReply.Listed(List.map GroupSummary.ofSnapshot snapshots, None)))
        ))
        state
    |> fst

let groups () = groupsWith [ group ]

let manage () =
    groups ()
    |> apply (ClientAction.Group(GroupAction.Open "group"))
    |> ClientRequests.registerSubscription (Request.Group("runtime", GroupRequest.Subscribe(Some "group")))
    |> ClientTransition.update
        0L
        (ClientEvent.Received(ServerFrame.Reply(HostReply.Group("runtime", GroupReply.Subscribed(Some group)))))
    |> fst
    |> ready
    |> apply (ClientAction.Group(GroupAction.Manage "group"))
    |> apply (ClientAction.Group(GroupAction.SelectMember worker.session_id))

let picker () =
    let state, effects =
        initial ()
        |> act (ClientAction.BrowseSetting(FormField.Session SettingField.Workdir))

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
                    {
                        directory = "/project"
                        entries =
                            [
                                {
                                    path = "/project/src"
                                    name = "src"
                                    kind = PathEntryKind.Directory
                                    hidden = false
                                }
                            ]
                        truncated = false
                    },
                    None
                )
            )
        ))
        state
    |> fst

let question () =
    let q =
        {
            id = "approval"
            kind = QuestionKind.Approval
            text = "Allow the operation?"
            options = [ "Approve once"; "Always allow"; "Deny" ]
        }

    initial ()
    |> ClientTransition.update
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
    |> fst

let rewind () =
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
                record = Some(RecordId.create "prompt")
             }
             |> ClientItem.metadata (
                 Some
                     { ItemMetadata.empty with
                         starts_turn = Some true
                     }
             ))
            { view with cursor = Some "older" })
