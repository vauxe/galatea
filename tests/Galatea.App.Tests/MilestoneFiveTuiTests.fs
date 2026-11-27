module Galatea.App.MilestoneFiveTuiTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open SkiaSharp
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private act action state =
    ClientTransition.update (ClientEvent.Act action) state |> fst

let private observe now state tracker =
    AvatarDirectorBridge.observe now 0 0. 30. state tracker

let private palette = TerminalTheme.avatarPalette
let private interaction = AvatarInteraction.createForDisplay AvatarDisplay.Chars

let private session stepping =
    { instance = "fixture"
      session = "main"
      selector = "main"
      title = None
      preview = ""
      parent = None
      root = "main"
      profile = None
      workspace_write = None
      head = None
      state =
        if stepping then
            SessionRunState.Running
        else
            SessionRunState.Idle
      stepping = stepping
      question = None
      binding =
        { provider = Some "test"
          model = "deepseek-reasoner"
          reasoning_effort = None
          workdir = "/tmp"
          tools = []
          permission_mode = SessionPermissionMode.Auto }
      budget_limit = None
      tokens_charged = 0L
      context =
        { estimated_tokens = Some 0L
          window_tokens = 1000L } }

let private state stepping =
    let initial = ClientState.create "/tmp" "main"
    let current = session stepping

    { initial with
        connected = true
        sessions = Map.ofList [ "main", current ]
        conversations =
            initial.conversations.Add(
                "main",
                { initial.conversations["main"] with
                    session = Some "main"
                    modelChoice = BindingChoice.Explicit current.binding.model
                    providerChoice = BindingChoice.Explicit "test" }
            ) }

let private item id kind status text tool =
    { id = id
      kind = kind
      label = id
      tool = tool
      textContent = ClientText.ofString text
      source = ClientItemSource.Local
      state = status
      call = None
      turn = None
      record = None
      arguments = None
      summary = None
      diff = None
      parts = []
      availability = None
      partCount = None
      fullText = Map.empty
      metadata = None }

let private withItems (items: ClientItem list) (snapshot: ClientSnapshot) =
    ClientConversations.change
        "main"
        (fun view ->
            { view with
                items = items |> List.map (fun item -> item.id, item) |> Map.ofList
                displayOrder = System.Collections.Immutable.ImmutableList.CreateRange(items |> List.map _.id) })
        snapshot

let private settle (snapshot: ClientSnapshot) =
    { snapshot with
        sessions = snapshot.sessions.Add("main", session false) }

let private waitFor label condition =
    task {
        let timer = Stopwatch.StartNew()

        while not (condition ()) do
            if timer.Elapsed.TotalSeconds > 5. then
                failtestf "Timed out: %s" label

            do! Task.Delay 10
    }

type private Packs(?installed: bool) =
    let root = TestPaths.temporaryPath "m5b-"
    let companions = Path.Combine(root, "companions")

    let add id =
        let directory = Path.Combine(companions, id)
        Directory.CreateDirectory directory |> ignore
        use bitmap = new SKBitmap(32, 48, SKColorType.Rgba8888, SKAlphaType.Premul)
        use canvas = new SKCanvas(bitmap)
        canvas.Clear SKColors.Transparent
        use paint = new SKPaint(Color = SKColors.Coral)
        canvas.DrawRect(SKRect(8.f, 2.f, 28.f, 48.f), paint)
        use png = SKImage.FromBitmap bitmap
        use bytes = png.Encode(SKEncodedImageFormat.Png, 100)
        File.WriteAllBytes(Path.Combine(directory, "pose.png"), bytes.ToArray())
        File.WriteAllBytes(Path.Combine(directory, "proud.png"), bytes.ToArray())
        File.WriteAllText(Path.Combine(directory, "LICENSE.txt"), "Synthetic test art. MIT.")

        let json =
            """{"schema_version":1,"id":"ID","display_name":"Fixture","author":"Test","license":"MIT","license_file":"LICENSE.txt","model_match":["ID"],"canvas":{"width":32,"height":48},"face_rect":{"x":8,"y":4,"width":16,"height":12,"rotation_deg":0},"poses":{"natural":"pose.png","proud":"proud.png","doze":"pose.png"}}"""

        File.WriteAllText(Path.Combine(directory, "pack.json"), json.Replace("ID", id))

    do
        Directory.CreateDirectory companions |> ignore

        if defaultArg installed true then
            add "deepseek"
            add "claude"

    member _.Root = root
    member _.Directory = companions
    member _.Add id = add id
    member _.Preferences = Path.Combine(root, "tui.json")

    interface IDisposable with
        member _.Dispose() = Directory.Delete(root, true)

let private companionState model =
    let snapshot = state false

    ClientConversations.change
        "main"
        (fun view ->
            { view with
                modelChoice = BindingChoice.Explicit model })
        snapshot

let private render (view: CompanionView) avatar snapshot width height =
    view.Publish(width, height, avatar, snapshot)
    view.RenderBackdrop(width, height, avatar, ignore, palette)

let private draw width height element =
    let bounds =
        { Rect.Empty with
            Width = width
            Height = height }

    let layout = UiLayout.arrange UiViewState.Empty "" element bounds bounds
    let cells = CellBuffer(width, height)

    let theme = TerminalTheme.theme palette
    let path = System.Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)

    UiDraw.draw theme UiViewState.Empty "" path ValueNone theme.Text cells layout
    |> ignore

    cells

let private preferencesTests =
    testList
        "preferences"
        [ testCase "legacy and null companion settings use defaults"
          <| fun () ->
              use packs = new Packs(installed = false)

              for json in [ "{}"; """{"notifications":"bell"}"""; """{"companion":null}""" ] do
                  File.WriteAllText(packs.Preferences, json)

                  Expect.equal
                      (ClientPreferences.load packs.Preferences |> ok).companion
                      CompanionOptions.defaults
                      "legacy default"
          testCase "all companion options round trip and defaults are omitted"
          <| fun () ->
              use packs = new Packs(installed = false)

              for mode in [ CompanionMode.Auto; CompanionMode.Character "claude"; CompanionMode.Off ] do
                  for display in
                      [ AvatarDisplay.Auto
                        AvatarDisplay.Chars
                        AvatarDisplay.Braille
                        AvatarDisplay.Kitty
                        AvatarDisplay.Sixel ] do
                      let preferences =
                          { ClientPreferences.defaults with
                              companion =
                                  { Mode = mode
                                    Display = display
                                    Emotes = false } }

                      ClientPreferences.save packs.Preferences preferences |> ok
                      Expect.equal (ClientPreferences.load packs.Preferences |> ok) preferences "round trip"

              ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
              Expect.isFalse ((File.ReadAllText packs.Preferences).Contains "companion") "default omitted"
          testCase "malformed companion options are rejected on load and save"
          <| fun () ->
              use packs = new Packs(installed = false)

              for value in
                  [ """{"mode":"../escape"}"""
                    """{"mode":42}"""
                    """{"display":"invalid"}"""
                    """{"emotes":"yes"}"""
                    """{"unknown":true}""" ] do
                  File.WriteAllText(packs.Preferences, "{\"companion\":" + value + "}")
                  Expect.isError (ClientPreferences.load packs.Preferences) "invalid external input"

              let bad =
                  { ClientPreferences.defaults with
                      companion =
                          { CompanionOptions.defaults with
                              Mode = CompanionMode.Character "../bad" } }

              Expect.isError (ClientPreferences.save packs.Preferences bad) "invalid save refused" ]

