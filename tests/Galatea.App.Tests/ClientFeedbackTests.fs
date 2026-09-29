module Galatea.App.ClientFeedbackTests

open Expecto
open Galatea.Protocol
open Galatea.Tui

let private act action state =
    ClientState.update (ClientEvent.Act action) state |> fst

let private event notification state =
    ClientState.update (ClientEvent.Received notification) state |> fst

let private query text state =
    let action =
        ClientState.query "workspace" "search" [ "query", ClientJson.value text ] state

    let state, effects = ClientState.update (ClientEvent.Act action) state

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send request -> Some(Request.id request)
            | _ -> None)

    state, id

let tests =
    testList
        "client feedback"
        [ testList
              "unit"
              [ testCase "copy completion cannot erase disconnect and dismissed details stay inspectable"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"

                    let offline =
                        ClientState.update (ClientEvent.Disconnected "wire lost") initial |> fst

                    let copied = act (ClientAction.Progress "Copied.") offline
                    Expect.equal copied.notice offline.notice "unresolved failure wins over success"
                    Expect.stringContains (ClientState.noticeDetails copied) "wire lost" "failure remains reachable"
                    let dismissed = act ClientAction.DismissNotice copied
                    Expect.isNone dismissed.notice "dismissal hides announcement"
                    Expect.stringContains (ClientState.noticeDetails dismissed) "wire lost" "dismissal retains source"
                    let reconnected = ClientState.update ClientEvent.Reconnected dismissed |> fst

                    Expect.isFalse
                        (reconnected.feedback.conditions.ContainsKey "connection")
                        "reconnect resolves condition"

                testCase "obsolete query failures and successes cannot replace a newer failure"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let first, firstId = query "alpha" initial
                    let second, secondId = query "beta" first

                    let failed =
                        event
                            (Notification.Problem
                                { id = Some secondId
                                  text = "beta refused" })
                            second

                    let late =
                        event
                            (Notification.Problem
                                { id = Some firstId
                                  text = "alpha refused" })
                            failed

                    Expect.equal late.notice (Some "beta refused") "old failure cannot replace newer failure"
                    let third, thirdId = query "gamma" late

                    let stillFailed =
                        event (Notification.Query("workspace", firstId, ClientJson.objectValue [])) third

                    Expect.equal stillFailed.notice (Some "beta refused") "old success cannot resolve newer condition"

                    let resolved =
                        event (Notification.Query("workspace", thirdId, ClientJson.objectValue [])) stillFailed

                    Expect.isEmpty resolved.feedback.conditions "successful current retry resolves owned condition"
                    Expect.isEmpty resolved.feedback.operations "completed operations do not accumulate"

                testCase "feedback prioritizes selected Session while retaining other conditions"
                <| fun _ ->
                    let first =
                        ClientState.create "/project" "first"
                        |> act (ClientAction.Notice "first blocked")

                    let second =
                        first
                        |> act (ClientAction.NewSession "second")
                        |> act (ClientAction.Notice "second blocked")

                    Expect.equal second.notice (Some "second blocked") "selected Session takes priority"
                    let returned = second |> act (ClientAction.SelectSession "first")
                    Expect.equal returned.notice (Some "first blocked") "changing context restores owned failure"

                    Expect.stringContains
                        (ClientState.noticeDetails returned)
                        "second blocked"
                        "other errors remain reachable"

                    let dismissed = returned |> act ClientAction.DismissNotice
                    Expect.equal dismissed.notice (Some "second blocked") "next unresolved condition is announced"

                testCase "current action failure precedes old selected-Session feedback"
                <| fun _ ->
                    let initial =
                        ClientState.create "/project" "main"
                        |> act (ClientAction.Notice "old local issue")

                    let requested, id = query "alpha" initial

                    let failed =
                        event
                            (Notification.Problem
                                { id = Some id
                                  text = "current query refused" })
                            requested

                    Expect.equal failed.notice (Some "current query refused") "blocking current action has priority"

                    Expect.stringContains
                        (ClientState.noticeDetails failed)
                        "old local issue"
                        "other condition remains inspectable"

                testCase "disconnect retires tracking for queries removed from pending state"
                <| fun _ ->
                    let requested, _ = query "alpha" (ClientState.create "/project" "main")
                    Expect.isNonEmpty requested.feedback.operations "active query is tracked"

                    let offline =
                        ClientState.update (ClientEvent.Disconnected "wire lost") requested |> fst

                    Expect.isEmpty offline.pending "query no longer awaits a reply"
                    Expect.isEmpty offline.feedback.operations "retired operations cannot accumulate"

                testCase "repeated condition does not reannounce until a new operation"
                <| fun _ ->
                    let first =
                        ClientFeedback.empty
                        |> ClientFeedback.report "source" "op1" (Some "main") "blocked"

                    let first, _ = ClientFeedback.select "main" first
                    let dismissed = ClientFeedback.dismiss first

                    let repeat =
                        ClientFeedback.report "source" "op1" (Some "main") "still blocked" dismissed

                    let _, notice = ClientFeedback.select "main" repeat
                    Expect.isNone notice "same condition remains dismissed"
                    let next = ClientFeedback.report "source" "op2" (Some "main") "blocked again" repeat
                    let _, notice = ClientFeedback.select "main" next
                    Expect.equal notice (Some "blocked again") "new operation may announce a failure"

                testCase "preference results correlate to latest save without rolling back local appearance"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"

                    let dark =
                        { ClientPreferences.defaults with
                            appearance = HighContrastDark }

                    let light =
                        { dark with
                            appearance = HighContrastLight }

                    let first = initial |> act (ClientAction.ChangePreferences(dark, true))
                    let firstId = first.interaction.preferencesPending.Value
                    let second = first |> act (ClientAction.ChangePreferences(light, true))
                    let secondId = second.interaction.preferencesPending.Value

                    let late =
                        ClientState.update (ClientEvent.PreferencesSaved(firstId, Error "old error")) second
                        |> fst

                    Expect.equal
                        late.interaction.preferencesPending
                        (Some secondId)
                        "old result cannot end current pending save"

                    Expect.isEmpty late.feedback.conditions "obsolete save failure is not announced"

                    let failed =
                        ClientState.update (ClientEvent.PreferencesSaved(secondId, Error "disk full")) late
                        |> fst

                    Expect.equal
                        failed.interaction.preferences.appearance
                        HighContrastLight
                        "local appearance stays applied"

                    Expect.stringContains
                        failed.interaction.preferencesNotice.Value
                        "save failed"
                        "persistence failure is explicit"

                    let retry = failed |> act (ClientAction.ChangePreferences(light, true))

                    let doneState =
                        ClientState.update
                            (ClientEvent.PreferencesSaved(retry.interaction.preferencesPending.Value, Ok()))
                            retry
                        |> fst

                    Expect.isEmpty doneState.feedback.conditions "current successful save resolves error"
                    Expect.isNone doneState.interaction.preferencesPending "save completion retires pending state" ] ]
