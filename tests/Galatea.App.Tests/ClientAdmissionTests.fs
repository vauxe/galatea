module Galatea.App.ClientAdmissionTests

open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private apply action state =
    (ClientTransition.update 120 40) (ClientEvent.Act action) state

let private fill state =
    [ 1 .. ClientState.messageAdmissionLimit ]
    |> List.fold (fun state index -> apply (ClientAction.SendMessage(string index, "queued text")) state |> fst) state

let private unconfirmed state =
    let sent =
        state.pending
        |> Map.toSeq
        |> Seq.filter (fun (_, pending) ->
            match pending.request with
            | Request.Message _ -> true
            | _ -> false)
        |> Seq.length

    sent + (state.queued |> Map.toSeq |> Seq.sumBy (snd >> List.length))

let tests =
    testList
        "client admission"
        [ testList
              "unit"
              [ testCase "queued shell origins survive creation and rejected queues become local"
                <| fun () ->
                    let result =
                        { command = "printf 'a · b'"
                          directory = "/project"
                          stdout = "a · b"
                          stderr = ""
                          exitCode = Some 0
                          interrupted = false
                          truncated = false
                          captured = true
                          screenOmitted = false
                          partial = false
                          problem = None }

                    let initial = ClientState.create "/project" "main"

                    let creating, _ =
                        apply (ClientAction.SendMessage("shell-looking-id", "user text")) initial

                    let queued, effects =
                        ClientTransition.update
                            120
                            40
                            (ClientEvent.ShellFinished("main", "local", true, result))
                            creating

                    Expect.isEmpty effects "shell output waits for Session creation"

                    Expect.equal
                        queued.queued["main"].Head.origin
                        (MessageOrigin.Shell "shell:local")
                        "queue retains explicit origin"

                    let admitted, _ =
                        ClientTransition.update
                            120
                            40
                            (ClientEvent.Received(Notification.Accepted("shell-looking-id", "session", "input:raw", 1L)))
                            queued

                    Expect.equal
                        admitted.pending["shell-local"].messageOrigin
                        (MessageOrigin.Shell "shell:local")
                        "queue submission preserves origin"

                    Expect.equal
                        admitted.conversations["main"].items["input:input:raw"].record
                        (Some(RecordId.create "input:raw"))
                        "raw input identity is not stripped"

                    let rejected, _ =
                        ClientTransition.update
                            120
                            40
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "shell-looking-id"
                                      session = None
                                      text = "refused" }
                            ))
                            queued

                    Expect.equal
                        rejected.conversations["main"].items["shell:local"].state
                        ItemState.NotShared
                        "rejected unsent shell has known delivery state"

                    Expect.equal rejected.recoveredDrafts.Count 1 "only composer text becomes a recovered draft"

                    let disconnected, _ =
                        ClientTransition.update 120 40 (ClientEvent.Disconnected "offline") queued

                    Expect.equal
                        disconnected.conversations["main"].items["shell:local"].state
                        ItemState.NotShared
                        "unsent output is not marked uncertain"
                testCase "composer submission owns identity and preserves refused edits"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"

                    let edited, _ =
                        apply (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("hello"))) initial

                    let accepted, effects = apply ClientAction.SubmitComposer edited
                    let replayed, replayEffects = apply ClientAction.SubmitComposer edited

                    Expect.equal
                        accepted.requestSequence
                        replayed.requestSequence
                        "identity allocation is deterministic"

                    let encoded effects =
                        effects
                        |> List.choose (function
                            | ClientEffect.Send request -> Some(ClientProtocol.encode request)
                            | _ -> None)

                    Expect.equal (encoded effects) (encoded replayEffects) "replay sends the same request"

                    Expect.equal
                        accepted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "acceptance clears the captured draft"

                    let refused, effects =
                        apply ClientAction.SubmitComposer { edited with connected = false }

                    Expect.isEmpty effects "disconnection refuses admission"

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "hello"
                        "refusal preserves the draft"

                testCase "reference search debounce cannot act on a newer editor revision"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"
                    let opened, _ = apply (ClientAction.OpenPanel PanelKind.Reference) initial

                    let opened =
                        { opened with
                            interaction =
                                { opened.interaction with
                                    referenceOrigin = Some("main", 0) } }

                    let first, effects =
                        apply (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("@old"))) opened

                    let due =
                        effects
                        |> List.pick (function
                            | ClientEffect.DelayReferenceSearch(target, key, version, query) ->
                                Some(ClientEvent.ReferenceSearchDue(target, key, version, query))
                            | _ -> None)

                    let changed, _ =
                        apply
                            (ClientAction.SetEditor(
                                (EditorKey.Message "main"),
                                first.interaction.editors[(EditorKey.Message "main")].Replace "@new"
                            ))
                            first

                    let unchanged, staleEffects = (ClientTransition.update 120 40) due changed
                    Expect.isEmpty staleEffects "old timer cannot start a request"

                    Expect.equal
                        (ClientState.panelModel unchanged).referenceQuery
                        "new"
                        "old query cannot replace new input"

                    let dismissed, _ =
                        apply
                            (ClientAction.SetEditor(
                                (EditorKey.Message "main"),
                                changed.interaction.editors[(EditorKey.Message "main")].Replace "plain text"
                            ))
                            changed

                    Expect.isNone dismissed.panel "removing the reference token closes its picker"
                    Expect.isNone dismissed.interaction.referenceOrigin "the reference origin ends with the token"

                testCase "message text limit counts UTF-8 bytes at the boundary"
                <| fun () ->
                    let cases =
                        [ String.replicate 65_536 "a", true
                          String.replicate 65_537 "a", false
                          String.replicate 21_845 "中", true
                          String.replicate 21_846 "中", false ]

                    for text, expectedAdmission in cases do
                        let initial = ClientState.create "/project" "main"
                        let updated, effects = apply (ClientAction.SendMessage("message", text)) initial

                        Expect.equal
                            (unconfirmed updated = 1)
                            expectedAdmission
                            "the complete text must fit the backend UTF-8 limit"

                        if expectedAdmission then
                            Expect.isTrue
                                (effects
                                 |> List.exists (function
                                     | ClientEffect.Send(Request.Message message) -> message.text = text
                                     | _ -> false))
                                "a message at the limit is sent intact"
                        else
                            Expect.isEmpty effects "an oversized message is not sent"
                            Expect.equal updated.conversations initial.conversations "no pending item is shown"
                            Expect.stringContains updated.notice.Value "Shorten it" "the notice explains recovery"

                testCase "cumulative draft over the UTF-8 limit keeps the editor and references"
                <| fun () ->
                    let first = String.replicate 40_000 "a"
                    let second = String.replicate 25_537 "b"
                    let editor = TextEditor(first).Insert(second).SetCursor(12)

                    let reference =
                        { token = "ready"
                          label = "file"
                          source = WorkspaceResponseFixtures.captured "fixture" "/fixture" "" }

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    editors = initial.interaction.editors.Add((EditorKey.Message "main"), editor) }
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        references = [ reference ] }
                                ) }

                    let refused, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "oversized",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ reference ]
                            ))
                            initial

                    Expect.isEmpty effects "no request is sent"
                    Expect.equal (unconfirmed refused) 0 "no admission slot is taken"
                    Expect.equal refused.conversations initial.conversations "references and timeline remain unchanged"
                    Expect.equal refused.submittedDrafts initial.submittedDrafts "no submitted snapshot is recorded"

                    let kept = refused.interaction.editors[(EditorKey.Message "main")]

                    Expect.equal
                        (kept.Text, kept.Cursor, kept.Version, kept.CanUndo)
                        (editor.Text, editor.Cursor, editor.Version, editor.CanUndo)
                        "the complete edited draft remains available"

                    Expect.stringContains refused.notice.Value "file reference" "the notice offers a smaller input path"

                testCase "creation queue limit preserves the exact rejected draft and references"
                <| fun () ->
                    let full = ClientState.create "/project" "main" |> fill
                    let editor = TextEditor("keep this draft").SetCursor(4)

                    let reference =
                        { token = "ready"
                          label = "file"
                          source = WorkspaceResponseFixtures.captured "fixture" "/fixture" "" }

                    let full =
                        { full with
                            interaction =
                                { full.interaction with
                                    editors = full.interaction.editors.Add((EditorKey.Message "main"), editor) }
                            conversations =
                                full.conversations.Add(
                                    "main",
                                    { full.conversations["main"] with
                                        references = [ reference ] }
                                ) }

                    let refused, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "overflow",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ reference ]
                            ))
                            full

                    Expect.equal
                        full.queued["main"].Length
                        (ClientState.messageAdmissionLimit - 1)
                        "deferred messages share the limit with the first send"

                    Expect.equal (unconfirmed refused) ClientState.messageAdmissionLimit "overflow was not admitted"
                    Expect.isEmpty effects "refusal sends no request"

                    Expect.equal
                        refused.conversations
                        full.conversations
                        "no phantom transcript entry or moved reference"

                    let kept = refused.interaction.editors[(EditorKey.Message "main")]

                    Expect.equal
                        (kept.Text, kept.Cursor, kept.Version)
                        (editor.Text, editor.Cursor, editor.Version)
                        "editor stays intact"

                    Expect.stringContains refused.notice.Value "awaiting admission" "the refusal explains the limit"

                testCase "the limit spans Sessions and receipts release capacity before model replies"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"

                    let existing =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        session = Some "session" }
                                ) }

                    let full = fill existing
                    Expect.isEmpty full.queued "existing Session writes go directly to the sender"
                    let retrying, retryEffects = apply (ClientAction.RetryPending "1") full
                    Expect.equal (unconfirmed retrying) (unconfirmed full) "explicit retry reuses its original slot"

                    Expect.isTrue
                        (retryEffects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Message message) -> message.id = "1"
                             | _ -> false))
                        "capacity does not prevent resolving an existing uncertain admission"

                    let other, _ = apply (ClientAction.NewSession "other") full

                    let refused, effects =
                        apply (ClientAction.SendMessage("overflow", "other draft")) other

                    Expect.isEmpty effects "opening another Session cannot bypass the client-wide bound"

                    Expect.equal
                        (unconfirmed refused)
                        ClientState.messageAdmissionLimit
                        "sent but unacknowledged messages count"

                    let confirmed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted("1", "session", "input", 1L)))
                            refused

                    let admitted, effects =
                        apply (ClientAction.SendMessage("replacement", "other draft")) confirmed

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Message value) -> value.id = "replacement"
                             | _ -> false))
                        "admission receipt frees capacity without an agent reply"

                    Expect.equal (unconfirmed admitted) ClientState.messageAdmissionLimit "one slot was reused"

                testCase "creation rejection restores queued messages and releases their capacity"
                <| fun () ->
                    let full = ClientState.create "/project" "main" |> fill

                    let rejected, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "1"
                                      session = None
                                      text = "creation refused" }
                            ))
                            full

                    Expect.equal (unconfirmed rejected) 0 "the failed creation releases its entire unsent queue"

                    Expect.equal
                        rejected.recoveredDrafts.Count
                        ClientState.messageAdmissionLimit
                        "each rejected request retains its own recovery"

                    let restored, _ = apply (ClientAction.RestoreRecovered "1") rejected
                    let editor = restored.interaction.editors[(EditorKey.Message "main")]

                    Expect.equal
                        editor.Text
                        "queued text"
                        "recovery restores one request without merging unrelated messages"

                    let retried, effects =
                        apply
                            (ClientAction.SubmitDraft(
                                "retry",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            restored

                    Expect.equal (unconfirmed retried) 1 "explicit retry can proceed"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Message _) -> true
                             | _ -> false))
                        "retry is transmitted"

                testCase "new reference-only draft keeps older recovery separate on refusal or disconnect"
                <| fun () ->
                    let oldReference =
                        { token = "old"
                          label = "old.txt"
                          source = WorkspaceResponseFixtures.captured "fixture" "/fixture" "" }

                    let newReference =
                        { token = "new"
                          label = "new.txt"
                          source = WorkspaceResponseFixtures.captured "fixture" "/fixture" "" }

                    for disconnect in [ false; true ] do
                        let initial = ClientState.create "/project" "main"
                        let editor = TextEditor("submitted").SetCursor(3)

                        let initial =
                            { initial with
                                conversations =
                                    initial.conversations.Add(
                                        "main",
                                        { initial.conversations["main"] with
                                            session = Some "session"
                                            references = [ oldReference ] }
                                    )
                                interaction =
                                    { initial.interaction with
                                        editors = initial.interaction.editors.Add((EditorKey.Message "main"), editor) } }

                        let submitted, _ =
                            apply
                                (ClientAction.SubmitDraft(
                                    "request",
                                    "main",
                                    (EditorKey.Message "main"),
                                    editor.Text,
                                    editor.Version,
                                    [ oldReference ]
                                ))
                                initial

                        let newer =
                            { submitted with
                                conversations =
                                    submitted.conversations.Add(
                                        "main",
                                        { submitted.conversations["main"] with
                                            references = [ newReference ] }
                                    ) }

                        let recovered, _ =
                            if disconnect then
                                (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") newer
                            else
                                (ClientTransition.update 120 40)
                                    (ClientEvent.Received(
                                        Notification.Problem
                                            { id = Some "request"
                                              session = None
                                              text = "refused" }
                                    ))
                                    newer

                        Expect.equal
                            recovered.interaction.editors[(EditorKey.Message "main")].Text
                            ""
                            "new reference-only draft stays empty"

                        Expect.equal
                            recovered.conversations["main"].references
                            [ newReference ]
                            "new reference stays attached"

                        Expect.equal
                            recovered.recoveredDrafts["request"].references
                            [ oldReference ]
                            "old reference stays recovered"

                        let restored, effects = apply (ClientAction.RestoreRecovered "request") recovered
                        Expect.isEmpty effects "restore sends nothing"

                        Expect.equal
                            restored.conversations["main"].references
                            [ oldReference ]
                            "recovered references become active without mixing"

                        Expect.equal
                            restored.interaction.editors[(EditorKey.Message "main")].Cursor
                            editor.Cursor
                            "recovered editor retains its cursor"

                        Expect.isTrue
                            (restored.retainedNewerDrafts.ContainsKey "request")
                            "the newer draft remains available for return"

                        Expect.equal
                            restored.interaction.editors[(EditorKey.Message "main")].Text
                            editor.Text
                            "old text restores"

                        let returned, _ = apply (ClientAction.ReturnNewerDraft "request") restored

                        Expect.equal
                            returned.conversations["main"].references
                            [ newReference ]
                            "newer references return with their empty editor"

                        Expect.equal
                            returned.interaction.editors[(EditorKey.Message "main")].Text
                            ""
                            "newer editor returns"

                        Expect.isTrue (returned.recoveredDrafts.ContainsKey "request") "recovered request remains"

                testCase "recovery swaps full editor histories and keeps request identity separate"
                <| fun () ->
                    let submittedEditor = TextEditor("failed").SetCursor(3).Insert("-").SetCursor(2)

                    let newerEditor =
                        TextEditor("newer").SetCursor(2).Insert("!").SetCursor(1).SetCursor(4, true)

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        session = Some "session" }
                                )
                            interaction =
                                { initial.interaction with
                                    editors =
                                        initial.interaction.editors.Add((EditorKey.Message "main"), submittedEditor) } }

                    let submitted, _ =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                submittedEditor.Text,
                                submittedEditor.Version,
                                []
                            ))
                            initial

                    let typed =
                        { submitted with
                            interaction =
                                { submitted.interaction with
                                    editors = submitted.interaction.editors.Add((EditorKey.Message "main"), newerEditor) } }

                    let rejected, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      text = "refused" }
                            ))
                            typed

                    let restored, _ = apply (ClientAction.RestoreRecovered "request") rejected
                    let active = restored.interaction.editors[(EditorKey.Message "main")]

                    Expect.equal
                        (active.Text, active.Cursor, active.Anchor)
                        (submittedEditor.Text, submittedEditor.Cursor, submittedEditor.Anchor)
                        "submitted editor and selection return"

                    Expect.equal (active.Undo().Text) (submittedEditor.Undo().Text) "submitted undo history returns"

                    Expect.equal
                        restored.retainedNewerDrafts["request"].editor.Text
                        newerEditor.Text
                        "newer editor retained"

                    let returned, _ = apply (ClientAction.ReturnNewerDraft "request") restored
                    let active = returned.interaction.editors[(EditorKey.Message "main")]

                    Expect.equal
                        (active.Text, active.Cursor, active.Anchor)
                        (newerEditor.Text, newerEditor.Cursor, newerEditor.Anchor)
                        "newer editor and selection return"

                    Expect.equal (active.Undo().Text) (newerEditor.Undo().Text) "newer undo history returns"

                    Expect.equal
                        returned.recoveredDrafts["request"].admission
                        AdmissionState.Refused
                        "request identity remains with recovery"

                    let again, _ = apply (ClientAction.RestoreRecovered "request") returned

                    Expect.equal
                        again.interaction.editors[(EditorKey.Message "main")].Text
                        submittedEditor.Text
                        "the same request can be reviewed again"

                    let second =
                        { again.retainedNewerDrafts["request"].recovered with
                            text = "other failed message"
                            editor = TextEditor("other failed message") }

                    let withSecond =
                        { again with
                            recoveredDrafts = again.recoveredDrafts.Add("second-request", second) }

                    let refusedSecond, effects =
                        apply (ClientAction.RestoreRecovered "second-request") withSecond

                    Expect.isEmpty effects "second recovery does not send"

                    Expect.isTrue
                        (refusedSecond.recoveredDrafts.ContainsKey "second-request")
                        "other recovery remains separate"

                    Expect.equal
                        refusedSecond.interaction.editors[(EditorKey.Message "main")].Text
                        submittedEditor.Text
                        "active recovery is unchanged"

                testCase "late admission receipt updates a restored request before returning newer typing"
                <| fun () ->
                    let editor = TextEditor("uncertain")
                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    editors = initial.interaction.editors.Add((EditorKey.Message "main"), editor) } }

                    let submitted, _ =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                []
                            ))
                            initial

                    let typed =
                        { submitted with
                            interaction =
                                { submitted.interaction with
                                    editors =
                                        submitted.interaction.editors.Add(
                                            (EditorKey.Message "main"),
                                            TextEditor("newer")
                                        ) } }

                    let disconnected, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") typed

                    let restored, _ = apply (ClientAction.RestoreRecovered "request") disconnected

                    let accepted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted("request", "session", "input", 1L)))
                            restored

                    Expect.equal
                        accepted.retainedNewerDrafts["request"].recovered.admission
                        AdmissionState.Accepted
                        "receipt updates retained request"

                    let returned, _ = apply (ClientAction.ReturnNewerDraft "request") accepted

                    Expect.equal
                        returned.recoveredDrafts["request"].admission
                        AdmissionState.Accepted
                        "return cannot revive uncertain admission"

                    let refused, effects = apply (ClientAction.RestoreRecovered "request") returned
                    Expect.isEmpty effects "confirmed request cannot be submitted by recovery"

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "newer"
                        "newer typing stays active"

                    let rejected, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      text = "refused" }
                            ))
                            restored

                    let returnedAfterRejection, _ =
                        apply (ClientAction.ReturnNewerDraft "request") rejected

                    Expect.equal
                        returnedAfterRejection.recoveredDrafts["request"].admission
                        AdmissionState.Refused
                        "late rejection replaces unknown admission"

                    let _, retryEffects =
                        apply (ClientAction.RetryPending "request") returnedAfterRejection

                    Expect.isEmpty retryEffects "rejected request has no pending admission to retry"

                testCase "repeated disconnect does not duplicate an automatically restored draft"
                <| fun () ->
                    let editor = TextEditor("uncertain").SetCursor(3)

                    let reference =
                        { token = "capture"
                          label = "file"
                          source = WorkspaceResponseFixtures.captured "fixture" "/fixture" "" }

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        session = Some "session"
                                        references = [ reference ] }
                                )
                            interaction =
                                { initial.interaction with
                                    editors = initial.interaction.editors.Add((EditorKey.Message "main"), editor) } }

                    let submitted, _ =
                        apply
                            (ClientAction.SubmitDraft(
                                "request",
                                "main",
                                (EditorKey.Message "main"),
                                editor.Text,
                                editor.Version,
                                [ reference ]
                            ))
                            initial

                    let first, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") submitted

                    let online, _ = (ClientTransition.update 120 40) ClientEvent.Reconnected first

                    let again, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost again") online

                    Expect.equal
                        again.interaction.editors[(EditorKey.Message "main")].Text
                        editor.Text
                        "text restores once"

                    Expect.equal
                        again.interaction.editors[(EditorKey.Message "main")].Version
                        editor.Version
                        "undo history survives"

                    Expect.equal again.conversations["main"].references [ reference ] "reference restores once"
                    Expect.isTrue (ClientState.isRestored "request" again) "uncertain request remains retryable"

                    let accepted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted("request", "session", "input", 1L)))
                            again

                    Expect.equal
                        accepted.interaction.editors[(EditorKey.Message "main")].Text
                        editor.Text
                        "late receipt preserves restored draft"

                    Expect.isFalse (ClientState.isRestored "request" accepted) "receipt ends retry state"

                    let refused, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "request"
                                      session = None
                                      text = "refused" }
                            ))
                            again

                    Expect.equal
                        refused.conversations["main"].references
                        [ reference ]
                        "rejection does not duplicate reference"

                    Expect.isFalse (ClientState.isRestored "request" refused) "rejection ends retry state"
                    let _, retryEffects = apply (ClientAction.RetryPending "request") refused
                    Expect.isEmpty retryEffects "resolved rejection has no request to resend"

                testCase "capacity refusal keeps completed shell output local and labels it unshared"
                <| fun () ->
                    let full = ClientState.create "/project" "main" |> fill

                    let result =
                        { command = "printf result"
                          directory = "/project"
                          stdout = "result"
                          stderr = ""
                          exitCode = Some 0
                          interrupted = false
                          truncated = false
                          captured = true
                          screenOmitted = false
                          partial = false
                          problem = None }

                    let refused, effects =
                        (ClientTransition.update 120 40) (ClientEvent.ShellFinished("main", "local", true, result)) full

                    Expect.isEmpty effects "a completed shell does not bypass capacity"
                    Expect.equal (unconfirmed refused) ClientState.messageAdmissionLimit "no new pending message"
                    let entry = refused.conversations["main"].items["shell:local"]
                    Expect.stringContains entry.text "result" "output remains readable"
                    Expect.equal entry.state ItemState.NotShared "the UI does not imply backend delivery" ] ]