let private bridgeTests =
    testList
        "bridge"
        [ testCase "thinking and shell tools select distinct activity"
          <| fun () ->
              let thinking, _ = observe 0. (state true) AvatarDirectorBridge.initial
              Expect.isTrue thinking.IsThinking "stepping"

              let shell =
                  ClientConversations.change
                      "main"
                      (fun view ->
                          { view with
                              shellRunning = Some "shell" })
                      (state true)

              let tools, _ = observe 0. shell AvatarDirectorBridge.initial
              Expect.isTrue tools.IsRunningTool "local shell"
              Expect.isFalse tools.IsThinking "tool wins"
          for name in [ "web_fetch"; "mcp_read"; "mcp/docs"; "shell" ] do
              testCase ("running tool " + name)
              <| fun () ->
                  let snapshot =
                      state true
                      |> withItems [ item "tool" ItemKind.Tool ItemState.Running "" (Some name) ]

                  let input, _ = observe 0. snapshot AvatarDirectorBridge.initial
                  Expect.isTrue input.IsRunningTool "running tool"
                  Expect.equal input.IsExploringWebOrMcp (name <> "shell") "exploration"
                  Expect.isFalse input.IsThinking "tool is not provider thinking"
          testCase "streaming lip steps advance only when text grows"
          <| fun () ->
              let stream text =
                  state true
                  |> withItems [ item "a" ItemKind.Assistant ItemState.Streaming text None ]

              let first, tracker = observe 0. (stream "a") AvatarDirectorBridge.initial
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
                      [ item "a" ItemKind.Assistant ItemState.Streaming "a" None
                        item "b" ItemKind.Assistant ItemState.Streaming "b" None ]

              let input, _ = observe 0. simultaneous AvatarDirectorBridge.initial
              Expect.equal input.StreamingChunkCount 2 "each growing assistant contributes a chunk"
          for used, window, expected in [ 900L, 1000L, 0.9f; 2000L, 1000L, 1.f; -10L, 1000L, 0.f; 100L, 0L, 0.f ] do
              testCase (sprintf "context pressure %d / %d" used window)
              <| fun () ->
                  let snapshot = state false

                  let value =
                      { session false with
                          context =
                              { estimated_tokens = Some used
                                window_tokens = window } }

                  let input, _ =
                      observe
                          0.
                          { snapshot with
                              sessions = Map.ofList [ "main", value ] }
                          AvatarDirectorBridge.initial

                  Expect.floatClose Accuracy.medium (float input.ContextPressure) (float expected) "bounded ratio"
          for panel in
              [ PanelState.Close
                PanelState.Leave
                PanelState.Sessions
                    { SessionBrowserState.Empty with
                        deletion = Some(SessionDeletion.Confirm("main", false)) }
                PanelState.ProfileDetail(ProfileDetail.ConfirmDelete "p")
                PanelState.ChannelDetail(ChannelDetail.ConfirmDelete "c") ] do
              testCase (sprintf "destructive %A" panel.kind)
              <| fun () ->
                  let input, _ =
                      observe
                          0.
                          { state false with
                              panel = Some(ClientPanel.create "main" panel) }
                          AvatarDirectorBridge.initial

                  Expect.isTrue input.HasDestructiveConfirm "destructive confirmation"
          testCase "setup and destructive approval prompts are recognized"
          <| fun () ->
              let unconfigured =
                  { ClientState.create "/tmp" "draft" with
                      connected = true
                      conversationDefaults = Some SettingsFixtures.unconfigured }

              let setup, _ = observe 0. unconfigured AvatarDirectorBridge.initial

              Expect.isTrue setup.HasSetupPrompt "unconfigured"
              let snapshot = state true

              let question =
                  { id = "q"
                    kind = QuestionKind.Approval
                    text = "Delete files"
                    options = [ "Deny"; "Approve once" ] }

              let current =
                  { session true with
                      question = Some question }

              let input, _ =
                  observe
                      0.
                      { snapshot with
                          sessions = Map.ofList [ "main", current ] }
                      AvatarDirectorBridge.initial

              Expect.isTrue input.HasDestructiveConfirm "approval"
              Expect.isTrue input.HasQuestion "question"
          testCase "focus event immediately sleeps and pauses the director"
          <| fun () ->
              let snapshot =
                  ClientTransition.update (ClientEvent.TerminalFocusChanged false) (state false)
                  |> fst

              let input, _ = observe 0. snapshot AvatarDirectorBridge.initial
              let output, _ = AvatarDirector.step input AvatarDirector.initial
              Expect.isFalse input.WindowFocused "actual client focus field"
              Expect.isTrue output.Paused "pause"
              Expect.equal output.Pose PoseSlot.Doze "sleep"
          for duration, tools, proud in [ 1., 0, false; 4., 0, true; 1., 2, true ] do
              testCase (sprintf "completion %.0fs %d tools" duration tools)
              <| fun () ->
                  let _, tracker = observe 0. (state true) AvatarDirectorBridge.initial

                  let snapshot =
                      state true
                      |> withItems
                          [ for i in 1..tools do
                                yield item (string i) ItemKind.Tool ItemState.Running "" (Some "read")
                            yield item "a" ItemKind.Assistant ItemState.Complete "done" None ]

                  let _, tracker = observe (duration / 2.) snapshot tracker

                  let finished =
                      settle snapshot
                      |> withItems
                          [ for i in 1..tools do
                                yield item (string i) ItemKind.Tool ItemState.Complete "" (Some "read")
                            yield item "a" ItemKind.Assistant ItemState.Complete "done" None ]

                  let input, _ = observe duration finished tracker
                  Expect.equal input.CompletedTurnRevision 1 "clean completion"
                  Expect.equal input.LastTurnToolCount tools "turn tools"
                  Expect.equal input.LastTurnDurationSeconds duration "turn time"
                  let output, _ = AvatarDirector.step input AvatarDirector.initial
                  Expect.equal (output.Pose = PoseSlot.Proud) proud "substantial threshold"
          testCase "failure and interruption never celebrate"
          <| fun () ->
              for status in [ ItemState.Failed; ItemState.Interrupted ] do
                  let _, tracker = observe 0. (state true) AvatarDirectorBridge.initial

                  let stopped =
                      state false |> withItems [ item "a" ItemKind.Assistant status "failed" None ]

                  let input, _ = observe 4. stopped tracker
                  Expect.equal input.CompletedTurnRevision 0 "no success"
          testCase "new completed compaction produces exactly one revision"
          <| fun () ->
              let compacting = act (ClientAction.CompactContext None) (state false)
              let _, tracker = observe 0. compacting AvatarDirectorBridge.initial

              let compacted =
                  state false
                  |> withItems [ item "summary" ItemKind.Summary ItemState.Complete "summary" None ]

              let input, tracker = observe 1. compacted tracker
              let repeated, _ = observe 2. compacted tracker
              Expect.equal (input.CompactCompletedRevision, repeated.CompactCompletedRevision) (1, 1) "one completion"

              Expect.equal
                  (AvatarDirector.step input AvatarDirector.initial |> fst).Action
                  (Some Action.Nod)
                  "compact nod"
          testCase "history loading does not masquerade as compact completion"
          <| fun () ->
              let _, tracker = observe 0. (state false) AvatarDirectorBridge.initial

              let historical =
                  state false
                  |> withItems [ item "summary" ItemKind.Summary ItemState.Complete "old" None ]

              let input, _ = observe 1. historical tracker
              Expect.equal input.CompactCompletedRevision 0 "only requested compaction celebrates"
          testCase "ongoing turns exclude historical tools at attachment"
          <| fun () ->
              let history =
                  [ for i in 1..3 -> item (string i) ItemKind.Tool ItemState.Complete "old" (Some "read") ]

              let snapshot = state true |> withItems history
              let _, tracker = observe 0. snapshot AvatarDirectorBridge.initial
              let input, _ = observe 1. (settle snapshot) tracker
              Expect.equal input.LastTurnToolCount 0 "historical tools are excluded"
          testCase "completion duration includes time while animation is paused"
          <| fun () ->
              let _, tracker =
                  observe 1. { state true with nowMs = 1000L } AvatarDirectorBridge.initial

              let finished =
                  state false
                  |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ]

              let input, _ = observe 1. { finished with nowMs = 5000L } tracker
              Expect.equal input.LastTurnDurationSeconds 4. "client monotonic time"
          testCase "omni palette gazes at workspace and quick setup is detected"
          <| fun () ->
              let browsing = state false |> act ClientAction.OpenOmniPalette
              let input, _ = observe 0. browsing AvatarDirectorBridge.initial
              Expect.isTrue input.IsBrowsingPanel "palette"
              Expect.isFalse input.IsTypingComposer "empty composer"
              let setup = state false |> act (ClientAction.OpenPanel PanelKind.QuickSetup)
              let input, _ = observe 0. setup AvatarDirectorBridge.initial
              Expect.isTrue input.HasSetupPrompt "explicit quick setup"
          testCase "channel active member supplies the character hint"
          <| fun () ->
              let snapshot = state false

              let member_ =
                  { actor_kind = ChannelActorKind.Session
                    actor_id = "claude"
                    handle = "c"
                    muted = false
                    last_seen_seq = 0L
                    joined_at = 0L
                    state = Some SessionRunState.Running
                    question = None }

              let channel =
                  { channel_id = "channel"
                    kind = ChannelKind.Group
                    title = "Team"
                    ttl_budget = 10
                    coordinator = None
                    archived = false
                    created_at = 0L
                    updated_at = 0L
                    latest_seq = 0L
                    members = [ member_ ] }

              let view =
                  { snapshot = channel
                    messages = Map.empty
                    streams = Map.empty
                    syncedThrough = 0L
                    historyRequest = None
                    sender = None }

              let claude =
                  { session true with
                      session = "claude"
                      binding =
                          { (session true).binding with
                              model = "claude-sonnet-4-6"
                              provider = Some "anthropic" } }

              let snapshot =
                  { snapshot with
                      active = ActiveSurface.Channel "channel"
                      channels = Map.ofList [ "channel", view ]
                      sessions = snapshot.sessions.Add("claude", claude) }

              Expect.equal
                  (AvatarDirectorBridge.activeCharacterHint snapshot)
                  (Some "claude-sonnet-4-6", Some "anthropic")
                  "active member"

              Expect.equal
                  (AvatarDirectorBridge.activeCharacterHint { snapshot with sessions = Map.empty })
                  (Some "deepseek-reasoner", Some "test")
                  "conversation fallback"

              let _, tracker = observe 0. snapshot AvatarDirectorBridge.initial

              let idleView =
                  { view with
                      snapshot =
                          { channel with
                              members =
                                  [ { member_ with
                                        state = Some SessionRunState.Idle } ] } }

              let finished =
                  { snapshot with
                      channels = Map.ofList [ "channel", idleView ]
                      sessions =
                          snapshot.sessions.Add(
                              "claude",
                              { claude with
                                  stepping = false
                                  state = SessionRunState.Idle }
                          ) }

              let finished =
                  ClientConversations.change
                      "claude"
                      (fun view ->
                          ConversationItems.put (item "a" ItemKind.Assistant ItemState.Complete "done" None) view)
                      finished

              let completion, _ = observe 4. finished tracker
              Expect.equal completion.CompletedTurnRevision 1 "channel member completion" ]

