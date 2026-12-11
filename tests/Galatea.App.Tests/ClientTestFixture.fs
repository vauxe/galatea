module internal Galatea.App.ClientTestFixture

open Galatea.Core
open System.Collections.Generic
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.TestSupport
open Galatea.Tui

// Pure client transitions at time 0. `update`, `act`, and `receive` return the
// state with its effects; `handle`, `apply`, and `note` return only the state.

let update event state = ClientTransition.update 0L event state

let handle event state = update event state |> fst

let act action state = update (ClientEvent.Act action) state

let apply action state = act action state |> fst

let receive frame state =
    update (ClientEvent.Received frame) state

let note frame state = receive frame state |> fst

let resolveProfile (state, effects) =
    let id, name =
        effects
        |> List.pick (function
            | ClientEffect.Send(Request.Profile(id, ProfileRequest.Get name)) -> Some(id, name.value)
            | _ -> None)

    let profile: Profile =
        {
            name = name
            display_name = None
            provider = None
            model = None
            reasoning_effort = None
            permission_mode = Some PermissionMode.Bypass
            escalation = Some EscalationPolicy.Auto
            tools = None
            raw_prompt = None
            system_prompt = "Review"
        }

    note (ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Found profile))) state

let private projectState selector = ClientState.create "/project" selector

let private withDefaults defaults selector =
    { projectState selector with
        conversationDefaults = Some defaults
    }

let unconfigured () =
    withDefaults SettingsFixtures.unconfigured "draft"

let private receiveSession (snapshot: SessionDetail) =
    note (ServerFrame.Event(HostEvent.Session snapshot))

let typeText text state =
    apply (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text)) state

let private present previous (state: ClientSnapshot) =
    ClientPresentation.present (state.conversations |> Map.keys |> Set.ofSeq) previous state

/// Seed complete snapshots directly from the fixture's sources.
let initialize state = present None state

/// Reproject sources that the fixture replaced directly.
let refresh previous state = present (Some previous) state

/// Replace `tui.json` through the client's own writer.
let savePreferences path preferences =
    (ClientPreferences.updateAsync path (fun _ -> preferences)).GetAwaiter().GetResult()
    |> Result.map ignore

let updatePreferences path edit =
    (ClientPreferences.updateAsync path edit).GetAwaiter().GetResult()

/// Write a `tui.json` fixture; the client itself only reads this file.
let writePreferences path (preferences: ClientPreferences) : Result<unit, string> =
    let text =
        match preferences.avatar with
        | None -> "{}"
        | Some options ->
            TestJson.text (TestJson.objectValue [ "avatar", box (Galatea.Avatar.AvatarOptions.toJson (Some options)) ])

    System.IO.File.WriteAllText(path, text)
    Ok()

let renderView inputs state =
    (TerminalClientView.prepare inputs state).element

let renderPanel dispatch palette terminalLink state panel width height =
    (PanelView.prepare dispatch palette terminalLink state panel width height).element

let preparePanels dispatch palette (state: ClientSnapshot) width height =
    PanelView.prepare dispatch palette None state state.panel.Value width height

let renderPanels dispatch palette state width height =
    (preparePanels dispatch palette state width height).element

let drawArranged theme view focused hover width height tree =
    let buffer = CellBuffer(width, height)

    UiDraw.draw theme view focused (HashSet<Arranged>(HashIdentity.Reference)) hover Style.Default buffer tree
    |> ignore

    buffer

let frameInputs palette width height dispatch : TerminalClientView.FrameInputs =
    {
        columns = width
        lines = height
        palette = palette
        terminalLink = None
        pulse = 0
        dispatch = dispatch
        nextCompanionCharacter = None
        renderAvatar = None
    }

let renderClient palette width height dispatch avatar state =
    let inputs = frameInputs palette width height dispatch

    let inputs =
        if avatar then
            { inputs with
                renderAvatar = Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
            }
        else
            inputs

    renderView inputs state

let drawElement palette width height view focus hover element =
    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

    let arranged = UiLayout.arrange view focus element bounds bounds

    drawArranged (TerminalTheme.theme palette) (UiPrepare.update view arranged) focus hover width height arranged,
    arranged


let drawClient palette width height dispatch avatar (state: ClientSnapshot) =
    let terminal = state.interaction.terminal

    renderClient palette width height dispatch avatar state
    |> drawElement palette width height terminal.View terminal.FocusedKey ValueNone

let screen (buffer: CellBuffer, tree) =
    Array.init buffer.Height buffer.RowText |> String.concat "\n", tree

