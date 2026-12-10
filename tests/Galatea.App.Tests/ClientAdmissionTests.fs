module Galatea.App.ClientAdmissionTests

open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.ClientTransitionFixture

let private fill (state: ClientSnapshot) =
    [ 1 .. ClientState.messageAdmissionLimit ]
    |> List.fold
        (fun (state: ClientSnapshot) index ->
            ClientDrafts.beginMessage state.selected (string index) "queued text" MessageOrigin.Composer state
            |> fst)
        state

let private unconfirmed state =
    let sent =
        state.pending
        |> Map.toSeq
        |> Seq.filter (fun (_, pending) ->
            match pending.request with
            | Request.Message _ -> true
            | _ -> false)
        |> Seq.length

    sent
    + (state.conversations |> Map.values |> Seq.sumBy (fun view -> view.queued.Length))

let tests =
    testList
        "client admission"
        [
            testList
                "unit"
                [
                    testCase "a wrong message receipt keeps the unknown write retryable with its original ID"
                    <| fun () ->
                        let initial = ClientState.create "/project" "main"

                        let submitted, _ =
                            ClientDrafts.beginMessage "main" "m" "hello" MessageOrigin.Composer initial

                        let unknown, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(ServerFrame.Reply("m", HostReply.Renamed("s"))))
                                submitted

                        Expect.isTrue (ClientState.admissionUnknown "m" unknown) "unknown admission"
                        let _, retry = act (ClientAction.RetryPending "m") unknown
                        Expect.equal retry [ ClientEffect.Send submitted.pending["m"].request ] "same request and ID"

                    testCase "disconnect restores the newest sent draft before older pending drafts"
                    <| fun () ->
                        let submit id text state =
                            ClientDrafts.beginMessage "main" id text MessageOrigin.Composer state |> fst

                        let waiting =
                            ClientState.create "/project" "main"
                            |> submit "create" "create"
                            |> submit "a" "first"
                            |> submit "z" "second"
                            |> submit "m" "latest"

                        let receipt =
                            HostReply.Accepted(AdmissionKind.Message, SessionTarget.ofSelector "main", "seed", 1L)

                        let sent, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(ServerFrame.Reply("create", receipt)))
                                waiting

                        let offline, _ = ClientTransition.update 0L (ClientEvent.Disconnected "lost") sent

                        Expect.equal (ClientState.composerEditor offline).Text "latest" "the last sent draft wins"

                        Expect.equal
                            (offline.recoveredDrafts
                             |> List.map (fun (id, draft) -> id, draft.editor.Text)
                             |> Map.ofList)
                            (Map.ofList [ "a", "first"; "z", "second" ])
                            "older pending drafts stay available in Alerts"

                    testCase "queued messages retain their attachment files"
                    <| fun () ->
                        let initial = ClientState.create "/project" "main"

                        let creating, _ =
                            ClientDrafts.beginMessage "main" "first" "create" MessageOrigin.Composer initial

                        let view = creating.conversations["main"]

                        let attachment =
                            {
                                id = "image"
                                path = "/tmp/image.png"
                                label = "image.png"
                            }

                        let withAttachment =
                            { creating with
                                conversations =
                                    creating.conversations.Add(
                                        "main",
                                        { view with
                                            attachments = [ attachment ]
                                        }
                                    )
                            }

                        let queued, effects =
                            ClientDrafts.beginMessage "main" "second" "image" MessageOrigin.Composer withAttachment

                        let queuedView = queued.conversations["main"]

                        let queuedOnly =
                            { queued with
                                conversations = queued.conversations.Add("main", { queuedView with attachments = [] })
                            }

                        Expect.isEmpty effects "the second message waits for Session creation"

                        Expect.isTrue
                            (ClientDrafts.holdsAttachment attachment.path queuedOnly)
                            "the queue holds the file"

                        Expect.isFalse
                            (ClientDrafts.holdsAttachment "/tmp/other.png" queuedOnly)
                            "unreferenced files can be released"

                    testCase "queued shell origins survive creation and rejected queues become local"
                    <| fun () ->
                        let result =
                            {
                                command = "printf 'a · b'"
                                directory = "/project"
                                stdout = "a · b"
                                stderr = ""
                                exitCode = Some 0
                                interrupted = false
                                truncated = false
                                captured = true
                                screenOmitted = false
                                partial = false
                                problem = None
                            }

                        let initial = ClientState.create "/project" "main"

                        let creating, _ =
                            ClientDrafts.beginMessage
                                initial.selected
                                "shell-looking-id"
                                "user text"
                                MessageOrigin.Composer
                                initial

                        let queued, effects =
                            ClientTransition.update
                                0L
                                (ClientEvent.ShellFinished("main", "local", true, result))
                                creating

                        Expect.isEmpty effects "shell output waits for Session creation"

                        Expect.equal
                            queued.conversations["main"].queued.Head.origin
                            (MessageOrigin.Shell "shell:local")
                            "queue retains explicit origin"

                        let admitted, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        "shell-looking-id",
                                        HostReply.Accepted(
                                            AdmissionKind.Message,
                                            SessionTarget.ofSelector "main",
                                            "input:raw",
                                            1L
                                        )
                                    )
                                ))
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
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request "shell-looking-id"
                                            code = ProblemCode.Refused
                                            text = "refused"
                                        }
                                ))
                                queued

                        Expect.equal
                            rejected.conversations["main"].items["shell:local"].state
                            ItemState.NotShared
                            "rejected unsent shell has known delivery state"

                        Expect.equal
                            (ClientState.composerEditor rejected).Text
                            "user text"
                            "only the composer text is restored"

                        Expect.isEmpty rejected.recoveredDrafts "the empty composer receives the restored text directly"

                        let disconnected, _ =
                            ClientTransition.update 0L (ClientEvent.Disconnected "offline") queued

                        Expect.equal
                            disconnected.conversations["main"].items["shell:local"].state
                            ItemState.NotShared
                            "unsent output is not marked uncertain"
                    testCase "composer submission owns identity and preserves refused edits"
                    <| fun () ->
                        let initial = ClientState.create "/project" "main"

                        let edited, _ =
                            act (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("hello"))) initial

                        let accepted, effects = act ClientAction.ComposerEnter edited
                        let replayed, replayEffects = act ClientAction.ComposerEnter edited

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
                            act
                                ClientAction.ComposerEnter
                                { edited with
                                    connection = ConnectionState.Disconnected
                                }

                        Expect.isEmpty effects "disconnection refuses admission"

                        Expect.equal
                            refused.interaction.editors[(EditorKey.Message "main")].Text
                            "hello"
                            "refusal preserves the draft"

                    testCase "late local search results cannot replace a repeated query or reopen a picker"
                    <| fun () ->
                        let initial = ClientState.create "/project" "main"
                        let opened, _ = act (ClientAction.TypeComposerText "@") initial
                        let key = EditorKey.Message "main"

                        let edit text state =
                            act (ClientAction.SetEditor(key, TextEditor text)) state

                        let first, firstEffects = edit "@old" opened
                        let changed, _ = edit "@new" first
                        let repeated, _ = edit "@old" changed

                        let id =
                            firstEffects
                            |> List.pick (function
                                | ClientEffect.SearchPaths(id, _, "old", 120) -> Some id
                                | _ -> None)

                        let result = ClientEvent.PathsFound(id, [ "old.txt" ])
                        let unchanged, staleEffects = ClientTransition.update 0L result repeated
                        Expect.isEmpty staleEffects "a late result starts no work"

                        Expect.isEmpty
                            (ComposerTray.referenceCandidates unchanged)
                            "the newer search still owns the query"

                        let dismissed, _ = edit "plain text" repeated
                        let dismissed, _ = ClientTransition.update 0L result dismissed

                        Expect.isNone dismissed.panel "removing the reference token closes its picker"
                        Expect.isNone dismissed.interaction.reference "the reference origin ends with the token"

                    testCase "message text limit counts UTF-8 bytes at the boundary"
                    <| fun () ->
                        let cases =
                            [
                                String.replicate 65_536 "a", true
                                String.replicate 65_537 "a", false
                                String.replicate 21_845 "中", true
                                String.replicate 21_846 "中", false
                            ]

                        for text, expectedAdmission in cases do
                            let initial = ClientState.create "/project" "main"

                            let updated, effects =
                                initial
                                |> ClientEditors.set (EditorKey.Message "main") (TextEditor text)
                                |> act ClientAction.ComposerEnter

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

                    testCase "cumulative draft over the UTF-8 limit keeps the editor"
                    <| fun () ->
                        let first = String.replicate 40_000 "a"
                        let second = String.replicate 25_537 "b"
                        let editor = TextEditor(first).Insert(second).SetCursor(12)


                        let initial = ClientState.create "/project" "main"

                        let initial =
                            { initial with
                                interaction =
                                    { initial.interaction with
                                        editors = initial.interaction.editors.Add((EditorKey.Message "main"), editor)
                                    }
                            }

                        let refused, effects = act ClientAction.ComposerEnter initial

                        Expect.isEmpty effects "no request is sent"
                        Expect.equal (unconfirmed refused) 0 "no admission slot is taken"
                        Expect.equal refused.conversations initial.conversations "the timeline remains unchanged"
                        Expect.equal refused.drafts initial.drafts "no submitted snapshot is recorded"

                        let kept = refused.interaction.editors[(EditorKey.Message "main")]

                        Expect.equal
                            (kept.Text, kept.Cursor, kept.Version)
                            (editor.Text, editor.Cursor, editor.Version)
                            "the complete edited draft remains available"

                        Expect.stringContains refused.notice.Value "@path" "the notice offers a smaller input path"
                    testCase "creation queue limit preserves the exact rejected draft"
                    <| fun () ->
                        let full = ClientState.create "/project" "main" |> fill
                        let editor = TextEditor("keep this draft").SetCursor(4)


                        let full =
                            { full with
                                interaction =
                                    { full.interaction with
                                        editors = full.interaction.editors.Add((EditorKey.Message "main"), editor)
                                    }
                            }

                        let refused, effects = act ClientAction.ComposerEnter full

                        Expect.equal
                            full.conversations["main"].queued.Length
                            (ClientState.messageAdmissionLimit - 1)
                            "deferred messages share the limit with the first send"

                        Expect.equal (unconfirmed refused) ClientState.messageAdmissionLimit "overflow was not admitted"
                        Expect.isEmpty effects "refusal sends no request"

                        Expect.equal refused.conversations full.conversations "no phantom transcript entry"

                        let kept = refused.interaction.editors[(EditorKey.Message "main")]

                        Expect.equal
                            (kept.Text, kept.Cursor, kept.Version)
                            (editor.Text, editor.Cursor, editor.Version)
                            "editor stays intact"

                        Expect.stringContains
                            refused.notice.Value
                            "waiting for confirmation"
                            "the refusal explains the limit"
                    testCase "the limit spans Sessions and receipts release capacity before model replies"
                    <| fun () ->
                        let initial = ClientState.create "/project" "main"

                        let existing =
                            { initial with
                                conversations =
                                    initial.conversations.Add(
                                        "main",
                                        ((initial.conversations["main"]) |> ConversationState.bind ("session"))
                                    )
                            }

                        let full = fill existing

                        Expect.isEmpty
                            full.conversations["main"].queued
                            "existing Session writes go directly to the sender"

                        let unknown, _ =
                            ClientTransition.update 0L (ClientEvent.InvalidReply("1", "invalid receipt")) full

                        let retrying, retryEffects = act (ClientAction.RetryPending "1") unknown
                        Expect.equal (unconfirmed retrying) (unconfirmed full) "explicit retry reuses its original slot"

                        Expect.isTrue
                            (retryEffects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Message message) -> message.id = "1"
                                 | _ -> false))
                            "capacity does not prevent resolving an existing uncertain admission"

                        let other, _ = act (ClientAction.NewSession "other") full

                        let refused, effects =
                            ClientDrafts.beginMessage
                                other.selected
                                "overflow"
                                "other draft"
                                MessageOrigin.Composer
                                other

                        Expect.isEmpty effects "opening another Session cannot bypass the client-wide bound"

                        Expect.equal
                            (unconfirmed refused)
                            ClientState.messageAdmissionLimit
                            "sent but unacknowledged messages count"

                        let confirmed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        "1",
                                        HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                    )
                                ))
                                refused

                        let admitted, effects =
                            ClientDrafts.beginMessage
                                confirmed.selected
                                "replacement"
                                "other draft"
                                MessageOrigin.Composer
                                confirmed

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
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request "1"
                                            code = ProblemCode.Refused
                                            text = "creation refused"
                                        }
                                ))
                                full

                        Expect.equal (unconfirmed rejected) 0 "the failed creation releases its entire unsent queue"

                        Expect.equal
                            rejected.recoveredDrafts.Length
                            (ClientState.messageAdmissionLimit - 1)
                            "the newest prompt returns to the composer and other prompts remain in Alerts"

                        let restored = rejected
                        let editor = restored.interaction.editors[(EditorKey.Message "main")]

                        Expect.equal
                            editor.Text
                            "queued text"
                            "recovery restores one request without merging unrelated messages"

                        let retried, effects =
                            ClientDrafts.submitDraft
                                "retry"
                                "main"
                                (EditorKey.Message "main")
                                editor.Text
                                editor.Version
                                restored

                        Expect.equal (unconfirmed retried) 1 "explicit retry can proceed"

                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Message _) -> true
                                 | _ -> false))
                            "retry is transmitted"
                    testCase "refusal leaves a newer editor intact and recovers the original editor through Alerts"
                    <| fun () ->
                        let key = EditorKey.Message "main"
                        let original = TextEditor("failed").SetCursor(3).Insert("-").SetCursor(2)

                        let newer =
                            TextEditor("newer").SetCursor(2).Insert("!").SetCursor(1).SetCursor(4, true)

                        let initial = ClientState.create "/project" "main" |> ClientEditors.set key original

                        let submitted, _ =
                            ClientDrafts.submitDraft "request" "main" key original.Text original.Version initial

                        let refused, _ =
                            submitted
                            |> ClientEditors.set key newer
                            |> ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request "request"
                                            code = ProblemCode.Refused
                                            text = "refused"
                                        }
                                ))

                        let kept, _ = act (ClientAction.RestoreRecovered "request") refused
                        Expect.equal (kept.interaction.editor key) newer "restoring does not replace newer typing"
                        let _, copies = act (ClientAction.CopyRecovered "request") kept

                        Expect.equal
                            copies
                            [ ClientEffect.Copy("main", original.Text) ]
                            "the full refused text is available to copy"

                        let restored, _ =
                            kept
                            |> ClientEditors.set key (TextEditor())
                            |> act (ClientAction.RestoreRecovered "request")

                        let recovered = restored.interaction.editor key

                        Expect.equal
                            (recovered.Text, recovered.Cursor)
                            (original.Text, original.Cursor)
                            "text and cursor survive"

                        Expect.equal (recovered.Undo()).Text "failed" "the original undo history survives"
                        Expect.isEmpty restored.recoveredDrafts "restored draft is consumed"

                    testCase "refusal preserves Undo for a newer draft that was typed and cleared"
                    <| fun () ->
                        let key = EditorKey.Message "main"
                        let original = TextEditor("first").Insert " draft"
                        let initial = ClientState.create "/project" "main" |> ClientEditors.set key original

                        let submitted, _ =
                            ClientDrafts.submitDraft "request" "main" key original.Text original.Version initial

                        let typed = submitted.interaction.editor(key).Insert "second draft"
                        let cleared = typed.Replace ""
                        let edited, _ = act (ClientAction.SetEditor(key, cleared)) submitted

                        let refused, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request "request"
                                            code = ProblemCode.Refused
                                            text = "refused"
                                        }
                                ))
                                edited

                        let editor = refused.interaction.editor key
                        Expect.equal editor.Text "" "the refused prompt does not replace the cleared composer"
                        Expect.equal (editor.Undo()).Text "second draft" "Undo restores the newer draft"

                        Expect.equal
                            (refused.recoveredDrafts |> List.map (snd >> _.editor))
                            [ original ]
                            "Alerts retain the refused editor"

                    testCase "a late receipt removes an uncertain prompt from Alerts"
                    <| fun () ->
                        let key = EditorKey.Message "main"
                        let original = TextEditor "uncertain"
                        let newer = TextEditor "newer"
                        let initial = ClientState.create "/project" "main" |> ClientEditors.set key original

                        let submitted, _ =
                            ClientDrafts.submitDraft "request" "main" key original.Text original.Version initial

                        let disconnected, _ =
                            submitted
                            |> ClientEditors.set key newer
                            |> ClientTransition.update 0L (ClientEvent.Disconnected "lost")

                        Expect.isTrue
                            (ClientState.admissionUnknown "request" disconnected)
                            "the same request can be retried"

                        Expect.equal disconnected.recoveredDrafts.Length 1 "uncertain text is separate"

                        let accepted, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        "request",
                                        HostReply.Accepted(
                                            AdmissionKind.Message,
                                            SessionTarget.ofSelector "main",
                                            "input",
                                            1L
                                        )
                                    )
                                ))
                                disconnected

                        Expect.isEmpty accepted.recoveredDrafts "accepted prompts no longer need recovery"
                        Expect.equal (accepted.interaction.editor key) newer "newer typing survives admission"

                    testCase "repeated disconnect does not duplicate an automatically restored draft"
                    <| fun () ->
                        let editor = TextEditor("uncertain").SetCursor(3)


                        let initial = ClientState.create "/project" "main"

                        let initial =
                            { initial with
                                conversations =
                                    initial.conversations.Add(
                                        "main",
                                        ((initial.conversations["main"]) |> ConversationState.bind ("session"))
                                    )
                                interaction =
                                    { initial.interaction with
                                        editors = initial.interaction.editors.Add((EditorKey.Message "main"), editor)
                                    }
                            }

                        let submitted, _ =
                            ClientDrafts.submitDraft
                                "request"
                                "main"
                                (EditorKey.Message "main")
                                editor.Text
                                editor.Version
                                initial

                        let first, _ =
                            (ClientTransition.update 0L) (ClientEvent.Disconnected "lost") submitted

                        let online, _ = (ClientTransition.update 0L) ClientEvent.Reconnected first

                        let again, _ =
                            (ClientTransition.update 0L) (ClientEvent.Disconnected "lost again") online

                        Expect.equal
                            again.interaction.editors[(EditorKey.Message "main")].Text
                            editor.Text
                            "text restores once"

                        Expect.equal
                            again.interaction.editors[(EditorKey.Message "main")].Version
                            editor.Version
                            "undo history survives"

                        Expect.isTrue
                            (ClientState.admissionUnknown "request" again)
                            "uncertain request remains retryable"

                        let accepted, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        "request",
                                        HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                    )
                                ))
                                again

                        Expect.equal
                            accepted.interaction.editors[(EditorKey.Message "main")].Text
                            editor.Text
                            "late receipt preserves restored draft"

                        Expect.isFalse (ClientState.admissionUnknown "request" accepted) "receipt ends retry state"

                        let refused, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request "request"
                                            code = ProblemCode.Refused
                                            text = "refused"
                                        }
                                ))
                                again

                        Expect.isFalse (ClientState.admissionUnknown "request" refused) "rejection ends retry state"
                        let _, retryEffects = act (ClientAction.RetryPending "request") refused
                        Expect.isEmpty retryEffects "resolved rejection has no request to resend"

                    testCase "repeated retry sends a restored draft once and a late receipt leaves it intact"
                    <| fun () ->
                        let key = EditorKey.Message "main"
                        let editor = TextEditor("alpha").SetCursor(2)
                        let initial = ClientState.create "/project" "main"
                        let edited, _ = act (ClientAction.SetEditor(key, editor)) initial
                        let submitted, sends = act ClientAction.ComposerEnter edited

                        let id, request =
                            sends
                            |> List.pick (function
                                | ClientEffect.Send(Request.Message message as request) -> Some(message.id, request)
                                | _ -> None)

                        let offline, _ =
                            ClientTransition.update 0L (ClientEvent.Disconnected "lost") submitted

                        let online, _ = ClientTransition.update 0L ClientEvent.Reconnected offline
                        let retrying, retry = act (ClientAction.RetryPending id) online
                        let duplicate, second = act (ClientAction.RetryPending id) retrying

                        Expect.equal retry [ ClientEffect.Send request ] "retry reuses the original wire request"
                        Expect.isEmpty second "in-flight retry suppresses a second send"
                        Expect.isFalse (ClientState.admissionUnknown id duplicate) "pending receipt is in flight"
                        Expect.equal (duplicate.interaction.editor key) editor "draft and cursor survive while retrying"

                        let accepted, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.Accepted(
                                            AdmissionKind.Message,
                                            SessionTarget.ofSelector "main",
                                            "input",
                                            1L
                                        )
                                    )
                                ))
                                duplicate

                        Expect.equal (accepted.interaction.editor key) editor "acceptance preserves restored contents"

                        Expect.stringContains
                            accepted.notice.Value
                            "Check the restored draft"
                            "late success warns about duplicate text"

                    testCase "capacity refusal keeps completed shell output local and labels it unshared"
                    <| fun () ->
                        let full = ClientState.create "/project" "main" |> fill

                        let result =
                            {
                                command = "printf result"
                                directory = "/project"
                                stdout = "result"
                                stderr = ""
                                exitCode = Some 0
                                interrupted = false
                                truncated = false
                                captured = true
                                screenOmitted = false
                                partial = false
                                problem = None
                            }

                        let refused, effects =
                            (ClientTransition.update 0L) (ClientEvent.ShellFinished("main", "local", true, result)) full

                        Expect.isEmpty effects "a completed shell does not bypass capacity"
                        Expect.equal (unconfirmed refused) ClientState.messageAdmissionLimit "no new pending message"
                        let entry = refused.conversations["main"].items["shell:local"]
                        Expect.stringContains entry.text "result" "output remains readable"
                        Expect.equal entry.state ItemState.NotShared "the UI does not imply backend delivery"
                ]
        ]