let private ordered position (entry: ClientItem) =
    { entry with
        source = ClientItemSource.Record position }

let private switchTo target stepping (snapshot: ClientSnapshot) =
    let current =
        { session stepping with
            session = target
            root = target }

    { snapshot with
        active = ActiveSurface.Session target
        sessions = snapshot.sessions.Add(target, current)
        conversations =
            snapshot.conversations.Add(
                target,
                { snapshot.conversations["main"] with
                    items = Map.empty
                    displayOrder = System.Collections.Immutable.ImmutableList.Empty }
            ) }

let private outcomeTests =
    testList
        "turn boundaries"
        [ for text, isError in [ "The model request failed: HTTP 500", true; "Interrupted.", false ] do
              testCase text
              <| fun () ->
                  let _, tracker = observe 0. (state true) AvatarDirectorBridge.initial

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
                          sessions = Map.ofList [ "main", session true ] }

                  let restarted, tracker = observe 5. nextTurn tracker
                  Expect.isFalse restarted.HasError "starting a new turn clears the old error"

                  let finished =
                      settle nextTurn
                      |> withItems
                          [ item "notice" ItemKind.Notice ItemState.Complete text None
                            item "reply" ItemKind.Assistant ItemState.Complete "ok" None ]

                  let completed, _ = observe 6. finished tracker
                  Expect.isFalse completed.HasError "successful turn clears the error"
                  Expect.equal completed.CompletedTurnRevision 1 "recovery completes normally"
          testCase "waiting with a question never completes a turn"
          <| fun () ->
              let _, tracker = observe 0. (state true) AvatarDirectorBridge.initial

              let waiting =
                  { state false with
                      sessions =
                          Map.ofList
                              [ "main",
                                { session false with
                                    state = SessionRunState.Waiting
                                    question =
                                        Some
                                            { id = "q"
                                              kind = QuestionKind.Prompt
                                              text = "Choose"
                                              options = [ "A"; "B" ] } } ] }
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

              let _, tracker = observe 0. snapshot AvatarDirectorBridge.initial
              let input, _ = observe 4. (settle snapshot) tracker
              Expect.equal input.CompletedTurnRevision 0 "requires current assistant"
          testCase "assistant completing in its existing streaming slot belongs to this turn"
          <| fun () ->
              let snapshot =
                  state true
                  |> withItems [ item "a" ItemKind.Assistant ItemState.Streaming "working" None ]

              let _, tracker = observe 0. snapshot AvatarDirectorBridge.initial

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
              let _, tracker = observe 0. snapshot AvatarDirectorBridge.initial

              let loaded =
                  snapshot
                  |> withItems
                      [ item "old1" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 1L
                        item "old2" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 2L
                        user
                        item "a" ItemKind.Assistant ItemState.Complete "hi" None |> ordered 11L ]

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
              let _, tracker = observe 0. (state true) AvatarDirectorBridge.initial

              let finished =
                  state false
                  |> withItems
                      [ item "old1" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 1L
                        item "old2" ItemKind.Tool ItemState.Complete "old" (Some "read") |> ordered 2L
                        item "a" ItemKind.Assistant ItemState.Complete "hi" None |> ordered 11L ]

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
                  let _, tracker = observe 0. compacting AvatarDirectorBridge.initial
                  Expect.isTrue tracker.Compacting "request is active"

                  let failed =
                      match ending with
                      | "failure" ->
                          snapshot
                          |> withItems
                              [ tail
                                item "failure" ItemKind.Notice ItemState.Complete "Compaction failed: HTTP 500" None
                                |> ordered 11L ]
                      | "interruption" ->
                          snapshot
                          |> withItems
                              [ tail
                                item "interrupt" ItemKind.Notice ItemState.Complete "Compaction interrupted." None
                                |> ordered 11L ]
                      | "disconnect" -> { snapshot with connected = false }
                      | _ -> snapshot

                  let input, tracker = observe 1. failed tracker
                  Expect.isFalse tracker.Compacting "terminal outcome clears operation"
                  Expect.equal input.CompactCompletedRevision 0 "no success"

                  let historical =
                      failed
                      |> withItems
                          [ item "old" ItemKind.Summary ItemState.Complete "old summary" None |> ordered 1L
                            tail ]

                  let input, _ = observe 2. historical tracker
                  Expect.equal input.CompactCompletedRevision 0 "pagination cannot revive operation"
          testCase "a new compact request can succeed after a failed compact"
          <| fun () ->
              let before =
                  item "tail" ItemKind.Assistant ItemState.Complete "before" None |> ordered 10L

              let first =
                  state false |> withItems [ before ] |> act (ClientAction.CompactContext None)

              let _, tracker = observe 0. first AvatarDirectorBridge.initial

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

              let _, tracker = observe 0. compacting AvatarDirectorBridge.initial

              let running =
                  { compacting with
                      pending = Map.empty
                      sessions = Map.ofList [ "main", session true ] }

              let _, tracker = observe 0.1 running tracker
              Expect.isTrue tracker.Compacting "accepted operation remains in flight"

              let history =
                  running
                  |> withItems
                      [ item "old" ItemKind.Summary ItemState.Complete "old" None |> ordered 1L
                        tail ]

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
                      AvatarDirectorBridge.step input tracker nextTracker director

                  output, (nextTracker, nextDirector)

              let _, tracking =
                  advance 0. (state true) (AvatarDirectorBridge.initial, AvatarDirector.initial)

              let done_ =
                  state false
                  |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ]

              let proud, tracking = advance 4. done_ tracking
              Expect.equal proud.Pose PoseSlot.Proud "A celebrates"
              let idle, _ = advance 4.1 (switchTo "other" false done_) tracking
              Expect.equal (idle.Pose, idle.Emotion) (PoseSlot.Natural, DirectorEmotion.Calm) "B starts clean"

              let _, tracking =
                  advance 0. (state true) (AvatarDirectorBridge.initial, AvatarDirector.initial)

              let deep, tracking = advance 19. (state true) tracking
              Expect.isTrue deep.DeepConcentration "A has been thinking"
              let fresh = switchTo "other" true (state true)
              let first, tracking = advance 19. fresh tracking
              let later, _ = advance 20. fresh tracking

              for value in [ first; later ] do
                  Expect.isFalse value.DeepConcentration "B thinking starts at zero"
                  Expect.isFalse value.WaitingOnProvider "A provider timer cannot leak" ]

