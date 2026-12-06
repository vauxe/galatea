module Galatea.App.ClientAvatarStateTests

open Galatea.App.AvatarDirectorFixture
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

open Galatea.App.ClientAvatarFixture

let private preferencesTests =
    testList
        "preferences"
        [
            testCase "legacy and null companion settings use defaults"
            <| fun () ->
                use packs = new Packs(installed = false)

                for json in [ "{}"; """{"notifications":"bell"}"""; """{"companion":null}""" ] do
                    File.WriteAllText(packs.Preferences, json)

                    Expect.equal
                        (ClientPreferences.load packs.Preferences |> ok).companion
                        CompanionOptions.defaults
                        "legacy default"

                for legacy in [ "AUTO"; "KiTtY"; "sixel"; "CHARS" ] do
                    File.WriteAllText(packs.Preferences, sprintf """{"companion":{"display":"%s"}}""" legacy)
                    let loaded = ClientPreferences.load packs.Preferences |> ok
                    Expect.equal loaded.companion.Display CellDisplay.Chars "legacy cell display"
                    ClientPreferences.save packs.Preferences loaded |> ok

                    Expect.isFalse
                        ((File.ReadAllText packs.Preferences).Contains "companion")
                        "canonical defaults omitted"

                for value, expected in [ "PiXeL", CellDisplay.Pixel; "BRAILLE", CellDisplay.Braille ] do
                    File.WriteAllText(packs.Preferences, $"""{{"companion":{{"display":"%s{value}"}}}}""")

                    Expect.equal
                        (ClientPreferences.load packs.Preferences |> ok).companion.Display
                        expected
                        "case insensitive"

                for key, expected in [ "CoLoR", StageColor.Color; "MoNo", StageColor.Mono ] do
                    File.WriteAllText(packs.Preferences, $"""{{"companion":{{"color":"%s{key}"}}}}""")

                    Expect.equal
                        (ClientPreferences.load packs.Preferences |> ok).companion.Color
                        expected
                        "color is case insensitive"
            testCase "all companion options round trip and defaults are omitted"
            <| fun () ->
                use packs = new Packs(installed = false)

                for mode in [ CompanionMode.Auto; CompanionMode.Character "claude"; CompanionMode.Off ] do
                    for display in CellDisplay.Ordered do
                        for color in StageColor.Ordered do
                            let preferences =
                                { ClientPreferences.defaults with
                                    companion =
                                        {
                                            Mode = mode
                                            Display = display
                                            Color = color
                                            Emotes = false
                                        }
                                }

                            ClientPreferences.save packs.Preferences preferences |> ok
                            use json = System.Text.Json.JsonDocument.Parse(File.ReadAllText packs.Preferences)
                            let companion = json.RootElement.GetProperty("companion")

                            Expect.equal
                                (companion.GetProperty("display").GetString())
                                display.Key
                                "canonical saved display"

                            match color with
                            | StageColor.Color ->
                                Expect.isFalse (companion.TryGetProperty("color") |> fst) "default color omitted"
                            | StageColor.Mono ->
                                Expect.equal (companion.GetProperty("color").GetString()) "mono" "canonical color"

                            Expect.equal (ClientPreferences.load packs.Preferences |> ok) preferences "round trip"

                ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                Expect.isFalse ((File.ReadAllText packs.Preferences).Contains "companion") "default omitted"
            testCase "malformed companion options are rejected on load and save"
            <| fun () ->
                use packs = new Packs(installed = false)

                for value in
                    [
                        """{"mode":"../escape"}"""
                        """{"mode":"AUTO"}"""
                        """{"mode":"Off"}"""
                        """{"mode":42}"""
                        """{"display":"invalid"}"""
                        """{"display":"mono"}"""
                        """{"color":"sepia"}"""
                        """{"color":null}"""
                        """{"color":false}"""
                        """{"color":"mono","color":"color"}"""
                        """{"emotes":"yes"}"""
                        """{"unknown":true}"""
                    ] do
                    File.WriteAllText(packs.Preferences, "{\"companion\":" + value + "}")
                    Expect.isError (ClientPreferences.load packs.Preferences) "invalid external input"

                let bad =
                    { ClientPreferences.defaults with
                        companion =
                            { CompanionOptions.defaults with
                                Mode = CompanionMode.Character "../bad"
                            }
                    }

                Expect.isError (ClientPreferences.save packs.Preferences bad) "invalid save refused"
        ]

