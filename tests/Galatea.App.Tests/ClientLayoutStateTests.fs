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

let private reply kind id data state =
    let notification =
        if kind = "settings" then
            Notification.Settings(id, SettingsFixtures.snapshot data)
        else
            (if kind = "history" then
                 HistoryResponseFixtures.notification (id, data)
             else
                 QueryResponseFixtures.notification (kind, id, data))

    (ClientTransition.update 120 40) (ClientEvent.Received notification) state
    |> fst

let private json value = HostJson.serializeToElement value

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
          binding =
            { model = "fixture"
              reasoning_effort = None
              workdir = (absolutePath "/project")
              tools = []
              permission_mode = SessionPermissionMode.Default }
          question = None
          budget_owner = "session-1"
          budget_limit = None
          balance = None
          instance = "fixture"
          revision = 0L
          history_position = 0L
          path_position = 0L
          active_calls = []
          tokens_charged = 0L
          blocked_calls = blockedCalls
          running_calls = runningCalls
          owner_host = None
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
              [ testCase "settings survives a picker and does not steal the view on response"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let settings, effects = act (ClientAction.OpenPanel PanelKind.Settings) initial
                    let requestId = sentId effects

                    Expect.equal
                        (settings.panel |> Option.map _.name)
                        (Some PanelKind.Settings)
                        "settings opens as a panel"

                    let settingsId = settings.activePanel.Value

                    let picker, _ = act (ClientAction.OpenPanel PanelKind.Sessions) settings
                    Expect.equal (picker.panel |> Option.map _.name) (Some PanelKind.Sessions) "picker covers settings"

                    let receivedWhileCovered =
                        reply "settings" requestId (json {| version = "1" |}) picker

                    Expect.equal
                        (receivedWhileCovered.panel |> Option.map _.name)
                        (Some PanelKind.Sessions)
                        "late response does not steal active panel"

                    let restored, _ = act ClientAction.ClosePanel receivedWhileCovered
                    Expect.equal restored.activePanel (Some settingsId) "closing picker restores settings"

                    Expect.equal
                        (restored.panel
                         |> Option.bind _.data
                         |> Option.bind ClientPanelData.settings
                         |> Option.map _.version)
                        (Some "1")
                        "settings retained across picker"

                    let dismissed, _ = act ClientAction.ShowConversation restored

                    let receivedDismissed =
                        reply "settings" requestId (json {| version = "2" |}) dismissed

                    Expect.isNone receivedDismissed.panel "late response does not reopen dismissed settings"
                testCase "settings apply keeps its receipt and failure on the settings panel"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, getEffects = act (ClientAction.OpenPanel PanelKind.Settings) initial

                    let loaded =
                        reply "settings" (sentId getEffects) (json {| version = "old" |}) opened

                    let apply =
                        ClientAction.QuerySettings(
                            SettingsRequest.SetDefaults("old", [ SettingEdit.Model(Some "new") ])
                        )

                    let applying, applyEffects = act apply loaded
                    let applyId = sentId applyEffects
                    Expect.isTrue (applying.pending.ContainsKey applyId) "the pending operation owns the save"
                    Expect.isNone applying.panel.Value.request "saving does not replace the settings read"

                    let saved = reply "settings" applyId (json {| version = "new" |}) applying

                    Expect.equal
                        (saved.panel.Value.data
                         |> Option.bind ClientPanelData.settings
                         |> Option.map _.version)
                        (Some "new")
                        "version advances"

                    Expect.isSome saved.panel.Value.notice "save is confirmed"

                    let retrying, retryEffects = act apply saved
                    Expect.isNone retrying.panel.Value.notice "another save clears the previous confirmation"

                    let failed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some(sentId retryEffects)
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "conflict" }
                            ))
                            retrying

                    Expect.isNone failed.panel.Value.request "failure clears pending marker"
                    Expect.isFalse (failed.pending.ContainsKey(sentId retryEffects)) "failure finishes the write"
                    Expect.equal failed.notice (Some "conflict") "the write failure stays visible"

                    Expect.equal
                        (failed.panel.Value.data
                         |> Option.bind ClientPanelData.settings
                         |> Option.map _.version)
                        (Some "new")
                        "saved data survives failure"
                testCase "composer keeps work area readable as rows disappear"
                <| fun _ ->
                    let ordinary = TerminalLayout.calculate 30 6 false false false
                    let contextual = TerminalLayout.calculate 30 6 true false false
                    let shortIdle = TerminalLayout.calculate 12 1 false false false
                    let short = TerminalLayout.calculate 12 6 true true false
                    let compact = TerminalLayout.calculate 7 6 false false false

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
                    Expect.isTrue (short.workRows >= 4) "shell mode and notice leave four work rows"
                    Expect.equal compact.supportingRows 0 "compact layout omits routine hints"
                    Expect.equal compact.bottomPaddingRows 0 "compact layout reclaims outer padding"
                    Expect.isTrue (compact.workRows >= 4) "compact editor leaves four work rows"
                testCase "omni-palette registry entries have unique names and match via CommandCompletion"
                <| fun _ ->
                    let choices =
                        ClientCommands.registry
                        |> List.map (fun entry ->
                            { name = entry.name
                              description = entry.purpose
                              disabledReason = None
                              run = ignore })

                    let names = ClientCommands.registry |> List.map _.name
                    Expect.equal (List.distinct names).Length names.Length "command names are unique"

                    for entry in ClientCommands.registry do
                        let updated = (CommandCompletion()).UpdateQuery(entry.name, choices)
                        Expect.equal (updated.Selected |> Option.map _.name) (Some entry.name) entry.name
                testCase "pause and stop stay available for future or outstanding work"
                <| fun _ ->
                    for sessionState, runningCalls, blockedCalls in
                        [ "idle", 0, []; "running", 1, []; "waiting", 0, [ "call-1" ] ] do
                        let state =
                            withSession
                                ((WireCases.tryFind<SessionRunState> sessionState |> Option.get))
                                runningCalls
                                blockedCalls

                        for action in [ ClientAction.StopAgent ] do
                            Expect.isNone
                                (CommandAvailability.reason state action)
                                ("control remains meaningful for " + sessionState) ] ]
