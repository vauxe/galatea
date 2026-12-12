module Galatea.App.ClientTransitionTests

open Galatea.Core
open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.ClientTestFixture
open System.Collections.Generic
open System.IO
open Galatea.App
open Galatea.App.Common
open Galatea.TestSupport

let private recordOnly record : HistoryTarget = { record = record; entry = None }

let private mainState () =
    ClientState.create (absolutePath "/project") "main"

let private withFocus key region state =
    { state with
        interaction =
            { state.interaction with
                terminal =
                    { state.interaction.terminal with
                        FocusedKey = key
                        FocusedRegion = region
                    }
            }
    }

let private withEditor key editor state =
    { state with
        interaction =
            { state.interaction with
                editors = state.interaction.editors.Add(key, editor)
            }
    }

let private submitMain id (editor: TextEditor) =
    ClientDrafts.submitDraft id "main" (EditorKey.Message "main") editor.Text editor.Version

let private refuseRequest id text =
    note (
        ServerFrame.Problem
            {
                owner = ProblemOwner.Request id
                code = ProblemCode.Refused
                text = text
            }
    )

let private pickSend pick =
    List.pick (function
        | ClientEffect.Send request -> pick request
        | _ -> None)

let private message effects =
    effects
    |> pickSend (function
        | Request.Message value -> Some value
        | _ -> None)

let private session =
    { QueryResponseFixtures.snapshot "s" with
        selector = "main"
        binding.model = "echo"
    }

let private attachSession snapshot =
    receive (ServerFrame.Event(HostEvent.Session snapshot))

let private extraDirectory path access : ExtraDir = { path = path; access = access }

let private resolvingDirectory effects =
    effects
    |> List.pick (function
        | ClientEffect.ResolveExtraDirectory(id, workdir, path, access) -> Some(id, workdir, path, access)
        | _ -> None)

let private historyRequest effects =
    effects
    |> pickSend (function
        | Request.ReadHistory(id,
                              {
                                  view = HistoryReadView.Conversation query
                              }) -> Some(id, query)
        | _ -> None)

let private historyItem position =
    (TestJson.objectValue
        [
            "id", box ("input:" + string position)
            "record", box (string position)
            "sequence", box (position)
            "kind", box ("user")
            "label", box ("Message")
            "text", box ("message " + string position)
            "source", box ("user")
        ])