let defaultPalette = TerminalTheme.createForBackground None

let drawFrame palette width height dispatch state =
    drawClient palette width height dispatch false state

let frame width height dispatch state =
    drawFrame defaultPalette width height dispatch state |> screen

let find key tree =
    UiLayout.tryFind (fun node -> TerminalTestFixture.matchesMetric key node.Element.Key) tree
    |> Option.defaultWith (fun () -> failtestf "Missing %s" key)

let configured (node: Arranged) =
    let bindings = Bindings(FocusControlStub.noop, node.Bounds)
    node.Element.Configure |> List.iter (fun configure -> configure bindings)
    bindings

let private configure bindButton (node: Arranged) =
    let bindings = Bindings(FocusControlStub.noop, node.Bounds)

    match node.Element.Node with
    | ListBox spec ->
        bindings.SelectedListIndex <- fun () -> Some spec.Selected
        bindings.Bind(KeyPress.Of Key.Enter, (fun () -> spec.OnActivate spec.Selected), BindingRole.Activate)
        bindings.Bind(KeyPress.Of Key.Up, ignore)
    | Button spec -> bindButton node bindings spec.Activate
    | _ -> ()

    node.Element.Configure |> List.iter (fun configure -> configure bindings)
    bindings

let private pressControl bindButton key node =
    let chord = KeyChord.tryParse key |> Option.get

    (configure bindButton node).TryFind chord
    |> Option.defaultWith (fun () -> failtestf "No binding for %s" key)
    |> fun run -> run ()

let private tryPressOnPath bindButton key focusedKey tree =
    let chord = KeyChord.tryParse key |> Option.get

    let binding =
        UiLayout.path (find focusedKey tree).Element.Key tree
        |> Option.defaultWith (fun () -> failtestf "Missing focused control %s" focusedKey)
        |> List.rev
        |> List.tryPick (fun node -> (configure bindButton node).TryFind chord)

    match binding with
    | Some run ->
        run ()
        true
    | None -> false

let rec nodes (node: Arranged) =
    seq {
        yield node

        for child in node.Children do
            yield! nodes child
    }

/// Unwraps scope-gated panel gestures into the actions they dispatch.
let actionsOnly action =
    match action with
    | ClientAction.PanelGesture(_, actions) -> actions
    | action -> [ action ]

let setField key text =
    apply (ClientAction.UpdatePanel(PanelAction.SetFieldText(key, text)))

let settlePanelRequests (state: ClientSnapshot) =
    match state.panel with
    | Some panel ->
        { state with
            pending =
                state.pending
                |> Map.filter (fun _ request ->
                    request.panelScope <> Some panel.scope
                    && not (PanelRouter.usesSettings panel && request.context = RequestContext.SettingsRead))
        }
    | None -> state

module View =
    let clock now state =
        ClientTransition.update now ClientEvent.Tick state |> fst

    let spansText spans =
        spans |> List.map (fun (span: Span) -> span.Text) |> String.concat ""

    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

    let session =
        { QueryResponseFixtures.snapshot "s" with
            title = Some "Test"
            instance = "host"
            binding.provider = Some "custom-provider"
            binding.model = "Custom/Model-ID"
            binding.reasoning_effort = Some "high"
            binding.permission_mode = PermissionMode.Default
            tokens_charged = 12000L
            context.estimated_tokens = Some 18000L
            context.window_tokens = 100000L
        }

    let ready () =
        projectState "s" |> receiveSession session

    let running () =
        ready ()
        |> clock 1000L
        |> note (
            ServerFrame.Event(
                HostEvent.Session
                    { session with
                        state = SessionRunState.Running
                        stepping = true
                    }
            )
        )

    let renderWith dispatch width height avatar (state: ClientSnapshot) =
        let state = ClientPresentation.present (Set.singleton state.selected) None state

        let state =
            if avatar then
                { state with
                    interaction =
                        { state.interaction with
                            avatar = Some(AvatarInteraction.initial)
                        }
                }
            else
                state

        renderClient palette width height dispatch avatar state
        |> drawElement palette width height UiViewState.Empty state.interaction.terminal.FocusedKey ValueNone

    let render width height avatar state =
        renderWith ignore width height avatar state

    let bounds key arranged =
        UiLayout.tryFind (fun node -> node.Element.Key = key) arranged
        |> Option.map _.Bounds
        |> Option.defaultWith (fun () -> failtestf "Missing control %s" key)

    let textEntry text =
        {
            id = "body"
            kind = TranscriptKind.AssistantMessage
            summary = TranscriptSummary.plain ""
            text = text
            readFailed = false
            state = ItemState.Streaming
            complete = false
            expanded = true
        }

    let editTool change (item: ClientItem) =
        match item.body with
        | ClientItemBody.Tool tool ->
            { item with
                body = ClientItemBody.Tool(change tool)
            }
        | _ -> failtest "Expected a tool item"

    let withToolSummary summary =
        editTool (fun tool -> { tool with summary = summary })

    let withToolDiff diff =
        editTool (fun tool -> { tool with diff = diff })

    let tool id name subject =
        ((ClientConversations.item id ItemKind.Tool name "output" ClientItemSource.Local ItemState.Complete)
         |> editTool (fun tool ->
             { tool with
                 identity = ToolIdentity.ofName name
             })
         |> withToolSummary (
             Some
                 {
                     action = name
                     subject = Some subject
                     outcome = None
                 }
         ))

