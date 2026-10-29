module Galatea.App.ClientLayoutStateTests

open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Tui

let private act action state =
    (ClientTransition.update 120 40) (ClientEvent.Act action) state

let private sentId effects =
    effects
    |> List.pick (function
        | ClientEffect.Send request -> Some(Request.id request)
        | _ -> None)

let private workspace operation path state =
    WorkspaceResponseFixtures.query operation [ "path", JsonFixture.value path ] state

let private reply kind id data state =
    let notification =
        if kind = "settings" then
            Notification.Settings(id, SettingsFixtures.snapshot data)
        elif kind = "workspace" then
            WorkspaceResponseFixtures.forRequest id (state.pending.TryFind id |> Option.map _.request) data
        else
            (if kind = "history" then
                 HistoryResponseFixtures.notification (id, data)
             else
                 QueryResponseFixtures.notification (kind, id, data))

    (ClientTransition.update 120 40) (ClientEvent.Received notification) state
    |> fst

let private json value = JsonSerializer.SerializeToElement value

let private previewData path (text: string) =
    let length = int64 (System.Text.Encoding.UTF8.GetByteCount text)

    json
        {| path = absolutePath ("/project/" + path)
           text = text
           source_version = "v1"
           media_type = "text/plain"
           range_start = 0L
           range_end = length
           file_byte_length = length
           complete = true |}

let private withSession sessionState runningCalls blockedCalls =
    let initial = ClientState.create (absolutePath "/project") "first"

    let session =
        { session = "session-1"
          selector = "first"
          title = None
          preview = ""
          parent = None
          state = sessionState
          goal = None
          binding =
            { model = "fixture"
              reasoning_effort = None
              workdir = (absolutePath "/project")
              tools = []
              read_scope = []
              write_scope = [] }
          question = None
          budget_owner = "session-1"
          budget_limit = None
          balance = None
          instance = "fixture"
          revision = 0L
          history_position = 0L
          active_calls = []
          tokens_charged = 0L
          blocked_calls = blockedCalls
          running_calls = runningCalls
          context =
            { estimated_tokens = None
              window_tokens = 1000L } }

    { initial with
        connected = true
        sessions = Map.ofList [ session.session, session ]
        conversations =
            initial.conversations.Add(
                "first",
                { initial.conversations["first"] with
                    session = Some session.session }
            ) }

