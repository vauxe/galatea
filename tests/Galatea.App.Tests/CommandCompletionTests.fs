module Galatea.App.CommandCompletionTests

open Expecto
open Galatea.Tui

let private choice name =
    {
        name = name
        description = name
        disabledReason = None
        action = name
    }

let private choices = [ choice "copy"; choice "compact"; choice "continue" ]

let private update query =
    CommandCompletion.updateQuery query choices

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "pointer rows follow the actual target and slash arguments across redraws"
                <| fun () ->
                    let key name action =
                        CommandResults.rowKey
                            {
                                name = name
                                description = ""
                                disabledReason = None
                                action = action
                            }

                    let restore = ClientAction.RestoreRecovered

                    Expect.notEqual
                        (key "Restore" (restore "1"))
                        (key "Restore" (restore "2"))
                        "same label, distinct drafts"

                    Expect.equal (key "Restore" (restore "1")) (key "Recovered" (restore "1")) "same draft"

                    for first, second in
                        [
                            ClientAction.AskSideQuestion "one", ClientAction.AskSideQuestion "two"
                            ClientAction.CompactContext None, ClientAction.CompactContext(Some "")
                            ClientAction.OpenThemePicker(Some "dark"), ClientAction.OpenThemePicker(Some "light")
                        ] do
                        Expect.notEqual (key "command" first) (key "command" second) "changed slash payload"

                testCase "querying matches choices by prefix, description, and subsequence"
                <| fun _ ->
                    let initial = CommandCompletion.empty |> update "co"

                    Expect.equal
                        (CommandCompletion.matches initial |> List.map _.name)
                        [ "compact"; "continue"; "copy" ]
                        "prefix matches rank in order"

                    let narrowed = initial |> update "cm"

                    Expect.equal
                        (CommandCompletion.selected narrowed |> Option.map _.name)
                        (Some "compact")
                        "subsequence matches choice characters"

                    let exact = initial |> update "copy"

                    Expect.equal
                        (CommandCompletion.selected exact |> Option.map _.name)
                        (Some "copy")
                        "exact match selects case-insensitively"

                    let slashQuery = initial |> update "/copy"

                    Expect.isEmpty (CommandCompletion.matches slashQuery) "leading slash is not stripped in omni search"

                testCase "moving and updating query preserves selected choice when choices reorder"
                <| fun _ ->
                    let moved = CommandCompletion.empty |> update "" |> CommandCompletion.move 1

                    Expect.equal
                        (CommandCompletion.selected moved |> Option.map _.name)
                        (Some "continue")
                        "moving shifts selection"

                    Expect.equal
                        (moved |> CommandCompletion.move -5 |> CommandCompletion.index)
                        2
                        "moving backwards wraps across the list"

                    let reordered =
                        moved
                        |> CommandCompletion.updateQuery "" [ choice "continue"; choice "copy"; choice "compact" ]

                    Expect.equal
                        (CommandCompletion.selected reordered |> Option.map _.name)
                        (Some "continue")
                        "empty re-query retains selected identity across reorder"

                    let removed =
                        reordered
                        |> CommandCompletion.updateQuery "" [ choice "copy"; choice "compact" ]

                    Expect.equal
                        (CommandCompletion.selected removed |> Option.map _.name)
                        (Some "compact")
                        "removing selected choice resets selection to top"
            ]
    ]


