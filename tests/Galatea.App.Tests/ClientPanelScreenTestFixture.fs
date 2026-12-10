module internal Galatea.App.ClientPanelScreenTestFixture

open System
open System.IO
open System.Text.Json.Nodes
open Expecto
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.ClientTransitionFixture

let initial () =
    { ClientState.create "/project" "draft" with
        conversationDefaults = Some SettingsFixtures.unconfigured
    }

let palette = TerminalTheme.createForBackground None

let frame width height dispatch state =
    ClientViewTestFixture.drawClient palette width height dispatch false state
    |> ClientViewTestFixture.screen

let find key tree =
    UiLayout.tryFind (fun node -> Galatea.App.TerminalInteractionTests.matchesMetric key node.Element.Key) tree
    |> Option.defaultWith (fun () -> failtestf "Missing %s" key)

let ignoreFocus =
    { new IFocusControl with
        member _.FocusNext() = ()
        member _.FocusPrevious() = ()
        member _.FocusVertical _ = ()
        member _.FocusHorizontal _ = ()
        member _.Focus _ = ()
    }

let private configure bindButton (node: Arranged) =
    let bindings = Bindings(ignoreFocus, node.Bounds)

    match node.Element.Node with
    | ListBox spec ->
        bindings.SelectedListIndex <- fun () -> Some spec.Selected
        bindings.Bind(KeyPress.Of Key.Enter, (fun () -> spec.OnActivate spec.Selected), BindingRole.Activate)
        bindings.Bind(KeyPress.Of Key.Up, ignore)
    | Button spec -> bindButton node bindings spec.Activate
    | _ -> ()

    node.Element.Configure |> List.iter (fun configure -> configure bindings)
    bindings

let press bindButton key node =
    let chord = KeyChord.tryParse key |> Option.get

    (configure bindButton node).TryFind chord
    |> Option.defaultWith (fun () -> failtestf "No binding for %s" key)
    |> fun run -> run ()

let tryPressFocused bindButton key focusedKey tree =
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

let text text state =
    apply (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text)) state

let configured = ClientViewTestFixture.configured