let private bridgeTests =
    testList
        "bridge"
        [
            testCase "thinking and shell tools select distinct activity"
            <| fun () ->
                let thinking, _ = observe 0. (state true) AvatarDirectorFixture.initial
                Expect.isTrue thinking.IsThinking "stepping"

                let shell =
                    ClientConversations.change
                        "main"
                        (fun view ->
                            { view with
                                shellRunning = Some "shell"
                            })
                        (state true)

                let tools, _ = observe 0. shell AvatarDirectorFixture.initial
                Expect.isTrue tools.IsRunningTool "local shell"
                Expect.isFalse tools.IsThinking "tool wins"
            for name in [ "web_fetch"; "mcp_read"; "mcp/docs"; "shell" ] do
                testCase ("running tool " + name)
                <| fun () ->
                    let snapshot =
                        state true
                        |> withItems [ item "tool" ItemKind.Tool ItemState.Running "" (Some name) ]

                    let input, _ = observe 0. snapshot AvatarDirectorFixture.initial
                    Expect.isTrue input.IsRunningTool "running tool"
                    Expect.equal input.IsExploringWebOrMcp (name <> "shell") "exploration"
                    Expect.isFalse input.IsThinking "tool is not provider thinking"
            testCase "streaming lip steps advance only when text grows"
            <| fun () ->
                let stream text =
                    state true
                    |> withItems [ item "a" ItemKind.Assistant ItemState.Streaming text None ]

                let first, tracker = observe 0. (stream "a") AvatarDirectorFixture.initial
                let unchanged, tracker = observe 0.1 (stream "a") tracker
                let growing, _ = observe 0.2 (stream "abcd") tracker
                Expect.isTrue first.IsStreaming "streaming"

                Expect.equal
                    (first.StreamingChunkCount, unchanged.StreamingChunkCount, growing.StreamingChunkCount)
                    (1, 1, 2)
                    "chunk arrivals"

                let _, director = AvatarDirector.step first AvatarDirector.initial
                let still, director = AvatarDirector.step unchanged director
                let advanced, _ = AvatarDirector.step growing director
                Expect.notEqual still.Lip advanced.Lip "lip follows arriving chunk"

                let simultaneous =
                    state true
                    |> withItems
                        [
                            item "a" ItemKind.Assistant ItemState.Streaming "a" None
                            item "b" ItemKind.Assistant ItemState.Streaming "b" None
                        ]

                let input, _ = observe 0. simultaneous AvatarDirectorFixture.initial
                Expect.equal input.StreamingChunkCount 2 "each growing assistant contributes a chunk"
            for used, window, expected in [ 900L, 1000L, 0.9f; 2000L, 1000L, 1.f; -10L, 1000L, 0.f; 100L, 0L, 0.f ] do
                testCase (sprintf "context pressure %d / %d" used window)
                <| fun () ->
                    let snapshot = state false

                    let value =
                        { session false with
                            context =
                                {
                                    estimated_tokens = Some used
                                    window_tokens = window
                                }
                        }

                    let input, _ =
                        observe
                            0.
                            { snapshot with
                                sessions = QueryResponseFixtures.cached [ "main", value ]
                            }
                            AvatarDirectorFixture.initial

                    Expect.floatClose Accuracy.medium (float input.ContextPressure) (float expected) "bounded ratio"
            for panel in
                [
                    PanelPage.Close
                    PanelPage.Leave
                    PanelPage.Hub
                        { HubModel.Empty with
                            confirmation = Some(HubConfirmation.DeleteSession("main", false))
                        }

                    PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.ConfirmDelete "p"))
                    PanelPage.GroupEditor(GroupDetail.ConfirmDelete("c", "Group"))
                ] do
                testCase (sprintf "destructive %O" panel.kind)
                <| fun () ->
                    let input, _ =
                        observe
                            0.
                            { state false with
                                panelStack = PanelStack.show ((ClientPanel.create (PanelId 0L) "main" panel), [])
                            }
                            AvatarDirectorFixture.initial

                    Expect.isTrue input.HasDestructiveConfirm "destructive confirmation"
            testCase "setup and destructive approval prompts are recognized"
            <| fun () ->
                let unconfigured =
                    { ClientState.create "/tmp" "draft" with
                        connection = ConnectionState.Connected
                        conversationDefaults = Some SettingsFixtures.unconfigured
                    }

                let setup, _ = observe 0. unconfigured AvatarDirectorFixture.initial

                Expect.isTrue setup.HasSetupPrompt "unconfigured"
                let snapshot = state true

                let question =
                    {
                        id = "q"
                        kind = QuestionKind.Approval
                        text = "Delete files"
                        options = [ "Deny"; "Approve once" ]
                    }

                let current =
                    { session true with
                        question = Some question
                    }

                let input, _ =
                    observe
                        0.
                        { snapshot with
                            sessions = QueryResponseFixtures.cached [ "main", current ]
                        }
                        AvatarDirectorFixture.initial

                Expect.isTrue input.HasDestructiveConfirm "approval"
                Expect.isTrue input.HasQuestion "question"
            testCase "terminal focus updates the notification flag and leaves the director input alone"
            <| fun () ->
                let focused = state false

                let unfocused =
                    ClientTransition.update 0L (ClientEvent.TerminalFocusChanged false) focused
                    |> fst

                let expected, tracker = observe 0. focused AvatarDirectorFixture.initial
                let actual, _ = observe 0. unfocused tracker
                Expect.isFalse unfocused.windowFocused "focus flag reaches client"
                Expect.equal actual expected "director observes the same in-app state"
            for duration, tools, proud in [ 1., 0, false; 4., 0, true; 1., 2, true ] do
                testCase (sprintf "completion %.0fs %d tools" duration tools)
                <| fun () ->
                    let _, tracker = observe 0. (state true) AvatarDirectorFixture.initial

                    let snapshot =
                        state true
                        |> withItems
                            [
                                for i in 1..tools do
                                    yield item (string i) ItemKind.Tool ItemState.Running "" (Some "read")
                                yield item "a" ItemKind.Assistant ItemState.Complete "done" None
                            ]

                    let _, tracker = observe (duration / 2.) snapshot tracker

                    let finished =
                        settle snapshot
                        |> withItems
                            [
                                for i in 1..tools do
                                    yield item (string i) ItemKind.Tool ItemState.Complete "" (Some "read")
                                yield item "a" ItemKind.Assistant ItemState.Complete "done" None
                            ]

                    let input, _ = observe duration finished tracker
                    Expect.equal input.CompletedTurnRevision 1 "clean completion"
                    Expect.equal input.LastTurnToolCount tools "turn tools"
                    Expect.equal input.LastTurnDurationSeconds duration "turn time"
                    let output, _ = AvatarDirector.step input AvatarDirector.initial
                    Expect.equal (output.Pose = PoseSlot.Proud) proud "substantial threshold"
            testCase "failure and interruption never celebrate"
            <| fun () ->
                for status in [ ItemState.Failed; ItemState.Interrupted ] do
                    let _, tracker = observe 0. (state true) AvatarDirectorFixture.initial

                    let stopped =
                        state false |> withItems [ item "a" ItemKind.Assistant status "failed" None ]

                    let input, _ = observe 4. stopped tracker
                    Expect.equal input.CompletedTurnRevision 0 "no success"
            testCase "new completed compaction produces exactly one revision"
            <| fun () ->
                let compacting = act (ClientAction.CompactContext None) (state false)
                let _, tracker = observe 0. compacting AvatarDirectorFixture.initial

                let compacted =
                    state false
                    |> withItems [ item "summary" ItemKind.Summary ItemState.Complete "summary" None ]

                let input, tracker = observe 1. compacted tracker
                let repeated, _ = observe 2. compacted tracker
                Expect.equal (input.CompactCompletedRevision, repeated.CompactCompletedRevision) (1, 1) "one completion"

                Expect.equal
                    (input.CacheAgeSeconds, repeated.CacheAgeSeconds)
                    (Some 0., Some 1.)
                    "compaction warms cache"

                Expect.equal
                    (AvatarDirector.step input AvatarDirector.initial |> fst).Action
                    (Some Action.Nod)
                    "compact nod"
            testCase "history loading does not masquerade as compact completion"
            <| fun () ->
                let _, tracker = observe 0. (state false) AvatarDirectorFixture.initial

                let historical =
                    state false
                    |> withItems [ item "summary" ItemKind.Summary ItemState.Complete "old" None ]

                let input, _ = observe 1. historical tracker
                Expect.equal input.CompactCompletedRevision 0 "only requested compaction celebrates"
            testCase "ongoing turns exclude historical tools at attachment"
            <| fun () ->
                let history =
                    [
                        for i in 1..3 -> item (string i) ItemKind.Tool ItemState.Complete "old" (Some "read")
                    ]

                let snapshot = state true |> withItems history
                let _, tracker = observe 0. snapshot AvatarDirectorFixture.initial
                let input, _ = observe 1. (settle snapshot) tracker
                Expect.equal input.LastTurnToolCount 0 "historical tools are excluded"
            testCase "completion duration uses client monotonic time"
            <| fun () ->
                let _, tracker =
                    observe 1. { state true with nowMs = 1000L } AvatarDirectorFixture.initial

                let finished =
                    state false
                    |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ]

                let input, _ = observe 1. { finished with nowMs = 5000L } tracker
                Expect.equal input.LastTurnDurationSeconds 4. "client monotonic time"
            testCase "omni palette gazes at workspace and setup is detected"
            <| fun () ->
                let browsing = state false |> act ClientAction.OpenOmniPalette
                let input, _ = observe 0. browsing AvatarDirectorFixture.initial
                Expect.isTrue input.IsBrowsingPanel "palette"
                Expect.isFalse input.IsTypingComposer "empty composer"
                let setup = state false |> act ClientAction.OpenSetup
                let input, _ = observe 0. setup AvatarDirectorFixture.initial
                Expect.isTrue input.HasSetupPrompt "explicit setup"
            testCase "group active member supplies the character hint"
            <| fun () ->
                let snapshot = state false

                let member_ =
                    {
                        session_id = "claude"
                        workspace = GroupWorkspace.DirRw
                        is_coordinator = false
                        worktree_id = None
                        pending_wakes = 0
                        turn_active = Some true
                        handle = "c"
                        muted = false
                        state = Some SessionRunState.Running
                        question = None
                    }

                let group =
                    {
                        group_id = "group"

                        title = "Team"
                        archived = false
                        created_at = 0L
                        updated_at = 0L
                        latest_seq = 0L
                        members = [ member_ ]
                    }

                let view =
                    {
                        order = GroupOrder.Parallel
                        note = false
                        snapshot = group
                        messages = Map.empty
                        answerOptions = Map.empty
                        streams = Map.empty
                        syncedThrough = 0L
                        historyRequest = None
                    }

                let claude =
                    { session true with
                        session = "claude"
                        binding =
                            { (session true).binding with
                                model = "claude-sonnet-4-6"
                                provider = Some "anthropic"
                            }
                    }

                let snapshot =
                    { snapshot with
                        active = ActiveSurface.Group "group"
                        groupDirectory = Map.ofList [ "group", GroupDirectoryEntry.Viewed view ]
                        sessions = snapshot.sessions.observe DetailSource.Read (claude)
                    }

                Expect.equal
                    (DirectorInput.activeCharacterHint snapshot)
                    (Some "claude-sonnet-4-6", Some "anthropic")
                    "active member"

                Expect.equal
                    (DirectorInput.activeCharacterHint
                        { snapshot with
                            sessions = QueryResponseFixtures.cached [ "main", session false ]
                        })
                    (Some "deepseek-reasoner", Some "test")
                    "conversation fallback"

                let _, tracker = observe 0. snapshot AvatarDirectorFixture.initial

                let idleView =
                    { view with
                        snapshot =
                            { group with
                                members =
                                    [
                                        { member_ with
                                            state = Some SessionRunState.Idle
                                        }
                                    ]
                            }
                    }

                let finished =
                    { snapshot with
                        groupDirectory = Map.ofList [ "group", GroupDirectoryEntry.Viewed idleView ]
                        sessions =
                            snapshot.sessions.observe
                                DetailSource.Read
                                ({ claude with
                                    stepping = false
                                    state = SessionRunState.Idle
                                })
                    }

                let finished =
                    ClientConversations.change
                        "claude"
                        (fun view ->
                            ConversationState.updateTimeline
                                (ConversationTimeline.put (item "a" ItemKind.Assistant ItemState.Complete "done" None))
                                view)
                        finished

                let completion, _ = observe 4. finished tracker
                Expect.equal completion.CompletedTurnRevision 1 "group member completion"
        ]