module Config =
    let field id = FormField.Detail id

    let listKey = PanelList.SettingsFields.terminalKey

    let filterKey = PanelKeys.entry PanelKind.Settings FormField.SettingsFilter

    let pickerKey = PanelList.Models.terminalKey

    let settings =
        { SettingsFixtures.defaults with
            provider_models = Map.ofList [ "openai", [ "echo"; "next" ] ]
            provider_readiness =
                Map.ofList
                    [
                        "openai",
                        {
                            credential_present = true
                            status = "present"
                        }
                    ]
        }

    let initial () = withDefaults settings "draft"

    let config () =
        initial ()
        |> apply (ClientAction.OpenPanel PanelKind.Settings)
        |> settlePanelRequests

    let withSession (snapshot: SessionDetail) =
        withDefaults settings snapshot.session |> receiveSession snapshot

    let session () =
        withSession (QueryResponseFixtures.snapshot "root")

    let openPicker state =
        state |> apply ClientAction.OpenModelSettings |> settlePanelRequests

    let detail target state =
        apply (ClientAction.Detail(DetailAction.Open target)) state

    let choose =
        ClientAction.ModelPicker(ModelPickerAction.ApplyProvider(Some "openai", "next"))

    let requests effects =
        effects
        |> List.choose (function
            | ClientEffect.Send request -> Some request
            | _ -> None)

    let binding effects =
        requests effects
        |> List.pick (function
            | Request.Control(id, ControlRequest.Bind(_, binding)) -> Some(id, binding)
            | _ -> None)

    let defaultSave effects =
        requests effects
        |> List.pick (function
            | Request.Settings(id, SettingsRequest.Update(version, sections)) -> Some(id, version, sections)
            | _ -> None)

    let refuse id reason state =
        receive
            (ServerFrame.Problem
                {
                    owner = ProblemOwner.Request id
                    code = ProblemCode.Refused
                    text = reason
                })
            state

    let private bindButton node bindings _ =
        UiDefaults.bind
            (fun () -> node)
            ignore
            (fun () -> UiInteractionState.Empty)
            UiViewState.Empty
            ignore
            node
            bindings

    let press = pressControl bindButton
    let tryPressFocused = tryPressOnPath bindButton

    let select key (state: ClientSnapshot) =
        apply (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.SelectRow key)) state

    let settingsSelection (panel: ClientPanel) =
        match panel.state with
        | PanelPage.Settings local -> local.selected
        | _ -> failtest "Expected Settings panel"

    let choiceSelection (panel: ClientPanel) =
        match panel.state with
        | PanelPage.ChoicePicker local -> local.selected
        | _ -> failtest "Expected ChoicePicker panel"

    let detailSelection (panel: ClientPanel) =
        match panel.state with
        | PanelPage.SettingsDetail local -> local.selected
        | _ -> failtest "Expected SettingsDetail panel"

    let list state =
        let _, tree = frame 110 40 ignore state

        match (find listKey tree).Element.Node with
        | ListBox spec -> spec
        | _ -> failtest "Expected settings list"

