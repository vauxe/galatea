module Galatea.App.ClientLayoutStateTests

open System.Text.Json
open Expecto
open Galatea.Protocol
open Galatea.Tui

let private act action state =
    ClientState.update (ClientEvent.Act action) state

let private sentId effects =
    effects
    |> List.pick (function
        | ClientEffect.Send request -> Some(Request.id request)
        | _ -> None)

let private workspace operation path state =
    ClientState.query "workspace" operation [ "path", ClientJson.value path ] state

let private reply kind id data state =
    ClientState.update (ClientEvent.Received(Notification.Query(kind, id, data))) state
    |> fst

let private json value = JsonSerializer.SerializeToElement value

let tests =
    testList
        "client layout state"
        [ testList
              "unit"
              [ testCase "picker dismissal preserves a reader and ignores its late reply"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let requested, effects = act (workspace "preview" "src/One.fs" initial) initial
                    let firstId = sentId effects

                    Expect.isNone requested.panel "the file picker closes when selection starts"
                    Expect.isTrue (ClientState.conversation requested).readerVisible "reader becomes active"
                    Expect.equal (ClientState.conversation requested).reader.Value.path "src/One.fs" "path retained"

                    let picker, _ = act (ClientAction.OpenPanel "sessions") requested
                    let dismissed, _ = act ClientAction.ClosePanel picker

                    let data =
                        json
                            {| path = "src/One.fs"
                               text = "module One" |}

                    let received = reply "workspace" firstId data dismissed

                    Expect.isNone received.panel "late reply does not reopen a picker"

                    Expect.equal
                        ((ClientState.conversation received).reader.Value.data
                         |> Option.map (ClientJson.text "text"))
                        (Some "module One")
                        "reply updates retained reader"

                    let closed, _ = act ClientAction.CloseReader received
                    let restored, _ = act ClientAction.OpenWorkspace closed
                    Expect.isTrue (ClientState.conversation restored).readerVisible "Workspace restores last reader"
                    Expect.isNone restored.panel "restoration needs no picker"
                testCase "responses stay with the originating Session and request"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let first, firstEffects = act (workspace "preview" "src/One.fs" initial) initial
                    let firstId = sentId firstEffects
                    let second, _ = act (ClientAction.NewSession "second") first
                    let second, secondEffects = act (workspace "preview" "src/Two.fs" second) second
                    let secondId = sentId secondEffects

                    let stale =
                        reply "workspace" firstId (json {| path = "src/One.fs"; text = "one" |}) second

                    Expect.equal stale.selected "second" "late response does not switch Session"

                    Expect.equal
                        (ClientState.conversation stale).reader.Value.path
                        "src/Two.fs"
                        "second reader retained"

                    Expect.isNone (ClientState.conversation stale).reader.Value.data "second reader unchanged"

                    let secondReply =
                        reply "workspace" secondId (json {| path = "src/Two.fs"; text = "two" |}) stale

                    let returned, _ = act (ClientAction.SelectSession "first") secondReply

                    Expect.equal
                        ((ClientState.conversation returned).reader.Value.data
                         |> Option.map (ClientJson.text "text"))
                        (Some "one")
                        "first reader retained per Session"
                testCase "an old picker reply cannot overwrite a newly opened picker"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let opened, oldEffects = act (ClientAction.OpenPanel "files") initial
                    let oldId = sentId oldEffects
                    let dismissed, _ = act ClientAction.ClosePanel opened
                    let reopened, newEffects = act (ClientAction.OpenPanel "files") dismissed
                    let newId = sentId newEffects
                    let late = reply "workspace" oldId (json {| path = "stale" |}) reopened

                    Expect.equal late.panel.Value.request (Some newId) "new request remains pending"
                    Expect.isNone late.panel.Value.data "old result does not replace new picker"
                testCase "an obsolete reader failure does not cover the current reader"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let first, firstEffects = act (workspace "preview" "src/One.fs" initial) initial
                    let second, secondEffects = act (workspace "preview" "src/Two.fs" first) first

                    let failed, _ =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some(sentId firstEffects)
                                      text = "old file is gone" }
                            ))
                            second

                    Expect.isNone failed.notice "obsolete error does not replace current notice"

                    Expect.equal
                        (ClientState.conversation failed).reader.Value.request
                        (Some(sentId secondEffects))
                        "current file stays pending"
                testCase "attachment preview stays in its reference picker"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let opened, _ = act (ClientAction.OpenPanel "reference") initial
                    let preview, effects = act (workspace "preview" "src/One.fs" opened) opened
                    let id = sentId effects

                    Expect.equal preview.panel.Value.name "reference" "attachment picker remains open"
                    Expect.equal preview.panel.Value.request (Some id) "picker owns request"

                    Expect.isNone
                        (ClientState.conversation preview).reader
                        "attachment preview is not the Workspace reader"

                    let received = reply "workspace" id (json {| text = "module One" |}) preview

                    Expect.equal
                        (received.panel.Value.data |> Option.map (ClientJson.text "text"))
                        (Some "module One")
                        "picker owns reply"
                testCase "settings survives a picker and does not steal the view on response"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let settings, effects = act ClientAction.OpenSettings initial
                    let requestId = sentId effects
                    Expect.equal settings.workView ClientWorkView.Settings "settings owns work area"
                    Expect.isNone settings.panel "settings is not a picker"

                    let picker, _ = act (ClientAction.OpenPanel "sessions") settings
                    let dismissed, _ = act ClientAction.ClosePanel picker
                    let conversation, _ = act ClientAction.ShowConversation dismissed
                    let received = reply "settings" requestId (json {| version = "1" |}) conversation

                    Expect.equal received.workView ClientWorkView.Conversation "late response leaves active view"
                    Expect.isNone received.panel "late response leaves picker closed"

                    Expect.equal
                        (received.settings.data |> Option.map (ClientJson.text "version"))
                        (Some "1")
                        "settings retained"
                testCase "settings apply keeps its receipt and failure on the settings view"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"
                    let opened, getEffects = act ClientAction.OpenSettings initial

                    let loaded =
                        reply "settings" (sentId getEffects) (json {| version = "old" |}) opened

                    let apply =
                        ClientState.query
                            "settings"
                            "set_default"
                            [ "field", ClientJson.value "model"; "value", ClientJson.value "new" ]
                            loaded

                    let applying, applyEffects = act apply loaded
                    let applyId = sentId applyEffects
                    Expect.equal applying.settings.request (Some applyId) "settings owns the save request"

                    let saved = reply "settings" applyId (json {| version = "new" |}) applying

                    Expect.equal
                        (saved.settings.data |> Option.map (ClientJson.text "version"))
                        (Some "new")
                        "version advances"

                    Expect.isSome saved.settings.notice "save is confirmed"

                    let retrying, retryEffects = act apply saved

                    let failed, _ =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some(sentId retryEffects)
                                      text = "conflict" }
                            ))
                            retrying

                    Expect.isNone failed.settings.request "failure clears pending marker"
                    Expect.equal failed.settings.notice (Some "conflict") "failure stays visible in settings"

                    Expect.equal
                        (failed.settings.data |> Option.map (ClientJson.text "version"))
                        (Some "new")
                        "saved data survives failure"
                testCase "capture completion updates its originating Session without changing selection"
                <| fun _ ->
                    let initial = ClientState.create "/project" "first"

                    let request =
                        ClientState.query "workspace" "capture" [ "path", ClientJson.value "src/One.fs" ] initial

                    let first, effects = act request initial
                    let second, _ = act (ClientAction.NewSession "second") first

                    let received =
                        reply
                            "workspace"
                            (sentId effects)
                            (json
                                {| token = "ref-1"
                                   path = "src/One.fs"
                                   preview = "source excerpt" |})
                            second

                    Expect.equal received.selected "second" "capture does not switch Session"
                    Expect.isEmpty (ClientState.conversation received).references "second draft is untouched"
                    Expect.equal received.conversations["first"].references.Length 1 "first draft receives reference"

                    let firstAgain, _ = act (ClientAction.SelectSession "first") received
                    let inspected, effects = act (ClientAction.InspectReference "ref-1") firstAgain
                    Expect.isEmpty effects "inspection uses the retained capture"
                    Expect.isNone inspected.panel "inspection opens the reader"

                    Expect.equal
                        (ClientState.conversation inspected).reader.Value.kind
                        "reference"
                        "reference reader is selected"

                    Expect.equal
                        ((ClientState.conversation inspected).reader.Value.data
                         |> Option.map (ClientJson.text "preview"))
                        (Some "source excerpt")
                        "captured preview is retained"
                testCase "reader changes arrangement at both cell thresholds"
                <| fun _ ->
                    let beside = TerminalLayout.calculate 109 17 1 false false false false
                    let tooShort = TerminalLayout.calculate 109 16 1 false false false false
                    let below = TerminalLayout.calculate 108 28 1 false false false false
                    let tooShortForStack = TerminalLayout.calculate 108 27 1 false false false false

                    Expect.equal
                        beside.reader
                        (ReaderLayout.Beside 48)
                        "109 columns and ten content rows fit side by side"

                    Expect.equal tooShort.reader ReaderLayout.Single "wide screen still needs ten content rows"
                    Expect.equal below.reader (ReaderLayout.Below 8) "stacked layout needs twenty-one content rows"
                    Expect.equal tooShortForStack.reader ReaderLayout.Single "short narrow screen uses one region"
                testCase "composer keeps work area readable as rows disappear"
                <| fun _ ->
                    let ordinary = TerminalLayout.calculate 80 30 6 false false false false
                    let short = TerminalLayout.calculate 80 12 6 true true true false
                    let compact = TerminalLayout.calculate 80 7 6 false false false false

                    Expect.equal ordinary.composerRows 6 "ordinary editor stops at six rows"
                    Expect.isTrue short.composerBorder "available rows still allow a border"
                    Expect.isTrue (short.workRows >= 4) "attachments and notice leave four work rows"
                    Expect.isFalse compact.composerBorder "compact layout removes decoration"
                    Expect.isTrue (compact.workRows >= 4) "compact editor leaves four work rows"
                testCase "slash commands and menu actions share the registry"
                <| fun _ ->
                    for entry in ClientCommands.registry do
                        match entry.slash with
                        | Some slash -> Expect.equal (ClientCommands.parse slash) (Some entry.action) slash
                        | None -> () ] ]