let private ordered position (entry: ClientItem) =
    { entry with
        source = ClientItemSource.Record position
    }

let private outcomeTests =
    testList
        "turn boundaries"
        [
            testCase "only observed model work starts the cache clock and sending clears the cue"
            <| fun () ->
                let observe now =
                    AvatarDirectorFixture.observe now 0 0. 300.

                let idle = state false

                let history =
                    idle |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "old" None ]

                let empty = ClientState.create "/tmp" "draft"

                for snapshot in [ empty; history ] do
                    let _, tracker = observe 0. snapshot AvatarDirectorFixture.initial
                    let input, tracker = observe 240. snapshot tracker
                    Expect.isNone tracker.LastModelActivityAt "history and empty drafts have no live turn"
                    Expect.isNone input.CacheAgeSeconds "no cache cue"

                let running =
                    state true
                    |> withItems [ item "live" ItemKind.Assistant ItemState.Streaming "new" None ]

                let input, tracker = observe 1. running AvatarDirectorFixture.initial
                Expect.equal tracker.LastModelActivityAt (Some 1.) "the observed live stream refreshes the cache clock"
                Expect.isNone input.CacheAgeSeconds "streaming hides cache age"

                let finished =
                    settle running
                    |> withItems [ item "live" ItemKind.Assistant ItemState.Complete "new reply" None ]

                let _, tracker = observe 2. finished tracker
                let drafting = finished |> act (ClientAction.InsertComposerText "next")
                let cue, tracker = observe 242. drafting tracker

                Expect.equal
                    (cue.CacheAgeSeconds, cue.CacheWarnSeconds, cue.InactivitySleepSeconds)
                    (Some 240., 240., 300.)
                    "cache clock ignores drafting"

                let output, _ = AvatarDirector.step cue AvatarDirector.initial

                Expect.equal
                    (output.Emotion, output.Gaze)
                    (DirectorEmotion.Sleepy, DirectorGaze.Composer)
                    "cue remains while typing"

                let sending = drafting |> act ClientAction.ComposerEnter
                let id = sending.pending |> Map.toList |> List.exactlyOne |> fst
                let admission, sent = observe 243. sending tracker
                Expect.isNone admission.CacheAgeSeconds "sending clears the cue before the running snapshot"

                let accepted =
                    sending
                    |> receive (ServerFrame.Reply(HostReply.Accepted(AdmissionKind.Message, id, "main", "next", 1L)))

                Expect.isFalse (accepted.sessions.detail "main").Value.stepping "receipt arrives before stepping"
                Expect.isFalse (accepted.pending.ContainsKey id) "the send is acknowledged"
                let acknowledged, acceptedTracker = observe 244. accepted sent
                Expect.isNone acknowledged.CacheAgeSeconds "acknowledgement keeps the old cue clear"
                Expect.isNone acceptedTracker.LastModelActivityAt "the previous cache timestamp is cleared"
                let started, _ = observe 245. running acceptedTracker
                Expect.isNone started.CacheAgeSeconds "new live turn keeps the cue clear"

                let refused =
                    sending
                    |> receive (
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Refused
                                text = "Message refused."
                            }
                    )

                let rejected, _ = observe 244. refused sent
                Expect.isTrue rejected.HasError "the send was refused"
                Expect.equal rejected.CacheAgeSeconds (Some 242.) "a refusal preserves the cache age"

                let sharing =
                    ClientDrafts.beginMessage "main" "share" "shell output" (MessageOrigin.Shell "shell:share") finished
                    |> fst

                match sharing.pending["share"].request with
                | Request.Message { context_only = true } -> ()
                | request -> failtestf "Expected a context-only message, got %O" request

                let shared, sharingTracker = observe 243. sharing tracker
                Expect.equal shared.CacheAgeSeconds (Some 241.) "context-only sends keep showing the cache age"

                let receivedShare =
                    sharing
                    |> receive (
                        ServerFrame.Reply(HostReply.Accepted(AdmissionKind.Message, "share", "main", "shell-input", 1L))
                    )

                let receivedAge, _ = observe 244. receivedShare sharingTracker
                Expect.equal receivedAge.CacheAgeSeconds (Some 242.) "context-only acknowledgement keeps the timestamp"

                let switched, tracker = observe 245. (switchTo "other" false finished) tracker
                Expect.isNone switched.CacheAgeSeconds "surface switch discards the old cache clock"
                let returned, _ = observe 246. finished tracker
                Expect.isNone returned.CacheAgeSeconds "previous work now appears as history"
            testCase "sending from a selector clears the canonical Session's cache age"
            <| fun () ->
                let id = "session-canonical"

                let snapshot stepping =
                    let initial = state stepping

                    { initial with
                        sessions =
                            QueryResponseFixtures.cached
                                [
                                    id,
                                    { session stepping with
                                        session = id
                                        root = id
                                    }
                                ]
                    }
                    |> ClientConversations.change "main" (fun _ -> ClientConversations.fresh "/tmp")

                let _, tracker = observe 0. (snapshot true) AvatarDirectorFixture.initial
                let _, tracker = observe 1. (snapshot false) tracker
                let idle = snapshot false |> act (ClientAction.InsertComposerText "next")
                let cue, tracker = observe 242. idle tracker
                Expect.equal cue.CacheAgeSeconds (Some 241.) "cache age before submission"

                let unrelated =
                    idle
                    |> ClientConversations.change "other" (fun view -> view)
                    |> ClientDrafts.beginMessage "other" "unrelated" "hello" MessageOrigin.Composer
                    |> fst

                let unaffected, _ = observe 242. unrelated tracker
                Expect.equal unaffected.CacheAgeSeconds (Some 241.) "another selector leaves the cue visible"

                let sending = act ClientAction.ComposerEnter idle

                match sending.pending |> Map.toList |> List.map snd with
                | [ {
                        target = "main"
                        request = Request.Message {
                                                      target = MessageTarget.Selector("main", _)
                                                  }
                    } ] -> ()
                | pending -> failtestf "Expected one selector-addressed message, got %O" pending

                let admission, _ = observe 242. sending tracker
                Expect.isNone admission.CacheAgeSeconds "submission clears the age before model work"
            testCase "posting to the active Group clears the member's cache age"
            <| fun () ->
                let member_ =
                    {
                        session_id = "main"
                        workspace = GroupWorkspace.DirRw
                        is_coordinator = false
                        worktree_id = None
                        pending_wakes = 0
                        turn_active = Some true
                        handle = "agent"
                        muted = false
                        state = Some SessionRunState.Running
                        question = None
                    }

                let view =
                    {
                        order = GroupOrder.Parallel
                        note = false
                        snapshot =
                            {
                                group_id = "group"

                                title = "Team"
                                archived = false
                                created_at = 0L
                                updated_at = 0L
                                latest_seq = 0L
                                members = [ member_ ]
                            }
                        messages = Map.empty
                        answerOptions = Map.empty
                        streams = Map.empty
                        syncedThrough = 0L
                        historyRequest = None
                    }

                let running =
                    { state true with
                        active = ActiveSurface.Group "group"
                        groupDirectory = Map.ofList [ "group", GroupDirectoryEntry.Viewed view ]
                    }

                let _, tracker = observe 0. running AvatarDirectorFixture.initial

                let idleView =
                    { view with
                        snapshot =
                            { view.snapshot with
                                members =
                                    [
                                        { member_ with
                                            state = Some SessionRunState.Idle
                                        }
                                    ]
                            }
                    }

                let idle =
                    { settle running with
                        groupDirectory = Map.ofList [ "group", GroupDirectoryEntry.Viewed idleView ]
                    }

                let _, tracker = observe 1. idle tracker
                let cue, tracker = observe 242. idle tracker
                Expect.equal cue.CacheAgeSeconds (Some 241.) "the idle member's cache age is visible"

                let sending =
                    idle
                    |> act (ClientAction.InsertComposerText "hello")
                    |> act ClientAction.ComposerEnter

                let id =
                    match sending.pending |> Map.toList |> List.map (snd >> _.request) with
                    | [ Request.Group(id, GroupRequest.Post("group", "hello", _)) ] -> id
                    | requests -> failtestf "Expected one post to the active Group, got %O" requests

                let admission, tracker = observe 242. sending tracker
                Expect.isNone admission.CacheAgeSeconds "the pending post clears the age immediately"

                let acknowledged =
                    sending
                    |> receive (
                        ServerFrame.Reply(
                            HostReply.Group(
                                id,
                                GroupReply.Posted
                                    {
                                        group_id = "group"
                                        seq = 1L
                                        id = "post"
                                        sender = GroupSender.User
                                        content = "hello"
                                        created_at = 0L
                                    }
                            )
                        )
                    )

                Expect.isFalse (acknowledged.pending.ContainsKey id) "the post is acknowledged"
                let receipt, tracker = observe 243. acknowledged tracker
                Expect.isFalse receipt.IsStreaming "the receipt arrives before streaming"
                Expect.isNone receipt.CacheAgeSeconds "the cache cue stays clear after acknowledgement"
                Expect.isNone tracker.LastModelActivityAt "the previous cache timestamp is cleared"
            testCase "refused compaction stays awake in flight without starting a cache clock"
            <| fun () ->
                let idle = state false
                let _, tracker = observe 0. idle AvatarDirectorFixture.initial
                let compacting = act (ClientAction.CompactContext None) idle
                let id = compacting.pending |> Map.toList |> List.exactlyOne |> fst
                let pending, tracker = observe 1. compacting tracker
                Expect.isTrue pending.IsThinking "pending compaction holds off sleep"
                Expect.isTrue (AvatarDirector.isActive pending) "the director recognizes UI activity"
                Expect.isNone tracker.LastModelActivityAt "a pending compact does not represent model work"

                let refused =
                    ClientTransition.update
                        0L
                        (ClientEvent.Received(
                            ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request id
                                    code = ProblemCode.Refused
                                    text = "The Session budget is spent."
                                }
                        ))
                        compacting
                    |> fst

                let stopped, tracker = observe 2. refused tracker
                Expect.isFalse stopped.IsThinking "refusal ends compaction"
                Expect.equal stopped.CompactCompletedRevision 0 "no summary completed"

                let later, tracker = AvatarDirectorFixture.observe 242. 0 0. 300. refused tracker
                Expect.isNone tracker.LastModelActivityAt "refusal never writes a model timestamp"
                Expect.isNone later.CacheAgeSeconds "no cache cue after four minutes"
            for wasStepping in [ true; false ] do
                testCase (sprintf "reconnect preserves cache age after disconnect while stepping = %b" wasStepping)
                <| fun () ->
                    let running = state true
                    let _, tracker = observe 1. running AvatarDirectorFixture.initial

                    let before, tracker =
                        if wasStepping then
                            running, tracker
                        else
                            settle running, observe 1. (settle running) tracker |> snd

                    let offline =
                        ClientTransition.update 0L (ClientEvent.Disconnected "test outage") before
                        |> fst

                    Expect.equal
                        (offline.sessions.detail "main").Value.stepping
                        wasStepping
                        "disconnect retains the last Session"

                    let disconnected, tracker = observe 2. offline tracker
                    let during, tracker = observe 300. offline tracker
                    Expect.isFalse tracker.ModelActive "offline Session state is stale"
                    Expect.equal disconnected.CacheAgeSeconds (Some 1.) "disconnect does not stamp an ending"
                    Expect.equal during.CacheAgeSeconds (Some 299.) "cache age grows during the outage"

                    let connected = ClientTransition.update 0L ClientEvent.Reconnected offline |> fst
                    let pending, tracker = observe 600. connected tracker

                    Expect.equal
                        pending.CacheAgeSeconds
                        (Some 599.)
                        "the transport reconnect still has stale Session data"

                    let refreshed =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Session(session false))))
                            connected
                        |> fst

                    let idle, tracker = observe 601. refreshed tracker
                    Expect.isTrue tracker.Connected "fresh Session metadata resumes observation"
                    Expect.equal tracker.LastModelActivityAt (Some 1.) "the pre-outage timestamp is preserved"
                    Expect.equal idle.CacheAgeSeconds (Some 600.) "reconnect retains the real elapsed cache age"
                    Expect.equal idle.CompletedTurnRevision 0 "the idle baseline is not a completion"
            testCase "unavailable reconnect metadata keeps stale stepping offline"
            <| fun () ->
                let running = state true
                let _, tracker = observe 1. running AvatarDirectorFixture.initial

                let offline =
                    ClientTransition.update 0L (ClientEvent.Disconnected "test outage") running
                    |> fst

                let _, tracker = observe 2. offline tracker
                let reconnecting = ClientTransition.update 0L ClientEvent.Reconnected offline |> fst
                let _, tracker = observe 3. reconnecting tracker

                let id =
                    reconnecting.pending
                    |> Map.toList
                    |> List.find (fun (_, pending) -> pending.operation = ClientOperation.SessionMetadata)
                    |> fst

                let empty =
                    reconnecting
                    |> receive (
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Unavailable
                                text = "Session unavailable."
                            }
                    )

                Expect.isFalse (ClientState.hasPendingMetadata None empty) "the metadata request has retired"
                Expect.isEmpty empty.metadataRefresh "the refresh queue is empty"
                Expect.isTrue (empty.sessions.detail "main").Value.stepping "the previous Session still says stepping"
                let input, tracker = observe 4. empty tracker
                Expect.isFalse tracker.Connected "the Session is still stale"
                Expect.isFalse input.IsThinking "stale stepping cannot resume"
                Expect.equal input.CacheAgeSeconds (Some 3.) "the cache clock continues from the outage"
            testCase "idle reconnect metadata ignores old running calls and tracks new calls"
            <| fun () ->
                let task id =
                    HistoryResponseFixtures.task "main" id id "read" TaskRunState.Running

                let running = state true |> receive (ServerFrame.Event(HostEvent.Task(task "old")))
                let _, tracker = observe 1. running AvatarDirectorFixture.initial

                let offline =
                    ClientTransition.update 0L (ClientEvent.Disconnected "test outage") running
                    |> fst

                let _, tracker = observe 2. offline tracker
                let reconnecting = ClientTransition.update 0L ClientEvent.Reconnected offline |> fst
                let _, tracker = observe 3. reconnecting tracker

                let id =
                    reconnecting.pending
                    |> Map.toList
                    |> List.find (fun (_, pending) -> pending.operation = ClientOperation.SessionMetadata)
                    |> fst

                let refreshed =
                    reconnecting
                    |> receive (ServerFrame.Reply(HostReply.SessionDetail(id, session false)))

                Expect.equal
                    (ClientState.activeCalls "main" refreshed |> List.map _.call)
                    [ "task/old" ]
                    "old call remains"

                let idle, tracker = observe 4. refreshed tracker
                Expect.isTrue tracker.Connected "idle metadata refreshes Session facts"
                Expect.isFalse idle.IsRunningTool "the retained running call is stale"
                Expect.equal idle.CacheAgeSeconds (Some 3.) "idle metadata preserves the cache age"
                let stillIdle, tracker = observe 5. refreshed tracker
                Expect.equal stillIdle.CacheAgeSeconds (Some 4.) "the retained call also stays stale on later frames"

                let newCall = refreshed |> receive (ServerFrame.Event(HostEvent.Task(task "new")))
                let activity, tracker = observe 6. newCall tracker
                Expect.isTrue activity.IsRunningTool "a new call is live"
                Expect.equal tracker.LastModelActivityAt (Some 6.) "new work refreshes the clock"

                let nextTurn =
                    newCall |> receive (ServerFrame.Event(HostEvent.Session(session true)))

                let input, tracker = observe 7. nextTurn tracker
                Expect.isTrue tracker.Stepping "a new turn is observed"
                Expect.isNone input.CacheAgeSeconds "the new turn keeps the cue clear"
            testCase "historical failures leave a sleeping character inactive"
            <| fun () ->
                let history =
                    [
                        item "failure" ItemKind.Tool ItemState.Failed "failed" (Some "read")
                        |> ordered 1L
                        item "refusal" ItemKind.Assistant ItemState.Refused "refused" None |> ordered 2L
                        item "notice" ItemKind.Notice ItemState.Complete "old failure notice" None
                        |> ordered 3L
                    ]

                let empty = state false

                let idle, tracker =
                    AvatarDirectorFixture.observe 300. 0 300. 300. empty AvatarDirectorFixture.initial

                let asleep, director = AvatarDirector.step idle AvatarDirector.initial
                Expect.equal asleep.Pose PoseSlot.Doze "the stage is asleep before history arrives"

                let loaded = empty |> withItems history
                let switched = switchTo "other" false empty

                let attached =
                    { switched with
                        conversations =
                            switched.conversations.Add(
                                "other",
                                ((loaded.conversations["main"]) |> ConversationState.bind ("other"))
                            )
                    }

                let tail =
                    item "tail" ItemKind.Assistant ItemState.Complete "before outage" None
                    |> ordered 4L

                let beforeOutage = empty |> withItems [ tail ]
                let _, previous = observe 0. beforeOutage AvatarDirectorFixture.initial

                let _, offline =
                    observe
                        1.
                        { beforeOutage with
                            connection = ConnectionState.Disconnected
                        }
                        previous

                let replay =
                    beforeOutage
                    |> withItems (tail :: (history |> List.mapi (fun i entry -> ordered (5L + int64 i) entry)))

                let loading =
                    beforeOutage
                    |> ClientConversations.change "main" (fun view ->
                        { view with
                            historyRequest = Some("history", None)
                        })

                let _, awaitingHistory = observe 2. loading offline

                for snapshot, prior in [ loaded, tracker; attached, tracker; replay, offline; replay, awaitingHistory ] do
                    let input, next = AvatarDirectorFixture.observe 301. 0 301. 300. snapshot prior
                    let output, director = AvatarDirectorFixture.step input prior next director
                    Expect.equal output.Pose PoseSlot.Doze "history does not wake the character"
                    Expect.isFalse next.HasError "history never latches an outcome error"
                    Expect.isFalse (AvatarDirector.isActive input) "history does not hold off sleep"

                    let later, next = AvatarDirectorFixture.observe 900. 0 900. 300. snapshot next
                    let output, _ = AvatarDirector.step later director
                    Expect.isFalse next.HasError "unchanged history stays clear"
                    Expect.equal output.Pose PoseSlot.Doze "the character stays asleep"

                let _, tracker = observe 301. loaded tracker

                let liveError =
                    item "live" ItemKind.Notice ItemState.Complete "new failure" None |> ordered 4L

                let input, _ = observe 302. (empty |> withItems (history @ [ liveError ])) tracker
                Expect.isTrue input.HasError "a new failure appended after the established tail is live"
                Expect.equal (AvatarDirector.step input director |> fst).Pose PoseSlot.Fluster "live failure flusters"
            testCase "attachment-only drafts keep the character active"
            <| fun () ->
                let snapshot =
                    state false
                    |> ClientConversations.change "main" (fun view ->
                        { view with
                            attachments =
                                [
                                    {
                                        id = "image"
                                        path = "/tmp/image.png"
                                        label = "image.png"
                                    }
                                ]
                        })

                let input, _ = observe 0. snapshot AvatarDirectorFixture.initial
                Expect.equal (ClientState.composerEditor snapshot).Length 0 "editor is empty"
                Expect.isTrue input.IsTypingComposer "attachment is part of the draft"
                Expect.isTrue (AvatarDirector.isActive input) "draft holds off sleep"
            for text, isError in [ "The model request failed: HTTP 500", true; "Interrupted.", false ] do
                testCase text
                <| fun () ->
                    let _, tracker = observe 0. (state true) AvatarDirectorFixture.initial

                    let stopped =
                        state false
                        |> withItems [ item "notice" ItemKind.Notice ItemState.Complete text None ]

                    let input, tracker = observe 4. stopped tracker
                    let output, _ = AvatarDirector.step input AvatarDirector.initial
                    Expect.equal input.HasError isError "error notices affect expression"
                    Expect.equal input.CompletedTurnRevision 0 "notice is not completion"
                    Expect.notEqual output.Pose PoseSlot.Proud "never celebrates"

                    if isError then
                        Expect.equal output.Pose PoseSlot.Fluster "error flusters"

                    let nextTurn =
                        { stopped with
                            sessions = QueryResponseFixtures.cached [ "main", session true ]
                        }

                    let restarted, tracker = observe 5. nextTurn tracker
                    Expect.isFalse restarted.HasError "starting a new turn clears the old error"

                    let finished =
                        settle nextTurn
                        |> withItems
                            [
                                item "notice" ItemKind.Notice ItemState.Complete text None
                                item "reply" ItemKind.Assistant ItemState.Complete "ok" None
                            ]

                    let completed, _ = observe 6. finished tracker
                    Expect.isFalse completed.HasError "successful turn clears the error"
                    Expect.equal completed.CompletedTurnRevision 1 "recovery completes normally"
            testCase "history caught up during a live turn cannot latch an error"
            <| fun () ->
                let idle =
                    state false
                    |> withItems [ item "old" ItemKind.User ItemState.Complete "old" None |> ordered 1L ]

                let _, tracker = observe 0. idle AvatarDirectorFixture.initial

                let running =
                    { idle with
                        sessions = idle.sessions.observe DetailSource.Read (session true)
                    }

                let loading, _ =
                    ClientState.requestHistory
                        false
                        "main"
                        None
                        { ConversationQuery.empty with
                            after = Some 1L
                        }
                        running

                let historyId = loading.conversations["main"].historyRequest |> Option.get |> fst
                let _, tracker = observe 1. loading tracker

                let historical =
                    HistoryResponseFixtures.notice "main" "historical" None 2L "Missed prior failure."

                let page = HistoryResponseFixtures.page [ historical ] [] None

                let replayed =
                    loading
                    |> receive (ServerFrame.Reply(HostReply.History(historyId, "main", page)))

                Expect.isNone replayed.conversations["main"].historyRequest "catch-up finished"
                Expect.isTrue (replayed.conversations["main"].items.ContainsKey "input:historical") "notice was loaded"

                let catchUp, tracker = observe 2. replayed tracker
                let later, tracker = observe 3. replayed tracker

                for input in [ catchUp; later ] do
                    Expect.isTrue input.IsThinking "the live turn is still stepping"
                    Expect.isFalse input.HasError "history does not latch an error"

                    Expect.notEqual
                        (AvatarDirector.step input AvatarDirector.initial |> fst).Pose
                        PoseSlot.Fluster
                        "no fluster"

                let live =
                    HistoryResponseFixtures.notice "main" "live" (Some "historical") 3L "Live failure."

                let input, tracker =
                    observe 4. (replayed |> receive (ServerFrame.Event(HostEvent.Message live))) tracker

                Expect.isTrue tracker.HasError "a live notice still latches an error"

                Expect.equal
                    (AvatarDirector.step input AvatarDirector.initial |> fst).Pose
                    PoseSlot.Fluster
                    "live failure flusters"
            testCase "waiting with a question never completes a turn"
            <| fun () ->
                let _, tracker = observe 0. (state true) AvatarDirectorFixture.initial

                let waiting =
                    { state false with
                        sessions =
                            QueryResponseFixtures.cached
                                [
                                    "main",
                                    { session false with
                                        state = SessionRunState.Waiting
                                        question =
                                            Some
                                                {
                                                    id = "q"
                                                    kind = QuestionKind.Prompt
                                                    text = "Choose"
                                                    options = [ "A"; "B" ]
                                                }
                                    }
                                ]
                    }
                    |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "Choose" None ]

                let input, _ = observe 4. waiting tracker
                Expect.isTrue input.HasQuestion "question is pending"
                Expect.equal input.CompletedTurnRevision 0 "waiting is not completion"

                Expect.notEqual
                    (AvatarDirector.step input AvatarDirector.initial |> fst).Pose
                    PoseSlot.Proud
                    "no celebration"
            testCase "a completed assistant from before the turn cannot complete an empty turn"
            <| fun () ->
                let snapshot =
                    state true
                    |> withItems [ item "old" ItemKind.Assistant ItemState.Complete "old" None ]

                let _, tracker = observe 0. snapshot AvatarDirectorFixture.initial
                let input, _ = observe 4. (settle snapshot) tracker
                Expect.equal input.CompletedTurnRevision 0 "requires current assistant"
            testCase "assistant completing in its existing streaming slot belongs to this turn"
            <| fun () ->
                let snapshot =
                    state true
                    |> withItems [ item "a" ItemKind.Assistant ItemState.Streaming "working" None ]

                let _, tracker = observe 0. snapshot AvatarDirectorFixture.initial

                let input, _ =
                    observe
                        4.
                        (settle snapshot
                         |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ])
                        tracker

                Expect.equal input.CompletedTurnRevision 1 "completion includes an attached live stream"
            testCase "paginating historical tools during a trivial reply never inflates turn tools"
            <| fun () ->
                let user = item "user" ItemKind.User ItemState.Complete "hello" None |> ordered 10L
                let snapshot = state true |> withItems [ user ]
                let _, tracker = observe 0. snapshot AvatarDirectorFixture.initial

                let loaded =
                    snapshot
                    |> withItems
                        [
                            item "old1" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 1L
                            item "old2" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 2L
                            user
                            item "a" ItemKind.Assistant ItemState.Complete "hi" None |> ordered 11L
                        ]

                let _, tracker = observe 0.5 loaded tracker
                let input, _ = observe 1. (settle loaded) tracker
                Expect.equal input.CompletedTurnRevision 1 "actual reply completed"
                Expect.equal input.LastTurnToolCount 0 "old tools excluded"

                Expect.notEqual
                    (AvatarDirector.step input AvatarDirector.initial |> fst).Pose
                    PoseSlot.Proud
                    "trivial reply"
            testCase "history tools cannot count when attaching before any turn boundary is loaded"
            <| fun () ->
                let _, tracker = observe 0. (state true) AvatarDirectorFixture.initial

                let finished =
                    state false
                    |> withItems
                        [
                            item "old1" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 1L
                            item "old2" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 2L
                            item "a" ItemKind.Assistant ItemState.Complete "hi" None |> ordered 11L
                        ]

                let input, _ = observe 1. finished tracker
                Expect.equal input.LastTurnToolCount 0 "absence of a boundary is not evidence of current tools"

                Expect.notEqual
                    (AvatarDirector.step input AvatarDirector.initial |> fst).Pose
                    PoseSlot.Proud
                    "no history-driven celebration"
            for ending in [ "failure"; "interruption"; "disconnect"; "empty completion" ] do
                testCase ("compact " + ending + " cannot be revived by historical summary")
                <| fun () ->
                    let tail =
                        item "tail" ItemKind.Assistant ItemState.Complete "before" None |> ordered 10L

                    let snapshot = state false |> withItems [ tail ]
                    let compacting = act (ClientAction.CompactContext None) snapshot
                    let _, tracker = observe 0. compacting AvatarDirectorFixture.initial
                    Expect.isTrue tracker.Compacting "request is active"

                    let failed =
                        match ending with
                        | "failure" ->
                            snapshot
                            |> withItems
                                [
                                    tail
                                    item "failure" ItemKind.Notice ItemState.Complete "Compaction failed: HTTP 500" None
                                    |> ordered 11L
                                ]
                        | "interruption" ->
                            snapshot
                            |> withItems
                                [
                                    tail
                                    item "interrupt" ItemKind.Notice ItemState.Complete "Compaction interrupted." None
                                    |> ordered 11L
                                ]
                        | "disconnect" ->
                            { snapshot with
                                connection = ConnectionState.Disconnected
                            }
                        | _ -> snapshot

                    let input, tracker = observe 1. failed tracker
                    Expect.isFalse tracker.Compacting "terminal outcome clears operation"
                    Expect.equal input.CompactCompletedRevision 0 "no success"

                    let historical =
                        failed
                        |> withItems
                            [
                                item "old" ItemKind.Summary ItemState.Complete "old summary" None |> ordered 1L
                                tail
                            ]

                    let input, _ = observe 2. historical tracker
                    Expect.equal input.CompactCompletedRevision 0 "pagination cannot revive operation"
            testCase "a new compact request can succeed after a failed compact"
            <| fun () ->
                let before =
                    item "tail" ItemKind.Assistant ItemState.Complete "before" None |> ordered 10L

                let first =
                    state false |> withItems [ before ] |> act (ClientAction.CompactContext None)

                let _, tracker = observe 0. first AvatarDirectorFixture.initial

                let failure =
                    item "failure" ItemKind.Notice ItemState.Complete "Compaction failed: HTTP 500" None
                    |> ordered 11L

                let failed = { first with pending = Map.empty } |> withItems [ before; failure ]
                let input, tracker = observe 1. failed tracker
                Expect.isTrue input.HasError "first compact failed"
                let retry = act (ClientAction.CompactContext None) failed
                let input, tracker = observe 2. retry tracker
                Expect.isFalse input.HasError "new operation clears the old error"
                Expect.isTrue tracker.Compacting "new compact request is tracked"

                let summary =
                    item "summary" ItemKind.Summary ItemState.Complete "new" None |> ordered 12L

                let finished = { retry with pending = Map.empty } |> withItems [ summary ]
                let input, _ = observe 3. finished tracker
                Expect.equal input.CompactCompletedRevision 1 "only successful retry completes"
                Expect.isFalse input.HasError "success stays clear"
            testCase "only a newer summary completes an accepted in-flight compact"
            <| fun () ->
                let tail =
                    item "tail" ItemKind.Assistant ItemState.Complete "before" None |> ordered 10L

                let compacting =
                    state false |> withItems [ tail ] |> act (ClientAction.CompactContext None)

                let _, tracker = observe 0. compacting AvatarDirectorFixture.initial

                let running =
                    { compacting with
                        pending = Map.empty
                        sessions = QueryResponseFixtures.cached [ "main", session true ]
                    }

                let _, tracker = observe 0.1 running tracker
                Expect.isTrue tracker.Compacting "accepted operation remains in flight"

                let history =
                    running
                    |> withItems
                        [
                            item "old" ItemKind.Summary ItemState.Complete "old" None |> ordered 1L
                            tail
                        ]

                let input, tracker = observe 0.2 history tracker
                Expect.equal input.CompactCompletedRevision 0 "older summary is ignored even while compacting"

                let done_ =
                    settle running
                    |> withItems [ item "summary" ItemKind.Summary ItemState.Complete "new" None |> ordered 11L ]

                let input, tracker = observe 1. done_ tracker
                Expect.equal input.CompactCompletedRevision 1 "newer summary completes even when old tail was pruned"
                Expect.isFalse tracker.Compacting "completed operation clears"
            testCase "switching surfaces discards proud beats and thinking timers"
            <| fun () ->
                let advance now snapshot (tracker, director) =
                    let input, nextTracker = observe now snapshot tracker

                    let output, nextDirector =
                        AvatarDirectorFixture.step input tracker nextTracker director

                    output, (nextTracker, nextDirector)

                let _, tracking =
                    advance 0. (state true) (AvatarDirectorFixture.initial, AvatarDirector.initial)

                let done_ =
                    state false
                    |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ]

                let proud, tracking = advance 4. done_ tracking
                Expect.equal proud.Pose PoseSlot.Proud "A celebrates"
                let idle, _ = advance 4.1 (switchTo "other" false done_) tracking
                Expect.equal (idle.Pose, idle.Emotion) (PoseSlot.Natural, DirectorEmotion.Calm) "B starts clean"

                let _, tracking =
                    advance 0. (state true) (AvatarDirectorFixture.initial, AvatarDirector.initial)

                let deep, tracking = advance 19. (state true) tracking
                Expect.isTrue deep.DeepConcentration "A has been thinking"
                let fresh = switchTo "other" true (state true)
                let first, tracking = advance 19. fresh tracking
                let later, _ = advance 20. fresh tracking

                for value in [ first; later ] do
                    Expect.isFalse value.DeepConcentration "B thinking starts at zero"
                    Expect.equal value.Emote EmoteOverlay.NoEmote "A provider waiting cue cannot leak"
        ]


let tests =
    testList "client avatar state/unit" [ preferencesTests; bridgeTests; outcomeTests ]
