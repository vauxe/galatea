module internal Galatea.App.ClientConfigTestFixture

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.ClientTransitionFixture
open Galatea.TestSupport
open Galatea.App.TerminalInteractionTests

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

    ClientConversations.change "draft" (fun _ -> ClientConversations.fresh "/project") state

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

let config () =
    initial ()
    |> apply (ClientAction.OpenPanel PanelKind.Settings)
    |> settlePanelRequests

let withSession (snapshot: SessionDetail) =
    { ClientState.create "/project" snapshot.session with
        conversationDefaults = Some settings
    }
    |> receive (ServerFrame.Event(HostEvent.Session snapshot))
    |> fst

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

let drawFrame palette width height dispatch state =
    ClientViewTestFixture.drawClient palette width height dispatch false state

let frame width height dispatch state =
    drawFrame (TerminalTheme.createForBackground None) width height dispatch state
    |> ClientViewTestFixture.screen

let find = ClientPanelScreenTestFixture.find

let rec nodes (node: Arranged) =
    seq {
        yield node

        for child in node.Children do
            yield! nodes child
    }

let private bindButton node bindings _ =
    UiDefaults.bind (fun () -> node) ignore (fun () -> UiInteractionState.Empty) UiViewState.Empty ignore node bindings

/// Unwraps scope-gated panel gestures into the actions they dispatch.
let actionsOnly action =
    match action with
    | ClientAction.PanelGesture(_, actions) -> actions
    | action -> [ action ]

let press = ClientPanelScreenTestFixture.press bindButton
let tryPressFocused = ClientPanelScreenTestFixture.tryPressFocused bindButton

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