let private companionTests =
    testList
        "companion"
        [ testCase "auto matches models and explicit packs and off stay deterministic"
          <| fun () ->
              use packs = new Packs()
              use view = new CompanionView(Some packs.Directory, ignore)

              for model, id in
                  [ "claude-sonnet-4-6", "claude"
                    "deepseek-reasoner", "deepseek"
                    "unknown", "deepseek" ] do
                  Expect.equal (view.Resolve(companionState model) |> Option.map _.Id) (Some id) "auto selection"

              let snapshot = companionState "claude"

              let off =
                  { snapshot with
                      preferences =
                          { snapshot.preferences with
                              companion =
                                  { CompanionOptions.defaults with
                                      Mode = CompanionMode.Off } } }

              Expect.isNone (view.Resolve off) "off"
              Expect.isNone (render view interaction off 80 24) "off backdrop"
          for corrupt in [ false; true ] do
              testCase (
                  if corrupt then
                      "corrupt uncached pose disables only its revision"
                  else
                      "deleted uncached pose degrades to native canvas with one notice"
              )
              <| fun () ->
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let snapshot = state false
                  Expect.isSome (render view interaction snapshot 84 24) "valid natural pose cached"
                  Expect.isTrue (view.Poke(42, 12)) "trigger proud pose"
                  view.Publish(84, 24, interaction, snapshot)
                  Expect.equal view.Output.Value.Pose PoseSlot.Proud "uncached pose selected"
                  let path = Path.Combine(packs.Directory, "deepseek", "proud.png")

                  if corrupt then
                      File.WriteAllBytes(path, [| 1uy |])
                  else
                      File.Delete path

                  Expect.isNone
                      (view.RenderBackdrop(84, 24, interaction, ignore, palette))
                      "expected image failure returns native backdrop"

                  Expect.isFalse (view.Poke(42, 12)) "cached image cleared"
                  Expect.isFalse view.WakeupScheduled "fault cancels timers"
                  let notice = view.BeforeFrame() |> Option.get
                  Expect.stringContains notice "Companion disabled (deepseek):" "notice identifies pack"
                  Expect.isNone (view.BeforeFrame()) "notice is one-time"
                  let misses = view.CacheMisses
                  Expect.isNone (render view interaction snapshot 84 24) "faulted pack stays disabled"
                  Expect.equal view.CacheMisses misses "never retries faulted revision"
                  packs.Add "deepseek"
                  view.ReloadPacks()
                  Expect.isNone (view.Resolve snapshot) "same revision stays disabled after reload"
          testCase "switching conversations clears companion proud pose"
          <| fun () ->
              use packs = new Packs()
              use view = new CompanionView(Some packs.Directory, ignore)
              let snapshot = { state true with nowMs = 1000L }
              render view interaction snapshot 84 24 |> ignore

              let done_ =
                  { settle snapshot with nowMs = 5000L }
                  |> withItems [ item "a" ItemKind.Assistant ItemState.Complete "done" None ]

              view.Publish(84, 24, interaction, done_)
              Expect.equal view.Output.Value.Pose PoseSlot.Proud "A celebrates"
              view.Publish(84, 24, interaction, switchTo "other" false done_)

              Expect.equal
                  (view.Output.Value.Pose, view.Output.Value.Emotion)
                  (PoseSlot.Natural, DirectorEmotion.Calm)
                  "idle B is clean"
          testCase "no implicit discovery and pack reload is explicit"
          <| fun () ->
              use packs = new Packs(installed = false)
              use view = new CompanionView(Some packs.Directory, ignore)
              use isolated = new CompanionView(None, ignore)
              Expect.isNone (render view interaction (state false) 80 24) "empty native canvas"
              packs.Add "deepseek"
              Expect.isNone (view.Resolve(state false)) "no implicit polling"
              view.ReloadPacks()
              Expect.equal (view.Resolve(state false) |> Option.map _.Id) (Some "deepseek") "reload"
              Expect.isNone (isolated.Resolve(state false)) "no home probing"
          for mode in
              [ AvatarRenderMode.Full
                AvatarRenderMode.Braille
                AvatarRenderMode.Graphics
                AvatarRenderMode.Sixel ] do
              testCase (sprintf "renders %A with frosted scrims and caches" mode)
              <| fun () ->
                  use packs = new Packs()
                  use view = new CompanionView(Some packs.Directory, ignore)
                  let avatar = { interaction with mode = mode }
                  let snapshot = state false
                  let element = render view avatar snapshot 80 24 |> Option.get
                  let cells = draw 80 24 element
                  Expect.equal (cells.Width, cells.Height) (80, 24) "viewport"

                  view.PublishScrims(
                      80,
                      24,
                      [ { Column = 2
                          Row = 2
                          Columns = 8
                          Rows = 4
                          Tint = struct (20uy, 30uy, 40uy)
                          Amount = 0.7 } ]
                  )

                  let misses = view.CacheMisses

                  let scrimmed =
                      view.RenderBackdrop(80, 24, avatar, ignore, palette) |> Option.get |> draw 80 24

                  if mode = AvatarRenderMode.Graphics || mode = AvatarRenderMode.Sixel then
                      Expect.isGreaterThan view.CacheMisses misses "scrim changes raster"
                      Expect.isTrue scrimmed.Graphics.IsSome "graphics encoded"
                  else
                      Expect.isTrue cells.Graphics.IsNone "cell output"

                  view.Publish(80, 24, { avatar with paused = true }, snapshot)
                  view.RenderBackdrop(80, 24, avatar, ignore, palette) |> ignore
                  view.RenderBackdrop(80, 24, avatar, ignore, palette) |> ignore
                  Expect.isGreaterThan view.CacheHits 0L "same frame cached"
          testCase "opaque poke celebrates and transparent background does nothing"
          <| fun () ->
              use packs = new Packs()
              use view = new CompanionView(Some packs.Directory, ignore)
              let snapshot = state false
              render view interaction snapshot 80 24 |> ignore
              Expect.isFalse (view.Poke(0, 0)) "transparent"
              Expect.isTrue (view.Poke(40, 12)) "opaque"
              view.Publish(80, 24, interaction, snapshot)
              Expect.equal view.Output.Value.Pose PoseSlot.Proud "poke"
              Expect.equal view.Output.Value.Emotion DirectorEmotion.Cheerful "cheerful"
          testCaseTask "sleeping companion wakes on opaque poke"
          <| fun () ->
              task {
                  use packs = new Packs()

                  use view =
                      new CompanionView(Some packs.Directory, ignore, inactivitySleepSeconds = 0.)

                  let snapshot = state false
                  render view interaction snapshot 80 24 |> ignore
                  Expect.equal view.Output.Value.Pose PoseSlot.Doze "doze"
                  Expect.isFalse (view.Poke(0, 0)) "transparent"
                  Expect.isTrue (view.Poke(40, 12)) "opaque"
                  view.Publish(80, 24, interaction, snapshot)
                  Expect.equal view.Output.Value.Pose PoseSlot.Proud "awake"
              }
          testCase "narrow viewports yield and PMX has precedence"
          <| fun () ->
              use packs = new Packs()
              use view = new CompanionView(Some packs.Directory, ignore)

              for width, height in [ 63, 24; 80, 11; 10, 4 ] do
                  Expect.isNone (render view interaction (state false) width height) "native canvas"
                  Expect.isFalse view.WakeupScheduled "no animation timer"

              let snapshot = state false

              let pmx =
                  { Model = "/tmp/fixture.pmx"
                    Display = AvatarDisplay.Chars }

              Expect.isNone
                  (render
                      view
                      interaction
                      { snapshot with
                          preferences =
                              { snapshot.preferences with
                                  avatar = Some pmx } }
                      80
                      24)
                  "PMX wins"
          testCase "unfocused and manual pause cancel animation wakeups"
          <| fun () ->
              use packs = new Packs()
              use view = new CompanionView(Some packs.Directory, ignore)

              view.Publish(
                  80,
                  24,
                  interaction,
                  { state false with
                      windowFocused = false }
              )

              Expect.isTrue view.Output.Value.Paused "focus pause"
              Expect.isFalse view.WakeupScheduled "zero idle timer"
              view.Publish(80, 24, { interaction with paused = true }, state false)
              Expect.isFalse view.WakeupScheduled "manual pause" ]

