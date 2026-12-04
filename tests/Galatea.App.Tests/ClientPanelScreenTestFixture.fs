module internal Galatea.App.ClientPanelScreenTestFixture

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
        conversationDefaults = Some SettingsFixtures.unconfigured
    }

let palette = TerminalTheme.createForBackground None

let frame width height dispatch state =
    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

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
            member _.Focus _ = ()
        }

    let bindings = Bindings(focus, node.Bounds)
    node.Element.Configure |> List.iter (fun configure -> configure bindings)
    bindings