module Panel =
    let root = QueryResponseFixtures.snapshot "root"

    let initial () =
        projectState root.session |> receiveSession root

    let openPanel kind = apply (ClientAction.OpenPanel kind)

    let main (kind: PanelKind) = kind.key + ":list"

    let panelKey local (state: ClientSnapshot) = state.panel.Value.ControlKey local

    let panelMessage message (state: ClientSnapshot) =
        ClientAction.PanelMessage(state.panel.Value.scope, message)

    let panelGesture actions (state: ClientSnapshot) =
        ClientAction.PanelGesture(state.panel.Value.scope, actions)

    let panelState value state =
        state
        |> settlePanelRequests
        |> PanelRouter.update (fun panel -> { panel with state = value })

    let renderWithPalette palette width height dispatch (state: ClientSnapshot) =
        renderClient palette width height dispatch state.interaction.avatar.IsSome state

    let render = renderWithPalette defaultPalette

    let frame width height dispatch (state: ClientSnapshot) =
        drawClient defaultPalette width height dispatch state.interaction.avatar.IsSome state
        |> screen

    let private bindButton _ (bindings: Bindings) activate =
        bindings.Bind(KeyPress.Of Key.Enter, activate, BindingRole.Activate)

    let press = pressControl bindButton
    let tryPressFocused = tryPressOnPath bindButton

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
            FocusControlStub.create
                (fun () -> updateInteraction (UiFocus.move 1 targets))
                (fun () -> updateInteraction (UiFocus.move -1 targets))
                (fun delta -> updateInteraction (UiFocus.moveVertical delta targets))
                (fun delta -> updateInteraction (UiFocus.moveHorizontal delta targets))
                (fun key -> updateInteraction (fun terminal -> { terminal with FocusedKey = key }))

        let chord = KeyChord.tryParse key |> Option.get

        UiLayout.path current.interaction.terminal.FocusedKey tree
        |> Option.defaultWith (fun () -> failtest "Focused control is absent")
        |> List.rev
        |> List.tryPick (fun node ->
            let bindings = Bindings(focus, node.Bounds)

            UiDefaults.bind
                (fun () -> tree)
                ignore
                (fun () -> current.interaction.terminal)
                current.interaction.terminal.View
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

        let bindings = Bindings(FocusControlStub.noop, bounds)

        let interaction =
            { state.interaction.terminal with
                View = UiPrepare.update state.interaction.terminal.View tree
            }

        UiDefaults.bind (fun () -> tree) ignore (fun () -> interaction) interaction.View ignore node bindings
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

    let child =
        { QueryResponseFixtures.snapshot "child" with
            parent = Some "root"
            root = "root"
        }

    let sessions () =
        let rows =
            [ root; child ]
            |> List.map (fun snapshot ->
                {
                    snapshot = SessionSummary.ofDetail snapshot
                    activity = ""
                    priority = 2L
                    last_activity = 1L
                })

        let state = initial () |> openPanel PanelKind.Hub
        let index = (state.sessions, rows) ||> List.fold (fun index row -> index.list row)

        { state with sessions = index }
        |> panelState (
            PanelPage.Hub(
                HubModel.accept SessionsQuery.empty (SessionPage.create rows (Some "older")) index HubModel.Empty
            )
        )

    let tools () =
        initial ()
        |> openPanel PanelKind.Tools
        |> settlePanelRequests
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
            updated_at = 0L
            latest_seq = 0L
            members = [ worker ]
        }

    let groupsWith snapshots =
        let state, effects = initial () |> act (ClientAction.OpenHubGroups)

        let id =
            effects
            |> List.pick (function
                | ClientEffect.Send(Request.Group(id, GroupRequest.List(None, None))) -> Some id
                | _ -> None)

        note
            (ServerFrame.Reply(id, HostReply.Group(GroupReply.Listed(List.map GroupSummary.ofSnapshot snapshots, None))))
            state

    let groups () = groupsWith [ group ]

    let manage () =
        groups ()
        |> apply (ClientAction.Group(GroupAction.Open "group"))
        |> ClientRequests.registerSubscription (Request.Group("runtime", GroupRequest.Subscribe(Some "group")))
        |> note (ServerFrame.Reply("runtime", HostReply.Group(GroupReply.Subscribed(Some group))))
        |> settlePanelRequests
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

        handle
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

    let question () =
        let q =
            {
                id = "approval"
                kind = QuestionKind.Approval
                text = "Allow the operation?"
                options = [ "Approve once"; "Always allow"; "Deny" ]
            }

        initial ()
        |> receiveSession
            { root with
                question = Some q
                state = SessionRunState.Waiting
            }

    let rewind () =
        initial ()
        |> openPanel PanelKind.Rewind
        |> ClientConversations.change "root" (fun view ->
            let item =
                { ClientConversations.item
                      "input:prompt"
                      ItemKind.User
                      "You"
                      "Original prompt"
                      (ClientItemSource.Record 1L)
                      ItemState.Included with
                    record = Some(RecordId.create "prompt")
                    body = ClientItemBody.User(Some true)
                }

            { view with
                cursor = Some "older"
                timeline = ConversationTimeline.put item view.timeline
            })