let private cadenceTests =
    testList
        "cadence"
        [ testCaseTask "idle companion schedules isolated wakeups instead of a frame loop"
          <| fun () ->
              task {
                  use packs = new Packs()
                  let mutable invalidations = 0

                  use view =
                      new CompanionView(Some packs.Directory, fun () -> Interlocked.Increment(&invalidations) |> ignore)

                  view.Publish(80, 24, interaction, state false)
                  do! Task.Delay 250
                  Expect.equal (Volatile.Read(&invalidations)) 0 "no frame tick before the first blink"
              }
          for stop in [ "dispose"; "unfocus"; "narrow" ] do
              testCaseTask (stop + " cancels pending wakeups without stray invalidations")
              <| fun () ->
                  task {
                      use packs = new Packs()
                      let mutable invalidations = 0

                      use view =
                          new CompanionView(
                              Some packs.Directory,
                              (fun () -> Interlocked.Increment(&invalidations) |> ignore),
                              inactivitySleepSeconds = 0.1
                          )

                      view.Publish(80, 24, interaction, state false)
                      Expect.isTrue view.WakeupScheduled "deadline is armed"

                      match stop with
                      | "dispose" -> (view :> IDisposable).Dispose()
                      | "unfocus" ->
                          view.Publish(
                              80,
                              24,
                              interaction,
                              { state false with
                                  windowFocused = false }
                          )
                      | _ -> Expect.isNone (render view interaction (state false) 63 24) "native narrow canvas"

                      Expect.isFalse view.WakeupScheduled "deadline cancelled"
                      let afterStop = Volatile.Read(&invalidations)
                      do! Task.Delay 250
                      Expect.equal (Volatile.Read(&invalidations)) afterStop "no late callbacks"
                  }
          testCase "diagnostics show selected pack and acting channels"
          <| fun () ->
              use packs = new Packs()
              use view = new CompanionView(Some packs.Directory, ignore)
              render view interaction (companionState "claude") 80 24 |> ignore
              Expect.isNone (view.RenderDiagnostics(interaction, palette)) "hidden by default"

              let overlay =
                  view.RenderDiagnostics({ interaction with diagnostics = true }, palette)
                  |> Option.get

              let cells = draw 80 24 overlay

              let text =
                  [ for row in 0..23 -> String.concat "" [ for col in 0..79 -> cells[col, row].Text ] ]
                  |> String.concat "\n"

              Expect.stringContains text "claude" "pack"
              Expect.stringContains text "cache" "cache diagnostics" ]

