module internal Galatea.App.ClientQuickSetupTestFixture

open System
open System.Collections.Generic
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
    | Error error -> failtestf "%A" error

let update event state = ClientTransition.update 0L event state
let act action state = update (ClientEvent.Act action) state
let apply action state = act action state |> fst

let initial () =
    { ClientState.create "/project" "draft" with
        conversationDefaults = Some SettingsFixtures.unconfigured }

let openSetupWith settings state =
    let state, effects = state |> act (ClientAction.OpenPanel PanelKind.QuickSetup)

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send(Request.Settings(id, _)) -> Some id
            | _ -> None)

    update (ClientEvent.Received(Notification.Settings(id, settings))) state |> fst

let openSetup () =
    openSetupWith SettingsFixtures.unconfigured (initial ())

let savedSetup =
    { SettingsFixtures.defaults with
        config =
            (Config.parse
                """{"providers":{"anthropic":{"kind":"anthropic","key_env":"CUSTOM_KEY"}},"model":{"provider":"anthropic","model":"claude-opus-5-5"}}"""
             |> ok)
                .document
        saved =
            Some
                { SettingsFixtures.defaults.saved.Value with
                    provider = "anthropic"
                    kind = ProviderKind.Anthropic
                    model = "claude-opus-5-5"
                    key_env = Some "CUSTOM_KEY" }
        provider_readiness =
            Map.ofList
                [ "anthropic",
                  { credential_present = false
                    status = "! CUSTOM_KEY not set · authentication not checked" } ] }

let saveSetup state =
    let pending, effects = act ClientAction.SaveQuickSetup state

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send(Request.Settings(id, _)) -> Some id
            | _ -> None)

    update (ClientEvent.Received(Notification.Settings(id, savedSetup))) pending

let palette = TerminalTheme.createForBackground None

let frame width height dispatch state =
    let bounds =
        { X = 0
          Y = 0
          Width = width
          Height = height }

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

    let arranged =
        UiLayout.arrange state.interaction.terminal.View state.interaction.terminal.FocusedKey element bounds bounds

    let buffer = CellBuffer(width, height)

    UiDraw.draw
        (TerminalTheme.theme palette)
        (UiPrepare.update state.interaction.terminal.View arranged)
        state.interaction.terminal.FocusedKey
        (HashSet<Arranged>(HashIdentity.Reference))
        ValueNone
        Style.Default
        buffer
        arranged
    |> ignore

    ([ for row in 0 .. height - 1 -> buffer.RowText row ] |> String.concat "\n"), arranged

let find key tree =
    UiLayout.tryFind (fun node -> Galatea.App.TerminalInteractionTests.matchesMetric key node.Element.Key) tree
    |> Option.defaultWith (fun () -> failtestf "Missing %s" key)

let text text state =
    apply (ClientAction.SetEditor(ClientState.composerKey state, TextEditor text)) state

let edit field value state =
    apply (ClientAction.UpdatePanel(PanelAction.SetField(FormField.Default field, TextEditor value))) state

let configured (node: Arranged) =
    let focus =
        { new IFocusControl with
            member _.FocusNext() = ()
            member _.FocusPrevious() = ()
            member _.FocusVertical _ = ()
            member _.FocusHorizontal _ = ()
            member _.Focus _ = () }

    let bindings = Bindings(focus, node.Bounds)
    node.Element.Configure |> List.iter (fun configure -> configure bindings)
    bindings