let private historyPage id boundary cursor positions state =
    let data =
        TestJson.element (
            TestJson.objectValue
                [
                    "snapshot", box (boundary)
                    "entries", box (positions |> List.map historyItem)
                    "cursor", box (cursor)
                ]
        )

    receive (HistoryResponseFixtures.notification "s" (id, data)) state

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "Settings and Setup opened from a Group return to the Session composer"
                <| fun () ->
                    for openAction, closeAction in
                        [
                            ClientAction.OpenPanel PanelKind.Settings, ClientAction.ClosePanel
                            ClientAction.OpenSetup, ClientAction.Escape
                        ] do
                        let initial = mainState ()

                        let group =
                            { initial with
                                active = ActiveSurface.Group "group"
                            }
                            |> withFocus "channel:group:message" FocusRegion.Composer.key

                        let opened = apply openAction group

                        Expect.equal
                            opened.active
                            (ActiveSurface.Session initial.lastSession)
                            "settings switches to the private Session"

                        let closed = apply closeAction opened

                        Expect.equal
                            closed.interaction.terminal.FocusedRegion
                            FocusRegion.Composer.key
                            "closing settings returns to the Session composer region"

                        Expect.equal
                            closed.interaction.terminal.FocusedKey
                            ""
                            "the Group composer key does not leak into the Session"

                testCase "clock advancement leaves pending metadata and presentation alone"
                <| fun () ->
                    let initial = mainState ()

                    let initial =
                        { initial with
                            connection = ConnectionState.Connected
                            metadataRefresh = [ "main" ]
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ((initial.conversations["main"]) |> ConversationState.bind ("session"))
                                )
                        }

                    let next, effects = ClientTransition.update 1234L ClientEvent.Tick initial

                    Expect.equal next.nowMs 1234L "the clock advances"
                    Expect.isEmpty effects "a tick admits no requests"
                    Expect.equal next.metadataRefresh initial.metadataRefresh "metadata remains queued"
                    Expect.isTrue (obj.ReferenceEquals(next.interaction, initial.interaction)) "presentation is reused"

                    let earlier, _ = ClientTransition.update 500L ClientEvent.Tick next
                    Expect.equal earlier.nowMs next.nowMs "the clock is monotonic"

                testCase "composer Tab completes a slash command and a second Tab accepts it"
                <| fun () ->
                    let initial = mainState ()
                    let draft = withEditor (EditorKey.Message "main") (TextEditor("/he")) initial
                    let completed, effects = act ClientAction.ComposerTab draft

                    Expect.equal (ClientState.composerEditor completed).Text "/help" "first Tab completes the name"
                    Expect.isNone completed.panel "completion leaves the panel closed"
                    Expect.isEmpty effects "completion starts no operation"

                    let accepted, effects = act ClientAction.ComposerTab completed
                    Expect.isTrue accepted.interaction.shortcutsOpen "second Tab opens Shortcuts"
                    Expect.isNone accepted.panel "Shortcuts leaves the stack empty"
                    Expect.equal (ClientState.composerEditor accepted).Text "" "acceptance clears the slash draft"
                    Expect.isEmpty effects "Help sends no request"

                    let _, effects = act ClientAction.ComposerTab initial
                    Expect.equal effects [ ClientEffect.FocusNext ] "plain Tab traverses terminal controls"

                testCase "add-dir resolves the draft path and sends it with the first message"
                <| fun () ->
                    Fixtures.withDirectorySync "extra-directory-" (fun directory ->
                        let workdir = HostFilePath.resolveRealPath directory |> Result.defaultWith failtest
                        let docs = Directory.CreateDirectory(Path.Combine(workdir, "project docs")).FullName
                        let alias = Path.Combine(workdir, "alias with spaces")
                        Directory.CreateSymbolicLink(alias, docs) |> ignore

                        let draft, _ =
                            ClientState.create workdir "main"
                            |> typeText "/add-dir"
                            |> act ClientAction.ComposerEnter

                        Expect.equal (ClientState.composerEditor draft).Text "/add-dir " "bare command invites a path"

                        let reading, effects =
                            draft
                            |> typeText "/add-dir --ro alias with spaces"
                            |> act ClientAction.ComposerEnter

                        let id, baseDir, path, access = resolvingDirectory effects

                        Expect.equal
                            (baseDir, path, access)
                            (workdir, "alias with spaces", WorkspaceAccess.ReadOnly)
                            "relative path and access reach the effect"

                        let waiting, waitingEffects =
                            reading |> typeText "first message" |> act ClientAction.ComposerEnter

                        Expect.isEmpty waitingEffects "the first message waits for the draft change"

                        Expect.equal
                            (ClientState.composerEditor waiting).Text
                            "first message"
                            "first message stays editable"

                        let expected = extraDirectory docs WorkspaceAccess.ReadOnly
                        let resolved = LocalPaths.resolveExtraDirectory baseDir path access
                        Expect.equal resolved (Ok expected) "the symbolic link resolves to the canonical directory"

                        let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
                        let homeRelative = "~/" + Path.GetRelativePath(home, docs)

                        Expect.equal
                            (LocalPaths.resolveExtraDirectory baseDir homeRelative access)
                            resolved
                            "home-relative paths resolve"

                        Expect.isError
                            (LocalPaths.resolveExtraDirectory baseDir "missing" access)
                            "missing directories are refused"

                        let updated = waiting |> handle (ClientEvent.ExtraDirectoryResolved(id, resolved))

                        Expect.equal
                            updated.notice
                            (Some $"Added extra directory · {docs} (read-only)")
                            "the footer reports the path and access"

                        Expect.equal
                            (ClientState.conversation updated).setup.extra_dirs
                            (Some [ expected ])
                            "setup keeps the directory"

                        let duplicateRead, duplicateEffects =
                            updated |> act (ClientAction.AddDirectory docs)

                        let duplicateId, _, _, duplicateAccess = resolvingDirectory duplicateEffects
                        Expect.equal duplicateAccess WorkspaceAccess.ReadWrite "access defaults to read-write"

                        let deduped =
                            duplicateRead
                            |> handle (
                                ClientEvent.ExtraDirectoryResolved(
                                    duplicateId,
                                    Ok(extraDirectory docs duplicateAccess)
                                )
                            )

                        Expect.equal
                            (ClientState.conversation deduped).setup.extra_dirs
                            (Some [ expected ])
                            "adding the same path preserves the first access"

                        Expect.equal
                            deduped.notice
                            (Some $"Extra directory already added · {docs} (read-only)")
                            "footer explains the duplicate"

                        let admitted, effects = act ClientAction.ComposerEnter deduped

                        match (message effects).target with
                        | MessageTarget.Selector("main", setup) ->
                            Expect.equal
                                setup.extra_dirs
                                (Some [ expected ])
                                "the initial message carries the draft setup"
                        | target -> failtestf "Expected an initial selector, got %O" target

                        let _, effects = admitted |> act (ClientAction.AddDirectory docs)
                        Expect.isEmpty effects "an in-flight initial admission freezes the draft setup")

                testCase "add-dir binds once using the latest details for the originating Session"
                <| fun () ->
                    let path name = absolutePath ("/extra/" + name)
                    let kept = extraDirectory (path "kept") WorkspaceAccess.ReadOnly
                    let added = extraDirectory (path "added") WorkspaceAccess.ReadWrite
                    let later = extraDirectory (path "later") WorkspaceAccess.ReadOnly

                    let start (directory: ExtraDir) state =
                        let path = directory.path
                        let reading, effects = act (ClientAction.AddDirectory path) state
                        let id, _, _, _ = resolvingDirectory effects
                        reading, ClientEvent.ExtraDirectoryResolved(id, Ok directory)

                    let bind completion state =
                        let pending, effects = update completion state

                        let requests =
                            effects
                            |> List.choose (function
                                | ClientEffect.Send request -> Some request
                                | _ -> None)

                        match requests with
                        | [ Request.Control(id, ControlRequest.Bind("s", binding)) ] -> pending, id, binding.extra_dirs
                        | _ -> failtest "Expected one Bind for the originating Session."

                    let detail =
                        { session with
                            revision = 1L
                            extra_dirs = [ kept ]
                        }

                    let reading, completion =
                        mainState () |> attachSession session |> fst |> start added

                    let binding, id, dirs = reading |> attachSession detail |> fst |> bind completion

                    Expect.equal dirs (Some [ kept; added ]) "a detail update during resolution is included in the Bind"

                    let refused, effects = binding |> act (ClientAction.AddDirectory(path "later"))
                    Expect.isEmpty effects "a second replacement waits for the first Bind"
                    Expect.stringContains refused.notice.Value "still pending" "waiting has a visible reason"

                    let applied =
                        { detail with
                            revision = 2L
                            extra_dirs = [ kept; added ]
                        }

                    let accepted =
                        refused
                        |> attachSession applied
                        |> fst
                        |> note (ServerFrame.Reply(id, HostReply.Accepted(AdmissionKind.Control, "s", "bind", 0L)))

                    let addedPath = path "added"

                    Expect.equal
                        accepted.notice
                        (Some $"Added extra directory · {addedPath} (read-write)")
                        "receipt confirms canonical access"

                    let reading, completion = start later accepted
                    let other, _ = act (ClientAction.NewSession "elsewhere") reading
                    let next, _, dirs = bind completion other
                    Expect.equal dirs (Some [ kept; added; later ]) "the second Bind uses the updated directory list"

                    Expect.equal
                        next.active
                        (ActiveSurface.Session "elsewhere")
                        "directory resolution leaves the new draft selected"

                    Expect.isNone (ClientState.conversation next).setup.extra_dirs "the selected draft stays unchanged"

                testCase "add-dir releases resolution when bound details are missing"
                <| fun () ->
                    let path = absolutePath "/extra/added"

                    let reading, effects =
                        mainState ()
                        |> attachSession session
                        |> fst
                        |> act (ClientAction.AddDirectory path)

                    let id, _, _, access = resolvingDirectory effects

                    let missing =
                        { reading with
                            sessions = reading.sessions.remove (Set.singleton session.session)
                        }

                    let refused, effects =
                        missing
                        |> update (ClientEvent.ExtraDirectoryResolved(id, Ok(extraDirectory path access)))

                    Expect.isEmpty effects "a missing detail sends no request"
                    Expect.isNone refused.interaction.extraDirectoryRead "the resolution slot is released"

                    Expect.equal
                        refused.notice
                        (Some "Wait for Session details before adding an extra directory.")
                        "the notice explains how to retry"

                testCase "add-dir waits for refreshed details after reconnecting"
                <| fun () ->
                    let path = absolutePath "/extra/added"
                    let action = ClientAction.AddDirectory path

                    let reconnecting, effects =
                        mainState ()
                        |> attachSession session
                        |> fst
                        |> handle (ClientEvent.Disconnected "lost")
                        |> update ClientEvent.Reconnected

                    let refresh =
                        effects
                        |> pickSend (function
                            | Request.GetSession(id, "s") -> Some id
                            | _ -> None)

                    Expect.isSome (reconnecting.sessions.detail "s") "the old detail remains visible"

                    let refused, effects = act action reconnecting
                    Expect.isEmpty effects "cached details cannot start a directory resolution"

                    Expect.equal
                        refused.notice
                        (Some "Wait for Session details before adding an extra directory.")
                        "the client waits for its metadata read"

                    let current = { session with revision = 1L }

                    let _, effects =
                        refused
                        |> note (ServerFrame.Reply(refresh, HostReply.SessionDetail current))
                        |> act action

                    let _, _, requested, _ = resolvingDirectory effects
                    Expect.equal requested path "confirmed details allow the retry"

                testCase "add-dir refreshes an offscreen Session after a Bind receipt without details"
                <| fun () ->
                    let addedPath = absolutePath "/extra/added"
                    let laterPath = absolutePath "/extra/later"

                    let reading, effects =
                        mainState ()
                        |> attachSession session
                        |> fst
                        |> act (ClientAction.AddDirectory addedPath)

                    let resolution, _, _, access = resolvingDirectory effects
                    let directory = extraDirectory addedPath access

                    let binding, effects =
                        reading
                        |> apply (ClientAction.NewSession "elsewhere")
                        |> update (ClientEvent.ExtraDirectoryResolved(resolution, Ok directory))

                    let bind =
                        effects
                        |> pickSend (function
                            | Request.Control(id, ControlRequest.Bind("s", _)) -> Some id
                            | _ -> None)

                    let accepted, effects =
                        binding
                        |> receive (ServerFrame.Reply(bind, HostReply.Accepted(AdmissionKind.Control, "s", "bind", 0L)))

                    Expect.equal (accepted.sessions.detail "s") (Some session) "the old detail remains visible"
                    Expect.isFalse (accepted.sessions.confirmed "s") "the receipt makes the old detail stale"

                    let refresh =
                        effects
                        |> pickSend (function
                            | Request.GetSession(id, "s") -> Some id
                            | _ -> None)

                    let current =
                        { session with
                            revision = 1L
                            extra_dirs = [ directory ]
                        }

                    let reply = ServerFrame.Reply(refresh, HostReply.SessionDetail current)
                    let refreshed = accepted |> note reply
                    Expect.equal refreshed.active (ActiveSurface.Session "elsewhere") "background refresh keeps focus"
                    Expect.equal (refreshed.sessions.detail "s") (Some current) "background refresh updates the origin"

                    let returning, effects = act (ClientAction.SelectSession "s") accepted

                    let duplicate =
                        effects
                        |> List.exists (function
                            | ClientEffect.Send(Request.GetSession _) -> true
                            | _ -> false)

                    Expect.isFalse duplicate "returning reuses the pending refresh"

                    let action = ClientAction.AddDirectory laterPath
                    let refused, effects = act action returning
                    Expect.isEmpty effects "another replacement waits for fresh details"

                    Expect.equal
                        refused.notice
                        (Some "Wait for Session details before adding an extra directory.")
                        "the wait is visible after returning to the Session"

                    let reading, effects = refused |> note reply |> act action

                    let resolution, _, _, access = resolvingDirectory effects
                    let later = extraDirectory laterPath access

                    let _, effects =
                        reading |> update (ClientEvent.ExtraDirectoryResolved(resolution, Ok later))

                    let directories =
                        effects
                        |> pickSend (function
                            | Request.Control(_, ControlRequest.Bind("s", binding)) -> Some binding.extra_dirs
                            | _ -> None)

                    Expect.equal
                        directories
                        (Some [ directory; later ])
                        "the replacement retains the offscreen addition"

                testCase "add-dir discards a resolution when the bound working directory changes"
                <| fun () ->
                    let path = absolutePath "/extra/added"

                    let reading, effects =
                        mainState ()
                        |> attachSession session
                        |> fst
                        |> act (ClientAction.AddDirectory path)

                    let id, _, _, access = resolvingDirectory effects

                    let moved =
                        { session with
                            revision = 1L
                            workspace = WorkspaceSnapshot.Dir(absolutePath "/elsewhere", WorkspaceAccess.ReadWrite)
                        }

                    let refused, effects =
                        reading
                        |> attachSession moved
                        |> fst
                        |> update (ClientEvent.ExtraDirectoryResolved(id, Ok(extraDirectory path access)))

                    Expect.isEmpty effects "a changed working directory sends no request"
                    Expect.isNone refused.interaction.extraDirectoryRead "the resolution slot is released"

                    Expect.equal
                        refused.notice
                        (Some "The working directory or Session changed. Run /add-dir again.")
                        "the notice explains how to retry"

                testCase "add-dir drops a bound directory resolution on disconnect"
                <| fun () ->
                    let path = absolutePath "/extra/added"
                    let action = ClientAction.AddDirectory path
                    let reading, effects = mainState () |> attachSession session |> fst |> act action
                    let id, _, _, access = resolvingDirectory effects

                    let completion =
                        ClientEvent.ExtraDirectoryResolved(id, Ok(extraDirectory path access))

                    let disconnected = handle (ClientEvent.Disconnected "lost") reading

                    Expect.isNone disconnected.interaction.extraDirectoryRead "disconnect releases the bound read"

                    Expect.stringContains
                        disconnected.notice.Value
                        "Reconnect before adding an extra directory."
                        "the notice explains how to retry"

                    let _, effects = update completion disconnected
                    Expect.isEmpty effects "the late result cannot bind while disconnected"

                    let retrying, effects =
                        disconnected
                        |> handle ClientEvent.Reconnected
                        |> attachSession { session with revision = 1L }
                        |> fst
                        |> act action

                    let retryId, _, _, _ = resolvingDirectory effects
                    let retried, effects = update completion retrying

                    Expect.isEmpty effects "the old result cannot bind after reconnect"
                    Expect.equal retried.interaction.extraDirectoryRead.Value.id retryId "the new read stays pending"

                testCase "add-dir preserves local draft resolution across disconnect"
                <| fun () ->
                    let path = absolutePath "/extra/added"
                    let reading, effects = mainState () |> act (ClientAction.AddDirectory path)
                    let id, _, _, access = resolvingDirectory effects
                    let directory = extraDirectory path access

                    let updated, effects =
                        reading
                        |> handle (ClientEvent.Disconnected "lost")
                        |> update (ClientEvent.ExtraDirectoryResolved(id, Ok directory))

                    Expect.isEmpty effects "a draft update needs no host request"

                    Expect.equal
                        (ClientState.conversation updated).setup.extra_dirs
                        (Some [ directory ])
                        "the draft retains its directory for the first message"

                testCase "add-dir refuses blind review root Sessions before sending a Bind"
                <| fun () ->
                    let path = absolutePath "/extra/added"
                    let action = ClientAction.AddDirectory path
                    let error = Some "Blind review Sessions cannot mount extra directories."

                    let blindReview =
                        { session with
                            revision = 1L
                            workspace =
                                WorkspaceSnapshot.Worktree(
                                    absolutePath "/project",
                                    "reviewed-tree",
                                    absolutePath "/repo",
                                    "base",
                                    WorktreeState.Sealed,
                                    None,
                                    WorkspaceAccess.ReadOnly
                                )
                        }

                    let initial = mainState () |> attachSession blindReview |> fst
                    Expect.equal (CommandRegistry.reason initial action) error "the slash command shows the restriction"

                    let refused, effects = act action initial
                    Expect.isEmpty effects "the known read-only worktree refuses before path resolution"
                    Expect.equal refused.notice error "direct invocation reports the same reason"

                    let reading, effects = mainState () |> attachSession session |> fst |> act action
                    let id, _, _, access = resolvingDirectory effects

                    let refused, effects =
                        reading
                        |> attachSession blindReview
                        |> fst
                        |> update (ClientEvent.ExtraDirectoryResolved(id, Ok(extraDirectory path access)))

                    Expect.isEmpty effects "updated details refuse the change locally"
                    Expect.equal refused.notice error "updated details report the same reason"

                testCase "add-dir refuses Group, child, closed, primary and full workspaces"
                <| fun () ->
                    let initial = mainState ()

                    let child =
                        { session with
                            parent = Some "parent"
                            root = "parent"
                        }

                    let closed =
                        { session with
                            state = SessionRunState.Closed
                        }

                    let action = ClientAction.AddDirectory "../extra"

                    for state in
                        [
                            { initial with
                                active = ActiveSurface.Group "group"
                            }
                            attachSession child initial |> fst
                            attachSession closed initial |> fst
                        ] do
                        let expected = CommandRegistry.reason state action
                        Expect.isSome expected "command completion advertises the restriction"
                        let refused, effects = act action state
                        Expect.isEmpty effects "the command starts no directory work"
                        Expect.equal refused.notice expected "the action reports the same restriction"

                    let existing =
                        List.init ClientLimits.maxExtraDirs (fun index ->
                            extraDirectory (absolutePath $"/extra/{index}") WorkspaceAccess.ReadWrite)

                    let full =
                        ClientConversations.change
                            "main"
                            (ConversationState.setup
                                { SessionSetup.empty with
                                    extra_dirs = Some existing
                                })
                            initial

                    for path, error in
                        [
                            absolutePath "/project", "is the working directory"
                            absolutePath "/extra/overflow", $"up to {ClientLimits.maxExtraDirs}"
                        ] do
                        let reading, effects = act (ClientAction.AddDirectory path) full
                        let id, _, _, access = resolvingDirectory effects

                        let refused =
                            reading
                            |> handle (ClientEvent.ExtraDirectoryResolved(id, Ok(extraDirectory path access)))

                        Expect.stringContains refused.notice.Value error "the invalid directory is reported"

                        Expect.equal
                            (ClientState.conversation refused).setup.extra_dirs
                            (Some existing)
                            "refusal preserves the draft list"

                testCase "slash pointer acceptance resolves the displayed action instead of the highlighted row"
                <| fun () ->
                    let draft = mainState () |> withEditor (EditorKey.Message "main") (TextEditor "/")

                    let accepted, effects =
                        act (ClientAction.AcceptSlash(ClientAction.OpenPanel PanelKind.Status)) draft

                    Expect.equal
                        (accepted.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "the clicked row opens Status"

                    Expect.equal accepted.selected draft.selected "the highlighted New session command did not run"
                    Expect.equal (ClientState.composerEditor accepted).Text "" "acceptance clears the slash"

                    match effects with
                    | [ ClientEffect.Send(Request.HostStatus(id, None, None)) ] ->
                        Expect.equal
                            (accepted.panel |> Option.bind (PanelRouter.activeRequest accepted))
                            (Some id)
                            "Status owns its host query"
                    | other -> failtestf "Expected a host status query, got %O" other

                testCase "composer Enter accepts a slash command using a repeatable conversation identity"
                <| fun () ->
                    let draft =
                        mainState ()
                        |> withEditor (EditorKey.Message "main") (TextEditor("/new session"))

                    let first, effects = act ClientAction.ComposerEnter draft
                    let replayed, replayEffects = act ClientAction.ComposerEnter draft

                    Expect.notEqual first.selected draft.selected "New session selects a fresh conversation"
                    Expect.equal replayed.selected first.selected "the same snapshot allocates the same identity"
                    Expect.equal replayEffects effects "the same input describes the same effects"

                    Expect.equal
                        (first.interaction.editor (EditorKey.Message "main")).Text
                        ""
                        "acceptance clears the slash"

                    Expect.equal
                        (ClientState.composerEditor draft).Text
                        "/new session"
                        "the input snapshot retains its draft"

                testCase "pasting a multiline slash argument keeps intent and validates before clearing the draft"
                <| fun () ->
                    let attached = mainState () |> attachSession session |> fst

                    let typed = apply (ClientAction.TypeComposerText "/btw ") attached
                    let pasted = apply (ClientAction.PasteComposerText " first\r\nsecond ") typed
                    let _, effects = act ClientAction.ComposerEnter pasted

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.Send(Request.Btw(_, "s", "first\nsecond")) -> true
                        | _ -> false)
                        "the pasted argument is sent as a side question"

                    let literal = apply ClientAction.ComposerDismiss pasted
                    let _, effects = act ClientAction.ComposerEnter literal
                    Expect.equal (message effects).text "/btw  first\nsecond " "Escape sends the literal draft"

                    let whole = apply (ClientAction.PasteComposerText "/btw whole paste") attached
                    let _, effects = act ClientAction.ComposerEnter whole
                    Expect.equal (message effects).text "/btw whole paste" "whole-command paste stays literal"

                    let oversized =
                        apply
                            (ClientAction.PasteComposerText(String('é', ClientLimits.maxQuestionUtf8Bytes / 2 + 1)))
                            typed

                    let kept, effects = act ClientAction.ComposerEnter oversized
                    Expect.isEmpty effects "oversized argument is refused locally"

                    Expect.equal
                        (ClientState.composerEditor kept).Text
                        (ClientState.composerEditor oversized).Text
                        "draft stays intact"

                testCase "side answers, disconnects and late refusals stay with the requesting panel"
                <| fun () ->

                    let attached = mainState () |> attachSession session |> fst

                    let opened, effects = act (ClientAction.AskSideQuestion "private words") attached

                    let id =
                        effects
                        |> pickSend (function
                            | Request.Btw(id, "s", "private words") -> Some id
                            | _ -> None)

                    let other, _ =
                        receive (ServerFrame.Reply(id, HostReply.Btw("elsewhere", "wrong"))) opened

                    Expect.equal
                        other.panel.Value.notice
                        (Some(PanelNotice.Attention Response.mismatch))
                        "same ID on another Session reports a protocol error"

                    Expect.isNone (PanelRouter.activeRequest other other.panel.Value) "panel wait completed"

                    let problem =
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Refused
                                text = "private refusal"
                            }

                    let failed = note problem opened

                    Expect.equal
                        failed.panel.Value.notice
                        (Some(PanelNotice.Attention "private refusal"))
                        "error is in the panel"

                    let closed, effects = act ClientAction.Escape opened
                    Expect.isEmpty effects "Esc sends no cancel"
                    let late = note problem closed
                    Expect.isNone late.panel "dismissed panel stays closed"
                    Expect.equal late.records attached.records "no transcript entry"

                    Expect.isFalse
                        (late.feedback.conditions
                         |> Map.exists (fun _ condition -> condition.text = "private refusal"))
                        "late error does not become shared feedback"

                    let disconnected, _ = update (ClientEvent.Disconnected "lost") opened

                    Expect.isSome disconnected.panel.Value.notice "pending side request reports disconnect"
                    let _, effects = update ClientEvent.Reconnected disconnected

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Btw _) -> true
                             | _ -> false))
                        "no retry"

                testCase "omni acceptance checks current availability and preserves a non-slash draft"
                <| fun () ->
                    let initial =
                        mainState () |> withEditor (EditorKey.Message "main") (TextEditor("unsent"))

                    let query text state =
                        let opened = apply ClientAction.OpenOmniPalette state
                        act (ClientAction.SetOmniEditor(TextEditor text)) opened |> fst

                    let unavailable, effects =
                        query "Stop" initial
                        |> act (ClientAction.AcceptOmni(Some ClientAction.StopAgent))

                    Expect.isEmpty effects "a disabled choice emits no control"
                    Expect.isNone unavailable.interaction.omniPalette "acceptance closes the palette"

                    Expect.equal unavailable.notice (Some "Send a message to start this chat.") "show the reason"

                    Expect.equal (ClientState.composerEditor unavailable).Text "unsent" "keep the original draft"

                    let offline =
                        query
                            "Reconnect"
                            { initial with
                                connection = ConnectionState.Disconnected
                            }

                    let reconnected, effects = act (ClientAction.AcceptOmni None) offline

                    Expect.equal effects [ ClientEffect.Reconnect ] "reconnect is an effect"
                    Expect.isNone reconnected.interaction.omniPalette "accepting reconnect closes the palette"

                    Expect.equal
                        (ClientState.composerEditor reconnected).Text
                        "unsent"
                        "keep the draft through reconnect"

                    let online =
                        { offline with
                            connection = ConnectionState.Connected
                        }

                    let ignored, effects =
                        act (ClientAction.AcceptOmni(Some ClientAction.Reconnect)) online

                    Expect.isEmpty effects "a stale pointer choice cannot reconnect"

                    Expect.isSome
                        ignored.interaction.omniPalette
                        "an unavailable pointer target leaves the palette open"

                testCase "a head that moves back reloads history, ignores an older in-flight page, and keeps the draft"
                <| fun () ->

                    let at head =
                        ClientEvent.Received(ServerFrame.Event(HostEvent.Session { session with head = Some head }))

                    // Inputs on one path: each follows the one before it.
                    let historyPage id (_: int64) (_: string option) (positions: int64 list) state =
                        let messages =
                            positions
                            |> List.mapi (fun index position ->
                                HistoryResponseFixtures.user
                                    "s"
                                    (string position)
                                    (if index = 0 then
                                         None
                                     else
                                         Some(string positions[index - 1]))
                                    position
                                    ("message " + string position))

                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History("s", HistoryResponseFixtures.page messages [] None)
                                )
                            ))
                            state

                    let initial =
                        mainState ()
                        |> withEditor (EditorKey.Message "main") (TextEditor("unsent draft"))

                    let loading, effects = update (at "10") initial
                    let first, _ = historyRequest effects
                    let loaded, _ = historyPage first 10L None [ 5L; 10L ] loading

                    // A head the client has not read starts a read after the newest record it holds.
                    let pending, effects = update (at "15") loaded
                    let stale, query = historyRequest effects
                    Expect.equal query.after (Some 10L) "an unread head reads after the newest record"

                    // The head moving back to a record the client holds is a rewind.
                    let rewound, effects = update (at "5") pending
                    let fresh, query = historyRequest effects
                    Expect.isNone query.after "a rewind reloads the conversation from its head"
                    Expect.isEmpty (ClientState.conversation rewound).items "old records disappear"

                    Expect.equal
                        rewound.interaction.editors[EditorKey.Message "main"].Text
                        "unsent draft"
                        "local editor survives"

                    let ignored, effects = historyPage stale 15L None [ 15L ] rewound

                    Expect.isEmpty effects "the stale page leaves the valid reload in flight"
                    Expect.equal ignored.records rewound.records "the stale page cannot enter the Session record cache"

                    Expect.isFalse
                        ((ClientState.conversation ignored).items.ContainsKey "input:15")
                        "stale page cannot restore the suffix"

                    let restored, _ = historyPage fresh 20L None [ 5L ] ignored

                    Expect.isTrue
                        ((ClientState.conversation restored).items.ContainsKey "input:5")
                        "the kept prefix is loaded"

                    Expect.isFalse
                        ((ClientState.conversation restored).items.ContainsKey "input:10")
                        "the removed suffix stays absent"

                    Expect.isFalse
                        ((ClientState.conversation restored).items.ContainsKey "input:15")
                        "loading the kept prefix cannot bring back the stale page"
                testCase "a new question keeps the conversation reader and its selection in place"
                <| fun () ->
                    let emit snapshot = attachSession snapshot >> fst

                    let state = mainState () |> emit session

                    let snapshot =
                        { session with
                            question =
                                Some
                                    {
                                        id = "question"
                                        kind = QuestionKind.Prompt
                                        text = "Continue?"
                                        options = [ "Yes"; "No" ]
                                    }
                        }

                    let entry =
                        {
                            id = "entry"
                            kind = TranscriptKind.UserMessage
                            summary = TranscriptSummary.plain ""
                            text = String.replicate 10 "Read this line.\n"
                            readFailed = false
                            state = ItemState.Complete
                            complete = true
                            expanded = false
                        }

                    let reader = TranscriptState().SetEntries([ entry ]).Layout(80, 4)

                    let selected =
                        reader.MoveToStart().ToggleKeyboardSelection().MoveCursor(1, true).JumpToLatest()

                    Expect.isSome selected.Selection "the following reader has a selection"
                    Expect.isTrue selected.Follow "selection protection is independent of the scroll lock"

                    for region, reader in
                        [
                            FocusRegion.Conversation, reader
                            FocusRegion.Composer, reader.Scroll(-1)
                            FocusRegion.Composer, selected
                        ] do
                        let viewing =
                            { state with
                                interaction =
                                    { state.interaction with
                                        terminal =
                                            { state.interaction.terminal with
                                                FocusedRegion = region.key
                                            }
                                        readers = Map.ofList [ state.readerKey, reader ]
                                    }
                            }

                        let updated = emit snapshot viewing
                        Expect.isNone updated.panel "no question dock interrupts reading"
                        Expect.equal updated.focusOrigin viewing.focusOrigin "focus stays where the user left it"
                        Expect.isTrue (ClientState.hasQuestions updated) "the footer can still open the question"

                        Expect.equal
                            (updated.interaction.reader updated.readerKey).Selection
                            reader.Selection
                            "selection survives"

                    Expect.equal
                        ((emit snapshot state).panel |> Option.map _.name)
                        (Some PanelKind.Question)
                        "idle composer still opens the question"

                testCase "double Escape previews history and editing cancels the prime"
                <| fun () ->
                    let initial, _ = attachSession session (mainState ())

                    let initial =
                        { initial with
                            connection = ConnectionState.Connected
                        }

                    let primed, effects = act ClientAction.Escape initial
                    Expect.isTrue primed.interaction.backtrackPrimed "first press primes"
                    Expect.isNone primed.panel "first press does not open a view"
                    Expect.isEmpty effects "preview has no destructive effect"
                    let browsing, effects = act ClientAction.Escape primed

                    Expect.equal
                        (browsing.panel |> Option.map _.name)
                        (Some PanelKind.Rewind)
                        "second press opens picker"

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control _) -> true
                             | _ -> false))
                        "browsing never rewinds"

                    let cancelled = apply ClientAction.ClosePanel browsing
                    Expect.isNone cancelled.panel "Escape can leave without changing history"

                    let typed, _ =
                        act (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("draft"))) primed

                    let empty, _ =
                        act (ClientAction.SetEditor(EditorKey.Message "main", TextEditor())) typed

                    let fresh = apply ClientAction.Escape empty
                    Expect.isNone fresh.panel "typing resets the pair"

                    let busy =
                        { initial with
                            sessions =
                                initial.sessions.observe
                                    DetailSource.Read
                                    ({ session with
                                        state = SessionRunState.Running
                                        stepping = true
                                    })
                        }

                    Expect.isFalse (ClientState.canBacktrack busy) "execution owns cancellation"
                    Expect.isFalse (ClientState.canBacktrack typed) "draft is not overwritten"
                testCase "Escape distinguishes a model step from background task execution"
                <| fun () ->
                    let select snapshot =
                        mainState () |> attachSession snapshot |> fst

                    let background =
                        select
                            { session with
                                state = SessionRunState.Running
                                stepping = false
                            }

                    Expect.isFalse (ClientState.executionActive background) "background tasks do not consume Esc"
                    Expect.isTrue (ClientState.canBacktrack background) "rewind is available between model steps"
                    let primed, effects = act ClientAction.Escape background
                    Expect.isEmpty effects "the first Esc does not stop background tasks"
                    Expect.isTrue primed.interaction.backtrackPrimed "the first Esc primes rewind"

                    let stepping =
                        select
                            { session with
                                state = SessionRunState.Waiting
                                stepping = true
                            }

                    Expect.isTrue
                        (ClientState.executionActive stepping)
                        "the step is active while the Session has a question"

                    Expect.isFalse (ClientState.canBacktrack stepping) "rewind cannot run during a step"
                    let _, effects = act ClientAction.Escape stepping

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.Send(Request.Control(_, ControlRequest.Cancel("s", None))) -> true
                        | _ -> false)
                        "Esc cancels the model step"

                testCase "metadata from an old host instance triggers a fresh selected Session read"
                <| fun () ->
                    let old = mainState () |> attachSession session |> fst

                    let cached, noRead = act ClientAction.RefreshSelectedSessionMetadata old
                    Expect.isEmpty noRead "known metadata from the current instance is sufficient"

                    let restarted =
                        { cached with
                            host =
                                Some
                                    {
                                        instance = "restarted-host"
                                        storeId = "fixture"
                                    }
                        }

                    let _, effects = act ClientAction.RefreshSelectedSessionMetadata restarted

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.Send(Request.GetSession(_, target)) -> target = session.session
                        | _ -> false)
                        "the old snapshot cannot satisfy the new host read"

                testCase "reference search returns no candidates for invalid working directories"
                <| fun () ->
                    let missing =
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"))

                    for path in [ ""; " "; "relative/workdir"; missing; missing + "\u0000" ] do
                        Expect.isEmpty
                            (LocalPaths.find path "" System.Threading.CancellationToken.None)
                            "path lookup does not enumerate an invalid directory"

                testCase "external editor completion preserves a newer revision"
                <| fun () ->
                    let initial = mainState ()
                    let key = EditorKey.Message "main"
                    let original = TextEditor "original"
                    let initial = withEditor key original initial
                    let editing, effects = act ClientAction.OpenExternalEditor initial

                    Expect.contains
                        effects
                        (ClientEffect.OpenExternalEditor(
                            ExternalEditTarget.Composer key,
                            original.Version,
                            "original",
                            ".md"
                        ))
                        "the editor captures a draft revision"

                    let newer = original.Replace "newer"
                    let editing = apply (ClientAction.SetEditor(key, newer)) editing

                    let updated, _ =
                        update
                            (ClientEvent.ExternalEditFinished(
                                ExternalEditTarget.Composer key,
                                original.Version,
                                Ok "edited"
                            ))
                            editing

                    Expect.equal (ClientState.composerEditor updated).Text "newer" "a late edit keeps newer typing"

                    Expect.stringContains
                        (defaultArg updated.notice "")
                        "Kept the current draft"
                        "a stale edit has feedback"

                testCase "external editor is disabled by a panel or exit drain"
                <| fun () ->
                    let initial = mainState ()
                    let covered = apply (ClientAction.OpenPanel PanelKind.Close) initial
                    let exiting = apply (ClientAction.SetExiting true) initial

                    for state, reason in
                        [
                            covered, "Close the current panel first."
                            exiting, "Exiting; cannot open external editor."
                        ] do
                        Expect.equal
                            (CommandRegistry.reason state ClientAction.OpenExternalEditor)
                            (Some reason)
                            "command palette reports the restriction"

                        let refused, effects = act ClientAction.OpenExternalEditor state
                        Expect.isEmpty effects "direct dispatch launches no editor"
                        Expect.equal refused.notice (Some reason) "keyboard action reports the same reason"

                testCase "external editor applies CRLF and CR as one LF edit"
                <| fun () ->
                    let key = EditorKey.Message "main"
                    let original = TextEditor "original"

                    let editing, _ =
                        mainState () |> withEditor key original |> act ClientAction.OpenExternalEditor

                    let updated, _ =
                        update
                            (ClientEvent.ExternalEditFinished(
                                ExternalEditTarget.Composer key,
                                original.Version,
                                Ok "first\r\nsecond\rthird\n"
                            ))
                            editing

                    let editor = ClientState.composerEditor updated
                    Expect.equal editor.Text "first\nsecond\nthird\n" "the composer receives LF"
                    Expect.equal (editor.Undo()).Text original.Text "one undo restores the previous draft"

                testCase "project memory uses the selected root workspace and requires an editor"
                <| fun () ->
                    Fixtures.withDirectorySync "memory-command-" (fun directory ->
                        let checkout =
                            Directory.CreateDirectory(Path.Combine(directory, "checkout")).FullName

                        let action = ClientAction.EditProjectMemory
                        let command = CommandRegistry.root |> List.find (fun entry -> entry.name = "memory")
                        Expect.equal command.action action "memory is a primary slash command"

                        let draft =
                            { ClientState.create directory "main" with
                                externalEditorAvailable = true
                            }

                        let dir = WorkspaceSnapshot.Dir(checkout, WorkspaceAccess.ReadWrite)
                        let missing = Path.Combine(directory, "missing")

                        let commonGitDirectory =
                            Directory.CreateDirectory(Path.Combine(directory, ".git")).FullName

                        let worktree path state access =
                            WorkspaceSnapshot.Worktree(
                                path,
                                "worktree",
                                commonGitDirectory,
                                "base",
                                state,
                                None,
                                access
                            )

                        let activeWorktree = worktree checkout WorktreeState.Active

                        let reclaimedWorktree =
                            worktree
                                (Path.Combine(directory, "reclaimed"))
                                WorktreeState.Reclaimed
                                WorkspaceAccess.ReadWrite

                        let bound workspace =
                            draft |> attachSession { session with workspace = workspace } |> fst

                        for state, workspace in
                            [
                                draft, ProjectMemoryWorkspace.Draft directory
                                bound dir, ProjectMemoryWorkspace.Bound checkout
                                bound (WorkspaceSnapshot.Dir(missing, WorkspaceAccess.ReadOnly)),
                                ProjectMemoryWorkspace.Bound missing
                                bound (activeWorktree WorkspaceAccess.ReadWrite),
                                ProjectMemoryWorkspace.Bound directory
                                bound (activeWorktree WorkspaceAccess.ReadOnly), ProjectMemoryWorkspace.Bound checkout
                                bound reclaimedWorktree, ProjectMemoryWorkspace.Bound directory
                            ] do
                            Expect.isNone
                                (CommandRegistry.reason state action)
                                "a fully qualified root workspace enables memory"

                            let _, effects = act action state

                            Expect.contains
                                effects
                                (ClientEffect.EditProjectMemory(state.active.target, workspace))
                                "the effect captures the memory key for the selected workspace"

                        let child =
                            draft
                            |> attachSession
                                { session with
                                    parent = Some "parent"
                                    root = "parent"
                                    workspace = dir
                                }
                            |> fst

                        let group =
                            { draft with
                                active = ActiveSurface.Group "group"
                            }

                        let noEditor =
                            { draft with
                                externalEditorAvailable = false
                            }

                        let worktreeDraft =
                            ClientConversations.change
                                draft.selected
                                (ConversationState.setup
                                    { SessionSetup.empty with
                                        worktree = Some true
                                    })
                                draft

                        Expect.equal
                            (CommandRegistry.reason worktreeDraft action)
                            (Some "Send the first message before editing project memory for this worktree.")
                            "a worktree draft waits for its workspace binding"

                        for state in
                            [
                                child
                                group
                                noEditor
                                bound WorkspaceSnapshot.None
                                bound (WorkspaceSnapshot.Dir("relative", WorkspaceAccess.ReadOnly))
                                worktreeDraft
                            ] do
                            let reason = CommandRegistry.reason state action
                            Expect.isSome reason "the command advertises its restriction"
                            let next, effects = act action state
                            Expect.isEmpty effects "direct action opens no editor"
                            Expect.equal next.notice reason "direct action shows the same restriction")

                testCase "project memory detects a missing editor executable with arguments"
                <| fun () ->
                    Fixtures.withDirectorySync "memory-editor-" (fun directory ->
                        let editor = Path.Combine(directory, "editor")

                        Expect.isFalse
                            (ClientExternalEditor.canLaunch (editor + " --wait"))
                            "the shell does not make a missing editor available"

                        File.WriteAllText(editor, "#!/bin/sh\nexit 0\n")
                        File.SetUnixFileMode(editor, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                        Expect.isTrue
                            (ClientExternalEditor.canLaunch (editor + " --wait"))
                            "an executable with arguments is available")

                testCaseTask "leaving missing project memory empty preserves a write made during editing"
                <| fun () ->
                    Fixtures.withDirectory "memory-editor-" (fun directory ->
                        task {
                            let memory = ProjectMemory.forWorkspace directory directory
                            let written = "added while the editor was open"
                            Expect.equal (memory.Read()) (Ok None) "memory starts missing"

                            let runEditor (initial, _) _ =
                                task {
                                    Expect.equal initial "" "the editor starts with an empty buffer"
                                    Expect.equal (memory.Write written) (Ok()) "another writer creates the file"
                                    return Ok ""
                                }

                            let! result =
                                ClientExternalEditor.runProjectMemory
                                    (Some runEditor)
                                    memory
                                    System.Threading.CancellationToken.None

                            Expect.equal result (Ok "Project memory unchanged.") "closing the empty buffer is a no-op"
                            Expect.equal (memory.Read()) (Ok(Some written)) "the new contents survive"
                        })

                testCase "Context refreshes after Manage tools and keeps its latest read through compaction"
                <| fun () ->

                    let readId effects =
                        effects
                        |> pickSend (function
                            | Request.ReadHistory(id, { view = HistoryReadView.Context }) -> Some id
                            | _ -> None)

                    let attached = mainState () |> attachSession session |> fst

                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Context) attached
                    let initial = readId effects
                    let tools = apply ClientAction.BrowseTools opened

                    Expect.equal
                        (tools.panel |> Option.map _.name)
                        (Some PanelKind.Tools)
                        "the Tools panel covers Context"

                    let returned, effects = act ClientAction.ClosePanel tools
                    let refreshed = readId effects
                    Expect.notEqual refreshed initial "returning from Tools requests a fresh breakdown"

                    let prior, latest, id =
                        ([
                            { session with head = Some "new-head" }
                            { session with
                                head = Some "new-head"
                                binding =
                                    { session.binding with
                                        tools = [ "read" ]
                                    }
                            }
                            { session with
                                head = Some "new-head"
                                binding =
                                    { session.binding with
                                        tools = [ "read" ]
                                    }
                                tokens_charged = 10L
                            }
                         ]
                         |> List.fold
                             (fun (previous, state, id) snapshot ->
                                 let next, effects = attachSession snapshot state
                                 let newer = readId effects
                                 Expect.notEqual newer id "Session changes supersede the outstanding read"
                                 id :: previous, next, newer)
                             ([ initial ], returned, refreshed))

                    let compacting, effects = act (ClientAction.CompactContext None) latest

                    let compact =
                        effects
                        |> pickSend (function
                            | Request.Control(id, ControlRequest.Compact("s", None)) -> Some id
                            | _ -> None)

                    Expect.equal
                        (compacting.panel |> Option.bind (PanelRouter.activeRequest compacting))
                        (Some id)
                        "Compact preserves the active read"

                    let context read value =
                        receive (ServerFrame.Reply(read, HostReply.History("s", HistoryReply.Context value)))
                        >> fst

                    let newest =
                        { QueryResponseFixtures.context with
                            mcp_tools_tokens = 0L
                        }

                    let resolved = context id newest compacting

                    let resolved, _ =
                        receive
                            (ServerFrame.Reply(compact, HostReply.Accepted(AdmissionKind.Control, "s", "compact", 0L)))
                            resolved

                    let final =
                        (resolved, prior)
                        ||> List.fold (fun state old -> context old QueryResponseFixtures.context state)

                    match final.panel with
                    | Some({ state = PanelPage.Context actual } as panel) ->
                        Expect.isNone (PanelRouter.activeRequest final panel) "the Context read is settled"
                        Expect.equal actual (Some newest) "stale reads cannot replace the breakdown"
                    | other -> failtestf "Expected the Context panel, got %O" other

                testCase "reload dispatches a settings request and displays the result"
                <| fun () ->
                    let initial =
                        { mainState () with
                            connection = ConnectionState.Connected
                        }

                    let reload =
                        CommandRegistry.root |> List.find (fun command -> command.name = "reload")

                    let pending, effects = act reload.action initial

                    let id =
                        effects
                        |> pickSend (function
                            | Request.Settings(id, SettingsRequest.Reload) -> Some id
                            | _ -> None)

                    let next, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults))))
                            pending

                    Expect.equal
                        next.feedback.transient
                        (Some "Reloaded MCP servers and Skills.")
                        "reload confirms success"

                testCase "a draft sends its setup with the current directory and keeps profile defaults local"
                <| fun () ->
                    let editor = TextEditor("check the setup")
                    let directory = absolutePath "/project"

                    let setup =
                        { SessionSetup.empty with
                            workdir = Some(AbsolutePath.create (absolutePath "/original"))
                            provider = Some "mock"
                            model = Some "custom"
                            reasoning_effort = Change.Clear
                            max_budget = Some 900L
                            title = Some "Draft"
                            tools = Some []
                        }

                    let initial =
                        mainState ()
                        |> withEditor (EditorKey.Message "main") editor
                        |> ClientConversations.change "main" (ConversationState.setup setup)
                        |> ClientConversations.change
                            "main"
                            (ConversationState.withProfile
                                (Some "review")
                                (Some PermissionMode.Plan)
                                (Some EscalationPolicy.Deny))

                    Expect.equal (ClientState.permissionMode None initial) PermissionMode.Plan "inherited mode"
                    Expect.equal (ClientState.escalation None initial) EscalationPolicy.Deny "inherited escalation"

                    let _, effects = submitMain "send" editor initial

                    let expected =
                        { setup with
                            workdir = Some(AbsolutePath.create directory)
                            profile = Some "review"
                        }

                    Expect.equal
                        (message effects).target
                        (MessageTarget.Selector("main", expected))
                        "only explicit settings are sent"

                    let cleared =
                        ClientConversations.change "main" (ConversationState.withProfile None None None) initial

                    Expect.equal
                        (ClientState.conversation cleared).profileDefaults
                        DraftProfileDefaults.empty
                        "profile cleared"

                    Expect.equal
                        (ClientState.conversation cleared).setup
                        { setup with workdir = None }
                        "other selections survive and draft setup keeps workdir normalized"

                testCase "draft Plan survives message acceptance until the Session binding arrives"
                <| fun () ->
                    let editor = TextEditor("draft kept while changing mode")

                    let initial = mainState () |> withEditor (EditorKey.Message "main") editor

                    let draft = apply ClientAction.TogglePlanMode initial

                    Expect.equal
                        draft.feedback.transient
                        (Some "Permission mode: plan.")
                        "draft mode change has feedback"

                    Expect.equal
                        (ClientState.composerEditor draft).Text
                        editor.Text
                        "switching mode preserves typed text"

                    let pending, effects =
                        ClientDrafts.submitDraft
                            "send"
                            "main"
                            (EditorKey.Message "main")
                            editor.Text
                            editor.Version
                            draft

                    match (message effects).target with
                    | MessageTarget.Selector(_, setup) ->
                        Expect.equal setup.permission_mode (Some PermissionMode.Plan) "Plan goes with the first message"
                    | _ -> failtest "expected the draft target"

                    let accepted, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    "send",
                                    HostReply.Accepted(AdmissionKind.Message, session.session, "input", 1L)
                                )
                            ))
                            pending

                    Expect.equal
                        (ClientState.permissionMode None accepted)
                        PermissionMode.Plan
                        "accepted draft still displays Plan"

                    let observed, _ = attachSession session accepted

                    Expect.equal
                        (ClientState.permissionMode None observed)
                        session.binding.permission_mode
                        "the actual binding takes over"

                    Expect.isNone
                        (ClientState.conversation observed).setup.permission_mode
                        "the draft binding is retired"

                testCase "rewind preparation restores complete input only after acceptance and keeps newer drafts"
                <| fun () ->

                    let initial, _ = attachSession session (mainState ())

                    let initial =
                        { initial with
                            connection = ConnectionState.Connected
                        }
                        |> withFocus "conversation-item" "conversation"

                    let opened = apply (ClientAction.OpenPanel PanelKind.Rewind) initial
                    let preparing, effects = act (ClientAction.RewindPrompt "turn-input") opened

                    let read =
                        effects
                        |> pickSend (function
                            | Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ }) -> Some id
                            | _ -> None)

                    let draft =
                        {
                            input = "turn-input"
                            text = String.replicate 8000 "原文"
                        }

                    let rewinding, effects =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                            ))
                            preparing

                    let control =
                        effects
                        |> pickSend (function
                            | Request.Control(id, ControlRequest.Rewind(_, "turn-input")) -> Some id
                            | _ -> None)

                    Expect.equal
                        (ClientState.composerEditor rewinding).Text
                        ""
                        "loading and submitting do not overwrite input"

                    let typed, _ =
                        act (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("new draft"))) rewinding

                    let accepted, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    control,
                                    HostReply.Accepted(AdmissionKind.Control, "s", "control-record", 20L)
                                )
                            ))
                            typed

                    Expect.equal
                        (ClientState.composerEditor accepted).Text
                        (draft.text + "\n\nnew draft")
                        "exact original and newer draft survive"

                    Expect.isNone accepted.panel "successful edit returns to composer"

                    Expect.equal accepted.focusOrigin.region FocusRegion.Composer "composer receives focus"

                    Expect.isNone (accepted.interaction.focusReturns.surface) "rewind consumes the transcript return"

                    let reopenedPanel = apply (ClientAction.OpenPanel PanelKind.Settings) accepted
                    let returned = apply ClientAction.ClosePanel reopenedPanel
                    Expect.isTrue (ClientState.composerFocused returned) "later panels also return to composer"

                    let closed = apply ClientAction.ClosePanel preparing
                    let reopened = apply (ClientAction.OpenPanel PanelKind.Rewind) closed

                    let ignored, effects =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                            ))
                            reopened

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control _) -> true
                             | _ -> false))
                        "cancelled preparation cannot rewind after reopening"

                    Expect.equal (ClientState.composerEditor ignored).Text "" "cancelled input is not restored"

                    for navigation in
                        [
                            ClientAction.OpenPanel PanelKind.Settings
                            ClientAction.JumpToLatest
                            ClientAction.NewSession "other"
                        ] do
                        let left = apply navigation preparing
                        let returned = apply ClientAction.ClosePanel left

                        let _, effects =
                            update
                                (ClientEvent.Received(
                                    ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                                ))
                                returned

                        Expect.isFalse
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Control _) -> true
                                 | _ -> false))
                            "leaving preparation permanently invalidates the read"

                    let changed, _ =
                        act (ClientAction.SetEditor(EditorKey.Message "main", TextEditor("keep"))) preparing

                    let unchanged, effects =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                            ))
                            changed

                    Expect.isEmpty effects "editing during preparation cancels mutation"
                    Expect.equal (ClientState.composerEditor unchanged).Text "keep" "newer draft stays exact"
                testCase "reference entry and dismissal are complete client transitions"
                <| fun () ->

                    let initial = mainState ()
                    let opened = initial |> apply (ClientAction.InsertComposerText "@")

                    Expect.isSome opened.interaction.reference "typing a marker opens the picker"
                    Expect.isNone opened.panel "the picker leaves the stack empty"

                    Expect.equal
                        (opened.interaction.reference
                         |> Option.map (fun reference -> reference.target, reference.start))
                        (Some("main", 0))
                        "the transition owns the insertion origin"

                    Expect.equal
                        opened.interaction.editors[(EditorKey.Message "main")].Text
                        "@"
                        "the marker is inserted once"

                    let closed = opened |> apply ClientAction.ClosePanel
                    Expect.isNone closed.interaction.reference "every close path clears the origin"

                    Expect.equal
                        closed.interaction.editors[(EditorKey.Message "main")].Text
                        "@"
                        "closing preserves the draft"

                    let quoted =
                        initial
                        |> apply (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("`")))
                        |> apply (ClientAction.InsertComposerText "@")

                    Expect.isNone quoted.panel "a marker inside code is ordinary text"
                    let shell = initial |> apply (ClientAction.InsertComposerText "!")
                    Expect.isTrue (ClientState.conversation shell).shellMode "shell prefix changes the input mode"

                testCase "queued input joins the path after the turn it followed and is not a rewind"
                <| fun () ->

                    let message record state =
                        note (ServerFrame.Event(HostEvent.Message record)) state

                    let at head state =
                        note (ServerFrame.Event(HostEvent.Session { session with head = Some head })) state

                    // M arrives while the step runs (sequence 2), then joins the path after the result (sequence 4).
                    let queued = HistoryResponseFixtures.queuedUser "s" "m" 2L "while working"

                    let state =
                        mainState ()
                        |> at "u"
                        |> message (HistoryResponseFixtures.user "s" "u" None 1L "start")
                        |> message queued
                        |> message (
                            HistoryResponseFixtures.assistant
                                "s"
                                "a"
                                (Some "u")
                                3L
                                ""
                                [ HistoryResponseFixtures.call "c" "run" "{}" ]
                        )
                        |> message (
                            HistoryResponseFixtures.finished
                                "s"
                                "r"
                                (Some "a")
                                4L
                                "c"
                                (HistoryResponseFixtures.outcome OutcomeKind.Returned "ok")
                        )
                        |> at "r"
                        |> message (HistoryResponseFixtures.user "s" "m" (Some "r") 2L "while working")
                        |> at "m"

                    Expect.equal
                        (state.records["s"] |> SessionRecords.chain |> List.map _.id)
                        [ "u"; "a"; "r"; "m" ]
                        "the path follows parents, not arrival sequences"

                    Expect.isFalse
                        (ClientState.headRewound { session with head = Some "m" } state)
                        "attaching queued input is not a rewind"

                    Expect.isTrue
                        (state.conversations["main"].items.ContainsKey "input:m")
                        "the conversation keeps its rows"

                    Expect.isTrue
                        (ClientState.headRewound { session with head = Some "u" } state)
                        "a head that a held message follows is a rewind"

                testCase "a live branch change drops the abandoned records and rows"
                <| fun () ->

                    let message record state =
                        note (ServerFrame.Event(HostEvent.Message record)) state

                    let state =
                        mainState ()
                        |> note (ServerFrame.Event(HostEvent.Session { session with head = Some "x" }))
                        |> message (HistoryResponseFixtures.user "s" "x" None 1L "kept")
                        |> message (HistoryResponseFixtures.user "s" "y" (Some "x") 2L "abandoned")
                        // Another window rewound to x and continued with n while this one was away.
                        |> message (HistoryResponseFixtures.user "s" "n" (Some "x") 3L "newer")

                    Expect.equal
                        (state.records["s"] |> SessionRecords.chain |> List.map _.id)
                        [ "x"; "n" ]
                        "the newest branch is the path"

                    Expect.isFalse (state.conversations["main"].items.ContainsKey "input:y") "the abandoned row is gone"
                    Expect.isTrue (state.conversations["main"].items.ContainsKey "input:n") "the newer row is shown"

                testCase "newest-first history repair preserves live tasks and resumes at the published cursor"
                <| fun () ->
                    let push event = receive (ServerFrame.Event event)

                    let head revision position =
                        push (
                            HostEvent.Session
                                { session with
                                    revision = revision
                                    head = Some(string position)
                                }
                        )

                    let repair revision position state =
                        let offline = handle (ClientEvent.Disconnected "connection closed") state
                        let online = handle ClientEvent.Reconnected offline
                        head revision position online

                    let page snapshot messages tasks cursor (state, effects) =
                        let id, _ = historyRequest effects

                        let data =
                            {
                                snapshot = Some snapshot
                                messages = messages
                                tasks = tasks
                                cursor = cursor
                            }

                        receive (ServerFrame.Reply(id, HostReply.History("s", HistoryReply.Conversation data))) state

                    let user position =
                        let parent = if position = 1L then None else Some(string (position - 1L))
                        HistoryResponseFixtures.user "s" (string position) parent position "record"

                    let spec = HistoryResponseFixtures.call "call" "shell" "{}"
                    let assistant = HistoryResponseFixtures.assistant "s" "2" (Some "1") 2L "" [ spec ]
                    let started = HistoryResponseFixtures.started "s" "3" (Some "2") 3L spec.id "task"

                    let waiting =
                        HistoryResponseFixtures.task "s" "task" spec.id "shell" TaskRunState.Waiting

                    let outcome = HistoryResponseFixtures.outcome OutcomeKind.Returned "live completion"

                    let settled =
                        { waiting with
                            state = TaskRunState.Done outcome
                        }

                    let initial =
                        ClientState.create "/project" "main"
                        |> head 1L 1L
                        |> page 1L [ user 1L ] [] None
                        |> fst
                        |> ClientConversations.add
                            "main"
                            (ClientConversations.item
                                "local"
                                ItemKind.Notice
                                "Local"
                                ""
                                ClientItemSource.Local
                                ItemState.None)
                        |> withEditor (EditorKey.Message "main") (TextEditor "unsent draft")

                    for newest in [ 3L; 35L ] do
                        let newer = List.init (int newest - 3) (fun index -> newest - int64 index)

                        let published =
                            (repair 2L newest initial, newer)
                            ||> List.fold (fun state position ->
                                page newest [ user position ] [] (Some(string position)) state)

                        let partial, effects = page newest [ started ] [ waiting ] (Some "3") published

                        Expect.isFalse
                            (partial.records["s"].messages.ContainsKey "3")
                            "a short batch waits for its older page"

                        let live, _ = push (HostEvent.Task settled) partial

                        let remaining =
                            if newer.IsEmpty then
                                live, effects
                            else
                                Expect.isTrue
                                    (live.records["s"].messages.ContainsKey(string newest))
                                    "the bounded batch already published the head"

                                let resumed = repair 3L newest live
                                let _, query = historyRequest (snd resumed)
                                Expect.equal query.after (Some 1L) "repair keeps its initial lower bound"
                                Expect.equal query.cursor (Some "4") "retry skips the published batch"
                                page newest [ started ] [ waiting ] (Some "3") resumed

                        let completed, _ = page newest [ assistant ] [] None remaining
                        let view = ClientState.conversation completed

                        let expected =
                            [ "input:1"; "call:2/call" ]
                            @ (newer |> List.rev |> List.map (fun position -> $"input:{position}"))
                            @ [ "local" ]

                        Expect.equal
                            (Seq.toList view.timeline.Order)
                            expected
                            "rows appear once in order before the existing local tail"

                        Expect.equal
                            view.items["call:2/call"].text
                            "live completion"
                            "the retained page cannot regress the Task"

                        Expect.equal view.historyThrough (Some newest) "the watermark covers the completed gap"
                        Expect.isNone view.historyRepair "the repair cursor retires"
                        Expect.equal (ClientState.composerEditor completed).Text "unsent draft" "the draft stays intact"

                testCase "cut tool output is partial and history restores the Calls of its tasks"
                <| fun () ->
                    let cut =
                        { HistoryResponseFixtures.outcome OutcomeKind.Returned "first 4 KiB" with
                            complete = false
                        }

                    let assistant =
                        HistoryResponseFixtures.assistant
                            "s"
                            "a"
                            None
                            1L
                            ""
                            [
                                HistoryResponseFixtures.call "c1" "run" "{}"
                                HistoryResponseFixtures.call "c2" "run" "{}"
                            ]

                    let items =
                        RecordProjection.items
                            [ assistant; HistoryResponseFixtures.finished "s" "r" (Some "a") 2L "c1" cut ]
                            []

                    Expect.equal
                        (items |> List.find (fun item -> item.id = "call:a/c1") |> _.availability)
                        (Some ContentAvailability.Chunked)
                        "a cut result is not exact"

                    let initial, effects =
                        update
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session { session with head = Some "a" })))
                            (mainState ())

                    let id, _ = historyRequest effects

                    let waiting = HistoryResponseFixtures.task "s" "t2" "c2" "run" TaskRunState.Waiting

                    let loaded, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History("s", HistoryResponseFixtures.page [ assistant ] [ waiting ] None)
                                )
                            ))
                            initial

                    Expect.equal
                        (ClientState.call "s" (CallRef.Call "a/c2") loaded |> Option.map _.state)
                        (Some CallRunState.Blocked)
                        "a task waiting for approval restores its Call from history"

                testCase "reused provider call IDs keep task outcomes and approval in their issuing turns"
                <| fun () ->
                    let call = HistoryResponseFixtures.call "same" "run" "{}"
                    let oldTurn = HistoryResponseFixtures.assistant "s" "old" None 1L "" [ call ]

                    let reply =
                        HistoryResponseFixtures.started "s" "reply" (Some "old") 2L "same" "old-task"

                    let newTurn =
                        HistoryResponseFixtures.assistant "s" "new" (Some "reply") 3L "" [ call ]

                    let outcome = HistoryResponseFixtures.outcome OutcomeKind.Returned "older result"

                    let oldTask =
                        HistoryResponseFixtures.task "s" "old-task" "same" "run" (TaskRunState.Done outcome)

                    let newTask =
                        HistoryResponseFixtures.task "s" "new-task" "same" "run" TaskRunState.Waiting

                    let state, effects =
                        ClientState.create "/project" "main"
                        |> update (
                            ClientEvent.Received(
                                ServerFrame.Event(HostEvent.Session { session with head = Some "new" })
                            )
                        )

                    let id, _ = historyRequest effects

                    let state =
                        state
                        |> note (
                            ServerFrame.Reply(
                                id,
                                HostReply.History(
                                    "s",
                                    HistoryResponseFixtures.page [ oldTurn; reply; newTurn ] [ oldTask; newTask ] None
                                )
                            )
                        )

                    let view = ClientState.conversation state

                    Expect.equal
                        view.items["call:old/same"].text
                        "older result"
                        "the retained reply owns the older outcome"

                    Expect.equal
                        view.items["call:new/same"].state
                        ItemState.Blocked
                        "the current item uses the waiting task"

                    Expect.equal
                        (ClientState.call "s" (CallRef.Call "old/same") state |> Option.bind _.result)
                        (Some "older result")
                        "Call details use the exact task"

                    Expect.isNone
                        (ClientState.userApprovalCall "old/same" state)
                        "a settled Call cannot authorize the newer task"

                    Expect.isSome (ClientState.userApprovalCall "new/same" state) "the question names the waiting Call"

                testCase "live tool results and reused call IDs agree with replaying the retained chain"
                <| fun () ->
                    let spec = HistoryResponseFixtures.call "same" "run" "{}"
                    let first = HistoryResponseFixtures.assistant "s" "first" None 1L "" [ spec ]

                    let started =
                        HistoryResponseFixtures.started "s" "started" (Some "first") 2L "same" "old-task"

                    let second =
                        HistoryResponseFixtures.assistant "s" "second" (Some "started") 3L "" [ spec ]

                    let outcome = HistoryResponseFixtures.outcome OutcomeKind.Returned "older result"

                    let old =
                        HistoryResponseFixtures.task "s" "old-task" "same" "run" (TaskRunState.Done outcome)

                    let current =
                        HistoryResponseFixtures.task "s" "new-task" "same" "run" TaskRunState.Waiting

                    let receive event state =
                        update (ClientEvent.Received(ServerFrame.Event event)) state |> fst

                    let state =
                        ClientState.create "/project" "main"
                        |> receive (HostEvent.Session { session with head = Some "first" })
                        |> receive (HostEvent.Message first)
                        |> receive (HostEvent.Message started)
                        |> receive (HostEvent.Message second)
                        |> receive (HostEvent.Task current)
                        |> receive (HostEvent.Task old)

                    let expected =
                        RecordProjection.items [ first; started; second ] [ current; old ]
                        |> List.map (fun item -> item.id, (item.state, item.text))
                        |> Map.ofList

                    let actual =
                        (ClientState.conversation state).items
                        |> Map.map (fun _ item -> item.state, item.text)

                    Expect.equal actual expected "each incremental update preserves the full projection"

                testCase "leaving a shared host with running work asks whether to keep or stop it"
                <| fun () ->

                    let attached state =
                        state
                        |> note (
                            ServerFrame.Event(
                                HostEvent.Host
                                    {
                                        instance = session.instance
                                        storeId = "fixture"
                                    }
                            )
                        )
                        |> note (
                            ServerFrame.Event(
                                HostEvent.Session
                                    { session with
                                        state = SessionRunState.Running
                                    }
                            )
                        )

                    let shared = mainState () |> attached

                    let asked, effects = act ClientAction.Quit shared

                    Expect.equal
                        (asked.panel |> Option.map _.name)
                        (Some PanelKind.Leave)
                        "running work opens the prompt"

                    Expect.isFalse (List.contains ClientEffect.Quit effects) "the prompt does not quit yet"

                    let _, kept =
                        act (ClientAction.PanelGesture(asked.panel.Value.scope, [ ClientAction.Leave false ])) asked

                    Expect.equal kept [ ClientEffect.Quit ] "keeping the work only leaves"

                    let _, stopped =
                        act (ClientAction.PanelGesture(asked.panel.Value.scope, [ ClientAction.Leave true ])) asked

                    Expect.equal
                        stopped
                        [ ClientEffect.QuitAgent true ]
                        "the client shuts down the host to stop background tasks before leaving"

                    let idle =
                        shared
                        |> note (
                            ServerFrame.Event(
                                HostEvent.Session
                                    { session with
                                        state = SessionRunState.Idle
                                    }
                            )
                        )

                    let _, quiet = act ClientAction.Quit idle
                    Expect.equal quiet [ ClientEffect.Quit ] "without running work the client leaves directly"

                testCase "an excerpt reaches the draft after the Item panel returns to a covered page"
                <| fun () ->

                    let item =
                        mainState ()
                        |> apply (ClientAction.OpenPanel PanelKind.Close)
                        |> apply (ClientAction.OpenPanel PanelKind.Item)

                    let quoted =
                        item
                        |> apply (
                            ClientAction.PanelGesture(
                                item.panel.Value.scope,
                                [ ClientAction.ClosePanel; ClientAction.InsertComposerText "> excerpt\n" ]
                            )
                        )

                    Expect.equal (quoted.panel |> Option.map _.name) (Some PanelKind.Close) "the covered page returns"
                    Expect.equal (ClientState.composerEditor quoted).Text "> excerpt\n" "the action inserts the excerpt"

                    let typed =
                        quoted
                        |> apply ClientAction.ClosePanel
                        |> apply ClientAction.OpenShortcuts
                        |> apply (ClientAction.TypeComposerText "!")

                    Expect.equal
                        (ClientState.composerEditor typed).Text
                        "> excerpt\n!"
                        "typing dismisses inline help and preserves the editing key"

                    Expect.isFalse typed.interaction.shortcutsOpen "the inline tray closes on editing"

                testCase "reference completion retains matching paths during debounce and replaces them on reply"
                <| fun () ->

                    let initial =
                        mainState ()
                        |> update (
                            ClientEvent.Act(ClientAction.SetEditor(EditorKey.Message "main", TextEditor("see ")))
                        )
                        |> fst

                    let typeText part =
                        update (ClientEvent.Act(ClientAction.TypeComposerText part))

                    let tray state =
                        let palette = TerminalTheme.createForBackground None

                        let view =
                            ComposerTray.referenceView palette 60 state.interaction.reference.Value state ignore

                        let buffer = ClientAvatarFixture.draw 60 6 view
                        [ for row in 0..5 -> buffer.RowText row ] |> String.concat "\n"

                    let search query delay =
                        function
                        | [ ClientEffect.SearchPaths(id, directory, actual, delayMs) ] ->
                            Expect.equal directory (absolutePath "/project") "search uses the conversation directory"
                            Expect.equal actual query "search uses the current token"
                            Expect.equal delayMs delay "search uses the expected delay"
                            id
                        | effects -> failtestf "Expected one local search effect, got %O" effects

                    let opened, opening = initial |> typeText "@"
                    let openingId = search "" 0 opening
                    Expect.stringContains (tray opened) "Searching paths…" "the first path search is pending"

                    let opened, _ =
                        opened
                        |> update (ClientEvent.PathsFound(openingId, [ "src/Net.fs"; "docs/Note.md" ]))

                    let first, firstEffects = opened |> typeText "n"
                    let firstId = search "n" 120 firstEffects
                    let typed, typingEffects = first |> typeText "o"
                    let typedId = search "no" 120 typingEffects

                    let stale, _ = typed |> update (ClientEvent.PathsFound(firstId, [ "old.txt" ]))

                    Expect.equal
                        (ComposerTray.referenceCandidates stale)
                        [ "docs/Note.md" ]
                        "the retained paths are filtered by the current query, ignoring stale replies"

                    Expect.stringContains (tray stale) "docs/Note.md" "the retained match is visible before the reply"
                    Expect.isFalse ((tray stale).Contains "Searching paths…") "the match takes the place of status text"

                    let unmatched, unmatchedEffects = stale |> typeText "z"
                    let unmatchedId = search "noz" 120 unmatchedEffects
                    let late, _ = unmatched |> update (ClientEvent.PathsFound(typedId, []))
                    let pending = tray late
                    Expect.stringContains pending "Searching paths…" "stale replies leave the current search pending"
                    Expect.isFalse (pending.Contains "No matching paths") "an empty cached filter is provisional"

                    let settled, _ = late |> update (ClientEvent.PathsFound(unmatchedId, []))

                    Expect.stringContains
                        (tray settled)
                        "No matching paths"
                        "the current empty result settles the search"

                    for accept in [ ClientAction.ComposerEnter; ClientAction.ComposerTab ] do
                        let completed, effects = update (ClientEvent.Act accept) stale
                        Expect.isEmpty effects "the retained candidate can be accepted before the reply"

                        Expect.equal
                            (ClientState.composerEditor completed).Text
                            "see @docs/Note.md "
                            "inserts the visible path"

                    let empty, _ = typed |> update (ClientEvent.PathsFound(typedId, []))

                    let refreshed, refreshEffects =
                        empty |> update (ClientEvent.Act ClientAction.ComposerEnter)

                    let refreshId = search "no" 0 refreshEffects
                    Expect.notEqual refreshId typedId "refresh owns a new search"

                    Expect.stringContains
                        (tray refreshed)
                        "Searching paths…"
                        "refresh marks an empty cache pending again"

                    let moved, _ =
                        refreshed
                        |> update (ClientEvent.Act(ClientAction.SetBinding(Some(absolutePath "/other"), None, None)))

                    let wrongDirectory, _ =
                        moved |> update (ClientEvent.PathsFound(refreshId, [ "old.txt" ]))

                    Expect.isEmpty
                        (ComposerTray.referenceCandidates wrongDirectory)
                        "directory changes retire the search"

                    let switchedTray, _ =
                        refreshed
                        |> update (ClientEvent.Act ClientAction.OpenShortcuts)
                        |> fst
                        |> update (ClientEvent.PathsFound(refreshId, [ "docs/note.txt"; "notes/" ]))

                    Expect.equal
                        switchedTray.interaction.shortcutsOpen
                        true
                        "a late reference reply cannot replace Shortcuts"

                    Expect.isNone switchedTray.interaction.reference "only one tray owns the composer"

                    let found, _ =
                        refreshed
                        |> update (ClientEvent.PathsFound(refreshId, [ "docs/note.txt"; "notes/" ]))

                    Expect.equal
                        (ComposerTray.referenceCandidates found)
                        [ "docs/note.txt"; "notes/" ]
                        "current paths are offered"

                    let completed, effects =
                        found
                        |> update (ClientEvent.Act(ClientAction.CompleteReference(refreshId, "docs/note.txt")))

                    Expect.isEmpty effects "completion needs no host request"

                    Expect.equal
                        completed.interaction.editors[EditorKey.Message "main"].Text
                        "see @docs/note.txt "
                        "the typed query is replaced by the path"

                    Expect.isNone completed.panel "the picker closes"
                    Expect.isNone completed.interaction.reference "the insertion origin is consumed"

                testCase "reference completion restores the covered docked gate"
                <| fun () ->

                    let initial = mainState ()

                    for kind in [ PanelKind.Question; PanelKind.Rename; PanelKind.Rewind; PanelKind.Close ] do
                        let gate = apply (ClientAction.OpenPanel kind) initial

                        let picker, effects = act (ClientAction.TypeComposerText "@") gate

                        let searchId =
                            effects
                            |> List.pick (function
                                | ClientEffect.SearchPaths(id, _, _, _) -> Some id
                                | _ -> None)

                        Expect.equal picker.panel gate.panel "the gate retains its page identity and state"

                        Expect.equal picker.coveredPanels gate.coveredPanels "references leave the covered stack alone"

                        let dismissed = apply ClientAction.ComposerDismiss picker
                        Expect.equal dismissed.panel gate.panel "Esc preserves the original gate"

                        let available = handle (ClientEvent.PathsFound(searchId, [ "doc.txt" ])) picker

                        let completed = apply ClientAction.ComposerEnter available
                        Expect.equal completed.panel gate.panel "completion preserves the original gate"

                        Expect.equal
                            (ClientState.composerEditor completed).Text
                            "@doc.txt "
                            "the selected path is inserted"

                testCase "local path search is relative, case-insensitive, and skips generated directories"
                <| fun () ->
                    let root =
                        System.IO.Path.Combine(
                            System.IO.Path.GetTempPath(),
                            "galatea-paths-" + Guid.NewGuid().ToString "N"
                        )

                    try
                        for path in [ "src/Note.fs"; "node_modules/note.js"; ".git/note"; "notes/a.txt" ] do
                            let file = System.IO.Path.Combine(root, path)

                            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName file |> nonNull)
                            |> ignore

                            System.IO.File.WriteAllText(file, "")

                        Expect.equal
                            (LocalPaths.find root "note" System.Threading.CancellationToken.None)
                            [ "notes/"; "notes/a.txt"; "src/Note.fs" ]
                            "matches are relative and generated directories are not searched"

                        Expect.isEmpty
                            (LocalPaths.find
                                (System.IO.Path.Combine(root, "missing"))
                                ""
                                System.Threading.CancellationToken.None)
                            "a missing directory lists nothing"
                    finally
                        System.IO.Directory.Delete(root, true)

                testCase "search reveal and return preserve the originating panel and draft without host callbacks"
                <| fun () ->

                    let initial, _ = attachSession session (mainState ())

                    let opened =
                        initial
                        |> apply (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("unsent")))
                        |> apply (ClientAction.OpenPanel PanelKind.Hub)

                    let revealed =
                        opened
                        |> apply (ClientAction.RevealSearchResult(recordOnly (RecordId.create "record")))

                    Expect.isNone revealed.panel "revealing closes the panel"

                    Expect.isSome (revealed.interaction.focusReturns.search) "return state is captured atomically"

                    let returned = revealed |> apply ClientAction.ReturnToSearch

                    Expect.equal
                        (returned.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "return restores the source panel"

                    Expect.isNone (returned.interaction.focusReturns.search) "return state is consumed"

                    Expect.equal
                        returned.interaction.editors[(EditorKey.Message "main")].Text
                        "unsent"
                        "navigation preserves the draft"

                    let switched =
                        revealed
                        |> apply (ClientAction.NewSession "other")
                        |> apply ClientAction.ReturnToSearch

                    Expect.equal switched.selected "other" "an obsolete return cannot switch a new conversation"
                    Expect.isNone switched.panel "an obsolete return cannot restore another panel"

                testCase "ended Session admission preserves the composer across submission paths"
                <| fun () ->
                    let state = mainState ()

                    let state, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { session with
                                            state = SessionRunState.Closed
                                        }
                                )
                            ))
                            state

                    let state, _ =
                        act (ClientAction.SetEditor((EditorKey.Message "main"), TextEditor("keep this draft"))) state

                    for rejected, effects in
                        [
                            act ClientAction.ComposerEnter state
                            ClientDrafts.beginMessage
                                state.selected
                                "direct"
                                "keep this draft"
                                MessageOrigin.Composer
                                state
                        ] do
                        Expect.isEmpty effects "ended Sessions never send a message"

                        Expect.equal
                            rejected.interaction.editors[(EditorKey.Message "main")].Text
                            "keep this draft"
                            "refusal preserves the draft"

                        Expect.isSome (CommandRegistry.messageReason rejected) "the hint shares the admission rule"

                testCase "reconnect handles deleted sessions and racing detail reads"
                <| fun () ->

                    let seeded, _ = attachSession session (mainState ())

                    let seeded, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Reply("not-pending", HostReply.Deleted("s", 1))))
                            seeded

                    Expect.isTrue (seeded.sessions.entries.ContainsKey "s") "foreign deletion has no authority"
                    let offline = handle (ClientEvent.Disconnected "gap") seeded
                    let connected, refresh = update ClientEvent.Reconnected offline
                    let waiting, more = update ClientEvent.Tick connected

                    let id =
                        refresh @ more
                        |> pickSend (function
                            | Request.GetSession(id, "s") -> Some id
                            | _ -> None)

                    Expect.isNone
                        (ClientState.desiredSubscription waiting)
                        "known IDs await lookup before reconnect subscribes"

                    let missing =
                        {
                            owner = ProblemOwner.Request id
                            code = ProblemCode.NotFound
                            text = "Session is unavailable."
                        }

                    let greeted, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Host
                                        {
                                            storeId = "fixture"
                                            instance = session.instance

                                        }
                                )
                            ))
                            waiting

                    let failed, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    { missing with
                                        code = ProblemCode.Unavailable
                                    }
                            ))
                            greeted

                    Expect.isNone
                        (ClientState.desiredSubscription failed)
                        "temporary failure keeps the subscription paused"

                    let retrying, effects = act ClientAction.RefreshSelectedSessionMetadata failed

                    let retry =
                        effects
                        |> pickSend (function
                            | Request.GetSession(id, "s") -> Some id
                            | _ -> None)

                    let refreshed, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Reply(retry, HostReply.SessionDetail(session))))
                            retrying

                    Expect.equal
                        (ClientState.desiredSubscription refreshed)
                        (Some "s")
                        "same-host retry restores subscription"

                    let removed = handle (ClientEvent.Received(ServerFrame.Problem missing)) waiting
                    Expect.isFalse (removed.sessions.entries.ContainsKey "s") "deleted detail removed"
                    Expect.isFalse (removed.conversations.ContainsKey "main") "deleted view retired"
                    Expect.isNone (ClientState.conversation removed).session "selection is a new draft"
                    Expect.notEqual removed.selected "main" "fresh selector"

                    let latest =
                        { session with
                            revision = 2L
                            title = Some "latest"
                            head = Some "new-head"
                        }

                    let active, _ = attachSession latest waiting

                    let result, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(id, HostReply.SessionDetail({ session with revision = 1L }))
                            ))
                            active

                    let retained = handle (ClientEvent.Received(ServerFrame.Problem missing)) active

                    Expect.equal
                        (retained.sessions.detail "s").Value
                        latest
                        "an intervening publication supersedes an old not_found"

                    Expect.isFalse (retained.pending.ContainsKey id) "the stale error settles the read"

                    let readFirst, _ =
                        update (ClientEvent.Received(ServerFrame.Reply(id, HostReply.SessionDetail(latest)))) waiting

                    let confirmed, _ = attachSession session readFirst

                    Expect.equal
                        (confirmed.sessions.detail "s").Value
                        latest
                        "an older subscription baseline preserves the newer read"

                    Expect.isTrue (confirmed.sessions.live "s") "baseline still confirms the live subscription"

                    Expect.equal (result.sessions.detail "s").Value latest "late detail cannot roll back title or head"
                    Expect.isFalse (result.pending.ContainsKey id) "stale receipt still completes the read"

                testCase "unchanged long title closes without renaming"
                <| fun () ->
                    let title = String('x', 4097)
                    let state = mainState ()

                    let state, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { session with
                                            title = Some(title.Substring(0, 4096))
                                        }
                                )
                            ))
                            state

                    let opened = apply (ClientAction.OpenPanel PanelKind.Rename) state

                    let closed, effects =
                        act (ClientAction.PanelGesture(opened.panel.Value.scope, [ ClientAction.RenameSession ])) opened

                    Expect.isNone closed.panel "Enter closes the unchanged editor"

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Rename _) -> true
                             | _ -> false))
                        "no write"

                testCase "a newer metadata response survives an older intervening live snapshot"
                <| fun _ ->
                    let initial = mainState ()

                    let seeded, _ = attachSession session initial

                    let offline, _ = update (ClientEvent.Disconnected "gap") seeded

                    let reconnect, requests = update ClientEvent.Reconnected offline

                    let id =
                        requests
                        |> pickSend (function
                            | Request.GetSession(id, _) -> Some id
                            | _ -> None)

                    let live =
                        { session with
                            state = SessionRunState.Running
                        }

                    let withLive, _ = attachSession live reconnect

                    let newest =
                        { live with
                            revision = live.revision + 1L
                            state = SessionRunState.Closed
                        }


                    let updated, _ =
                        update (ClientEvent.Received(ServerFrame.Reply(id, HostReply.SessionDetail(newest)))) withLive

                    Expect.equal
                        (updated.sessions.detail "s").Value.state
                        SessionRunState.Closed
                        "a live event does not cancel a fresher query"

                testCase "disconnect labels provisional output as incomplete and committed text replaces it"
                <| fun _ ->
                    let initial = mainState ()

                    let seeded, _ = attachSession session initial

                    let streamed, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("s", Some "turn", false, "before"))))
                            seeded

                    let offline, _ = update (ClientEvent.Disconnected "lost") streamed

                    let partial = offline.conversations["main"].items["stream:turn"]
                    Expect.equal partial.availability (Some ContentAvailability.Partial) "loss is explicit"
                    Expect.stringContains partial.label "incomplete" "the visible label identifies the gap"
                    let online = handle ClientEvent.Reconnected offline

                    let late, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("s", Some "turn", false, "after"))))
                            online

                    Expect.equal
                        late.conversations["main"].items[partial.id].text
                        "before"
                        "disjoint fragments are not joined"

                    let complete, _ =
                        update
                            (ClientEvent.Received(HistoryResponseFixtures.reply "s" "turn" 10L "before missing after"))
                            late

                    Expect.equal
                        complete.conversations["main"].items[partial.id].text
                        "before missing after"
                        "retained reply repairs the gap"

                    Expect.equal
                        complete.conversations["main"].items[partial.id].label
                        "Assistant"
                        "incomplete warning clears with confirmation"

                testCase "typed Session filters round-trip with explicit wire defaults"
                <| fun _ ->
                    let decode raw =
                        match Protocol.decode 4096 raw with
                        | Ok(Request.Sessions(_, query)) -> query
                        | result -> failtestf "Expected typed Sessions query: %O" result

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"request","id":"defaults","op":"session.list","args":{"include_ended":false,"attention_only":false}}"""
                        ))
                        SessionsQuery.empty
                        "omitted filters use documented defaults"

                    for name in [ "query"; "cursor" ] do
                        Expect.equal
                            (Protocol.decode
                                4096
                                (sprintf
                                    """{"v":%d,"type":"request","op":"session.list","id":"nulls","args":{"include_ended":false,"attention_only":false,"%s":null}}"""
                                    FrameCodec.version
                                    name))
                            (Error
                                {
                                    owner = ProblemOwner.Request "nulls"
                                    code = ProblemCode.InvalidRequest
                                    text = "$.args." + name + " has the wrong value type"
                                })
                            "requests omit absent optional text instead of sending null"

                    let filters =
                        {
                            query = Some "hello"
                            include_ended = true
                            attention_only = true
                            cursor = Some "next-page"
                        }

                    let encoded = ClientProtocol.encode (Request.Sessions("filters", filters))
                    Expect.equal (decode encoded) filters "every stable filter survives both codecs"

                    Expect.equal
                        (decode (
                            TestJson.currentFrame
                                """{"type":"request","id":"false","op":"session.list","args":{"include_ended":false,"attention_only":false,"query":""}}"""
                        ))
                        SessionsQuery.empty
                        "explicit false flags and an empty query select the unfiltered listing"

                    for fields in
                        [
                            "\"query\":7"
                            "\"cursor\":false"
                            "\"include_ended\":null"
                            "\"attention_only\":\"true\""
                            "\"unknown\":true"
                        ] do
                        Expect.isError
                            (Protocol.decode 4096 ("{\"kind\":\"sessions\",\"id\":\"invalid\"," + fields + "}"))
                            "malformed stable fields fail at the protocol boundary"

                testCase "the complete transition owns navigation shell history and Git refresh decisions"
                <| fun _ ->
                    let editor = TextEditor "draft"

                    let created = mainState () |> withEditor (EditorKey.Message "main") editor

                    let initial =
                        { created with
                            conversations =
                                created.conversations
                                |> Map.change
                                    "main"
                                    (Option.map (fun view ->
                                        { view with
                                            shellHistory = [ "ls"; "pwd" ]
                                        }))
                        }
                        |> withFocus "main:message" "composer"

                    let opened, _ =
                        update (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status)) initial

                    let returned = handle (ClientEvent.Act ClientAction.ClosePanel) opened

                    Expect.equal
                        returned.interaction.terminal.FocusedKey
                        "main:message"
                        "focus returns through the shared entry"

                    Expect.equal
                        returned.interaction.editors[(EditorKey.Message "main")].Text
                        "draft"
                        "navigation preserves the editor"

                    let running, effects = Composer.runShell "shell" "pwd" returned

                    Expect.equal
                        running.conversations["main"].shellHistory
                        [ "pwd"; "ls" ]
                        "history commits before execution"

                    Expect.equal
                        initial.conversations["main"].shellHistory
                        [ "ls"; "pwd" ]
                        "input snapshot is immutable"

                    Expect.exists
                        effects
                        (function
                        | ClientEffect.RunShell _ -> true
                        | _ -> false)
                        "execution remains an effect"

                    let shellItem = (ClientState.conversation running).items["shell:shell"]

                    Expect.equal
                        shellItem.shell
                        (Some(ShellMetadata.Running "pwd"))
                        "the running item carries its command"

                    let refused, effects = Composer.runShell "another" "echo" running

                    Expect.isEmpty effects "a refused command has no execution"

                    Expect.equal
                        refused.conversations["main"].shellHistory
                        [ "pwd"; "ls" ]
                        "refusal does not enter history"

                    let bound, effects = attachSession session initial

                    let reads =
                        effects
                        |> List.choose (function
                            | ClientEffect.ReadGitBranch(target, _, directory) -> Some(target, directory)
                            | _ -> None)

                    Expect.equal
                        reads
                        [ "main", (absolutePath "/project") ]
                        "new selected binding requests Git metadata once"

                    let _, sameEffects = attachSession session bound

                    Expect.isEmpty sameEffects "unchanged target does not repeat refresh"

                    let _, backgroundEffects =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { session with
                                            session = "background"
                                            selector = "background"
                                        }
                                )
                            ))
                            bound

                    Expect.isEmpty backgroundEffects "background binding does not refresh the selected directory"

                testCase "cancellation admission follows pending requests across receipts and reconnect"
                <| fun _ ->
                    let running =
                        { session with
                            state = SessionRunState.Running
                        }

                    let initial = mainState ()

                    let online, _ = attachSession running initial

                    let requested, effects = act ClientAction.StopAgent online

                    let id =
                        effects
                        |> pickSend (function
                            | ControlRequest(id, _) -> Some id
                            | _ -> None)

                    Expect.isTrue (ClientState.hasPendingCancel "main" requested) "one admission is outstanding"
                    let _, repeated = act ClientAction.StopAgent requested
                    Expect.isEmpty repeated "repeated interruption does not duplicate pending admission"

                    let accepted, _ =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.Accepted(AdmissionKind.Control, "s", "cancel-input", 1L)
                                )
                            ))
                            requested

                    Expect.isFalse (ClientState.hasPendingCancel "main" accepted) "receipt retires admission tracking"

                    let offline, _ = update (ClientEvent.Disconnected "cancel send lost") requested

                    let offlineObservation, noSend = act ClientAction.StopAgent offline
                    Expect.isEmpty noSend "disconnected interruption sends nothing"

                    Expect.isFalse
                        (ClientState.hasPendingCancel "main" offlineObservation)
                        "a refused local send cannot latch cancellation"

                    let reconnected, _ = update ClientEvent.Reconnected offlineObservation

                    let refreshed, _ = attachSession running reconnected

                    let _, retry = act ClientAction.StopAgent refreshed

                    Expect.exists
                        retry
                        (function
                        | ClientEffect.Send(ControlRequest _) -> true
                        | _ -> false)
                        "a still-running task can be interrupted again"

                testCase "disconnection before submission keeps the exact draft"
                <| fun _ ->
                    let editor = TextEditor("message")

                    let initial = mainState () |> withEditor (EditorKey.Message "main") editor

                    let disconnected, _ = update (ClientEvent.Disconnected "lost") initial

                    let rejected, effects = submitMain "request" editor disconnected

                    Expect.isEmpty effects "local refusal sends nothing"

                    Expect.equal
                        rejected.interaction.editors[(EditorKey.Message "main")].Text
                        "message"
                        "draft is untouched"

                    Expect.isFalse (rejected.pending.ContainsKey "request") "request was not admitted locally"
                testCase "session switch does not retarget a submitted draft"
                <| fun _ ->
                    let editor = TextEditor("from main")

                    let initial = mainState () |> withEditor (EditorKey.Message "main") editor

                    let switched = apply (ClientAction.NewSession "other") initial

                    let submitted, effects = submitMain "request" editor switched

                    let sent = message effects
                    Expect.equal (Message.selector sent) (Some "main") "original conversation owns the message"
                    Expect.equal submitted.pending["request"].target "main" "reply routing keeps original target"
                    Expect.equal submitted.selected "other" "navigation remains on the new conversation"

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "only original draft clears"

                    Expect.isFalse
                        (submitted.interaction.editors.ContainsKey(EditorKey.Message "other"))
                        "other draft is untouched"
                testCase "new input after submission survives uncertain admission recovery"
                <| fun _ ->
                    let editor = TextEditor("first")

                    let initial = mainState () |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ = submitMain "request" editor initial

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        ""
                        "accepted draft clears"

                    let fresh =
                        submitted.interaction.editors[(EditorKey.Message "main")].Insert "second"

                    let typing = submitted |> withEditor (EditorKey.Message "main") fresh

                    let disconnected, effects = update (ClientEvent.Disconnected "lost") typing

                    Expect.isEmpty effects "recovery is a pure state transition"

                    Expect.equal
                        disconnected.interaction.editors[(EditorKey.Message "main")].Text
                        "second"
                        "recovery does not move newer input"

                    Expect.equal
                        ((disconnected.recoveredDrafts |> List.find (fst >> (=) "request") |> snd).editor.Text)
                        "first"
                        "old text is separate"
                testCase "rejection retains submitted text beside later input"
                <| fun _ ->
                    let editor = TextEditor("first")

                    let initial = mainState () |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ = submitMain "request" editor initial

                    let fresh =
                        submitted.interaction.editors[(EditorKey.Message "main")].Insert "second"

                    let typing = submitted |> withEditor (EditorKey.Message "main") fresh

                    let refused = refuseRequest "request" "refused" typing

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "second"
                        "new input survives unchanged"

                    Expect.equal
                        ((refused.recoveredDrafts |> List.find (fst >> (=) "request") |> snd).editor.Text)
                        "first"
                        "submitted text stays recovered"

                    Expect.equal
                        ((refused.recoveredDrafts |> List.find (fst >> (=) "request") |> snd).admission)
                        AdmissionState.Refused
                        "refusal is distinct from unknown"
                testCase "stale editor version keeps the already-edited draft without duplication"
                <| fun _ ->
                    let captured = TextEditor("first")
                    let edited = captured.Insert " more"

                    let initial = mainState () |> withEditor (EditorKey.Message "main") edited

                    let submitted, effects = submitMain "request" captured initial

                    Expect.equal (message effects).text "first" "captured snapshot is the submitted message"

                    Expect.equal
                        submitted.interaction.editors[(EditorKey.Message "main")].Text
                        "first more"
                        "newer draft is untouched"

                    let refused = refuseRequest "request" "refused" submitted

                    Expect.equal
                        refused.interaction.editors[(EditorKey.Message "main")].Text
                        "first more"
                        "stale snapshot is not duplicated"
                testCase "rejection restores the exact submitted editor snapshot when no newer edit exists"
                <| fun _ ->
                    let editor = TextEditor("alpha beta").SetCursor(2).SetCursor(7, true)

                    let initial = mainState () |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ = submitMain "request" editor initial

                    let refused = refuseRequest "request" "refused" submitted

                    let restored = refused.interaction.editors[(EditorKey.Message "main")]
                    Expect.equal restored.Text editor.Text "text restored"
                    Expect.equal restored.Cursor editor.Cursor "cursor restored"
                    Expect.equal restored.Selection editor.Selection "selection restored"
                    Expect.equal restored.Version editor.Version "undo history and version restored from snapshot"

                    Expect.isFalse
                        (refused.recoveredDrafts |> List.exists (fst >> (=) "request"))
                        "no duplicate recovery copy"
                testCase "offline retry explains the prerequisite and never sends"
                <| fun _ ->
                    let editor = TextEditor("request")

                    let initial = mainState () |> withEditor (EditorKey.Message "main") editor

                    let submitted, _ = submitMain "id" editor initial

                    let offline, _ = update (ClientEvent.Disconnected "lost") submitted

                    let retrying, effects = act (ClientAction.RetryPending "id") offline
                    Expect.isEmpty effects "offline retry does not transmit"
                    Expect.stringContains retrying.notice.Value "Reconnect" "prerequisite is explicit"

                    let reconnected, effects = update ClientEvent.Reconnected retrying

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Message _) -> true
                             | _ -> false))
                        "reconnect never resends the message"

                    Expect.isTrue (reconnected.pending.ContainsKey "id") "original request identity remains available"
                testCase "capabilities keep the latest query and reject an old page"
                <| fun _ ->
                    let initial = mainState ()

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ((initial.conversations["main"]) |> ConversationState.bind ("s"))
                                )
                        }

                    let first, effects = act (ClientAction.OpenPanel PanelKind.Tools) initial

                    let firstId =
                        effects
                        |> pickSend (function
                            | SettingsRequest(id, _) -> Some id
                            | _ -> None)

                    let newer, effects = act (ClientAction.RefreshCapabilities("file", None)) first

                    let newerId =
                        effects
                        |> pickSend (function
                            | SettingsRequest(id, _) -> Some id
                            | _ -> None)

                    use oldPage =
                        JsonDocument.Parse
                            """{"session_id":"s","entries":[{"name":"old","description":"","source":"Galatea","selected":false}],"cursor":"next"}"""

                    let stale, _ =
                        update
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", firstId, oldPage.RootElement)
                            ))
                            newer

                    Expect.equal stale.conversations["main"].capabilities.Value.query "file" "new query remains active"

                    Expect.isEmpty
                        stale.conversations["main"].capabilities.Value.entries
                        "old response cannot replace it"

                    use newPage =
                        JsonDocument.Parse
                            """{"session_id":"s","entries":[{"name":"new","description":"","source":"Galatea","selected":false}],"cursor":"next"}"""

                    let loaded, _ =
                        update
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", newerId, newPage.RootElement)
                            ))
                            stale

                    Expect.equal loaded.conversations["main"].capabilities.Value.entries.Length 1 "new query is loaded"

                    let pageRequest, effects =
                        act (ClientAction.RefreshCapabilities("file", Some "next")) loaded

                    let pageId =
                        effects
                        |> pickSend (function
                            | SettingsRequest(id, _) -> Some id
                            | _ -> None)

                    use changed =
                        JsonDocument.Parse
                            """{"session_id":"other","entries":[{"name":"other","description":"","source":"Galatea","selected":false}]}"""

                    let rejected, _ =
                        update
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", pageId, changed.RootElement)
                            ))
                            pageRequest

                    Expect.isFalse (rejected.pending.ContainsKey pageId) "wrong Session ends the pending request"

                    Expect.equal
                        rejected.conversations["main"].capabilities.Value.notice
                        (Some Response.mismatch)
                        "wrong target is diagnosed"

                    let malformed = CapabilityPage.Draft([], None, Some [])

                    let rejected, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Reply(pageId, HostReply.Capabilities(malformed))))
                            pageRequest

                    Expect.equal
                        rejected.conversations["main"].capabilities.Value.status
                        CapabilityStatus.Failed
                        "a malformed continuation is refused"

                    Expect.equal
                        rejected.conversations["main"].capabilities.Value.entries.Length
                        1
                        "first page remains inspectable"

                testCase "a covered Tools panel cannot replace the active panel's draft catalog"
                <| fun () ->
                    let requestId effects =
                        effects
                        |> pickSend (function
                            | Request.Settings(id, SettingsRequest.Capabilities _) -> Some id
                            | _ -> None)

                    let first, effects = mainState () |> act (ClientAction.OpenPanel PanelKind.Tools)

                    let oldId = requestId effects
                    let covered = apply (ClientAction.OpenPanel PanelKind.Settings) first
                    let latest, effects = act (ClientAction.OpenPanel PanelKind.Tools) covered
                    let latestId = requestId effects

                    Expect.notEqual
                        latest.panel.Value.scope
                        first.panel.Value.scope
                        "a new panel requested the same draft"

                    let reply id names =
                        ServerFrame.Reply(id, HostReply.Capabilities(CapabilityPage.Draft([], None, Some names)))
                        |> ClientEvent.Received
                        |> fun event state -> update event state |> fst

                    let stale = reply oldId [ "stale" ] latest

                    Expect.equal
                        (PanelRouter.activeRequest stale stale.panel.Value)
                        (Some latestId)
                        "the active request is still pending"

                    Expect.equal
                        (ClientState.conversation stale).capabilities.Value.baseline
                        DraftToolBaseline.Pending
                        "the covered panel cannot replace the baseline"

                    let loaded = reply latestId [ "current" ] stale

                    Expect.equal
                        (ClientState.conversation loaded).capabilities.Value.baseline
                        (DraftToolBaseline.Inherited [ "current" ])
                        "the matching draft and panel accept the reply"

                testCase "invalid capability pages preserve accepted entries and own their failure"
                <| fun _ ->
                    let initial = mainState ()

                    let entry: CapabilityEntry =
                        {
                            name = "known"
                            description = "accepted"
                            description_truncated = None
                            source = "Galatea"
                            selected = true
                        }

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { (initial.conversations["main"] |> ConversationState.bind "s") with
                                        capabilities =
                                            Some
                                                {
                                                    query = ""
                                                    entries = [ entry ]
                                                    cursor = Some "next"
                                                    sessionId = Some "s"
                                                    baseline = DraftToolBaseline.Pending
                                                    status = CapabilityStatus.Ready
                                                    notice = None
                                                }
                                    }
                                )
                        }

                    let initial =
                        { initial with
                            panelStack =
                                PanelStack.show (
                                    (ClientPanel.create (PanelId 1L) "main" (PanelPage.Tools ToolsModel.Empty)),
                                    []
                                )
                        }

                    let pending, effects =
                        act (ClientAction.RefreshCapabilities("", Some "next")) initial

                    let requestId =
                        effects
                        |> pickSend (function
                            | SettingsRequest(id, _) -> Some id
                            | _ -> None)

                    use malformed =
                        JsonDocument.Parse """{"session_id":"s","version":"v1","entries":[]} """

                    let failed, _ =
                        update
                            (ClientEvent.Received(
                                QueryResponseFixtures.notification ("settings", requestId, malformed.RootElement)
                            ))
                            pending

                    Expect.equal
                        failed.conversations["main"].capabilities.Value.entries
                        [ entry ]
                        "malformed data preserves accepted entries"

                    Expect.equal
                        failed.conversations["main"].capabilities.Value.status
                        CapabilityStatus.Failed
                        "malformed data is not an empty success"

                    Expect.isSome
                        failed.conversations["main"].capabilities.Value.notice
                        "the response failure is visible"

                    Expect.isFalse (failed.pending.ContainsKey requestId) "invalid responses retire their requests"

                testCase "attention opens a server-filtered Sessions view and restores prior filters"
                <| fun _ ->
                    let initial = mainState ()

                    let initial = apply (ClientAction.OpenPanel PanelKind.Hub) initial

                    let initial =
                        initial
                        |> ClientPanelUpdate.update (PanelAction.SetFieldText(FormField.HubQuery, "keep"))

                    let opened, effects = act ClientAction.OpenAttention initial

                    let payload =
                        effects
                        |> pickSend (function
                            | Request.Sessions(_, body) -> Some body
                            | _ -> None)

                    Expect.isTrue payload.attention_only "server filters before paging"
                    Expect.isNone payload.query "attention shows the full set"
                    let reopened = apply ClientAction.ClosePanel opened
                    let restored = reopened.panel.Value.sessions.Value

                    Expect.equal (ClientState.pageText FormField.HubQuery "" reopened) "keep" "prior search is restored"

                    Expect.isFalse restored.attentionOnly "closing alert results restores the normal browser"

                    let normal, effects = act (ClientAction.OpenPanel PanelKind.Hub) opened
                    Expect.isFalse normal.panel.Value.sessions.Value.attentionOnly "/resume opens ordinary results"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Sessions(_, query)) -> not query.attention_only
                             | _ -> false))
                        "/resume queries the ordinary listing from the alert browser"

                testCase "archived selection hydrates exact metadata before local shell use"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/client-cwd") "draft"
                    let selected, effects = act (ClientAction.SelectSession "archived") initial

                    let requestId, payload =
                        effects
                        |> pickSend (function
                            | Request.GetSession(id, body) -> Some(id, body)
                            | _ -> None)

                    Expect.equal payload "archived" "exact Session identity is queried"

                    Expect.equal
                        ((ClientState.conversation selected).Workdir(selected.sessions))
                        ""
                        "client cwd is not used as archived metadata"

                    Expect.isNone (ClientState.selectedSession selected) "metadata is pending"

                    let run state =
                        state
                        |> act (ClientAction.SetShellMode true)
                        |> fst
                        |> act (ClientAction.SetEditor(EditorKey.Shell state.selected, TextEditor "pwd"))
                        |> fst
                        |> act ClientAction.ComposerEnter

                    let refused, shellEffects = run selected
                    Expect.isEmpty shellEffects "local command waits for the real directory"

                    Expect.stringContains
                        refused.notice.Value
                        "Refresh chat details"
                        "refusal explains the prerequisite"

                    let archived =
                        { session with
                            session = "archived"
                            selector = "archived"
                            state = SessionRunState.Closed
                            workspace =
                                WorkspaceSnapshot.Dir((absolutePath "/archived-work"), WorkspaceAccess.ReadWrite)
                        }


                    let hydrated, _ =
                        update
                            (ClientEvent.Received(ServerFrame.Reply(requestId, HostReply.SessionDetail(archived))))
                            refused

                    Expect.equal
                        (WorkspaceSnapshot.directory (ClientState.selectedSession hydrated).Value.workspace
                         |> Option.get)
                        (absolutePath "/archived-work")
                        "snapshot is exact"

                    Expect.equal
                        ((ClientState.conversation hydrated).Workdir(hydrated.sessions))
                        (absolutePath "/archived-work")
                        "binding reaches conversation"

                    let _, shellEffects = run hydrated

                    Expect.isTrue
                        (shellEffects
                         |> List.exists (function
                             | ClientEffect.RunShell(_, _, directory, _, _) ->
                                 directory = (absolutePath "/archived-work")
                             | _ -> false))
                        "local command uses the archived Session directory"

                testCase "metadata queries reject snapshots without their required members"
                <| fun () ->
                    let selected, effects =
                        ClientState.create (absolutePath "/project") "draft"
                        |> act (ClientAction.SelectSession "s")

                    let id =
                        effects
                        |> pickSend (function
                            | Request.GetSession(id, _) -> Some id
                            | _ -> None)

                    let receive missing =
                        let root =
                            (TestJson.node (ServerFrame.Reply(id, HostReply.SessionDetail(session)))
                             |> nonNull)
                                .AsObject()

                        let detail = ((nonNull root["result"])["detail"] |> nonNull).AsObject()
                        missing |> Option.iter (detail.Remove >> ignore)

                        let event =
                            match ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes (root.ToJsonString()) with
                            | Ok frame -> ClientEvent.Received frame
                            | Error(ClientReadError.InvalidReply(id, reason)) -> ClientEvent.InvalidReply(id, reason)
                            | Error error -> failtest error.text

                        update event selected

                    let accepted, _ = receive None

                    Expect.isSome
                        (ClientState.selectedSession accepted)
                        ("a complete snapshot is accepted: " + string accepted.notice)

                    for missing in [ "root"; "context" ] do
                        let rejected, effects = receive (Some missing)

                        Expect.isNone
                            (ClientState.selectedSession rejected)
                            "invalid metadata cannot establish a snapshot"

                        Expect.isSome rejected.notice "metadata failure is visible"
                        Expect.isEmpty effects "invalid metadata cannot start history repair"

                testCase "visiting a child source routes by identity and Back returns to the originating Session"
                <| fun _ ->
                    let initial, _ = attachSession session (mainState ())

                    let child =
                        { session with
                            session = "child"
                            selector = "child"
                            parent = Some "s"
                            root = "s"
                            head = None
                        }

                    let initial, _ = attachSession child initial

                    let origin = apply (ClientAction.OpenPanel PanelKind.Status) initial

                    let visited, _ =
                        act (ClientAction.VisitSession("child", SessionDestination.Panel PanelKind.Settings)) origin

                    Expect.equal visited.selected "child" "child is the explicit target"
                    Expect.equal visited.panel.Value.name PanelKind.Settings "destination opens on child"

                    let closed = apply ClientAction.ClosePanel visited
                    Expect.equal closed.selected "main" "Back restores the original Session before panel navigation"

                testCase "cross-session Settings returns focus to the covered Status panel"
                <| fun () ->
                    for close in [ ClientAction.Escape; ClientAction.ClosePanel ] do
                        let initial = mainState () |> withFocus "conversation-item" "conversation"

                        let status = apply (ClientAction.OpenPanel PanelKind.Status) initial

                        let visited, _ =
                            act (ClientAction.VisitSession("child", SessionDestination.Panel PanelKind.Settings)) status

                        Expect.isNone
                            (visited.interaction.focusReturns.surface)
                            "a new Session consumes the old surface"

                        let restored = apply close visited
                        Expect.equal restored.selected "main" "the covered Session is restored"
                        Expect.equal restored.panel.Value.name PanelKind.Status "Status is restored"
                        Expect.equal restored.focusOrigin status.focusOrigin "focus returns to the covered panel"
                        let closed = apply close restored
                        Expect.isNone closed.panel "the restored Status closes"
                        Expect.isTrue (ClientState.composerFocused closed) "the new surface returns to composer"

                        Expect.isNone (closed.interaction.focusReturns.surface) "the surface return is consumed"

                testCase "deleting the active Session from transcript-opened Sessions focuses the fresh composer"
                <| fun () ->
                    for workspace in
                        [
                            WorkspaceSnapshot.None
                            WorkspaceSnapshot.Worktree(
                                "/removed",
                                "tree",
                                "/repo",
                                "base",
                                WorktreeState.Sealed,
                                None,
                                WorkspaceAccess.ReadWrite
                            )
                        ] do
                        let initial, _ =
                            update
                                (ClientEvent.Received(
                                    ServerFrame.Event(HostEvent.Session { session with workspace = workspace })
                                ))
                                (mainState ())

                        let initial =
                            { initial with
                                connection = ConnectionState.Connected
                            }
                            |> withFocus "conversation-item" "conversation"

                        let loading, effects = act (ClientAction.OpenPanel PanelKind.Hub) initial

                        let query =
                            effects
                            |> pickSend (function
                                | Request.Sessions(id, _) -> Some id
                                | _ -> None)

                        let opened, _ =
                            update
                                (ClientEvent.Received(
                                    ServerFrame.Reply(query, HostReply.Sessions((SessionPage.create [] None)))
                                ))
                                loading

                        let confirming, _ =
                            act (ClientAction.Detail(DetailAction.ConfirmSessionDelete session.session)) opened

                        let deleting, effects =
                            act (ClientAction.Detail DetailAction.AcceptHubConfirmation) confirming

                        let id =
                            effects
                            |> pickSend (function
                                | Request.DeleteSession(id, _, _) -> Some id
                                | _ -> None)

                        let deleted, _ =
                            update
                                (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Deleted(session.session, 1))))
                                deleting

                        Expect.notEqual deleted.selected "main" "deletion opens a fresh draft"
                        Expect.isNone deleted.panel "Sessions closes"
                        Expect.isEmpty deleted.coveredPanels "deletion consumes the panel stack"
                        Expect.isTrue (ClientState.composerFocused deleted) "the fresh composer receives focus"

                        Expect.isNone (deleted.interaction.focusReturns.surface) "no transcript return leaks"

                        let typed = apply (ClientAction.TypeComposerText "fresh draft") deleted

                        Expect.equal
                            (ClientState.composerEditor typed).Text
                            "fresh draft"
                            "typing reaches the new draft"

                        let _, effects = act ClientAction.ComposerEnter typed

                        match (message effects).target with
                        | MessageTarget.Selector(_, setup) ->
                            Expect.equal
                                setup.workdir
                                (Some(AbsolutePath.create initial.workdir))
                                "new Session uses the startup directory"
                        | _ -> failtest "expected a new Session selector"

                testCase "panel focus intent and origin are restored by pure navigation"
                <| fun _ ->
                    let initial = mainState () |> withFocus "conversation-item" "conversation"

                    let opened = apply (ClientAction.OpenPanel PanelKind.Search) initial

                    Expect.equal (opened.interaction.focusReturns.surface) (Some initial.focusOrigin) "origin saved"

                    Expect.equal opened.interaction.terminal.FocusedRegion "panel" "panel receives focus intent"

                    Expect.equal
                        opened.interaction.terminal.FocusedKey
                        (opened.panel.Value.ControlKey "query")
                        "Search focuses its own query instead of reusing the old control"

                    let closed = apply ClientAction.ClosePanel opened

                    Expect.equal closed.interaction.terminal.FocusedKey "conversation-item" "origin key restored"
                    Expect.equal closed.interaction.terminal.FocusedRegion "conversation" "origin region restored"
                    Expect.isNone (closed.interaction.focusReturns.surface) "saved origin consumed"

                testCase "switching or creating a session from Sessions focuses the composer"
                <| fun () ->
                    for action, target in
                        [
                            ClientAction.SelectSession "other", "other"
                            ClientAction.NewSession "new", "new"
                        ] do
                        let initial = mainState () |> withFocus "conversation" "conversation"

                        let opened = apply (ClientAction.OpenPanel PanelKind.Hub) initial
                        let selected = apply action opened

                        Expect.equal selected.selected target "the destination is selected"
                        Expect.isNone selected.panel "Sessions closes"
                        Expect.isTrue (ClientState.composerFocused selected) "typing reaches the destination composer"
                        Expect.isNone (selected.interaction.focusReturns.surface) "old focus is consumed"

                        let typed = apply (ClientAction.TypeComposerText "draft") selected
                        Expect.equal (ClientState.composerEditor typed).Text "draft" "the destination accepts typing"

                testCase "utility and settings return to the originating browser and focus"
                <| fun _ ->
                    let initial = mainState ()
                    let browser = apply (ClientAction.OpenPanel PanelKind.Hub) initial

                    let browser = withFocus (browser.panel.Value.ControlKey "hub:list") "panel" browser

                    let status = apply (ClientAction.OpenPanel PanelKind.Status) browser
                    use page = JsonDocument.Parse "{\"entries\":[{\"session\":\"retained-session\"}]}"

                    let response =
                        ClientEvent.Received(
                            QueryResponseFixtures.notification (
                                "sessions",
                                (PanelRouter.activeRequest browser browser.panel.Value).Value,
                                page.RootElement
                            )
                        )

                    let received = handle response status

                    Expect.equal
                        received.panel.Value.name
                        PanelKind.Status
                        "background browser response cannot replace the utility"

                    let restored = apply ClientAction.ClosePanel received

                    Expect.isTrue
                        ((QueryResponseFixtures.panelRows restored).ContainsKey "retained-session")
                        "return reconciles the accepted background page"

                    Expect.equal (restored.panel |> Option.map _.name) (Some PanelKind.Hub) "Back restores the browser"

                    Expect.equal
                        restored.interaction.terminal.FocusedKey
                        (browser.panel.Value.ControlKey "hub:list")
                        "identity focus survives inspection"

                    let settings = apply (ClientAction.OpenPanel PanelKind.Settings) browser
                    let restored = apply ClientAction.ClosePanel settings

                    Expect.equal
                        (restored.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "Settings Back restores actual origin"

                    Expect.equal
                        restored.interaction.terminal.FocusedKey
                        (restored.panel.Value.ControlKey "hub:list")
                        "Settings restores focus"

                    let conversation = apply ClientAction.JumpToLatest settings
                    Expect.isNone conversation.panel "explicit conversation destination does not restore a browser"

                    Expect.isEmpty conversation.coveredPanels "explicit destination consumes origin"

                    let settingsFromStatus = apply (ClientAction.OpenPanel PanelKind.Settings) status

                    let helpPanel = apply ClientAction.OpenShortcuts settingsFromStatus

                    let settingsAgain = apply ClientAction.ClosePanel helpPanel

                    Expect.equal
                        (settingsAgain.panel |> Option.map _.name)
                        (Some PanelKind.Settings)
                        "closing Help returns to Settings"

                    let statusAgain = apply ClientAction.ClosePanel settingsAgain

                    Expect.equal
                        (statusAgain.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "Settings returns to its immediate origin"

                    let browserAgain = apply ClientAction.ClosePanel statusAgain

                    Expect.equal
                        (browserAgain.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "the prior browser return path is preserved"

                    let covered =
                        settingsFromStatus
                        |> apply (ClientAction.OpenPanel PanelKind.Close)
                        |> apply (ClientAction.OpenPanel PanelKind.Status)

                    let received = handle response covered
                    let afterStatus = apply ClientAction.ClosePanel received

                    Expect.equal
                        (afterStatus.panel |> Option.map _.name)
                        (Some PanelKind.Close)
                        "closing covered status returns through the panel stack"

                    let afterPrefs = apply ClientAction.ClosePanel afterStatus

                    Expect.equal
                        (afterPrefs.panel |> Option.map _.name)
                        (Some PanelKind.Settings)
                        "closing Help returns to Settings"

                    let afterSettings = apply ClientAction.ClosePanel afterPrefs

                    Expect.equal
                        (afterSettings.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "closing Settings returns to Status"

                    let restored = apply ClientAction.ClosePanel afterSettings

                    Expect.equal
                        (restored.panel |> Option.map _.name)
                        (Some PanelKind.Hub)
                        "the earlier return stack survives"

                    Expect.isTrue
                        ((QueryResponseFixtures.panelRows restored).ContainsKey "retained-session")
                        "deeply covered browser accepts its response once"

                    Expect.isEmpty restored.coveredPanels "all return frames were consumed"


                testCase "opening Config and fallback prefer the settings list"
                <| fun _ ->
                    let initial = mainState ()
                    let opened = apply (ClientAction.OpenPanel PanelKind.Settings) initial

                    let focused = opened

                    let target key region =
                        {
                            Key = key
                            Region = region
                            Bounds = Rect.Empty
                            IsEditor = region = "composer"
                            SkipVerticalNavigation = false
                        }

                    let scope = focused.panel.Value.keyScope

                    let targets =
                        [
                            target (scope.key "scroll") "panel"
                            target (scope.key "settings:entry:settings-filter") "panel"
                            target (scope.key "settings:list:settings-fields") "panel"
                            target "main:message" "composer"
                        ]

                    Expect.equal focused.interaction.terminal.FocusedRegion "panel" "panel is the requested region"

                    Expect.equal
                        focused.interaction.terminal.FocusedKey
                        (scope.key "settings:list:settings-fields")
                        "Config opens on its list"

                    Expect.equal
                        (ClientNavigation.fallback focused "panel" targets |> Option.map _.Key)
                        (Some(scope.key "settings:list:settings-fields"))
                        "fallback prefers the list"

                testCase "Git branch refresh coalesces and rejects a stale directory result"
                <| fun _ ->
                    let initial = mainState ()
                    let pending, effects = act ClientAction.RefreshGitBranch initial

                    let firstId =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadGitBranch("main", id, workdir) when workdir = (absolutePath "/project") ->
                                Some id
                            | _ -> None)

                    let repeated, effects = act ClientAction.RefreshGitBranch pending
                    Expect.isEmpty effects "one read is in flight for this directory"
                    Expect.equal repeated.requestSequence pending.requestSequence "coalescing allocates no request"

                    let moved, effects =
                        act (ClientAction.SetBinding(Some(absolutePath "/other"), None, None)) repeated

                    Expect.isNone (ClientState.gitBranch moved) "old branch is hidden immediately"
                    let refreshed, repeatedEffects = act ClientAction.RefreshGitBranch moved
                    Expect.isEmpty repeatedEffects "binding transition already started the replacement read"

                    let secondId =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadGitBranch("main", id, workdir) when workdir = (absolutePath "/other") ->
                                Some id
                            | _ -> None)

                    Expect.isFalse (firstId = secondId) "binding change starts a distinct read"

                    let afterOld, _ =
                        update
                            (ClientEvent.GitBranchRead("main", firstId, (absolutePath "/project"), Some "old"))
                            refreshed

                    Expect.isNone (ClientState.gitBranch afterOld) "old directory result cannot apply"

                    let afterNew, _ =
                        update
                            (ClientEvent.GitBranchRead("main", secondId, (absolutePath "/other"), Some "topic"))
                            afterOld

                    Expect.equal (ClientState.gitBranch afterNew) (Some "topic") "current result is shown"

                testCase "Git branch read cannot cross a Session identity change"
                <| fun _ ->
                    let pending, effects = mainState () |> act ClientAction.RefreshGitBranch

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadGitBranch(_, id, _) -> Some id
                            | _ -> None)

                    let bound, boundEffects = attachSession session pending

                    let late, _ =
                        update (ClientEvent.GitBranchRead("main", id, (absolutePath "/project"), Some "old")) bound

                    Expect.isNone (ClientState.gitBranch late) "draft lookup cannot fill a bound Session"

                    let current, effects = act ClientAction.RefreshGitBranch late

                    Expect.isEmpty effects "Session transition already started its lookup"

                    Expect.isTrue
                        (boundEffects
                         |> List.exists (function
                             | ClientEffect.ReadGitBranch("main", _, workdir) when workdir = (absolutePath "/project") ->
                                 true
                             | _ -> false))
                        "bound Session starts its own lookup"

                    Expect.isNone (ClientState.gitBranch current) "no branch is guessed from Session metadata"
            ]
        testList
            "integration"
            [
                testCaseTask
                    "project memory refuses a missing workspace without suspending the terminal or opening the editor"
                <| fun () ->
                    task {
                        let missing = temporaryPath "memory-missing-"

                        let bound =
                            { session with
                                workspace = WorkspaceSnapshot.Dir(missing, WorkspaceAccess.ReadOnly)
                            }

                        for workdir, startup in
                            [
                                missing, []
                                Path.GetTempPath(), [ ServerFrame.Event(HostEvent.Session bound) ]
                            ] do
                            use peer = new ClientConnectionFixture()
                            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let device = TestTerminalDevice(100, 24)
                            let terminal = TerminalTestFixture.TestPresentation(device)
                            let mutable launched = false

                            let edit _ _ =
                                launched <- true
                                Task.FromResult(Error "Unexpected editor launch.")

                            let client =
                                ClientRuntime.ClientRun(
                                    device,
                                    (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                                    None,
                                    workdir,
                                    "main",
                                    peer.Connection,
                                    lifetime.Token,
                                    AvatarView.create,
                                    runExternalEditor = edit,
                                    frameCommitted = terminal.CommitFrame
                                )

                            let running = client.Run(terminal.Attach, startup)

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! terminal.WaitForFocusedRegion("composer", lifetime.Token)
                                            terminal.Push "/memory\r"

                                            do!
                                                terminal.WaitFor(
                                                    "Choose an existing working directory first.",
                                                    lifetime.Token
                                                )
                                        })
                                    (fun () ->
                                        task {
                                            lifetime.Cancel()
                                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        })

                            Expect.isFalse launched "the editor never ran"
                            Expect.equal device.Starts 1 "the terminal stayed in raw mode"
                    }
            ]
    ]


open Galatea.App.ClientTestFixture.View

let private presentationTests =
    testList
        "interruption/unit"
        [
            testCase "type-ahead stays editable and interruption preserves partial output with duration"
            <| fun () ->
                let state =
                    running ()
                    |> note (ServerFrame.Event(HostEvent.Delta("s", None, false, "partial response")))
                    |> typeText "next request"
                    |> clock 4500L

                Expect.equal (ClientState.composerEditor state).Text "next request" "streaming never locks input"

                let stopped =
                    state
                    |> apply ClientAction.Escape
                    |> note (ServerFrame.Event(HostEvent.Session session))

                let partial =
                    (ClientState.conversation stopped).items
                    |> Map.values
                    |> Seq.find (fun item -> item.text.Contains "partial response")

                Expect.equal partial.state ItemState.Interrupted "partial response remains honest"
                Expect.stringContains partial.label "✕ interrupted after 3s" "duration survives settlement"

                let buffer, _ = render 84 24 false stopped
                let screen = [ for y in 0..23 -> buffer.RowText y ] |> String.concat "\n"
                Expect.stringContains screen "partial response" "partial assistant output remains visible"
                Expect.stringContains screen "✕ interrupted after 3s" "interrupted duration renders with the reply"

                Expect.equal
                    (ClientState.composerEditor stopped).Text
                    "next request"
                    "interruption preserves type-ahead"
        ]


open Galatea.TestSupport
open Galatea.App.ClientTestFixture.Panel

let private panelInteractionTests =
    testList
        "rewind action ownership/unit"
        [
            testCase "rewind pages automatically and keeps selection across prepends within each open's budget"
            <| fun () ->
                let press action state =
                    act (panelMessage (PanelMsg.Rewind action) state) state |> fst

                let selected (state: ClientSnapshot) =
                    match state.panel.Value.state with
                    | PanelPage.Rewind local -> local.selectedPrompt
                    | _ -> failtest "Expected Rewind"

                let settle sequence cursor state effects =
                    let id, query = historyRequest effects
                    Expect.equal query.cursor (Some $"page-{sequence}") "the next older cursor is used"

                    let item =
                        HistoryResponseFixtures.user "root" $"p-{sequence}" None (int64 sequence) $"Prompt {sequence}"

                    update
                        (ClientEvent.Received(
                            ServerFrame.Reply(
                                id,
                                HostReply.History("root", HistoryResponseFixtures.page [ item ] [] cursor)
                            )
                        ))
                        state

                let loading, effects =
                    { ClientState.create (absolutePath "/project") "root" with
                        connection = ConnectionState.Connected
                    }
                    |> ClientConversations.change "root" (ConversationState.bind "root")
                    |> ClientState.history false "root" None None

                let id, _ = historyRequest effects
                let newest = HistoryResponseFixtures.user "root" "prompt" None 100L "Newest prompt"
                let firstPage = HistoryResponseFixtures.page [ newest ] [] (Some "page-40")

                let start, _ =
                    update (ClientEvent.Received(ServerFrame.Reply(id, HostReply.History("root", firstPage)))) loading

                let opened, effects = act (ClientAction.OpenPanel PanelKind.Rewind) start
                let first, effects = settle 40 (Some "page-39") opened effects

                Expect.equal
                    (selected first)
                    (Some "prompt")
                    "the newest prompt stays highlighted after the first prepend"

                let changed = press (RewindMsg.Select "p-40") first

                let final, effects =
                    ((changed, effects), [ 39..-1..9 ])
                    ||> List.fold (fun (state, effects) sequence ->
                        let next, effects = settle sequence (Some $"page-{sequence - 1}") state effects
                        Expect.equal (selected next) (Some "p-40") "older prompts preserve the user's highlight"
                        next, effects)

                Expect.isEmpty effects "one open sends only 32 older reads"
                Expect.hasLength (ClientState.rewindPrompts final) 33 "all completed pages contributed prompts"

                let reopened, effects =
                    final
                    |> apply ClientAction.ClosePanel
                    |> act (ClientAction.OpenPanel PanelKind.Rewind)

                let complete, effects = settle 8 None reopened effects
                Expect.isEmpty effects "an exhausted cursor stops the chain"
                Expect.hasLength (ClientState.rewindPrompts complete) 34 "reopening resumes from the saved cursor"

                let opened, effects = act (ClientAction.OpenPanel PanelKind.Rewind) start
                let closed = apply ClientAction.ClosePanel opened
                let _, effects = settle 40 (Some "page-39") closed effects
                Expect.isEmpty effects "an in-flight reply cannot extend a closed panel's chain"

            testCase "rewind preparation blocks fork and direct history actions"
            <| fun () ->
                let preparing, effects = routeFocused "Enter" (rewind ())

                let id =
                    effects
                    |> pickSend (function
                        | Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ }) -> Some id
                        | _ -> None)

                Expect.isTrue (ClientState.rewindBusy preparing) "InputDraft counts as busy"
                let screen, _ = frame 110 40 ignore preparing
                Expect.stringContains screen "Preparing…" "the top rule shows request progress"
                Expect.isFalse (screen.Contains "f fork") "fork hint hidden while preparing"

                let next, effects = routeFocused "f" preparing
                Expect.isEmpty effects "busy fork emits no request"
                Expect.equal next.panel.Value.scope preparing.panel.Value.scope "busy key keeps rewind open"

                for action in
                    [
                        ClientAction.ForkBeforePrompt "prompt"
                        ClientAction.ForkConversation
                        ClientAction.LoadHistory(Some "older", None)
                    ] do
                    Expect.isEmpty (act action preparing |> snd) "transition guards bypassed bindings too"

                let rewinding, effects =
                    update
                        (ClientEvent.Received(
                            ServerFrame.Reply(
                                id,
                                HostReply.History(
                                    "root",
                                    HistoryReply.InputDraft
                                        {
                                            input = "prompt"
                                            text = "Original prompt"
                                        }
                                )
                            )
                        ))
                        preparing

                Expect.isTrue (ClientState.rewindBusy rewinding) "mutation remains busy after preparation"

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.Send(Request.Control(_, ControlRequest.Rewind _)) -> true
                         | _ -> false))
                    "delayed draft starts the intended rewind"

                Expect.isEmpty (routeFocused "f" rewinding |> snd) "mutation also blocks fork"
        ]


let tests =
    testList "client transitions" (existingTests @ [ presentationTests; panelInteractionTests ])