type private Renderer() =
    let requests = ConcurrentQueue<FrameRequest>()
    let mutable disposals = 0
    let mutable lateRequests = 0
    member _.Requests = requests.ToArray()
    member _.Disposals = Volatile.Read(&disposals)
    member _.LateRequests = Volatile.Read(&lateRequests)

    interface IAvatarRenderer with
        member _.Description = "synthetic"
        member _.ModelHeight = 10.f
        member _.Pan(_, _, _, _, scene) = scene

        member _.Render(request, _) =
            if Volatile.Read(&disposals) > 0 then
                Interlocked.Increment(&lateRequests) |> ignore

            requests.Enqueue request
            let frame = new CellFrame(request.Columns, request.Rows)

            for i in 0 .. request.Columns * request.Rows - 1 do
                frame.Buffer[i * 5] <- uint32 ' '

            Task.FromResult frame

        member _.Dispose() =
            Interlocked.Increment(&disposals) |> ignore

let private pmxTests =
    testList
        "PMX"
        [ testCaseTask "thinking and errors use troubled without blush and focus loss sleeps"
          <| fun () ->
              task {
                  use renderer = new Renderer()

                  let options =
                      { Model = "/tmp/test.pmx"
                        Display = AvatarDisplay.Chars }

                  use view = new AvatarView(options, renderer, ignore)
                  let avatar = AvatarInteraction.create options
                  view.Publish(80, 24, avatar, state true)
                  view.Start()

                  do!
                      waitFor "thinking" (fun () ->
                          renderer.Requests
                          |> Array.exists (fun r -> r.State.Expression = Expression.Troubled))

                  let failed =
                      state false
                      |> withItems
                          [ item "error" ItemKind.Notice ItemState.Complete "The model request failed: HTTP 500" None ]

                  let beforeError = renderer.Requests.Length
                  view.Publish(80, 24, avatar, failed)

                  do!
                      waitFor "error notice is troubled" (fun () ->
                          renderer.Requests
                          |> Array.skip beforeError
                          |> Array.exists (fun r ->
                              r.State.Expression = Expression.Troubled
                              && r.State.Gaze = System.Numerics.Vector2.Zero
                              && r.State.Action <> Action.Nod))

                  let beforeSleep = renderer.Requests.Length
                  view.Publish(80, 24, avatar, { failed with windowFocused = false })

                  do!
                      waitFor "sleep" (fun () ->
                          renderer.Requests
                          |> Array.skip beforeSleep
                          |> Array.exists (fun r -> r.State.Presence = AvatarPresence.Sleeping && not r.Animating))

                  let beforeWake = renderer.Requests.Length
                  view.Publish(80, 24, avatar, failed)

                  do!
                      waitFor "focus restoration wakes and resumes animation" (fun () ->
                          renderer.Requests
                          |> Array.skip beforeWake
                          |> Array.exists (fun r -> r.State.Presence = AvatarPresence.Awake && r.Animating))
              }
          testCaseTask "fatigue is continuous and substantial tool completion nods"
          <| fun () ->
              task {
                  use renderer = new Renderer()

                  let options =
                      { Model = "/tmp/test.pmx"
                        Display = AvatarDisplay.Chars }

                  use view = new AvatarView(options, renderer, ignore)
                  let avatar = AvatarInteraction.create options
                  let snapshot = state true

                  let tired =
                      { snapshot with
                          sessions =
                              Map.ofList
                                  [ "main",
                                    { session true with
                                        context =
                                            { estimated_tokens = Some 900L
                                              window_tokens = 1000L } } ] }

                  view.Publish(80, 24, avatar, tired)
                  view.Start()

                  do!
                      waitFor "continuous fatigue" (fun () ->
                          renderer.Requests
                          |> Array.exists (fun r -> r.State.Fatigue > 0.45f && r.State.Fatigue < 0.75f))

                  let tools =
                      tired
                      |> withItems
                          [ item "one" ItemKind.Tool ItemState.Running "" (Some "read")
                            item "two" ItemKind.Tool ItemState.Running "" (Some "read") ]

                  view.Publish(80, 24, avatar, tools)

                  view.Publish(
                      80,
                      24,
                      avatar,
                      settle tools
                      |> withItems
                          [ item "one" ItemKind.Tool ItemState.Complete "" (Some "read")
                            item "two" ItemKind.Tool ItemState.Complete "" (Some "read")
                            item "a" ItemKind.Assistant ItemState.Complete "done" None ]
                  )

                  do!
                      waitFor "substantial nod" (fun () ->
                          renderer.Requests |> Array.exists (fun r -> r.State.Action = Action.Nod))
              } ]

