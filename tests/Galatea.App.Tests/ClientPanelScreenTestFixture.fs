module internal Galatea.App.ClientPanelScreenTestFixture

open System
open System.IO
open System.Text.Json.Nodes
open Expecto
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%O" error

let update event state = ClientTransition.update 0L event state
let act action state = update (ClientEvent.Act action) state
let apply action state = act action state |> fst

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

let text text state =
    apply (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text)) state

let edit field value state =
    apply (ClientAction.UpdatePanel(PanelAction.SetField(FormField.Default field, TextEditor value))) state

let configured = ClientViewTestFixture.configured