let tests =
    testList
        "client layout state"
        [ testList
              "unit"
              [ testCase "picker dismissal preserves a reader and ignores its late reply"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"

                    let requested, effects =
                        act (workspace WorkspaceOperation.Preview "src/One.fs" initial) initial

                    let firstId = sentId effects

                    Expect.isNone requested.panel "the file picker closes when selection starts"
                    Expect.isTrue (ClientState.conversation requested).readerVisible "reader becomes active"
                    Expect.equal (ClientState.conversation requested).reader.Value.path "src/One.fs" "path retained"

                    let picker, _ = act (ClientAction.OpenPanel PanelKind.Sessions) requested
                    let dismissed, _ = act ClientAction.ClosePanel picker

                    let data = previewData "src/One.fs" "module One"

                    let received = reply "workspace" firstId data dismissed

                    Expect.isNone received.panel "late reply does not reopen a picker"

                    Expect.equal
                        ((ClientState.conversation received).reader.Value.data
                         |> Option.bind ClientPanelData.workspaceText
                         |> Option.bind _.text)
                        (Some "module One")
                        "reply updates retained reader"

                    let closed, _ = act ClientAction.CloseReader received
                    let restored, _ = act ClientAction.OpenWorkspace closed
                    Expect.isTrue (ClientState.conversation restored).readerVisible "Workspace restores last reader"
                    Expect.isNone restored.panel "restoration needs no picker"
                testCase "responses stay with the originating Session and request"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"

                    let first, firstEffects =
                        act (workspace WorkspaceOperation.Preview "src/One.fs" initial) initial

                    let firstId = sentId firstEffects
                    let second, _ = act (ClientAction.NewSession "second") first

                    let second, secondEffects =
                        act (workspace WorkspaceOperation.Preview "src/Two.fs" second) second

                    let secondId = sentId secondEffects

                    let stale = reply "workspace" firstId (previewData "src/One.fs" "one") second

                    Expect.equal stale.selected "second" "late response does not switch Session"

                    Expect.equal
                        (ClientState.conversation stale).reader.Value.path
                        "src/Two.fs"
                        "second reader retained"

                    Expect.isNone (ClientState.conversation stale).reader.Value.data "second reader unchanged"

                    let secondReply = reply "workspace" secondId (previewData "src/Two.fs" "two") stale

                    let returned, _ = act (ClientAction.SelectSession "first") secondReply

                    Expect.equal
                        ((ClientState.conversation returned).reader.Value.data
                         |> Option.bind ClientPanelData.workspaceText
                         |> Option.bind _.text)
                        (Some "one")
                        "first reader retained per Session"
                testCase "an old picker reply cannot overwrite a newly opened picker"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, oldEffects = act (ClientAction.OpenPanel PanelKind.Files) initial
                    let oldId = sentId oldEffects
                    let dismissed, _ = act ClientAction.ClosePanel opened
                    let reopened, newEffects = act (ClientAction.OpenPanel PanelKind.Files) dismissed
                    let newId = sentId newEffects
                    let late = reply "workspace" oldId (json {| path = "stale" |}) reopened

                    Expect.equal late.panel.Value.request (Some newId) "new request remains pending"
                    Expect.isNone late.panel.Value.data "old result does not replace new picker"
                testCase "an obsolete reader failure does not cover the current reader"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"

                    let first, firstEffects =
                        act (workspace WorkspaceOperation.Preview "src/One.fs" initial) initial

                    let second, secondEffects =
                        act (workspace WorkspaceOperation.Preview "src/Two.fs" first) first

                    let failed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some(sentId firstEffects)
                                      session = None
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
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, _ = act (ClientAction.OpenPanel PanelKind.Reference) initial

                    let preview, effects =
                        act (workspace WorkspaceOperation.Preview "src/One.fs" opened) opened

                    let id = sentId effects

                    Expect.equal preview.panel.Value.name PanelKind.Reference "attachment picker remains open"
                    Expect.equal preview.panel.Value.request (Some id) "picker owns request"

                    Expect.isNone
                        (ClientState.conversation preview).reader
                        "attachment preview is not the Workspace reader"

                    let received = reply "workspace" id (previewData "src/One.fs" "module One") preview

                    Expect.equal
                        (received.panel.Value.data
                         |> Option.bind ClientPanelData.workspaceText
                         |> Option.bind _.text)
                        (Some "module One")
                        "picker owns reply"
                testCase "settings survives a picker and does not steal the view on response"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let settings, effects = act ClientAction.OpenSettings initial
                    let requestId = sentId effects
                    Expect.equal settings.workView ClientWorkView.Settings "settings owns work area"
                    Expect.isNone settings.panel "settings is not a picker"

                    let picker, _ = act (ClientAction.OpenPanel PanelKind.Sessions) settings
                    let dismissed, _ = act ClientAction.ClosePanel picker
                    let conversation, _ = act ClientAction.ShowConversation dismissed
                    let received = reply "settings" requestId (json {| version = "1" |}) conversation

                    Expect.equal received.workView ClientWorkView.Conversation "late response leaves active view"
                    Expect.isNone received.panel "late response leaves picker closed"

                    Expect.equal
                        (received.settings.data
                         |> Option.bind ClientPanelData.settings
                         |> Option.map _.version)
                        (Some "1")
                        "settings retained"
                testCase "settings apply keeps its receipt and failure on the settings view"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, getEffects = act ClientAction.OpenSettings initial

                    let loaded =
                        reply "settings" (sentId getEffects) (json {| version = "old" |}) opened

                    let apply =
                        ClientAction.QuerySettings(
                            SettingsRequest.SetDefaults("old", [ SettingEdit.Model(Some "new") ])
                        )

                    let applying, applyEffects = act apply loaded
                    let applyId = sentId applyEffects
                    Expect.isTrue (applying.pending.ContainsKey applyId) "the pending operation owns the save"
                    Expect.isNone applying.settings.request "saving does not replace the settings read"

                    let saved = reply "settings" applyId (json {| version = "new" |}) applying

                    Expect.equal
                        (saved.settings.data
                         |> Option.bind ClientPanelData.settings
                         |> Option.map _.version)
                        (Some "new")
                        "version advances"

                    Expect.isSome saved.settings.notice "save is confirmed"

                    let retrying, retryEffects = act apply saved
                    Expect.isNone retrying.settings.notice "another save clears the previous confirmation"

                    let failed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some(sentId retryEffects)
                                      session = None
                                      text = "conflict" }
                            ))
                            retrying

                    Expect.isNone failed.settings.request "failure clears pending marker"
                    Expect.isFalse (failed.pending.ContainsKey(sentId retryEffects)) "failure finishes the write"
                    Expect.equal failed.notice (Some "conflict") "the write failure stays visible"

                    Expect.equal
                        (failed.settings.data
                         |> Option.bind ClientPanelData.settings
                         |> Option.map _.version)
                        (Some "new")
                        "saved data survives failure"
                testCase "capture completion updates its originating Session without changing selection"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"

                    let request =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Capture
                            [ "path", JsonFixture.value "src/One.fs" ]
                            initial

                    let first, effects = act request initial
                    let second, _ = act (ClientAction.NewSession "second") first

                    let received =
                        reply
                            "workspace"
                            (sentId effects)
                            (WorkspaceResponseFixtures.captureFile
                                "ref-1"
                                (absolutePath "/project/src/One.fs")
                                "source excerpt")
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
                        PanelKind.Reference
                        "reference reader is selected"

                    Expect.equal
                        ((ClientState.conversation inspected).reader.Value.data
                         |> Option.bind ClientPanelData.workspace
                         |> Option.bind (function
                             | WorkspaceReply.Capture capture -> capture.preview
                             | _ -> None))
                        (Some "source excerpt")
                        "captured preview is retained"
                testCase "reader changes arrangement at both cell thresholds"
                <| fun _ ->
                    let beside = TerminalLayout.calculate 109 19 1 false false false false
                    let tooShort = TerminalLayout.calculate 109 18 1 false false false false
                    let below = TerminalLayout.calculate 108 30 1 false false false false
                    let tooShortForStack = TerminalLayout.calculate 108 29 1 false false false false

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
                    let contextual = TerminalLayout.calculate 80 30 6 true false false false
                    let shortIdle = TerminalLayout.calculate 40 12 1 false false false false
                    let short = TerminalLayout.calculate 80 12 6 true true true false
                    let compact = TerminalLayout.calculate 80 7 6 false false false false

                    Expect.equal ordinary.composerRows 6 "ordinary editor stops at six rows"
                    Expect.equal ordinary.composerGapRows 1 "ordinary input has one row of padding on each side"
                    Expect.equal short.composerGapRows 1 "12-row layout retains padding on both sides"
                    Expect.equal compact.composerGapRows 0 "tiny windows prioritize readable work and input"
                    Expect.equal ordinary.supportingRows 1 "ordinary height reserves the stable footer row"
                    Expect.equal contextual.supportingRows 1 "a contextual footer reuses the reserved row"
                    Expect.equal shortIdle.supportingRows 1 "the 12-row idle footer keeps its geometry"
                    Expect.equal short.supportingRows 1 "12-row context keeps the footer row"
                    Expect.equal ordinary.bottomPaddingRows 1 "ordinary footer leaves one blank outer row"
                    Expect.equal shortIdle.bottomPaddingRows 1 "12-row footer keeps the outer blank row"
                    Expect.isTrue (short.workRows >= 4) "attachments and notice leave four work rows"
                    Expect.equal compact.supportingRows 0 "compact layout omits routine hints"
                    Expect.equal compact.bottomPaddingRows 0 "compact layout reclaims outer padding"
                    Expect.isTrue (compact.workRows >= 4) "compact editor leaves four work rows"
                testCase "slash commands and menu actions share the registry"
                <| fun _ ->
                    for entry in ClientCommands.registry do
                        match entry.slash with
                        | Some slash -> Expect.equal (ClientCommands.parse slash) (Some entry.action) slash
                        | None -> ()
                testCase "uncreated and ended Sessions explain unavailable controls"
                <| fun _ ->
                    let draft = ClientState.create (absolutePath "/project") "first"
                    let ended = withSession SessionRunState.Ended 0 []

                    for name in
                        [ PanelKind.Pause
                          PanelKind.Resume
                          PanelKind.Cancel
                          PanelKind.Close
                          PanelKind.Goal
                          PanelKind.Budget
                          PanelKind.Compact ] do
                        let action = ClientAction.OpenPanel name

                        Expect.equal
                            (CommandAvailability.reason draft action)
                            (Some "Send the first message to create this Session.")
                            (name.key + " needs a Session")

                        Expect.equal
                            (CommandAvailability.reason ended action)
                            (if name = PanelKind.Goal || name = PanelKind.Budget then
                                 None
                             else
                                 Some "This Session has ended.")
                            (name.key + " distinguishes inspection from mutation on an ended Session")
                testCase "resume requires a paused or blocked Session"
                <| fun _ ->
                    let resume = ClientAction.OpenPanel PanelKind.Resume

                    for sessionState in [ "idle"; "runnable"; "running" ] do
                        Expect.equal
                            (CommandAvailability.reason (withSession (SessionRunState.ofKey sessionState) 0 []) resume)
                            (Some "This Session is not paused.")
                            (sessionState + " has no pause to lift")

                    for sessionState in [ "paused"; "blocked" ] do
                        Expect.isNone
                            (CommandAvailability.reason
                                (withSession (SessionRunState.ofKey sessionState) 1 [ "call-1" ])
                                resume)
                            (sessionState + " may also carry a pause")
                testCase "pause and stop stay available for future or outstanding work"
                <| fun _ ->
                    for sessionState, runningCalls, blockedCalls in
                        [ "idle", 0, []; "paused", 1, []; "blocked", 0, [ "call-1" ] ] do
                        let state =
                            withSession (SessionRunState.ofKey sessionState) runningCalls blockedCalls

                        for name in [ PanelKind.Pause; PanelKind.Cancel ] do
                            Expect.isNone
                                (CommandAvailability.reason state (ClientAction.OpenPanel name))
                                (name.key + " remains meaningful for " + sessionState) ] ]