let private hintTests =
    testList
        "hidden UI hints"
        [ for pmx in [ false; true ] do
              testCase (
                  if pmx then
                      "3D retains camera hints"
                  else
                      "2D advertises poking without camera controls"
              )
              <| fun () ->
                  let snapshot = state false

                  let snapshot =
                      { snapshot with
                          preferences =
                              { snapshot.preferences with
                                  avatar =
                                      if pmx then
                                          Some
                                              { Model = "/tmp/test.pmx"
                                                Display = AvatarDisplay.Chars }
                                      else
                                          None }
                          interaction =
                              { snapshot.interaction with
                                  avatar = Some { interaction with uiHidden = true } } }

                  let element =
                      TerminalClientView.render
                          { columns = 84
                            lines = 24
                            palette = palette
                            pulse = 0
                            dispatch = ignore
                            copy = ignore
                            currentReader = fun key -> snapshot.interaction.reader key
                            prepareReader = fun _ _ -> ()
                            renderAvatar = Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None)) }
                          snapshot

                  let cells = draw 84 24 element
                  let text = String.concat "" [ for col in 0..83 -> cells[col, 23].Text ]
                  Expect.stringContains text "Esc show UI" "restore hint"
                  Expect.stringContains text "Space pause" "shared pause"
                  Expect.stringContains text "Shift+M display" "shared display"
                  Expect.equal (text.Contains "Click poke") (not pmx) "2D interaction"
                  Expect.equal (text.Contains "Arrows orbit") pmx "3D orbit only"
                  Expect.equal (text.Contains "+/- zoom") pmx "3D zoom only" ]

let private settingsTests =
    testList
        "config"
        [ testCase "client choices cycle sorted packs display and emotes and persist atomically"
          <| fun () ->
              use packs = new Packs()

              let mutable snapshot =
                  { state false with
                      companionPacks = [ "deepseek"; "claude" ] }

              let step field =
                  let pending, effects =
                      ClientTransition.update
                          (ClientEvent.Act(ClientAction.StepSetting(PanelField.Companion field, 1)))
                          snapshot

                  let id, updated =
                      effects
                      |> List.pick (function
                          | ClientEffect.SavePreferences(id, preferences) -> Some(id, preferences)
                          | _ -> None)

                  ClientPreferences.save packs.Preferences updated |> ok
                  snapshot <- ClientTransition.update (ClientEvent.PreferencesSaved(id, Ok())) pending |> fst
                  Expect.equal (ClientPreferences.load packs.Preferences |> ok) snapshot.preferences "persisted"

              for expected in
                  [ CompanionMode.Character "claude"
                    CompanionMode.Character "deepseek"
                    CompanionMode.Off
                    CompanionMode.Auto ] do
                  step CompanionSettingField.Character
                  Expect.equal snapshot.preferences.companion.Mode expected "sorted cycle"

              for expected in
                  [ AvatarDisplay.Chars
                    AvatarDisplay.Braille
                    AvatarDisplay.Kitty
                    AvatarDisplay.Sixel
                    AvatarDisplay.Auto ] do
                  step CompanionSettingField.Display
                  Expect.equal snapshot.preferences.companion.Display expected "display cycle"

              step CompanionSettingField.Emotes
              Expect.isFalse snapshot.preferences.companion.Emotes "emotes off" ]

