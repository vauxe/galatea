module internal Galatea.App.ClientConfigTestFixture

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
open Galatea.App.TerminalInteractionTests

let update event state = ClientTransition.update 0L event state
let act action state = update (ClientEvent.Act action) state
let apply action state = act action state |> fst

let receive event state =
    update (ClientEvent.Received event) state

let field id = FormField.Detail id

let set key text =
    apply (ClientAction.UpdatePanel(PanelAction.SetFieldText(key, text)))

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

let initial () =
    let state =
        { ClientState.create "/project" "draft" with
            conversationDefaults = Some settings
        }

    ClientConversations.change "draft" (fun _ -> ClientState.draft state "/project") state

let config () =
    initial ()
    |> apply (ClientAction.OpenPanel PanelKind.Settings)
    |> PanelRouter.update (fun panel ->
        { ClientPanel.acceptSettings settings panel with
            request = None
        })

let withSession (snapshot: SessionDetail) =
    { ClientState.create "/project" snapshot.session with
        conversationDefaults = Some settings
    }
    |> receive (ServerFrame.Event(HostEvent.Session snapshot))
    |> fst

let session () =
    withSession (QueryResponseFixtures.snapshot "root")

let openPicker state =
    state
    |> apply ClientAction.OpenModelSettings
    |> PanelRouter.update (fun panel ->
        { ClientPanel.acceptSettings settings panel with
            request = None
        })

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

let drawFrame palette width height dispatch state =

    let element =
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
                renderAvatar = None
            }
            state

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

    buffer, tree

let frame width height dispatch state =
    let buffer, tree =
        drawFrame (TerminalTheme.createForBackground None) width height dispatch state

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
    | Button _ ->
        UiDefaults.bind
            (fun () -> node.Element)
            (fun () -> UiInteractionState.Empty)
            (fun () -> UiViewState.Empty)
            ignore
            node
            bindings
    | _ -> ()

    node.Element.Configure |> List.iter (fun configure -> configure bindings)
    bindings

let rec actionsOnly action =
    match action with
    | ClientAction.PanelGesture(_, actions) -> List.collect actionsOnly actions
    | ClientAction.PanelMessage(_, PanelMsg.Config(ListInput.Invoke message)) -> [ PanelCommands.config message ]
    | ClientAction.PanelMessage(_, PanelMsg.ConfigDetail(ListInput.Invoke message))
    | ClientAction.PanelMessage(_, PanelMsg.Profiles(ListInput.Invoke message)) -> [ ClientAction.Detail message ]
    | ClientAction.PanelMessage(_, PanelMsg.BackdropDim message) -> [ PanelCommands.backdropDim message ]
    | ClientAction.PanelMessage(_, PanelMsg.ModelPicker(ListInput.Invoke message)) ->
        [ PanelCommands.modelPicker message ]
    | ClientAction.PanelMessage(_, PanelMsg.Tools(ListInput.Invoke message)) -> [ PanelCommands.tools message ]
    | action -> [ action ]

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

let select key (state: ClientSnapshot) =
    apply (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.Config(ListInput.Select key))) state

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