module private Presentation =

    open System
    open System.Collections.Generic
    open System.IO
    open Expecto
    open Galatea.App
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui

    open Galatea.App.ClientViewTestFixture

    let tests =
        testList
            "command discovery/unit"
            [
                testCase "removed cd command is absent from slash completion"
                <| fun () ->
                    let state = ready () |> typeText "/"

                    let names =
                        CommandRegistry.slash state
                        |> Option.get
                        |> CommandCompletion.matches
                        |> List.map _.name

                    Expect.isFalse (List.contains "cd" names) "cd is not suggested"

                    Expect.isFalse
                        (CommandRegistry.registry |> List.exists (fun command -> command.name = "cd"))
                        "cd is not registered"
                testCase "empty and tied searches rank alphabetically ignoring case"
                <| fun () ->
                    let choices =
                        [ "Zulu"; "beta"; "Alpha" ]
                        |> List.map (fun name ->
                            {
                                name = name
                                description = "shared"
                                disabledReason = None
                                action = name
                            })

                    for query in [ ""; "shared" ] do
                        Expect.equal
                            (CommandCompletion.filterChoices query choices |> List.map _.name)
                            [ "Alpha"; "beta"; "Zulu" ]
                            "equal scores use A-Z"
                testCase "slash hides unavailable commands but explicit names retain their refusal"
                <| fun () ->
                    let draft = ClientState.create "/project" "draft" |> typeText "/"

                    let matches state =
                        CommandRegistry.slash state |> Option.get |> CommandCompletion.matches

                    Expect.isFalse
                        (matches draft |> List.exists (fun choice -> choice.name = "stop"))
                        "no idle stop command in browsing"

                    let typed = typeText "/stop" draft
                    Expect.isSome ((matches typed).Head.disabledReason) "explicit search explains the prerequisite"

                    let refused, effects =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.ComposerEnter) typed

                    Expect.equal (ClientState.composerEditor refused).Text "/stop" "refusal preserves exact input"
                    Expect.isSome refused.notice "the refusal is visible"

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Message _) -> true
                             | _ -> false))
                        "it never becomes chat"
                testCase "slash never contains model session or recovery quick actions"
                <| fun () ->
                    let state = ready () |> typeText "/Model"

                    let matches = CommandRegistry.slash state |> Option.get |> CommandCompletion.matches

                    Expect.isTrue
                        (matches
                         |> List.forall (fun choice ->
                             CommandRegistry.registry
                             |> List.exists (fun command -> command.name = choice.name)))
                        "registry is the sole slash source"

                    Expect.isFalse
                        (matches
                         |> List.exists (fun choice -> choice.name.StartsWith("Model:", StringComparison.Ordinal)))
                        "model quick actions stay out"

                    let offline =
                        { ready () with
                            connection = ConnectionState.Disconnected
                        }
                        |> act ClientAction.ToggleOmniPalette

                    let omni =
                        OmniPalette.completion offline.interaction.omniPalette.Value offline
                        |> CommandCompletion.matches

                    Expect.equal omni.Head.action ClientAction.Reconnect "urgent recovery is pinned before A-Z browsing"
                testCase "bare btw prefills and a question submits directly"
                <| fun () ->
                    let prefilled = ready () |> typeText "/btw" |> act ClientAction.ComposerEnter

                    Expect.equal
                        (ClientState.composerEditor prefilled).Text
                        "/btw "
                        "bare selection reserves the argument"

                    Expect.isNone prefilled.panel "prefilling does not open a request"
                    let typed = typeText "/btw why this design?" prefilled

                    let sent, effects =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.ComposerEnter) typed

                    Expect.equal (ClientState.composerEditor sent).Text "" "sending clears only the accepted draft"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Btw(_, "s", "why this design?")) -> true
                             | _ -> false))
                        "typed argument is the exact side question"
                testCase "slash tray is borderless flush and at most eight rows"
                <| fun () ->
                    let state = ready () |> typeText "/"
                    let buffer, tree = render 120 40 false state
                    let tray = bounds "slash.tray" tree
                    let horizon = bounds "composer:horizon" tree
                    Expect.equal tray.X 0 "flush with the composer"
                    Expect.equal (tray.Y + tray.Height) horizon.Y "no floating gap"
                    Expect.equal tray.Height 8 "bounded browsing viewport"
                    Expect.isFalse ((buffer.RowText tray.Y).Contains "╭") "no boxed card"
                    Expect.stringContains (buffer.RowText tray.Y) "❯ /" "typographic slash cursor"
                testCase "explicit unavailable slash reasons are muted plain text"
                <| fun () ->
                    let buffer, tree =
                        ClientState.create "/project" "draft" |> typeText "/stop" |> render 100 24 false

                    let tray = bounds "slash.tray" tree
                    let row = buffer.RowText tray.Y
                    Expect.isFalse (row.Contains "Unavailable:") "no redundant prefix"
                    let x = row.IndexOf("Send a message", StringComparison.Ordinal)
                    Expect.isGreaterThanOrEqual x 0 "reason is visible"
                    Expect.equal buffer[x, tray.Y].Style.Foreground palette.Muted "inapplicability is quiet"
                testCase "omni remains centered modal with category badges and no slash prefixes"
                <| fun () ->
                    let state = ready () |> act ClientAction.ToggleOmniPalette
                    let buffer, tree = render 120 40 false state
                    let card = bounds OmniControl.Card.key tree
                    Expect.equal card.X ((120 - card.Width) / 2) "centered horizontally"
                    Expect.equal card.Y ((40 - card.Height) / 2) "centered vertically"

                    let screen =
                        [ for y in card.Y .. card.Y + card.Height - 1 -> buffer.RowText y ]
                        |> String.concat "\n"

                    Expect.stringContains screen "Command" "categories are present"
                    Expect.isFalse (screen.Contains "❯ /") "omni actions have no slash syntax"
                testCase "retry admission remains pinned ahead of ordinary omni actions"
                <| fun () ->
                    let state =
                        ready ()
                        |> typeText "hello"
                        |> act ClientAction.ComposerEnter
                        |> apply (ClientEvent.Disconnected "lost")

                    let state =
                        { state with
                            connection = ConnectionState.Connected
                        }
                        |> act ClientAction.OpenOmniPalette

                    let matches =
                        OmniPalette.completion state.interaction.omniPalette.Value state
                        |> CommandCompletion.matches

                    Expect.isTrue
                        (match matches.Head.action with
                         | ClientAction.RetryPending _ -> true
                         | _ -> false)
                        "unknown admission recovery precedes A-Z commands"
            ]


let tests = testList "command completion" (existingTests @ [ Presentation.tests ])