let private journeys =
    testList
        "e2e"
        [ testCaseTask "uncached image failure reaches the runtime notice and native canvas"
          <| fun () ->
              task {
                  use packs = new Packs()

                  ClientPreferences.save
                      packs.Preferences
                      { ClientPreferences.defaults with
                          companion =
                              { CompanionOptions.defaults with
                                  Display = AvatarDisplay.Chars } }
                  |> ok

                  let terminal = TestPresentation(width = 84, height = 24)
                  use peer = new ClientConnectionFixture()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                  let running =
                      TerminalClient.runWithPreferences
                          terminal.Device
                          terminal.Attach
                          (fun _ -> Ok())
                          (Some packs.Preferences)
                          packs.Root
                          "main"
                          peer.Connection
                          lifetime.Token

                  let exercise () =
                      task {
                          let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                          terminal.Push "\u001bv"
                          do! terminal.WaitFor("Click poke", lifetime.Token)
                          File.Delete(Path.Combine(packs.Directory, "deepseek", "proud.png"))
                          terminal.Push "\u001b[<0;43;13M\u001b[<0;43;13m"
                          do! terminal.WaitFor("Companion disabled (deepseek):", lifetime.Token)
                          do! terminal.WaitForNoBounds(AvatarControl.Stage.key, lifetime.Token)
                          Expect.isFalse (terminal.Screen.Contains "▀") "native canvas replaces cached companion"
                      }

                  let cleanup () =
                      task {
                          lifetime.Cancel()
                          do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                      }

                  do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
              }
          testCaseTask "runtime switches between companion and PMX and releases each renderer"
          <| fun () ->
              task {
                  use packs = new Packs()
                  ClientPreferences.save packs.Preferences ClientPreferences.defaults |> ok
                  let model = Path.Combine(packs.Root, "fixture.pmx")
                  File.WriteAllText(model, "synthetic injected renderer")
                  let terminal = TestPresentation(width = 84, height = 24)
                  use peer = new ClientConnectionFixture()
                  use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                  use reconnect = new SemaphoreSlim(0, 1)
                  use changed = new SemaphoreSlim(0, 1)
                  let renderers = ConcurrentQueue<Renderer>()

                  let create options invalidate =
                      let renderer = new Renderer()
                      renderers.Enqueue renderer
                      new AvatarView(options, renderer, invalidate)

                  let owner =
                      TerminalClientRuntime.ClientRun(
                          terminal.Device,
                          (fun _ _ _ -> Task.FromResult(Ok ClipboardDelivery.Native)),
                          Some packs.Preferences,
                          packs.Root,
                          "main",
                          peer.Connection,
                          lifetime,
                          reconnect,
                          changed,
                          create
                      )

                  owner.Start()
                  owner.LoadPreferences()
                  let ui = owner.CreateUi(fun () -> owner.PrepareFrame TerminalClientView.render)
                  owner.Attach(ui, terminal.Attach)
                  let running = owner.Run(ui, owner.Receive())

                  let invoke action =
                      task {
                          let completion =
                              TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                          let! accepted =
                              ui.PostAsync(
                                  (fun () ->
                                      try
                                          action ()
                                          completion.TrySetResult() |> ignore
                                      with error ->
                                          completion.TrySetException error |> ignore),
                                  lifetime.Token
                              )

                          Expect.isTrue accepted "client accepts settings action"
                          do! completion.Task.WaitAsync lifetime.Token
                      }

                  let choose value =
                      task {
                          do!
                              invoke (fun () ->
                                  owner.Act(ClientAction.OpenAvatarSettings AvatarSettingField.Model)
                                  owner.Act(ClientAction.BrowseSetting(PanelField.Avatar AvatarSettingField.Model)))

                          do! terminal.WaitFor("fixture.pmx", lifetime.Token)
                          do! terminal.WaitForFocusedMetric(PathPicker.listKey.terminalKey, lifetime.Token)

                          do!
                              invoke (fun () ->
                                  owner.Act(
                                      ClientAction.PathPicker(
                                          if value = "" then
                                              PathPickerAction.Clear
                                          else
                                              PathPickerAction.Activate value
                                      )
                                  ))

                          let expected = if value = "" then None else Some value

                          do!
                              waitFor "preferences saved" (fun () ->
                                  let actual =
                                      (ClientPreferences.load packs.Preferences |> ok).avatar |> Option.map _.Model

                                  actual = expected)

                          do! invoke (fun () -> owner.Act(ClientAction.Escape))
                      }

                  let exercise () =
                      task {
                          let! _ = terminal.WaitForBounds(AvatarControl.Stage.key, lifetime.Token)
                          do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                          do! terminal.WaitFor("Click poke", lifetime.Token)

                          for round in 1..2 do
                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden false)))
                              do! choose model

                              do!
                                  waitFor "PMX rendering" (fun () ->
                                      renderers.Count = round
                                      && (renderers.ToArray() |> Array.item (round - 1)).Requests.Length > 0)

                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                              do! terminal.WaitFor("Arrows orbit", lifetime.Token)
                              Expect.isFalse (terminal.Screen.Contains "▀") "configured PMX suppresses 2D art"
                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden false)))
                              do! choose ""

                              do!
                                  waitFor "PMX released" (fun () ->
                                      (renderers.ToArray() |> Array.item (round - 1)).Disposals = 1)

                              let previous = renderers.ToArray()[round - 1]
                              let count = previous.Requests.Length
                              do! invoke (fun () -> owner.Act(ClientAction.Avatar(AvatarAction.SetUiHidden true)))
                              do! terminal.WaitFor("Click poke", lifetime.Token)
                              Expect.isTrue (terminal.Screen.Contains "▀") "clearing PMX restores companion art"
                              do! Task.Delay 100
                              Expect.equal previous.Requests.Length count "retired PMX stops rendering"
                              Expect.equal previous.LateRequests 0 "zero rendering after disposal"

                          return ()
                      }

                  let cleanup () =
                      task {
                          lifetime.Cancel()
                          do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                      }

                  do! Galatea.TestSupport.withAsyncCleanup exercise cleanup

                  for renderer in renderers do
                      Expect.equal renderer.Disposals 1 "renderer released exactly once"
                      Expect.equal renderer.LateRequests 0 "no leaked rendering"
              }
          testCaseTask "companion runs live with config UI hide display cycling and resize yield"
          <| fun () ->
              task {
                  use packs = new Packs()

                  let preferences =
                      { ClientPreferences.defaults with
                          companion =
                              { CompanionOptions.defaults with
                                  Display = AvatarDisplay.Chars } }

                  ClientPreferences.save packs.Preferences preferences |> ok
                  let presentation = TestPresentation(width = 80, height = 24)
                  use peer = new ClientConnectionFixture()
                  use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                  let running =
                      TerminalClient.runWithPreferences
                          presentation.Device
                          presentation.Attach
                          (fun _ -> Ok())
                          (Some packs.Preferences)
                          packs.Root
                          "main"
                          peer.Connection
                          cancellation.Token

                  let stage = AvatarControl.Stage.key

                  let exercise () =
                      task {
                          let! _ = presentation.WaitForBounds(stage, cancellation.Token)
                          presentation.Push "\u001bv"
                          do! presentation.WaitFor("Click poke", cancellation.Token)
                          Expect.isFalse (presentation.ScreenContains "Arrows orbit") "2D has no orbit hint"
                          Expect.isFalse (presentation.ScreenContains "+/- zoom") "2D has no zoom hint"
                          presentation.Push "M"

                          do!
                              waitFor "braille mode" (fun () ->
                                  presentation.Screen |> Seq.exists (fun c -> int c >= 0x2801 && int c <= 0x28ff))

                          presentation.Push "\u001bv"
                          do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                          presentation.Push "/config\r"
                          do! presentation.WaitFor("◇ Config", cancellation.Token)

                          do!
                              presentation.WaitForFocusedMetric(
                                  PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields,
                                  cancellation.Token
                              )

                          presentation.Push "/Companion"
                          do! presentation.WaitFor("Companion display", cancellation.Token)
                          do! presentation.WaitFor("Companion emotes", cancellation.Token)
                          presentation.Push "\u001b[B"

                          do!
                              presentation.WaitForFocusedMetric(
                                  PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields,
                                  cancellation.Token
                              )

                          do!
                              waitFor "Companion row selected" (fun () ->
                                  presentation.FocusedListItem
                                  |> Option.exists (fun row ->
                                      row.Contains("Companion")
                                      && not (row.Contains("display") || row.Contains("emotes"))))

                          presentation.Push "\u001b[C"

                          do!
                              waitFor "character saved" (fun () ->
                                  (ClientPreferences.load packs.Preferences |> ok).companion.Mode = CompanionMode.Character
                                      "claude")

                          presentation.Push "\u001b[B\u001b[C"

                          do!
                              waitFor "display saved" (fun () ->
                                  (ClientPreferences.load packs.Preferences |> ok).companion.Display = AvatarDisplay.Braille)

                          presentation.Push "\u001b[B\u001b[C"

                          do!
                              waitFor "emotes saved" (fun () ->
                                  not (ClientPreferences.load packs.Preferences |> ok).companion.Emotes)

                          presentation.Push "\u001b"
                          presentation.Push "\u001b"
                          presentation.Resize(63, 24)
                          do! presentation.WaitForNoBounds(stage, cancellation.Token)
                          Expect.isFalse (presentation.ScreenContains "Esc show UI") "native UI survives narrow resize"
                          presentation.Resize(80, 24)
                          let! _ = presentation.WaitForBounds(stage, cancellation.Token)
                          return ()
                      }

                  let cleanup () =
                      task {
                          cancellation.Cancel()
                          do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                      }

                  do! Galatea.TestSupport.withAsyncCleanup exercise cleanup
              } ]

let tests =
    testList
        "milestone five tui"
        [ testList
              "unit"
              [ preferencesTests
                bridgeTests
                outcomeTests
                companionTests
                cadenceTests
                pmxTests
                hintTests
                settingsTests ]
          journeys ]
